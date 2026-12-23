using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace AIPilotTuning
{
    /// Kill tally per aircraft for the F8 window and the log.
    /// Credit is the game's own: the top entry of Unit.damageCredit when a unit is reported killed.
    /// The weapon is remembered while the game applies the damage: a bullet trace (gun), or a blast
    /// from a missile or bomb (DamageEffects.BlastFrag carries the munition's id).
    internal static class Kills
    {
        internal class Kill { public float time; public string target, weapon; }
        internal class List { public readonly List<Kill> kills = new List<Kill>(); }

        private static readonly ConditionalWeakTable<Unit, List> byShooter = new ConditionalWeakTable<Unit, List>();
        private static readonly ConditionalWeakTable<Unit, Dictionary<PersistentID, string>> weaponOn = new ConditionalWeakTable<Unit, Dictionary<PersistentID, string>>();
        private static readonly ConditionalWeakTable<Unit, object> reported = new ConditionalWeakTable<Unit, object>();

        /// Weapon whose damage the game is applying right now (main thread only).
        internal static string current;

        internal class Launch { public string name; public float t; }
        internal static readonly ConditionalWeakTable<Unit, Launch> lastLaunch = new ConditionalWeakTable<Unit, Launch>();

        internal static IReadOnlyList<Kill> Of(Unit shooter) =>
            shooter != null && byShooter.TryGetValue(shooter, out List l) ? l.kills : null;

        internal static string Clock(float t) => $"{(int)(t / 60f)}:{(int)(t % 60f):00}";

        internal static void Damage(Unit victim, PersistentID dealer)
        {
            if (current == null || victim == null || !dealer.IsValid) return;
            weaponOn.GetOrCreateValue(victim)[dealer] = current;
        }

        internal static void Killed(Unit victim, Dictionary<PersistentID, float> credit)
        {
            if (victim == null || victim is Missile || credit == null || credit.Count == 0) return;
            if (reported.TryGetValue(victim, out _)) return;
            reported.Add(victim, null);
            PersistentID top = credit.OrderByDescending(kv => kv.Value).First().Key;
            if (!UnitRegistry.TryGetPersistentUnit(top, out PersistentUnit pu) || pu == null) return;
            Unit shooter = pu.unit;
            if (!(shooter is Aircraft)) return;
            string weapon = "unknown weapon";
            if (weaponOn.TryGetValue(victim, out Dictionary<PersistentID, string> w) && w.TryGetValue(top, out string s)) weapon = s;
            else if (lastLaunch.TryGetValue(shooter, out Launch ll) && Time.timeSinceLevelLoad - ll.t < 90f) weapon = ll.name + " (its last launch)";
            float t = Time.timeSinceLevelLoad;
            string target = victim.unitName + (victim is Aircraft ? " (air)" : victim is Ship ? " (ship)" : victim is Building ? " (building)" : "");
            byShooter.GetOrCreateValue(shooter).kills.Add(new Kill { time = t, target = target, weapon = weapon });
            int n = byShooter.GetOrCreateValue(shooter).kills.Count;
            string side = shooter.NetworkHQ?.faction != null ? shooter.NetworkHQ.faction.factionName + " " : "";
            Plugin.Write($"KILL [{side}{shooter.unitName} #{shooter.persistentID} (Tacview {shooter.persistentID.Id:X})] -> {target} with {weapon} at {Clock(t)} (kill {n})");
        }

    }

    [HarmonyPatch]
    internal static class Bullet_TrajectoryTrace
    {
        private static System.Reflection.MethodBase TargetMethod() =>
            AccessTools.Method(AccessTools.Inner(typeof(BulletSim), "Bullet"), "TrajectoryTrace");

        private static void Prefix(WeaponInfo info) =>
            Kills.current = info != null ? "gun (" + (string.IsNullOrEmpty(info.shortName) ? info.weaponName : info.shortName) + ")" : "gun";

        private static void Postfix() => Kills.current = null;
    }

    [HarmonyPatch(typeof(DamageEffects), nameof(DamageEffects.BlastFrag))]
    internal static class DamageEffects_BlastFrag
    {
        private static void Prefix(PersistentID missileID, out string __state)
        {
            __state = Kills.current;
            if (missileID.IsValid && UnitRegistry.TryGetPersistentUnit(missileID, out PersistentUnit pu) && pu != null && !string.IsNullOrEmpty(pu.unitName))
                Kills.current = pu.unitName;
        }

        private static void Postfix(string __state) => Kills.current = __state;
    }

    [HarmonyPatch(typeof(Unit), nameof(Unit.RecordDamage))]
    internal static class Unit_RecordDamage
    {
        private static void Prefix(Unit __instance, PersistentID lastDamagedBy)
        {
            if (Kills.current != null) Kills.Damage(__instance, lastDamagedBy);
        }
    }

    [HarmonyPatch(typeof(Unit), nameof(Unit.ReportKilled), new[] { typeof(KillCause) })]
    internal static class Unit_ReportKilled_Kills
    {
        private static readonly AccessTools.FieldRef<Unit, Dictionary<PersistentID, float>> credit =
            AccessTools.FieldRefAccess<Unit, Dictionary<PersistentID, float>>("damageCredit");

        private static void Prefix(Unit __instance)
        {
            try
            {
                if (!Plugin.IsHost) return;
                Kills.Killed(__instance, credit(__instance));
            }
            catch (Exception e) { Plugin.Write("kill tally failed: " + e.Message); }
        }
    }

    /// Big warheads (blast over 200) do their damage later through a Shockwave object carrying only the owner id:
    /// remember which munition spawned each shockwave while its detonation runs.
    [HarmonyPatch(typeof(Missile), "UserCode_RpcDetonate_897349600")]
    internal static class Missile_RpcDetonate
    {
        internal static string detonating;
        private static void Prefix(Missile __instance, out string __state)
        {
            __state = Kills.current;
            detonating = __instance != null ? __instance.unitName : null;
            if (detonating != null) Kills.current = detonating;
        }
        private static void Postfix(string __state) { detonating = null; Kills.current = __state; }
    }

    [HarmonyPatch(typeof(Shockwave), nameof(Shockwave.SetOwner))]
    internal static class Shockwave_SetOwner
    {
        internal static readonly ConditionalWeakTable<Shockwave, string> names = new ConditionalWeakTable<Shockwave, string>();
        private static void Postfix(Shockwave __instance)
        {
            if (Missile_RpcDetonate.detonating == null || __instance == null) return;
            names.Remove(__instance);
            names.Add(__instance, Missile_RpcDetonate.detonating);
        }
    }

    [HarmonyPatch(typeof(Shockwave), "Update")]
    internal static class Shockwave_Update
    {
        private static void Prefix(Shockwave __instance, out string __state)
        {
            __state = Kills.current;
            if (__instance != null && Shockwave_SetOwner.names.TryGetValue(__instance, out string n)) Kills.current = n;
        }
        private static void Postfix(string __state) => Kills.current = __state;
    }

    /// Fallback for damage paths the weapon context misses: the shooter's most recent missile or bomb.
    [HarmonyPatch(typeof(Unit), nameof(Unit.RegisterMissile))]
    internal static class Unit_RegisterMissile
    {
        private static void Postfix(Unit __instance, Missile missile)
        {
            if (__instance == null || missile == null) return;
            Kills.Launch l = Kills.lastLaunch.GetOrCreateValue(__instance);
            l.name = missile.unitName; l.t = Time.timeSinceLevelLoad;
            try { Nuke.OnLaunch(__instance, missile); } catch (System.Exception e) { Plugin.Warn("nuke commit", e); }
        }
    }
}
