using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

/// <summary>
/// Who spoke a recognized phrase. Handed to commands registered with the
/// Action&lt;VoiceSpeaker&gt; overload.
/// </summary>
public sealed class VoiceSpeaker
{
    /// <summary>Photon actor number of the speaker (== PhotonNetwork.LocalPlayer.ActorNumber for you).</summary>
    public int ActorNumber { get; internal set; }

    /// <summary>True when the speaker is the local player, false for every other player in the room.</summary>
    public bool IsSelf { get; internal set; }

    /// <summary>Nick name of the speaker.</summary>
    public string Name { get; internal set; } = "";

    /// <summary>The full recognized sentence, lower-cased, e.g. "raise the wall".</summary>
    public string Transcript { get; internal set; } = "";
}

internal sealed class VoiceCommand
{
    public string Phrase = "";
    public Action<VoiceSpeaker> Callback = null!;
}

/// <summary>
/// Public API of the voice library. Any mod that references this assembly can do:
///
///   VoiceLib.Add("jump", OnJump);                  // method group or lambda
///   VoiceLib.Add("jump", speaker => OnJump(speaker)); // when you want to know who spoke
///
/// Both your own voice and the voices of other players in the room are recognized,
/// so a command fires no matter who says the phrase. Phrases may contain letters,
/// spaces, apostrophes and dashes; matching respects word boundaries ("stop" does
/// not hit "stopping").
/// </summary>
public static class VoiceLib
{
    private static readonly List<VoiceCommand> Commands = new List<VoiceCommand>();

    /// <summary>Same actor + same phrase within this window is treated as one utterance.</summary>
    private const float DuplicateWindowSeconds = 0.5f;

    private static readonly Dictionary<string, float> LastFire = new Dictionary<string, float>();

    /// <summary>Raised whenever the phrase list changes, so live recognizers can rebuild their grammar.</summary>
    public static event Action GrammarChanged;

    /// <summary>Registers a voice command. The callback runs on Unity's main thread.</summary>
    public static void Add(string command, Action callback)
    {
        if (callback == null) throw new ArgumentNullException(nameof(callback));
        AddInternal(command, _ => callback());
    }

    /// <summary>Registers a voice command that wants to know who spoke (you or another player).</summary>
    public static void Add(string command, Action<VoiceSpeaker> callback)
    {
        if (callback == null) throw new ArgumentNullException(nameof(callback));
        AddInternal(command, callback);
    }

    /// <summary>Registers a voice command that receives the speaker's Photon actor number.</summary>
    public static void Add(string command, Action<int> callback)
    {
        if (callback == null) throw new ArgumentNullException(nameof(callback));
        AddInternal(command, speaker => callback(speaker.ActorNumber));
    }

    /// <summary>
    /// Convenience overload: registers a voice command that pops a notification when the
    /// phrase is heard — no lambda needed. Example: VoiceLib.Add("hello", "hello") shows
    /// the notification "hello" whenever someone says "hello". Pass a different second
    /// argument to show a different message than the spoken phrase.
    /// </summary>
    public static void Add(string command, string notification, string color = "FFFFFF", bool sound = false)
    {
        AddInternal(command, _ => Notification(notification, color, sound));
    }

    private static void AddInternal(string command, Action<VoiceSpeaker> callback)
    {
        string phrase = Normalize(command);
        if (phrase.Length == 0)
        {
            VoiceLibCore.Plugin.Log.LogError($"[VoiceLib] '{command}' is not a usable voice phrase (only letters, spaces, ' and - are allowed).");
            return;
        }

        // Re-registering the same phrase updates its callback in place, so callers can
        // swap what a command does at runtime. The phrase set is unchanged, so the
        // recognizer grammar only needs a rebuild for brand-new phrases.
        var existing = Commands.Find(c => c.Phrase == phrase);
        if (existing != null)
        {
            existing.Callback = callback;
            VoiceLibCore.Plugin.Log.LogInfo($"[VoiceLib] Updated voice command '{phrase}' to a new callback.");
            return;
        }

        Commands.Add(new VoiceCommand { Phrase = phrase, Callback = callback });
        GrammarChanged?.Invoke();
        VoiceLibCore.Plugin.Log.LogInfo($"[VoiceLib] Registered voice command '{phrase}'.");
    }

    /// <summary>Unregisters a command. Returns false when the phrase was not registered.</summary>
    public static bool Remove(string command)
    {
        string phrase = Normalize(command);
        int removed = Commands.RemoveAll(c => c.Phrase == phrase);
        if (removed > 0) GrammarChanged?.Invoke();
        return removed > 0;
    }

    /// <summary>All registered trigger phrases (for help screens, logs, ...).</summary>
    public static IReadOnlyList<string> Phrases => Commands.ConvertAll(c => c.Phrase);

    /// <summary>Called by the listener (main thread) for every recognized utterance.</summary>
    internal static void Execute(int actorNumber, string speakerName, bool isSelf, string transcript)
    {
        string text = Normalize(transcript);
        if (text.Length == 0) return;

        var speaker = new VoiceSpeaker
        {
            ActorNumber = actorNumber,
            IsSelf = isSelf,
            Name = speakerName,
            Transcript = text,
        };

        bool matched = false;
        foreach (VoiceCommand command in Commands.ToArray())
        {
            if (IndexOfPhrase(text, command.Phrase) < 0) continue;
            if (IsDuplicate(actorNumber, command.Phrase)) continue;

            try
            {
                command.Callback(speaker);
                matched = true;
            }
            catch (Exception ex)
            {
                VoiceLibCore.Plugin.Log.LogError($"[VoiceLib] Command '{command.Phrase}' threw: {ex.Message}");
            }
        }

        if (matched)
            VoiceLibCore.Plugin.Log.LogInfo($"[VoiceLib] {speakerName} said \"{text}\".");
    }

    /// <summary>Vosk constrained grammar: every registered phrase plus "[unk]" as catch-all.</summary>
    internal static string BuildGrammarJson()
    {
        StringBuilder sb = new StringBuilder("[");
        bool first = true;
        foreach (string phrase in Commands.Select(c => c.Phrase).Distinct().OrderBy(p => p, StringComparer.Ordinal))
        {
            sb.Append(first ? "" : ", ").Append('"').Append(phrase.Replace("\"", "\\\"")).Append('"');
            first = false;
        }
        sb.Append(first ? "" : ", ").Append("\"[unk]\"");
        sb.Append(']');
        return sb.ToString();
    }

    private static bool IsDuplicate(int actorNumber, string phrase)
    {
        string key = actorNumber + "|" + phrase;
        float now = UnityEngine.Time.time;
        if (LastFire.TryGetValue(key, out float last) && (now - last) < DuplicateWindowSeconds) return true;
        LastFire[key] = now;
        return false;
    }

    /// <summary>Lower-cases and strips everything outside [a-z], spaces, ' and -.</summary>
    internal static string Normalize(string value)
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
    public static void Notification(string message, string color = "FFFFFF", bool sound = false)
    {
        VoiceLibCore.Plugin.Notification(message, color, sound);
    }
}