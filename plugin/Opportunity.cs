using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace AIPilotTuning
{
    /// 0.9.7 opportunistic air-to-air shots .
    /// Terminal Control match 10: tuned aircraft fired in 11% of the moments an enemy aircraft was in range ahead of
    /// them, stock in 33%. Strike sorties (any ground store aboard) skipped air targets during egress, reposition and
    /// ground runs, and the only air shot left was self-defence against types rated as anti-air threats, so attack
    /// helicopters and attack aircraft flew past untouched.
    /// Now: any aircraft carrying air-to-air missiles shoots an airborne enemy aircraft or helicopter that our own side
    /// tracks (no cheating: own-side track, accurate to 100 m) when it is inside the missile's launch envelope, whatever
    /// the target's role and whatever we are busy with, except the final part of a ground release. At most 2 missiles
    /// per target per pass, and a turn of at most ~60 deg off the current heading to bring it into the launch cone.
    internal static class OppAam
    {
        private class Pass { public int n; public float first, last; }
        private class St
        {
            public float lastShot = -100f;
            public readonly Dictionary<Unit, Pass> pass = new Dictionary<Unit, Pass>();
            public bool loaded, homed;
            public int loadCount;
        }
        private static readonly ConditionalWeakTable<Aircraft, St> table = new ConditionalWeakTable<Aircraft, St>();
        private static float Now => Time.timeSinceLevelLoad;

        /// The same fraction of max range the stock-path shot discipline uses (Skill.cs a2aShot).
        internal static float SkillShot(float skill) =>
            skill >= 1.5f - 1e-4f ? 0.75f : skill >= 1f - 1e-4f ? 0.8f : skill >= 0.5f - 1e-4f ? 0.9f : 1f;

        // Air-to-air missiles only. AGM-48, AGM-68 and rockets carry antiAir 0.5 in the game data (they can hit a
        // helicopter), so antiAir alone counted them (suite 20, first run: "AAM LOAD: 6 x AGM-68, 6 x AGM-48, 4 x IRM-S2").
        // Real AAMs have antiSurface 0.
        internal static bool IsAam(WeaponInfo wi) => wi != null && wi.missile && wi.effectiveness.antiAir >= 0.3f
            && (wi.effectiveness.antiSurface <= 0.05f || Memory.AirToAirOnly(wi));

        /// Range we shoot an aircraft from: full range head-on and closing, less against a target flying away.
        internal static float ShotRange(Aircraft ac, WeaponInfo wi, Unit t, Vector3 tp, float k)
        {
            float max = wi.targetRequirements.maxRange;
            if (k >= 1f) return max;
            float aspect = 0.5f;
            FactionHQ hq = ac.NetworkHQ;
            if (t.rb != null && hq != null && hq.IsTargetPositionAccurate(t, 100f))
            {
                Vector3 tv = t.rb.linearVelocity;
                Vector3 los = (tp - ac.transform.position).normalized;
                aspect = Mathf.Clamp01((Vector3.Dot(-tv, los) / Mathf.Max(tv.magnitude, 1f) + 1f) * 0.5f);
            }
            return max * Mathf.Lerp(k * 0.65f, k, aspect);
        }

        // 0.9.7 IR rule (was: rear quarter inside 4 km or anything inside 2 km at skill 1, which held 14 shot windows in
        // match 10 and kept MMR-S3s on the rails at 15 km). Now scaled by the missile's rated range:
        //   skill 1+:    any aspect inside 60% of rated range, rear quarter out to the full rated range
        //   skill 0.5-1: any aspect inside 45%, rear quarter inside 85%
        //   below 0.5:   stock (fires anywhere inside max range)
        // The old snap-shot distances stay as a floor for very short missiles. The aspect-based kinematic range
        // (ShotRange) still applies on top, so a tail chase is held to about half the rated range.
        internal static string IrBlock(Aircraft ac, WeaponInfo wi, Unit t, Vector3 tp, float d)
        {
            if (!Tune.IrDiscipline.Value || wi == null || !Memory.IsIR(wi) || !(t is Aircraft) || ac.skill < 0.5f - 1e-4f) return null;
            float aspect = 90f;
            if (t.rb != null && t.rb.linearVelocity.sqrMagnitude > 100f)
                aspect = Vector3.Angle(Geo.Flat(t.rb.linearVelocity), Geo.Flat(ac.transform.position - tp)); // 0 = its nose on us, 180 = on its tail
            bool high = ac.skill >= 1f - 1e-4f;
            float max = wi.targetRequirements.maxRange;
            float snap = (high ? Tune.IrSnapKmHigh.Value : Tune.IrSnapKmMid.Value) * 1000f;
            float any = Mathf.Max(max * (high ? Tune.IrAnyAspectHigh.Value : Tune.IrAnyAspectMid.Value), snap);
            float rear = Mathf.Max(max * (high ? Tune.IrRearFracHigh.Value : Tune.IrRearFracMid.Value), any);
            if (d <= any) return null;
            if (aspect >= Tune.IrRearAspect.Value && d <= rear) return null;
            return $"{wi.weaponName} at {d / 1000f:F1} km, aspect {aspect:F0} deg: IR from any aspect inside {any / 1000f:F1} km, from the rear quarter inside {rear / 1000f:F1} km";
        }

        /// One opportunistic shot if a target is in the envelope and cone now. Returns the target fired at, or null.
        /// turnTo: a target inside maxTurn deg of the nose but outside the launch cone (the caller may steer to it).
        internal static Unit Try(Aircraft ac, Pilot pilot, float k, string doing, float maxTurn, float minAlt,
                                 Action<bool> firing, Action<Unit> onTarget, out Unit turnTo,
                                 Func<Unit, float, bool> filter = null, int maxInFlight = 2, bool ignorePass = false)
        {
            turnTo = null;
            if (!Tune.OppAamOn.Value || ac == null || pilot == null || ac.disabled || ac.radarAlt < minAlt) return null;
            FactionHQ hq = ac.NetworkHQ;
            if (hq == null || ac.weaponManager == null || ac.weaponStations == null) return null;
            St st = table.GetValue(ac, _ => new St());
            if (Now - st.lastShot < Tune.OppAamSpacing.Value) return null;

            float reach = 0f;
            List<WeaponStation> aams = null;
            foreach (WeaponStation ws in ac.weaponStations)
            {
                if (ws == null || ws.Ammo <= 0 || !IsAam(ws.WeaponInfo) || !ws.Ready()) continue;
                (aams = aams ?? new List<WeaponStation>()).Add(ws);
                reach = Mathf.Max(reach, ws.WeaponInfo.targetRequirements.maxRange);
            }
            if (aams == null) return null;

            Vector3 me = ac.transform.position, fwd = ac.transform.forward;
            int perPass = Mathf.Max(1, Mathf.RoundToInt(Tune.OppAamPerPass.Value));
            float passS = Tune.OppAamPassS.Value;
            // every in-cone (station, target) pair, best first; if the game finds no shot for one (LookForMissileTargets 0),
            // the next is tried, so one unusable pair cannot block the rest (suite 20, first run: no shot at all)
            var cands = new List<KeyValuePair<float, KeyValuePair<WeaponStation, KeyValuePair<Unit, float>>>>();
            Unit turnU = null; float turnScore = float.MaxValue;
            foreach (var kv in hq.trackingDatabase)
            {
                if (!kv.Value.TryGetUnit(out Unit u) || !(u is Aircraft) || u.disabled || u.NetworkHQ == null || u.NetworkHQ == hq || !Brain.Airborne(u)) continue;
                if (!hq.IsTargetPositionAccurate(u, 100f)) continue;   // our own side's track only
                Vector3 tp = kv.Value.lastKnownPosition.ToLocalPosition();
                float d = Vector3.Distance(tp, me);
                if (d > reach) continue;
                if (filter != null && !filter(u, d)) continue;
                if (!ignorePass && st.pass.TryGetValue(u, out Pass p))
                {
                    if (Now - p.first > passS) st.pass.Remove(u);
                    else if (p.n >= perPass || Now - p.last < 3f) continue;
                }
                TrackingInfo ti = hq.GetTrackingData(u.persistentID);
                if (ti != null && ti.missileAttacks >= maxInFlight) continue;   // our side already has two missiles on it
                float ang = Vector3.Angle(tp - me, fwd);
                if (ang > Mathf.Max(maxTurn, 90f)) continue;
                bool losChecked = false, los = true;
                foreach (WeaponStation ws in aams)
                {
                    WeaponInfo wi = ws.WeaponInfo;
                    TargetRequirements tr = wi.targetRequirements;
                    if (d <= tr.minRange || d > ShotRange(ac, wi, u, tp, k) || ac.speed < tr.minOwnerSpeed) continue;
                    if (IrBlock(ac, wi, u, tp, d) != null) continue;
                    if (tr.lineOfSight)
                    {
                        if (!losChecked) { los = Geo.Los(tp, me); losChecked = true; }
                        if (!los) continue;
                    }
                    float score = d / Mathf.Max(tr.maxRange, 1f);
                    if (ang < tr.minAlignment) cands.Add(new KeyValuePair<float, KeyValuePair<WeaponStation, KeyValuePair<Unit, float>>>(score, new KeyValuePair<WeaponStation, KeyValuePair<Unit, float>>(ws, new KeyValuePair<Unit, float>(u, d))));
                    else if (ang <= maxTurn && score < turnScore) { turnScore = score; turnU = u; }
                }
            }
            if (cands.Count == 0) { turnTo = turnU; return null; }
            cands.Sort((a, b) => a.Key.CompareTo(b.Key));
            WeaponStation fireWs = null; Unit fireU = null; float fireD = 0f;
            int n = 0, before = 0, tries = 0;
            foreach (var c in cands)
            {
                if (++tries > 4) break;
                fireWs = c.Value.Key; fireU = c.Value.Value.Key; fireD = c.Value.Value.Value; before = fireWs.Ammo;
                n = FireOne(ac, pilot, fireWs, fireU, firing, onTarget);
                if (n > 0) break;
            }
            if (n <= 0) return null;
            st.lastShot = Now;
            if (!st.pass.TryGetValue(fireU, out Pass ps)) st.pass[fireU] = ps = new Pass { first = Now };
            ps.n++; ps.last = Now;
            Plugin.Decision(ac, $"OPPORTUNITY AAM: {fireWs.WeaponInfo.weaponName} at {fireU.unitName} {fireD / 1000f:F1} km, mode {doing} (shot {ps.n} of {perPass} this pass, {before} aboard before it)");
            return fireU;
        }

        private static int FireOne(Aircraft ac, Pilot pilot, WeaponStation fireWs, Unit fireU, Action<bool> firing, Action<Unit> onTarget)
        {
            WeaponManager wm = ac.weaponManager;
            WeaponStation prev = wm.currentWeaponStation;
            List<Unit> list = wm.GetTargetList();
            var keep = new List<Unit>(list);
            Aircraft pa = Memory.Analyzer;
            Memory.Analyzer = ac;
            int n = 0;
            try
            {
                list.Clear();
                wm.currentWeaponStation = fireWs;
                n = CombatAI.LookForMissileTargets(ac, fireU, fireWs, list);
                wm.TargetListChanged();
                if (n > 0)
                {
                    onTarget?.Invoke(fireU);
                    firing?.Invoke(true);
                    pilot.Fire();
                }
            }
            finally
            {
                firing?.Invoke(false);
                Memory.Analyzer = pa;
                wm.currentWeaponStation = prev;
                list.Clear();
                list.AddRange(keep);
                wm.TargetListChanged();
            }
            return n;
        }

        private static readonly Dictionary<UnitDefinition, bool> rotary = new Dictionary<UnitDefinition, bool>();
        /// Helicopters (any SwashRotor in the prefab), read once per type.
        internal static bool IsRotary(Unit u)
        {
            if (!(u is Aircraft a) || a.definition == null) return false;
            if (!rotary.TryGetValue(a.definition, out bool v))
                rotary[a.definition] = v = a.GetComponentsInChildren<SwashRotor>(true).Length > 0;
            return v;
        }

        /// Any AAM with ammo aboard.
        internal static bool HasAam(Aircraft ac)
        {
            if (ac?.weaponStations == null) return false;
            foreach (WeaponStation ws in ac.weaponStations) if (ws != null && ws.Ammo > 0 && IsAam(ws.WeaponInfo)) return true;
            return false;
        }

        // ------------------------------------------------------------------ AAM load / unfired AAMs brought home
        private static string AamList(Aircraft ac, out int total)
        {
            total = 0;
            var by = new Dictionary<string, int>();
            var order = new List<string>();
            if (ac.weaponStations != null)
                foreach (WeaponStation ws in ac.weaponStations)
                {
                    if (ws == null || ws.Ammo <= 0 || !IsAam(ws.WeaponInfo)) continue;
                    string nm = ws.WeaponInfo.weaponName;
                    if (!by.ContainsKey(nm)) { by[nm] = 0; order.Add(nm); }
                    by[nm] += ws.Ammo; total += ws.Ammo;
                }
            if (total == 0) return "none";
            var parts = new List<string>();
            foreach (string nm in order) parts.Add($"{by[nm]} x {nm}");
            return string.Join(", ", parts);
        }

        /// Called when an aircraft enters its combat state airborne (after takeoff, or spawned in the air).
        internal static void LogLoad(Aircraft ac)
        {
            if (ac == null || ac.Player != null) return;
            St st = table.GetValue(ac, _ => new St());
            if (st.loaded && !st.homed) return;
            st.loaded = true; st.homed = false;
            string list = AamList(ac, out int n);
            st.loadCount = n;
            Plugin.Decision(ac, $"AAM LOAD: {list}");
        }

        /// Called on landing (landing state -> taxi / parked) and when shot down.
        internal static void LogHome(Aircraft ac, string how)
        {
            if (ac == null || ac.Player != null) return;
            if (!table.TryGetValue(ac, out St st) || !st.loaded || st.homed) return;
            st.homed = true;
            string list = AamList(ac, out int n);
            Plugin.Decision(ac, $"AAM HOME: {n} unfired ({how}; {st.loadCount} at takeoff{(n > 0 ? ": " + list : "")})");
        }
    }

    internal partial class Brain
    {
        private float oppAamAt = -100f, oppTurnUntil = -100f, oppTurnNext = -100f;
        private Unit oppTurnTarget;
        // 1.0 gunfire reply: an enemy aircraft or helicopter shooting at us with its gun while we carry AAMs
        private Unit gunReplyTarget;
        private float gunReplyUntil = -100f;
        private int gunReplyShots;
        private bool GunReplyOn => gunReplyTarget != null && Now < gunReplyUntil && !gunReplyTarget.disabled;

        /// Suite 20 on test3: a Brawler under a Chicane's gun at 1.2 km egressed away from it with 3 IRM-S2 aboard and
        /// was shot down. Now: turn toward the shooter and shoot it (up to 2 missiles, the second only once the first
        /// is gone, i.e. after a miss). Returns false (keep the old reaction) when no AAM is aboard.
        private bool GunReply(Unit shooter, float d)
        {
            if (!Tune.OppAamOn.Value || node == null || !(shooter is Aircraft) || !Airborne(shooter) || !OppAam.HasAam(ac)) return false;
            if (salvoLeft > 0 || mixLeft > 0 || laserState != 0 || Nuke.Sortie(ac)) return false;
            if (GunReplyOn && gunReplyTarget == shooter) { gunReplyUntil = Mathf.Max(gunReplyUntil, Now + 6f); return true; }
            gunReplyTarget = shooter; gunReplyUntil = Now + 12f; gunReplyShots = 0;
            oppTurnTarget = shooter; oppTurnUntil = gunReplyUntil;
            string was = mode != TMode.None ? mode.ToString() : F.ModeName(F.Mode(s));
            if (mode == TMode.PopUp || mode == TMode.LineUp || mode == TMode.Egress) Resume(null);
            Plugin.Decision(ac, $"GUNFIRE REPLY: {shooter.unitName} shooting at us from {d / 1000f:F1} km, AAMs aboard -> turn toward it and shoot (was {was})");
            return true;
        }

        /// Fixed-wing opportunistic AAM shot, checked twice a second in every tuned mode (Egress, Reposition, Home,
        /// Seek, Recon, Crank, StandoffHold, Station, Extend) and in stock modes (strike runs, StrikeGuard). Not during
        /// a pop-up / line-up, a stock bomb or laser run inside 12 km of its target, a salvo, laser guidance or a nuke run.
        private void OpportunityAam()
        {
            if (!Tune.OppAamOn.Value || node == null || Now - oppAamAt < 0.5f) return;
            oppAamAt = Now;
            if (gunReplyTarget != null && !GunReplyOn) { gunReplyTarget = null; if (oppTurnTarget != null && Now > oppTurnUntil) oppTurnTarget = null; }
            if (GunReplyOn)
            {
                Unit gt = gunReplyTarget;
                if (gunReplyShots < 2 && F.Evade(s) == F.EvadeNone)
                {
                    Unit f = OppAam.Try(ac, F.pilot(s), node.a2aShot, "GUNFIRE REPLY", 180f, 20f, v => selfDefenceFiring = v, t => sdTarget = t,
                                        out _, (u, d) => u == gt, 1, true);
                    if (f != null) { gunReplyShots++; Plugin.Decision(ac, $"GUNFIRE REPLY: missile {gunReplyShots} of 2 at {gt.unitName}"); }
                }
                if (oppTurnTarget != gt && F.Evade(s) == F.EvadeNone) { oppTurnTarget = gt; oppTurnUntil = gunReplyUntil; }
                return;
            }
            if (salvoLeft > 0 || mixLeft > 0 || laserState != 0 || F.activeLaserGuided(s).Count > 0 || Nuke.Sortie(ac)) return;
            if (mode == TMode.PopUp || mode == TMode.LineUp)
            {
                // 1.0 (suite 20, test3: two Chicanes met a Brawler at 1.5 km in its pop-up and it died with 4 IRM-S2
                // aboard): an enemy aircraft in the envelope, or a helicopter inside 3 km, is worth breaking the pop-up for
                bool popTurn = Now >= oppTurnNext && F.Evade(s) == F.EvadeNone && oppTurnTarget == null;
                Unit pf = OppAam.Try(ac, F.pilot(s), node.a2aShot, mode.ToString(), popTurn ? Tune.OppAamTurnDeg.Value : 0f, 20f,
                                     v => selfDefenceFiring = v, t => sdTarget = t, out Unit pturn,
                                     (u, d) => !OppAam.IsRotary(u) || d <= 3000f);
                Unit hit = pf ?? pturn;
                if (hit == null) return;
                string pm = mode.ToString();
                Resume($"POP-UP ABORTED ({pm}): {hit.unitName} {(pf != null ? "shot at" : "in range")} -> back to the attack afterwards");
                if (pf == null && popTurn && TrackedPos(pturn, out Vector3 ptp))
                {
                    oppTurnTarget = pturn; oppTurnUntil = Now + 6f; oppTurnNext = Now + 20f;
                    Plugin.Decision(ac, $"OPPORTUNITY AAM TURN: {pturn.unitName} {Vector3.Distance(ptp, Me) / 1000f:F1} km, {Vector3.Angle(ptp - Me, ac.transform.forward):F0} deg off the nose, in range -> turn to bring it into the launch cone (6 s max), mode {pm}");
                }
                return;
            }
            int m = F.Mode(s);
            string mn = F.ModeName(m);
            Unit cur = F.currentTarget(s);
            if (mode == TMode.None && cur != null && !(cur is Aircraft) && (mn == "Bombing" || mn == "Glide bombing" || m == F.UsingLaserGuided)
                && TrackedPos(cur, out Vector3 gp) && Geo.FlatDist(gp, Me) < 12000f) return;
            bool evading = F.Evade(s) != F.EvadeNone;
            string doing;
            if (mode != TMode.None) doing = mode.ToString();
            else if (cur != null && Airborne(cur))
            {
                // a fighter already fighting in the air: the stock shot and the shot discipline handle it
                if (!StrikeSortie || strikeGround == null) return;
                doing = "StrikeGuard";
            }
            else if (evading) doing = "evading";
            else doing = cur != null ? $"strike run ({mn})" : mn;
            bool turnOk = Now >= oppTurnNext && !evading && mode != TMode.Crank && oppTurnTarget == null;
            Unit fired = OppAam.Try(ac, F.pilot(s), node.a2aShot, doing, turnOk ? Tune.OppAamTurnDeg.Value : 0f, 20f,
                                    v => selfDefenceFiring = v, t => sdTarget = t, out Unit turn);
            if (fired != null) { if (fired == oppTurnTarget) oppTurnTarget = null; return; }
            if (turn != null && turnOk && TrackedPos(turn, out Vector3 tp))
            {
                oppTurnTarget = turn; oppTurnUntil = Now + 6f; oppTurnNext = Now + 20f;
                Plugin.Decision(ac, $"OPPORTUNITY AAM TURN: {turn.unitName} {Vector3.Distance(tp, Me) / 1000f:F1} km, {Vector3.Angle(tp - Me, ac.transform.forward):F0} deg off the nose, in range -> turn to bring it into the launch cone (6 s max), mode {doing}");
            }
        }

        /// RunAttackMode postfix: steer toward the opportunity target (overrides this frame's destination).
        internal void OppSteer()
        {
            if (oppTurnTarget == null) return;
            bool reply = GunReplyOn && oppTurnTarget == gunReplyTarget;
            if (reply)
            {
                if (F.Evade(s) != F.EvadeNone || !TrackedPos(oppTurnTarget, out Vector3 rp)) return;
                Vector3 raim = rp;
                raim.y = Mathf.Max(raim.y, Geo.Ground(raim) + MinAlt);
                F.destination(s) = raim.ToGlobalPosition();
                return;
            }
            if (Now > oppTurnUntil || oppTurnTarget.disabled || !TrackedPos(oppTurnTarget, out Vector3 tp) || F.Evade(s) != F.EvadeNone
                || mode == TMode.PopUp || mode == TMode.LineUp || Vector3.Angle(tp - Me, ac.transform.forward) > Tune.OppAamTurnDeg.Value + 15f)
            {
                oppTurnTarget = null;
                return;
            }
            Vector3 aim = tp;
            aim.y = Mathf.Max(aim.y, Geo.Ground(aim) + MinAlt);
            F.destination(s) = aim.ToGlobalPosition();
        }

        /// RTB in the stock landing state (still airborne, joining the pattern): cone shots only, no turn.
        internal void OpportunityAamRtb(Pilot pilot)
        {
            if (!Tune.OppAamOn.Value || node == null || Now - oppAamAt < 0.5f) return;
            oppAamAt = Now;
            OppAam.Try(ac, pilot, node.a2aShot, "RTB", 0f, 100f, v => selfDefenceFiring = v, t => sdTarget = t, out _);
        }
    }

    internal partial class HeloBrain
    {
        private float oppAamAt = -100f;

        /// Helicopter opportunistic AAM shot (Chicane, Tarantula, Wild Vepr with IRM-S1 / IRM-S2 / MMR-S3): cone shots
        /// only, in any helicopter mode including Avoid (leaving a SAM's reach), not while firing its own weapons.
        internal void OpportunityAam()
        {
            if (!Tune.OppAamOn.Value || ac == null || Now - oppAamAt < 0.5f) return;
            oppAamAt = Now;
            int sm = H.Mode(s);
            if (sm == H.UsingMissiles || sm == H.Bombing || sm == H.Gunship || sm == H.Boresight) return;
            Unit cur = H.currentTarget(s);
            if (cur != null && Brain.Airborne(cur)) return;   // already on an air target: stock handles it
            string doing = mode != HMode.None ? "helo " + mode : "helo " + H.Name(sm);
            OppAam.Try(ac, H.pilot(s), OppAam.SkillShot(ac.skill), doing, 0f, 5f, null, null, out _);
        }
    }

    // ---------------------------------------------------------------------- patches
    [HarmonyPatch(typeof(AIPilotLandingState), nameof(AIPilotLandingState.FixedUpdateState))]
    internal static class AIPilotLandingState_OppAam
    {
        private static void Prefix(AIPilotLandingState __instance, Pilot pilot)
        {
            try
            {
                Aircraft ac = H.aircraft(__instance);
                if (ac == null || ac.disabled || !Plugin.Active(ac) || ac.radarAlt < 100f) return;
                Brain.Of(ac)?.OpportunityAamRtb(pilot);
            }
            catch (Exception e) { Plugin.Warn("RTB opportunity AAM", e); }
        }
    }

    /// AAM LOAD when an aircraft goes into combat airborne, AAM HOME when it lands (landing state -> taxi / parked).
    /// Logged for tuned and stock aircraft alike, so the stock twins count unfired missiles too.
    [HarmonyPatch(typeof(Pilot), nameof(Pilot.SwitchState))]
    internal static class Pilot_SwitchState_AamLog
    {
        private static void Prefix(Pilot __instance, PilotBaseState state)
        {
            try
            {
                Aircraft ac = __instance.aircraft;
                if (ac == null || ac.Player != null || !Plugin.IsHost || state == null) return;
                PilotBaseState cur = __instance.currentState;
                if (cur == state) return;
                if ((state == __instance.AICombatState || state == __instance.AIHeloCombatState) && ac.radarAlt > 5f) OppAam.LogLoad(ac);
                bool fromLanding = cur is AIPilotLandingState || cur is AIHeloLandingState || cur is AIPilotShortLandingState;
                if (fromLanding && (state == __instance.AITaxiState || state == __instance.parkedState)) OppAam.LogHome(ac, "landed");
            }
            catch (Exception e) { Plugin.Warn("AAM load log", e); }
        }
    }
}
