Aircraft Survivability and Gunnery AI Improvements
==================================================

BepInEx 5 plugin for Nuclear Option 0.35.2. AI pilots plan attacks around
known air defences, defend against missiles properly, lead their gun shots,
use standoff and laser weapons sensibly, run aircraft lasers from their own crew station, stay to fight enemy aircraft
when they still have air-to-air missiles, employ nuclear weapons only on
targets worth them, give crewed helicopter turrets their own gunner, and land helicopter-borne
vehicles at terrain-masked landing zones, including pinnacle landings on slopes. No cheating: only tracks their own
side has and their own radar-warning bearings are used. Host only.

Install
-------
1. Install BepInEx 5 for Nuclear Option.
2. Put AIPilotTuning.dll in Nuclear Option\BepInEx\plugins\

Use
---
- Settings > Gameplay > "Improved AI pilots" turns it on or off.
- F8 while spectating an AI aircraft shows its decision log (closed by default).
- Log: BepInEx\AIPilotTuning.log (main decisions only; set [Logging] Verbose = true in the config for everything, capped at 5 MB)
- Aircraft whose mission unit name contains "vanilla" keep the stock AI.
