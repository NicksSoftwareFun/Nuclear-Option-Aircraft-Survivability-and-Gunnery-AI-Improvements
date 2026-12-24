using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace AIPilotTuning
{
    /// Air-to-air, from the simulation: shots inside an aspect-based no-escape range instead of at maximum range,
    /// crank after an air-to-air shot so the enemy's reply has to fly further, and self-defence shots at enemy
    /// fighters our side tracks while we are busy with something else (0.8x range, at most 2 in flight, 6 s apart).
    internal partial class Brain
    {
        private float crankUntil, crankSign = 1f, crankAngle, lastSelfDefence = -100f, airHoldLog = -100f;
        private Unit crankTarget;
        private Missile crankMissile, lastMissile;
        private bool selfDefenceFiring;
        private readonly List<KeyValuePair<Unit, Missile>> sdShots = new List<KeyValuePair<Unit, Missile>>();

        private Unit sdTarget;
        internal void OnSelfDefenceLaunch(Missile m) { if (sdTarget != null && m != null) sdShots.Add(new KeyValuePair<Unit, Missile>(sdTarget, m)); }

        internal static bool Airborne(Unit t) => t is Aircraft && t.radarAlt > 10f;

        /// An airborne enemy aircraft our side tracks accurately, that one of our loaded air-to-air missiles can be
        /// used against, within 1.5x that missile's range. Used to keep a fighter with missiles left in the fight
        /// instead of flying home once its bombs are gone.
        internal static bool AirTargetNear(Aircraft ac, out Unit best, out float bestD, out WeaponStation aam)
        {
            best = null; bestD = float.MaxValue; aam = null;
            FactionHQ hq = ac.NetworkHQ;
            if (hq == null) return false;
            float reach = 0f;
            foreach (WeaponStation ws in ac.weaponStations)
            {
                WeaponInfo wi = ws?.WeaponInfo;
                if (wi == null || !wi.missile || ws.Ammo <= 0 || wi.effectiveness.antiAir < 0.5f) continue;
                if (wi.targetRequirements.maxRange > reach) { reach = wi.targetRequirements.maxRange; aam = ws; }
            }
            if (aam == null) return false;
            Vector3 me = ac.transform.position;
            foreach (var kv in hq.trackingDatabase)
            {
                if (!kv.Value.TryGetUnit(out Unit u) || !(u is Aircraft) || u.disabled || u.NetworkHQ == null || u.NetworkHQ == hq || !Airborne(u)) continue;
                if (!hq.IsTargetPositionAccurate(u, 1000f)) continue;
                float d = Vector3.Distance(kv.Value.lastKnownPosition.ToLocalPosition(), me);
                if (d > reach * 1.5f || d >= bestD) continue;
                best = u; bestD = d;
            }
            return best != null;
        }

        private float airHuntAt = -100f;

        /// Bombs gone but air-to-air missiles left and an enemy aircraft close by: stay and fight it.
        internal int airHuntFails;
        private int huntAmmo = -1;
        private bool huntGaveUp;

        private int AamAmmo()
        {
            int n = 0;
            foreach (WeaponStation ws in ac.weaponStations)
                if (ws?.WeaponInfo != null && ws.WeaponInfo.missile && ws.WeaponInfo.effectiveness.antiAir >= 0.5f) n += ws.Ammo;
            return n;
        }

        /// Counts one more air hunt; true once two in a row ended with no air-to-air missile fired.
        internal bool HuntSpent()
        {
            int ammo = AamAmmo();
            if (huntAmmo >= 0 && ammo >= huntAmmo) airHuntFails++; else airHuntFails = 0;
            huntAmmo = ammo;
            return airHuntFails >= 2;
        }

        private bool TryAirHunt(string why)
        {
            if (Nuke.Sortie(ac)) return false;
            if (FuelJoker || !FuelOk()) return false;
            if (Now - airHuntAt < 20f || !AirTargetNear(ac, out Unit u, out float d, out WeaponStation aam)) return false;
            // 0.8.17: a Hammerhead went home -> AIR hunt -> broke off from a SAM -> home 16 times in 40 min without a shot.
            // Two hunts with no missile fired in between and we go home for good.
            if (HuntSpent())
            {
                if (!huntGaveUp) { huntGaveUp = true; Plugin.Decision(ac, $"{why}; {u.unitName} {d / 1000f:F1} km away but two air hunts came to nothing -> going home for good"); }
                return false;
            }
            airHuntAt = Now;
            Resume($"{why}; {aam.Ammo} {aam.WeaponInfo.weaponName} left and {u.unitName} {d / 1000f:F1} km away -> AIR: stay and fight instead of going home");
            return true;
        }

        private static bool HasAam(Unit u)
        {
            foreach (WeaponStation ws in u.weaponStations)
                if (ws?.WeaponInfo != null && ws.WeaponInfo.missile && ws.WeaponInfo.effectiveness.antiAir > 0f && ws.Ammo > 0) return true;
            return false;
        }

        /// Range we shoot an aircraft from: full range head-on and closing, much less against a target flying away.
        internal float AirShotRange(WeaponInfo wi, Unit t, Vector3 tp, float k)
        {
            float max = wi.targetRequirements.maxRange;
            if (k >= 1f) return max;
            float aspect = 0.5f;
            // target motion only while our side actually sees it (the stock AI leads its shots the same way)
            if (t.rb != null && HQ.IsTargetPositionAccurate(t, 100f))
            {
                Vector3 tv = t.rb.linearVelocity;
                Vector3 los = (tp - Me).normalized;
                aspect = Mathf.Clamp01((Vector3.Dot(-tv, los) / Mathf.Max(tv.magnitude, 1f) + 1f) * 0.5f);
            }
            return max * Mathf.Lerp(k * 0.65f, k, aspect);
        }

        // 0.8.42 ("a rear aspect shot with an MMR-S3 within 3 km is the best way to secure a kill; IR missiles
        // aren't that great given flare performance"). Game code, IRSeeker.OnTargetFlare: a flare breaks the lock when the
        // accumulated dazzle exceeds intensity * (1 + AspectCoef) / (RangeCoef + background), with AspectCoef 0.5 head-on and
        // 2.0 from dead astern (3x vs 1.5x the target's own heat), and RangeCoef growing with range / maxRange. So the same
        // flares seduce a head-on or long IR shot far more easily. 0.8.39 data: MMR-S3 head-on 10-17 km 0/9, rear 4-7 km 1/5.
        // Skill >= 1: IR only from the rear quarter (aspect >= 120) inside 4 km, or a snap shot inside 2 km.
        // Skill 0.5-1: rear quarter inside 6 km or anything inside 3 km. Below 0.5: stock (fires at max range).
        private string IrShotBlock(WeaponInfo wi, Unit t, Vector3 tp, float d)
        {
            if (!Tune.IrDiscipline.Value || wi == null || !Memory.IsIR(wi) || !(t is Aircraft) || ac.skill < 0.5f - 1e-4f) return null;
            float aspect = 90f;
            if (t.rb != null && t.rb.linearVelocity.sqrMagnitude > 100f)
                aspect = Vector3.Angle(Geo.Flat(t.rb.linearVelocity), Geo.Flat(Me - tp)); // 0 = its nose on us, 180 = we sit on its tail
            bool high = ac.skill >= 1f - 1e-4f;
            float rear = (high ? Tune.IrRearKmHigh.Value : Tune.IrRearKmMid.Value) * 1000f, snap = (high ? Tune.IrSnapKmHigh.Value : Tune.IrSnapKmMid.Value) * 1000f;
            if (d <= snap) return null;
            if (aspect >= Tune.IrRearAspect.Value && d <= rear) return null;
            return $"{wi.weaponName} at {d / 1000f:F1} km, aspect {aspect:F0} deg: IR only from the rear quarter inside {rear / 1000f:F0} km or inside {snap / 1000f:F0} km (flares)";
        }

        /// Called before the stock missile shot. False holds fire this frame.
        internal bool AirShotAllowed()
        {
            Unit t = F.currentTarget(s);
            WeaponStation st = ac.weaponManager.currentWeaponStation;
            WeaponInfo wi = st?.WeaponInfo;
            if (t == null || wi == null || !Airborne(t) || wi.effectiveness.antiAir <= 0f || node.a2aShot >= 1f) return true;
            if (!TrackedPos(t, out Vector3 tp)) return true;
            float d = Vector3.Distance(tp, Me);
            string irBlock = IrShotBlock(wi, t, tp, d);
            if (irBlock != null)
            {
                if (Now - airHoldLog > 10f) { airHoldLog = Now; Plugin.Decision(ac, $"HOLD IR: {irBlock}"); }
                return false;
            }
            float r = AirShotRange(wi, t, tp, node.a2aShot);
            if (d <= r) return true;
            if (Now - airHoldLog > 10f)
            {
                airHoldLog = Now;
                Plugin.Decision(ac, $"HOLD FIRE on {t.unitName} at {d / 1000f:F1} km: {wi.weaponName} max {wi.targetRequirements.maxRange / 1000f:F0} km, but at this aspect it only reliably catches it inside {r / 1000f:F1} km");
            }
            return false;
        }

        // ------------------------------------------------------------------ crank
        private void StartCrank(Unit t, Missile m)
        {
            crankTarget = t;
            crankMissile = m;
            string seeker = m != null ? m.GetSeekerType() : "";
            bool sarh = seeker == "SARH";
            // semi-active: we must keep it in our radar, so a smaller offset for longer; fire-and-forget: wider and shorter
            crankAngle = sarh ? 40f : 55f;
            float d = TrackedPos(t, out Vector3 tp) ? Vector3.Distance(tp, Me) : 10000f;
            float tof = m != null && m.GetWeaponInfo() != null ? d / Mathf.Max(m.GetWeaponInfo().GetMaxSpeed() * 0.7f, 300f) : 10f;
            crankUntil = Now + Mathf.Clamp(sarh ? tof + 2f : tof * 0.6f, 6f, sarh ? 25f : 12f);
            Vector3 to = Geo.Flat(tp - Me).normalized;
            crankSign = Vector3.Dot(Vector3.Cross(Vector3.up, to), ac.transform.forward) >= 0f ? 1f : -1f;
            SetMode(TMode.Crank, $"CRANK {crankAngle:F0} deg off {t.unitName} after the {m?.GetWeaponInfo()?.weaponName} shot ({seeker}): slow the closure so its reply has to fly further, {crankUntil - Now:F0} s");
        }

        private void CheckCrank()
        {
            ControlInputs ci = F.controlInputs(s);
            if (ci != null) ci.throttle = 1f;
            F.followTerrain(s) = true;
            F.aimVelocity(s) = true;
            F.aimEffort(s) = 0.5f;
            bool missileGone = crankMissile == null || crankMissile.disabled;
            if (crankTarget == null || crankTarget.disabled || missileGone || Now > crankUntil)
            {
                string how = crankTarget == null || crankTarget.disabled ? "target down" : missileGone ? "missile gone" : "time up";
                SetMode(TMode.None, $"CRANK over ({how}) -> back on the attack");
                F.allowTargetAssessment(s) = true;
            }
        }

        private Vector3 CrankDir()
        {
            if (crankTarget == null || !TrackedPos(crankTarget, out Vector3 tp)) return Geo.Flat(ac.transform.forward).normalized;
            Vector3 to = Geo.Flat(tp - Me).normalized;
            return Quaternion.AngleAxis(crankSign * crankAngle, Vector3.up) * to;
        }

        // ------------------------------------------------------------------ self-defence shots
        private void SelfDefence()
        {
            if (!node.selfDefence || (salvoLeft > 0 || mixLeft > 0) || Now - lastSelfDefence < 6f) return;
            Unit cur = F.currentTarget(s);
            if (cur != null && Airborne(cur)) return; // already fighting in the air: stock + shot discipline handle it
            WeaponStation aam = null;
            foreach (WeaponStation ws in ac.weaponStations)
            {
                WeaponInfo wi = ws?.WeaponInfo;
                if (wi == null || ws.Ammo <= 0 || !wi.missile || wi.effectiveness.antiAir < 0.3f || !ws.Ready()) continue;
                if (aam == null || wi.targetRequirements.maxRange > aam.WeaponInfo.targetRequirements.maxRange) aam = ws;
            }
            if (aam == null) return;
            TargetRequirements tr = aam.WeaponInfo.targetRequirements;
            foreach (Threat t in Threats)
            {
                if (!t.fighter || !Airborne(t.unit) || !HQ.IsTargetPositionAccurate(t.unit, 100f)) continue;
                Vector3 tp = t.pos;
                float d = Vector3.Distance(tp, Me);
                if (d <= tr.minRange || d > AirShotRange(aam.WeaponInfo, t.unit, tp, 0.8f)) continue;
                if (IrShotBlock(aam.WeaponInfo, t.unit, tp, d) != null) continue;
                if (Vector3.Angle(tp - Me, ac.transform.forward) > tr.minAlignment) continue;
                TrackingInfo ti = HQ.GetTrackingData(t.unit.persistentID);
                if (ti != null && ti.missileAttacks >= 2) continue;
                // our own self-defence missiles still flying at it: one at a time
                sdShots.RemoveAll(kv => kv.Value == null || kv.Value.disabled || kv.Key == null || kv.Key.disabled);
                bool flying = false;
                foreach (var kv in sdShots) if (kv.Key == t.unit) { flying = true; break; }
                if (flying) continue;
                sdTarget = t.unit;
                WeaponStation prev = ac.weaponManager.currentWeaponStation;
                List<Unit> list = ac.weaponManager.GetTargetList();
                list.Clear();
                Aircraft pa = Memory.Analyzer;
                Memory.Analyzer = ac;
                int k;
                try
                {
                    ac.weaponManager.currentWeaponStation = aam;
                    k = CombatAI.LookForMissileTargets(ac, t.unit, aam, list);
                    ac.weaponManager.TargetListChanged();
                    if (k > 0)
                    {
                        selfDefenceFiring = true;
                        F.pilot(s)?.Fire();
                        lastSelfDefence = Now;
                        Plugin.Decision(ac, $"SELF-DEFENCE: {aam.WeaponInfo.weaponName} at {t.unit.unitName} {d / 1000f:F1} km ({aam.Ammo} left)");
                    }
                }
                finally
                {
                    selfDefenceFiring = false;
                    Memory.Analyzer = pa;
                    ac.weaponManager.currentWeaponStation = prev;
                    list.Clear();
                    if (cur != null) list.Add(cur);
                    ac.weaponManager.TargetListChanged();
                }
                return;
            }
        }
    }

    // ---------------------------------------------------------------------- patches
    [HarmonyPatch(typeof(AIPilotCombatModes), "UseMissiles")]
    internal static class AIPilotCombatModes_UseMissiles_AirGate
    {
        [HarmonyPriority(Priority.Low)]
        private static bool Prefix(AIPilotCombatModes __instance, bool checkMode)
        {
            if (checkMode) return true;
            try
            {
                Aircraft ac = F.aircraft(__instance);
                if (ac == null || !Plugin.Active(ac)) return true;
                return Brain.Get(__instance).AirShotAllowed();
            }
            catch (Exception e) { Plugin.Warn("air shot gate", e); return true; }
        }
    }

    /// Fixed-wing return to base: the stock pattern join flies a straight line to the runway, through anything.
    [HarmonyPatch(typeof(AIPilotLandingState), "JoinPattern")]
    internal static class AIPilotLandingState_JoinPattern
    {
        private static readonly AccessTools.FieldRef<AIPilotLandingState, Airbase> airbase = AccessTools.FieldRefAccess<AIPilotLandingState, Airbase>("airbase");
        private static readonly AccessTools.FieldRef<AIPilotLandingState, AircraftParameters> prm = AccessTools.FieldRefAccess<AIPilotLandingState, AircraftParameters>("aircraftParameters");
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AIPilotLandingState, float[]> state = new System.Runtime.CompilerServices.ConditionalWeakTable<AIPilotLandingState, float[]>();

        private static bool Prefix(AIPilotLandingState __instance, bool checkMode)
        {
            if (checkMode) return true;
            try
            {
                Aircraft ac = H.aircraft(__instance);
                Airbase ab = airbase(__instance);
                if (ac == null || ab == null || !Plugin.Active(ac) || ac.NetworkHQ == null) return true;
                Vector3 me = ac.transform.position, goal = ab.center.position;
                float d = Geo.FlatDist(goal, me);
                if (d < 15000f) return true;
                float[] st = state.GetValue(__instance, k => new float[5]);
                float now = Time.timeSinceLevelLoad;
                // st: [0] last route time, [1..3] route dir, [4] last log time
                if (st[0] == 0f || now - st[0] > 1f || now < st[0])
                {
                    Vector3 r = Routing.Dir(ac.NetworkHQ, me, goal, null, Routing.JetProbes, 150f);
                    st[0] = now; st[1] = r.x; st[2] = r.y; st[3] = r.z;
                }
                Vector3 dir = new Vector3(st[1], st[2], st[3]);
                float off = Vector3.Angle(dir, Geo.Flat(goal - me));
                if (off < 10f) return true;
                if (now - st[4] > 30f || now < st[4])
                {
                    st[4] = now;
                    Plugin.Decision(ac, $"ROUTE HOME around known air defence: {off:F0} deg off the direct line, {d / 1000f:F0} km to {ab.SavedAirbase?.DisplayName ?? "base"}");
                }
                AircraftParameters p = prm(__instance);
                ac.autopilot.AutoAim((me + dir * 8000f).ToGlobalPosition(), aimVelocity: false, ignoreCollisions: false, runwayAlign: false, 0.9f, 135f, followTerrain: true, p.turningRadius * 3f * 0.05f, Vector3.zero);
                ControlInputs ci = H.controlInputs(__instance);
                if (ci != null) { ci.throttle = p.cruiseThrottle; ci.customAxis1 = 1f; }
                return false;
            }
            catch (Exception e) { Plugin.Warn("route home", e); return true; }
        }
    }

    /// Helicopter return to base: route around known air defence, and evade missiles (stock landing helicopters ignore them).
    [HarmonyPatch(typeof(AIHeloLandingState), nameof(AIHeloLandingState.FixedUpdateState))]
    internal static class AIHeloLandingState_FixedUpdateState
    {
        private static readonly AccessTools.FieldRef<AIHeloLandingState, bool> reached = AccessTools.FieldRefAccess<AIHeloLandingState, bool>("reachedApproachPoint");
        private static readonly AccessTools.FieldRef<AIHeloLandingState, bool> touchedDown = AccessTools.FieldRefAccess<AIHeloLandingState, bool>("touchedDown");
        private static readonly AccessTools.FieldRef<AIHeloLandingState, Airbase.VerticalLandingPoint> point = AccessTools.FieldRefAccess<AIHeloLandingState, Airbase.VerticalLandingPoint>("landingPoint");
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AIHeloLandingState, float[]> state = new System.Runtime.CompilerServices.ConditionalWeakTable<AIHeloLandingState, float[]>();

        private static bool Prefix(AIHeloLandingState __instance, Pilot pilot)
        {
            try
            {
                Aircraft ac = H.aircraft(__instance);
                if (ac == null || !Plugin.Active(ac) || ac.NetworkHQ == null || touchedDown(__instance)) return true;
                var known = ac.GetMissileWarningSystem()?.knownMissiles;
                if (known != null && known.Count > 0 && ac.radarAlt > 5f && pilot.AIHeloCombatState != null)
                {
                    Plugin.Decision(ac, "MISSILE while heading home to land -> break off the approach and evade");
                    pilot.SwitchState(pilot.AIHeloCombatState);
                    return false;
                }
                Airbase.VerticalLandingPoint lp = point(__instance);
                if (reached(__instance) || lp == null) return true;
                Vector3 me = ac.transform.position, goal = lp.GetApproachPoint(ac).ToLocalPosition();
                float d = Geo.FlatDist(goal, me);
                if (d < 3000f) return true;
                float[] st = state.GetValue(__instance, k => new float[5]);
                float now = Time.timeSinceLevelLoad;
                if (st[0] == 0f || now - st[0] > 1f || now < st[0])
                {
                    Vector3 r = Routing.Dir(ac.NetworkHQ, me, goal, null, Routing.HeloProbes, 30f);
                    st[0] = now; st[1] = r.x; st[2] = r.y; st[3] = r.z;
                }
                Vector3 dir = new Vector3(st[1], st[2], st[3]);
                float off = Vector3.Angle(dir, Geo.Flat(goal - me));
                if (off < 15f) return true;
                if (now - st[4] > 30f || now < st[4])
                {
                    st[4] = now;
                    Plugin.Decision(ac, $"ROUTE HOME around known air defence: {off:F0} deg off the direct line, {d / 1000f:F1} km to go");
                }
                ac.autopilot.AutoAim((me + dir * 3000f).ToGlobalPosition(), 30f, Vector3.zero, Vector3.zero, true);
                return false;
            }
            catch (Exception e) { Plugin.Warn("helo route home", e); return true; }
        }
    }

    /// Joining the pattern with air-to-air missiles left while an enemy aircraft our side tracks is close: go back to
    /// combat (stock only does that for an inbound missile). High-value aircraft keep landing.
    [HarmonyPatch(typeof(AIPilotLandingState), "LandingState_CheckMode")]
    internal static class AIPilotLandingState_RejoinAir
    {
        private static readonly AccessTools.FieldRef<PilotBaseState, Pilot> pilotRef = AccessTools.FieldRefAccess<PilotBaseState, Pilot>("pilot");
        private static readonly System.Reflection.FieldInfo fuelField = AccessTools.Field(typeof(AIPilotLandingState), "fuelChecker");
        private static readonly System.Reflection.MethodInfo hasFuel = fuelField != null ? AccessTools.Method(fuelField.FieldType, "HasEnoughFuel") : null;
        private static readonly AccessTools.FieldRef<AIPilotLandingState, bool> requested = AccessTools.FieldRefAccess<AIPilotLandingState, bool>("requestedLanding");
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Aircraft, float[]> last = new System.Runtime.CompilerServices.ConditionalWeakTable<Aircraft, float[]>();

        private static bool Prefix(AIPilotLandingState __instance)
        {
            try
            {
                Aircraft ac = H.aircraft(__instance);
                if (ac == null || ac.disabled || !Plugin.Active(ac) || ac.radarAlt < 150f || ac.definition.value >= 150f || requested(__instance)) return true;
                object fc = fuelField?.GetValue(__instance);
                if (fc != null && hasFuel != null && !(bool)hasFuel.Invoke(fc, null)) return true;
                Pilot p = pilotRef(__instance);
                if (p == null || p.AICombatState == null) return true;
                float[] t = last.GetValue(ac, k => new float[] { -100f });
                float now = Time.timeSinceLevelLoad;
                if (now - t[0] < 45f && now >= t[0]) return true;
                if (!Brain.AirTargetNear(ac, out Unit u, out float d, out WeaponStation aam) || d > aam.WeaponInfo.targetRequirements.maxRange * 1.2f) return true;
                Brain br = Brain.Of(ac);
                if (br != null && (br.airHuntFails >= 2 || br.HuntSpent() || br.FuelJoker)) return true;
                t[0] = now;
                Plugin.Decision(ac, $"LANDING ABORTED: {u.unitName} {d / 1000f:F1} km away and {aam.Ammo} {aam.WeaponInfo.weaponName} left -> back into the fight");
                p.SwitchState(p.AICombatState);
                return false;
            }
            catch (Exception e) { Plugin.Warn("rejoin air fight", e); return true; }
        }
    }
}
