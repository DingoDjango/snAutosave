using HarmonyLib;
using System;
using System.Collections;
using System.Reflection;
using UnityEngine;
using UWE;

namespace SubnauticaAutosave
{
	public static class HarmonyPatches
	{
		private static bool Patch_ReportSaveError_Prefix(SaveLoadManager.SaveResult saveResult, ref bool __result)
		{
			// Send save result to controller (vanilla doesn't store)
			AutosaveControllerBase.lastSaveResult = saveResult;
			AutosaveController controller = Player.main?.GetComponent<AutosaveController>();
			if (saveResult.success || controller?.RotatingSaveSlot == null) return true;

			// Vanilla's Retry button calls manual SaveGame, which would target main.
			controller.ShowAutosaveWarningError();
			__result = true;
			return false;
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

		private static bool Patch_ManualSaveGame_Prefix()
		{
			return !AutosaveControllerBase.SaveInProgress && !(IngameMenu.main?.isQuitting ?? false) &&
				!(Player.main?.GetComponent<AutosaveController>()?.IsAutosaving ?? false);
		}

		private static void Patch_SaveGameAsync_Postfix(ref IEnumerator __result)
		{
			__result = AutosaveControllerBase.RouteSave(__result);
		}

		private static void Patch_QuitGameAsync_Postfix(ref IEnumerator __result)
		{
			__result = AutosaveControllerBase.WaitForSaveBeforeQuit(__result);
		}

		private static bool Patch_SaveToDeepStorageAsync_Prefix(SaveLoadManager __instance, ref CoroutineTask<SaveLoadManager.SaveResult> __result)
		{
			__result = AutosaveControllerBase.TryCommitSnapshot(__instance);
			return __result == null;
		}

		private static bool Patch_GetContainerNamesAsync_Prefix(UserStoragePC __instance, ref UserStorageUtils.QueryOperation __result)
		{
			if (AutosaveControllerBase.SaveInProgress) return true;
			try
			{
				AutosaveControllerBase.RecoverSlots(__instance);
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

		private static bool Patch_CreateSlotAsync_Prefix(ref CoroutineTask<SaveLoadManager.CreateResult> __result)
		{
			try
			{
				AutosaveControllerBase.RecoverSlots(PlatformUtils.main.GetUserStorage());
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

		private static void Patch_ManualSaveGame_Postfix()
		{
			AutosaveController controller = Player.main?.GetComponent<AutosaveController>();

			if (controller != null)
			{
				if (ModPlugin.options.DelaySaveOnManual)
				{
					controller.ScheduleAutosave();
				}
			}
		}

		private static void Patch_UpdateLoadButtonState_Postfix(MainMenuLoadButton lb)
		{
			if (ModPlugin.options.ShowSaveNames && SaveLoadManager.main.GetGameInfo(lb.saveGame) != null)
			{
				string slotNamePrefix = string.Empty;

				if (lb.saveGame.Contains("auto"))
				{
					slotNamePrefix = "[Auto] ";
				}

				lb.saveGameLengthText.text += "\n\n" + slotNamePrefix + lb.saveGame;
			}
		}

		private static void Patch_Player_Awake_Postfix(Player __instance)
		{
			__instance.gameObject.AddComponent<AutosaveController>();
		}

		private static void Patch_ReportStageDurations_Postfix()
		{
#if DEBUG
			ModPlugin.Instance.LogMessage("Main scene loading, scheduling first autosave.");
#endif

			Player.main?.GetComponent<AutosaveController>()?.ScheduleAutosave(showMessage: false);
		}

		private static void Patch_SleepScreen_Stop_Postfix()
		{
			if (ModPlugin.options.AutosaveOnSleep)
			{
				/* [Bed.cs] StopSleepScreen called only when sleep ends (ExitInUseMode); wake cinematic may still run */
				CoroutineHost.StartCoroutine(AutosaveAfterWakeCinematic());
			}
		}

		private static IEnumerator AutosaveAfterWakeCinematic()
		{
			const float maxWaitSeconds = 10f;
			float waited = 0f;

			do
			{
				yield return null;
				waited += Time.deltaTime;
			} while (PlayerCinematicController.cinematicModeCount > 0 && waited < maxWaitSeconds);

#if DEBUG
			ModPlugin.Instance.LogMessage("Player woke up. Executing save on sleep.");
#endif

			Player.main?.GetComponent<AutosaveController>()?.TryExecuteAutosave();
		}

		private static void Patch_Subroot_PlayerExited_Postfix()
		{
#if DEBUG
			ModPlugin.Instance.LogMessage("Player entered or exited sub. Delaying autosave.");
#endif

			Player.main?.GetComponent<AutosaveController>()?.DelayAutosave();
		}

#if DEBUG
		private static void Patch_CopyFilesToContainerAsyncImpl_Postfix(object owner, object state)
		{
			try
			{
				// CopyFilesToContainerWrapper passed via state (ioThread.Enqueue(delegate, this, wrapper)); operation field on base Wrapper
				UserStorageUtils.AsyncOperation operation = FindWrapperOperation(state) ?? FindWrapperOperation(owner);

				if (operation != null && operation.result != UserStorageUtils.Result.Success)
				{
					ModPlugin.Instance.LogWarning($"CopyFilesToContainerAsyncImpl failed: {operation.result} - {operation.errorMessage}");
				}
			}
			catch (Exception ex)
			{
				ModPlugin.Instance.LogError($"CopyFilesToContainerAsyncImpl patch error: {ex}");
			}
		}

		private static UserStorageUtils.AsyncOperation FindWrapperOperation(object wrapper)
		{
			if (wrapper == null)
			{
				return null;
			}

			for (Type type = wrapper.GetType(); type != null; type = type.BaseType)
			{
				FieldInfo field = type.GetField("operation", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);

				if (field != null && field.FieldType == typeof(UserStorageUtils.AsyncOperation))
				{
					return (UserStorageUtils.AsyncOperation)field.GetValue(wrapper);
				}
			}

			return null;
		}
#endif

        internal static void InitializeHarmony()
		{
			try
			{
				Harmony harmony = new Harmony("Dingo.Harmony.SubnauticaAutosave");

				harmony.Patch(original: AccessTools.Method(typeof(SaveLoadManager), nameof(SaveLoadManager.CreateSlotAsync), Type.EmptyTypes),
					prefix: new HarmonyMethod(typeof(HarmonyPatches), nameof(Patch_CreateSlotAsync_Prefix)));

		/* In the main menu, show user-defined save slot date format */
				// Patch: Utils.PrettifyDate
				harmony.Patch(original: AccessTools.Method(typeof(Utils), nameof(Utils.PrettifyDate)),
					prefix: new HarmonyMethod(typeof(HarmonyPatches), nameof(HarmonyPatches.Patch_PrettifyDate_Prefix)));

				HarmonyMethod routeSave = new HarmonyMethod(typeof(HarmonyPatches), nameof(Patch_SaveGameAsync_Postfix));
				routeSave.after = new[] { "com.snmodding.nautilus" };
				harmony.Patch(original: AccessTools.Method(typeof(IngameMenu), "SaveGameAsync"), postfix: routeSave);
				HarmonyMethod waitForSave = new HarmonyMethod(typeof(HarmonyPatches), nameof(Patch_QuitGameAsync_Postfix));
				waitForSave.after = routeSave.after;
				harmony.Patch(original: AccessTools.Method(typeof(IngameMenu), nameof(IngameMenu.QuitGameAsync)), postfix: waitForSave);
				harmony.Patch(original: AccessTools.Method(typeof(SaveLoadManager), nameof(SaveLoadManager.SaveToDeepStorageAsync), Type.EmptyTypes),
					prefix: new HarmonyMethod(typeof(HarmonyPatches), nameof(Patch_SaveToDeepStorageAsync_Prefix)));
				harmony.Patch(original: AccessTools.Method(typeof(UserStoragePC), nameof(UserStoragePC.GetContainerNamesAsync)),
					prefix: new HarmonyMethod(typeof(HarmonyPatches), nameof(Patch_GetContainerNamesAsync_Prefix)));
				AutosaveControllerBase.SnapshotRoutingReady = true;

				/* Block overlapping manual saves and reset the timer when configured. */
				// Patch: IngameMenu.SaveGame
				harmony.Patch(original: AccessTools.Method(typeof(IngameMenu), nameof(IngameMenu.SaveGame)),
							  prefix: new HarmonyMethod(typeof(HarmonyPatches), nameof(HarmonyPatches.Patch_ManualSaveGame_Prefix)),
							  postfix: new HarmonyMethod(typeof(HarmonyPatches), nameof(HarmonyPatches.Patch_ManualSaveGame_Postfix)));

				/* Show save names in menu panel */
				// Patch: MainMenuLoadPanel.UpdateLoadButtonState(MainMenuLoadButton lb)
				harmony.Patch(original: AccessTools.Method(typeof(MainMenuLoadPanel), "UpdateLoadButtonState", new System.Type[] { typeof(MainMenuLoadButton) }),
							  postfix: new HarmonyMethod(typeof(HarmonyPatches), nameof(HarmonyPatches.Patch_UpdateLoadButtonState_Postfix)));

				/* Autosave Controller initialization */
				// Patch: Player.Awake
				harmony.Patch(original: AccessTools.Method(typeof(Player), nameof(Player.Awake)),
							  postfix: new HarmonyMethod(typeof(HarmonyPatches), nameof(HarmonyPatches.Patch_Player_Awake_Postfix)));
				// Patch: WaitScreen.ReportStageDurations, called last when loading saved games
				harmony.Patch(original: AccessTools.Method(typeof(WaitScreen), nameof(WaitScreen.ReportStageDurations)),
							  postfix: new HarmonyMethod(typeof(HarmonyPatches), nameof(HarmonyPatches.Patch_ReportStageDurations_Postfix)));

				/* Save on player sleep */
				// Patch: uGUI_PlayerSleep.StopSleepScreen
				harmony.Patch(original: AccessTools.Method(typeof(uGUI_PlayerSleep), nameof(uGUI_PlayerSleep.StopSleepScreen)),
							  postfix: new HarmonyMethod(typeof(HarmonyPatches), nameof(HarmonyPatches.Patch_SleepScreen_Stop_Postfix)));

				/* Delay autosave if player exited a vehicle */
				// Patch: SubRoot.OnPlayerExited
				harmony.Patch(original: AccessTools.Method(typeof(SubRoot), nameof(SubRoot.OnPlayerExited)),
							  postfix: new HarmonyMethod(typeof(HarmonyPatches), nameof(HarmonyPatches.Patch_Subroot_PlayerExited_Postfix)));

#if DEBUG
				/* Log vanilla copy failures instead of silent catch */
				// Patch: UserStoragePC.CopyFilesToContainerAsyncImpl
				harmony.Patch(original: AccessTools.Method(typeof(UserStoragePC), "CopyFilesToContainerAsyncImpl"),
							  postfix: new HarmonyMethod(typeof(HarmonyPatches), nameof(HarmonyPatches.Patch_CopyFilesToContainerAsyncImpl_Postfix)));
#endif

				/* Surface vanilla save failures to the autosave controller (backup keep + error flag) */
				// Patch: IngameMenu.ReportSaveError
				harmony.Patch(original: AccessTools.Method(typeof(IngameMenu), "ReportSaveError"),
							  prefix: new HarmonyMethod(typeof(HarmonyPatches), nameof(HarmonyPatches.Patch_ReportSaveError_Prefix)));
			}
			catch (Exception ex)
			{
				ModPlugin.Instance.LogError($"Harmony patch initialization FAILED: {ex}");
			}
		}
	}
}
