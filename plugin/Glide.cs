using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace AIPilotTuning
{
    /// PAB-80LR / PAB-250LR / GBM-500LR glide bombs unfold wings and reach far further than the
    /// listed 10 km when dropped high and fast; a Vagrant waited until a few km out. Stock AI releases when
    /// (height above target + 0.03 v^2) / distance > 0.2, about 6 km from low level whatever the bomb. This flies the
    /// bomb's own aerodynamics (Missile mass, fin area, lift and drag curves, air density by altitude, as Missile.ApplyAero
    /// does) as a point mass holding 1 g of lift up to its best lift/drag angle, from the release height and speed until it
    /// reaches the target's height or drops below 55 m/s. The answer is the most it can glide; use a share of it.
    internal static class Glide
    {
        private static readonly AccessTools.FieldRef<Missile, float> fMass = AccessTools.FieldRefAccess<Missile, float>("mass");
        private static readonly AccessTools.FieldRef<Missile, float> fFin = AccessTools.FieldRefAccess<Missile, float>("finArea");
        private static readonly AccessTools.FieldRef<Missile, float> fSuper = AccessTools.FieldRefAccess<Missile, float>("supersonicDrag");
        private static readonly AccessTools.FieldRef<Missile, AnimationCurve> fLift = AccessTools.FieldRefAccess<Missile, AnimationCurve>("liftCurve");
        private static readonly AccessTools.FieldRef<Missile, AnimationCurve> fDrag = AccessTools.FieldRefAccess<Missile, AnimationCurve>("dragCurve");

        private class Aero { public float mass, fin, super, bestA, bestCL; public AnimationCurve lift, drag; }
        private static readonly Dictionary<WeaponInfo, Aero> aero = new Dictionary<WeaponInfo, Aero>();
        private static readonly Dictionary<long, float> cache = new Dictionary<long, float>();

        /// Share of the ideal glide planned on: the bomb steers at the target (slightly lofted) instead of flying its best
        /// glide, its fins take a moment to open, and the target may move during a 1-2 minute flight.
        internal const float Usable = 0.6f;

        private static Aero Get(WeaponInfo wi)
        {
            if (aero.TryGetValue(wi, out Aero a)) return a;
            a = null;
            Missile m = wi.weaponPrefab != null ? wi.weaponPrefab.GetComponentInChildren<Missile>(true) : null;
            if (m != null && fLift(m) != null && fDrag(m) != null && fMass(m) > 0f && fFin(m) > 0f)
            {
                a = new Aero { mass = fMass(m), fin = fFin(m), super = fSuper(m), lift = fLift(m), drag = fDrag(m) };
                float best = 0f;
                for (float al = 0.005f; al < 0.6f; al += 0.0025f)
                {
                    float ld = a.lift.Evaluate(al) / Mathf.Max(a.drag.Evaluate(al), 1e-4f);
                    if (ld > best) { best = ld; a.bestA = al; }
                }
                a.bestCL = a.lift.Evaluate(a.bestA);
            }
            aero[wi] = a;
            return a;
        }

        /// Ideal glide distance (m) from heightAbove (m above the target) at speed (m/s), the target at targetAltitude
        /// (m above sea level). Falls back to the stock rule for a weapon without aerodynamic data.
        internal static float Range(WeaponInfo wi, float heightAbove, float speed, float targetAltitude)
        {
            float stock = Mathf.Max(heightAbove + speed * speed * 0.03f, 0f) / 0.2f;
            if (wi == null) return stock;
            Aero a = Get(wi);
            if (a == null) return stock;
            heightAbove = Mathf.Max(heightAbove, 0f);
            long key = ((long)wi.GetHashCode() << 24) ^ ((long)Mathf.RoundToInt(heightAbove / 50f) << 12) ^ ((long)Mathf.RoundToInt(speed / 5f) << 4) ^ Mathf.RoundToInt(targetAltitude / 250f);
            if (cache.TryGetValue(key, out float r)) return r;
            AnimationCurve dens = GameAssets.i != null ? GameAssets.i.airDensityAltitude : null;
            float h = heightAbove, vx = Mathf.Max(speed, 60f), vy = 0f, x = 0f, dt = 0.25f;
            for (int i = 0; i < 4800 && h > 0f; i++)
            {
                float v = Mathf.Sqrt(vx * vx + vy * vy);
                if (v < 55f) break;
                float rho = dens != null ? dens.Evaluate((h + targetAltitude) * 0.001f) : 1.225f * Mathf.Exp(-(h + targetAltitude) / 9000f);
                float q = 0.5f * rho * v * v * a.fin;
                float ux = vx / v, uy = vy / v;
                float cl = Mathf.Min(a.mass * 9.81f * ux / Mathf.Max(q, 1e-3f), a.bestCL);
                float al = a.bestA;
                for (float t = 0f; t < a.bestA; t += 0.0025f) if (a.lift.Evaluate(t) >= cl) { al = t; break; }
                float L = a.lift.Evaluate(al) * q;
                float D = a.drag.Evaluate(al) * q * (a.super > 0f && v > 370f ? 1f + a.super : 1f);
                vx += (-D * ux - L * uy) / a.mass * dt;
                vy += ((-D * uy + L * ux) / a.mass - 9.81f) * dt;
                x += vx * dt; h += vy * dt;
            }
            r = Mathf.Max(x, stock * 0.5f);
            if (cache.Count > 20000) cache.Clear();
            cache[key] = r;
            return r;
        }

        /// What the AI plans on.
        internal static float Reach(WeaponInfo wi, float heightAbove, float speed, float targetAltitude) =>
            Range(wi, heightAbove, speed, targetAltitude) * Usable;
    }
}
