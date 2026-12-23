Aircraft Survivability and Gunnery AI Improvements v0.8.70 for Nuclear Option 0.35.2 (BepInEx 5).

Install: put AIPilotTuning.dll in Nuclear Option\BepInEx\plugins\ (replace the old one).
Toggle: Settings > Gameplay > "Improved AI pilots". F8 while spectating an AI aircraft shows its decision log (closed by default). Full log: BepInEx\AIPilotTuning.log.

Changes since v0.8.48:

**Target choice and air defence**
- Outer threats first: each known threat ring crossed on the way to a release point divides the target's score by (1 + `Layer.RingPenalty` x rings), default 1.5. Deep hunts for radar SAMs are left to dedicated SEAD shooters (ARM carriers).
- Radar SAMs that keep firing are tracked per site; a committed run (push) whose last attempt drew no lock or launch gets a 30 s cooldown instead of 120 s.
- A missile is never the attack a threat is judged against; a radar guiding a missile at us counts as a launch, not a lock.
- `CONFIDENT EARLY RELEASE` now also applies to a land SAM launching from beyond 70% of its range (previously ships only). A launch while flying to the release point gives an early release in the widened window when one exists, otherwise the aircraft leaves the ring and drops that target for 3 min.
- Bomb SEAD: a fast jet (not light aircraft) with free-fall bombs may bomb a long-range radar SAM (reach 15 km or more) when it is not radiating, when the side has been losing aircraft around it, or when it is this aircraft's hunt site. Release points inside the SAM's own ring are allowed only where terrain hides them from it; every other known ring still excludes them.
- Ships: a ship is rated by its own weapons (a Shard next to a destroyer no longer shows the destroyer's 50 km reach). Ships that outrange the aircraft's non-anti-ship weapon score x0.02. Strike aircraft with mixed loads work the land targets instead of circling a carrier group.
- After 5 re-plans without a release point on one target (more than 12 s apart), the target is skipped for 5 min (`GIVE UP`).
- A stock bomb run (Bombing / Glide bombing) on one target with nothing released for 60 s is given up and the target skipped for 3 min.
- Recon hits far from the recon area (more than 20 km beyond its radius and 30 km away) are ignored.
- Covered airbases: a known enemy ship or air defence site whose reach covers one of our airbases gets a high priority from anyone who can hit it from outside its reach; aircraft departing a covered base stay on the deck heading away until out of reach; landing aircraft divert to an uncovered friendly base when there is one; light aircraft that cannot outrange it leave targets inside its reach alone.
- Open water: ground and ship targets that need a long flight over open water cost more; aircraft and missiles over water are not penalised.

**Nuclear weapons**
- An aircraft with a nuclear store aboard (GPO-N bombs, ALND-4, Piledriver) flies a NUKE sortie: it only employs that weapon, with a 40% skill bonus while it is aboard (`Nuke.SkillBonus`).
- Targets worth the weapon: airbases, frigates and larger warships, layered SAM sites, factory clusters of 2 or more. Vetoes: lone aircraft, friendlies or our own airbase within 1.2 x blast radius, no escape beyond 0.7 x blast radius, gun or ship point defence covering a bomb's aim point unless lobbed.
- Air defence covering the run-in is saturated first with the missiles aboard, salvo sized to the point defence around it (at least 2). `NUKE COMMIT` treats it as dead once the salvo is away and bombs on the same pass.
- GPO-N 1.5 kt: low, wings-level, full-power laydown from 15 km, released only where the chute opens; otherwise a high release with the 8 s arming time.
- GPO-N 250 kt (no chute, 16 s arming, 500 m airburst, 8.2 km blast): `NUKE HIGH` climbs to a release height that gives the arming time and carries the aircraft clear before the burst; `NUKE LOB` offsets the aim point toward us (up to 0.6 x blast radius) so the bomb lands outside the air defence's reach and still catches it.

**Conventional bomb runs**
- `BOMB SAT`: an aircraft with bombs and air-to-ground missiles fires missiles at gun air defence near the aim point, timed to arrive around bomb impact.
- `BOMB INFRA`: factory clusters and airfield buildings score x1.5 (`Bomb.InfraBonus`) when the missiles aboard can saturate the air defence there.
- `BOMB COMMIT` as for nuclear runs.

**Helicopters**
- Crewed gun turrets have their own gunner (any gun station with a turret traversing more than 15 deg: Tarantula, Chicane nose gun, Ibis door guns, Cricket dorsal gun). The gunner engages enemies in the gun's arc and reach with line of sight, known to our side or in plain view (ground 2.5 km, air 4 km), while the pilot flies the missile plan. Priority: AA units, soft vehicles, light armour; air targets closing on us, helicopters, other aircraft. Pilot-aimed pods (Chicane 25 mm, +-10 deg) are unchanged.
- No armed reconnaissance of an objective across open water or inside a known warship's reach; search points a warship covers are left out. Over open sea with no land within 8 km, a helicopter returns to base.
- Convoy escort is declined when the convoy is across more open water than the crossing limit, and given up for 2 min after a second launch from the same ground or ship launcher within 60 s that the helicopter cannot shoot back at.
- Never a gun run on a warship.

**Transport**
- Helicopter airdrops (combat vehicle, repair vehicle, naval supply) fly to the real drop point of `touchdownPlan`, with a 3 km straight drop run, and skip drop points inside known air defence.
- Parachute drop runs fly at `Logistics.DropAltitude` (210 m above ground; stock 200).

**Logging**
- F8 log header shows the unit's log id and Tacview id. KILL lines list what each aircraft destroyed, with which weapon and when.

Notes
- Config entries can be changed while the game runs (BepInEx config file, section names as above).
- The v0.8.70 bomb-run give-up and escort changes are newer than the last full match tests.
