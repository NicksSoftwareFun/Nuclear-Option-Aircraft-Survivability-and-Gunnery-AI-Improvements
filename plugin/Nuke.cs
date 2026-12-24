using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;

namespace AIPilotTuning
{
    /// 0.8.54 an aircraft with a nuclear store aboard flies a NUKE sortie: it is solely about employing that
    /// weapon safely and to effect.
    /// The game marks nuclear stores with WeaponInfo.nuclear (GPO-N 1.5 kt / 250 kt, ALND-4 20 kt, Piledriver TBM 20 kt,
    /// AIR-2 Genie). Stock targeting (CombatAI.AnalyzeTarget) already gives a nuclear store no target that has
    /// attackers on it and scales its score by the target's typeIdentity.strategic; nothing else.
    /// Lethal radius: the warhead's Missile.blastYield (kg TNT); Shockwave: blastPower = yield^(1/3),
    /// blastRadius = 13 x blastPower (20 kt about 3.5 km, 1.5 kt 1.5 km, 250 kt 8.2 km).
    internal static class Nuke
    {
        // ------------------------------------------------------------------ the store
        private static readonly Dictionary<WeaponInfo, float> radiusOf = new Dictionary<WeaponInfo, float>();

        internal static float Radius(WeaponInfo wi)
        {
            if (wi == null) return 0f;
            if (radiusOf.TryGetValue(wi, out float r)) return r;
            float y = 0f;
            try
            {
                Missile m = wi.weaponPrefab != null ? wi.weaponPrefab.GetComponent<Missile>() : null;
                if (m != null) y = Traverse.Create(m).Field("blastYield").GetValue<float>();
            }
            catch { }
            if (y <= 0f) y = 2e7f; // 20 kt if unreadable
            r = Mathf.Pow(y, 1f / 3f) * 13f;
            radiusOf[wi] = r;
            Plugin.Write($"NUKE: {wi.weaponName} is nuclear (WeaponInfo.nuclear), blast yield {y / 1e6f:F1} kt -> lethal radius {r / 1000f:F1} km");
            return r;
        }

        internal static bool Store(Aircraft ac, out WeaponStation st)
        {
            st = null;
            if (ac == null || ac.weaponStations == null) return false;
            foreach (WeaponStation ws in ac.weaponStations)
                if (ws?.WeaponInfo != null && ws.WeaponInfo.nuclear && ws.Ammo > 0) { st = ws; return true; }
            return false;
        }

        private class Note { public bool announced; public float holdLog = -1000f; public string holdWhy; public float egressUntil; public Vector3 blast; public float blastR; public float egressLog = -1000f; public Vector3 aim; public float aimT = -1000f; public float aimR; public float satLog = -1000f; public bool laydown; public Unit aimUnit; public float baseSkill = -1f; }
        private static readonly ConditionalWeakTable<Aircraft, Note> notes = new ConditionalWeakTable<Aircraft, Note>();

        /// True while a nuclear store is aboard (or we are getting away from our own blast).
        internal static bool Sortie(Aircraft ac)
        {
            if (!Tune.NukeOn.Value || ac == null || !Plugin.Active(ac)) return false;
            if (!Store(ac, out WeaponStation st))
            {
                if (!notes.TryGetValue(ac, out Note n0)) return false;
                if (n0.baseSkill >= 0f) { Plugin.Decision(ac, $"NUKE: gone, skill {ac.skill:F2} -> {n0.baseSkill:F2}"); ac.skill = n0.baseSkill; n0.baseSkill = -1f; }
                return Time.timeSinceLevelLoad < n0.egressUntil;
            }
            Note n = notes.GetOrCreateValue(ac);
            // 0.8.58 a nuke aboard gives a 40 % skill bonus (multiplicative, capped at 2)
            if (n.baseSkill < 0f && Tune.NukeSkillBonus.Value > 0f)
            {
                n.baseSkill = ac.skill;
                ac.skill = Mathf.Min(2f, ac.skill * (1f + Tune.NukeSkillBonus.Value));
                Plugin.Decision(ac, $"NUKE: skill {n.baseSkill:F2} -> {ac.skill:F2}");
            }
            if (!n.announced)
            {
                n.announced = true;
                Plugin.Decision(ac, $"NUKE sortie: {st.WeaponInfo.weaponName} x{st.Ammo} aboard (lethal radius {Radius(st.WeaponInfo) / 1000f:F1} km) -> only targets worth it, no other weapons, no hunts, recon or SAM suppression");
            }
            return true;
        }

        // ------------------------------------------------------------------ aim point value
        internal struct Eval { public float t; public bool ok; public float score, need; public string why; public int enemies, guns; }
        private static readonly Dictionary<long, Eval> evals = new Dictionary<long, Eval>();
        private static readonly HashSet<string> bigShip = new HashSet<string> { "Frigate", "Destroyer", "Carrier", "Cruiser", "Assault", "Battleship" };

        private static bool BigShip(Unit u)
        {
            if (!(u is Ship) || u.unitName == null) return false;
            foreach (string k in bigShip) if (u.unitName.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            return false;
        }

        internal static Eval Evaluate(Aircraft ac, WeaponInfo wi, Unit target)
        {
            FactionHQ hq = ac.NetworkHQ;
            float R = Radius(wi);
            long key = ((long)hq.GetInstanceID() << 32) ^ (uint)target.GetInstanceID() ^ ((long)wi.GetInstanceID() << 16);
            float now = Time.timeSinceLevelLoad;
            if (evals.TryGetValue(key, out Eval c) && now - c.t < 5f && now >= c.t) { c.need = Tune.NukeValueFactor.Value * (ac.definition.value + wi.costPerRound); return Recheck(c); }
            Eval e = new Eval { t = now };
            if (!hq.TryGetKnownPosition(target, out GlobalPosition tg)) { e.why = "target position unknown"; evals[key] = e; return e; }
            Vector3 aim = tg.ToLocalPosition();
            float margin = R * Tune.NukeFriendlyMargin.Value;

            // friendlies: our own units and airbases (true positions of our own side)
            foreach (Unit f in UnitRegistry.allUnits)
            {
                if (f == null || f.disabled || f.NetworkHQ != hq || f == ac || f is Missile) continue;
                if (Geo.FlatDist(f.transform.position, aim) < margin) { e.why = $"friendly {f.unitName} {Geo.FlatDist(f.transform.position, aim) / 1000f:F1} km from the aim point (safe {margin / 1000f:F1} km)"; evals[key] = e; return e; }
            }
            foreach (Airbase ab in hq.GetAirbases())
                if (ab != null && ab.center != null && Geo.FlatDist(ab.center.position, aim) < margin + 1500f) { e.why = $"our {Bases.Name(ab)} inside the blast"; evals[key] = e; return e; }

            // enemy value inside the lethal radius, own-side tracks only
            int sams = 0, longSams = 0, factories = 0, aircraft = 0, n = 0;
            float score = 0f;
            foreach (var kv in hq.trackingDatabase)
            {
                if (!kv.Value.TryGetUnit(out Unit u) || u == null || u.disabled || u is Missile || u.NetworkHQ == null || u.NetworkHQ == hq) continue;
                if (Geo.FlatDist(kv.Value.lastKnownPosition.ToLocalPosition(), aim) > R) continue;
                n++;
                score += u.definition != null ? u.definition.value : 0f;
                if (u is Aircraft) aircraft++;
                float sr = !(u is Aircraft) && u.definition != null && u.definition.roleIdentity.antiAir >= 0.3f ? Memory.SiteRange(u) : 0f;
                if (sr >= 8000f) sams++;
                if (sr >= 20000f) longSams++;
                if (u is Building && u.GetComponent<Factory>() != null) factories++;
            }
            // 0.8.55 gun air defence shoots bombs down. Known point defence covering the aim point:
            // dedicated gun AA (Anvil, AeroSentry) and warships (CIWS / naval guns)
            int guns = 0;
            foreach (Threat t in Memory.Known(hq))
                if (!t.fighter && (t.gunAA || t.unit is Ship) && Geo.FlatDist(t.pos, aim) < Mathf.Max(t.range, 2500f)) guns++;
            e.guns = guns;
            float pen = Tune.NukeInterceptPenalty.Value;
            if (guns > 0 && pen > 0f && !(wi.bomb || !wi.missile)) score /= 1f + 0.5f * pen * guns; // missiles: smaller weight
            // 0.8.62: a big bomb lands outside the guns' reach (offset lob) and still catches them in the blast
            if (guns > 0 && (wi.bomb || !wi.missile) && R >= 3000f)
            {
                // 0.8.72: the guided glide bomb goes to the locked unit; a proxy lock clear of the guns stands in for the lob
                float gr = 0f;
                foreach (Threat t in Memory.Known(hq))
                    if (!t.fighter && t.gunAA && Geo.FlatDist(t.pos, aim) < Mathf.Max(t.range, 2500f)) gr = Mathf.Max(gr, Mathf.Max(t.range, 2500f));
                bool shipGuns = false;
                foreach (Threat t in Memory.Known(hq))
                    if (!t.fighter && t.unit is Ship && Geo.FlatDist(t.pos, aim) < Mathf.Max(t.range, 2500f)) shipGuns = true;
                // a proxy lock clear of the guns, or (land guns only) a standoff salvo that kills them first
                if (NukeRun.Proxy(ac, target, wi, out _) != null || (!shipGuns && NukeRun.CanSuppressGuns(ac, guns, gr))) guns = 0;
            }
            e.score = score; e.enemies = n;
            e.need = Tune.NukeValueFactor.Value * (ac.definition.value + wi.costPerRound);
            bool airbase = false;
            if (target.NetworkHQ != null)
                foreach (Airbase ab in target.NetworkHQ.GetAirbases())
                    if (ab != null && ab.center != null && Geo.FlatDist(ab.center.position, aim) < Mathf.Max(1500f, R * 0.6f)) { airbase = true; e.why = $"enemy airbase {Bases.Name(ab)}"; break; }

            if (target is Aircraft && aircraft < 3) e.why = "a lone aircraft";
            else if (guns > 0 && pen > 0f && (wi.bomb || !wi.missile)) e.why = $"{guns} gun air defence{(guns > 1 ? "s" : "")} cover it and would shoot the bomb down: wait for them to go";
            else if (airbase) e.ok = true;
            else if (BigShip(target)) { e.ok = true; e.why = $"large warship {target.unitName}"; }
            else if (sams >= 2 || (longSams >= 1 && sams + n >= 3)) { e.ok = true; e.why = $"layered air defence ({sams} SAM sites)"; }
            else if (factories >= 2) { e.ok = true; e.why = $"factory cluster ({factories} factories)"; }
            else if (n <= 1) e.why = $"a lone {(target is Ship ? "light ship" : "target")}";
            else if (score >= e.need) { e.ok = true; e.why = $"{n} enemy units"; }
            else e.why = $"{n} enemy units worth {score:F0}, need {e.need:F0}";
            evals[key] = e;
            return e;
        }

        private static Eval Recheck(Eval c) => c;

        // ------------------------------------------------------------------ target weight (CombatAI.AnalyzeTarget)
        /// Returns true when the result is decided here (no other weights apply).
        internal static bool Gate(Aircraft ac, WeaponStation ws, Unit u, ref OpportunityThreat r)
        {
            if (!Sortie(ac) || !Store(ac, out _)) return false;
            WeaponInfo wi = ws?.WeaponInfo;
            if (wi == null || !wi.nuclear)
            {
                // 0.8.55: the one conventional exception, saturate the air defence around the nuke's aim point
                if (wi != null && !wi.gun && Saturate(ac, wi, u)) { r = new OpportunityThreat(Mathf.Max(r.opportunity, 0.01f) * 20f, r.threat); return true; }
                r = new OpportunityThreat(0f, r.threat); return true;
            }
            Eval e = Evaluate(ac, wi, u);
            Brain bb = Brain.Of(ac);
            if (e.ok && bb != null && bb.Skipped(u)) { r = new OpportunityThreat(0f, r.threat); return true; } // the run planner gave up on it for now
            if (!e.ok)
            {
                Note n = notes.GetOrCreateValue(ac);
                if (Time.timeSinceLevelLoad - n.holdLog > 45f) { n.holdLog = Time.timeSinceLevelLoad; Plugin.Decision(ac, $"NUKE: holding, {u.unitName} not worth it ({e.why})"); }
                r = new OpportunityThreat(0f, r.threat);
                return true;
            }
            Note na = notes.GetOrCreateValue(ac);
            if (ac.NetworkHQ.TryGetKnownPosition(u, out GlobalPosition ap) && (na.aimUnit == null || na.aimUnit.disabled || na.aimUnit == u || Time.timeSinceLevelLoad - na.aimT > 5f || Geo.FlatDist(ac.transform.position, ap.ToLocalPosition()) < Geo.FlatDist(ac.transform.position, na.aim)))
            { na.aim = ap.ToLocalPosition(); na.aimT = Time.timeSinceLevelLoad; na.aimR = Radius(wi); na.aimUnit = u; }
            float boost = e.need > 0f ? Mathf.Clamp(e.score / e.need, 1f, 10f) : 1f;
            r = new OpportunityThreat(r.opportunity * boost * 10f, r.threat);
            return true;
        }

        /// Air defence covering our current nuclear aim point, while we are close enough that a conventional shot now
        /// arrives about when the nuke does.
        private static bool Saturate(Aircraft ac, WeaponInfo wi, Unit u)
        {
            if (!notes.TryGetValue(ac, out Note n) || Time.timeSinceLevelLoad - n.aimT > 20f || u is Aircraft || u is Missile || u.definition == null) return false;
            bool ad = u.definition.roleIdentity.antiAir >= 0.3f || u.definition.roleIdentity.antiMissile >= 0.3f || u is Ship;
            if (!ad || !ac.NetworkHQ.TryGetKnownPosition(u, out GlobalPosition gp)) return false;
            Vector3 p = gp.ToLocalPosition();
            if (Geo.FlatDist(p, n.aim) > Mathf.Max(n.aimR * 1.5f, 4000f)) return false;
            float dAim = Geo.FlatDist(n.aim, ac.transform.position), dU = Geo.FlatDist(p, ac.transform.position);
            if (dU > wi.targetRequirements.maxRange) return false;
            // times of flight: ours at the weapon's speed, the nuke from about here at our speed (bomb) or its own speed
            float tSat = dU / Mathf.Max(wi.GetMaxSpeed(), 200f);
            Store(ac, out WeaponStation nst);
            float tNuke = dAim / Mathf.Max(nst?.WeaponInfo != null && nst.WeaponInfo.missile && !nst.WeaponInfo.bomb ? nst.WeaponInfo.GetMaxSpeed() : ac.speed, 150f);
            // 0.8.57: only once we are on the run (the planner can still loop around for minutes before that)
            if (dAim > 9000f || Vector3.Angle(Geo.Flat(ac.transform.forward), Geo.Flat(n.aim - ac.transform.position)) > 30f) return false;
            if (tSat < tNuke - 15f || tSat > tNuke + 5f) return false; // too early would warn them, too late is useless
            if (Time.timeSinceLevelLoad - n.satLog > 10f)
            {
                n.satLog = Time.timeSinceLevelLoad;
                int cnt = 0; foreach (WeaponStation w in ac.weaponStations) if (w?.WeaponInfo == wi) cnt += w.Ammo;
                Plugin.Decision(ac, $"NUKE SAT: {cnt} x {wi.weaponName} at {u.unitName} timed to impact {tSat - tNuke:+0;-0} s");
            }
            return true;
        }

        // ------------------------------------------------------------------ 0.8.57 commit: saturated AD counts as dead
        private class Dead { public FactionHQ hq; public int shots; public float deadAt, until; public int need = 1; public bool nuke = true; }
        private static readonly ConditionalWeakTable<Unit, Dead> expected = new ConditionalWeakTable<Unit, Dead>();

        /// A missile left a nuke-sortie aircraft at an air defence unit near its aim point.
        internal static void OnLaunch(Unit owner, Missile m)
        {
            if (!(owner is Aircraft ac) || m == null) return;
            if (!UnitRegistry.TryGetUnit(m.targetID, out Unit t) || t == null || t is Aircraft) return;
            bool planned = expected.TryGetValue(t, out Dead pl) && pl.hq == ac.NetworkHQ && Time.timeSinceLevelLoad <= pl.until && pl.need > 1;
            if (!planned)
            {
                if (!Tune.NukeOn.Value || !Sortie(ac)) return;
                if (!notes.TryGetValue(ac, out Note n) || Time.timeSinceLevelLoad - n.aimT > 30f) return;
            }
            WeaponInfo wi = m.GetWeaponInfo();
            if (wi == null || wi.nuclear) return;
            float now = Time.timeSinceLevelLoad;
            float tof = Geo.FlatDist(t.transform.position, ac.transform.position) / Mathf.Max(wi.GetMaxSpeed() * 0.8f, 150f);
            Dead dd = expected.GetOrCreateValue(t);
            if (now > dd.until) dd.shots = 0;
            dd.hq = ac.NetworkHQ; dd.shots++;
            dd.deadAt = Mathf.Max(dd.deadAt > now ? dd.deadAt : 0f, now + tof); dd.until = dd.deadAt + 15f;
            float need = 1f;
            try { need = wi.CalcAttacksNeeded(t); } catch { }
            need = Mathf.Max(need, dd.need);
            if (dd.shots >= need) Plugin.Decision(ac, $"{(dd.nuke ? "NUKE" : "BOMB")} COMMIT: {t.unitName} expected dead at t+{dd.deadAt - now:F0}s ({dd.shots} x {wi.weaponName}, {need:F0} needed) -> no break-off for it, bomb on this pass");
        }

        /// The run owner keeps the aim current (stock target assessment is off during the run).
        internal static void SetAim(Aircraft ac, Unit t, WeaponInfo wi)
        {
            Note n = notes.GetOrCreateValue(ac);
            n.aim = t.transform.position; n.aimT = Time.timeSinceLevelLoad; n.aimR = Radius(wi); n.aimUnit = t;
        }

        /// A nuke run to commit to instead of an egress: the nuclear bomb's aim target is current and the unit we would
        /// break away from is expected dead (or there is none).
        internal static bool CommitTarget(Aircraft ac, Unit from, out Unit target, out WeaponStation st)
        {
            target = null; st = null;
            if (!Tune.NukeOn.Value || !Plugin.Active(ac) || !Store(ac, out st) || !(st.WeaponInfo.bomb || !st.WeaponInfo.missile)) return false;
            if (!notes.TryGetValue(ac, out Note n) || n.aimUnit == null || n.aimUnit.disabled || Time.timeSinceLevelLoad - n.aimT > 30f) return false;
            if (from != null && !ExpectedDead(ac.NetworkHQ, from) && !from.disabled) return false;
            if (Geo.FlatDist(n.aim, ac.transform.position) > 15000f) return false;
            target = n.aimUnit;
            return true;
        }

        /// 0.8.61: the salvo size planned against this unit; NUKE COMMIT only once all of it is away.
        internal static void PlanSalvo(Unit t, FactionHQ hq, int n, bool nuke = true)
        {
            Dead dd = expected.GetOrCreateValue(t);
            if (Time.timeSinceLevelLoad > dd.until) { dd.shots = 0; dd.until = Time.timeSinceLevelLoad + 60f; }
            dd.hq = hq; dd.need = Mathf.Max(n, 2); dd.nuke = nuke;
        }

        internal static float ImpactIn(Unit t) => expected.TryGetValue(t, out Dead d) ? d.deadAt - Time.timeSinceLevelLoad : -1f;

        internal static int SalvoShots(Unit t) => expected.TryGetValue(t, out Dead d) && Time.timeSinceLevelLoad <= d.until ? d.shots : 0;

        /// Our side expects this unit dead from saturation shots already in the air (until impact + 15 s grace).
        internal static bool ExpectedDead(FactionHQ hq, Unit u)
        {
            if (u == null || !expected.TryGetValue(u, out Dead d) || d.hq != hq || Time.timeSinceLevelLoad > d.until) return false;
            return d.shots >= d.need;
        }

        // ------------------------------------------------------------------ release (WeaponManager.Fire)
        internal static bool MayRelease(Aircraft ac, WeaponStation ws, Unit target)
        {
            WeaponInfo wi = ws.WeaponInfo;
            Note n = notes.GetOrCreateValue(ac);
            float now = Time.timeSinceLevelLoad;
            string hold = null;
            float R = Radius(wi);
            float d = target != null ? Geo.FlatDist(target.transform.position, ac.transform.position) : 0f;
            Eval e = default;
            if (target == null) hold = "no target";
            else
            {
                e = Evaluate(ac, wi, target);
                if (!e.ok) hold = $"{target.unitName} not worth it ({e.why})";
                else if (wi.bomb || !wi.missile)
                {
                    // 0.8.57, modelled on the GPO-N 1.5 kt prefab: LaydownChuteController deploys the chute if the bomb is
                    // under 300 m radar altitude 0.25-3 s after release; OpticalSeekerBomb arms once timeSinceSpawn > 8 s
                    // (armDelay) AND radarAlt < 150 m (altitudeFuseHeight), and detonates as soon as it is armed and under
                    // 150 m (airburst). No impact fuse: a bomb that hits the ground before 8 s is a dud.
                    float spd = Mathf.Max(ac.speed, 150f), h = Mathf.Max(ac.radarAlt, 0f);
                    float arm = Bomb.Arm(wi), chuteAlt = Bomb.ChuteAlt(wi), fuse = Bomb.Fuse(wi);
                    if (h < chuteAlt)
                    {
                        // low laydown: the chute holds it up, it goes off at the arm delay; we keep going straight and fast
                        float esc = spd * arm - 250f; // the chute stops the bomb within ~1 s: ~250 m of forward travel
                        if (esc < R * Tune.NukeEscapeFactor.Value) hold = $"laydown from {h:F0} m: {esc / 1000f:F1} km clear at {arm:F0} s (need {R * Tune.NukeEscapeFactor.Value / 1000f:F1} km): faster";
                    }
                    else
                    {
                        float tGround = Mathf.Sqrt(2f * h / 9.81f), tFuse = Mathf.Sqrt(2f * Mathf.Max(h - fuse, 0f) / 9.81f);
                        if (tGround < arm + 0.3f) hold = $"from {h:F0} m it falls {tGround:F1} s with no chute and lands before the {arm:F0} s arm delay: go under {chuteAlt:F0} m or above {9.81f * (arm + 0.3f) * (arm + 0.3f) / 2f:F0} m";
                        else
                        {
                            float tDet = Mathf.Max(arm, tFuse);
                            float esc = d + spd * Mathf.Max(0f, tDet - 12f); // the bomb lands about at the target; ~12 s to turn away
                            if (esc < R * Tune.NukeEscapeFactor.Value) hold = $"from {h:F0} m it goes off after {tDet:F1} s, we are only {esc / 1000f:F1} km clear (need {R * Tune.NukeEscapeFactor.Value / 1000f:F1} km): go low for a laydown or release higher";
                        }
                    }
                }
                else if (d < R * 1.5f) hold = $"{d / 1000f:F1} km is inside 1.5 x the {R / 1000f:F1} km blast";
            }
            if (hold != null)
            {
                if (now - n.holdLog > 3f) { n.holdWhy = hold; n.holdLog = now; Plugin.Decision(ac, $"NUKE: holding ({hold})"); }
                return false;
            }
            Plugin.Decision(ac, $"NUKE: {wi.weaponName} -> {target.unitName} (value {e.score:F0} vs {e.need:F0}: {e.why}; friendlies clear by {R * Tune.NukeFriendlyMargin.Value / 1000f:F1} km; release {d / 1000f:F1} km, blast {R / 1000f:F1} km)");
            n.blast = target.transform.position; n.blastR = R; n.egressUntil = now + 60f;
            n.laydown = (wi.bomb || !wi.missile) && ac.radarAlt < Bomb.ChuteAlt(wi);
            return true;
        }

        // ------------------------------------------------------------------ egress after release (AutoAim)
        internal static bool Egress(Aircraft ac, ref GlobalPosition dest)
        {
            if (!Tune.NukeOn.Value || ac == null || !notes.TryGetValue(ac, out Note n)) return false;
            float now = Time.timeSinceLevelLoad;
            if (now > n.egressUntil) return false;
            Vector3 me = ac.transform.position;
            float dist = Geo.FlatDist(n.blast, me);
            if (dist > n.blastR * 2f && now > n.egressUntil - 30f) { n.egressUntil = 0f; return false; }
            Vector3 away = Geo.Flat(me - n.blast);
            Vector3 fwd = Geo.Flat(ac.transform.forward).normalized;
            // 0.8.57 a laydown keeps going straight and fast over the target, no hard turn back over the blast
            if (n.laydown || away.sqrMagnitude < 1f || Vector3.Dot(fwd, -away) > 0f && n.laydown) away = fwd;
            else away = away.normalized;
            if (n.laydown && Vector3.Dot(fwd, Geo.Flat(n.blast - me)) < 0f) away = Geo.Flat(me - n.blast).normalized; // past it: straight away
            Vector3 aim = me + away * 10000f;
            aim.y = n.laydown ? Geo.Ground(aim) + Mathf.Max(ac.radarAlt, 100f) : Mathf.Max(me.y, Geo.Ground(aim) + 150f);
            dest = aim.ToGlobalPosition();
            if (now - n.egressLog > 10f) { n.egressLog = now; Plugin.Decision(ac, $"NUKE: released, egress straight away from the aim point ({dist / 1000f:F1} km, blast {n.blastR / 1000f:F1} km)"); }
            return true;
        }
    }

    /// The GPO-N delivery numbers, read from the bomb prefab (LaydownChuteController, OpticalSeekerBomb).
    internal static class Bomb
    {
        private class D { public float arm = 8f, chute = 0f, fuse = 0f; }
        private static readonly Dictionary<WeaponInfo, D> cache = new Dictionary<WeaponInfo, D>();
        private static D Get(WeaponInfo wi)
        {
            if (cache.TryGetValue(wi, out D d)) return d;
            d = new D();
            try
            {
                GameObject p = wi.weaponPrefab;
                var ch = p != null ? p.GetComponentInChildren<LaydownChuteController>(true) : null;
                if (ch != null) d.chute = Traverse.Create(ch).Field("maxRadarAlt").GetValue<float>();
                var sk = p != null ? p.GetComponentInChildren<OpticalSeekerBomb>(true) : null;
                if (sk != null) { d.arm = Traverse.Create(sk).Field("armDelay").GetValue<float>(); d.fuse = Traverse.Create(sk).Field("altitudeFuseHeight").GetValue<float>(); }
            }
            catch { }
            cache[wi] = d;
            Plugin.Write($"NUKE: {wi.weaponName} delivery: chute under {d.chute:F0} m radar altitude, arm delay {d.arm:F1} s, airburst fuse {d.fuse:F0} m");
            return d;
        }
        internal static float Arm(WeaponInfo wi) => Get(wi).arm;
        internal static float ChuteAlt(WeaponInfo wi) => Get(wi).chute;
        internal static float Fuse(WeaponInfo wi) => Get(wi).fuse;

        /// Run-in for a nuclear bomb: fast and level under the chute height (tactical low employment).
        internal static void RunIn(Aircraft ac, Unit target, ref GlobalPosition dest)
        {
            if (!Tune.NukeOn.Value || target == null || ac.weaponManager == null) return;
            WeaponStation ws = ac.weaponManager.currentWeaponStation;
            WeaponInfo wi = ws?.WeaponInfo;
            if (wi == null || !wi.nuclear || !(wi.bomb || !wi.missile) || ChuteAlt(wi) <= 0f) return;
            float dist = Geo.FlatDist(target.transform.position, ac.transform.position);
            if (dist > 15000f) return;
            Vector3 dp = dest.ToLocalPosition();
            float h = Mathf.Clamp(ChuteAlt(wi) * 0.6f, 90f, ChuteAlt(wi) - 60f);
            dp.y = Geo.Ground(dp) + h;
            dest = dp.ToGlobalPosition();
        }
    }

    [HarmonyPatch(typeof(WeaponManager), nameof(WeaponManager.Fire))]
    internal static class WeaponManager_Fire_Nuke
    {
        private static bool Prefix(WeaponManager __instance)
        {
            try
            {
                WeaponStation ws = __instance.currentWeaponStation;
                if (ws?.WeaponInfo == null || !ws.WeaponInfo.nuclear || !Tune.NukeOn.Value) return true;
                Aircraft ac = Traverse.Create(__instance).Field("aircraft").GetValue<Aircraft>();
                if (ac == null || ac.Player != null || !Plugin.Active(ac)) return true;
                List<Unit> tl = Traverse.Create(__instance).Field("targetList").GetValue<List<Unit>>();
                return Nuke.MayRelease(ac, ws, tl != null && tl.Count > 0 ? tl[0] : null);
            }
            catch (Exception e) { Plugin.Warn("nuke release", e); return true; }
        }
    }
}
