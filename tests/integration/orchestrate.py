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
import queue
import re
import subprocess
import sys
import threading
import time

DEFAULT_BIN = ("/Users/misha/Library/Application Support/Steam/steamapps/"
               "common/Stardew Valley/Contents/MacOS/StardewValley")
GAME_BIN = os.environ.get("PIM_GAME_BIN", DEFAULT_BIN)


class Instance:
    """One running game process with a tagged, line-buffered output reader."""

    def __init__(self, name):
        self.name = name
        self.proc = subprocess.Popen(
            [GAME_BIN],
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.STDOUT,
            bufsize=1,
            universal_newlines=True,
        )
        self.lines = queue.Queue()
        self._reader = threading.Thread(target=self._pump, daemon=True)
        self._reader.start()

    def _pump(self):
        for line in self.proc.stdout:
            line = line.rstrip("\n")
            self.lines.put(line)
            print(f"[{self.name}] {line}", flush=True)

    def send(self, command):
        print(f"[{self.name}] <<< {command}", flush=True)
        self.proc.stdin.write(command + "\n")
        self.proc.stdin.flush()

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

    def close(self):
        try:
            self.send("exit")
        except Exception:
            pass
        try:
            self.proc.wait(timeout=15)
        except Exception:
            self.proc.kill()


def prompt(msg):
    input(f"\n>>> MANUAL STEP: {msg}\n    Press Enter when done... ")


def main():
    if not os.path.exists(GAME_BIN):
        sys.exit(f"Game binary not found: {GAME_BIN}\nSet PIM_GAME_BIN.")

    host = Instance("HOST")
    client = Instance("CLIENT")
    instances = [host, client]
    try:
        for inst in instances:
            inst.wait_for(r"Mods loaded and ready!")

        # Host/join aren't console commands yet (see README, layer 2): do it once by hand.
        prompt("On HOST: load the test save and Host a LAN game. "
               "On CLIENT: Join 127.0.0.1. Wait until both are in-world.")

        # Confirm the client sees the host's connection by checking each instance is healthy.
        for inst in instances:
            assert inst.selftest() == 0, f"{inst.name} self-test failed before scenario"

        scenario_both_in_menu_pauses(host, client)
        scenario_single_menu_does_not_pause(host, client)

        print("\nAll scenarios passed.")
    finally:
        for inst in instances:
            inst.close()


def scenario_both_in_menu_pauses(host, client):
    print("\n=== scenario: both players in a menu -> time pauses ===")
    host.send("pim_menu open")
    client.send("pim_menu open")
    time.sleep(1.0)  # let the local requests propagate to the host
    host.send("pim_status")
    m = host.wait_for(r"PIM_STATUS .*shouldPause=(True|False)")
    assert m.group(1) == "True", "host did not pause with both players in a menu"
    assert host.selftest() == 0
    host.send("pim_menu close")
    client.send("pim_menu close")


def scenario_single_menu_does_not_pause(host, client):
    print("\n=== scenario: only one player in a menu -> time does not pause ===")
    host.send("pim_menu open")  # client stays free
    time.sleep(1.0)
    host.send("pim_status")
    m = host.wait_for(r"PIM_STATUS .*shouldPause=(True|False)")
    assert m.group(1) == "False", "host paused with only one player in a menu"
    host.send("pim_menu close")


if __name__ == "__main__":
    main()
