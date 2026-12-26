using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace AIPilotTuning
{
    // Laser crew station (1.0). The laser on the EW-25 Medusa (120 kW internal mount) and the C-75 Mercator (1.1 MW nose
    // mount), and on any other aircraft with a laser, is run by its own crew member like a crewed turret. It is only used
    // within 10 km and never takes the capacitor under half, so ECM keeps the other half.
    // Stock picks the laser only in the pilot's 5 s target assessment, which tuned aircraft skip while a plugin mode runs
    // (Hooks.cs AssessHQTargets prefix); a Medusa under missile attack is usually in Egress, so the laser sat idle.
    // Now the crew runs it from the plugin's Update for every tuned aircraft with an energy weapon, in any pilot state
    // (combat, transport, landing): the pilot's weapon selection and mode never matter and the pilot never steers for
    // it (the pilot's own target assessment no longer selects the laser, see Threats.cs AnalyzeTarget).
    // Targets in order: missiles aimed at us; missiles aimed at friendly aircraft within reach; then, like a stock crew
    // turret, the best other enemy unit within reach by the game's own target analysis (aircraft, rockets, vehicles).
    internal static class LaserDefence
    {
        private class St
        {
            public Unit tgt, protect;
            public int tier;
            public string name;
            public float since, nextScan, lastSet, holdLog = -100f, lastFire = -100f;
            public bool holding;
            public Vector3 lastM, lastP;
            public int engaged, downed;
            public readonly Dictionary<Unit, float> skip = new Dictionary<Unit, float>();
        }

        private static readonly ConditionalWeakTable<Aircraft, St> states = new ConditionalWeakTable<Aircraft, St>();
        private static readonly HashSet<string> announced = new HashSet<string>();
        private static readonly FieldInfo laserMaxAngle = AccessTools.Field(typeof(Laser), "maxAngle");
        internal static bool Scoring;   // true while the crew scores targets (the pilot-side laser block stays off)
        private static St State(Aircraft ac) => states.GetOrCreateValue(ac);

        internal static WeaponStation Station(Aircraft ac)
        {
            if (ac?.weaponStations == null) return null;
            foreach (WeaponStation ws in ac.weaponStations)
                if (ws?.WeaponInfo != null && ws.WeaponInfo.energy && ws.Ammo > 0 && IsLaser(ws)) return ws;
            return null;
        }

        // 1.0: jamming pods (AEC-124, Radar Jamming Pod) are energy weapons too; they were picked as the
        // "laser" (LASER CREW / hold-fire lines, pilot blocked from selecting them). Only a station with a Laser counts.
        private static bool IsLaser(WeaponStation ws)
        {
            if (ws?.Weapons == null) return false;
            foreach (Weapon w in ws.Weapons) if (w is Laser l && l != null) return true;
            return false;
        }

        /// The pilot's own target choice leaves an energy weapon to the crew.
        internal static bool CrewOwned(Aircraft ac, WeaponStation ws) =>
            Tune.LaserDefenceOn.Value && !Scoring && ws?.WeaponInfo != null && ws.WeaponInfo.energy && ac != null && ac.Player == null && IsLaser(ws);

        private static float Charge(Aircraft ac) => ac.GetPowerSupply() != null ? ac.GetPowerSupply().GetCharge() : 0f;
        private static float Reach(WeaponInfo wi) => Mathf.Min(wi.targetRequirements.maxRange, Tune.LaserMaxKm.Value * 1000f);

        internal static void Update()
        {
            if (!Plugin.IsHost || !Tune.LaserDefenceOn.Value) return;
            try
            {
                foreach (Unit u in UnitRegistry.allUnits)
                    if (u is Aircraft ac && !ac.disabled && ac.Player == null && Plugin.Active(ac) && ac.weaponManager != null)
                    {
                        WeaponStation ws = Station(ac);
                        if (ws != null) Run(ac, ws);
                    }
            }
            catch (System.Exception e) { Plugin.Warn("LaserDefence", e); }
        }

        private static void Run(Aircraft ac, WeaponStation ws)
        {
            St st = State(ac);
            WeaponInfo wi = ws.WeaponInfo;
            float R = Reach(wi);
            float now = Time.timeSinceLevelLoad;
            Vector3 me = ac.transform.position;
            if (announced.Add(ac.definition.unitName + "/" + wi.weaponName))
                Plugin.Decision(ac, $"LASER CREW station: {wi.weaponName}, reach {R / 1000f:F1} km (weapon {wi.targetRequirements.maxRange / 1000f:F1} km), holds fire under {Tune.LaserMinCharge.Value * 100f:F0}% charge -> own crew, engages on its own");

            // capacitor: the laser never takes the charge under half; ECM and the jamming pods keep the rest
            float ch = Charge(ac);
            if (!st.holding && ch < Tune.LaserMinCharge.Value)
            {
                st.holding = true;
                if (now - st.holdLog > 10f) { st.holdLog = now; Plugin.Decision(ac, $"LASER DEFENCE: {((object)st.tgt != null ? st.name : "laser")} -> hold fire, charge {ch * 100f:F0}% (the rest is kept for ECM)"); }
            }
            else if (st.holding && ch >= Tune.LaserResumeCharge.Value)
            {
                st.holding = false;
                Plugin.Decision(ac, $"LASER DEFENCE: {((object)st.tgt != null ? st.name : "laser")} -> resume, charge {ch * 100f:F0}%");
            }

            if ((object)st.tgt != null)
            {
                if (st.tgt == null || st.tgt.disabled)
                {
                    // the laser gets the credit only if it was burning this target in the last second
                    bool burning = now - st.lastFire < 1f;
                    string why = st.holding ? "lost while holding fire" : "gone, not by the laser";
                    if (st.tier < 3)
                    {
                        float miss = Vector3.Distance(st.lastM, st.lastP);
                        string who = st.protect == ac ? "us" : st.protect != null ? st.protect.unitName : "its target";
                        if (miss <= 120f) End(ac, st, $"reached {who} after {now - st.since:F1} s, charge {ch * 100f:F0}%");
                        else if (burning) { st.downed++; End(ac, st, $"destroyed {miss:F0} m short of {who} after {now - st.since:F1} s on the beam, charge {ch * 100f:F0}% ({st.downed} of {st.engaged} engaged this sortie)"); }
                        else End(ac, st, $"{why}, {miss:F0} m short of {who}, charge {ch * 100f:F0}%");
                    }
                    else if (burning) { st.downed++; End(ac, st, $"destroyed after {now - st.since:F1} s on the beam, charge {ch * 100f:F0}%"); }
                    else End(ac, st, $"{why}, charge {ch * 100f:F0}%");
                }
                else
                {
                    Vector3 mp = st.tgt.transform.position;
                    st.lastM = mp;
                    if (st.protect != null && !st.protect.disabled) st.lastP = st.protect.transform.position;
                    if (Vector3.Distance(mp, me) > R * 1.05f) End(ac, st, "out of the laser's reach");
                    else if (!Geo.Los(me, mp)) End(ac, st, "terrain between us");
                    else if (now - st.since > (st.tier < 3 ? 15f : 12f)) { st.skip[st.tgt] = now + 15f; End(ac, st, $"still flying after {now - st.since:F0} s, charge {ch * 100f:F0}%"); }
                }
            }

            if (now >= st.nextScan)
            {
                st.nextScan = now + 0.25f;
                Pick(ac, ws, st, R, now);
            }
            if ((object)st.tgt == null || st.tgt == null || st.holding) return;
            if (!InArc(ws, st.tgt.transform.position)) return;
            if (now - st.lastSet > 1f) { st.lastSet = now; SetTargets(ac, ws, st.tgt); }
            ws.Fire(ac, st.tgt);
            st.lastFire = now;
        }

        /// The laser head slews up to its own maxAngle off the mount; outside that it cannot bear.
        private static bool InArc(WeaponStation ws, Vector3 p)
        {
            foreach (Weapon w in ws.Weapons)
            {
                if (!(w is Laser l) || l == null) continue;
                float max = laserMaxAngle != null ? (float)laserMaxAngle.GetValue(l) : 180f;
                if (Vector3.Angle(l.transform.forward, p - l.transform.position) <= max) return true;
            }
            return false;
        }

        private static void SetTargets(Aircraft ac, WeaponStation ws, Unit t)
        {
            // point the laser station at it, then hand the selected station and the pilot's targets back untouched
            WeaponManager wm = ac.weaponManager;
            WeaponStation prev = wm.currentWeaponStation;
            List<Unit> list = wm.GetTargetList();
            var keep = new List<Unit>(list);
            try { wm.currentWeaponStation = ws; list.Clear(); list.Add(t); wm.TargetListChanged(); }
            finally
            {
                wm.currentWeaponStation = prev; list.Clear(); list.AddRange(keep);
                if (prev == ws) wm.TargetListChanged();
            }
        }

        private static void Pick(Aircraft ac, WeaponStation ws, St st, float R, float now)
        {
            FactionHQ hq = ac.NetworkHQ;
            if (hq == null) return;
            Vector3 me = ac.transform.position;
            Unit best = null, bestP = null; int bestTier = 9; float bestT = float.MaxValue;
            void Consider(Missile m)
            {
                if (m == null || m.disabled || m.NetworkHQ == null || m.NetworkHQ == hq) return;
                Vector3 mp = m.transform.position;
                if (Vector3.Distance(mp, me) > R || !UnitRegistry.TryGetUnit(m.targetID, out Unit tu) || !(tu is Aircraft) || tu.disabled || tu.NetworkHQ != hq) return;
                int tier = tu == ac ? 1 : 2;
                if (tier == 2 && Vector3.Distance(tu.transform.position, me) > R) return;
                if (!Geo.Los(me, mp) || !InArc(ws, mp)) return;
                float closing = Mathf.Max(Vector3.Dot((tu.transform.position - mp).normalized, (m.rb != null ? m.rb.linearVelocity : Vector3.zero) - (tu.rb != null ? tu.rb.linearVelocity : Vector3.zero)), 30f);
                float tti = Vector3.Distance(tu.transform.position, mp) / closing;
                if (tier < bestTier || (tier == bestTier && tti < bestT)) { bestTier = tier; bestT = tti; best = m; bestP = tu; }
            }
            // a missile in the air inside the laser's reach is seen by the crew, tracked by our side or not
            foreach (Unit u in UnitRegistry.allUnits)
                if (u is Missile m && m.NetworkHQ != hq) Consider(m);

            if (best == null)
            {
                // tier 3: what a stock crew turret would shoot, scored by the game's own target analysis
                float bs = 0f;
                Scoring = true;
                Aircraft pa = Memory.Analyzer; Memory.Analyzer = ac;
                try
                {
                    foreach (var kv in hq.trackingDatabase)
                    {
                        if (!kv.Value.TryGetUnit(out Unit u) || u == null || u.disabled || u.NetworkHQ == null || u.NetworkHQ == hq || u is Building) continue;
                        if (st.skip.TryGetValue(u, out float until) && now < until) continue;
                        Vector3 p = u.transform.position;
                        float d = Vector3.Distance(p, me);
                        if (d > R || !Geo.Los(me, p + Vector3.up * 2f) || !InArc(ws, p)) continue;
                        float opp = CombatAI.AnalyzeTarget(ws, ac, kv.Value, out _, 0f, d, 100f).opportunity;
                        if (opp <= 0f) continue;
                        float sc = opp / (1f + d / 1000f) * (u == st.tgt ? 1.5f : 1f);
                        if (sc > bs) { bs = sc; best = u; bestP = null; bestTier = 3; }
                    }
                }
                finally { Scoring = false; Memory.Analyzer = pa; }
            }

            if (best == null || best == st.tgt) return;
            bool have = (object)st.tgt != null && st.tgt != null && !st.tgt.disabled;
            // keep what we are burning unless the new one is a higher tier or a missile that lands much sooner
            if (have && (bestTier > st.tier || (bestTier == st.tier && (bestTier == 3 || bestT > 3f)))) return;
            if (have) End(ac, st, $"switched to {Name(best)}");
            st.tgt = best; st.protect = bestP; st.tier = bestTier; st.since = now; st.lastSet = -10f; st.engaged++;
            st.name = Name(best);
            st.lastM = best.transform.position; st.lastP = bestP != null ? bestP.transform.position : best.transform.position;
            float dist = Vector3.Distance(best.transform.position, me) / 1000f;
            Brain br = Brain.Of(ac);
            string mode = br != null ? br.Status() : "not in combat";
            if (best is Missile bm)
                Plugin.Decision(ac, $"LASER DEFENCE: {st.name} from {(bm.owner != null ? bm.owner.unitName : "?")} -> engaging, aimed at {(bestP == ac ? "us" : bestP != null ? bestP.unitName : "a tracked target")}, {dist:F1} km from us, impact in {bestT:F1} s, charge {Charge(ac) * 100f:F0}%{(st.holding ? " (holding fire until the charge is back)" : "")}, pilot: {mode}");
            else
                Plugin.Decision(ac, $"LASER DEFENCE: {st.name} -> engaging (no missile inbound), {dist:F1} km, charge {Charge(ac) * 100f:F0}%{(st.holding ? " (holding fire until the charge is back)" : "")}, pilot: {mode}");
        }

        private static string Name(Unit u) => u is Missile m ? (m.GetWeaponInfo()?.weaponName ?? m.unitName) : u.unitName;

        private static void End(Aircraft ac, St st, string result)
        {
            Plugin.Decision(ac, $"LASER DEFENCE: {st.name} -> {result}");
            st.tgt = null; st.protect = null;
        }
    }
}
