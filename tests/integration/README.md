# Local multiplayer integration testing

Drives two real Stardew Valley + SMAPI instances on one machine over LAN (`127.0.0.1`) and
asserts Pause in Multiplayer's behaviour end-to-end — the live, per-tick game mutation the
unit tests can't reach (clock freeze/recovery, per-player locks, cross-location null guards).
This is **local only**; it launches the actual game and is not run in GitHub Actions.

## Layers

1. **Mod console commands** (`SelfTestCommands.cs`), from the SMAPI dev console. Output is
   `PIM_*`-prefixed for the orchestrator to grep:
   - `pim_status` — one line of live state: `shouldPause`, `gameTimeInterval`, `timeOfDay`,
     `health`, `stamina`, `invincible`, `buffs`, `location`, plus per-player `pauseRequests` /
     `votes` / `events` / `inSkull`.
   - `pim_selftest` — asserts invariants; prints `PIM_SELFTEST …` lines + `PIM_SELFTEST_SUMMARY passed=N failed=M`.
   - `pim_vote <on|off|toggle>` / `pim_override <on|off|toggle>` — drive vote / host override.
   - `pim_menu <open|close>` — open/close a menu to drive this player's local pause condition.
   - `pim_config <Field> <on|off>` — set a host config bool at runtime and re-sync it (host only).
   - `pim_warp <Location> <x> <y>` — warp this player (to exercise location-dependent paths).

2. **Scenario setup via SMAPI's built-in Console Commands mod** (already installed), same stdin
   channel: `world_settime`, `player_sethealth`, `player_setstamina`, etc. See
   https://stardewvalleywiki.com/Modding:Console_commands

3. **Orchestrator** (`orchestrate.py`) — launches both instances, streams their tagged output,
   pipes commands to each stdin, and asserts on `PIM_*` lines.

A SMAPI console command handler runs on the game thread, so `pim_*` can read/mutate live `Game1`
state safely, and everything flows over one stdin pipe per instance.

## Host / join automation (`TestAutomation.cs`, env-gated)

Strictly env-gated so normal play is never affected:

- `PIM_TEST_HOST=<saveFolderName>` (e.g. `easef_372813580`) → load that save and host on LAN.
  **Reliable** (loads straight into a hosted world).
- The orchestrator drives the join via the `pim_join <ip> [auto]` console command (sent only
  once the host is confirmed in-world), replaying the real Co-Op → Join LAN → enter IP flow.
- Without `auto`, the client stops on the farmhand-selection screen and you **click a farmhand
  once** to finish.
- `PIM_TEST_AUTOSELECT=1` → fully unattended: the client auto-selects the first farmhand and
  joins with no human input.

It logs each step at WARN; `[test-automation] in-world` marks an instance fully loaded.

**The key subtlety:** the join must NOT set `Game1.multiplayerMode` to client early — the
game's `loadForNewGame` reads `MasterPlayer`, which on a client dereferences the not-yet-received
`serverHost` and NREs. The game flips `multiplayerMode` to client itself inside `setUpGame()` at
the end of the handshake, so the automation leaves it alone.

## Platform support

The spawn / terminal-IO / teardown layer is abstracted behind a `Transport` in `orchestrate.py`;
the game binary is auto-detected per OS (override with `PIM_GAME_BIN`). The `pim_*` commands,
scenarios, and assertions are OS-agnostic (just text over stdin/stdout).

- **macOS / Linux** — supported via a POSIX pseudo-terminal (`PtyTransport`). Linux uses the same
  `StardewModdingAPI` shell launcher and `SMAPI_USE_CURRENT_SHELL`; the Developer-Tools requirement
  below is macOS-only.
- **Windows** — not yet validated (`WindowsTransport` raises with guidance). It needs ConPTY
  (e.g. `pywinpty`) or a verified plain-pipe path, direct `StardewModdingAPI.exe` launch, and
  `taskkill`-based teardown — work that has to be iterated on a real Windows machine.

Note: end-to-end runs are inherently **local-only on a machine that owns the game** (DRM + a GL
display), on every OS — they can't run in CI. The game-free unit tests already cover CI.

## ⚠️ macOS Developer Tools requirement

The launch wrapper normally re-opens the game in a **new terminal window**, which drops the
`PIM_TEST_*` env vars and detaches stdin. The orchestrator forces it to stay in the launching
shell via `SMAPI_USE_CURRENT_SHELL=true`.

For that to work, **the terminal running the orchestrator must be allowlisted** in
**System Settings → Privacy & Security → Developer Tools** (add your terminal app, e.g. iTerm),
or macOS kills the game with `Killed: 9`. If "Developer Tools" isn't visible, run
`spctl developer-mode enable-terminal`, then restart. See
https://stardewvalleywiki.com/Modding:Installing_SMAPI_on_Mac

Run it from your own authorized terminal, not an automated shell.

## Running

The toolchain (including Python) is pinned via mise:

```sh
mise install          # one-time: pins the .NET SDK + Python
mise run mp-test      # fully unattended (auto-selects the farmhand)
mise run mp-test-manual   # same, but waits for one manual farmhand click
```

Override the save with `PIM_TEST_SAVE`, or the game binary with `PIM_GAME_BIN`. Running the
script directly also works: `PIM_TEST_AUTOSELECT=1 python tests/integration/orchestrate.py`.

### Test save fixture

The test save is version-controlled (gzipped) under `tests/integration/saves/<name>/`. Before
each run the orchestrator upserts it into the OS Saves directory
(`~/.config/StardewValley/Saves` on macOS/Linux, `%APPDATA%\StardewValley\Saves` on Windows), so
runs always start from a known state and in-game mutations (warps, HP/stamina) don't drift it. Set
`PIM_TEST_NO_SAVE_SYNC` to keep an existing save instead. To update the fixture, gzip the files
from your `Saves/<name>` folder into `saves/<name>/` and commit.

The harness also forces the instances into **windowed mode** and keeps them updating while
unfocused (`PIM_TEST_WINDOWED`, set automatically) — two local windows can't both be focused, and
the game otherwise pauses backgrounded instances, stalling the join.

The HOST auto-hosts and the CLIENT auto-joins. With `PIM_TEST_AUTOSELECT` it runs end-to-end with
no input; otherwise it prints `>>> ACTION: click a farmhand …` and waits for one click. Either way
the 9 scenarios then run and the game processes are torn down at the end.

## Scenarios

Each runs after the join, with state reset to a clean baseline between them:

- `idle_does_not_pause`, `single_menu_does_not_pause`, `both_menu_pauses_and_freezes_clock`
  — pause aggregation, and that the clock actually stops (`timeOfDay` unchanged).
- `unpause_recovers_clock` — **bug A**: closing menus releases the clock; time resumes (no permanent freeze).
- `vote_pause`, `host_override` — those triggers, live.
- `invincible_while_paused` — the monster/HP lock makes paused players invincible; cleared on unpause.
- `energy_lock_syncs` — `LockEnergy` propagates host→client when toggled at runtime.
- `no_crash_across_locations` — **bug B**: pausing with the guest in Town/Beach/Mountain/Forest
  doesn't throw (the `location.characters` null guards).

Not covered here: **bug D** (guest 1 HP on quarry/Skull Cavern entry) — its arithmetic is
unit-tested (`PauseMathTests`, the large-`levelsDropped` case); a live skull-cavern repro needs
a fragile mine-level warp and is left out.

### Quick manual smoke test of the host hook

```sh
SMAPI_USE_CURRENT_SHELL=true PIM_TEST_HOST=easef_372813580 \
  "/Users/misha/Library/Application Support/Steam/steamapps/common/Stardew Valley/Contents/MacOS/StardewValley"
```

You should see `[test-automation] hosting save '…'` then `… in-world`, loading straight into a
hosted session.
