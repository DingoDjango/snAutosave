using HarmonyLib;
using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UWE;

namespace SubnauticaAutosave
{
	public static class HarmonyPatches
	{
		private static AutosaveController GetController()
		{
			return Player.main?.GetComponent<AutosaveController>();
		}

		private static void Patch_Player_Awake_Postfix(Player __instance)
		{
			__instance.gameObject.AddComponent<AutosaveController>();
		}

		// WaitScreen.ReportStageDurations is called last when loading saved games
		private static void Patch_ReportStageDurations_Postfix()
		{
#if DEBUG
			ModPlugin.Instance.LogMessage("Main scene loaded, scheduling first autosave.");
#endif

			GetController()?.ScheduleAutosave(showMessage: false);
		}

		private static void Patch_SleepScreen_Stop_Postfix()
		{
			if (ModPlugin.options.AutosaveOnSleep)
			{
				// [Bed.cs] StopSleepScreen called only when sleep ends (ExitInUseMode); wake cinematic may still run
				CoroutineHost.StartCoroutine(AutosaveAfterWakeCinematic());
			}
		}

		private static IEnumerator AutosaveAfterWakeCinematic()
		{
			const float maxWaitSeconds = 10f;
			float waitedSeconds = 0f;

			do
			{
				yield return null;
				waitedSeconds += Time.deltaTime;
			} while (PlayerCinematicController.cinematicModeCount > 0 && waitedSeconds < maxWaitSeconds);

#if DEBUG
			ModPlugin.Instance.LogMessage("Player woke up. Executing save on sleep.");
#endif

			GetController()?.TryExecuteAutosave();
		}

		private static void Patch_Subroot_PlayerExited_Postfix()
		{
#if DEBUG
			ModPlugin.Instance.LogMessage("Player exited sub. Delaying autosave.");
#endif

			GetController()?.DelayAutosave();
		}

		private static bool Patch_ManualSaveGame_Prefix(IngameMenu __instance)
		{
			return !SnapshotTransaction.SaveInProgress &&
				!__instance.isQuitting &&
				!(GetController()?.IsAutosaving ?? false);
		}

		private static void Patch_ManualSaveGame_Postfix(bool __runOriginal)
		{
			if (__runOriginal && ModPlugin.options.DelaySaveOnManual)
			{
				GetController()?.ScheduleAutosave();
			}
		}

		// Passthrough return required so Harmony runs this after Nautilus's IEnumerator postfix.
		private static IEnumerator Patch_SaveGameAsync_Postfix(IEnumerator enumerator)
		{
			return SnapshotTransaction.RouteSave(enumerator);
		}

		private static IEnumerator Patch_QuitGameAsync_Postfix(IEnumerator enumerator)
		{
			return SnapshotTransaction.WaitForSaveBeforeQuit(enumerator);
		}

		private static bool Patch_SaveToDeepStorageAsync_Prefix(SaveLoadManager __instance, ref CoroutineTask<SaveLoadManager.SaveResult> __result)
		{
			__result = SnapshotTransaction.TryCommitSnapshot(__instance);
			return __result == null;
		}

		private static bool Patch_ReportSaveError_Prefix(SaveLoadManager.SaveResult saveResult, ref bool __result)
		{
			// Send save result to controller (vanilla doesn't store)
			AutosaveControllerBase.LastSaveResult = saveResult;

			if (saveResult.success) return true;

			AutosaveController controller = GetController();
			bool isAutosaving = controller?.IsAutosaving ?? false;
			if (!SnapshotTransaction.ErrorLogged)
			{
				ModPlugin.Instance.LogError($"{(isAutosaving ? "Autosave" : "Save")} failed ({saveResult.error}): {saveResult.errorMessage}");
			}

			if (controller?.RotatingSaveSlot == null) return true;

			// Vanilla's Retry button calls manual SaveGame, which would target main.
			string detail = string.IsNullOrEmpty(saveResult.errorMessage)
				? saveResult.error.ToString()
				: $"{saveResult.error}: {saveResult.errorMessage}";
			if (detail.Length > 160) detail = detail.Substring(0, 160) + "…";
			controller.ShowAutosaveWarningError(detail);
			__result = true;
			return false;
		}

		private static bool Patch_GetContainerNamesAsync_Prefix(UserStoragePC __instance, ref UserStorageUtils.QueryOperation __result)
		{
			if (SnapshotTransaction.SaveInProgress) return true;
			try
			{
				SnapshotTransaction.RecoverSlots(__instance);
				return true;
			}
			catch (Exception ex)
			{
				ModPlugin.Instance.LogError($"Save recovery failed: {ex}");
				__result = new UserStorageUtils.QueryOperation();
				__result.SetComplete(UserStorageUtils.GetResultForException(ex), ex.Message);
				return false;
			}
		}

		private static void Patch_LoadSlotsAsync_Prefix(List<string> containerNames)
		{
			containerNames?.Remove(SnapshotTransaction.TemporaryStagingFolder);
		}

		private static bool Patch_CreateSlotAsync_Prefix(ref CoroutineTask<SaveLoadManager.CreateResult> __result)
		{
			if (SnapshotTransaction.SaveInProgress) return true;
			
			try
			{
				SnapshotTransaction.RecoverSlots(PlatformUtils.main.GetUserStorage());
				return true;
			}
			catch (Exception ex)
			{
				ModPlugin.Instance.LogError($"Cannot create a slot while save recovery is unresolved: {ex}");
				TaskResult<SaveLoadManager.CreateResult> result = new TaskResult<SaveLoadManager.CreateResult>();
				result.Set(new SaveLoadManager.CreateResult(false, SaveLoadManager.ConvertResult(UserStorageUtils.GetResultForException(ex)), null));
				__result = new CoroutineTask<SaveLoadManager.CreateResult>(Array.Empty<object>().GetEnumerator(), result);
				return false;
			}
		}

		private static bool Patch_PrettifyDate_Prefix(ref string __result, long dateTicks)
		{
			if (ModPlugin.options.UseCustomDateFormat)
			{
				DateTime date = new DateTime(dateTicks);

				__result = Translation.GetCustomDateFormat(date);

				return false;
			}

			return true;
		}

		private static void Patch_UpdateLoadButtonState_Postfix(MainMenuLoadButton lb)
		{
			if (ModPlugin.options.ShowSaveNames && SaveLoadManager.main.GetGameInfo(lb.saveGame) != null)
			{
				string slotNamePrefix = string.Empty;

				if (lb.saveGame.Contains(AutosaveControllerBase.AutosaveSlotMarker))
				{
					slotNamePrefix = "[Auto] ";
				}

				lb.saveGameLengthText.text += "\n\n" + slotNamePrefix + lb.saveGame;
			}
		}

		internal static void InitializeHarmony()
		{
			try
			{
				Harmony harmony = new Harmony("Dingo.Harmony.SubnauticaAutosave");

				// Controller initialization
				harmony.Patch(original: AccessTools.Method(typeof(Player), nameof(Player.Awake)),
					postfix: new HarmonyMethod(typeof(HarmonyPatches), nameof(Patch_Player_Awake_Postfix)));

				// Schedule first autosave after save load completes
				harmony.Patch(original: AccessTools.Method(typeof(WaitScreen), nameof(WaitScreen.ReportStageDurations)),
					postfix: new HarmonyMethod(typeof(HarmonyPatches), nameof(Patch_ReportStageDurations_Postfix)));

				// Save on player sleep
				harmony.Patch(original: AccessTools.Method(typeof(uGUI_PlayerSleep), nameof(uGUI_PlayerSleep.StopSleepScreen)),
					postfix: new HarmonyMethod(typeof(HarmonyPatches), nameof(Patch_SleepScreen_Stop_Postfix)));

				// Delay autosave if player exited a vehicle
				harmony.Patch(original: AccessTools.Method(typeof(SubRoot), nameof(SubRoot.OnPlayerExited)),
					postfix: new HarmonyMethod(typeof(HarmonyPatches), nameof(Patch_Subroot_PlayerExited_Postfix)));

				// Block overlapping manual saves and reset timer when configured
				harmony.Patch(original: AccessTools.Method(typeof(IngameMenu), nameof(IngameMenu.SaveGame)),
					prefix: new HarmonyMethod(typeof(HarmonyPatches), nameof(Patch_ManualSaveGame_Prefix)),
					postfix: new HarmonyMethod(typeof(HarmonyPatches), nameof(Patch_ManualSaveGame_Postfix)));

				// Save routing and full-snapshot commit
				HarmonyMethod routeSave = new HarmonyMethod(typeof(HarmonyPatches), nameof(Patch_SaveGameAsync_Postfix))
				{
					after = new[] { "com.snmodding.nautilus" },
					priority = Priority.Last
				};
				harmony.Patch(original: AccessTools.Method(typeof(IngameMenu), "SaveGameAsync"), postfix: routeSave);
				HarmonyMethod waitForSave = new HarmonyMethod(typeof(HarmonyPatches), nameof(Patch_QuitGameAsync_Postfix))
				{
					after = new[] { "com.snmodding.nautilus" },
					priority = Priority.Last
				};
				harmony.Patch(original: AccessTools.Method(typeof(IngameMenu), nameof(IngameMenu.QuitGameAsync)), postfix: waitForSave);
				harmony.Patch(original: AccessTools.Method(typeof(SaveLoadManager), nameof(SaveLoadManager.SaveToDeepStorageAsync), Type.EmptyTypes),
					prefix: new HarmonyMethod(typeof(HarmonyPatches), nameof(Patch_SaveToDeepStorageAsync_Prefix)));

				// Surface vanilla save failures to the autosave controller
				harmony.Patch(original: AccessTools.Method(typeof(IngameMenu), "ReportSaveError"),
					prefix: new HarmonyMethod(typeof(HarmonyPatches), nameof(Patch_ReportSaveError_Prefix)));

				// Recover staging slots before container scan / slot create
				harmony.Patch(original: AccessTools.Method(typeof(UserStoragePC), nameof(UserStoragePC.GetContainerNamesAsync)),
					prefix: new HarmonyMethod(typeof(HarmonyPatches), nameof(Patch_GetContainerNamesAsync_Prefix)));
				harmony.Patch(original: AccessTools.Method(typeof(UserStoragePC), nameof(UserStoragePC.LoadSlotsAsync)),
					prefix: new HarmonyMethod(typeof(HarmonyPatches), nameof(Patch_LoadSlotsAsync_Prefix)));
				harmony.Patch(original: AccessTools.Method(typeof(SaveLoadManager), nameof(SaveLoadManager.CreateSlotAsync), Type.EmptyTypes),
					prefix: new HarmonyMethod(typeof(HarmonyPatches), nameof(Patch_CreateSlotAsync_Prefix)));

				// In the main menu, show user-defined save slot date format
				harmony.Patch(original: AccessTools.Method(typeof(Utils), nameof(Utils.PrettifyDate)),
					prefix: new HarmonyMethod(typeof(HarmonyPatches), nameof(Patch_PrettifyDate_Prefix)));

				// Show save names in menu panel
				harmony.Patch(original: AccessTools.Method(typeof(MainMenuLoadPanel), "UpdateLoadButtonState", new Type[] { typeof(MainMenuLoadButton) }),
					postfix: new HarmonyMethod(typeof(HarmonyPatches), nameof(Patch_UpdateLoadButtonState_Postfix)));

				SnapshotTransaction.SnapshotRoutingReady = SnapshotTransaction.AreReflectionMembersReady;
				if (!SnapshotTransaction.SnapshotRoutingReady)
				{
					ModPlugin.Instance.LogError("Snapshot routing disabled: required game reflection member was not found.");
				}
			}
			catch (Exception ex)
			{
				ModPlugin.Instance.LogError($"Harmony patch initialization FAILED: {ex}");
			}
		}
	}
}
