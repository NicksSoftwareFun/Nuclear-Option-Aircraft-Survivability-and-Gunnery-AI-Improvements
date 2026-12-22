# Nuclear Option: Aircraft Survivability and Gunnery AI Improvements

A BepInEx 5 plugin for Nuclear Option (0.35.2) that makes AI pilots fight smarter and stay alive longer, without giving them any information the player's side wouldn't have.

**Prerelease.** Expect balance changes between versions.

## What it changes

- **Threat awareness.** AI pilots plan attacks around the air defences their own side knows about. They pick release points outside known SAM rings, use terrain masking, pop up to fire, and egress low and away from threats instead of flying straight home over them.
- **Missile defence.** Faster, skill-scaled reactions. Radar missiles are beamed (notched) properly and ECM is used when it can actually break the lock. IR missiles are beamed so flares work. Helicopters notch radar missiles too.
- **Weapon employment.** Standoff weapons are fired from standoff range. Saturation attacks are used only against real point defence. Laser-guided time on station is used to bring other weapons onto targets in the area. Gravity bombs line up properly before release.
- **Gunnery.** Gun runs lead their targets, including air targets. Only the selected gun fires, so aircraft with mixed guns (like the Brawler's 57 mm and 20 mm) use the right ballistics.
- **Recon.** Eyeball Mk2s are launched down radar-warning bearings, nose level or up.
- **Air combat.** Aircraft with air-to-air missiles left stay and fight nearby enemy aircraft instead of heading home to land.
- **Helicopters and transports.** Attack helicopters escort friendly convoys or fly armed reconnaissance. Transports route around known air defences and pick safer landing zones.
- **Skill matters.** The unit skill slider (times the faction air-skill multiplier) changes how well pilots fly. Low-skill pilots stay aggressive and die more; high-skill pilots are sharper, not more timid.

### Rules it follows

- **No cheating.** Pilots only use tracks their own side has and their own radar-warning bearings.
- **Host only.** In multiplayer only the host runs it.
- **Ground vehicle AI is unchanged.**
- **Mission override.** Aircraft whose mission unit name contains `vanilla` keep the stock AI, so missions can compare both.
- **Modded content.** Behaviour is driven by weapon and aircraft data, so modded aircraft and weapons are handled too.

## Install

1. Install [BepInEx 5](https://github.com/BepInEx/BepInEx/releases) for Nuclear Option.
2. Download `AIPilotTuning.dll` from the [latest release](../../releases).
3. Put it in `Nuclear Option\BepInEx\plugins\` (a subfolder is fine).

## Using it

- **Turning it on and off.** Use **Settings > Gameplay > "Improved AI pilots"**. Off means every aircraft flies the stock AI.
- **Decision log.** AI decisions for both stock and improved aircraft are written to `BepInEx\AIPilotTuning.log`.
- **Spectator window.** Press **F8** while spectating an AI aircraft to show or hide a live log of what it is doing. It is closed by default.
- **Config file.** Settings are in `BepInEx\config\nick.nuclearoption.aipilottuning.cfg`.

## Building

The project is `plugin/AIPilotTuning.csproj` (.NET Framework 4.7.2). It references the game and BepInEx DLLs from the default Steam install. Two ways to point it elsewhere:

- Pass `-p:GameDir="<your Nuclear Option folder>"`.
- Copy the DLLs into `plugin/lib`.

```
dotnet build plugin/AIPilotTuning.csproj -c Release
```

## License

MIT
