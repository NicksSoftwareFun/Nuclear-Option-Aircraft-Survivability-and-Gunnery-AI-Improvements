using System;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace AIPilotTuning
{
    /// (Terminal Control): Chicanes, Ibises and Tarantulas with no target flew aimlessly out to sea.
    /// Stock AIHeloCombatState.NoTarget flies to the closest active objective position when there is no enemy
    /// contact. On Terminal Control the closest objective is often a "hunt down / destroy the ships" objective,
    /// so the stock point is a carrier group far out at sea. Our armed recon (land points only) covers a helicopter
    /// until its recon is spent; after that the stock point took over.
    /// Rule: a no-target destination over open water is kept only when our side knows an enemy ship near it and we
    /// carry something that can attack a ship. Otherwise go back to the nearest friendly base and land (rearm,
    /// refuel, new sortie with a fresh land recon). Own-side knowledge only (tracking database).
    [HarmonyPatch(typeof(AIHeloCombatState), "NoTarget")]
    internal static class AIHeloCombatState_NoTarget
    {
        private static readonly AccessTools.FieldRef<AIHeloCombatState, Airbase> nearestAirbase =
            AccessTools.FieldRefAccess<AIHeloCombatState, Airbase>("nearestAirbase");
        private class Note { public float logged = -1000f; }
        private static readonly ConditionalWeakTable<AIHeloCombatState, Note> notes = new ConditionalWeakTable<AIHeloCombatState, Note>();

        private static void Postfix(AIHeloCombatState __instance)
        {
            try
            {
                Aircraft ac = H.aircraft(__instance);
                if (ac == null || !Plugin.Active(ac) || !Tune.SeaNoTargetGuard.Value) return;
                Pilot p = H.pilot(__instance);
                if (p == null || p.currentState != __instance) return; // stock already switched to landing
                if (HeloReach.NothingInReach(ac, out string farWhy)) { HeloReach.GoHome(ac, p, farWhy); return; }
                Vector3 dest = H.destination(__instance).ToLocalPosition();
                if (Geo.Land(dest)) return;
                if (KnownShipNear(ac, dest, 6000f, out string ship) && CanHitShips(ac)) return;
                Airbase home = nearestAirbase(__instance);
                if (home == null) home = ac.NetworkHQ != null ? ac.NetworkHQ.GetNearestAirbase(ac.transform.position) : null;
                Note n = notes.GetOrCreateValue(__instance);
                float now = Time.timeSinceLevelLoad;
                if (home == null)
                {
                    // nowhere to go: hold where we are (over land if we are over land) instead of heading out to sea
                    H.destination(__instance) = ac.transform.position.ToGlobalPosition();
                    if (now - n.logged > 60f) { n.logged = now; Plugin.Decision(ac, $"NO TARGET: stock point is {Geo.FlatDist(dest, ac.transform.position) / 1000f:F1} km away over open water with no known enemy ship there, no friendly base -> hold here"); }
                    return;
                }
                Vector3 hb = home.center.position;
                H.destination(__instance) = hb.ToGlobalPosition();
                if (now - n.logged > 60f)
                {
                    n.logged = now;
                    Plugin.Decision(ac, $"NO TARGET: stock point is {Geo.FlatDist(dest, ac.transform.position) / 1000f:F1} km away over open water with {(ship == null ? "no known enemy ship there" : $"{ship} there but nothing that can hit a ship")} -> back to {home.SavedAirbase?.DisplayName ?? "base"} ({Geo.FlatDist(hb, ac.transform.position) / 1000f:F1} km) to rearm for a new land sortie");
                }
                if (H.timeWithoutTarget(__instance) > 15f && Geo.FlatDist(hb, ac.transform.position) < 3000f)
                    p.SwitchState(p.AIHeloLandingState);
            }
            catch (Exception e) { Plugin.Warn("Helo.NoTarget sea guard", e); }
        }

        private static bool KnownShipNear(Aircraft ac, Vector3 at, float r, out string name)
        {
            name = null;
            FactionHQ hq = ac.NetworkHQ;
            if (hq == null) return false;
            foreach (var kv in hq.trackingDatabase)
            {
                if (!kv.Value.TryGetUnit(out Unit u) || !(u is Ship) || u.disabled || u.NetworkHQ == null || u.NetworkHQ == hq) continue;
                if (!hq.TryGetKnownPosition(u, out GlobalPosition g)) continue;
                if (Geo.FlatDist(g.ToLocalPosition(), at) < r) { name = u.unitName; return true; }
            }
            return false;
        }

        private static bool CanHitShips(Aircraft ac)
        {
            foreach (WeaponStation ws in ac.weaponStations)
            {
                if (ws == null || ws.Ammo <= 0 || ws.WeaponInfo == null) continue;
                RoleIdentity e = ws.WeaponInfo.effectiveness;
                if (e.antiSurface > 0f && !ws.WeaponInfo.gun) return true;
            }
            return false;
        }
    }

    /// (Terminal Control): helicopters took Shard Class Corvettes and patrol boats 15-28 km out at sea
    /// as targets (AGM-48 / AGM-68), flew out over open water and were shot down by the corvettes (5 of 8 helicopter
    /// losses). Ships out at sea are for the anti-ship carriers (Medusa, AGM-99): a helicopter keeps a ship target only
    /// when it is close (a direct threat, under 8 km) or when we can shoot from outside the ship's air defence.
    internal static class HeloShips
    {
        internal static float Weight(Aircraft ac, WeaponInfo wi, Unit u)
        {
            if (!(u is Ship) || wi == null || !Tune.SeaNoTargetGuard.Value) return 1f;
            Pilot p = ac.pilots != null && ac.pilots.Length > 0 ? ac.pilots[0] : null;
            if (!(p?.currentState is AIHeloCombatState)) return 1f;
            FactionHQ hq = ac.NetworkHQ;
            if (hq == null || !hq.TryGetKnownPosition(u, out GlobalPosition g)) return 1f;
            Vector3 at = g.ToLocalPosition();
            float shipReach = Memory.SurfaceRange(u);
            // TC 0.8.51: Chicanes and Tarantulas took on Shard Class Corvettes with 25/30 mm guns and died: never a gun run on a warship
            if (wi.gun && shipReach > 3000f) return 0.02f;
            if (Geo.FlatDist(at, ac.transform.position) < 8000f) return 1f;
            if (shipReach > 0f && wi.targetRequirements.maxRange < shipReach * 0.95f) return 0.02f;
            return 0.3f;
        }
    }
}
