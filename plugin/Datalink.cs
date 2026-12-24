using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace AIPilotTuning
{
    /// the AFV6 AT fires its AGM-48s over the data link: any target the side knows about inside the
    /// launcher's firing cone and range, not only what the vehicle itself sees. The turret is switched to the game's own
    /// datalink acquisition, and that search runs without the weapon's line-of-sight requirement (the flag lives on the
    /// shared AGM-48 WeaponInfo, so aircraft AGM-48s are untouched).
    [HarmonyPatch(typeof(Turret), "Turret_OnInitialize")]
    internal static class AFV6Datalink
    {
        internal static readonly HashSet<Turret> Linked = new HashSet<Turret>();
        private static readonly AccessTools.FieldRef<Turret, Unit> unitRef = AccessTools.FieldRefAccess<Turret, Unit>("attachedUnit");
        private static readonly AccessTools.FieldRef<Turret, WeaponStation[]> stationsRef = AccessTools.FieldRefAccess<Turret, WeaponStation[]>("weaponStations");
        private static readonly System.Reflection.FieldInfo modeField = AccessTools.Field(typeof(Turret), "targetAcquisitionMode");

        private static void Prefix(Turret __instance)
        {
            try
            {
                if (!Tune.AFV6Datalink.Value || !Plugin.Enabled.Value) return;
                if (!(unitRef(__instance) is GroundVehicle gv) || gv.definition == null) return;
                if (gv.definition.unitName.IndexOf("AFV6", StringComparison.OrdinalIgnoreCase) < 0) return;
                WeaponStation[] st = stationsRef(__instance);
                if (st == null) return;
                string wn = null;
                foreach (WeaponStation w in st)
                {
                    WeaponInfo wi = w?.Weapons != null && w.Weapons.Count > 0 && w.Weapons[0] != null ? w.Weapons[0].info : w?.WeaponInfo;
                    if (wi != null && wi.weaponName != null && wi.weaponName.Replace(" ", "").IndexOf("AGM-48", StringComparison.OrdinalIgnoreCase) >= 0) { wn = wi.weaponName; break; }
                }
                if (wn == null) return;
                modeField.SetValue(__instance, Enum.Parse(modeField.FieldType, "datalink"));
                Linked.Add(__instance);
                Plugin.Log?.LogInfo($"[Datalink] {gv.unitName} #{gv.persistentID}: {wn} launcher on the data link (targets the side knows, no line of sight needed)");
            }
            catch (Exception e) { Plugin.Warn("AFV6Datalink", e); }
        }
    }

    [HarmonyPatch(typeof(Turret), "DatalinkTargetSearch")]
    internal static class AFV6DatalinkSearch
    {
        private static readonly AccessTools.FieldRef<Turret, Unit> unitRef = AccessTools.FieldRefAccess<Turret, Unit>("attachedUnit");
        private static readonly AccessTools.FieldRef<Turret, List<Unit>> potRef = AccessTools.FieldRefAccess<Turret, List<Unit>>("potentialTargets");
        private static readonly AccessTools.FieldRef<Turret, Transform> elevRef = AccessTools.FieldRefAccess<Turret, Transform>("elevationTransform");
        private static readonly AccessTools.FieldRef<Turret, FiringCone[]> conesRef = AccessTools.FieldRefAccess<Turret, FiringCone[]>("firingCones");
        private static readonly AccessTools.FieldRef<Turret, bool> manualRef = AccessTools.FieldRefAccess<Turret, bool>("manual");
        private static readonly AccessTools.FieldRef<Turret, bool> stowedRef = AccessTools.FieldRefAccess<Turret, bool>("stowed");
        private static readonly AccessTools.FieldRef<Turret, WeaponStation> curRef = AccessTools.FieldRefAccess<Turret, WeaponStation>("currentWeaponStation");
        private static readonly System.Reflection.MethodInfo choose = AccessTools.Method(typeof(Turret), "ChooseTarget");
        private static readonly Dictionary<Turret, Unit> lastLogged = new Dictionary<Turret, Unit>();

        private static bool Prefix(Turret __instance)
        {
            if (!AFV6Datalink.Linked.Contains(__instance)) return true;
            try
            {
                Unit u = unitRef(__instance);
                WeaponStation ws = curRef(__instance);
                if (u == null || u.NetworkHQ == null || manualRef(__instance) || stowedRef(__instance) || ws == null || ws.Ammo <= 0) return false;
                potRef(__instance) = u.NetworkHQ.GetTargetsWithinCone(potRef(__instance), elevRef(__instance), conesRef(__instance), false);
                choose.Invoke(__instance, new object[] { true });
                Unit t = __instance.GetTarget();
                if (t != null && (!lastLogged.TryGetValue(__instance, out Unit prev) || prev != t))
                {
                    lastLogged[__instance] = t;
                    bool seen = t.LineOfSight(u.transform.position, 1000f);
                    Plugin.Log?.LogInfo($"[Datalink] {u.unitName} #{u.persistentID}: {ws.WeaponInfo?.weaponName} target {t.unitName} at {Vector3.Distance(t.transform.position, u.transform.position) / 1000f:F1} km ({(seen ? "in sight" : "over the data link, not in sight")})");
                }
                return false;
            }
            catch (Exception e) { Plugin.Warn("AFV6DatalinkSearch", e); return true; }
        }
    }
}
