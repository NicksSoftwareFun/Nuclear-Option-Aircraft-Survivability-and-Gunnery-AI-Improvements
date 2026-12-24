using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace AIPilotTuning
{
    /// Routing around the air defence our side knows about (own tracks only; terrain masking counts).
    internal static class Routing
    {
        internal static readonly float[] HeloProbes = { 1000f, 2500f, 4000f };
        internal static readonly float[] JetProbes = { 3000f, 6000f, 10000f };
        private static readonly float[] Offsets = { 0f, 20f, -20f, 40f, -40f, 60f, -60f, 90f, -90f, 120f, -120f };

        internal static Unit InEnvelope(FactionHQ hq, Vector3 p, float margin, Unit ignore, float clearance = 30f)
        {
            foreach (Threat t in Memory.Known(hq))
            {
                if (t.fighter || t.unit == ignore) continue;
                if (Geo.FlatDist(t.pos, p) >= t.range * margin) continue;
                Vector3 tp = t.pos; tp.y = Geo.Ground(tp) + 10f;
                Vector3 q = p; q.y = Mathf.Max(q.y, Geo.Ground(q) + clearance);
                if (Geo.Los(tp, q)) return t.unit;
            }
            return null;
        }

        /// Number of known air defence units that would see (and reach) a point.
        internal static int Exposure(FactionHQ hq, Vector3 p, float clearance)
        {
            int n = 0;
            foreach (Threat t in Memory.Known(hq))
            {
                if (t.fighter || Geo.FlatDist(t.pos, p) >= t.range * 1.05f) continue;
                Vector3 tp = t.pos; tp.y = Geo.Ground(tp) + 10f;
                Vector3 q = p; q.y = Geo.Ground(q) + clearance;
                if (Geo.Los(tp, q)) n++;
            }
            return n;
        }

        /// Heading toward goal that keeps the next stretch out of known air defence.
        internal static Vector3 Dir(FactionHQ hq, Vector3 me, Vector3 goal, Unit ignore, float[] probes, float clearance, Vector3 prefer = default)
        {
            Vector3 d0 = Geo.Flat(goal - me).normalized;
            float dist = Geo.FlatDist(goal, me);
            // keep the heading we already fly while it is still clear and still makes progress (no zig-zag)
            if (prefer.sqrMagnitude > 0.5f && Vector3.Angle(prefer, d0) < 100f && Vector3.Angle(prefer, d0) > 1f && Clear(hq, me, prefer, dist, ignore, probes, clearance))
            {
                // but go straight again as soon as the direct line is clear
                if (Clear(hq, me, d0, dist, ignore, probes, clearance)) return d0;
                return prefer;
            }
            // Ibis #1208's troop route flipped 8 times between 40 and 120 deg off the line, left
            // and right, as threats appeared. Stay on the side we already turned to: try that side's offsets first, and
            // the other side only when this side has nothing clear. Past 90 deg there is no progress: take the least
            // exposed heading within 90 deg instead of turning away from the goal.
            float baseA = Mathf.Atan2(d0.x, d0.z);
            float side = prefer.sqrMagnitude > 0.5f ? Mathf.Sign(Vector3.Cross(d0, prefer).y) : 0f;
            if (side == 0f) side = 1f;
            foreach (int pass in new[] { 0, 1 })
                foreach (float off in Offsets)
                {
                    if (Mathf.Abs(off) > 90f) continue;
                    if (off != 0f && (pass == 0) != (Mathf.Sign(off) == side)) continue;
                    float a = baseA + off * Mathf.Deg2Rad;
                    Vector3 d = new Vector3(Mathf.Sin(a), 0f, Mathf.Cos(a));
                    if (Clear(hq, me, d, dist, ignore, probes, clearance)) return d;
                }
            Vector3 bestD = d0; int bestE = int.MaxValue;
            foreach (float off in Offsets)
            {
                if (Mathf.Abs(off) > 90f) continue;
                float a = baseA + off * Mathf.Deg2Rad;
                Vector3 d = new Vector3(Mathf.Sin(a), 0f, Mathf.Cos(a));
                int e = 0;
                foreach (float r in probes) { if (r > dist + 300f) break; e += Exposure(hq, me + d * r, clearance); }
                if (e < bestE || (e == bestE && Mathf.Sign(off) == side)) { bestE = e; bestD = d; }
            }
            return bestD;
        }

        private static bool Clear(FactionHQ hq, Vector3 me, Vector3 d, float dist, Unit ignore, float[] probes, float clearance)
        {
            foreach (float r in probes)
            {
                if (r > dist + 300f) break;
                Vector3 p = me + d * r; p.y = Geo.Ground(p) + clearance;
                if (InEnvelope(hq, p, 1.05f, ignore, clearance) != null) return false;
            }
            return true;
        }
    }

    internal static class T
    {
        // helicopter transport (troops, vehicles, supplies)
        internal static readonly AccessTools.FieldRef<AIHeloTransportState, float> hTargetAlt = AccessTools.FieldRefAccess<AIHeloTransportState, float>("targetAlt");
        internal static readonly AccessTools.FieldRef<AIHeloTransportState, List<Missile>> hMissiles = AccessTools.FieldRefAccess<AIHeloTransportState, List<Missile>>("missileAlerts");
        internal static readonly AccessTools.FieldRef<AIHeloTransportState, float> hReact = AccessTools.FieldRefAccess<AIHeloTransportState, float>("missileReactTime");
        internal static readonly AccessTools.FieldRef<AIHeloTransportState, string> hCmType = AccessTools.FieldRefAccess<AIHeloTransportState, string>("countermeasureType");
        internal static readonly AccessTools.FieldRef<AIHeloTransportState, bool> hAirdrop = AccessTools.FieldRefAccess<AIHeloTransportState, bool>("airdrop");
        internal static readonly AccessTools.FieldRef<AIHeloTransportState, GlobalPosition> hTransportPos = AccessTools.FieldRefAccess<AIHeloTransportState, GlobalPosition>("transportPosition");
        private static readonly FieldInfo hMode = AccessTools.Field(typeof(AIHeloTransportState), "transportMode");
        internal static int HeloMode(AIHeloTransportState s) => (int)hMode.GetValue(s);
        internal const int CombatVehicle = 0, RepairVehicle = 1, Troops = 2, NavalSupply = 4;
        private static readonly FieldInfo hTouchdownPlan = AccessTools.Field(typeof(AIHeloTransportState), "touchdownPlan");
        private static readonly FieldInfo hTouchdownPos = AccessTools.Field(hTouchdownPlan.FieldType, "touchdownPosition");

        /// Where a parachute drop is really going. On a drop run the stock AI sets its destination 10 km ahead, past the
        /// drop point, so the destination says nothing about how close the drop is. False when no parachute drop is planned.
        internal static bool TryGetDropPoint(AIHeloTransportState s, Aircraft ac, out GlobalPosition p)
        {
            p = hTransportPos(s);
            switch (HeloMode(s))
            {
                case RepairVehicle:
                    if (ac.NetworkHQ == null || !ac.NetworkHQ.TryGetAirbaseNeedingRepair(ac.GlobalPosition(), out Airbase ab) || ab == null || ab.center == null) return false;
                    p = ab.center.GlobalPosition();
                    return true;
                case CombatVehicle:
                    if (!hAirdrop(s)) return false;
                    if (hTouchdownPos.GetValue(hTouchdownPlan.GetValue(s)) is GlobalPosition t) p = t;
                    return true;
                case NavalSupply:
                    return true;
            }
            return false;
        }
        private static readonly MethodInfo manageLanding = AccessTools.Method(typeof(AIHeloTransportState), "ManageLanding");
        internal static void ManageLanding(AIHeloTransportState s, float d) => manageLanding.Invoke(s, new object[] { d });

        // fixed-wing transport (cargo airdrop, drone carriers)
        internal static readonly AccessTools.FieldRef<AIPilotTransportState, float> pTargetAlt = AccessTools.FieldRefAccess<AIPilotTransportState, float>("targetAlt");
        internal static readonly AccessTools.FieldRef<AIPilotTransportState, List<Missile>> pMissiles = AccessTools.FieldRefAccess<AIPilotTransportState, List<Missile>>("missileAlerts");
        internal static readonly AccessTools.FieldRef<AIPilotTransportState, float> pReact = AccessTools.FieldRefAccess<AIPilotTransportState, float>("missileReactTime");
        internal static readonly AccessTools.FieldRef<AIPilotTransportState, bool> pDropping = AccessTools.FieldRefAccess<AIPilotTransportState, bool>("airdropInProgress");
    }

    /// Transport and logistics tactics on top of the stock transport AI: route around known air defence, react to
    /// radar locks and missiles (stock transports never manoeuvre; stock cargo planes never even fire flares), and
    /// for troop carriers pick a landing spot inside the capture zone that known defences can't see.
    internal class LogiBrain
    {
        private static readonly ConditionalWeakTable<PilotBaseState, LogiBrain> table = new ConditionalWeakTable<PilotBaseState, LogiBrain>();
        internal static LogiBrain Get(PilotBaseState s) => table.GetValue(s, k => new LogiBrain(k));

        private readonly PilotBaseState s;
        private readonly bool helo;
        internal Aircraft ac => H.aircraft(s);
        private FactionHQ HQ => ac != null ? ac.NetworkHQ : null;
        private Vector3 Me => ac.transform.position;
        private float Now => Time.timeSinceLevelLoad;

        // the stock AI's own destination / height, restored before each stock step so its logic sees its own values
        private GlobalPosition stockDest;
        private float stockAlt;
        private bool overrode;

        private Vector3 routeDir;
        private float routeAt = -100f, routeLog = -100f;
        private readonly List<float> attacksOnUs = new List<float>();
        private Missile lastWarned;
        private float reactAt = -1f, evadeStart = -1f, cmPickAt = -100f;
        private string cmType = "";
        private Missile evading;
        private float lockUntil, lockCooldown;
        private Vector3 lockDir;
        private string lastDisplay;
        internal string status = "";
        internal Action<Aircraft.OnRadarWarning> rwrHandler;
        internal Aircraft rwrAircraft;

        // troop landing
        private GlobalPosition lzG;
        private bool hasLz;
        private float lzAt = -100f;
        private Airbase lzBase;
        private readonly List<KeyValuePair<GlobalPosition, float>> badLz = new List<KeyValuePair<GlobalPosition, float>>();

        private LogiBrain(PilotBaseState s) { this.s = s; helo = s is AIHeloTransportState; }

        private ref float TargetAlt => ref (helo ? ref T.hTargetAlt((AIHeloTransportState)s) : ref T.pTargetAlt((AIPilotTransportState)s));
        private List<Missile> Missiles => helo ? T.hMissiles((AIHeloTransportState)s) : T.pMissiles((AIPilotTransportState)s);

        internal void Restore()
        {
            if (!overrode) return;
            H.destination(s) = stockDest;
            TargetAlt = stockAlt;
            overrode = false;
        }

        internal void Reset()
        {
            overrode = false; hasLz = false; hasDrop = false; dropAt = -100f; lzBase = null; evading = null; reactAt = -1f; lastDisplay = null;
        }

        // Parachute drops: the last stretch belongs to the stock AI, which climbs to 200 m so the parachutes have time to open.
        private const float DropRun = 3000f;
        private GlobalPosition dropG;
        private bool hasDrop;
        private float dropAt = -100f;

        // ------------------------------------------------------------------ after each stock step: steer
        internal void Steer()
        {
            if (ac == null || HQ == null) return;
            stockDest = H.destination(s);
            stockAlt = TargetAlt;
            Vector3 goal = stockDest.ToLocalPosition();
            float d = Geo.FlatDist(goal, Me);
            if (helo && Now - dropAt > 0.5f) { dropAt = Now; hasDrop = T.TryGetDropPoint((AIHeloTransportState)s, ac, out dropG); }
            bool airdrop = helo && hasDrop;
            if (airdrop) d = Geo.FlatDist(dropG.ToLocalPosition(), Me);
            Vector3? dest = null;
            float? alt = null;

            // landed (troops capturing, cargo unloading): stay put, a lift-off would only stop the capture
            bool onGround = ac.radarAlt < 1f && ac.speed < 2f;
            // incoming missile
            List<Missile> ms = onGround ? null : Missiles;
            Missile m = null;
            float md = float.MaxValue;
            if (ms != null)
                foreach (Missile x in ms)
                    if (x != null) { float dd = Vector3.Distance(x.transform.position, Me); if (dd < md) { md = dd; m = x; } }
            if (m == null) { evading = null; reactAt = -1f; ResetEcm(); }
            else
            {
                if (m != lastWarned)
                {
                    lastWarned = m;
                    attacksOnUs.Add(Now);
                    attacksOnUs.RemoveAll(x => Now - x > 90f);
                    // a delivery that draws missile after missile won't arrive: abort and come back later
                    if (attacksOnUs.Count >= 3 && d > 3000f && !(helo && T.HeloMode((AIHeloTransportState)s) == T.Troops))
                    {
                        attacksOnUs.Clear();
                        Plugin.Decision(ac, $"DELIVERY ABORTED: {3} missiles at us in 90 s, {d / 1000f:F1} km short -> home, try again later");
                        Pilot p = H.pilot(s);
                        if (helo) p.SwitchState(p.AIHeloLandingState); else p.SwitchState(p.AILandingState);
                        return;
                    }
                }
                if (reactAt < 0f)
                {
                    float behind = (1f - Vector3.Dot((m.transform.position - Me).normalized, ac.transform.forward)) * 0.5f;
                    Node n = Node.For(ac.skill, false);
                    // stock transports: 0.5-2.5 s (helicopters) or no reaction at all (cargo planes); skill now matters
                    reactAt = Now + (n.fastMissileReact ? UnityEngine.Random.Range(0.4f, 1.2f) : UnityEngine.Random.Range(0.6f, 2f)) * (1f + behind) / Mathf.Clamp(ac.skill, 0.5f, 2f);
                    Plugin.Decision(ac, $"MISSILE WARNING: {m.GetWeaponInfo()?.weaponName} ({m.GetSeekerType()}) from {(m.owner != null ? m.owner.unitName : "?")} at {md / 1000f:F1} km, {ac.radarAlt:F0} m above ground, reacting in {reactAt - Now:F1} s");
                }
                if (Now >= reactAt)
                {
                    if (evading != m)
                    {
                        evading = m; evadeStart = Now;
                        Plugin.Decision(ac, $"EVADING {m.GetWeaponInfo()?.weaponName}: turn side-on to it, get low{(helo ? "" : ", countermeasures")}");
                    }
                    Vector3 ep = m.GetEvasionPoint().ToLocalPosition();
                    Vector3 beam = Vector3.Cross(Vector3.up, Geo.Flat(ep - Me).normalized);
                    if (Vector3.Dot(beam, ac.transform.forward) < 0f) beam = -beam;
                    dest = Me + beam * 5000f;
                    alt = helo ? Departure.Low(ac, 5f) : Mathf.Max(ac.GetAircraftParameters().minimumRadarAlt, 60f);
                    Countermeasures(m, beam);
                    if (helo && ac.IsAutoHoverEnabled()) ac.GetControlsFilter().SetAutoHover(false);
                }
            }

            // radar lock without a missile yet: side-on and down for a few seconds, then carry on
            bool assault = helo && Landing.Owns(ac);   // the Air Assault plans its own masked route and height
            if (dest == null && Now < lockUntil && !onGround && !assault)
            {
                Vector3 beam = Vector3.Cross(Vector3.up, lockDir);
                if (Vector3.Dot(beam, ac.transform.forward) < 0f) beam = -beam;
                dest = Me + beam * 4000f;
                alt = helo ? Departure.Low(ac, 5f) : Mathf.Max(ac.GetAircraftParameters().minimumRadarAlt, 60f);
            }

            // transit: route around known air defence, helicopters low
            float far = airdrop ? DropRun : helo ? 2500f : 8000f;
            if (dest == null && !assault && d > far && !(helo ? ac.IsAutoHoverEnabled() : T.pDropping((AIPilotTransportState)s)))
            {
                if (Now - routeAt > 1f)
                {
                    routeAt = Now;
                    Vector3 r = Routing.Dir(HQ, Me, goal, null, helo ? Routing.HeloProbes : Routing.JetProbes, helo ? 30f : 150f, routeDir);
                    if (Vector3.Angle(r, Geo.Flat(goal - Me)) > 15f && Vector3.Angle(r, routeDir) > 30f && Now - routeLog > 15f && (routeLog = Now) > 0f)
                        Plugin.Decision(ac, $"ROUTE around known air defence: {Vector3.Angle(r, Geo.Flat(goal - Me)):F0} deg off the direct line, {d / 1000f:F1} km to go");
                    routeDir = r;
                }
                dest = Me + routeDir * (helo ? 3000f : 8000f);
                if (helo) alt = Departure.Low(ac, Mathf.Min(stockAlt, 30f));
            }

            if (dest != null)
            {
                H.destination(s) = dest.Value.ToGlobalPosition();
                if (alt != null) TargetAlt = alt.Value;
                overrode = true;
            }
        }

        private void Countermeasures(Missile m, Vector3 beam)
        {
            if (Now - cmPickAt > 2f) { cmPickAt = Now; cmType = ac.countermeasureManager.ChooseCountermeasure(m); }
            if (cmType == "IR")
            {
                // flares for 3 s from the reaction (stock cargo planes never count their reaction timer up, so never flare)
                if (!helo) T.pReact((AIPilotTransportState)s) = Now - evadeStart < 3f ? 1f : 3f;
                return;
            }
            if (string.IsNullOrEmpty(cmType) || !helo) return; // stock cargo planes already jam when beaming late
            // stock transport helicopters never use their jammer: jam while side-on (doppler notch makes it work)
            bool side = Vector3.Angle(beam, ac.rb != null ? ac.rb.linearVelocity : ac.transform.forward) < 35f;
            if (side != ac.countermeasureTrigger) ac.Countermeasures(side, ac.countermeasureManager.activeIndex);
        }

        private void ResetEcm()
        {
            if (helo && cmType != "IR" && !string.IsNullOrEmpty(cmType) && ac.countermeasureTrigger) ac.Countermeasures(false, ac.countermeasureManager.activeIndex);
            cmType = "";
        }

        internal void OnRadarWarning(Aircraft.OnRadarWarning e)
        {
            if (e.emitter == null || ac == null || !e.detected || Now < lockCooldown || !Rwr.Dangerous(e)) return;
            lockDir = Geo.Flat(e.emitter.transform.position - Me).normalized;
            lockUntil = Now + (helo ? 6f : 10f);
            lockCooldown = lockUntil + 20f;
            Plugin.Decision(ac, $"RADAR WARNING: {e.emitter.unitName} tracking us, bearing {Geo.Bearing(Me, e.emitter.transform.position):F0} -> side-on and low for a few seconds");
        }

        internal void LogState()
        {
            if (s.stateDisplayName != lastDisplay)
            {
                lastDisplay = s.stateDisplayName;
                Plugin.Decision(ac, $"Mode: {lastDisplay}");
            }
        }

        // ------------------------------------------------------------------ troop carriers: base capture
        /// Replaces the stock troop run: same goal (closest objective or enemy airbase), but a landing spot inside the
        /// capture zone that known defences can't see, a hot-landing-zone abort, and on to the next base after a capture.
        internal void Troops(AIHeloTransportState hs)
        {
            Vector3 goal;
            Airbase ab = null;
            float best = float.MaxValue;
            goal = Vector3.zero;
            if (MissionPosition.TryGetClosestObjectivePosition(ac, out var obj))
            {
                goal = obj.Position.ToLocalPosition(); best = Geo.FlatDist(goal, Me);
            }
            if (HQ.TryGetNearestEnemyAirbase(ac.GlobalPosition(), 0.5f, out Airbase eb) && Geo.FlatDist(eb.center.position, Me) < best)
            {
                ab = eb; goal = eb.center.position; best = Geo.FlatDist(goal, Me);
            }
            if (best == float.MaxValue)
            {
                Plugin.Decision(ac, "TROOPS: no objective or enemy airbase left to capture -> home");
                Pilot p = H.pilot(s);
                p.SwitchState(p.AIHeloLandingState);
                return;
            }
            bool landed = ac.radarAlt < 0.5f && ac.speed < 2f;
            if (ab != lzBase || (hasLz && Geo.FlatDist(lzG.ToLocalPosition(), goal) > Mathf.Max(ab != null ? ab.GetRadius() : 300f, 300f) * 1.2f))
            {
                if (lzBase != null && landed) Plugin.Decision(ac, $"TROOPS: {lzBase.SavedAirbase?.DisplayName ?? "base"} taken -> on to the next one");
                lzBase = ab; hasLz = false;
            }
            float radius = ab != null && ab.GetRadius() > 0f ? ab.GetRadius() : 300f;
            float lzDist = hasLz ? Geo.FlatDist(lzG.ToLocalPosition(), Me) : best;

            // a hot landing zone: missiles while we come in, or known defences that can see the spot -> pick another
            if (hasLz && !landed && lzDist < 5000f && Missiles != null && Missiles.Count > 0)
            {
                badLz.Add(new KeyValuePair<GlobalPosition, float>(lzG, Now));
                Plugin.Decision(ac, $"HOT LZ: under fire {lzDist / 1000f:F1} km out -> another landing spot");
                hasLz = false;
            }
            if (!hasLz || (Now - lzAt > 10f && lzDist > 1500f && !landed))
                PickLz(goal, radius, ab);

            Vector3 lz = hasLz ? lzG.ToLocalPosition() : goal;
            H.destination(s) = lz.ToGlobalPosition();
            T.hTransportPos(hs) = lz.ToGlobalPosition();
            T.hAirdrop(hs) = false;
            T.ManageLanding(hs, Geo.FlatDist(lz, Me));
            status = $"troops -> {(ab != null ? ab.SavedAirbase?.DisplayName ?? "enemy base" : "objective")}, landing spot {Geo.FlatDist(lz, Me) / 1000f:F1} km{(landed ? ", landed, capturing" : "")}";
        }

        private void PickLz(Vector3 goal, float radius, Airbase ab)
        {
            lzAt = Now;
            badLz.RemoveAll(kv => Now - kv.Value > 180f);
            Vector3 bestP = goal; float bestScore = float.MaxValue; int bestExp = 0;
            var rings = new[] { 0f, 0.35f, 0.65f };
            foreach (float k in rings)
            {
                int steps = k == 0f ? 1 : 12;
                for (int i = 0; i < steps; i++)
                {
                    float a = i * Mathf.PI * 2f / steps;
                    Vector3 p = goal + new Vector3(Mathf.Sin(a), 0f, Mathf.Cos(a)) * radius * k;
                    if (!Physics.Raycast(p + Vector3.up * 4000f, Vector3.down, out RaycastHit hit, 8000f, PhysicsLayers.StaticsMask)) continue;
                    if (WaterManager.IsUnderWater(hit.point) || Vector3.Angle(hit.normal, Vector3.up) > 12f) continue;
                    bool bad = false;
                    foreach (var kv in badLz) if (Geo.FlatDist(kv.Key.ToLocalPosition(), hit.point) < 250f) { bad = true; break; }
                    if (bad) continue;
                    if (!HQ.IsDropZoneClear(hit.point.ToGlobalPosition())) continue;
                    int exp = Routing.Exposure(HQ, hit.point, 5f);
                    // exposure first, then short final approach, then closer to the centre (capture counts inside the radius)
                    float score = exp * 100f + Geo.FlatDist(hit.point, Me) / 2000f + k;
                    if (score < bestScore) { bestScore = score; bestP = hit.point; bestExp = exp; }
                }
            }
            if (bestScore == float.MaxValue) { hasLz = false; return; }
            bool changed = !hasLz || Geo.FlatDist(lzG.ToLocalPosition(), bestP) > 150f;
            lzG = bestP.ToGlobalPosition(); hasLz = true;
            if (changed)
                Plugin.Decision(ac, $"TROOPS: landing spot {Geo.FlatDist(bestP, goal):F0} m from the centre of {(ab != null ? ab.SavedAirbase?.DisplayName ?? "the enemy base" : "the objective")} (capture radius {radius:F0} m), seen by {bestExp} known air defence unit{(bestExp == 1 ? "" : "s")}");
        }
    }

    // ---------------------------------------------------------------------- patches
    [HarmonyPatch(typeof(AIHeloTransportState), "ChooseTransportMode")]
    internal static class AIHeloTransportState_ChooseTransportMode
    {
        private static void Prefix(AIHeloTransportState __instance)
        {
            try { if (Plugin.Active(H.aircraft(__instance))) LogiBrain.Get(__instance).Restore(); }
            catch (Exception e) { Plugin.Warn("Logi.HeloChoose", e); }
        }
        private static void Postfix(AIHeloTransportState __instance)
        {
            try
            {
                Aircraft ac = H.aircraft(__instance);
                if (ac == null || !(Plugin.Active(ac) || Plugin.LogStock.Value)) return;
                LogiBrain b = LogiBrain.Get(__instance);
                b.LogState();
            }
            catch (Exception e) { Plugin.Warn("Logi.HeloChoose", e); }
        }
    }

    [HarmonyPatch(typeof(AIHeloTransportState), "RunTransportMode")]
    internal static class AIHeloTransportState_RunTransportMode
    {
        private static void Prefix(AIHeloTransportState __instance)
        {
            try { if (Plugin.Active(H.aircraft(__instance))) LogiBrain.Get(__instance).Restore(); }
            catch (Exception e) { Plugin.Warn("Logi.HeloRun", e); }
        }
        private static void Postfix(AIHeloTransportState __instance)
        {
            try { if (Plugin.Active(H.aircraft(__instance))) LogiBrain.Get(__instance).Steer(); }
            catch (Exception e) { Plugin.Warn("Logi.HeloRun", e); }
        }
    }

    [HarmonyPatch(typeof(AIHeloTransportState), "TransportTroops")]
    internal static class AIHeloTransportState_TransportTroops
    {
        private static bool Prefix(AIHeloTransportState __instance, bool enterMode, bool checkMode)
        {
            try
            {
                if (enterMode || !checkMode || !Plugin.Active(H.aircraft(__instance))) return true;
                LogiBrain.Get(__instance).Troops(__instance);
                return false;
            }
            catch (Exception e) { Plugin.Warn("Logi.Troops", e); return true; }
        }
    }

    [HarmonyPatch(typeof(AIPilotTransportState), "ChooseTransportMode")]
    internal static class AIPilotTransportState_ChooseTransportMode
    {
        private static void Prefix(AIPilotTransportState __instance)
        {
            try { if (Plugin.Active(H.aircraft(__instance))) LogiBrain.Get(__instance).Restore(); }
            catch (Exception e) { Plugin.Warn("Logi.PlaneChoose", e); }
        }
        private static void Postfix(AIPilotTransportState __instance)
        {
            try
            {
                Aircraft ac = H.aircraft(__instance);
                if (ac == null || !(Plugin.Active(ac) || Plugin.LogStock.Value)) return;
                LogiBrain.Get(__instance).LogState();
            }
            catch (Exception e) { Plugin.Warn("Logi.PlaneChoose", e); }
        }
    }

    [HarmonyPatch(typeof(AIPilotTransportState), "RunTransportMode")]
    internal static class AIPilotTransportState_RunTransportMode
    {
        private static void Prefix(AIPilotTransportState __instance)
        {
            try { if (Plugin.Active(H.aircraft(__instance))) LogiBrain.Get(__instance).Restore(); }
            catch (Exception e) { Plugin.Warn("Logi.PlaneRun", e); }
        }
        private static void Postfix(AIPilotTransportState __instance)
        {
            try { if (Plugin.Active(H.aircraft(__instance))) LogiBrain.Get(__instance).Steer(); }
            catch (Exception e) { Plugin.Warn("Logi.PlaneRun", e); }
        }
    }

    [HarmonyPatch]
    internal static class Transport_EnterState
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(AIHeloTransportState), nameof(AIHeloTransportState.EnterState));
            yield return AccessTools.Method(typeof(AIPilotTransportState), nameof(AIPilotTransportState.EnterState));
        }
        private static void Postfix(PilotBaseState __instance)
        {
            try
            {
                Aircraft ac = H.aircraft(__instance);
                if (ac == null) return;
                LogiBrain b = LogiBrain.Get(__instance);
                b.Reset();
                if (b.rwrAircraft != null && b.rwrHandler != null) b.rwrAircraft.onRadarWarning -= b.rwrHandler;
                b.rwrAircraft = null;
                if (Plugin.Active(ac))
                {
                    b.rwrHandler = b.OnRadarWarning; b.rwrAircraft = ac;
                    ac.onRadarWarning += b.rwrHandler;
                }
                if (Plugin.Active(ac) || Plugin.LogStock.Value) b.LogState();
            }
            catch (Exception e) { Plugin.Warn("Logi.EnterState", e); }
        }
    }

    [HarmonyPatch]
    internal static class Transport_LeaveState
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(AIHeloTransportState), nameof(AIHeloTransportState.LeaveState));
            yield return AccessTools.Method(typeof(AIPilotTransportState), nameof(AIPilotTransportState.LeaveState));
        }
        private static void Postfix(PilotBaseState __instance)
        {
            try
            {
                LogiBrain b = LogiBrain.Get(__instance);
                b.Restore();
                if (b.rwrAircraft != null && b.rwrHandler != null) { b.rwrAircraft.onRadarWarning -= b.rwrHandler; b.rwrAircraft = null; }
            }
            catch (Exception e) { Plugin.Warn("Logi.LeaveState", e); }
        }
    }
}
