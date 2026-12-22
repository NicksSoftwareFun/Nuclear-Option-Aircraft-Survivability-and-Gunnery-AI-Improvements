First full release of Aircraft Survivability and Gunnery AI Improvements for Nuclear Option 0.35.2 (BepInEx 5).

Install: put AIPilotTuning.dll in Nuclear Option\BepInEx\plugins\ (replace the old one).
Toggle: Settings > Gameplay > "Improved AI pilots". F8 while spectating an AI aircraft shows its decision log (closed by default). Full log: BepInEx\AIPilotTuning.log.

Highlights since v0.8.4:
- AI pilots react to gunfire aimed at them, not only to missiles, and keep out of view of gun air defence unless terrain hides the approach.
- Side-wide danger map: aircraft avoid places where their side has recently been losing aircraft.
- Glide bombs released from real standoff range, worked out from each bomb's own aerodynamics.
- Heavy bombs go after buildings; anti-ship missiles after ships, buildings and fixed air defence.
- Medusas jam the radars threatening friendly aircraft and take on warships with ARADs.
- Bank-limited low turns, ground and speed guards, no more endless circling over a base inside a SAM ring.
- Attack helicopters fire missiles before guns, unmask properly, and side-gun gunships fly straight firing passes.

Host only in multiplayer. Aircraft whose mission unit name contains "vanilla" keep the stock AI.
