using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace AIPilotTuning
{
    // Jamming pods (Medusa and any modded jammer weapon). Stock only runs the pods in Jammer mode, entered after an
    // anti-radiation launch at a radar, orbiting that one radar for 45 s. Tuned: pods always on, re-assigned to the
    // radars that matter most right now, spread across threats; skill 1+ time-shares a pod between low-tolerance radars
    // and treats radar SAMs whose radar it holds jammed as suppressed when planning.
    internal class JamState
    {
        public List<Unit>[] plan = new List<Unit>[0];
        public int[] rr = new int[0];
        public float next;
        public string sig = "";
        public bool fullLogged;
        public float capT = -10f;
        public bool capOk;
    }

    internal static class Jamming
    {
        private static readonly ConditionalWeakTable<Aircraft, JamState> states = new ConditionalWeakTable<Aircraft, JamState>();
        private static readonly AccessTools.FieldRef<Radar, float> jamTolerance = AccessTools.FieldRefAccess<Radar, float>("jamTolerance");
        private static readonly AccessTools.FieldRef<JammingPod, float> lastJammingTick = AccessTools.FieldRefAccess<JammingPod, float>("lastJammingTick");
        private static readonly Dictionary<WeaponInfo, bool> radarGuided = new Dictionary<WeaponInfo, bool>();

        internal static WeaponStation Station(Aircraft ac)
        {
            foreach (WeaponStation ws in ac.weaponStations)
                if (ws?.WeaponInfo != null && ws.WeaponInfo.jammer && ws.Weapons.Count > 0) return ws;
            return null;
        }

        internal static bool HasPods(Aircraft ac) => ac != null && Station(ac) != null;

        internal static bool OnlyPods(Aircraft ac)
        {
            foreach (WeaponStation ws in ac.weaponStations)
            {
                WeaponInfo wi = ws?.WeaponInfo;
                if (wi != null && ws.Ammo > 0 && !wi.jammer && !wi.gun && !wi.cargo && !wi.troops && !wi.mountedUnit) return false;
            }
            return true;
        }

        private static JamState State(Aircraft ac) => states.GetOrCreateValue(ac);

        private static float Tolerance(Unit u) => u != null && u.radar is Radar r ? jamTolerance(r) : 1f;

        internal static bool TimeShareable(Unit u, Node node) => node != null && node.jamTimeshare > 1 && Tolerance(u) <= 0.55f;

        private static int Slots(Unit u, Node node) => TimeShareable(u, node) ? node.jamTimeshare : 1;

        /// The radar a launcher depends on: its own, or the radar its missiles are guided by.
        internal static Unit Guide(Unit launcher)
        {
            if (launcher == null) return null;
            if (launcher.HasRadarEmission()) return launcher;
            Unit g = launcher.radar != null ? launcher.radar.GetAttachedUnit() : null;
            return g != null && g != launcher ? g : null;
        }

        /// IR missiles and guns can't be blinded by a radar jammer.
        internal static bool IrOrGun(Unit u)
        {
            bool any = false;
            foreach (WeaponStation ws in u.weaponStations)
            {
                WeaponInfo wi = ws?.WeaponInfo;
                if (wi == null || wi.effectiveness.antiAir < 0.3f) continue;
                any = true;
                if (!radarGuided.TryGetValue(wi, out bool rg))
                {
                    rg = wi.missile && wi.weaponPrefab != null && wi.weaponPrefab.GetComponentInChildren<SARHSeeker>(true) != null;
                    radarGuided[wi] = rg;
                }
                if (!rg) return true;
            }
            return !any;
        }

        private static bool JammedByUs(Aircraft ac, Unit radarUnit)
        {
            if (radarUnit == null || radarUnit.disabled || !(radarUnit.radar is Radar r) || !r.IsJammed()) return false;
            foreach (List<Unit> p in State(ac).plan)
                if (p != null && p.Contains(radarUnit)) return true;
            return false;
        }

        /// A radar SAM whose guiding radar our pods hold jammed (or could hold, at point p) can't see or guide on us.
        internal static bool Suppressed(Aircraft ac, Node node, Unit threat, Vector3 p)
        {
            if (node == null || !node.jamTrust || !HasPods(ac) || threat is Aircraft) return false;
            Unit g = Guide(threat);
            if (g == null || IrOrGun(threat)) return false;
            return JammedByUs(ac, g) || CapacityOk(ac, node);
        }

        private static bool CapacityOk(Aircraft ac, Node node)
        {
            JamState st = State(ac);
            float now = Time.timeSinceLevelLoad;
            if (now - st.capT < 1f && now >= st.capT) return st.capOk;
            st.capT = now;
            WeaponStation ws = Station(ac);
            int pods = ws != null ? ws.Weapons.Count : 0;
            float load = 0f;
            FactionHQ hq = ac.NetworkHQ;
            foreach (var kv in hq.trackingDatabase)
            {
                if (!kv.Value.TryGetUnit(out Unit u) || u == null || u.disabled || u.NetworkHQ == null || u.NetworkHQ == hq || !u.HasRadarEmission()) continue;
                float rmax = u.radar is Radar r ? r.RadarParameters.maxRange : 0f;
                if (Vector3.Distance(kv.Value.lastKnownPosition.ToLocalPosition(), ac.transform.position) < Mathf.Min(rmax, 50000f)) load += 1f / Slots(u, node);
            }
            st.capOk = load <= pods + 1e-3f;
            return st.capOk;
        }

        private static readonly Dictionary<FactionHQ, Dictionary<PersistentID, int>> aradCache = new Dictionary<FactionHQ, Dictionary<PersistentID, int>>();
        private static readonly Dictionary<FactionHQ, float> aradAt = new Dictionary<FactionHQ, float>();
        /// Our side's anti-radiation missiles in flight (radar-homing: minRadar > 0) aimed at this unit
        private static int AradsAt(FactionHQ hq, Unit u)
        {
            float now = Time.timeSinceLevelLoad;
            if (!aradCache.TryGetValue(hq, out var map) || !aradAt.TryGetValue(hq, out float t) || now - t > 1f || now < t)
            {
                map = new Dictionary<PersistentID, int>();
                foreach (Unit x in UnitRegistry.allUnits)
                {
                    if (!(x is Missile m) || m.disabled || m.NetworkHQ != hq) continue;
                    WeaponInfo wi = m.GetWeaponInfo();
                    if (wi == null || wi.targetRequirements.minRadar <= 0f) continue;
                    PersistentID id = m.targetID;
                    map.TryGetValue(id, out int c); map[id] = c + 1;
                }
                aradCache[hq] = map; aradAt[hq] = now;
            }
            return map.TryGetValue(u.persistentID, out int n) ? n : 0;
        }

        private static float Score(Aircraft ac, Unit u, Vector3 upos, out string why)
        {
            Vector3 me = ac.transform.position;
            float d = Vector3.Distance(me, upos);
            float s = 1f;
            why = "in pod range";
            float rmax = u.radar is Radar r ? r.RadarParameters.maxRange : 0f;
            if (d < rmax) { s += 4f; why = "can see us"; }
            int cued = 0;
            foreach (Threat t in Memory.Known(ac.NetworkHQ))
            {
                if (t.fighter || Guide(t.unit) != u) continue;
                if (Vector3.Distance(me, t.pos) < t.range * 1.2f) cued++;
            }
            if (cued > 0) { s += 8f * Mathf.Min(cued, 3); why = $"guides {cued} SAM launcher{(cued > 1 ? "s" : "")} in range of us"; }
            foreach (Missile m in ac.GetMissileWarningSystem().knownMissiles)
                if (m != null && m.radar != null && m.radar.GetAttachedUnit() == u) { s += 20f; why = $"guiding a {m.GetWeaponInfo().weaponName} at us"; }
            int friends = 0;
            foreach (Unit a in UnitRegistry.allUnits)
                if (a is Aircraft f && f != ac && !f.disabled && f.NetworkHQ == ac.NetworkHQ && Vector3.Distance(f.transform.position, upos) < Mathf.Max(rmax, 15000f))
                    friends++;
            if (friends > 0) { s += 4f * Mathf.Min(friends, 3); if (why == "in pod range") why = $"can see {friends} friendly aircraft"; }
            // a radar with our anti-radiation missiles on the way to it comes first, strongly
            int arads = AradsAt(ac.NetworkHQ, u);
            if (arads > 0) { s = (s + 40f) * 4f; why = $"{arads} of our anti-radiation missile{(arads > 1 ? "s" : "")} on the way to it"; }
            if (Tolerance(u) > 0.55f) s *= 1.2f;
            // warships (Shard, Argus) killed 31 of 84 aircraft in the 0.8.20 match; their radar
            // guides every RAM-45 they fire. Medusas take that workload: a ship radar with friends in its reach comes first.
            if (u is Ship && friends > 0) { s *= 2f; why = $"warship radar over {friends} friendly aircraft"; }
            return s;
        }

        private static void Assess(Aircraft ac, Node node)
        {
            JamState st = State(ac);
            float now = Time.timeSinceLevelLoad;
            if (now < st.next && st.next - now < 10f) return;
            st.next = now + node.jamReassess;
            WeaponStation ws = Station(ac);
            int n = ws.Weapons.Count;
            float maxRange = ws.WeaponInfo.targetRequirements.maxRange;
            FactionHQ hq = ac.NetworkHQ;
            var scored = new List<KeyValuePair<float, Unit>>();
            var whyOf = new Dictionary<Unit, string>();
            Vector3 me = ac.transform.position;
            foreach (var kv in hq.trackingDatabase)
            {
                if (!kv.Value.TryGetUnit(out Unit u) || u == null || u.disabled || u.NetworkHQ == null || u.NetworkHQ == hq || !u.HasRadarEmission()) continue;
                Vector3 upos = kv.Value.lastKnownPosition.ToLocalPosition();
                if (Vector3.Distance(upos, me) > maxRange || !u.LineOfSight(me, 1000f)) continue;
                float sc = Score(ac, u, upos, out string why);
                whyOf[u] = why;
                scored.Add(new KeyValuePair<float, Unit>(sc, u));
            }
            scored.Sort((a, b) => b.Key.CompareTo(a.Key));
            var plan = new List<Unit>[n];
            for (int i = 0; i < n; i++) plan[i] = new List<Unit>();
            var left = new List<Unit>();
            foreach (var kv in scored)
            {
                Unit u = kv.Value;
                int k = Slots(u, node);
                bool placed = false;
                if (k > 1)
                    foreach (List<Unit> p in plan)
                        if (p.Count > 0 && p.Count < k && p.TrueForAll(x => Slots(x, node) >= p.Count + 1)) { p.Add(u); placed = true; break; }
                if (!placed)
                    foreach (List<Unit> p in plan)
                        if (p.Count == 0) { p.Add(u); placed = true; break; }
                if (!placed) left.Add(u);
            }
            var prev = new HashSet<Unit>();
            foreach (List<Unit> p in st.plan) if (p != null) prev.UnionWith(p);
            st.plan = plan;
            if (st.rr.Length != n) st.rr = new int[n];
            var parts = new List<string>();
            var sigb = new System.Text.StringBuilder();
            Unit firstNew = null;
            for (int i = 0; i < n; i++)
            {
                if (plan[i].Count == 0) continue;
                var names = new List<string>();
                foreach (Unit u in plan[i])
                {
                    names.Add(u.unitName);
                    sigb.Append(u.persistentID.ToString()).Append(',');
                    if (!prev.Contains(u) && firstNew == null) firstNew = u;
                }
                sigb.Append('|');
                parts.Add($"pod {i + 1}: {string.Join(" + ", names)}{(plan[i].Count > 1 ? " (time-shared)" : "")}");
            }
            string sig = sigb.ToString();
            if (sig == st.sig) return;
            if (prev.Count > 0 && firstNew != null)
                Plugin.Decision(ac, $"JAM SWAP: {firstNew.unitName} {whyOf[firstNew]} -> {string.Join("; ", parts)}");
            else if (parts.Count > 0)
                Plugin.Decision(ac, $"JAM: {string.Join("; ", parts)}");
            if (left.Count > 0 && !st.fullLogged)
            {
                st.fullLogged = true;
                Plugin.Decision(ac, $"Pods full: {left[0].unitName}{(left.Count > 1 ? $" and {left.Count - 1} more" : "")} not jammed");
            }
            st.sig = sig;
        }

        /// Pods switch off unless fired every frame: keep them firing, each at its radar, rotating through a
        /// time-shared list one radar per jamming tick.
        private static void Drive(Aircraft ac)
        {
            JamState st = State(ac);
            WeaponStation ws = Station(ac);
            if (ws == null) return;
            float now = Time.timeSinceLevelLoad;
            for (int i = 0; i < ws.Weapons.Count && i < st.plan.Length; i++)
            {
                if (!(ws.Weapons[i] is JammingPod pod) || pod == null) continue;
                List<Unit> p = st.plan[i];
                p.RemoveAll(u => u == null || u.disabled);
                if (p.Count == 0) continue;
                bool tick = now - lastJammingTick(pod) > 0.2f;
                if (tick || pod.GetTarget() == null)
                {
                    Unit next = p[st.rr[i] % p.Count];
                    if (tick) st.rr[i]++;
                    pod.SetTarget(next);
                }
                Unit t = pod.GetTarget();
                pod.Fire(ac, t, Vector3.zero, ws, t != null ? t.GlobalPosition() : ac.GlobalPosition());
            }
        }

        internal static void Fixed(AIPilotCombatModes s, Brain b)
        {
            Aircraft ac = b.ac;
            if (!HasPods(ac)) return;
            Assess(ac, b.node);
            Drive(ac);
        }
    }

    // With smart jamming the pods run on their own: keep attacking with the same weapon after an anti-radiation
    // launch, and no 45 s orbit of one radar.
    [HarmonyPatch(typeof(AIPilotCombatModes), "AICombat_OnRegisterMissile")]
    internal static class AIPilotCombatModes_OnRegisterMissile_Jam
    {
        private static readonly FieldInfo attackModeField = AccessTools.Field(typeof(AIPilotCombatModes), "attackMode");

        private static void Prefix(AIPilotCombatModes __instance, out object[] __state)
        {
            __state = null;
            Aircraft ac = F.aircraft(__instance);
            if (!Plugin.Active(ac) || !Jamming.HasPods(ac)) return;
            __state = new object[] { ac.weaponManager.currentWeaponStation, F.currentWeaponInfo(__instance), attackModeField.GetValue(__instance),
                                     F.allowTargetAssessment(__instance), F.followTerrain(__instance), F.destination(__instance) };
        }

        private static void Postfix(AIPilotCombatModes __instance, object[] __state)
        {
            if (__state == null) return;
            Aircraft ac = F.aircraft(__instance);
            if (ac.weaponManager.currentWeaponStation == (WeaponStation)__state[0]) return;
            ac.weaponManager.currentWeaponStation = (WeaponStation)__state[0];
            F.currentWeaponInfo(__instance) = (WeaponInfo)__state[1];
            attackModeField.SetValue(__instance, __state[2]);
            F.allowTargetAssessment(__instance) = (bool)__state[3];
            F.followTerrain(__instance) = (bool)__state[4];
            F.destination(__instance) = (GlobalPosition)__state[5];
        }
    }

    [HarmonyPatch(typeof(AIPilotCombatModes), "UseJammer")]
    internal static class AIPilotCombatModes_UseJammer
    {
        private static bool Prefix(AIPilotCombatModes __instance, bool checkMode)
        {
            Aircraft ac = F.aircraft(__instance);
            if (!Plugin.Active(ac) || !Jamming.HasPods(ac)) return true;
            if (!checkMode) return false; // pods are driven by the tuned plan, not the stock one-radar fire
            if (Jamming.OnlyPods(ac)) return true; // nothing else to attack with: keep the stock stand-off orbit
            F.allowTargetAssessment(__instance) = true;
            F.SetMode(__instance, F.NoTarget);
            return false;
        }
    }
}
