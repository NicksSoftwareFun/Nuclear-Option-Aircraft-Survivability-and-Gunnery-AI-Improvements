using System;
using UnityEngine;

namespace AIPilotTuning
{
    /// Overnight audit: one TRACK line every 10 s per AI aircraft (tuned and stock), logging only.
    internal static class Track
    {
        private static float next;

        internal static void Update()
        {
            if (!Tune.TrackLog.Value || Time.time < next) return;
            next = Time.time + 10f;
            if (!Plugin.IsHost) return;
            foreach (Unit u in UnitRegistry.allUnits)
            {
                try
                {
                    Aircraft a = u as Aircraft;
                    if (a == null || a.disabled) continue;
                    Pilot p = a.pilots != null && a.pilots.Length > 0 ? a.pilots[0] : null;
                    if (a.Player != null || p == null || p.currentState == null) continue;
                    PilotBaseState st = p.currentState as PilotBaseState;
                    string mode = "-";
                    Unit t = null;
                    if (st is AIPilotCombatModes cm) { Brain b = Brain.Of(a); if (b != null) mode = b.mode.ToString(); t = F.currentTarget(cm); }
                    else if (st is AIHeloCombatState hs) { HeloBrain hb = HeloBrain.Of(a); if (hb != null) mode = hb.mode.ToString(); t = H.currentTarget(hs); }
                    Vector3 me = a.transform.position;
                    string tgt = t != null ? $"{t.unitName} {Geo.FlatDist(t.transform.position, me) / 1000f:F1} km" : "-";
                    string goal = "-";
                    if (st != null) { Vector3 g = H.destination(st).ToLocalPosition(); if (g.sqrMagnitude > 1f) goal = $"{Geo.FlatDist(g, me) / 1000f:F1} km"; }
                    int a2g = 0;
                    foreach (WeaponStation ws in a.weaponStations)
                        if (ws?.WeaponInfo != null && !ws.WeaponInfo.gun && !ws.Cargo && !ws.WeaponInfo.cargo && !ws.WeaponInfo.troops && !ws.WeaponInfo.jammer
                            && !IsAirToAir(ws.WeaponInfo)) a2g += ws.Ammo;
                    float alt = me.ToGlobalPosition().AsVector3().y;
                    bool water = alt - a.radarAlt < 1f;
                    Plugin.Write($"TRACK [{a.unitName} #{a.persistentID} (Tacview {a.persistentID.Id:X}) {(Plugin.Active(a) ? "tuned" : "STOCK")}] mode {mode}, state {p.currentState.GetType().Name}, target {tgt}, goal {goal}, A2G {a2g}, fuel {Fuel.Level(a) * 100f:F0}%, alt {alt:F0} m, water {(water ? "y" : "n")}");
                }
                catch (Exception) { }
            }
        }

        private static bool IsAirToAir(WeaponInfo w)
        {
            string n = w.weaponName ?? "";
            return n.StartsWith("AAM") || n.Contains("Scythe") || n.Contains("Scimitar");
        }
    }
}
