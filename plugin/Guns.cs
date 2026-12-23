using System.Collections.Generic;
using System;
using HarmonyLib;
using UnityEngine;

namespace AIPilotTuning
{
    /// Gun employment: which targets are worth a gun pass, and how a turret gunship orbits.
    internal static class Guns
    {
        private static readonly AccessTools.FieldRef<Weapon, WeaponMount> MountOf = AccessTools.FieldRefAccess<Weapon, WeaponMount>("mount");

        /// Guns worth dedicated gun runs: gun pods of any type (mount name or key says "pod", modded pods included)
        /// and the A-19 Brawler's internal cannon. Other internal guns (fighter cannons, light turrets) stay
        /// self-defence and targets of opportunity only.
        internal static bool Dedicated(Aircraft ac, WeaponStation ws)
        {
            WeaponInfo wi = ws?.WeaponInfo;
            if (wi == null || !wi.gun) return false;
            foreach (Weapon w in ws.Weapons)
            {
                WeaponMount m = w != null ? MountOf(w) : null;
                if (m == null) continue;
                if (Has(m.mountName, "pod") || Has(m.jsonKey, "pod") || Has(m.name, "pod")) return true;
            }
            return ac?.definition != null && ac.definition.jsonKey == "CAS1";
        }

        private static bool Has(string s, string part) => !string.IsNullOrEmpty(s) && s.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0;

        /// Rounds left in dedicated guns (see Dedicated), with the best of them for the log.
        internal static int DedicatedRoundsLeft(Aircraft ac, out WeaponInfo best)
        {
            int n = 0;
            best = null;
            foreach (WeaponStation ws in ac.weaponStations)
            {
                if (ws == null || ws.Ammo <= 0 || !Dedicated(ac, ws)) continue;
                n += ws.Ammo;
                if (best == null || ws.WeaponInfo.effectiveness.antiSurface > best.effectiveness.antiSurface) best = ws.WeaponInfo;
            }
            return n;
        }

        /// Dedicated air defence that can hit us with guns or radar missiles from further out than our gun reaches
        /// (SPAAGs, AAA, ships, radar SAMs). IFVs, tanks and the like are normal gun targets (their guns are not
        /// built for aircraft); heat-seeking launchers can't engage inside their minimum range.
        internal static bool OutgunsUs(Unit u, float ourRange)
        {
            if (u?.weaponStations == null || u.definition == null) return false;
            bool dedicated = u.definition.roleIdentity.antiAir >= 0.5f;
            foreach (WeaponStation ws in u.weaponStations)
            {
                WeaponInfo wi = ws?.WeaponInfo;
                if (wi == null || Memory.IsIR(wi)) continue;
                if (wi.effectiveness.antiAir < (dedicated ? 0.25f : 0.5f)) continue;
                if (wi.targetRequirements.maxRange >= ourRange * 0.8f) return true;
            }
            return false;
        }

        /// Another station with a missile left that is meant for this kind of target (air or surface).
        private static bool MissileFor(Aircraft ac, WeaponStation gunStation, Unit u)
        {
            bool air = u is Aircraft;
            foreach (WeaponStation ws in ac.weaponStations)
            {
                WeaponInfo wi = ws?.WeaponInfo;
                if (ws == gunStation || wi == null || !wi.missile || wi.gun || ws.Ammo <= 0) continue;
                if ((air ? wi.effectiveness.antiAir : wi.effectiveness.antiSurface) >= 0.25f) return true;
            }
            return false;
        }

        /// Weight on the stock target score for a gun station (1 = unchanged).
        internal static float Weight(Aircraft ac, WeaponStation st, Unit u)
        {
            WeaponInfo wi = st?.WeaponInfo;
            if (wi == null || !wi.gun || u == null) return 1f;
            float range = wi.targetRequirements.maxRange;
            bool helo = HeloBrain.Of(ac) != null;
            // (0.8.20 Escalation): Chicanes with AGM-48 / ATP-1 / IRM-S1 still aboard went into gunship
            // orbits on helicopters and IFVs with the 30 mm turret and died circling. Missiles first, the gun once they are gone.
            if (helo && MissileFor(ac, st, u)) return 0.05f;
            if (u is Aircraft)
                // a helicopter gun chasing a jet never gets a shot
                return helo && u.speed > 90f ? 0.05f : 1f;
            // long-range guided guns (76 mm) out-range most air defence: leave them to the stock choice
            if (range >= 10000f) return 1f;
            if (OutgunsUs(u, range)) return 0.05f;
            // something else our side knows about covers the target with guns or radar missiles
            if (ac.NetworkHQ != null && ac.NetworkHQ.TryGetKnownPosition(u, out GlobalPosition gp))
            {
                Vector3 tp = gp.ToLocalPosition();
                foreach (Threat t in Memory.Known(ac.NetworkHQ))
                {
                    if (t.fighter || t.unit == u || !OutgunsUs(t.unit, range)) continue;
                    if (Geo.FlatDist(t.pos, tp) < t.range * 0.9f) return 0.2f;
                }
            }
            return 1f;
        }
    }

    // Stock gunship orbit: 0.66 x gun range, shrinking 5 m/s for as long as the attack lasts, so it ends up circling
    // right over the target. Tuned: shrink only while the target is hidden (to find line of sight), never below
    // 0.35 x range, and never inside the target's own anti-air reach if the gun out-ranges it.
    [HarmonyPatch(typeof(AIHeloCombatState), "GunshipMode")]
    internal static class AIHeloCombatState_GunshipMode
    {
        private static readonly AccessTools.FieldRef<AIHeloCombatState, float> gunshipTime = AccessTools.FieldRefAccess<AIHeloCombatState, float>("gunshipTime");
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<AIHeloCombatState, float[]> logged = new System.Runtime.CompilerServices.ConditionalWeakTable<AIHeloCombatState, float[]>();

        private static void Prefix(AIHeloCombatState __instance)
        {
            try
            {
                Aircraft ac = H.aircraft(__instance);
                WeaponInfo wi = H.currentWeaponInfo(__instance);
                Unit t = H.currentTarget(__instance);
                if (ac == null || wi == null || !Plugin.Active(ac)) return;
                float R = wi.targetRequirements.maxRange;
                float floor = 0.35f * R;
                float own = t != null ? Memory.SurfaceRange(t) : 0f;
                if (t != null && !(t is Aircraft) && own > 0f && own + 300f < 0.9f * R) floor = Mathf.Max(floor, own + 300f);
                floor = Mathf.Min(floor, 0.66f * R);
                float maxTime = (0.66f * R - floor) / 5f;
                float gt = gunshipTime(__instance);
                // the stock step adds one frame; cancel it while we can see the target
                if (H.lineOfSight(__instance)) gt -= Time.fixedDeltaTime;
                gunshipTime(__instance) = Mathf.Clamp(gt, 0f, maxTime);
                float[] l = logged.GetValue(__instance, k => new float[] { -100f });
                if (Time.timeSinceLevelLoad - l[0] > 30f)
                {
                    l[0] = Time.timeSinceLevelLoad;
                    Plugin.Decision(ac, $"GUNSHIP orbit on {(t != null ? t.unitName : "?")} with {wi.weaponName}: {0.66f * R / 1000f:F1} km, tightening only while it is hidden, never inside {floor / 1000f:F1} km");
                }
            }
            catch (Exception e) { Plugin.Warn("gunship orbit", e); }
        }
    }

    /// Stock fixed-gun mode leaves at its 1 s check when the target itself is more than min(50, dist x 0.1) deg off the
    /// nose. Against a crossing aircraft the nose is (correctly) pointed at the lead point, so the target falls outside
    /// that cone and the attack cycles guns / no target / fly at the target (pointing at the target, not the lead) every
    /// second. Keep the gun mode while the lead point is still inside 50 deg; every other exit condition stays stock.
    [HarmonyPatch(typeof(AIPilotCombatModes), "UseFixedGuns")]
    internal static class AIPilotCombatModes_UseFixedGuns_Lead
    {
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Aircraft, float[]> logT = new System.Runtime.CompilerServices.ConditionalWeakTable<Aircraft, float[]>();

        private static bool Prefix(AIPilotCombatModes __instance, bool checkMode)
        {
            if (!checkMode) return true;
            try
            {
                Aircraft ac = F.aircraft(__instance);
                if (ac == null || !Plugin.Active(ac)) return true;
                Unit t = F.currentTarget(__instance);
                WeaponInfo wi = F.currentWeaponInfo(__instance);
                WeaponStation st = ac.weaponManager.currentWeaponStation;
                if (!(t is Aircraft) || t.disabled || t.radarAlt < 5f || wi == null || !wi.gun || !wi.boresight || st == null || st.Ammo <= 0) return true;
                if (!F.targetAccurate(__instance)) return true;
                float dist = F.targetDist(__instance);
                if (dist > wi.targetRequirements.maxRange) return true;
                if (F.targetAngle(__instance) <= Mathf.Min(50f, dist * 0.1f)) return true; // stock keeps the mode anyway
                float lt = TargetCalc.TargetLeadTime(t, ac.gameObject, ac.rb, wi.muzzleVelocity, wi.dragCoef, 2);
                Vector3 tv = t.rb != null ? t.rb.linearVelocity : Vector3.zero;
                Vector3 lead = t.transform.position + tv * lt + 0.5f * lt * lt * Vector3.up * 9.81f;
                Vector3 fwd = Vector3.zero;
                foreach (Weapon w in st.Weapons) if (w != null) fwd += w.transform.forward;
                if (fwd == Vector3.zero) fwd = ac.transform.forward;
                float leadAng = Vector3.Angle(fwd, lead - ac.transform.position);
                if (leadAng > 50f) return true;
                F.aimEffort(__instance) = 1f;
                float[] lg = logT.GetValue(ac, k => new float[] { -100f });
                float now = Time.timeSinceLevelLoad;
                if (now - lg[0] > 15f || now < lg[0])
                {
                    lg[0] = now;
                    Plugin.Decision(ac, $"GUNS on {t.unitName}: {dist:F0} m, target {F.targetAngle(__instance):F0} deg off the nose but the lead point only {leadAng:F0} deg -> keep leading, stay in the gun attack");
                }
                return false;
            }
            catch (Exception e) { Plugin.Warn("gun lead", e); return true; }
        }
    }

    /// Stock AI flies with all guns linked, so a gun attack fires every fixed gun at once on the selected gun's lead
    /// solution (A-19: 57 mm pods and 20 mm pods have different ballistics). Fire only the guns that share the
    /// selected gun's ballistics (same weapon type, or same muzzle velocity and drag).
    [HarmonyPatch(typeof(WeaponManager), nameof(WeaponManager.FireGuns))]
    internal static class WeaponManager_FireGuns_Selected
    {
        private static readonly AccessTools.FieldRef<WeaponManager, Aircraft> owner = AccessTools.FieldRefAccess<WeaponManager, Aircraft>("aircraft");

        private static bool Prefix(WeaponManager __instance)
        {
            try
            {
                Aircraft ac = owner(__instance);
                if (ac == null || ac.Player != null || !Plugin.Active(ac)) return true;
                WeaponStation cur = __instance.currentWeaponStation;
                WeaponInfo ci = cur?.WeaponInfo;
                if (ci == null || !ci.gun) return true;
                List<Unit> tl = __instance.GetTargetList();
                Unit target = tl.Count == 0 ? null : tl[0];
                foreach (WeaponStation ws in ac.weaponStations)
                {
                    WeaponInfo wi = ws?.WeaponInfo;
                    if (wi == null || !wi.gun || ws.TurretCount() != 0 || !ws.Ready()) continue;
                    bool same = wi == ci || (Mathf.Abs(wi.muzzleVelocity - ci.muzzleVelocity) < 0.03f * ci.muzzleVelocity && Mathf.Abs(wi.dragCoef - ci.dragCoef) < 0.1f * Mathf.Max(ci.dragCoef, 1e-4f));
                    if (same) ws.Fire(ac, target);
                }
                return false;
            }
            catch (Exception e) { Plugin.Warn("selected guns", e); return true; }
        }
    }
}
