using System.Collections.Generic;

namespace PEAKBending.Voice
{
    /// <summary>
    /// PEAK's bending commands, declared with the framework API.
    ///
    ///   VoiceCommands.Add("boom", BoomMethod);              // method group
    ///   VoiceCommands.Add("boom", () => Boom());            // the style you asked for
    ///   VoiceCommands.Add("boom", ctx => Boom(ctx.Caster)); // when you need who spoke
    ///
    /// Editing a line here changes both the Vosk grammar and the trigger, so there is
    /// one place to keep in sync. Install() is called once before the listener starts.
    /// </summary>
    public static class PEAKVoiceCommands
    {
        // Shared bending state, keyed by actor number.
        public static readonly HashSet<int> PlayersHoldingWall = new HashSet<int>();
        public static readonly HashSet<int> PlayersGliding = new HashSet<int>();
        public static readonly Dictionary<int, float> GlideDeltaAccumulators = new Dictionary<int, float>();

        private static bool _installed;

        public static void Install()
        {
            if (_installed) return;
            _installed = true;

            // ---- earth ----
            VoiceCommands.Add("wall", () => RaiseWall(), "raise wall").When(EarthEnabled);
            VoiceCommands.Add("push", () => PushWall(), "push wall").When(EarthEnabled);
            VoiceCommands.Add("hold", () => ToggleHoldWall(), "hold wall").Continuous().When(EarthEnabled);
            VoiceCommands.Add(new[] { "flip", "ceiling", "rotate" }, () => RotateWall(), "rotate wall").When(EarthEnabled);
            VoiceCommands.Add("close", () => CloseWallOrGrab(), "close").Continuous();
            VoiceCommands.Add("abracadabra", () => Abracadabra(), "abracadabra").When(EarthEnabled);
            VoiceCommands.Add("experimental", () => Experimental(), "experimental").When(EarthEnabled);

            // ---- water / fire / air ----
            VoiceCommands.Add("wave", () => Wave(), "wave").When(ctx => PEAKBendingVoiceListener.EnableWave.Value);
            VoiceCommands.Add("fireball", () => Fireball(), "fireball").When(ctx => PEAKBendingVoiceListener.EnableFire.Value);
            VoiceCommands.Add("glide", () => ToggleGlide(), "glide").Continuous().When(ctx => PEAKBendingVoiceListener.EnableAirGrab.Value);
            VoiceCommands.Add("stop", () => StopBending(), "stop").Continuous();

            Plugin.Log.LogInfo($"[VoiceCommands] Installed {VoiceCommands.All.Count} voice commands: {string.Join(", ", VoiceCommands.GrammarWords)}");
        }

        private static bool EarthEnabled(VoiceCommandContext ctx) => PEAKBendingVoiceListener.EnableEarth.Value;

        // ---- command bodies (same behaviour as the old if/else chain) --------

        private static void RaiseWall()
            => Current.Component<EarthWall>()?.RaiseWall(Current.Caster);

        private static void PushWall()
            => Current.Component<EarthWall>()?.PushWall(Current.Caster);

        private static void ToggleHoldWall()
        {
            int actor = Current.ActorNumber;
            if (PlayersHoldingWall.Contains(actor))
            {
                PlayersHoldingWall.Remove(actor);
                Current.Component<EarthWall>()?.ReleaseWall(Current.Caster);
            }
            else PlayersHoldingWall.Add(actor);
        }

        private static void RotateWall()
            => Current.Component<EarthWall>()?.RotateWallToCeiling(Current.Caster);

        private static void Abracadabra()
            => Current.Component<EarthWall>()?.DeSpawnAll();

        private static void Experimental()
            => Current.Component<EarthWall>()?.ToggleExperimentalVoice();

        private static void Wave()
            => Current.Component<WaveAttack>()?.Execute(Current.Caster);

        private static void Fireball()
            => PEAKBendingVoiceListener.ExecuteVoiceExplosion(Current.Caster, Current.IsMe);

        private static void CloseWallOrGrab()
        {
            int actor = Current.ActorNumber;
            if (EarthEnabled(Current) && PlayersHoldingWall.Contains(actor))
            {
                Current.Component<EarthWall>()?.CloseWall(Current.Caster);
                return;
            }

            AirGrab? airComp = Current.Component<AirGrab>();
            if (airComp == null || !PEAKBendingVoiceListener.EnableAirGrab.Value) return;

            if (AirGrab.grabDistanceByCharacter != null)
            {
                if (AirGrab.grabDistanceByCharacter.TryGetValue(Current.Caster, out float currentDist))
                    AirGrab.grabDistanceByCharacter[Current.Caster] = (currentDist < 0f) ? airComp.defaultGrabDistance : -1f;
                else
                    AirGrab.grabDistanceByCharacter[Current.Caster] = airComp.defaultGrabDistance;
            }
        }

        private static void ToggleGlide()
        {
            int actor = Current.ActorNumber;
            if (PlayersGliding.Contains(actor))
            {
                PlayersGliding.Remove(actor);
                Current.Component<AirGrab>()?.ResetCharacterTimer(Current.Caster);
                GlideDeltaAccumulators.Remove(actor);
            }
            else PlayersGliding.Add(actor);
        }

        private static void StopBending()
        {
            int actor = Current.ActorNumber;
            if (PlayersHoldingWall.Contains(actor))
            {
                PlayersHoldingWall.Remove(actor);
                Current.Component<EarthWall>()?.ReleaseWall(Current.Caster);
            }
            if (PlayersGliding.Contains(actor))
            {
                PlayersGliding.Remove(actor);
                Current.Component<AirGrab>()?.ResetCharacterTimer(Current.Caster);
                GlideDeltaAccumulators.Remove(actor);
            }
        }

        // The context of the command currently running. VoiceCommandRunner invokes one
        // callback at a time on the main thread, so a single static is enough (and it is
        // set/cleared around every call).
        internal static VoiceCommandContext? CurrentContext;
        private static VoiceCommandContext Current => CurrentContext!;
    }
}
