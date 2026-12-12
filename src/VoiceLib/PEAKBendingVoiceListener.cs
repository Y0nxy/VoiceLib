using BepInEx;
using BepInEx.Configuration;
using Photon.Pun;
using Photon.Voice;
using Photon.Voice.Unity;
using pworld.Scripts;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.SceneManagement;
using Vosk;

namespace PEAKBending.Voice
{
    public class PEAKBendingVoiceListener : MonoBehaviour
    {
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Ansi)]
        private static extern IntPtr LoadLibrary(string lpFileName);

        public static ConfigEntry<bool>? EnableMyVoice;
        public static ConfigEntry<bool>? EnableOtherVoices;
        public static ConfigEntry<bool> EnableWave = null!;
        public static ConfigEntry<bool> EnableEarth = null!;
        public static ConfigEntry<bool> EnableFire = null!;
        public static ConfigEntry<bool> EnableAirGrab = null!;

        public static ConfigEntry<float> VoiceCommandMinInterval = null!;

        private static Model? voskModel;

        // Bending state now lives with the commands that use it (VoiceCommands), so the
        // command bodies and the per-frame loops below share one source of truth.
        private static HashSet<int> playersHoldingWall => PEAKVoiceCommands.PlayersHoldingWall;
        private static HashSet<int> playersGliding => PEAKVoiceCommands.PlayersGliding;
        private static Dictionary<int, float> glideDeltaAccumulators => PEAKVoiceCommands.GlideDeltaAccumulators;

        private Dictionary<int, VoiceRecognizer> activeRecognizers = new Dictionary<int, VoiceRecognizer>();
        private Dictionary<int, Action<string>> activeVoiceCallbacks = new Dictionary<int, Action<string>>();

        // Own microphone: the exact LocalVoice we hooked. PEAK restarts the Recorder shortly after spawning
        // (it sets your chosen microphone device), which creates a NEW LocalVoice. The old code remembered
        // only "hooked yes/no", so after that restart your own voice was never heard again.
        private LocalVoice? hookedLocalVoice;
        private IDisposable? localProcessor;
        private int hookedLocalActor = int.MinValue;

        // Other players: the one hook per player, on the AudioSource of that player's Speaker.
        private Dictionary<int, RemoteAudioFilterHook> remoteHooks = new Dictionary<int, RemoteAudioFilterHook>();

        private static ConcurrentQueue<Action> mainThreadExecutionQueue = new ConcurrentQueue<Action>();
        private static FieldInfo? recorderVoiceField;
        private static List<IntPtr> pinnedNativeHandles = new List<IntPtr>();
        private static bool nativeLibrariesLoaded = false;

        private static PEAKBendingVoiceListener? instance;

        public static void SetupConfig(ConfigFile config)
        {
            EnableMyVoice = config.Bind("Voice Bending", "Enable My Voice", true, "When true, your own spoken words will trigger bending spells.");
            EnableOtherVoices = config.Bind("Voice Bending", "Enable Other Players", true, "When true, words spoken by other players will trigger bending spells on your machine.");
            EnableWave = config.Bind("Voice Bending", "Enable Wave Attack", true, "When true, saying 'wave' will trigger a water wave attack. Disable if you want to roleplay as a non-waterbender or avoid accidental triggers.");
            EnableEarth = config.Bind("Voice Bending", "Enable Earthbending", true, "When true, saying 'wall', 'push', 'hold', 'rotate', or 'stop' will trigger various earth wall abilities. Disable if you want to roleplay as a non-earthbender or avoid accidental triggers.");
            EnableFire = config.Bind("Voice Bending", "Enable Firebending", true, "When true, saying 'fireball' will trigger the fire ability. Disable if you want to roleplay as a non-firebender or avoid accidental triggers.");
            EnableAirGrab = config.Bind("Voice Bending", "Enable Air Grab", true, "When true, saying 'glide' will trigger the air grab ability. Disable if you want to roleplay as a non-airbender or avoid accidental triggers.");

            VoiceCommandMinInterval = config.Bind("Voice Bending", "Continuous Command Cooldown", 0.4f, "Minimum real-time buffer delay (in seconds) between toggle switches like 'close', 'glide', or 'hold' to prevent duplicate local processing loops.");

            // The framework's default throttle for commands marked .Continuous().
            VoiceCommands.DefaultContinuousInterval = VoiceCommandMinInterval.Value;
            VoiceCommandMinInterval.SettingChanged += (s, e) => VoiceCommands.DefaultContinuousInterval = VoiceCommandMinInterval.Value;

            // Subscribe to configuration changes
            EnableEarth.SettingChanged += OnEarthbendingConfigChanged;
            EnableAirGrab.SettingChanged += OnAirGrabConfigChanged;
        }

        private static void OnEarthbendingConfigChanged(object sender, EventArgs e)
        {
            if (!EnableEarth.Value && playersHoldingWall.Count > 0)
            {
                // BepInEx configuration events can trigger on background threads; queue it safely to the main thread
                mainThreadExecutionQueue.Enqueue(() =>
                {
                    if (instance == null) return;
                    var earthComp = instance.gameObject.GetComponent<EarthWall>();
                    if (earthComp != null)
                    {
                        Plugin.Log.LogInfo("[Config Callback] Earthbending disabled via configuration. Purging active structures.");
                        earthComp.DeSpawnAll();
                        foreach (int actorNum in playersHoldingWall)
                        {
                            Character? targetPlayer = instance.FindCharacterByActorNumber(actorNum);
                            if (targetPlayer != null) earthComp.ReleaseWall(targetPlayer);
                        }
                    }
                    playersHoldingWall.Clear();
                });
            }
        }

        private static void OnAirGrabConfigChanged(object sender, EventArgs e)
        {
            if (!EnableAirGrab.Value && playersGliding.Count > 0)
            {
                mainThreadExecutionQueue.Enqueue(() =>
                {
                    if (instance == null) return;
                    Plugin.Log.LogInfo("[Config Callback] Air Grabbing disabled via configuration. Resetting tracks.");
                    var airComp = instance.gameObject.GetComponent<AirGrab>();
                    foreach (int actorNum in playersGliding)
                    {
                        Character? targetPlayer = instance.FindCharacterByActorNumber(actorNum);
                        if (targetPlayer != null) airComp?.ResetCharacterTimer(targetPlayer);
                    }
                    playersGliding.Clear();
                    glideDeltaAccumulators.Clear();
                });
            }
        }

        void Awake()
        {
            instance = this;
            DontDestroyOnLoad(gameObject);
            PEAKVoiceCommands.Install();   // phrase -> method table, also feeds the Vosk grammar
            recorderVoiceField = typeof(Recorder).GetField("voice", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (recorderVoiceField == null) Plugin.Log.LogError("[PEAKBending] Recorder.voice not found - your own voice cannot be heard.");

            // Look next to our own DLL first (works for any install folder name), then the Thunderstore name.
            string modFolder = FindModFolder();
            string modelPath = Path.Combine(modFolder, "vosk-model");

            if (!Directory.Exists(modelPath))
            {
                Plugin.Log.LogError($"[Vosk] Missing language model layout at: {modelPath}");
                return;
            }

            try
            {
                if ((Application.platform == RuntimePlatform.WindowsPlayer || Application.platform == RuntimePlatform.WindowsEditor) && !nativeLibrariesLoaded)
                {
                    string[] dependencies = { "libwinpthread-1.dll", "libgcc_s_seh-1.dll", "libstdc++-6.dll", "libvosk.dll" };
                    foreach (var dll in dependencies)
                    {
                        string fullPath = Path.Combine(modFolder, dll);
                        if (File.Exists(fullPath))
                        {
                            IntPtr ptr = LoadLibrary(fullPath);
                            if (ptr != IntPtr.Zero) pinnedNativeHandles.Add(ptr);
                            else Plugin.Log.LogError($"[Vosk] Could not load {dll} (Windows error {Marshal.GetLastWin32Error()}).");
                        }
                        else Plugin.Log.LogWarning($"[Vosk] {dll} not found in {modFolder}.");
                    }
                    nativeLibrariesLoaded = true;
                }
                if (voskModel == null) voskModel = new Model(modelPath);
                Plugin.Log.LogInfo($"[PEAKBending] Native audio elements tied successfully (model: {modelPath}).");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[Vosk Error] Failed bootstrapping components: {ex.Message}");
                return;
            }
            InvokeRepeating(nameof(UpdateVoiceInterceptorPipeline), 0.5f, 0.15f);
        }

        private static string FindModFolder()
        {
            try
            {
                string? ownFolder = Path.GetDirectoryName(typeof(PEAKBendingVoiceListener).Assembly.Location);
                if (!string.IsNullOrEmpty(ownFolder) && Directory.Exists(Path.Combine(ownFolder, "vosk-model")))
                    return ownFolder!;
            }
            catch { }
            return Path.Combine(Paths.PluginPath, "YonDev-PEAKBending");
        }

        private void OnEnable() { SceneManager.sceneLoaded += OnSceneLoaded; }
        private void OnDisable() { SceneManager.sceneLoaded -= OnSceneLoaded; }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            Plugin.Log.LogInfo($"[Pipeline] Map loaded: {scene.name}. Automating structural state reset.");
            List<int> currentIDs = new List<int>(activeRecognizers.Keys);
            foreach (int id in currentIDs) CleanUpActorVoice(id);
            ReleaseLocalHook();
            activeRecognizers.Clear();
            activeVoiceCallbacks.Clear();
            remoteHooks.Clear();
            playersHoldingWall.Clear();
            playersGliding.Clear();
            VoiceCommandRunner.ResetHistory();
            glideDeltaAccumulators.Clear();
        }

        void Update()
        {
            while (mainThreadExecutionQueue.TryDequeue(out var spellAction))
            {
                try { spellAction?.Invoke(); }
                catch (Exception ex) { Plugin.Log.LogError($"[Main Thread Dispatcher Error]: {ex.Message}"); }
            }

            // Process loop logic if structural settings are active
            if (EnableEarth.Value && playersHoldingWall.Count > 0)
            {
                var earthComp = gameObject.GetComponent<EarthWall>();
                foreach (int actorNum in playersHoldingWall)
                {
                    Character? remotePlayer = FindCharacterByActorNumber(actorNum);
                    if (remotePlayer != null && !remotePlayer.data.dead) earthComp?.ProcessHoldInput(remotePlayer);
                }
            }

            if (EnableAirGrab.Value && playersGliding.Count > 0)
            {
                var airComp = gameObject.GetComponent<AirGrab>();
                float rateLimit = PEAKBending.AirGrabRate.Value;

                foreach (int actorNum in playersGliding)
                {
                    Character? playerCharacter = FindCharacterByActorNumber(actorNum);
                    if (playerCharacter != null && !playerCharacter.data.dead)
                    {
                        if (playerCharacter.data.isReaching)
                        {
                            if (!glideDeltaAccumulators.TryGetValue(actorNum, out float accumulatedTime))
                            {
                                accumulatedTime = 0f;
                            }

                            accumulatedTime += Time.deltaTime;

                            if (accumulatedTime >= rateLimit)
                            {
                                airComp?.ProcessContinuousGlide(playerCharacter, rateLimit, rateLimit);
                                accumulatedTime %= rateLimit;
                            }

                            glideDeltaAccumulators[actorNum] = accumulatedTime;
                        }
                        else
                        {
                            airComp?.ResetCharacterTimer(playerCharacter);
                            glideDeltaAccumulators.Remove(actorNum);
                        }
                    }
                }
            }
        }

        private void UpdateVoiceInterceptorPipeline()
        {
            if (voskModel == null) return;
            int myActorNum = PhotonNetwork.LocalPlayer?.ActorNumber ?? 0;

            UpdateLocalHook(myActorNum);

            bool otherVoicesEnabled = EnableOtherVoices?.Value ?? true;
            if (otherVoicesEnabled)
            {
                UpdateRemoteHooks();
            }
            else
            {
                List<int> currentActiveKeys = new List<int>(activeRecognizers.Keys);
                foreach (int id in currentActiveKeys) { if (id != hookedLocalActor) CleanUpActorVoice(id); }
            }

            // Players who left. Without a room there is nothing to compare against, so nothing is dropped
            // (the old code then dropped everyone, every 0.15 s).
            if (PhotonNetwork.CurrentRoom != null)
            {
                List<int> dropped = new List<int>();
                foreach (var key in activeRecognizers.Keys)
                {
                    if (key == hookedLocalActor) continue;
                    if (!PhotonNetwork.CurrentRoom.Players.ContainsKey(key)) dropped.Add(key);
                }
                foreach (int id in dropped) CleanUpActorVoice(id);
            }
        }

        private void UpdateLocalHook(int myActorNum)
        {
            bool myVoiceEnabled = EnableMyVoice?.Value ?? true;

            // Only the Recorder of OUR character (the game finds it the same way).
            Recorder? rec = Character.localCharacter != null ? Character.localCharacter.GetComponentInChildren<Recorder>() : null;
            LocalVoice? currentVoice = null;
            if (rec != null && rec.RecordingEnabled && recorderVoiceField != null)
                currentVoice = recorderVoiceField.GetValue(rec) as LocalVoice;

            // The dummy voice (not recording yet) is neither of these two types.
            var floatVoice = currentVoice as LocalVoiceAudio<float>;
            var shortVoice = currentVoice as LocalVoiceAudio<short>;
            LocalVoice? usableVoice = (LocalVoice?)floatVoice ?? shortVoice;

            if (!myVoiceEnabled || usableVoice == null)
            {
                if (hookedLocalVoice != null) ReleaseLocalHook();
                return;
            }

            // Still hooked into the same, live voice under the same actor number: nothing to do.
            if (ReferenceEquals(hookedLocalVoice, usableVoice) && hookedLocalActor == myActorNum) return;

            ReleaseLocalHook();
            if (activeRecognizers.ContainsKey(myActorNum)) CleanUpActorVoice(myActorNum);

            int sampleRate = usableVoice.Info.SamplingRate;
            int channels = usableVoice.Info.Channels;
            var recognizer = new VoiceRecognizer(voskModel!, $"from you (#{myActorNum})");

            int actor = myActorNum;
            Action<string> phraseHandler = (phrase) => { mainThreadExecutionQueue.Enqueue(() => ExecuteValidatedPhrase(actor, phrase)); };
            activeVoiceCallbacks[actor] = phraseHandler;
            recognizer.OnPhraseRecognized += phraseHandler;
            recognizer.Start();

            if (floatVoice != null)
            {
                var processor = new VoiceProcessor(recognizer, sampleRate, channels);
                floatVoice.AddPostProcessor(processor);
                localProcessor = processor;
            }
            else
            {
                var processor = new VoiceProcessorShort(recognizer, sampleRate, channels);
                shortVoice!.AddPostProcessor(processor);
                localProcessor = processor;
            }

            activeRecognizers[actor] = recognizer;
            hookedLocalVoice = usableVoice;
            hookedLocalActor = actor;
            Plugin.Log.LogInfo($"[Pipeline] Injected tracking for outbound user: #{actor} ({sampleRate} Hz, {channels} ch, {(floatVoice != null ? "float" : "short")})");
        }

        // Takes our processor back out of the voice (the old code never did, so every re-hook stacked
        // one more processor on the same voice) and disposes the recognizer.
        private void ReleaseLocalHook()
        {
            if (hookedLocalVoice != null && localProcessor != null)
            {
                try
                {
                    if (hookedLocalVoice is LocalVoiceAudio<float> fv && localProcessor is VoiceProcessor fp) fv.RemoveProcessor(fp);
                    else if (hookedLocalVoice is LocalVoiceAudio<short> sv && localProcessor is VoiceProcessorShort sp) sv.RemoveProcessor(sp);
                }
                catch { }
            }
            int actor = hookedLocalActor;
            hookedLocalVoice = null;
            localProcessor = null;
            hookedLocalActor = int.MinValue;
            if (actor != int.MinValue && activeRecognizers.ContainsKey(actor)) CleanUpActorVoice(actor);
        }

        private void UpdateRemoteHooks()
        {
            // One hook per player, on the AudioSource that actually plays that player's voice: the one
            // on the Speaker's own GameObject. The old code hooked EVERY AudioSource below a Speaker; with
            // two of them per player it deleted and rebuilt the recognizer on every scan, and a hook on a
            // sound-effect source never gets any voice at all.
            Speaker[] speakers = FindObjectsByType<Speaker>(FindObjectsSortMode.None);
            foreach (var speaker in speakers)
            {
                if (speaker == null) continue;
                AudioSource source = speaker.GetComponent<AudioSource>();
                if (source == null) continue;
                PhotonView view = speaker.GetComponentInParent<PhotonView>();
                if (view == null || view.IsMine || view.Owner == null) continue;

                int remoteActorNum = view.Owner.ActorNumber;
                if (remoteActorNum == hookedLocalActor) continue;

                // Already hooked on exactly this source and still alive: nothing to do.
                if (activeRecognizers.ContainsKey(remoteActorNum)
                    && remoteHooks.TryGetValue(remoteActorNum, out RemoteAudioFilterHook existing)
                    && existing != null && existing.gameObject == source.gameObject)
                    continue;

                if (activeRecognizers.ContainsKey(remoteActorNum)) CleanUpActorVoice(remoteActorNum);

                var recognizer = new VoiceRecognizer(voskModel!, $"from #{remoteActorNum}");
                int actor = remoteActorNum;
                Action<string> phraseHandler = (phrase) => { mainThreadExecutionQueue.Enqueue(() => ExecuteValidatedPhrase(actor, phrase)); };
                activeVoiceCallbacks[actor] = phraseHandler;
                recognizer.OnPhraseRecognized += phraseHandler;

                recognizer.Start();
                activeRecognizers[actor] = recognizer;
                var filterHook = source.gameObject.GetComponent<RemoteAudioFilterHook>() ?? source.gameObject.AddComponent<RemoteAudioFilterHook>();
                filterHook.Init(recognizer, AudioSettings.outputSampleRate);
                remoteHooks[actor] = filterHook;
                Plugin.Log.LogInfo($"[Pipeline] Injected tracking for remote user: #{actor}");
            }
        }

        private void CleanUpActorVoice(int id)
        {
            Character? caster = FindCharacterByActorNumber(id);
            var airComp = gameObject.GetComponent<AirGrab>();
            if (caster != null && airComp != null) airComp.ClearCharacterTracking(caster);

            if (activeRecognizers.TryGetValue(id, out var recognizer))
            {
                if (activeVoiceCallbacks.TryGetValue(id, out var handler))
                {
                    recognizer.OnPhraseRecognized -= handler;
                }
                try { recognizer.Dispose(); } catch { }
                activeRecognizers.Remove(id);
            }

            activeVoiceCallbacks.Remove(id);
            playersHoldingWall.Remove(id);
            playersGliding.Remove(id);
            glideDeltaAccumulators.Remove(id);

            if (remoteHooks.TryGetValue(id, out var hook))
            {
                remoteHooks.Remove(id);
                if (hook != null) Destroy(hook);
            }
        }

        public void ExecuteValidatedPhrase(int actorNumber, string phrase)
        {
            Character? caster = FindCharacterByActorNumber(actorNumber);
            if (caster == null)
            {
                Plugin.Log.LogInfo($"[PEAKBending] Heard \"{phrase}\" from #{actorNumber}, but found no character for that player.");
                return;
            }

            bool isMe = (Character.localCharacter != null && caster == Character.localCharacter);
            if (isMe && !(EnableMyVoice?.Value ?? true)) return;
            if (!isMe && !(EnableOtherVoices?.Value ?? true)) return;

            // (The old "partial == phrase -> ignore" check is gone. Partial results were never produced, and
            // if they had been, every command would have been thrown away: the last partial always equals
            // the final text. It was also written from the worker thread into a main-thread dictionary.)

            string normalized = phrase.ToLower().Trim();

            string cleanName = caster.name;
            if (caster.photonView?.Owner != null) cleanName = caster.photonView.Owner.NickName;
            if (cleanName.Contains("["))
            {
                int start = cleanName.IndexOf('[') + 1;
                int end = cleanName.Contains(":") ? cleanName.IndexOf(':') : cleanName.IndexOf(']');
                if (end > start) cleanName = cleanName.Substring(start, end - start).Trim();
            }

            Plugin.Log.LogInfo($"[PEAKBending MATCH VERIFIED] {cleanName} cast: \"{phrase}\"");

            // Duplicate suppression, phrase matching and the ability calls live in the command
            // framework now: VoiceCommands (generic) + PEAKVoiceCommands (these spells).
            if (VoiceCommandRunner.Execute(this, actorNumber, caster, isMe, normalized, cleanName))
                Plugin.Notification($"{cleanName} cast: \"{phrase}\"");
            else
                Plugin.Log.LogDebug($"[PEAKBending] \"{phrase}\" from {cleanName} matched no registered command.");
        }

        public static void ExecuteVoiceExplosion(Character caster, bool isMe)
        {
            Vector3 origin = (isMe && Camera.main != null) ? Camera.main.transform.position : caster.Head;
            Vector3 lookDir = (isMe && Camera.main != null) ? Camera.main.transform.forward : caster.data.lookDirection + new Vector3(0, .25f, 0);
            float targetDistance = 20f;
            Vector3 targetPos = Physics.Raycast(origin, lookDir, out RaycastHit hit, targetDistance) ? hit.point : origin + (lookDir * targetDistance);
            if (Vector3.Distance(caster.Head, targetPos) < 0) return;
            GameObject dynObj = PhotonNetwork.Instantiate("0_Items/Dynamite", targetPos, Quaternion.identity, 0, null);
            if (dynObj != null)
            {
                Dynamite? component = dynObj.GetComponent<Dynamite>();
                component?.photonView.RPC("RPC_Explode", RpcTarget.All, new object[0]);
                PhotonNetwork.Destroy(dynObj);
            }
        }

        public Character? FindCharacterByActorNumber(int actorNumber)
        {
            if (actorNumber == 0 || (PhotonNetwork.LocalPlayer != null && actorNumber == PhotonNetwork.LocalPlayer.ActorNumber))
            {
                if (Character.localCharacter != null) return Character.localCharacter;
            }
            // The game's own list instead of FindObjectsByType (that ran several times per frame while
            // somebody held a wall or glided).
            foreach (var character in Character.AllCharacters)
            {
                if (character != null && character.photonView?.Owner != null && character.photonView.Owner.ActorNumber == actorNumber) return character;
            }
            return null;
        }

        void OnDestroy()
        {
            EnableEarth.SettingChanged -= OnEarthbendingConfigChanged;
            EnableAirGrab.SettingChanged -= OnAirGrabConfigChanged;
            ReleaseLocalHook();
            foreach (var id in new List<int>(activeRecognizers.Keys)) CleanUpActorVoice(id);
            activeRecognizers.Clear();
        }
    }

    public class RemoteAudioFilterHook : MonoBehaviour
    {
        private volatile VoiceRecognizer? _recognizer;
        private volatile int _inputSampleRate;
        private const float NoiseGateThreshold = 0.005f; // Silent buffers go to Vosk as silence (was declared but never used)

        public void Init(VoiceRecognizer recognizer, int inputSampleRate)
        {
            this._inputSampleRate = inputSampleRate;
            this._recognizer = recognizer;
        }

        // Runs on Unity's audio thread. Reads the audio only, never changes what you hear.
        void OnAudioFilterRead(float[] data, int channels)
        {
            VoiceRecognizer? recognizer = _recognizer;
            if (recognizer == null || data == null || data.Length == 0) return;

            short[]? pcm = VoiceProcessor.ToVoskPcm(data, channels, _inputSampleRate, NoiseGateThreshold);
            if (pcm != null) recognizer.FeedAudio(pcm);
        }

        void OnDestroy()
        {
            _recognizer = null;
        }
    }
}