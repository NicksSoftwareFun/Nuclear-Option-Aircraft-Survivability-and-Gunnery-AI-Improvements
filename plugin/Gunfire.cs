using System;
using HarmonyLib;
using UnityEngine;

namespace AIPilotTuning
{
    /// Every bullet fired with a target: if the target is one of our tuned aircraft, tell its brain (like a missile warning).
    [HarmonyPatch(typeof(BulletSim), nameof(BulletSim.AddBullet))]
    internal static class BulletSim_AddBullet
    {
        private static readonly AccessTools.FieldRef<BulletSim, Unit> ownerRef = AccessTools.FieldRefAccess<BulletSim, Unit>("owner");
        private static readonly AccessTools.FieldRef<BulletSim, Gun> gunRef = AccessTools.FieldRefAccess<BulletSim, Gun>("gun");

        private static void Postfix(BulletSim __instance, Unit target)
        {
            try
            {
                if (!(target is Aircraft ac) || ac.disabled || !Plugin.Active(ac)) return;
                Unit owner = ownerRef(__instance);
                if (owner == null || owner == ac || owner.NetworkHQ == ac.NetworkHQ) return;
                WeaponInfo wi = gunRef(__instance)?.info;
                Brain b = Brain.Of(ac);
                if (b != null) { b.OnGunfire(owner, wi); return; }
                HeloBrain.Of(ac)?.OnGunfire(owner, wi);
            }
            catch (Exception e) { Plugin.Warn("gunfire", e); }
        }
    }
}
