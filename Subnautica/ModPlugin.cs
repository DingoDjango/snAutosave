using BepInEx;
using Nautilus.Handlers;
using System.Collections;
using UnityEngine;

namespace SubnauticaAutosave
{
    [BepInPlugin(modGUID, modName, modVersion)]
    [BepInDependency("com.snmodding.nautilus")]
    public class ModPlugin : ModPluginBase
    {
        public const string modGUID = "Dingo.SN.SubnauticaAutosave";
        public const string modName = "Autosave";
        public const string modVersion = "3.2.8.3031";

        private Keybinds keyBinds;

#if DEBUG
        private IEnumerator UnbindBrackets()
        {
            while (!GameInput.IsInitialized)
            {
                yield return new WaitForEndOfFrame();
            }

            // Unbind vanilla "[" + "]" from secondary bindings
            GameInput.SetBinding(GameInput.Device.Keyboard, GameInput.Button.CycleNext, GameInput.BindingSet.Secondary, string.Empty);
            GameInput.SetBinding(GameInput.Device.Keyboard, GameInput.Button.CyclePrev, GameInput.BindingSet.Secondary, string.Empty);
        }
#endif

        private void Awake()
        {
            Instance = this;

            LanguageHandler.RegisterLocalizationFolder();

            keyBinds = new Keybinds();

            options = OptionsPanelHandler.RegisterModOptions<ModOptions>();
            
            HarmonyPatches.InitializeHarmony();

#if DEBUG
            StartCoroutine(UnbindBrackets());
#endif
        }

        private void Update()
        {
            if (!GameInput.IsInitialized)
            {
                return;
            }

            if (GameInput.GetButtonDown(keyBinds.Quicksave))
            {
                if ((SaveLoadManager.main?.isSaving ?? true) || FPSInputModule.current?.lastGroup != null)
                {
#if DEBUG
                    LogMessage("Quicksave skipped: save in progress, save unavailable, or UI input group active");
#endif
                }
                else
                {
                    IngameMenu.main?.SaveGame();
                }
            }

#if DEBUG
            if (GameInput.GetButtonDown(keyBinds.DebugAutosaveTrigger))
            {
                LogMessage("Pressed debug trigger key, executing autosave");

                Player.main?.GetComponent<AutosaveController>()?.TryExecuteAutosave();
            }
#endif
        }
    }
}
