using System;
using HarmonyLib;

namespace AIPilotTuning
{
    /// 0.8.68 a 10 m safety margin on parachute drops. The stock drop runs set targetAlt = 200 (height above
    /// ground, the autopilot follows terrain) in these four mode methods; whenever they leave it at exactly 200 this raises
    /// it to Logistics.DropAltitude (210). Landing and unloading paths set other values and are left alone.
    [HarmonyPatch]
    internal static class DropAlt
    {
        private static bool logged;

        private static System.Collections.Generic.IEnumerable<System.Reflection.MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(AIHeloTransportState), "TransportCombatVehicle");
            yield return AccessTools.Method(typeof(AIHeloTransportState), "TransportRepairVehicle");
            yield return AccessTools.Method(typeof(AIHeloTransportState), "TransportNavalSupply");
            yield return AccessTools.Method(typeof(AIPilotTransportState), "AirdropCargo");
        }

        private static void Postfix(object __instance)
        {
            try
            {
                float alt = Tune.DropAltitude.Value;
                if (__instance is AIHeloTransportState h)
                {
                    if (T.hTargetAlt(h) != 200f || !Plugin.Active(H.aircraft(h))) return;
                    T.hTargetAlt(h) = alt; Log(H.aircraft(h), alt);
                }
                else if (__instance is AIPilotTransportState p)
                {
                    if (T.pTargetAlt(p) != 200f || !Plugin.Active(H.aircraft(p))) return;
                    T.pTargetAlt(p) = alt; Log(H.aircraft(p), alt);
                }
            }
            catch (Exception e) { Plugin.Warn("DropAlt", e); }
        }

        private static void Log(Aircraft ac, float alt)
        {
            if (logged) return;
            logged = true;
            Plugin.Decision(ac, $"DROP ALT {alt:F0}: parachute drop run at {alt:F0} m above ground (stock 200)");
        }
    }
}
