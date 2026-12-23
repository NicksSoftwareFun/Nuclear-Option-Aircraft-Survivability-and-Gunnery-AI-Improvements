using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace AIPilotTuning
{
    /// 0.8.67 crewed gun turrets (Tarantula, Compass belly gun, Chicane nose gun, Ibis side guns) have their
    /// own gunner, so they engage whatever is in reach while the pilot flies the missile plan. Stock only gives a turret
    /// the pilot's target, and only while its station is the selected one, so a Chicane flew over an enemy convoy with
    /// AGM-68s selected and the nose gun never fired. Every 0.5 s the gunner picks the best enemy surface unit (or aircraft) that our
    /// side tracks (or that is in plain view within 2.5 km), inside the gun's reach and arc, with line of sight, and sets
    /// it as that station's target; the turret's own aiming and firing does the rest. The flight path, the selected
    /// station and the pilot's target list are untouched. Small pods (traverse 15 deg or less) stay pilot-aimed.
    internal static class Gunner
    {
        private const float TraverseMin = 15f, Tick = 0.5f, EyeRange = 2500f, AirEyeRange = 4000f;

        private class State
        {
            public Unit target; public float since, lastLog = -100f; public int ammoAt;
            public readonly Dictionary<Unit, float> skip = new Dictionary<Unit, float>();
        }

        private static readonly ConditionalWeakTable<WeaponStation, State> states = new ConditionalWeakTable<WeaponStation, State>();
        private static readonly HashSet<string> announced = new HashSet<string>();
        private static float next;

        internal static bool Qualifies(WeaponStation st) =>
            st?.WeaponInfo != null && st.WeaponInfo.gun && !st.Cargo && st.HasTurret() && st.TurretTraverseRange() > TraverseMin;

        internal static void Update()
        {
            if (!Plugin.IsHost || Time.timeSinceLevelLoad < next) return;
            next = Time.timeSinceLevelLoad + Tick;
            try
            {
                foreach (Unit u in UnitRegistry.allUnits)
                    if (u is Aircraft ac && !ac.disabled && ac.Player == null && Plugin.Active(ac) && ac.weaponManager != null)
                        foreach (WeaponStation st in ac.weaponStations)
                            if (Qualifies(st)) Run(ac, st);
            }
            catch (System.Exception e) { Plugin.Warn("Gunner", e); }
        }

        private static void Run(Aircraft ac, WeaponStation st)
        {
            State s = states.GetOrCreateValue(st);
            WeaponInfo wi = st.WeaponInfo;
            string key = ac.definition.unitName + "/" + wi.weaponName;
            if (announced.Add(key))
                Plugin.Decision(ac, $"GUNNER station: {wi.weaponName}, turret traverse {st.TurretTraverseRange():F0} deg, reach {wi.targetRequirements.maxRange:F0} m -> own gunner, engages on its own");
            WeaponManager wm = ac.weaponManager;
            // the pilot is flying a gun attack with this station: leave it to the pilot
            if (wm.currentWeaponStation == st && wm.GetTargetList().Count > 0) { s.target = null; return; }
            float now = Time.timeSinceLevelLoad;
            if (st.Ammo <= 0) { Set(ac, st, s, null); return; }
            // a target held 4 s with no round fired is out of the arc or blocked: leave it alone for 10 s
            if (s.target != null && now - s.since > 4f && st.Ammo >= s.ammoAt) { s.skip[s.target] = now + 10f; s.target = null; }
            Unit best = Pick(ac, st, s, now);
            if (best != s.target)
            {
                s.since = now; s.ammoAt = st.Ammo;
                if (best != null && now - s.lastLog > 10f)
                {
                    s.lastLog = now;
                    Plugin.Decision(ac, $"GUNNER: {wi.weaponName} at {best.unitName} {Vector3.Distance(ac.transform.position, best.transform.position):F0} m");
                }
            }
            else if (st.Ammo < s.ammoAt) { s.since = now; s.ammoAt = st.Ammo; }
            Set(ac, st, s, best);
        }

        private static void Set(Aircraft ac, WeaponStation st, State s, Unit t)
        {
            Unit cur = st.GetStationTarget();
            s.target = t;
            if (cur == t) return;
            if (t == null && cur == null) return;
            PersistentID id = t != null ? t.persistentID : PersistentID.None;
            for (int i = 0; i < st.TurretCount(); i++) ac.SetStationTurretTarget(st.Number, (byte)i, id);
        }

        private static Unit Pick(Aircraft ac, WeaponStation st, State s, float now)
        {
            WeaponInfo wi = st.WeaponInfo;
            FactionHQ hq = ac.NetworkHQ;
            if (hq == null) return null;
            Turret tur = st.GetTurret();
            Vector3 gun = tur != null ? tur.transform.position : ac.transform.position;
            float reach = wi.targetRequirements.maxRange * 0.9f;
            bool cone = st.GetFiringConeDirection(out Vector3 coneDir, out float coneAngle);
            Unit best = null; float bestScore = 0f;
            foreach (Unit u in UnitRegistry.allUnits)
            {
                if (u == null || u.disabled || u is Missile || u is Building || u.definition == null) continue;
                Aircraft air = u as Aircraft;
                if (u.NetworkHQ == null || u.NetworkHQ == hq) continue;
                Vector3 p = u.transform.position;
                float d = Vector3.Distance(gun, p);
                if (d > reach) continue;
                if (s.skip.TryGetValue(u, out float until) && now < until) continue;
                Vector3 aim = p + Vector3.up * 2f;
                if (cone && Vector3.Angle(coneDir, aim - gun) > coneAngle) continue;
                if (!Geo.Los(gun, aim)) continue;
                // own-side knowledge only: a track, or in plain view close by
                if (!hq.TryGetKnownPosition(u, out GlobalPosition _) && d > (air != null ? AirEyeRange : EyeRange)) continue;
                float pri;
                if (air != null)
                {
                    // 0.8.67 a Cricket's dorsal gun at aircraft while the pilot works ground targets
                    if (wi.armorTierEffectiveness < u.definition.armorTier) continue;
                    Vector3 rel = ac.transform.position - p;
                    bool closing = Vector3.Dot(air.rb != null ? air.rb.linearVelocity - (ac.rb != null ? ac.rb.linearVelocity : Vector3.zero) : Vector3.zero, rel) > 0f
                                   && Vector3.Angle(air.transform.forward, rel) < 30f;
                    pri = closing ? 5f : air.speed < 90f ? 4f : 3f;   // helicopters and slow aircraft next
                }
                else if (wi.armorTierEffectiveness < u.definition.armorTier) pri = 0.05f;          // can't hurt it (MBTs): only if nothing else
                else if (u.definition.roleIdentity.antiAir >= 0.3f) pri = 4f;                 // shooting at us
                else if (u.definition.armorTier <= 0) pri = 3f;                               // soft vehicles, trucks, infantry
                else pri = 2f;                                                                // light armour it can damage
                if (u == s.target) pri *= 1.5f;                                               // keep on target
                float score = pri / (1f + d / 1000f);
                if (score > bestScore) { bestScore = score; best = u; }
            }
            return best;
        }
    }
}
