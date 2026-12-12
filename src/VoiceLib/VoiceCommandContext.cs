using pworld.Scripts;
using UnityEngine;

namespace PEAKBending.Voice
{
    public sealed class VoiceCommandContext
    {
        public int ActorNumber { get; internal set; }
        public Character Caster = null!;
        public bool IsMe { get; internal set; }
        public string CasterName = "";

        /// <summary>The trigger phrase that hit this command (a transcript may hold several).</summary>
        public string MatchedPhrase = "";

        /// <summary>The full recognised sentence, e.g. "wall push".</summary>
        public string Transcript = "";

        /// <summary>The object that carries WaveAttack / EarthWall / AirGrab.</summary>
        public GameObject Owner = null!;

        public T? Component<T>() where T : Component => Owner != null ? Owner.GetComponent<T>() : null;
    }
}
