using BepInEx;
using BepInEx.Logging;

namespace VoiceLib
{
    [BepInAutoPlugin]
    public partial class Plugin : BaseUnityPlugin
    {
        internal static ManualLogSource Log { get; private set; } = null!;

        private void Awake()
        {
            // BepInEx gives us a logger which we can use to log information.
            // See https://lethal.wiki/dev/fundamentals/logging
            Log = Logger;

            // BepInEx also gives us a config file for easy configuration.
            // See https://lethal.wiki/dev/intermediate/custom-configs

            // We can apply our hooks here.
            // See https://lethal.wiki/dev/fundamentals/patching-code

            // Log our awake here so we can see it in LogOutput.log file
            Log.LogInfo($"Plugin {Name} is loaded!");
        }
        public void log(string message)
        {
            Log.LogInfo(message);
        }
    }
}
