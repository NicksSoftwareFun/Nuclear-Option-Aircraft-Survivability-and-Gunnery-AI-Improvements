using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using BepInEx.Configuration;
using UnityEngine;

namespace AIPilotTuning
{
    /// In-game window showing the AI decisions of the aircraft the camera is following.
    internal static class Window
    {
        internal static ConfigEntry<bool> Show;
        internal static ConfigEntry<KeyboardShortcut> Key;
        internal static ConfigEntry<int> Lines;

        private class Buf { public readonly LinkedList<string> lines = new LinkedList<string>(); }
        private static readonly ConditionalWeakTable<Unit, Buf> bufs = new ConditionalWeakTable<Unit, Buf>();

        private static Rect rect = new Rect(20f, 120f, 620f, 330f);
        private static Vector2 scroll;
        private static GUIStyle text, head, killText;

        internal static void Bind(ConfigFile cfg)
        {
            Show = cfg.Bind("Window", "ShowLogWindow", !Plugin.ReleaseBuild, "Show the AI log window for the aircraft you are spectating.");
            Key = cfg.Bind("Window", "ToggleKey", new KeyboardShortcut(KeyCode.F8), "Key that shows or hides the AI log window.");
            Lines = cfg.Bind("Window", "Lines", 40, "Decision lines kept per aircraft.");
        }

        internal static void Add(Unit who, string line)
        {
            if (who == null) return;
            Buf b = bufs.GetOrCreateValue(who);
            b.lines.AddLast($"{Time.timeSinceLevelLoad,6:F1}  {line}");
            while (b.lines.Count > Mathf.Max(Lines.Value, 5)) b.lines.RemoveFirst();
            scroll.y = float.MaxValue;
        }

        internal static void Update()
        {
            if (Key.Value.IsDown()) Show.Value = !Show.Value;
        }

        private static Aircraft Followed()
        {
            try
            {
                CameraStateManager cam = SceneSingleton<CameraStateManager>.i;
                if (cam == null || !(cam.followingUnit is Aircraft a) || a.disabled) return null;
                if (GameManager.GetLocalAircraft(out Aircraft local) && local == a) return null;
                return a;
            }
            catch { return null; }
        }

        internal static void Draw()
        {
            if (!Show.Value) return;
            Aircraft a = Followed();
            if (a == null) return;
            if (text == null)
            {
                text = new GUIStyle(GUI.skin.label) { fontSize = 12, wordWrap = true, richText = false };
                text.normal.textColor = new Color(0.85f, 0.95f, 0.85f);
                head = new GUIStyle(GUI.skin.label) { fontSize = 13, fontStyle = FontStyle.Bold, wordWrap = true };
                head.normal.textColor = Color.white;
                killText = new GUIStyle(text);
                killText.normal.textColor = new Color(1f, 0.85f, 0.45f);
            }
            rect = GUI.Window(0x4A1B7, rect, id => Contents(a), $"AI log: {a.unitName} #{a.persistentID} (Tacview {a.persistentID.Id:X}, {(Plugin.Active(a) ? "tuned" : "STOCK")}, skill {a.skill:0.0#})  [{Key.Value} hides]");
        }

        private static void Contents(Aircraft a)
        {
            try
            {
                GUILayout.Label(Header(a), head);
                var kills = Kills.Of(a);
                GUILayout.Label($"Kills: {(kills != null ? kills.Count : 0)}", head);
                if (kills != null)
                    for (int i = kills.Count - 1; i >= 0 && i >= kills.Count - 8; i--)
                        GUILayout.Label($"  {Kills.Clock(kills[i].time)}  {kills[i].target}  {kills[i].weapon}", killText);
                scroll = GUILayout.BeginScrollView(scroll, GUILayout.ExpandHeight(true));
                if (bufs.TryGetValue(a, out Buf b))
                    foreach (string l in b.lines) GUILayout.Label(l, text);
                else
                    GUILayout.Label("No decisions logged yet for this aircraft.", text);
                GUILayout.EndScrollView();
            }
            catch (Exception e) { GUILayout.Label("window error: " + e.Message); }
            GUI.DragWindow(new Rect(0f, 0f, 10000f, 22f));
        }

        private static string Header(Aircraft a)
        {
            var parts = new List<string>();
            Pilot p = a.pilots != null && a.pilots.Length > 0 ? a.pilots[0] : null;
            if (p?.currentState is AIPilotCombatModes s)
            {
                Brain b = Brain.Get(s);
                parts.Add(b != null ? b.Status() : F.ModeName(F.Mode(s)));
                if (b?.node != null && Plugin.Active(a)) parts.Add(b.node.Label);
                int ev = F.Evade(s);
                List<Missile> m = F.missileAlerts(s);
                if (m != null && m.Count > 0 && m[0] != null)
                    parts.Add($"{m.Count} missile{(m.Count > 1 ? "s" : "")} inbound, nearest {Vector3.Distance(m[0].transform.position, a.transform.position) / 1000f:F1} km, {(ev == F.EvadeIR ? "IR evasion" : ev == F.EvadeRadar ? "radar evasion" : "not reacting yet")}");
            }
            else if (p?.currentState is AIHeloCombatState hs)
            {
                HeloBrain hb = HeloBrain.Get(hs);
                parts.Add(H.Name(H.Mode(hs)) + (hb.mode != HMode.None ? " / " + hb.mode : ""));
                if (hb.node != null && Plugin.Active(a)) parts.Add(hb.node.Label);
                Unit t = H.currentTarget(hs);
                if (t != null) parts.Add($"target {t.unitName} {H.targetDist(hs) / 1000f:F1} km{(H.lineOfSight(hs) ? ", in sight" : ", masked")}");
                if (H.reactingToMissiles(hs) != null) parts.Add("evading a missile");
            }
            else if (p?.currentState is AIHeloTransportState || p?.currentState is AIPilotTransportState)
            {
                parts.Add(p.currentState.stateDisplayName);
                string st = LogiBrain.Get(p.currentState).status;
                if (!string.IsNullOrEmpty(st) && Plugin.Active(a)) parts.Add(st);
            }
            else if (p?.currentState != null) parts.Add(p.currentState.GetType().Name.Replace("AIPilot", "").Replace("State", ""));
            PowerSupply ps = a.GetPowerSupply();
            parts.Add($"{a.speed * 3.6f:F0} km/h, {a.radarAlt:F0} m AGL, power {(ps != null ? ps.GetCharge() * 100f : 0f):F0}%{(Fuel.Level(a) >= 0f ? $", fuel {Fuel.Level(a) * 100f:F0}%" : "")}{(a.countermeasureTrigger ? ", COUNTERMEASURES" : "")}");
            return string.Join("\n", parts);
        }
    }
}
