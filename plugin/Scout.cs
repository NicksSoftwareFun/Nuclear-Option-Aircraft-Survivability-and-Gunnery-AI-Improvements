using UnityEngine;

namespace AIPilotTuning
{
    /// Eyeball Mk.II style scouts: launched blind on a bearing from level flight or nose-up, never at a target.
    internal static class Scout
    {
        /// A scout keeps gliding past its listed range.
        internal const float Reach = 1.3f;

        /// Level or nose-up (a nose-down launch sends the scout into the ground short of the area).
        internal static bool NoseUp(Aircraft ac) => ac.transform.forward.y >= 0f;

        /// How far the scout falls below the line it was fired on, measured from recorded launches: up to 30 m in the first
        /// 500 m while it picks up speed, then almost straight.
        internal static float Droop(float run) => 30f * Mathf.Clamp01(run / 500f) + 0.008f * run;

        /// Slope (rise over run) that carries a straight flight path clear of the ground on a bearing, never below level.
        /// The scout holds its launch attitude: fired level from behind a ridge it flies straight into it.
        internal static float SlopeNeeded(Vector3 from, Vector3 dir, float dist)
        {
            dir = Geo.Flat(dir).normalized;
            float need = 0f;
            for (float x = 200f; x <= dist; x += 150f)
            {
                Vector3 p = from + dir * x;
                need = Mathf.Max(need, (Geo.Ground(p) + Droop(x) + 30f * Mathf.Clamp01(x / 400f) - from.y) / x);
            }
            return need;
        }

        /// The ground ahead that matters: the ridge we hide behind, not the far end of the glide.
        internal static float ClearDist(Vector3 from, Vector3 goal) => Mathf.Min(Geo.FlatDist(goal, from), 7000f);

        internal static bool PathClear(Aircraft ac, Vector3 goal)
        {
            Vector3 f = ac.transform.forward, me = ac.transform.position;
            float run = new Vector2(f.x, f.z).magnitude;
            return run > 0.1f && f.y / run >= SlopeNeeded(me, f, ClearDist(me, goal));
        }

        /// Higher than the ridge asks for: the scout then climbs away and its detection sphere covers less ground around the target.
        internal static bool TooSteep(Aircraft ac, Vector3 goal)
        {
            Vector3 f = ac.transform.forward, me = ac.transform.position;
            float run = new Vector2(f.x, f.z).magnitude;
            return run < 0.1f || f.y / run > SlopeNeeded(me, f, ClearDist(me, goal)) + 0.09f;
        }

        internal static bool Launch(Aircraft ac, WeaponStation eb, Vector3 goal, string where)
        {
            if (eb == null || eb.Ammo <= 0 || !eb.Ready() || !NoseUp(ac) || !PathClear(ac, goal)) return false;
            WeaponStation prev = ac.weaponManager.currentWeaponStation;
            ac.weaponManager.currentWeaponStation = eb;
            eb.LaunchMount(ac, null, goal.ToGlobalPosition());
            eb.AccountAmmo();
            eb.Updated();
            if (prev != null && prev != eb && prev.Ammo > 0) ac.weaponManager.currentWeaponStation = prev;
            float pitch = Mathf.Asin(Mathf.Clamp(ac.transform.forward.y, -1f, 1f)) * Mathf.Rad2Deg;
            float brg = Mathf.Repeat(Mathf.Atan2(ac.transform.forward.x, ac.transform.forward.z) * Mathf.Rad2Deg, 360f);
            Plugin.Decision(ac, $"SCOUT: {eb.WeaponInfo.weaponName} launched blind {where}, bearing {brg:F0}, pitch {pitch:+0;-0} deg, {Geo.FlatDist(goal, ac.transform.position) / 1000f:F1} km ({eb.Ammo} left)");
            return true;
        }
    }
}
