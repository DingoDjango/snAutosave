using System;
using System.Collections;
using System.Reflection;
using CyclopsDockingMod.Fixers;
using HarmonyLib;

namespace SubnauticaAutosave_Compatibility
{
    // Mirrors CyclopsDocking-Continued's IngameMenu save hooks, but routes them to
    // SaveGameAsync (private iterator) so they fire on snAutosave's reflection path too.
    internal static class SaveHooks
    {
        private const string NautilusHarmonyId = "com.snmodding.nautilus";
        private const string AutosaveHarmonyPatchId = "Dingo.Harmony.SubnauticaAutosave";

        private static MethodInfo _saveRoutes;
        private static FieldInfo _enableAutopilotFeature;
        private static bool _lastSaveSucceeded;

        private static void SaveCyclopsData()
        {
            try
            {
                BaseFixer.SaveBaseParts();
                if ((bool?)_enableAutopilotFeature?.GetValue(null) == true)
                {
                    _saveRoutes?.Invoke(null, null);
                }
            }
            catch (Exception ex)
            {
                ModPlugin.LogError($"CyclopsDocking save failed: {ex}");
            }
        }

        private static void ReportSaveError_Prefix(SaveLoadManager.SaveResult saveResult)
        {
            _lastSaveSucceeded = saveResult.success;
        }

        // Runs after Nautilus and after deep-storage commit/swap, before snAutosave restores currentSlot.
        private static IEnumerator SaveGameAsync_Postfix(IEnumerator enumerator)
        {
            _lastSaveSucceeded = false;
            yield return enumerator;
            if (_lastSaveSucceeded)
            {
                SaveCyclopsData();
            }
        }

        internal static void Initialize()
        {
            try
            {
                Assembly asm = typeof(BaseFixer).Assembly;
                Type autoPilot = asm.GetType("CyclopsDockingMod.Routing.AutoPilot");
                Type configOptions = asm.GetType("CyclopsDockingMod.ConfigOptions");

                if (autoPilot != null)
                {
                    _saveRoutes = autoPilot.GetMethod("SaveRoutes", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                }

                if (configOptions != null)
                {
                    _enableAutopilotFeature = configOptions.GetField("EnableAutopilotFeature", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                }
            }
            catch (Exception ex)
            {
                ModPlugin.LogError($"SaveHooks init failed: {ex}");
            }
        }

        // Remove CyclopsDocking's postfixes from public methods that snAutosave bypasses.
        // Re-attached at SaveGameAsync (every save path).
        internal static void MoveCyclopsSaveHooks(Harmony compat, string cyclopsHarmonyId)
        {
            MethodInfo saveGame = AccessTools.Method(typeof(IngameMenu), nameof(IngameMenu.SaveGame));
            MethodInfo quitGame = AccessTools.Method(typeof(IngameMenu), nameof(IngameMenu.QuitGame));

            try
            {
                compat.Unpatch(saveGame, HarmonyPatchType.Postfix, cyclopsHarmonyId);
            }
            catch (Exception ex)
            {
                ModPlugin.LogError($"Unpatch IngameMenu.SaveGame failed: {ex}");
            }

            try
            {
                compat.Unpatch(quitGame, HarmonyPatchType.Postfix, cyclopsHarmonyId);
            }
            catch (Exception ex)
            {
                ModPlugin.LogError($"Unpatch IngameMenu.QuitGame failed: {ex}");
            }
        }

        // Manual patch entrypoints. Per .agents/Style.md harmony patching is manual.
        internal static void ApplyPatches(Harmony harmony)
        {
            MethodInfo saveGameAsync = AccessTools.Method(typeof(IngameMenu), "SaveGameAsync");
            MethodInfo reportSaveError = AccessTools.Method(typeof(IngameMenu), "ReportSaveError");

            try
            {
                HarmonyMethod saveGameAsyncPostfix = new HarmonyMethod(typeof(SaveHooks), nameof(SaveGameAsync_Postfix))
                {
                    after = new[] { NautilusHarmonyId },
                    before = new[] { AutosaveHarmonyPatchId }
                };
                HarmonyMethod reportSaveErrorPrefix = new HarmonyMethod(typeof(SaveHooks), nameof(ReportSaveError_Prefix))
                {
                    before = new[] { AutosaveHarmonyPatchId }
                };

                harmony.Patch(original: reportSaveError, prefix: reportSaveErrorPrefix);
                harmony.Patch(original: saveGameAsync, postfix: saveGameAsyncPostfix);
            }
            catch (Exception ex)
            {
                ModPlugin.LogError($"Patch IngameMenu save hooks failed: {ex}");
            }
        }
    }
}
