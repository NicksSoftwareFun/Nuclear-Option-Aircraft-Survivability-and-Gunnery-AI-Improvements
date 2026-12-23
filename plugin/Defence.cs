using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace AIPilotTuning
{
    /// Countermeasure stations of one aircraft (stock picks the first station alphabetically for a seeker type,
    /// which can leave a radar jammer unused next to chaff on modded aircraft).
    internal class CmStations
    {
        public int ecm = -1, chaff = -1, flares = -1;
        public RadarJammer jammer;
        public float checkedAt = -100f;

        private static readonly FieldInfo stationsField = AccessTools.Field(typeof(CountermeasureManager), "countermeasureStations");
        private static MethodInfo firstCm;
        private static readonly ConditionalWeakTable<Aircraft, CmStations> table = new ConditionalWeakTable<Aircraft, CmStations>();

        internal static CmStations Of(Aircraft ac)
        {
            CmStations c = table.GetOrCreateValue(ac);
            float now = Time.timeSinceLevelLoad;
            if (now - c.checkedAt < 10f && now >= c.checkedAt) return c;
            c.checkedAt = now;
            c.ecm = c.chaff = c.flares = -1;
            c.jammer = null;
            try
            {
                if (stationsField.GetValue(ac.countermeasureManager) is IList list)
                {
                    for (int i = 0; i < list.Count && i < 255; i++)
                    {
                        object st = list[i];
                        if (st == null) continue;
                        if (firstCm == null) firstCm = AccessTools.Method(st.GetType(), "GetFirstCountermeasure");
                        Countermeasure cm = firstCm.Invoke(st, null) as Countermeasure;
                        if (cm is RadarJammer rj && c.ecm < 0) { c.ecm = i; c.jammer = rj; }
                        else if (cm is ChaffEjector && c.chaff < 0) c.chaff = i;
                        else if (cm is FlareEjector && c.flares < 0) c.flares = i;
                    }
                }
            }
            catch (Exception e) { Plugin.Warn("countermeasure stations", e); }
            return c;
        }
    }

    internal static class Defence
    {
        private static readonly Dictionary<WeaponInfo, ARHSeeker> arhCache = new Dictionary<WeaponInfo, ARHSeeker>();

        /// Radar parameters of whatever guides this missile: the launcher's radar for semi-active missiles,
        /// the missile's own seeker for active ones. Weapon data, like knowing the enemy's missile type.
        internal static bool GuidanceParams(Missile m, out RadarParams rp)
        {
            rp = default;
            if (m == null) return false;
            if (m.GetSeekerType() == "SARH")
            {
                if (m.radar is Radar r) { rp = r.RadarParameters; return true; }
                return false;
            }
            if (m.GetSeekerType() == "ARH")
            {
                ARHSeeker s = m.GetComponentInChildren<ARHSeeker>(true);
                if (s == null) return false;
                rp = s.GetRadarParams();
                return true;
            }
            return false;
        }

        /// Same formula as RadarParams.GetSignalStrength (clutter from our own height above ground).
        internal static float Signal(RadarParams rp, float dist, float radial, Aircraft ac, float ecm)
        {
            float a = rp.maxRange / Mathf.Max(dist, 1f) * Mathf.Pow(Mathf.Max(ac.RCS, 0.0001f), 0.25f);
            a = Mathf.Min(a, rp.maxSignal);
            float alt = Mathf.Max(ac.radarAlt, 1f);
            a -= ac.maxRadius * ac.maxRadius * 2f / (alt * alt) * rp.clutterFactor;
            if (a <= rp.minSignal) return a;
            float s = Mathf.Lerp(a, rp.maxSignal, 0.5f) * (1f + Mathf.Min(radial, 150f) * rp.dopplerFactor);
            return s - ecm;
        }

        /// A radar missile that loses its lock keeps flying to where our last known speed and heading would take us, and its
        /// proximity fuse still works. So break out of that path: up when low, down when high. A vertical move leaves the
        /// speed toward the guiding radar at zero, so the lock stays broken.
        internal static bool Jink(AIPilotCombatModes s, Aircraft ac, Brain b, Vector3 beam, ref GlobalPosition dest)
        {
            if (ac.radarAlt > 350f) return false; // already diving for the deck
            if (Time.timeSinceLevelLoad - b.jinkStart > 6f)
            {
                b.jinkStart = Time.timeSinceLevelLoad;
                Plugin.Decision(ac, "JINK: lock breaking, pull up out of the path the missile is coasting along");
            }
            if (Time.timeSinceLevelLoad - b.jinkStart > 4f) return false;
            F.followTerrain(s) = false;
            F.aimEffort(s) = 1f;
            dest = (ac.transform.position + (beam + Vector3.up * 0.5f) * 1000f).ToGlobalPosition();
            return true;
        }

        internal static void ApplyCm(Aircraft ac, bool on, int index)
        {
            byte? idx = index >= 0 ? (byte?)(byte)index : ac.countermeasureManager.activeIndex;
            if (ac.countermeasureTrigger == on && (!on || ac.countermeasureManager.activeIndex == idx)) return;
            ac.Countermeasures(on, idx);
        }
    }

    // ---------------------------------------------------------------- tuned radar-missile evasion (replaces stock EvadeModeRadar)
    // Stock: beam the missile's guidance source, go to 10 m, ECM/chaff when impact < 8 s and within 20 deg of the beam.
    // In the game's radar formula a jammer only breaks a lock when the radial speed toward the guiding radar is under
    // ~15-25 m/s; at 20 deg off the beam it is ~70 m/s, so the stock ECM burst mostly drains the battery.
    // Tuned (skill 0.5+): ECM only when the formula says it will break the lock, plus a last-ditch burst; skill 1+ flies
    // an exact beam on the guiding radar with a quarter of the stock steering error and commits to it earlier.
    [HarmonyPatch(typeof(AIPilotCombatModes), "EvadeModeRadar")]
    internal static class AIPilotCombatModes_EvadeModeRadar
    {
        private static bool Prefix(AIPilotCombatModes __instance, ref GlobalPosition evadeDestination)
        {
            Aircraft ac = F.aircraft(__instance);
            if (!Plugin.Active(ac)) return true;
            Brain b = Brain.Get(__instance);
            if (b?.node == null || !b.node.smartEcm) return true;
            try
            {
                Run(__instance, ac, b, ref evadeDestination);
                return false;
            }
            catch (Exception e) { Plugin.Warn("radar evasion", e); return true; }
        }

        // Game data (0.8.39/0.8.40, 88 warned Scythe/Scimitar shots over 20 km): a single 2.5 s burst at ~2.4 s to impact let
        // 60% hit; ECM already running 5+ s before closest approach let ~16% hit. Against an active radar missile (its own
        // seeker has the lock), once we are close to the beam, start ECM earlier and keep it on through the notch:
        // skill 1+ at <= 7 s to impact within 22 deg of the beam, skill 0.5-1 at <= 4 s. Below 0.5 this path never runs
        // (stock evasion), so low skill keeps the late burst. Semi-active missiles (R9) are not touched. ECM stays defensive:
        // only while a missile is inbound and we are beaming it.
        private static bool EcmHold(Aircraft ac, Brain b, Missile m, List<Missile> alerts, Vector3 beam, Vector3 vel, float impact, float charge)
        {
            if (!Tune.EcmHoldOn.Value || m.GetSeekerType() != "ARH" || m.seekerMode != Missile.SeekerMode.activeLock || ac.skill < 0.5f) { b.ecmHold = null; return false; }
            bool second = false;
            for (int i = 1; i < alerts.Count; i++) if (alerts[i] != null && alerts[i] != m) { second = true; break; }
            if (second && charge < Tune.EcmReserve.Value) { b.ecmHold = null; return false; } // keep a reserve for the next one
            if (b.ecmHold == m) return true; // started: hold through the notch while this missile is still the threat
            float start = ac.skill >= 1f ? 7f : 4f;
            if (impact > start || Vector3.Angle(beam, vel) > 22f) return false;
            b.ecmHold = m;
            Plugin.Decision(ac, $"ECM HOLD {m.GetWeaponInfo().weaponName} {impact:F1} s (beam {Vector3.Angle(beam, vel):F0} deg off, ECM charge {charge * 100f:F0}%)");
            return true;
        }

        private static void Run(AIPilotCombatModes s, Aircraft ac, Brain b, ref GlobalPosition evadeDestination)
        {
            Node node = b.node;
            F.targetHeight(s) = 10f;
            List<Missile> alerts = F.missileAlerts(s);
            evadeDestination = F.destination(s);
            F.controlInputs(s).throttle = 1f;
            F.followTerrain(s) = true;
            F.aimVelocity(s) = true;
            F.aimEffort(s) = 1f;
            if (alerts.Count == 0 || alerts[0] == null) return;
            Missile m = alerts[0];
            Vector3 me = ac.transform.position;
            Vector3 rel = m.transform.position - me;
            float mag = rel.magnitude;
            Vector3 vel = ac.rb.linearVelocity;
            float closing = Mathf.Max(Vector3.Dot(-rel.normalized, m.rb.linearVelocity - vel), 1f);
            float impact = mag / closing;
            F.missileImpactTime(s) = impact;
            Vector3 src = m.GetEvasionPoint().ToLocalPosition();
            Vector3 toSrc = src - me;
            Vector3 beam;
            if (node.preciseBeam) beam = Geo.Beam(toSrc, vel);
            else
            {
                Vector3 rhs = Vector3.Cross(toSrc, vel);
                beam = Vector3.Cross((me - src).normalized, rhs).normalized;
                if (Vector3.Dot(beam, ac.transform.forward) < 0f) beam = -beam;
            }
            float radial = Mathf.Abs(Vector3.Dot(toSrc.normalized, vel));
            b.beamSource = m.GetEvasionPoint();

            // countermeasures
            CmStations cm = CmStations.Of(ac);
            float charge = ac.GetPowerSupply() != null ? ac.GetPowerSupply().GetCharge() : 0f;
            bool wantEcm = false, wantChaff = false, breaking = false;
            string why = "";
            if (cm.ecm >= 0 && charge > 0.02f && Defence.GuidanceParams(m, out RadarParams rp))
            {
                float dist = toSrc.magnitude;
                float sig = Defence.Signal(rp, dist, radial, ac, 0f);
                float sigEcm = Defence.Signal(rp, dist, radial, ac, cm.jammer != null ? cm.jammer.GetMaxJammingIntensity() : 0f);
                if (sigEcm < rp.minSignal && impact < 15f) { wantEcm = true; breaking = true; why = $"radial {radial:F0} m/s, signal {sig:F1} -> {sigEcm:F1} under {rp.minSignal:F1}: lock breaks"; }
                else if (EcmHold(ac, b, m, alerts, beam, vel, impact, charge)) { wantEcm = true; why = "held through the notch"; }
                else if (impact < 2.5f) { wantEcm = true; why = "last-ditch burst"; }
            }
            else if (cm.ecm >= 0 && charge > 0.02f && impact < 8f && Vector3.Angle(beam, vel) < 20f)
            {
                wantEcm = true; why = "stock rule (no radar data for this missile)";
            }
            if (!wantEcm && cm.chaff >= 0 && m.seekerMode == Missile.SeekerMode.activeLock && impact < 8f && Vector3.Angle(beam, Geo.Flat(vel)) < 30f)
            {
                wantChaff = true; why = "missile seeker locked, chaff off the beam";
            }
            bool on = wantEcm || wantChaff;
            int idx = wantEcm ? cm.ecm : wantChaff ? cm.chaff : -1;
            if (on != b.lastCm)
            {
                b.lastCm = on;
                Plugin.Decision(ac, on ? $"{(wantEcm ? "ECM" : "CHAFF")} ON vs {m.GetWeaponInfo().weaponName} ({impact:F1} s, ECM charge {charge * 100f:F0}%): {why}" : $"Countermeasures off (radial {radial:F0} m/s, {impact:F1} s, ECM charge {charge * 100f:F0}%)");
            }
            Defence.ApplyCm(ac, on, idx);

            float w = node.preciseBeam ? (impact > 12f ? 0.6f : 1f) : (impact > 7f ? 0.3f : 1f);
            Vector3 err = F.randomErrorVector(s) * 100f / Mathf.Max(ac.skill, 0.01f) * (node.preciseBeam ? 0.25f : 1f);
            Vector3 p = Vector3.Lerp(F.destination(s).ToLocalPosition(), me + beam * 1000f + err, w);
            // a missile steered by the site's radar loses its guidance once terrain hides us from that radar: when a hill is
            // closer in time than the missile, go behind it instead of beaming in plain view
            if (node.turnForCover && (src - m.transform.position).sqrMagnitude > 250000f
                && b.Cover(-Geo.Flat(toSrc).normalized, out Vector3 cover, out float secs) && (secs <= 1.5f || secs + 2f < impact))
            {
                evadeDestination = (me + cover * 1000f).ToGlobalPosition();
                b.lastImpact = impact;
                return;
            }
            evadeDestination = p.ToGlobalPosition();
            b.lastImpact = impact;
            if (breaking && node.preciseBeam && impact < 5f) Defence.Jink(s, ac, b, beam, ref evadeDestination);
        }
    }

    [HarmonyPatch(typeof(AIPilotCombatModes), "RunEvadeMode")]
    internal static class AIPilotCombatModes_RunEvadeMode
    {
        // Stock reaction delay runs at skill x max(facing, 0.4): a missile from behind takes 2.5x longer to react to.
        // Tuned (skill 1+): the full rate whatever the missile's direction.
        private static void Prefix(AIPilotCombatModes __instance)
        {
            Aircraft ac = F.aircraft(__instance);
            if (!Plugin.Active(ac)) return;
            Brain b = Brain.Get(__instance);
            if (b?.node == null || !b.node.fastMissileReact) return;
            List<Missile> list = F.missileAlerts(__instance);
            if (list.Count == 0)
            {
                if (b.beamUntil > 0f) F.missileReactTime(__instance) = 0f; // stock would switch the jammer off every tick
                return;
            }
            float r = F.missileReactTime(__instance);
            if (r >= 0f) return;
            Vector3 v = Vector3.zero;
            foreach (Missile m in list) if (m != null) v += ac.transform.position - m.transform.position;
            float facing = Mathf.Max(Vector3.Dot(-v.normalized, ac.transform.forward), 0.4f);
            F.missileReactTime(__instance) = r + Time.fixedDeltaTime * Mathf.Max(ac.skill, 0.1f) * (1f - facing);
        }

        private static void Postfix(AIPilotCombatModes __instance, ref GlobalPosition evadeDestination)
        {
            Aircraft ac = F.aircraft(__instance);
            if (ac == null) return;
            Brain b = Brain.Get(__instance);
            if (b == null) return;
            try
            {
                int ev = F.Evade(__instance);
                List<Missile> alerts = F.missileAlerts(__instance);
                bool tuned = Plugin.Active(ac);
                // IR missiles: stock cuts the throttle and dumps flares but flies straight. Flares work best with the
                // missile on the beam (off-line flare + lowest aspect heat), so skill 1+ turns side-on as well.
                if (tuned && b.node != null && b.node.irBeam && !b.Pressing && ev == F.EvadeIR && F.missileReactTime(__instance) > 0f && alerts.Count > 0 && alerts[0] != null)
                {
                    Vector3 me = ac.transform.position;
                    Vector3 to = alerts[0].transform.position - me;
                    Vector3 beam = Geo.Beam(to, ac.rb.linearVelocity);
                    evadeDestination = Vector3.Lerp(F.destination(__instance).ToLocalPosition(), me + beam * 1000f, 0.8f).ToGlobalPosition();
                    F.followTerrain(__instance) = true;
                    F.aimVelocity(__instance) = true;
                    F.aimEffort(__instance) = 1f;
                }
                // A radar seeker that loses us keeps looking for 2 s and picks us up again as soon as we turn off the beam,
                // so stay side-on (and keep a working jammer on) a little longer before going back to the attack.
                if (tuned && b.node != null && b.node.preciseBeam && ev == F.EvadeNone && b.lastEvade == F.EvadeRadar)
                {
                    if (b.beamUntil < 0f)
                    {
                        b.beamUntil = Time.timeSinceLevelLoad + 3f;
                        Plugin.Decision(ac, "Lock broken: stay side-on for 3 s in case it picks us up again");
                    }
                    if (Time.timeSinceLevelLoad < b.beamUntil)
                    {
                        Vector3 me = ac.transform.position;
                        Vector3 hold = Geo.Beam(b.beamSource.ToLocalPosition() - me, ac.rb.linearVelocity);
                        if (b.node.turnForCover && b.Cover(Geo.Flat(me - b.beamSource.ToLocalPosition()).normalized, out Vector3 cover, out float secs) && secs <= 3f) hold = cover;
                        evadeDestination = (me + hold * 1000f).ToGlobalPosition();
                        F.targetHeight(__instance) = 10f;
                        F.controlInputs(__instance).throttle = 1f;
                        F.followTerrain(__instance) = true;
                        F.aimVelocity(__instance) = true;
                        F.aimEffort(__instance) = 1f;
                        if (b.lastImpact < 5f) Defence.Jink(__instance, ac, b, Geo.Beam(b.beamSource.ToLocalPosition() - me, ac.rb.linearVelocity), ref evadeDestination);
                        if (b.lastCm) Defence.ApplyCm(ac, true, CmStations.Of(ac).ecm);
                        return;
                    }
                }
                b.beamUntil = -1f;
                if (ev != b.lastEvade)
                {
                    if (ev == F.EvadeNone)
                    {
                        Plugin.Decision(ac, "Missile threat over, back to " + F.ModeName(F.Mode(__instance)));
                        if (tuned && b.lastCm) { b.lastCm = false; Defence.ApplyCm(ac, false, -1); }
                    }
                    else if (alerts.Count > 0 && alerts[0] != null)
                    {
                        Missile m = alerts[0];
                        string how = ev == F.EvadeIR
                            ? (tuned && b.Pressing ? $"IR missile: paced flares, nose stays on {b.shootBackTarget.unitName} to fire" : tuned && b.node != null && b.node.irBeam ? "IR missile: paced flares, throttle back, turn side-on to it" : tuned ? "IR missile: paced flares + throttle back" : "IR missile: flares + throttle back (stock: no turn)")
                            : (tuned && b.node != null && b.node.preciseBeam ? "radar missile: exact beam on its guiding radar, go low, ECM when it can break the lock"
                               : tuned && b.node != null && b.node.smartEcm ? "radar missile: beam, go low, ECM when it can break the lock"
                               : "radar missile: beam, go low, ECM/chaff inside 8 s (stock)");
                        Plugin.Decision(ac, $"EVADING {m.GetWeaponInfo().weaponName}: {how}");
                    }
                    b.lastEvade = ev;
                }
                if (!tuned && ac.countermeasureTrigger != b.lastCm)
                {
                    b.lastCm = ac.countermeasureTrigger;
                    if (ev == F.EvadeRadar) Plugin.Decision(ac, b.lastCm ? $"ECM/chaff ON (stock: {F.missileImpactTime(__instance):F1} s to impact)" : "ECM/chaff off");
                }
            }
            catch (Exception e) { Plugin.Warn("evasion postfix", e); }
        }
    }

    [HarmonyPatch(typeof(AIPilotCombatModes), "AICombat_OnMissileAlert")]
    internal static class AIPilotCombatModes_OnMissileAlert
    {
        internal static string FlareNote(Aircraft ac)
        {
            float f = FlarePacer.Left(ac);
            return f < 0f ? "" : $", flares {f * 100f:F0}%";
        }

        private static void Postfix(AIPilotCombatModes __instance, MissileWarning.OnMissileWarning e)
        {
            Aircraft ac = F.aircraft(__instance);
            Missile m = e.missile;
            if (ac == null || m == null) return;
            try
            {
                Brain b = Brain.Get(__instance);
                bool tuned = Plugin.Active(ac);
                if (tuned) b.RefreshNode();
                if (tuned && b.node.fastMissileReact && F.missileReactTime(__instance) < 0f)
                    F.missileReactTime(__instance) = -UnityEngine.Random.Range(0.4f, 1.2f);
                Vector3 me = ac.transform.position;
                Vector3 to = m.transform.position - me;
                float aspect = Vector3.Angle(Geo.Flat(to), Geo.Flat(ac.transform.forward));
                Unit owner = m.owner;
                Plugin.Decision(ac, $"MISSILE WARNING: {m.GetWeaponInfo().weaponName} ({m.GetSeekerType()}) from {(owner != null ? owner.unitName : "?")} at {to.magnitude / 1000f:F1} km, {aspect:F0} deg off our nose, {ac.radarAlt:F0} m above ground, {ac.speed * 3.6f:F0} km/h, {(F.missileReactTime(__instance) > 0f ? "already evading" : $"reaction in {-F.missileReactTime(__instance):F1} s")}{FlareNote(ac)}{(ac.GetPowerSupply() != null ? $", ECM charge {ac.GetPowerSupply().GetCharge() * 100f:F0}%" : "")}");
                if (!tuned) return;
                Heat.AddFrom(ac.NetworkHQ, owner, me, 0.25f, 2000f);
                if (owner != null && !(owner is Aircraft))
                {
                    b.rwr[owner] = new KeyValuePair<Vector3, float>(Geo.Flat(to).normalized, Time.timeSinceLevelLoad);
                    b.Harass(owner, "missile launch");
                    if (!b.ShootBack(owner, m)) b.React(owner, to.magnitude, "missile launch");
                }
            }
            catch (Exception ex) { Plugin.Warn("missile alert", ex); }
        }
    }

    // Radar warning: stock dives (targetHeight -= 50 x antiAir when the radar guides a missile at us, 20 otherwise).
    // Tuned adds: remember the bearing (all the RWR gives), count harassment, consider breaking off, and at skill 1.5+
    // pulse ECM when we already happen to be on that radar's beam (the only geometry where ECM hides us).
    [HarmonyPatch(typeof(AIPilotCombatModes), "AICombat_OnRadarWarning")]
    internal static class AIPilotCombatModes_OnRadarWarning
    {
        private static void Postfix(AIPilotCombatModes __instance, Aircraft.OnRadarWarning source)
        {
            if (!source.detected || source.emitter == null) return;
            Aircraft ac = F.aircraft(__instance);
            if (!Plugin.Active(ac) || !Rwr.Dangerous(source)) return;
            try
            {
                Brain b = Brain.Get(__instance);
                b.RefreshNode();
                Unit em = source.emitter;
                if (em is Missile || em.definition == null) return;
                float now = Time.timeSinceLevelLoad;
                Vector3 to = Geo.Flat(em.transform.position - ac.transform.position);
                bool fresh = !b.rwr.TryGetValue(em, out var last) || now - last.Value > 20f || now < last.Value;
                b.rwr[em] = new KeyValuePair<Vector3, float>(to.normalized, now);
                if (em is Aircraft || em.definition.roleIdentity.antiAir < 0.3f) return;
                if (fresh)
                    Plugin.Decision(ac, $"RADAR WARNING: {em.unitName} {(source.isTarget ? "guiding a missile at us" : "tracking us")}, bearing {Geo.Bearing(ac.transform.position, em.transform.position):F0}");
                if (source.isTarget) b.Harass(em, "guided a missile at us");
                if (fresh || source.isTarget)
                {
                    float dist = ac.NetworkHQ.TryGetKnownPosition(em, out GlobalPosition kp) ? Vector3.Distance(kp.ToLocalPosition(), ac.transform.position) : 0f;
                    // 0.8.66: a radar guiding a missile at us is a launch, not a lock (7 of 7 such aircraft died in Reprisal)
                    b.React(em, dist, source.isTarget ? "missile launch" : "radar warning");
                }
                if (b.node.ecmDenial) Ecm.Deny(b, em);
            }
            catch (Exception e) { Plugin.Warn("radar warning", e); }
        }
    }

    internal static class Ecm
    {
        private class DenyState { public Unit from; public float until; public bool on; }
        private static readonly ConditionalWeakTable<Aircraft, DenyState> deny = new ConditionalWeakTable<Aircraft, DenyState>();

        internal static void Deny(Brain b, Unit emitter)
        {
            DenyState d = deny.GetOrCreateValue(b.ac);
            d.from = emitter;
            d.until = Time.timeSinceLevelLoad + 1.5f;
        }

        /// Pre-launch ECM: only while not evading a missile, with plenty of charge kept for the terminal phase.
        internal static void Fixed(AIPilotCombatModes s, Brain b)
        {
            Aircraft ac = b.ac;
            if (!deny.TryGetValue(ac, out DenyState d)) return;
            float now = Time.timeSinceLevelLoad;
            bool want = false;
            CmStations cm = CmStations.Of(ac);
            if (F.Evade(s) == F.EvadeNone && cm.ecm >= 0 && d.from != null && !d.from.disabled && now < d.until && now >= d.until - 5f)
            {
                PowerSupply ps = ac.GetPowerSupply();
                Vector3 to = (d.from.transform.position - ac.transform.position).normalized;
                float radial = Mathf.Abs(Vector3.Dot(to, ac.rb.linearVelocity));
                want = ps != null && ps.GetCharge() > 0.6f && radial < 20f;
            }
            if (want == d.on) return;
            if (!want && F.Evade(s) != F.EvadeNone)
            {
                // a missile evasion owns the countermeasures now: hand the trigger back on the right station
                d.on = false;
                Defence.ApplyCm(ac, false, F.Evade(s) == F.EvadeIR ? cm.flares : cm.ecm);
                return;
            }
            d.on = want;
            Defence.ApplyCm(ac, want, want ? cm.ecm : -1);
            if (want) Plugin.Decision(ac, $"ECM pulse: {d.from.unitName} radar is tracking us and we are on its beam -> deny the track");
        }
    }

    // Stock bug: the missile-alert handler is only subscribed in the constructor and LeaveState removes it, so after
    // landing to rearm the aircraft never gets its reaction delay or steering error again. Tuned aircraft re-subscribe.
    [HarmonyPatch(typeof(AIPilotCombatModes), nameof(AIPilotCombatModes.EnterState))]
    internal static class AIPilotCombatModes_EnterState
    {
        private static bool hostNoted;

        private static void Postfix(AIPilotCombatModes __instance)
        {
            Aircraft ac = F.aircraft(__instance);
            if (ac == null || ac.NetworkHQ == null) return;
            try
            {
                Brain b = Brain.Get(__instance);
                b.mode = TMode.None;
                if (Plugin.Enabled.Value && !Plugin.IsHost && !hostNoted) { hostNoted = true; Plugin.Write("Not the host: AI aircraft are flown by the host's AI, improved AI only acts there"); }
                if (!Plugin.Active(ac)) return;
                MissileWarning mw = ac.GetMissileWarningSystem();
                var h = F.AlertHandler(__instance);
                mw.onMissileWarning -= h;
                mw.onMissileWarning += h;
            }
            catch (Exception e) { Plugin.Warn("EnterState", e); }
        }
    }
}
