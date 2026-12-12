using Photon.Voice;
using System;
using UnityEngine;

namespace PEAKBending.Voice
{
    public class VoiceProcessor : IProcessor<float>, IDisposable
    {
        private readonly VoiceRecognizer _recognizer;
        private readonly int _inputSampleRate;
        private readonly int _channels;

        // Target noise gate threshold. 0.008f to 0.01f ignores subtle room fan hums and background mic static
        private const float NoiseGateThreshold = 0.008f;

        public VoiceProcessor(VoiceRecognizer recognizer, int inputSampleRate, int channels = 1)
        {
            this._recognizer = recognizer;
            this._inputSampleRate = inputSampleRate;
            this._channels = channels < 1 ? 1 : channels;
        }

        public float[] Process(float[] buf)
        {
            if (buf == null || buf.Length == 0) return buf!;

            // Photon sends whatever this method returns. The old noise gate cleared buf itself, which
            // also muted the quiet parts of your real voice chat. Now only the copy for Vosk is gated.
            short[]? pcm = ToVoskPcm(buf, _channels, _inputSampleRate, NoiseGateThreshold);
            if (pcm != null) this._recognizer.FeedAudio(pcm);
            return buf;
        }

        /// <summary>
        /// Interleaved float audio (any rate, any channel count) to 16 kHz mono 16-bit PCM for Vosk.
        /// Every output sample is the average of the input samples it covers, which also acts as the
        /// low-pass filter a downsample needs (plain interpolation lets hiss above 8 kHz fold into speech).
        /// Frames quieter than gateThreshold (RMS) are sent as silence so Vosk sees the end of speech.
        /// </summary>
        internal static short[]? ToVoskPcm(float[] data, int channels, int inputSampleRate, float gateThreshold)
        {
            if (data == null || channels < 1 || inputSampleRate <= 0) return null;
            int frames = data.Length / channels;
            if (frames == 0) return null;

            float sum = 0f;
            for (int i = 0; i < frames * channels; i++) sum += data[i] * data[i];
            bool silent = Mathf.Sqrt(sum / (frames * channels)) < gateThreshold;

            float ratio = inputSampleRate / 16000f;
            int targetLength = (int)(frames / ratio);
            if (targetLength <= 0) return null;

            short[] pcm = new short[targetLength];
            if (silent) return pcm;   // all zeros

            for (int i = 0; i < targetLength; i++)
            {
                int start = (int)(i * ratio);
                int end = (int)((i + 1) * ratio);
                if (end <= start) end = start + 1;
                if (end > frames) end = frames;
                if (start >= end) start = end - 1;

                float acc = 0f;
                for (int f = start; f < end; f++)
                {
                    int baseIndex = f * channels;
                    for (int ch = 0; ch < channels; ch++) acc += data[baseIndex + ch];
                }
                pcm[i] = FloatToShort(acc / ((end - start) * channels));
            }
            return pcm;
        }

        private static short FloatToShort(float sample)
        {
            float clamped = sample > 1f ? 1f : (sample < -1f ? -1f : sample);
            return (short)(clamped * 32767f);
        }

        public void Dispose() { }
    }

    // The same for voices that deliver 16-bit samples (for example Photon's own microphone capture).
    // The old code only hooked float voices, so with such a voice your own commands were never heard.
    public class VoiceProcessorShort : IProcessor<short>, IDisposable
    {
        private readonly VoiceRecognizer _recognizer;
        private readonly int _inputSampleRate;
        private readonly int _channels;
        private float[] _floatBuffer = new float[0];

        private const float NoiseGateThreshold = 0.008f;

        public VoiceProcessorShort(VoiceRecognizer recognizer, int inputSampleRate, int channels = 1)
        {
            this._recognizer = recognizer;
            this._inputSampleRate = inputSampleRate;
            this._channels = channels < 1 ? 1 : channels;
        }

        public short[] Process(short[] buf)
        {
            if (buf == null || buf.Length == 0) return buf!;

            if (_floatBuffer.Length != buf.Length) _floatBuffer = new float[buf.Length];
            for (int i = 0; i < buf.Length; i++) _floatBuffer[i] = buf[i] / 32768f;

            short[]? pcm = VoiceProcessor.ToVoskPcm(_floatBuffer, _channels, _inputSampleRate, NoiseGateThreshold);
            if (pcm != null) this._recognizer.FeedAudio(pcm);
            return buf;   // your voice chat stays untouched
        }

        public void Dispose() { }
    }
}