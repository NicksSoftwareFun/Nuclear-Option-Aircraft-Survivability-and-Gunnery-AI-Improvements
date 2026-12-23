Aircraft Survivability and Gunnery AI Improvements v0.8.48 for Nuclear Option 0.35.2 (BepInEx 5).

Install: put AIPilotTuning.dll in Nuclear Option\BepInEx\plugins\ (replace the old one).
Toggle: Settings > Gameplay > "Improved AI pilots". F8 while spectating an AI aircraft shows its decision log (closed by default). Full log: BepInEx\AIPilotTuning.log.

Changes since v0.8.33:

**Flight safety**
- Map-edge guard: aircraft flying out past the edge of the map turn back toward their destination.
- Turn commit: against an air target, a fighter commits to one turn direction until its nose is on the target. Two fighters flying side by side no longer keep reversing.

**Air combat**
- Long-range air-to-air missiles are held for shots inside an aspect-based no-escape range, not fired at maximum range.
- The chosen air-to-air missile is kept for the engagement instead of switching between missile types.
- No early release at air targets: early-release and pop-up logic applies only to ground and ship targets.
- Radar SAM rings: a fighter pushes in for a shot, takes it and leaves, with a time budget per skill level ([Push] config). Radar vehicles count with the range of the SAMs they direct.
- ECM is defensive only: it is held through the notch against an incoming active radar missile and not used before a launch.
- IR missile discipline (skill 0.5 and up): IR shots only from the rear quarter at short range, or as a close snap shot. Flares defeat head-on and long IR shots far more easily (IRSeeker aspect and range terms).
- Fighters with air-to-air missiles left stay in the fight while enemy aircraft are known nearby.
- A strike sortie (air-to-ground stores aboard) keeps its ground attack; an opportunistic air-to-air shot does not take it over.
- Fighter sorties do not fly gun runs into radar SAM rings.
- Q-4D Hammerhead: flown as an expendable aircraft that pushes further into danger to get its shot.

**Helicopters**
- One helicopter escorts a convoy, and only when enemy units are known near the convoy. Others fly armed reconnaissance instead.
- An escort releases the convoy 150 s after the last danger.
- One reconnaissance sweep per sortie. Armed-reconnaissance points over the sea are moved onto the nearest land.
- Near the ground, a helicopter turns onto a target instead of pitching nose-down to pivot.
- Re-masking starts only after a real missile or rocket launch, not after gun bursts.

**Results**
- One 30 minute Escalation match each, stock AI vs v0.8.46, same settings, both factions summed: aircraft lost 105 -> 68; crashes or losses with no enemy credit 12 -> 2; ground units and ships destroyed 128 vs 122.
- The v0.8.47 and v0.8.48 helicopter fixes are newer than that test. The v0.8.48 re-mask fix has not yet been run in a full match.


Host only in multiplayer. Aircraft whose mission unit name contains "vanilla" keep the stock AI.
