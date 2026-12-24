using System;
using UnityEngine;

namespace AIPilotTuning
{
    /// "Make gear checks an ai behavior". Aircraft placed in the air by a mission keep their gear down
    /// (the mission file has no gear field), and a Chicane started at 300 m with gear down fired only guns.
    /// Once a second: a tuned aircraft that is flying in a combat state, clear of the ground, with gear down,
    /// raises it. Take-off, landing and transport states keep their own gear handling (Landing.cs lowers it
    /// near the landing point in the transport state).
    internal static class Gear
    {
        private static float next;

        internal static void Update()
        {
            if (Time.time < next) return;
            next = Time.time + 1f;
            if (!Plugin.IsHost) return;
            try
            {
                foreach (Unit u in UnitRegistry.allUnits)
                {
                    Aircraft a = u as Aircraft;
                    // weapons stay safe until gearState is LockedRetracted (WeaponStation.SafetyIsOn). A raise ordered while
                    // the gear was still extending is dropped by the game (GearStateChanged ignores it mid-transition), leaving
                    // gearDeployed false with the gear locked down: check the state, not the flag.
                    if (a == null || a.disabled || a.gearState == LandingGear.GearState.LockedRetracted || a.gearState == LandingGear.GearState.Retracting) continue;
                    if (a.radarAlt < 25f || a.speed < 15f) continue;
                    if (!Plugin.Active(a)) continue;
                    Pilot p = a.pilots != null && a.pilots.Length > 0 ? a.pilots[0] : null;
                    if (p == null || !(p.currentState is AIPilotCombatModes || p.currentState is AIHeloCombatState)) continue;
                    if (a.gearState == LandingGear.GearState.Extending) continue;   // let it finish, raise it next second
                    string was = $"{a.gearState}{(a.gearDeployed ? "" : ", flag already up")}";
                    if (a.gearDeployed) a.SetGear(false);
                    else a.SetGear(LandingGear.GearState.Retracting);
                    Plugin.Decision(a, $"GEAR UP: flying at {a.radarAlt:F0} m above ground, {a.speed * 3.6f:F0} km/h with the gear down ({was}; weapons stay safe until it is up) -> raise it");
                }
            }
            catch (Exception e) { Plugin.Warn("Gear.Update", e); }
        }
    }
}
