using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace AIPilotTuning
{
    /// Field access into the stock attack helicopter AI.
    internal static class H
    {
        internal static readonly AccessTools.FieldRef<AIHeloCombatState, Unit> currentTarget = AccessTools.FieldRefAccess<AIHeloCombatState, Unit>("currentTarget");
        internal static readonly AccessTools.FieldRef<AIHeloCombatState, WeaponInfo> currentWeaponInfo = AccessTools.FieldRefAccess<AIHeloCombatState, WeaponInfo>("currentWeaponInfo");
        internal static readonly AccessTools.FieldRef<AIHeloCombatState, float> targetDist = AccessTools.FieldRefAccess<AIHeloCombatState, float>("targetDist");
        internal static readonly AccessTools.FieldRef<AIHeloCombatState, float> targetAngle = AccessTools.FieldRefAccess<AIHeloCombatState, float>("targetAngle");
        internal static readonly AccessTools.FieldRef<AIHeloCombatState, bool> lineOfSight = AccessTools.FieldRefAccess<AIHeloCombatState, bool>("lineOfSight");
        internal static readonly AccessTools.FieldRef<AIHeloCombatState, float> desiredHeight = AccessTools.FieldRefAccess<AIHeloCombatState, float>("desiredHeight");
        internal static readonly AccessTools.FieldRef<AIHeloCombatState, float> missileReactTime = AccessTools.FieldRefAccess<AIHeloCombatState, float>("missileReactTime");
        internal static readonly AccessTools.FieldRef<AIHeloCombatState, float> timeWithoutTarget = AccessTools.FieldRefAccess<AIHeloCombatState, float>("timeWithoutTarget");
        internal static readonly AccessTools.FieldRef<AIHeloCombatState, float> lastFiredTime = AccessTools.FieldRefAccess<AIHeloCombatState, float>("lastFiredTime");
        internal static readonly AccessTools.FieldRef<AIHeloCombatState, string> countermeasureType = AccessTools.FieldRefAccess<AIHeloCombatState, string>("countermeasureType");
        internal static readonly AccessTools.FieldRef<PilotBaseState, Aircraft> aircraft = AccessTools.FieldRefAccess<PilotBaseState, Aircraft>("aircraft");
        internal static readonly AccessTools.FieldRef<PilotBaseState, ControlInputs> controlInputs = AccessTools.FieldRefAccess<PilotBaseState, ControlInputs>("controlInputs");
        internal static readonly AccessTools.FieldRef<PilotBaseState, Pilot> pilot = AccessTools.FieldRefAccess<PilotBaseState, Pilot>("pilot");
        internal static readonly AccessTools.FieldRef<PilotBaseState, GlobalPosition> destination = AccessTools.FieldRefAccess<PilotBaseState, GlobalPosition>("destination");
        internal static readonly AccessTools.FieldRef<PilotBaseState, Missile> reactingToMissiles = AccessTools.FieldRefAccess<PilotBaseState, Missile>("reactingToMissiles");
        private static readonly FieldInfo modeField = AccessTools.Field(typeof(AIHeloCombatState), "combatMode");
        internal static int Mode(AIHeloCombatState s) => (int)modeField.GetValue(s);
        private static readonly MethodInfo setModeM = AccessTools.Method(typeof(AIHeloCombatState), "SetCombatMode");
        internal static void SetStockMode(AIHeloCombatState s, int m) => setModeM.Invoke(s, new object[] { Enum.ToObject(modeField.FieldType, m) });
        // CombatMode enum order in the stock helicopter AI
        internal const int FlyingToTarget = 0, Evading = 1, BreakOff = 2, NoTarget = 3, Bombing = 4, Gunship = 5, UsingMissiles = 6, Boresight = 7;
        internal static readonly string[] ModeNames = { "Flying to target", "Evading missiles", "Breaking off", "No target", "Bombing", "Gunship", "Using missiles", "Gun run" };
        internal static string Name(int m) => m >= 0 && m < ModeNames.Length ? ModeNames[m] : m.ToString();
    }

    internal enum HMode { None, Approach, Unmask, Remask, Escort, Recon, Avoid }

    /// Attack helicopter tactics layered on the stock helicopter AI: threat-aware masked approach, unmask / fire /
    /// remask, convoy escort, holding near the objective instead of going home, quicker missile reaction, logging.
    internal partial class HeloBrain
    {
        private static readonly ConditionalWeakTable<AIHeloCombatState, HeloBrain> table = new ConditionalWeakTable<AIHeloCombatState, HeloBrain>();
        private static readonly ConditionalWeakTable<Aircraft, HeloBrain> byAircraft = new ConditionalWeakTable<Aircraft, HeloBrain>();
        internal static HeloBrain Get(AIHeloCombatState s)
        {
            HeloBrain b = table.GetValue(s, k => new HeloBrain(k));
            Aircraft a = b.ac;
            if (a != null && !b.registered) { byAircraft.Remove(a); byAircraft.Add(a, b); b.registered = true; }
            return b;
        }
        internal static HeloBrain Of(Aircraft a) => a != null && byAircraft.TryGetValue(a, out HeloBrain b) ? b : null;
        private bool registered;

        internal const float EscortRadius = 1000f, EscortEngage = 10000f;
        // helicopters swarmed onto convoy escort and stayed up for the whole match, holding AI
        // slots meant for fixed-wing aircraft. Escort only when the convoy is in danger (our side knows an enemy unit within
        // 15 km of it, or an enemy aircraft within 30 km), and only one helicopter per convoy: when another helicopter of our
        // side already escorts within 3 km of it, fly armed reconnaissance instead.
        internal static float DangerGround => Tune.EscortDangerGroundKm.Value * 1000f;
        internal static float DangerAir => Tune.EscortDangerAirKm.Value * 1000f;
        internal static float EscortShare => Tune.EscortShareKm.Value * 1000f;
        internal static float EscortHold => Tune.EscortHoldS.Value;
        private static readonly List<HeloBrain> escorts = new List<HeloBrain>();
        private float escortLog = -100f, lastDanger = -1000f;

        private bool ConvoyDanger(Vector3 c, out string why)
        {
            why = null;
            foreach (var kv in HQ.trackingDatabase)
            {
                if (!kv.Value.TryGetUnit(out Unit u) || u == null || u.disabled || u.NetworkHQ == null || u.NetworkHQ == HQ) continue;
                // 0.8.47: armed units only; in the Clear test a Helipad 7 km away counted as danger
                if (u.weaponStations == null || u.weaponStations.Count == 0) continue;
                if (!HQ.TryGetKnownPosition(u, out GlobalPosition g)) continue;
                float d = Geo.FlatDist(g.ToLocalPosition(), c);
                if (d < (u is Aircraft ? DangerAir : DangerGround)) { why = $"{u.unitName} known {d / 1000f:F1} km from it"; return true; }
            }
            return false;
        }

        private HeloBrain OtherEscort(Vector3 c)
        {
            escorts.RemoveAll(e => e == null || e.ac == null || e.ac.disabled);
            foreach (HeloBrain e in escorts)
                if (e != this && e.HQ == HQ && Now <= e.escortUntil + 2f && Geo.FlatDist(e.escortCentre.ToLocalPosition(), c) < EscortShare
                    && (Now > escortUntil + 2f || escorts.IndexOf(e) < escorts.IndexOf(this))) return e;
            return null;
        }

        /// Escorting helicopters only take targets (as our side last saw them) within 10 km of the convoy.
        internal static float EscortWeight(Aircraft a, TrackingInfo ti)
        {
            HeloBrain b = Of(a);
            if (b == null || b.Now > b.escortUntil || ti == null) return 1f;
            return Geo.FlatDist(ti.lastKnownPosition.ToLocalPosition(), b.escortCentre.ToLocalPosition()) <= EscortEngage ? 1f : 0f;
        }
        private GlobalPosition escortCentre;
        private Vector3 convoyC, convoyH;
        private int convoyN;
        private float escortUntil;

        /// Any usable weapon for surface targets (guns count), and no transport job.
        private bool Armed()
        {
            bool armed = false;
            foreach (WeaponStation ws in ac.weaponStations)
            {
                WeaponInfo wi = ws?.WeaponInfo;
                if (wi == null || ws.Ammo <= 0) continue;
                if (wi.cargo || wi.troops) return false;
                if (!wi.jammer && wi.effectiveness.antiSurface > 0f) armed = true;
            }
            return armed;
        }

        private readonly AIHeloCombatState s;
        internal Aircraft ac => H.aircraft(s);
        private FactionHQ HQ => ac != null ? ac.NetworkHQ : null;
        private Vector3 Me => ac.transform.position;
        private float Now => Time.timeSinceLevelLoad;
        internal Node node;
        internal HMode mode;
        private float modeSince;
        private int lastStockMode = -1;
        private GlobalPosition goalG;
        private Vector3 goal { get => goalG.ToLocalPosition(); set => goalG = value.ToGlobalPosition(); }
        private Vector3 sideDir, routeDir;
        private float routeAt = -100f;
        // nap-of-the-earth height above the aircraft's minimum (0 sat helicopters on the ground or the water)
        private const float NoeHeight = 30f;
        private Vector3 Route(Vector3 g, Unit ignore)
        {
            if (Now - routeAt > 1f || routeDir.sqrMagnitude < 0.5f) { routeDir = Routing.Dir(HQ, Me, g, ignore, Routing.HeloProbes, 30f, routeDir); routeAt = Now; }
            return routeDir;
        }
        private float KnownDist(Unit t) => t != null && HQ.TryGetKnownPosition(t, out GlobalPosition kp) ? Geo.FlatDist(kp.ToLocalPosition(), Me) : 0f;
        private float lastFiredSeen, lockUntil, refreshAt = -100f, gunLog = -100f;
        private int storesSeen = -1;
        internal readonly Dictionary<Unit, KeyValuePair<Vector3, float>> rwr = new Dictionary<Unit, KeyValuePair<Vector3, float>>();
        private Unit shooter;
        private float shooterUntil, fightUntil, fightLog = -100f, shootLog = -100f;

        internal static bool IsShooter(Aircraft a, Unit u)
        {
            HeloBrain b = Of(a);
            return b != null && u != null && b.shooter == u && b.Now < b.shooterUntil;
        }

        /// A target with a known position and a loaded weapon for it.
        private bool HasTarget(out Unit t, out WeaponInfo w)
        {
            t = H.currentTarget(s);
            WeaponStation st = ac.weaponManager.currentWeaponStation;
            w = st != null && st.Ammo > 0 ? st.WeaponInfo : null;
            return t != null && !t.disabled && w != null && HQ.TryGetKnownPosition(t, out _);
        }

        /// In range with line of sight: a shot is possible right now.
        private bool HasShot()
        {
            if (!HasTarget(out Unit t, out WeaponInfo w)) return false;
            return H.lineOfSight(s) && KnownDist(t) <= w.targetRequirements.maxRange;
        }

        /// IR missile inbound while we have a target: flares are what beat it, and they work whichever way we point,
        /// so keep the nose on the target and keep firing. Radar missiles still get the stock notch (beam + jammer).
        internal bool FightThrough()
        {
            if (node == null || H.Mode(s) == H.BreakOff || H.countermeasureType(s) != "IR" || !HasTarget(out Unit t, out _)) return false;
            // Heartland v0.9.4 audit (Wild Vepr #2366): fought through four IR SAMs while the flares ran 72 % -> 0 %, then
            // the next one killed it. Below 15 % flares (or none) the stock evasion takes over again.
            float fl = FlarePacer.Left(ac);
            if (fl >= 0f && fl < 0.15f)
            {
                if (Now - fightLog > 6f) { fightLog = Now; Plugin.Decision(ac, $"FLARES LOW ({fl * 100f:F0}%): no fighting through an IR missile -> evade"); }
                return false;
            }
            Missile m = H.reactingToMissiles(s);
            fightUntil = Now + 3f;
            if (Now - fightLog > 6f)
            {
                fightLog = Now;
                Plugin.Decision(ac, $"FIGHT THROUGH {(m != null ? m.GetWeaponInfo()?.weaponName : "missile")} (IR): paced flares, nose stays on {t.unitName}, keep firing (radar missiles still get notched)");
            }
            return true;
        }

        // 0.8.70 (Terminal Control, Chicane #786): an escorting helicopter kept going back to its post while a Linebreaker
        // fired IR SAMs at it every 5 s. A second launch from the same ground or ship launcher within 60 s, while we escort
        // and are not shooting back at it, gives up the post for 2 minutes.
        private readonly Dictionary<Unit, float> lastLaunchFrom = new Dictionary<Unit, float>();
        private float escortBlockUntil = -1f;

        // Chicane #1868 flew at a Surf patrol boat through 20+ RAM-45 launches from a
        // Shard corvette 8 km away, flipping evade / fly-to-target each time until the corvette shot it down. Three launches
        // from the same launcher we can't shoot back at, inside 90 s, while attacking something else: drop the target
        // for 3 min and get out of that launcher's reach.
        private readonly Dictionary<Unit, KeyValuePair<int, float>> launchers = new Dictionary<Unit, KeyValuePair<int, float>>();
        internal readonly Dictionary<Unit, float> skipT = new Dictionary<Unit, float>();
        private Vector3 fleeFrom; private float fleeUntil = -1f, fleeR;
        internal bool Skipped(Unit u) => u != null && skipT.TryGetValue(u, out float t) && Now < t;
        internal void Harried(Unit owner)
        {
            if (owner == null || owner is Aircraft || node == null) return;
            launchers.TryGetValue(owner, out var c);
            int n = Now - c.Value > 90f ? 1 : c.Key + 1;
            launchers[owner] = new KeyValuePair<int, float>(n, Now);
            Unit t = H.currentTarget(s);
            // Tarantula #1115 (same match): armed recon of the objective with a 12.7 mm gun ran into the same Linebreaker
            // SAM three times (recon -> evade -> recon) and was shot down on the way home. End the search instead.
            if (n >= 3 && t == null && mode == HMode.Recon)
            {
                reconSpent = true; legs.Clear();
                fleeFrom = owner.transform.position; fleeR = Mathf.Max(Memory.SurfaceRange(owner), 6000f) + 2000f; fleeUntil = Now + 60f;
                launchers[owner] = new KeyValuePair<int, float>(0, Now);
                SetMode(HMode.Avoid, $"RECON OFF: {owner.unitName} has fired {n} missiles at us in 90 s -> stop searching here, leave its {fleeR / 1000f:F0} km reach");
                return;
            }
            if (n < 3 || t == null || t == owner || Skipped(t)) return;
            skipT[t] = Now + 180f;
            fleeFrom = owner.transform.position; fleeR = Mathf.Max(Memory.SurfaceRange(owner), 6000f) + 2000f; fleeUntil = Now + 60f;
            launchers[owner] = new KeyValuePair<int, float>(0, Now);
            H.currentTarget(s) = null; ac.weaponManager.ClearTargetList();
            SetMode(HMode.Avoid, $"BREAK OFF {t.unitName}: {owner.unitName} has fired {n} missiles at us in {90:F0} s and we can't hit it back -> skip {t.unitName} for 3 min, leave its {fleeR / 1000f:F0} km reach");
        }

        internal void EscortUnderFire(Unit owner)
        {
            if (owner == null || owner is Aircraft || node == null) return;
            bool second = lastLaunchFrom.TryGetValue(owner, out float t0) && Now - t0 < 60f;
            lastLaunchFrom[owner] = Now;
            if (!second || mode != HMode.Escort || H.currentTarget(s) == owner) return;
            escortBlockUntil = Now + 120f;
            SetMode(HMode.None, $"ESCORT dropped: {owner.unitName} has fired at us twice in 60 s at our post and we can't shoot back -> leave the post for 2 min");
        }

        /// The ground or ship launcher that just fired at us is inside the range of something we carry: make it the target.
        internal void ShootBack(Unit owner, Missile m, WeaponInfo gun = null)
        {
            if (node == null || owner == null || owner.disabled || owner is Aircraft || HQ == null) return;
            if (!HQ.TryGetKnownPosition(owner, out GlobalPosition gp) || !HQ.IsTargetPositionAccurate(owner, 100f)) return;
            TrackingInfo ti = HQ.GetTrackingData(owner.persistentID);
            if (ti == null) return;
            float d = Vector3.Distance(gp.ToLocalPosition(), Me);
            WeaponStation best = null;
            float bo = 0f;
            Aircraft prev = Memory.Analyzer;
            Memory.Analyzer = ac;
            try
            {
                foreach (WeaponStation ws in ac.weaponStations)
                {
                    WeaponInfo wi = ws?.WeaponInfo;
                    if (wi == null || ws.Ammo <= 0 || wi.cargo || wi.troops || wi.jammer || wi.bomb || ws.Cargo) continue;
                    if (!Brain.SurfaceAttack(owner, wi) || wi.armorTierEffectiveness < owner.definition.armorTier) continue;
                    TargetRequirements tr = wi.targetRequirements;
                    if (d <= tr.minRange || d >= tr.maxRange * 0.95f) continue;
                    float o = CombatAI.AnalyzeTarget(ws, ac, ti, out _, 0f, -1f, 100f).opportunity * (wi.missile ? 1.5f : 1f);
                    if (o > bo) { bo = o; best = ws; }
                }
            }
            finally { Memory.Analyzer = prev; }
            if (best == null) return;
            shooter = owner;
            shooterUntil = Now + 30f;
            if (H.currentTarget(s) == owner) return;
            H.currentTarget(s) = owner;
            ac.weaponManager.currentWeaponStation = best;
            H.currentWeaponInfo(s) = best.WeaponInfo;
            ac.weaponManager.ClearTargetList();
            if (H.Mode(s) != H.Gunship) ac.weaponManager.AddTargetList(owner);
            H.targetDist(s) = float.MaxValue;
            H.targetAngle(s) = 180f;
            if (mode == HMode.Escort || mode == HMode.Recon || mode == HMode.Avoid) SetMode(HMode.None, null);
            if (Now - shootLog < 10f) return;
            shootLog = Now;
            Plugin.Decision(ac, $"SHOOT BACK: {owner.unitName} {(m != null ? "fired " + m.GetWeaponInfo()?.weaponName : "is shooting its " + gun?.weaponName)} at us from {d / 1000f:F1} km, inside our {best.WeaponInfo.weaponName} range ({best.WeaponInfo.targetRequirements.maxRange / 1000f:F1} km) -> it is the target now");
        }
        internal Action<Aircraft.OnRadarWarning> rwrHandler;
        internal Aircraft rwrAircraft;

        private float gunWarnAt = -100f, seenAt = -100f, seenSince = -100f;
        private Unit seenGunner;

        /// Gunfire aimed at us (0.8.19): shoot back at a ground or ship gunner we can reach, like a missile launcher.
        internal void OnGunfire(Unit shooter, WeaponInfo wi)
        {
            if (node == null || shooter == null) return;
            if (shooter != seenGunner || Now - seenAt > 1.5f)
            {
                if (!Geo.Los(shooter.transform.position + Vector3.up * 3f, Me)) return;
                seenGunner = shooter; seenSince = Now;
            }
            seenAt = Now;
            if (Now - seenSince < 1.2f || Now - gunWarnAt < 3f) return;
            gunWarnAt = Now;
            float d = Vector3.Distance(shooter.transform.position, Me);
            Plugin.Decision(ac, $"UNDER GUNFIRE: {shooter.unitName} {wi?.weaponName} from {d / 1000f:F1} km");
            if (!(shooter is Aircraft)) ShootBack(shooter, null, wi);
        }

        private float missilesFirstLog = -100f, unmaskSeenAt = -100f, holdLog = -100f;

        /// a Chicane unmasked at 5.9 km and hung in view for ~50 s before it fired. Once we can see the
        /// target the stock shot needs the nose inside 25 deg (then the missile's alignment), the range inside the
        /// missile's limits and our track within 500 m of the target. Log which one is missing, point the nose,
        /// and if nothing comes of it in 12 s drop back behind cover and come up somewhere else.
        private float unmaskHeight, blindLog = -100f, aimLog = -100f;

        /// the unmasked Chicane could not fire because it was pitched nose down to fly somewhere. Stock only
        /// enters its missile mode (which points the nose at the target) once the nose is already within 25 deg. When
        /// unmasked with a view and the target in range, go straight to that mode so it brings the nose up and on.
        internal void AimOnUnmask()
        {
            if ((mode != HMode.Unmask && mode != HMode.None) || !H.lineOfSight(s)) return;
            Unit t = H.currentTarget(s);
            WeaponInfo w = ac.weaponManager.currentWeaponStation?.WeaponInfo;
            if (t == null || t.disabled || w == null || w.gun || w.bomb || !w.missile || !Brain.SurfaceAttack(t, w)) return;
            if (H.Mode(s) != H.FlyingToTarget) return;
            float d = H.targetDist(s);
            if (d <= w.targetRequirements.minRange || d >= w.targetRequirements.maxRange) return;
            // 0.8.47: both helo-test runs lost a Chicane here: target 145-149 deg off the nose at 210-250 km/h and 3-4 m
            // above ground, the stock missile mode pivots to point at it and pitched the nose 56-72 deg down into the
            // ground. Only stop-and-point when the target is within 60 deg or we are slow; otherwise turn onto it first.
            float spd = ac.rb != null ? ac.rb.velocity.magnitude : 0f;
            if (H.targetAngle(s) > 60f && spd > 20f)
            {
                if (Now - aimLog >= 10f) { aimLog = Now; Plugin.Decision(ac, $"UNMASKED with a view of {t.unitName} at {d / 1000f:F1} km, nose {H.targetAngle(s):F0} deg off at {spd * 3.6f:F0} km/h -> turn onto it first, no pivot near the ground"); }
                return;
            }
            H.SetStockMode(s, H.UsingMissiles);
            if (Now - aimLog < 10f) return;
            aimLog = Now;
            Plugin.Decision(ac, $"UNMASKED with a view of {t.unitName} at {d / 1000f:F1} km, nose {H.targetAngle(s):F0} deg off -> stop, nose on, fire {w.weaponName}");
        }

        // Heartland v0.9.4 audit (Wild Vepr #2366): laser rockets (Lynchpin) had no release control on helicopters: the
        // launch branch skipped laser weapons, so no count, no REMASK, and the stock UseMissiles fired one every 2.5 s
        // while aligned until the mode changed. Laser rockets now go in a counted salvo sized like the fixed-wing one
        // (attacks needed + point-defence extra, at most 8), the trigger stops while the salvo is guided, fire stops when
        // the nose is more than 10 deg off, and the helicopter remasks once the last rocket should have arrived.
        // saturation attacks may use up to the full load of rockets, not just six. When the target
        // is covered by point defence the salvo is sized by the point-defence estimate with no cap other than the rockets
        // aboard; without point defence the cap stays at 8.
        private Unit lgT; private int lgFired, lgNeed; private bool lgSat; private Unit lgSatLogged; private float lgEndAt = -1f;
        // a full-load saturation attack must go at the right unit in a cluster. Among enemy ground
        // units within 1.5 km of the stock pick and inside rocket reach, take the best value per rocket needed (kill
        // rockets plus the point-defence surplus at that unit). Units that shoot down munitions count double, because
        // killing them opens the rest of the cluster. Units the salvo cannot kill with the rockets aboard are skipped.
        private Unit SatTarget(Unit pick, WeaponInfo w, int load, out string why)
        {
            why = null;
            if (!HQ.TryGetKnownPosition(pick, out GlobalPosition pg)) return null;
            Vector3 pp = pg.ToLocalPosition();
            float reach = w.targetRequirements.maxRange;
            Unit best = null; float bestScore = 0f, pickScore = 0f; int bestRockets = 0;
            foreach (var kv in HQ.trackingDatabase)
            {
                if (!kv.Value.TryGetUnit(out Unit u) || u == null || u.disabled || u is Aircraft || u is Missile || u.NetworkHQ == null || u.NetworkHQ == HQ) continue;
                Vector3 up = kv.Value.lastKnownPosition.ToLocalPosition();
                if (Vector3.Distance(up, pp) > 1500f || Geo.FlatDist(up, Me) > reach) continue;
                int r = Mathf.CeilToInt(w.CalcAttacksNeeded(u) - 1e-4f) + Memory.PointDefenceExtra(HQ, u, w.GetMaxSpeed());
                if (r < 1 || r > load) continue;
                float v = Mathf.Max(u.definition != null ? u.definition.value : 0f, 0.01f) * (Memory.HasPointDefence(u) ? 2f : 1f);
                float sc = v / r;
                if (u == pick) pickScore = sc;
                if (sc > bestScore) { bestScore = sc; best = u; bestRockets = r; }
            }
            if (best == null || best == pick || bestScore <= pickScore * 1.2f) return null;
            why = $"{bestRockets} rockets{(Memory.HasPointDefence(best) ? ", shoots down munitions" : "")}, value per rocket {bestScore / Mathf.Max(pickScore, 1e-4f):F1}x";
            return best;
        }

        private int LoadOf(WeaponInfo w)
        {
            int n = 0;
            foreach (WeaponStation ws in ac.weaponStations)
                if (ws != null && ws.WeaponInfo == w) n += ws.Ammo;
            return n;
        }
        internal bool LaserHold(Unit t, WeaponInfo w)
        {
            if (t == null || w == null || !w.laserGuided) { lgT = null; return false; }
            if (t != lgT)
            {
                lgT = t; lgFired = 0; lgEndAt = -1f;
                Aircraft prev = Memory.Analyzer; Memory.Analyzer = ac;
                try
                {
                    int load = Mathf.Max(LoadOf(w), 1);
                    int pd = Memory.PointDefenceExtra(HQ, t, w.GetMaxSpeed());
                    if (pd > 0)
                    {
                        Unit best = SatTarget(t, w, load, out string why);
                        if (best != null && best != t)
                        {
                            if (best != lgSatLogged) Plugin.Decision(ac, $"SATURATION TARGET: {best.unitName} instead of {t.unitName} ({why})");
                            lgSatLogged = best;
                            H.currentTarget(s) = best; t = best; lgT = best;
                            pd = Memory.PointDefenceExtra(HQ, t, w.GetMaxSpeed());
                        }
                    }
                    int need = Mathf.CeilToInt(w.CalcAttacksNeeded(t) - 1e-4f) + pd;
                    lgSat = pd > 0;
                    int cap = Mathf.Min(8, load);
                    // beyond 8 rockets only when the target is worth the rockets spent on it
                    if (lgSat && need > cap && (t.definition == null || t.definition.value >= need * w.costPerRound)) cap = load;
                    lgNeed = Mathf.Clamp(need, 1, cap);
                }
                finally { Memory.Analyzer = prev; }
            }
            if (H.targetAngle(s) > 10f) return true;             // nose off: no new rocket
            if (lgFired >= lgNeed) return true;                  // salvo out: guide it, no more
            return false;
        }
        internal void LaserLaunched(Unit t, WeaponInfo w)
        {
            if (t != lgT) LaserHold(t, w);
            lgFired++;
            float tof = KnownDist(t) / Mathf.Max(w.GetMaxSpeed(), 100f) + 2f;
            if (lgFired >= lgNeed) { lgEndAt = Now + tof; Plugin.Decision(ac, $"Fired {w.weaponName} salvo at {t.unitName} ({lgFired} of {lgNeed}, {KnownDist(t) / 1000f:F1} km) -> hold the laser on it {tof:F0} s, then REMASK"); }
            else Plugin.Decision(ac, $"Fired {w.weaponName} at {t.unitName} ({lgFired} of {lgNeed}{(lgSat && lgFired == 1 ? ", SATURATION vs point defence" : "")}, {KnownDist(t) / 1000f:F1} km)");
        }

        // Chicanes #1106/#1112/#1105 unmasked 10-32 times on the same target: each failed
        // pop-up slid sideways a random way and rose again with no line-of-sight test, closing ~0.8 km per try until
        // they were shot at from 1.5 km. Now a failed pop-up picks the nearest spot (300-2000 m around us, inside
        // weapon range, outside known air defence) from which the target is in view at a pop-up height of 40-160 m,
        // flies there low and rises only to that height. No such spot, or 3 failures on one target: skip it 3 min.
        private Vector3 spot; private float spotH = -1f; private bool hasSpot; private Unit spotFor; private int spotFails;
        private void NoView(Unit t, WeaponInfo w, float d)
        {
            if (spotFor != t) { spotFor = t; spotFails = 0; }
            spotFails++;
            hasSpot = false;
            if (spotFails >= 3 || !HQ.TryGetKnownPosition(t, out GlobalPosition kp) || !FindSpot(kp.ToLocalPosition(), w, out spot, out spotH))
            {
                skipT[t] = Now + 180f;
                H.currentTarget(s) = null; ac.weaponManager.ClearTargetList();
                SetMode(HMode.Remask, $"UNMASK on {t.unitName}: {(spotFails >= 3 ? $"{spotFails} pop-ups without a view" : "no spot within 2 km has a view of it")} -> skip it for 3 min");
                return;
            }
            hasSpot = true;
            SetMode(HMode.Remask, $"UNMASK on {t.unitName}: no view after 15 s at {ac.radarAlt:F0} m -> REMASK, low to a spot {Geo.FlatDist(spot, Me):F0} m away with a view at {spotH:F0} m");
        }

        private bool FindSpot(Vector3 tgt, WeaponInfo w, out Vector3 best, out float bestH)
        {
            best = Vector3.zero; bestH = -1f;
            Vector3 me = Me; float bestD = float.MaxValue;
            Vector3 aim = tgt + Vector3.up * 3f;
            float minR = w.targetRequirements.minRange * 1.1f, maxR = w.targetRequirements.maxRange * 0.85f;
            for (float r = 300f; r <= 2000f; r += 425f)
                for (int k = 0; k < 16; k++)
                {
                    float ang = k * 22.5f * Mathf.Deg2Rad;
                    Vector3 p = me + new Vector3(Mathf.Sin(ang), 0f, Mathf.Cos(ang)) * r;
                    float dt = Geo.FlatDist(p, tgt);
                    if (dt < minR || dt > maxR) continue;
                    float g = Geo.Ground(p);
                    if (g < 0.5f) continue;   // not over water (ships see it, and no cover to drop behind)
                    for (float h = 40f; h <= 160f; h += 40f)
                    {
                        Vector3 q = new Vector3(p.x, g + h, p.z);
                        if (!Geo.Los(q, aim)) continue;
                        if (InEnvelope(q, 1.0f, spotFor) != null) break;
                        float cost = r + h * 5f;
                        if (cost < bestD) { bestD = cost; best = new Vector3(p.x, g, p.z); bestH = h; }
                        break;
                    }
                }
            return bestH > 0f;
        }

        private void HoldingFire(Unit t, WeaponInfo w, float d)
        {
            if (!H.lineOfSight(s))
            {
                unmaskSeenAt = -100f;
                if (Now - blindLog >= 5f) { blindLog = Now; Plugin.Decision(ac, $"UNMASKING on {t.unitName} at {d / 1000f:F1} km: {ac.radarAlt:F0} m above ground, no view yet"); }
                if (Now - modeSince < 15f) return;
                NoView(t, w, d);
                return;
            }
            if (unmaskSeenAt < 0f) unmaskSeenAt = Now;
            float held = Now - unmaskSeenAt;
            if (held < 3f) return;
            if (Now - holdLog >= 4f)
            {
                holdLog = Now;
                bool track = HQ.TryGetKnownPosition(t, out GlobalPosition kp) && FastMath.InRange(kp, t.GlobalPosition(), 500f);
                float ang = H.targetAngle(s);
                WeaponStation cst = ac.weaponManager.currentWeaponStation;
                string why = cst != null && cst.SafetyIsOn(ac) ? $"weapons safe: gear {ac.gearState}"
                    : !track ? "our track on it is stale (over 500 m off)"
                    : ang >= 25f ? $"nose {ang:F0} deg off it"
                    : d <= w.targetRequirements.minRange ? $"inside minimum range ({w.targetRequirements.minRange / 1000f:F1} km)"
                    : d >= w.targetRequirements.maxRange ? $"outside range ({w.targetRequirements.maxRange / 1000f:F1} km)"
                    : $"nose {ang:F0} deg off, needs {w.targetRequirements.minAlignment:F0}";
                Plugin.Decision(ac, $"UNMASKED {held:F0} s on {t.unitName} at {d / 1000f:F1} km, no shot yet: {why}");
            }
            if (held < 12f) return;
            unmaskSeenAt = -100f;
            sideDir = Vector3.Cross(Vector3.up, Geo.Flat(ac.transform.forward).normalized) * (UnityEngine.Random.value < 0.5f ? 1f : -1f);
            SetMode(HMode.Remask, $"UNMASK on {t.unitName} gave no shot in 12 s -> REMASK, slide sideways, try again");
        }

        /// the Chicane's 25 mm flex pods are small turrets (+-10 deg, 20 down, 5 up) that aim only at the
        /// weapon manager's target list. In a gun run make sure that list holds exactly the pilot's target, or the
        /// pods hold an old angle / track another unit and the streams cross just off the nose.
        internal void SyncGunPods()
        {
            if (H.Mode(s) != H.Boresight) return;
            Unit t = H.currentTarget(s);
            WeaponStation st = ac.weaponManager.currentWeaponStation;
            if (t == null || st == null || !st.HasTurret()) return;
            var list = ac.weaponManager.GetTargetList();
            if (list.Count == 1 && list[0] == t) return;
            ac.weaponManager.ClearTargetList();
            ac.weaponManager.AddTargetList(t);
            Plugin.Decision(ac, $"GUN RUN: pods were aimed at {(list.Count == 0 ? "nothing" : "another target")} -> {t.unitName}");
        }

        /// Chicanes picked the chin gun for a target, went into the stock gunship orbit with
        /// missiles still on the rails and died circling it. While a missile that can hurt the target is left, use it
        /// (masked approach, unmask, fire, remask); the gun orbit only once they are gone.
        internal void MissilesFirst()
        {
            if (node == null) return;
            Unit t = H.currentTarget(s);
            WeaponStation cur = ac.weaponManager.currentWeaponStation;
            if (t == null || t.disabled || cur?.WeaponInfo == null || !cur.WeaponInfo.gun) return;
            bool air = t is Aircraft;
            WeaponStation best = null; float bestEff = 0.1f;
            foreach (WeaponStation ws in ac.weaponStations)
            {
                WeaponInfo wi = ws?.WeaponInfo;
                if (wi == null || ws == cur || ws.Ammo <= 0 || wi.gun || wi.bomb || wi.jammer || wi.troops || ws.Cargo) continue;
                float eff = air ? wi.effectiveness.antiAir : Mathf.Max(wi.effectiveness.antiSurface, wi.effectiveness.antiRadar);
                if (eff > bestEff) { best = ws; bestEff = eff; }
            }
            if (best == null) return;
            ac.weaponManager.currentWeaponStation = best;
            H.currentWeaponInfo(s) = best.WeaponInfo;
            if (!ac.weaponManager.GetTargetList().Contains(t)) ac.weaponManager.AddTargetList(t);
            if (Now - missilesFirstLog < 10f) return;
            missilesFirstLog = Now;
            Plugin.Decision(ac, $"MISSILES FIRST: {best.Ammo} x {best.WeaponInfo.weaponName} left for {t.unitName} -> missiles, not the {cur.WeaponInfo.weaponName} orbit");
        }

        private static readonly AccessTools.FieldRef<AIHeloCombatState, float> gunshipTime = AccessTools.FieldRefAccess<AIHeloCombatState, float>("gunshipTime");
        private Vector3 passDir;
        private bool passing;
        private float passLog = -100f;

        /// the stock gunship orbit (Tarantula 76 mm, side-firing guns) shrinks 5 m every second
        /// with no floor, so the bank keeps steepening and the target slides out of the gun's arc; and a banked turn swings
        /// the gun off the target anyway. Hold the orbit at 8 km or 40% of the gun's reach (outside the target's air defence), and whenever the target is in
        /// view and on the gun's side, roll out and fly a straight firing pass along the tangent until it leaves the arc.
        private bool GunshipPass()
        {
            WeaponStation st = ac.weaponManager.currentWeaponStation;
            WeaponInfo w = st?.WeaponInfo;
            Unit t = H.currentTarget(s);
            if (w == null || t == null || t.disabled) { passing = false; return false; }
            float reach = w.targetRequirements.maxRange;
            // orbit radius: close enough that the shell's flight is short (the 76 mm lists 25 km but the 0.8.29 Tarantula
            // orbited 13-14 km out and fired nothing), but outside the target's own air defence reach
            float wantR = Mathf.Max(Memory.SurfaceRange(t) * 1.15f, Mathf.Min(0.4f * reach, 8000f));
            float maxT = Mathf.Max(0f, (0.66f * reach - wantR) / 5f);
            gunshipTime(s) = maxT; // fixed radius, not the stock 5 m/s shrink (from 16.5 km that took 28 min)
            if (!st.GetFiringConeDirection(out Vector3 cone, out float coneAng)) { passing = false; return false; }
            if (!HQ.TryGetKnownPosition(t, out GlobalPosition gp)) { passing = false; return false; }
            Vector3 tp = gp.ToLocalPosition();
            Vector3 to = Geo.Flat(tp - Me);
            float d = to.magnitude;
            // gun's side in level flight: the cone direction flattened, relative to the nose
            float sideDot = Vector3.Dot(Geo.Flat(cone).normalized, ac.transform.right);
            if (Mathf.Abs(sideDot) < 0.5f) { passing = false; return false; } // chin / forward guns: stock orbit is fine
            float side = sideDot >= 0f ? 1f : -1f;
            Vector3 fwd = Geo.Flat(ac.transform.forward).normalized;
            Vector3 gunLevel = Vector3.Cross(Vector3.up, fwd) * side;
            float off = Vector3.Angle(gunLevel, to);
            bool inArc = H.lineOfSight(s) && d < reach * 0.95f && d > reach * 0.25f && off < Mathf.Max(coneAng, 10f) * 0.8f;
            if (inArc && !passing)
            {
                passing = true;
                passDir = fwd;
                if (Now - passLog > 15f)
                {
                    passLog = Now;
                    Plugin.Decision(ac, $"GUN PASS: {t.unitName} in view {d / 1000f:F1} km off our {(side > 0f ? "right" : "left")} side, {off:F0} deg off the gun line -> roll wings level, fly straight while the {w.weaponName} bears");
                }
            }
            else if (passing && !inArc) passing = false;
            if (!passing) return false;
            H.destination(s) = (Me + passDir * 8000f).ToGlobalPosition();
            return true;
        }

        private HeloBrain(AIHeloCombatState s) { this.s = s; }

        private List<Threat> Threats => Memory.Known(HQ);

        private void SetMode(HMode m, string why)
        {
            if (mode == m && why == null) return;
            if (mode != m) { mode = m; modeSince = Now; if (m == HMode.Unmask) { unmaskHeight = H.desiredHeight(s); unmaskSeenAt = -100f; } }
            if (why != null) Plugin.Decision(ac, why);
        }

        private Unit InEnvelope(Vector3 p, float margin, Unit ignore)
        {
            foreach (Threat t in Threats)
            {
                if (t.fighter || t.unit == ignore) continue;
                if (Geo.FlatDist(t.pos, p) >= t.range * margin) continue;
                Vector3 tp = t.pos; tp.y = Geo.Ground(tp) + 10f;
                Vector3 q = p; q.y = Mathf.Max(q.y, Geo.Ground(q) + 30f);
                if (Geo.Los(tp, q)) return t.unit;
            }
            return null;
        }

        /// Heading toward goal that keeps the next few km out of known air defence (terrain masking counts).
        private Vector3 RouteDir(Vector3 g, Unit ignore)
        {
            Vector3 d0 = Geo.Flat(g - Me).normalized;
            float dist = Geo.FlatDist(g, Me);
            float baseA = Mathf.Atan2(d0.x, d0.z);
            foreach (float off in new[] { 0f, 20f, -20f, 40f, -40f, 60f, -60f, 90f, -90f, 120f, -120f })
            {
                float a = baseA + off * Mathf.Deg2Rad;
                Vector3 d = new Vector3(Mathf.Sin(a), 0f, Mathf.Cos(a));
                bool ok = true;
                foreach (float r in new[] { 1000f, 2500f, 4000f })
                {
                    if (r > dist + 300f) break;
                    Vector3 p = Me + d * r; p.y = Geo.Ground(p) + 30f;
                    if (InEnvelope(p, 1.05f, ignore) != null) { ok = false; break; }
                }
                if (ok) return d;
            }
            return d0;
        }

        // ------------------------------------------------------------------ 1 s decision (after the stock choice)
        internal void Tick1s()
        {
            if (ac == null || HQ == null) return;
            if (Now - refreshAt > 5f || node == null)
            {
                refreshAt = Now;
                Node n = Node.For(ac.skill, Memory.BombOnly(ac));
                if (node == null || n.Label != node.Label) Plugin.Decision(ac, $"Behaviour (helicopter): {n.Label}");
                node = n;
            }
            int m = LogMode();
            // the Tarantula never flies convoy escort
            bool convoy = Now > escortBlockUntil && node.armedRecon && !(ac.autopilot is AutopilotTiltwing) && Armed() && FindConvoy(out convoyC, out convoyH, out convoyN);
            // 0.8.64 a convoy across more open water than the crossing limit is not ours to escort
            if (convoy && Geo.FlatDist(convoyC, Me) > 3000f && !HeloReach.SameGroup(Me, convoyC) && Water.Km(Me, convoyC) > Tune.HeloMaxWaterCrossKm.Value)
            {
                if (Now - escortLog > 30f) { escortLog = Now; Plugin.Decision(ac, $"ESCORT declined: the convoy is across {Water.Km(Me, convoyC):F1} km of open water"); }
                convoy = false;
            }
            if (convoy)
            {
                HeloBrain other = OtherEscort(convoyC);
                if (ConvoyDanger(convoyC, out string danger)) lastDanger = Now;
                // 0.8.47: "escorting" is our claim (escortUntil live), not the stock mode: in the 0.8.46 test none of the
                // three ever showed HMode.Escort, so none saw another escort and all three re-took the convoy every 30 s
                bool claimed = Now <= escortUntil + 2f;
                bool keep = claimed && other == null && Now - lastDanger < EscortHold;
                if (other != null || (!claimed && danger == null) || (claimed && !keep))
                {
                    string why = other != null ? $"{other.ac.unitName} #{other.ac.persistentID} already escorts the convoy of {convoyN}"
                               : claimed ? $"no known enemy near the convoy for {EscortHold:F0} s"
                               : $"convoy of {convoyN} vehicles, no known enemy near it";
                    if (claimed) { Plugin.Decision(ac, $"ESCORT released: {why} -> armed reconnaissance"); escortUntil = -100f; escorts.Remove(this); if (mode == HMode.Escort) SetMode(HMode.None, null); }
                    else if (Now - escortLog > 30f) { escortLog = Now; Plugin.Decision(ac, $"ESCORT declined: {why} -> armed reconnaissance"); }
                    convoy = false;
                }
                else if (!claimed) { Plugin.Decision(ac, $"ESCORT taken: {danger ?? "danger seen recently"}"); }
            }
            if (convoy) { escortCentre = convoyC.ToGlobalPosition(); escortUntil = Now + 3f; if (!escorts.Contains(this)) escorts.Add(this); }
            else if (Now > escortUntil && mode == HMode.Escort) SetMode(HMode.None, "ESCORT over: no friendly convoy left nearby");
            // escorting: drop a target that is (as far as we know) more than 10 km from the convoy
            Unit ct = H.currentTarget(s);
            if (convoy && ct != null && HQ.TryGetKnownPosition(ct, out GlobalPosition ctp) && Geo.FlatDist(ctp.ToLocalPosition(), convoyC) > EscortEngage)
            {
                Plugin.Decision(ac, $"ESCORT: {ct.unitName} is {Geo.FlatDist(ctp.ToLocalPosition(), convoyC) / 1000f:F1} km from the convoy -> not chasing it, back to the convoy");
                H.currentTarget(s) = null;
                if (mode != HMode.None && mode != HMode.Escort) SetMode(HMode.None, null);
                return;
            }
            if (m == H.Evading) { if (mode != HMode.None) SetMode(HMode.None, null); return; }

            Unit t = H.currentTarget(s);
            WeaponStation st = ac.weaponManager.currentWeaponStation;
            WeaponInfo w = st != null ? st.WeaponInfo : null;

            // after a shot: drop back behind cover and slide sideways before the next unmask
            // 0.8.48: lastFiredTime also moves on every chin-turret burst; in the 0.8.47 escort test each 30 mm burst at the
            // Vehicle Depot was logged as "Fired AGM-48" and sent the Chicane back behind cover every 2-3 s, so the unmask
            // never lasted long enough for the AGM-48 shot (none launched, ~235 shells). REMASK now needs a missile or
            // rocket to have left the aircraft (non-gun ammo went down); a gun burst is only logged.
            float lf = H.lastFiredTime(s);
            int stores = 0;
            foreach (WeaponStation ws in ac.weaponStations)
                if (ws?.WeaponInfo != null && !ws.WeaponInfo.gun && !ws.Cargo) stores += ws.Ammo;
            bool launched = storesSeen >= 0 && stores < storesSeen;
            storesSeen = stores;
            if (lf > lastFiredSeen + 0.01f && !launched)
            {
                lastFiredSeen = lf;
                if (t != null && Now - gunLog >= 10f) { gunLog = Now; Plugin.Decision(ac, $"GUN burst at {t.unitName} ({H.targetDist(s) / 1000f:F1} km), {(w != null ? w.weaponName : "-")} still selected{(st != null && st.SafetyIsOn(ac) ? $" (weapons safe: gear {ac.gearState}, so the missile cannot leave)" : st != null && !st.Ready() ? " (station not ready)" : "")}"); }
            }
            if (launched)
            {
                lastFiredSeen = lf;
                if (t != null && w != null && w.laserGuided) LaserLaunched(t, w);
                if (t != null && w != null && !w.laserGuided && Brain.SurfaceAttack(t, w))
                {
                    sideDir = Vector3.Cross(Vector3.up, Geo.Flat((HQ.TryGetKnownPosition(t, out GlobalPosition fp) ? fp.ToLocalPosition() : Me + ac.transform.forward) - Me).normalized) * (UnityEngine.Random.value < 0.5f ? 1f : -1f);
                    SetMode(HMode.Remask, $"Fired {w.weaponName} at {t.unitName} ({KnownDist(t) / 1000f:F1} km) -> REMASK: drop behind cover, slide sideways, unmask somewhere else");
                    return;
                }
            }
            if (lgEndAt > 0f && Now >= lgEndAt)
            {
                lgEndAt = -1f; Unit lt = lgT; lgT = null;
                sideDir = Vector3.Cross(Vector3.up, Geo.Flat(ac.transform.forward).normalized) * (UnityEngine.Random.value < 0.5f ? 1f : -1f);
                SetMode(HMode.Remask, $"Laser salvo at {(lt != null ? lt.unitName : "the target")} guided in -> REMASK: drop behind cover, slide sideways");
                return;
            }
            if (mode == HMode.Remask && hasSpot)
            {
                if (Geo.FlatDist(spot, Me) > 150f && Now - modeSince < 90f) return;
                hasSpot = false; SetMode(HMode.None, null);
                if (spotH > 0f) { SetMode(HMode.Unmask, null); unmaskHeight = spotH; spotH = -1f; }
            }
            if (mode == HMode.Remask && Now - modeSince < 8f) return;

            // under a radar lock with no missile yet: get on the deck and keep moving (stock helicopters ignore locks)
            if (Now < lockUntil && mode != HMode.Avoid && m != H.Bombing && !HasShot())
            {
                SetMode(HMode.Avoid, null);
            }
            if (fleeUntil > 0f && (Now > fleeUntil || Geo.FlatDist(fleeFrom, Me) > fleeR)) fleeUntil = -1f;
            if (fleeUntil > 0f && mode != HMode.Avoid) SetMode(HMode.Avoid, null);
            if (mode == HMode.Avoid && Now >= lockUntil && fleeUntil < 0f) SetMode(HMode.None, null);
            if (mode == HMode.Avoid) return;

            if (t != null && !t.disabled && w != null && Brain.SurfaceAttack(t, w) && !w.gun && !w.bomb && w.missile)
            {
                float d = KnownDist(t);
                float wr = w.targetRequirements.maxRange;
                bool los = H.lineOfSight(s);
                if (m == H.UsingMissiles) { if (mode != HMode.None && mode != HMode.Avoid) SetMode(HMode.None, null); return; }
                if (d > wr * 0.9f)
                {
                    if (mode != HMode.Approach)
                        SetMode(HMode.Approach, $"APPROACH {t.unitName} masked: nap-of-the-earth to {wr * 0.85f / 1000f:F1} km from it, around known air defence ({d / 1000f:F1} km to go)");
                }
                else if (!los)
                {
                    if (mode != HMode.Unmask)
                        SetMode(HMode.Unmask, $"UNMASK on {t.unitName} at {d / 1000f:F1} km: rise until we see it, fire {w.weaponName}");
                    else HoldingFire(t, w, d);
                }
                else if (mode == HMode.Approach || mode == HMode.Remask) SetMode(HMode.None, null);
                else if (mode == HMode.Unmask) HoldingFire(t, w, d);
                return;
            }
            if (mode == HMode.Approach || mode == HMode.Unmask || mode == HMode.Remask) SetMode(HMode.None, null);

            if (m == H.NoTarget && node.armedRecon)
            {
                if (convoy)
                {
                    goal = convoyC;
                    if (mode != HMode.Escort) SetMode(HMode.Escort, $"ESCORT: friendly convoy of {convoyN} vehicles {Geo.FlatDist(convoyC, Me) / 1000f:F1} km away -> stay within 1 km of it, low, engage targets within 10 km of it");
                    H.timeWithoutTarget(s) = 0f;
                    return;
                }
                if (Plugin.Active(ac) && HeloReach.NothingInReach(ac, out string farWhy) && (reconSpent || !Brain.ReconGoal(ac, out Vector3 rg, out _) || !HeloReach.SameGroup(Me, rg))) { HeloReach.GoHome(ac, H.pilot(s), farWhy); return; }
                if (ReconTick()) { H.timeWithoutTarget(s) = 0f; return; }
            }
            else if (mode == HMode.Recon && m != H.NoTarget && ct != null)
                Plugin.Decision(ac, $"RECON: found {ct.unitName} -> attack");
            if (mode == HMode.Escort || mode == HMode.Recon) SetMode(HMode.None, null);
        }

        // ------------------------------------------------------------------ armed reconnaissance (the other primary mission)
        private readonly List<GlobalPosition> legs = new List<GlobalPosition>();
        private int leg;
        private float reconUntil, lastEyeball = -100f, eyeballFlare = -100f;
        internal bool reconSpent;
        private string reconName;
        private GlobalPosition reconGoalG;
        private WeaponStation eyeball;

        private bool ReconTick()
        {
            if (reconSpent || !Armed()) return false;
            if (legs.Count == 0 || Now > reconUntil)
            {
                if (legs.Count > 0)
                {
                    legs.Clear(); reconSpent = true;
                    Plugin.Decision(ac, $"RECON done: nothing found in {node.reconTime:F0} s over {reconName}, returning to rearm and refuel");
                    return false;
                }
                if (!Brain.ReconGoal(ac, out Vector3 g, out reconName)) return false;
                g = Geo.LandCentre(g, out bool movedC);
                // 0.8.69 Tarantulas flew 20+ km out over the sea to search an objective on
                // another island, spent the whole search time in transit and turned home. A helicopter searches only land it
                // can reach without a long open-water crossing (the same crossing limit as its targets).
                if (!HeloReach.SameGroup(Me, g))
                {
                    reconSpent = true;
                    Plugin.Decision(ac, $"RECON: {reconName} ({Geo.FlatDist(g, Me) / 1000f:F1} km) is across open water from us -> not searching it");
                    return false;
                }
                reconGoalG = g.ToGlobalPosition();
                // run in, then a clover around the area so our sensors see all of it; helicopters search tighter and lower
                float r = node.reconRadius * 0.6f;
                Vector3 inb = Geo.Flat(g - Me).normalized;
                if (inb.sqrMagnitude < 0.5f) inb = Geo.Flat(ac.transform.forward).normalized;
                Vector3 side = Vector3.Cross(Vector3.up, inb);
                // 0.8.65 (Terminal Control): helicopters searched inside a Shard's 15 km reach and ate RAM-45s for minutes;
                // search points a known warship sees and reaches are left out, and no search where it covers the centre
                Unit shipCover = null; int dropped = 0;
                foreach (Vector3 p in new[] { g - inb * r, g + side * r, g + inb * r, g - side * r, g })
                {
                    Vector3 q = Geo.LandLeg(g, p);
                    Unit c = InEnvelope(q, 1.05f, null);
                    if (c is Ship) { shipCover = c; dropped++; continue; }
                    legs.Add(q.ToGlobalPosition());
                }
                if (legs.Count < 2)
                {
                    legs.Clear(); reconSpent = true;
                    Plugin.Decision(ac, $"RECON: {reconName} is inside {(shipCover != null ? shipCover.unitName : "a warship")}'s reach -> not searching it");
                    return false;
                }
                if (dropped > 0) Plugin.Decision(ac, $"RECON: {dropped} search points inside {shipCover.unitName}'s reach left out");
                int wet = 0; foreach (GlobalPosition lg in legs) if (!Geo.Land(lg.ToLocalPosition())) wet++;
                Plugin.Decision(ac, $"RECON route: {legs.Count - wet} land points, {wet} over water{(movedC ? ", centre moved from the sea to the nearest land" : "")}");
                leg = 0;
                reconUntil = Now + node.reconTime;
                eyeball = null;
                foreach (WeaponStation ws in ac.weaponStations)
                    if (ws != null && ws.Ammo > 0 && Brain.IsScanner(ws.WeaponInfo)) { eyeball = ws; break; }
            }
            if (mode != HMode.Recon)
                SetMode(HMode.Recon, $"ARMED RECON of {reconName} ({Geo.FlatDist(reconGoalG.ToLocalPosition(), Me) / 1000f:F1} km): low clover search{(eyeball != null && eyeball.Ammo > 0 ? $", {eyeball.WeaponInfo.weaponName} to scout ahead" : "")}, attack whatever we find");
            if (Geo.FlatDist(legs[leg].ToLocalPosition(), Me) < 800f) { leg++; if (leg >= legs.Count) leg = 1; }
            return true;
        }

        /// Send an Eyeball down the bearing of g when it is in reach and no known air defence sees us. True while steering for it.
        private bool HeloScout(Vector3 g, string where, out Vector3 dest)
        {
            dest = Vector3.zero;
            if (Now - lastEyeball <= node.eyeballInterval) return false;
            if (eyeball == null || eyeball.Ammo <= 0)
            {
                eyeball = null;
                foreach (WeaponStation ws in ac.weaponStations)
                    if (ws != null && ws.Ammo > 0 && Brain.IsScanner(ws.WeaponInfo)) { eyeball = ws; break; }
                if (eyeball == null) { lastEyeball = Now; return false; }
            }
            float d = Geo.FlatDist(g, Me);
            WeaponInfo wi = eyeball.WeaponInfo;
            if (d >= wi.targetRequirements.maxRange * Scout.Reach || d <= wi.targetRequirements.minRange * 2f || InEnvelope(Me, 1f, null) != null) return false;
            Vector3 to = Geo.Flat(g - Me).normalized;
            if (Vector3.Angle(to, Geo.Flat(ac.transform.forward)) < 4f)
            {
                if (Scout.Launch(ac, eyeball, g, where)) { lastEyeball = Now; eyeballFlare = -100f; }
                else if (eyeball.Ready())
                {
                    // helicopters fly nose-down: slow down to bring the nose up for the launch (give up after 10 s)
                    if (eyeballFlare < 0f) eyeballFlare = Now;
                    if (Now - eyeballFlare < 10f) { dest = Me + to * 40f; return true; }
                    lastEyeball = Now - node.eyeballInterval + 15f; eyeballFlare = -100f;
                }
            }
            dest = Me + to * 3000f;
            return true;
        }

        private Vector3 RunRecon()
        {
            Vector3 g = reconGoalG.ToLocalPosition();
            bool locked = Now < lockUntil + 4f;
            H.desiredHeight(s) = locked ? 10f : 60f;
            if (HeloScout(g, $"toward {reconName}", out Vector3 sd)) return sd;
            Vector3 p = legs.Count > 0 ? legs[Mathf.Min(leg, legs.Count - 1)].ToLocalPosition() : g;
            return Me + Route(p, null) * 3000f;
        }

        internal int LogMode()
        {
            int m = H.Mode(s);
            if (m != lastStockMode)
            {
                Unit tt = H.currentTarget(s);
                WeaponInfo wi = H.currentWeaponInfo(s);
                Plugin.Decision(ac, $"Mode: {H.Name(m)}{(tt != null ? $" (target {tt.unitName}{(wi != null ? ", " + wi.weaponName : "")}, {KnownDist(tt) / 1000f:F1} km)" : "")}");
                lastStockMode = m;
            }
            return m;
        }

        /// The biggest group of moving friendly ground vehicles within 25 km.
        private bool FindConvoy(out Vector3 centre, out Vector3 heading, out int count)
        {
            centre = heading = Vector3.zero; count = 0;
            var movers = new List<Unit>();
            foreach (PersistentID id in HQ.factionUnits)
            {
                if (!UnitRegistry.TryGetUnit(id, out Unit u) || u == null || u.disabled || !(u is GroundVehicle) || u.speed < 2f) continue;
                if (Geo.FlatDist(u.transform.position, Me) > 25000f) continue;
                movers.Add(u);
            }
            foreach (Unit a in movers)
            {
                int n = 0; Vector3 sum = Vector3.zero, vel = Vector3.zero;
                foreach (Unit b in movers)
                    if (Geo.FlatDist(a.transform.position, b.transform.position) < 1500f)
                    {
                        n++; sum += b.transform.position;
                        if (b.rb != null) vel += b.rb.linearVelocity;
                    }
                if (n > count) { count = n; centre = sum / n; heading = Geo.Flat(vel).normalized; }
            }
            if (heading.sqrMagnitude < 0.5f) heading = Geo.Flat(centre - Me).normalized;
            return count >= 2;
        }

        // ------------------------------------------------------------------ every physics step (instead of the stock mode)
        internal bool Run()
        {
            if (ac == null) return false;
            if (H.Mode(s) == H.Gunship && node != null && GunshipPass()) return true;
            if (mode == HMode.None) return false;
            int sm = H.Mode(s);
            if (sm == H.UsingMissiles || sm == H.Bombing || sm == H.Gunship || sm == H.Boresight || sm == H.BreakOff) return false;
            Unit t = H.currentTarget(s);
            Vector3 dest;
            switch (mode)
            {
                case HMode.Approach:
                    if (t == null || !HQ.TryGetKnownPosition(t, out GlobalPosition ap)) return false;
                    if (!HeloScout(ap.ToLocalPosition(), $"ahead of our attack on {t.unitName}", out dest)) dest = Me + Route(ap.ToLocalPosition(), t) * 3000f;
                    H.desiredHeight(s) = Departure.Low(ac, NoeHeight);
                    break;
                case HMode.Unmask:
                    {
                        if (t == null || !HQ.TryGetKnownPosition(t, out GlobalPosition kp)) return false;
                        // 0.8.22: rise nearly in place (creep 300 m toward it) instead of flying at it blind, and hold our
                        // own height: the stock altitude logic caps its height at 100 m once a second and drops 20 m when it sees
                        Vector3 kpos = kp.ToLocalPosition();
                        if (!H.lineOfSight(s)) unmaskHeight = Mathf.Min(unmaskHeight + 15f * Time.fixedDeltaTime, 250f);
                        H.desiredHeight(s) = unmaskHeight;
                        dest = Vector3.Distance(kpos, Me) > 600f ? Me + Geo.Flat(kpos - Me).normalized * 300f : kpos;
                        break;
                    }
                case HMode.Remask:
                    if (hasSpot) { dest = spot; H.desiredHeight(s) = Departure.Low(ac, NoeHeight); break; }
                    dest = Me + sideDir * 2000f;
                    H.desiredHeight(s) = Departure.Low(ac, NoeHeight);
                    break;
                case HMode.Avoid:
                    {
                        Vector3 v = Geo.Flat(ac.transform.forward).normalized;
                        if (fleeUntil > 0f) { dest = Me + Geo.Flat(Me - fleeFrom).normalized * 3000f; H.desiredHeight(s) = Departure.Low(ac, 20f); break; }
                        foreach (var kv in rwr)
                            if (Now - kv.Value.Value < 6f) { v = Vector3.Cross(Vector3.up, kv.Value.Key); if (Vector3.Dot(v, ac.transform.forward) < 0f) v = -v; break; }
                        dest = Me + v * 3000f;
                        H.desiredHeight(s) = Departure.Low(ac, 20f);
                        break;
                    }
                case HMode.Recon:
                    dest = RunRecon();
                    break;
                case HMode.Escort:
                    {
                        Vector3 g = goal;
                        float d = Geo.FlatDist(g, Me);
                        // circle the point once there, staying low (escort: inside 1 km of the convoy)
                        float r = EscortRadius * 0.7f;
                        if (d < r * 1.3f) g = g + Vector3.Cross(Vector3.up, Geo.Flat(g - Me).normalized) * r;
                        dest = Me + Route(g, null) * Mathf.Min(3000f, Mathf.Max(d, 800f));
                        H.desiredHeight(s) = Departure.Low(ac, NoeHeight);
                        break;
                    }
                default: return false;
            }
            H.destination(s) = dest.ToGlobalPosition();
            return true;
        }

        internal void OnRadarWarning(Aircraft.OnRadarWarning e)
        {
            if (e.emitter == null || ac == null || !Rwr.Dangerous(e)) return;
            Vector3 dir = Geo.Flat(e.emitter.transform.position - Me).normalized;
            bool first = !rwr.TryGetValue(e.emitter, out var prev) || Now - prev.Value > 10f;
            rwr[e.emitter] = new KeyValuePair<Vector3, float>(dir, Now);
            if (!e.detected) return;
            lockUntil = Now + 6f;
            if (first) Plugin.Decision(ac, $"RADAR WARNING: {e.emitter.unitName} tracking us, bearing {Geo.Bearing(Me, e.emitter.transform.position):F0} -> deck, turn side-on, keep moving");
        }
    }

    [HarmonyPatch(typeof(AIHeloCombatState), "ChooseCombatMode")]
    internal static class AIHeloCombatState_ChooseCombatMode
    {
        // stock: once the reaction timer runs out every mode check returns "evading" until the warning is over
        private static void Prefix(AIHeloCombatState __instance)
        {
            try
            {
                Aircraft ac = H.aircraft(__instance);
                if (ac == null || !Plugin.Active(ac)) return;
                HeloBrain.Get(__instance).MissilesFirst();
                if (H.reactingToMissiles(__instance) == null || H.missileReactTime(__instance) > 0f) return;
                if (HeloBrain.Get(__instance).FightThrough()) H.reactingToMissiles(__instance) = null;
            }
            catch (Exception e) { Plugin.Warn("Helo.FightThrough", e); }
        }

        private static void Postfix(AIHeloCombatState __instance)
        {
            try
            {
                Aircraft ac = H.aircraft(__instance);
                if (ac == null || (!Plugin.Active(ac) && !Plugin.LogStock.Value)) return;
                HeloBrain b = HeloBrain.Get(__instance);
                if (!Plugin.Active(ac)) { b.LogMode(); return; }
                b.Tick1s();
                b.SyncGunPods();
                b.AimOnUnmask();
            }
            catch (Exception e) { Plugin.Warn("Helo.ChooseCombatMode", e); }
        }
    }

    [HarmonyPatch(typeof(AIHeloCombatState), "AssessHQTargets")]
    internal static class AIHeloCombatState_AssessHQTargets
    {
        private static void Postfix(AIHeloCombatState __instance)
        {
            try
            {
                Aircraft ac = H.aircraft(__instance);
                if (ac == null || !Plugin.Active(ac)) return;
                Unit ct = H.currentTarget(__instance);
                WeaponStation cws = ac.weaponManager.currentWeaponStation;
                // laser rockets are for ground targets: the Wild Vepr picked Lynchpins against a Wild Vepr and a Brawler
                bool laserAtAir = ct is Aircraft && cws?.WeaponInfo != null && cws.WeaponInfo.laserGuided && !cws.WeaponInfo.gun;
                if (laserAtAir || HeloBrain.Get(__instance).Skipped(ct)) { H.currentTarget(__instance) = null; ac.weaponManager.ClearTargetList(); }
            }
            catch (Exception e) { Plugin.Warn("Helo.Assess", e); }
        }
    }

    // helicopters fire rockets only with the nose level or up, so a rocket never leaves pointing at the
    // ground in front of them. The trigger in UseMissiles (laser rockets) and UseBoresightWeapon (unguided rockets) is held
    // while the nose is more than 1 deg down; a laser rocket shot also lifts the aim point to our own height so the nose
    // comes up (the rocket guides down onto the laser spot).
    internal static class RocketGate
    {
        internal static bool block;
        private static readonly Dictionary<Aircraft, float> logAt = new Dictionary<Aircraft, float>();
        internal static float Pitch(Aircraft ac) => Mathf.Asin(Mathf.Clamp(ac.transform.forward.y, -1f, 1f)) * Mathf.Rad2Deg;
        internal static bool NoseDown(Aircraft ac, WeaponInfo w)
        {
            if (!Tune.HeloRocketsLevel.Value || w == null || w.gun) return false;
            float p = Pitch(ac);
            if (p >= -1f) return false;
            if (!logAt.TryGetValue(ac, out float t) || Time.timeSinceLevelLoad - t > 10f)
            {
                logAt[ac] = Time.timeSinceLevelLoad;
                Plugin.Decision(ac, $"ROCKETS HELD: nose {-p:F0} deg down, {w.weaponName} only fires level or nose up");
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Pilot), "Fire")]
    internal static class Pilot_Fire_RocketGate
    {
        private static bool Prefix() => !RocketGate.block;
    }

    [HarmonyPatch(typeof(AIHeloCombatState), "UseBoresightWeapon")]
    internal static class AIHeloCombatState_UseBoresight_Level
    {
        private static void Prefix(AIHeloCombatState __instance)
        {
            RocketGate.block = false;
            try
            {
                Aircraft ac = H.aircraft(__instance);
                if (ac != null && Plugin.Active(ac)) RocketGate.block = RocketGate.NoseDown(ac, H.currentWeaponInfo(__instance));
            }
            catch (Exception e) { Plugin.Warn("Helo.RocketGate", e); }
        }
        private static void Postfix() => RocketGate.block = false;
        private static Exception Finalizer(Exception __exception) { RocketGate.block = false; return __exception; }
    }

    [HarmonyPatch(typeof(AIHeloCombatState), "UseMissiles")]
    internal static class AIHeloCombatState_UseMissiles_Laser
    {
        private static bool Prefix(AIHeloCombatState __instance)
        {
            try
            {
                Aircraft ac = H.aircraft(__instance);
                if (ac == null || !Plugin.Active(ac)) return true;
                Unit t = H.currentTarget(__instance);
                WeaponInfo w = H.currentWeaponInfo(__instance);
                if (w == null || !w.laserGuided) return true;
                if (!HeloBrain.Get(__instance).LaserHold(t, w))
                {
                    if (!RocketGate.NoseDown(ac, w)) return true;
                    if (t != null && ac.NetworkHQ.TryGetKnownPosition(t, out GlobalPosition lp))
                    {
                        Vector3 d = lp.ToLocalPosition(); Vector3 me = ac.transform.position;
                        d.y = Mathf.Max(d.y, me.y);
                        H.destination(__instance) = d.ToGlobalPosition();
                    }
                    return false;
                }
                // hold the nose on the target for the laser, no trigger
                if (t != null && ac.NetworkHQ.TryGetKnownPosition(t, out GlobalPosition kp)) H.destination(__instance) = kp;
                return false;
            }
            catch (Exception e) { Plugin.Warn("Helo.LaserSalvo", e); return true; }
        }
    }

    [HarmonyPatch(typeof(AIHeloCombatState), "RunCombatModes")]
    internal static class AIHeloCombatState_RunCombatModes
    {
        private static bool Prefix(AIHeloCombatState __instance)
        {
            try
            {
                Aircraft ac = H.aircraft(__instance);
                if (ac == null || !Plugin.Active(ac) || H.Mode(__instance) == H.Evading) return true;
                HeloBrain hb = HeloBrain.Get(__instance);
                hb.OpportunityAam();   // 0.9.7
                return !hb.Run();
            }
            catch (Exception e) { Plugin.Warn("Helo.RunCombatModes", e); return true; }
        }
    }

    [HarmonyPatch(typeof(AIHeloCombatState), "AIHeloCombatState_OnMissileAlert")]
    internal static class AIHeloCombatState_OnMissileAlert
    {
        private static void Postfix(AIHeloCombatState __instance, MissileWarning.OnMissileWarning e)
        {
            try
            {
                Aircraft ac = H.aircraft(__instance);
                if (ac == null || e.missile == null) return;
                bool tuned = Plugin.Active(ac);
                Missile m = e.missile;
                Vector3 to = m.transform.position - ac.transform.position;
                float aspect = Vector3.Angle(ac.transform.forward, to);
                if (tuned)
                {
                    HeloBrain b = HeloBrain.Get(__instance);
                    // stock: 0.25-2 s x (1 + 2 x behind), counted down by skill per second -> up to 6 s at skill 1
                    if (b.node != null && b.node.fastMissileReact)
                        H.missileReactTime(__instance) = Mathf.Min(H.missileReactTime(__instance), UnityEngine.Random.Range(0.4f, 1.2f));
                    b.ShootBack(m.owner, m);
                    b.Harried(m.owner);
                    b.EscortUnderFire(m.owner);
                }
                Unit owner = m.owner;
                Plugin.Decision(ac, $"MISSILE WARNING: {m.GetWeaponInfo()?.weaponName} ({m.GetSeekerType()}) from {(owner != null ? owner.unitName : "?")} at {to.magnitude / 1000f:F1} km, {aspect:F0} deg off our nose, {ac.radarAlt:F0} m above ground, reaction in {H.missileReactTime(__instance) / Mathf.Max(ac.skill, 0.01f):F1} s{AIPilotCombatModes_OnMissileAlert.FlareNote(ac)}");
            }
            catch (Exception ex) { Plugin.Warn("Helo.OnMissileAlert", ex); }
        }
    }

    [HarmonyPatch(typeof(AIHeloCombatState), nameof(AIHeloCombatState.EnterState))]
    internal static class AIHeloCombatState_EnterState
    {
        private static void Postfix(AIHeloCombatState __instance)
        {
            try
            {
                Aircraft ac = H.aircraft(__instance);
                if (ac == null) return;
                HeloBrain b = HeloBrain.Get(__instance);
                b.mode = HMode.None;
                // one recon sweep per sortie: the combat state is re-entered after every evade / target loss, which used to
                // re-arm the sweep and kept helicopters up all match. Only a landed helicopter gets a new sweep.
                if (ac.radarAlt < 10f) b.reconSpent = false;
                if (b.rwrAircraft != null && b.rwrHandler != null) b.rwrAircraft.onRadarWarning -= b.rwrHandler;
                if (Plugin.Active(ac))
                {
                    b.rwrHandler = b.OnRadarWarning;
                    b.rwrAircraft = ac;
                    ac.onRadarWarning += b.rwrHandler;
                }
            }
            catch (Exception e) { Plugin.Warn("Helo.EnterState", e); }
        }
    }

    [HarmonyPatch(typeof(AIHeloCombatState), nameof(AIHeloCombatState.LeaveState))]
    internal static class AIHeloCombatState_LeaveState
    {
        private static readonly MethodInfo alert = AccessTools.Method(typeof(AIHeloCombatState), "AIHeloCombatState_OnMissileAlert");

        private static void Postfix(AIHeloCombatState __instance)
        {
            try
            {
                Aircraft ac = H.aircraft(__instance);
                if (ac == null) return;
                HeloBrain b = HeloBrain.Get(__instance);
                if (b.rwrAircraft != null && b.rwrHandler != null) { b.rwrAircraft.onRadarWarning -= b.rwrHandler; b.rwrAircraft = null; }
                // stock bug: the missile-warning handler is added on every EnterState and never removed
                if (Plugin.Active(ac) && alert != null)
                {
                    var del = (Action<MissileWarning.OnMissileWarning>)Delegate.CreateDelegate(typeof(Action<MissileWarning.OnMissileWarning>), __instance, alert, false);
                    if (del != null) ac.GetMissileWarningSystem().onMissileWarning -= del;
                }
                Plugin.Decision(ac, "Leaving helicopter combat (landing, transport or parked)");
            }
            catch (Exception e) { Plugin.Warn("Helo.LeaveState", e); }
        }
    }
}
