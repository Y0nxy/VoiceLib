using BepInEx;
using BepInEx.Logging;
using UnityEngine;

namespace VoiceLibCore
{
    [BepInAutoPlugin]
    public partial class Plugin : BaseUnityPlugin
    {
        internal static ManualLogSource Log { get; private set; } = null!;

        private void Awake()
        {
            // BepInEx gives us a logger which we can use to log information.
            Log = Logger;

            VoiceListener.SetupConfig(Config);

            // One persistent listener object hooks Vosk into your microphone and into every
            // other player's voice; other mods register commands with VoiceLib.Add(...).
            GameObject listenerObject = new GameObject("VoiceLib Listener");
            listenerObject.AddComponent<VoiceListener>();
            DontDestroyOnLoad(listenerObject);

            // Log our awake here so we can see it in LogOutput.log file
            Log.LogInfo($"Plugin {Name} is loaded!");
            AddCommands();
        }
        static void AddCommands()
        {
            VoiceLib.Add("test", () => Notification("Test command executed!"));
        }
        public static void Notification(string message, string color = "FFFFFF", bool sound = false)
        {
            log("Notification: " + message);
            PlayerConnectionLog connectionLog = FindAnyObjectByType<PlayerConnectionLog>();
            if (connectionLog == null) return;
            string formattedMessage = $"<color=#{color}>{message}</color>";
            connectionLog.AddMessage(formattedMessage);
            if (connectionLog.sfxJoin != null && sound)
            {
                connectionLog.sfxJoin.Play(default(Vector3));
            }
        }
        public static void log(string message, bool isError = false)
        {
            if (isError)
                Log.LogError(message);
            else
                Log.LogInfo(message);
        }
    }
}