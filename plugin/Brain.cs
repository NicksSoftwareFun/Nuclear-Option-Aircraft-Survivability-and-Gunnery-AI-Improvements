using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace AIPilotTuning
{
    /// Extra attack modes layered over the stock AI. While one is active the stock attack-mode logic is skipped;
    /// stock missile evasion always keeps running on top.
    internal enum TMode { None, Egress, Reposition, PopUp, StandoffHold, Home, Seek, Recon, Crank, LineUp }

    internal class ReleaseOption
    {
        public WeaponStation st;
        public bool ideal;
        public float opp;
    }

    internal partial class Brain
    {
        private static readonly ConditionalWeakTable<AIPilotCombatModes, Brain> table = new ConditionalWeakTable<AIPilotCombatModes, Brain>();
        private static readonly ConditionalWeakTable<Aircraft, Brain> byAircraft = new ConditionalWeakTable<Aircraft, Brain>();

        internal readonly AIPilotCombatModes s;
        internal Aircraft ac;
        internal Node node;
        private float nodeCheck = -100f;

        internal TMode mode;
        private float modeSince;

        // threat picture of this pilot
        private readonly HashSet<Unit> seen = new HashSet<Unit>();
        private readonly Dictionary<Unit, KeyValuePair<int, float>> nuisance = new Dictionary<Unit, KeyValuePair<int, float>>();
        internal readonly Dictionary<Unit, KeyValuePair<Vector3, float>> rwr = new Dictionary<Unit, KeyValuePair<Vector3, float>>(); // emitter -> (flat bearing dir, time)
        internal Unit huntSite;
        private float decisionCooldown;
        private float lastAvoidLog = -100f;

        // egress / re-plan
        private float egressUntil;
        private int replans;
        private Unit planTarget;
        private WeaponStation planStation;
        // stored as global positions: the game shifts its floating origin, local Vector3s go stale
        private GlobalPosition attackPointG;
        private Vector3 attackPoint { get => attackPointG.ToLocalPosition(); set => attackPointG = value.ToGlobalPosition(); }
        private float attackHeight;
        private bool plannedPopup;
        private bool planDirect;
        private float planR0;
        private float attackStartAt = -100f;
        private float repositionDeadline;

        // pop-up
        private float popupUntil;
        private WeaponStation popupStation;

        // multi-target pass
        private readonly HashSet<Unit> passDone = new HashSet<Unit>();
        private float passUntil;

        // salvo fired by this layer
        private int salvoLeft;
        private WeaponStation salvoStation;
        private Unit salvoTarget;
        private float salvoGap, salvoLast, salvoStart;
        private bool salvoDegraded, egressAfterSalvo;
        // laser shot: 0 none, 1 ordered but not yet off the rail, 2 in flight (guiding)
        private int laserState;
        private float laserOrderedAt = -100f;
        internal bool LaserBusy => laserState != 0;

        // standoff
        private GlobalPosition holdPointG;
        private Vector3 holdPoint { get => holdPointG.ToLocalPosition(); set => holdPointG = value.ToGlobalPosition(); }
        private float holdUntil;
        private float lastLaunch = -100f;
        private bool launchedSinceCheck;
        private WeaponStation lastLaunchStation;

        // seek a hunted site down its radar bearing
        private Vector3 seekDir;
        private float seekUntil;

        // home
        private float homeSince;

        // logging
        internal int lastStockMode = -1;
        internal int lastEvade;
        internal bool lastCm;
        private float noTargetLog = -100f;
        private float standoffGuardAt = -100f;
        private float staleSince = -1f;
        private GlobalPosition planTargetPosG;
        private Vector3 planTargetPos { get => planTargetPosG.ToLocalPosition(); set => planTargetPosG = value.ToGlobalPosition(); }

        private Brain(AIPilotCombatModes s, Aircraft ac)
        {
            this.s = s;
            this.ac = ac;
        }

        internal static Brain Get(AIPilotCombatModes s)
        {
            if (s == null) return null;
            Aircraft ac = F.aircraft(s);
            if (ac == null) return null;
            if (!table.TryGetValue(s, out Brain b))
            {
                b = new Brain(s, ac);
                table.Add(s, b);
                byAircraft.Remove(ac);
                byAircraft.Add(ac, b);
            }
            b.ac = ac;
            return b;
        }

        internal static Brain Of(Aircraft ac)
        {
            return ac != null && byAircraft.TryGetValue(ac, out Brain b) ? b : null;
        }

        private float Now => Time.timeSinceLevelLoad;
        private FactionHQ HQ => ac.NetworkHQ;
        private AircraftParameters P => F.aircraftParameters(s) ?? ac.definition.aircraftParameters;
        private float MinAlt => P != null ? P.minimumRadarAlt : 50f;

        internal void RefreshNode()
        {
            if (node != null && Now - nodeCheck < 5f && Now >= nodeCheck) return;
            nodeCheck = Now;
            bool bomb = Memory.BombOnly(ac);
            Node n = Node.For(ac.skill, bomb);
            if (node == null || node.Label != n.Label)
                Plugin.Decision(ac, $"Behaviour: {n.Label}" + (bomb ? " (bomb-only loadout: wider SAM margins, break on radar lock, no pop-ups)" : ""));
            node = n;
        }

        internal void SetMode(TMode m, string why)
        {
            if (mode == m) return;
            mode = m;
            modeSince = Now;
            if (why != null) Plugin.Decision(ac, why);
        }

        // targets this pilot gave up on (no workable release point): skipped by targeting for a while
        internal readonly Dictionary<Unit, float> skipUntil = new Dictionary<Unit, float>();
        private int giveUps;

        internal bool Skipped(Unit u) => u != null && skipUntil.TryGetValue(u, out float t) && Now < t;

        /// The re-plan budget is per target: when it runs out, drop that target (and anything it covers) for
        /// 3 minutes and go after other targets or the objective. Only go home after giving up on several in a row.
        private float lastGiveUp = -100f, gunPhaseAt = -100f;
        private void GiveUp(string why, bool everything = false)
        {
            var dropped = new List<string>();
            if (everything)
            {
                foreach (Unit c in Candidates()) { skipUntil[c] = Now + 180f; dropped.Add(c.unitName); }
            }
            else
            {
                Unit t = planTarget != null && !planTarget.disabled ? planTarget : F.currentTarget(s);
                if (t != null) { skipUntil[t] = Now + 180f; dropped.Add(t.unitName); }
            }
            replans = 0;
            // one give-up per re-plan cycle: repeated calls within seconds are the same failure, not new targets
            if (Now - lastGiveUp > 10f) giveUps++;
            lastGiveUp = Now;
            // missiles and bombs gone but guns loaded: strafe what isn't covered by real air defence before going home
            if (Memory.MunitionsLeft(ac) <= 0 && Guns.DedicatedRoundsLeft(ac, out WeaponInfo gw) > 0 && Now - gunPhaseAt > 60f)
            {
                gunPhaseAt = Now;
                giveUps = 0;
                Resume($"{why}; missiles and bombs gone, {gw.weaponName} still loaded -> GUN RUNS on targets away from dedicated air defence");
                return;
            }
            if (giveUps > 2 || Memory.MunitionsLeft(ac) <= 0)
            {
                // balance: never fly home with full racks just because the targets in view are covered. Search
                // elsewhere first (armed recon); home only when out of munitions or the search finds nothing.
                if (Memory.MunitionsLeft(ac) > 0 && Now - reconEndAt > 20f)
                {
                    int g = giveUps;
                    giveUps = 0;
                    Plugin.Decision(ac, $"{why}; gave up on {g} targets in a row without a release -> not going home with weapons left, search for something we can attack");
                    SetMode(TMode.None, null);
                    if (TryStartRecon()) return;
                    giveUps = g;
                }
                GoHome($"{why}; gave up on {giveUps} targets in a row without a release");
                return;
            }
            Resume($"{why} -> skip {(dropped.Count == 0 ? "it" : string.Join(", ", dropped.Distinct()))} for 3 min, look for other targets or the objective");
        }

        private void Resume(string why)
        {
            SetMode(TMode.None, why);
            F.allowTargetAssessment(s) = true;
            F.SetMode(s, F.NoTarget);
            F.Assess(s);
        }

        // ------------------------------------------------------------------ threat helpers
        internal List<Threat> Threats => Memory.Known(HQ);

        private Vector3 Me => ac.transform.position;

        private bool TrackedPos(Unit u, out Vector3 pos)
        {
            pos = Vector3.zero;
            if (u == null || HQ == null || !HQ.TryGetKnownPosition(u, out GlobalPosition g)) return false;
            pos = g.ToLocalPosition();
            return true;
        }

        private float ThreatRange(Unit u)
        {
            foreach (Threat t in Threats) if (t.unit == u) return t.range;
            return u == null ? 0f : u is Aircraft ? u.GetMaxRangeAntiAir() : Memory.SurfaceRange(u);
        }

        /// A known threat that could engage point p: inside its range and with terrain line of sight to it.
        private Unit InEnvelope(Vector3 p, float margin, Unit ignore = null, Unit ignoreSite = null, bool masking = true)
        {
            foreach (Threat t in Threats)
            {
                if (t.fighter || t.unit == ignore) continue;
                if (ignoreSite != null && TrackedPos(ignoreSite, out Vector3 sp) && Geo.FlatDist(t.pos, sp) < 1500f) continue;
                if (Jamming.Suppressed(ac, node, t.unit, p)) continue;
                if (Geo.FlatDist(t.pos, p) >= t.range * margin) continue;
                if (!masking) return t.unit;
                Vector3 tp = t.pos;
                tp.y = Geo.Ground(tp) + 10f;
                if (Geo.Los(tp, p)) return t.unit;
            }
            return null;
        }

        private int Exposure(Vector3 p, Unit ignore)
        {
            int n = 0;
            foreach (Threat t in Threats)
            {
                if (t.fighter || t.unit == ignore || Geo.FlatDist(t.pos, p) >= t.range) continue;
                Vector3 tp = t.pos;
                tp.y = Geo.Ground(tp) + 10f;
                if (Geo.Los(tp, p)) n++;
            }
            return n;
        }

        private Unit ClosestThreat()
        {
            Unit best = null;
            float bd = float.MaxValue;
            foreach (Threat t in Threats)
            {
                float d = Vector3.Distance(t.pos, Me);
                if (d < bd) { bd = d; best = t.unit; }
            }
            return best;
        }

        private bool AnyThreatNear(float factor)
        {
            foreach (Threat t in Threats)
                if (Geo.FlatDist(t.pos, Me) < t.range * factor) return true;
            return false;
        }

        private Unit SiteKey(Unit u)
        {
            if (u == null) return null;
            if (!TrackedPos(u, out Vector3 up)) return u;
            foreach (Threat t in Threats)
                if (!t.fighter && t.range > 8000f && Geo.FlatDist(t.pos, up) < 1500f) return t.unit;
            return u;
        }

        internal void Harass(Unit u, string why)
        {
            if (u == null || u is Aircraft || node == null) return;
            Unit k = SiteKey(u);
            nuisance.TryGetValue(k, out var last);
            if (Now - last.Value < 8f && Now >= last.Value) return;
            int n = last.Key + 1;
            nuisance[k] = new KeyValuePair<int, float>(n, Now);
            if (node.nuisanceAfter > 0 && n == node.nuisanceAfter && Memory.MunitionsLeft(ac) > 0)
            {
                huntSite = k;
                Plugin.Decision(ac, $"HUNT: {k.unitName} has harassed us {n} times ({why}) -> it is now our priority target");
                if (HQ.IsTargetPositionAccurate(k, 1000f))
                {
                    if (mode == TMode.None || mode == TMode.Seek) { SetMode(TMode.None, null); F.allowTargetAssessment(s) = true; F.Assess(s); }
                }
                else StartSeek(k);
            }
        }

        private bool IsNuisance(Unit u)
        {
            if (node == null || node.nuisanceAfter <= 0 || u == null) return false;
            return nuisance.TryGetValue(SiteKey(u), out var v) && v.Key >= node.nuisanceAfter;
        }

        // ------------------------------------------------------------------ 1 s tick (before the stock mode check)
        /// Returns true when this layer handled the mode check and the stock one must be skipped.
        internal bool Tick1s()
        {
            RefreshNode();
            if (huntSite != null && huntSite.disabled) { Plugin.Decision(ac, $"{huntSite.unitName} destroyed, hunt over"); huntSite = null; }
            // threats newly known to our side
            foreach (Threat t in Threats)
            {
                if (!t.live || seen.Contains(t.unit)) continue;
                seen.Add(t.unit);
                float d = Vector3.Distance(t.pos, Me);
                if (d < t.range * 1.5f)
                {
                    Plugin.Decision(ac, $"New threat {t.unit.unitName} known to our side, {d / 1000f:F1} km, its range {t.range / 1000f:F0} km");
                    React(t.unit, d, "spotted");
                }
            }
            if (mode == TMode.None) return false;
            switch (mode)
            {
                case TMode.Egress: CheckEgress(); break;
                case TMode.Reposition: CheckReposition(); break;
                case TMode.PopUp: CheckPopUp(); break;
                case TMode.StandoffHold: CheckStandoffHold(); break;
                case TMode.Home: CheckHome(); break;
                case TMode.Seek: CheckSeek(); break;
                case TMode.Recon: CheckRecon(); break;
                case TMode.Crank: CheckCrank(); break;
                case TMode.LineUp: CheckLineUp(); break;
            }
            return mode != TMode.None;
        }

        /// Every physics frame while a layer mode is active (instead of the stock attack-mode run).
        private float groundLog = -100f;

        /// Every plugin mode: if the flight path reaches the minimum height within 4 s, hold height and follow terrain.
        private void GroundGuard()
        {
            if (ac.rb == null) return;
            float vy = ac.rb.linearVelocity.y;
            if (vy >= -5f || ac.radarAlt + vy * 4f > MinAlt * 0.6f) return;
            F.targetHeight(s) = Mathf.Max(F.targetHeight(s), MinAlt + 60f);
            F.followTerrain(s) = true;
            if (Now - groundLog > 10f) { groundLog = Now; Plugin.Decision(ac, $"GROUND: sinking {-vy:F0} m/s at {ac.radarAlt:F0} m above ground in {mode} -> pull up, follow terrain"); }
        }

        internal void RunMode()
        {
            RunModeSteer();
            GroundGuard();
        }

        private void RunModeSteer()
        {
            Vector3 dir;
            switch (mode)
            {
                case TMode.Egress: dir = EgressDir(); break;
                case TMode.Reposition: dir = RouteDir(attackPoint); break;
                case TMode.Home:
                    Airbase ab = F.nearestAirbase(s);
                    dir = ab != null ? RouteDir(ab.center.position) : EgressDir();
                    break;
                case TMode.StandoffHold: dir = HoldDir(); break;
                case TMode.Seek: dir = seekDir; break;
                case TMode.Crank: dir = CrankDir(); break;
                case TMode.LineUp: dir = lineUpTarget != null && TrackedPos(lineUpTarget, out Vector3 lp) ? Geo.Flat(lp - Me).normalized : Geo.Flat(ac.transform.forward).normalized; break;
                case TMode.Recon: RunRecon(); return;
                case TMode.PopUp: RunPopUp(); return;
                default: return;
            }
            F.destination(s) = (Me + dir * 3000f).ToGlobalPosition();
        }

        private Vector3 routeCache;
        private float routeCacheT = -100f;

        private Vector3 EgressDir()
        {
            if (Now - routeCacheT < 0.5f && Now >= routeCacheT) return routeCache;
            routeCacheT = Now;
            Vector3 v = Vector3.zero;
            foreach (Threat t in Threats)
            {
                Vector3 d = Geo.Flat(Me - t.pos);
                float m = d.magnitude;
                if (m < t.range * 1.3f)
                    v += d / Mathf.Max(m, 1f) * (1.5f - m / (t.range * 1.3f)) * (1f + t.unit.definition.roleIdentity.antiAir);
            }
            Airbase ab = F.nearestAirbase(s);
            Vector3 home = ab != null ? Geo.Flat(ab.center.position - Me).normalized : Geo.Flat(ac.transform.forward).normalized;
            v = v.sqrMagnitude > 1e-6f ? v.normalized : home;
            // a radar tracking us right now: put it on the beam (no doppler boost) rather than running straight away
            foreach (var kv in rwr)
            {
                if (kv.Key == null || kv.Key.disabled || Now - kv.Value.Value > 6f || kv.Key is Aircraft) continue;
                Vector3 to = kv.Value.Key;
                Vector3 beam = Geo.Beam(to, home + v);
                routeCache = (beam - to * 0.25f).normalized;
                return routeCache;
            }
            routeCache = (v + home * 0.35f).normalized;
            return routeCache;
        }

        /// Heading toward goal that keeps the next few km out of known covered zones (in range + line of sight).
        private Vector3 RouteDir(Vector3 goal)
        {
            if (Now - routeCacheT < 0.5f && Now >= routeCacheT) return routeCache;
            Vector3 d0 = Geo.Flat(goal - Me);
            float dist = d0.magnitude;
            d0 = dist > 1f ? d0 / dist : Geo.Flat(ac.transform.forward).normalized;
            float baseA = Mathf.Atan2(d0.x, d0.z);
            float h = MinAlt + 40f;
            int[] offs = { 0, 15, -15, 30, -30, 45, -45, 60, -60, 80, -80, 100, -100, 130, -130 };
            foreach (int off in offs)
            {
                float a = baseA + off * Mathf.Deg2Rad;
                Vector3 d = new Vector3(Mathf.Sin(a), 0f, Mathf.Cos(a));
                bool ok = true;
                foreach (float r in new[] { 1500f, 3500f, 6000f })
                {
                    if (r > dist + 500f) break;
                    Vector3 p = Me + d * r;
                    p.y = Geo.Ground(p) + h;
                    if (InEnvelope(p, 1f) != null) { ok = false; break; }
                }
                if (ok)
                {
                    routeCacheT = Now;
                    routeCache = d;
                    return d;
                }
            }
            routeCacheT = -100f;
            Vector3 e = EgressDir();
            routeCacheT = Now;
            return e;
        }

        // ------------------------------------------------------------------ the decision when a threat appears
        internal void React(Unit unit, float dist, string why)
        {
            if (node == null || !node.attackDecision || unit == null) return;
            if (Now < decisionCooldown && Now >= decisionCooldown - 10f) return;
            Unit target = F.currentTarget(s);
            int m = F.Mode(s);
            if (target == null || target.disabled || mode != TMode.None || m == F.NoTarget || m == F.BreakOffAttack || m == F.Jammer || salvoLeft > 0)
            {
                if (Now - lastAvoidLog > 10f) { lastAvoidLog = Now; Plugin.Decision(ac, $"Threat {unit.unitName} ({why}) while not attacking -> keep clear"); }
                return;
            }
            float rng = ThreatRange(unit);
            if (rng <= 0f) rng = 5000f;
            bool inside = dist < rng * node.threatMargin;
            decisionCooldown = Now + 4f;
            if (laserState != 0 && why != "missile launch")
            {
                Plugin.Decision(ac, $"THREAT {unit.unitName} ({why}, {dist / 1000f:F1} km) -> {(laserState == 1 ? "laser shot about to leave the rail" : "laser missile in flight")}, hold the laser on {target.unitName}");
                return;
            }
            // a site behind a hill can't engage us: stay masked and carry on instead of breaking off
            if (why == "spotted" && TrackedPos(unit, out Vector3 up0))
            {
                Vector3 eye0 = up0; eye0.y = Geo.Ground(up0) + 10f;
                if (!Geo.Los(eye0, Me))
                {
                    Plugin.Decision(ac, $"THREAT {unit.unitName} ({why}, {dist / 1000f:F1} km, its range {rng / 1000f:F0} km) -> masked by terrain, it can't see us: carry on, stay low");
                    return;
                }
            }
            WeaponStation st = ac.weaponManager.currentWeaponStation;
            // on a gun run with gun pods or the Brawler cannon: only dedicated air defence that out-ranges the gun is a reason to break off
            if (Guns.Dedicated(ac, st) && why != "missile launch" && !Guns.OutgunsUs(unit, st.WeaponInfo.targetRequirements.maxRange))
            {
                Plugin.Decision(ac, $"THREAT {unit.unitName} ({why}, {dist / 1000f:F1} km) -> not real air defence, pressing the {st.WeaponInfo.weaponName} run on {target.unitName}");
                return;
            }
            List<ReleaseOption> opts = ReleaseOptions(target);
            ReleaseOption cur = opts.Find(o => o.st == st);
            List<ReleaseOption> others = opts.FindAll(o => o.st != st);
            others.Sort((a, b) => a.ideal != b.ideal ? (a.ideal ? -1 : 1) : b.opp.CompareTo(a.opp));
            string head = $"THREAT {unit.unitName} ({why}, {dist / 1000f:F1} km, its range {rng / 1000f:F0} km)";
            if (cur != null && cur.ideal)
            {
                Plugin.Decision(ac, head + $" -> already in parameters: release {st.WeaponInfo.weaponName} now, then egress");
                QuickRelease(st, target, false);
                return;
            }
            if (others.Count > 0 && (others[0].ideal || cur == null))
            {
                ReleaseOption o = others[0];
                Plugin.Decision(ac, head + $" -> SWITCH {(st?.WeaponInfo != null ? st.WeaponInfo.weaponName : "-")} -> {o.st.WeaponInfo.weaponName}, release now{(o.ideal ? "" : " (outside ideal parameters)")}");
                QuickRelease(o.st, target, !o.ideal);
                return;
            }
            if (!inside && why == "spotted" && node.ignoreOutside)
            {
                Plugin.Decision(ac, head + " -> continue, we are outside its range");
                return;
            }
            if (cur != null)
            {
                Plugin.Decision(ac, head + $" -> RELEASE EARLY: {st.WeaponInfo.weaponName} outside ideal parameters");
                QuickRelease(st, target, true);
                return;
            }
            if (node.popup && why != "missile launch" && F.targetObscured(s))
            {
                WeaponStation best = null;
                float bo = 0f;
                float td = F.targetDist(s);
                foreach (WeaponStation w in ac.weaponStations)
                {
                    WeaponInfo wi = w?.WeaponInfo;
                    if (wi == null || w.Ammo <= 0 || !wi.missile || wi.bomb || wi.gun || IsScanner(wi) || wi.armorTierEffectiveness < target.definition.armorTier) continue;
                    if (td <= wi.targetRequirements.minRange || td >= wi.targetRequirements.maxRange) continue;
                    float opp = Opportunity(w, target);
                    if (opp > bo) { bo = opp; best = w; }
                }
                if (best != null)
                {
                    Plugin.Decision(ac, head + $" -> POP-UP: {best.WeaponInfo.weaponName} in range ({td / 1000f:F1} km) but target hidden by terrain: climb for line of sight, fire, egress");
                    StartPopUp(target, best, 10f);
                    return;
                }
            }
            if (why == "radar warning" && !node.breakOnRwr)
            {
                Plugin.Decision(ac, head + " -> radar lock only, pressing on until a launch");
                return;
            }
            if (inside || why == "missile launch" || why == "radar warning")
            {
                string reason;
                float short_ = st?.WeaponInfo != null ? F.targetDist(s) - st.WeaponInfo.targetRequirements.maxRange : 0f;
                if (short_ > 0f) reason = $"{st.WeaponInfo.weaponName} still {short_ / 1000f:F1} km out of range";
                else if (F.targetObscured(s)) reason = "target hidden behind terrain";
                else reason = $"target {F.targetAngle(s):F0} deg off the nose";
                Plugin.Decision(ac, head + $" -> BREAK OFF: no weapon can release in time ({reason})");
                StartEgress(unit);
                return;
            }
            Plugin.Decision(ac, head + " -> continue, outside its envelope");
        }

        private float Opportunity(WeaponStation st, Unit u)
        {
            TrackingInfo ti = HQ.GetTrackingData(u.persistentID);
            if (ti == null) return 0f;
            Aircraft prev = Memory.Analyzer;
            Memory.Analyzer = ac;
            // range multiplier 100 like the stock target search: a target beyond weapon range is still a target to fly to
            try { return CombatAI.AnalyzeTarget(st, ac, ti, out _, 0f, -1f, 100f).opportunity; }
            finally { Memory.Analyzer = prev; }
        }

        private float Need(WeaponStation st, Unit u)
        {
            Aircraft prev = Memory.Analyzer;
            Memory.Analyzer = ac;
            try { return st.WeaponInfo.CalcAttacksNeeded(u); }
            finally { Memory.Analyzer = prev; }
        }

        private int Attacks(Unit u)
        {
            TrackingInfo ti = HQ.GetTrackingData(u.persistentID);
            return ti != null ? ti.missileAttacks : 0;
        }

        private bool Saturating(WeaponStation st, Unit u)
        {
            if (st?.WeaponInfo == null || u == null || st.WeaponInfo.gun) return false;
            return Memory.PointDefenceExtra(HQ, u, st.WeaponInfo.GetMaxSpeed()) > 0;
        }

        private bool Usable(WeaponStation w)
        {
            WeaponInfo wi = w?.WeaponInfo;
            return wi != null && w.Ammo > 0 && !wi.gun && !wi.jammer && !wi.cargo && !wi.troops && !wi.mountedUnit && !w.Cargo && !wi.energy && !IsScanner(wi);
        }

        /// Every station that could release on the target right now, and whether the shot is ideal.
        private List<ReleaseOption> ReleaseOptions(Unit t)
        {
            var outl = new List<ReleaseOption>();
            if (t == null || t.disabled) return outl;
            bool los = !F.targetObscured(s);
            float d = F.targetDist(s), ang = F.targetAngle(s);
            foreach (WeaponStation w in ac.weaponStations)
            {
                if (!Usable(w)) continue;
                WeaponInfo wi = w.WeaponInfo;
                if (wi.bomb || wi.glideBomb) continue;
                if (wi.armorTierEffectiveness < t.definition.armorTier) continue;
                float opp = Opportunity(w, t);
                if (opp <= 0f) continue;
                TargetRequirements tr = wi.targetRequirements;
                if (ac.speed < tr.minOwnerSpeed) continue;
                bool see = los || (wi.missile && wi.overHorizon);
                bool ideal = see && tr.minRange < d && d < tr.maxRange && ang < tr.minAlignment;
                bool degraded = see && tr.minRange < d && d < tr.maxRange * node.earlyReleaseRange && ang < tr.minAlignment * node.earlyReleaseAngle;
                if (wi.laserGuided) degraded = degraded && d < tr.maxRange * 1.2f;
                if (ideal || degraded) outl.Add(new ReleaseOption { st = w, ideal = ideal, opp = opp });
            }
            return outl;
        }

        internal void QuickRelease(WeaponStation st, Unit t, bool degraded)
        {
            if (st == null || t == null) return;
            if (Gravity(st.WeaponInfo)) { StartBombRun(t, st, ""); return; }
            F.SetStockTarget(s, t, st);
            if (st.WeaponInfo.laserGuided)
            {
                laserState = 1;
                laserOrderedAt = Now;
                F.allowTargetAssessment(s) = false;
                F.SetMode(s, F.UsingLaserGuided);
                // fire now when we can (the stock laser mode only fires at its next 1 s check, and only inside full
                // parameters); otherwise the stock mode fires once it can, within 8 s
                bool fired = false;
                TargetRequirements tr = st.WeaponInfo.targetRequirements;
                if (TrackedPos(t, out Vector3 ltp) && Vector3.Distance(ltp, Me) < tr.maxRange && Vector3.Angle(ltp - Me, ac.transform.forward) < tr.minAlignment && st.Ready())
                {
                    List<Unit> list = ac.weaponManager.GetTargetList();
                    list.Clear();
                    if (CombatAI.LookForMissileTargets(ac, t, st, list) > 0) { ac.weaponManager.TargetListChanged(); F.pilot(s)?.Fire(); fired = true; }
                    else ac.weaponManager.TargetListChanged();
                }
                Plugin.Decision(ac, $"Guiding {st.WeaponInfo.weaponName} on {t.unitName}{(fired ? "" : " (fires as soon as it is inside parameters)")}: hold the laser, egress once it is down");
                return;
            }
            bool sat = Saturating(st, t);
            int n = Mathf.Max(1, Mathf.CeilToInt(Need(st, t) - 1e-4f) - Attacks(t));
            n = Mathf.Min(n, st.Ammo, sat ? 12 : 2);
            salvoLeft = n;
            salvoStation = st;
            salvoTarget = t;
            salvoDegraded = degraded;
            salvoGap = sat ? 0.4f : Standoff(st) ? Mathf.Max(st.WeaponInfo.fireInterval, 0.4f) : 0.6f;
            salvoLast = -100f;
            salvoStart = Now;
            egressAfterSalvo = true;
            F.allowTargetAssessment(s) = false;
            if (sat) Plugin.Decision(ac, $"{t.unitName} is covered by point defence -> SATURATION salvo of {n} {st.WeaponInfo.weaponName}, {salvoGap:F1} s apart, accepting wasted munitions");
        }

        /// Fires the queued salvo one munition at a time (stock firing path: target list + pilot trigger).
        private void RunSalvo()
        {
            if (salvoLeft <= 0) return;
            WeaponStation st = salvoStation;
            Unit t = salvoTarget;
            if (st == null || t == null || t.disabled || st.Ammo <= 0 || Now - salvoStart > 8f)
            {
                if (Now - salvoStart > 8f && st != null && t != null && !t.disabled)
                    Plugin.Decision(ac, $"Salvo on {t.unitName} timed out (target never came inside the release cone)");
                EndSalvo();
                return;
            }
            if (Now - salvoLast < salvoGap || st.SalvoInProgress) return;
            if (!TrackedPos(t, out Vector3 tp)) { EndSalvo(); return; }
            TargetRequirements tr = st.WeaponInfo.targetRequirements;
            float d = Vector3.Distance(tp, Me);
            float ang = Vector3.Angle(tp - Me, ac.transform.forward);
            float maxAng = tr.minAlignment * (salvoDegraded ? node.earlyReleaseAngle : 1f);
            float maxR = tr.maxRange * (salvoDegraded ? node.earlyReleaseRange : 1f);
            if (st.WeaponInfo.glideBomb) maxR = Mathf.Min(tr.maxRange, GlideReach(Me.y - tp.y, ac.speed));
            if (ang > maxAng || d > maxR || d < tr.minRange)
            {
                // a shot of opportunity never steers: if the target slid out of the cone, carry on with the plan
                if (oppSalvo) { EndSalvo(); return; }
                // keep pointing at it while the salvo waits
                F.destination(s) = tp.ToGlobalPosition();
                return;
            }
            ac.weaponManager.currentWeaponStation = st;
            F.currentWeaponInfo(s) = st.WeaponInfo;
            List<Unit> list = ac.weaponManager.GetTargetList();
            list.Clear();
            Aircraft prev = Memory.Analyzer;
            Memory.Analyzer = ac;
            int k;
            try { k = CombatAI.LookForMissileTargets(ac, t, st, list); }
            finally { Memory.Analyzer = prev; }
            ac.weaponManager.TargetListChanged();
            if (k <= 0) { EndSalvo(); return; }
            Pilot p = F.pilot(s);
            p?.Fire();
            salvoLast = Now;
            F.lastFiredTime(s) = Now;
            salvoLeft--;
            Plugin.Decision(ac, $"Released {st.WeaponInfo.weaponName} on {t.unitName} at {d / 1000f:F1} km{(salvoDegraded && (ang > tr.minAlignment || d > tr.maxRange) ? " (DEGRADED release)" : "")}, {salvoLeft} more in this salvo");
            if (salvoLeft <= 0) EndSalvo();
        }

        private void EndSalvo()
        {
            bool egress = egressAfterSalvo;
            salvoLeft = 0;
            egressAfterSalvo = false;
            bool opp = oppSalvo;
            oppSalvo = false;
            // a shot of opportunity taken during a re-position, egress or trip home: that mode keeps control
            if (opp && mode != TMode.None) return;
            F.allowTargetAssessment(s) = true;
            if (egress && AnyThreatNear(1.3f) && mode == TMode.None)
            {
                Unit t = salvoTarget;
                if (t == null || t.disabled || !NextPassTarget(t)) StartEgress(ClosestThreat());
            }
        }

        // ------------------------------------------------------------------ egress and re-plan
        internal void StartEgress(Unit from)
        {
            if (from != null && !(from is Aircraft)) Harass(from, "forced a break-off");
            egressUntil = Now + node.egressTime;
            F.allowTargetAssessment(s) = false;
            salvoLeft = 0;
            SetMode(TMode.Egress, $"EGRESS{(from != null ? " away from " + from.unitName : "")}: low, beam any radar tracking us, then re-plan");
        }

        private void CheckEgress()
        {
            ControlInputs ci = F.controlInputs(s);
            if (ci != null) ci.throttle = 1f;
            F.aimEffort(s) = 0.8f;
            F.followTerrain(s) = true;
            F.aimVelocity(s) = true;
            // level off first: a hard turn away at full effort straight down to minimum height, right after a low
            // close-in release, flew an A-19 into the ground; drop to the deck only once the turn is under way
            F.targetHeight(s) = Now - modeSince < 4f ? Mathf.Max(MinAlt, Mathf.Min(ac.radarAlt, 200f)) : MinAlt;
            if (Now - modeSince < 4f) F.aimEffort(s) = 0.6f;
            // done once no known threat can see us: out of range, or inside it but masked by terrain
            bool inside = InEnvelope(Me, 1.1f) != null;
            bool timeout = Now - modeSince > 90f;
            if (Now > egressUntil && (!inside || timeout))
            {
                Plugin.Decision(ac, timeout ? "Egress 90 s and still inside a known SAM range -> re-plan from here" : "Egress complete: no known air defence can see us (out of range or masked by terrain)");
                if (node.replan && replans < node.maxReplans) PlanAttack(false, false);
                else if (node.replan) GiveUp("RE-PLAN limit reached");
                else Resume("Back to the attack");
            }
        }

        internal void GoHome(string why, bool air = true)
        {
            if (air && TryAirHunt(why)) return;
            homeSince = Now;
            homeAir = air;
            F.allowTargetAssessment(s) = false;
            SetMode(TMode.Home, $"{why} -> RETURN TO BASE, routing clear of known threats");
        }

        private bool homeAir = true;

        private void CheckHome()
        {
            ControlInputs ci = F.controlInputs(s);
            if (ci != null) ci.throttle = AnyThreatNear(1.3f) ? 1f : P.cruiseThrottle;
            F.followTerrain(s) = true;
            F.aimVelocity(s) = true;
            F.aimEffort(s) = 0.5f;
            F.targetHeight(s) = Mathf.Max(MinAlt, 150f);
            if (homeAir && TryAirHunt("Heading home")) return;
            if (Now - homeSince > 8f && !AnyThreatNear(1.1f))
            {
                SetMode(TMode.None, "Clear of known threats -> landing");
                F.ToLanding(s);
            }
        }

        private List<Unit> Candidates()
        {
            var list = new List<KeyValuePair<float, Unit>>();
            foreach (var kv in HQ.trackingDatabase)
            {
                if (!kv.Value.TryGetUnit(out Unit u) || u == null || u.disabled || u is Aircraft || u is Missile || u.NetworkHQ == null || u.NetworkHQ == HQ) continue;
                if (!HQ.IsTargetPositionAccurate(u, 100f)) continue;
                if (Skipped(u)) continue;
                float d = Vector3.Distance(kv.Value.lastKnownPosition.ToLocalPosition(), Me);
                if (d > 45000f) continue;
                list.Add(new KeyValuePair<float, Unit>(d, u));
            }
            list.Sort((a, b) => a.Key.CompareTo(b.Key));
            var outl = new List<Unit>();
            for (int i = 0; i < list.Count && i < 10; i++) outl.Add(list[i].Value);
            if (huntSite != null && !huntSite.disabled && !outl.Contains(huntSite) && HQ.IsTargetPositionAccurate(huntSite, 100f)) outl.Add(huntSite);
            return outl;
        }

        private bool IsThreat(Unit u)
        {
            foreach (Threat t in Threats) if (t.unit == u && !t.fighter) return true;
            return false;
        }

        /// Own attack runs, pop-ups and standoff logic are for surface targets only: air-to-air stays with the stock AI
        /// (a terrain-hugging pop-up toward an aircraft flew fighters into the ground in the 0.3.0 Escalation test).
        internal static bool SurfaceAttack(Unit t, WeaponInfo wi)
        {
            if (t == null || wi == null || t is Aircraft || t is Missile || t.radarAlt > 15f) return false;
            return wi.effectiveness.antiAir <= Mathf.Max(wi.effectiveness.antiSurface, wi.effectiveness.antiRadar);
        }

        /// Fly the missile attack ourselves: straight to a release ring around the target, low, then climb for
        /// line of sight and fire. If that ring is covered by known air defence, plan a release point elsewhere.
        internal bool StartAttack(Unit t, WeaponStation st)
        {
            if (!SurfaceAttack(t, st.WeaponInfo)) return false;
            if (!TrackedPos(t, out Vector3 tp) || !HQ.IsTargetPositionAccurate(t, 100f)) return false;
            WeaponInfo wi = st.WeaponInfo;
            float wr = wi.targetRequirements.maxRange;
            bool moving = t.speed > 3f;
            if (wi.glideBomb) wr = Mathf.Min(wr, GlideReach(MinAlt + 300f, Mathf.Max(ac.speed, 150f)));
            float R0 = wr * (moving ? 0.65f : 0.85f);
            bool hunting = t == huntSite || IsNuisance(t);
            bool sam = IsThreat(t) && !hunting;
            float tr = sam ? ThreatRange(t) : 0f;
            Vector3 dir = Geo.Flat(Me - tp).normalized;
            Vector3 p = tp + dir * R0;
            p.y = Geo.Ground(p) + MinAlt + 60f;
            Unit cover = InEnvelope(p, node.envelopeMargin, hunting ? t : null, hunting ? t : null, false);
            bool targetReach = sam && R0 < tr * node.envelopeMargin;
            if (cover != null || targetReach)
            {
                if (node.replan && replans < node.maxReplans)
                {
                    Plugin.Decision(ac, $"ATTACK {t.unitName}: direct release ring ({R0 / 1000f:F1} km) is inside {(cover != null ? cover.unitName : t.unitName)}'s range -> plan a release point elsewhere");
                    PlanAttack(false, false);
                    return true;
                }
                return false;
            }
            float d = Geo.FlatDist(tp, Me);
            planTarget = t; planStation = st; planDirect = true; planR0 = R0; plannedPopup = true; staleSince = -1f;
            planTargetPos = tp;
            attackPoint = p; attackHeight = MinAlt + 60f;
            repositionDeadline = Now + 150f;
            F.allowTargetAssessment(s) = false;
            if (d < R0 + 2500f)
            {
                Plugin.Decision(ac, $"ATTACK {t.unitName} with {wi.weaponName}: {d / 1000f:F1} km, inside the release ring ({R0 / 1000f:F1} km) -> climb for line of sight and fire");
                StartPopUp(t, st, 20f);
            }
            else
                SetMode(TMode.Reposition, $"ATTACK {t.unitName} with {wi.weaponName}: fly low to {R0 / 1000f:F1} km from it{(moving ? " (moving target, closer ring)" : "")}, then climb for line of sight and fire ({d / 1000f:F1} km to go)");
            return true;
        }

        /// Pick a target, weapon and release point outside known SAM coverage (or, relaxed, the least exposed one).
        internal void PlanAttack(bool relaxed, bool suppress)
        {
            float bestScore = 0f;
            Unit bu = null; WeaponStation bst = null; Vector3 bp = Vector3.zero; bool bpop = false;
            var seenInfo = new HashSet<WeaponInfo>();
            foreach (Unit u in Candidates())
            {
                if (!TrackedPos(u, out Vector3 up)) continue;
                bool sam = IsThreat(u);
                seenInfo.Clear();
                foreach (WeaponStation st in ac.weaponStations)
                {
                    if (!Usable(st) || seenInfo.Contains(st.WeaponInfo)) continue;
                    seenInfo.Add(st.WeaponInfo);
                    WeaponInfo wi = st.WeaponInfo;
                    if (wi.armorTierEffectiveness < u.definition.armorTier) continue;
                    float opp = Opportunity(st, u);
                    if (opp <= 0f) continue;
                    bool bomb = wi.bomb || wi.glideBomb;
                    bool hunt = sam && (IsNuisance(u) || suppress || node.sead == "engage" || huntSite == u) && !bomb && Geo.FlatDist(up, Me) < 30000f;
                    float R0 = bomb ? 3500f : wi.targetRequirements.maxRange * (hunt ? 0.9f : 0.85f);
                    // free-fall bombs: start far enough out to line up before the stock bomb run's break-off distance
                    if (Gravity(wi)) R0 = Mathf.Max(R0, BombBreakDist(MinAlt + 60f) + 2500f);
                    // moving target: release closer so the missile still reaches it (stock uses 0.7 x range too)
                    if (!bomb && u.speed > 3f) R0 = wi.targetRequirements.maxRange * 0.65f;
                    bool arm = wi.targetRequirements.minRadar > 0f && u.HasRadarEmission();
                    var rings = new List<KeyValuePair<float, bool>> { new KeyValuePair<float, bool>(R0, false) };
                    if (arm)
                        foreach (float f in new[] { 0.85f, 0.65f, 0.45f })
                            foreach (bool hi in new[] { false, true })
                                if (!(f == 0.85f && !hi)) rings.Add(new KeyValuePair<float, bool>(R0 * f, hi));
                    float tr = ThreatRange(u);
                    foreach (var ring in rings)
                    {
                        for (int k = 0; k < 24; k++)
                        {
                            float a = k * Mathf.PI / 12f;
                            Vector3 p = up + new Vector3(Mathf.Sin(a), 0f, Mathf.Cos(a)) * ring.Key;
                            float g = Geo.Ground(p);
                            p.y = g + (ring.Value ? Mathf.Max(MinAlt + 60f, Mathf.Min(ac.radarAlt, 2500f)) : MinAlt + 60f);
                            int exposed = 0;
                            if (relaxed) exposed = Exposure(p, u);
                            else if (InEnvelope(p, node.envelopeMargin, u, hunt ? u : null) != null) continue;
                            bool popup = false;
                            Vector3 tgt = up + Vector3.up * 2f;
                            if (hunt) popup = !Geo.Los(p, tgt);
                            else if (sam && ring.Key < tr * 1.02f)
                            {
                                if (node.sead == "none" || bomb) continue;
                                if (Geo.Los(up + Vector3.up * 10f, p)) continue;
                                popup = true;
                            }
                            else if (!bomb && !(wi.overHorizon && wi.missile) && !Geo.Los(p, tgt)) continue;
                            float bias = hunt ? (u.HasRadarEmission() ? 9f : 6f) : (sam && node.sead == "first" ? 3f : 1f);
                            if (arm && Jamming.HasPods(ac) && !Jamming.TimeShareable(u, node)) bias *= 2f;
                            float travel = Geo.FlatDist(p, Me);
                            float score = bias * opp / (travel + ring.Key) * Mathf.Max(u.definition.value, 0.1f);
                            score /= 1f + 3f * exposed;
                            score *= Memory.Priority(HQ, u);
                            if (score > bestScore)
                            {
                                bestScore = score; bu = u; bst = st; bp = p; bpop = popup;
                            }
                        }
                    }
                }
            }
            if (bu == null && !relaxed && node.noSafePoint == "accept")
            {
                Plugin.Decision(ac, "RE-PLAN: every release point is inside SAM coverage -> attack from the least exposed side");
                PlanAttack(true, false);
                return;
            }
            if (bu == null && !relaxed && node.noSafePoint == "suppress" && Memory.MunitionsLeft(ac) >= 4)
            {
                Plugin.Decision(ac, $"RE-PLAN: no release point outside SAM coverage, {Memory.MunitionsLeft(ac)} munitions left -> SUPPRESS: attack the covering SAM first, from the least exposed side");
                PlanAttack(true, true);
                return;
            }
            if (bu == null && !relaxed && node.noSafePoint != "rtb")
            {
                // everything is covered (typical of a full IADS map): accept risk and attack from the least exposed side
                Plugin.Decision(ac, "RE-PLAN: every known target is inside SAM coverage -> accept the risk, attack from the least exposed side");
                PlanAttack(true, suppress);
                return;
            }
            if (bu == null)
            {
                GiveUp("RE-PLAN: no target we can attack", true);
                return;
            }
            planTarget = bu; planStation = bst; attackPoint = bp; plannedPopup = bpop; staleSince = -1f; planDirect = false;
            TrackedPos(bu, out Vector3 ptp); planTargetPos = ptp;
            attackHeight = bp.y - Geo.Ground(bp);
            repositionDeadline = Now + 150f;
            replans++;
            bool isSam = IsThreat(bu);
            string kind = isSam ? (bpop ? "SEAD (terrain-masked pop-up) on " : "SEAD on ") : "";
            if (isSam && (IsNuisance(bu) || huntSite == bu)) kind = "HUNT " + kind;
            TrackedPos(bu, out Vector3 bup);
            F.allowTargetAssessment(s) = false;
            SetMode(TMode.Reposition, $"RE-PLAN {replans}: {kind}{bu.unitName} with {bst.WeaponInfo.weaponName} from a release point {Geo.FlatDist(bp, bup) / 1000f:F1} km out, bearing {Geo.Bearing(Me, bp):F0} ({Geo.FlatDist(bp, Me) / 1000f:F1} km away){(relaxed ? ", least exposed" : ", outside every known SAM range")}");
        }

        private void CheckReposition()
        {
            if (Now > repositionDeadline)
            {
                Plugin.Decision(ac, "Reposition taking too long, re-planning");
                if (replans < node.maxReplans) PlanAttack(false, false); else GiveUp("RE-PLAN limit reached");
                return;
            }
            ControlInputs ci = F.controlInputs(s);
            if (ci != null) ci.throttle = 1f;
            F.aimEffort(s) = 0.5f;
            F.followTerrain(s) = true;
            F.aimVelocity(s) = true;
            float th = Mathf.Max(MinAlt, 120f);
            if (attackHeight > th && Geo.FlatDist(attackPoint, Me) < 10000f) th = attackHeight;
            F.targetHeight(s) = th;
            Unit t = planTarget;
            if (t == null || t.disabled || planStation == null || planStation.Ammo <= 0)
            {
                Resume("Planned target gone, back to normal targeting");
                return;
            }
            // the plan was made on a real track: if it goes stale (question mark) or the target has moved, re-plan
            if (!HQ.IsTargetPositionAccurate(t, 100f))
            {
                if (staleSince < 0f) staleSince = Now;
                else if (Now - staleSince > 8f)
                {
                    staleSince = -1f;
                    Plugin.Decision(ac, $"Track on {t.unitName} went stale (question mark) -> re-plan on targets we can actually see");
                    if (replans < node.maxReplans) PlanAttack(false, false); else Resume("Planned target lost");
                    return;
                }
            }
            else
            {
                staleSince = -1f;
                if (planDirect && TrackedPos(t, out Vector3 cur))
                {
                    Vector3 ap = cur + Geo.Flat(Me - cur).normalized * planR0; planTargetPos = cur;
                    ap.y = Geo.Ground(ap) + attackHeight;
                    attackPoint = ap;
                }
                else if (TrackedPos(t, out Vector3 nowPos) && Geo.FlatDist(nowPos, planTargetPos) > 1500f)
                {
                    Plugin.Decision(ac, $"{t.unitName} has moved {Geo.FlatDist(nowPos, planTargetPos) / 1000f:F1} km since the plan -> re-plan the release point");
                    if (replans < node.maxReplans) PlanAttack(false, false); else Resume("Planned target moved");
                    return;
                }
            }
            if (Geo.FlatDist(attackPoint, Me) < 2500f)
            {
                if (plannedPopup)
                {
                    plannedPopup = false;
                    Plugin.Decision(ac, planDirect ? $"{Geo.FlatDist(planTargetPos, Me) / 1000f:F1} km from {t.unitName}: climb for line of sight, fire {planStation.WeaponInfo.weaponName}" : $"At release point: POP-UP on {t.unitName}, climb for line of sight, fire, egress");
                    StartPopUp(t, planStation, 20f);
                    return;
                }
                passDone.Clear();
                passUntil = Now + 45f;
                Plugin.Decision(ac, $"At release point: turn in on {t.unitName}, climb until we see it, fire {planStation.WeaponInfo.weaponName}");
                StartPopUp(t, planStation, 25f);
            }
        }

        /// Unguided free-fall bombs: only the stock bombing computer drops them (ballistic solution, wings level, flight
        /// path within 10 deg of the target). The plugin's own pop-up/salvo releases threw them short or out of a turn.
        internal static bool Gravity(WeaponInfo wi) => wi != null && wi.bomb && !wi.glideBomb;

        /// Stock UseBombs breaks the run off when closer than this with the target more than 20 deg off the nose.
        private float BombBreakDist(float agl) => 2000f + agl * 0.5f + Mathf.Max(ac.speed, 150f) * 3.6f;

        private Unit lineUpTarget;
        private WeaponStation lineUpStation;

        private void CheckLineUp()
        {
            Unit t = lineUpTarget;
            if (t == null || t.disabled || lineUpStation == null || lineUpStation.Ammo <= 0 || !TrackedPos(t, out Vector3 tp)) { Resume("Bomb run target gone"); return; }
            F.followTerrain(s) = true;
            F.aimEffort(s) = 0.6f;
            F.targetHeight(s) = Mathf.Max(MinAlt + 60f, F.targetHeight(s));
            float ang = Vector3.Angle(Geo.Flat(tp - Me), Geo.Flat(ac.rb.linearVelocity));
            float d = Geo.FlatDist(tp, Me);
            if (ang < 12f) { SetMode(TMode.None, null); StartBombRun(t, lineUpStation, $"Lined up ({ang:F0} deg, {d / 1000f:F1} km) -> "); return; }
            if (d < BombBreakDist(ac.radarAlt) || Now - modeSince > 25f)
            {
                Plugin.Decision(ac, $"Could not line up on {t.unitName} in time ({ang:F0} deg off at {d / 1000f:F1} km) -> extend and come back");
                if (node.replan && replans < node.maxReplans) PlanAttack(false, false); else GiveUp("bomb run line-up failed");
            }
        }

        private void StartBombRun(Unit t, WeaponStation st, string why)
        {
            // the stock bomb run gives up straight away when it starts too close and off the nose: line up first
            if (TrackedPos(t, out Vector3 ltp))
            {
                float ang = Vector3.Angle(Geo.Flat(ltp - Me), Geo.Flat(ac.rb.linearVelocity));
                if (ang > 15f && Geo.FlatDist(ltp, Me) > BombBreakDist(ac.radarAlt) * 0.8f)
                {
                    lineUpTarget = t; lineUpStation = st;
                    F.SetStockTarget(s, t, st);
                    F.allowTargetAssessment(s) = false;
                    salvoLeft = 0;
                    SetMode(TMode.LineUp, $"{why}LINE UP on {t.unitName} for a {st.WeaponInfo.weaponName} run: {ang:F0} deg off, {Geo.FlatDist(ltp, Me) / 1000f:F1} km");
                    return;
                }
            }
            F.SetStockTarget(s, t, st);
            F.allowTargetAssessment(s) = false;
            if (mode != TMode.None) SetMode(TMode.None, null);
            salvoLeft = 0;
            F.SetMode(s, F.Bombing);
            Plugin.Decision(ac, $"{why}BOMB RUN on {t.unitName} with {st.WeaponInfo.weaponName}: straight and level, release on the ballistic solution");
        }

        private void StartPopUp(Unit t, WeaponStation st, float time)
        {
            if (Gravity(st?.WeaponInfo)) { StartBombRun(t, st, ""); return; }
            F.SetStockTarget(s, t, st);
            popupStation = st;
            popupUntil = Now + time;
            F.allowTargetAssessment(s) = false;
            SetMode(TMode.PopUp, null);
        }

        private void CheckPopUp()
        {
            ControlInputs ci = F.controlInputs(s);
            if (ci != null) ci.throttle = 1f;
            F.aimEffort(s) = 0.8f;
            F.followTerrain(s) = true;
            Unit t = F.currentTarget(s);
            if (t == null || t.disabled || popupStation == null || popupStation.Ammo <= 0)
            {
                StartEgress(ClosestThreat());
                return;
            }
            if (Now > popupUntil)
            {
                Unit th = InEnvelope(Me, 1f, t);
                if (th == null && node.popupResume)
                {
                    Plugin.Decision(ac, "Pop-up: no line of sight yet, not inside any SAM range -> press the attack");
                    SetMode(TMode.None, null);
                    F.allowTargetAssessment(s) = true;
                    F.SetMode(s, F.FlyingToTarget);
                }
                else
                {
                    Plugin.Decision(ac, "Pop-up: no line of sight in time -> egress");
                    StartEgress(ClosestThreat());
                }
            }
        }

        private void RunPopUp()
        {
            Unit t = F.currentTarget(s);
            if (t == null || popupStation == null || !TrackedPos(t, out Vector3 tp)) return;
            float d = Vector3.Distance(tp, Me);
            Vector3 dest = tp;
            if (IsThreat(t) && t != huntSite && !IsNuisance(t) && d < ThreatRange(t) * node.envelopeMargin + 1500f)
            {
                // keep outside its reach: climb on a 60 deg offset instead of straight at it
                Vector3 to = Geo.Flat(tp - Me).normalized;
                Vector3 side = Vector3.Cross(Vector3.up, to);
                if (Vector3.Dot(side, ac.transform.forward) < 0f) side = -side;
                dest = Me + (to * 0.5f + side * 0.866f) * 3000f;
            }
            F.destination(s) = dest.ToGlobalPosition();
            if (d > popupStation.WeaponInfo.targetRequirements.maxRange) return;
            // climb for line of sight, but keep terrain following on (the autopilot looks ahead for ridges) and cap the
            // climb: past ~1.5 km above ground more height rarely buys a view, it only exposes us
            float ceiling = Mathf.Clamp(d * 0.08f, 300f, 1500f);
            bool glide = popupStation.WeaponInfo.glideBomb;
            // glide bombs need height (or speed) to reach: stock rule (height + v^2 x 0.03) / distance > 0.2
            if (glide) ceiling = Mathf.Clamp(0.2f * d * 1.1f - ac.speed * ac.speed * 0.03f + 150f, ceiling, 4000f);
            F.targetHeight(s) = Mathf.Min(ac.radarAlt + 60f, Mathf.Max(ceiling, MinAlt));
            F.followTerrain(s) = true;
            if ((popupStation.WeaponInfo.overHorizon || Geo.Los(Me, tp + Vector3.up * 2f)) && Vector3.Angle(tp - Me, ac.transform.forward) < popupStation.WeaponInfo.targetRequirements.minAlignment * node.earlyReleaseAngle
                && (!glide || GlideReach(Me.y - tp.y, ac.speed) > d * 1.05f))
            {
                Plugin.Decision(ac, $"Pop-up: line of sight on {t.unitName} at {d / 1000f:F1} km{(glide ? $", {ac.radarAlt:F0} m up: enough height to glide there" : "")} -> {(glide ? "release" : "fire")}");
                SetMode(TMode.None, null);
                QuickRelease(popupStation, t, true);
            }
        }

        private bool NextPassTarget(Unit done)
        {
            if (Now > passUntil) return false;
            passDone.Add(done);
            if (passDone.Count >= node.passTargets) return false;
            WeaponStation st = salvoStation ?? ac.weaponManager.currentWeaponStation;
            if (st == null || st.Ammo <= 0 || st.WeaponInfo == null) return false;
            Unit best = null;
            float bd = float.MaxValue;
            foreach (Unit u in Candidates())
            {
                if (passDone.Contains(u) || st.WeaponInfo.armorTierEffectiveness < u.definition.armorTier || !TrackedPos(u, out Vector3 up)) continue;
                if (Opportunity(st, u) <= 0f || Attacks(u) > Need(st, u)) continue;
                float d = Vector3.Distance(up, Me);
                if (d > st.WeaponInfo.targetRequirements.maxRange) continue;
                if (InEnvelope(Me, 1f, u) != null && d > 0.7f * st.WeaponInfo.targetRequirements.maxRange) continue;
                if (!Geo.Los(Me, up + Vector3.up * 2f)) continue;
                float score = d / Mathf.Max(u.definition.value, 0.1f);
                if (score < bd) { bd = score; best = u; }
            }
            if (best == null) return false;
            F.SetStockTarget(s, best, st);
            F.allowTargetAssessment(s) = false;
            F.SetMode(s, F.FlyingToTarget);
            Plugin.Decision(ac, $"Same pass: next target {best.unitName} with {st.WeaponInfo.weaponName}");
            return true;
        }

        // ------------------------------------------------------------------ standoff weapons: launch and leave
        private bool Standoff(WeaponStation st)
        {
            WeaponInfo wi = st?.WeaponInfo;
            if (wi == null || wi.gun || !wi.missile) return false;
            float far = 15000f;
            foreach (Threat t in Threats) if (!t.fighter) far = Mathf.Max(far, t.range);
            return (wi.overHorizon || !wi.targetRequirements.lineOfSight) && wi.targetRequirements.maxRange >= 3f * far;
        }

        private bool OwnInFlight()
        {
            return Now - lastLaunch < 60f && lastLaunchStation != null && Standoff(lastLaunchStation);
        }

        private void StartStandoffHold()
        {
            if (mode == TMode.StandoffHold || mode == TMode.Home) return;
            Unit t = F.currentTarget(s);
            string wn = lastLaunchStation?.WeaponInfo != null ? lastLaunchStation.WeaponInfo.weaponName : "standoff weapons";
            if (!Memory.HasAirToAir(ac) || ac.definition.value >= 150f)
            {
                GoHome($"Standoff release done ({wn} in flight), high-value or no air-to-air missiles", false);
                return;
            }
            Vector3 tp = Me;
            if (t != null) TrackedPos(t, out tp);
            float far = 15000f;
            foreach (Threat th in Threats) if (!th.fighter && Geo.FlatDist(th.pos, tp) < 20000f) far = Mathf.Max(far, th.range);
            Airbase ab = F.nearestAirbase(s);
            Vector3 home = ab != null ? Geo.Flat(ab.center.position - tp).normalized : Geo.Flat(Me - tp).normalized;
            float dnow = Geo.FlatDist(Me, tp);
            holdPoint = tp + home * Mathf.Max(dnow, far * 1.5f + 10000f);
            holdUntil = Now + 20f;
            F.allowTargetAssessment(s) = false;
            SetMode(TMode.StandoffHold, $"Standoff release done ({wn} in flight) -> turn away and hold {Geo.FlatDist(holdPoint, tp) / 1000f:F0} km out for the impacts");
        }

        private void CheckStandoffHold()
        {
            ControlInputs ci = F.controlInputs(s);
            if (ci != null) ci.throttle = P.cruiseThrottle;
            F.followTerrain(s) = true;
            F.aimEffort(s) = 0.3f;
            F.aimVelocity(s) = true;
            if (Now - lastLaunch < 60f) holdUntil = Mathf.Max(holdUntil, lastLaunch + 75f);
            if (Now < holdUntil) return;
            bool any = false;
            foreach (WeaponStation w in ac.weaponStations) if (Usable(w)) { any = true; break; }
            if (any) Resume("Impacts assessed -> re-attack survivors from standoff");
            else GoHome("Standoff weapons expended");
        }

        private Vector3 HoldDir()
        {
            Vector3 to = Geo.Flat(holdPoint - Me);
            if (to.magnitude > 3000f) return RouteDir(holdPoint);
            Vector3 n = to.magnitude > 1f ? to.normalized : Vector3.right;
            Vector3 perp = Vector3.Cross(n, Vector3.up);
            return (perp + to / 3000f).normalized;
        }

        // ------------------------------------------------------------------ seek a hunted site down its radar bearing
        private void StartSeek(Unit site)
        {
            if (!rwr.TryGetValue(site, out var b) && !(site.radar != null && rwr.TryGetValue(site.radar.GetAttachedUnit(), out b)))
            {
                Plugin.Decision(ac, $"No track and no radar bearing on {site.unitName}: can't hunt it until our side finds it");
                return;
            }
            if (mode != TMode.None && mode != TMode.Seek) return;
            seekDir = b.Key;
            seekUntil = Now + 40f;
            F.allowTargetAssessment(s) = true;
            SetMode(TMode.Seek, $"SEEK: no track on {site.unitName}, flying low down its radar bearing {Mathf.Repeat(Mathf.Atan2(b.Key.x, b.Key.z) * Mathf.Rad2Deg, 360f):F0} deg until our sensors find it");
        }

        private void CheckSeek()
        {
            ControlInputs ci = F.controlInputs(s);
            if (ci != null) ci.throttle = 1f;
            F.followTerrain(s) = true;
            F.aimVelocity(s) = true;
            F.targetHeight(s) = MinAlt;
            if (huntSite == null || huntSite.disabled) { Resume("Seek over"); return; }
            if (HQ.IsTargetPositionAccurate(huntSite, 1000f)) { Resume($"Found {huntSite.unitName} -> attack it"); return; }
            if (Now > seekUntil) Resume($"Seek: {huntSite.unitName} not found in 40 s, back to normal targeting");
            // an Eyeball down the bearing finds it faster than our own eyes
            if (mode == TMode.Seek && Now - lastEyeball > node.eyeballInterval && InEnvelope(Me, 1f) == null)
            {
                foreach (WeaponStation ws in ac.weaponStations)
                {
                    if (ws == null || ws.Ammo <= 0 || !IsScanner(ws.WeaponInfo)) continue;
                    if (Vector3.Angle(seekDir, Geo.Flat(ac.transform.forward)) > 6f) break;
                    Vector3 g = Me + seekDir * ws.WeaponInfo.targetRequirements.maxRange * 0.8f;
                    if (Scout.Launch(ac, ws, g, $"down {huntSite.unitName}'s radar bearing")) lastEyeball = Now;
                    break;
                }
            }
        }

        // ------------------------------------------------------------------ armed reconnaissance
        private GlobalPosition reconGoalG;
        private Vector3 reconGoal => reconGoalG.ToLocalPosition();
        private string reconGoalName;
        private readonly List<GlobalPosition> reconLegs = new List<GlobalPosition>();
        private int reconLeg;
        private float reconUntil, reconEndAt = -100f, lastEyeball = -100f, reconStart;
        private WeaponStation eyeballStation;
        private bool eyeballAiming;

        private static readonly Dictionary<WeaponInfo, bool> scannerCache = new Dictionary<WeaponInfo, bool>();

        /// A missile whose prefab carries its own target detector (Eyeball Mk.II style): scouts by flying over an area.
        internal static bool IsScanner(WeaponInfo wi)
        {
            if (wi == null || !wi.missile) return false;
            if (scannerCache.TryGetValue(wi, out bool v)) return v;
            v = wi.weaponPrefab != null && wi.weaponPrefab.GetComponentInChildren<TargetDetector>(true) != null;
            scannerCache[wi] = v;
            return v;
        }

        private bool HasStrikeMunitions()
        {
            foreach (WeaponStation ws in ac.weaponStations)
            {
                WeaponInfo wi = ws?.WeaponInfo;
                if (wi == null || ws.Ammo <= 0 || wi.gun || wi.jammer || wi.cargo || wi.troops || IsScanner(wi)) continue;
                if (wi.effectiveness.antiSurface > 0.2f || wi.effectiveness.antiRadar > 0.2f) return true;
            }
            return false;
        }

        private static Airbase[] airbaseCache;
        private static int airbaseScene = -1;

        private bool ReconGoal(out Vector3 goal, out string name) => ReconGoal(ac, out goal, out name);

        /// Where to search: the mission objective, else the closest enemy airbase.
        internal static bool ReconGoal(Aircraft ac, out Vector3 goal, out string name)
        {
            goal = Vector3.zero; name = null;
            FactionHQ HQ = ac.NetworkHQ;
            Vector3 Me = ac.transform.position;
            if (MissionPosition.TryGetClosestPosition(ac, out GlobalPosition g))
            {
                goal = g.ToLocalPosition(); name = "the objective";
                return true;
            }
            int scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().handle;
            if (airbaseCache == null || airbaseScene != scene) { airbaseCache = UnityEngine.Object.FindObjectsByType<Airbase>(FindObjectsSortMode.None); airbaseScene = scene; }
            float best = 90000f;
            foreach (Airbase ab in airbaseCache)
            {
                if (ab == null || ab.CurrentHQ == null || ab.CurrentHQ == HQ) continue;
                Vector3 p = ab.center.position;
                float d = Geo.FlatDist(p, Me);
                if (d < best) { best = d; goal = p; name = "enemy airbase"; }
            }
            return name != null;
        }

        private float reconEgressAt = -100f;
        private bool TryStartRecon()
        {
            if (!node.armedRecon || Memory.MunitionsLeft(ac) <= 0 || !HasStrikeMunitions()) return false;
            // balance: never start a search from inside known air defence (typical right after take-off from a
            // contested base): get out first, the search starts once we are clear
            Unit inside = InEnvelope(Me, 1f);
            if (inside != null && Now - reconEgressAt > 30f)
            {
                reconEgressAt = Now;
                Plugin.Decision(ac, $"Inside {inside.unitName}'s range with no attack set up -> get out first, then search");
                StartEgress(inside);
                return true;
            }
            if (!ReconGoal(out Vector3 goal, out string name)) return false;
            reconGoalG = goal.ToGlobalPosition();
            reconGoalName = name;
            // search legs: run in to the goal, then a clover of points around it so our sensors see the whole area
            reconLegs.Clear();
            float r = node.reconRadius;
            Vector3 inb = Geo.Flat(goal - Me).normalized;
            if (inb.sqrMagnitude < 0.5f) inb = Geo.Flat(ac.transform.forward).normalized;
            Vector3 side = Vector3.Cross(Vector3.up, inb);
            reconLegs.Add((goal - inb * r).ToGlobalPosition());
            reconLegs.Add((goal + side * r).ToGlobalPosition());
            reconLegs.Add((goal + inb * r).ToGlobalPosition());
            reconLegs.Add((goal - side * r).ToGlobalPosition());
            reconLegs.Add(goal.ToGlobalPosition());
            reconLeg = 0;
            reconStart = Now;
            reconUntil = Now + node.reconTime;
            eyeballStation = null;
            foreach (WeaponStation ws in ac.weaponStations)
                if (ws != null && ws.Ammo > 0 && IsScanner(ws.WeaponInfo)) { eyeballStation = ws; break; }
            F.allowTargetAssessment(s) = true;
            SetMode(TMode.Recon, $"ARMED RECON toward {name} ({Geo.FlatDist(goal, Me) / 1000f:F1} km): search it at {node.reconHeight:F0} m{(eyeballStation != null ? $", {eyeballStation.WeaponInfo.weaponName} to scout ahead" : "")}, attack whatever we find");
            return true;
        }

        private void CheckRecon()
        {
            ControlInputs ci = F.controlInputs(s);
            if (ci != null) ci.throttle = 1f;
            F.aimVelocity(s) = true;
            F.allowTargetAssessment(s) = true;
            Unit t = F.currentTarget(s);
            if (t != null && !t.disabled && F.currentWeaponInfo(s) != null && !Skipped(t))
            {
                reconEndAt = Now;
                float fd = TrackedPos(t, out Vector3 ftp) ? Geo.FlatDist(ftp, Me) : 0f;
                // found it from inside known air defence: shoot now if we already can, else get out and attack from outside
                Unit cover = InEnvelope(Me, 1f);
                if (cover != null)
                {
                    ReleaseOption best = null;
                    foreach (ReleaseOption o in ReleaseOptions(t)) if (o.ideal && (best == null || o.opp > best.opp)) best = o;
                    if (best != null)
                    {
                        SetMode(TMode.None, $"RECON: found {t.unitName} at {fd / 1000f:F1} km inside {cover.unitName}'s range, already in a firing position -> fire, then get out");
                        QuickRelease(best.st, t, false);
                        return;
                    }
                    SetMode(TMode.None, $"RECON: found {t.unitName} at {fd / 1000f:F1} km, but we are inside {cover.unitName}'s range -> get out, attack from outside");
                    StartEgress(cover);
                    return;
                }
                SetMode(TMode.None, $"RECON: found {t.unitName} at {fd / 1000f:F1} km -> attack");
                F.SetMode(s, F.FlyingToTarget);
                return;
            }
            if (Memory.MunitionsLeft(ac) <= 0 || !HasStrikeMunitions()) { reconEndAt = Now; GoHome("RECON: nothing left to attack with"); return; }
            if (Now > reconUntil) { reconEndAt = Now; GoHome($"RECON: searched {reconGoalName} for {node.reconTime / 60f:F0} min, nothing found"); return; }
            if (reconLeg < reconLegs.Count && Geo.FlatDist(reconLegs[reconLeg].ToLocalPosition(), Me) < 1500f)
            {
                reconLeg++;
                if (reconLeg >= reconLegs.Count) reconLeg = 1; // keep circling the area until the time is up
            }
        }

        private void RunRecon()
        {
            Vector3 goal = reconLegs.Count > 0 ? reconLegs[Mathf.Min(reconLeg, reconLegs.Count - 1)].ToLocalPosition() : reconGoal;
            bool locked = false;
            foreach (var kv in rwr) if (Now - kv.Value.Value < 8f) { locked = true; break; }
            F.followTerrain(s) = true;
            F.aimEffort(s) = 0.5f;
            F.targetHeight(s) = locked ? MinAlt : Mathf.Max(MinAlt, node.reconHeight);

            // blind Eyeball: point at the area and launch it, it reports whatever it flies over
            WeaponStation eb = eyeballStation;
            if (eb != null && eb.Ammo > 0 && Now - lastEyeball > node.eyeballInterval)
            {
                Vector3 g = reconGoal;
                float d = Geo.FlatDist(g, Me);
                WeaponInfo wi = eb.WeaponInfo;
                bool inReach = d < wi.targetRequirements.maxRange * 1.3f && d > wi.targetRequirements.minRange * 2f;
                if (inReach && InEnvelope(Me, 1f) == null)
                {
                    eyeballAiming = true;
                    F.destination(s) = (Me + Geo.Flat(g - Me).normalized * 3000f + Vector3.up * 150f).ToGlobalPosition();
                    float off = Vector3.Angle(Geo.Flat(g - Me), Geo.Flat(ac.transform.forward));
                    if (off < 4f && Scout.Launch(ac, eb, g, $"toward {reconGoalName}")) { lastEyeball = Now; eyeballAiming = false; }
                    return;
                }
            }
            eyeballAiming = false;
            F.destination(s) = (Me + RouteDir(goal) * 3000f).ToGlobalPosition();
        }

        // ------------------------------------------------------------------ after the stock 1 s mode check
        internal void AfterStock()
        {
            int m = F.Mode(s);
            Unit target = F.currentTarget(s);
            WeaponStation st = ac.weaponManager.currentWeaponStation;
            bool launched = launchedSinceCheck;
            launchedSinceCheck = false;
            SelfDefence();
            LaserOnStation();

            // laser-guided: wait until the missile is actually off the rail, guide it in, then egress if still exposed.
            // (Egressing the moment the shot was ordered cancelled it before launch: an approach / break-off loop.)
            if (laserState == 1)
            {
                if (F.activeLaserGuided(s).Count > 0) laserState = 2;
                else if (m != F.UsingLaserGuided || Now - laserOrderedAt > 8f)
                {
                    laserState = 0;
                    Plugin.Decision(ac, $"Laser shot never got inside parameters in {Now - laserOrderedAt:F0} s -> drop it");
                    Unit cov = InEnvelope(Me, 1f);
                    if (cov != null) { StartEgress(cov); return; }
                }
            }
            if (laserState == 2 && (m != F.UsingLaserGuided || F.activeLaserGuided(s).Count == 0))
            {
                laserState = 0;
                // inside a ring but masked by terrain is not exposed: only egress if a known threat can see us
                Unit cov = InEnvelope(Me, 1.1f);
                if (cov != null) { StartEgress(cov); return; }
            }

            // standoff: ripple the salvo, then leave instead of flying on toward the target
            if (lastLaunchStation != null && Standoff(lastLaunchStation) && Now - lastLaunch < 20f)
            {
                Unit t = target;
                bool done = t == null || t.disabled || lastLaunchStation.Ammo <= 0 || Attacks(t) > Need(lastLaunchStation, t);
                if (done && (m == F.FlyingToTarget || m == F.UsingMissiles || m == F.BreakOffAttack || m == F.NoTarget))
                {
                    F.allowTargetAssessment(s) = true;
                    F.Assess(s);
                    Unit nt = F.currentTarget(s);
                    WeaponStation nst = ac.weaponManager.currentWeaponStation;
                    if (lastLaunchStation.Ammo > 0 && nt != null && nt != t && Standoff(nst) && Attacks(nt) <= Need(nst, nt))
                    {
                        F.SetMode(s, F.UsingMissiles);
                        Plugin.Decision(ac, $"Standoff salvo: next target {nt.unitName}");
                    }
                    else StartStandoffHold();
                    return;
                }
            }

            // air-to-air shot at a fighter that can shoot back: crank instead of flying on at it
            if (launched && target != null && Airborne(target) && node.a2aCrank && mode == TMode.None && HasAam(target)
                && lastMissile != null && lastMissile.GetWeaponInfo() != null && lastMissile.GetWeaponInfo().effectiveness.antiAir >= 0.3f)
            {
                StartCrank(target, lastMissile);
                return;
            }

            // after a normal launch with threats around: next target in the same pass, else egress
            if (launched && st != null && target != null && m == F.UsingMissiles && salvoLeft <= 0 && AnyThreatNear(1.3f) && !Standoff(st))
            {
                if (Attacks(target) > Need(st, target) && !NextPassTarget(target))
                {
                    StartEgress(ClosestThreat());
                    return;
                }
            }

            // stock break-off flies straight at the airbase: egress away from the threats instead
            if (m == F.BreakOffAttack && node.smartEgress && AnyThreatNear(1.3f))
            {
                StartEgress(ClosestThreat());
                return;
            }

            // own the missile attack run: stock's low terrain-hugging approach rarely gets line of sight before it is close
            if ((m == F.FlyingToTarget || m == F.GlideBombing) && mode == TMode.None && target != null && st != null && st.WeaponInfo != null
                && ((st.WeaponInfo.missile && !st.WeaponInfo.laserGuided) || st.WeaponInfo.glideBomb) && Now - attackStartAt > 3f && Usable(st) && SurfaceAttack(target, st.WeaponInfo) && !Skipped(target))
            {
                attackStartAt = Now;
                if (StartAttack(target, st)) return;
            }

            // standoff guard: stock keeps closing on a terrain-hidden target until it sees it, which drags
            // the aircraft into the target's own air defence (or deep inside its weapon range). Pick a
            // release point with line of sight instead, outside every known SAM range.
            if ((m == F.FlyingToTarget || m == F.UsingMissiles) && mode == TMode.None && target != null && st != null && st.WeaponInfo != null
                && st.WeaponInfo.missile && SurfaceAttack(target, st.WeaponInfo) && Now - standoffGuardAt > 8f && node.replan && replans < node.maxReplans)
            {
                WeaponInfo wi = st.WeaponInfo;
                float d = F.targetDist(s);
                float wr = wi.targetRequirements.maxRange;
                bool obscured = F.targetObscured(s) && !wi.overHorizon;
                string why = null;
                if (IsThreat(target) && target != huntSite && !IsNuisance(target))
                {
                    float tr = ThreatRange(target);
                    if (wr > tr * 1.15f && d < tr * node.envelopeMargin + 3000f && (obscured || d > wr))
                        why = $"STANDOFF: {target.unitName} reaches {tr / 1000f:F1} km, our {wi.weaponName} reaches {wr / 1000f:F1} km -> not closing further";
                }
                else if (obscured && d < wr * 0.75f)
                    why = $"STANDOFF: {target.unitName} hidden by terrain at {d / 1000f:F1} km (our {wi.weaponName} reaches {wr / 1000f:F1} km) -> find a release point with line of sight instead of closing in";
                else if (obscured && d < wr * 0.9f)
                    why = $"STANDOFF: {target.unitName} hidden by terrain at {d / 1000f:F1} km, inside our {wi.weaponName} range ({wr / 1000f:F1} km)";
                if (why != null)
                {
                    standoffGuardAt = Now;
                    bool targetSam = IsThreat(target);
                    bool outsideTargetRing = !targetSam || d > ThreatRange(target) * node.envelopeMargin;
                    if (obscured && d < wr * 0.9f && outsideTargetRing && InEnvelope(Me, node.envelopeMargin, target) == null && node.popup)
                    {
                        Plugin.Decision(ac, why + " -> POP-UP from here: climb until we see it, fire, egress");
                        StartPopUp(target, st, 20f);
                    }
                    else
                    {
                        Plugin.Decision(ac, why + " -> re-plan a release point with line of sight");
                        PlanAttack(false, false);
                    }
                    return;
                }
            }

            // don't fly the attack axis through a known envelope
            if (m == F.FlyingToTarget && target != null && F.allowTargetAssessment(s))
            {
                foreach (Threat t in Threats)
                {
                    if (t.unit == target || t.fighter) continue;
                    float d = Vector3.Distance(t.pos, Me);
                    if (d < t.range * 0.9f) { React(t.unit, d, "we are inside its range"); break; }
                }
            }

            // armed reconnaissance instead of the stock "no target -> go land"
            if (target == null && m == F.NoTarget && mode == TMode.None && Now - reconEndAt > 20f && TryStartRecon()) return;

            if (target == null && m == F.NoTarget && Now - noTargetLog > 15f)
            {
                noTargetLog = Now;
                int n = 0;
                var names = new List<string>();
                foreach (var kv in HQ.trackingDatabase)
                {
                    if (!kv.Value.TryGetUnit(out Unit u) || u == null || u.disabled || u.NetworkHQ == HQ || u is Missile) continue;
                    n++;
                    if (names.Count < 6) names.Add($"{u.unitName} {Vector3.Distance(kv.Value.lastKnownPosition.ToLocalPosition(), Me) / 1000f:F1} km{(HQ.IsTargetPositionAccurate(u, 1000f) ? "" : " (stale)")}");
                }
                Plugin.Decision(ac, $"No target: our side knows {n} enemy units" + (n > 0 ? ": " + string.Join(", ", names) : "") + "; flying to the objective");
            }
        }

        internal void OnLaunch(Missile m)
        {
            if (selfDefenceFiring) { OnSelfDefenceLaunch(m); return; }
            lastMissile = m;
            lastLaunch = Now;
            giveUps = 0;
            launchedSinceCheck = true;
            lastLaunchStation = ac.weaponManager.currentWeaponStation;
            WeaponInfo wi = m != null ? m.GetWeaponInfo() : null;
            if (Gravity(wi))
            {
                Unit t = F.currentTarget(s);
                string at = t != null && TrackedPos(t, out Vector3 tp) ? $" on {t.unitName}, {Geo.FlatDist(tp, Me) / 1000f:F1} km short of it," : "";
                Plugin.Decision(ac, $"BOMB AWAY: {wi.weaponName}{at} {ac.radarAlt:F0} m above ground, {ac.speed * 3.6f:F0} km/h, climb {ac.rb.linearVelocity.y:F0} m/s");
            }
        }

        internal void Fixed()
        {
            OpportunityScan();
            RunSalvo();
            LaserSaturation();
            LaserOnStationFire();
        }

        /// Stock glide-bomb release rule: (height above the target + v^2 x 0.03) / distance > 0.2.
        internal static float GlideReach(float heightAbove, float speed) => Mathf.Max(heightAbove + speed * speed * 0.03f, 0f) / 0.2f;

        // ------------------------------------------------------------------ laser-guided: saturation (simulation default)
        private float lgLast = -100f;

        /// Stock guides one laser missile at a time (it only fires when none is in flight). Against point defence the
        /// simulation fires the rest of what the target needs 0.4 s apart while the laser is on it.
        private void LaserSaturation()
        {
            if (F.Mode(s) != F.UsingLaserGuided || mode != TMode.None || Now - lgLast < 0.4f) return;
            List<Missile> act = F.activeLaserGuided(s);
            if (act == null || act.Count == 0) return;
            Unit t = F.currentTarget(s);
            WeaponStation st = ac.weaponManager.currentWeaponStation;
            if (t == null || t.disabled || st?.WeaponInfo == null || !st.WeaponInfo.laserGuided || st.Ammo <= 0 || !Saturating(st, t)) return;
            int alive = 0;
            foreach (Missile m in act) if (m != null && !m.disabled) alive++;
            int need = Mathf.Min(Mathf.CeilToInt(Need(st, t) - 1e-4f), 12);
            if (alive >= need) return;
            TargetRequirements tr = st.WeaponInfo.targetRequirements;
            if (F.targetDist(s) > tr.maxRange || F.targetAngle(s) > tr.minAlignment || F.targetObscured(s)) return;
            List<Unit> list = ac.weaponManager.GetTargetList();
            list.Clear();
            if (CombatAI.LookForMissileTargets(ac, t, st, list) <= 0) { ac.weaponManager.TargetListChanged(); return; }
            ac.weaponManager.TargetListChanged();
            F.pilot(s)?.Fire();
            lgLast = Now;
            Plugin.Decision(ac, $"{t.unitName} is covered by point defence -> another {st.WeaponInfo.weaponName} on the laser ({alive + 1} of {need} in the air)");
        }

        // ------------------------------------------------------------------ energy weapons
        private float energyLog = -100f;

        /// Turret-mounted energy weapon that outranges an air defence target: circle at a 60 deg offset outside its
        /// reach instead of flying straight at it (the turret still bears). Fixed forward lasers stay stock.
        internal void EnergyGuard()
        {
            if (mode != TMode.None || F.Mode(s) != F.EnergyWeapon) return;
            Unit t = F.currentTarget(s);
            WeaponStation st = ac.weaponManager.currentWeaponStation;
            WeaponInfo wi = st?.WeaponInfo;
            if (t == null || wi == null || !wi.energy || wi.targetRequirements.minAlignment < 60f) return;
            if (!IsThreat(t) || t == huntSite || IsNuisance(t) || !TrackedPos(t, out Vector3 tp)) return;
            float tr = ThreatRange(t), wr = wi.targetRequirements.maxRange, d = Vector3.Distance(tp, Me);
            if (wr < tr * 1.15f || d > tr * node.envelopeMargin + 1500f) return;
            Vector3 to = Geo.Flat(tp - Me).normalized;
            Vector3 side = Vector3.Cross(Vector3.up, to);
            if (Vector3.Dot(side, ac.transform.forward) < 0f) side = -side;
            // inside its ring: turn more away; outside: hold the circle
            float k = d < tr * node.envelopeMargin ? -0.3f : 0.2f;
            F.destination(s) = (Me + (to * k + side).normalized * 3000f).ToGlobalPosition();
            if (Now - energyLog > 15f)
            {
                energyLog = Now;
                Plugin.Decision(ac, $"ENERGY STANDOFF: {wi.weaponName} reaches {wr / 1000f:F1} km, {t.unitName} only {tr / 1000f:F1} km -> circle outside its reach, turret on it");
            }
        }

        internal string Status()
        {
            string t = F.currentTarget(s) != null ? F.currentTarget(s).unitName : "-";
            string w = ac.weaponManager.currentWeaponStation?.WeaponInfo != null ? ac.weaponManager.currentWeaponStation.WeaponInfo.weaponName : "-";
            string layer = mode != TMode.None ? mode.ToString() : F.ModeName(F.Mode(s));
            if (salvoLeft > 0) layer += $" (salvo {salvoLeft})";
            if (huntSite != null) layer += $", hunting {huntSite.unitName}";
            return $"{layer} | target {t} | weapon {w}";
        }
    }
}
