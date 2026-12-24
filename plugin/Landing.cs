using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace AIPilotTuning
{
    /// 0.8.71: helicopters carrying a combat vehicle land it instead of airdropping it, as close to the fight as a landing
    /// zone with a terrain feature between it and every known enemy air defence and armed ground unit allows (own-side
    /// tracks only). The zone must be flat and open, at least a minimum distance from the nearest known enemy, and the
    /// last kilometre of the approach must be masked too. No such zone: the stock choice (standoff landing or airdrop).
    /// Missiles on the approach: abort to the stock airdrop for 2 minutes.
    /// 0.9.0 Air Assault (design): a planned landing point P with a compass heading, and a commit point on a
    /// fixed run-in line (the air assault version of a weapons release point). The AI flies a terrain-masked ingress
    /// route to the start of the run-in S, runs in low along the landing heading, and at the commit point the plugin
    /// takes full control: brake to a hover over P (Ibis: pusher fans in reverse; Tarantula: nacelles to VTOL with a
    /// longer run-in), yaw to the heading, descend, unload. On slopes over 8 deg it holds a 3 m hover and unloads
    /// down the ramp (pinnacle unload; the game ramp-deploys below 5 m radar altitude). Masking is tested on the fixed
    /// corridor P / run-in, not on a line from wherever the aircraft is. No masked LZ: hold low out of reach and
    /// re-plan (never the stock 200 m airdrop). Missile on the approach: stay low, egress, plan again.
    internal class Landing
    {
        private static readonly ConditionalWeakTable<AIHeloTransportState, Landing> table = new ConditionalWeakTable<AIHeloTransportState, Landing>();
        internal static Landing Get(AIHeloTransportState s)
        {
            Aircraft a = H.aircraft(s);
            if (a != null && !AIHeloTransportState_DeployCargo_Guard.spawn.ContainsKey(a)) AIHeloTransportState_DeployCargo_Guard.spawn[a] = a.transform.position;
            return table.GetValue(s, k => new Landing(k));
        }
        internal bool OnOwnPoint => hasLz && phase >= Phase.Hover && Geo.FlatDist(lz, Me) < 300f;
        /// aircraft under Air Assault control from the commit point on (read by the Hover patches every physics step)
        internal static readonly Dictionary<Aircraft, Landing> Flying = new Dictionary<Aircraft, Landing>();
        /// aircraft leaving the landing point under Air Assault control (FixedUpdateState postfix lifts them off)
        internal static readonly Dictionary<Aircraft, Landing> Egressing = new Dictionary<Aircraft, Landing>();
        private bool toS;
        private int ammo0 = -1;   // cargo count when the slope unload began   // after a close miss: fly out to S before the new run-in line starts

        /// New, shorter run-in line from where we are. Far enough out (700 m+): the line runs from here to the point and
        /// the run-in starts now. Closer: carry on 600 m, then come back on a line from there.
        private void Rejoin(Aircraft a, Vector3 me, float d, string why)
        {
            Vector3 v = Geo.Flat(a.rb.linearVelocity);
            if (d >= 700f)
            {
                u = Geo.Flat(lz - me).normalized; S = me; route.Clear(); route.Add(S);
                phase = Phase.RunIn;
                Plugin.Decision(a, $"AIR ASSAULT: {why} -> new run-in line from here, {d:F0} m, heading {Mathf.Repeat(Mathf.Atan2(u.x, u.z) * Mathf.Rad2Deg, 360f):F0}");
            }
            else
            {
                Vector3 fwd = v.sqrMagnitude > 4f ? v.normalized : Geo.Flat(me - lz).normalized;
                S = me + fwd * 600f; u = Geo.Flat(lz - S).normalized; route.Clear(); route.Add(S);
                phase = Phase.Transit; toS = true;
                Plugin.Decision(a, $"AIR ASSAULT: {why}, {d:F0} m from the point -> on 600 m, then a new {Geo.FlatDist(S, lz):F0} m run-in line back to it");
            }
        }
        private bool egressing; private float egressAt; private Vector3 egressFrom, egressDir;
        // the Tarantula lifted 2 s after the bay emptied and flipped the second LCV25 (5.5 m long) still on the ramp
        internal float RampClear => Ibis ? 2.0f : 4.5f;
        // even 4.5 s left the second truck stuck on the ramp (slope hover). Lift only once no vehicle of ours is
        // left within the aircraft's radius + 3 m (checked 4x a second), after the minimum wait, at most 15 s.
        private float clearT = -100f; private bool clearOk;
        internal bool LiftOk
        {
            get
            {
                float w = Now - egressAt;
                if (w < RampClear) return false;
                if (w > 15f) return true;
                if (Now - clearT > 0.25f) { clearT = Now; clearOk = !CargoNear(); }
                return clearOk;
            }
        }
        private bool CargoNear()
        {
            if (ac == null) return false;
            foreach (Collider c in Physics.OverlapSphere(ac.transform.position, ac.maxRadius + 3f, ~0, QueryTriggerInteraction.Ignore))
            {
                GroundVehicle gv = c.GetComponentInParent<GroundVehicle>();
                if (gv != null && !gv.disabled && gv.NetworkHQ == ac.NetworkHQ) return true;
            }
            return false;
        }
        /// aircraft the Air Assault is flying (planning, holding or landing): the transport routing stays out
        private static readonly Dictionary<Aircraft, float> owned = new Dictionary<Aircraft, float>();
        internal static bool Owns(Aircraft a) => a != null && owned.TryGetValue(a, out float t) && Time.timeSinceLevelLoad - t < 2.5f;

        internal static readonly AccessTools.FieldRef<AIHeloTransportState, WeaponStation> cargo = AccessTools.FieldRefAccess<AIHeloTransportState, WeaponStation>("cargoWeaponStation");
        internal static readonly AccessTools.FieldRef<AIHeloTransportState, bool> hotLZ = AccessTools.FieldRefAccess<AIHeloTransportState, bool>("hotLZ");
        internal static readonly AccessTools.FieldRef<AIHeloTransportState, float> targetDist = AccessTools.FieldRefAccess<AIHeloTransportState, float>("targetDist");

        private readonly AIHeloTransportState s;
        private Aircraft ac => H.aircraft(s);
        private FactionHQ HQ => ac != null ? ac.NetworkHQ : null;
        // Everything the planner stores (landing point, run-in, route, enemies) is in world coordinates. The game moves
        // its floating origin as the camera travels, so a stored scene position goes stale (run 5: the AFV8 looked
        // 2.3 km from a point 8 km from it). Scene positions only at the moment a physics query needs one.
        private static Vector3 G(Vector3 local) => local - Datum.originPosition;
        private static Vector3 L(Vector3 world) => world + Datum.originPosition;
        private static GlobalPosition GP(Vector3 world) => new GlobalPosition(world);
        private static float GroundG(Vector3 w) => Geo.Ground(L(w)) - Datum.originPosition.y;
        private static bool LosG(Vector3 a, Vector3 b) => Geo.Los(L(a), L(b));
        private Vector3 Me => G(ac.transform.position);
        private static float Now => Time.timeSinceLevelLoad;
        private bool Ibis => ac != null && ac.autopilot is AutopilotHelo;

        internal enum Phase { Transit, RunIn, Brake, Hover, Turn, Land }
        internal Phase phase = Phase.Transit;
        private bool hasLz, holding, routeMasked;
        internal Vector3 lz, u, uh;        // landing point, approach direction of the run-in line, landing heading (flat unit vectors)
        private Vector3 S;                 // start of the run-in
        private readonly List<Vector3> route = new List<Vector3>();
        internal float slope, aBrake;
        private float runIn, vRunIn;
        private const float RunInAgl = 20f, TransitAgl = 30f;
        private float heavyT, traceAt;
        private int fails; private bool dropPass, dropping; private float dropAt;
        private bool Heavy => !Ibis && heavyT >= Tune.HeavyCargoT.Value;
        private float lzAt = -100f, abortUntil = -1f, holdUntil = -1f, acceptAt = -100f, acceptLog = -100f;

        /// the same checks a planned landing point gets: slope, water, drop zone, enemy distance and sight
        private bool SpotOk(Vector3 w, out float sl, out string why)
        {
            sl = 90f; why = "no ground";
            if (!Physics.Raycast(L(w) + Vector3.up * 4000f, Vector3.down, out RaycastHit hit, 8000f, PhysicsLayers.StaticsMask)) return false;
            sl = Vector3.Angle(hit.normal, Vector3.up);
            if (WaterManager.IsUnderWater(hit.point)) { why = "water"; return false; }
            if (sl > 10f) { why = $"slope {sl:F0} deg"; return false; }
            Vector3 p = G(hit.point);
            if (!HQ.IsDropZoneClear(GP(p))) { why = "drop zone taken"; return false; }
            why = CorridorUnsafe(p, u, Foes(goal));
            return why == null;
        }
        private readonly List<float> drops = new List<float>();
        private readonly List<KeyValuePair<Vector3, float>> badLz = new List<KeyValuePair<Vector3, float>>();

        private Landing(AIHeloTransportState s) { this.s = s; }

        /// still ours: cargo aboard and the pilot still in this transport state (after the unload the stock take-off
        /// state flies; a stale entry here would pin it to the ground and the crew bails out after 30 s)
        internal bool Live(Aircraft a)
        {
            WeaponStation cs = cargo(s);
            Pilot p = H.pilot(s);
            bool live = cs != null && cs.Ammo > 0 && p != null && p.currentState == s;
            if (!live) Flying.Remove(a);   // the 1 Hz check decides what happens next (egress after an unload)
            return live;
        }

        internal bool Check()
        {
            Aircraft a = ac;
            if (a == null || HQ == null || !Tune.LandVehicles.Value) return false;
            WeaponStation cs = cargo(s);
            if (cs == null || cs.Ammo <= 0)
            {
                // after the unload, leave the way we came in: full-power lift-off, turn around, out low along
                // the approach line, then home. Not the stock vertical climb to 20 m and back into the fight.
                if (!egressing && hasLz && phase >= Phase.Hover && Geo.FlatDist(lz, Me) < 300f)
                {
                    egressing = true; egressAt = Now; egressFrom = lz; egressDir = -u;
                    Flying.Remove(a); Egressing[a] = this;
                    Plugin.Decision(a, $"AIR ASSAULT EGRESS: cargo out -> full power lift-off, turn to {Mathf.Repeat(Mathf.Atan2(-u.x, -u.z) * Mathf.Rad2Deg, 360f):F0}, out low along the approach, then home");
                }
                if (egressing)
                {
                    float gone = Geo.FlatDist(egressFrom, Me);
                    if (gone < runIn + 2000f && Now - egressAt < 120f)
                    {
                        // pinnacle demo the nose dipped hard as the cargo left, because the exit pitched forward
                        // while it still hovered over the slope with the last vehicle on the ramp. Hold the landing
                        // hover (Autopilot.Hover patch) until the ramp is clear, then go.
                        if (!LiftOk)
                        {
                            H.destination(s) = GP(lz);
                            if (!a.IsAutoHoverEnabled()) a.GetControlsFilter().SetAutoHover(enabled: true);
                            owned[a] = Now;
                            return true;
                        }
                        // back along the run-in, then on along the ingress route, low
                        Vector3 tgt = egressFrom + egressDir * (runIn + 3000f);
                        if (Ibis)
                        {
                            // Ibis run 4: on the stock terrain following it climbed to 90-110 m on the way out and an
                            // IR truck shot it down. Fly our own height instead: the highest ground on the next 5 s of
                            // track + 18 m, sinking no faster than 4 m/s, with the stock look-ahead off (it lifts
                            // 120 m+ for any rise 700 m ahead).
                            Vector3 me = Me, dir = Geo.Flat(tgt - me).normalized;
                            float look = Mathf.Max(a.speed, 15f) * 5f + 150f, top = GroundG(me);
                            for (float x = 40f; x <= look; x += 40f) top = Mathf.Max(top, GroundG(me + dir * x));
                            float want = top + 18f;
                            if (want < me.y) want = Mathf.Max(want, me.y - 4f);
                            H.destination(s) = GP(new Vector3(tgt.x, want, tgt.z));
                            T.hTargetAlt(s) = 0f; targetDist(s) = 50f;   // targetDist <= 100: AutoAim flies to the destination's height
                        }
                        else
                        {
                            H.destination(s) = GP(tgt);
                            T.hTargetAlt(s) = a.radarAlt < 5f ? 30f : 15f; targetDist(s) = 10000f;
                        }
                        T.hAirdrop(s) = false; hotLZ(s) = false;
                        if (a.IsAutoHoverEnabled()) a.GetControlsFilter().SetAutoHover(enabled: false);
                        if (a.gearDeployed && a.radarAlt > 5f) a.SetGear(false);
                        owned[a] = Now;
                        return true;
                    }
                    egressing = false; Egressing.Remove(a);
                    Plugin.Decision(a, $"AIR ASSAULT EGRESS: {gone / 1000f:F1} km clear of the landing point in {Now - egressAt:F0} s -> home");
                    Release(); hasLz = false; hasGoal = false;
                    Pilot p = H.pilot(s);
                    if (p != null) p.SwitchState(p.AIHeloLandingState);
                    return true;
                }
                if (dropping) Plugin.Decision(a, $"AIRDROP: cargo out {Now - dropAt:F0} s after the drop started -> home");
                fails = 0; dropPass = false; dropping = false;
                Release(); hasLz = false; hasGoal = false; return false;
            }
            if (Now < abortUntil)
            {
                H.destination(s) = GP(Me + escapeDir * 6000f);
                T.hTransportPos(s) = H.destination(s);
                T.hTargetAlt(s) = 20f; targetDist(s) = 10000f;
                T.hAirdrop(s) = false; hotLZ(s) = false;
                if (a.IsAutoHoverEnabled()) a.GetControlsFilter().SetAutoHover(enabled: false);
                if (a.gearDeployed) a.SetGear(false);
                return true;
            }
            // a Tarantula that spawns on the ground or in a low hover with cargo unloaded it on the spot.
            // "landed" only counts on our own landing point; on the ground anywhere else it plans a point and flies there.
            bool landed = a.radarAlt < 0.5f && hasLz && phase >= Phase.Hover && Geo.FlatDist(lz, Me) < 300f;
            // from the hover onto the point nothing breaks the landing off; the priority is getting the cargo out
            bool committed = hasLz && phase >= Phase.Hover;
            if (!committed && (!hasGoal || Now - goalAt > 30f))
            {
                if (!Goal(out Vector3 g, out string gn)) { Release(); return false; }
                if (!hasGoal || Geo.FlatDist(g, goal) > 3000f) { goal = g; goalName = gn; hasLz = false; }
                hasGoal = true; goalAt = Now;
            }
            float lzDist = hasLz ? Geo.FlatDist(lz, Me) : float.MaxValue;
            // on an airdrop pass, an abort condition inside 1 km of the drop zone drops the cargo there and then
            if (dropPass && hasLz && !dropping && lzDist < 1000f)
            {
                string ab = null;
                if (T.hMissiles(s) != null && T.hMissiles(s).Count > 0) ab = "missile inbound";
                else foreach (var f in Foes(goal)) if (Geo.FlatDist(f.Key, lz) < MinD * 0.6f) { ab = "enemy next to the drop zone"; break; }
                if (ab != null) StartDrop(a, $"{ab}, {lzDist:F0} m from the drop zone -> drop now");
            }
            if (!committed && !dropping && hasLz && !landed && lzDist < 8000f && T.hMissiles(s) != null && T.hMissiles(s).Count > 0)
            {
                // Cold Front (Dec 24): Tarantula #1640 switched to the airdrop pass, then aborted three more drop zones for
                // missiles 3-6 km out and re-planned each time. On a drop pass: evade 10 s, keep the same drop zone.
                if (dropPass)
                {
                    if (Now >= abortUntil)
                    {
                        Vector3 mf = Me;
                        foreach (Missile m in T.hMissiles(s)) if (m != null) { mf = G(m.transform.position); break; }
                        escapeDir = Geo.Flat(Me - mf).normalized;
                        abortUntil = Now + 10f;
                        Plugin.Decision(a, $"AIRDROP PASS: missile {lzDist / 1000f:F1} km from the drop zone -> evade 10 s, keep the drop zone");
                    }
                    return false;
                }
                badLz.Add(new KeyValuePair<Vector3, float>(lz, Now));
                Vector3 from = Me;
                foreach (Missile m in T.hMissiles(s)) if (m != null) { from = G(m.transform.position); break; }
                escapeDir = Geo.Flat(Me - from).normalized;
                if (escapeDir.sqrMagnitude < 0.5f) escapeDir = Geo.Flat(Me - lz).normalized;
                Plugin.Decision(a, $"AIR ASSAULT ABORT: missile, {lzDist / 1000f:F1} km from the landing point -> stay low, egress 25 s, plan again");
                Failed(a);
                hasLz = false; abortUntil = Now + 25f; Release();
                Timing.Abort(a);
                return false;
            }
            if (hasLz && !landed && !dropPass && phase <= Phase.RunIn && Now - lzAt > 3f)
            {
                lzAt = Now;
                var foes = Foes(goal);
                string why = CorridorUnsafe(lz, u, foes);
                if (why == null && phase == Phase.Transit && routeMasked && RouteSeen(foes))
                {
                    // the route is seen, not the landing point: re-route from here before giving the point up
                    if (!RouteTo(Me, S, foes)) why = "the ingress route is seen";
                }
                if (why != null)
                {
                    badLz.Add(new KeyValuePair<Vector3, float>(lz, Now));
                    hasLz = false; Release();
                    drops.Add(Now); drops.RemoveAll(x => Now - x > 90f);
                    if (drops.Count >= 2)
                    {
                        holdUntil = Now + 25f; drops.Clear();
                        Plugin.Decision(a, $"AIR ASSAULT: landing point no longer safe ({why}), second in 90 s -> back off out of reach for 25 s, then plan once the picture settles");
                    }
                    else Plugin.Decision(a, $"AIR ASSAULT: landing point no longer safe ({why}) -> plan again");
                    Failed(a);
                }
            }
            else if (!committed && !dropPass && hasLz && !landed && phase >= Phase.Brake && Now - lzAt > 3f)
            {
                lzAt = Now;
                foreach (var f in Foes(goal)) if (Geo.FlatDist(f.Key, lz) < MinD * 0.6f)
                    {
                        badLz.Add(new KeyValuePair<Vector3, float>(lz, Now)); hasLz = false; Release();
                        Plugin.Decision(a, "AIR ASSAULT: enemy next to the landing point -> plan again"); Failed(a); break;
                    }
            }
            if (!hasLz && !landed)
            {
                if (Now >= holdUntil && (!holding || Now - lzAt > 5f)) Pick();
                if (!hasLz)
                {
                    if (!holding && Now >= holdUntil) Plugin.Decision(a, $"AIR ASSAULT: no masked landing point near {goalName} -> hold low out of reach, re-plan every 5 s");
                    holding = true;
                    // Inverno test (0.9.4): a fixed hold point 12 km out was a place to arrive at; the stock transport state then
                    // set all three Tarantulas down on it, gear up. Orbit instead: the point is always ~20 deg further round
                    // the 12 km circle from where we are, so it is never reached.
                    Vector3 away = Geo.Flat(Me - goal).normalized;
                    if (Geo.FlatDist(Me, goal) < 14000f) away = Quaternion.AngleAxis(20f, Vector3.up) * away;
                    H.destination(s) = GP(goal + away * 12000f);
                    T.hTransportPos(s) = H.destination(s);
                    T.hTargetAlt(s) = 25f; targetDist(s) = 10000f;
                    T.hAirdrop(s) = false; hotLZ(s) = false;
                    if (a.IsAutoHoverEnabled()) a.GetControlsFilter().SetAutoHover(enabled: false);
                    if (a.gearDeployed && a.radarAlt > 10f) a.SetGear(false);
                    owned[a] = Now;
                    return true;
                }
                holding = false;
            }
            if (!hasLz) return false;
            if (!dropPass && Tune.AirdropAfterFails.Value <= 0) dropPass = true;
            if (dropPass) return DropPass(a);
            T.hTransportPos(s) = GP(lz);
            SetTouchdown(GP(lz));
            T.hAirdrop(s) = false;
            hotLZ(s) = false;
            Timing.Approach(a, L(lz));
            owned[a] = Now;
            Steer(a);
            // unload only on the landing point (300 m accept-here rule), never at the spawn or on the way
            // AFV6 test (0.9.4): the 20 t load sank the Tarantulas below 5 m while still hovering onto the point at 17-20
            // kt; the cargo went out on the move, the egress (which waited for the landing phase) never started, and all
            // three sat on the ground until the crews bailed out. Unload once landing, or stopped near the point.
            if (a.radarAlt < 5f && hasLz && (phase == Phase.Land || (phase >= Phase.Hover && Geo.FlatDist(lz, Me) < 60f && Geo.Flat(a.rb.linearVelocity).magnitude < 4f)))
                deployCargo.Invoke(s, null);
            return true;
        }

        /// 1 Hz part of the flight: transit and run-in through the stock AutoAim (terrain following); from the
        /// commit point on, Tick() and the Hover patches fly the aircraft.
        private void Steer(Aircraft a)
        {
            Vector3 me = Me; float d = Geo.FlatDist(lz, me);
            if (phase == Phase.Transit)
            {
                while (route.Count > 1 && Geo.FlatDist(route[0], me) < 600f) route.RemoveAt(0);
                Vector3 tgt = route.Count > 0 ? route[0] : S;
                Vector3 dir = Geo.Flat(tgt - me).normalized;
                float sAlong = Vector3.Dot(Geo.Flat(me - S), u), sCross = Mathf.Abs(Vector3.Cross(u, Geo.Flat(me - S)).y);
                bool lastLeg = route.Count <= 1;
                // carrot past the waypoint: the stock speed schedule slows down toward its destination. On the last
                // leg, inside 3 km of S, intercept the run-in line instead (chasing S itself orbits it)
                float along0 = Vector3.Dot(lz - me, u);
                // pinnacle demo: it arrived abeam the line 1 km off, flew parallel past the point and circled the hill
                // for 5 min. Abeam or past the point without joining: go back out to 1 km before the run-in start
                // a missed run-in line gets a new line from here to the point (shorter if need be), not a trip back
                // to the start. The landing heading (uh) stays; the hover yaws onto it at the end.
                if (!toS && lastLeg && d < 3000f && along0 < 900f) { Rejoin(a, me, d, "abeam or past the point without joining the line"); return; }
                // intercept the line at a distance ahead that scales with how far off it we are (steeper join when far off)
                Vector3 carrot = toS ? S + Geo.Flat(S - me).normalized * 1500f
                               : lastLeg && Geo.FlatDist(S, me) < 3000f ? S + u * Mathf.Max(sAlong + Mathf.Clamp(sCross, 500f, 1500f), 600f) : tgt + dir * 2500f;
                H.destination(s) = GP(carrot);
                T.hTargetAlt(s) = CrestHold(a, TransitAgl + (Heavy ? Tune.HeavyExtraAgl.Value : 0f)); targetDist(s) = 10000f;
                if (a.IsAutoHoverEnabled()) a.GetControlsFilter().SetAutoHover(enabled: false);
                if (a.gearDeployed) a.SetGear(false);
                float along = Vector3.Dot(lz - me, u);
                float cross = Mathf.Abs(Vector3.Cross(u, Geo.Flat(lz - me)).y);
                Vector3 v = Geo.Flat(a.rb.linearVelocity);
                bool onLine = v.magnitude < 10f || Vector3.Angle(v, u) < 40f;
                if (toS ? Geo.FlatDist(S, me) < 250f : lastLeg && (Geo.FlatDist(S, me) < 800f || onLine && along > 900f && along < runIn + 600f && cross < 600f || sAlong > -300f && sCross < 600f && along > 600f))
                {
                    phase = Phase.RunIn; toS = false;
                    Plugin.Decision(a, $"AIR ASSAULT: run-in, {d / 1000f:F1} km to the landing point, heading {Mathf.Repeat(Mathf.Atan2(u.x, u.z) * Mathf.Rad2Deg, 360f):F0}, low at {RunInAgl:F0} m");
                }
            }
            if (phase == Phase.RunIn)
            {
                float along = Vector3.Dot(lz - me, u);
                // Ibis: through the point at cruise. Tarantula: a carrot 1950 m ahead on the line, so the stock
                // tilt-wing speed schedule (1.7 sqrt(d)) holds ~75 m/s
                // Ibis pinnacle run 3: the carrot 2.6 km ahead on the line let a 600 m side offset (it slowed and drifted round the
                // hill) stand, and it reached the commit distance 60 deg off the point. Aim through the point itself.
                // AFV6 trace (0.9.4): heavy, the stock schedule braked to walking pace as soon as the carrot reached the point
                // (1950 m out), and a 20 t Tarantula cannot hold height at walking pace: it sank from 50 m to the ground
                // 900 m short. Heavy: the carrot stays 1950 m ahead (through the point) until the commit, so it keeps its
                // speed and wing lift; the commit is placed where the stock braking ends on the point.
                Vector3 dest = Ibis ? lz + Geo.Flat(lz - me).normalized * 2000f : Heavy ? lz + u * (1950f - along) :   /* on the line 1950 m ahead (me + u*1950 let a side offset stand: one flew past abeam at 493 m) */
                     lz - u * Mathf.Max(along - 1950f, 0f);
                H.destination(s) = GP(dest);
                T.hTargetAlt(s) = CrestHold(a, RunInAgl + (Heavy ? Tune.HeavyExtraAgl.Value : 0f)); targetDist(s) = 10000f;
                float gearAt = Heavy ? 300f : 1500f;   // heavy: gear drag on top of 20 t dragged it to a crawl
                if (a.gearDeployed != (d < gearAt)) a.SetGear(d < gearAt);
                Flying[a] = this;   // Tick() watches for the commit point every physics step
            }
            if (phase >= Phase.Brake)
            {
                if (phase != Phase.Brake || Ibis) H.destination(s) = GP(lz);   // Tarantula braking: Tick() steers the speed
                if (!a.gearDeployed && (!Heavy || d < 300f || phase >= Phase.Hover)) a.SetGear(true);
                Flying[a] = this;
            }
        }

        /// Every physics step (FixedUpdateState postfix) for aircraft on the run-in or past the commit point.
        internal void Tick(Aircraft a)
        {
            Vector3 me = Me; float d = Geo.FlatDist(lz, me);
            Vector3 v = Geo.Flat(a.rb.linearVelocity); float sp = v.magnitude;
            if (Tune.ApproachTrace.Value && Now - traceAt >= (phase >= Phase.Brake ? 1f : 2f))
            {
                traceAt = Now;
                Plugin.Log?.LogInfo($"[Approach {a.unitName} #{a.persistentID}] {phase} d {d:F0} m, {sp * 1.944f:F0} kt, alt {a.radarAlt:F1} m, climb {a.rb.linearVelocity.y:F1} m/s, pitch {-Mathf.DeltaAngle(0f, a.transform.eulerAngles.x):F0}, holdAlt {T.hTargetAlt(s):F0}{(Heavy ? $", heavy {heavyT:F0} t" : "")}");
            }
            if (phase == Phase.RunIn)
            {
                bool aligned = sp < 5f || Vector3.Angle(v, Geo.Flat(lz - me)) < (Ibis ? 35f : 15f);   // Ibis: reverse fans brake toward the point from a steeper join (pinnacle run 2 flew through unaligned)
                bool commit = Ibis ? d <= sp * sp / (2f * 0.8f * aBrake) + sp * 0.6f + 20f : Vector3.Dot(lz - me, u) <= (Heavy ? Tune.HeavyCommitM.Value : 1950f);
                if (aligned && commit)
                {
                    phase = Phase.Brake;
                    H.destination(s) = GP(lz); if (!Heavy) a.SetGear(true);
                    Plugin.Decision(a, $"AIR ASSAULT: COMMIT {d:F0} m out at {sp * 1.944f:F0} kt -> {(Ibis ? "reverse fans, level" : "slow down on the tilt-wing approach schedule")}, still in forward flight, aim at the point");
                }
                else if (Vector3.Dot(lz - me, u) < -200f) Rejoin(a, me, d, "passed the point without committing");
            }
            if (phase == Phase.Brake)
            {
                targetDist(s) = 10000f;
                // Ibis: the same lesson as the Tarantula: come down to 6 m over flat ground while slowing, so the end is a short settle
                if (Ibis) { H.destination(s) = GP(lz); T.hTargetAlt(s) = slope <= 8f ? Mathf.Lerp(6f, RunInAgl, Mathf.Clamp01((sp - 12f) / 30f)) : RunInAgl; }
                else if (Heavy)
                {
                    // heavy: the stock schedule's own hard stop toward the point (140 -> 20 kt in ~900 m), holding height
                    // over the highest ground ahead; the hover then sinks it onto the point
                    H.destination(s) = GP(lz);
                    T.hTargetAlt(s) = Mathf.Min(Tune.HeavyBrakeAgl.Value + AheadRise(a, 10f), 80f);
                }
                else
                {
                    // Tarantula: the tilt-wing autopilot flies at 1.7 sqrt(distance to its destination). Put the
                    // destination where that speed is the stop-on-the-point profile: hold run-in speed, then slow at
                    // 2.5 m/s^2 to reach the point at walking pace (run 6: the stock schedule from 2 km took 37 s
                    // to 40 kt). Down to 6 m over flat ground as it slows, so the last step is a short settle.
                    Vector3 to = Geo.Flat(lz - me); Vector3 dir = to.sqrMagnitude > 1f ? to.normalized : u;
                    // AFV6 test (0.9.4): at 20 t, 4 m/s^2 with the nacelles tilting up sank two of three into the ground
                    // during the brake. Heavy loads brake gentler and stay higher until the hover.
                    float dec = Heavy ? Tune.HeavyBrakeDecel.Value : 4f;
                    float vt = Mathf.Min(vRunIn, Mathf.Sqrt(2f * dec * Mathf.Max(d - 60f, 0f)) + 5f);
                    // AFV6 trace (0.9.4): heavy, the tilt-wing shed 139 -> 11 kt in 500 m whatever the schedule asked, crawled,
                    // then pitched nose-down to catch the schedule up and sagged to 4 m. Heavy: never ask for more than a
                    // little over the speed it has (no surge), only up to 15 kt from a crawl.
                    if (Heavy) vt = Mathf.Max(Mathf.Min(vt, sp + 1.5f), Mathf.Min(vt, 8f));   // run 7: it pitches up and sheds ~5 m/s^2, so 2.5 braked 500 m early and crawled in
                    float m = Mathf.Clamp((vt / 1.7f) * (vt / 1.7f), 8f, 4000f);
                    H.destination(s) = GP(me + dir * m + Vector3.up * (lz.y - me.y));
                    bool flat = slope <= 8f;
                    float want = flat ? Mathf.Lerp(6f, RunInAgl, Mathf.Clamp01((sp - 12f) / 30f)) : RunInAgl;
                    if (Heavy) want = Mathf.Max(want, Tune.HeavyBrakeAgl.Value);
                    // the tilt-wing AutoAim scales its height hold by clamp01(0.005 dist + 0.01 speed - 1): a near
                    // destination at low speed shrinks it toward 0. Scale back up so it holds the height we want
                    float f = Mathf.Clamp01(m * 0.005f + sp * 0.01f - 1f);
                    T.hTargetAlt(s) = Mathf.Min((want + AheadRise(a, Heavy ? 15f : 8f)) / Mathf.Max(f, 0.3f), Heavy ? 120f : 40f);
                }
                if (a.IsAutoHoverEnabled()) a.GetControlsFilter().SetAutoHover(enabled: false);
                // hover takes over where its own pull (1.5 sqrt(distance)) can stop it: 20 m/s from ~120 m
                // Ibis run 3: its AutoAim speed schedule bottoms out at 25 m/s, so it never got under 22 m/s and flew
                // 188 m past the point. Ibis hands over where reverse fans + hover can still stop it (3 m/s^2, 2.5 s lag).
                bool hoverNow = Ibis ? (sp < 35f && d <= sp * sp / 6f + sp * 2.5f + 10f) : (sp < (Heavy ? Tune.HeavyHoverKt.Value / 1.944f : 22f) && d < 250f);
                if (hoverNow || d < 25f)
                {
                    phase = Phase.Hover;
                    Plugin.Decision(a, $"AIR ASSAULT: {d:F0} m out at {sp * 1.944f:F0} kt -> hover onto the point");
                }
                else if (Vector3.Dot(lz - me, u) < -150f) { phase = Phase.Hover; Plugin.Decision(a, $"AIR ASSAULT: overshot by {d:F0} m at {sp * 1.944f:F0} kt -> hover back onto the point"); }
            }
            // stopped a little early or late, within 300 m, on a spot that still passes every landing check:
            // put the wheels down there and accept the miss (no slow hover over to the exact point)
            if ((phase == Phase.Brake || phase == Phase.Hover) && sp < 4f && d > 12f && d < (Heavy ? 500f : 300f) && Now - acceptAt > 1f)
            {
                acceptAt = Now;
                if (SpotOk(me, out float sl, out string why))
                {
                    Plugin.Decision(a, $"AIR ASSAULT: stopped {d:F0} m from the point, spot here passes (slope {sl:F0} deg) -> land here");
                    lz = new Vector3(me.x, GroundG(me), me.z); slope = sl;
                    if (!a.IsAutoHoverEnabled()) a.GetControlsFilter().SetAutoHover(enabled: true);
                    phase = Phase.Land;
                }
                else if (Now - acceptLog > 5f) { acceptLog = Now; Plugin.Decision(a, $"AIR ASSAULT: stopped {d:F0} m short of the point but this spot fails ({why}) -> on to the point"); }
            }
            // flat ground: settle onto the wheels as soon as it is slow and over the point, no stop-and-hover first
            if (phase == Phase.Hover && slope <= 8f && sp < 5f && d < 12f && Vector3.Angle(Geo.Flat(a.transform.forward), uh) < 15f)
            {
                phase = Phase.Land;
                Plugin.Decision(a, $"AIR ASSAULT: {d:F0} m from the point at {sp * 1.944f:F0} kt, on heading -> settle straight onto the wheels");
            }
            if (phase == Phase.Hover && sp < 2.5f && d < 25f)
            {
                phase = Phase.Turn;
                Plugin.Decision(a, $"AIR ASSAULT: hover over the point ({d:F0} m) -> yaw to the landing heading");
            }
            if (phase == Phase.Turn && Vector3.Angle(Geo.Flat(a.transform.forward), uh) < 8f)
            {
                phase = Phase.Land;
                Plugin.Decision(a, $"AIR ASSAULT: on heading -> {(slope > 8f ? $"pinnacle: 3 m hover on a {slope:F0} deg slope, nose downhill, ramp uphill" : "descend and land")}");
            }
            if (phase >= Phase.Hover)
            {
                // on the ground the game's auto-hover switches itself off and AutoAim takes over: keep it down
                if (a.radarAlt < 0.3f) T.hTargetAlt(s) = -100f;
                else { T.hTargetAlt(s) = RunInAgl; if (!a.IsAutoHoverEnabled()) a.GetControlsFilter().SetAutoHover(enabled: true); }
            }
        }

        /// Arguments for Autopilot.Hover past the commit point: the point, the height to hold, the nose direction.
        /// runs 9-10: the steered hover overshot (it lags ~2.5 s and the hand-over speed varies). Off until the sim models it
        private const bool HoverProfile = false;

        /// over a crest the ground drops away and the autopilot pitches down to follow it, which spikes the
        /// speed. Keep the height target near our height so the drop is taken slowly on power (3 m below each second).
        private float crestT = -100f, crestAbs;
        /// after the second failed Air Assault attempt the next landing point is flown as an airdrop pass.
        private void Failed(Aircraft a)
        {
            fails++;
            if (fails >= Tune.AirdropAfterFails.Value && !dropPass)
            {
                dropPass = true;
                Plugin.Decision(a, $"AIR ASSAULT: {fails} failed attempts -> the next landing point is flown as an airdrop pass at {Tune.DropAltitude.Value:F0} m");
            }
        }

        private void StartDrop(Aircraft a, string why)
        {
            if (dropping) return;
            dropping = true; dropAt = Now;
            Plugin.Decision(a, $"AIRDROP: {why}");
        }

        /// Straight over the drop zone at the drop height, cargo out over it (parachutes: the game airdrops anything that
        /// leaves above 5 m), then on along the same line; the empty-cargo egress takes over once it is all out.
        private bool DropPass(Aircraft a)
        {
            Vector3 me = Me; float d = Geo.FlatDist(lz, me);
            Vector3 dir = Geo.Flat(lz - me); dir = dir.sqrMagnitude > 1f ? dir.normalized : Geo.Flat(a.transform.forward).normalized;
            if (dropping || d < 150f) dir = Geo.Flat(a.rb.linearVelocity).sqrMagnitude > 4f ? Geo.Flat(a.rb.linearVelocity).normalized : dir;
            H.destination(s) = GP(lz + dir * 3000f);   // through the drop zone, no slowing for it
            T.hTransportPos(s) = GP(lz);
            T.hTargetAlt(s) = CrestHold(a, Tune.DropAltitude.Value); targetDist(s) = 10000f;
            T.hAirdrop(s) = true; hotLZ(s) = false;
            if (a.IsAutoHoverEnabled()) a.GetControlsFilter().SetAutoHover(enabled: false);
            if (a.gearDeployed) a.SetGear(false);
            owned[a] = Now;
            if (!dropping && d < 150f) StartDrop(a, $"over the drop zone ({d:F0} m) at {a.radarAlt:F0} m -> cargo out");
            if (dropping && a.radarAlt > 5f) deployCargo.Invoke(s, null);
            return true;
        }

        /// How far the highest ground over the next `seconds` of flight (along the flat velocity, or toward the point when
        /// slow) stands above the ground underneath now, in m (0 if it falls away). Every 25 m, at least 250 m ahead.
        private float AheadRise(Aircraft a, float seconds)
        {
            Vector3 me = Me; Vector3 v = Geo.Flat(a.rb.linearVelocity);
            Vector3 dir = v.magnitude > 8f ? v.normalized : (hasLz ? Geo.Flat(lz - me).normalized : Geo.Flat(a.transform.forward).normalized);
            if (dir.sqrMagnitude < 0.5f) return 0f;
            float here = me.y - a.radarAlt, top = here;
            float reach = Mathf.Max(250f, v.magnitude * seconds);
            if (hasLz && phase >= Phase.RunIn) reach = Mathf.Min(reach, Mathf.Max(Geo.FlatDist(lz, me) - 150f, 0f));   // not the landing point's own ground
            for (float k = 25f; k <= reach; k += 25f) top = Mathf.Max(top, GroundG(me + dir * k));
            return Mathf.Max(top - here, 0f);
        }

        private float CrestHold(Aircraft a, float want)
        {
            // held as a height above sea level: when the ground falls away the hold sinks 3 m/s, not with the ground
            float y = Me.y, ground = y - a.radarAlt;
            float dt = Now - crestT; crestT = Now;
            if (dt > 3f) crestAbs = y;
            // AFV6 runs (0.9.4): heavy Tarantulas flew into hill crests. The hold only knew the ground underneath; a
            // 20 t tilt-wing climbs too slowly to follow a rise it meets. Hold the highest ground of the next seconds.
            float rise = AheadRise(a, Heavy ? 15f : 8f);
            crestAbs = Mathf.Max(ground + want + rise, Mathf.Min(crestAbs, y) - 3f * Mathf.Clamp(dt, 0f, 3f));
            return crestAbs - ground;
        }

        internal void HoverArgs(Aircraft a, ref GlobalPosition dest, ref float altHold, ref Vector3 aim)
        {
            dest = GP(lz);
            // on a slope the first truck can't climb away from the ramp and the second jams against it. After each
            // truck is out, slide forward (downhill) one truck length plus, so the next leaves onto clear ground and
            // anything still on the ramp tips off behind.
            // 0.9.4: with RampReverse the vehicles back out of the way instead (RampClear.cs)
            if (phase == Phase.Land && slope > 8f && !Tune.RampReverse.Value)
            {
                WeaponStation cs = cargo(s);
                int ammo = cs != null ? cs.Ammo : 0;
                if (ammo0 < 0 || (!egressing && ammo > ammo0)) ammo0 = ammo;
                int out_ = egressing ? ammo0 + 1 : ammo0 - ammo;
                if (out_ > 0) dest = GP(lz + uh * (9f * out_));
            }
            if (phase == Phase.Hover && !Ibis && HoverProfile)
            {
                // the stock hover pulls at 1.5 sqrt(distance): 20 s to creep in from 250 m (run 8). Aim it at a point
                // whose pull is the stopping profile: up to 25 m/s, braking at 2 m/s^2 with a 2.5 s lead onto the point
                Vector3 to = Geo.Flat(lz - Me); float d = to.magnitude;
                if (d > 3f)
                {
                    // run 9: the hover follows its pull ~2.5 s late, so 3.5 m/s^2 with no lead overshot by 69 m
                    float sp = Geo.Flat(a.rb.linearVelocity).magnitude;
                    float vt = Mathf.Min(25f, Mathf.Sqrt(2f * 2f * Mathf.Max(d - 3f - sp * 2.5f, 0f)));
                    float m = (vt / 1.5f) * (vt / 1.5f);
                    dest = GP(Me + to.normalized * m + Vector3.up * (lz.y - Me.y));
                }
            }
            aim = uh;
            switch (phase)
            {
                case Phase.Hover:
                case Phase.Turn:
                    altHold = slope <= 8f ? 6f : RunInAgl; break;
                case Phase.Land:
                    // slope hover: 3 m, more on steep slopes so the uphill tail clears (half-length x tan slope); ramp
                    // still deploys below 5 m. Once the bay is empty and a truck is still on the ramp, sink to 1.5 m so
                    // the ramp lip meets the ground (second truck stuck on the ramp)
                    float hold = Mathf.Clamp(a.maxRadius * 0.7f * Mathf.Tan(slope * Mathf.Deg2Rad) + 1f, 3f, 4.8f);
                    if (egressing) hold = 1.5f;
                    altHold = (slope > 8f && a.radarAlt < 8f) ? hold : -100f; break;
            }
        }

        /// Ibis braking: pusher fans in reverse while faster than the stop-on-the-point speed profile.
        internal float FanCommand(Aircraft a)
        {
            float d = Geo.FlatDist(lz, Me);
            Vector3 v = Geo.Flat(a.rb.linearVelocity);
            float vpar = Vector3.Dot(v, Geo.Flat(lz - Me).normalized);
            float vt = Mathf.Sqrt(2f * 0.9f * aBrake * Mathf.Max(d - 5f, 0f));
            float over = vpar - vt;
            return over > 2f ? Mathf.Clamp01(0.5f - over * 0.05f) * 0.5f : 0.5f;    // 0 = full reverse, 0.5 = neutral
        }

        private void Release()
        {
            if (ac != null) Flying.Remove(ac);
            phase = Phase.Transit;
        }

        private Vector3 escapeDir = Vector3.forward;
        private static readonly System.Reflection.MethodInfo deployCargo = AccessTools.Method(typeof(AIHeloTransportState), "DeployCargo");

        private bool hasGoal;
        private Vector3 goal;
        private string goalName;
        private float goalAt = -100f;

        private static readonly System.Reflection.FieldInfo planField = AccessTools.Field(typeof(AIHeloTransportState), "touchdownPlan");
        private static System.Reflection.FieldInfo posField;
        private void SetTouchdown(GlobalPosition p)
        {
            object plan = planField.GetValue(s);
            if (posField == null) posField = AccessTools.Field(plan.GetType(), "touchdownPosition");
            var cur = (GlobalPosition?)posField.GetValue(plan);
            if (cur.HasValue && FastMath.InRange(cur.Value, p, 20f)) return;
            if (cur.HasValue) HQ.DeregisterDropZone(cur.Value);
            posField.SetValue(plan, (GlobalPosition?)p);
            planField.SetValue(s, plan);
            HQ.RegisterDropZone(p);
        }

        private bool Goal(out Vector3 g, out string name)
        {
            g = Vector3.zero; name = null;
            // the mission objective first (a stable goal), else the nearest known ground enemy
            if (MissionPosition.TryGetClosestObjectivePosition(ac, out var obj) && Geo.FlatDist(obj.Position.AsVector3(), Me) < 150000f)   // Ignus Terminal Control: objective 40-44 km from the spawns
            {
                g = obj.Position.AsVector3(); name = "the objective"; return true;
            }
            // no objective: the nearest known enemy vehicle or ship (map buildings such as guard towers are not a
            // reason to land troops next to them)
            float best = float.MaxValue;
            foreach (Unit un in UnitRegistry.allUnits)
            {
                if (!(un is GroundVehicle || un is Ship) || un.disabled || un.NetworkHQ == null || un.NetworkHQ == HQ) continue;
                if (!HQ.TryGetKnownPosition(un, out GlobalPosition gp)) continue;
                float d = Geo.FlatDist(gp.AsVector3(), Me);
                if (d < best) { best = d; g = gp.AsVector3(); name = un.unitName; }
            }
            return name != null;
        }

        private float MinD => Tune.LandMinEnemyKm.Value * 1000f * (ac.skill < 0.75f ? 1.5f : 1f);

        // ---- masking: profile of the height the aircraft really flies (terrain following at agl, sinking no
        // faster than 7 % after a ridge), checked against every known enemy in reach
        private static bool Seen(Vector3 a, Vector3 b, float agl, List<KeyValuePair<Vector3, float>> foes)
        {
            float dist = Geo.FlatDist(a, b); int n = Mathf.Max(Mathf.CeilToInt(dist / 100f), 1);
            var pts = new Vector3[n + 1]; float env = float.MinValue;
            for (int i = 0; i <= n; i++)
            {
                Vector3 q = Vector3.Lerp(a, b, i / (float)n);
                float h = GroundG(q) + agl;
                env = Mathf.Max(h, env - 0.07f * dist / n);
                q.y = env + 10f; pts[i] = q;
            }
            for (int i = n; i >= 0; i -= 3)
                foreach (var f in foes)
                {
                    if (Geo.FlatDist(f.Key, pts[i]) > f.Value) continue;
                    if (LosG(f.Key + Vector3.up * 4f, pts[i])) return true;
                }
            return false;
        }

        private string CorridorUnsafe(Vector3 p, Vector3 dir, List<KeyValuePair<Vector3, float>> foes)
        {
            float margin = Tune.LandMaskMargin.Value;
            for (int i = 0; i < foes.Count; i++)
            {
                var f = foes[i]; string nm = i < foeNames.Count ? foeNames[i] : "enemy";
                float fd = Geo.FlatDist(f.Key, p);
                if (fd < MinD)
                {
                    Unit tu = null; foreach (var kv in remembered) if (kv.Value.Key == f.Key) { tu = kv.Key; break; }
                    string truth = tu != null ? $", believed at ({f.Key.x:F0}, {f.Key.z:F0}), really at ({G(tu.transform.position).x:F0}, {G(tu.transform.position).z:F0})" : "";
                    return $"{nm} {fd / 1000f:F1} km from it{truth}; point ({p.x:F0}, {p.z:F0}), objective ({goal.x:F0}, {goal.z:F0})";
                }
                if (fd > f.Value) continue;
                if (LosG(f.Key + Vector3.up * 4f, p + Vector3.up * margin)) return $"{nm} ({f.Value / 1000f:F1} km reach) can see it";
            }
            if (Seen(p - dir * runIn, p, RunInAgl, foes)) return "an enemy in reach can see the run-in";
            if (Routing.Exposure(HQ, L(p), margin) > 0) return "known air defence can see it";
            return null;
        }

        private bool RouteSeen(List<KeyValuePair<Vector3, float>> foes)
        {
            if (route.Count == 0 || Geo.FlatDist(Me, S) < 1500f) return false;
            Vector3 a = Me;
            foreach (Vector3 w in route) { if (Seen(a, w, TransitAgl, foes)) return true; a = w; }
            return false;
        }

        /// Masked ingress to S: direct, else one dogleg 2-6 km to either side.
        private bool RouteTo(Vector3 from, Vector3 to, List<KeyValuePair<Vector3, float>> foes)
        {
            route.Clear();
            if (!Seen(from, to, TransitAgl, foes)) { route.Add(to); return true; }
            Vector3 v = Geo.Flat(to - from); Vector3 nrm = new Vector3(-v.z, 0f, v.x).normalized;
            float best = float.MaxValue; Vector3 bw = Vector3.zero;
            foreach (float frac in new[] { 0.5f, 0.3f, 0.7f })
            {
                Vector3 mid = from + v * frac;
                foreach (float off in new[] { 2000f, -2000f, 4000f, -4000f, 6000f, -6000f })
                {
                    Vector3 w = mid + nrm * off; w.y = GroundG(w);
                    if (!Geo.Land(L(w))) continue;
                    if (Seen(from, w, TransitAgl, foes) || Seen(w, to, TransitAgl, foes)) continue;
                    float c = Geo.FlatDist(from, w) + Geo.FlatDist(w, to);
                    if (c < best) { best = c; bw = w; }
                }
                if (best < float.MaxValue) break;
            }
            if (best == float.MaxValue) { route.Add(to); return false; }
            route.Add(bw); route.Add(to); return true;
        }

        private void Pick()
        {
            lzAt = Now;
            badLz.RemoveAll(kv => Now - kv.Value > 180f);
            var foes = Foes(goal);
            Vector3 home = Geo.Flat(Me - goal).normalized;
            bool ibis = Ibis;
            vRunIn = ibis ? 121f : 75f;
            aBrake = ibis ? 3.5f : 3f;   // Ibis in-game run 1: reverse fans shed only ~3 m/s^2 level (96 -> 80 m/s in 6 s), 7 overshot by 103 m
                     // reverse fans / nacelle tilt (recorded p1 10-13 and 4-7 m/s^2, ~70 %)
            runIn = Mathf.Max(1800f, vRunIn * vRunIn / (2f * 0.8f * (ibis ? aBrake : 2.5f)) + 900f);   // Ibis: the braking it really gets (3.5), else the run-in leg is shorter than its stop
            // Inverno run (0.9.3): the AFV6 (20 t) rolled back into the Tarantula unloading on a 20 deg slope and broke it
            // apart. Heaviest vehicle aboard: over 15 t, slopes up to 10 deg; over 8 t, up to 15 deg; else 25.
            float heavy = HeaviestCargo(); heavyT = heavy / 1000f;
            float slopeCap = heavy > 15000f ? 10f : heavy > 8000f ? 15f : 25f;
            if (slopeCap < 25f) Plugin.Decision(ac, $"AIR ASSAULT: heaviest vehicle aboard {heavy / 1000f:F0} t -> landing slopes up to {slopeCap:F0} deg only");
            var cands = new List<KeyValuePair<float, Vector3>>();
            var slopes = new Dictionary<Vector3, Vector3>();
            // each failed landing point pushes the search further out, where more terrain stands between the
            // point and the defences. 2-6.5 km at first; +1 km on the inner edge per failure in the last 3 min, up to 10 km
            int fails = 0;
            foreach (var kv in badLz) if (Now - kv.Value < 180f) fails++;
            float inner = Mathf.Min(2000f + 1000f * fails, 10000f);
            var rings = new List<float>();
            for (float r = inner; r <= inner + 4500f; r += 500f * (1f + (r - inner) / 3000f)) rings.Add(r);
            // test: a given map point "x,z" replaces the ring search with a 60 m grid around it (400 m)
            var pts = new List<Vector3>();
            string[] xz = Tune.PinnaclePoint.Value.Split(',');
            if (xz.Length == 2 && float.TryParse(xz[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float tx)
                && float.TryParse(xz[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float tz))
            {
                for (float dx = -360f; dx <= 360f; dx += 60f) for (float dz = -360f; dz <= 360f; dz += 60f)
                    if (dx * dx + dz * dz <= 400f * 400f) pts.Add(new Vector3(tx + dx, 0f, tz + dz));
            }
            else foreach (float r in rings)
            {
                if (r < MinD) continue;
                for (int i = 0; i < 24; i++)
                {
                    float ang = i * Mathf.PI / 12f;
                    Vector3 dir = new Vector3(Mathf.Sin(ang), 0f, Mathf.Cos(ang));
                    if (Vector3.Angle(dir, home) > 110f) continue;
                    pts.Add(goal + dir * r);
                }
            }
            {
                foreach (Vector3 p0 in pts)
                {
                    Vector3 p = p0;
                    if (!Physics.Raycast(L(p) + Vector3.up * 4000f, Vector3.down, out RaycastHit hit, 8000f, PhysicsLayers.StaticsMask)) continue;
                    if (WaterManager.IsUnderWater(hit.point) || Vector3.Angle(hit.normal, Vector3.up) > 25f) continue;
                    p = G(hit.point);
                    bool bad = false;
                    foreach (var kv in badLz) if (Geo.FlatDist(kv.Key, p) < 600f) { bad = true; break; }
                    if (bad || !HQ.IsDropZoneClear(GP(p))) continue;
                    float slp = Vector3.Angle(hit.normal, Vector3.up);
                    if (Tune.PinnacleTest.Value && (slp < Tune.PinnacleMinSlope.Value || slp > Tune.PinnacleMaxSlope.Value)) continue;   // test: only slope landings
                    if (slp > slopeCap) continue;     // heavy vehicles: gentler slopes only
                    cands.Add(new KeyValuePair<float, Vector3>(Geo.FlatDist(p, goal) + Geo.FlatDist(p, Me) * 0.05f, p));
                    slopes[p] = hit.normal;
                }
            }
            cands.Sort((x, y) => x.Key.CompareTo(y.Key));
            int blocked = 0;
            bool found = false; Vector3 fp = Vector3.zero, fu = Vector3.zero, fh = Vector3.zero; bool fmask = false; List<Vector3> froute = null;
            int tried = 0;
            foreach (var c in cands)
            {
                Vector3 p = c.Value; Vector3 nrm = slopes[p];
                float sl = Vector3.Angle(nrm, Vector3.up);
                Vector3 hd = sl > 3f ? Geo.Flat(nrm).normalized : -home;     // nose away from the hill (downhill), ramp facing uphill
                // approach: on a slope first from below, flying uphill at the hill (the hill masks the run-in from what is
                // beyond it), yawing round to the landing heading in the hover; else down the slope. Flat: along the heading.
                Vector3 dir = hd;
                if (sl > 3f && CorridorUnsafe(p, -hd, foes) == null) dir = -hd;
                else if (CorridorUnsafe(p, dir, foes) != null) continue;
                Vector3 st = p - dir * runIn;
                // Inverno run (0.9.3): two Tarantulas flew their 20 m run-in into a bridge spanning the valley; the
                // obstacle check saw it 172 m ahead, too late to climb 85 m. Reject run-ins that pass a structure.
                string blk = RunInBlocked(p, dir);
                if (blk != null) { if (blocked++ < 3) Plugin.Decision(ac, "AIR ASSAULT: landing point (" + p.x.ToString("F0") + ", " + p.z.ToString("F0") + ") rejected: " + blk + (blk.Contains("over the landing point") ? "" : " on the run-in line")); continue; }
                if (!found) { found = true; fp = p; fu = dir; fh = hd; froute = new List<Vector3> { st }; fmask = false; slope = sl; }
                if (RouteTo(Me, st, foes)) { fp = p; fu = dir; fh = hd; froute = new List<Vector3>(route); fmask = true; slope = sl; break; }
                if (++tried >= 12) break;
            }
            if (!found) { hasLz = false; return; }
            lz = fp; u = fu; uh = fh; S = lz - u * runIn; route.Clear(); route.AddRange(froute); routeMasked = fmask;
            hasLz = true; phase = Phase.Transit; holding = false; toS = false; ammo0 = -1;
            if (fails > 0) Plugin.Decision(ac, $"AIR ASSAULT: {fails} landing points failed in 3 min -> search {inner / 1000f:F1}-{(inner + 4500f) / 1000f:F1} km out for more terrain cover");
            Plugin.Decision(ac, $"AIR ASSAULT PLAN at ({lz.x:F0}, {lz.z:F0}), objective ({goal.x:F0}, {goal.z:F0}), from ({Me.x:F0}, {Me.z:F0}): landing point {Geo.FlatDist(lz, goal) / 1000f:F1} km from {goalName}, slope {slope:F0} deg, approach {Mathf.Repeat(Mathf.Atan2(u.x, u.z) * Mathf.Rad2Deg, 360f):F0}, landing heading {Mathf.Repeat(Mathf.Atan2(uh.x, uh.z) * Mathf.Rad2Deg, 360f):F0}, final straight run-in leg {runIn / 1000f:F1} km long, ingress {(routeMasked ? (route.Count > 1 ? "masked, dogleg" : "masked, direct") : "direct, NOT masked")}");
        }

        /// terrain height (world) under a point, skipping any structure on top of it (a bridge deck)
        private static float TerrainG(Vector3 w)
        {
            Vector3 l = L(w); float best = float.MinValue;
            foreach (RaycastHit h in Physics.RaycastAll(new Vector3(l.x, l.y + 6000f, l.z), Vector3.down, 12000f, PhysicsLayers.StaticsMask, QueryTriggerInteraction.Ignore))
                if (h.collider != null && Geo.IsTerrain(h.collider) && h.point.y > best) best = h.point.y;
            return best > float.MinValue ? best - Datum.originPosition.y : GroundG(w);
        }

        private float HeaviestCargo()
        {
            float m = 0f;
            WeaponStation cs = cargo(s);
            if (cs == null) return 0f;
            foreach (Weapon w in cs.Weapons)
                if (w is UnitCargo uc && uc.TryGetCargoRects(out IReadOnlyList<UnitDefinition> units, out _))
                    foreach (UnitDefinition d in units) if (d != null) m = Mathf.Max(m, d.mass);
            return m;
        }

        /// a structure over 15 m tall (bridge, pylon, tower, tall building) on the straight run-in at its 20 m height, or in the hover column
        /// over the point. Terrain is the terrain-following's job; only non-terrain colliders count.
        private string RunInBlocked(Vector3 p, Vector3 dir)
        {
            if (ac == null) return null;
            int mask = PhysicsLayers.DefaultMask | PhysicsLayers.StaticsMask;
            Vector3 prev = Vector3.zero; bool havePrev = false;
            for (float d = runIn; d >= -20f; d -= 50f)
            {
                Vector3 w = p - dir * Mathf.Max(d, 0f);
                float agl = d > 400f ? RunInAgl : Mathf.Lerp(3f, RunInAgl, d / 400f);
                Vector3 q = L(new Vector3(w.x, TerrainG(w) + agl + 2f, w.z));
                if (havePrev)
                {
                    Vector3 seg = q - prev; float len = seg.magnitude;
                    if (len > 1f)
                        foreach (RaycastHit h in Physics.SphereCastAll(prev, 14f, seg / len, len, mask, QueryTriggerInteraction.Ignore))
                        {
                            if (h.collider == null || h.distance <= 0f) continue;
                            if (Geo.IsTerrain(h.collider)) continue;
                            if (h.collider.GetComponentInParent<Unit>() != null) continue;    // vehicles and aircraft move
                            // runs over houses and small buildings are fine (towns, Ignus). Only what stands taller
                            // than 15 m above the terrain counts: bridges over valleys, pylons, towers, tall buildings.
                            float topY = h.point.y;
                            if (Physics.Raycast(h.point + Vector3.up * 400f, Vector3.down, out RaycastHit d2, 420f, mask, QueryTriggerInteraction.Ignore)) topY = Mathf.Max(topY, d2.point.y);
                            float tall = topY - Datum.originPosition.y - TerrainG(G(h.point));
                            if (tall < 15f) continue;
                            return $"{h.collider.name} ({tall:F0} m tall)";
                        }
                }
                prev = q; havePrev = true;
            }
            Vector3 top = L(p) + Vector3.up * 80f;
            foreach (RaycastHit h in Physics.SphereCastAll(top, ac.maxRadius + 3f, Vector3.down, 74f, mask, QueryTriggerInteraction.Ignore))
            {
                if (h.collider == null || h.distance <= 0f || Geo.IsTerrain(h.collider)) continue;
                if (h.collider.GetComponentInParent<Unit>() != null) continue;
                if (h.point.y - Datum.originPosition.y - TerrainG(G(h.point)) < 3f) continue;   // ground-level clutter
                return h.collider.name + " over the landing point";
            }
            return null;
        }

        /// every armed enemy seen on this flight, kept after its track fades (a unit dropping out of the picture
        /// and coming back made run 4 throw away 12 landing points in 90 s)
        private readonly Dictionary<Unit, KeyValuePair<Vector3, float>> remembered = new Dictionary<Unit, KeyValuePair<Vector3, float>>();
        private readonly List<string> foeNames = new List<string>();

        private List<KeyValuePair<Vector3, float>> Foes(Vector3 goal)
        {
            foreach (Threat t in Memory.Known(HQ))
                if (!t.fighter && t.unit != null) remembered[t.unit] = new KeyValuePair<Vector3, float>(t.gpos.AsVector3(), t.range * 1.05f);
            foreach (Unit un in UnitRegistry.allUnits)
            {
                if (!(un is GroundVehicle || un is Ship) || un.NetworkHQ == null || un.NetworkHQ == HQ) continue;
                if (un.disabled) { remembered.Remove(un); continue; }
                if (!HQ.TryGetKnownPosition(un, out GlobalPosition gp)) continue;
                Vector3 p = gp.AsVector3();
                if (Geo.FlatDist(p, goal) > 16000f) continue;
                bool armed = false;
                foreach (WeaponStation ws in un.weaponStations) if (ws?.WeaponInfo != null && !ws.Cargo) { armed = true; break; }
                if (!armed) continue;
                float r = un is Ship ? 8000f : 4000f;
                if (remembered.TryGetValue(un, out var old)) r = Mathf.Max(r, old.Value);
                remembered[un] = new KeyValuePair<Vector3, float>(p, r);
            }
            var l = new List<KeyValuePair<Vector3, float>>();
            foeNames.Clear();
            var dead = new List<Unit>();
            foreach (var kv in remembered)
            {
                if (kv.Key == null || kv.Key.disabled) { dead.Add(kv.Key); continue; }
                l.Add(kv.Value); foeNames.Add(kv.Key.unitName);
            }
            foreach (Unit d in dead) remembered.Remove(d);
            return l;
        }
    }

    [HarmonyPatch(typeof(AIHeloTransportState), "FixedUpdateState")]
    internal static class AIHeloTransportState_FixedUpdateState
    {
        private static void Prefix(AIHeloTransportState __instance)
        {
            try
            {
                Aircraft a = H.aircraft(__instance);
                if (a != null && Landing.Flying.TryGetValue(a, out Landing l) && l.Live(a)) l.Tick(a);
            }
            catch (Exception e) { Plugin.Warn("Landing.Tick", e); }
        }

        private static readonly AccessTools.FieldRef<PilotBaseState, ControlInputs> inputs = AccessTools.FieldRefAccess<PilotBaseState, ControlInputs>("controlInputs");
        /// The stock state holds brake on and throttle at 0 whenever it sits on the ground below 10 m/s, which only
        /// the take-off state gets past. For an Air Assault egress: wheels off with full power instead.
        private static void Postfix(AIHeloTransportState __instance)
        {
            try
            {
                Aircraft a = H.aircraft(__instance);
                if (a == null || !Landing.Egressing.TryGetValue(a, out Landing l)) return;
                // lifting the instant the cargo counts as out nearly flipped the last truck on the ramp.
                // Stay on the wheels (stock brake hold) until it has rolled clear.
                if (!l.LiftOk) return;
                if (a.IsAutoHoverEnabled()) a.GetControlsFilter().SetAutoHover(enabled: false);
                if (a.radarAlt < 3f)
                {
                    ControlInputs ci = inputs(__instance);
                    ci.brake = 0f; ci.throttle = 1f;
                }
            }
            catch (Exception e) { Plugin.Warn("Landing.Egress", e); }
        }
    }

    [HarmonyPatch(typeof(Autopilot), "Hover")]
    internal static class Autopilot_Hover
    {
        private static void Prefix(Autopilot __instance, ref GlobalPosition destination, ref float altitudeHold, ref Vector3 aimDirection)
        {
            try
            {
                Aircraft a = __instance.aircraft;
                if (a != null && Landing.Flying.TryGetValue(a, out Landing l) && l.phase >= Landing.Phase.Hover && l.Live(a))
                    l.HoverArgs(a, ref destination, ref altitudeHold, ref aimDirection);
                else if (a != null && Landing.Egressing.TryGetValue(a, out Landing e) && !e.LiftOk)
                    e.HoverArgs(a, ref destination, ref altitudeHold, ref aimDirection);   // same hover until the ramp is clear
            }
            catch (Exception e) { Plugin.Warn("Landing.Hover", e); }
        }
    }

    [HarmonyPatch(typeof(AutopilotHelo), "AutoAim", new[] { typeof(GlobalPosition), typeof(float), typeof(Vector3), typeof(Vector3), typeof(bool) })]
    internal static class AutopilotHelo_AutoAim
    {
        private static readonly AccessTools.FieldRef<Autopilot, ControlInputs> inputsRef = AccessTools.FieldRefAccess<Autopilot, ControlInputs>("controlInputs");
        private static void Postfix(AutopilotHelo __instance)
        {
            try
            {
                Aircraft a = __instance.aircraft;
                if (a != null && Landing.Flying.TryGetValue(a, out Landing l) && l.phase == Landing.Phase.Brake)
                    inputsRef(__instance).customAxis1 = l.FanCommand(a);
            }
            catch (Exception e) { Plugin.Warn("Landing.FansAutoAim", e); }
        }
    }

    [HarmonyPatch]
    internal static class AutoHover_Hover
    {
        static System.Reflection.MethodBase TargetMethod() => AccessTools.Method(AccessTools.Inner(typeof(ControlsFilter), "AutoHover"), "Hover");
        private static void Postfix(ControlInputs inputs, Aircraft aircraft)
        {
            try
            {
                if (aircraft != null && aircraft.autopilot is AutopilotHelo && Landing.Flying.TryGetValue(aircraft, out Landing l) && l.phase == Landing.Phase.Hover)
                    inputs.customAxis1 = l.FanCommand(aircraft);
            }
            catch (Exception e) { Plugin.Warn("Landing.Fans", e); }
        }
    }

    /// Landing timing for every helicopter delivering a combat vehicle (tuned or stock): 2 km out -> touchdown,
    /// touchdown -> lift-off, lift-off -> 2 km away. Stock helicopters are measured too (the baseline).
    internal static class Timing
    {
        private class Run { public Vector3 lz; public float at2k = -1f, touch = -1f, unload = -1f, lift = -1f; public bool done; public Aircraft ac; public int ammo = -1; }
        private static readonly Dictionary<Aircraft, Run> runs = new Dictionary<Aircraft, Run>();
        private static float next;

        internal static void Approach(Aircraft ac, Vector3 lz)
        {
            if (!runs.TryGetValue(ac, out Run r) || r.done || Geo.FlatDist(r.lz, lz) > 500f) runs[ac] = r = new Run { lz = lz, ac = ac };
        }

        internal static void Abort(Aircraft ac) => runs.Remove(ac);

        /// Stock helicopters: the landing destination of a non-airdrop vehicle delivery.
        internal static void Stock(AIHeloTransportState s)
        {
            Aircraft ac = H.aircraft(s);
            if (ac == null || Plugin.Active(ac) || T.HeloMode(s) != T.CombatVehicle || T.hAirdrop(s)) return;
            Approach(ac, H.destination(s).ToLocalPosition());
        }

        internal static void Update()
        {
            if (Time.timeSinceLevelLoad < next || runs.Count == 0) return;
            next = Time.timeSinceLevelLoad + 0.25f;
            float now = Time.timeSinceLevelLoad;
            var gone = new List<Aircraft>();
            foreach (var kv in runs)
            {
                Run r = kv.Value; Aircraft ac = r.ac;
                if (ac == null || ac.disabled) { gone.Add(kv.Key); continue; }
                float d = Geo.FlatDist(ac.transform.position, r.lz);
                int ammo = 0; foreach (WeaponStation ws in ac.weaponStations) if (ws != null && ws.Cargo) ammo += ws.Ammo;
                if (r.at2k < 0f && d < 2000f) r.at2k = now;
                if (r.touch < 0f && r.at2k > 0f && ac.radarAlt < 0.5f && d < 600f)
                {
                    r.touch = now;
                    Plugin.Decision(ac, $"TOUCHDOWN {d:F0} m from the landing zone, {r.touch - r.at2k:F1} s from 2 km out{(Plugin.Active(ac) ? "" : " (stock)")}");
                }
                if (r.touch > 0f && r.unload < 0f && r.ammo >= 0 && ammo < r.ammo)
                {
                    r.unload = now;
                    Plugin.Decision(ac, $"UNLOAD {r.unload - r.touch:F1} s after touchdown{(Plugin.Active(ac) ? "" : " (stock)")}");
                }
                r.ammo = ammo;
                if (r.touch > 0f && r.lift < 0f && ac.radarAlt > 3f)
                {
                    r.lift = now;
                    Plugin.Decision(ac, $"LIFTOFF {r.lift - r.touch:F1} s after touchdown{(Plugin.Active(ac) ? "" : " (stock)")}");
                }
                if (r.lift > 0f && d > 2000f)
                {
                    Plugin.Decision(ac, $"LANDING TIMES: 2 km out -> touchdown {r.touch - r.at2k:F1} s, on the ground {r.lift - r.touch:F1} s, lift-off -> 2 km away {now - r.lift:F1} s{(Plugin.Active(ac) ? "" : " (stock)")}");
                    r.done = true; gone.Add(kv.Key);
                }
                else if (now - (r.at2k > 0f ? r.at2k : now) > 600f) gone.Add(kv.Key);
            }
            foreach (Aircraft a in gone) runs.Remove(a);
        }
    }

    /// The stock 1 Hz check sends an empty transport straight to the take-off state (vertical climb, then combat
    /// tasking) before TransportCombatVehicle runs. After an Air Assault unload the egress flies first (run 11 went
    /// straight to armed recon and escort and was shot down).
    [HarmonyPatch(typeof(AIHeloTransportState), "ChooseTransportMode")]
    internal static class AIHeloTransportState_ChooseTransportMode_Egress
    {
        [HarmonyPriority(Priority.First)]
        private static bool Prefix(AIHeloTransportState __instance)
        {
            try
            {
                Aircraft a = H.aircraft(__instance);
                if (a == null || a.disabled || !Plugin.Active(a)) return true;
                WeaponStation cs = Landing.cargo(__instance);
                if (cs == null || cs.Ammo > 0) return true;
                return !Landing.Get(__instance).Check();
            }
            catch (Exception e) { Plugin.Warn("Landing.EgressCheck", e); return true; }
        }
    }

    /// all four starting Tarantulas belly-landed at their spawn and unloaded there. The
    /// objective sat 40-44 km away (past the 40 km goal limit) and no enemy vehicle was known yet, so Air Assault let
    /// the stock state fly, and it unloaded on the spot. Guard: a tuned transport never unloads on the ground within
    /// 3 km of where it first appeared, unless it is on its own Air Assault landing point.
    [HarmonyPatch(typeof(AIHeloTransportState), "DeployCargo")]
    internal static class AIHeloTransportState_DeployCargo_Guard
    {
        internal static readonly Dictionary<Aircraft, Vector3> spawn = new Dictionary<Aircraft, Vector3>();
        private static readonly Dictionary<Aircraft, float> logAt = new Dictionary<Aircraft, float>();
        private static bool Prefix(AIHeloTransportState __instance)
        {
            try
            {
                Aircraft a = H.aircraft(__instance);
                if (a == null || !Plugin.Active(a) || !Tune.LandVehicles.Value || a.radarAlt > 5f) return true;
                if (!spawn.TryGetValue(a, out Vector3 sp)) return true;
                if (Geo.FlatDist(sp, a.transform.position) > 3000f) return true;
                if (Landing.Get(__instance).OnOwnPoint) return true;
                if (!logAt.TryGetValue(a, out float t) || Time.timeSinceLevelLoad - t > 30f)
                {
                    logAt[a] = Time.timeSinceLevelLoad;
                    Plugin.Decision(a, "AIR ASSAULT: stock unload at the spawn blocked -> keep the cargo for a landing point");
                }
                return false;
            }
            catch (Exception e) { Plugin.Warn("Landing.DeployGuard", e); return true; }
        }
    }

    [HarmonyPatch(typeof(AIHeloTransportState), "TransportCombatVehicle")]
    internal static class AIHeloTransportState_TransportCombatVehicle
    {
        private static bool Prefix(AIHeloTransportState __instance, bool enterMode, bool checkMode)
        {
            try
            {
                if (enterMode || !checkMode || !Plugin.Active(H.aircraft(__instance))) return true;
                return !Landing.Get(__instance).Check();
            }
            catch (Exception e) { Plugin.Warn("Landing.Check", e); return true; }
        }

        private static void Postfix(AIHeloTransportState __instance, bool enterMode, bool checkMode)
        {
            try { if (!enterMode && checkMode) Timing.Stock(__instance); }
            catch (Exception e) { Plugin.Warn("Landing.Stock", e); }
        }
    }
}

