#!/usr/bin/env python3
"""Local multiplayer test orchestrator for Pause in Multiplayer.

Launches two real Stardew Valley + SMAPI instances, feeds console commands to each over stdin,
and asserts on their stdout (PIM_* lines from the mod's self-test commands). Local only — it
launches the actual game, so it cannot run in CI.

Usage:
    python tests/integration/orchestrate.py        # or: mise run mp-test

Env:
    PIM_GAME_BIN       path to the SMAPI launcher (auto-detected per OS if unset)
    PIM_TEST_SAVE      save folder to host (default: easef_372813580)
    PIM_TEST_AUTOSELECT set to run fully unattended (auto-select the farmhand)

Platform support:
    macOS / Linux : supported (POSIX pseudo-terminal transport).
    Windows       : not yet validated — see WindowsTransport / the README.
"""

import gzip
import os
import platform
import queue
import re
import shutil
import subprocess
import sys
import threading
import time


def detect_game_bin():
    """The SMAPI launcher path: PIM_GAME_BIN if set, else the default Steam location for this OS."""
    if os.environ.get("PIM_GAME_BIN"):
        return os.environ["PIM_GAME_BIN"]
    candidates = {
        "Darwin": ["~/Library/Application Support/Steam/steamapps/common/"
                   "Stardew Valley/Contents/MacOS/StardewValley"],
        "Linux": ["~/.steam/steam/steamapps/common/Stardew Valley/StardewModdingAPI",
                  "~/.local/share/Steam/steamapps/common/Stardew Valley/StardewModdingAPI"],
        "Windows": [r"C:\Program Files (x86)\Steam\steamapps\common\Stardew Valley\StardewModdingAPI.exe",
                    r"C:\Program Files\Steam\steamapps\common\Stardew Valley\StardewModdingAPI.exe"],
    }.get(platform.system(), [])
    for c in candidates:
        p = os.path.expanduser(c)
        if os.path.exists(p):
            return p
    return os.path.expanduser(candidates[0]) if candidates else ""


def saves_dir():
    """The Stardew Valley Saves directory for this OS."""
    if os.name == "nt":
        base = os.environ.get("APPDATA", os.path.expanduser(r"~\AppData\Roaming"))
        return os.path.join(base, "StardewValley", "Saves")
    return os.path.expanduser("~/.config/StardewValley/Saves")  # macOS + Linux


FIXTURE_DIR = os.path.join(os.path.dirname(os.path.abspath(__file__)), "saves")


def ensure_save(name):
    """Upsert the named save from the version-controlled (gzipped) fixture, so every run starts from a known
    state. Set PIM_TEST_NO_SAVE_SYNC to keep an existing save instead of overwriting it from the fixture.

    To update the fixture: gzip the files from your Saves/<name> folder into tests/integration/saves/<name>/
    (e.g. `gzip -c Saves/<name>/<name> > saves/<name>/<name>.gz`) and commit.
    """
    fixture = os.path.join(FIXTURE_DIR, name)
    if not os.path.isdir(fixture):
        sys.exit(f"Save fixture not found: {fixture}")
    target = os.path.join(saves_dir(), name)
    if os.environ.get("PIM_TEST_NO_SAVE_SYNC") and os.path.isdir(target):
        print(f"[setup] keeping existing save '{name}' (PIM_TEST_NO_SAVE_SYNC set).", flush=True)
        return
    os.makedirs(target, exist_ok=True)
    for fn in os.listdir(fixture):
        src = os.path.join(fixture, fn)
        if fn.endswith(".gz"):
            with gzip.open(src, "rb") as fi, open(os.path.join(target, fn[:-3]), "wb") as fo:
                shutil.copyfileobj(fi, fo)
        else:
            shutil.copy2(src, os.path.join(target, fn))
    print(f"[setup] synced save '{name}' from fixture -> {target}", flush=True)


GAME_BIN = detect_game_bin()
SAVE = os.environ.get("PIM_TEST_SAVE", "easef_372813580")

# Force the game instances into windowed mode so two local windows don't fight over fullscreen focus.
os.environ.setdefault("PIM_TEST_WINDOWED", "1")


class PtyTransport:
    """POSIX (macOS + Linux) transport: run the game under a pseudo-terminal.

    A PTY makes the game think it's at a real terminal, so it line-buffers and flushes its log in
    real time (a plain pipe block-buffers, hiding "in-world"/PIM_* lines until a 4KB chunk fills).
    SMAPI_USE_CURRENT_SHELL keeps the launch wrapper in this shell instead of re-opening a new
    terminal window (which would drop env vars and detach stdin).

    macOS note: the terminal running this must be allowlisted in
    System Settings > Privacy & Security > Developer Tools, or the game is killed with "Killed: 9".
    """

    def __init__(self, bin_path, env):
        import pty
        env = dict(env)
        env["SMAPI_USE_CURRENT_SHELL"] = "true"
        self.master, slave = pty.openpty()
        self.proc = subprocess.Popen(
            [bin_path, "--use-current-shell"],
            stdin=slave, stdout=slave, stderr=slave,
            env=env, close_fds=True,
            start_new_session=True,  # own process group, so close() can kill the wrapper AND its game child
        )
        os.close(slave)

    def read_chunk(self):
        try:
            return os.read(self.master, 4096)
        except OSError:
            return b""

    def write(self, data):
        os.write(self.master, data)

    def close(self):
        import signal
        try:
            pgid = os.getpgid(self.proc.pid)
        except Exception:
            pgid = None
        for sig in (signal.SIGTERM, signal.SIGKILL):
            if pgid is None:
                break
            try:
                os.killpg(pgid, sig)
                self.proc.wait(timeout=8)
                break
            except subprocess.TimeoutExpired:
                continue
            except Exception:
                break
        try:
            os.close(self.master)
        except Exception:
            pass


class WindowsTransport:
    """Windows transport — NOT YET VALIDATED.

    Windows has no os pseudo-terminal. To support it: launch StardewModdingAPI.exe directly (there is
    no shell wrapper, so no --use-current-shell / SMAPI_USE_CURRENT_SHELL), then either verify a plain
    pipe flushes the game's output line-by-line or drive it through ConPTY (e.g. the `pywinpty` package).
    Teardown needs `taskkill /T /F /PID` or a Win32 Job Object rather than killpg. Needs iterating on a
    real Windows machine.
    """

    def __init__(self, bin_path, env):
        raise NotImplementedError(
            "Windows is not validated yet — the spawn/IO/teardown layer needs ConPTY (pywinpty) or a "
            "verified plain-pipe path. See WindowsTransport and tests/integration/README.md.")


def make_transport(bin_path, env):
    return WindowsTransport(bin_path, env) if os.name == "nt" else PtyTransport(bin_path, env)


class Instance:
    """One running game process with a tagged, line-buffered output reader, over an OS transport."""

    def __init__(self, name, env_extra):
        self.name = name
        env = dict(os.environ)
        env.update(env_extra)
        self.transport = make_transport(GAME_BIN, env)
        self.lines = queue.Queue()
        self._reader = threading.Thread(target=self._pump, daemon=True)
        self._reader.start()

    # Terminal escape sequences SMAPI emits (ANSI colour + the OSC window-title sequence) — stripped so they
    # don't corrupt line splitting or break wait_for() regex matches.
    _ESCAPES = re.compile(r"\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)|\x1b\[[0-9;?]*[ -/]*[@-~]")

    def _pump(self):
        buf = ""
        while True:
            data = self.transport.read_chunk()
            if not data:
                break
            buf += self._ESCAPES.sub("", data.decode("utf-8", "replace"))
            while True:
                idx = min((i for i in (buf.find("\n"), buf.find("\r")) if i >= 0), default=-1)
                if idx < 0:
                    break
                line, buf = buf[:idx], buf[idx + 1:]
                if line:
                    self.lines.put(line)
                    print(f"[{self.name}] {line}", flush=True)

    def send(self, command):
        print(f"[{self.name}] <<< {command}", flush=True)
        self.transport.write((command + "\n").encode())

    def wait_for(self, pattern, timeout=120):
        """Block until a stdout line matches `pattern`; return the match or raise."""
        rx = re.compile(pattern)
        deadline = time.time() + timeout
        while time.time() < deadline:
            try:
                line = self.lines.get(timeout=deadline - time.time())
            except queue.Empty:
                break
            m = rx.search(line)
            if m:
                return m
        raise TimeoutError(f"[{self.name}] timed out waiting for /{pattern}/")

    def selftest(self):
        """Run pim_selftest and return the number of failures."""
        self.send("pim_selftest")
        m = self.wait_for(r"PIM_SELFTEST_SUMMARY passed=(\d+) failed=(\d+)")
        return int(m.group(2))

    def status(self):
        """Run pim_status and return its scalar fields as a dict (bracketed dict-fields are skipped)."""
        self.send("pim_status")
        m = self.wait_for(r"PIM_STATUS worldReady=")
        line = re.sub(r"\x1b\[[0-9;]*m", "", m.string)
        scalar = line.split(" pauseRequests=")[0]
        return dict(re.findall(r"(\w+)=([^\s]+)", scalar))

    def close(self):
        self.transport.close()


def main():
    if not os.path.exists(GAME_BIN):
        sys.exit(f"Game binary not found: {GAME_BIN}\nSet PIM_GAME_BIN.")

    ensure_save(SAVE)  # upsert the test save from the version-controlled fixture (known starting state)

    # The host auto-hosts. The client only starts joining once we confirm the host is in-world (connecting
    # earlier captures an incomplete serverHost and breaks the join), via the pim_join console command.
    auto = bool(os.environ.get("PIM_TEST_AUTOSELECT"))
    host = Instance("HOST", {"PIM_TEST_HOST": SAVE})
    client = Instance("CLIENT", {})
    instances = [host, client]
    try:
        for inst in instances:
            inst.wait_for(r"Mods loaded and ready!")

        host.wait_for(r"test-automation\] in-world", timeout=180)
        time.sleep(3)  # small buffer so the host is fully serving before the client connects
        client.send("pim_join 127.0.0.1" + (" auto" if auto else ""))

        if not auto:
            # Manual mode pauses on the farmhand screen for a human click; auto-select goes straight through.
            client.wait_for(r"test-automation\] connected to host", timeout=180)
            print("\n>>> ACTION: click a farmhand in the CLIENT game window to join.\n", flush=True)
        client.wait_for(r"test-automation\] in-world", timeout=180)

        # Both healthy before driving scenarios.
        for inst in instances:
            assert inst.selftest() == 0, f"{inst.name} self-test failed before scenario"

        scenarios = [
            scenario_idle_does_not_pause,
            scenario_single_menu_does_not_pause,
            scenario_both_menu_pauses_and_freezes_clock,
            scenario_unpause_recovers_clock,        # bug A: no permanent freeze
            scenario_vote_pause,
            scenario_host_override,
            scenario_invincible_while_paused,       # health/monster lock side-effect
            scenario_energy_lock_syncs,             # LockEnergy feature
            scenario_no_crash_across_locations,     # bug B: location.characters null guards
            scenario_skull_cavern_hp_held,          # bug D: no 1-HP slam in the Skull Cavern
            scenario_skull_cavern_energy_held,      # LockEnergy holds stamina in the Skull Cavern
        ]
        failures = []
        for sc in scenarios:
            try:
                sc(host, client)
                print(f"  PASS: {sc.__name__}")
            except Exception as e:
                failures.append((sc.__name__, e))
                print(f"  FAIL: {sc.__name__}: {e}")
            reset_state(host, client)

        print("\n" + ("ALL SCENARIOS PASSED" if not failures
                      else f"{len(failures)} SCENARIO(S) FAILED: " + ", ".join(n for n, _ in failures)))
        if failures:
            sys.exit(1)
    finally:
        for inst in instances:
            inst.close()


# --- helpers ---

def both(host, client, command):
    host.send(command)
    client.send(command)


def reset_state(host, client):
    """Return to a clean, unpaused baseline between scenarios."""
    both(host, client, "pim_menu close")
    both(host, client, "pim_vote off")
    host.send("pim_override off")
    time.sleep(1.5)


def settles(seconds=1.5):
    time.sleep(seconds)


# --- scenarios ---

def scenario_idle_does_not_pause(host, client):
    """Nobody in a menu -> not paused, clock running."""
    settles()
    assert host.status()["shouldPause"] == "False", "paused while everyone idle"
    assert int(host.status()["gameTimeInterval"]) >= 0, "clock held while not paused"


def scenario_single_menu_does_not_pause(host, client):
    """Only one player in a menu -> not paused (all must request)."""
    host.send("pim_menu open")
    settles()
    assert host.status()["shouldPause"] == "False", "paused with only one player in a menu"


def scenario_both_menu_pauses_and_freezes_clock(host, client):
    """Both in a menu -> paused, and the in-game clock does not advance."""
    both(host, client, "pim_menu open")
    settles()
    st = host.status()
    assert st["shouldPause"] == "True", "did not pause with both in a menu"
    assert int(st["gameTimeInterval"]) < 0, "clock not held while paused"
    t1 = host.status()["timeOfDay"]
    time.sleep(12)  # >10 in-game minutes would normally pass
    assert host.status()["timeOfDay"] == t1, "time advanced while paused"


def scenario_unpause_recovers_clock(host, client):
    """bug A: after a pause, closing menus must release the clock (no permanent freeze)."""
    both(host, client, "pim_menu open")
    settles()
    assert host.status()["shouldPause"] == "True"
    both(host, client, "pim_menu close")
    settles(2.0)
    st = host.status()
    assert st["shouldPause"] == "False", "still paused after closing menus"
    assert int(st["gameTimeInterval"]) >= 0, "clock left held after unpause"
    t1 = host.status()["timeOfDay"]
    time.sleep(12)
    assert host.status()["timeOfDay"] != t1, "time did not resume after unpause"


def scenario_vote_pause(host, client):
    """Unanimous vote pauses; a single dissenter does not."""
    both(host, client, "pim_vote on")
    settles()
    assert host.status()["shouldPause"] == "True", "unanimous vote did not pause"
    client.send("pim_vote off")
    settles()
    assert host.status()["shouldPause"] == "False", "paused without a unanimous vote"


def scenario_host_override(host, client):
    """Host override forces pause regardless of player state."""
    host.send("pim_override on")
    settles()
    assert host.status()["shouldPause"] == "True", "override did not pause"
    host.send("pim_override off")
    settles()
    assert host.status()["shouldPause"] == "False", "still paused after override off"


def scenario_invincible_while_paused(host, client):
    """With the default monster/HP lock, paused players are made temporarily invincible; cleared on unpause."""
    both(host, client, "pim_menu open")
    settles()
    assert client.status()["invincible"] == "True", "guest not invincible while paused"
    both(host, client, "pim_menu close")
    settles(2.0)
    assert client.status()["invincible"] == "False", "guest left invincible after unpause"


def scenario_energy_lock_syncs(host, client):
    """LockEnergy is host-authoritative and propagates to clients when toggled at runtime."""
    host.send("pim_config LockEnergy on")
    settles()
    assert client.status()["lockEnergy"] == "True", "LockEnergy did not sync to the guest"
    host.send("pim_config LockEnergy off")
    settles()
    assert client.status()["lockEnergy"] == "False", "LockEnergy off did not sync to the guest"


def scenario_no_crash_across_locations(host, client):
    """bug B: pausing while players are in various locations must not throw (location.characters null guards)."""
    for loc in ("Town", "Beach", "Mountain", "Forest"):
        client.send(f"pim_warp {loc} 30 30")
        settles()
        both(host, client, "pim_menu open")
        settles()
        assert host.selftest() == 0, f"selftest failed while guest in {loc}"
        both(host, client, "pim_menu close")
        settles()
    client.send("pim_warp Farm 64 15")


def scenario_skull_cavern_hp_held(host, client):
    """bug D: pausing while the guest is in the Skull Cavern must not slam their HP to 1."""
    full = int(client.status()["maxHealth"])     # use max HP, not an arbitrary over-max value
    client.send(f"player_sethealth {full}")
    settles()
    client.send("pim_skull 130")                 # Skull Cavern floor ~10
    time.sleep(3)                                # warp + level generation
    both(host, client, "pim_menu open")          # pause -> health locks; the shaft-fall fix must not fire spuriously
    settles(2.0)
    st = client.status()
    assert st.get("localInSkull") == "True", f"guest not in the Skull Cavern (location={st.get('location')})"
    assert int(st["health"]) > full // 2, f"guest HP dropped to {st['health']} (max {full}) in the Skull Cavern"
    both(host, client, "pim_menu close")
    client.send("pim_warp Farm 64 15")
    time.sleep(2)


def scenario_skull_cavern_energy_held(host, client):
    """LockEnergy holds the guest's stamina while paused in the Skull Cavern."""
    client.send("pim_skull 130")
    time.sleep(3)
    host.send("pim_config LockEnergy on")
    settles()
    client.send("player_setstamina 150")
    settles()
    both(host, client, "pim_menu open")    # pause -> energy locks at ~150
    settles()
    client.send("player_setstamina 50")    # try to drain it while locked
    settles(2.0)
    held = int(float(client.status()["stamina"]))
    assert held >= 100, f"energy not held in the Skull Cavern while paused (stamina={held})"
    both(host, client, "pim_menu close")
    host.send("pim_config LockEnergy off")
    client.send("pim_warp Farm 64 15")
    time.sleep(2)


if __name__ == "__main__":
    main()
