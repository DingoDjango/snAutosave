using System;
using System.Reflection;
using CyclopsDockingMod.Fixers;
using HarmonyLib;

namespace SubnauticaAutosave_Compatibility
{
    // Mirrors CyclopsDocking-Continued's IngameMenu save hooks, but routes them to
    // SaveGameAsync (private iterator) so they fire on snAutosave's reflection path too.
    internal static class SaveHooks
    {
        private static MethodInfo _saveRoutes;
        private static FieldInfo _enableAutopilotFeature;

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

        private static void SaveGameAsync_Postfix()
        {
            SaveCyclopsData();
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

            try
            {
                harmony.Patch(original: saveGameAsync, postfix: new HarmonyMethod(typeof(SaveHooks), nameof(SaveGameAsync_Postfix)));
            }
            catch (Exception ex)
            {
                ModPlugin.LogError($"Patch IngameMenu.SaveGameAsync failed: {ex}");
            }
        }
    }
}
