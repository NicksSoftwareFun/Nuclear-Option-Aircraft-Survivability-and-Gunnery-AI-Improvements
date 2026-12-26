using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace AIPilotTuning
{
    /// An air defence or fighter our side knows about. Only tracked units: position is the faction's last known
    /// position, never the unit's true position.
    internal struct Threat
    {
        public Unit unit;
        public GlobalPosition gpos;
        public Vector3 pos => gpos.ToLocalPosition();
        public float range;
        public bool live;
        public bool fighter;
        /// Dedicated gun air defence (Anvil, AeroSentry): no missile to beam or flare, only distance beats it.
        public bool gunAA;
    }

    internal static class Memory
    {
        // faction -> unit -> our munitions it shot down (counted only when the faction tracks the shooter)
        internal static readonly Dictionary<FactionHQ, Dictionary<Unit, int>> Intercepts = new Dictionary<FactionHQ, Dictionary<Unit, int>>();
        private static readonly Dictionary<FactionHQ, KeyValuePair<float, List<Threat>>> threatCache = new Dictionary<FactionHQ, KeyValuePair<float, List<Threat>>>();
        private static readonly Dictionary<Unit, KeyValuePair<float, int>> pdCache = new Dictionary<Unit, KeyValuePair<float, int>>();
        private static readonly Dictionary<UnitDefinition, HashSet<WeaponInfo>> selfOnly = new Dictionary<UnitDefinition, HashSet<WeaponInfo>>();
        private static readonly FieldInfo onlyDefensiveField = AccessTools.Field(typeof(Turret), "onlyDefensive");
        private static readonly FieldInfo turretStationsField = AccessTools.Field(typeof(Turret), "weaponStations");

        /// Unit whose AI is evaluating weapons right now, so shared game functions know who is asking.
        internal static Aircraft Analyzer;

        internal static void ClearScene()
        {
            Intercepts.Clear();
            threatCache.Clear();
            pdCache.Clear();
            siteCache.Clear();
            Analyzer = null;
        }

        internal static List<Threat> Known(FactionHQ hq)
        {
            float now = Time.timeSinceLevelLoad;
            if (hq == null) return new List<Threat>();
            if (threatCache.TryGetValue(hq, out var c) && now - c.Key < 1f && now >= c.Key) return c.Value;
            var list = new List<Threat>();
            foreach (var kv in hq.trackingDatabase)
            {
                if (!kv.Value.TryGetUnit(out Unit u) || u == null || u.disabled || u is Missile || u.NetworkHQ == null || u.NetworkHQ == hq) continue;
                if (u.definition == null || (u.definition.roleIdentity.antiAir < 0.3f && !(u is Ship))) continue;
                if (Nuke.ExpectedDead(hq, u)) continue; // 0.8.57: saturation shots in the air, a nuke run is committing // 0.8.29: a Medusa held station inside a Shard's reach
                float range;
                bool fighter = u is Aircraft;
                if (fighter)
                {
                    range = 0f;
                    foreach (WeaponStation ws in u.weaponStations)
                        if (ws != null && OppAam.IsAam(ws.WeaponInfo))
                            range = Mathf.Max(range, ws.WeaponInfo.targetRequirements.maxRange * 0.6f);
                    if (range <= 0f) range = 3000f;
                }
                else
                {
                    range = SiteRange(u);
                    if (range < 500f) continue;
                }
                list.Add(new Threat
                {
                    unit = u,
                    gpos = kv.Value.lastKnownPosition,
                    range = Mathf.Min(range, 60000f),
                    live = hq.IsTargetPositionAccurate(u, 1000f),
                    fighter = fighter,
                    gunAA = !fighter && GunAA(u)
                });
            }
            threatCache[hq] = new KeyValuePair<float, List<Threat>>(now, list);
            return list;
        }

        private static readonly Dictionary<WeaponInfo, bool> irCache = new Dictionary<WeaponInfo, bool>();
        internal static bool IsIR(WeaponInfo wi)
        {
            if (wi == null || !wi.missile) return false;
            if (irCache.TryGetValue(wi, out bool ir)) return ir;
            ir = wi.weaponPrefab != null && wi.weaponPrefab.GetComponentInChildren<IRSeeker>(true) != null;
            irCache[wi] = ir;
            return ir;
        }

        /// Heat-seeking missiles fired from the ground: the listed range is the missile's air-launched figure (the
        /// IRM-S2 on the AFV8 and Linebreaker says 10 km, the AFV8 itself is rated "up to 5 km"), they start from
        /// rest and flares beat them. Count them out to 6 km; guns and radar missiles at their full range.
        internal const float IrSamRing = 6000f;
        /// IFVs, APCs, tanks: guns built for ground targets that can still hit a low, close aircraft. Not air
        /// defence to plan around or egress from beyond this distance.
        internal const float MinorAaRing = 2000f;
        internal static bool GunAA(Unit u)
        {
            if (u.definition == null || u.definition.roleIdentity.antiAir < 0.5f) return false;
            bool gun = false;
            foreach (WeaponStation ws in u.weaponStations)
            {
                WeaponInfo wi = ws?.WeaponInfo;
                if (wi == null || wi.effectiveness.antiAir == 0f) continue;
                if (wi.missile) return false;
                if (wi.gun) gun = true;
            }
            return gun;
        }

        /// 0.8.40: a SAM site's radar or fire-control vehicle (HLT Radar Truck, Truck2-FC) carries no long-range weapon of
        /// its own, so it was rated by its own guns (5 km) while it guided 50 km StratoLance R9 shots. A unit with a radar
        /// takes the reach of the anti-air launchers of its faction within SiteRadius of it.
        internal const float SiteRadius = 3000f;
        private static readonly Dictionary<Unit, KeyValuePair<float, float>> siteCache = new Dictionary<Unit, KeyValuePair<float, float>>();
        internal static float SiteRange(Unit u)
        {
            float own = SurfaceRange(u);
            // 0.8.64: a ship is listed with its own weapons; a Shard next to a destroyer showed the destroyer's 50 km reach
            if (u == null || u is Ship || !(u.radar is Radar) || u.NetworkHQ == null) return own;
            float now = Time.timeSinceLevelLoad;
            if (siteCache.TryGetValue(u, out var c) && now - c.Key < 5f && now >= c.Key) return Mathf.Max(own, c.Value);
            float best = 0f;
            Vector3 p = u.transform.position;
            foreach (Unit o in UnitRegistry.allUnits)
            {
                if (o == null || o == u || o.disabled || o is Aircraft || o is Missile || o.NetworkHQ != u.NetworkHQ) continue;
                if ((o.transform.position - p).sqrMagnitude > SiteRadius * SiteRadius) continue;
                float r = SurfaceRange(o);
                if (r > best) best = r;
            }
            siteCache[u] = new KeyValuePair<float, float>(now, best);
            return Mathf.Max(own, best);
        }

        internal static float SurfaceRange(Unit u)
        {
            float r = 0f;
            bool dedicated = u.definition != null && u.definition.roleIdentity.antiAir >= 0.5f;
            foreach (WeaponStation ws in u.weaponStations)
            {
                WeaponInfo wi = ws?.WeaponInfo;
                if (wi == null || wi.effectiveness.antiAir == 0f) continue;
                if (wi.effectiveness.antiAir >= 0.5f) dedicated = true;
                float wr = wi.targetRequirements.maxRange;
                if (IsIR(wi)) wr = Mathf.Min(wr, IrSamRing);
                r = Mathf.Max(r, wr);
            }
            return dedicated ? r : Mathf.Min(r, MinorAaRing);
        }

        internal static float Priority(FactionHQ hq, Unit u)
        {
            if (hq == null || u == null || !Intercepts.TryGetValue(hq, out var d) || !d.TryGetValue(u, out int n)) return 1f;
            return n >= 2 ? 1f + 2f * Mathf.Min(n, 4) : 1f;
        }

        private static HashSet<WeaponInfo> SelfOnly(Unit u)
        {
            if (selfOnly.TryGetValue(u.definition, out var set)) return set;
            set = new HashSet<WeaponInfo>();
            foreach (Turret t in u.GetComponentsInChildren<Turret>(true))
            {
                if (onlyDefensiveField == null || !(bool)onlyDefensiveField.GetValue(t)) continue;
                if (turretStationsField?.GetValue(t) is WeaponStation[] stations)
                    foreach (WeaponStation ws in stations)
                        if (ws?.WeaponInfo != null) set.Add(ws.WeaponInfo);
            }
            selfOnly[u.definition] = set;
            return set;
        }

        /// Extra munitions needed to get through gun or laser point defence the faction knows is around a surface target
        /// (expected intercepts during the run-in, plus one). Self-protection systems such as tank APS lasers don't count.
        private struct PdChannel { public bool laser; public float R, rate, burnNeeded; }
        private static readonly Dictionary<UnitDefinition, List<PdChannel>> pdChannels = new Dictionary<UnitDefinition, List<PdChannel>>();
        private static readonly System.Reflection.FieldInfo gunFireRate = AccessTools.Field(typeof(Gun), "fireRate");
        private static readonly System.Reflection.FieldInfo laserPower = AccessTools.Field(typeof(Laser), "power");

        /// Gun and laser channels that can shoot down munitions. Ground vehicles carry them on turrets, which are not in
        /// Unit.weaponStations, so read the Gun/Laser components directly (same model as the offline sim).
        private static List<PdChannel> Channels(Unit u)
        {
            if (u.definition != null && pdChannels.TryGetValue(u.definition, out var list)) return list;
            list = new List<PdChannel>();
            HashSet<WeaponInfo> so = SelfOnly(u);
            foreach (Weapon w in u.GetComponentsInChildren<Weapon>(true))
            {
                WeaponInfo wi = w.info;
                if (wi == null || so.Contains(wi)) continue;
                float am = wi.effectiveness.antiMissile;
                float R = wi.targetRequirements.maxRange;
                if (w is Laser)
                {
                    float power = laserPower != null ? (float)laserPower.GetValue(w) : 80f;
                    list.Add(new PdChannel { laser = true, R = R, burnNeeded = 240f / Mathf.Max(power, 1f) * 0.15f / Mathf.Max(am, 0.05f) });
                }
                else if (w is Gun && am >= 0.3f && R <= 10000f)
                {
                    float fr = gunFireRate != null ? (float)gunFireRate.GetValue(w) : 600f;
                    list.Add(new PdChannel { laser = false, R = R, rate = am * 0.5f * Mathf.Sqrt(Mathf.Min(1f, fr / 600f)) });
                }
            }
            if (u.definition != null) pdChannels[u.definition] = list;
            return list;
        }

        /// Extra munitions needed to get through gun or laser point defence the faction knows is around a surface target:
        /// expected intercepts by every known channel during the munition's run through its reach, plus one.
        internal static bool HasPointDefence(Unit u) => u != null && Channels(u).Count > 0;

        internal static int PointDefenceExtra(FactionHQ hq, Unit target, float munitionSpeed)
        {
            if (hq == null || target == null || target is Aircraft || target.radarAlt > 10f) return 0;
            float now = Time.timeSinceLevelLoad;
            if (pdCache.TryGetValue(target, out var c) && now - c.Key < 2f && now >= c.Key) return c.Value;
            if (!hq.TryGetKnownPosition(target, out GlobalPosition tg)) return 0;
            Vector3 tp = tg.ToLocalPosition();
            float v = Mathf.Max(munitionSpeed, 150f);
            float k = 0f;
            foreach (var kv in hq.trackingDatabase)
            {
                if (!kv.Value.TryGetUnit(out Unit u) || u == null || u.disabled || u is Aircraft || u is Missile || u.NetworkHQ == null || u.NetworkHQ == hq) continue;
                float d = Vector3.Distance(kv.Value.lastKnownPosition.ToLocalPosition(), tp);
                if (d > 10000f) continue;
                foreach (PdChannel ch in Channels(u))
                {
                    if (d > ch.R) continue;
                    float T = ch.R / (3f * v);
                    k += ch.laser ? T / ch.burnNeeded : ch.rate * T;
                }
            }
            int extra = Mathf.RoundToInt(k) + (k >= 1f ? 1 : 0);
            pdCache[target] = new KeyValuePair<float, int>(now, extra);
            return extra;
        }

        internal static bool BombOnly(Aircraft ac)
        {
            bool any = false;
            foreach (WeaponStation ws in ac.weaponStations)
            {
                WeaponInfo wi = ws?.WeaponInfo;
                if (wi == null || ws.Ammo <= 0 || wi.jammer || wi.cargo || wi.troops || wi.mountedUnit) continue;
                // gun pods and the Brawler cannon are a real attack weapon, not a reason for bomb caution
                if (wi.gun) { if (Guns.Dedicated(ac, ws)) return false; continue; }
                if (!(wi.bomb || wi.glideBomb)) return false;
                any = true;
            }
            return any;
        }

        /// an air-to-air drone store (Q-4D (A2A): antiSurface 1 and antiAir 1 in game data) is not a ground store.
        internal static bool AirToAirOnly(WeaponInfo wi) => wi.effectiveness.antiAir > 0f && wi.weaponName != null && wi.weaponName.Contains("(A2A)");

        internal static int MunitionsLeft(Aircraft ac)
        {
            int n = 0;
            foreach (WeaponStation ws in ac.weaponStations)
                if (ws?.WeaponInfo != null && !ws.WeaponInfo.gun && !ws.WeaponInfo.jammer && ws.WeaponInfo.effectiveness.antiSurface > 0f && !Brain.IsScanner(ws.WeaponInfo) && !AirToAirOnly(ws.WeaponInfo)) n += ws.Ammo;
            return n;
        }

        /// Rounds left in guns that are worth a strafing pass on ground targets.
        internal static int GunRoundsLeft(Aircraft ac, out WeaponInfo best)
        {
            int n = 0;
            best = null;
            foreach (WeaponStation ws in ac.weaponStations)
            {
                WeaponInfo wi = ws?.WeaponInfo;
                if (wi == null || !wi.gun || ws.Ammo <= 0 || wi.effectiveness.antiSurface < 0.15f) continue;
                n += ws.Ammo;
                if (best == null || wi.effectiveness.antiSurface > best.effectiveness.antiSurface) best = wi;
            }
            return n;
        }

        internal static bool HasAirToAir(Aircraft ac)
        {
            foreach (WeaponStation ws in ac.weaponStations)
                if (ws != null && ws.Ammo > 0 && OppAam.IsAam(ws.WeaponInfo)) return true;
            return false;
        }
    }

    // A unit that keeps shooting down a faction's munitions becomes a priority target for that faction.
    [HarmonyPatch(typeof(Missile), nameof(Missile.TakeDamage))]
    internal static class Missile_TakeDamage
    {
        private static readonly AccessTools.FieldRef<Missile, float> hitpoints = AccessTools.FieldRefAccess<Missile, float>("hitpoints");
        private static readonly HashSet<Unit> shipLogged = new HashSet<Unit>();

        private static void Prefix(Missile __instance, out bool __state) => __state = !__instance.disabled && hitpoints(__instance) > 0f;

        private static void Postfix(Missile __instance, PersistentID dealerID, bool __state)
        {
            try
            {
                if (!__state || hitpoints(__instance) > 0f || !Plugin.Enabled.Value || !Plugin.IsHost) return;
                FactionHQ hq = __instance.NetworkHQ;
                if (hq == null || !UnitRegistry.TryGetUnit(dealerID, out Unit dealer) || dealer == null || dealer == __instance || dealer.NetworkHQ == hq) return;
                if (hq.GetTrackingData(dealer.persistentID) == null) return;
                // ships intercept munitions as a matter of course (CIWS, naval guns): never a reason to raise their priority
                if (dealer is Ship)
                {
                    if (!shipLogged.Contains(dealer)) { shipLogged.Add(dealer); Plugin.Decision(__instance.owner, $"SHIP INTERCEPT: {dealer.unitName} shot down our {__instance.GetWeaponInfo()?.weaponName ?? "munition"} -> ignored for targeting"); }
                    return;
                }
                if (!Memory.Intercepts.TryGetValue(hq, out var d)) Memory.Intercepts[hq] = d = new Dictionary<Unit, int>();
                d.TryGetValue(dealer, out int n);
                d[dealer] = ++n;
                if (n == 2) Plugin.Decision(__instance.owner, $"{dealer.unitName} has shot down {n} of our munitions -> priority target for our side");
            }
            catch (Exception e) { Plugin.Warn("intercept memory", e); }
        }
    }

    // Saturation: more munitions against targets behind point defence. One anti-radiation missile per emitter.
    [HarmonyPatch(typeof(WeaponInfo), nameof(WeaponInfo.CalcAttacksNeeded))]
    internal static class WeaponInfo_CalcAttacksNeeded
    {
        private static void Postfix(WeaponInfo __instance, Unit target, ref float __result)
        {
            Aircraft ac = Memory.Analyzer;
            if (ac == null || target == null || !Plugin.Active(ac)) return;
            try
            {
                if (__instance.gun || (__instance.bomb && !__instance.glideBomb)) return;
                int extra = Memory.PointDefenceExtra(ac.NetworkHQ, target, __instance.GetMaxSpeed());
                if (__instance.targetRequirements.minRadar > 0f && extra <= 0) __result = Mathf.Min(__result, 1f);
                __result += extra;
            }
            catch (Exception e) { Plugin.Warn("CalcAttacksNeeded", e); }
        }
    }

    // AGM-48s thrown at ships got their carriers killed 12-15 km out (Shard RAM-45 reach 15 km,
    // AGM-48 8-10 km). Ships are for weapons that reach them from outside their missiles (AGM-99 and other standoff
    // weapons) or that kill their radar (ARAD): those score up, a weapon the ship out-ranges scores well down.
    internal static class ShipTargeting
    {
        private static readonly AccessTools.FieldRef<GroundVehicle, bool> gvMobile = AccessTools.FieldRefAccess<GroundVehicle, bool>("mobile");

        internal static bool AntiShip(WeaponInfo wi) => wi != null && wi.missile && wi.targetRequirements.maxAltitude > 0f && wi.targetRequirements.maxAltitude <= 60f
                            && wi.targetRequirements.maxRange >= 50000f && wi.effectiveness.antiRadar < 0.5f;

        internal static float Weight(WeaponInfo wi, Unit u)
        {
            if (wi == null || wi.gun || wi.jammer) return 1f;
            // anti-ship missiles (AGM-99: sea-skimmer, 100 km, target below 50 m): ships only. 0.8.29: a Medusa fired
            // its AGM-99s at a Boltstrike.
            bool antiShip = wi.missile && wi.targetRequirements.maxAltitude > 0f && wi.targetRequirements.maxAltitude <= 60f
                            && wi.targetRequirements.maxRange >= 50000f && wi.effectiveness.antiRadar < 0.5f;
            // AGM-99s are for ships, buildings and static air defences (emplacements that cannot
            // drive off, so a long flight time still finds them); not for mobile vehicles like the Boltstrike.
            if (u is Building) return 1f;
            if (u is GroundVehicle gv && !gvMobile(gv) && u.definition != null && u.definition.roleIdentity.antiAir >= 0.3f) return 1f;
            if (!(u is Ship)) return antiShip ? 0.02f : 1f;
            float shipReach = Memory.SurfaceRange(u);
            if (shipReach <= 0f) return 1f;
            if (wi.effectiveness.antiRadar >= 0.5f) return 3f;
            float reach = wi.targetRequirements.maxRange;
            if (reach >= shipReach * 0.95f) return 3f;
            // 0.8.64 a mixed-load strike aircraft whose weapon the ship outranges works the land targets
            return 0.02f;
        }
    }

    // a Brawler with 4 heavy bombs hunted a Boltstrike across the map over factories it could
    // have levelled. Heavy bombs (GBM/PAB-500 class, Augers) belong on structures: factories, munition stores, hangars.
    // A building scores up with a bomb, more the closer it is; a radar SAM scores well down for a bomb-only pass.
    internal static class BombTargeting
    {
        internal static float Weight(Aircraft ac, WeaponInfo wi, Unit u)
        {
            if (wi == null || !wi.bomb || u == null) return 1f;
            if (u is Building)
            {
                float d = Vector3.Distance(ac.transform.position, u.transform.position);
                return d < 5000f ? 8f : d < 10000f ? 4f : d < 25000f ? 2.5f : 1.5f; // right below us beats even a hunted SAM (x6)
            }
            if (BombSead.Ok(ac, wi, u)) return 2f;
            if (Memory.SurfaceRange(u) > Memory.MinorAaRing) return 0.3f;
            return 1f;
        }
    }

    /// 0.8.67 Revokers with GPO-500s never went for the R9 Stratolance that later killed 9 aircraft.
    /// A fast jet with free-fall bombs may attack a long-range radar SAM through a low approach that terrain hides from it,
    /// when the SAM is quiet (not radiating) or our side has been losing aircraft around it. Other threats on the way still
    /// count (the release point must be outside every other known ring), so the outer layer still goes first.
    internal static class BombSead
    {
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Aircraft, float[]> logT = new System.Runtime.CompilerServices.ConditionalWeakTable<Aircraft, float[]>();

        internal static bool Ok(Aircraft ac, WeaponInfo wi, Unit u)
        {
            if (ac == null || wi == null || !wi.bomb || wi.glideBomb || wi.nuclear || u == null || u.disabled || u is Ship || u is Aircraft || u is Missile) return false;
            if (ac.skill < 1f || Water.Light(ac) || u.definition == null || u.definition.roleIdentity.antiAir < 0.3f) return false;
            float reach = Memory.SurfaceRange(u);
            if (reach < 15000f) return false;
            FactionHQ hq = ac.NetworkHQ;
            if (hq == null || !hq.TryGetKnownPosition(u, out GlobalPosition g)) return false;
            Vector3 p = g.ToLocalPosition();
            bool quiet = !u.HasRadarEmission();
            bool losses = false;
            for (int k = 0; k < 8 && !losses; k++)
            {
                float a = k * Mathf.PI / 4f;
                foreach (float f in new[] { 0.25f, 0.5f })
                    if (Heat.Hot(hq, p + new Vector3(Mathf.Sin(a), 0f, Mathf.Cos(a)) * reach * f)) { losses = true; break; }
            }
            Brain b = Brain.Of(ac);
            bool hunted = b != null && b.huntSite == u;
            if (!quiet && !losses && !hunted) return false;
            float[] lt = logT.GetValue(ac, x => new[] { -100f });
            if (Time.timeSinceLevelLoad - lt[0] > 60f)
            {
                lt[0] = Time.timeSinceLevelLoad;
                Plugin.Decision(ac, $"BOMB SEAD: {u.unitName} (reach {reach / 1000f:F0} km) is a target for our {wi.weaponName}: {(quiet ? "quiet, not radiating" : losses ? "our side is losing aircraft around it" : "it keeps shooting at us")} -> low approach hidden by terrain, bomb it");
            }
            return true;
        }
    }

    // Target priority: units that keep intercepting our munitions, and the air defence this pilot must deal with.
    [HarmonyPatch(typeof(CombatAI), nameof(CombatAI.AnalyzeTarget))]
    internal static class CombatAI_AnalyzeTarget
    {
        private static void Postfix(WeaponStation weaponStation, Unit analyzer, TrackingInfo trackingInfo, ref OpportunityThreat __result)
        {
            if (!(analyzer is Aircraft ac) || !Plugin.Active(ac) || __result.opportunity <= 0f) return;
            // Eyeball Mk.II style scouts are launched blind on a bearing, never at a target
            if (Brain.IsScanner(weaponStation?.WeaponInfo)) { __result = new OpportunityThreat(0f, __result.threat); return; }
            // 1.0: the laser belongs to its crew station (LaserDefence); the pilot never picks it or flies at its target
            if (LaserDefence.CrewOwned(ac, weaponStation)) { __result = new OpportunityThreat(0f, __result.threat); return; }
            if (!trackingInfo.TryGetUnit(out Unit u) || u == null) return;
            if (Nuke.Gate(ac, weaponStation, u, ref __result)) return;
            float p = Memory.Priority(ac.NetworkHQ, u);
            Brain b = Brain.Of(ac);
            if (b != null && b.huntSite == u) p *= 6f;
            if (b != null && b.Skipped(u)) p *= 0.02f;
            p *= HeloBrain.EscortWeight(ac, trackingInfo);
            p *= Guns.Weight(ac, weaponStation, u);
            p *= ShipTargeting.Weight(weaponStation?.WeaponInfo, u);
            p *= HeloShips.Weight(ac, weaponStation?.WeaponInfo, u);
            p *= BombTargeting.Weight(ac, weaponStation?.WeaponInfo, u);
            // the site that just fired at us and that we can reach: shoot back (overrides the escort radius)
            if ((b != null && b.shootBackTarget == u && Time.timeSinceLevelLoad < b.shootBackUntil) || HeloBrain.IsShooter(ac, u)) p = Mathf.Max(p, 1f) * 6f;
            p *= Bases.Weight(ac, weaponStation?.WeaponInfo, u);
            p *= BombInfra.Weight(ac, weaponStation?.WeaponInfo, u);
            p *= Water.Weight(ac, weaponStation?.WeaponInfo, u, __result.opportunity * p);
            if (p != 1f) __result = new OpportunityThreat(__result.opportunity * p, __result.threat);
        }
    }
}
