using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace PEAKBending.Voice
{
    /// <summary>
    /// One registered voice command: a phrase (or several aliases) plus the method to trigger.
    /// </summary>
    public sealed class VoiceCommand
    {
        /// <summary>Spoken trigger words, already lower-cased. Vosk only hears these (plus [unk]).</summary>
        public IReadOnlyList<string> Phrases => _phrases;
        private readonly List<string> _phrases = new List<string>();

        /// <summary>Shown in logs / notifications.</summary>
        public string Name { get; internal set; } = "";

        /// <summary>
        /// Fires whenever any phrase appears in the transcript. Use ctx for the caster and
        /// ctx.MatchedPhrase for the phrase that hit. Returning false does NOT stop other
        /// commands; return value is only used for logging.
        /// </summary>
        public Action<VoiceCommandContext>? Callback { get; internal set; }

        /// <summary>Runs before matching. A false result hides the command (config toggles, host checks).</summary>
        public Func<VoiceCommandContext, bool>? IsEnabled { get; internal set; }

        /// <summary>
        /// Continuous commands ("hold", "glide", "stop", "close") are re-triggerable but throttled
        /// by <see cref="MinInterval"/>, instead of the plain duplicate-text suppression.
        /// </summary>
        public bool Continuous { get; internal set; } = false;

        /// <summary>Seconds between two activations of this command, per caster.</summary>
        public float MinInterval { get; internal set; } = -1f;   // -1 = use the global default

        /// <summary>Lower number wins when several commands match the same utterance.</summary>
        public int Priority { get; internal set; } = 0;

        internal void AddPhrase(string phrase)
        {
            string normalized = VoiceCommands.Normalize(phrase);
            if (normalized.Length == 0) return;
            foreach (string existing in _phrases)
            {
                if (existing == normalized) return;
            }
            // Vosk's grammar is a flat word list, so keep every trigger word owned by one
            // command only; a duplicate alias would be ambiguous and match the wrong method.
            if (VoiceCommands.GrammarWordTaken(normalized, this))
            {
                Plugin.Log.LogWarning($"[VoiceCommands] '{Name}' skipped alias '{normalized}': already used by another command.");
                return;
            }
            VoiceCommands.ClaimGrammarWord(normalized, this);
            _phrases.Add(normalized);
        }

        internal void RemoveFromGrammar()
        {
            foreach (string phrase in _phrases) VoiceCommands.ReleaseGrammarWord(phrase, this);
            _phrases.Clear();
        }
    }

    /// <summary>
    /// Global phrase -> method registry.
    ///
    ///   VoiceCommands.Add("boom",  BoomMethod);          // method group
    ///   VoiceCommands.Add("boom", () => Boom());         // lambda, matches your preferred style
    ///   VoiceCommands.Add("set size", ctx => Resize(ctx));
    ///
    /// Adding or removing commands automatically rebuilds the Vosk grammar on every
    /// live recognizer, so accuracy stays high for the fixed command set.
    /// </summary>
    public static class VoiceCommands
    {
        private static readonly List<VoiceCommand> _commands = new List<VoiceCommand>();
        private static readonly Dictionary<string, VoiceCommand> _grammarWords = new Dictionary<string, VoiceCommand>(StringComparer.Ordinal);

        // Default throttle for continuous commands, settable from the BepInEx config.
        public static float DefaultContinuousInterval = 0.4f;

        /// <summary>True once a match exists; the match text is handed to every hit command.</summary>
        public sealed class VoiceMatch
        {
            public VoiceCommand Command = null!;
            public string MatchedPhrase = "";
            public int Position = int.MaxValue;
        }

        /// <summary>
        /// Every command hit by this transcript, best first: single-word triggers before
        /// multi-word ones, then earlier position in the sentence, then registration order.
        /// </summary>
        public static List<VoiceMatch> FindMatches(string transcript)
        {
            List<VoiceMatch> hits = new List<VoiceMatch>();
            if (string.IsNullOrEmpty(transcript)) return hits;

            string text = Normalize(transcript);
            if (text.Length == 0) return hits;

            foreach (VoiceCommand command in _commands.ToArray())
            {
                foreach (string phrase in command.Phrases)
                {
                    int at = IndexOfPhrase(text, phrase);
                    if (at < 0) continue;

                    var match = new VoiceMatch { Command = command, MatchedPhrase = phrase, Position = at };
                    if (command.IsEnabled != null && PendingContext != null)
                    {
                        bool enabled = true;
                        try { enabled = command.IsEnabled(PendingContext); }
                        catch { enabled = false; }
                        if (!enabled) continue;
                    }
                    hits.Add(match);
                }
            }

            return hits
                .OrderByDescending(m => m.Command.Priority)
                .ThenBy(m => PhraseWordCount(m.MatchedPhrase))
                .ThenBy(m => m.Position)
                .ThenBy(m => m.Command.Name, StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>
        /// Duplicate-suppression decision, per caster. Continuous commands use the interval
        /// throttle, one-shot commands ignore repeats inside 0.5 s (same as before).
        /// </summary>
        internal static bool ShouldThrottle(VoiceCommand command, string transcript, Dictionary<string, float> lastFire, Dictionary<string, string> lastText)
        {
            float now = UnityEngine.Time.time;
            string key = command.Name;

            if (command.Continuous)
            {
                float interval = command.MinInterval >= 0f ? command.MinInterval : DefaultContinuousInterval;
                if (lastFire.TryGetValue(key, out float last) && (now - last) < interval) return true;
                lastFire[key] = now;
                return false;
            }

            if (lastText.TryGetValue(key, out string? previous) && previous == transcript
                && lastFire.TryGetValue(key, out float fired) && (now - fired) < 0.5f) return true;
            lastText[key] = transcript;
            lastFire[key] = now;
            return false;
        }

        /// <summary>IsEnabled is evaluated during matching, before the context exists.</summary>
        internal static VoiceCommandContext? PendingContext;

        // ---- registration --------------------------------------------------

        public static VoiceCommand Add(string phrase, Action callback, string? name = null)
            => Add(new[] { phrase }, ctx => callback(), name);

        public static VoiceCommand Add(string phrase, Action<VoiceCommandContext> callback, string? name = null)
            => Add(new[] { phrase }, callback, name);

        public static VoiceCommand Add(string[] aliases, Action callback, string? name = null)
            => Add(aliases, ctx => callback(), name);

        public static VoiceCommand Add(string[] aliases, Action<VoiceCommandContext> callback, string? name = null)
        {
            if (aliases == null || aliases.Length == 0) throw new ArgumentException("Need at least one phrase.", nameof(aliases));
            if (callback == null) throw new ArgumentNullException(nameof(callback));

            var command = new VoiceCommand { Name = name ?? aliases[0], Callback = callback };
            foreach (string alias in aliases) command.AddPhrase(alias);

            if (command.Phrases.Count == 0)
            {
                Plugin.Log.LogError($"[VoiceCommands] '{command.Name}' has no usable phrase, not registered.");
                return command;
            }

            _commands.Add(command);
            NotifyGrammarChanged();
            return command;
        }

        /// <summary>Fluent: marks a command re-triggerable with its own throttle.</summary>
        public static VoiceCommand Continuous(this VoiceCommand command, float minInterval = -1f)
        {
            command.Continuous = true;
            command.MinInterval = minInterval;
            return command;
        }

        public static VoiceCommand When(this VoiceCommand command, Func<VoiceCommandContext, bool> predicate)
        {
            command.IsEnabled = predicate;
            return command;
        }

        public static VoiceCommand WithPriority(this VoiceCommand command, int priority)
        {
            command.Priority = priority;
            return command;
        }

        public static void Remove(VoiceCommand command)
        {
            if (!_commands.Remove(command)) return;
            command.RemoveFromGrammar();
            NotifyGrammarChanged();
        }

        public static void Clear()
        {
            foreach (VoiceCommand command in _commands.ToArray()) command.RemoveFromGrammar();
            _commands.Clear();
            NotifyGrammarChanged();
        }

        public static IReadOnlyList<VoiceCommand> All => _commands;

        /// <summary>All trigger words, for the Vosk grammar and for help output.</summary>
        public static IEnumerable<string> GrammarWords => _grammarWords.Keys;

        // ---- Vosk grammar --------------------------------------------------

        public static event Action? GrammarChanged;

        /// <summary>
        /// Vosk constrained grammar JSON: every registered trigger word plus "[unk]" so
        /// unrecognised audio yields nothing instead of a wrong word.
        /// </summary>
        public static string BuildGrammarJson()
        {
            StringBuilder sb = new StringBuilder("[");
            bool first = true;
            foreach (string word in _grammarWords.Keys.OrderBy(w => w, StringComparer.Ordinal))
            {
                sb.Append(first ? "" : ", ").Append('"').Append(word.Replace("\"", "\\\"")).Append('"');
                first = false;
            }
            sb.Append(first ? "" : ", ").Append("\"[unk]\"");
            sb.Append(']');
            return sb.ToString();
        }

        private static void NotifyGrammarChanged() => GrammarChanged?.Invoke();

        internal static bool GrammarWordTaken(string phrase, VoiceCommand owner)
            => _grammarWords.TryGetValue(phrase, out VoiceCommand? existing) && existing != owner;

        internal static void ReleaseGrammarWord(string phrase, VoiceCommand owner)
        {
            if (_grammarWords.TryGetValue(phrase, out VoiceCommand? existing) && existing == owner) _grammarWords.Remove(phrase);
        }

        internal static void ClaimGrammarWord(string phrase, VoiceCommand owner) => _grammarWords[phrase] = owner;

        // ---- helpers -------------------------------------------------------

        public static string Normalize(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            string text = value.Trim().ToLowerInvariant();
            foreach (char c in text)
            {
                if (!char.IsLetter(c) && c != ' ' && c != '\'' && c != '-') return "";   // not grammar-safe
            }
            while (text.Contains("  ")) text = text.Replace("  ", " ");
            return text.Trim();
        }

        /// <summary>Word-boundary search, so "stop" does not hit "stopping".</summary>
        internal static int IndexOfPhrase(string text, string phrase)
        {
            int at = text.IndexOf(phrase, StringComparison.Ordinal);
            while (at >= 0)
            {
                bool leftOk = at == 0 || text[at - 1] == ' ';
                int end = at + phrase.Length;
                bool rightOk = end >= text.Length || text[end] == ' ';
                if (leftOk && rightOk) return at;
                at = text.IndexOf(phrase, at + 1, StringComparison.Ordinal);
            }
            return -1;
        }

        private static int PhraseWordCount(string phrase) => phrase.Count(c => c == ' ') + 1;
    }
}
