using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace AIPilotTuning
{
    /// "Use the same heatmap danger system to flag open water, which is dangerous to spend time over without
    /// good reason, because they could stay on their current island and engage targets there."
    /// A static land/water grid (500 m cells, filled lazily from the terrain, reset per map) gives the km of open water
    /// on the straight line to a target. Target scores are divided by (1 + CostPerKm x water km), fully for helicopters
    /// and light attack types, scaled by FastJetFactor for everyone else. Ships keep their score when we carry an
    /// anti-ship weapon or the ship is close (a direct threat). Own-side knowledge only: known positions.
    internal static class Water
    {
        private const float Cell = 500f;
        private static readonly Dictionary<long, bool> land = new Dictionary<long, bool>();
        private static int scene = -1;

        private static bool LandAt(Vector3 local)
        {
            int sc = UnityEngine.SceneManagement.SceneManager.GetActiveScene().handle;
            if (sc != scene) { land.Clear(); scene = sc; }
            Vector3 g = local.ToGlobalPosition().AsVector3();
            int cx = Mathf.FloorToInt(g.x / Cell), cz = Mathf.FloorToInt(g.z / Cell);
            long k = ((long)cx << 32) ^ (uint)cz;
            if (land.TryGetValue(k, out bool l)) return l;
            l = Geo.Land(local);
            land[k] = l;
            return l;
        }

        /// Km of open water on the flat line from a to b (first 40 km).
        internal static float Km(Vector3 a, Vector3 b)
        {
            Vector3 d = Geo.Flat(b - a);
            float len = Mathf.Min(d.magnitude, 40000f);
            if (len < Cell) return 0f;
            d.Normalize();
            int wet = 0;
            for (float s = Cell * 0.5f; s < len; s += Cell) if (!LandAt(a + d * s)) wet++;
            return wet * Cell / 1000f;
        }

        internal static bool Light(Aircraft ac)
        {
            Pilot p = ac.pilots != null && ac.pilots.Length > 0 ? ac.pilots[0] : null;
            if (p?.currentState is AIHeloCombatState) return true;
            string n = ac.unitName ?? "";
            foreach (string t in Tune.WaterLightTypes.Value.Split(','))
            {
                string tt = t.Trim();
                if (tt.Length > 0 && n.IndexOf(tt, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        private static bool AntiShip(WeaponInfo wi) =>
            wi != null && wi.missile && wi.targetRequirements.maxAltitude > 0f && wi.targetRequirements.maxAltitude <= 60f
            && wi.targetRequirements.maxRange >= 50000f && wi.effectiveness.antiRadar < 0.5f;

        // per aircraft, the scores of the current target search: raw (before the water cost) and the water km
        private class Search { public readonly Dictionary<Unit, KeyValuePair<float, float>> raw = new Dictionary<Unit, KeyValuePair<float, float>>(); public float logged = -1000f; }
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Aircraft, Search> searches = new System.Runtime.CompilerServices.ConditionalWeakTable<Aircraft, Search>();

        internal static void Begin(Aircraft ac) { if (ac != null) searches.GetOrCreateValue(ac).raw.Clear(); }

        /// Multiplier for a target score; records the raw score for the WATER log.
        internal static float Weight(Aircraft ac, WeaponInfo wi, Unit u, float rawScore)
        {
            if (!Tune.WaterOn.Value || u == null || ac.NetworkHQ == null) return 1f;
            // 0.8.53 (Breakout): aircraft and missiles fly over water; the cost is for ground and ship targets only
            if (u is Aircraft || u is Missile) return 1f;
            if (!ac.NetworkHQ.TryGetKnownPosition(u, out GlobalPosition g)) return 1f;
            Vector3 at = g.ToLocalPosition();
            float dist = Geo.FlatDist(at, ac.transform.position);
            if (u is Ship && (AntiShip(wi) || dist < 8000f)) return 1f;
            float km = Km(ac.transform.position, at);
            if (km <= 0.5f) { Note(ac, u, rawScore, 0f); return 1f; }
            float k = Tune.WaterCostPerKm.Value * (Light(ac) ? 1f : Tune.WaterFastJetFactor.Value);
            Note(ac, u, rawScore, km);
            return 1f / (1f + k * km);
        }

        private static void Note(Aircraft ac, Unit u, float raw, float km)
        {
            Search s = searches.GetOrCreateValue(ac);
            if (!s.raw.TryGetValue(u, out var prev) || raw > prev.Key) s.raw[u] = new KeyValuePair<float, float>(raw, km);
        }

        internal static void End(Aircraft ac, Unit chosen)
        {
            if (ac == null || !searches.TryGetValue(ac, out Search s) || s.raw.Count == 0) return;
            float now = Time.timeSinceLevelLoad;
            if (now - s.logged < 60f) return;
            if (chosen != null && !s.raw.ContainsKey(chosen)) return; // an air target: water does not apply
            float chosenRaw = 0f, chosenKm = 0f;
            if (chosen != null && s.raw.TryGetValue(chosen, out var c)) { chosenRaw = c.Key; chosenKm = c.Value; }
            Unit over = null; float overRaw = chosenRaw, overKm = 0f;
            foreach (var kv in s.raw)
                if (kv.Value.Value > chosenKm + 1f && kv.Value.Key > overRaw * 1.05f) { over = kv.Key; overRaw = kv.Value.Key; overKm = kv.Value.Value; }
            if (over == null) return;
            s.logged = now;
            Plugin.Decision(ac, chosen != null
                ? (chosenKm < 0.5f
                    ? $"WATER: stay on this landmass -> {chosen.unitName} instead of {over.unitName} across {overKm:F1} km of open water"
                    : $"WATER: less open water -> {chosen.unitName} ({chosenKm:F1} km of water) instead of {over.unitName} ({overKm:F1} km)")
                : $"WATER: {over.unitName} is across {overKm:F1} km of open water and not worth it -> no target over there");
        }
    }

    [HarmonyPatch(typeof(CombatAI), nameof(CombatAI.ChooseHQTarget))]
    internal static class CombatAI_ChooseHQTarget_Water
    {
        private static void Prefix(Unit searcher)
        {
            if (searcher is Aircraft ac && Plugin.Active(ac)) Water.Begin(ac);
        }

        private static void Postfix(Unit searcher, CombatAI.TargetSearchResults __result)
        {
            try { if (searcher is Aircraft ac && Plugin.Active(ac) && Tune.WaterOn.Value) Water.End(ac, __result.target); }
            catch (Exception e) { Plugin.Write("water log failed: " + e.Message); }
        }
    }
}
