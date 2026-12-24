using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace AIPilotTuning
{
    /// 0.8.73: helicopter and tilt-rotor autopilots follow the terrain height only and do not see structures (bridges,
    /// pylons, towers, buildings). For tuned aircraft flying under 200 m above ground, a sphere cast along the velocity
    /// for the next 4 s against every collider except our own: a hit raises the altitude hold to clear the obstacle top
    /// by 25 m (held 4 s after the last hit).
    internal static class Obstacle
    {
        private class St { public float until = -1f, top, logT = -100f, nextCast; }
        private static readonly Dictionary<Aircraft, St> st = new Dictionary<Aircraft, St>();

        internal static void Adjust(Aircraft ac, ref float altitudeHold, ref bool followTerrain)
        {
            if (ac == null || ac.rb == null || !Plugin.Active(ac) || ac.radarAlt > 200f || ac.radarAlt < 3f) return;
            if (!st.TryGetValue(ac, out St s)) st[ac] = s = new St();
            float now = Time.timeSinceLevelLoad;
            Vector3 v = ac.rb.linearVelocity;
            float sp = v.magnitude;
            // Inverno run (0.9.3): one Tarantula hit a bridge slowing on its approach (28 km/h, the check ran only above
            // 30 m/s); another saw it 172 m ahead at 47 m/s, too late to climb 85 m. Cast from 5 m/s, 7 s ahead (120 m min).
            if (now >= s.nextCast && sp > 5f)
            {
                s.nextCast = now + 0.2f;
                Vector3 me = ac.transform.position;
                float len = Mathf.Max(sp * 7f, 120f);
                RaycastHit[] hits = Physics.SphereCastAll(me, 12f, v / sp, len, PhysicsLayers.DefaultMask | PhysicsLayers.StaticsMask | PhysicsLayers.ShipsMask, QueryTriggerInteraction.Ignore);
                float top = float.MinValue; string name = null; float dist = 0f;
                foreach (RaycastHit h in hits)
                {
                    if (h.collider == null || h.distance <= 0f) continue;
                    Rigidbody rb = h.collider.attachedRigidbody;
                    if (rb != null && (rb == ac.rb || rb.GetComponentInParent<Missile>() != null)) continue;
                    if (h.collider.GetComponentInParent<Aircraft>() == ac) continue;
                    // 0.9.4 test: at hover speeds the cast starts inside our own gunner turret (a separate object): skip
                    // anything within our own radius, and anything we carry or just unloaded
                    if (h.distance < ac.maxRadius + 2f || h.collider.transform.root == ac.transform.root) continue;
                    if (h.collider.GetComponentInParent<GroundVehicle>() is GroundVehicle hv && hv.NetworkHQ == ac.NetworkHQ) continue;
                    // terrain is the autopilot's own job (terrain following); this check is for structures. Over hills it
                    // kept climbing the Air Assault Ibis off its approach (pinnacle demo: "stuck doing obstacle avoidance")
                    if (Geo.IsTerrain(h.collider)) continue;
                    // open ground below us (a landing or a descent): not an obstacle
                    if (Vector3.Dot(h.normal, Vector3.up) > 0.8f && h.point.y < me.y - 10f) continue;
                    // top of the obstacle at the hit: cast down from above it
                    Vector3 above = h.point + Vector3.up * 400f;
                    float y = h.point.y;
                    if (Physics.Raycast(above, Vector3.down, out RaycastHit d2, 420f, ~0, QueryTriggerInteraction.Ignore)) y = Mathf.Max(y, d2.point.y);
                    if (y > top) { top = y; name = h.collider.name; dist = h.distance; }
                }
                if (name != null)
                {
                    s.top = top; s.until = now + 4f;
                    if (now - s.logT > 5f) { s.logT = now; Plugin.Decision(ac, $"OBSTACLE: {name} ahead {dist:F0} m (top {top - Geo.Ground(me):F0} m above ground here) -> climb over it"); }
                }
            }
            if (now < s.until)
            {
                float need = s.top + 25f - Geo.Ground(ac.transform.position);
                if (followTerrain) altitudeHold = Mathf.Max(altitudeHold, need);
                else altitudeHold = Mathf.Max(altitudeHold, s.top + 25f);
            }
        }
    }

    [HarmonyPatch(typeof(AutopilotHelo), nameof(AutopilotHelo.AutoAim), new[] { typeof(GlobalPosition), typeof(float), typeof(Vector3), typeof(Vector3), typeof(bool) })]
    internal static class AutopilotHelo_AutoAim_Obstacle
    {
        private static readonly AccessTools.FieldRef<Autopilot, Aircraft> acRef = AccessTools.FieldRefAccess<Autopilot, Aircraft>("aircraft");
        private static void Prefix(AutopilotHelo __instance, ref float altitudeHold, ref bool followTerrain)
        {
            try { Obstacle.Adjust(acRef(__instance), ref altitudeHold, ref followTerrain); }
            catch (Exception e) { Plugin.Warn("obstacle helo", e); }
        }
    }

    [HarmonyPatch(typeof(AutopilotTiltwing), nameof(AutopilotTiltwing.AutoAim), new[] { typeof(GlobalPosition), typeof(float), typeof(Vector3), typeof(Vector3), typeof(bool) })]
    internal static class AutopilotTiltwing_AutoAim_Obstacle
    {
        private static readonly AccessTools.FieldRef<Autopilot, Aircraft> acRef = AccessTools.FieldRefAccess<Autopilot, Aircraft>("aircraft");
        private static void Prefix(AutopilotTiltwing __instance, ref float altitudeHold, ref bool followTerrain)
        {
            try { Obstacle.Adjust(acRef(__instance), ref altitudeHold, ref followTerrain); }
            catch (Exception e) { Plugin.Warn("obstacle tiltwing", e); }
        }
    }
}
