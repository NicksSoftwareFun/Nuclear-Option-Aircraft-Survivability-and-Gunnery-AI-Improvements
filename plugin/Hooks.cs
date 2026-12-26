using System;
using HarmonyLib;
using UnityEngine;

namespace AIPilotTuning
{
    // 1 s mode check: the tuned layer runs first; while one of its modes is active the stock check is skipped.
    [HarmonyPatch(typeof(AIPilotCombatModes), "ChooseCombatMode")]
    internal static class AIPilotCombatModes_ChooseCombatMode
    {
        private static bool Prefix(AIPilotCombatModes __instance)
        {
            Aircraft ac = F.aircraft(__instance);
            if (ac == null || ac.disabled || !Plugin.Active(ac)) return true;
            Memory.Analyzer = ac;
            try { return !Brain.Get(__instance).Tick1s(); }
            catch (Exception e) { Plugin.Warn("tuned mode check", e); Brain.Get(__instance).mode = TMode.None; return true; }
        }

        private static void Postfix(AIPilotCombatModes __instance)
        {
            Aircraft ac = F.aircraft(__instance);
            if (ac == null) return;
            try
            {
                Brain b = Brain.Get(__instance);
                if (b == null) return;
                int m = F.Mode(__instance);
                if (m != b.lastStockMode)
                {
                    b.lastStockMode = m;
                    Unit t = F.currentTarget(__instance);
                    WeaponInfo wi = F.currentWeaponInfo(__instance);
                    Plugin.Decision(ac, $"Mode: {F.ModeName(m)}{(t != null ? $" (target {t.unitName}{(wi != null ? ", " + wi.weaponName : "")})" : "")}");
                }
                if (Plugin.Active(ac) && !ac.disabled && b.mode == TMode.None && b.node != null) b.AfterStock();
            }
            catch (Exception e) { Plugin.Warn("after mode check", e); }
            finally { Memory.Analyzer = null; }
        }
    }

    [HarmonyPatch(typeof(AIPilotCombatModes), "RunAttackMode")]
    internal static class AIPilotCombatModes_RunAttackMode
    {
        private static bool Prefix(AIPilotCombatModes __instance)
        {
            Aircraft ac = F.aircraft(__instance);
            if (ac == null || !Plugin.Active(ac)) return true;
            Brain b = Brain.Get(__instance);
            if (b == null || b.mode == TMode.None) return true;
            try { b.RunMode(); return false; }
            catch (Exception e) { Plugin.Warn("tuned mode run", e); b.mode = TMode.None; return true; }
        }

        private static void Postfix(AIPilotCombatModes __instance)
        {
            Aircraft ac = F.aircraft(__instance);
            if (ac == null || !Plugin.Active(ac)) return;
            try { Brain b = Brain.Get(__instance); b?.OppSteer(); b?.EnergyGuard(); }
            catch (Exception e) { Plugin.Warn("energy guard", e); }
        }
    }

    [HarmonyPatch(typeof(AIPilotCombatModes), nameof(AIPilotCombatModes.FixedUpdateState))]
    internal static class AIPilotCombatModes_FixedUpdateState
    {
        private static void Prefix(AIPilotCombatModes __instance)
        {
            Aircraft ac = F.aircraft(__instance);
            if (ac != null && Plugin.Active(ac)) Memory.Analyzer = ac;
        }

        private static void Postfix(AIPilotCombatModes __instance)
        {
            Aircraft ac = F.aircraft(__instance);
            try
            {
                if (ac == null || ac.disabled || !Plugin.Active(ac)) return;
                Brain b = Brain.Get(__instance);
                if (b?.node == null) return;
                b.Fixed();
                if (b.node.ecmDenial) Ecm.Fixed(__instance, b);
                Jamming.Fixed(__instance, b);
            }
            catch (Exception e) { Plugin.Warn("tuned fixed update", e); }
            finally { Memory.Analyzer = null; }
        }
    }

    [HarmonyPatch(typeof(AIPilotCombatModes), "AssessHQTargets")]
    internal static class AIPilotCombatModes_AssessHQTargets
    {
        private static bool Prefix(AIPilotCombatModes __instance)
        {
            Aircraft ac = F.aircraft(__instance);
            if (ac == null || !Plugin.Active(ac)) return true;
            Brain b = Brain.Get(__instance);
            if (b != null && b.mode != TMode.None && b.mode != TMode.Seek && b.mode != TMode.Recon) return false;
            Memory.Analyzer = ac;
            return true;
        }

        private static void Postfix() => Memory.Analyzer = null;
    }

    // Fire spacing: stock waits 2.5 s between missiles. Saturation salvos go 0.4 s apart and standoff salvos ripple
    // at the weapon's fire interval.
    [HarmonyPatch(typeof(AIPilotCombatModes), "UseMissiles")]
    internal static class AIPilotCombatModes_UseMissiles
    {
        private static void Prefix(AIPilotCombatModes __instance, bool checkMode)
        {
            if (checkMode) return;
            Aircraft ac = F.aircraft(__instance);
            if (ac == null || !Plugin.Active(ac)) return;
            WeaponStation st = ac.weaponManager.currentWeaponStation;
            Unit t = F.currentTarget(__instance);
            if (st?.WeaponInfo == null || t == null) return;
            float now = Time.timeSinceLevelLoad;
            float since = now - F.lastFiredTime(__instance);
            if (since >= 2.5f || since < 0f) return;
            float gap = 2.5f;
            if (Memory.PointDefenceExtra(ac.NetworkHQ, t, st.WeaponInfo.GetMaxSpeed()) > 0) gap = 0.4f;
            else if (st.WeaponInfo.overHorizon && st.WeaponInfo.targetRequirements.maxRange >= 45000f) gap = Mathf.Max(st.WeaponInfo.fireInterval, 0.5f);
            if (since >= gap) F.lastFiredTime(__instance) = now - 2.6f;
        }
    }

    [HarmonyPatch(typeof(AIPilotCombatModes), "AICombat_OnRegisterMissile")]
    internal static class AIPilotCombatModes_OnRegisterMissile
    {
        private static void Postfix(AIPilotCombatModes __instance, Missile e)
        {
            Aircraft ac = F.aircraft(__instance);
            if (ac == null || e == null) return;
            Brain b = Brain.Get(__instance);
            if (Plugin.Active(ac)) b?.OnLaunch(e);
            else Plugin.Decision(ac, $"Launched {e.GetWeaponInfo().weaponName}");
        }
    }

    [HarmonyPatch(typeof(AIPilotCombatModes), nameof(AIPilotCombatModes.LeaveState))]
    internal static class AIPilotCombatModes_LeaveState
    {
        private static void Postfix(AIPilotCombatModes __instance)
        {
            Aircraft ac = F.aircraft(__instance);
            if (ac == null) return;
            Brain b = Brain.Get(__instance);
            if (b != null) { b.mode = TMode.None; b.inCombat = false; b.BankCap = 180f; }
            Plugin.Decision(ac, "Leaving combat (landing, transport or parked)");
        }
    }
}

namespace AIPilotTuning
{
    using System.Collections.Generic;
    using System.Linq;
    using HarmonyLib;

    [HarmonyPatch(typeof(Unit), nameof(Unit.ReportKilled), new[] { typeof(KillCause) })]
    internal static class Unit_ReportKilled
    {
        private static readonly AccessTools.FieldRef<Unit, Dictionary<PersistentID, float>> credit =
            AccessTools.FieldRefAccess<Unit, Dictionary<PersistentID, float>>("damageCredit");

        private static void Prefix(Unit __instance, KillCause cause)
        {
            try
            {
                if (!(__instance is Aircraft ac) || ac.Player != null) return;
                if (!Plugin.IsHost) return;
                OppAam.LogHome(ac, "shot down");
                var c = credit(__instance);
                string who = "unknown";
                if (c != null && c.Count > 0)
                {
                    float sum = c.Values.Sum();
                    who = string.Join(", ", c.OrderByDescending(kv => kv.Value).Take(3).Select(kv =>
                        (UnitRegistry.TryGetPersistentUnit(kv.Key, out PersistentUnit pu) && pu != null ? pu.unitName : "?") + $" {100f * kv.Value / Mathf.Max(sum, 0.001f):F0}%"));
                }
                float vy = ac.rb != null ? ac.rb.linearVelocity.y : 0f;
                float pitch = Mathf.Asin(Mathf.Clamp(ac.transform.forward.y, -1f, 1f)) * Mathf.Rad2Deg;
                string ground = who == "unknown" && ac.radarAlt < 10f ? " (no damage credit, near the ground: flew into terrain)" : "";
                // a friendly lost here: the rest of the side keeps away for a few minutes (terrain crashes excepted)
                if (ground.Length == 0)
                {
                    Unit top = null;
                    if (c != null && c.Count > 0 && UnitRegistry.TryGetPersistentUnit(c.OrderByDescending(kv => kv.Value).First().Key, out PersistentUnit tpu) && tpu != null)
                        top = tpu.unit;
                    // an identified killer on the map is where the danger is, not where the aircraft fell
                    Heat.AddFrom(ac.NetworkHQ, top, ac.transform.position, 1.5f, 3000f);
                }
                Plugin.Decision(ac, $"SHOT DOWN ({cause}): damage from {who}{ground}, {ac.radarAlt:F0} m above ground, {ac.speed * 3.6f:F0} km/h, climb {vy:F0} m/s, pitch {pitch:F0} deg");
            }
            catch (System.Exception e) { Plugin.Write("kill log failed: " + e.Message); }
        }
    }

    /// Bank limit for the plugin's low egress/reposition turns (Brain.BankGuard).
    [HarmonyPatch(typeof(AutopilotPlane), nameof(AutopilotPlane.AutoAim), new[] { typeof(GlobalPosition), typeof(bool), typeof(bool), typeof(bool), typeof(float), typeof(float), typeof(bool), typeof(float), typeof(Vector3) })]
    internal static class AutopilotPlane_AutoAim
    {
        private static void Prefix(AutopilotPlane __instance, ref GlobalPosition toDestination, bool runwayAlign, ref float bankAllowed)
        {
            Aircraft ac = __instance.aircraft;
            Brain b = Brain.Of(ac);
            // 0.8.37: turn commit (tuned, air target), then the map edge guard (every AI aircraft, stock included)
            if (ac != null && ac.Player == null && !ac.disabled && !runwayAlign && ac.radarAlt > 50f) // not on approach, landing or take-off
            {
                try
                {
                    if (b != null) Edge.TurnCommit(ac, b, ref toDestination);
                    bool missile = b != null ? F.Evade(b.s) != F.EvadeNone : false;
                    if (b != null && Plugin.Active(ac) && Nuke.Egress(ac, ref toDestination)) { }
                    else if (b != null && Plugin.Active(ac) && Nuke.Sortie(ac)) Bomb.RunIn(ac, F.currentTarget(b.s), ref toDestination);
                    else if (b != null && Plugin.Active(ac)) Bases.Depart(ac, ref toDestination, missile);
                    Edge.Guard(ac, ref toDestination, missile, b != null ? F.currentTarget(b.s) : null);
                }
                catch (System.Exception e) { Plugin.Warn("map edge / turn commit", e); }
            }
            if (b == null) return;
            float cap = b.CurrentBankCap();
            b.aimCallAt = Time.timeSinceLevelLoad; b.aimBankIn = bankAllowed;
            if (cap < bankAllowed) bankAllowed = cap;
            b.aimBankOut = bankAllowed;
        }
    }
}
