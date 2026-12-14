using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using Vosk;

namespace VoiceLibCore
{
    public class VoiceRecognizer : IDisposable
    {
        public event Action<string> OnPhraseRecognized;
        public event Action<string> OnPartialResult;

        private VoskRecognizer _recognizer;
        private readonly Model _model;
        private readonly ConcurrentQueue<short[]> _audioQueue = new ConcurrentQueue<short[]>();
        private Thread _workerThread;
        private volatile bool _isRunning;
        private readonly object _disposeLock = new object();
        private bool _disposed;
        private bool _disposeOnExit;

        // Grammar changes are requested from the main thread but applied by the worker,
        // because Vosk's native recognizer is not safe to touch from two threads at once.
        private volatile string _pendingGrammar;

        // About 2 s of audio (chunks are ~20 ms). The old limit of 20 chunks dropped audio as soon as
        // Vosk was busy for half a second, which cut words in half.
        private const int MaxQueueSize = 100;

        // When no audio arrives for this long, the utterance is over and FinalResult() is called ONCE.
        // Photon only hands audio to the post processor while you transmit and while its voice detector
        // hears you, so after the last word there is often no trailing silence at all. Remote audio
        // keeps flowing, there Vosk's own end-of-speech detection (AcceptWaveform == true) fires first.
        private const int EndOfSpeechGapMs = 400;

        // A grammar-constrained Vosk will force whatever noise reaches it onto the few registered
        // words, so background hum and compression artifacts come back as confident-looking matches.
        // Real speech scores well above this; anything below is treated as a hallucination and dropped.
        private const float MinRecognitionConfidence = 0.8f;

        private readonly Stopwatch _sinceLastAudio = new Stopwatch();
        private bool _hasPendingAudio;
        private bool _loggedFirstAudio;
        private readonly string _label;

        public VoiceRecognizer(Model model, string label = "")
        {
            _label = label;
            _model = model;
            try
            {
                // Grammar-constrained constructor — Vosk only matches against the words the
                // registered commands use, instead of all of English, which massively improves
                // accuracy for a fixed command set. "[unk]" is the catch-all so Vosk doesn't
                // hallucinate matches on unrecognized audio. Adding/removing a command rebuilds
                // this live (see RebuildGrammar).
                string grammar = VoiceLib.BuildGrammarJson();
                this._recognizer = new VoskRecognizer(model, 16000f, grammar);
                this._recognizer.SetMaxAlternatives(0);
                this._recognizer.SetWords(true);
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("Failed to create VoskRecognizer: " + e.Message);
                throw;
            }
            VoiceLib.GrammarChanged += RebuildGrammar;
        }

        /// <summary>Requested from the main thread; applied by the worker thread (Vosk is not thread-safe).</summary>
        private void RebuildGrammar() => _pendingGrammar = VoiceLib.BuildGrammarJson();

        /// <summary>
        /// Vosk's managed binding has no SetGrammar, so a grammar change means swapping in a
        /// freshly built recognizer. Only ever called from the worker thread, between audio
        /// chunks, so nothing is inside the old native object while it is disposed.
        /// </summary>
        private void ApplyGrammar(string grammar)
        {
            try
            {
                VoskRecognizer fresh = new VoskRecognizer(_model, 16000f, grammar);
                fresh.SetMaxAlternatives(0);
                fresh.SetWords(true);

                VoskRecognizer old = _recognizer;
                _recognizer = fresh;
                _hasPendingAudio = false;
                try { old.Dispose(); } catch { }

                Plugin.Log.LogInfo($"[VoiceLib] Vosk grammar refreshed: {grammar}");
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("[VoiceLib] Grammar refresh failed, keeping the previous grammar: " + e.Message);
            }
        }

        public void Start()
        {
            if (this._isRunning || this._disposed) return;
            this._isRunning = true;
            this._workerThread = new Thread(new ThreadStart(this.ProcessAudioLoop))
            {
                IsBackground = true,
                Name = "VoiceLib Worker Thread"
            };
            this._workerThread.Start();
        }

        public void Stop()
        {
            this._isRunning = false;
            if (_workerThread != null && _workerThread.IsAlive)
            {
                _workerThread.Join(1000);
            }
        }

        public void FeedAudio(short[] pcmData)
        {
            if (!this._isRunning || pcmData == null || pcmData.Length == 0) return;

            // Only drop the oldest chunks instead of wiping everything.
            while (this._audioQueue.Count >= MaxQueueSize && this._audioQueue.TryDequeue(out _)) { }

            this._audioQueue.Enqueue(pcmData);
        }

        private void ProcessAudioLoop()
        {
            try
            {
                while (this._isRunning)
                {
                    if (this._audioQueue.TryDequeue(out short[] data))
                    {
                        try
                        {
                            string grammar = _pendingGrammar;
                            if (grammar != null)
                            {
                                _pendingGrammar = null;
                                ApplyGrammar(grammar);
                            }

                            if (!_loggedFirstAudio)
                            {
                                _loggedFirstAudio = true;
                                Plugin.Log.LogInfo($"[VoiceLib] Receiving audio {_label} ({data.Length} samples per chunk at 16 kHz).");
                            }

                            _hasPendingAudio = true;
                            _sinceLastAudio.Restart();

                            // true = Vosk detected the end of an utterance by itself.
                            if (this._recognizer.AcceptWaveform(data, data.Length))
                            {
                                _hasPendingAudio = false;
                                ExtractAndFire(this._recognizer.Result(), false);
                            }
                        }
                        catch (Exception e)
                        {
                            Plugin.Log.LogError("[VoiceLib] Vosk loop error: " + e.Message);
                        }
                        continue;
                    }

                    // Queue is empty. Only finish the utterance after a REAL gap. The old code called
                    // FinalResult() after 5 empty loops (a few ms, i.e. between two audio chunks), which
                    // reset Vosk in the middle of every word, so whole words never got recognized.
                    if (_hasPendingAudio && _sinceLastAudio.ElapsedMilliseconds >= EndOfSpeechGapMs)
                    {
                        _hasPendingAudio = false;
                        try
                        {
                            ExtractAndFire(this._recognizer.FinalResult(), false);
                        }
                        catch (Exception e)
                        {
                            Plugin.Log.LogError("[VoiceLib] Vosk FinalResult error: " + e.Message);
                        }
                    }

                    Thread.Sleep(5);
                }
            }
            finally
            {
                // Stop() timed out while Vosk was still busy: free the native recognizer here instead,
                // never while this thread may still be inside it.
                lock (_disposeLock)
                {
                    if (_disposeOnExit && !_disposed)
                    {
                        _disposed = true;
                        try { this._recognizer.Dispose(); } catch { }
                    }
                }
            }
        }

        /// <summary>
        /// True when at least one recognized word's confidence is high enough to count as real speech.
        /// Vosk's result JSON (SetWords(true)) carries per-word "conf" values before the "text" key.
        /// If the JSON carries no confidence data at all, the result is allowed through rather than
        /// silently breaking recognition.
        /// </summary>
        private static bool HasConfidentWord(string json)
        {
            const string marker = "\"conf\":";
            int from = 0;
            bool foundAny = false;
            while (true)
            {
                int idx = json.IndexOf(marker, from, StringComparison.Ordinal);
                if (idx == -1) return !foundAny;
                from = idx + marker.Length;

                int end = from;
                while (end < json.Length &&
                       (char.IsDigit(json[end]) || json[end] == '.' || json[end] == '-')) end++;

                if (end > from && float.TryParse(json.Substring(from, end - from),
                        System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out float conf))
                {
                    foundAny = true;
                    if (conf >= MinRecognitionConfidence) return true;
                }
            }
        }

        private bool ExtractAndFire(string json, bool isPartial)
        {
            if (string.IsNullOrEmpty(json)) return false;

            string searchKey = isPartial ? "\"partial\"" : "\"text\"";
            int keyIndex = json.IndexOf(searchKey, StringComparison.Ordinal);
            if (keyIndex == -1) return false;

            int colonIndex = json.IndexOf(':', keyIndex + searchKey.Length);
            if (colonIndex == -1) return false;

            int startQuote = json.IndexOf('\"', colonIndex);
            if (startQuote == -1) return false;

            int endQuote = json.IndexOf('\"', startQuote + 1);
            if (endQuote == -1) return false;

            string text = json.Substring(startQuote + 1, endQuote - startQuote - 1).Trim().ToLower();

            // Drop Vosk's catch-all "[unk]" tokens ("[unk] wall" -> "wall"); nothing left = nothing said.
            text = text.Replace("[unk]", " ");
            while (text.Contains("  ")) text = text.Replace("  ", " ");
            text = text.Trim();

            if (string.IsNullOrEmpty(text)) return false;

            // Final results carry per-word confidence (SetWords(true)); drop matches that only a
            // noise-forced decoder would produce. Partial results have no conf data, so they pass.
            if (!isPartial && !HasConfidentWord(json))
            {
                Plugin.Log.LogInfo($"[VoiceLib] Ignored low-confidence recognition '{text}' from {_label}.");
                return false;
            }

            if (isPartial)
            {
                this.OnPartialResult?.Invoke(text);
            }
            else
            {
                this.OnPhraseRecognized?.Invoke(text);
            }

            return true;
        }

        public void Dispose()
        {
            VoiceLib.GrammarChanged -= RebuildGrammar;
            this.Stop();
            lock (_disposeLock)
            {
                if (_disposed) return;
                if (_workerThread != null && _workerThread.IsAlive)
                {
                    _disposeOnExit = true;   // the worker frees it when it leaves the loop
                    return;
                }
                _disposed = true;
                try { this._recognizer?.Dispose(); } catch { }
            }
        }
    }
}