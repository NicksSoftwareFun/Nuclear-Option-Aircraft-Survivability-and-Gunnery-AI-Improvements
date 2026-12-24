using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace AIPilotTuning
{
    /// nose-pitch oscillation on the Ibis, the Tarantula and modded tilt-rotor / tilt-thrust aircraft.
    /// Causes found in the stock autopilots (AutopilotTiltwing / AutopilotHelo AutoAim, TerrainWarningSystem):
    ///  1. the terrain warning is re-checked every 0.5 s and snaps between on (full throttle, nacelles forced, flight
    ///     assist off, waypoint pushed up) and off: a pull-up / settle limit cycle in low flight near terrain;
    ///  2. while it is on, AutoAim adds the push to the waypoint on every frame, so it grows until the next refresh;
    ///  3. the tilt-wing waypoint is refreshed every 0.5 s with no smoothing (the helicopter one is smoothed over 1 s);
    ///  4. our own hold heights change in steps (1 Hz).
    /// Fixes (Logistics.PitchSmoothing): the push is applied once, not per frame; the tilt-wing waypoint is smoothed
    /// over 1 s; the hold height we pass changes smoothly. The warning's on/off itself is left alone: a fade would keep
    /// its full throttle and forced nacelles on longer.
    /// Logistics.PitchTrace logs, per tilt aircraft, the pitch swings of each minute (stock aircraft too).
    internal static class PitchFix
    {
        internal class St
        {
            public bool hasRaw; public GlobalPosition raw; public Vector3 smooth, smoothVel; public bool hasSmooth;
            public float alt = float.NaN, altT, lastUse;
            // trace
            public float fan = float.NaN, fanT; public int stockCuts, fanCuts; public bool lastCut;
            public float minuteAt, lastPitch = float.NaN, lastRate, extreme = float.NaN; public int swings, big; public float sumSq; public int n;
        }
        internal static readonly Dictionary<Autopilot, St> st = new Dictionary<Autopilot, St>();
        internal static readonly AccessTools.FieldRef<Autopilot, GlobalPosition> wpRef = AccessTools.FieldRefAccess<Autopilot, GlobalPosition>("waypoint");
        internal static readonly AccessTools.FieldRef<Autopilot, float> wpTimeRef = AccessTools.FieldRefAccess<Autopilot, float>("lastWaypointTime");
        internal static readonly AccessTools.FieldRef<Autopilot, TerrainWarningSystem> twRef = AccessTools.FieldRefAccess<Autopilot, TerrainWarningSystem>("terrainWarning");

        internal static St Get(Autopilot ap) { if (!st.TryGetValue(ap, out St s)) st[ap] = s = new St(); return s; }
        internal static bool On(Autopilot ap) => Tune.PitchSmoothing.Value && ap != null && ap.aircraft != null && Plugin.Active(ap.aircraft);

        internal static void Pre(Autopilot ap, ref float altitudeHold, bool followTerrain, bool tilt)
        {
            if (!On(ap)) return;
            St s = Get(ap);
            float now = Time.timeSinceLevelLoad;
            // 4: our hold height moves at most 10 m/s up, 4 m/s down (a real terrain rise is still caught by the warning)
            if (float.IsNaN(s.alt) || now - s.altT > 1f) s.alt = altitudeHold;
            else
            {
                float dt = now - s.altT;
                s.alt = Mathf.Clamp(altitudeHold, s.alt - 4f * dt, s.alt + 10f * dt);
            }
            s.altT = now; altitudeHold = s.alt;
            // 2 + 3: between refreshes, start from the stored (smoothed) waypoint, so the terrain push is added once and
            // never builds up; the fresh waypoint itself is caught in the TerrainWaypoint postfix below
            inAim = ap; inTilt = tilt;
            bool refresh = now - wpTimeRef(ap) > (tilt ? 0.5f : 1f);
            if (now - s.lastUse > 2f) { s.hasRaw = false; s.hasSmooth = false; }   // resumed after a gap: no stale target
            s.lastUse = now;
            if (!refresh && s.hasRaw)
            {
                if (tilt) { s.smooth = Vector3.SmoothDamp(s.smooth, s.raw.AsVector3(), ref s.smoothVel, 1f); wpRef(ap) = new GlobalPosition(s.smooth); }
                else wpRef(ap) = s.raw;
            }
        }

        internal static Autopilot inAim; internal static bool inTilt;

        /// The fresh waypoint of a refresh: kept as the raw target; the tilt-wing gets the smoothed one instead
        internal static void Fresh(Autopilot ap, ref GlobalPosition result)
        {
            if (inAim != ap || !On(ap)) return;
            St s = Get(ap);
            s.raw = result;
            if (!s.hasRaw || !s.hasSmooth) { s.smooth = result.AsVector3(); s.smoothVel = Vector3.zero; s.hasSmooth = true; }
            s.hasRaw = true;
            if (inTilt) result = new GlobalPosition(s.smooth);
        }

        internal static void Post(Autopilot ap, bool followTerrain, bool tilt)
        {
            if (Tune.PitchTrace.Value) Trace(ap);
            inAim = null;
        }

        private static readonly AccessTools.FieldRef<AutopilotHelo, bool> compoundRef = AccessTools.FieldRefAccess<AutopilotHelo, bool>("compoundHelo");
        private static readonly AccessTools.FieldRef<AutopilotHelo, float> nominalRef = AccessTools.FieldRefAccess<AutopilotHelo, float>("nominalRPM");
        private static readonly AccessTools.FieldRef<Autopilot, ControlInputs> inputsRef = AccessTools.FieldRefAccess<Autopilot, ControlInputs>("controlInputs");

        /// the Ibis pusher fans fight the nose-down attitude in low flight. The fans thrust along the airframe; the
        /// stock helicopter AutoAim (compound branch) runs them toward full whenever the destination is far, while it also
        /// tilts the nose down to gain speed (hover tilt up to 0.3 rad ~17 deg) and, above 43 m/s, points the nose at the
        /// low terrain waypoint. Full fans with the nose 10-17 deg down push the aircraft down by 17-29 % of their thrust,
        /// and above 80 m/s the collective is capped at 0.5, so it sinks. A rotor RPM droop of 5 rpm (high collective,
        /// pulling up) then cuts the fans straight to neutral (0.5) and back again when the RPM recovers: a thrust step
        /// each time, which pitches the airframe. Fix: the fans follow the stock aim but ease off as the nose drops
        /// below -3 deg near the ground (neutral by -15 deg), ease off in proportion to the RPM droop instead of the
        /// on/off cut, and change by at most 0.6 per second.
        internal static void Pusher(AutopilotHelo ap, GlobalPosition dest)
        {
            Aircraft a = ap.aircraft;
            if (a == null || !compoundRef(ap)) return;
            ControlInputs ci = inputsRef(ap);
            St s = Get(ap);
            float now = Time.timeSinceLevelLoad;
            float stock = ci.customAxis1;
            float droop = 0f;
            if (ap.rotorShafts != null && ap.rotorShafts.Length > 0)
            {
                foreach (var r in ap.rotorShafts) droop += Mathf.Min(r.GetRPM() - nominalRef(ap), 0f);
                droop /= ap.rotorShafts.Length;
            }
            bool cut = droop < -5f && stock == 0.5f;
            if (cut && !s.lastCut) s.stockCuts++;
            s.lastCut = cut;
            if (!On(ap)) { s.fan = stock; return; }
            if (Landing.Flying.TryGetValue(a, out Landing l) && l.phase >= Landing.Phase.Brake) { s.fan = stock; return; }   // our braking sets the fans
            float want = stock;
            if (cut)
            {
                // undo the on/off cut: rebuild the stock aim (num8) and ease it off with the droop instead
                Vector3 v = dest.AsVector3() - a.GlobalPosition().AsVector3();
                float num8 = Mathf.Max(0f, 0.5f + (v.magnitude - 300f) * 0.001f - a.speed * 0.02f);
                Vector3 rhs = v; rhs.y = 0f;
                if (Vector3.Dot(a.transform.forward, rhs) >= 0f)
                    want = 0.5f + (Mathf.Lerp(0.5f, 1f, Mathf.Clamp01(num8)) - 0.5f) * Mathf.Clamp01(1f - (-droop - 5f) / 10f);
            }
            if (want > 0.5f && a.radarAlt < 80f)
            {
                float pitch = -Mathf.DeltaAngle(0f, a.transform.eulerAngles.x);   // + nose up
                if (pitch < -3f) want = 0.5f + (want - 0.5f) * Mathf.Clamp01(1f - (-pitch - 3f) / 12f);
            }
            if (float.IsNaN(s.fan) || now - s.fanT > 1f) s.fan = stock;
            float dt = Mathf.Max(now - s.fanT, 0f);
            float was = s.fan;
            s.fan = Mathf.MoveTowards(s.fan, want, 0.6f * dt);
            if (was > 0.6f && s.fan <= 0.6f) s.fanCuts++;
            s.fanT = now;
            ci.customAxis1 = s.fan;
        }

        private static void Trace(Autopilot ap)
        {
            Aircraft a = ap.aircraft;
            if (a == null || a.rb == null) return;
            St s = Get(ap);
            float now = Time.timeSinceLevelLoad;
            float pitch = -Mathf.DeltaAngle(0f, a.transform.eulerAngles.x);
            float rate = a.rb.transform.InverseTransformDirection(a.rb.angularVelocity).x * Mathf.Rad2Deg;
            if (!float.IsNaN(s.lastPitch))
            {
                if (Mathf.Sign(rate) != Mathf.Sign(s.lastRate) && Mathf.Abs(rate - s.lastRate) > 0.5f)
                {
                    if (!float.IsNaN(s.extreme) && Mathf.Abs(pitch - s.extreme) > 3f) { s.swings++; if (Mathf.Abs(pitch - s.extreme) > 10f) s.big++; }
                    s.extreme = pitch;
                }
                s.sumSq += rate * rate; s.n++;
            }
            s.lastPitch = pitch; s.lastRate = rate;
            if (s.minuteAt <= 0f) s.minuteAt = now;
            if (now - s.minuteAt >= 60f)
            {
                TerrainWarningSystem tw = twRef(ap);
                Plugin.Log?.LogInfo($"[Pitch {a.unitName} #{a.persistentID}{(Plugin.Active(a) ? "" : " stock")}{(On(ap) ? " smoothed" : "")}] last {now - s.minuteAt:F0} s: {s.swings} pitch swings over 3 deg ({s.big} over 10), pitch rate rms {Mathf.Sqrt(s.sumSq / Mathf.Max(s.n, 1)):F1} deg/s, {a.speed * 1.944f:F0} kt, {a.radarAlt:F0} m{(ap is AutopilotHelo ? $", stock fan cuts on rotor droop {s.stockCuts}, fan drops below 0.6 {s.fanCuts}" : "")}");
                s.minuteAt = now; s.stockCuts = 0; s.fanCuts = 0; s.swings = 0; s.big = 0; s.sumSq = 0f; s.n = 0;
            }
        }
    }

    [HarmonyPatch(typeof(AutopilotTiltwing), "AutoAim")]
    internal static class PitchFix_Tiltwing
    {
        private static void Prefix(AutopilotTiltwing __instance, ref float altitudeHold, bool followTerrain)
        { try { PitchFix.Pre(__instance, ref altitudeHold, followTerrain, true); } catch (Exception e) { Plugin.Warn("PitchFix.Tilt.Pre", e); } }
        private static void Postfix(AutopilotTiltwing __instance, bool followTerrain)
        { try { PitchFix.Post(__instance, followTerrain, true); } catch (Exception e) { Plugin.Warn("PitchFix.Tilt.Post", e); } }
    }

    [HarmonyPatch(typeof(AutopilotHelo), "AutoAim", new[] { typeof(GlobalPosition), typeof(float), typeof(Vector3), typeof(Vector3), typeof(bool) })]
    internal static class PitchFix_Helo
    {
        private static void Prefix(AutopilotHelo __instance, ref float altitudeHold, bool followTerrain)
        { try { PitchFix.Pre(__instance, ref altitudeHold, followTerrain, false); } catch (Exception e) { Plugin.Warn("PitchFix.Helo.Pre", e); } }
        private static void Postfix(AutopilotHelo __instance, bool followTerrain, GlobalPosition toDestination)
        {
            try { PitchFix.Pusher(__instance, toDestination); } catch (Exception e) { Plugin.Warn("PitchFix.Helo.Pusher", e); }
            try { PitchFix.Post(__instance, followTerrain, false); } catch (Exception e) { Plugin.Warn("PitchFix.Helo.Post", e); }
        }
    }

    [HarmonyPatch(typeof(Autopilot), nameof(Autopilot.TerrainWaypoint))]
    internal static class PitchFix_Waypoint
    {
        private static void Postfix(Autopilot __instance, ref GlobalPosition __result)
        { try { PitchFix.Fresh(__instance, ref __result); } catch (Exception e) { Plugin.Warn("PitchFix.Waypoint", e); } }
    }
}
