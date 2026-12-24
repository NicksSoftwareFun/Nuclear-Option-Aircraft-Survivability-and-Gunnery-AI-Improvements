using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace AIPilotTuning
{
    /// Fuel use in the plugin's own flight modes.
    /// The plugin modes that fly the aircraft between fights (Reposition to a release point, Egress, Armed Recon, Seek)
    /// all held full throttle, so jets sat in afterburner for whole transit legs. Aircraft also live longer with the
    /// plugin, and several reports had them run dry before they got home. Here: cruise power in transit unless the
    /// aircraft is in danger, full power only where speed buys survival, and our own bingo check on top of the stock one.
    internal static class Fuel
    {
        // the fuel level as a 0-1 fraction, found once by reflection (logged at first use)
        private static bool probed;
        private static MethodInfo levelMethod;
        private static PropertyInfo levelProp;
        private static FieldInfo levelField, capField;

        private static void Probe()
        {
            probed = true;
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Type t = typeof(Aircraft);
            foreach (string n in new[] { "GetFuelLevel", "GetFuelFraction", "GetFuelPercent", "GetFuelRatio" })
            {
                MethodInfo m = t.GetMethod(n, all, null, Type.EmptyTypes, null);
                if (m != null && m.ReturnType == typeof(float)) { levelMethod = m; break; }
            }
            if (levelMethod == null)
                foreach (string n in new[] { "FuelLevel", "fuelLevel", "FuelFraction" })
                {
                    PropertyInfo p = t.GetProperty(n, all);
                    if (p != null && p.PropertyType == typeof(float) && p.GetIndexParameters().Length == 0) { levelProp = p; break; }
                }
            if (levelMethod == null && levelProp == null)
            {
                // a fuel amount and a capacity
                foreach (string n in new[] { "fuelQuantity", "fuelAmount", "fuel", "currentFuel" })
                {
                    FieldInfo f = t.GetField(n, all);
                    if (f != null && f.FieldType == typeof(float)) { levelField = f; break; }
                }
                foreach (string n in new[] { "fuelCapacity", "maxFuel", "fuelMax" })
                {
                    FieldInfo f = t.GetField(n, all);
                    if (f != null && f.FieldType == typeof(float)) { capField = f; break; }
                }
                if (capField == null) levelField = null;
            }
            string found = levelMethod != null ? "Aircraft." + levelMethod.Name + "()" : levelProp != null ? "Aircraft." + levelProp.Name
                : levelField != null ? $"Aircraft.{levelField.Name} / {capField.Name}" : null;
            if (found == null)
            {
                // list what there is, so the right member can be named in the next build
                var names = new System.Collections.Generic.List<string>();
                foreach (MemberInfo m in t.GetMembers(all))
                    if (m.Name.IndexOf("fuel", StringComparison.OrdinalIgnoreCase) >= 0) names.Add(m.MemberType + " " + m.Name);
                Plugin.Write("FUEL: members of Aircraft with fuel in the name: " + (names.Count > 0 ? string.Join(", ", names) : "none"));
            }
            Plugin.Write(found != null ? $"FUEL: fuel level read from {found}" : "FUEL: no fuel level found on Aircraft; transit power rules still apply, own bingo check off");
        }

        /// Fuel left as a 0-1 fraction, or -1 when it can't be read.
        internal static float Level(Aircraft ac)
        {
            if (!probed) Probe();
            try
            {
                float v;
                if (levelMethod != null) v = (float)levelMethod.Invoke(ac, null);
                else if (levelProp != null) v = (float)levelProp.GetValue(ac);
                else if (levelField != null) { float cap = (float)capField.GetValue(ac); if (cap <= 0f) return -1f; v = (float)levelField.GetValue(ac) / cap; }
                else return -1f;
                if (v > 1.5f) v /= 100f; // a percent
                return Mathf.Clamp01(v);
            }
            catch { return -1f; }
        }

        // afterburners light above throttle 0.9 (JetNozzle afterburner throttleStart 0.9 on the stock jets), and
        // the Revoker, Ifrit, FastBomber1 cruise at exactly 0.9: transit on an afterburner jet stays a bit below that
        private static readonly Type nozzleType = HarmonyLib.AccessTools.TypeByName("JetNozzle");
        private static readonly FieldInfo abField = nozzleType != null ? HarmonyLib.AccessTools.Field(nozzleType, "afterburners") : null;
        private static readonly ConditionalWeakTable<Aircraft, object> abCache = new ConditionalWeakTable<Aircraft, object>();

        internal static bool HasAfterburner(Aircraft ac)
        {
            if (nozzleType == null || abField == null || ac == null) return false;
            object v = abCache.GetValue(ac, a =>
            {
                try
                {
                    foreach (Component c in a.GetComponentsInChildren(nozzleType, true))
                        if (abField.GetValue(c) is Array arr && arr.Length > 0) return (object)true;
                }
                catch { }
                return (object)false;
            });
            return (bool)v;
        }

        // per-aircraft burn rate in transit (fraction per second at cruise power), learned in flight
        private class Burn { public float lastLevel = -1f, lastAt, rate; public int samples; }
        private static readonly ConditionalWeakTable<Aircraft, Burn> burns = new ConditionalWeakTable<Aircraft, Burn>();

        /// Call once a second with the throttle we hold. Cruise-power samples only, smoothed.
        internal static void Sample(Aircraft ac, float throttle, float cruise, float now)
        {
            float lv = Level(ac);
            if (lv < 0f) return;
            Burn b = burns.GetValue(ac, k => new Burn());
            if (b.lastLevel >= 0f && now > b.lastAt && now - b.lastAt < 5f && throttle <= cruise + 0.01f)
            {
                float r = (b.lastLevel - lv) / (now - b.lastAt);
                if (r >= 0f && r < 0.01f)
                {
                    b.rate = b.samples == 0 ? r : Mathf.Lerp(b.rate, r, 0.05f);
                    b.samples++;
                }
            }
            b.lastLevel = lv; b.lastAt = now;
        }

        /// Seconds of cruise flight the fuel left will buy, or -1 if not known yet (needs 30 s of cruise samples).
        internal static float CruiseSecondsLeft(Aircraft ac)
        {
            float lv = Level(ac);
            if (lv < 0f || !burns.TryGetValue(ac, out Burn b) || b.samples < 30 || b.rate <= 1e-6f) return -1f;
            return lv / b.rate;
        }
    }

    internal partial class Brain
    {
        private float fuelLog = -100f;
        private bool fuelJoker; private float fuelStart = -1f, bingoAt = -1000f;
        internal bool FuelJoker => fuelJoker && Tune.FuelOn.Value;

        /// Danger right now: a missile on us, inside a known air defence ring that can see us, or a fighter within reach.
        private bool PowerNeeded()
        {
            if (F.missileAlerts(s) != null && F.missileAlerts(s).Count > 0) return true;
            if (InEnvelope(Me, 1.1f) != null) return true;
            foreach (Threat t in Threats)
                if (t.fighter && Geo.FlatDist(t.pos, Me) < t.range * 1.3f) return true;
            return false;
        }

        /// Throttle for the plugin's transit modes. Full power when in danger or when the mode asks for a dash,
        /// cruise power otherwise.
        private float powerAt = -100f; private bool powerNeeded;
        private float TransitThrottle(bool dash, string modeName)
        {
            float cruise = CruisePower();
            if (!Tune.FuelOn.Value) return 1f;
            // the mode code sets the throttle every frame; the threat check (terrain line of sight to every known SAM)
            // runs at most once a second per aircraft (0.9.1 lag report)
            if (Now - powerAt > 1f || Now < powerAt) { powerAt = Now; powerNeeded = PowerNeeded(); }
            bool full = dash || powerNeeded;
            float th = full ? 1f : cruise;
            if (Now - fuelLog > 30f)
            {
                fuelLog = Now;
                float lv = Fuel.Level(ac);
                Plugin.Decision(ac, $"POWER: {modeName} at {(full ? "full power" : $"cruise power {cruise:F2}")}{(lv >= 0f ? $", fuel {lv * 100f:F0}%" : "")}{(full && !dash ? " (threat near)" : "")}");
            }
            return th;
        }

        private float CruisePower()
        {
            float set = Tune.FuelTransitThrottle.Value;
            float c = set > 0f ? set : (P != null ? P.cruiseThrottle : 0.8f);
            if (set <= 0f && Fuel.HasAfterburner(ac)) c = Mathf.Min(c, Tune.FuelDryCap.Value);
            return Mathf.Clamp(c, 0.3f, 1f);
        }

        /// Once a second in every plugin mode. Joker: no more hunts or recon, finish the current job and go home.
        /// Bingo: fuel left at cruise covers the way home (routed around air defence, x RouteFactor) only with the
        /// reserve -> go home now. The stock fuel check still runs as well.
        private bool FuelTick()
        {
            ControlInputs ci = F.controlInputs(s);
            Fuel.Sample(ac, ci != null ? ci.throttle : 1f, CruisePower(), Now);
            if (!Tune.FuelOn.Value) return false;
            float lv = Fuel.Level(ac);
            if (lv <= 0f) return false; // GetFuelLevel gives 0 for an aircraft with no fuel tanks
            // Crickets spawn with ~30 % fuel, so the 30 % joker
            // fired at take-off and the whole sortie ran under "finish this job and head home". Joker is now 30 % or half
            // of the fuel we started with, whichever is lower (the bingo check still covers the way home).
            if (fuelStart < 0f) fuelStart = lv;
            if (!fuelJoker && lv < Mathf.Min(Tune.FuelJoker.Value, fuelStart * 0.5f))
            {
                fuelJoker = true;
                Plugin.Decision(ac, $"FUEL JOKER: {lv * 100f:F0}% left -> no more hunts or armed recon, finish this job and head home");
            }
            if (mode == TMode.Home) return false;
            Airbase ab = F.nearestAirbase(s);
            if (ab == null) return false;
            float left = Fuel.CruiseSecondsLeft(ac);
            if (left < 0f) return false;
            float dist = Geo.FlatDist(ab.center.position, Me) * Tune.FuelRouteFactor.Value;
            float v = Mathf.Max(ac.speed, P != null ? P.takeoffSpeed * 2f : 100f);
            float need = dist / v * (1f + Tune.FuelReserve.Value) + 120f; // + two minutes for the pattern
            if (left < need)
            {
                // Cricket #1445 logged bingo 9 times: evading a missile brings it back into combat each time.
                // Say it once; afterwards just send it home again.
                if (Now - bingoAt > 60f) Plugin.Decision(ac, $"FUEL BINGO: {lv * 100f:F0}% left, about {left / 60f:F0} min at cruise, home is {dist / 1000f:F0} km ({need / 60f:F0} min with reserve) -> return to base now");
                bingoAt = Now;
                SetMode(TMode.None, null);
                F.ToLanding(s);
                return true;
            }
            return false;
        }
    }
}
