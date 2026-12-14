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
using Vosk;

namespace VoiceLibCore
{
    /// <summary>
    /// Wires Vosk into PEAK's voice chat and feeds it both sides of the conversation:
    ///
    ///   - your own microphone: a post processor on the local Recorder's LocalVoice
    ///     (VoiceProcessor / VoiceProcessorShort convert the audio for Vosk);
    ///   - other players: OnAudioFilterRead on the AudioSource of each remote Speaker
    ///     (RemoteAudioFilterHook), one recognizer per player.
    ///
    /// Every recognized utterance is handed to <see cref="VoiceLib.Execute"/> on the
    /// main thread, which fires the commands registered through VoiceLib.Add.
    /// </summary>
    public class VoiceListener : MonoBehaviour
    {
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Ansi)]
        private static extern IntPtr LoadLibrary(string lpFileName);

        public static ConfigEntry<bool> EnableMyVoice = null!;
        public static ConfigEntry<bool> EnableOtherVoices = null!;
        public static ConfigEntry<bool> HostOnly = null!;
        static bool isHost => PhotonNetwork.IsConnectedAndReady && PhotonNetwork.IsMasterClient;

        private static Model _model;
        private static FieldInfo _recorderVoiceField;

        private readonly List<IntPtr> _pinnedNativeHandles = new List<IntPtr>();
        private readonly ConcurrentQueue<Action> _mainThreadQueue = new ConcurrentQueue<Action>();

        // One recognizer per speaker: the local player plus every remote player in the room.
        private readonly Dictionary<int, VoiceRecognizer> _recognizers = new Dictionary<int, VoiceRecognizer>();
        private readonly Dictionary<int, Action<string>> _callbacks = new Dictionary<int, Action<string>>();
        private readonly Dictionary<int, RemoteAudioFilterHook> _remoteHooks = new Dictionary<int, RemoteAudioFilterHook>();

        // Own microphone: the exact LocalVoice we hooked. PEAK restarts the Recorder shortly after
        // spawning, which creates a NEW LocalVoice, so we must track the object, not a yes/no flag.
        private LocalVoice _hookedLocalVoice;
        private IDisposable _localProcessor;
        private int _hookedLocalActor = int.MinValue;

        public static void SetupConfig(ConfigFile config)
        {
            EnableMyVoice = config.Bind("VoiceLib", "Enable My Voice", true,
                "When true, your own spoken words can trigger voice commands.");
            EnableOtherVoices = config.Bind("VoiceLib", "Enable Other Players", true,
                "When true, words spoken by other players can trigger voice commands on your machine.");
            HostOnly = config.Bind("VoiceLib", "Host Only", false,
                "When true, voice detection is disabled entirely unless YOU are the host of the room. " +
                "It follows your host status: stop checking when you're not host, resume when you are.");
        }

        private void Awake()
        {
            _recorderVoiceField = typeof(Recorder).GetField("voice",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (_recorderVoiceField == null)
                Plugin.Log.LogError("[VoiceLib] Recorder.voice field not found - your own voice cannot be heard.");

            string modFolder = FindModFolder();
            string modelPath = Path.Combine(modFolder, "vosk-model");
            if (!Directory.Exists(modelPath))
            {
                Plugin.Log.LogError($"[VoiceLib] Missing Vosk model at: {modelPath}");
                return;
            }

            try
            {
                if ((Application.platform == RuntimePlatform.WindowsPlayer || Application.platform == RuntimePlatform.WindowsEditor))
                {
                    // Vosk's managed binding needs its native DLLs; the Vosk NuGet package drops them
                    // next to our assembly, and LoadLibrary pins them so they stay mapped.
                    foreach (string dll in new[] { "libwinpthread-1.dll", "libgcc_s_seh-1.dll", "libstdc++-6.dll", "libvosk.dll" })
                    {
                        string fullPath = Path.Combine(modFolder, dll);
                        if (File.Exists(fullPath))
                        {
                            IntPtr ptr = LoadLibrary(fullPath);
                            if (ptr != IntPtr.Zero) _pinnedNativeHandles.Add(ptr);
                            else Plugin.Log.LogError($"[VoiceLib] Could not load {dll} (Windows error {Marshal.GetLastWin32Error()}).");
                        }
                        else Plugin.Log.LogWarning($"[VoiceLib] {dll} not found in {modFolder}.");
                    }
                }

                _model = new Model(modelPath);
                Plugin.Log.LogInfo($"[VoiceLib] Vosk model loaded from {modelPath}.");
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError($"[VoiceLib] Failed to load the Vosk model: {ex.Message}");
                return;
            }

            InvokeRepeating(nameof(UpdatePipeline), 0.5f, 0.15f);
        }

        /// <summary>The folder our DLL lives in; that is where the Vosk model and native DLLs are deployed.</summary>
        private static string FindModFolder()
        {
            try
            {
                string ownFolder = Path.GetDirectoryName(typeof(VoiceListener).Assembly.Location);
                if (!string.IsNullOrEmpty(ownFolder) && Directory.Exists(Path.Combine(ownFolder, "vosk-model")))
                    return ownFolder;
            }
            catch { }
            return Path.Combine(Paths.PluginPath, "YonDev.VoiceLib");
        }

        private void Update()
        {
            // Vosk runs on worker threads; all command dispatch happens here, on the main thread.
            while (_mainThreadQueue.TryDequeue(out Action action))
            {
                try { action?.Invoke(); }
                catch (Exception ex) { Plugin.Log.LogError($"[VoiceLib] Main thread dispatch error: {ex.Message}"); }
            }
        }

        private void UpdatePipeline()
        {
            if (_model == null) return;

            // Host-only mode: non-hosts don't set up listening at all.
            if (HostOnly.Value && !isHost)
            {
                ReleaseLocalHook();
                RemoveRemoteHooks();
                return;
            }

            int myActorNum = PhotonNetwork.LocalPlayer?.ActorNumber ?? 0;

            UpdateLocalHook(myActorNum);

            if (EnableOtherVoices.Value) UpdateRemoteHooks();
            else RemoveRemoteHooks();

            // Drop recognizers of players who left the room. Without a room there is nothing to
            // compare against, so nothing is dropped.
            if (PhotonNetwork.CurrentRoom != null)
            {
                List<int> dropped = new List<int>();
                foreach (int actor in _recognizers.Keys)
                {
                    if (actor == _hookedLocalActor) continue;
                    if (!PhotonNetwork.CurrentRoom.Players.ContainsKey(actor)) dropped.Add(actor);
                }
                foreach (int actor in dropped) CleanUpActorVoice(actor);
            }
        }

        // ---- own microphone -------------------------------------------------

        private void UpdateLocalHook(int myActorNum)
        {
            if (!EnableMyVoice.Value)
            {
                if (_hookedLocalVoice != null) ReleaseLocalHook();
                return;
            }

            // The Recorder of OUR character, the same way the game finds it.
            Recorder rec = Character.localCharacter != null ? Character.localCharacter.GetComponentInChildren<Recorder>() : null;
            LocalVoice currentVoice = null;
            if (rec != null && rec.RecordingEnabled && _recorderVoiceField != null)
                currentVoice = _recorderVoiceField.GetValue(rec) as LocalVoice;

            var floatVoice = currentVoice as LocalVoiceAudio<float>;
            var shortVoice = currentVoice as LocalVoiceAudio<short>;
            LocalVoice usableVoice = (LocalVoice)floatVoice ?? shortVoice;

            if (usableVoice == null)
            {
                if (_hookedLocalVoice != null) ReleaseLocalHook();
                return;
            }

            // Still hooked into the same, live voice under the same actor number: nothing to do.
            if (ReferenceEquals(_hookedLocalVoice, usableVoice) && _hookedLocalActor == myActorNum) return;

            ReleaseLocalHook();
            if (_recognizers.ContainsKey(myActorNum)) CleanUpActorVoice(myActorNum);

            int sampleRate = usableVoice.Info.SamplingRate;
            int channels = usableVoice.Info.Channels;
            var recognizer = new VoiceRecognizer(_model!, $"your microphone (#{myActorNum})");

            int actor = myActorNum;
            Action<string> phraseHandler = phrase => _mainThreadQueue.Enqueue(() => ExecutePhrase(actor, phrase));
            _callbacks[actor] = phraseHandler;
            recognizer.OnPhraseRecognized += phraseHandler;
            recognizer.Start();

            if (floatVoice != null)
            {
                var processor = new VoiceProcessor(recognizer, sampleRate, channels);
                floatVoice.AddPostProcessor(processor);
                _localProcessor = processor;
            }
            else
            {
                var processor = new VoiceProcessorShort(recognizer, sampleRate, channels);
                shortVoice!.AddPostProcessor(processor);
                _localProcessor = processor;
            }

            _recognizers[actor] = recognizer;
            _hookedLocalVoice = usableVoice;
            _hookedLocalActor = actor;
            Plugin.Log.LogInfo($"[VoiceLib] Listening to your microphone (#{actor}, {sampleRate} Hz, {channels} ch, {(floatVoice != null ? "float" : "short")}).");
        }

        /// <summary>Takes our processor back out of the voice and disposes the recognizer.</summary>
        private void ReleaseLocalHook()
        {
            if (_hookedLocalVoice != null && _localProcessor != null)
            {
                try
                {
                    if (_hookedLocalVoice is LocalVoiceAudio<float> fv && _localProcessor is VoiceProcessor fp) fv.RemoveProcessor(fp);
                    else if (_hookedLocalVoice is LocalVoiceAudio<short> sv && _localProcessor is VoiceProcessorShort sp) sv.RemoveProcessor(sp);
                }
                catch { }
            }

            int actor = _hookedLocalActor;
            _hookedLocalVoice = null;
            _localProcessor = null;
            _hookedLocalActor = int.MinValue;
            if (actor != int.MinValue && _recognizers.ContainsKey(actor)) CleanUpActorVoice(actor);
        }

        // ---- other players ----------------------------------------------------

        private void UpdateRemoteHooks()
        {
            // One hook per player, on the AudioSource that actually plays that player's voice:
            // the one on the Speaker's own GameObject.
            Speaker[] speakers = FindObjectsByType<Speaker>(FindObjectsSortMode.None);
            foreach (Speaker speaker in speakers)
            {
                if (speaker == null) continue;
                AudioSource source = speaker.GetComponent<AudioSource>();
                if (source == null) continue;
                PhotonView view = speaker.GetComponentInParent<PhotonView>();
                if (view == null || view.IsMine || view.Owner == null) continue;

                int remoteActorNum = view.Owner.ActorNumber;
                if (remoteActorNum == _hookedLocalActor) continue;

                // Already hooked on exactly this source and still alive: nothing to do.
                if (_recognizers.ContainsKey(remoteActorNum)
                    && _remoteHooks.TryGetValue(remoteActorNum, out RemoteAudioFilterHook existing)
                    && existing != null && existing.gameObject == source.gameObject)
                    continue;

                if (_recognizers.ContainsKey(remoteActorNum)) CleanUpActorVoice(remoteActorNum);

                var recognizer = new VoiceRecognizer(_model!, $"player #{remoteActorNum}");
                int actor = remoteActorNum;
                Action<string> phraseHandler = phrase => _mainThreadQueue.Enqueue(() => ExecutePhrase(actor, phrase));
                _callbacks[actor] = phraseHandler;
                recognizer.OnPhraseRecognized += phraseHandler;
                recognizer.Start();

                _recognizers[actor] = recognizer;

                var filterHook = source.gameObject.GetComponent<RemoteAudioFilterHook>()
                                 ?? source.gameObject.AddComponent<RemoteAudioFilterHook>();
                filterHook.Init(recognizer, AudioSettings.outputSampleRate);
                _remoteHooks[actor] = filterHook;
                Plugin.Log.LogInfo($"[VoiceLib] Listening to player #{actor}.");
            }
        }

        private void RemoveRemoteHooks()
        {
            List<int> current = new List<int>(_recognizers.Keys);
            foreach (int actor in current)
            {
                if (actor != _hookedLocalActor) CleanUpActorVoice(actor);
            }
        }

        private void CleanUpActorVoice(int id)
        {
            if (_recognizers.TryGetValue(id, out VoiceRecognizer recognizer))
            {
                if (_callbacks.TryGetValue(id, out Action<string> handler))
                    recognizer.OnPhraseRecognized -= handler;
                try { recognizer.Dispose(); } catch { }
                _recognizers.Remove(id);
            }
            _callbacks.Remove(id);

            if (_remoteHooks.TryGetValue(id, out RemoteAudioFilterHook hook))
            {
                _remoteHooks.Remove(id);
                if (hook != null) Destroy(hook);
            }
        }

        // ---- dispatch ---------------------------------------------------------

        private void ExecutePhrase(int actorNumber, string phrase)
        {
            int selfActor = PhotonNetwork.LocalPlayer?.ActorNumber ?? 0;
            bool isSelf = actorNumber == selfActor && actorNumber != 0;

            if (isSelf && !EnableMyVoice.Value) return;
            if (!isSelf && !EnableOtherVoices.Value) return;
            if (HostOnly.Value && !isHost) return;

            string speakerName = isSelf
                ? (PhotonNetwork.LocalPlayer?.NickName ?? "you")
                : PlayerName(actorNumber);

            // Fire a notification whenever any sentence is detected (before command matching,
            // so it also fires for utterances that don't match a registered command).
            if (!string.IsNullOrWhiteSpace(phrase))
                Plugin.Notification($"{speakerName}: \"{phrase}\"");

            VoiceLib.Execute(actorNumber, speakerName, isSelf, phrase);
        }

        private static string PlayerName(int actorNumber)
        {
            if (PhotonNetwork.CurrentRoom != null
                && PhotonNetwork.CurrentRoom.Players.TryGetValue(actorNumber, out Photon.Realtime.Player player)
                && player != null)
                return player.NickName;
            return "#" + actorNumber;
        }

        private void OnDestroy()
        {
            ReleaseLocalHook();
            foreach (int actor in new List<int>(_recognizers.Keys)) CleanUpActorVoice(actor);
            _recognizers.Clear();
        }
    }

    /// <summary>
    /// Sits on a remote Speaker's AudioSource and reads the incoming audio for Vosk.
    /// Runs on Unity's audio thread; never changes what you hear.
    /// </summary>
    public class RemoteAudioFilterHook : MonoBehaviour
    {
        private volatile VoiceRecognizer _recognizer;
        private volatile int _inputSampleRate;

        // Remote voice chat streams nonstop, including comfort noise and compression artifacts.
        // The old 0.005 gate (-46 dB) let all of that through, and the constrained Vosk grammar then
        // forced the hum onto the one registered word, so silent players "said hello". Real speech
        // RMS is far above this; anything below it is treated as silence.
        private const float NoiseGateThreshold = 0.01f;

        // Temporal speech-activity gate on top of the level gate. Noise bursts are short; speech
        // lasts for seconds. We only start feeding the recognizer after a few consecutive loud
        // buffers, keep feeding through short word pauses, and STOP feeding entirely once the
        // sound has been quiet for the hangover period. That silence makes the recognizer's
        // queue drain so its end-of-speech timer can fire the final result and reset the decoder,
        // instead of the old behaviour of streaming zero-filled buffers forever (which left the
        // decoder drifting through noise and hallucinating "hello" from silent players).
        private const int AttackBuffers = 3;          // consecutive loud buffers to start (~60 ms at 48 kHz)
        private const float HangoverSeconds = 0.45f; // keep feeding through brief pauses between words

        private bool _feeding;
        private int _loudStreak;
        private float _silenceSeconds;

        public void Init(VoiceRecognizer recognizer, int inputSampleRate)
        {
            this._recognizer = recognizer;
            this._inputSampleRate = inputSampleRate;
        }

        void OnAudioFilterRead(float[] data, int channels)
        {
            VoiceRecognizer recognizer = _recognizer;
            if (recognizer == null || data == null || data.Length == 0) return;
            if (channels < 1) channels = 1;

            float frameSeconds = (float)data.Length / channels / Mathf.Max(1, _inputSampleRate);
            float rms = ComputeRms(data);

            if (rms >= NoiseGateThreshold)
            {
                _loudStreak++;
                _silenceSeconds = 0f;
                if (!_feeding)
                {
                    if (_loudStreak < AttackBuffers) return;
                    _feeding = true;
                }
                Feed(recognizer, data, channels);
                return;
            }

            _loudStreak = 0;
            if (!_feeding) return; // idle: feed nothing at all so the recognizer can reset

            _silenceSeconds += frameSeconds;
            if (_silenceSeconds >= HangoverSeconds)
            {
                _feeding = false;
                _loudStreak = 0;
                return;
            }

            Feed(recognizer, data, channels);
        }

        private void Feed(VoiceRecognizer recognizer, float[] data, int channels)
        {
            short[] pcm = VoiceProcessor.ToVoskPcm(data, channels, _inputSampleRate, NoiseGateThreshold);
            if (pcm != null) recognizer.FeedAudio(pcm);
        }

        private static float ComputeRms(float[] data)
        {
            double sum = 0;
            for (int i = 0; i < data.Length; i++) sum += (double)data[i] * data[i];
            return (float)Math.Sqrt(sum / data.Length);
        }

        void OnDestroy()
        {
            _recognizer = null;
        }
    }
}