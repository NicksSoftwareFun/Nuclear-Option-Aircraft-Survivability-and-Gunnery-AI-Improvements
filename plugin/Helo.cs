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
        // CombatMode enum order in the stock helicopter AI
        internal const int FlyingToTarget = 0, Evading = 1, BreakOff = 2, NoTarget = 3, Bombing = 4, Gunship = 5, UsingMissiles = 6, Boresight = 7;
        internal static readonly string[] ModeNames = { "Flying to target", "Evading missiles", "Breaking off", "No target", "Bombing", "Gunship", "Using missiles", "Gun run" };
        internal static string Name(int m) => m >= 0 && m < ModeNames.Length ? ModeNames[m] : m.ToString();
    }

    internal enum HMode { None, Approach, Unmask, Remask, Escort, Recon, Avoid }

    /// Attack helicopter tactics layered on the stock helicopter AI: threat-aware masked approach, unmask / fire /
    /// remask, convoy escort, holding near the objective instead of going home, quicker missile reaction, logging.
    internal class HeloBrain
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
        private float lastFiredSeen, lockUntil, refreshAt = -100f;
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
            Missile m = H.reactingToMissiles(s);
            fightUntil = Now + 3f;
            if (Now - fightLog > 6f)
            {
                fightLog = Now;
                Plugin.Decision(ac, $"FIGHT THROUGH {(m != null ? m.GetWeaponInfo()?.weaponName : "missile")} (IR): paced flares, nose stays on {t.unitName}, keep firing (radar missiles still get notched)");
            }
            return true;
        }

        /// The ground or ship launcher that just fired at us is inside the range of something we carry: make it the target.
        internal void ShootBack(Unit owner, Missile m)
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
            Plugin.Decision(ac, $"SHOOT BACK: {owner.unitName} fired {m?.GetWeaponInfo()?.weaponName} at us from {d / 1000f:F1} km, inside our {best.WeaponInfo.weaponName} range ({best.WeaponInfo.targetRequirements.maxRange / 1000f:F1} km) -> it is the target now");
        }
        internal Action<Aircraft.OnRadarWarning> rwrHandler;
        internal Aircraft rwrAircraft;

        private HeloBrain(AIHeloCombatState s) { this.s = s; }

        private List<Threat> Threats => Memory.Known(HQ);

        private void SetMode(HMode m, string why)
        {
            if (mode == m && why == null) return;
            if (mode != m) { mode = m; modeSince = Now; }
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
            bool convoy = node.armedRecon && Armed() && FindConvoy(out convoyC, out convoyH, out convoyN);
            if (convoy) { escortCentre = convoyC.ToGlobalPosition(); escortUntil = Now + 3f; }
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
            float lf = H.lastFiredTime(s);
            if (lf > lastFiredSeen + 0.01f)
            {
                lastFiredSeen = lf;
                if (t != null && w != null && !w.laserGuided && Brain.SurfaceAttack(t, w))
                {
                    sideDir = Vector3.Cross(Vector3.up, Geo.Flat((HQ.TryGetKnownPosition(t, out GlobalPosition fp) ? fp.ToLocalPosition() : Me + ac.transform.forward) - Me).normalized) * (UnityEngine.Random.value < 0.5f ? 1f : -1f);
                    SetMode(HMode.Remask, $"Fired {w.weaponName} at {t.unitName} ({H.targetDist(s) / 1000f:F1} km) -> REMASK: drop behind cover, slide sideways, unmask somewhere else");
                    return;
                }
            }
            if (mode == HMode.Remask && Now - modeSince < 8f) return;

            // under a radar lock with no missile yet: get on the deck and keep moving (stock helicopters ignore locks)
            if (Now < lockUntil && mode != HMode.Avoid && m != H.Bombing && !HasShot())
            {
                SetMode(HMode.Avoid, null);
            }
            if (mode == HMode.Avoid && Now >= lockUntil) SetMode(HMode.None, null);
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
                }
                else if (mode == HMode.Approach || mode == HMode.Remask) SetMode(HMode.None, null);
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
                    Plugin.Decision(ac, $"RECON: searched {reconName} for {node.reconTime / 60f:F0} min, nothing found -> home to rearm and refuel");
                    return false;
                }
                if (!Brain.ReconGoal(ac, out Vector3 g, out reconName)) return false;
                reconGoalG = g.ToGlobalPosition();
                // run in, then a clover around the area so our sensors see all of it; helicopters search tighter and lower
                float r = node.reconRadius * 0.6f;
                Vector3 inb = Geo.Flat(g - Me).normalized;
                if (inb.sqrMagnitude < 0.5f) inb = Geo.Flat(ac.transform.forward).normalized;
                Vector3 side = Vector3.Cross(Vector3.up, inb);
                foreach (Vector3 p in new[] { g - inb * r, g + side * r, g + inb * r, g - side * r, g }) legs.Add(p.ToGlobalPosition());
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

        private Vector3 RunRecon()
        {
            Vector3 g = reconGoalG.ToLocalPosition();
            bool locked = Now < lockUntil + 4f;
            H.desiredHeight(s) = locked ? 10f : 60f;
            WeaponStation eb = eyeball;
            if (eb != null && eb.Ammo > 0 && Now - lastEyeball > node.eyeballInterval)
            {
                float d = Geo.FlatDist(g, Me);
                WeaponInfo wi = eb.WeaponInfo;
                if (d < wi.targetRequirements.maxRange * 1.3f && d > wi.targetRequirements.minRange * 2f && InEnvelope(Me, 1f, null) == null)
                {
                    float off = Vector3.Angle(Geo.Flat(g - Me), Geo.Flat(ac.transform.forward));
                    if (off < 4f)
                    {
                        if (Scout.Launch(ac, eb, g, $"toward {reconName}")) { lastEyeball = Now; eyeballFlare = -100f; }
                        else if (!Scout.NoseUp(ac))
                        {
                            // helicopters fly nose-down: slow down to bring the nose level for the launch (give up after 10 s)
                            if (eyeballFlare < 0f) eyeballFlare = Now;
                            if (Now - eyeballFlare < 10f) return Me + Geo.Flat(g - Me).normalized * 40f;
                            lastEyeball = Now - node.eyeballInterval + 15f; eyeballFlare = -100f;
                        }
                    }
                    return Me + Geo.Flat(g - Me).normalized * 3000f;
                }
            }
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
            if (mode == HMode.None || ac == null) return false;
            int sm = H.Mode(s);
            if (sm == H.UsingMissiles || sm == H.Bombing || sm == H.Gunship || sm == H.Boresight || sm == H.BreakOff) return false;
            Unit t = H.currentTarget(s);
            Vector3 dest;
            switch (mode)
            {
                case HMode.Approach:
                    if (t == null || !HQ.TryGetKnownPosition(t, out GlobalPosition ap)) return false;
                    dest = Me + Route(ap.ToLocalPosition(), t) * 3000f;
                    H.desiredHeight(s) = NoeHeight;
                    break;
                case HMode.Unmask:
                    if (t == null || !HQ.TryGetKnownPosition(t, out GlobalPosition kp)) return false;
                    dest = kp.ToLocalPosition();
                    if (!H.lineOfSight(s)) H.desiredHeight(s) = Mathf.Min(H.desiredHeight(s) + 15f * Time.fixedDeltaTime, 250f);
                    break;
                case HMode.Remask:
                    dest = Me + sideDir * 2000f;
                    H.desiredHeight(s) = NoeHeight;
                    break;
                case HMode.Avoid:
                    {
                        Vector3 v = Geo.Flat(ac.transform.forward).normalized;
                        foreach (var kv in rwr)
                            if (Now - kv.Value.Value < 6f) { v = Vector3.Cross(Vector3.up, kv.Value.Key); if (Vector3.Dot(v, ac.transform.forward) < 0f) v = -v; break; }
                        dest = Me + v * 3000f;
                        H.desiredHeight(s) = 20f;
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
                        H.desiredHeight(s) = NoeHeight;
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
            }
            catch (Exception e) { Plugin.Warn("Helo.ChooseCombatMode", e); }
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
                return !HeloBrain.Get(__instance).Run();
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
                b.reconSpent = false;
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
