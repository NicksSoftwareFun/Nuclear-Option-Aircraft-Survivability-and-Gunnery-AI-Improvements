using System.Runtime.CompilerServices;
using UnityEngine;

namespace AIPilotTuning
{
    /// Helicopters right after lift-off. In the 0.8.17 Escalation five helicopters (Ibis, 2 Chicanes, 2 Tarantulas,
    /// one with a vehicle slung under it) flew into the ground 15-40 s after starting a low nap-of-the-earth leg from
    /// their base. Low legs wait until we are clear of the place we lifted off from.
    internal static class Departure
    {
        private class Rec { public float t; public GlobalPosition pos; }
        private static readonly ConditionalWeakTable<Aircraft, Rec> table = new ConditionalWeakTable<Aircraft, Rec>();

        internal const float SafeHeight = 60f;

        /// True for the first 45 s and the first 2.5 km after we were last sitting on the ground.
        internal static bool Departing(Aircraft ac)
        {
            if (ac == null) return false;
            float now = Time.timeSinceLevelLoad;
            Rec r = table.GetValue(ac, k => new Rec { t = now, pos = k.GlobalPosition() });
            if (ac.radarAlt < 3f && ac.speed < 5f) { r.t = now; r.pos = ac.GlobalPosition(); return true; }
            return now - r.t < 45f || Geo.FlatDist(r.pos.ToLocalPosition(), ac.transform.position) < 2500f;
        }

        /// A low height, raised to a safe height while departing.
        internal static float Low(Aircraft ac, float h) => Departing(ac) ? Mathf.Max(h, SafeHeight) : h;
    }
}
