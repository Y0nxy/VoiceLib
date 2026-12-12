using System;
using System.Collections.Generic;
using pworld.Scripts;
using UnityEngine;

namespace PEAKBending.Voice
{
    /// <summary>
    /// Turns a recognised transcript into method calls. Runs on the main thread.
    /// </summary>
    public static class VoiceCommandRunner
    {
        private static readonly Dictionary<string, float> LastFire = new Dictionary<string, float>();
        private static readonly Dictionary<string, string> LastText = new Dictionary<string, string>();

        /// <summary>True if at least one command method was invoked.</summary>
        public static bool Execute(PEAKBendingVoiceListener listener, int actorNumber, Character caster, bool isMe, string transcript, string casterName)
        {
            VoiceCommandContext ctx = new VoiceCommandContext
            {
                ActorNumber = actorNumber,
                Caster = caster,
                IsMe = isMe,
                CasterName = casterName,
                Transcript = transcript,
                Owner = listener.gameObject,
            };
            VoiceCommands.PendingContext = ctx;

            List<VoiceCommands.VoiceMatch> matches = VoiceCommands.FindMatches(transcript);
            bool any = false;

            foreach (VoiceCommands.VoiceMatch match in matches)
            {
                if (match.Command.Callback == null) continue;
                if (VoiceCommands.ShouldThrottle(match.Command, transcript, LastFire, LastText)) continue;

                ctx.MatchedPhrase = match.MatchedPhrase;
                PEAKVoiceCommands.CurrentContext = ctx;
                try
                {
                    match.Command.Callback(ctx);
                    any = true;
                }
                catch (Exception ex)
                {
                    Plugin.Log.LogError($"[VoiceCommands] '{match.Command.Name}' threw: {ex.Message}");
                }
                finally
                {
                    PEAKVoiceCommands.CurrentContext = null;
                }
            }

            VoiceCommands.PendingContext = null;
            return any;
        }

        /// <summary>Clears duplicate-suppression memory (map change, listener teardown).</summary>
        public static void ResetHistory()
        {
            LastFire.Clear();
            LastText.Clear();
        }
    }
}
