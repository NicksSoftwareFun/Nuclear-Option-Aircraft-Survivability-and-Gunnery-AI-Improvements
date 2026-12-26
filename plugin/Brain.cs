using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace AIPilotTuning
{
    /// Extra attack modes layered over the stock AI. While one is active the stock attack-mode logic is skipped;
    /// stock missile evasion always keeps running on top.
    internal enum TMode { None, Egress, Reposition, PopUp, StandoffHold, Home, Seek, Recon, Crank, LineUp, Extend, Station }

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
        // 0.8.64: re-plans that found no release point for the same target (a Vagrant circled a carrier group for minutes)
        private Unit noPointT; private int noPointN; private float noPointFirst;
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
        private bool salvoDegraded, egressAfterSalvo, salvoRippling;
        // mixed salvo: a second weapon type fired in turn with the first, so gun point defence faces two kinds of munition
        private WeaponStation mixStation;
        private int mixLeft, mixFired;
        private bool mixTurn, mixWaitLogged;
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
        internal Missile ecmHold;
        internal GlobalPosition beamSource;
        internal float beamUntil = -1f;
        internal float jinkStart = -100f, lastImpact = 100f;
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
        // 0.8.34: arrivals at a planned release point per target: {ammo at arrival, count}
        private readonly Dictionary<Unit, int[]> rpTries = new Dictionary<Unit, int[]>();

        internal bool Skipped(Unit u) => u != null && skipUntil.TryGetValue(u, out float t) && Now < t;

        /// The re-plan budget is per target: when it runs out, drop that target (and anything it covers) for
        /// 3 minutes and go after other targets or the objective. Only go home after giving up on several in a row.
        private float lastGiveUp = -100f, gunPhaseAt = -100f;
        private int AamLeft()
        {
            int n = 0;
            foreach (WeaponStation w in ac.weaponStations)
                if (w != null && OppAam.IsAam(w.WeaponInfo)) n += w.Ammo;
            return n;
        }

        /// Nearest enemy aircraft our side tracks (own tracks only), within range.
        private bool EnemyAircraftWithin(float range, out Unit foe)
        {
            foe = null;
            if (HQ == null) return false;
            float best = range;
            foreach (var kv in HQ.trackingDatabase)
            {
                if (!kv.Value.TryGetUnit(out Unit u) || !(u is Aircraft) || u.disabled || u.NetworkHQ == null || u.NetworkHQ == HQ) continue;
                if (!HQ.TryGetKnownPosition(u, out GlobalPosition g)) continue;
                float d = Vector3.Distance(g.ToLocalPosition(), Me);
                if (d < best) { best = d; foe = u; }
            }
            return foe != null;
        }

        private int airStays; private float airStayAt = -1000f;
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
            // 0.8.34: breaking off an aircraft is not a failed strike: it doesn't count toward going home
            Unit gt = planTarget != null && !planTarget.disabled ? planTarget : F.currentTarget(s);
            bool airGiveUp = gt is Aircraft;
            // one give-up per re-plan cycle: repeated calls within seconds are the same failure, not new targets
            if (Now - lastGiveUp > 10f && !airGiveUp) giveUps++;
            lastGiveUp = Now;
            // missiles and bombs gone but guns loaded: strafe what isn't covered by real air defence before going home
            if (Memory.MunitionsLeft(ac) <= 0 && Guns.DedicatedRoundsLeft(ac, out WeaponInfo gw) > 0 && Now - gunPhaseAt > 60f)
            {
                gunPhaseAt = Now;
                giveUps = 0;
                Resume($"{why}; missiles and bombs gone, {gw.weaponName} still loaded -> GUN RUNS on targets away from dedicated air defence");
                return;
            }
            // under joker the job is "finish this one and go home"; a give-up means
            // it can't be finished, so go home instead of re-planning round the same covered targets until bingo
            if (fuelJoker && !airGiveUp)
            {
                GoHome($"{why}; fuel joker ({Fuel.Level(ac) * 100f:F0}%) and this job can't be finished -> home");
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
                // 0.8.41: MunitionsLeft counts air-to-ground stores only, so a pure air-to-air fighter went home after one
                // Scythe with both enemy fighters still airborne (BVR Revoker R9 run 1). Fighters with AAMs left and an enemy
                // aircraft known within 80 km stay in the fight under the stock air-to-air logic. Vagrant and Compass
                // (antiAir 0.62) go home; Alkyon (0.7) has air-to-air loadouts and goes hunting -> gate at 0.68.
                // Cold Front (Dec 24): Hammerhead #1728 went "stay in the air fight" -> chase a Chicane into an IR SAM
                // emplacement's reach -> egress -> re-plan 13 times. Three of these in 5 minutes without a release: go home.
                if (Now - airStayAt > 300f) airStays = 0;
                bool airLoop = airStays >= 3;
                if (Memory.MunitionsLeft(ac) <= 0 && ac.definition != null && ac.definition.roleIdentity.antiAir >= 0.68f && AamLeft() > 0 && EnemyAircraftWithin(80000f, out Unit foe) && !airLoop)
                {
                    airStays++; airStayAt = Now;
                    giveUps = 0;
                    SetMode(TMode.None, null);
                    Plugin.Decision(ac, $"{why}; no ground target, but {AamLeft()} air-to-air missiles left and {foe.unitName} known at {Vector3.Distance(foe.transform.position, Me) / 1000f:F1} km -> stay in the air fight");
                    return;
                }
                GoHome($"{why}; gave up on {giveUps} targets in a row without a release");
                return;
            }
            Resume($"{why} -> skip {(dropped.Count == 0 ? "it" : string.Join(", ", dropped.Distinct()))} for 3 min, look for other targets or the objective");
        }



        // ------------------------------------------------------------------ gunfire (0.8.19)
        // aircraft only reacted to missiles. Anvils (57 mm proximity shells, 6 km) shot down 7 on their
        // approach in the 0.8.17 match without any reaction. Bullets aimed at us now count like a launch.
        private float gunWarnAt = -100f;
        private Unit lastGunner;

        internal bool inCombat;

        private Unit seenGunner;
        private float seenAt = -100f, seenSince = -100f;

        /// Called for every round fired at us, hit or miss. Human limits the pilot only notices fire from
        /// a gun with a clear line to us (tracers, muzzle flash), and only after a reaction time that scales with
        /// skill (about 1.2 s at skill 1, 2 s at 0, 0.6 s at 2); a burst shorter than that goes unnoticed.
        internal void OnGunfire(Unit shooter, WeaponInfo wi)
        {
            if (node == null || shooter == null || shooter.disabled || !inCombat) return;
            if (shooter != seenGunner || Now - seenAt > 1.5f)
            {
                Vector3 eye = shooter.transform.position + Vector3.up * 3f;
                if (!Geo.Los(eye, Me)) return;
                seenGunner = shooter; seenSince = Now;
            }
            seenAt = Now;
            if (Now - seenSince < Mathf.Lerp(2f, 0.6f, Mathf.Clamp01(node.skill / 2f))) return;
            ReactGunfire(shooter, wi);
        }

        private void ReactGunfire(Unit shooter, WeaponInfo wi)
        {
            if (Now - gunWarnAt < 3f && shooter == lastGunner) return;
            gunWarnAt = Now; lastGunner = shooter;
            Heat.AddFrom(HQ, shooter, Me, 0.4f, 2000f);
            float d = Vector3.Distance(shooter.transform.position, Me);
            Plugin.Decision(ac, $"UNDER GUNFIRE: {shooter.unitName} {wi?.weaponName} from {d / 1000f:F1} km, {ac.radarAlt:F0} m above ground (seen {Now - seenSince:F1} s after it opened fire)");
            if (shooter is Aircraft && GunReply(shooter, d)) return;
            if (!(shooter is Aircraft))
            {
                Harass(shooter, "gunfire");
                if (ShootBack(shooter, null, wi)) return;
            }
            Unit target = F.currentTarget(s);
            int m = F.Mode(s);
            bool attacking = target != null && !target.disabled && mode == TMode.None && m != F.NoTarget && m != F.BreakOffAttack && salvoLeft <= 0 && mixLeft <= 0;
            if (attacking) { decisionCooldown = 0f; React(shooter, d, "gunfire"); return; }
            if (mode == TMode.Egress || mode == TMode.Crank || mode == TMode.PopUp || laserState != 0) return;
            // flying past it (to a release point, home, searching): get out of its reach, then carry on
            StartEgress(shooter);
        }

        // ------------------------------------------------------------------ stuck circling (0.8.19)
        // 0.8.17 Escalation: Compasses, a Vagrant, Medusas and Hammerheads circled one spot for 5-40 min without firing,
        // in plugin modes and in stock ones. Every 5 s keep where we are; 150 s inside 3 km with no weapon fired = stuck.
        private readonly Queue<GlobalPosition> trail = new Queue<GlobalPosition>();
        private float trailAt = -100f;
        private int trailAmmo = -1;
        private int stuckCount;

        private int AmmoTotal()
        {
            int n = 0;
            foreach (WeaponStation ws in ac.weaponStations) if (ws != null) n += ws.Ammo;
            return n;
        }

        private bool StuckCheck()
        {
            if (Now - trailAt < 5f && Now >= trailAt) return false;
            trailAt = Now;
            int ammo = AmmoTotal();
            if (ammo != trailAmmo || ac.radarAlt < 20f || mode == TMode.Station || mode == TMode.StandoffHold) { trailAmmo = ammo; trail.Clear(); return false; }
            trail.Enqueue(ac.GlobalPosition());
            if (trail.Count < 30) return false;
            while (trail.Count > 30) trail.Dequeue();
            Vector3 c = Vector3.zero;
            foreach (GlobalPosition g in trail) c += g.ToLocalPosition();
            c /= trail.Count;
            float r = 0f;
            foreach (GlobalPosition g in trail) r = Mathf.Max(r, Geo.FlatDist(g.ToLocalPosition(), c));
            if (r > 3000f) return false;
            trail.Clear();
            stuckCount++;
            Unit t = F.currentTarget(s);
            string where = mode != TMode.None ? mode.ToString() : F.ModeName(F.Mode(s));
            if (t != null && !t.disabled) skipUntil[t] = Now + 180f;
            if (Radar())
            {
                StartStation(c, $"STUCK: circled inside {r / 1000f:F1} km for 150 s in {where} without firing");
                return true;
            }
            Resume($"STUCK: circled inside {r / 1000f:F1} km for 150 s in {where} without firing{(t != null ? $" -> skip {t.unitName} for 3 min" : "")}, look again");
            return true;
        }

        private static readonly System.Reflection.FieldInfo fuelField = HarmonyLib.AccessTools.Field(typeof(AIPilotCombatModes), "fuelChecker");
        private static readonly System.Reflection.MethodInfo hasFuel = fuelField != null ? HarmonyLib.AccessTools.Method(fuelField.FieldType, "HasEnoughFuel") : null;

        /// The stock combat state checks fuel in its own mode steps, which our modes replace.
        private bool FuelOk()
        {
            try
            {
                object fc = fuelField?.GetValue(s);
                return fc == null || hasFuel == null || (bool)hasFuel.Invoke(fc, null);
            }
            catch { return true; }
        }

        /// Radar / electronic-warfare aircraft (Medusa with jamming pods, radar-dish Mercators).
        private bool Radar()
        {
            if (Jamming.HasPods(ac) || (ac.definition?.jsonKey != null && ac.definition.jsonKey.StartsWith("EW"))) return true;
            // radar-dish Mercator (SpectralEye AEW Radar) or any carried radar system
            foreach (WeaponStation ws in ac.weaponStations)
            {
                WeaponInfo wi = ws?.WeaponInfo;
                if (wi != null && !wi.missile && !wi.gun && wi.weaponName != null && wi.weaponName.Contains("Radar")) return true;
            }
            return false;
        }

        // radar aircraft hold station in a big figure 8, not tight circles. Two lobe points 2 x 6 km
        // apart across the threat axis; at each one the autopilot turns back for the other, alternating turn direction.
        private GlobalPosition stationA, stationB;
        private bool stationToA;
        private float stationUntil;
        private bool stationHigh;

        private Unit SurfaceThreatNear(float k)
        {
            foreach (Threat t in Threats)
                if (!t.fighter && Geo.FlatDist(t.pos, Me) < t.range * k) return t.unit;
            return null;
        }

        /// From here toward the home base in 5 km steps (up to 60 km): the first point no known air defence reaches.
        private Vector3 SafeStationPoint()
        {
            Airbase ab = F.nearestAirbase(s);
            Vector3 home = ab != null ? ab.center.position : Me;
            Vector3 dir = Geo.Flat(home - Me);
            float len = Mathf.Min(dir.magnitude, 60000f);
            dir = dir.sqrMagnitude > 1f ? dir.normalized : Vector3.zero;
            for (float d = 0f; d <= len; d += 5000f)
            {
                Vector3 p = Me + dir * d;
                bool ok = true;
                foreach (Threat t in Threats) if (!t.fighter && Geo.FlatDist(t.pos, p) < t.range * 1.3f) { ok = false; break; }
                if (ok && Heat.Hot(HQ, p)) ok = false;
                if (ok) return p;
            }
            return Me + dir * len;
        }

        private void StartStation(Vector3 c, string why)
        {
            Vector3 axis = Vector3.right;
            Unit th = ClosestThreat();
            if (th != null) { Vector3 to = Geo.Flat(th.transform.position - c); if (to.sqrMagnitude > 1f) axis = Vector3.Cross(Vector3.up, to.normalized); }
            float half = Mathf.Max(6000f, ac.speed * ac.speed / (9.81f * 2.5f) * 2.5f);
            stationA = (c + axis * half).ToGlobalPosition();
            stationB = (c - axis * half).ToGlobalPosition();
            stationToA = Vector3.Dot(axis, ac.transform.forward) > 0f;
            stationUntil = Now + 180f;
            stationHigh = false;
            F.allowTargetAssessment(s) = false;
            SetMode(TMode.Station, $"{why} -> hold station in a figure 8, {half * 2f / 1000f:F0} km across, 3 min, then look again");
        }

        private void CheckStation()
        {
            ControlInputs ci = F.controlInputs(s);
            if (ci != null) ci.throttle = P.cruiseThrottle;
            F.aimEffort(s) = 0.35f;
            F.followTerrain(s) = true;
            F.aimVelocity(s) = true;
            // well back from the front, radar aircraft go high so the radar sees further
            bool safe = SurfaceThreatNear(1.3f) == null;
            F.targetHeight(s) = safe ? 4000f : Mathf.Max(MinAlt + 100f, 300f);
            if (safe != stationHigh) { stationHigh = safe; Plugin.Decision(ac, safe ? "STATION: no known air defence reaches us -> climb to 4,000 m for the radar" : "STATION: inside a known air defence ring -> down to 300 m"); }
            if (Now > stationUntil) Resume("Station time over -> look for work");
        }

        private Vector3 StationDir()
        {
            Vector3 goal = (stationToA ? stationA : stationB).ToLocalPosition();
            if (Geo.FlatDist(goal, Me) < 1500f) { stationToA = !stationToA; goal = (stationToA ? stationA : stationB).ToLocalPosition(); }
            return Geo.Flat(goal - Me).normalized;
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
            return u == null ? 0f : u is Aircraft ? u.GetMaxRangeAntiAir() : Memory.SiteRange(u);
        }

        /// A known threat that could engage point p: inside its range and with terrain line of sight to it.
        private Unit InEnvelope(Vector3 p, float margin, Unit ignore = null, Unit ignoreSite = null, bool masking = true, bool skipShips = false)
        {
            foreach (Threat t in Threats)
            {
                if (t.fighter || t.unit == ignore || (skipShips && t.unit is Ship)) continue;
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

        private bool GunCovered(Vector3 p)
        {
            foreach (Threat t in Threats)
            {
                if (!t.gunAA || Geo.FlatDist(t.pos, p) >= t.range * 1.1f) continue;
                // fine when terrain hides the release point (and so the approach) from the guns
                Vector3 eye = t.pos; eye.y = Geo.Ground(eye) + 5f;
                if (Geo.Los(eye, p)) return true;
            }
            return false;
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

        private float samPickAt = -100f;
        private float layerLog = -100f;

        /// Anti-radiation missiles aboard (they home on the radar, so the deep hunt is their job).
        private bool HasArm()
        {
            foreach (WeaponStation w in ac.weaponStations)
                if (Usable(w) && w.WeaponInfo.missile && w.WeaponInfo.targetRequirements.minRadar > 0f) return true;
            return false;
        }

        /// Who hunts a covering radar SAM first: anti-radiation shooters, jammer aircraft, or a saturating salvo (8+ guided
        /// missiles) that reaches its release ring without crossing another known threat's reach.
        private bool SeadShooter(int ringsOnTheWay) => !Tune.SamFirstSeadOnly.Value || HasArm() || Jamming.HasPods(ac) || (SamMissiles() >= Tune.SamFirstMinMissiles.Value && ringsOnTheWay == 0);

        /// Known surface threats (not 'skip') whose reach the flat leg a -> b passes through: how many layers of the
        /// enemy's defence lie between us and a release point. Own tracks only.
        internal int RingsCrossed(Vector3 a, Vector3 b, Unit skip)
        {
            int n = 0;
            Vector3 fa = Geo.Flat(a), fb = Geo.Flat(b), ab = fb - fa;
            float len2 = Mathf.Max(ab.sqrMagnitude, 1f);
            foreach (Threat t in Threats)
            {
                if (t.fighter || t.unit == null || t.unit == skip || t.unit.disabled) continue;
                Vector3 c = Geo.Flat(t.pos);
                if ((c - fa).magnitude < t.range * 0.9f) continue; // already inside it where we are: not a layer ahead
                float k = Mathf.Clamp01(Vector3.Dot(c - fa, ab) / len2);
                if ((fa + ab * k - c).magnitude < t.range * 0.9f) n++;
            }
            return n;
        }

        private bool samPicked;

        /// A radar SAM whose reach covers the targets we want keeps shooting at us through the whole attack. When we carry
        /// enough missiles that can hurt it, it is the first target, before the vehicles it protects.
        private void PickCoveringSam()
        {
            if (Nuke.Sortie(ac)) { huntSite = null; return; }
            if (samPicked && huntSite != null && Skipped(huntSite)) { huntSite = null; samPicked = false; }
            if (!node.samFirst || !Tune.SamFirstOn.Value || huntSite != null || Now - samPickAt < 5f) return;
            samPickAt = Now;
            Unit best = null;
            float bd = 40000f;
            int covered = 0;
            List<Unit> targets = null;
            foreach (Threat t in Threats)
            {
                if (t.fighter || t.range < 8000f || t.unit == null || t.unit.disabled || !t.unit.HasRadarEmission() || Skipped(t.unit)) continue;
                if (!HQ.IsTargetPositionAccurate(t.unit, 100f)) continue;
                float d = Geo.FlatDist(t.pos, Me);
                if (d >= bd) continue;
                int n = 0;
                foreach (WeaponStation w in ac.weaponStations)
                    if (Usable(w) && w.WeaponInfo.missile && !w.WeaponInfo.laserGuided && SurfaceAttack(t.unit, w.WeaponInfo)
                        && w.WeaponInfo.armorTierEffectiveness >= t.unit.definition.armorTier && Opportunity(w, t.unit) > 0f) n += w.Ammo;
                if (n < 4) continue;
                targets = targets ?? Candidates();
                int c = 0;
                foreach (Unit u in targets) if (u != t.unit && TrackedPos(u, out Vector3 up) && Geo.FlatDist(up, t.pos) < t.range) c++;
                if (c == 0) continue;
                best = t.unit; bd = d; covered = c;
            }
            if (best == null) return;
            // 0.8.49 peel the onion: the deep hunt for a radar SAM is for dedicated SEAD shooters only. Light strikers
            // (Compass, Vagrant, Brawler, Cricket...) flew past emplacements, IR SAMs and guns toward a Boltstrike and died.
            int deep = 0;
            if (TrackedPos(best, out Vector3 bpos)) deep = RingsCrossed(Me, bpos + Geo.Flat(Me - bpos).normalized * HuntRing, best);
            if (!SeadShooter(deep))
            {
                if (Now - layerLog > 30f)
                {
                    layerLog = Now;
                    Plugin.Decision(ac, $"LAYER: skip deep hunt for {best.unitName} ({deep} other threat rings on the way, {SamMissiles()} guided missiles, no anti-radiation missile) -> outer targets first");
                }
                return;
            }
            huntSite = best;
            samPicked = true;
            Plugin.Decision(ac, $"SAM FIRST: {best.unitName} covers {covered} of the targets we know of -> destroy it before them");
        }

        /// The hunted radar SAM out-ranges the release ring: come in behind terrain and fire everything from closer, so the
        /// salvo arrives together and gets past the point defence.
        private bool MaskedHunt(Unit u) => node.samFirst && u != null && u == huntSite && ThreatRange(u) > 8000f;
        private const float HuntRing = 9500f;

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
            // loop scan (Dec 24): Compass #1500 and Crickets #1558/#1206 hunted the Boltstrike in a plan / R9 launch / egress
            // cycle, 5 egresses, no release. Hunting a radar SAM follows the SAM FIRST rule (ARM, jammer pods or a big
            // salvo), and a site we dropped for 3 min stays dropped.
            bool samSite = ThreatRange(k) > 8000f;
            if (node.nuisanceAfter > 0 && n == node.nuisanceAfter && ((samSite && !SeadShooter(0)) || (skipUntil.TryGetValue(k, out float su) && Now < su)))
            {
                Plugin.Decision(ac, $"HUNT declined: {k.unitName} has harassed us {n} times, but {(samSite && !SeadShooter(0) ? "we carry no anti-radiation missiles, jammer pods or big salvo for a radar SAM" : "it is dropped for now")} -> keep clear");
                return;
            }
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
            inCombat = true;
            if (mode != TMode.None && mode != TMode.Home && !FuelOk())
            {
                SetMode(TMode.None, "Fuel low -> landing");
                F.ToLanding(s);
                return true;
            }
            if (FuelTick()) return true;
            if (StuckCheck()) return true;
            if (huntSite != null && huntSite.disabled) { Plugin.Decision(ac, $"{huntSite.unitName} destroyed, hunt over"); huntSite = null; }
            PickCoveringSam();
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
                case TMode.Extend: CheckExtend(); break;
                case TMode.Station: CheckStation(); break;
            }
            return mode != TMode.None;
        }

        /// Every physics frame while a layer mode is active (instead of the stock attack-mode run).
        private float groundLog = -100f;

        /// Every plugin mode: if the flight path reaches the minimum height within 4 s, hold height and follow terrain.
        /// 0.8.19: also roll the wings level first (a pull at 80 deg bank only tightens the turn: Medusa and Cricket
        /// crashes in the 0.8.17 Escalation) and go to full power.
        private void GroundGuard()
        {
            if (ac.rb == null) return;
            float vy = ac.rb.linearVelocity.y;
            float roll = Mathf.Abs(Mathf.DeltaAngle(0f, ac.transform.eulerAngles.z));
            bool sinking = vy < -5f && ac.radarAlt + vy * 4f < MinAlt * 0.6f;
            bool bankedLow = vy < -3f && roll > 60f && ac.radarAlt + vy * 6f < MinAlt + 40f;
            if (!sinking && !bankedLow) return;
            F.targetHeight(s) = Mathf.Max(F.targetHeight(s), MinAlt + 60f);
            F.followTerrain(s) = true;
            ControlInputs ci = F.controlInputs(s);
            if (ci != null) ci.throttle = 1f;
            // steer straight ahead: the autopilot rolls level and the lift goes back to holding us up
            F.destination(s) = (Me + Geo.Flat(ac.transform.forward).normalized * 3000f).ToGlobalPosition();
            if (Now - groundLog > 10f) { groundLog = Now; Plugin.Decision(ac, $"GROUND: sinking {-vy:F0} m/s at {ac.radarAlt:F0} m above ground, {roll:F0} deg bank, in {mode} -> wings level, full power, pull up"); }
        }

        private float speedLog = -100f;
        private bool lowEnergy;

        /// 0.8.17 Escalation: in plugin modes aircraft bled from 450 to 150 km/h in long turns at cruise power and stalled
        /// in (Revoker, Hammerhead, Darkreach, 2 Crickets). Below 1.25x take-off speed: full power, gentler turns; below
        /// 1.1x: wings level until the speed comes back.
        private void SpeedGuard()
        {
            if (P == null || P.takeoffSpeed < 20f || ac.rb == null) return;
            float v = ac.speed, floor = P.takeoffSpeed * 1.25f;
            if (v > floor * 1.08f) { lowEnergy = false; return; }
            if (v > floor && !lowEnergy) return;
            ControlInputs ci = F.controlInputs(s);
            if (ci != null) ci.throttle = 1f;
            F.aimEffort(s) = Mathf.Min(F.aimEffort(s), 0.35f);
            if (v < P.takeoffSpeed * 1.1f) F.destination(s) = (Me + Geo.Flat(ac.transform.forward).normalized * 3000f).ToGlobalPosition();
            if (!lowEnergy && Now - speedLog > 10f) { speedLog = Now; Plugin.Decision(ac, $"SPEED: {v * 3.6f:F0} km/h (take-off speed {P.takeoffSpeed * 3.6f:F0}) in {mode} -> full power, gentle turns until the speed is back"); }
            lowEnergy = true;
        }

        private float bankLog = -100f;

        /// 0.8.29 match: 305 of 351 GROUND recoveries came in Egress/Reposition turns, median 84 deg bank at 169 m.
        /// 0.8.31 (softer aimEffort) and 0.8.32 (destination at most 10-25 deg off the nose) did not limit the bank: the
        /// stock autopilot (AutopilotPlane.AutoAim) rolls the lift vector straight at the waypoint whatever its distance
        /// off the nose, and the combat state passes it bankAllowed = 180. Its own low-altitude limit only starts below
        /// ~300 m and allows ~100 deg at 150 m. Below 300 m in these turns we pass a real bank limit instead (Hooks:
        /// AutopilotPlane_AutoAim): 60 deg, 45 deg while sinking.
        /// 0.8.34 (Inverno, 0.8.33): GROUND still fired at a median 85 deg bank. The cap only applied below 300 m radar
        /// altitude, but 86 of 125 Egress GROUND triggers came above 300 m (median 338 m, sinking 20-40 m/s): the
        /// aircraft rolled past 80 deg while the cap was off, then GroundGuard caught it on the way down. The stock
        /// autopilot's own limit (Lerp(45,180) over 50-300 m of radar altitude + 3 s of sink) allows ~150 deg there.
        /// Now: in every plugin mode, while radar altitude + 6 s of sink is below 1200 m, 60 deg (45 sinking > 3 m/s).
        internal float BankCap = 180f;
        internal float CurrentBankCap() => mode == TMode.None ? 180f : BankCap;   // issue #2: the low-level cap outlived the plugin mode, stock FinalTurn could not bank and circled
        // diagnostics: what the AutoAim prefix last saw (Hooks.AutopilotPlane_AutoAim)
        internal float aimCallAt = -100f, aimBankIn, aimBankOut;
        private int bankDiag;
        private float evadeBankLog = -100f;

        private void BankGuard()
        {
            BankCap = 180f;
            if (mode == TMode.None || ac.rb == null) return;
            float vy = ac.rb.linearVelocity.y;
            float proj = ac.radarAlt + Mathf.Min(vy, 0f) * 6f;
            if (proj > 1200f) return;
            // 0.8.37: a missile inbound at us -> evasive turns keep full roll unless the ground is close (< 300 m in 6 s)
            if (F.Evade(s) != F.EvadeNone && proj >= 300f)
            {
                if (Now - evadeBankLog > 10f) { evadeBankLog = Now; Plugin.Decision(ac, $"BANK FREE: missile inbound, {ac.radarAlt:F0} m, sink {-vy:F0} m/s -> no bank limit for the evasion"); }
                return;
            }
            BankCap = vy < -3f ? Tune.BankCapSinking.Value : Tune.BankCapLow.Value;
            float roll = Mathf.Abs(Mathf.DeltaAngle(0f, ac.transform.eulerAngles.z));
            if (roll > 70f && Now - bankLog > 10f)
            {
                bankLog = Now;
                Plugin.Decision(ac, $"BANK: {roll:F0} deg at {ac.radarAlt:F0} m in {mode} -> bank limited to {BankCap:F0} deg");
                // first 40 per aircraft: did the stock autopilot actually get the cap this frame?
                if (bankDiag++ < 40)
                    Plugin.Decision(ac, $"BANK DIAG: AutoAim prefix {(Now - aimCallAt < 0.5f ? $"ran {Now - aimCallAt:F2} s ago" : $"NOT CALLED for {Now - aimCallAt:F1} s")}, bankAllowed in {aimBankIn:F0} -> out {aimBankOut:F0}, roll rate {(ac.rb.angularVelocity.magnitude * Mathf.Rad2Deg):F0} deg/s, sink {-vy:F0} m/s, effort {F.aimEffort(s):F2}");
            }
        }

        internal void RunMode()
        {
            if (pushSam != null && PushTick(F.currentTarget(s), false)) return;
            RunModeSteer();
            BankGuard();
            SpeedGuard();
            GroundGuard();
        }

        private void RunModeSteer()
        {
            Vector3 dir;
            switch (mode)
            {
                case TMode.Egress: dir = EgressDir(); break;
                case TMode.Reposition: if (ApproachScout()) return; dir = RouteDir(attackPoint); break;
                case TMode.Home:
                    Airbase ab = F.nearestAirbase(s);
                    dir = ab != null ? RouteDir(ab.center.position) : EgressDir();
                    break;
                case TMode.StandoffHold: dir = HoldDir(); break;
                case TMode.Seek: dir = seekDir; break;
                case TMode.Crank: dir = CrankDir(); break;
                case TMode.LineUp: dir = lineUpTarget != null && TrackedPos(lineUpTarget, out Vector3 lp) ? Geo.Flat(lp - Me).normalized : Geo.Flat(ac.transform.forward).normalized; break;
                case TMode.Extend: dir = extendDir; break;
                case TMode.Station: dir = StationDir(); break;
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
            if (node.turnForCover && Cover(v, out Vector3 cov, out _))
            {
                routeCache = cov;
                return routeCache;
            }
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

        private float coverT = -100f, coverSecs, coverLogT = -100f;
        private Vector3 coverDir;
        private bool coverOk;

        /// The turn that puts terrain between us and every known air defence soonest: fly each heading ahead (turn at 4 g,
        /// come down to minimum height) and take the one hidden first for 3 s. Known sites only, own-side tracks.
        internal bool Cover(Vector3 away, out Vector3 dir, out float secs)
        {
            if (Now - coverT < 1f && Now >= coverT) { dir = coverDir; secs = coverSecs; return coverOk; }
            coverT = Now;
            coverOk = false; coverDir = Vector3.zero; coverSecs = 99f;
            dir = coverDir; secs = coverSecs;
            var sites = new List<KeyValuePair<Vector3, float>>();
            foreach (Threat t in Threats)
            {
                if (t.fighter || Geo.FlatDist(t.pos, Me) > t.range + 3000f) continue;
                Vector3 tp = t.pos;
                tp.y = Geo.Ground(tp) + 10f;
                sites.Add(new KeyValuePair<Vector3, float>(tp, t.range));
            }
            if (sites.Count == 0) return false;
            const int steps = 16;
            Vector3 v0 = Geo.Flat(ac.rb.linearVelocity);
            float spd = Mathf.Max(v0.magnitude, 100f);
            float a0 = Mathf.Atan2(v0.x, v0.z);
            float rate = 9.81f * 3.87f / spd;
            float low = MinAlt + 20f;
            float best = float.MaxValue;
            for (int k = 0; k < 16; k++)
            {
                float head = k * Mathf.PI / 8f, a = a0, agl = ac.radarAlt;
                Vector3 p = Me;
                int hidden = 0;
                float first = -1f;
                for (int i = 1; i <= steps; i++)
                {
                    if (best < i - 3.5f) break;
                    float d = Mathf.DeltaAngle(a * Mathf.Rad2Deg, head * Mathf.Rad2Deg) * Mathf.Deg2Rad;
                    a += Mathf.Clamp(d, -rate, rate);
                    p += new Vector3(Mathf.Sin(a), 0f, Mathf.Cos(a)) * spd;
                    agl = Mathf.Max(low, agl - 35f);
                    Vector3 q = p;
                    q.y = Geo.Ground(p) + agl;
                    bool seen = false;
                    foreach (var site in sites)
                        if (Geo.FlatDist(site.Key, q) < site.Value && Geo.Los(site.Key, q)) { seen = true; break; }
                    if (seen) { hidden = 0; continue; }
                    if (++hidden == 3) { first = i - 2; break; }
                }
                if (first < 0f) continue;
                Vector3 hd = new Vector3(Mathf.Sin(head), 0f, Mathf.Cos(head));
                float cost = first - Vector3.Dot(hd, away) * 1.5f;
                if (cost >= best) continue;
                best = cost; coverOk = true; coverDir = hd; coverSecs = first;
            }
            dir = coverDir; secs = coverSecs;
            if (coverOk && coverSecs > 1.5f && Now - coverLogT > 15f)
            {
                coverLogT = Now;
                Plugin.Decision(ac, $"COVER: heading {Mathf.Repeat(Mathf.Atan2(coverDir.x, coverDir.z) * Mathf.Rad2Deg, 360f):F0} puts terrain between us and every known air defence in {coverSecs:F0} s -> turn there");
            }
            return coverOk;
        }

        /// Heading toward goal that keeps the next few km out of known covered zones (in range + line of sight).
        private Vector3 RouteDir(Vector3 goal)
        {
            if (Now - routeCacheT < 0.5f && Now >= routeCacheT) return routeCache;
            Vector3 d0 = Geo.Flat(goal - Me);
            float dist = d0.magnitude;
            d0 = dist > 1f ? d0 / dist : Geo.Flat(ac.transform.forward).normalized;
            // the goal itself was checked when it was picked: close to it, go straight there (0.8.17: Compasses and the
            // Vagrant circled a release point for minutes, every probe toward it bending the route away)
            if (dist < 4000f) { routeCacheT = Now; routeCache = d0; return d0; }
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
                    if (InEnvelope(p, 1f) != null || Heat.Hot(HQ, p)) { ok = false; break; }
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

        // ------------------------------------------------------------------ push, shoot, leave (0.8.36)
        // "Flying inside an air defense network is going to be a fact of life sometimes ... They should
        // be able to push inside for a shot, ecm, and then leave." Inside a known SAM ring that can see us: commit to the
        // attack if the shot comes within an exposure budget (skill-scaled, half against short-range SAMs, counting time
        // already inside), stay committed through locks and launches (stock evasion defends: beam + ECM in the notch),
        // then leave the ring after the shot or when the budget is spent. ECM is defensive only no ECM here.
        private Unit pushSam, pushTarget;
        private float pushEnd, pushBudget;
        private readonly Dictionary<Unit, float> pushLastRun = new Dictionary<Unit, float>();
        // 0.8.66: SAMs whose last run on them ended with no shot and no lock or launch on us (shorter cooldown)
        private readonly HashSet<Unit> pushQuiet = new HashSet<Unit>();
        private Unit pushContact;
        private readonly Dictionary<Unit, float> insideSince = new Dictionary<Unit, float>();
        private readonly Dictionary<Unit, float> pushRefused = new Dictionary<Unit, float>(); // target -> time decided "no"

        private float PushBudgetFor(Unit sam, float rng)
        {
            float sk = Mathf.Clamp(node.skill, 0f, 2f);
            float b = sk <= 1f ? Mathf.Lerp(Plugin.PushBudget0.Value, Plugin.PushBudget1.Value, sk) : Mathf.Lerp(Plugin.PushBudget1.Value, Plugin.PushBudget2.Value, sk - 1f);
            if (rng <= 15000f) b *= Plugin.PushShortFactor.Value;
            return b;
        }

        /// Seconds until the current weapon can release on the target: gap to its range (or to the planned release
        /// point) over closing speed, plus time to line up and, if hidden, to climb for line of sight.
        private float TimeToShot(Unit target, WeaponStation st)
        {
            if (target == null || st == null || st.WeaponInfo == null || st.Ammo <= 0 || ac.rb == null) return 999f;
            float d = F.targetDist(s);
            float gap;
            if (planTarget == target && mode == TMode.Reposition) gap = Geo.FlatDist(attackPoint, Me);
            else gap = Mathf.Max(0f, d - st.WeaponInfo.targetRequirements.maxRange * 0.9f);
            Vector3 dir = TrackedPos(target, out Vector3 tp) ? (tp - Me).normalized : ac.transform.forward;
            float closure = Mathf.Max(Vector3.Dot(ac.rb.linearVelocity, dir), 60f);
            if (target is Aircraft && target.rb != null) closure = Mathf.Max(closure - Vector3.Dot(target.rb.linearVelocity, dir), 60f);
            float t = gap / closure + F.targetAngle(s) / 30f;
            if (F.targetObscured(s)) t += 5f;
            return t;
        }

        /// True when the attack goes on (committed push); false = old break-off rule.
        private bool TryPush(Unit sam, Unit target, WeaponStation st, float dist, float rng, string why)
        {
            if (target == null || st == null) return false;
            // 0.8.66 (Reprisal): an A-19 committed a push on the StratoLance missile itself
            if (target is Missile) return false;
            if (!insideSince.ContainsKey(sam) || Now - insideSince[sam] > 120f) insideSince[sam] = Now;
            float tts = TimeToShot(target, st);
            if (pushSam != null && pushTarget == target)
            {
                // committed: locks and launches don't cancel while the shot is still coming
                if (why == "missile launch" && tts <= Plugin.ShootFirstSeconds.Value && dist > Plugin.ShootFirstMissileKm.Value * 1000f && F.targetDist(s) <= st.WeaponInfo.targetRequirements.maxRange)
                {
                    Plugin.Decision(ac, $"PUSH: missile from {sam.unitName} at {dist / 1000f:F1} km, shot {tts:F0} s away -> SHOOT FIRST ({st.WeaponInfo.weaponName}), then defend");
                    QuickRelease(st, target, true);
                    return true;
                }
                if (why == "missile launch") Plugin.Decision(ac, $"PUSH: missile from {sam.unitName} at {dist / 1000f:F1} km, shot {tts:F0} s away -> defend (beam, notch ECM), back in while the budget lasts ({pushEnd - Now:F0} s)");
                return true;
            }
            if (pushSam != null) return true; // already committed on another ring for this target run
            // 0.8.46: cycle 7, a Revoker on an air-to-air sortie with no air target left took a 20 mm cannon run at the MSV
            // Radar inside its R9 ring and was shot down. A fighter's cannon against a ground target is never worth a push
            // into a radar SAM ring; strike sorties (ground stores) keep their rule.
            if (!StrikeSortie && !Expendable && st.WeaponInfo != null && st.WeaponInfo.gun && !(target is Aircraft) && !Jamming.IrOrGun(sam))
            {
                Plugin.Decision(ac, $"NO PUSH into {sam.unitName}: fighter sortie, {st.WeaponInfo.weaponName} run on {target.unitName} is not worth a radar SAM ring");
                pushRefused[target] = Now;
                return false;
            }
            if (!Expendable && pushRefused.TryGetValue(target, out float rt) && Now - rt < 60f) return false;
            float cool = pushQuiet.Contains(sam) ? 30f : Plugin.PushCooldown.Value;
            if (pushLastRun.TryGetValue(sam, out float lr) && Now - lr < cool && !Expendable)
            {
                Plugin.Decision(ac, $"NO PUSH into {sam.unitName}: a run on it {Now - lr:F0} s ago (one per {cool:F0} s{(pushQuiet.Contains(sam) ? ", quiet run: no shot, no lock or launch" : "")})");
                return false;
            }
            PowerSupply ps = ac.GetPowerSupply();
            float charge = ps != null ? ps.GetCharge() : 0f;
            if (!Jamming.IrOrGun(sam) && charge < Plugin.PushMinEcmCharge.Value && Expendable) ExpLog($"{sam.unitName} ring with ECM charge {charge * 100f:F0}%");
            else if (!Jamming.IrOrGun(sam) && charge < Plugin.PushMinEcmCharge.Value)
            {
                Plugin.Decision(ac, $"NO PUSH into {sam.unitName}: radar SAM and ECM charge {charge * 100f:F0}% (need {Plugin.PushMinEcmCharge.Value * 100f:F0}% for the notch)");
                pushRefused[target] = Now;
                return false;
            }
            float budget = PushBudgetFor(sam, rng) * (Expendable ? 3f : 1f);
            float spent = Now - insideSince[sam];
            if (tts + spent > budget)
            {
                Plugin.Decision(ac, $"NO PUSH: {tts:F0} s to a shot on {target.unitName} inside {sam.unitName} ring ({spent:F0} s already inside), budget {budget:F0} s");
                pushRefused[target] = Now;
                return false;
            }
            pushSam = sam; pushTarget = target; pushBudget = budget; pushEnd = Now + budget - spent; pushContact = null; pushQuiet.Remove(sam);
            pushLastRun[sam] = Now;
            Plugin.Decision(ac, $"PUSH: {tts:F0} s to shot on {target.unitName} with {st.WeaponInfo.weaponName} inside {sam.unitName} ring ({dist / 1000f:F1} km, its range {rng / 1000f:F0} km), budget {budget:F0} s{(spent > 1f ? $" ({spent:F0} s already used)" : "")}");
            return true;
        }

        /// Runs every stock mode check while committed. True when it took over (LEAVE started).
        private bool PushTick(Unit target, bool launched)
        {
            if (pushSam == null) return false;
            string why = null;
            if (pushSam.disabled) why = $"{pushSam.unitName} destroyed";
            else if (launched) why = "shot away";
            else if (pushTarget == null || pushTarget.disabled) why = "target gone";
            else if (target != pushTarget && !(target is Aircraft)) why = "target changed";
            else if (Now > pushEnd) why = $"budget {pushBudget:F0} s spent without a shot";
            if (why == null) return false;
            Unit sam = pushSam;
            pushSam = null; pushTarget = null;
            insideSince.Remove(sam);
            if (!launched && pushContact != sam) pushQuiet.Add(sam); else pushQuiet.Remove(sam);
            if (sam.disabled) { Plugin.Decision(ac, $"LEAVE not needed: {why}"); return false; }
            if (Expendable && pushTarget == null && target != null && !target.disabled && (Memory.MunitionsLeft(ac) > 0 || AamLeft() > 0) && why != "target gone")
            { ExpLog($"{why} inside the {sam.unitName} ring, still armed with a target: no LEAVE"); return false; }
            bool stillInside = TrackedPos(sam, out Vector3 sp) && Vector3.Distance(sp, Me) < ThreatRange(sam) * node.threatMargin;
            if (!stillInside) { Plugin.Decision(ac, $"PUSH over ({why}), already outside the {sam.unitName} ring"); return false; }
            Plugin.Decision(ac, $"LEAVE: {why} -> out of the {sam.unitName} ring by the shortest exit / cover, no new run on it for {Plugin.PushCooldown.Value:F0} s");
            pushLastRun[sam] = Now;
            StartEgress(sam);
            return true;
        }

        // ------------------------------------------------------------------ the decision when a threat appears
        private float shipSeenLog = -100f, airSamLog = -100f, aamPickAt = -100f;
        private WeaponStation aamHeld; private Unit aamHeldTarget; private float aamShortRange; private string aamShortName;
        // 0.8.34: this egress broke off an attack on an aircraft; resume the air fight afterwards, don't re-plan a strike
        private bool airEgress;

        /// Air defence, radar or a ship: the targets that keep killing us, worth a less-than-ideal shot.
        private static bool Important(Unit t) =>
            t != null && t.definition != null && (t.definition.roleIdentity.antiAir >= 0.5f || t is Ship || Memory.SurfaceRange(t) > Memory.MinorAaRing);

        internal void React(Unit unit, float dist, string why)
        {
            if (GunReplyOn && unit == gunReplyTarget) return;
            if (node == null || !node.attackDecision || unit == null) return;
            if (Now < decisionCooldown && Now >= decisionCooldown - 10f) return;
            Unit target = F.currentTarget(s);
            int m = F.Mode(s);
            // 0.8.41: strike sortie briefly on an air target (opportunistic AAM) -> threats are judged against the ground target
            if (target is Aircraft && StrikeSortie && strikeGround != null && !strikeGround.disabled && Now - strikeGroundAt < 120f) target = strikeGround;
            if (pushSam == unit && (why == "missile launch" || why == "radar warning")) pushContact = unit;
            if (target is Missile) target = null; // 0.8.66: a missile is never the attack a threat is judged against
            // 0.8.66 (Reprisal: 3 of 9 losses died flying to a release point after an R9 launch warning, no reaction):
            // a radar SAM that launches at us while we reposition or line up ends that plan: get out, drop the target for 3 min
            if ((mode == TMode.Reposition || mode == TMode.LineUp) && why == "missile launch" && !(unit is Aircraft) && !(unit is Ship) && ac.skill >= 1f
                && Memory.SurfaceRange(unit) > Memory.MinorAaRing)
            {
                Unit pt = planTarget != null && !planTarget.disabled ? planTarget : target;
                float lr = ThreatRange(unit);
                if (pt != null && !pt.disabled && dist > lr * 0.7f)
                {
                    // 0.8.67 launched from beyond 70% of its range: a long flight, so a widened early release
                    // on the planned target first, then out
                    List<ReleaseOption> wide = ReleaseOptions(pt, node.earlyReleaseRange * 1.25f, node.earlyReleaseAngle * 2f);
                    wide.Sort((a, b2) => b2.opp.CompareTo(a.opp));
                    if (wide.Count > 0)
                    {
                        Plugin.Decision(ac, $"Launch from {unit.unitName} at {dist / 1000f:F1} km ({dist / lr * 100f:F0}% of its range) while we {(mode == TMode.LineUp ? "line up" : "fly to the release point")} -> long flight: EARLY RELEASE {wide[0].st.WeaponInfo.weaponName} on {pt.unitName}, then out");
                        QuickRelease(wide[0].st, pt, true);
                        return;
                    }
                }
                if (pt != null && pt != unit) skipUntil[pt] = Now + 180f;
                Plugin.Decision(ac, $"Launch from {unit.unitName} ({dist / 1000f:F1} km) while we {(mode == TMode.LineUp ? "line up" : "fly to the release point")} -> out of its ring, drop {(pt != null ? pt.unitName : "the target")} for 3 min");
                Harass(unit, "launched at us");
                StartEgress(unit);
                return;
            }
            if (target == null || target.disabled || mode != TMode.None || m == F.NoTarget || m == F.BreakOffAttack || m == F.Jammer || salvoLeft > 0 || mixLeft > 0)
            {
                if (Now - lastAvoidLog > 10f) { lastAvoidLog = Now; Plugin.Decision(ac, $"Threat {unit.unitName} ({why}) while not attacking -> keep clear"); }
                return;
            }
            // corvettes and frigates (Shard, Argus) sit on the coast painting everything for the
            // whole match; 0.8.17 logged 569 Shard radar warnings. Being seen by a ship is not a reason to release early
            // or break off: press the attack until it actually fires (the launch warning still counts).
            if (unit is Ship && (why == "spotted" || why == "radar warning"))
            {
                if (Now - shipSeenLog > 20f) { shipSeenLog = Now; Plugin.Decision(ac, $"THREAT {unit.unitName} ({why}, {dist / 1000f:F1} km) -> a ship seeing us is not a reason to break off, pressing on until it fires"); }
                return;
            }
            if (Expendable && why != "missile launch")
            {
                ExpLog($"{unit.unitName} {why} at {dist / 1000f:F1} km, attack on {target.unitName} goes on");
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
            // 0.8.34 (Vortexes never fought BVR): against an aircraft, a known SAM's ring alone
            // is not a reason to break off. The R9 Stratolance reaches 50 km and covers most of a valley; the strike
            // rule turned every Vortex away from its air target and sent it home. Break only when the site has us in
            // view (radar lock), fires, or shoots at us.
            // 0.8.35 (Inverno 0.8.34: 8 fighters died to SAMs within 90 s of pressing on through a ring): ignore the ring
            // only when that SAM can't see us (terrain) or we are beyond 70% of its range, and never for short-range
            // SAMs (15 km or less: Boltstrike, AFV8, AeroSentry, Linebreaker). Otherwise the old break-off rule.
            if (target is Aircraft && why != "missile launch" && why != "radar warning" && why != "gunfire")
            {
                bool shortSam = !(unit is Aircraft) && rng <= 15000f;
                bool masked = false;
                if (TrackedPos(unit, out Vector3 sp))
                {
                    Vector3 eye = sp; eye.y = Geo.Ground(sp) + 10f;
                    masked = !Geo.Los(eye, Me);
                }
                bool far = dist > rng * 0.7f;
                if (unit is Aircraft || (!shortSam && (masked || far)))
                {
                    decisionCooldown = Now + 8f;
                    if (Now - airSamLog > 15f) { airSamLog = Now; Plugin.Decision(ac, $"THREAT {unit.unitName} ({why}, {dist / 1000f:F1} km, its range {rng / 1000f:F0} km) -> air target {target.unitName}: {(masked ? "masked by terrain from it" : far ? "beyond 70% of its range" : "an aircraft")}, pressing on until it locks or fires"); }
                    return;
                }
                if (Now - airSamLog > 15f) { airSamLog = Now; Plugin.Decision(ac, $"THREAT {unit.unitName} ({why}, {dist / 1000f:F1} km, its range {rng / 1000f:F0} km) -> air target {target.unitName}: {(shortSam ? "short-range SAM" : "inside 70% of its range")} and it can see us -> push-or-leave rule"); }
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
            // 0.8.44: against an aircraft on a pure air-to-air sortie (no ground stores left) the quick-release path is a strike
            // rule leaking into air combat: it fired Scythes at 38 km under an R9 radar warning (0 of 6 hit, cycle 2) and
            // switched to the MMR-S3 at 10-18 km past the IR shot rule (cycle 3). The missile now goes out only on the normal
            // air-to-air shot rule (AirShotAllowed); the SAM is handled by push-or-leave and the notch. Strike sorties keep it.
            // 0.8.45: cycle 5 lost 6 fighters to R9s (cycle 4: 4) because this used to return here, which also skipped the
            // push-or-leave rule below: with no quick release they no longer egressed either and flew on into the R9.
            // Now only the release branches are skipped; push-or-leave and BREAK OFF still run.
            bool airOnly = target is Aircraft && !StrikeSortie;
            if (airOnly && Now - airSamLog > 15f) { airSamLog = Now; Plugin.Decision(ac, $"THREAT {unit.unitName} ({why}, {dist / 1000f:F1} km, its range {rng / 1000f:F0} km) -> air target {target.unitName}: no early release, normal shot rules, push-or-leave"); }
            List<ReleaseOption> opts = airOnly ? new List<ReleaseOption>() : ReleaseOptions(target);
            ReleaseOption cur = opts.Find(o => o.st == st);
            List<ReleaseOption> others = opts.FindAll(o => o.st != st);
            others.Sort((a, b) => a.ideal != b.ideal ? (a.ideal ? -1 : 1) : b.opp.CompareTo(a.opp));
            string head = $"THREAT {unit.unitName} ({why}, {dist / 1000f:F1} km, its range {rng / 1000f:F0} km)";
            // ship missile still far out and a target worth it: hold the missile defence ~2.5 s so a release can go out
            // (stock evasion takes over the flight at once and the shot never happens: 0 of 63 in the 0.8.20 match)
            bool shipShot = why == "missile launch" && unit is Ship && Important(target);
            float reactBefore = F.missileReactTime(s);
            if (shipShot && dist > 6000f) F.missileReactTime(s) = Mathf.Min(F.missileReactTime(s), -2.5f);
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
            // a ship's missile takes a long time to arrive. Against an important target (air defence) a
            // confident early release beats throwing the whole run away: widen the early-release window and fire.
            // 0.8.67 a land SAM launching from beyond 70% of its range gives a long missile flight too
            bool farLaunch = why == "missile launch" && !(unit is Aircraft) && !(unit is Ship) && dist > rng * 0.7f;
            if ((shipShot || farLaunch) && !airOnly)
            {
                List<ReleaseOption> wide = ReleaseOptions(target, node.earlyReleaseRange * 1.25f, node.earlyReleaseAngle * 2f);
                wide.Sort((a, b) => b.opp.CompareTo(a.opp));
                if (wide.Count > 0)
                {
                    Plugin.Decision(ac, head + $" -> {(farLaunch ? $"launched beyond 70% of its range ({dist / rng * 100f:F0}%), long flight" : "ship missile is a long way off")}, {target.unitName} is worth it: CONFIDENT EARLY RELEASE {wide[0].st.WeaponInfo.weaponName} ({F.targetDist(s) / 1000f:F1} km), then defend");
                    QuickRelease(wide[0].st, target, true);
                    return;
                }
            }
            if (!airOnly && node.popup && why != "missile launch" && F.targetObscured(s))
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
            if ((inside || why == "missile launch" || why == "radar warning") && !(unit is Aircraft) && TryPush(unit, target, st, dist, rng, why)) return;
            if (inside || why == "missile launch" || why == "radar warning")
            {
                string reason;
                float short_ = st?.WeaponInfo != null ? F.targetDist(s) - st.WeaponInfo.targetRequirements.maxRange : 0f;
                if (short_ > 0f) reason = $"{st.WeaponInfo.weaponName} still {short_ / 1000f:F1} km out of range";
                else if (F.targetObscured(s)) reason = "target hidden behind terrain";
                else reason = $"target {F.targetAngle(s):F0} deg off the nose";
                Plugin.Decision(ac, head + $" -> BREAK OFF: no weapon can release in time ({reason})");
                if (shipShot) F.missileReactTime(s) = reactBefore;
                StartEgress(unit);
                airEgress = target is Aircraft;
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
        private List<ReleaseOption> ReleaseOptions(Unit t, float rangeF = 0f, float angF = 0f)
        {
            if (rangeF <= 0f) rangeF = node.earlyReleaseRange;
            if (angF <= 0f) angF = node.earlyReleaseAngle;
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
                bool degraded = see && tr.minRange < d && d < tr.maxRange * rangeF && ang < tr.minAlignment * angF;
                if (wi.laserGuided) degraded = degraded && d < tr.maxRange * 1.2f;
                if (ideal || degraded) outl.Add(new ReleaseOption { st = w, ideal = ideal, opp = opp });
            }
            return outl;
        }

        internal void QuickRelease(WeaponStation st, Unit t, bool degraded)
        {
            if (st == null || t == null) return;
            if (Gravity(st.WeaponInfo)) { StartBombRun(t, st, ""); return; }
            mixStation = null; mixLeft = 0; mixFired = 0;
            // behind gun point defence a stream of one kind of munition is easy to shoot down: mix rockets with any other weapon
            WeaponStation partner = Saturating(st, t) ? MixPartner(st, t) : null;
            if (partner != null && st.WeaponInfo.laserGuided && !partner.WeaponInfo.laserGuided) { WeaponStation x = st; st = partner; partner = x; }
            F.SetStockTarget(s, t, st);
            if (st.WeaponInfo.laserGuided && partner == null)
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
            if (MaskedHunt(t) && !(st.WeaponInfo.targetRequirements.minRadar > 0f)) { sat = true; n = Mathf.Max(n, 8 - Attacks(t)); }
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
            if (partner != null)
            {
                mixStation = partner;
                mixLeft = Mathf.Min(partner.Ammo, 12, Mathf.Max(2, Mathf.CeilToInt(Need(partner, t) - 1e-4f) - Attacks(t) - n));
                mixTurn = false;
                mixWaitLogged = false;
            }
            if (sat) Plugin.Decision(ac, $"{t.unitName} is covered by point defence -> SATURATION salvo of {n} {st.WeaponInfo.weaponName}{(mixStation != null ? $" mixed with {mixLeft} {mixStation.WeaponInfo.weaponName}" : "")}, {salvoGap:F1} s apart, accepting wasted munitions");
        }

        /// Fires the queued salvo one munition at a time (stock firing path: target list + pilot trigger).
        private void RunSalvo()
        {
            if (salvoLeft <= 0 && mixLeft > 0)
            {
                if (mixStation == null || salvoTarget == null || salvoTarget.disabled || Now - salvoStart > 15f) { EndSalvo(); return; }
                if (!(salvoStation != null && salvoStation.SalvoInProgress)) FireMix(salvoTarget);
                if (mixLeft <= 0 && salvoLeft <= 0 && mixStation != null) EndSalvo();
                return;
            }
            if (salvoLeft <= 0)
            {
                // the last trigger pull may still be rippling off the rails: hold the nose until it is done
                if (salvoRippling && !(salvoStation != null && salvoStation.SalvoInProgress)) { salvoRippling = false; EndSalvo(); }
                return;
            }
            WeaponStation st = salvoStation;
            Unit t = salvoTarget;
            if (st == null || t == null || t.disabled || st.Ammo <= 0 || Now - salvoStart > (mixStation != null ? 13f : 8f))
            {
                if (Now - salvoStart > (mixStation != null ? 13f : 8f) && st != null && t != null && !t.disabled)
                    Plugin.Decision(ac, $"Salvo on {t.unitName} timed out (target never came inside the release cone)");
                EndSalvo();
                return;
            }
            if (Now - salvoLast < salvoGap || st.SalvoInProgress) return;
            if (!TrackedPos(t, out Vector3 tp)) { EndSalvo(); return; }
            if (mixTurn && mixLeft > 0 && FireMix(t)) return;
            if (mixLeft > 0 && mixFired == 0 && mixStation != null && !oppSalvo && Now - salvoStart < 7f
                && Vector3.Distance(tp, Me) > mixStation.WeaponInfo.targetRequirements.maxRange * 0.97f)
            {
                F.destination(s) = tp.ToGlobalPosition(); // close to rocket range first, nose on the target
                if (!mixWaitLogged) { mixWaitLogged = true; Plugin.Decision(ac, $"Mixed salvo: closing to {mixStation.WeaponInfo.weaponName} range ({mixStation.WeaponInfo.targetRequirements.maxRange / 1000f:F1} km) before the first shot"); }
                return;
            }
            TargetRequirements tr = st.WeaponInfo.targetRequirements;
            float d = Vector3.Distance(tp, Me);
            float ang = Vector3.Angle(tp - Me, ac.transform.forward);
            float maxAng = tr.minAlignment * (salvoDegraded ? node.earlyReleaseAngle : 1f);
            float maxR = tr.maxRange * (salvoDegraded ? node.earlyReleaseRange : 1f);
            if (st.WeaponInfo.glideBomb) maxR = Glide.Reach(st.WeaponInfo, Me.y - tp.y, ac.speed, AltOf(tp)); // the bomb's own glide, not the listed 10 km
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
            // one trigger pull launches one missile per entry in this list, and the game fills it with every target nearby:
            // keep it to the salvo we planned, with our own target in it
            if (list.Count > salvoLeft) list.RemoveRange(salvoLeft, list.Count - salvoLeft);
            if (k > 0 && list.Count > 0 && !list.Contains(t)) list[0] = t;
            ac.weaponManager.TargetListChanged();
            if (k <= 0) { EndSalvo(); return; }
            int shots = Mathf.Clamp(list.Count, 1, Mathf.Max(st.Ammo, 1));
            Pilot p = F.pilot(s);
            p?.Fire();
            salvoLast = Now;
            F.lastFiredTime(s) = Now;
            salvoLeft -= shots;
            mixTurn = mixLeft > 0;
            Plugin.Decision(ac, $"Released {(shots > 1 ? shots + " x " : "")}{st.WeaponInfo.weaponName} on {t.unitName} at {d / 1000f:F1} km{(salvoDegraded && (ang > tr.minAlignment || d > tr.maxRange) ? " (DEGRADED release)" : "")}, {Mathf.Max(salvoLeft, 0)} more in this salvo");
            if (salvoLeft > 0 || mixLeft > 0) return;
            if (shots > 1) salvoRippling = true;
            else EndSalvo();
        }

        /// A second weapon of another kind that can release on the target now: rockets with anything, or anything with rockets.
        private WeaponStation MixPartner(WeaponStation st, Unit t)
        {
            if (!TrackedPos(t, out Vector3 tp)) return null;
            bool rocketFirst = !st.WeaponInfo.missile;
            float d = Vector3.Distance(tp, Me);
            Vector3 eye = tp; eye.y = Mathf.Max(eye.y, Geo.Ground(eye) + 2f);
            bool los = Geo.Los(eye, Me);
            WeaponStation best = null;
            float bs = 0f;
            foreach (WeaponStation w in ac.weaponStations)
            {
                if (w == st || !Usable(w) || w.WeaponInfo == st.WeaponInfo) continue;
                WeaponInfo wi = w.WeaponInfo;
                if (wi.bomb || wi.glideBomb || wi.armorTierEffectiveness < t.definition.armorTier) continue;
                if (rocketFirst == !wi.missile) continue; // one of the two must be rockets
                TargetRequirements tr = wi.targetRequirements;
                if (ac.speed < tr.minOwnerSpeed || d <= tr.minRange || d >= tr.maxRange * 1.3f) continue;
                if (!los && !(wi.missile && wi.overHorizon)) continue;
                float opp = Opportunity(w, t);
                if (opp > bs) { bs = opp; best = w; }
            }
            return best;
        }

        /// One munition from the mix station, at the salvo target only. False when it cannot release yet.
        private bool FireMix(Unit t)
        {
            WeaponStation st = mixStation;
            if (st == null || st.Ammo <= 0 || t == null || t.disabled) { mixLeft = 0; mixTurn = false; return false; }
            if (Now - salvoLast < salvoGap || st.SalvoInProgress || !st.Ready() || !TrackedPos(t, out Vector3 tp)) return false;
            TargetRequirements tr = st.WeaponInfo.targetRequirements;
            float d = Vector3.Distance(tp, Me), ang = Vector3.Angle(tp - Me, ac.transform.forward);
            float maxAng = tr.minAlignment * (salvoDegraded ? node.earlyReleaseAngle : 1f);
            if (ang > maxAng || d > tr.maxRange * (salvoDegraded ? node.earlyReleaseRange : 1f) || d < tr.minRange)
            {
                if (oppSalvo) { mixLeft = 0; return false; }
                mixTurn = false; // the other weapon goes while the nose comes round
                if (salvoLeft <= 0) F.destination(s) = tp.ToGlobalPosition();
                return false;
            }
            ac.weaponManager.currentWeaponStation = st;
            F.currentWeaponInfo(s) = st.WeaponInfo;
            List<Unit> list = ac.weaponManager.GetTargetList();
            list.Clear();
            list.Add(t);
            ac.weaponManager.TargetListChanged();
            F.pilot(s)?.Fire();
            salvoLast = Now;
            F.lastFiredTime(s) = Now;
            mixLeft--;
            mixFired++;
            mixTurn = false;
            Plugin.Decision(ac, $"Released {st.WeaponInfo.weaponName} on {t.unitName} at {d / 1000f:F1} km (mixed salvo), {Mathf.Max(salvoLeft, 0) + mixLeft} more in this salvo");
            if (salvoLeft <= 0 && mixLeft <= 0) EndSalvo();
            return true;
        }

        private void EndSalvo()
        {
            bool egress = egressAfterSalvo;
            salvoLeft = 0; mixLeft = 0;
            WeaponStation mix = mixStation;
            int mixed = mixFired;
            mixStation = null; mixLeft = 0; mixFired = 0; mixTurn = false;
            // laser-guided rockets in the mix: hold the laser on the target until they are down, then the usual egress
            if (mix != null && mixed > 0 && mix.WeaponInfo.laserGuided && salvoTarget != null && !salvoTarget.disabled)
            {
                egressAfterSalvo = false; oppSalvo = false;
                if (mode != TMode.None) SetMode(TMode.None, null);
                F.SetStockTarget(s, salvoTarget, mix);
                ac.weaponManager.currentWeaponStation = mix;
                F.currentWeaponInfo(s) = mix.WeaponInfo;
                List<Unit> lz = ac.weaponManager.GetTargetList();
                lz.Clear(); lz.Add(salvoTarget); ac.weaponManager.TargetListChanged();
                F.allowTargetAssessment(s) = false;
                F.SetMode(s, F.UsingLaserGuided);
                laserState = 1;
                laserOrderedAt = Now;
                Plugin.Decision(ac, $"Mixed salvo away: hold the laser on {salvoTarget.unitName} for the {mix.WeaponInfo.weaponName}, egress once they are down");
                return;
            }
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

        // ------------------------------------------------------------------ clean-up passes on the leftovers
        // Tanks, IFVs and trucks carry light machine guns and autocannon. Stock turns straight back in after a gun or
        // rocket pass and circles slow and close over the convoy, inside all of them. After a close pass: extend
        // out past their guns at full power, low, then turn in for the next pass from a straight run-in.
        private int prevStock = -1;

        // 0.8.41 a strike sortie (air-to-ground stores still aboard) keeps its ground attack. The stock AI may
        // switch the main target to an enemy aircraft; then an AAM shot is allowed only if that aircraft is already inside
        // the missile's envelope and launch cone, and the ground target is put back straight away. No chase, no TURN COMMIT,
        // no crank, no AAM PICK, no PUSH/LEAVE or strike-plan reset from that shot.
        private Unit strikeGround; private float strikeGroundAt; private float oppStart;
        internal bool StrikeSortie => Memory.MunitionsLeft(ac) > 0;

        // "a hammerhead is an expendable one way platform and should push into danger more often to achieve kills".
        // One list so other drones can be added. Expendable aircraft keep missile evasion, terrain and map-edge guards; they
        // drop the exposure rules (push budget x3, no cooldown / ECM-charge refusal, no break-off on locks or sightings,
        // no LEAVE after a shot while armed with a target, release points inside rings accepted).
        // a Cricket or Cavalier should take a riskier terrain-occluded approach, engaging targets of
        // opportunity on the way, rather than fly the long way round a SAM site.
        // pick these by class, not by name: light attackers are fixed-wing aircraft with a
        // single propeller engine (Cricket, and modded types like the OA-27 Cavalier and UL-2 Airtrike). Read once per
        // aircraft type from the prefab: exactly one ConstantSpeedProp, no Turbojet, no helicopter rotor.
        private static readonly Dictionary<UnitDefinition, bool> lightClass = new Dictionary<UnitDefinition, bool>();
        internal static bool LightClass(Aircraft a)
        {
            if (a == null || a.definition == null) return false;
            if (lightClass.TryGetValue(a.definition, out bool v)) return v;
            int props = a.GetComponentsInChildren<ConstantSpeedProp>(true).Length;
            int jets = a.GetComponentsInChildren<Turbojet>(true).Length;
            int rotors = a.GetComponentsInChildren<SwashRotor>(true).Length;
            AircraftParameters ap = a.GetAircraftParameters();
            float vmax = ap != null ? ap.maxSpeed : 999f;
            bool vtol = ap != null && ap.verticalLanding;
            // single propeller: no rotor, not a VTOL, no more than one game propeller (modded props may be driven by their own
            // plugin, so zero counts too), and propeller speeds (200 m/s or less); the Cavalier also carries a Turbojet part
            v = rotors == 0 && !vtol && props <= 1 && vmax <= 200f && System.Array.IndexOf(ExpendableTypes, a.definition.unitName) < 0;
            lightClass[a.definition] = v;
            Plugin.Write($"aircraft class: {a.definition.unitName} props {props}, jets {jets}, rotors {rotors}, maxSpeed {vmax:F0}, vtol {vtol} -> {(v ? "LIGHT ATTACKER (single propeller)" : "not a light attacker")}");
            return v;
        }
        // the push is a bolder manoeuvre for an aircraft that has already used its stand-off munitions
        // but still has threats to eliminate. Any fixed-wing aircraft qualifies once every air-to-ground weapon it has left
        // is short range (rockets, gun pods, guns: reach at most Detour.PushMaxRangeKm) and it still has some of them.
        private static readonly Dictionary<UnitDefinition, bool> rotorClass = new Dictionary<UnitDefinition, bool>();
        private bool pushLogged;
        internal bool ShortRangeOnly()
        {
            if (ac == null || ac.definition == null || ac.weaponStations == null) return false;
            if (!rotorClass.TryGetValue(ac.definition, out bool rotor)) rotorClass[ac.definition] = rotor = ac.GetComponentsInChildren<SwashRotor>(true).Length > 0;
            if (rotor) return false;
            float lim = Tune.PushMaxRangeKm.Value * 1000f; int left = 0; string have = null;
            foreach (WeaponStation ws in ac.weaponStations)
            {
                WeaponInfo wi = ws?.WeaponInfo;
                if (wi == null || ws.Ammo <= 0 || wi.jammer || wi.cargo || wi.troops || wi.mountedUnit || ws.Cargo || wi.energy || IsScanner(wi)) continue;
                if (wi.effectiveness.antiSurface <= 0f || Memory.AirToAirOnly(wi)) continue;
                if (wi.gun && !Guns.Dedicated(ac, ws)) continue;   // a fighter's internal cannon is not a reason to push; gun pods are
                if (wi.targetRequirements.maxRange > lim) return false;   // a stand-off weapon is still aboard
                left += ws.Ammo; have = have ?? wi.weaponName;
            }
            if (left > 0 && !pushLogged) { pushLogged = true; Plugin.Decision(ac, $"PUSH MODE: stand-off weapons used, {left} short-range rounds left ({have}) -> bolder terrain-masked push, eager side attacks"); }
            return left > 0;
        }
        internal bool Light => Tune.DetourOn.Value && (ShortRangeOnly() || (Tune.PushByClass.Value && LightClass(ac)));
        private bool nearSideOnly, nearSidePlanned;
        private float lightOppAt = -100f;
        internal static readonly string[] ExpendableTypes = { "Q-4D Hammerhead" };
        internal bool Expendable => Tune.ExpendableOn.Value && ac.definition != null && System.Array.IndexOf(ExpendableTypes, ac.definition.unitName) >= 0;
        private float expLog = -100f;
        internal void ExpLog(string what) { if (Now - expLog > 10f) { expLog = Now; Plugin.Decision(ac, "EXPENDABLE: pressing on (" + what + ")"); } }
        private bool sortieLogged;
        internal void LogSortie()
        {
            if (sortieLogged || node == null) return;
            sortieLogged = true;
            int g = Memory.MunitionsLeft(ac);
            Plugin.Decision(ac, g > 0 ? $"SORTIE strike: {g} ground munitions{(Expendable ? ", expendable" : "")}"
                                      : $"SORTIE fighter: no ground stores, air-to-air role {ac.definition.roleIdentity.antiAir:F2}{(Expendable ? ", expendable" : "")}");
        }

        private WeaponStation BestGroundStation(Unit g)
        {
            WeaponStation best = null; float bo = -1f;
            foreach (WeaponStation w in ac.weaponStations)
            {
                WeaponInfo wi = w?.WeaponInfo;
                if (wi == null || w.Ammo <= 0 || wi.gun || wi.jammer || wi.effectiveness.antiSurface <= 0f || IsScanner(wi)) continue;
                float o = Opportunity(w, g);
                if (o > bo) { bo = o; best = w; }
            }
            return best;
        }

        /// True when this tick was handled (ground target restored or opportunistic shot in progress).
        private bool StrikeGuard(ref Unit target, ref WeaponStation st, int m)
        {
            if (!StrikeSortie) { strikeGround = null; return false; }
            if (target != null && !(target is Aircraft) && !(target is Missile)) { strikeGround = target; strikeGroundAt = Now; oppStart = 0f; return false; }
            if (!(target is Aircraft air) || strikeGround == null || strikeGround.disabled || Now - strikeGroundAt > 120f) return false;
            // in the envelope and cone of the selected AAM right now: give the stock shot up to 3 s, then go back
            WeaponInfo wi = st?.WeaponInfo;
            bool inEnvelope = false;
            if (OppAam.IsAam(wi) && st.Ammo > 0 && TrackedPos(air, out Vector3 ap))
            {
                float d = Vector3.Distance(ap, Me);
                inEnvelope = d > wi.targetRequirements.minRange && d < wi.targetRequirements.maxRange
                    && Vector3.Angle(ap - Me, ac.transform.forward) < wi.targetRequirements.minAlignment;
            }
            if (inEnvelope && (oppStart == 0f || Now - oppStart < 3f)) { if (oppStart == 0f) oppStart = Now; return true; }
            WeaponStation gs = BestGroundStation(strikeGround);
            if (gs == null) return false;
            F.SetStockTarget(s, strikeGround, gs);
            F.SetMode(s, F.FlyingToTarget);
            Plugin.Decision(ac, $"OPPORTUNISTIC AAM {(oppStart > 0f ? "window over" : "not in envelope")} on {air.unitName} -> back to {strikeGround.unitName} with {gs.WeaponInfo.weaponName}");
            oppStart = 0f;
            target = strikeGround; st = gs;
            return true;
        }
        private Vector3 extendDir, extendFrom;
        private float extendDist;
        private Unit extendTarget;
        // 0.8.19 re-attack after a pop-up overshoot: extend, then pop up on the same target again
        private WeaponStation extendPopup;
        private readonly Dictionary<Unit, int> popupFails = new Dictionary<Unit, int>();
        private readonly Dictionary<Unit, int> reattacks = new Dictionary<Unit, int>();
        private float overshootCheck = -100f;

        private bool CheckCleanupPass(int prevM, int m, Unit target, WeaponStation st)
        {
            if (node.skill < 0.5f || mode != TMode.None) return false;
            if (prevM != F.UsingFixedGuns && prevM != F.UsingMissiles && prevM != F.UsingLaserGuided) return false;
            if (m != F.FlyingToTarget && m != F.NoTarget && m != F.BreakOffAttack) return false;
            if (laserState != 0 || salvoLeft > 0 || mixLeft > 0 || F.activeLaserGuided(s).Count > 0) return false;
            // armed enemy vehicles close enough that their guns reach us
            Vector3 sum = Vector3.zero;
            int n = 0;
            float nearest = 1e9f;
            foreach (var kv in HQ.trackingDatabase)
            {
                if (!kv.Value.TryGetUnit(out Unit u) || u == null || u.disabled || u.NetworkHQ == HQ) continue;
                if (!(u is GroundVehicle) && !(u is Ship)) continue;
                if (!HasGuns(u) || !TrackedPos(u, out Vector3 up)) continue;
                float d = Geo.FlatDist(up, Me);
                if (d > Memory.MinorAaRing + 1000f) continue;
                sum += up; n++;
                nearest = Mathf.Min(nearest, d);
            }
            if (n == 0) return false;
            extendFrom = sum / n;
            Vector3 away = Geo.Flat(Me - extendFrom);
            away = away.sqrMagnitude > 1f ? away.normalized : Geo.Flat(ac.transform.forward).normalized;
            // keep going roughly the way we already are (no hard turn back over the guns), bent away from them
            Vector3 fwd = Geo.Flat(ac.transform.forward).normalized;
            extendDir = (fwd * 0.7f + away).normalized;
            if (Vector3.Dot(extendDir, away) < 0.2f) extendDir = away;
            float wr = st?.WeaponInfo != null ? st.WeaponInfo.targetRequirements.maxRange : 2000f;
            extendDist = Mathf.Clamp(Mathf.Max(Memory.MinorAaRing + 1500f, wr * 0.8f + 1000f), 3500f, 6000f);
            extendTarget = target;
            extendPopup = null;
            string what = prevM == F.UsingFixedGuns ? "gun pass" : "pass";
            SetMode(TMode.Extend, $"CLEAN-UP: {what} done, {n} armed vehicle{(n > 1 ? "s" : "")} within {(Memory.MinorAaRing + 1000f) / 1000f:F0} km (nearest {nearest / 1000f:F1} km) -> extend to {extendDist / 1000f:F1} km at full power, then turn in for the next pass");
            return true;
        }

        private static bool HasGuns(Unit u)
        {
            if (u.weaponStations == null) return false;
            foreach (WeaponStation ws in u.weaponStations)
            {
                WeaponInfo wi = ws?.WeaponInfo;
                if (wi != null && (wi.gun || wi.effectiveness.antiAir > 0f)) return true;
            }
            return false;
        }

        private void CheckExtend()
        {
            ControlInputs ci = F.controlInputs(s);
            if (ci != null) ci.throttle = 1f;
            F.aimEffort(s) = 0.6f;
            F.followTerrain(s) = true;
            F.aimVelocity(s) = true;
            F.targetHeight(s) = Mathf.Max(MinAlt + 40f, 120f);
            float d = Geo.FlatDist(Me, extendFrom);
            bool timeout = Now - modeSince > 30f;
            if ((d >= extendDist || timeout) && extendPopup != null)
            {
                WeaponStation st = extendPopup;
                extendPopup = null;
                if (extendTarget != null && !extendTarget.disabled && st.Ammo > 0)
                {
                    Plugin.Decision(ac, $"RE-ATTACK: {d / 1000f:F1} km out -> turn in on {extendTarget.unitName}, climb for line of sight, fire {st.WeaponInfo.weaponName}");
                    StartPopUp(extendTarget, st, 30f);
                    return;
                }
            }
            if (d >= extendDist || timeout)
            {
                F.allowTargetAssessment(s) = true;
                SetMode(TMode.None, $"CLEAN-UP: {d / 1000f:F1} km out{(timeout ? " (30 s)" : "")} -> turn in for the next pass{(extendTarget != null && !extendTarget.disabled ? " on " + extendTarget.unitName : "")}");
                F.Assess(s);
            }
        }

        // ------------------------------------------------------------------ egress and re-plan
        internal void StartEgress(Unit from)
        {
            if (GunReplyOn && (from == null || from == gunReplyTarget)) return;   // 1.0: shooting back at it instead
            if (GunReplyOn) { oppTurnTarget = null; gunReplyTarget = null; }   // another threat: its egress wins
            // 0.8.57 after the saturation shots, commit to the nuclear bomb on the same pass
            if (Nuke.CommitTarget(ac, from, out Unit nt, out WeaponStation nst))
            {
                if (Now - nukeTurnInAt > 20f)
                {
                    nukeTurnInAt = Now;
                    StartBombRun(nt, nst, $"NUKE COMMIT: {(from != null ? from.unitName + " expected dead" : "nothing in the way")}, no break-off -> ");
                    return;
                }
            }
            if (from != null && !(from is Aircraft)) Harass(from, "forced a break-off");
            egressUntil = Now + node.egressTime;
            F.allowTargetAssessment(s) = false;
            salvoLeft = 0; mixLeft = 0;
            airEgress = false;
            SetMode(TMode.Egress, $"EGRESS{(from != null ? " away from " + from.unitName : "")}: low, beam any radar tracking us, then re-plan");
        }

        private void CheckEgress()
        {
            ControlInputs ci = F.controlInputs(s);
            if (ci != null) ci.throttle = TransitThrottle(Now - modeSince < Tune.FuelEgressDashS.Value, "egress");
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
                if (!timeout) insideSince.Clear(); // 0.8.66: time inside a ring restarts once we were out of it
                if (airEgress) { airEgress = false; Resume("Egress was from an air fight -> back to the air target, not a strike re-plan"); return; }
                if (node.replan && replans < node.maxReplans) PlanAttack(false, false);
                else if (node.replan) GiveUp("RE-PLAN limit reached");
                else Resume("Back to the attack");
            }
        }

        internal void GoHome(string why, bool air = true)
        {
            if (air && TryAirHunt(why)) return;
            // radar aircraft with nothing left to attack still have a job: hold a radar station back from the front
            if (Radar() && (Jamming.HasPods(ac) || Memory.MunitionsLeft(ac) > 0))
            {
                StartStation(SafeStationPoint(), why);
                return;
            }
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
            // 0.8.17 Escalation: aircraft whose home base sat inside a long-range SAM ring (Stratolance 50 km) circled
            // the base for up to 40 min waiting for the threat to go away, bled speed in the tight orbit and stalled into
            // the ground. Once near the base (or after a while) hand over to the stock landing whatever is around.
            Airbase ab = F.nearestAirbase(s);
            float dab = ab != null ? Geo.FlatDist(ab.center.position, Me) : float.MaxValue;
            string why = null;
            if (Now - homeSince > 8f && !AnyThreatNear(1.1f)) why = "Clear of known threats -> landing";
            else if (dab < 12000f && Now - homeSince > 3f) why = $"{dab / 1000f:F1} km from base -> landing (threats around, but circling the base is worse)";
            else if (Now - homeSince > 150f) why = "Heading home 150 s -> landing";
            if (why != null)
            {
                SetMode(TMode.None, why);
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
        // ------------------------------------------------------------------ direct-attack gate (1.0)
        // Suites 25/26 on test5: armed recon's "found -> attack" handed the target straight to the stock attack (laser
        // rockets go stock from the current position), so neither the planner's SAM checks nor the detour rule ever ran:
        // a Brawler fired Kingpins at 7.9 km and a Cricket attacked an AFV8 from inside its reach. Now every direct
        // attack (armed recon, stock laser-guided runs, StartAttack) checks its release point like the planner does:
        // inside a known SAM's envelope, a SAM target that outranges our weapon, or a release point covered by another
        // known missile SAM. Clear -> attack now; otherwise hand it to the planner (release point search, DETOUR rule).
        private Unit directChecked;
        private float directCheckedAt = -100f;
        private string DirectBlock(Unit t, WeaponStation st)
        {
            if (t == null || st?.WeaponInfo == null || !TrackedPos(t, out Vector3 tp)) return null;
            WeaponInfo wi = st.WeaponInfo;
            float R0 = wi.targetRequirements.maxRange * (t.speed > 3f ? 0.65f : 0.85f);
            float d = Geo.FlatDist(tp, Me);
            Vector3 p = d <= R0 ? Me : tp + Geo.Flat(Me - tp).normalized * R0;
            if (d > R0) p.y = Geo.Ground(p) + MinAlt + 60f;
            bool hunting = t == huntSite || IsNuisance(t);
            bool sam = IsThreat(t) && !hunting;
            if (sam && R0 < ThreatRange(t) * node.envelopeMargin) return $"its reach {ThreatRange(t) / 1000f:F1} km beats {wi.weaponName} {R0 / 1000f:F1} km";
            Unit cover = InEnvelope(p, node.envelopeMargin, t, hunting ? t : null, false);
            if (cover != null) return $"release point inside {cover.unitName}'s range";
            string cov = PushCoveredBy(p, t);
            if (cov != null) return $"release point covered by {cov}";
            return null;
        }

        /// true = handed to the planner (the caller stops); false = the direct attack goes ahead.
        private bool DirectGate(Unit t, WeaponStation st, string path)
        {
            if (node == null || t == null || st == null) return false;
            if (t == directChecked && Now - directCheckedAt < 30f) return false;
            directChecked = t; directCheckedAt = Now;
            string why = DirectBlock(t, st);
            if (why == null)
            {
                Plugin.Decision(ac, $"ATTACK PATH: direct ({path}) on {t.unitName} with {st.WeaponInfo.weaponName}: release point clear of known SAMs");
                return false;
            }
            if (!node.replan || replans >= node.maxReplans)
            {
                Plugin.Decision(ac, $"ATTACK PATH: direct ({path}) on {t.unitName} although {why}: no re-plans left");
                return false;
            }
            Plugin.Decision(ac, $"ATTACK PATH: planner ({path}) for {t.unitName}: {why}");
            PlanAttack(false, false);
            return true;
        }

        internal bool StartAttack(Unit t, WeaponStation st)
        {
            if (!SurfaceAttack(t, st.WeaponInfo)) return false;
            if (!TrackedPos(t, out Vector3 tp) || !HQ.IsTargetPositionAccurate(t, 100f)) return false;
            WeaponInfo wi = st.WeaponInfo;
            float wr = wi.targetRequirements.maxRange;
            bool moving = t.speed > 3f;
            if (wi.glideBomb) wr = Glide.Reach(wi, MinAlt + 300f, Mathf.Max(ac.speed, 150f), AltOf(tp));
            float R0 = wr * (moving ? 0.65f : 0.85f);
            bool hunting = t == huntSite || IsNuisance(t);
            bool sam = IsThreat(t) && !hunting;
            float tr = sam ? ThreatRange(t) : 0f;
            if (MaskedHunt(t) && node.replan && replans < node.maxReplans)
            {
                Plugin.Decision(ac, $"ATTACK {t.unitName}: plan a release point behind terrain, pop up, fire a full salvo and turn back into cover");
                PlanAttack(false, false);
                return true;
            }
            Vector3 dir = Geo.Flat(Me - tp).normalized;
            Vector3 p = tp + dir * R0;
            p.y = Geo.Ground(p) + MinAlt + 60f;
            Unit cover = InEnvelope(p, node.envelopeMargin, hunting ? t : null, hunting ? t : null, false);
            bool targetReach = sam && R0 < tr * node.envelopeMargin;
            string covBy = cover == null && !targetReach ? PushCoveredBy(p, t) : null;   // 1.0
            if (cover != null || targetReach || covBy != null)
            {
                if (node.replan && replans < node.maxReplans)
                {
                    Plugin.Decision(ac, covBy != null
                        ? $"ATTACK PATH: planner (StartAttack) for {t.unitName}: release point covered by {covBy}"
                        : $"ATTACK {t.unitName}: direct release ring ({R0 / 1000f:F1} km) is inside {(cover != null ? cover.unitName : t.unitName)}'s range -> plan a release point elsewhere");
                    PlanAttack(false, false);
                    return true;
                }
                return false;
            }
            float d = Geo.FlatDist(tp, Me);
            planTarget = t; planStation = st; planDirect = true; planR0 = R0; plannedPopup = true; staleSince = -1f;
            planTargetPos = tp;
            attackPoint = p; attackHeight = MinAlt + 60f;
            repositionDeadline = Now + 150f; repBest = float.MaxValue; repBestAt = Now;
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

        /// Guided missiles (not bombs) left: only these can suppress a SAM. 0.8.29: a Brawler with 4 heavy bombs and no
        /// missiles left went to SUPPRESS a Boltstrike and died with its bombs aboard.
        private int SamMissiles()
        {
            int n = 0;
            foreach (WeaponStation w in ac.weaponStations)
                if (Usable(w) && w.WeaponInfo.missile && !w.WeaponInfo.bomb && !w.WeaponInfo.glideBomb && w.WeaponInfo.effectiveness.antiSurface > 0f) n += w.Ammo;
            return n;
        }

        /// Pick a target, weapon and release point outside known SAM coverage (or, relaxed, the least exposed one).
        internal void PlanAttack(bool relaxed, bool suppress)
        {
            if (Expendable && !relaxed) { relaxed = true; ExpLog("release points inside SAM rings accepted, least exposed preferred"); }
            float bestScore = 0f, rawBest = 0f;
            Unit bu = null, rawUnit = null; WeaponStation bst = null; Vector3 bp = Vector3.zero; bool bpop = false;
            int rawDepth = 0;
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
                        // glide bombs are standoff weapons: plan the release from as far as the bomb glides after a pop-up
                        // to ~800 m above the target (a Vagrant waited until a few km out)
                        if (wi.glideBomb) R0 = Mathf.Min(Glide.Reach(wi, 800f, Mathf.Max(ac.speed, 200f), AltOf(up)) * 0.9f, 30000f);
                    // free-fall bombs: start far enough out to line up before the stock bomb run's break-off distance
                    if (Gravity(wi)) R0 = Mathf.Max(R0, BombBreakDist(MinAlt + 60f) + 2500f);
                    // 0.8.57 nuclear laydown a long, straight, fast run-in from our side of the target
                    bool nukeRun = wi.nuclear && bomb;
                    if (nukeRun) R0 = 10000f;
                    // moving target: release closer so the missile still reaches it (stock uses 0.7 x range too)
                    if (!bomb && u.speed > 3f) R0 = wi.targetRequirements.maxRange * 0.65f;
                    bool arm = wi.targetRequirements.minRadar > 0f && u.HasRadarEmission();
                    bool masked = hunt && !arm && MaskedHunt(u);
                    if (masked) R0 = Mathf.Min(R0, HuntRing);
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
                            if (nukeRun && Vector3.Angle(Geo.Flat(p - up), Geo.Flat(Me - up)) > 50f) continue;
                            if (nearSideOnly && Vector3.Angle(Geo.Flat(p - up), Geo.Flat(Me - up)) > 70f) continue;
                            float g = Geo.Ground(p);
                            p.y = g + (ring.Value ? Mathf.Max(MinAlt + 60f, Mathf.Min(ac.radarAlt, 2500f)) : MinAlt + 60f);
                            // never in view of a gun air defence inside its reach, not even "least exposed" (0.8.17: Crickets
                            // planned Lynchpin shots at an Anvil from 3.9 km, inside its 6 km 57 mm guns, and were shredded)
                            if (GunCovered(p)) continue;
                            // where our side has been losing aircraft lately (Heat): not a release point
                            bool bombSead = bomb && sam && BombSead.Ok(ac, wi, u);
                            if (Heat.Hot(HQ, p) && !bombSead) continue;
                            int exposed = 0;
                            if (relaxed) exposed = Exposure(p, u);
                            if (nearSideOnly && exposed > 1) continue; // terrain-masked from all but at most one known SAM
                            else if (InEnvelope(p, node.envelopeMargin, u, hunt ? u : null) != null) continue;
                            // 1.0 (suites 25/26 on test4: SEAD on the AFV8 from 6.8 km, "outside every known SAM range",
                            // inside the Linebreaker's reach once popped up; the Brawler died on that run): a SAM target's
                            // release point covered by another known missile SAM (reach +20%, or the way there) is not one
                            if (!relaxed && sam)
                            {
                                string cov = PushCoveredBy(p, u);
                                if (cov != null) { PlanReject(u, $"SEAD release point covered by {cov}"); continue; }
                            }
                            bool popup = false;
                            Vector3 tgt = up + Vector3.up * 2f;
                            if (hunt) popup = !Geo.Los(p, tgt);
                            else if (sam && ring.Key < tr * 1.02f)
                            {
                                if (bombSead)
                                {
                                    // low and hidden from it on the way in; the bomb run itself is the exposed part
                                    if (Geo.Los(up + Vector3.up * 10f, p)) continue;
                                }
                                else
                                {
                                    if (node.sead == "none" || bomb) continue;
                                    if (Geo.Los(up + Vector3.up * 10f, p)) continue;
                                    popup = true;
                                }
                            }
                            else if (!bomb && !(wi.overHorizon && wi.missile) && !Geo.Los(p, tgt)) continue;
                            float bias = hunt ? (u.HasRadarEmission() ? 9f : 6f) : (sam && node.sead == "first" ? 3f : 1f);
                            if (arm && Jamming.HasPods(ac) && !Jamming.TimeShareable(u, node)) bias *= 2f;
                            float travel = Geo.FlatDist(p, Me);
                            float score = bias * opp / (travel + ring.Key) * Mathf.Max(u.definition.value, 0.1f);
                            score /= 1f + 3f * exposed;
                            score *= Memory.Priority(HQ, u);
                            score *= BombTargeting.Weight(ac, wi, u);
                            score *= ShipTargeting.Weight(wi, u);
                            // 0.8.49 peel the onion: each known threat ring crossed on the way to the release point counts
                            // against the target, so the outer layer goes first and the deep SAM becomes reachable later
                            int depth = RingsCrossed(Me, p, u);
                            if (score > rawBest) { rawBest = score; rawUnit = u; rawDepth = depth; }
                            if (depth > 0 && Tune.LayerOn.Value) score /= 1f + Tune.LayerRingPenalty.Value * depth;
                            if (masked)
                            {
                                // hidden from it down low, in view of it after a short climb
                                if (!popup) score *= 0.3f;
                                else if (!Geo.Los(p + Vector3.up * 300f, tgt)) score *= 0.15f;
                            }
                            if (score > bestScore)
                            {
                                bestScore = score; bu = u; bst = st; bp = p; bpop = popup;
                            }
                        }
                    }
                }
            }
            if (bu == null && !relaxed)
            {
                Unit cur = F.currentTarget(s);
                if (cur != noPointT) { noPointT = cur; noPointN = 0; noPointFirst = Now; }
                noPointN++;
                if (cur != null && noPointN >= 5 && Now - noPointFirst > 12f)
                {
                    skipUntil[cur] = Now + 300f;
                    Plugin.Decision(ac, $"GIVE UP {cur.unitName}: {noPointN} re-plans in {Now - noPointFirst:F0} s found no release point -> skip it for 5 min, find another target");
                    noPointT = null; noPointN = 0;
                    GiveUp($"no release point on {cur.unitName}");
                    return;
                }
            }
            if (bu == null && !relaxed && node.noSafePoint == "accept")
            {
                Plugin.Decision(ac, "RE-PLAN: every release point is inside SAM coverage -> attack from the least exposed side");
                PlanAttack(true, false);
                return;
            }
            if (bu == null && !relaxed && node.noSafePoint == "suppress" && SamMissiles() >= 4)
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
            if (bu == null && nearSideOnly) return; // the caller keeps the long way round
            if (bu == null)
            {
                GiveUp("RE-PLAN: no target we can attack", true);
                return;
            }
            if (bu != null && Light && !relaxed && !nearSideOnly && TrackedPos(bu, out Vector3 dtp))
            {
                float via = Geo.FlatDist(bp, Me), direct = Geo.FlatDist(dtp, Me);
                // a faster aircraft (Brawler) accepts a longer flight to a safe release point. The detour
                // limits are set for a Cricket (175 m/s top speed) and scale with top speed, x0.5 to x2.5.
                AircraftParameters dap = ac.GetAircraftParameters();
                float sf = Mathf.Clamp((dap != null && dap.maxSpeed > 0f ? dap.maxSpeed : 175f) / 175f, 0.5f, 2.5f);
                float maxKm = Tune.DetourMaxKm.Value * sf, ratio = 1f + (Tune.DetourRatio.Value - 1f) * sf;
                if (via > maxKm * 1000f && via > ratio * direct)
                {
                    Plugin.Decision(ac, $"DETOUR: release point on {bu.unitName} is {via / 1000f:F1} km away for a target {direct / 1000f:F1} km away (limits for our speed: {maxKm:F1} km, x{ratio:F2}) -> push: terrain-masked approach from our side, least exposed");
                    nearSideOnly = true; nearSidePlanned = false;
                    try { PlanAttack(true, suppress); }
                    finally { nearSideOnly = false; }
                    if (nearSidePlanned) return;
                    Plugin.Decision(ac, "DETOUR: no near-side release point clear of gun air defence -> keep the long way round");
                }
            }
            if (rawUnit != null && bu != null && rawUnit != bu && rawDepth > 0 && Tune.LayerOn.Value)
                Plugin.Decision(ac, $"LAYER: skip deep {rawUnit.unitName} ({rawDepth} threat rings on the way) -> {bu.unitName} ({RingsCrossed(Me, bp, bu)} rings)");
            planTarget = bu; planStation = bst; attackPoint = bp; plannedPopup = bpop; staleSince = -1f; planDirect = false;
            if (nearSideOnly) nearSidePlanned = true;
            TrackedPos(bu, out Vector3 ptp); planTargetPos = ptp;
            attackHeight = bp.y - Geo.Ground(bp);
            repositionDeadline = Now + 150f; repBest = float.MaxValue; repBestAt = Now;
            replans++;
            bool isSam = IsThreat(bu);
            string kind = isSam ? (bpop ? "SEAD (terrain-masked pop-up) on " : "SEAD on ") : "";
            if (isSam && (IsNuisance(bu) || huntSite == bu)) kind = "HUNT " + kind;
            TrackedPos(bu, out Vector3 bup);
            F.allowTargetAssessment(s) = false;
            SetMode(TMode.Reposition, $"RE-PLAN {replans}: {kind}{bu.unitName} with {bst.WeaponInfo.weaponName} from a release point {Geo.FlatDist(bp, bup) / 1000f:F1} km out, bearing {Geo.Bearing(Me, bp):F0} ({Geo.FlatDist(bp, Me) / 1000f:F1} km away){(relaxed ? ", least exposed" : ", outside every known SAM range")}");
        }

        private float repBest = float.MaxValue, repBestAt;

        private void CheckReposition()
        {
            if (Now > repositionDeadline)
            {
                Plugin.Decision(ac, "Reposition taking too long, re-planning");
                if (replans < node.maxReplans) PlanAttack(false, false); else GiveUp("RE-PLAN limit reached");
                return;
            }
            float repD = Geo.FlatDist(attackPoint, Me);
            if (repD < repBest - 1000f) { repBest = repD; repBestAt = Now; }
            else if (Now - repBestAt > 60f)
            {
                Plugin.Decision(ac, $"Reposition: no closer to the release point in 60 s ({repD / 1000f:F1} km) -> re-planning");
                if (replans < node.maxReplans) PlanAttack(false, false); else GiveUp("RE-PLAN limit reached");
                return;
            }
            if (ScoutReplan()) return;
            ControlInputs ci = F.controlInputs(s);
            if (ci != null) ci.throttle = TransitThrottle(repD < Tune.FuelDashKm.Value * 1000f, "reposition");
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
            if (Geo.FlatDist(attackPoint, Me) < (MaskedHunt(t) ? 1500f : 2500f))
            {
                // 0.8.34 (Inverno: Brawlers flew "At release point ... climb until we see it" on the same Linebreaker
                // 4-5 times without a release): a third arrival on the same target with the same ammo -> skip it
                int ammoNow = planStation != null ? planStation.Ammo : -1;
                if (rpTries.TryGetValue(t, out int[] rp) && rp[0] == ammoNow) rp[1]++;
                else rp = new[] { ammoNow, 1 };
                rpTries[t] = rp;
                if (rp[1] > 2)
                {
                    rpTries.Remove(t);
                    GiveUp($"RELEASE POINT: {rp[1] - 1} climbs on {t.unitName} came to nothing (no release)");
                    return;
                }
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

        private float nukeTurnInAt = -100f;
        private Unit lineUpTarget;
        private WeaponStation lineUpStation;

        private void CheckLineUp()
        {
            Unit t = lineUpTarget;
            if (t == null || t.disabled || lineUpStation == null || lineUpStation.Ammo <= 0 || !TrackedPos(t, out Vector3 tp)) { Resume("Bomb run target gone"); return; }
            F.followTerrain(s) = true;
            bool nukeRun = lineUpStation.WeaponInfo != null && lineUpStation.WeaponInfo.nuclear;
            F.aimEffort(s) = nukeRun ? 1f : 0.6f;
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
                    salvoLeft = 0; mixLeft = 0;
                    SetMode(TMode.LineUp, $"{why}LINE UP on {t.unitName} for a {st.WeaponInfo.weaponName} run: {ang:F0} deg off, {Geo.FlatDist(ltp, Me) / 1000f:F1} km");
                    return;
                }
            }
            F.SetStockTarget(s, t, st);
            F.allowTargetAssessment(s) = false;
            if (mode != TMode.None) SetMode(TMode.None, null);
            salvoLeft = 0; mixLeft = 0;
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
                    popupFails.TryGetValue(t, out int pf);
                    popupFails[t] = ++pf;
                    if (pf >= 2)
                    {
                        skipUntil[t] = Now + 180f;
                        Plugin.Decision(ac, $"Pop-up: no shot in time, {pf} pop-ups on {t.unitName} came to nothing -> skip it for 3 min, egress");
                    }
                    else Plugin.Decision(ac, "Pop-up: no line of sight in time -> egress");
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
            if (Overshot(t, tp, d)) return;
            if (d > popupStation.WeaponInfo.targetRequirements.maxRange) return;
            // climb for line of sight, but keep terrain following on (the autopilot looks ahead for ridges) and cap the
            // climb: past ~1.5 km above ground more height rarely buys a view, it only exposes us
            float ceiling = Mathf.Clamp(d * 0.08f, 300f, 1500f);
            bool glide = popupStation.WeaponInfo.glideBomb;
            // glide bombs need height (or speed) to reach: stock rule (height + v^2 x 0.03) / distance > 0.2
            if (glide)
            {
                // climb only as high as the bomb needs to glide the distance (its own aerodynamics, Glide.cs)
                float above = 4000f;
                for (float hh = 100f; hh <= 4000f; hh += 100f)
                    if (Glide.Reach(popupStation.WeaponInfo, hh, ac.speed, AltOf(tp)) > d * 1.1f) { above = hh; break; }
                ceiling = Mathf.Clamp(above - (Geo.Ground(Me) - tp.y) + 100f, ceiling, 4000f);
            }
            F.targetHeight(s) = Mathf.Min(ac.radarAlt + 60f, Mathf.Max(ceiling, MinAlt));
            F.followTerrain(s) = true;
            if ((popupStation.WeaponInfo.overHorizon || Geo.Los(Me, tp + Vector3.up * 2f)) && Vector3.Angle(tp - Me, ac.transform.forward) < popupStation.WeaponInfo.targetRequirements.minAlignment * node.earlyReleaseAngle
                && (!glide || Glide.Reach(popupStation.WeaponInfo, Me.y - tp.y, ac.speed, AltOf(tp)) > d * 1.05f))
            {
                Plugin.Decision(ac, $"Pop-up: line of sight on {t.unitName} at {d / 1000f:F1} km{(glide ? $", {ac.radarAlt:F0} m up: enough height to glide there" : "")} -> {(glide ? "release" : "fire")}");
                SetMode(TMode.None, null);
                QuickRelease(popupStation, t, true);
            }
        }

        /// 0.8.17: a Vagrant started glide-bomb pop-ups 3.5 km from a target at 950 km/h with it off the nose, flew past
        /// it without a release cone, timed out, egressed and re-planned the same thing 5 times. Close in with the target
        /// well off the nose and nothing else's reach on us: extend straight out and come back for a proper run.
        private bool Overshot(Unit t, Vector3 tp, float d)
        {
            if (Now - overshootCheck < 0.5f && Now >= overshootCheck) return false;
            overshootCheck = Now;
            TargetRequirements tr = popupStation.WeaponInfo.targetRequirements;
            float ang = Vector3.Angle(Geo.Flat(tp - Me), Geo.Flat(ac.transform.forward));
            float turnR = ac.speed * ac.speed / (9.81f * 4f);
            if (ang < Mathf.Max(tr.minAlignment * node.earlyReleaseAngle, 45f) || d > Mathf.Max(tr.maxRange * 0.6f, turnR * 2f)) return false;
            reattacks.TryGetValue(t, out int n);
            if (n >= 2 || InEnvelope(Me, 1f, t) != null) return false;
            reattacks[t] = n + 1;
            extendFrom = tp;
            Vector3 away = Geo.Flat(Me - tp);
            away = away.sqrMagnitude > 1f ? away.normalized : Geo.Flat(ac.transform.forward).normalized;
            extendDir = (Geo.Flat(ac.transform.forward).normalized * 0.5f + away).normalized;
            extendDist = Mathf.Clamp(Mathf.Max(tr.maxRange * 0.85f, turnR * 2.5f + 1500f), 3000f, 9000f);
            extendTarget = t;
            extendPopup = popupStation;
            SetMode(TMode.Extend, $"RE-ATTACK: {t.unitName} is {ang:F0} deg off the nose at {d / 1000f:F1} km, too close to turn onto it -> extend to {extendDist / 1000f:F1} km, then come back for a straight run");
            return true;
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
            if (FuelJoker) return;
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
            if (ci != null) ci.throttle = TransitThrottle(false, "seek");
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

        // ------------------------------------------------------------------ scouting ahead on the way to a target
        private float scoutTryAt = -100f, scoutStart = -1f, scoutSeenAt = -100f, scoutUntil = -100f, scoutCheckAt = -100f;
        private WeaponStation scoutStation;

        /// On the way to a target, send an Eyeball down its bearing so the air defence around it is known before we get
        /// there: nose toward the area and level or up, from a spot no known air defence can see. Steers while true.
        private bool ApproachScout()
        {
            if (scoutStart < 0f)
            {
                if (Now - scoutTryAt < 1f || Now - lastEyeball < node.eyeballInterval || planTarget == null) return false;
                scoutTryAt = Now;
                if (F.Evade(s) != F.EvadeNone) return false;
                scoutStation = null;
                foreach (WeaponStation ws in ac.weaponStations)
                    if (ws != null && ws.Ammo > 0 && IsScanner(ws.WeaponInfo)) { scoutStation = ws; break; }
                if (scoutStation == null) return false;
                float reach = scoutStation.WeaponInfo.targetRequirements.maxRange * Scout.Reach;
                float d = Geo.FlatDist(planTargetPos, Me);
                if (d > reach || d < scoutStation.WeaponInfo.targetRequirements.minRange * 2f) return false;
                if (Vector3.Angle(Geo.Flat(planTargetPos - Me), Geo.Flat(ac.transform.forward)) > 60f) return false; // the turn would take too long, wait for a better moment
                Vector3 ahead = Me + Geo.Flat(planTargetPos - Me).normalized * 1500f;
                ahead.y = Geo.Ground(ahead) + Mathf.Max(ac.radarAlt, 150f);
                if (InEnvelope(Me, 1f) != null || InEnvelope(ahead, 1f) != null) return false;
                scoutStart = scoutSeenAt = Now;
                Plugin.Decision(ac, $"Scouting ahead: turn toward {planTarget.unitName}, {d / 1000f:F1} km (scout reach {reach / 1000f:F1} km), {Vector3.Angle(Geo.Flat(planTargetPos - Me), Geo.Flat(ac.transform.forward)):F0} deg off the nose");
            }
            Vector3 to = Geo.Flat(planTargetPos - Me);
            // clearing the ridge shows us for a moment, a site needs longer than that to track and fire: only a long look calls it off
            if (InEnvelope(Me, 1f) == null) scoutSeenAt = Now;
            bool stop = scoutStation == null || scoutStation.Ammo <= 0 || Now - scoutStart > 10f || F.Evade(s) != F.EvadeNone || Now - scoutSeenAt > 5f;
            if (!stop && Vector3.Angle(to, Geo.Flat(ac.transform.forward)) < 6f && (Now - scoutStart > 7f || !Scout.TooSteep(ac, planTargetPos)) && Scout.Launch(ac, scoutStation, planTargetPos, $"ahead of our attack on {planTarget.unitName}"))
            {
                lastEyeball = Now;
                scoutUntil = Now + 60f;
                scoutKnown = InEnvelope(attackPoint, node.envelopeMargin, planTarget, planTarget == huntSite ? planTarget : null); // cover the plan already accepted
                stop = true;
            }
            else if (stop)
            {
                lastEyeball = Now - node.eyeballInterval + 15f; // no luck here: try again in 15 s
                Unit see = InEnvelope(Me, 1f);
                string why = F.Evade(s) != F.EvadeNone ? "missile inbound" : Now - scoutSeenAt > 5f && see != null ? $"{see.unitName} has seen us for 5 s" : $"no launch in {Now - scoutStart:F0} s, {Vector3.Angle(to, Geo.Flat(ac.transform.forward)):F0} deg off, nose {Mathf.Asin(Mathf.Clamp(ac.transform.forward.y, -1f, 1f)) * Mathf.Rad2Deg:F0} deg, ready {scoutStation != null && scoutStation.Ready()}";
                Plugin.Decision(ac, $"Scouting ahead called off: {why}");
            }
            if (stop) { scoutStart = -1f; return false; }
            // level when the way is clear, else just enough nose-up to clear the ridge: the lower it flies, the more ground it sees
            float slope = Mathf.Clamp(Scout.SlopeNeeded(Me, to, Scout.ClearDist(Me, planTargetPos)) + 0.03f, 0.02f, 0.6f);
            F.destination(s) = (Me + to.normalized * 3000f + Vector3.up * 3000f * slope).ToGlobalPosition();
            F.aimEffort(s) = 0.8f;
            if (Vector3.Angle(to, Geo.Flat(ac.transform.forward)) < 30f) F.targetHeight(s) = Scout.PathClear(ac, planTargetPos) ? ac.radarAlt : ac.radarAlt + 1000f * slope; // terrain following holds the nose level otherwise
            return true;
        }

        /// The scout has found air defence that covers the planned release point: plan again with the new picture.
        private bool ScoutReplan()
        {
            if (Now > scoutUntil || Now - scoutCheckAt < 3f || planTarget == null || replans >= node.maxReplans) return false;
            scoutCheckAt = Now;
            Unit cover = InEnvelope(attackPoint, node.envelopeMargin, planTarget, planTarget == huntSite ? planTarget : null);
            if (cover == null || cover == scoutKnown) return false;
            scoutKnown = cover;
            Plugin.Decision(ac, $"SCOUT: {cover.unitName} covers our release point on {planTarget.unitName} -> plan again");
            PlanAttack(false, false);
            return true;
        }
        private Unit scoutKnown;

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
            if (Nuke.Sortie(ac)) return false;
            if (FuelJoker) return false;
            if (!node.armedRecon || Memory.MunitionsLeft(ac) <= 0 || !HasStrikeMunitions()) return false;
            // balance: never start a search from inside known air defence (typical right after take-off from a
            // contested base): get out first, the search starts once we are clear
            Unit inside = InEnvelope(Me, 1f, skipShips: true);
            if (inside != null && Now - reconEgressAt > 30f)
            {
                reconEgressAt = Now;
                Plugin.Decision(ac, $"Inside {inside.unitName}'s range with no attack set up -> get out first, then search");
                StartEgress(inside);
                return true;
            }
            if (!ReconGoal(out Vector3 goal, out string name)) return false;
            goal = Geo.LandCentre(goal, out bool movedC);
            reconGoalG = goal.ToGlobalPosition();
            reconGoalName = name;
            // search legs: run in to the goal, then a clover of points around it so our sensors see the whole area
            reconLegs.Clear();
            float r = node.reconRadius;
            Vector3 inb = Geo.Flat(goal - Me).normalized;
            if (inb.sqrMagnitude < 0.5f) inb = Geo.Flat(ac.transform.forward).normalized;
            Vector3 side = Vector3.Cross(Vector3.up, inb);
            reconLegs.Add(Geo.LandLeg(goal, goal - inb * r).ToGlobalPosition());
            reconLegs.Add(Geo.LandLeg(goal, goal + side * r).ToGlobalPosition());
            reconLegs.Add(Geo.LandLeg(goal, goal + inb * r).ToGlobalPosition());
            reconLegs.Add(Geo.LandLeg(goal, goal - side * r).ToGlobalPosition());
            reconLegs.Add(goal.ToGlobalPosition());
            int wet = 0; foreach (GlobalPosition lg in reconLegs) if (!Geo.Land(lg.ToLocalPosition())) wet++;
            Plugin.Decision(ac, $"RECON route: {reconLegs.Count - wet} land points, {wet} over water{(movedC ? ", centre moved from the sea to the nearest land" : "")}");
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
            if (ci != null) ci.throttle = TransitThrottle(false, "armed recon");
            F.aimVelocity(s) = true;
            F.allowTargetAssessment(s) = true;
            Unit t = F.currentTarget(s);
            if (t != null && !t.disabled && F.currentWeaponInfo(s) != null && !Skipped(t))
            {
                float fd = TrackedPos(t, out Vector3 ftp) ? Geo.FlatDist(ftp, Me) : 0f;
                // 0.8.64 the search is for the recon area; a ship far away that outranges our weapon is not "found"
                WeaponInfo fwi = F.currentWeaponInfo(s);
                float fromGoal = Geo.FlatDist(ftp, reconGoalG.ToLocalPosition());
                bool farAway = fd > 0f && fromGoal > node.reconRadius + 20000f && fd > 30000f;
                bool outranged = t is Ship && !ShipTargeting.AntiShip(fwi) && Memory.SurfaceRange(t) >= fwi.targetRequirements.maxRange * 0.95f;
                if (farAway || outranged)
                {
                    skipUntil[t] = Now + 300f;
                    Plugin.Decision(ac, $"RECON: ignore {t.unitName} ({fd / 1000f:F1} km, {fromGoal / 1000f:F1} km from the search area): {(outranged ? $"it outranges our {fwi.weaponName}, no anti-ship load" : "outside the search area")} -> keep searching");
                    return;
                }
                reconEndAt = Now;
                // found it from inside known air defence: shoot now if we already can, else get out and attack from outside
                Unit cover = InEnvelope(Me, 1f, skipShips: true);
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
                WeaponStation fst = ac.weaponManager.currentWeaponStation;
                SetMode(TMode.None, $"RECON: found {t.unitName} at {fd / 1000f:F1} km -> attack");
                if (fst != null && DirectGate(t, fst, "armed recon")) return;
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
                bool inReach = d < wi.targetRequirements.maxRange * Scout.Reach && d > wi.targetRequirements.minRange * 2f;
                if (inReach && InEnvelope(Me, 1f) == null)
                {
                    eyeballAiming = true;
                    F.destination(s) = (Me + Geo.Flat(g - Me).normalized * 3000f + Vector3.up * 3000f * Mathf.Clamp(Scout.SlopeNeeded(Me, g - Me, Scout.ClearDist(Me, g)) + 0.03f, 0.02f, 0.6f)).ToGlobalPosition();
                    float off = Vector3.Angle(Geo.Flat(g - Me), Geo.Flat(ac.transform.forward));
                    if (off < 30f && !Scout.PathClear(ac, g)) F.targetHeight(s) = ac.radarAlt + 100f;
                    if (off < 4f && !Scout.TooSteep(ac, g) && Scout.Launch(ac, eb, g, $"toward {reconGoalName}")) { lastEyeball = Now; eyeballAiming = false; }
                    return;
                }
            }
            eyeballAiming = false;
            F.destination(s) = (Me + RouteDir(goal) * 3000f).ToGlobalPosition();
        }

        // ------------------------------------------------------------------ after the stock 1 s mode check
        // 0.8.70 (Terminal Control, Brawler #769): a stock bomb run on the gun-defended Vehicle Depot went on for 106 s with
        // no release (the re-plan limit counts re-plans, not time). 60 s in Bombing / Glide bombing on one target with
        // nothing released: give it up (skipped 3 min) and look for something else.
        private Unit bombRunTarget;
        private float bombRunSince;

        private bool BombRunStuck(int m, Unit target, bool launched)
        {
            string mn = F.ModeName(m);
            if (target == null || target.disabled || (mn != "Bombing" && mn != "Glide bombing") || Nuke.Sortie(ac)) { bombRunTarget = null; return false; }
            if (target != bombRunTarget || launched) { bombRunTarget = target; bombRunSince = Now; return false; }
            if (Now - bombRunSince < 60f) return false;
            bombRunTarget = null;
            planTarget = target;
            GiveUp($"BOMB RUN STUCK: {Now - bombRunSince:F0} s in {mn.ToLowerInvariant()} on {target.unitName} with nothing released");
            return true;
        }

        internal void AfterStock()
        {
            int m = F.Mode(s);
            Unit target = F.currentTarget(s);
            WeaponStation st = ac.weaponManager.currentWeaponStation;
            bool launched = launchedSinceCheck;
            launchedSinceCheck = false;
            LogSortie();
            if (BombRunStuck(m, target, launched)) return;
            if (StrikeGuard(ref target, ref st, m)) return;
            if (PushTick(target, launched)) return;
            SelfDefence();
            LaserOnStation();
            int prevM = prevStock;
            prevStock = m;
            if (CheckCleanupPass(prevM, m, target, st)) return;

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
            if (launched && !StrikeSortie && target != null && Airborne(target) && node.a2aCrank && mode == TMode.None && HasAam(target)
                && lastMissile != null && OppAam.IsAam(lastMissile.GetWeaponInfo()))
            {
                StartCrank(target, lastMissile);
                return;
            }

            // after a normal launch with threats around: next target in the same pass, else egress
            if (launched && st != null && target != null && m == F.UsingMissiles && salvoLeft <= 0 && mixLeft <= 0 && AnyThreatNear(1.3f) && !Standoff(st))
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

            // 1.0: a stock laser-guided run (rockets, laser missiles) goes from the current position, not through
            // StartAttack: check its release point once per target per 30 s
            if (m == F.FlyingToTarget && mode == TMode.None && target != null && st != null && st.WeaponInfo != null && st.WeaponInfo.laserGuided
                && !(target is Aircraft) && Usable(st) && SurfaceAttack(target, st.WeaponInfo) && !Skipped(target))
            {
                if (DirectGate(target, st, "stock laser run")) return;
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

            // 0.8.34: against an aircraft beyond the selected missile's reach, use the longest-reaching air-to-air missile
            // we carry that does reach it (stock kept an IRM-S2 selected at 50 km with Scythes on the rails)
            // 0.8.39: a picked long-range AAM sticks: the stock weapon choice keeps putting the short missile back, so the pick is
            // re-applied every tick until the target is inside the short missile's reach or the long one is empty
            if (aamHeld != null && StrikeSortie) { aamHeld = null; aamHeldTarget = null; }
            if (aamHeld != null)
            {
                float hd = F.targetDist(s);
                string drop = null;
                if (!(target is Aircraft)) drop = "target is not an aircraft";
                else if (target != aamHeldTarget) { aamHeldTarget = target; } // 0.8.41: new enemy fighter, keep the long missile (range check below)
                else if (aamHeld.Ammo <= 0) drop = $"{aamHeld.WeaponInfo.weaponName} empty";
                else if (hd <= aamShortRange) drop = $"inside {aamShortName} reach ({hd / 1000f:F1} km)";
                else if (!(m == F.FlyingToTarget || m == F.UsingMissiles)) drop = null; // not attacking right now: keep the hold, don't touch the stock choice
                if (drop != null) { Plugin.Decision(ac, $"AAM PICK released: {drop}"); aamHeld = null; aamHeldTarget = null; }
                else if ((m == F.FlyingToTarget || m == F.UsingMissiles) && st != aamHeld) { F.SetStockTarget(s, target, aamHeld); st = aamHeld; }
            }
            if (aamHeld == null && !StrikeSortie && (m == F.FlyingToTarget || m == F.UsingMissiles) && target is Aircraft && st != null && st.WeaponInfo != null && Now - aamPickAt > 3f)
            {
                aamPickAt = Now;
                float td = F.targetDist(s);
                // 0.8.41: the stock choice often starts the attack on the long missile, then drops back to the short one around
                // 40-50 km (PALA Revokers in the R9 lane: no Scythe selected when the R9 lock came, first shot at 13-17 km).
                // If the long missile is already selected and the target is beyond the short one's reach, latch it as the hold.
                WeaponStation shortSt = null;
                foreach (WeaponStation w in ac.weaponStations)
                {
                    WeaponInfo wi = w?.WeaponInfo;
                    if (w == st || w == null || w.Ammo <= 0 || !OppAam.IsAam(wi)) continue;
                    if (shortSt == null || wi.targetRequirements.maxRange < shortSt.WeaponInfo.targetRequirements.maxRange) shortSt = w;
                }
                if (shortSt != null && OppAam.IsAam(st.WeaponInfo) && st.Ammo > 0
                    && st.WeaponInfo.targetRequirements.maxRange > shortSt.WeaponInfo.targetRequirements.maxRange
                    && td > shortSt.WeaponInfo.targetRequirements.maxRange && td <= st.WeaponInfo.targetRequirements.maxRange * 2f)
                {
                    bool longest = true;
                    foreach (WeaponStation w in ac.weaponStations)
                        if (w?.WeaponInfo != null && w != st && w.Ammo > 0 && OppAam.IsAam(w.WeaponInfo)
                            && w.WeaponInfo.targetRequirements.maxRange > st.WeaponInfo.targetRequirements.maxRange) longest = false;
                    if (longest)
                    {
                        Plugin.Decision(ac, $"AAM PICK: holding {st.WeaponInfo.weaponName} on {target.unitName} at {td / 1000f:F1} km (beyond {shortSt.WeaponInfo.weaponName} {shortSt.WeaponInfo.targetRequirements.maxRange / 1000f:F1} km)");
                        aamShortRange = shortSt.WeaponInfo.targetRequirements.maxRange; aamShortName = shortSt.WeaponInfo.weaponName;
                        aamHeld = st; aamHeldTarget = target;
                    }
                }
                else if (td > st.WeaponInfo.targetRequirements.maxRange)
                {
                    WeaponStation far = null;
                    float fr = st.WeaponInfo.targetRequirements.maxRange;
                    foreach (WeaponStation w in ac.weaponStations)
                    {
                        WeaponInfo wi = w?.WeaponInfo;
                        if (w == st || w == null || w.Ammo <= 0 || !OppAam.IsAam(wi)) continue;
                        if (wi.targetRequirements.maxRange > fr) { fr = wi.targetRequirements.maxRange; far = w; }
                    }
                    if (far != null)
                    {
                        Plugin.Decision(ac, $"AAM PICK: {target.unitName} at {td / 1000f:F1} km is beyond {st.WeaponInfo.weaponName} ({st.WeaponInfo.targetRequirements.maxRange / 1000f:F1} km) -> {far.WeaponInfo.weaponName} ({fr / 1000f:F1} km, {far.Ammo} left)");
                        aamShortRange = st.WeaponInfo.targetRequirements.maxRange; aamShortName = st.WeaponInfo.weaponName;
                        F.SetStockTarget(s, target, far);
                        aamHeld = far; aamHeldTarget = target;
                        st = far;
                    }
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
            {
                WeaponInfo lw = m != null ? m.GetWeaponInfo() : null;
                Unit lt = F.currentTarget(s);
                if (StrikeSortie && strikeGround != null && lt is Aircraft && OppAam.IsAam(lw))
                {
                    Plugin.Decision(ac, $"OPPORTUNISTIC AAM {lw.weaponName} at {lt.unitName} -> back to {strikeGround.unitName} (strike plan kept)");
                    oppStart = Now - 3f; // window over: next tick restores the ground target
                    return;
                }
            }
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
            OpportunityAam();   // 0.9.7: air targets for AAM carriers, any mode (Opportunity.cs)
            OpportunityScan();
            LightOpportunity();   // 0.9.7: push side attacks in Recon / Reposition / Seek / stock flying, not only via OpportunityScan
            RunSalvo();
            LaserSaturation();
            LaserOnStationFire();
        }

        /// Stock glide-bomb release rule: (height above the target + v^2 x 0.03) / distance > 0.2.
        internal static float GlideReach(float heightAbove, float speed) => Mathf.Max(heightAbove + speed * speed * 0.03f, 0f) / 0.2f;
        private static float AltOf(Vector3 local) => local.ToGlobalPosition().AsVector3().y;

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
            if (salvoLeft + mixLeft > 0) layer += $" (salvo {salvoLeft + mixLeft})";
            if (huntSite != null) layer += $", hunting {huntSite.unitName}";
            return $"{layer} | target {t} | weapon {w}";
        }
    }
}
