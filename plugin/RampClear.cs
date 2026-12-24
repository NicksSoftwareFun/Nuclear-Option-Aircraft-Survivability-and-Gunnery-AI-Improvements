using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace AIPilotTuning
{
    /// unloaded trucks get clear of the ramp on every landing type, "driving forward and then
    /// to the left or right to get clear of the ramp" (replaces the pinnacle landing sliding downhill after each one).
    ///
    /// Game facts (0.35): CarriedUnit.Deploy spawns the vehicle in the bay and pushes it out tail first for the first
    /// 10 m; on a hover above 1 m radar altitude (every pinnacle unload) it stops pushing right there.
    /// GroundVehicle.DeployFromRamp then switches the vehicle's own driving off until the aircraft is maxRadius + 40 m
    /// away, so the vehicle sits inert at the foot of the ramp, rolls back against it on a slope, and the next one
    /// jams. This drives it on: straight off the ramp along the ramp line until it is behind the tail, then turning
    /// left or right (alternating per vehicle) out of the lane, nose in the direction it moves, then brakes and holds
    /// it (against any slope) until the aircraft leaves and the game hands the vehicle its own driving back.
    internal sealed class RampClear : MonoBehaviour
    {
        // AFV6 run (0.9.4): collisions came back 22 m behind the tail; the Tarantula then lifted off, drifted back and swung
        // round onto the AFV6 and broke up. Apart = 40 m clear of the aircraft's radius, or the aircraft 30 m up.
        private bool Apart => ac == null || gv == null || ac.radarAlt > 30f || Geo.Flat(gv.transform.position - ac.transform.position).magnitude > ac.maxRadius + len + 40f;
        private bool watching;
        private const float Speed = 4f, MaxAccel = 30f, Gap = 3f, MaxTime = 90f;
        private static readonly Dictionary<Aircraft, int> count = new Dictionary<Aircraft, int>();

        private GroundVehicle gv; private Aircraft ac;
        private Vector3 spawnW, laneW, sideW;     // world coordinates (floating origin)
        private float len, alongT, sideT, born, diagT = -100f, stuckSince = -1f; private int stage; private string side, basis;

        internal static void Register(GroundVehicle gv, Aircraft ac)
        {
            if (gv == null || ac == null || gv.rb == null) return;
            RampClear rc = gv.gameObject.AddComponent<RampClear>();
            rc.gv = gv; rc.ac = ac; rc.born = Time.timeSinceLevelLoad;
            rc.spawnW = gv.transform.position - Datum.originPosition;
            // away from the aircraft, opposite the planned landing heading (the ramp end); the aircraft's own
            // tail direction when there is no Air Assault plan
            Vector3 back = -ac.transform.forward; string basis = "the aircraft's heading";
            if ((Landing.Flying.TryGetValue(ac, out Landing l) || Landing.Egressing.TryGetValue(ac, out l)) && l.uh.sqrMagnitude > 0.5f) { back = -l.uh; basis = "the planned landing heading"; }
            back.y = 0f;
            rc.laneW = back.sqrMagnitude > 0.01f ? back.normalized : -gv.transform.forward;
            rc.basis = basis;
            rc.len = Mathf.Max(gv.maxRadius * 2f, 3f);
            count.TryGetValue(ac, out int k); count[ac] = k + 1;
            bool left = k % 2 == 0;
            rc.side = left ? "left" : "right";      // as seen driving away from the tail
            rc.sideW = Vector3.Cross(Vector3.up, rc.laneW) * (left ? -1f : 1f);
            rc.alongT = ac.maxRadius + rc.len * 0.5f + 3f;                      // past the ramp lip and the tail
            rc.sideT = (1 + k / 2) * (rc.len + Gap);                            // out of the lane; third and fourth further out
            // test run 2 (0.9.4): the second LCV25 spawned on the ramp of a Tarantula sitting on a 13 deg slope and stayed
            // wedged in its ramp geometry: pushing it slid the whole aircraft, and the aircraft flew off with the truck on
            // the ramp. Until the vehicle is clear, it and its carrier do not collide (the game does the same for airdrops
            // above 50 m with SetIntangible).
            rc.Ignore(true);
            Plugin.Decision(ac, $"RAMP CLEAR: {gv.unitName} unloading -> {rc.alongT:F0} m away from the aircraft (opposite {rc.basis}), then {rc.sideT:F0} m to the {rc.side}, forward or reverse as it sits, clear of the ramp line");
        }

        private void FixedUpdate()
        {
            try
            {
                float age = Time.timeSinceLevelLoad - born;
                // done: the game gave it back its own driving (aircraft gone), it died, or it took too long
                if (watching)
                {
                    if (gv == null || gv.disabled || ac == null || Apart || age > 150f) { if (ignoring) Ignore(false); Plugin.Log?.LogInfo($"[RampClear] collisions back on at t+{age:F0}s (aircraft {(ac == null ? "gone" : $"{ac.radarAlt:F0} m up")})"); Destroy(this); }
                    else if (ignoring) Reapply();
                    return;
                }
                if (gv == null || gv.disabled || ac == null || gv.rb == null || (gv.enabled && age > 2f) || age > MaxTime) { Plugin.Log?.LogInfo($"[RampClear] done: {(gv == null ? "gone" : gv.disabled ? "destroyed" : ac == null ? "aircraft gone" : gv.enabled ? "driving handed back" : "timeout")} at t+{age:F0}s"); Finish(); return; }
                if (ignoring) Reapply();
                Vector3 pos = gv.transform.position - Datum.originPosition;
                // the stock push (CarriedUnit.Deploy) runs until 10 m out on a hover, 10 m + the aircraft's radius on the ground
                float fromSpawn = (pos - spawnW).magnitude;
                bool stockDone = fromSpawn >= 10f + ac.maxRadius || (fromSpawn > 10f && (ac.radarAlt > 1f || ac.speed > 10f));
                if (!stockDone && age < 3f)
                {
                    if (Time.timeSinceLevelLoad - diagT >= 1f) { diagT = Time.timeSinceLevelLoad; Plugin.Log?.LogInfo($"[RampClear {gv.unitName} #{gv.persistentID}] t+{age:F0}s waiting for the stock push: fromSpawn {fromSpawn:F1} v {gv.rb.linearVelocity.magnitude:F1} acAlt {ac.radarAlt:F1}"); }
                    return;
                }
                Vector3 acW = ac.transform.position - Datum.originPosition;
                Vector3 rel = pos - acW; rel.y = 0f;
                float along = Vector3.Dot(rel, laneW), lat = Vector3.Dot(rel, sideW);
                Vector3 want;
                if (stage == 0)
                {
                    want = laneW * Speed - sideW * lat * 0.5f;                     // straight down the ramp line
                    if (along >= alongT) stage = 1;
                }
                else if (stage == 1)
                {
                    want = sideW * Mathf.Min(Speed, 0.8f + (sideT - lat) * 0.6f) + laneW * (alongT - along) * 0.3f;
                    // AFV6 test: a 20 t vehicle already behind the tail would not slide sideways; out of the ramp line is enough
                    if (lat < sideT && along >= alongT && stuckSince > 0f && Time.timeSinceLevelLoad - stuckSince > 4f) { stage = 2; Plugin.Decision(ac, $"RAMP CLEAR: {gv.unitName} {along:F0} m behind the tail, stuck {lat:F0} m to the {side} -> behind the ramp, hold"); }
                    else if (lat >= sideT) { stage = 2; Plugin.Decision(ac, $"RAMP CLEAR: {gv.unitName} {along:F0} m behind the tail, {lat:F0} m to the {side} -> clear of the ramp, hold"); }
                }
                else want = Vector3.zero;
                if (ignoring && Apart) Ignore(false);
                Vector3 vf = gv.rb.linearVelocity; vf.y = 0f;
                // test run 1 (0.9.4): a force capped at 8 m/s^2 never got the LCV25 off the ramp foot. Steer the ground
                // velocity directly (the way the game's own ramp push does, as an acceleration on the rigidbody), up to 20 m/s^2
                // test run 3 (0.9.4): with its drive off the vehicle rests on its hull colliders, and a level push into a 13 deg
                // hillside left both LCV25s stuck (0 m/s at 12-25 m/s^2): the hull edge digs in. Push along the ground (the
                // force follows the slope), harder, and when it sticks for 1.5 s ease its weight off the ground for 0.5 s.
                if (stage < 2 && want.magnitude < 2.5f && want.sqrMagnitude > 0.01f) want = want.normalized * 2.5f;
                Vector3 acc = (want - vf) * 10f;
                Vector3 n = gv.transform.up;
                Vector3 pull = Physics.gravity - n * Vector3.Dot(Physics.gravity, n); pull.y = 0f;
                acc -= pull;
                if (acc.magnitude > MaxAccel) acc = acc.normalized * MaxAccel;
                acc = Vector3.ProjectOnPlane(acc, n).normalized * acc.magnitude;    // along the ground, up the slope
                if (stage < 2 && vf.magnitude < 0.3f) { if (stuckSince < 0f) stuckSince = Time.timeSinceLevelLoad; } else stuckSince = -1f;
                bool unstick = stuckSince > 0f && Mathf.Repeat(Time.timeSinceLevelLoad - stuckSince, 2f) > 1.5f;
                if (unstick) acc += Vector3.up * 7f;
                gv.rb.AddForce(acc, ForceMode.Acceleration);
                if (Time.timeSinceLevelLoad - diagT >= 1f)
                {
                    diagT = Time.timeSinceLevelLoad;
                    Plugin.Log?.LogInfo($"[RampClear {gv.unitName} #{gv.persistentID}] t+{age:F0}s stage {stage} along {along:F1}/{alongT:F0} lat {lat:F1}/{sideT:F0} v {vf.magnitude:F1} m/s fromSpawn {fromSpawn:F1} stockDone {stockDone} drive {(gv.enabled ? "on" : "off")} vAlt {gv.radarAlt:F1} acAlt {ac.radarAlt:F1} kin {gv.rb.isKinematic} noCollide {ignoring}{(stuckSince > 0f ? $" STUCK {Time.timeSinceLevelLoad - stuckSince:F0}s" : "")}");
                }
                // drive forward or in reverse, whichever way the vehicle already points: line its nose or its
                // tail up with the way it has to go, never turn it round
                Vector3 dir = stage == 0 ? laneW : sideW;
                Vector3 fwd = gv.transform.forward; fwd.y = 0f;
                Vector3 face = Vector3.Dot(fwd, dir) >= 0f ? dir : -dir;
                if (stage < 2)
                {
                    float yaw = TargetCalc.GetAngleOnAxis(gv.transform.forward, face, gv.transform.up);
                    Vector3 w = gv.transform.InverseTransformDirection(gv.rb.angularVelocity);
                    gv.rb.AddRelativeTorque(0f, Mathf.Clamp(yaw * 0.08f - w.y * 2f, -4f, 4f), 0f, ForceMode.Acceleration);
                }
            }
            catch (Exception e) { Plugin.Warn("RampClear", e); Finish(); }
        }

        private readonly List<KeyValuePair<Collider, Collider>> ignored = new List<KeyValuePair<Collider, Collider>>();
        private bool ignoring;
        private void Ignore(bool on)
        {
            if (on)
            {
                // AFV6 test (0.9.4): one AFV6 pushed its Tarantula 160 m across the ground with the ignore "on". Unity drops
                // an ignore when a collider is disabled/enabled or its object reactivated (deploy animations, the game's own
                // ramp deploy collider), and colliders that appear later were never in the list. Re-apply every physics
                // step while ignoring, over every live collider of both, and log any contact that still gets through.
                ignoring = true; Reapply();
            }
            else
            {
                foreach (var kv in ignored) if (kv.Key != null && kv.Value != null) Physics.IgnoreCollision(kv.Key, kv.Value, false);
                ignored.Clear(); pairs.Clear(); ignoring = false;
            }
        }

        private readonly HashSet<long> pairs = new HashSet<long>();
        private void Reapply()
        {
            if (ac == null || gv == null) return;
            // AFV6 run (0.9.4, 's screenshots): the AFV6 wedged under the tail boom and broke the airframe with no contact
            // logged against the aircraft: the jointed parts (tail, ramp...) are not all under the aircraft's transform.
            // Take every part the aircraft owns (partLookup), plus its own tree.
            var al = new List<Collider>(ac.GetComponentsInChildren<Collider>());
            if (ac.partLookup != null) foreach (UnitPart up in ac.partLookup) if (up != null) al.AddRange(up.GetComponentsInChildren<Collider>());
            Collider[] A = al.ToArray(), B = gv.GetComponentsInChildren<Collider>();
            if (!countLogged)
            {
                countLogged = true;
                int tree = ac.GetComponentsInChildren<Collider>().Length;
                Plugin.Log?.LogInfo($"[RampClear {gv.unitName} #{gv.persistentID}] ignoring {A.Length} aircraft colliders ({tree} under the aircraft, {A.Length - tree} more from its parts) x {B.Length} vehicle colliders");
            }
            foreach (Collider a in A)
            {
                if (a == null || a.isTrigger || !a.enabled) continue;
                foreach (Collider b in B)
                {
                    if (b == null || b.isTrigger || !b.enabled) continue;
                    Physics.IgnoreCollision(a, b, true);
                    if (pairs.Add(((long)a.GetInstanceID() << 32) ^ (uint)b.GetInstanceID())) ignored.Add(new KeyValuePair<Collider, Collider>(a, b));
                }
            }
        }

        private int contactLogs, otherLogs;
        private bool countLogged;
        private void OnCollisionStay(Collision c) => Contact(c, "touching");
        private void OnCollisionEnter(Collision c) => Contact(c, "hit");
        private void Contact(Collision c, string what)
        {
            try
            {
                if (ac == null || c.collider == null) return;
                UnitPart op = c.collider.GetComponentInParent<UnitPart>();
                bool mineAc = c.collider.GetComponentInParent<Aircraft>() == ac || (op != null && op.parentUnit == ac);
                if (!mineAc)
                {
                    if (op != null && otherLogs++ < 4) Plugin.Log?.LogInfo($"[RampClear {gv.unitName} #{gv.persistentID}] CONTACT {what} '{c.collider.name}' of {(op.parentUnit != null ? op.parentUnit.unitName : "?")}");
                    return;
                }
                Collider mine = c.contactCount > 0 ? c.GetContact(0).thisCollider : null;
                if (contactLogs++ < 6)
                    Plugin.Log?.LogInfo($"[RampClear {gv.unitName} #{gv.persistentID}] CONTACT {what} aircraft collider '{c.collider.name}' (enabled {c.collider.enabled}, layer {c.collider.gameObject.layer}) with '{(mine != null ? mine.name : "?")}' (layer {(mine != null ? mine.gameObject.layer : -1)}), impulse {c.impulse.magnitude:F0}, ignoring {ignoring}");
                if (ignoring && mine != null) Physics.IgnoreCollision(c.collider, mine, true);
            }
            catch (System.Exception e) { Plugin.Warn("RampClear.Contact", e); }
        }

        private void Finish()
        {
            // collisions back on only once well apart (or the aircraft is gone), never while overlapping
            if (ignoring && ac != null && gv != null)
            {
                if (Apart) Ignore(false);
                else { watching = true; return; }   // keep ignoring (re-applied each step) until the aircraft is well away
            }
            else if (ignoring) Ignore(false);
            Destroy(this);
        }
    }

    [HarmonyPatch(typeof(GroundVehicle), nameof(GroundVehicle.DeployFromRamp))]
    internal static class GroundVehicle_DeployFromRamp
    {
        private static void Postfix(GroundVehicle __instance, Unit ownerUnit)
        {
            try
            {
                if (!Tune.RampReverse.Value || !(ownerUnit is Aircraft a) || !Plugin.Active(a) || a.Player != null) return;
                RampClear.Register(__instance, a);
            }
            catch (Exception e) { Plugin.Warn("RampClear.Deploy", e); }
        }
    }
}
