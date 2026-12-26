using BepInEx.Configuration;

namespace AIPilotTuning
{
    /// Live-tunable values. Every rule reads them when it runs (no caching), so a change made while a match is running
    /// (config file, or the quick start's "set Section.Key value") takes effect at once.
    internal static class Tune
    {
        internal static ConfigEntry<bool> FuelOn;
        internal static ConfigEntry<float> FuelTransitThrottle, FuelDryCap, FuelDashKm, FuelEgressDashS, FuelJoker, FuelReserve, FuelRouteFactor;
        internal static ConfigEntry<bool> BombSupportOn, NukeOn, BaseDefenceOn, HeloRtbOn, WaterOn, SeaNoTargetGuard, LayerOn, SamFirstOn, SamFirstSeadOnly, ExpendableOn, IrDiscipline, EcmHoldOn;
        internal static ConfigEntry<string> WaterLightTypes, PinnaclePoint;
        internal static ConfigEntry<bool> LandVehicles, PinnacleTest, RampReverse;
        internal static ConfigEntry<float> PinnacleMinSlope, PinnacleMaxSlope, HeavyCargoT, HeavyBrakeDecel, HeavyBrakeAgl, HeavyHoverKt, HeavyExtraAgl, HeavyCommitM;
        internal static ConfigEntry<bool> DetourOn, PushByClass, DetectLog, OppAamOn, LaserDefenceOn;
        internal static ConfigEntry<float> OppAamPerPass, OppAamPassS, OppAamTurnDeg, OppAamSpacing, IrAnyAspectHigh, IrAnyAspectMid, IrRearFracHigh, IrRearFracMid;
        internal static ConfigEntry<float> PushMaxRangeKm, LaserMaxKm, LaserMinCharge, LaserResumeCharge;
        internal static ConfigEntry<float> DetourMaxKm, DetourRatio;
        internal static ConfigEntry<bool> ApproachTrace, AFV6Datalink, PitchSmoothing, PitchTrace, HeloRocketsLevel, TrackLog;
        internal static ConfigEntry<int> AirdropAfterFails;
        internal static ConfigEntry<float> LandMinEnemyKm, LandMaskMargin, DropAltitude, BombInfraBonus, NukeSkillBonus, NukeInterceptPenalty, NukeValueFactor, NukeFriendlyMargin, NukeEscapeFactor, BaseDefencePriority, BaseDepartHeight, HeloMaxWaterCrossKm, WaterCostPerKm, WaterFastJetFactor, LayerRingPenalty, SamFirstMinMissiles, EscortShareKm, EscortHoldS, EscortDangerGroundKm,
            EscortDangerAirKm, IrRearKmHigh, IrSnapKmHigh, IrRearKmMid, IrSnapKmMid, IrRearAspect, BankCapLow, BankCapSinking, EcmReserve;

        internal static void Bind(ConfigFile c)
        {
            FuelOn = c.Bind("Fuel", "Enabled", true, "Cruise power in the plugin's transit modes (reposition, egress after the break, armed recon, seek) unless a missile is inbound, a known air defence can see us or a fighter is in reach; joker and bingo fuel checks.");
            FuelTransitThrottle = c.Bind("Fuel", "TransitThrottle", 0f, "Throttle for transit legs (0 = the aircraft's own cruise throttle, as stock uses on the way home).");
            FuelDryCap = c.Bind("Fuel", "DryCap", 0.88f, "Aircraft with afterburners: transit throttle at most this (the afterburner starts above 0.9).");
            FuelDashKm = c.Bind("Fuel", "DashKm", 8f, "Full power for the last this many km to a release point, so the pop-up starts fast.");
            FuelEgressDashS = c.Bind("Fuel", "EgressDashSeconds", 15f, "Full power for this long at the start of an egress, then cruise power once nothing can reach us.");
            FuelJoker = c.Bind("Fuel", "JokerFraction", 0.35f, "Below this fuel fraction: no new armed recon, seeks or air hunts, no landing aborts back into a fight.");
            FuelReserve = c.Bind("Fuel", "Reserve", 0.3f, "Bingo: fuel left at cruise must cover the time home x (1 + this) + 2 min, or the aircraft goes home now.");
            FuelRouteFactor = c.Bind("Fuel", "RouteFactor", 1.3f, "Bingo: straight-line distance home x this, for routing around air defence.");
            BombSupportOn = c.Bind("Bomb", "SupportEnabled", true, "Bomb runs by aircraft that also carry air-to-ground missiles: a sized missile salvo at missile air defence covering the run-in (from outside its reach), timed shots at gun air defence near the aim point.");
            PinnaclePoint = c.Bind("Logistics", "PinnaclePoint", "", "Test only: Air Assault picks only landing points within 400 m of this map point, \"x,z\" (empty: off).");
            PinnacleMinSlope = c.Bind("Logistics", "PinnacleMinSlope", 10f, "Test only, with PinnacleTest: smallest slope (deg) a landing point may have.");
            PinnacleMaxSlope = c.Bind("Logistics", "PinnacleMaxSlope", 20f, "Test only, with PinnacleTest: largest slope (deg) a landing point may have (25 is the hard limit).");
            HeavyCargoT = c.Bind("Logistics", "HeavyCargoT", 12f, "Tilt-wing Air Assault: a vehicle aboard this heavy (t) or more flies the heavy approach (gentler braking, higher until the hover).");
            HeavyBrakeDecel = c.Bind("Logistics", "HeavyBrakeDecel", 2f, "Tilt-wing heavy approach: braking rate on the approach (m/s^2). The normal approach brakes at 4.");
            HeavyBrakeAgl = c.Bind("Logistics", "HeavyBrakeAgl", 15f, "Tilt-wing heavy approach: height above ground held while braking, until the hover (m). The normal approach comes down to 6.");
            HeavyHoverKt = c.Bind("Logistics", "HeavyHoverKt", 25f, "Tilt-wing heavy approach: speed (kt) at which the hover onto the point takes over. The normal approach hands over at 43.");
            HeavyExtraAgl = c.Bind("Logistics", "HeavyExtraAgl", 15f, "Tilt-wing heavy approach: extra height (m) added to the low transit and run-in (30 and 20 m normally); the heavy load sags toward the ground.");
            HeavyCommitM = c.Bind("Logistics", "HeavyCommitM", 900f, "Tilt-wing heavy approach: distance before the landing point where braking starts (m). The normal approach commits at 1950.");
            AFV6Datalink = c.Bind("Ground", "AFV6Datalink", true, "AFV6 AT: its AGM-48 launcher takes targets from the data link (anything the side knows inside its firing cone and range), no line of sight needed.");
            AirdropAfterFails = c.Bind("Logistics", "AirdropAfterFails", 2, "Air Assault: after this many failed landing attempts the next landing point is flown as an airdrop pass (0 = always airdrop, for testing).");
            HeloRocketsLevel = c.Bind("Logistics", "HeloRocketsLevel", true, "Helicopter AI fires rockets (unguided and laser) only with the nose level or up, so they never fire down into the terrain.");
            TrackLog = c.Bind("Logistics", "TrackLog", false, "Audit logging: one TRACK line every 10 s per AI aircraft (mode, state, target, goal, weapons, fuel, water).");
            PitchSmoothing = c.Bind("Logistics", "PitchSmoothing", true, "Tilt-wing and helicopter AI: smooth out the stock autopilot's pitch oscillation (terrain-warning push applied once, warning fades instead of snapping off, tilt-wing waypoint smoothed, hold height changes smoothly).");
            PitchTrace = c.Bind("Logistics", "PitchTrace", false, "Test only: log each tilt-wing / helicopter aircraft's pitch swings once a minute (stock aircraft too).");
            ApproachTrace = c.Bind("Logistics", "ApproachTrace", false, "Test only: log height, speed and climb once a second on Air Assault approaches.");
            PinnacleTest = c.Bind("Logistics", "PinnacleTest", false, "Test only: Air Assault picks only landing points on 10-20 degree slopes (pinnacle landings).");
            RampReverse = c.Bind("Logistics", "RampDriveOff", true, "Vehicles unloaded down a helicopter ramp drive straight off it, then turn left or right out of the ramp line and hold there until the helicopter leaves (on a pinnacle landing this replaces the helicopter sliding downhill after each one).");
            LandVehicles = c.Bind("Logistics", "LandVehicles", true, "Helicopters land combat vehicles at a terrain-masked landing zone near the fight instead of airdropping them.");
            LandMinEnemyKm = c.Bind("Logistics", "LandMinEnemyKm", 2.5f, "Minimum distance from the landing zone to the nearest known enemy (x1.5 below skill 0.75).");
            LandMaskMargin = c.Bind("Logistics", "LandMaskMargin", 30f, "Height above the landing zone (and 40 m + this over the last km of the approach) that must stay hidden from known enemies.");
            DropAltitude = c.Bind("Logistics", "DropAltitude", 210f, "Parachute cargo drops (helicopter vehicle, repair and naval supply drops, cargo plane airdrops): drop-run height above ground in m. Stock flies 200.");
            BombInfraBonus = c.Bind("Bomb", "InfraBonus", 1.5f, "Bomb carriers with missiles that can saturate the air defence there: score multiplier for infrastructure clusters (factories, airfield buildings, bunkers).");
            NukeOn = c.Bind("Nuke", "Enabled", true, "An aircraft with a nuclear store aboard flies only for that weapon: targets worth it, safe release, egress.");
            NukeSkillBonus = c.Bind("Nuke", "SkillBonus", 0.4f, "While a nuclear store is aboard, skill x (1 + this), capped at 2; back to the base skill when it is gone.");
            NukeInterceptPenalty = c.Bind("Nuke", "InterceptPenalty", 1f, "Known gun air defence / warships covering the aim point: bombs hold until they are gone (0 = ignore); missiles lose 0.5 x this x count of the value.");
            NukeValueFactor = c.Bind("Nuke", "ValueFactor", 3f, "An aim point is worth a nuclear store when the enemy value inside the lethal radius is at least this x (carrier value + weapon cost).");
            NukeFriendlyMargin = c.Bind("Nuke", "FriendlyMargin", 1.2f, "No release when a friendly unit or our airbase is within this x the lethal radius of the aim point.");
            NukeEscapeFactor = c.Bind("Nuke", "EscapeFactor", 0.7f, "Bombs: release only when we can be this x the lethal radius away when it goes off.");
            BaseDefenceOn = c.Bind("BaseDefence", "Enabled", true, "A known enemy ship or air defence whose reach covers one of our airbases: priority target for those who outreach it, low departure straight away from it, landing diverts, light aircraft keep out of its reach.");
            BaseDefencePriority = c.Bind("BaseDefence", "Priority", 4f, "Score multiplier for the threat covering our base, for aircraft whose weapon outreaches it.");
            BaseDepartHeight = c.Bind("BaseDefence", "DepartHeightM", 80f, "Height above ground for the departure leg away from the covering threat.");
            HeloRtbOn = c.Bind("Helo", "RtbWhenNothingInReach", true, "A helicopter with no target and no known enemy on its own island group lands to free its slot.");
            HeloMaxWaterCrossKm = c.Bind("Helo", "MaxWaterCrossKm", 8f, "Islands joined by water gaps up to this many km count as one group a helicopter may work (Ignus: near gaps 2-6 km, far ones 12 km and more).");
            WaterOn = c.Bind("Water", "Enabled", true, "Open water counts as danger: targets across open water score lower, so aircraft work the targets on their own island or landmass first.");
            WaterCostPerKm = c.Bind("Water", "CostPerKm", 0.25f, "Target score divided by (1 + CostPerKm x km of open water on the way); 0.25 halves a target 4 km across water.");
            WaterFastJetFactor = c.Bind("Water", "FastJetFactor", 0.25f, "Share of the water cost for aircraft that are not helicopters or light attack types.");
            WaterLightTypes = c.Bind("Water", "LightTypes", "Cricket,UL-2,Compass", "Fixed-wing types (name contains) that pay the full water cost, like helicopters.");
            SeaNoTargetGuard = c.Bind("Helo", "LandNotSea", true, "Helicopters: no aimless no-target flights out over open water (back to base instead), and ships far out at sea that outrange us are left to the anti-ship aircraft.");
            DetectLog = c.Bind("Logistics", "DetectLog", !Plugin.ReleaseBuild, "Audit logging: a DETECT line when a side first knows an enemy unit, with the nearest friendly unit as the likely spotter and whether it was on armed recon; LOST and per-aircraft SUMMARY lines.");
            PushByClass = c.Bind("Detour", "PushByClass", false, "Also push with single-propeller light attackers (Cricket, UL-2) while they still carry stand-off weapons (the 0.9.6 rule).");
            PushMaxRangeKm = c.Bind("Detour", "PushMaxRangeKm", 8f, "An aircraft pushes once every air-to-ground weapon it has left reaches no further than this (rockets, gun pods, guns).");
            DetourOn = c.Bind("Detour", "Enabled", true, "Light attackers (Cricket, Cavalier, UL-2) take a riskier terrain-masked approach from our side instead of a long detour around SAM rings, and attack targets of opportunity on the way.");
            DetourMaxKm = c.Bind("Detour", "MaxKm", 8f, "A release point farther than this (km) counts as a detour when it is also more than Ratio x the direct distance to the target. Set for a 175 m/s aircraft (Cricket); scaled by top speed (x0.5 to x2.5).");
            DetourRatio = c.Bind("Detour", "Ratio", 1.6f, "Flight to the release point divided by direct distance to the target above which it counts as a detour.");
            LayerOn = c.Bind("Layer", "Enabled", true, "Peel the onion: targets behind other known threat rings score lower, the outer layer goes first.");
            LayerRingPenalty = c.Bind("Layer", "RingPenalty", 1.5f, "Score divided by (1 + RingPenalty x threat rings crossed on the way to the release point).");
            SamFirstOn = c.Bind("SamFirst", "Enabled", true, "Hunt a radar SAM that covers our targets before the targets.");
            SamFirstSeadOnly = c.Bind("SamFirst", "SeadOnly", true, "Only SEAD shooters hunt it: anti-radiation missiles, jammer pods, or a saturating salvo with a clear path.");
            SamFirstMinMissiles = c.Bind("SamFirst", "MinMissiles", 8f, "Guided missiles that count as a saturating salvo for SeadOnly.");
            ExpendableOn = c.Bind("Expendable", "Enabled", true, "Q-4D Hammerhead flown as an expendable aircraft that pushes into danger for its shot.");
            EscortShareKm = c.Bind("Escort", "ShareKm", 5f, "Another helicopter escorting within this distance of the convoy keeps us off it.");
            EscortHoldS = c.Bind("Escort", "HoldSeconds", 150f, "Escort released this long after the last known danger near the convoy.");
            EscortDangerGroundKm = c.Bind("Escort", "DangerGroundKm", 15f, "Enemy ground unit this close to the convoy = danger.");
            EscortDangerAirKm = c.Bind("Escort", "DangerAirKm", 30f, "Enemy aircraft this close to the convoy = danger.");
            IrDiscipline = c.Bind("IR", "Enabled", true, "IR missile shot discipline (skill 0.5 and up).");
            IrRearKmHigh = c.Bind("IR", "RearKmSkill1", 4f, "Skill 1+: IR shot from the rear quarter inside this range.");
            IrSnapKmHigh = c.Bind("IR", "SnapKmSkill1", 2f, "Skill 1+: IR snap shot inside this range from any aspect.");
            IrRearKmMid = c.Bind("IR", "RearKmSkillHalf", 6f, "Skill 0.5-1: rear-quarter range.");
            IrSnapKmMid = c.Bind("IR", "SnapKmSkillHalf", 3f, "Skill 0.5-1: snap-shot range.");
            IrRearAspect = c.Bind("IR", "RearAspectDeg", 120f, "Aspect (deg, 180 = on its tail) that counts as the rear quarter.");
            IrAnyAspectHigh = c.Bind("IR097", "AnyAspectFracSkill1", 0.6f, "Skill 1+: IR shot from any aspect inside this fraction of the missile's rated range.");
            IrAnyAspectMid = c.Bind("IR097", "AnyAspectFracSkillHalf", 0.45f, "Skill 0.5-1: same.");
            IrRearFracHigh = c.Bind("IR097", "RearFracSkill1", 1f, "Skill 1+: rear-quarter IR shot inside this fraction of rated range.");
            IrRearFracMid = c.Bind("IR097", "RearFracSkillHalf", 0.85f, "Skill 0.5-1: same.");
            LaserDefenceOn = c.Bind("LaserDefence", "Enabled", true, "Aircraft lasers (Medusa, Mercator, P220 Primrose, Wild Vepr) are run by their own crew like a crewed turret: missiles aimed at us first, then missiles aimed at friendly aircraft in reach, then other targets in reach. The pilot never selects or steers for the laser.");
            LaserMaxKm = c.Bind("LaserDefence", "MaxKm", 10f, "The laser crew engages only inside this range (km), or the weapon's own range if shorter.");
            LaserMinCharge = c.Bind("LaserDefence", "MinCharge", 0.5f, "The laser holds fire when the capacitor charge falls under this fraction, so ECM keeps the rest.");
            LaserResumeCharge = c.Bind("LaserDefence", "ResumeCharge", 0.6f, "After holding fire, the laser resumes once the charge is back to this fraction.");
            OppAamOn = c.Bind("OpportunityAAM", "Enabled", true, "Any aircraft carrying AAMs shoots enemy aircraft and helicopters its side tracks when they are inside the launch envelope, whatever it is doing (egress, reposition, strike run, RTB). Replaces SelfDefence.");
            OppAamPerPass = c.Bind("OpportunityAAM", "MissilesPerTargetPerPass", 2f, "At most this many opportunistic AAMs at one target per pass.");
            OppAamPassS = c.Bind("OpportunityAAM", "PassSeconds", 45f, "A pass on one target lasts this long.");
            OppAamTurnDeg = c.Bind("OpportunityAAM", "MaxTurnDeg", 60f, "Fixed-wing aircraft turn up to this far off the current heading (6 s at most) to bring a target into the launch cone.");
            OppAamSpacing = c.Bind("OpportunityAAM", "SpacingSeconds", 3f, "Seconds between opportunistic AAM shots.");
            BankCapLow = c.Bind("Bank", "LowCapDeg", 60f, "Bank limit in low plugin turns.");
            BankCapSinking = c.Bind("Bank", "SinkingCapDeg", 45f, "Bank limit in low plugin turns while sinking.");
            EcmHoldOn = c.Bind("Ecm", "HoldThroughNotch", true, "Keep ECM on through the notch against an active radar missile.");
            EcmReserve = c.Bind("Ecm", "ReserveCharge", 0.15f, "ECM charge (0-1) kept back for the next missile when a second one is inbound.");
        }
    }
}
