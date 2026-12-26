using System;
using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using NuclearOption.Networking;
using UnityEngine;

namespace AIPilotTuning
{
    [BepInPlugin(Guid, Name, Version)]
    public class Plugin : BaseUnityPlugin
    {
        public const string Guid = "nick.nuclearoption.aipilottuning";
        public const string Name = "Aircraft Survivability and Gunnery AI Improvements";
        public const string Version = "1.0.0";

        internal static ManualLogSource Log;
        internal static ConfigEntry<bool> Enabled;
        internal static ConfigEntry<bool> LogDecisions;
        internal static ConfigEntry<bool> LogStock;
        // Release builds default to a lean log; test builds keep everything (the test tools read BepInEx\LogOutput.log).
        internal const bool ReleaseBuild = true;
        internal static ConfigEntry<bool> Verbose, CopyToBepInEx;
        internal static ConfigEntry<float> MaxLogMB;
        private static long logBytes = -1;
        // High-volume lines kept out of the log unless [Logging] Verbose is on.
        private static readonly string[] Noisy = { "BANK", "POWER:", "PUSH TARGET skipped", "JAM SWAP:", "PLAN skipped", "LAYER:", "COVER:",
            "New threat", "RADAR WARNING", "AAM LOAD", "AAM HOME", "OPPORTUNITY AAM TURN", "Mode: ", "Missile threat over", "Lock ",
            "Threat ", "WATER:", "GROUND:" };
        // 0.8.36 push-shoot-leave ("push inside for a shot, ecm, and then leave")
        internal static ConfigEntry<float> PushBudget0, PushBudget1, PushBudget2, PushShortFactor, PushCooldown, PushMinEcmCharge, ShootFirstSeconds, ShootFirstMissileKm;
        internal static ConfigEntry<bool> PreLaunchEcmPulse;

        private static string logFile;

        private void Awake()
        {
            Log = Logger;
            Enabled = Config.Bind("General", "Enabled", true,
                "Master switch, also in Settings > Gameplay as \"Improved AI pilots\". Off = every aircraft flies the stock AI. " +
                "Aircraft whose mission name contains \"vanilla\" always fly the stock AI.");
            Tune.Bind(Config);
            LogDecisions = Config.Bind("General", "LogDecisions", true, "Write AI decisions to BepInEx\\AIPilotTuning.log.");
            LogStock = Config.Bind("General", "LogStockAircraft", !ReleaseBuild, "Also log what stock-AI aircraft do (missile warnings, evasion, countermeasures, mode changes). Needs [Logging] Verbose.");
            Verbose = Config.Bind("Logging", "Verbose", !ReleaseBuild, "Full log: every decision line, stock aircraft and the high-volume lines (bank, power, threat and mode changes, detections). Off: the main decisions only, for bug reports.");
            CopyToBepInEx = Config.Bind("Logging", "CopyToBepInExLog", !ReleaseBuild, "Also copy every plugin line into BepInEx\\LogOutput.log. Off: only warnings and errors go there.");
            MaxLogMB = Config.Bind("Logging", "MaxLogMB", 5f, "AIPilotTuning.log is renamed to AIPilotTuning.old.log (replacing the previous one) when it grows past this size.");
            PushBudget0 = Config.Bind("Push", "BudgetSkill0", 15f, "Seconds inside a SAM ring (that can see us) allowed to reach a shot, at skill 0.");
            PushBudget1 = Config.Bind("Push", "BudgetSkill1", 25f, "Same at skill 1.");
            PushBudget2 = Config.Bind("Push", "BudgetSkill2", 35f, "Same at skill 2 (and above).");
            PushShortFactor = Config.Bind("Push", "ShortRangeFactor", 0.5f, "Budget multiplier against short-range SAMs (15 km or less).");
            PushCooldown = Config.Bind("Push", "CooldownSeconds", 120f, "At most one committed run per SAM in this many seconds.");
            PushMinEcmCharge = Config.Bind("Push", "MinEcmCharge", 0.4f, "No committed run against a radar SAM below this ECM charge (0-1): the notch needs it.");
            ShootFirstSeconds = Config.Bind("Push", "ShootFirstSeconds", 5f, "Missile launched at us during a push: still take the shot if it is this close...");
            ShootFirstMissileKm = Config.Bind("Push", "ShootFirstMissileKm", 6f, "...and the incoming missile is farther than this.");
            PreLaunchEcmPulse = Config.Bind("Push", "PreLaunchEcmPulse", false, "Old pulse ECM against a radar tracking us before any launch. Off: ECM is defensive only, used while notching an inbound missile.");
            Window.Bind(Config);
            logFile = Path.Combine(Paths.BepInExRootPath, "AIPilotTuning.log");
            new Harmony(Guid).PatchAll(typeof(Plugin).Assembly);
            Write($"===== {Name} {Version} (dll md5 {BuildMd5()}) loaded (improved AI pilots {(Enabled.Value ? "ON" : "OFF")}) =====");
            UnityEngine.SceneManagement.SceneManager.sceneLoaded += OnSceneLoaded;
        }

        private static void OnSceneLoaded(UnityEngine.SceneManagement.Scene sc, UnityEngine.SceneManagement.LoadSceneMode mode)
        {
            Memory.ClearScene();
            Write($"=== scene {sc.name} loaded ===");
        }

        /// Leaves nothing behind when a newer build replaces this one in a running game.
        private void OnDestroy()
        {
            UnityEngine.SceneManagement.SceneManager.sceneLoaded -= OnSceneLoaded;
            new Harmony(Guid).UnpatchSelf();
        }

        private void Update() { Window.Update(); Gunner.Update(); LaserDefence.Update(); Timing.Update(); Gear.Update(); Track.Update(); Detect.Update(); }

        private void OnGUI() => Window.Draw();

        /// Tuned behaviour runs only on the machine that simulates the AI (the host or single player).
        internal static bool IsHost
        {
            get
            {
                try { return NetworkManagerNuclearOption.i != null && NetworkManagerNuclearOption.i.Server.Active; }
                catch { return true; }
            }
        }

        /// True when this aircraft flies the improved AI.
        internal static bool Active(Unit u)
        {
            if (!Enabled.Value || u == null || !IsHost) return false;
            string n = !string.IsNullOrEmpty(u.MapUniqueName) ? u.MapUniqueName : u.UniqueName;
            return n == null || n.IndexOf("vanilla", StringComparison.OrdinalIgnoreCase) < 0;
        }

        internal static void Decision(Unit who, string text)
        {
            if (!LogDecisions.Value) return;
            bool tuned = Active(who);
            if (who != null && !tuned && (!LogStock.Value || !Verbose.Value)) return;
            if (!Verbose.Value && IsNoisy(text)) return;
            string skill = who is Aircraft a ? $" s{a.skill:0.0#}" : "";
            Window.Add(who, text);
            string side = who != null && who.NetworkHQ != null && who.NetworkHQ.faction != null ? who.NetworkHQ.faction.factionName + " " : "";
            Write($"[{side}{(who != null ? who.unitName + " #" + who.persistentID : "?")}{(who == null ? "" : tuned ? " tuned" : " STOCK")}{skill}] {text}");
        }

        private static bool IsNoisy(string text)
        {
            foreach (string n in Noisy) if (text.StartsWith(n, StringComparison.Ordinal)) return true;
            return false;
        }

        internal static void Write(string line)
        {
            try
            {
                if (CopyToBepInEx == null || CopyToBepInEx.Value) Log?.LogInfo(line);
                string s = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} t={Time.timeSinceLevelLoad,6:F1} {line}{Environment.NewLine}";
                if (logBytes < 0) logBytes = File.Exists(logFile) ? new FileInfo(logFile).Length : 0;
                float cap = MaxLogMB != null ? MaxLogMB.Value : 5f;
                if (cap > 0f && logBytes > cap * 1048576f)
                {
                    string old = Path.Combine(Path.GetDirectoryName(logFile), "AIPilotTuning.old.log");
                    if (File.Exists(old)) File.Delete(old);
                    File.Move(logFile, old);
                    logBytes = 0;
                }
                File.AppendAllText(logFile, s);
                logBytes += s.Length;
            }
            catch (Exception) { }
        }

        internal static void Warn(string where, Exception e)
        {
            Log?.LogWarning($"{where}: {e.GetType().Name}: {e.Message}");
        }

        private static string BuildMd5()
        {
            try
            {
                using (var md5 = System.Security.Cryptography.MD5.Create())
                using (var f = System.IO.File.OpenRead(typeof(Plugin).Assembly.Location))
                    return BitConverter.ToString(md5.ComputeHash(f)).Replace("-", "").ToLowerInvariant().Substring(0, 8);
            }
            catch { return "?"; }
        }
    }

    // Settings > Gameplay: "Improved AI pilots" checkbox, a copy of the hit-markers row, saved in the plugin config.
    [HarmonyPatch(typeof(GameplayMenu), "Start")]
    internal static class GameplayMenu_Start
    {
        private const string Label = "Improved AI pilots (AI Pilot Tuning; off = vanilla AI)";

        private static void Postfix(GameplayMenu __instance, UnityEngine.UI.Toggle ___hitMarkersToggle)
        {
            try
            {
                if (___hitMarkersToggle == null) return;
                Transform row = ___hitMarkersToggle.transform;
                while (row.parent != null && row.parent.GetComponent<UnityEngine.UI.LayoutGroup>() == null && row.parent != __instance.transform)
                    row = row.parent;
                if (row.parent == null || row.parent.Find("AIPilotTuningRow") != null) return;
                GameObject clone = UnityEngine.Object.Instantiate(row.gameObject, row.parent);
                clone.name = "AIPilotTuningRow";
                clone.transform.SetSiblingIndex(row.GetSiblingIndex() + 1);
                foreach (Component c in clone.GetComponentsInChildren<Component>(true))
                    if (c != null && c.GetType().Name.IndexOf("Locali", StringComparison.OrdinalIgnoreCase) >= 0)
                        UnityEngine.Object.DestroyImmediate(c);
                var toggle = clone.GetComponentInChildren<UnityEngine.UI.Toggle>(true);
                if (toggle == null) { UnityEngine.Object.Destroy(clone); return; }
                foreach (Component c in clone.GetComponentsInChildren<Component>(true))
                {
                    if (c == null || (c.transform.IsChildOf(toggle.transform) && c.transform != clone.transform)) continue;
                    PropertyInfo text = c.GetType().GetProperty("text", typeof(string));
                    if (text == null || !text.CanWrite || c is UnityEngine.UI.InputField) continue;
                    text.SetValue(c, Label, null);
                    break;
                }
                toggle.onValueChanged = new UnityEngine.UI.Toggle.ToggleEvent();
                toggle.SetIsOnWithoutNotify(Plugin.Enabled.Value);
                toggle.onValueChanged.AddListener(on =>
                {
                    Plugin.Enabled.Value = on;
                    Plugin.Write("Improved AI pilots " + (on ? "ON" : "OFF (stock AI)"));
                });
            }
            catch (Exception e) { Plugin.Warn("Gameplay menu toggle", e); }
        }
    }
}
