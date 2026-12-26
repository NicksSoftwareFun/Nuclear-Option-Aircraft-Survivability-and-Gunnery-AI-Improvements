using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace AIPilotTuning
{
    /// Flare discipline. Stock holds the flare trigger for as long as an IR missile is inbound, which empties the
    /// dispensers against a site that keeps firing. Each flare the seeker sees adds to its confusion for the rest of
    /// its flight, so spacing them costs little: sparse while the missile is far, full rate in the last seconds,
    /// and a reserve kept back once the dispensers run low.
    internal static class FlarePacer
    {
        private class State { public float next = -100f, open = -100f; }
        private static readonly ConditionalWeakTable<Aircraft, State> table = new ConditionalWeakTable<Aircraft, State>();

        /// Flares left as a fraction of a full load, or -1 without a flare dispenser.
        internal static float Left(Aircraft ac)
        {
            if (ac?.countermeasureManager == null || !ac.countermeasureManager.TryGetFlareEjector(out FlareEjector fe) || fe == null) return -1f;
            int max = fe.GetMaxAmmo();
            if (max <= 0) return fe.GetAmmo() > 0 ? 1f : 0f;
            return Mathf.Clamp01((float)fe.GetAmmo() / max);
        }

        /// Time until the nearest inbound IR missile arrives, or -1 if none is inbound.
        internal static float NearestIR(Aircraft ac)
        {
            MissileWarning mw = ac.GetMissileWarningSystem();
            if (mw == null) return -1f;
            float best = -1f;
            foreach (Missile m in mw.knownMissiles)
            {
                if (m == null || m.disabled || m.GetSeekerType() != "IR") continue;
                Vector3 to = ac.transform.position - m.transform.position;
                float dist = to.magnitude;
                float closing = Vector3.Dot(m.rb.linearVelocity - ac.rb.linearVelocity, to.normalized);
                float t = dist / Mathf.Max(closing, 50f);
                if (best < 0f || t < best) best = t;
            }
            return best;
        }

        internal static bool Allow(Aircraft ac)
        {
            State st = table.GetOrCreateValue(ac);
            float now = Time.timeSinceLevelLoad;
            if (now < st.open) return true;
            float tti = NearestIR(ac);
            if (tti < 0f) return true;               // no IR missile inbound (or not one we can see): leave it to stock
            float left = Left(ac);
            float gap;
            if (left >= 0f && left < 0.3f) gap = tti < 2f ? 0.35f : tti < 4f ? 1f : -1f;
            else gap = tti < 2.5f ? 0f : tti < 5f ? 0.5f : 1.2f;
            if (gap == 0f) return true;
            if (gap < 0f || now < st.next) return false;
            st.next = now + gap;
            st.open = now + 0.1f;
            return true;
        }
    }

    /// Radar warnings worth reacting to: a radar guiding a missile at us, one on a ground unit that can shoot at
    /// aircraft itself, or one on an aircraft that carries air-to-air missiles. Search radars (radar station buildings, radar vehicles that are only tracking) are not threats to
    /// notch or hide from; any launcher they cue still shows up as a missile warning.
    internal static class Rwr
    {
        internal static bool Dangerous(Aircraft.OnRadarWarning e)
        {
            Unit em = e.emitter;
            if (em == null || em is Missile || em.disabled) return false;
            if (e.isTarget) return true;
            try
            {
                // aircraft radars (Medusa, Mercator AWACS, ...) only matter when that aircraft carries air-to-air missiles
                if (em is Aircraft)
                {
                    foreach (WeaponStation ws in em.weaponStations)
                    {
                        WeaponInfo wi = ws?.WeaponInfo;
                        if (ws.Ammo > 0 && OppAam.IsAam(wi) && !wi.jammer) return true;
                    }
                    return false;
                }
                return em.GetMaxRangeAntiAir() > 0f;
            }
            catch { return true; }
        }
    }

    // stock jets drop 20 m (50 m when guided on) for every radar warning, search radars included
    [HarmonyPatch(typeof(AIPilotCombatModes), "AICombat_OnRadarWarning")]
    internal static class AIPilotCombatModes_OnRadarWarning_Filter
    {
        [HarmonyPriority(Priority.First)]
        private static bool Prefix(AIPilotCombatModes __instance, Aircraft.OnRadarWarning source)
        {
            try
            {
                Aircraft ac = F.aircraft(__instance);
                return ac == null || !Plugin.Active(ac) || Rwr.Dangerous(source);
            }
            catch { return true; }
        }
    }

    [HarmonyPatch(typeof(CountermeasureManager), nameof(CountermeasureManager.DeployCountermeasure))]
    internal static class CountermeasureManager_DeployCountermeasure
    {
        private static bool Prefix(CountermeasureManager __instance, Aircraft aircraft)
        {
            try
            {
                if (aircraft == null || aircraft.Player != null || !Plugin.Active(aircraft) || !__instance.activeIndex.HasValue) return true;
                CmStations c = CmStations.Of(aircraft);
                if (c.flares < 0 || __instance.activeIndex.Value != c.flares) return true;
                return FlarePacer.Allow(aircraft);
            }
            catch (Exception e) { Plugin.Warn("flare pacing", e); return true; }
        }
    }

    internal partial class Brain
    {
        private bool oppSalvo;
        private float oppScanAt = -100f;

        /// While flying to a planned release point, egressing, beaming a radar or heading home with weapons left the
        /// stock target choice is off. Any target our side tracks that is already inside a weapon's release window
        /// (range, line of sight, inside the release cone: no turn needed) gets a shot on the way, then the plan goes on.
        private void OpportunityScan()
        {
            if (node == null || (salvoLeft > 0 || mixLeft > 0) || Now - oppScanAt < 1f) return;
            oppScanAt = Now;
            bool evading = F.Evade(s) != F.EvadeNone;
            bool busy = mode == TMode.Reposition || mode == TMode.Egress || mode == TMode.Home || mode == TMode.Seek;
            if (!busy && !(evading && mode == TMode.None)) return;
            // on the way to a radar SAM the missiles are kept for one full salvo: two or three from far out are all shot down
            if (mode == TMode.Reposition && MaskedHunt(planTarget) && Geo.FlatDist(planTargetPos, Me) > HuntRing) return;
            if (HQ == null || Memory.MunitionsLeft(ac) <= 0) return;
            float maxR = 0f;
            foreach (WeaponStation w in ac.weaponStations)
                if (Usable(w) && !w.WeaponInfo.bomb && !w.WeaponInfo.glideBomb && !w.WeaponInfo.laserGuided) maxR = Mathf.Max(maxR, w.WeaponInfo.targetRequirements.maxRange);
            if (maxR <= 0f) { LightOpportunity(); return; }
            WeaponStation best = null;
            Unit bu = null;
            float bs = 0f, bd = 0f, ba = 0f;
            int checks = 0;
            foreach (var kv in HQ.trackingDatabase)
            {
                // aircraft are handled by OpportunityAam (Opportunity.cs, 0.9.7), which runs first in Fixed() for AAM carriers
                if (!kv.Value.TryGetUnit(out Unit u) || u == null || u.disabled || u is Aircraft || u is Missile || u.NetworkHQ == null || u.NetworkHQ == HQ) continue;
                if (Skipped(u) || !HQ.IsTargetPositionAccurate(u, 100f)) continue;
                Vector3 tp = kv.Value.lastKnownPosition.ToLocalPosition();
                float d = Vector3.Distance(tp, Me);
                if (d > maxR || (MaskedHunt(u) && d > HuntRing + 1000f)) continue;
                float ang = Vector3.Angle(tp - Me, ac.transform.forward);
                if (ang > 60f || ++checks > 12) continue;
                Vector3 eye = tp; eye.y = Mathf.Max(eye.y, Geo.Ground(eye) + 2f);
                bool los = Geo.Los(eye, Me);
                foreach (WeaponStation w in ac.weaponStations)
                {
                    if (!Usable(w)) continue;
                    WeaponInfo wi = w.WeaponInfo;
                    if (wi.bomb || wi.glideBomb || wi.laserGuided || !SurfaceAttack(u, wi) || wi.armorTierEffectiveness < u.definition.armorTier) continue;
                    TargetRequirements tr = wi.targetRequirements;
                    if (ac.speed < tr.minOwnerSpeed || d <= tr.minRange || d >= tr.maxRange || ang >= tr.minAlignment) continue;
                    if (!los && !(wi.missile && wi.overHorizon)) continue;
                    float opp = Opportunity(w, u);
                    if (opp > bs) { bs = opp; best = w; bu = u; bd = d; ba = ang; }
                }
            }
            if (best == null) { LightOpportunity(); return; }
            string doing = evading ? "beaming a missile" : mode == TMode.Reposition ? "flying to the release point" : mode == TMode.Egress ? "egressing" : mode == TMode.Home ? "heading home" : "searching";
            Plugin.Decision(ac, $"TARGET OF OPPORTUNITY: {bu.unitName} {bd / 1000f:F1} km, {ba:F0} deg off the nose, already in {best.WeaponInfo.weaponName} parameters while {doing} -> fire, no turn, carry on");
            TMode keep = mode;
            QuickRelease(best, bu, false);
            egressAfterSalvo = false;
            oppSalvo = true;
            if (keep != TMode.None) F.allowTargetAssessment(s) = false;
        }

        /// Light attackers on a push (on the way to a release point): eagerly attack targets on the way, to either side,
        /// not only inside the no-turn shot cone . Short-range SAMs, AAA and vehicles (convoys) count;
        /// long-range radar SAMs (reach over 8 km) are left for the planner. The release point for the side attack must be
        /// hidden by terrain from every known SAM other than the target itself and outside other gun air defence, so the
        /// push stays out of the long-range SAM's sight. Checked every 4 s, a switch at most every 20 s.
        // 0.9.7 (suite 23, first run): no PUSH TARGET at all. This ran only in Reposition, and only from OpportunityScan,
        // which returns early unless the aircraft is repositioning, egressing, heading home or searching. The pushing
        // Cricket and Brawler spent the run in Recon (armed reconnaissance toward the site) and in stock attack runs, so
        // the check never ran. (The side groups were also hardly seen: one truck of the east group, at 1.8 km.)
        // Now it runs from Fixed() in Reposition, Recon, Seek and stock flying-to-target / no-target, and every rejected
        // candidate logs why, once per candidate per 20 s.
        private float lightScanAt = -100f;
        private readonly Dictionary<Unit, float> pushRejectLog = new Dictionary<Unit, float>();
        private void PushReject(Unit u, string why)
        {
            // 1.0: once per target per sortie (test6 Escalation: 154 skip lines in 5 min, mostly MBTs with no usable weapon)
            if (pushRejectLog.ContainsKey(u)) return;
            pushRejectLog[u] = Now;
            Plugin.Decision(ac, $"PUSH TARGET skipped: {u.unitName} ({why})");
        }
        /// 1.0 (suites 25/26 on test3: a pushing Brawler and Cricket took the AFV8 from a release point the
        /// Exposure check called hidden, then died to the Linebreaker 5 km away). Exposure needs terrain line of sight
        /// from the SAM to the release point at release height; the pop-up climbs higher and the approach passes closer.
        /// So any other known missile SAM whose reach (+20%) covers the release point, or the midpoint of the way there,
        /// rules the candidate out whatever the terrain says.
        private string PushCoveredBy(Vector3 p, Unit target)
        {
            Vector3 mid = (p + Me) * 0.5f;
            foreach (Threat t in Threats)
            {
                if (t.fighter || t.gunAA || t.unit == null || t.unit == target) continue;
                float r = t.range * 1.2f;
                if (Geo.FlatDist(t.pos, p) < r || Geo.FlatDist(t.pos, mid) < t.range) return t.unit.unitName;
            }
            return null;
        }

        /// Strike planner candidate rejected (1.0), once per unit per 20 s.
        private readonly Dictionary<Unit, float> planRejectLog = new Dictionary<Unit, float>();
        private void PlanReject(Unit u, string why)
        {
            if (planRejectLog.TryGetValue(u, out float t) && Now - t < 20f) return;
            planRejectLog[u] = Now;
            Plugin.Decision(ac, $"PLAN skipped: {u.unitName} ({why})");
        }

        private void LightOpportunity()
        {
            if (!Light || Now - lightOppAt < 20f || Now - lightScanAt < 4f || HQ == null) return;
            if (salvoLeft > 0 || mixLeft > 0 || laserState != 0) return;
            int sm = F.Mode(s);
            bool stockFree = mode == TMode.None && (sm == F.FlyingToTarget || sm == F.NoTarget) && F.Evade(s) == F.EvadeNone;
            if (!(mode == TMode.Reposition || mode == TMode.Recon || mode == TMode.Seek || stockFree)) return;
            lightScanAt = Now;
            Unit cur = F.currentTarget(s);
            WeaponStation best = null; Unit bu = null; float bs = 0f, bd = 0f, bang = 0f;
            int checks = 0;
            foreach (var kv in HQ.trackingDatabase)
            {
                if (!kv.Value.TryGetUnit(out Unit u) || u == null || u.disabled || u is Aircraft || u is Missile || u.NetworkHQ == null || u.NetworkHQ == HQ) continue;
                if (u == planTarget || u == cur || Skipped(u) || !HQ.IsTargetPositionAccurate(u, 100f)) continue;
                if (u is Building) continue;
                bool sam = IsThreat(u);
                if (sam && ThreatRange(u) > 8000f) continue;   // long-range radar SAMs stay with the planner
                Vector3 tp = kv.Value.lastKnownPosition.ToLocalPosition();
                float d = Geo.FlatDist(tp, Me);
                if (d > 12000f) continue;
                float ang = Vector3.Angle(Geo.Flat(tp - Me), Geo.Flat(ac.transform.forward));
                if (ang > 110f) { PushReject(u, $"{ang:F0} deg off the nose, limit 110"); continue; }
                if (++checks > 20) continue;
                string why = "no usable short-range weapon for it";
                foreach (WeaponStation w in ac.weaponStations)
                {
                    if (!Usable(w) || !SurfaceAttack(u, w.WeaponInfo) || w.WeaponInfo.armorTierEffectiveness < u.definition.armorTier) continue;
                    if (Gravity(w.WeaponInfo)) continue;
                    float R0 = w.WeaponInfo.targetRequirements.maxRange * (u.speed > 3f ? 0.65f : 0.85f);
                    if (d > Mathf.Max(R0 + 6000f, R0 * 1.8f)) { why = $"{d / 1000f:F1} km, too far for {w.WeaponInfo.weaponName}"; continue; }
                    Vector3 p = tp + Geo.Flat(Me - tp).normalized * Mathf.Min(R0, d);
                    p.y = Geo.Ground(p) + MinAlt + 60f;
                    int ex = Exposure(p, u);
                    if (ex > 0) { why = $"release point seen by {ex} known SAM(s)"; continue; }
                    if (GunCovered(p)) { why = "release point inside other gun air defence"; continue; }
                    string cov = PushCoveredBy(p, u);
                    if (cov != null) { why = $"release point covered by {cov}"; continue; }
                    // a short-range SAM must be killable from outside its own reach
                    if (sam && R0 < ThreatRange(u) * 1.02f) { why = $"its reach {ThreatRange(u) / 1000f:F1} km beats {w.WeaponInfo.weaponName} {R0 / 1000f:F1} km"; continue; }
                    float opp = Opportunity(w, u);
                    if (opp <= 0f) { why = $"{w.WeaponInfo.weaponName} not worth it"; continue; }
                    // nearer and further forward first; SAMs that cover our push count double
                    float sc = opp * Mathf.Max(u.definition.value, 0.1f) * (sam ? 2f : 1f) / (1f + d / 4000f) / (1f + ang / 90f);
                    why = null;
                    if (sc > bs) { bs = sc; best = w; bu = u; bd = d; bang = ang; }
                }
                if (why != null) PushReject(u, why);
            }
            if (best == null) return;
            lightOppAt = Now;
            Unit was = planTarget ?? cur;
            Plugin.Decision(ac, $"PUSH TARGET: {bu.unitName} {bd / 1000f:F1} km, {bang:F0} deg off the nose, release point hidden from and outside other known SAMs, on the way to {(was != null ? was.unitName : "the release point")} (mode {(mode != TMode.None ? mode.ToString() : F.ModeName(sm))}) -> attack it with {best.WeaponInfo.weaponName}, re-plan after");
            if (!StartAttack(bu, best)) Plugin.Decision(ac, $"PUSH TARGET: no direct run on {bu.unitName}, carry on");
        }

        // ------------------------------------------------------------------ laser guiding: use the time on station
        private static readonly AccessTools.FieldRef<LaserDesignator, float> DesignatorRange = AccessTools.FieldRefAccess<LaserDesignator, float>("range");
        private Unit lzTarget, lzLaserTarget;
        private WeaponStation lzStation;
        private int lzShots;
        private readonly HashSet<Unit> lzDone = new HashSet<Unit>();
        private float lzScanAt = -100f, lzFireAt = -100f, lzSince = -100f;

        /// A laser-guided missile we are still guiding (stock fires one, then flies away from the target until it lands).
        private bool Guiding(out Unit laserTarget)
        {
            laserTarget = F.currentTarget(s);
            if (F.Mode(s) != F.UsingLaserGuided || mode != TMode.None || laserTarget == null || laserTarget.disabled) return false;
            List<Missile> act = F.activeLaserGuided(s);
            if (act == null) return false;
            foreach (Missile m in act) if (m != null && !m.disabled) return true;
            return false;
        }

        /// While the laser holds the first target, bring the other weapons onto other targets in the area: pick the best
        /// own-side track that a fire-and-forget weapon can reach from here, turn toward it only if the turn keeps the
        /// laser spot (designator range and line of sight) and adds no known air defence exposure. Runs after the stock
        /// 1 s check, which would otherwise point us at the nearest airbase for the whole guiding time.
        private void LaserOnStation()
        {
            if (node == null || HQ == null || !Guiding(out Unit lt) || (salvoLeft > 0 || mixLeft > 0) || !TrackedPos(lt, out Vector3 ltp))
            {
                if (lzTarget != null) Plugin.Decision(ac, $"Laser time on station over -> {(lzShots > 0 ? $"{lzShots} extra shot(s) on {lzTarget.unitName}" : $"no shot on {lzTarget.unitName}")}");
                lzTarget = null; lzStation = null; lzLaserTarget = null; lzDone.Clear();
                return;
            }
            LaserDesignator des = ac.GetLaserDesignator();
            float desRange = des != null ? DesignatorRange(des) * 0.95f : float.MaxValue;
            Vector3 spot = ltp; spot.y = Mathf.Max(spot.y, Geo.Ground(spot) + 2f);
            bool Keeps(Vector3 p) => Vector3.Distance(p, ltp) < desRange && Geo.Los(spot, p);

            bool valid = lzTarget != null && !lzTarget.disabled && lzStation != null && lzStation.Ammo > 0 && lzLaserTarget == lt
                         && HQ.IsTargetPositionAccurate(lzTarget, 100f) && lzShots < 6 && Now - lzSince < 40f;
            if (valid && TrackedPos(lzTarget, out Vector3 cp))
            {
                if (Attacks(lzTarget) + 1e-4f >= Need(lzStation, lzTarget) && lzShots > 0) valid = false;
                else if (Vector3.Distance(cp, Me) > lzStation.WeaponInfo.targetRequirements.maxRange) valid = false;
            }
            else valid = false;

            if (!valid && Now - lzScanAt >= 1f)
            {
                lzScanAt = Now;
                Unit prev = lzTarget;
                lzTarget = null; lzStation = null;
                float maxR = 0f;
                foreach (WeaponStation w in ac.weaponStations)
                    if (Usable(w) && !w.WeaponInfo.bomb && !w.WeaponInfo.glideBomb && !w.WeaponInfo.laserGuided) maxR = Mathf.Max(maxR, w.WeaponInfo.targetRequirements.maxRange);
                if (maxR <= 0f) return;
                int here = Exposure(Me, null);
                float bs = 0f, bd = 0f, bang = 0f;
                int checks = 0;
                foreach (var kv in HQ.trackingDatabase)
                {
                    if (!kv.Value.TryGetUnit(out Unit u) || u == null || u == lt || u == prev || lzDone.Contains(u) || u.disabled || u is Aircraft || u is Missile || u.NetworkHQ == null || u.NetworkHQ == HQ) continue;
                    if (Skipped(u) || !HQ.IsTargetPositionAccurate(u, 100f)) continue;
                    Vector3 tp = kv.Value.lastKnownPosition.ToLocalPosition();
                    float d = Vector3.Distance(tp, Me);
                    if (d > maxR || Geo.FlatDist(tp, ltp) > 10000f || ++checks > 16) continue;
                    Vector3 eye = tp; eye.y = Mathf.Max(eye.y, Geo.Ground(eye) + 2f);
                    bool los = Geo.Los(eye, Me);
                    float ang = Vector3.Angle(tp - Me, ac.transform.forward);
                    // the turn: a point 2.5 km down the new heading must still see the spot and be no more exposed
                    Vector3 ahead = Me + Geo.Flat(tp - Me).normalized * Mathf.Min(2500f, d * 0.5f);
                    if (ang > 15f && (!Keeps(ahead) || Exposure(ahead, null) > here)) continue;
                    foreach (WeaponStation w in ac.weaponStations)
                    {
                        if (!Usable(w)) continue;
                        WeaponInfo wi = w.WeaponInfo;
                        if (wi.bomb || wi.glideBomb || wi.laserGuided || !SurfaceAttack(u, wi) || wi.armorTierEffectiveness < u.definition.armorTier) continue;
                        TargetRequirements tr = wi.targetRequirements;
                        if (ac.speed < tr.minOwnerSpeed || d <= tr.minRange * 1.2f || d >= tr.maxRange * 0.95f) continue;
                        if (!los && !(wi.missile && wi.overHorizon)) continue;
                        if (Attacks(u) + 1e-4f >= Need(w, u)) continue;
                        float score = Opportunity(w, u) / (1f + ang / 60f);
                        if (score > bs) { bs = score; lzTarget = u; lzStation = w; bd = d; bang = ang; }
                    }
                }
                if (lzTarget == null) return;
                lzLaserTarget = lt;
                lzShots = 0;
                lzSince = Now;
                Plugin.Decision(ac, $"LASER TIME ON STATION: guiding on {lt.unitName}, {lzStation.WeaponInfo.weaponName} onto {lzTarget.unitName} {bd / 1000f:F1} km, {bang:F0} deg off the nose{(bang > lzStation.WeaponInfo.targetRequirements.minAlignment ? " -> turning, laser keeps the spot" : " -> no turn needed")}");
            }
            if (lzTarget == null || !TrackedPos(lzTarget, out Vector3 aim)) return;
            // steer for the second target instead of the stock run toward the airbase
            Vector3 head = Me + Geo.Flat(aim - Me).normalized * Mathf.Min(2500f, Vector3.Distance(aim, Me) * 0.5f);
            if (!Keeps(head)) { Plugin.Decision(ac, $"Turn toward {lzTarget.unitName} would lose the laser spot on {lt.unitName} -> hold the laser"); lzTarget = null; return; }
            F.destination(s) = (Me + Geo.Flat(aim - Me).normalized * 3000f).ToGlobalPosition();
        }

        /// Release on the second target the moment it is inside the weapon's window. Fired straight from the station so
        /// the target list (what the designator lases) stays on the laser target.
        private void LaserOnStationFire()
        {
            if (lzTarget == null || lzStation == null || Now - lzFireAt < 0.5f || !Guiding(out Unit lt) || lt != lzLaserTarget) return;
            if (lzTarget.disabled || lzStation.Ammo <= 0 || !lzStation.Ready() || lzStation.SalvoInProgress || lzStation.SafetyIsOn(ac) || !TrackedPos(lzTarget, out Vector3 tp)) return;
            WeaponInfo wi = lzStation.WeaponInfo;
            TargetRequirements tr = wi.targetRequirements;
            float d = Vector3.Distance(tp, Me), ang = Vector3.Angle(tp - Me, ac.transform.forward);
            if (d <= tr.minRange || d >= tr.maxRange || ang >= tr.minAlignment || ac.speed < tr.minOwnerSpeed) return;
            Vector3 eye = tp; eye.y = Mathf.Max(eye.y, Geo.Ground(eye) + 2f);
            if (!Geo.Los(eye, Me) && !(wi.missile && wi.overHorizon)) return;
            float need = Need(lzStation, lzTarget);
            if (lzShots > 0 && (Attacks(lzTarget) + 1e-4f >= need || lzShots >= Mathf.CeilToInt(need - 1e-4f))) { lzDone.Add(lzTarget); lzTarget = null; return; }
            lzFireAt = Now;
            lzStation.LaunchMount(ac, lzTarget, tp.ToGlobalPosition());
            lzShots++;
            if (lzShots >= Mathf.CeilToInt(need - 1e-4f)) lzDone.Add(lzTarget);
            Plugin.Decision(ac, $"LASER TIME ON STATION: {wi.weaponName} away at {lzTarget.unitName} {d / 1000f:F1} km while the laser holds {lt.unitName} (shot {lzShots})");
        }

        internal Unit shootBackTarget;
        internal float shootBackUntil;

        /// Firing back at the site that just launched at us (salvo still pending): no beaming, nose stays on it.
        internal bool Pressing => salvoLeft > 0 && salvoTarget != null && salvoTarget == shootBackTarget && Now - salvoStart < 8f;

        /// A ground or ship launcher that just fired at us and sits inside the range of something we carry: turn in
        /// and shoot it instead of only defending. Against IR missiles the flares work whichever way we point; against
        /// radar missiles only take a shot that needs no turn, the beam is what keeps us alive.
        internal bool ShootBack(Unit shooter, Missile m, WeaponInfo gun = null)
        {
            if (node == null || shooter == null || shooter.disabled || shooter is Aircraft || (m == null && gun == null)) return false;
            if ((salvoLeft > 0 || mixLeft > 0) || mode == TMode.Crank || mode == TMode.PopUp || mode == TMode.StandoffHold) return false;
            if (!TrackedPos(shooter, out Vector3 sp) || !HQ.IsTargetPositionAccurate(shooter, 100f)) return false;
            // gunfire: a gun stream is beaten by leaving its reach or killing it; turning in to shoot costs nothing extra
            bool ir = m != null ? m.GetSeekerType() == "IR" : true;
            float d = Vector3.Distance(sp, Me);
            // the radar SAM we are hunting: a salvo from far out is shot down on the way, keep it for the planned release point
            if (MaskedHunt(shooter) && d > HuntRing + 1000f) return false;
            float ang = Vector3.Angle(sp - Me, ac.transform.forward);
            Vector3 eye = sp; eye.y = Mathf.Max(eye.y, Geo.Ground(eye) + 3f);
            bool los = Geo.Los(eye, Me);
            WeaponStation best = null;
            float bs = 0f;
            foreach (WeaponStation w in ac.weaponStations)
            {
                if (!Usable(w)) continue;
                WeaponInfo wi = w.WeaponInfo;
                if (wi.bomb || wi.glideBomb || !SurfaceAttack(shooter, wi) || wi.armorTierEffectiveness < shooter.definition.armorTier) continue;
                TargetRequirements tr = wi.targetRequirements;
                if (ac.speed < tr.minOwnerSpeed || d <= tr.minRange || d >= tr.maxRange * 0.95f) continue;
                if (!los && !(wi.missile && wi.overHorizon)) continue;
                if ((!ir || wi.laserGuided) && ang > tr.minAlignment) continue;
                float opp = Opportunity(w, shooter);
                if (opp <= 0f) continue;
                float sc = opp * (ang < tr.minAlignment ? 2f : 1f) * (wi.missile ? 1.5f : 1f);
                if (sc > bs) { bs = sc; best = w; }
            }
            if (best == null) return false;
            if (mode != TMode.None) SetMode(TMode.None, null);
            shootBackTarget = shooter;
            shootBackUntil = Now + 30f;
            Plugin.Decision(ac, $"SHOOT BACK: {shooter.unitName} {(m != null ? "fired " + m.GetWeaponInfo()?.weaponName : "is shooting its " + gun.weaponName)} at us from {d / 1000f:F1} km, inside our {best.WeaponInfo.weaponName} range ({best.WeaponInfo.targetRequirements.maxRange / 1000f:F1} km) -> {(m == null ? "turn in, fire" : ir ? "turn in, flares, fire" : "already lined up, fire")}, then get out");
            QuickRelease(best, shooter, false);
            return true;
        }
    }
}
