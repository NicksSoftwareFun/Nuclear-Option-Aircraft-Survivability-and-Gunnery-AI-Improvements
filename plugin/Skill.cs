using UnityEngine;

namespace AIPilotTuning
{
    /// Behaviour settings for one skill level. Values come from the tuned simulation nodes (nodes_v4):
    /// effective skill = unit skill x faction air skill multiplier; an aircraft uses the highest node at or below its skill.
    internal class Node
    {
        public float skill;
        public bool attackDecision = true;
        public bool threatsInside3km;
        public bool fastMissileReact;
        public bool smartEgress = true;
        public float earlyReleaseRange = 1.15f;
        public float earlyReleaseAngle = 2f;
        public bool breakOnRwr;
        public bool popup = true;
        public bool replan = true;
        public float egressTime = 10f;
        public float envelopeMargin = 1f;
        public float threatMargin = 1.1f;
        public int maxReplans = 5;
        public bool armedRecon = true;
        public float reconRadius = 6000f, reconHeight = 450f, reconTime = 360f, eyeballInterval = 40f;
        public int passTargets = 4;
        public int nuisanceAfter = 5;
        public string sead = "none";
        public string noSafePoint = "suppress";
        public bool ignoreOutside = true;
        public bool popupResume = true;
        public bool bombCaution;
        // jamming pods
        public int jamTimeshare = 1;
        public float jamReassess = 5f;
        public bool jamTrust;
        // missile defence (from the stock evasion review)
        public bool preciseBeam;     // fly an exact beam on the radar that guides the missile, no extra steering error
        public bool smartEcm;        // run ECM only when the radial speed is low enough for it to break the lock
        public bool samFirst;        // destroy a radar SAM that covers the targets before attacking them
        public bool turnForCover;    // after a shot or with a radar missile inbound, turn to the nearest terrain cover
        public bool irBeam;          // turn side-on to IR missiles so flares work
        public bool ecmDenial;       // pulse ECM against a SAM radar tracking us when we happen to be on its beam
        // air to air (simulation: defensive AAM shots; the effective enemy fighter shot from 70% range and cranked)
        public float a2aShot = 1f;   // fraction of max range for a closing target (1 = stock: fire at max range)
        public bool a2aCrank;        // crank off the target after an air-to-air shot
        public bool selfDefence = true; // shoot tracked enemy fighters in our envelope while busy with something else

        internal static Node For(float skill, bool bombOnly)
        {
            Node n = new Node { skill = skill };
            if (skill >= 2f - 1e-4f)
            {
                n.fastMissileReact = true; n.earlyReleaseRange = 1.45f; n.earlyReleaseAngle = 2.5f; n.breakOnRwr = true;
                n.nuisanceAfter = 3; n.sead = "popup"; n.popupResume = false;
            }
            else if (skill >= 1.5f - 1e-4f)
            {
                n.fastMissileReact = true; n.earlyReleaseAngle = 2.5f; n.maxReplans = 3; n.sead = "popup";
            }
            else if (skill >= 1f - 1e-4f)
            {
                n.fastMissileReact = true;
            }
            else if (skill >= 0.5f - 1e-4f)
            {
                n.threatsInside3km = true; n.nuisanceAfter = 3; n.sead = "popup";
            }
            else
            {
                n.threatsInside3km = true;
            }
            if (skill >= 1f - 1e-4f) { n.jamTimeshare = 2; n.jamReassess = 1f; n.jamTrust = true; }
            else if (skill >= 0.5f - 1e-4f) n.jamReassess = 2f;

            n.smartEcm = skill >= 0.5f - 1e-4f;
            n.preciseBeam = skill >= 1f - 1e-4f;
            n.irBeam = skill >= 1f - 1e-4f;
            n.turnForCover = skill >= 1f - 1e-4f;
            n.samFirst = skill >= 1f - 1e-4f && !bombOnly;
            n.ecmDenial = Plugin.PreLaunchEcmPulse.Value && skill >= 1.5f - 1e-4f;
            n.a2aShot = skill >= 1.5f - 1e-4f ? 0.75f : skill >= 1f - 1e-4f ? 0.8f : skill >= 0.5f - 1e-4f ? 0.9f : 1f;
            n.a2aCrank = skill >= 1f - 1e-4f;

            if (bombOnly)
            {
                n.bombCaution = true;
                n.envelopeMargin = 1.3f; n.threatMargin = 1.4f; n.breakOnRwr = true; n.popup = false; n.sead = "none";
                n.nuisanceAfter = 0; n.noSafePoint = "rtb"; n.ignoreOutside = false;
            }
            return n;
        }

        internal string Label => $"skill {skill:0.0#} node {(skill >= 2f ? "2" : skill >= 1.5f ? "1.5" : skill >= 1f ? "1" : skill >= 0.5f ? "0.5" : "0")}{(bombCaution ? " + bomb caution" : "")}";
    }
}
