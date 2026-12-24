using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace AIPilotTuning
{
    /// Private fields and methods of the stock aircraft AI.
    internal static class F
    {
        private static AccessTools.FieldRef<AIPilotCombatModes, T> R<T>(string n) => AccessTools.FieldRefAccess<AIPilotCombatModes, T>(n);
        private static AccessTools.FieldRef<PilotBaseState, T> B<T>(string n) => AccessTools.FieldRefAccess<PilotBaseState, T>(n);

        internal static readonly AccessTools.FieldRef<AIPilotCombatModes, Unit> currentTarget = R<Unit>("currentTarget");
        internal static readonly AccessTools.FieldRef<AIPilotCombatModes, TrackingInfo> currentTargetTracking = R<TrackingInfo>("currentTargetTracking");
        internal static readonly AccessTools.FieldRef<AIPilotCombatModes, WeaponInfo> currentWeaponInfo = R<WeaponInfo>("currentWeaponInfo");
        internal static readonly AccessTools.FieldRef<AIPilotCombatModes, float> lastFiredTime = R<float>("lastFiredTime");
        internal static readonly AccessTools.FieldRef<AIPilotCombatModes, float> targetDist = R<float>("targetDist");
        internal static readonly AccessTools.FieldRef<AIPilotCombatModes, float> targetAngle = R<float>("targetAngle");
        internal static readonly AccessTools.FieldRef<AIPilotCombatModes, float> targetHeight = R<float>("targetHeight");
        internal static readonly AccessTools.FieldRef<AIPilotCombatModes, float> missileReactTime = R<float>("missileReactTime");
        internal static readonly AccessTools.FieldRef<AIPilotCombatModes, float> missileImpactTime = R<float>("missileImpactTime");
        internal static readonly AccessTools.FieldRef<AIPilotCombatModes, float> aimEffort = R<float>("aimEffort");
        internal static readonly AccessTools.FieldRef<AIPilotCombatModes, float> breakOffTimer = R<float>("breakOffTimer");
        internal static readonly AccessTools.FieldRef<AIPilotCombatModes, bool> allowTargetAssessment = R<bool>("allowTargetAssessment");
        internal static readonly AccessTools.FieldRef<AIPilotCombatModes, bool> followTerrain = R<bool>("followTerrain");
        internal static readonly AccessTools.FieldRef<AIPilotCombatModes, bool> aimVelocity = R<bool>("aimVelocity");
        internal static readonly AccessTools.FieldRef<AIPilotCombatModes, bool> targetObscured = R<bool>("targetObscured");
        internal static readonly AccessTools.FieldRef<AIPilotCombatModes, bool> targetAccurate = R<bool>("targetAccurate");
        internal static readonly AccessTools.FieldRef<AIPilotCombatModes, Vector3> randomErrorVector = R<Vector3>("randomErrorVector");
        internal static readonly AccessTools.FieldRef<AIPilotCombatModes, List<Missile>> missileAlerts = R<List<Missile>>("missileAlerts");
        internal static readonly AccessTools.FieldRef<AIPilotCombatModes, List<Missile>> activeLaserGuided = R<List<Missile>>("activeLaserGuidedMissiles");
        internal static readonly AccessTools.FieldRef<AIPilotCombatModes, AircraftParameters> aircraftParameters = R<AircraftParameters>("aircraftParameters");

        internal static readonly AccessTools.FieldRef<PilotBaseState, GlobalPosition> destination = B<GlobalPosition>("destination");
        internal static readonly AccessTools.FieldRef<PilotBaseState, Aircraft> aircraft = B<Aircraft>("aircraft");
        internal static readonly AccessTools.FieldRef<PilotBaseState, Pilot> pilot = B<Pilot>("pilot");
        internal static readonly AccessTools.FieldRef<PilotBaseState, Airbase> nearestAirbase = B<Airbase>("nearestAirbase");
        internal static readonly AccessTools.FieldRef<PilotBaseState, ControlInputs> controlInputs = B<ControlInputs>("controlInputs");

        private static readonly FieldInfo attackModeField = AccessTools.Field(typeof(AIPilotCombatModes), "attackMode");
        private static readonly FieldInfo evadeModeField = AccessTools.Field(typeof(AIPilotCombatModes), "evadeMode");
        private static readonly MethodInfo setCombatMode = AccessTools.Method(typeof(AIPilotCombatModes), "SetCombatMode");
        private static readonly Type attackModeType = AccessTools.Inner(typeof(AIPilotCombatModes), "AttackMode");
        private static readonly MethodInfo assessHQTargets = AccessTools.Method(typeof(AIPilotCombatModes), "AssessHQTargets");
        private static readonly MethodInfo onMissileAlert = AccessTools.Method(typeof(AIPilotCombatModes), "AICombat_OnMissileAlert");

        // stock AttackMode order
        internal const int FlyingToTarget = 0, BreakOffAttack = 1, RetreatStandoff = 2, NoTarget = 3, Bombing = 4, GlideBombing = 5,
            Jammer = 6, EnergyWeapon = 7, LongRangeLaser = 8, UsingMissiles = 9, UsingLaserGuided = 10, UsingFixedGuns = 11;
        // stock EvadeMode order
        internal const int EvadeNone = 0, EvadeIR = 1, EvadeRadar = 2;

        private static readonly string[] modeNames = { "Flying to target", "Breaking off", "Retreat to standoff", "No target", "Bombing",
            "Glide bombing", "Jammer", "Energy weapon", "Long range laser", "Using missiles", "Using laser guided", "Using guns" };

        internal static int Mode(AIPilotCombatModes s) => Convert.ToInt32(attackModeField.GetValue(s));
        internal static int Evade(AIPilotCombatModes s) => Convert.ToInt32(evadeModeField.GetValue(s));
        internal static string ModeName(int m) => m >= 0 && m < modeNames.Length ? modeNames[m] : m.ToString();

        internal static void SetMode(AIPilotCombatModes s, int mode)
        {
            setCombatMode.Invoke(s, new[] { Enum.ToObject(attackModeType, mode) });
        }

        internal static void Assess(AIPilotCombatModes s)
        {
            try { assessHQTargets.Invoke(s, null); } catch (Exception e) { Plugin.Warn("AssessHQTargets", e); }
        }

        internal static Action<MissileWarning.OnMissileWarning> AlertHandler(AIPilotCombatModes s)
        {
            return (Action<MissileWarning.OnMissileWarning>)Delegate.CreateDelegate(typeof(Action<MissileWarning.OnMissileWarning>), s, onMissileAlert);
        }

        /// Hand the stock attack logic a target and a weapon station, the way AssessHQTargets does.
        internal static void SetStockTarget(AIPilotCombatModes s, Unit target, WeaponStation st)
        {
            Aircraft ac = aircraft(s);
            if (ac == null || target == null || st == null) return;
            ac.weaponManager.currentWeaponStation = st;
            currentWeaponInfo(s) = st.WeaponInfo;
            if (currentTarget(s) != target)
            {
                currentTarget(s) = target;
                ac.weaponManager.ClearTargetList();
                ac.weaponManager.AddTargetList(target);
            }
            currentTargetTracking(s) = ac.NetworkHQ.GetTrackingData(target.persistentID);
            Pilot p = pilot(s);
            if (p != null) p.flightInfo.EnemyContact = true;
        }

        internal static void ToLanding(AIPilotCombatModes s)
        {
            Pilot p = pilot(s);
            if (p == null) return;
            if (p.AILandingState == null) p.AILandingState = new AIPilotLandingState();
            p.SwitchState(p.AILandingState);
        }
    }

    internal static class Geo
    {
        internal static Vector3 Flat(Vector3 v) { v.y = 0f; return v; }

        internal static float FlatDist(Vector3 a, Vector3 b) { Vector3 d = a - b; d.y = 0f; return d.magnitude; }

        internal static float Bearing(Vector3 from, Vector3 to)
        {
            Vector3 d = to - from;
            return Mathf.Repeat(Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg, 360f);
        }

        internal static bool Los(Vector3 a, Vector3 b) => !Physics.Linecast(a, b, PhysicsLayers.StaticsMask);

        /// A terrain collider: Unity terrain, a collider named "terrain...", or a map tile named like "x2y2" (Inverno
        /// tiles; 0.9.4 test: the structure check took the tile for a structure over every landing point).
        internal static bool IsTerrain(Collider c)
        {
            if (c == null) return false;
            if (c.GetType().Name == "TerrainCollider" || c.name.IndexOf("terrain", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return System.Text.RegularExpressions.Regex.IsMatch(c.name, @"(^|_)x-?\d+y-?\d+");
        }

        /// Ground height under a point (local coordinates), from the terrain colliders.
        internal static float Ground(Vector3 p)
        {
            if (Physics.Raycast(new Vector3(p.x, p.y + 6000f, p.z), Vector3.down, out RaycastHit hit, 12000f, PhysicsLayers.StaticsMask))
                return hit.point.y;
            return p.y - 500f;
        }

        /// Ground (terrain, not sea floor) at this point: terrain height above sea level over 1 m.
        internal static bool Land(Vector3 p)
        {
            Vector3 q = p; q.y = Ground(p);
            return q.ToGlobalPosition().y > 1f;
        }

        /// an armed-recon search point around a goal on land must not hang out
        /// over the sea. Pull it back toward the goal until it is over land; a goal at sea (ships) keeps its points.
        internal static Vector3 LandLeg(Vector3 goal, Vector3 p)
        {
            if (!Land(goal) || Land(p)) return p;
            foreach (float f in new[] { 0.8f, 0.6f, 0.4f, 0.2f })
            {
                Vector3 q = goal + (p - goal) * f;
                if (Land(q)) return q;
            }
            return goal;
        }

        /// Recon centre over the sea (an objective marker offshore): move it to the nearest land within 20 km (rings of
        /// 16 bearings); none found -> keep it (a sea area with ships to hunt).
        internal static Vector3 LandCentre(Vector3 c, out bool moved)
        {
            moved = false;
            if (Land(c)) return c;
            for (float r = 2000f; r <= 20000f; r += 2000f)
                for (int i = 0; i < 16; i++)
                {
                    float a = i * Mathf.PI / 8f;
                    Vector3 q = c + new Vector3(Mathf.Sin(a), 0f, Mathf.Cos(a)) * r;
                    if (Land(q)) { moved = true; return q; }
                }
            return c;
        }

        internal static Vector3 Beam(Vector3 to, Vector3 preferred)
        {
            Vector3 side = Vector3.Cross(Vector3.up, Flat(to).normalized);
            if (Vector3.Dot(side, preferred) < 0f) side = -side;
            return side;
        }
    }
}
