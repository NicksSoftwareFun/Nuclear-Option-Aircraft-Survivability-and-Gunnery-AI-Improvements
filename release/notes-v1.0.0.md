Aircraft Survivability and Gunnery AI Improvements v1.0.0 for Nuclear Option 0.35.2 (BepInEx 5).

Install: put AIPilotTuning.dll in Nuclear Option\BepInEx\plugins\ (replace the old one).
Toggle: Settings > Gameplay > "Improved AI pilots". F8 while spectating an AI aircraft shows its decision log (closed by default). Log: BepInEx\AIPilotTuning.log.

Changes since v0.9.4:

Laser rockets and rocket salvos:
- Helicopters fire laser rockets (Lynchpin) in a counted salvo sized like the fixed-wing one, stop firing when the nose is more than 10 deg off, and remask once the last rocket should have arrived. Before, the stock logic fired one every 2.5 s while aligned.
- Saturation attacks against a target covered by point defence may use the full rocket load. The salvo goes at the best unit in the cluster: the most value per rocket needed, with units that shoot down munitions counted double.
- Helicopters fire rockets only with the nose level or up, so rockets no longer go into the terrain in front of them. Laser rockets are used on ground targets only.

Push and detour rules:
- An aircraft whose remaining air-to-ground weapons are all short range (rockets, gun pods, guns) switches to a bolder terrain-masked push and attacks targets of opportunity on the way (`[Detour] PushMaxRangeKm`).
- Light attackers (Cricket, Cavalier, UL-2) take a riskier terrain-masked approach from our side instead of a long detour around a SAM ring. The detour limits scale with the aircraft's top speed, so a faster aircraft such as the Brawler accepts a longer flight to a safe release point (`[Detour]`).
- Every direct attack (armed recon, stock laser-guided runs, StartAttack) checks its release point the way the planner does: inside a known SAM's envelope, a SAM target that outranges our weapon, or a release point covered by another known missile SAM. A blocked attack goes to the planner instead.
- With flares under 15 %, an aircraft no longer fights through an IR missile and evades instead.

Air-to-air:
- Any aircraft carrying air-to-air missiles shoots enemy aircraft and helicopters its side tracks once they are inside the launch envelope, whatever it is doing (egress, repositioning, strike run, return to base). Fixed-wing aircraft turn up to 60 deg for a short time to bring a target into the launch cone (`[OpportunityAAM]`).
- A new IR shot rule by aspect and range: any aspect inside 60 % of the missile's rated range, rear quarter out to the full range at skill 1 and above (`[IR097]`).
- An aircraft under fire from an enemy aircraft's gun replies with its missiles instead of only egressing.

Aircraft lasers:
- The lasers on the EW-25 Medusa, C-75 Mercator, P220 Primrose and SAH-24 Wild Vepr are run by their own crew member like a crewed turret, in any pilot state. Targets in order: missiles aimed at the aircraft, missiles aimed at friendly aircraft within reach, then the best other target within reach. The pilot never selects or steers for the laser.
- The laser crew engages only within 10 km (or the weapon's own range if shorter) and holds fire when the capacitor falls under 50 %, so ECM keeps the other half. It resumes at 60 % (`[LaserDefence]`).

Logging:
- The log is lean by default: the main decisions only, for bug reports. `[Logging] Verbose` turns on every line, including stock aircraft and the high-volume bank, power, threat and mode lines. `[Logistics] DetectLog` adds a line for each enemy unit a side detects.
- Plugin lines no longer go to BepInEx\LogOutput.log unless `[Logging] CopyToBepInExLog` is on (warnings and errors always do).
- AIPilotTuning.log is renamed to AIPilotTuning.old.log when it passes `[Logging] MaxLogMB` (5 MB), so it never grows without limit. A 45 min Escalation match with 10 AI a side writes about 1.3 MB with the default settings.
- Laser lines report a missile as destroyed only when the laser was firing on it; otherwise they say it was lost while holding fire or gone for another reason.

Test results:
In one 45 min Escalation match with 10 AI aircraft a side against the same match on v0.9.6 (both sides tuned), losses went from 91 to 81, enemy ground units destroyed from 187 to 210 and kills per loss from 1.55 to 1.72. This is one match each, so treat it as a guide only.
