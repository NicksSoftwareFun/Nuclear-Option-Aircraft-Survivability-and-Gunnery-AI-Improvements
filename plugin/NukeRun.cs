using System;
using HarmonyLib;
using UnityEngine;

namespace AIPilotTuning
{
    /// 0.8.57 the plugin owns the whole low laydown run of a parachute-retarded nuclear bomb.
    /// Stock AIPilotCombatModes flips FlyToTarget <-> Bombing every second for it: Bombing is entered only when
    /// targetDist < radarAlt x 2 + 5000 (5.4 km at 180 m), and UseBombs breaks the run off when the fall time to the
    /// airburst height is under 8 s with under 10 s to the target (always true for a laydown under 300 m).
    /// Here: one mode (Bombing) from 15 km, full power, wings level at the laydown height, straight at the target,
    /// release over the target, then Nuke.Egress straight on and away.
    internal static class NukeRun
    {
        internal static bool Owns(AIPilotCombatModes s, out Aircraft ac, out Unit t, out WeaponInfo wi)
        {
            ac = F.aircraft(s); t = F.currentTarget(s); wi = F.currentWeaponInfo(s);
            if (!Tune.NukeOn.Value || ac == null || t == null || t.disabled || wi == null || !wi.nuclear || !wi.bomb) return false;
            if (!Plugin.Active(ac) || !Nuke.Sortie(ac)) return false;
            return ac.weaponManager != null && Nuke.Store(ac, out WeaponStation ns) && ns.WeaponInfo == wi; // also while a pre-shot station is briefly selected
        }

        private static float logT = -100f, passLog = -100f;

        private class Pre { public float lastShot = -100f; public WeaponStation back; public float backAt; public float logT = -100f; public Unit salvoAt; public int salvo; }
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Aircraft, Pre> pres = new System.Runtime.CompilerServices.ConditionalWeakTable<Aircraft, Pre>();

        private static float SegDist(Vector3 a, Vector3 b, Vector3 p)
        {
            Vector3 ab = Geo.Flat(b - a), ap = Geo.Flat(p - a);
            float t = ab.sqrMagnitude > 1f ? Mathf.Clamp01(Vector3.Dot(ap, ab) / ab.sqrMagnitude) : 0f;
            return (ap - ab * t).magnitude;
        }

        /// 0.8.59 a missile SAM whose reach covers the run-in is shot from outside its reach before we
        /// enter it (then NUKE COMMIT treats it as dead); if nothing aboard outranges it, hold outside. True while this
        /// steers the aircraft.
        internal static bool ClearPath(AIPilotCombatModes s, Aircraft ac, Unit t, WeaponInfo nwi, bool nuke = true)
        {
            string tag = nuke ? "NUKE" : "BOMB";
            Pre pr = pres.GetOrCreateValue(ac);
            float now = Time.timeSinceLevelLoad;
            WeaponManager wm = ac.weaponManager;
            if (pr.back != null && now > pr.backAt) { wm.SetActiveStation((byte)pr.back.Number); pr.back = null; }
            if (pr.back != null && (pr.salvoAt == null || pr.salvoAt.disabled || Nuke.SalvoShots(pr.salvoAt) >= pr.salvo)) return true;
            Vector3 me = ac.transform.position, tp = t.transform.position;
            Threat best = default; float bestD = float.MaxValue; bool found = false;
            foreach (Threat th in Memory.Known(ac.NetworkHQ))
            {
                if (th.fighter || th.gunAA || th.unit == null || th.unit.disabled || th.unit is Ship || th.range < 1000f) continue;
                if (SegDist(me, tp, th.pos) > th.range + 500f) continue;
                float d = Geo.FlatDist(th.pos, me);
                if (d < th.range) continue; // already inside: committed, defend and press on
                if (d < bestD) { bestD = d; best = th; found = true; }
            }
            if (!found) return false;
            WeaponStation agm = null;
            foreach (WeaponStation ws in ac.weaponStations)
            {
                WeaponInfo wi = ws?.WeaponInfo;
                if (wi == null || wi.nuclear || wi.gun || !wi.missile || wi.effectiveness.antiSurface <= 0f || ws.Ammo <= 0) continue;
                if (agm == null || wi.targetRequirements.maxRange > agm.WeaponInfo.targetRequirements.maxRange) agm = ws;
            }
            float reach = agm != null ? agm.WeaponInfo.targetRequirements.maxRange * 0.9f : 0f;
            Vector3 thp = best.pos;
            if (agm == null || reach < best.range + 1000f)
            {
                if (!nuke) return false; // conventional: existing behaviour (other target, masked approach)
                // nothing outranges it: hold outside its reach, side-on
                Vector3 side = Vector3.Cross(Vector3.up, Geo.Flat(thp - me).normalized);
                Vector3 hold = me + side * 5000f - Geo.Flat(thp - me).normalized * 1000f; hold.y = Geo.Ground(hold) + 180f;
                F.destination(s) = hold.ToGlobalPosition();
                if (now - pr.logT > 10f) { pr.logT = now; Plugin.Decision(ac, $"{tag}: holding outside {best.unit.unitName} ({bestD / 1000f:F1} km, its reach {best.range / 1000f:F1} km): {(agm == null ? "nothing aboard" : agm.WeaponInfo.weaponName + " reaches only " + (reach / 1000f).ToString("F1") + " km")} to clear the run-in"); }
                return true;
            }
            if (bestD > reach) return false; // keep running in until it is in our reach
            Vector3 aimTh = thp; aimTh.y = Geo.Ground(thp) + Mathf.Max(ac.radarAlt, 180f);
            bool los = Geo.Los(me + Vector3.up * 2f, thp + Vector3.up * 3f);
            Vector3 dest = me + Geo.Flat(thp - me).normalized * 3000f;
            dest.y = Geo.Ground(dest) + (los ? Mathf.Max(ac.radarAlt, 150f) : 450f); // pop-up for line of sight
            F.destination(s) = dest.ToGlobalPosition();
            F.followTerrain(s) = true;
            F.targetHeight(s) = los ? 180f : 450f;
            float ang = Vector3.Angle(Geo.Flat(thp - me), Geo.Flat(ac.transform.forward));
            if (now - pr.logT > 5f) { pr.logT = now; Plugin.Decision(ac, $"{tag}: {best.unit.unitName} covers the run-in ({bestD / 1000f:F1} km, its reach {best.range / 1000f:F1} km) -> {agm.WeaponInfo.weaponName} from outside it{(los ? "" : ", pop-up for line of sight")}"); }
            // 0.8.61 a saturating salvo sized to the point defence around it, fired close together
            if (pr.salvoAt != best.unit)
            {
                int k = 0;
                foreach (var kv in ac.NetworkHQ.trackingDatabase)
                {
                    if (!kv.Value.TryGetUnit(out Unit pd) || pd == null || pd.disabled || pd.NetworkHQ == ac.NetworkHQ || pd is Aircraft || pd is Missile || pd.definition == null) continue;
                    if (pd.definition.roleIdentity.antiMissile <= 0f && !(pd == best.unit)) continue;
                    if (Geo.FlatDist(kv.Value.lastKnownPosition.ToLocalPosition(), thp) < Mathf.Max(Memory.SurfaceRange(pd), 2000f)) k++;
                }
                int ammo = 0; foreach (WeaponStation w in ac.weaponStations) if (w?.WeaponInfo == agm.WeaponInfo) ammo += w.Ammo;
                int n = Mathf.Max(k + 2, 3);
                if (ammo < n)
                {
                    if (!nuke) return false;
                    if (now - pr.logT > 10f) { pr.logT = now; Plugin.Decision(ac, $"{tag}: holding outside {best.unit.unitName}: {ammo} x {agm.WeaponInfo.weaponName} cannot saturate point defence {k} (need {n})"); }
                    Vector3 side = Vector3.Cross(Vector3.up, Geo.Flat(thp - me).normalized);
                    Vector3 hold = me + side * 5000f - Geo.Flat(thp - me).normalized * 1000f; hold.y = Geo.Ground(hold) + 180f;
                    F.destination(s) = hold.ToGlobalPosition();
                    return true;
                }
                pr.salvoAt = best.unit; pr.salvo = n;
                Nuke.PlanSalvo(best.unit, ac.NetworkHQ, n, nuke);
                Plugin.Decision(ac, $"{tag} SEAD: {n} x {agm.WeaponInfo.weaponName} at {best.unit.unitName} (point defence {k}) from {bestD / 1000f:F1} km, outside its {best.range / 1000f:F1} km reach");
            }
            if (!los || ang > 20f || now - pr.lastShot < 0.4f) return true;
            WeaponStation st = null;
            foreach (WeaponStation w in ac.weaponStations) if (w?.WeaponInfo == agm.WeaponInfo && w.Ammo > 0 && w.Ready()) { st = w; break; }
            if (st == null) return true;
            var tl = wm.GetTargetList(); tl.Clear(); tl.Add(best.unit);
            if (pr.back == null) pr.back = wm.currentWeaponStation;
            pr.backAt = now + 1f; pr.lastShot = now;
            if (wm.currentWeaponStation != st) wm.SetActiveStation((byte)st.Number);
            wm.TargetListChanged();
            wm.Fire();
            return true;
        }

        /// 0.8.62 a bomb without a chute (GPO-N 250 kt: arm 16 s, airburst at 500 m, 8.2 km blast)
        /// goes from a high level release with enough fall to be 0.7 x the blast away at the burst; the aim point is
        /// offset toward us so the burst is outside the air defence's reach while the air defence is inside the blast.
        internal static float RequiredAlt(WeaponInfo wi, float v)
        {
            float R = Nuke.Radius(wi), arm = Bomb.Arm(wi), fuse = Bomb.Fuse(wi), need = R * Tune.NukeEscapeFactor.Value * 1.1f;
            for (float h = 600f; h <= 12000f; h += 100f)
            {
                float tg = Mathf.Sqrt(2f * h / 9.81f), tf = Mathf.Sqrt(2f * Mathf.Max(h - fuse, 0f) / 9.81f);
                if (tg < arm + 0.3f) continue;
                float tDet = Mathf.Max(arm, tf);
                if (v * tf * 0.8f + v * Mathf.Max(0f, tDet - 12f) >= need) return h;
            }
            return -1f;
        }

        private static float lobLog = -100f;

        internal static Vector3 AimPoint(Aircraft ac, Unit t, WeaponInfo wi)
        {
            Vector3 tp = t.transform.position, me = ac.transform.position;
            float R = Nuke.Radius(wi);
            if (R < 3000f) return tp;
            Threat far = default; float off = 0f; bool any = false;
            foreach (Threat th in Memory.Known(ac.NetworkHQ))
            {
                if (th.fighter || th.unit == null || th.unit.disabled || Geo.FlatDist(th.pos, tp) > R * 0.8f) continue;
                // distance along our approach that puts the burst just outside this unit's reach
                float along = Vector3.Dot(Geo.Flat(th.pos - tp), Geo.Flat(me - tp).normalized);
                float o = along + Mathf.Min(th.range, 15000f) + 500f;
                if (o > off) { off = o; far = th; any = true; }
            }
            if (!any) return tp;
            off = Mathf.Min(off, R * 0.6f);
            Vector3 p = tp + Geo.Flat(me - tp).normalized * off;
            p.y = Geo.Ground(p);
            if (Time.timeSinceLevelLoad - lobLog > 10f)
            {
                lobLog = Time.timeSinceLevelLoad;
                bool outside = Geo.FlatDist(far.pos, p) > far.range;
                Plugin.Decision(ac, $"NUKE LOB: aim offset {off / 1000f:F1} km from {t.unitName} toward us; burst {Geo.FlatDist(far.pos, p) / 1000f:F1} km from {far.unit.unitName} ({(outside ? "outside" : "inside")} its {far.range / 1000f:F1} km reach), it and {t.unitName} inside the {R / 1000f:F1} km blast");
            }
            return p;
        }

        private static void FlyHigh(AIPilotCombatModes s, Aircraft ac, Unit t, WeaponInfo wi)
        {
            Vector3 me = ac.transform.position, ap = AimPoint(ac, t, wi);
            float v = Mathf.Max(ac.speed, 150f), d = Geo.FlatDist(ap, me);
            float h = RequiredAlt(wi, Mathf.Max(v, 200f));
            float now = Time.timeSinceLevelLoad;
            if (h < 0f)
            {
                if (now - logT > 10f) { logT = now; Plugin.Decision(ac, $"NUKE: holding, no release height gets us {Nuke.Radius(wi) * Tune.NukeEscapeFactor.Value / 1000f:F1} km clear of a {wi.weaponName} at {v * 3.6f:F0} km/h"); }
                return;
            }
            Vector3 dest = ap; dest.y = Geo.Ground(ap) + h + 300f;
            F.followTerrain(s) = false;
            F.targetHeight(s) = h + 300f;
            F.aimEffort(s) = 1f;
            F.destination(s) = dest.ToGlobalPosition();
            Vector3 vel = ac.rb != null ? ac.rb.linearVelocity : ac.transform.forward * v;
            float ang = Vector3.Angle(Geo.Flat(ap - me), Geo.Flat(vel));
            float tf = Mathf.Sqrt(2f * Mathf.Max(ac.radarAlt - Bomb.Fuse(wi), 0f) / 9.81f);
            if (now - logT > 3f) { logT = now; Plugin.Decision(ac, $"NUKE HIGH: {d / 1000f:F1} km to the aim point, {ang:F0} deg off, {ac.radarAlt:F0} m (release from {h:F0} m), {v * 3.6f:F0} km/h, full power"); }
            if (ac.radarAlt >= h && ang < 10f && Mathf.Abs(d - v * tf * 0.8f) < v * 0.8f)
            {
                var tl = ac.weaponManager.GetTargetList();
                tl.Clear(); tl.Add(t); ac.weaponManager.TargetListChanged();
                F.pilot(s).Fire();
                F.lastFiredTime(s) = now;
            }
        }

        internal static void Fly(AIPilotCombatModes s, Aircraft ac, Unit t, WeaponInfo wi)
        {
            Nuke.SetAim(ac, t, wi);
            F.controlInputs(s).throttle = 1f;
            F.allowTargetAssessment(s) = false;
            if (ClearPath(s, ac, t, wi)) return;
            if (Bomb.ChuteAlt(wi) <= 0f) { FlyHigh(s, ac, t, wi); return; }
            Vector3 me = ac.transform.position, tp = t.transform.position;
            float d = Geo.FlatDist(tp, me), v = Mathf.Max(ac.speed, 1f);
            float h = Mathf.Clamp(Bomb.ChuteAlt(wi) * 0.6f, 90f, Bomb.ChuteAlt(wi) - 60f);
            F.controlInputs(s).throttle = 1f;
            F.allowTargetAssessment(s) = false;
            F.followTerrain(s) = true;
            F.targetHeight(s) = h;
            F.aimEffort(s) = 1f;
            Vector3 aim = tp; aim.y = Geo.Ground(tp) + h;
            F.destination(s) = aim.ToGlobalPosition();
            Vector3 vel = ac.rb != null ? ac.rb.linearVelocity : ac.transform.forward * v;
            float ang = Vector3.Angle(Geo.Flat(tp - me), Geo.Flat(vel));
            float now = Time.timeSinceLevelLoad;
            if (now - logT > 3f) { logT = now; Plugin.Decision(ac, $"NUKE RUN: {d / 1000f:F1} km to {t.unitName}, {ang:F0} deg off, {ac.radarAlt:F0} m, {v * 3.6f:F0} km/h, full power, laydown at {h:F0} m"); }
            // the chute opens 0.25 s after release and stops the bomb within about a second: release about overhead
            // above the chute height: free fall, released where it bursts over the target (>= the arm delay of fall)
            float fall = ac.radarAlt >= Bomb.ChuteAlt(wi) ? Mathf.Sqrt(2f * Mathf.Max(ac.radarAlt - Bomb.Fuse(wi), 0f) / 9.81f) : 0f;
            // 0.8.61: the bay doors take ~0.8 s; a bomb that leaves between 300 and ~340 m has no chute and lands before it arms
            bool high = fall > 0f && ac.radarAlt > 420f && Mathf.Abs(d - v * fall) < v * 0.6f && ang < 10f;
            if (high || (d <= Mathf.Max(v * 1.3f, 250f) && ang < 15f && ac.radarAlt + Mathf.Max(vel.y, 0f) * 1.5f < Bomb.ChuteAlt(wi) - 60f))
            {
                var tl = ac.weaponManager.GetTargetList();
                tl.Clear(); tl.Add(t); ac.weaponManager.TargetListChanged();
                F.pilot(s).Fire();
                F.lastFiredTime(s) = now;
            }
            else if (d < 1500f && ang > 60f && now - passLog > 15f)
            {
                passLog = now;
                Plugin.Decision(ac, $"NUKE RUN: passed {t.unitName} {ang:F0} deg off without a release ({ac.radarAlt:F0} m) -> come round for another pass");
            }
        }
    }

    /// 0.8.62 the same missile support on conventional bomb runs.
    internal static class BombSupport
    {
        private class S { public float lastShot = -100f, logT = -100f; public WeaponStation back; public float backAt; public Unit satAt; public int satLeft; }
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Aircraft, S> st = new System.Runtime.CompilerServices.ConditionalWeakTable<Aircraft, S>();

        internal static bool Applies(AIPilotCombatModes s, out Aircraft ac, out Unit t, out WeaponInfo wi)
        {
            ac = F.aircraft(s); t = F.currentTarget(s); wi = F.currentWeaponInfo(s);
            if (!Tune.BombSupportOn.Value || ac == null || t == null || t.disabled || t is Aircraft || wi == null || wi.nuclear || !(wi.bomb || wi.glideBomb)) return false;
            return Plugin.Active(ac) && Missiles(ac) != null;
        }

        internal static WeaponStation Missiles(Aircraft ac)
        {
            WeaponStation best = null;
            foreach (WeaponStation ws in ac.weaponStations)
            {
                WeaponInfo w = ws?.WeaponInfo;
                if (w == null || w.nuclear || w.gun || !w.missile || w.bomb || w.effectiveness.antiSurface <= 0f || ws.Ammo <= 0) continue;
                if (best == null || w.targetRequirements.maxRange > best.WeaponInfo.targetRequirements.maxRange) best = ws;
            }
            return best;
        }

        /// Gun air defence near the aim point: missiles timed to arrive 15 s before to 5 s after the bombs.
        internal static void SatGuns(AIPilotCombatModes s, Aircraft ac, Unit t, WeaponInfo bwi)
        {
            S x = st.GetOrCreateValue(ac);
            float now = Time.timeSinceLevelLoad;
            WeaponManager wm = ac.weaponManager;
            if (x.back != null && now > x.backAt) { wm.SetActiveStation((byte)x.back.Number); x.back = null; }
            WeaponStation agm = Missiles(ac);
            if (agm == null) return;
            Vector3 me = ac.transform.position, tp = t.transform.position;
            float v = Mathf.Max(ac.speed, 100f), d = Geo.FlatDist(tp, me);
            float tBomb = d / v + Mathf.Sqrt(2f * Mathf.Max(ac.radarAlt, 0f) / 9.81f);
            if (x.satAt == null || x.satAt.disabled || x.satLeft <= 0)
            {
                x.satAt = null;
                foreach (Threat th in Memory.Known(ac.NetworkHQ))
                {
                    if (!th.gunAA || th.unit == null || th.unit.disabled || Nuke.ExpectedDead(ac.NetworkHQ, th.unit)) continue;
                    if (Geo.FlatDist(th.pos, tp) > Mathf.Max(th.range, 2500f)) continue;
                    float dU = Geo.FlatDist(th.pos, me);
                    if (dU > agm.WeaponInfo.targetRequirements.maxRange * 0.9f) continue;
                    float tSat = dU / Mathf.Max(agm.WeaponInfo.GetMaxSpeed() * 0.8f, 150f);
                    if (tSat < tBomb - 15f || tSat > tBomb + 5f) continue;
                    int k = 0;
                    foreach (Threat o in Memory.Known(ac.NetworkHQ)) if (!o.fighter && o.unit != null && o.unit.definition != null && o.unit.definition.roleIdentity.antiMissile > 0f && Geo.FlatDist(o.pos, th.pos) < Mathf.Max(o.range, 2000f)) k++;
                    int ammo = 0; foreach (WeaponStation w in ac.weaponStations) if (w?.WeaponInfo == agm.WeaponInfo) ammo += w.Ammo;
                    int n = Mathf.Min(Mathf.Max(k + 2, 2), ammo);
                    x.satAt = th.unit; x.satLeft = n;
                    Nuke.PlanSalvo(th.unit, ac.NetworkHQ, n, false);
                    Plugin.Decision(ac, $"BOMB SAT: {n} x {agm.WeaponInfo.weaponName} at {th.unit.unitName} (point defence {k}) timed to bomb impact {tSat - tBomb:+0;-0} s");
                    break;
                }
            }
            if (x.satAt == null || now - x.lastShot < 0.4f) return;
            WeaponStation ready = null;
            foreach (WeaponStation w in ac.weaponStations) if (w?.WeaponInfo == agm.WeaponInfo && w.Ammo > 0 && w.Ready()) { ready = w; break; }
            if (ready == null) return;
            var tl = wm.GetTargetList(); tl.Clear(); tl.Add(x.satAt);
            if (x.back == null) x.back = wm.currentWeaponStation;
            x.backAt = now + 1f; x.lastShot = now; x.satLeft--;
            if (wm.currentWeaponStation != ready) wm.SetActiveStation((byte)ready.Number);
            wm.TargetListChanged();
            wm.Fire();
            // the bombing logic gets its own target list back on its next check
        }
    }

    [HarmonyPatch(typeof(AIPilotCombatModes), "FlyToTarget")]
    internal static class AIPilotCombatModes_FlyToTarget_Nuke
    {
        private static bool Prefix(AIPilotCombatModes __instance)
        {
            try
            {
                if (BombSupport.Applies(__instance, out Aircraft bac, out Unit bt, out WeaponInfo bwi))
                {
                    if (Geo.FlatDist(bt.transform.position, bac.transform.position) > 15000f) return true;
                    return !NukeRun.ClearPath(__instance, bac, bt, bwi, false);
                }
                if (!NukeRun.Owns(__instance, out Aircraft ac, out Unit t, out WeaponInfo wi)) return true;
                if (Geo.FlatDist(t.transform.position, ac.transform.position) > 15000f) return true;
                F.SetMode(__instance, F.Bombing);
                return false;
            }
            catch (Exception e) { Plugin.Warn("nuke run entry", e); return true; }
        }
    }

    [HarmonyPatch(typeof(AIPilotCombatModes), "UseBombs")]
    internal static class AIPilotCombatModes_UseBombs_Nuke
    {
        private static bool Prefix(AIPilotCombatModes __instance, bool checkMode)
        {
            try
            {
                if (!checkMode && BombSupport.Applies(__instance, out Aircraft bac, out Unit bt, out WeaponInfo bwi))
                {
                    if (NukeRun.ClearPath(__instance, bac, bt, bwi, false)) return false;
                    BombSupport.SatGuns(__instance, bac, bt, bwi);
                    return true;
                }
                if (!NukeRun.Owns(__instance, out Aircraft ac, out Unit t, out WeaponInfo wi)) return true;
                if (checkMode) { F.controlInputs(__instance).throttle = 1f; F.allowTargetAssessment(__instance) = false; return false; }
                NukeRun.Fly(__instance, ac, t, wi);
                return false;
            }
            catch (Exception e) { Plugin.Warn("nuke run", e); return true; }
        }
    }
}

namespace AIPilotTuning
{
    /// 0.8.62 bomb carriers that can saturate the air defence with the missiles aboard prefer
    /// infrastructure clusters (factories, airfield buildings, bunkers).
    internal static class BombInfra
    {
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Aircraft, float[]> logT = new System.Runtime.CompilerServices.ConditionalWeakTable<Aircraft, float[]>();

        internal static float Weight(Aircraft ac, WeaponInfo wi, Unit u)
        {
            if (!Tune.BombSupportOn.Value || ac == null || wi == null || wi.nuclear || !(wi.bomb || wi.glideBomb) || !(u is Building)) return 1f;
            WeaponStation agm = BombSupport.Missiles(ac);
            if (agm == null) return 1f;
            FactionHQ hq = ac.NetworkHQ;
            if (hq == null || !hq.TryGetKnownPosition(u, out GlobalPosition gp)) return 1f;
            Vector3 p = gp.ToLocalPosition();
            int bld = 0;
            foreach (var kv in hq.trackingDatabase)
            {
                if (!kv.Value.TryGetUnit(out Unit o) || o == null || o.disabled || !(o is Building) || o.NetworkHQ == null || o.NetworkHQ == hq) continue;
                if (Geo.FlatDist(kv.Value.lastKnownPosition.ToLocalPosition(), p) < 800f) bld++;
            }
            bool airfield = false;
            if (u.NetworkHQ != null) foreach (Airbase ab in u.NetworkHQ.GetAirbases()) if (ab != null && ab.center != null && Geo.FlatDist(ab.center.position, p) < 2500f) { airfield = true; break; }
            if (bld < 2 && !airfield) return 1f;
            int sams = 0;
            foreach (Threat th in Memory.Known(hq)) if (!th.fighter && !th.gunAA && th.unit != null && Geo.FlatDist(th.pos, p) < 8000f) sams++;
            int ammo = 0; foreach (WeaponStation w in ac.weaponStations) if (w?.WeaponInfo == agm.WeaponInfo) ammo += w.Ammo;
            if (ammo < 3 * sams || agm.WeaponInfo.targetRequirements.maxRange < 6000f) return 1f;
            float[] lt = logT.GetValue(ac, k => new[] { -100f });
            if (Time.timeSinceLevelLoad - lt[0] > 60f)
            {
                lt[0] = Time.timeSinceLevelLoad;
                Plugin.Decision(ac, $"BOMB INFRA: {u.unitName} is in a cluster of {bld} buildings{(airfield ? " on an airfield" : "")}, {sams} missile air defence within 8 km, {ammo} x {agm.WeaponInfo.weaponName} can saturate it -> x{Tune.BombInfraBonus.Value:F1}");
            }
            return Tune.BombInfraBonus.Value;
        }
    }
}
