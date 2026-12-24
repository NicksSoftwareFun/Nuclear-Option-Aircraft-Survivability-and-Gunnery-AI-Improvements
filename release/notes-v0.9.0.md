Aircraft Survivability and Gunnery AI Improvements v0.9.0 for Nuclear Option 0.35.2 (BepInEx 5).

Install: put AIPilotTuning.dll in Nuclear Option\BepInEx\plugins\ (replace the old one).
Toggle: Settings > Gameplay > "Improved AI pilots". F8 while spectating an AI aircraft shows its decision log (closed by default). Full log: BepInEx\AIPilotTuning.log.

Changes since v0.8.70:

**Air Assault: helicopter vehicle landings (Ibis and Tarantula)**
- Helicopters carrying combat vehicles land them at a terrain-masked landing zone near the fight instead of airdropping them (`Logistics.LandVehicles`, on by default). The zone has terrain between it and every known enemy air defence and armed ground unit, is at least `Logistics.LandMinEnemyKm` (2.5 km) from the nearest known enemy, and the last kilometre of the approach is masked too. No masked zone: hold low out of reach and plan again, never the stock 200 m airdrop.
- Each landing has a planned point, a landing heading and a commit point on a straight run-in line, the air assault version of a weapons release point. The aircraft flies a masked route to the start of the run-in, runs in low and takes full control at the commit point: brake to a hover over the point (Ibis: pusher fans in reverse; Tarantula: nacelles to VTOL on a longer run-in), yaw to the heading, set down and unload.
- Stopped a little early or late, within 300 m, on a spot that passes every landing check: it lands there.
- A missed run-in line gets a new, shorter line from where the aircraft is, not a trip back to the start.
- From the hover onto the point, nothing breaks the landing off; the priority is getting the cargo out.
- Pinnacle landings: on slopes over 8 deg it holds a low hover, nose downhill and ramp uphill, and unloads down the ramp. Slopes are approached from below so the hill masks the run-in. After each vehicle leaves, the aircraft slides forward downhill so the next one rolls onto clear ground.
- Over a crest it descends on power instead of pitching down, so the speed stays down on the approach.
- Exit: once the cargo is out and clear of the aircraft, a full-power lift-off, a turn back along the approach line, out low to safety, then home. No convoy or armed-recon tasking until it is clear.

**Helicopters**
- The Tarantula never flies convoy escort.
- Obstacle avoidance: tuned helicopters and tilt-rotors under 200 m see structures (bridges, pylons, towers, buildings) ahead along their flight path and climb 25 m over them.

**Departures and nuclear weapons**
- A departure from an airbase covered by enemy air defence prefers a heading whose 3 km and 6 km points are hidden from it by terrain.
- The GPO-N is treated as a guided glide bomb that flies to the locked unit. With gun air defence covering the target, the bomb is locked on a proxy target clear of the guns, or a standoff salvo that outranges the guns kills them first.
- A high-release nuclear bomb climbs to the release height on the way in and holds it while it has no target, so it is level at height at the release window. A pass that cannot release extends back out and comes round at height instead of circling the aim point.
- Ships shooting our munitions down no longer raise their priority as a target (ships intercept munitions as a matter of course).

**Known issue**
- Dual LCV25 loads in the Tarantula may not unload cleanly on slopes: the first truck can stop at the foot of the ramp and block the second. A fix is planned.

**Logging**
- The log header shows a short checksum of the loaded DLL.
