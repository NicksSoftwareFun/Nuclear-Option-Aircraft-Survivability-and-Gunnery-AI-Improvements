using UnityEngine;

namespace AIPilotTuning
{
    /// Eyeball Mk.II style scouts: launched blind on a bearing from level flight or nose-up, never at a target.
    internal static class Scout
    {
        /// Level or nose-up (a nose-down launch sends the scout into the ground short of the area).
        internal static bool NoseUp(Aircraft ac) => ac.transform.forward.y >= 0f;

        internal static bool Launch(Aircraft ac, WeaponStation eb, Vector3 goal, string where)
        {
            if (eb == null || eb.Ammo <= 0 || !eb.Ready() || !NoseUp(ac)) return false;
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
