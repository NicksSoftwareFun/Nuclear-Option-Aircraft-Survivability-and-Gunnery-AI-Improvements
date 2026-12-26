using System;
using System.Collections.Generic;
using UnityEngine;

namespace AIPilotTuning
{
    /// log unit detections, so a push that finds many ground targets before it dies gets credit,
    /// and so armed reconnaissance can be checked (does it find anything?). Logging only, no behaviour change.
    ///
    /// The game's code on this PC has only method stubs, so this does not hook the moment a side learns of a unit. Every
    /// 3 s it reads each side's tracking database and logs every enemy unit that is new in it, with the nearest friendly
    /// unit as the likely spotter (an Eyeball or other scout missile is credited to the aircraft that launched it), its
    /// distance, and whether that aircraft was on armed reconnaissance. Units known when the side first appears are
    /// counted once, not logged. A unit that leaves the database gets a LOST line. When a spotting aircraft is gone, one
    /// DETECT SUMMARY line gives its total.
    internal static class Detect
    {
        private class Tally { public string name; public int found, recon, scout, air; }
        private static float next;
        private static readonly Dictionary<FactionHQ, HashSet<ulong>> known = new Dictionary<FactionHQ, HashSet<ulong>>();
        private static readonly Dictionary<Unit, Tally> tally = new Dictionary<Unit, Tally>();
        private static readonly List<Unit> friends = new List<Unit>();
        private static int sceneId = -1;

        internal static void Update()
        {
            if (!Tune.DetectLog.Value || Time.time < next) return;
            next = Time.time + 3f;
            if (!Plugin.IsHost) return;
            try { Scan(); } catch (Exception e) { Plugin.Write("detect: " + e.GetType().Name + ": " + e.Message); }
        }

        private static void Scan()
        {
            int sid = UnityEngine.SceneManagement.SceneManager.GetActiveScene().handle;
            if (sid != sceneId) { sceneId = sid; known.Clear(); tally.Clear(); }
            var hqs = new HashSet<FactionHQ>();
            foreach (Unit u in UnitRegistry.allUnits) if (u != null && u.NetworkHQ != null) hqs.Add(u.NetworkHQ);
            foreach (FactionHQ hq in hqs)
            {
                if (hq.trackingDatabase == null) continue;
                string side = hq.faction != null ? hq.faction.factionName : "?";
                bool first = !known.TryGetValue(hq, out HashSet<ulong> seen);
                if (first) known[hq] = seen = new HashSet<ulong>();
                var now = new HashSet<ulong>();
                int startCount = 0;
                foreach (var kv in hq.trackingDatabase)
                {
                    ulong id = Convert.ToUInt64(kv.Value.id.Id);
                    now.Add(id);
                    if (seen.Contains(id)) continue;
                    seen.Add(id);
                    if (!kv.Value.TryGetUnit(out Unit u) || u == null || u.NetworkHQ == hq || u is Missile) continue;   // 0.9.7: enemy missiles are not units found (suite 23 counted IRM-S2s)
                    if (first) { startCount++; continue; }
                    Report(hq, side, u, kv.Value.lastKnownPosition.ToLocalPosition());
                }
                if (first) Plugin.Write($"DETECT START [{side}] knows {startCount} enemy units at the start");
                if (!first)
                {
                    var gone = new List<ulong>();
                    foreach (ulong id in seen) if (!now.Contains(id)) gone.Add(id);
                    foreach (ulong id in gone) { seen.Remove(id); Plugin.Write($"DETECT LOST [{side}] track of Tacview {id:X} dropped"); }
                }
            }
            var done = new List<Unit>();
            foreach (var kv in tally) if (kv.Key == null || kv.Key.disabled) done.Add(kv.Key);
            foreach (Unit k in done)
            {
                Tally t = tally[k];
                Plugin.Write($"DETECT SUMMARY [{t.name}] found {t.found} enemy units ({t.recon} on armed recon, {t.scout} by its scout missiles, {t.air} aircraft)");
                tally.Remove(k);
            }
        }

        private static void Report(FactionHQ hq, string side, Unit u, Vector3 pos)
        {
            Unit best = null; float bd = 30000f;
            foreach (Unit f in UnitRegistry.allUnits)
            {
                if (f == null || f.disabled || f.NetworkHQ != hq || f is Building) continue;
                float d = Vector3.Distance(f.transform.position, pos);
                if (d < bd) { bd = d; best = f; }
            }
            string what = $"{u.unitName} #{u.persistentID} (Tacview {u.persistentID.Id:X})";
            if (best == null) { Plugin.Write($"DETECT [{side}] found {what}, no friendly unit within 30 km (data link or intel)"); return; }
            bool scout = false;
            Unit credit = best;
            if (best is Missile m && m.owner != null) { scout = true; credit = m.owner; }
            bool recon = false; string mode = "";
            if (credit is Aircraft a) { Brain b = Brain.Of(a); if (b != null) { mode = b.mode.ToString(); recon = mode == "Recon"; } }
            string by = $"{credit.unitName} #{credit.persistentID} (Tacview {credit.persistentID.Id:X})";
            Plugin.Write($"DETECT [{side}] found {what} at {bd / 1000f:F1} km from {by}{(scout ? $" via its {best.unitName}" : "")}{(mode != "" ? $", mode {mode}" : "")}{(recon ? ", ARMED RECON" : "")}");
            if (credit is Aircraft)
            {
                if (!tally.TryGetValue(credit, out Tally t)) tally[credit] = t = new Tally { name = by };
                t.found++; if (recon) t.recon++; if (scout) t.scout++; if (u is Aircraft) t.air++;
            }
        }
    }
}
