using HarmonyLib;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;

namespace SubnauticaAutosave
{
    internal static class SnapshotTransaction
    {
        private sealed class Snapshot
        {
            internal string Destination;
            internal bool AdvanceCutoff;
            internal bool Committed;
        }

        private const string TrashPrefix = "trash-";

        private static readonly FieldInfo LastSaveTimeField = AccessTools.Field(typeof(SaveLoadManager), "lastSaveTime");
        private static readonly FieldInfo AllowWritingFilesField = AccessTools.Field(typeof(SaveLoadManager), "allowWritingFiles");
        private static readonly MethodInfo SetIsSavingMethod = AccessTools.PropertySetter(typeof(SaveLoadManager), nameof(SaveLoadManager.isSaving));
        private static readonly FieldInfo GameInfoCacheField = AccessTools.Field(typeof(SaveLoadManager), "gameInfoCache");
        private static readonly FieldInfo SavePathField = AccessTools.Field(typeof(UserStoragePC), "savePath");
        private static readonly Regex SlotDirectoryRegex = new Regex(@"\Aslot[0-9]{4}(?:_auto[0-9]{4})?\z", RegexOptions.Compiled);

        private static Snapshot snapshot;

        internal const string TemporaryStagingFolder = ".autosave-staging";

        internal static bool SnapshotRoutingReady { get; set; }
        internal static bool SaveInProgress { get; private set; }
        internal static bool QuitPending { get; private set; }
        internal static bool ErrorLogged { get; private set; }

        internal static bool AreReflectionMembersReady =>
            LastSaveTimeField != null &&
            AllowWritingFilesField != null &&
            SetIsSavingMethod != null &&
            GameInfoCacheField != null &&
            SavePathField != null;

        private static IEnumerator CommitSnapshot(SaveLoadManager manager, Snapshot attempt, TaskResult<SaveLoadManager.SaveResult> result)
        {
            if (manager.isSaving || manager.isLoading)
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
                    string saveRoot = GetSavedGamesDirPath(storage);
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
            ErrorLogged = true;
            ModPlugin.Instance.LogError($"Full snapshot failed: {error}");
            result.Set(new SaveLoadManager.SaveResult(false, SaveLoadManager.ConvertResult(UserStorageUtils.GetResultForException(error)), error.Message, 0));
        }

        private static bool IsSlotDirectoryName(string name)
        {
            return !string.IsNullOrEmpty(name) && SlotDirectoryRegex.IsMatch(name);
        }

        private static string MoveToTrash(string transactionPath, string sourcePath)
        {
            string trashPath = Path.Combine(transactionPath, TrashPrefix + Guid.NewGuid().ToString("N"));
            Directory.Move(sourcePath, trashPath);
            return trashPath;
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

            DeleteBackupAsync(MoveToTrash(transactionPath, readyPath));
        }

        private static void PromoteSnapshot(string slotPath, string transactionPath, string stagingPath)
        {
            if (!File.Exists(Path.Combine(stagingPath, "gameinfo.json"))) throw new IOException("Staged snapshot has no gameinfo.json.");

            // Move the previous slot aside only during the swap; delete it asynchronously once the new snapshot is live.
            string backupPath = Path.Combine(transactionPath, "pending-backup");
            string priorBackup = Directory.Exists(backupPath) ? MoveToTrash(transactionPath, backupPath) : null;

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
                if (Directory.Exists(backupPath)) DeleteBackupAsync(MoveToTrash(transactionPath, backupPath));
                if (priorBackup != null) DeleteBackupAsync(priorBackup);
            }
            catch (Exception ex)
            {
                ModPlugin.Instance.LogError($"Failed to queue backup cleanup in {transactionPath}: {ex}");
            }
        }

        // Background delete of THIS cycle's backup only, off the main thread. Older backups never touched.
        private static void DeleteBackupAsync(string backupPath)
        {
            try
            {
                ThreadPool.QueueUserWorkItem(delegate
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

        internal static string GetSavedGamesDirPath(UserStorage storage)
        {
            return storage is UserStoragePC && SavePathField != null ? (string)SavePathField.GetValue(storage) : null;
        }

        internal static void RecoverSlots(UserStorage storage)
        {
            string saveRoot = GetSavedGamesDirPath(storage);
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
                (original as IDisposable)?.Dispose();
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
            if (rotatingSlot == null && !ModPlugin.options.HardcoreMode && !AutosaveControllerBase.IsPermadeath && controller != null &&
                IsSlotDirectoryName(originalSlot) && originalSlot.Contains(AutosaveControllerBase.AutosaveSlotMarker))
            {
                destination = AutosaveControllerBase.GetMainSlotName(originalSlot);
            }

            // Outside this coroutine the active slot is always the incremental baseline.
            Snapshot attempt = rotatingSlot != null || destination != originalSlot
                ? new Snapshot { Destination = destination, AdvanceCutoff = rotatingSlot == null || destination == originalSlot }
                : null;
            Dictionary<string, SaveLoadManager.GameInfo> cache = attempt == null ? null :
                GameInfoCacheField.GetValue(manager) as Dictionary<string, SaveLoadManager.GameInfo>;
            SaveLoadManager.GameInfo previousInfo = attempt == null ? null : manager.GetGameInfo(destination);
            SaveInProgress = true;
            ErrorLogged = false;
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
                    ErrorLogged = false;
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
    }
}
