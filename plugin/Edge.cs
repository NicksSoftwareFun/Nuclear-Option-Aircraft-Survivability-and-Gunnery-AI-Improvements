using System.Collections.Generic;
using UnityEngine;

namespace AIPilotTuning
{
    /// 0.8.37: keep AI aircraft on the map, and hold one turn direction against an air target.
    /// Both act on the destination every AutopilotPlane.AutoAim call gets (Hooks.AutopilotPlane_AutoAim),
    /// so they cover the plugin's own modes and the stock attack/evade/patrol code alike.
    internal static class Edge
    {
        // ---- map bounds: MapSettings.MapSize, centred on the origin (MapSettings.GetTerrainColorAtCoordinate)
        private static MapSettings boundsOf;
        private static float halfX, halfZ;

        internal static bool Bounds(out float hx, out float hz)
        {
            hx = halfX; hz = halfZ;
            LevelInfo li = NetworkSceneSingleton<LevelInfo>.i;
            MapSettings ms = li != null ? li.LoadedMapSettings : null;
            if (ms == null || ms.MapSize.x < 1000f) return false;
            if (ms != boundsOf)
            {
                boundsOf = ms; halfX = ms.MapSize.x * 0.5f; halfZ = ms.MapSize.y * 0.5f;
                guard.Clear(); turn.Clear();
                Plugin.Write($"MAP EDGE: map {ms.name.Replace("(Clone)", "")} is {ms.MapSize.x / 1000f:F2} x {ms.MapSize.y / 1000f:F2} km, x within +-{halfX:F0} m, z within +-{halfZ:F0} m; destinations kept {ClampMargin / 1000f:F0} km inside, hard turn-back {GuardStart / 1000f:F0} km from the edge");
            }
            hx = halfX; hz = halfZ;
            return true;
        }

        private static Vector3 V(GlobalPosition g) => new Vector3(g.x, g.y, g.z);

        internal const float ClampMargin = 4000f, GuardStart = 2000f, GuardAim = 8000f, GuardRelease = 6000f, EvadeOutside = 3000f;

        /// Metres inside the nearest edge (negative = outside) and the outward normal of that edge.
        private static float Inside(Vector3 p, float hx, float hz, out Vector3 outward)
        {
            float dx = hx - Mathf.Abs(p.x), dz = hz - Mathf.Abs(p.z);
            if (dx < dz) { outward = new Vector3(Mathf.Sign(p.x), 0f, 0f); return dx; }
            outward = new Vector3(0f, 0f, Mathf.Sign(p.z)); return dz;
        }

        private static readonly Dictionary<Aircraft, float> guard = new Dictionary<Aircraft, float>(); // aircraft -> last log time while turning back

        /// Returns true when the destination was changed.
        internal static bool Guard(Aircraft ac, ref GlobalPosition dest, bool missileInbound, Unit attackTarget)
        {
            if (!Bounds(out float hx, out float hz)) return false;
            Vector3 p = V(ac.GlobalPosition());
            float inside = Inside(p, hx, hz, out Vector3 outward);
            Vector3 vel = ac.rb != null ? ac.rb.linearVelocity : ac.transform.forward * ac.speed;
            bool outbound = Vector3.Dot(Geo.Flat(vel), outward) > 0f;
            bool active = guard.ContainsKey(ac);
            float now = Time.timeSinceLevelLoad;

            // missile evasion keeps priority unless we are already well outside
            if (missileInbound && inside > -EvadeOutside) return false;
            // 0.8.38: an attack run on a surface target that is on the map keeps its own release / overfly point
            // (a target near the edge must stay reachable), unless we are already well outside
            if (attackTarget != null && !(attackTarget is Aircraft) && inside > -EvadeOutside)
            {
                Vector3 tp = V(attackTarget.GlobalPosition());
                Vector3 dp = V(dest);
                if (Mathf.Abs(tp.x) < hx && Mathf.Abs(tp.z) < hz && Geo.FlatDist(tp, dp) < 12000f && Geo.FlatDist(tp, p) < 30000f)
                {
                    if (guard.Remove(ac)) Plugin.Decision(ac, $"MAP EDGE: attack run on {attackTarget.unitName} near the edge -> own destination");
                    return false;
                }
            }

            if (!active && inside < GuardStart && (outbound || inside < 0f)) { guard[ac] = -100f; active = true; }
            if (active && inside >= GuardRelease) { guard.Remove(ac); Plugin.Decision(ac, $"MAP EDGE: back {inside / 1000f:F1} km inside the edge -> own destination again"); active = false; }
            if (active)
            {
                // nearest point 8 km inside, at the aircraft's height
                Vector3 aim = new Vector3(Mathf.Clamp(p.x, -hx + GuardAim, hx - GuardAim), p.y, Mathf.Clamp(p.z, -hz + GuardAim, hz - GuardAim));
                if (Geo.FlatDist(aim, p) < 3000f) aim = p - outward * 10000f;
                if (now - guard[ac] > 10f)
                {
                    guard[ac] = now;
                    string where = inside < 0f ? $"{-inside / 1000f:F1} km outside" : $"{inside / 1000f:F1} km inside";
                    Plugin.Decision(ac, $"MAP EDGE: {where} the edge, turning back");
                }
                dest = new GlobalPosition(aim);
                return true;
            }

            // everyone else: no destination beyond the margin (not while evading a missile)
            if (missileInbound) return false;
            float cx = Mathf.Clamp(dest.x, -hx + ClampMargin, hx - ClampMargin), cz = Mathf.Clamp(dest.z, -hz + ClampMargin, hz - ClampMargin);
            if (cx == dest.x && cz == dest.z) return false;
            dest = new GlobalPosition(cx, dest.y, cz);
            return true;
        }

        // ---- TURN COMMIT: one turn direction against an air target until the nose is on it
        private class Commit { public Unit target; public float side, since, log; }
        private static readonly Dictionary<Aircraft, Commit> turn = new Dictionary<Aircraft, Commit>();

        internal const float CommitOff = 60f, CommitDone = 30f, CommitMax = 20f, CommitFlip = 150f;

        /// Signed flat angle of the target off the nose: + right, - left.
        private static float Off(Vector3 fwd, Vector3 to) => Vector3.SignedAngle(Geo.Flat(fwd), Geo.Flat(to), Vector3.up);

        internal static bool TurnCommit(Aircraft ac, Brain b, ref GlobalPosition dest)
        {
            if (Nuke.Sortie(ac)) return false;
            if (ac.skill < 0.5f || b == null || b.s == null || b.StrikeSortie) { turn.Remove(ac); return false; }
            Unit target = F.currentTarget(b.s);
            if (!(target is Aircraft ta) || ta.disabled || F.Evade(b.s) != F.EvadeNone) { turn.Remove(ac); return false; }
            Vector3 p = V(ac.GlobalPosition());
            Vector3 tp = V(ta.GlobalPosition());
            Vector3 to = tp - p;
            Vector3 toDest = dest - ac.GlobalPosition();
            float now = Time.timeSinceLevelLoad;
            Vector3 fwd = ac.rb != null && ac.speed > 30f ? ac.rb.linearVelocity : ac.transform.forward;
            float off = Off(fwd, to);
            turn.TryGetValue(ac, out Commit c);
            if (c != null && c.target != target) { turn.Remove(ac); c = null; }

            if (c == null)
            {
                // only while the attack code is steering at this target (destination within 30 deg of it), not on egress or a route
                if (Mathf.Abs(off) <= CommitOff || Vector3.Angle(Geo.Flat(toDest), Geo.Flat(to)) > 30f) return false;
                Vector3 tfwd = ta.rb != null ? ta.rb.linearVelocity : ta.transform.forward;
                float hdg = Vector3.Angle(Geo.Flat(fwd), Geo.Flat(tfwd));
                bool parallel = hdg < 30f, abeam = Mathf.Abs(off) > 60f && Mathf.Abs(off) < 120f;
                float sep = Geo.FlatDist(p, tp);
                c = new Commit { target = target, side = Mathf.Sign(off), since = now, log = now };
                turn[ac] = c;
                string kind = parallel && abeam ? (sep < 2000f ? ", abeam and parallel, close: lead turn into it" : sep < 6000f ? ", abeam and parallel: turn into it (two-circle)" : ", abeam and parallel, far: turn into it for a nose shot") : "";
                Plugin.Decision(ac, $"TURN COMMIT {(c.side > 0 ? "right" : "left")} on {ta.definition.unitName}: {Mathf.Abs(off):F0} deg off the nose, {sep / 1000f:F1} km, {(tp.y - p.y):+0;-0} m{kind}");
            }
            else
            {
                string end = null;
                if (Mathf.Abs(off) < CommitDone) end = $"nose on ({Mathf.Abs(off):F0} deg)";
                else if (now - c.since > CommitMax) end = $"{CommitMax:F0} s";
                else if (off * c.side < -CommitFlip) end = $"target crossed to the other side ({off:F0} deg)";
                else if (Vector3.Angle(Geo.Flat(toDest), Geo.Flat(to)) > 100f) end = "the attack code is steering away from it (egress / break-off)";
                if (end != null) { turn.Remove(ac); Plugin.Decision(ac, $"TURN COMMIT over: {end}"); return false; }
            }

            // a point well out on the committed side, at the target's height if it is above us (pull up), else our own
            Vector3 dir = Quaternion.AngleAxis(c.side * 80f, Vector3.up) * Geo.Flat(fwd).normalized;
            float y = Mathf.Max(p.y, tp.y);
            dest = new GlobalPosition(new Vector3(p.x, y, p.z) + dir * 4000f);
            return true;
        }
    }
}
