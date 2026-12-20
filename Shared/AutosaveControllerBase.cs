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
        private const float InitialSaveDelaySeconds = 900f;
        private const float FailureRetryDelaySeconds = 60f;
        private const string AutosaveSuffixFormat = "_auto{0:0000}";

        private static readonly MethodInfo SaveGameAsyncMethod = AccessTools.Method(typeof(IngameMenu), "SaveGameAsync");
        private static readonly MethodInfo GetAllowSavingMethod = AccessTools.Method(typeof(IngameMenu), "GetAllowSaving");

        // Permadeath wipes the main slot on death; rotating autosave slots would act as a revive loophole, so save in place.
        internal static bool IsPermadeath
        {
            get
            {
#if BELOWZERO
                return GameModeManager.GetOption<bool>(GameOption.PermanentDeath);
#else
                return GameModeUtils.IsPermadeath();
#endif
            }
        }

        // Blocks new autosave triggers while the error report popup is open.
        private bool awaitingConfirmation = false;
        private int latestAutosaveSlot = -1;
        private bool isSaving = false;
        private bool warningTriggered = false;
        private float nextSaveTriggerTime = Time.time + InitialSaveDelaySeconds;

        internal const string AutosaveSlotMarker = "_auto";

        // Set by IngameMenu.ReportSaveError patch, cleared before invoke, read after yield.
        internal static SaveLoadManager.SaveResult LastSaveResult { get; set; }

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

            // Builder menu open, ghost placing, or active build beam; menu closes on save → janky camera
            if (Builder.isPlacing || uGUI_BuilderMenu.IsOpen() ||
                (Inventory.main.GetHeldTool() is BuilderTool buildTool && buildTool.GetUsedToolThisFrame()))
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

        private IEnumerator AutosaveCoroutine()
        {
#if DEBUG
            ModPlugin.Instance.LogMessage($"AutosaveCoroutine beginning at {Time.time}.");
#endif

            bool useSeparateSlot = !ModPlugin.options.HardcoreMode && !IsPermadeath;
            if (SaveGameAsyncMethod == null || (useSeparateSlot && !SnapshotTransaction.SnapshotRoutingReady))
            {
                ModPlugin.Instance.LogError(SaveGameAsyncMethod == null
                    ? "Autosave cannot start: IngameMenu.SaveGameAsync was not found."
                    : "Autosave cannot switch slots: snapshot routing is unavailable.");
                this.ShowAutosaveWarningError(SaveGameAsyncMethod == null
                    ? "IngameMenu.SaveGameAsync was not found."
                    : "Snapshot routing unavailable.");
                this.DelayAutosave(FailureRetryDelaySeconds);
                yield break;
            }

            this.isSaving = true;
            int candidateSlot = -1;

            // Covers the pre-save window (GC, screenshot, menu close) + deep-storage IO, which vanilla Id.Save does not.
            FreezeTime.Begin(FreezeTime.Id.None);
            try
            {
                LastSaveResult = null;

                if (useSeparateSlot)
                {
                    string mainSlot = GetMainSlotName(SaveLoadManager.main.GetCurrentSlot());
                    candidateSlot = this.GetNextAutosaveSlotNumber();
                    this.RotatingSaveSlot = mainSlot + string.Format(AutosaveSuffixFormat, candidateSlot);
                }

                IEnumerator saveGameAsync = (IEnumerator)SaveGameAsyncMethod.Invoke(IngameMenu.main, null);
                yield return saveGameAsync;
            }
            finally
            {
                FreezeTime.End(FreezeTime.Id.None);
                this.RotatingSaveSlot = null;
                this.isSaving = false;
            }

            if (LastSaveResult == null)
            {
#if DEBUG
                ModPlugin.Instance.LogMessage("Autosave skipped: another save or load was in progress.");
#endif
                this.DelayAutosave();
            }
            else if (!LastSaveResult.success)
            {
                this.DelayAutosave(FailureRetryDelaySeconds);
                this.warningTriggered = false;
            }
            else
            {
                if (candidateSlot > 0)
                {
                    this.latestAutosaveSlot = candidateSlot;
                }

                this.ScheduleAutosave();
            }
        }

        // The OK button fires no delegate; watch the panel and clear the block on close.
        private IEnumerator WatchConfirmationClosed()
        {
            while (uGUI.main != null && uGUI.main.confirmation != null && uGUI.main.confirmation.isActiveAndEnabled)
            {
                yield return null;
            }

            awaitingConfirmation = false;
            FreezeTime.End(FreezeTime.Id.IngameMenu);
            ModPlugin.Instance.LogWarning("Autosave error report acknowledged.");
        }

        private static int GetAutosaveSlotNumberFromDir(string directoryName)
        {
            int markerIndex = directoryName.LastIndexOf(AutosaveSlotMarker, StringComparison.Ordinal);
            if (markerIndex < 0)
            {
                return -1;
            }

            string slotPart = directoryName.Substring(markerIndex + AutosaveSlotMarker.Length);
            if (int.TryParse(slotPart, out int slotNumber))
            {
                return slotNumber;
            }

#if DEBUG
            ModPlugin.Instance.LogMessage($"GetAutosaveSlotNumberFromDir could not parse {directoryName}");
#endif

            return -1;
        }

        private static int GetLatestAutosaveForSlot(string mainSaveSlot)
        {
            if (mainSaveSlot.Contains(AutosaveSlotMarker))
            {
                mainSaveSlot = GetMainSlotName(mainSaveSlot);
            }

            string savedGamesDir = SnapshotTransaction.GetSavedGamesDirPath(PlatformUtils.main?.GetUserStorage());
            if (string.IsNullOrEmpty(savedGamesDir) || !Directory.Exists(savedGamesDir))
            {
#if DEBUG
                ModPlugin.Instance.LogMessage($"savedGamesDir == {savedGamesDir}. Could not get save path.");
#endif
                return -1;
            }

            DirectoryInfo[] saveDirectories = new DirectoryInfo(savedGamesDir).GetDirectories(mainSaveSlot + "_auto*", SearchOption.TopDirectoryOnly);

#if DEBUG
            ModPlugin.Instance.LogMessage($"GetLatestAutosaveForSlot found {saveDirectories.Length} autosaves for {mainSaveSlot}");
#endif

            // Skip interrupted saves (no gameinfo.json)
            IEnumerable<DirectoryInfo> saveSlotsByLastModified = saveDirectories
                .Select(d => new { Dir = d, GameInfoPath = Path.Combine(d.FullName, "gameinfo.json") })
                .Where(x => File.Exists(x.GameInfoPath))
                .OrderByDescending(x => File.GetLastWriteTimeUtc(x.GameInfoPath))
                .Select(x => x.Dir);

            foreach (DirectoryInfo saveDir in saveSlotsByLastModified)
            {
                int autosaveSlotNumber = GetAutosaveSlotNumberFromDir(saveDir.Name);
                if (autosaveSlotNumber > 0 && autosaveSlotNumber <= ModPlugin.options.MaxSaveFiles)
                {
                    return autosaveSlotNumber;
                }
            }

            return -1;
        }

        private int GetNextAutosaveSlotNumber()
        {
            if (this.latestAutosaveSlot < 0 || this.latestAutosaveSlot >= ModPlugin.options.MaxSaveFiles)
            {
                return 1;
            }

            return this.latestAutosaveSlot + 1;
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

            if (!this.GetAllowSavingExtra())
            {
                return false;
            }

            float minHealthPercent = ModPlugin.options.MinimumPlayerHealthPercent;
            if (minHealthPercent > 0f && Player.main.liveMixin.GetHealthFraction() < minHealthPercent)
            {
#if DEBUG
                ModPlugin.Instance.LogMessage($"Did not save. Player health below {minHealthPercent}.");
#endif
                return false;
            }

            return true;
        }

        private void Tick()
        {
            if (!ModPlugin.options.AutosaveOnTimer)
            {
                return;
            }

            int priorWarningSeconds = ModPlugin.options.AutosaveWarningTime;
            if (ModPlugin.options.ShowSaveMessages && !this.warningTriggered && Time.time >= this.nextSaveTriggerTime - priorWarningSeconds)
            {
                int secondsRemaining = Mathf.Max(0, Mathf.CeilToInt(this.nextSaveTriggerTime - Time.time));
                ErrorMessage.AddWarning("AutosaveWarning".FormatTranslate(secondsRemaining));
                this.warningTriggered = true;
            }
            else if (!this.isSaving && Time.time >= this.nextSaveTriggerTime && !this.TryExecuteAutosave())
            {
#if DEBUG
                ModPlugin.Instance.LogMessage("Could not autosave on time. Delaying autosave.");
#endif
                this.DelayAutosave();
            }
        }

        private void Awake()
        {
#if DEBUG
            ModPlugin.Instance.LogMessage($"AutosaveController.Awake() - Initial save trigger set to {this.nextSaveTriggerTime}");
#endif

            // Keep the rotation valid even when Hardcore Mode is on, so toggling it back off resumes correctly.
            this.latestAutosaveSlot = GetLatestAutosaveForSlot(SaveLoadManager.main.GetCurrentSlot());

#if DEBUG
            ModPlugin.Instance.LogMessage($"AutosaveController.Awake() - Latest autosave for {SaveLoadManager.main.GetCurrentSlot()} set to {this.latestAutosaveSlot}");
#endif
        }

        private void Start()
        {
            this.InvokeRepeating(nameof(this.Tick), 1f, 1f);
        }

        internal static string GetMainSlotName(string currentSlot)
        {
            // Input:   slot0000_auto0001
            // Output:  slot0000
            return currentSlot.Split('_')[0];
        }

        // Quicksave hotkey gate: vanilla save checks plus UI input groups (vanilla GetAllowSaving does not check those).
        internal static bool CanQuickSaveNow()
        {
            if (GetAllowSavingMethod == null || IngameMenu.main == null)
            {
                return false;
            }

            if (!(bool)GetAllowSavingMethod.Invoke(IngameMenu.main, null))
            {
                return false;
            }

            return FPSInputModule.current?.lastGroup == null;
        }

        // Vanilla-style modal (mirrors IngameMenu.ReportSaveError)
        internal void ShowAutosaveWarningError(string detail = null)
        {
            if (awaitingConfirmation)
            {
                return;
            }

            awaitingConfirmation = true;
            FreezeTime.Begin(FreezeTime.Id.IngameMenu);
            string message = "AutosaveErrorReport".Translate();
            if (!string.IsNullOrEmpty(detail))
            {
                message += "\n\n" + detail;
            }

            // No callback => single OK button; vanilla shows Yes/No when a delegate is present.
            uGUI.main.confirmation.Show(message, null, null);
            CoroutineHost.StartCoroutine(this.WatchConfirmationClosed());

#if DEBUG
            ModPlugin.Instance.LogWarning("Autosave error report popup shown.");
#endif
        }

        internal void ScheduleAutosave(bool showMessage = true)
        {
            if (!ModPlugin.options.AutosaveOnTimer)
            {
                return;
            }

            int addedMinutes = ModPlugin.options.MinutesBetweenAutosaves;

#if DEBUG
            ModPlugin.Instance.LogMessage($"ScheduleAutosave() - previous trigger time == {this.nextSaveTriggerTime}");
#endif

            this.nextSaveTriggerTime = Time.time + (60 * addedMinutes);
            this.warningTriggered = false;

#if DEBUG
            ModPlugin.Instance.LogMessage($"ScheduleAutosave() - new trigger time == {this.nextSaveTriggerTime}");
#endif

            if (ModPlugin.options.ShowSaveMessages && showMessage)
            {
                ErrorMessage.AddWarning("AutosaveEnding".FormatTranslate(addedMinutes));
            }
        }

        internal void DelayAutosave(float addedSeconds = 5f)
        {
            this.nextSaveTriggerTime = Mathf.Max(this.nextSaveTriggerTime, Time.time + addedSeconds);
        }

        internal bool TryExecuteAutosave()
        {
            if (this.isSaving || awaitingConfirmation || SnapshotTransaction.SaveInProgress || SnapshotTransaction.QuitPending || IngameMenu.main == null || IngameMenu.main.isQuitting)
            {
                return false;
            }

            if (this.IsSafeToSave())
            {
                try
                {
                    CoroutineHost.StartCoroutine(this.AutosaveCoroutine());
                    return true;
                }
                catch (Exception ex)
                {
                    ModPlugin.Instance.LogError($"Failed to execute save coroutine: {ex}");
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

        public abstract void SetSlot(string newSlot);
    }
}
