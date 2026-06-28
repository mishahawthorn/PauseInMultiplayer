#!/usr/bin/env python3
"""Local multiplayer test orchestrator for Pause in Multiplayer.

Launches real Stardew Valley + SMAPI instances, feeds console commands to each over stdin,
and asserts on their stdout (PIM_* lines from the mod's self-test commands). Local only.

Usage:
    python3 tests/integration/orchestrate.py

Env:
    PIM_GAME_BIN   path to the SMAPI-patched game binary
                   (default: the Steam macOS location)
"""

import os
import pty
import queue
import re
import subprocess
import sys
import threading
import time

DEFAULT_BIN = ("/Users/misha/Library/Application Support/Steam/steamapps/"
               "common/Stardew Valley/Contents/MacOS/StardewValley")
GAME_BIN = os.environ.get("PIM_GAME_BIN", DEFAULT_BIN)
SAVE = os.environ.get("PIM_TEST_SAVE", "easef_372813580")

# IMPORTANT (macOS): the launch wrapper normally re-opens the game in a new terminal window,
# which drops env vars and detaches stdin. We force it to stay in THIS shell so the
# PIM_TEST_* env vars reach the game and we can pipe console commands to its stdin.
#
# This only works if the terminal running this script is allowlisted in
# System Settings > Privacy & Security > Developer Tools (otherwise macOS kills the game with
# "Killed: 9"). Run this from your normal/authorized terminal (e.g. iTerm), NOT from an
# automated/agent shell.


class Instance:
    """One running game process with a tagged, line-buffered output reader."""

    def __init__(self, name, env_extra):
        self.name = name
        env = dict(os.environ)
        env["SMAPI_USE_CURRENT_SHELL"] = "true"
        env.update(env_extra)

        # A PTY makes the game think it's at a terminal, so it line-buffers and flushes its log in
        # real time. A plain pipe block-buffers, which hides "in-world"/PIM_* lines until a 4KB+
        # chunk fills — and the orchestrator would wait forever.
        self.master, slave = pty.openpty()
        self.proc = subprocess.Popen(
            [GAME_BIN, "--use-current-shell"],
            stdin=slave, stdout=slave, stderr=slave,
            env=env, close_fds=True,
            start_new_session=True,  # own process group, so close() can kill the wrapper AND its game child
        )
        os.close(slave)
        self.lines = queue.Queue()
        self._reader = threading.Thread(target=self._pump, daemon=True)
        self._reader.start()

    # Terminal escape sequences SMAPI emits (ANSI colour + the OSC window-title sequence) — stripped so they
    # don't corrupt line splitting or break wait_for() regex matches.
    _ESCAPES = re.compile(r"\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)|\x1b\[[0-9;?]*[ -/]*[@-~]")

    def _pump(self):
        buf = ""
        while True:
            try:
                data = os.read(self.master, 4096)
            except OSError:
                break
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
        os.write(self.master, (command + "\n").encode())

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
        # The launch wrapper spawns the game as a child, so signal the whole process group (SMAPI has no
        # "quit" console command). SIGTERM first, then SIGKILL the group if it doesn't exit.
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


def main():
    if not os.path.exists(GAME_BIN):
        sys.exit(f"Game binary not found: {GAME_BIN}\nSet PIM_GAME_BIN.")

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


if __name__ == "__main__":
    main()
