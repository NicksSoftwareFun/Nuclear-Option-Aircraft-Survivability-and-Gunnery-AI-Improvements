using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace AIPilotTuning
{
    /// (Terminal Control, Ignus): a helicopter with no targets on its own island or the islands next to it
    /// should go home and land, freeing its slot for a jet, instead of crossing the open sea to the far islands.
    /// Generic, from the terrain: land cells (500 m) are grouped into "reach groups": land connected by water gaps of at
    /// most Helo.MaxWaterCrossKm (on Ignus the near-island gaps are 2-6 km, the far ones 12 km and more).
    /// A helicopter with no target, no escort duty and no known enemy surface unit in its reach group lands.
    internal static class HeloReach
    {
        private const float Cell = 500f;
        private static int scene = -1, nx, nz;
        private static float gx0, gz0, builtFor = -1f;
        private static int[] group;

        private class Note { public float checkedAt = -100f; }
        private static readonly ConditionalWeakTable<Aircraft, Note> notes = new ConditionalWeakTable<Aircraft, Note>();

        private static void Build()
        {
            int sc = UnityEngine.SceneManagement.SceneManager.GetActiveScene().handle;
            float n = Tune.HeloMaxWaterCrossKm.Value;
            if (sc == scene && group != null && Mathf.Approximately(builtFor, n)) return;
            scene = sc; builtFor = n;
            // extent: every airbase on the map, plus 30 km
            float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
            foreach (Airbase ab in UnityEngine.Object.FindObjectsOfType<Airbase>())
            {
                if (ab == null || ab.center == null) continue;
                Vector3 g = ab.center.position.ToGlobalPosition().AsVector3();
                minX = Mathf.Min(minX, g.x); maxX = Mathf.Max(maxX, g.x); minZ = Mathf.Min(minZ, g.z); maxZ = Mathf.Max(maxZ, g.z);
            }
            if (minX > maxX) { minX = minZ = -60000f; maxX = maxZ = 60000f; }
            gx0 = Mathf.Max(minX - 30000f, -120000f); gz0 = Mathf.Max(minZ - 30000f, -120000f);
            nx = Mathf.CeilToInt((Mathf.Min(maxX + 30000f, 120000f) - gx0) / Cell);
            nz = Mathf.CeilToInt((Mathf.Min(maxZ + 30000f, 120000f) - gz0) / Cell);
            int N = nx * nz;
            bool[] land = new bool[N];
            for (int z = 0; z < nz; z++)
                for (int x = 0; x < nx; x++)
                {
                    Vector3 local = new GlobalPosition(gx0 + (x + 0.5f) * Cell, 0f, gz0 + (z + 0.5f) * Cell).ToLocalPosition();
                    land[z * nx + x] = Geo.Land(local);
                }
            // distance to land (cells, chessboard metric) by breadth-first search
            int[] dist = new int[N];
            var q = new Queue<int>();
            for (int i = 0; i < N; i++) { dist[i] = land[i] ? 0 : int.MaxValue; if (land[i]) q.Enqueue(i); }
            while (q.Count > 0)
            {
                int i = q.Dequeue(), x = i % nx, z = i / nx;
                for (int dz = -1; dz <= 1; dz++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        int a = x + dx, b = z + dz;
                        if (a < 0 || b < 0 || a >= nx || b >= nz) continue;
                        int j = b * nx + a;
                        if (dist[j] > dist[i] + 1) { dist[j] = dist[i] + 1; q.Enqueue(j); }
                    }
            }
            // cells within half the crossing of land are bridged; label connected groups
            int half = Mathf.Max(1, Mathf.CeilToInt(n * 1000f * 0.5f / Cell));
            group = new int[N];
            int next = 0;
            for (int s = 0; s < N; s++)
            {
                if (group[s] != 0 || dist[s] > half) continue;
                group[s] = ++next; q.Enqueue(s);
                while (q.Count > 0)
                {
                    int i = q.Dequeue(), x = i % nx, z = i / nx;
                    for (int dz = -1; dz <= 1; dz++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int a = x + dx, b = z + dz;
                            if (a < 0 || b < 0 || a >= nx || b >= nz) continue;
                            int j = b * nx + a;
                            if (group[j] == 0 && dist[j] <= half) { group[j] = next; q.Enqueue(j); }
                        }
                }
            }
            Plugin.Write($"HELO REACH map: {nx}x{nz} cells of {Cell:F0} m, {next} reach groups (water crossings up to {n:F1} km)");
        }

        private static int GroupAt(Vector3 local)
        {
            Vector3 g = local.ToGlobalPosition().AsVector3();
            int x = Mathf.FloorToInt((g.x - gx0) / Cell), z = Mathf.FloorToInt((g.z - gz0) / Cell);
            if (x < 0 || z < 0 || x >= nx || z >= nz) return 0;
            return group[z * nx + x];
        }

        private static int NearestGroup(Vector3 local, int maxCells)
        {
            Vector3 g = local.ToGlobalPosition().AsVector3();
            int x0 = Mathf.FloorToInt((g.x - gx0) / Cell), z0 = Mathf.FloorToInt((g.z - gz0) / Cell);
            for (int r = 1; r <= maxCells; r++)
                for (int dz = -r; dz <= r; dz++)
                    for (int dx = -r; dx <= r; dx++)
                    {
                        if (Mathf.Abs(dx) != r && Mathf.Abs(dz) != r) continue;
                        int x = x0 + dx, z = z0 + dz;
                        if (x < 0 || z < 0 || x >= nx || z >= nz) continue;
                        int gr = group[z * nx + x];
                        if (gr != 0) return gr;
                    }
            return 0;
        }

        /// Both points in the same reach group (same island or islands a short crossing apart).
        internal static bool SameGroup(Vector3 a, Vector3 b)
        {
            Build();
            int ga = GroupAt(a);
            return ga != 0 && ga == GroupAt(b);
        }

        private static bool CanHitSurface(Aircraft ac)
        {
            foreach (WeaponStation ws in ac.weaponStations)
                if (ws != null && ws.Ammo > 0 && ws.WeaponInfo != null && ws.WeaponInfo.effectiveness.antiSurface > 0f && !Brain.IsScanner(ws.WeaponInfo)) return true;
            return false;
        }

        /// True when this helicopter should go home: nothing it could attack is known within its reach group.
        internal static bool NothingInReach(Aircraft ac, out string why)
        {
            why = null;
            if (!Tune.HeloRtbOn.Value || ac == null || ac.NetworkHQ == null) return false;
            Note note = notes.GetOrCreateValue(ac);
            float now = Time.timeSinceLevelLoad;
            if (now - note.checkedAt < 5f) return false;
            note.checkedAt = now;
            Build();
            int mine = GroupAt(ac.transform.position);
            // 0.8.64 (a Chicane idling at sea): over water, the group of the nearest land within the crossing limit
            if (mine == 0) mine = NearestGroup(ac.transform.position, Mathf.CeilToInt(Tune.HeloMaxWaterCrossKm.Value * 1000f / Cell));
            if (mine == 0) { if (!CanHitSurface(ac)) { why = "nothing left that can hit a ground target"; return true; } why = $"over open sea, no land within {Tune.HeloMaxWaterCrossKm.Value:F0} km"; return true; }
            if (!CanHitSurface(ac)) { why = "nothing left that can hit a ground target"; return true; }
            FactionHQ hq = ac.NetworkHQ;
            float nearest = float.MaxValue; string nearestName = null; Vector3 nearestAt = Vector3.zero;
            foreach (var kv in hq.trackingDatabase)
            {
                if (!kv.Value.TryGetUnit(out Unit u) || u == null || u.disabled || u is Aircraft || u is Missile) continue;
                if (u.NetworkHQ == null || u.NetworkHQ == hq) continue;
                if (!hq.TryGetKnownPosition(u, out GlobalPosition gp)) continue;
                Vector3 p = gp.ToLocalPosition();
                if (GroupAt(p) == mine) return false;
                float d = Geo.FlatDist(p, ac.transform.position);
                if (d < nearest) { nearest = d; nearestName = u.unitName; nearestAt = p; }
            }
            if (nearestName == null) return false; // nothing known yet: armed recon finds out first
            why = $"nearest known enemy {nearestName} is {nearest / 1000f:F1} km away, across {Water.Km(ac.transform.position, nearestAt):F1} km of water, more than the {Tune.HeloMaxWaterCrossKm.Value:F0} km crossing limit";
            return true;
        }

        internal static void GoHome(Aircraft ac, Pilot p, string why)
        {
            if (p == null || p.AIHeloLandingState == null) return;
            Plugin.Decision(ac, $"HELO RTB: no targets within reach ({why}) -> land, free the slot");
            p.SwitchState(p.AIHeloLandingState);
        }
    }
}
