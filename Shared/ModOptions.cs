using System;
using Nautilus.Extensions;
using Nautilus.Json;
using Nautilus.Options;
using Nautilus.Options.Attributes;
using UnityEngine;

namespace SubnauticaAutosave
{
    [Menu(ModPlugin.modName)]
    public class ModOptions : ConfigFile
    {
        // Option row GameObjects, refreshed each menu open.
        private static GameObject maxSaveFilesOptionObject;
        private static GameObject delaySaveOnManualOptionObject;
        private static GameObject minutesBetweenAutosavesOptionObject;
        private static GameObject customDateTimeFormatOptionObject;
        private static GameObject autosaveWarningTimeOptionObject;
#if BELOWZERO
        private static GameObject quicksaveKeyObject;
        private static KeyCode pendingQuicksaveKey;
        internal static bool hasPendingQuicksaveKey;
#endif

        /* General settings */
        [Toggle(null, LabelLanguageId = "HardcoreMode", TooltipLanguageId = "Tooltip_HardcoreMode")]
        [OnChange(nameof(OnHardcoreModeChanged))]
        public bool HardcoreMode = false;

        // Only shown when Hardcore Mode is disabled.
        [Slider(null, 1, ModPluginBase.MaxSaveFiles, DefaultValue = 3, Format = "{0:F0}", Step = 1, LabelLanguageId = "MaxSaveFiles", TooltipLanguageId = "Tooltip_MaxSaveFiles")]
        [OnGameObjectCreated(nameof(OnMaxSaveFilesOptionCreated))]
        public int MaxSaveFiles = 3;

        [Toggle(null, LabelLanguageId = "AutosaveOnTimer", TooltipLanguageId = "Tooltip_AutosaveOnTimer")]
        [OnChange(nameof(OnAutosaveOnTimerChanged))]
        public bool AutosaveOnTimer = true;

        // Only shown when timer autosave is enabled.
        [Toggle(null, LabelLanguageId = "DelaySaveOnManual", TooltipLanguageId = "Tooltip_DelaySaveOnManual")]
        [OnGameObjectCreated(nameof(OnDelaySaveOnManualOptionCreated))]
        public bool DelaySaveOnManual = false;

        // Only shown when timer autosave is enabled.
        [Slider(null, 1, ModPluginBase.MaxMinutesBetweenSaves, DefaultValue = 15, Format = "{0:F0}", Step = 1, LabelLanguageId = "MinutesBetweenAutosaves", TooltipLanguageId = "Tooltip_MinutesBetweenAutosaves")]
        [OnChange(nameof(OnMinutesBetweenAutosavesChanged))]
        [OnGameObjectCreated(nameof(OnMinutesBetweenAutosavesOptionCreated))]
        public int MinutesBetweenAutosaves = 15;

        [Toggle(null, LabelLanguageId = "AutosaveOnSleep", TooltipLanguageId = "Tooltip_AutosaveOnSleep")]
        public bool AutosaveOnSleep = true;

        /* Other settings */
        [Toggle(null, LabelLanguageId = "ShowSaveMessages", TooltipLanguageId = "Tooltip_ShowSaveMessages")]
        [OnChange(nameof(OnShowSaveMessagesChanged))]
        public bool ShowSaveMessages = true;

        // Only shown when ShowSaveMessages is enabled.
        [Slider(null, 5, 60, DefaultValue = 30, Format = "{0:F0}", Step = 1, LabelLanguageId = "AutosaveWarningTime", TooltipLanguageId = "Tooltip_AutosaveWarningTime")]
        [OnGameObjectCreated(nameof(OnAutosaveWarningTimeOptionCreated))]
        public int AutosaveWarningTime = 30;

        [Slider(null, 0f, 1f, DefaultValue = 0.25f, Format = "{0:P0}", Step = 0.05f, LabelLanguageId = "MinimumPlayerHealthPercent", TooltipLanguageId = "Tooltip_MinimumPlayerHealthPercent")]
        public float MinimumPlayerHealthPercent = 0.25f;

        [Toggle(null, LabelLanguageId = "SaveWhilePiloting", TooltipLanguageId = "Tooltip_SaveWhilePiloting")]
        public bool SaveWhilePiloting = false;

        [Toggle(null, LabelLanguageId = "ShowSaveNames", TooltipLanguageId = "Tooltip_ShowSaveNames")]
        public bool ShowSaveNames = true;

        [Toggle(null, LabelLanguageId = "UseCustomDateFormat", TooltipLanguageId = "Tooltip_UseCustomDateFormat")]
        [OnChange(nameof(OnUseCustomDateFormatChanged))]
        public bool UseCustomDateFormat = false;

        // Only shown when custom date format is enabled.
        [Choice(LabelLanguageId = "CustomDateTimeFormat", TooltipLanguageId = "Tooltip_CustomDateTimeFormat",
            Options = new[]
            {
                "DateTimeFormat_DMMMYYYY_24Hour",
                "DateTimeFormat_DMY_24Hour",
                "DateTimeFormat_YMD_24Hour",
                "DateTimeFormat_DMMMYYYY_12Hour",
                "DateTimeFormat_MDY_12Hour"
            })]
        [OnGameObjectCreated(nameof(OnCustomDateTimeFormatOptionCreated))]
        public DateTimeFormat CustomDateTimeFormat = DateTimeFormat.DMMMYYYY_24Hour;

#if BELOWZERO
        [Keybind(null, LabelLanguageId = "QuicksaveKey", TooltipLanguageId = "Tooltip_QuicksaveKey")]
        [OnGameObjectCreated(nameof(OnQuicksaveKeyOptionCreated))]
        [OnChange(nameof(OnQuicksaveKeyChanged))]
        public KeyCode QuicksaveKey = KeyCode.F9;
#endif

        private void OnHardcoreModeChanged(object sender, ToggleChangedEventArgs e)
        {
            ApplyVisibility();
        }

        private void OnAutosaveOnTimerChanged(object sender, ToggleChangedEventArgs e)
        {
            OnTimingChanged();
            ApplyVisibility();
        }

        private void OnMinutesBetweenAutosavesChanged(object sender, SliderChangedEventArgs e)
        {
            OnTimingChanged();
        }

        private void OnUseCustomDateFormatChanged(object sender, ToggleChangedEventArgs e)
        {
            ApplyVisibility();
        }

        private void OnMaxSaveFilesOptionCreated(GameObjectCreatedEventArgs e)
        {
            maxSaveFilesOptionObject = e.Value;
            ApplyVisibility();
        }

        private void OnDelaySaveOnManualOptionCreated(GameObjectCreatedEventArgs e)
        {
            delaySaveOnManualOptionObject = e.Value;
            ApplyVisibility();
        }

        private void OnMinutesBetweenAutosavesOptionCreated(GameObjectCreatedEventArgs e)
        {
            minutesBetweenAutosavesOptionObject = e.Value;
            ApplyVisibility();
        }

        private void OnCustomDateTimeFormatOptionCreated(GameObjectCreatedEventArgs e)
        {
            customDateTimeFormatOptionObject = e.Value;
            ApplyVisibility();
        }

        private void OnAutosaveWarningTimeOptionCreated(GameObjectCreatedEventArgs e)
        {
            autosaveWarningTimeOptionObject = e.Value;
            ApplyVisibility();
        }

#if BELOWZERO
        /* Temporary fix to refresh keybinding while in menu (would not update until menu re-open)
         * Submitted bug report to Nautilus */
        private void OnQuicksaveKeyOptionCreated(GameObjectCreatedEventArgs e)
        {
            quicksaveKeyObject = e.Value;
        }

        private void OnQuicksaveKeyChanged(object sender, KeybindChangedEventArgs e)
        {
            pendingQuicksaveKey = e.Value;
            hasPendingQuicksaveKey = true;
            ModPlugin.Instance.StartCoroutine(UpdateQuicksaveKeyDisplay());
        }

        private System.Collections.IEnumerator UpdateQuicksaveKeyDisplay()
        {
            yield return null; // Wait one frame for binding to update
            if (!hasPendingQuicksaveKey) yield break;
            hasPendingQuicksaveKey = false;
            if (quicksaveKeyObject == null) yield break;
            uGUI_Binding binding = quicksaveKeyObject.GetComponentInChildren<uGUI_Binding>();
            if (binding == null) yield break;
            string inputName = pendingQuicksaveKey.KeyCodeToString();
            string buttonName = GameInput.GetInputName(inputName);
            string displayText = uGUI.GetDisplayTextForBinding(buttonName);
            binding.currentText.text = displayText;
        }
#endif

        private void OnShowSaveMessagesChanged(object sender, ToggleChangedEventArgs e)
        {
            ApplyVisibility();
        }

        private void ApplyVisibility()
        {
            // Unity == null treats destroyed objects as null; ?. checks managed reference only
            if (maxSaveFilesOptionObject != null)
            {
                maxSaveFilesOptionObject.SetActive(!HardcoreMode);
            }
            if (delaySaveOnManualOptionObject != null)
            {
                delaySaveOnManualOptionObject.SetActive(AutosaveOnTimer);
            }
            if (minutesBetweenAutosavesOptionObject != null)
            {
                minutesBetweenAutosavesOptionObject.SetActive(AutosaveOnTimer);
            }
            if (customDateTimeFormatOptionObject != null)
            {
                customDateTimeFormatOptionObject.SetActive(UseCustomDateFormat);
            }
            if (autosaveWarningTimeOptionObject != null)
            {
                autosaveWarningTimeOptionObject.SetActive(AutosaveOnTimer && ShowSaveMessages);
            }
        }

        private void OnTimingChanged()
        {
#if DEBUG
            ModPlugin.Instance.LogMessage("Settings changed, trying to reschedule autosave.");
#endif

            Player.main?.GetComponent<AutosaveController>()?.ScheduleAutosave(settingsChanged: true, showMessage: false);
        }
    }
}
