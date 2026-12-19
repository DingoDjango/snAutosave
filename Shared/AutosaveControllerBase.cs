using HarmonyLib;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEngine;
using UWE;

namespace SubnauticaAutosave
{
    /* Some of the following code is based on "Safe Autosave" by berkay2578:
     * https://www.nexusmods.com/subnautica/mods/94
     * https://github.com/berkay2578/SubnauticaMods/tree/master/SafeAutosave */

    public abstract class AutosaveControllerBase : MonoBehaviour
    {
        private sealed class Snapshot
        {
            internal string Destination;
            internal bool AdvanceCutoff;
            internal bool Committed;
        }

        internal const string TemporaryStagingFolder = ".autosave-staging";
        private static readonly FieldInfo LastSaveTimeField = AccessTools.Field(typeof(SaveLoadManager), "lastSaveTime");
        private static readonly FieldInfo AllowWritingFilesField = AccessTools.Field(typeof(SaveLoadManager), "allowWritingFiles");
        private static readonly MethodInfo SetIsSavingMethod = AccessTools.PropertySetter(typeof(SaveLoadManager), nameof(SaveLoadManager.isSaving));
        private static readonly FieldInfo GameInfoCacheField = AccessTools.Field(typeof(SaveLoadManager), "gameInfoCache");

        private static Snapshot snapshot;

        internal static bool SnapshotRoutingReady { get; set; }
        internal static bool SaveInProgress { get; private set; }
        internal static bool QuitPending { get; private set; }

        internal static bool AreReflectionMembersReady =>
            LastSaveTimeField != null &&
            AllowWritingFilesField != null &&
            SetIsSavingMethod != null &&
            GameInfoCacheField != null &&
            SavePathField != null;

        private const float InitialSaveDelaySeconds = 900f;
        private const float FailureRetryDelaySeconds = 60f;

        private static readonly FieldInfo SavePathField = AccessTools.Field(typeof(UserStoragePC), "savePath");

        private static readonly FieldInfo BuilderToolIsConstructingField = AccessTools.Field(typeof(BuilderTool), "isConstructing");

        private static readonly MethodInfo GetAllowSavingMethod = AccessTools.Method(typeof(IngameMenu), "GetAllowSaving");

        private const string AutosaveSuffixFormat = "_auto{0:0000}";

        // Set by IngameMenu.ReportSaveError patch, cleared before invoke, read after yield.
        internal static SaveLoadManager.SaveResult lastSaveResult = null;

        // Blocks new autosave triggers while the error report popup is open.
        private bool awaitingConfirmation = false;

        private int latestAutosaveSlot = -1;

        private bool isSaving = false;

        private bool warningTriggered = false;

        private float nextSaveTriggerTime = Time.time + InitialSaveDelaySeconds;

        private UserStorage GlobalUserStorage => PlatformUtils.main?.GetUserStorage();

        internal static string GetSavedGamesDirPath(UserStorage storage)
        {
            return storage is UserStoragePC && SavePathField != null ? (string)SavePathField.GetValue(storage) : null;
        }

        internal bool IsAutosaving => this.isSaving;
        internal string RotatingSaveSlot { get; private set; }

        private bool GetAllowSavingExtra()
        {
            if (Player.main.GetPDA().isInUse)
            {
                return false;
            }

            // Vanilla GetAllowSaving has 60s timeout escape; block mid-cinematic saves
            if (PlayerCinematicController.cinematicModeCount > 0)
            {
                return false;
            }

            // Respawn screen outlives vanilla 5s allowSaving grace
            if (!Player.main.liveMixin.IsAlive())
            {
                return false;
            }

            // Vehicles: piloting, enter/exit, docked
            if (!ModPlugin.options.SaveWhilePiloting && Player.main.isPiloting)
            {
                return false;
            }

            // Builder menu open or ghost placing; menu closes on save → janky camera
            // Actively constructing existing piece (build beam active)
            if (Builder.isPlacing || uGUI_BuilderMenu.IsOpen() ||
                (Inventory.main.GetHeldTool() is BuilderTool buildTool &&
                 BuilderToolIsConstructingField != null &&
                 (bool)BuilderToolIsConstructingField.GetValue(buildTool)))
            {
                return false;
            }

            // Any UI input group active: sign/subname/console/crafting/builder menu etc.
            if (FPSInputModule.current != null && FPSInputModule.current.lastGroup != null)
            {
                return false;
            }

            return true;
        }

        private bool GetAllowSavingOptionals()
        {
            float safeHealthFraction = ModPlugin.options.MinimumPlayerHealthPercent;

            if (safeHealthFraction > 0f && !this.IsSafePlayerHealth(safeHealthFraction))
            {
                return false;
            }

            return true;
        }

        private IEnumerator AutosaveCoroutine()
        {
#if DEBUG
            ModPlugin.Instance.LogMessage($"AutosaveCoroutine beginning at {Time.time}.");
#endif

            bool useSeparateSlot = !ModPlugin.options.HardcoreMode;
            if (useSeparateSlot && !SnapshotRoutingReady)
            {
                ModPlugin.Instance.LogError("Autosave cannot switch slots: snapshot routing is unavailable.");
                this.ShowAutosaveWarningError();
                yield break;
            }

            this.isSaving = true;

            // Not using Id.Save because vanilla already does
            FreezeTime.Begin(FreezeTime.Id.None);

            Exception failure = null;

            try
            {
                lastSaveResult = null;

                if (useSeparateSlot)
                {
                    string mainSlot = this.GetMainSlotName(SaveLoadManager.main.GetCurrentSlot());
                    string targetSlot = mainSlot + this.SlotSuffixFormatted(this.RotateAutosaveSlotNumber());
                    this.RotatingSaveSlot = targetSlot;
                }

                IEnumerator saveGameAsync = null;
                try
                {
                    saveGameAsync = (IEnumerator)typeof(IngameMenu).GetMethod("SaveGameAsync", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(IngameMenu.main, null);
                }
                catch (Exception ex)
                {
                    failure = ex;
                }

                if (failure == null)
                {
                    yield return saveGameAsync;
                }
            }
            finally
            {
                FreezeTime.End(FreezeTime.Id.None);
                this.RotatingSaveSlot = null;
                this.isSaving = false;
            }

            if (failure != null)
            {
                ModPlugin.Instance.LogError($"Autosave failed: {failure}");
                this.ShowAutosaveWarningError();
                this.DelayAutosave(FailureRetryDelaySeconds);
                this.warningTriggered = false;
            }
            else if (lastSaveResult == null)
            {
#if DEBUG
                ModPlugin.Instance.LogMessage("Autosave skipped: another save or load was in progress.");
#endif
                this.DelayAutosave();
            }
            else if (!lastSaveResult.success)
            {
                ModPlugin.Instance.LogError($"Autosave failed ({lastSaveResult.error}): {lastSaveResult.errorMessage}");
                this.DelayAutosave(FailureRetryDelaySeconds);
                this.warningTriggered = false;
            }
            else
            {
                this.ScheduleAutosave();
            }
        }

        private static IEnumerator CommitSnapshot(SaveLoadManager manager, Snapshot attempt, TaskResult<SaveLoadManager.SaveResult> result)
        {
            if (manager.isSaving || manager.isLoading || LastSaveTimeField == null || AllowWritingFilesField == null || SetIsSavingMethod == null)
            {
                result.Set(new SaveLoadManager.SaveResult(false, SaveLoadManager.Error.InvalidCall, "Cannot start full Autosave snapshot.", 0));
                yield break;
            }

            string destination = attempt.Destination;
            bool previousAllowWriting = manager.GetAllowWritingFiles();
            string stagingPath = null;
            UserStorageUtils.SaveOperation operation = null;
            try
            {
                SetIsSavingMethod.Invoke(manager, new object[] { true });
                AllowWritingFilesField.SetValue(manager, false);
                string slotPath = null;
                string transactionPath = null;
                try
                {
                    UserStorage storage = PlatformUtils.main.GetUserStorage();
                    string saveRoot = AutosaveControllerBase.GetSavedGamesDirPath(storage);
                    if (string.IsNullOrEmpty(saveRoot) || !IsSlotDirectoryName(destination))
                    {
                        throw new IOException("Cannot stage the save: unsupported storage or invalid slot name.");
                    }
                    slotPath = Path.Combine(saveRoot, destination);
                    string transactionName = Path.Combine(TemporaryStagingFolder, destination);
                    transactionPath = Path.Combine(saveRoot, transactionName);
                    RecoverSlot(slotPath, transactionPath);
                    string stagingName = Path.Combine(transactionName, "stage-" + Guid.NewGuid().ToString("N"));
                    stagingPath = Path.Combine(saveRoot, stagingName);
                    string tempPath = SaveLoadManager.GetTemporarySavePath().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    List<string> files = new List<string>();
                    foreach (string file in Directory.EnumerateFiles(tempPath, "*", SearchOption.AllDirectories))
                    {
                        string relativePath = file.Substring(tempPath.Length + 1);
                        if (!SaveLoadManager.IsDeleteMetaFileName(relativePath)) files.Add(relativePath);
                    }
                    if (!files.Contains("gameinfo.json")) throw new IOException("Temporary snapshot has no gameinfo.json.");
                    operation = storage.CopyFilesToContainerAsync(stagingName, tempPath, files, new List<string>(), new List<string>());
                }
                catch (Exception ex)
                {
                    ReportSnapshotFailure(result, ex);
                }

                if (operation == null) yield break;
                yield return operation;
                if (!operation.done || !operation.GetSuccessful())
                {
                    string message = operation.errorMessage ?? "Snapshot write did not complete.";
                    ModPlugin.Instance.LogError(message);
                    result.Set(new SaveLoadManager.SaveResult(false, operation.done ? SaveLoadManager.ConvertResult(operation.result) : SaveLoadManager.Error.UnknownError, message, operation.saveDataSize));
                    yield break;
                }

                try
                {
                    PromoteSnapshot(slotPath, transactionPath, stagingPath);
                    attempt.Committed = true;
                    if (attempt.AdvanceCutoff) LastSaveTimeField.SetValue(manager, DateTime.Now);
                    result.Set(new SaveLoadManager.SaveResult(true, SaveLoadManager.Error.None, null, operation.saveDataSize));
                }
                catch (Exception ex)
                {
                    ReportSnapshotFailure(result, ex);
                }
            }
            finally
            {
                AllowWritingFilesField.SetValue(manager, previousAllowWriting);
                SetIsSavingMethod.Invoke(manager, new object[] { false });
                if ((operation == null || operation.done) && stagingPath != null && Directory.Exists(stagingPath))
                {
                    DeleteBackupAsync(stagingPath);
                }
            }
        }

        private static void ReportSnapshotFailure(TaskResult<SaveLoadManager.SaveResult> result, Exception error)
        {
            ModPlugin.Instance.LogError($"Full snapshot failed: {error}");
            result.Set(new SaveLoadManager.SaveResult(false, SaveLoadManager.ConvertResult(UserStorageUtils.GetResultForException(error)), error.Message, 0));
        }

        private static bool IsSlotDirectoryName(string name)
        {
            return !string.IsNullOrEmpty(name) && System.Text.RegularExpressions.Regex.IsMatch(name, @"\Aslot[0-9]{4}(?:_auto[0-9]{4})?\z");
        }

        private static void RecoverSlot(string slotPath, string transactionPath)
        {
            string backupPath = Path.Combine(transactionPath, "pending-backup");
            string readyPath = Path.Combine(transactionPath, "ready");
            if (!Directory.Exists(readyPath)) return;

            if (!Directory.Exists(slotPath) && Directory.Exists(backupPath))
            {
                Directory.Move(backupPath, slotPath);
            }

            string interruptedPath = Path.Combine(transactionPath, "interrupted-" + Guid.NewGuid().ToString("N"));
            Directory.Move(readyPath, interruptedPath);
#if !DEBUG
            DeleteBackupAsync(interruptedPath);
#endif
        }

        private static void PromoteSnapshot(string slotPath, string transactionPath, string stagingPath)
        {
            if (!File.Exists(Path.Combine(stagingPath, "gameinfo.json"))) throw new IOException("Staged snapshot has no gameinfo.json.");
            // Move the previous slot aside only during the swap; delete it asynchronously once the new snapshot is live.
            string backupPath = Path.Combine(transactionPath, "pending-backup");
            string priorBackup = null;
            if (Directory.Exists(backupPath))
            {
                priorBackup = Path.Combine(transactionPath, "previous-" + Guid.NewGuid().ToString("N"));
                Directory.Move(backupPath, priorBackup);
            }

            // A ready snapshot marks an interrupted swap; a retained backup alone does not.
            string readyPath = Path.Combine(transactionPath, "ready");
            Directory.Move(stagingPath, readyPath);
            try
            {
                if (Directory.Exists(slotPath)) Directory.Move(slotPath, backupPath);
                Directory.Move(readyPath, slotPath);
            }
            catch
            {
                try { RecoverSlot(slotPath, transactionPath); }
                catch (Exception ex) { ModPlugin.Instance.LogError($"Restore failed; backup kept at {backupPath}: {ex}"); }
                throw;
            }

            try
            {
                if (Directory.Exists(backupPath))
                {
                    string obsoleteBackup = Path.Combine(transactionPath, "obsolete-" + Guid.NewGuid().ToString("N"));
                    Directory.Move(backupPath, obsoleteBackup);
                    DeleteBackupAsync(obsoleteBackup);
                }

                if (priorBackup != null) DeleteBackupAsync(priorBackup);
            }
            catch (Exception ex)
            {
                ModPlugin.Instance.LogError($"Failed to queue backup cleanup in {transactionPath}: {ex}");
            }
        }

        internal static void RecoverSlots(UserStorage storage)
        {
            string saveRoot = AutosaveControllerBase.GetSavedGamesDirPath(storage);
            if (string.IsNullOrEmpty(saveRoot)) return;
            string root = Path.Combine(saveRoot, TemporaryStagingFolder);
            if (!Directory.Exists(root)) return;
            foreach (string transaction in Directory.EnumerateDirectories(root))
            {
                string slot = Path.GetFileName(transaction);
                if (IsSlotDirectoryName(slot)) RecoverSlot(Path.Combine(saveRoot, slot), transaction);
            }
        }

        internal static IEnumerator WaitForSaveBeforeQuit(IEnumerator original)
        {
            if (QuitPending)
            {
                (original as IDisposable)?.Dispose();
                yield break;
            }

            QuitPending = true;
            try
            {
                while (SaveInProgress)
                {
                    yield return null;
                }

                yield return original;
            }
            finally
            {
                QuitPending = false;
                (original as IDisposable)?.Dispose();
            }
        }

        internal static IEnumerator RouteSave(IEnumerator original)
        {
            if (SaveInProgress || SaveLoadManager.main.isSaving || SaveLoadManager.main.isLoading)
            {
                yield break;
            }

            if (!SnapshotRoutingReady)
            {
                yield return original;
                yield break;
            }

            SaveLoadManager manager = SaveLoadManager.main;
            AutosaveController controller = Player.main?.GetComponent<AutosaveController>();
            string originalSlot = manager.GetCurrentSlot();
            string rotatingSlot = controller?.RotatingSaveSlot;
            string destination = rotatingSlot ?? originalSlot;
            if (rotatingSlot == null && controller != null &&
                IsSlotDirectoryName(originalSlot) && originalSlot.Contains("_auto"))
            {
                destination = controller.GetMainSlotName(originalSlot);
            }

            // Outside this coroutine the active slot is always the incremental baseline.
            Snapshot attempt = rotatingSlot != null || destination != originalSlot
                ? new Snapshot { Destination = destination, AdvanceCutoff = rotatingSlot == null || destination == originalSlot }
                : null;
            Dictionary<string, SaveLoadManager.GameInfo> cache = attempt == null ? null :
                GameInfoCacheField?.GetValue(manager) as Dictionary<string, SaveLoadManager.GameInfo>;
            SaveLoadManager.GameInfo previousInfo = attempt == null ? null : manager.GetGameInfo(destination);
            SaveInProgress = true;
            snapshot = attempt;
            try
            {
                if (destination != originalSlot) controller.SetSlot(destination);
                yield return original;
            }
            finally
            {
                try
                {
                    if (attempt != null && !attempt.Committed && cache != null)
                    {
                        if (previousInfo == null) cache.Remove(destination);
                        else cache[destination] = previousInfo;
                    }
                    if (destination != originalSlot && (rotatingSlot != null || !attempt.Committed)) controller.SetSlot(originalSlot);
                    (original as IDisposable)?.Dispose();
                }
                finally
                {
                    snapshot = null;
                    SaveInProgress = false;
                }
            }
        }

        internal static CoroutineTask<SaveLoadManager.SaveResult> TryCommitSnapshot(SaveLoadManager manager)
        {
            if (snapshot == null) return null;

            TaskResult<SaveLoadManager.SaveResult> result = new TaskResult<SaveLoadManager.SaveResult>();
            return new CoroutineTask<SaveLoadManager.SaveResult>(CommitSnapshot(manager, snapshot, result), result);
        }

        // Background delete of THIS cycle's backup only, off the main thread. Older backups never touched.
        private static void DeleteBackupAsync(string backupPath)
        {
            try
            {
                System.Threading.ThreadPool.QueueUserWorkItem(delegate
                {
                    try
                    {
                        Directory.Delete(backupPath, true);

#if DEBUG
                        ModPlugin.Instance.LogMessage($"Deleted backup {backupPath}.");
#endif
                    }
                    catch (Exception ex)
                    {
                        ModPlugin.Instance.LogError($"Failed to delete backup {backupPath}: {ex}");
                    }
                });
            }
            catch (Exception ex)
            {
                ModPlugin.Instance.LogError($"Failed to queue deletion of {backupPath}: {ex}");
            }
        }

        // Vanilla-style modal (mirrors IngameMenu.ReportSaveError)
        internal void ShowAutosaveWarningError()
        {
            if (awaitingConfirmation)
            {
                return;
            }

            awaitingConfirmation = true;

            FreezeTime.Begin(FreezeTime.Id.IngameMenu);

            uGUI.main.confirmation.Show("AutosaveErrorReport".Translate(), new uGUI_SceneConfirmation.ConfirmationFinishedDelegate(this.OnAutosaveWarningConfirmed), null);

#if DEBUG
            ModPlugin.Instance.LogWarning("Autosave error report popup shown.");
#endif
        }

        private void OnAutosaveWarningConfirmed(bool confirmed)
        {
            FreezeTime.End(FreezeTime.Id.IngameMenu);

            awaitingConfirmation = false;

            ModPlugin.Instance.LogWarning($"Autosave error report acknowledged (confirmed: {confirmed}).");
        }

        private string SlotSuffixFormatted(int slotNumber)
        {
            // Example output: "_auto0003"
            return string.Format(AutosaveSuffixFormat, slotNumber);
        }

        public string GetMainSlotName(string currentSlot)
        {
            // Input:   slot0000_auto0001
            // Output:  slot0000
            return currentSlot.Split('_')[0];
        }

        public int GetAutosaveSlotNumberFromDir(string directoryName)
        {
            string slotPart = directoryName.Split(new[] { "auto" }, StringSplitOptions.None).Last();
            int slotNumber;

            if (!int.TryParse(slotPart, out slotNumber))
            {
#if DEBUG
                ModPlugin.Instance.LogMessage($"GetAutosaveSlotNumberFromDir could not parse {directoryName}");
#endif

                return -1;
            }

            return slotNumber;
        }

        public bool IsAllowedAutosaveSlotNumber(int slotNumber)
        {
            return slotNumber <= ModPlugin.options.MaxSaveFiles;
        }

        private int GetLatestAutosaveForSlot(string mainSaveSlot)
        {
            if (mainSaveSlot.Contains("auto"))
            {
                mainSaveSlot = this.GetMainSlotName(mainSaveSlot);
            }

            string savedGamesDir = GetSavedGamesDirPath(this.GlobalUserStorage);
            string searchPattern = mainSaveSlot + "_auto*";

            if (!string.IsNullOrEmpty(savedGamesDir) && Directory.Exists(savedGamesDir))
            {
                DirectoryInfo[] saveDirectories = new DirectoryInfo(savedGamesDir).GetDirectories(searchPattern, SearchOption.TopDirectoryOnly);

#if DEBUG
                ModPlugin.Instance.LogMessage($"GetLatestAutosaveForSlot found {saveDirectories.Length} autosaves for {mainSaveSlot}");
#endif

                if (saveDirectories.Length > 0)
                {
                    // Skip interrupted saves (no gameinfo.json)
                    IEnumerable<DirectoryInfo> saveSlotsByLastModified = saveDirectories
                        .Select(d => new { Dir = d, Info = d.GetFiles("gameinfo.json").FirstOrDefault() })
                        .Where(x => x.Info != null)
                        .OrderByDescending(x => x.Info.LastWriteTime)
                        .Select(x => x.Dir);

                    foreach (DirectoryInfo saveDir in saveSlotsByLastModified)
                    {
                        int autosaveSlotNumber = this.GetAutosaveSlotNumberFromDir(saveDir.Name);

                        if (autosaveSlotNumber <= 0)
                        {
                            continue;
                        }

                        if (this.IsAllowedAutosaveSlotNumber(autosaveSlotNumber))
                        {
                            // The most recent save slot used, which matches the maximum save slots setting
                            return autosaveSlotNumber;
                        }
                    }
                }
            }

#if DEBUG
            else
            {
                ModPlugin.Instance.LogMessage($"savedGamesDir == {savedGamesDir}. Could not get save path.");
            }
#endif

            return -1;
        }

        public int RotateAutosaveSlotNumber()
        {
            if (this.latestAutosaveSlot < 0 || this.latestAutosaveSlot >= ModPlugin.options.MaxSaveFiles)
            {
                this.latestAutosaveSlot = 1;
            }
            else
            {
                this.latestAutosaveSlot++;
            }

            return this.latestAutosaveSlot;
        }

        private bool IsSafePlayerHealth(float minHealthPercent)
        {
#if DEBUG
            ModPlugin.Instance.LogMessage($"Setting minHealthPercent returned {minHealthPercent}");
#endif

            return Player.main.liveMixin.GetHealthFraction() >= minHealthPercent;
        }

        private bool IsSafeToSave()
        {
            if (GetAllowSavingMethod == null)
            {
#if DEBUG
                ModPlugin.Instance.LogWarning("GetAllowSaving is null, returning false.");
#endif

                return false;
            }

            // Vanilla checks (cinematics, saving status)
            bool saveAllowed = (bool)GetAllowSavingMethod.Invoke(IngameMenu.main, null);


            if (!saveAllowed)
            {
#if DEBUG
                ModPlugin.Instance.LogMessage($"Did not save. GetAllowSaving {saveAllowed}.");
#endif

                return false;
            }

            return this.GetAllowSavingExtra() && this.GetAllowSavingOptionals();
        }

        public void Tick()
        {
            if (ModPlugin.options.AutosaveOnTimer)
            {
                int priorWarningSeconds = ModPlugin.options.AutosaveWarningTime;

                if (ModPlugin.options.ShowSaveMessages && !this.warningTriggered && Time.time >= this.nextSaveTriggerTime - priorWarningSeconds)
                {
                    ErrorMessage.AddWarning("AutosaveWarning".FormatTranslate(priorWarningSeconds.ToString()));

                    this.warningTriggered = true;
                }

                else if (!this.isSaving && Time.time >= this.nextSaveTriggerTime)
                {
                    if (!this.TryExecuteAutosave())
                    {
#if DEBUG
                        ModPlugin.Instance.LogMessage("Could not autosave on time. Delaying autosave.");
#endif

                        this.DelayAutosave();
                    }
                }
            }
        }

        public void ScheduleAutosave(bool settingsChanged = false, bool showMessage = true)
        {
            if (ModPlugin.options.AutosaveOnTimer)
            {
                int addedMinutes = ModPlugin.options.MinutesBetweenAutosaves;

#if DEBUG
                ModPlugin.Instance.LogMessage($"ScheduleAutosave() - settingsChanged == {settingsChanged}");
                ModPlugin.Instance.LogMessage($"ScheduleAutosave() - previous trigger time == {this.nextSaveTriggerTime}");
#endif

                // Time.time returns a float in terms of seconds
                this.nextSaveTriggerTime = Time.time + (60 * addedMinutes);
                this.warningTriggered = false;

#if DEBUG
                ModPlugin.Instance.LogMessage($"ScheduleAutosave() - new trigger time == {this.nextSaveTriggerTime}");
#endif
                if (ModPlugin.options.ShowSaveMessages && showMessage)
                {
                    ErrorMessage.AddWarning("AutosaveEnding".FormatTranslate(addedMinutes.ToString()));
                }
            }
        }

        public void DelayAutosave(float addedSeconds = 5f)
        {
            this.nextSaveTriggerTime = Mathf.Max(this.nextSaveTriggerTime, Time.time + addedSeconds);
        }

        public bool TryExecuteAutosave()
        {
            if (awaitingConfirmation || SaveInProgress || QuitPending || IngameMenu.main == null || IngameMenu.main.isQuitting)
            {
                return false;
            }

            if (this.IsSafeToSave())
            {
                if (!this.isSaving)
                {
                    try
                    {
                        CoroutineHost.StartCoroutine(this.AutosaveCoroutine());

                        return true;
                    }

                    catch (Exception ex)
                    {
                        ModPlugin.Instance.LogMessage("Failed to execute save coroutine. Something went wrong.");
                        ModPlugin.Instance.LogMessage(ex.ToString());
                    }
                }

                else
                {
                    ErrorMessage.AddWarning("AutosaveInProgress".Translate());
                }
            }

#if DEBUG
            else
            {
                ModPlugin.Instance.LogMessage("IsSafeToSave returned false.");

            }
#endif

            return false;
        }

        // Monobehaviour.Awake(), called before Start()
        public void Awake()
        {
#if DEBUG
            ModPlugin.Instance.LogMessage($"AutosaveController.Awake() - Initial save trigger set to {this.nextSaveTriggerTime}");
#endif

            if (!ModPlugin.options.HardcoreMode)
            {
                this.latestAutosaveSlot = this.GetLatestAutosaveForSlot(SaveLoadManager.main.GetCurrentSlot());
            }

#if DEBUG
            ModPlugin.Instance.LogMessage($"AutosaveController.Awake() - Latest autosave for {SaveLoadManager.main.GetCurrentSlot()} set to {this.latestAutosaveSlot}");
#endif
        }

        // Monobehaviour.Start
        public void Start()
        {
            // Repeat the Tick method every second
            this.InvokeRepeating(nameof(AutosaveControllerBase.Tick), 1f, 1f);
        }

        public abstract void SetSlot(string newSlot);
    }
}
