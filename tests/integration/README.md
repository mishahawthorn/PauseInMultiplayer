# Local multiplayer integration testing

Drives two (or more) real Stardew Valley + SMAPI instances on one machine over LAN
(`127.0.0.1`) and asserts Pause in Multiplayer's behaviour end-to-end. This is **local
only** — it launches the actual game and is not run in GitHub Actions.

## Layers

1. **Mod console commands** (`SelfTestCommands.cs`) — reachable from the SMAPI dev console:
   - `pim_status` — prints one `PIM_STATUS …` line of live pause state.
   - `pim_selftest` — asserts invariants, prints `PIM_SELFTEST …` lines + a
     `PIM_SELFTEST_SUMMARY passed=N failed=M …` line.
   - `pim_vote <on|off|toggle>` — set this player's vote without a keypress.
   - `pim_override <on|off|toggle>` — set the host override (host only).
   - `pim_menu <open|close>` — open/close a menu to drive this player's local pause condition.

2. **Scenario setup via SMAPI's built-in Console Commands mod** (already installed) — same
   stdin channel, no extra mods needed:
   - `world_settime 1200`, `world_setday`, `world_setseason`
   - `player_sethealth <n>`, `player_setstamina <n>`
   - `debug warp <Location> <x> <y>`, `debug skullCave` (warp into the Skull Cavern)
   See https://stardewvalleywiki.com/Modding:Console_commands

3. **Orchestrator** (`orchestrate.py`) — launches the instances, streams their tagged
   output, sends commands to each instance's stdin, and waits for `PIM_*` / SMAPI log
   lines to assert.

## Why these commands matter

A SMAPI console command handler runs on the game thread, so `pim_*` can read/mutate live
`Game1` state safely, and everything flows over one stdin pipe per instance — so a scenario
is just an ordered list of text commands the orchestrator feeds and greps.

## Running

```sh
# defaults to the Steam macOS path; override with PIM_GAME_BIN
python3 tests/integration/orchestrate.py
```

The orchestrator launches a host and a client instance. **Hosting a save and joining an IP
are not SMAPI console commands**, so v1 pauses and asks you to do that once per run (load the
test save + Host on the first window; Join `127.0.0.1` on the second). Everything after — the
scenario setup, the pause toggles, and the assertions — is automated.

See `orchestrate.py`'s `scenario_*` functions for examples (both-in-menu pauses; single
player in menu does not pause; vote pause; override).

## Fully-unattended host/join (proposed, layer 2)

To remove the manual host/join step, the mod can auto-drive it from env vars at launch
(strictly env-gated, zero impact on normal play):

- `PIM_TEST_HOST=<saveFolderName>` → load that save and start hosting on LAN.
- `PIM_TEST_JOIN=<ip>` → join that address after the title screen.

This uses the same approach as the community "always-on server" / auto-load mods, but it is
version-fragile (title-menu/multiplayer internals) and must be validated in-game. Not yet
implemented — see the discussion in the PR.
