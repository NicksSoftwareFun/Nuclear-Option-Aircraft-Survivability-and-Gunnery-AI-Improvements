Aircraft Survivability and Gunnery AI Improvements v0.9.4 for Nuclear Option 0.35.2 (BepInEx 5).

Install: put AIPilotTuning.dll in Nuclear Option\BepInEx\plugins\ (replace the old one).
Toggle: Settings > Gameplay > "Improved AI pilots". F8 while spectating an AI aircraft shows its decision log (closed by default). Full log: BepInEx\AIPilotTuning.log.

Changes since v0.9.0:

Fixes:
- Fixed AI planes circling on final after combat (thanks RAGessler, #2). The low-level bank limit stayed on after the plugin's attack modes ended, so the stock landing turn could not bank enough to line up.
- Air Assault: a helicopter that starts the mission on the ground or in a hover with vehicles aboard plans a landing point instead of unloading where it starts. A tuned transport never unloads on the ground within 3 km of its spawn unless it is on its own landing point. The objective can now be up to 150 km away (it was 40 km, which missed Terminal Control's objective).
- Air Assault: the structure check no longer mistakes Inverno terrain tiles and roads for buildings. Houses and small buildings no longer rule out a landing point.
- Air Assault: with no landing point available the helicopter orbits out of reach instead of flying to a fixed hold point, where the stock logic landed it gear up.
- Air Assault: vehicles drive straight off the ramp, then turn left or right out of the ramp line and hold there until the helicopter leaves. This replaces the slide downhill between vehicles on slopes and fixes the dual LCV25 known issue.
- Air Assault: collisions between the aircraft and the unloading vehicle stay off for every part of the airframe until the vehicle is clear. A 20 t AFV6 could hit the cargo bay and break the Tarantula.
- Heavy loads (12 t and up): higher transit and run-in heights, a terrain look-ahead over hill crests, gear down late, a 900 m commit point and the stock stop over the point, so loaded Tarantulas no longer sink into the ground or crawl in early.
- Obstacle checks run at the speeds helicopters fly on approach, and skip the aircraft's own gunner turret.
- Chicanes no longer hold AGM-48s they cannot fire because the gear is down.
- Fuel: jets cruise on transit legs and go to full power only near a threat; joker and bingo checks send aircraft home with enough fuel (`[Fuel]` section). Joker is 30 % or half the starting fuel, whichever is lower, so aircraft that spawn with little fuel no longer start the sortie on joker. Under joker, a give-up goes home instead of re-planning.
- Performance: the threat check behind the cruise/full-power choice runs once a second per aircraft instead of every frame.

Repeated failed attempts:
- After two failed Air Assault attempts, the next landing point is flown as an airdrop pass at the drop height. On the pass, an abort condition inside 1 km of the drop zone drops the cargo there; a missile further out means a short evade and the same drop zone (`Logistics.AirdropAfterFails`).
- Helicopters: three missiles in 90 s from a launcher they cannot hit back, while attacking something else, drop the target for 3 min and take them out of that launcher's reach. The same rule ends an armed-recon search.
- Helicopters pop up from a spot that is checked to have a view of the target, inside weapon range and outside known air defence. No such spot, or three blind pop-ups: the target is skipped for 3 min.
- HUNT orders on radar SAMs follow the SAM-first rule (anti-radiation missiles, jammer pods or a big salvo), and a site dropped for 3 min stays dropped.
- Fighters without ground weapons that keep chasing an aircraft into the same air defence go home after three tries in 5 min.
- Helicopter troop routes stay on the side they first turned to and never turn more than 90 deg away from the goal.
- Fuel bingo is logged once; the aircraft just heads home again after evading.

New:
- AFV6 AT launchers fire their AGM-48s at targets passed over the data link, out of their own line of sight (`Ground.AFV6Datalink`).
- Medusas strongly prefer jamming a radar that our anti-radiation missiles are flying at.
- Pitch smoothing for tilt-wing and helicopter AI (`Logistics.PitchSmoothing`): the terrain-warning push is applied once instead of every frame, the tilt-wing waypoint is smoothed, and hold heights change smoothly. Compound helicopters (Ibis) ease the pusher fans off when the nose is down near the ground and no longer cut them on/off on rotor droop.
- Gear: an aircraft flying in combat with its gear down raises it once clear of the ground.

Logging:
- POWER, FUEL JOKER, FUEL BINGO, GEAR UP, AIRDROP, BREAK OFF, RECON OFF and HUNT declined lines; fuel % in the F8 window.
