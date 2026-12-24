using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace AIPilotTuning
{
    /// 0.8.53 (Breakout 8 AI): Boscali Shard Class Corvettes sat 7-15 km off Vigil Cay Naval Airbase and shot down 28
    /// Primeva aircraft, nearly all within 10 km of the base, climbing out or coming in to land.
    /// A known enemy surface threat (ship or air defence site, our side's tracking only) whose reach covers one of our
    /// airbases "covers" that base. Then:
    ///  1. base defence: anyone who can hit it from outside its reach gives it a high priority;
    ///  2. departure: after take-off from a covered base, stay on the deck heading straight away from it until out of reach;
    ///  3. arrival: landing aircraft divert to another suitable friendly base that is not covered, if there is one;
    ///  4. light aircraft that cannot outrange it leave targets inside its reach alone.
    internal static class Bases
    {
        /// The known threat covering this airbase (the one reaching furthest over it), if any.
        internal static bool Covered(FactionHQ hq, Airbase ab, out Threat cover)
        {
            cover = default;
            if (hq == null || ab == null || ab.center == null) return false;
            Vector3 c = ab.center.position;
            float best = 0f;
            foreach (Threat t0 in Memory.Known(hq))
            {
                Threat t = t0;
                if (t.fighter || t.unit == null) continue;
                // 0.8.56: the unit's own weapons; a radar truck borrows its launchers' reach (Memory.SiteRange) but
                // cannot be the thing covering the base
                float reach = Memory.SurfaceRange(t.unit);
                if (reach < 500f) continue;
                t.range = Mathf.Min(reach, 60000f);
                float over = t.range - Geo.FlatDist(t.pos, c);
                if (over > best) { best = over; cover = t; }
            }
            return best > 0f;
        }

        private static IEnumerable<Airbase> Own(FactionHQ hq)
        {
            foreach (Airbase ab in hq.GetAirbases()) if (ab != null) yield return ab;
        }

        private static readonly Dictionary<FactionHQ, KeyValuePair<float, List<KeyValuePair<Airbase, Threat>>>> coveredCache = new Dictionary<FactionHQ, KeyValuePair<float, List<KeyValuePair<Airbase, Threat>>>>();

        /// Our airbases that a known threat covers, with the covering threat (cached for 1 s).
        internal static List<KeyValuePair<Airbase, Threat>> CoveredBases(FactionHQ hq)
        {
            float now = Time.timeSinceLevelLoad;
            if (coveredCache.TryGetValue(hq, out var c) && now - c.Key < 1f && now >= c.Key) return c.Value;
            var list = new List<KeyValuePair<Airbase, Threat>>();
            foreach (Airbase ab in Own(hq)) if (Covered(hq, ab, out Threat t)) list.Add(new KeyValuePair<Airbase, Threat>(ab, t));
            coveredCache[hq] = new KeyValuePair<float, List<KeyValuePair<Airbase, Threat>>>(now, list);
            return list;
        }

        /// Our weapon outreaches this threat (or is an anti-radiation / anti-ship missile that is made for it).
        private static bool Outreaches(WeaponInfo wi, Threat t)
        {
            if (wi == null || wi.gun) return false;
            if (wi.effectiveness.antiRadar >= 0.5f) return true;
            if (t.unit is Ship && wi.missile && wi.targetRequirements.maxAltitude > 0f && wi.targetRequirements.maxAltitude <= 60f && wi.targetRequirements.maxRange >= 50000f) return true;
            return wi.targetRequirements.maxRange >= t.range * 0.95f;
        }

        private static bool AnyOutreach(Aircraft ac, Threat t)
        {
            foreach (WeaponStation ws in ac.weaponStations)
                if (ws != null && ws.Ammo > 0 && Outreaches(ws.WeaponInfo, t)) return true;
            return false;
        }

        private class Note { public float defLog = -1000f, lightLog = -1000f; }
        private static readonly ConditionalWeakTable<Aircraft, Note> notes = new ConditionalWeakTable<Aircraft, Note>();

        /// Target weight: base defence first (items 1 and 4).
        internal static float Weight(Aircraft ac, WeaponInfo wi, Unit u)
        {
            if (!Tune.BaseDefenceOn.Value || ac == null || u == null || u is Aircraft || u is Missile) return 1f;
            FactionHQ hq = ac.NetworkHQ;
            if (hq == null) return 1f;
            float w = 1f;
            foreach (var cb in CoveredBases(hq))
            {
                Airbase ab = cb.Key; Threat t = cb.Value;
                if (t.unit == u)
                {
                    if (Outreaches(wi, t))
                    {
                        Note n = notes.GetOrCreateValue(ac);
                        if (Time.timeSinceLevelLoad - n.defLog > 60f)
                        {
                            n.defLog = Time.timeSinceLevelLoad;
                            Plugin.Decision(ac, $"BASE DEFENCE: {u.unitName} covers our {Name(ab)} ({Geo.FlatDist(t.pos, ab.center.position) / 1000f:F1} km from it, reach {t.range / 1000f:F1} km) and our {wi.weaponName} outreaches it -> priority target");
                        }
                        w = Mathf.Max(w, Tune.BaseDefencePriority.Value);
                    }
                    continue;
                }
                // item 4: a light aircraft that cannot outreach the covering threat keeps out of its reach
                if (Water.Light(ac) && !AnyOutreach(ac, t) && hq.TryGetKnownPosition(u, out GlobalPosition gp) && Geo.FlatDist(gp.ToLocalPosition(), t.pos) < t.range * 1.1f)
                {
                    Note n = notes.GetOrCreateValue(ac);
                    if (Time.timeSinceLevelLoad - n.lightLog > 60f)
                    {
                        n.lightLog = Time.timeSinceLevelLoad;
                        Plugin.Decision(ac, $"BASE DEFENCE: {u.unitName} is inside the reach of {t.unit.unitName} that covers our {Name(ab)}, and nothing we carry outreaches it -> targets on the far side first");
                    }
                    w = Mathf.Min(w, 0.1f);
                }
            }
            return w;
        }

        internal static string Name(Airbase ab) => ab?.SavedAirbase?.DisplayName ?? ab?.name ?? "base";

        // ------------------------------------------------------------------ item 2: departure from a covered base
        private class Dep { public float groundT = -1000f; public Vector3 groundPos; public Unit from; public float logT = -1000f; public bool done; public float maskT = -1000f; public bool masked, loggedMasked; public Vector3 maskDir; }
        private static readonly ConditionalWeakTable<Aircraft, Dep> deps = new ConditionalWeakTable<Aircraft, Dep>();

        internal static void TookOff(Aircraft ac)
        {
            if (ac == null) return;
            Dep d = deps.GetOrCreateValue(ac);
            d.groundT = Time.timeSinceLevelLoad; d.groundPos = ac.transform.position; d.done = false; d.from = null;
        }

        /// Called from every AutoAim; returns true when the destination was changed.
        internal static bool Depart(Aircraft ac, ref GlobalPosition dest, bool missileInbound)
        {
            if (!Tune.BaseDefenceOn.Value || ac == null) return false;
            Dep d = deps.GetOrCreateValue(ac);
            float now = Time.timeSinceLevelLoad;
            if (d.done || now - d.groundT > 180f || missileInbound) return false;
            FactionHQ hq = ac.NetworkHQ;
            if (hq == null) return false;
            Airbase ab = hq.GetNearestAirbase(d.groundPos);
            if (ab == null || Geo.FlatDist(ab.center.position, d.groundPos) > 3000f || !Covered(hq, ab, out Threat t)) { d.done = true; return false; }
            Vector3 me = ac.transform.position;
            float dist = Geo.FlatDist(t.pos, me);
            if (dist > t.range * 1.05f) { d.done = true; Plugin.Decision(ac, $"DEPART: out of reach of {t.unit.unitName} ({dist / 1000f:F1} km) -> own route"); return false; }
            Vector3 away = Geo.Flat(me - t.pos);
            away = away.sqrMagnitude > 1f ? away.normalized : Geo.Flat(ac.transform.forward).normalized;
            float h = Mathf.Max(60f, Tune.BaseDepartHeight.Value);
            Vector3 aim = me + away * 6000f;
            aim.y = Geo.Ground(aim) + h;
            // 0.8.72: prefer a heading whose 3 km and 6 km points are hidden from the covering unit by terrain
            if (now - d.maskT > 5f)
            {
                d.maskT = now; d.masked = false;
                Vector3 eye = t.pos; eye.y = Mathf.Max(eye.y, Geo.Ground(eye)) + 15f;
                float best = float.MaxValue;
                for (int a = -100; a <= 100; a += 10)
                {
                    Vector3 dir = Quaternion.Euler(0f, a, 0f) * away;
                    int hidden = 0;
                    foreach (float r in new[] { 3000f, 6000f })
                    {
                        Vector3 p = me + dir * r; p.y = Geo.Ground(p) + h;
                        if (WaterManager.IsUnderWater(new Vector3(p.x, Geo.Ground(p), p.z)) && Geo.FlatDist(p, t.pos) < dist) continue;
                        if (!Geo.Los(eye, p)) hidden++;
                    }
                    float score = (2 - hidden) * 1000f + Mathf.Abs(a);
                    if (score < best) { best = score; d.maskDir = dir; d.masked = hidden == 2; }
                }
            }
            if (d.masked)
            {
                aim = me + d.maskDir * 6000f;
                aim.y = Geo.Ground(aim) + h;
            }
            dest = aim.ToGlobalPosition();
            if (d.from != t.unit || now - d.logT > 20f || d.masked != d.loggedMasked)
            {
                d.from = t.unit; d.logT = now; d.loggedMasked = d.masked;
                Plugin.Decision(ac, $"DEPART: {Name(ab)} is covered by {t.unit.unitName} ({dist / 1000f:F1} km, reach {t.range / 1000f:F1} km) -> on the deck, {(d.masked ? $"behind terrain ({Vector3.SignedAngle(away, d.maskDir, Vector3.up):F0} deg off straight away)" : "straight away from it (no masked heading)")}, until out of reach");
            }
            return true;
        }

        // ------------------------------------------------------------------ item 3: divert from a covered base
        [ThreadStatic] internal static Aircraft landing;
        private static readonly ConditionalWeakTable<Aircraft, Airbase[]> lastDivert = new ConditionalWeakTable<Aircraft, Airbase[]>();

        internal static Airbase Divert(Aircraft ac, Airbase chosen, RunwayQuery query)
        {
            if (!Tune.BaseDefenceOn.Value || ac == null || chosen == null || !Plugin.Active(ac)) return chosen;
            FactionHQ hq = ac.NetworkHQ;
            if (hq == null || !Covered(hq, chosen, out Threat t)) return chosen;
            Vector3 me = ac.transform.position;
            float dc = Geo.FlatDist(chosen.center.position, me);
            Airbase best = null; float bd = float.MaxValue;
            foreach (Airbase ab in Own(hq))
            {
                if (ab == chosen || !ab.IsSuitable(query) || Covered(hq, ab, out _)) continue;
                float d = Geo.FlatDist(ab.center.position, me);
                if (d > Mathf.Max(dc * 2.5f, dc + 40000f)) continue; // fuel: not a cross-map trip
                if (d < bd) { bd = d; best = ab; }
            }
            if (best == null) return chosen;
            if (lastDivert.TryGetValue(ac, out Airbase[] prev) && prev[0] == best) return best;
            lastDivert.Remove(ac); lastDivert.Add(ac, new[] { best });
            Plugin.Decision(ac, $"DIVERT: {Name(chosen)} is covered by {t.unit.unitName} -> landing at {Name(best)} ({bd / 1000f:F1} km) instead");
            return best;
        }
    }

    [HarmonyPatch(typeof(AIPilotTakeoffState), nameof(AIPilotTakeoffState.EnterState))]
    internal static class AIPilotTakeoffState_EnterState_Depart
    {
        private static void Postfix(Pilot pilot) { try { if (pilot != null) Bases.TookOff(pilot.aircraft); } catch { } }
    }

    [HarmonyPatch(typeof(AIHeloTakeoffState), nameof(AIHeloTakeoffState.EnterState))]
    internal static class AIHeloTakeoffState_EnterState_Depart
    {
        private static void Postfix(Pilot pilot) { try { if (pilot != null) Bases.TookOff(pilot.aircraft); } catch { } }
    }

    [HarmonyPatch(typeof(AIPilotLandingState), "LandingState_SearchAirbase")]
    internal static class AIPilotLandingState_Search_Divert
    {
        private static void Prefix(AIPilotLandingState __instance) { Bases.landing = H.aircraft(__instance); }
        private static void Postfix() { Bases.landing = null; }
    }

    [HarmonyPatch(typeof(AIHeloLandingState), nameof(AIHeloLandingState.EnterState))]
    internal static class AIHeloLandingState_EnterState_Divert
    {
        private static void Prefix(Pilot pilot) { Bases.landing = pilot != null ? pilot.aircraft : null; }
        private static void Postfix() { Bases.landing = null; }
    }

    [HarmonyPatch(typeof(FactionHQ), nameof(FactionHQ.TryGetNearestAirbase), new[] { typeof(Vector3), typeof(float), typeof(Airbase), typeof(RunwayQuery) },
        new[] { ArgumentType.Normal, ArgumentType.Normal, ArgumentType.Out, ArgumentType.Normal })]
    internal static class FactionHQ_TryGetNearestAirbase_Divert
    {
        private static void Postfix(ref Airbase nearestAirbase, RunwayQuery query, bool __result)
        {
            Aircraft ac = Bases.landing;
            if (ac == null || !__result || nearestAirbase == null) return;
            Bases.landing = null; // once per landing decision
            try { nearestAirbase = Bases.Divert(ac, nearestAirbase, query); }
            catch (Exception e) { Plugin.Warn("divert", e); }
        }
    }
}
