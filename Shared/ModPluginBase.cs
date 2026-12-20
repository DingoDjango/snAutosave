using BepInEx;
using UnityEngine;

namespace SubnauticaAutosave
{
    public abstract class ModPluginBase : BaseUnityPlugin
    {
        public const int MaxMinutesBetweenSaves = 600; // 10 hours should be enough
        public const int MaxSaveFiles = 99;

        public static ModPlugin Instance;

        public static ModOptions options;

        public void LogMessage(string message)
        {
            Debug.Log($"{ModPlugin.modName} :: {message}");
        }

        public void LogWarning(string warning)
        {
            Debug.LogWarning($"{ModPlugin.modName} :: {warning}");
        }

        public void LogError(string error)
        {
            Debug.LogError($"{ModPlugin.modName} :: {error}");
        }
    }
}
