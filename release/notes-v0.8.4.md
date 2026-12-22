First public prerelease of Aircraft Survivability and Gunnery AI Improvements for Nuclear Option 0.35.2 (BepInEx 5).

Install: put AIPilotTuning.dll in Nuclear Option\BepInEx\plugins\.
Toggle: Settings > Gameplay > "Improved AI pilots". F8 while spectating an AI aircraft shows its decision log (closed by default). Full log: BepInEx\AIPilotTuning.log.

Highlights:
- AI pilots plan attacks around air defences their side knows about (no cheating), use terrain masking and pop-up attacks, and egress low away from threats.
- Proper radar notching with ECM timing, IR beaming with flares, helicopter notching.
- Standoff, laser-guided and gravity-bomb employment fixes.
- Gun runs lead their targets and fire only the selected gun.
- Aircraft with AAMs stay and fight nearby enemy aircraft.
- Helicopter convoy escort and armed reconnaissance; safer transport routing.

Host only in multiplayer. Aircraft whose mission unit name contains "vanilla" keep the stock AI.
