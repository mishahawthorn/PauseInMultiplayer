# Pause Time in Multiplayer (Stardew Valley SMAPI mod) 

> [!IMPORTANT]  
> This fork has been updated to be compatible with Stardew Valley 1.6 and SMAPI 4.0

This is a non-intrusive mod that pauses time in multiplayer games when all players meet the conditions that would pause time if they were in a single-player game. A few other mods exist on here with this functionality, but they had some bugs and lack of implementation that jorgamun wasn't happy with so jorgamun made this one.

[NexusMods](https://www.nexusmods.com/stardewvalley/mods/21327)

## Additional Features

* Stops food and drink buffs from ticking down while the game is paused.
* Locks monster positions and player health while paused.
* Slows down clock time if all players are in the Skull Cavern as it does in single-player.
* Displays a subtle X graphic over the game clock to better indicate when time is paused.
* Vote pause function, where if all players vote to toggle pause (default key: Pause/Break) then the game will pause until one of them votes to toggle pause again.
* Pause override hotkey (default: Scroll Lock), allowing the host to manually toggle pausing the game regardless of status or votes
* Optional setting to pause time when any player is in a cutscene (disabled by default)
* Optional "any player pauses" mode and "any single vote pauses" mode for less strict groups
* Optional energy-regen lock while paused, and a dedicated-server mode that ignores the host's pause state

### Fixes in 1.9.0

* Fixed the most-reported crash (`NullReferenceException` in `UpdateTicking`) on modded/cutscene maps such as the Ridgeside Valley cable car and certain heart events, which could also leave time permanently frozen.
* Added a safety net so an unexpected error can never leave the clock stuck (the recurring "time stuck at 6/7 AM, can't unpause" reports).
* Fixed guests dropping to 1 HP when entering the quarry mine or via the Skull Cavern Invasion event.
* Fixed split-screen / local co-op, where players previously shared one set of state (e.g. a shared vote), via per-screen state.


Each player must have this mod installed for it to function properly.
If each player meets any of the following conditions then time is paused:

* has a menu open
* is engaged in dialogue
* is shopping
* is processing geodes
* is in the animation of pulling crops
* is changing map locations
* is in an event
* is reeling in fish
* is playing an arcade game
* is playing darts
* is playing the crane game
* is watching a movie
* is gambling
* is being asked to use an item (such as eating food)

Time will also pause while all players have voted to or while the host has used their pause override hotkey, in addition to these conditions. If the host has enabled it, time will also pause when any player is in a cutscene.

The game clock will stop advancing when time is paused. NPCs, farm animals, and monsters will lock positions.

Monsters and player hitpoints lock as of 1.4.0.
This feature is new and while I've tested it, if you have any bugs please let me know!

## Installation Instructions

1. Install the latest version of [SMAPI](https://smapi.io/) (4.0.0 or higher)
2. Download the [latest release](https://github.com/mishahawthorn/PauseInMultiplayer/releases) and extract the contents of PauseInMultiplayer.zip to your `StardewValley/Mods` folder for every player (take care to use the same version for every player also)


Optional Configuration
Included with the mod is config.json, which allows you to set different values depending on your preference.
This may be configured by manually editing the file or by using Generic Mod Config Menu.
```json
{
  "ShowPauseX": true, //change to false if you don't want to display the X graphic when paused
  "FixSkullTime": true, //change to false to disable the Skull Cavern time fix (host only)
  "FixSkullTimeAnyPlayer": false, //true: slow Skull Cavern time if ANY player is down there (host only)
  "DisableSkullShaftFix": false, //change to true to disable hp fix for dropping down shafts
  "LockMonsters": true, //change to false to disable monster and hp locking (host only)
  "LockEnergy": false, //true: stop energy regenerating (e.g. in bed) while paused (host only)
  "AnyCutscenePauses": false, //change to true to pause for all cutscenes (host only)
  "AnyPlayerPauses": false, //true: pause if ANY single player meets a pause condition (host only)
  "IgnoreHostPauseState": false, //true: ignore the host's own pause state, for dedicated-server setups (host only)
  "EnableVotePause": true, //change to false to disable pause voting (host only)
  "VoteAnyPlayer": false, //true: any single vote pauses, instead of requiring a unanimous vote (host only)
  "VotePauseHotkey": "Pause", //change to whatever hotkey you want to toggle vote pause
  "EnablePauseOverride": true, //change to false to disable pause override hotkey (host only)
  "PauseOverrideHotkey": "Scroll", //change to whatever hotkey to pause override (host only)
  "JoinVoteMatchesHost": true, //true: joining players inherit the host's current vote (host only)
  "DisplayVotePauseMessages": true //change to false to disable showing vote messages
}
```

All of these can also be set in-game via Generic Mod Config Menu.

## Building & Testing

The toolchain is pinned with [mise](https://mise.jdx.dev/). With mise installed:

```sh
mise install        # installs the pinned .NET 6 SDK
mise run build      # builds the mod (ModBuildConfig auto-detects your Stardew Valley install)
mise run test       # runs the unit tests
```

Without mise, any .NET 6 SDK works: `dotnet build` / `dotnet test`.

### Tests

The pause-decision logic lives in `PauseDecider.cs`, a pure class with no Stardew Valley
or SMAPI dependencies. Unit tests in `PauseInMultiplayer.Tests` cover the pause rules
(all-players-ready, vote, host override, any-cutscene) and the Skull Cavern checks. Because
the test project links `PauseDecider.cs` directly rather than referencing the mod assembly,
the tests build and run without the game installed, including on CI (see
`.github/workflows/ci.yml`).

Run just the tests directly:

```sh
dotnet test PauseInMultiplayer.Tests/PauseInMultiplayer.Tests.csproj
```

The remaining per-tick world mutation (freezing NPCs, locking monsters/health, buff
durations) reaches into the live game and isn't unit tested; verify those changes manually
in a multiplayer session.

## Credits

Forked from original creator's **jorgamun**'s mod, which can be found on [GitHub](https://github.com/jorgamun/PauseInMultiplayer) and [NexusMods](https://www.nexusmods.com/stardewvalley/mods/10328).