using System.Collections.Generic;
using UnityEngine;

namespace AIPilotTuning
{
    /// Side-wide danger memory (after one Anvil killed six Crickets in 130 s, each flying into the
    /// spot where the one before died). A coarse grid per side: a friendly lost, gunfire or a missile warning heats the
    /// cells around where it happened (what the pilots there would call out), heat fades with a 4 min half-life.
    /// Route, release-point and cover planning treat hot cells like known air defence. Writes only on events, reads a
    /// handful of cells when a route or release point is checked: no per-frame cost.
    internal static class Heat
    {
        private const float Cell = 1000f, HalfLife = 240f, HotAt = 1f;
        private struct Entry { public float heat, t; }
        private static readonly Dictionary<FactionHQ, Dictionary<long, Entry>> maps = new Dictionary<FactionHQ, Dictionary<long, Entry>>();
        private static int scene = -1;

        private static float Now => Time.timeSinceLevelLoad;

        private static Dictionary<long, Entry> Map(FactionHQ hq)
        {
            int sc = UnityEngine.SceneManagement.SceneManager.GetActiveScene().handle;
            if (sc != scene) { maps.Clear(); scene = sc; }
            if (!maps.TryGetValue(hq, out var m)) { m = new Dictionary<long, Entry>(); maps[hq] = m; }
            return m;
        }

        private static long Key(int cx, int cz) => ((long)cx << 32) ^ (uint)cz;

        private static float Decayed(Entry e) => e.heat * Mathf.Pow(0.5f, (Now - e.t) / HalfLife);

        /// Heat around a local position: amount at the centre, fading linearly to nothing at radius.
        internal static void Add(FactionHQ hq, Vector3 local, float amount, float radius)
        {
            if (hq == null) return;
            var m = Map(hq);
            Vector3 g = local.ToGlobalPosition().AsVector3();
            int r = Mathf.CeilToInt(radius / Cell);
            int cx0 = Mathf.FloorToInt(g.x / Cell), cz0 = Mathf.FloorToInt(g.z / Cell);
            for (int dx = -r; dx <= r; dx++)
                for (int dz = -r; dz <= r; dz++)
                {
                    float d = Mathf.Sqrt(dx * dx + dz * dz) * Cell;
                    if (d > radius) continue;
                    long k = Key(cx0 + dx, cz0 + dz);
                    float add = amount * (1f - d / Mathf.Max(radius, 1f) * 0.7f);
                    m.TryGetValue(k, out Entry e);
                    m[k] = new Entry { heat = Decayed(e) + add, t = Now };
                }
        }

        /// Heat from an event: centred on the enemy that caused it when our side has it identified on the map (a ground or
        /// sea unit we track), covering its weapon reach; otherwise on where it happened.
        internal static void AddFrom(FactionHQ hq, Unit enemy, Vector3 where, float amount, float fallbackRadius)
        {
            if (hq != null && enemy != null && !(enemy is Aircraft) && !enemy.disabled && hq.TryGetKnownPosition(enemy, out GlobalPosition gp))
            {
                float reach = Memory.SurfaceRange(enemy);
                Add(hq, gp.ToLocalPosition(), amount, Mathf.Clamp(reach > 0f ? reach : fallbackRadius, 1500f, 8000f));
                return;
            }
            Add(hq, where, amount, fallbackRadius);
        }

        internal static float At(FactionHQ hq, Vector3 local)
        {
            if (hq == null || !maps.ContainsKey(hq)) return 0f;
            Vector3 g = local.ToGlobalPosition().AsVector3();
            return Map(hq).TryGetValue(Key(Mathf.FloorToInt(g.x / Cell), Mathf.FloorToInt(g.z / Cell)), out Entry e) ? Decayed(e) : 0f;
        }

        internal static bool Hot(FactionHQ hq, Vector3 local) => At(hq, local) >= HotAt;
    }
}
