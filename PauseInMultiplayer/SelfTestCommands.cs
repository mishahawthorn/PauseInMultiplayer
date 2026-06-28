using System;
using System.Collections.Generic;
using System.Linq;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Menus;

namespace PauseInMultiplayer
{
    /// <summary>
    /// SMAPI console commands for instrumenting the mod during local multiplayer testing: observe pause
    /// state (pim_status), assert invariants (pim_selftest), and drive inputs without keypresses
    /// (pim_vote / pim_override / pim_menu). Output lines are prefixed PIM_* for an external test harness
    /// to grep. These are dev/test aids reachable only from the SMAPI console; they don't affect normal play.
    /// </summary>
    public partial class PauseInMultiplayer
    {
        private void RegisterDevCommands()
        {
            Helper.ConsoleCommands.Add("pim_status", "Print Pause in Multiplayer state as a PIM_STATUS line.", (_, _) => CmdStatus());
            Helper.ConsoleCommands.Add("pim_selftest", "Assert Pause in Multiplayer invariants against the live game state.", (_, _) => CmdSelfTest());
            Helper.ConsoleCommands.Add("pim_vote", "Set this player's vote to pause. Usage: pim_vote <on|off|toggle>", (_, args) => CmdVote(args));
            Helper.ConsoleCommands.Add("pim_override", "Set the host pause override. Usage: pim_override <on|off|toggle>", (_, args) => CmdOverride(args));
            Helper.ConsoleCommands.Add("pim_menu", "Open/close a menu to drive this player's local pause condition. Usage: pim_menu <open|close>", (_, args) => CmdMenu(args));
        }

        /// <summary>Print a single machine-parseable line describing the current pause state.</summary>
        private void CmdStatus()
        {
            if (!Context.IsWorldReady)
            {
                this.Monitor.Log("PIM_STATUS worldReady=false", LogLevel.Info);
                return;
            }

            this.Monitor.Log(
                "PIM_STATUS "
                + $"worldReady=true isHost={Context.IsMainPlayer} mp={Game1.IsMultiplayer} "
                + $"shouldPause={ShouldPause()} localRequest={pauseTime.Value} override={pauseOverride} "
                + $"lockMonsters={lockMonsters} lockEnergy={lockEnergy} gameTimeInterval={Game1.gameTimeInterval} "
                + $"pauseCommand={pauseCommand} onlineFarmers={Game1.getOnlineFarmers().Count} "
                + $"pauseRequests={DumpStates(pauseTimeAll)} votes={DumpStates(votePauseAll)} "
                + $"events={DumpStates(eventStatus)} inSkull={DumpStates(inSkullAll)}",
                LogLevel.Info);
        }

        /// <summary>Run invariant checks against the live state and print PIM_SELFTEST result lines plus a summary.</summary>
        private void CmdSelfTest()
        {
            var results = new List<(string name, bool pass, string detail)>();

            void Check(string name, bool pass, string detail = "") => results.Add((name, pass, detail));

            if (!Context.IsWorldReady)
            {
                this.Monitor.Log("PIM_SELFTEST_SUMMARY passed=0 failed=0 skipped=1 reason=world_not_ready", LogLevel.Warn);
                return;
            }

            bool shouldPause = ShouldPause();

            if (Context.IsMainPlayer)
            {
                bool dictsReady = pauseTimeAll != null && votePauseAll != null && eventStatus != null && inSkullAll != null;
                Check("host_dicts_initialized", dictsReady);

                if (dictsReady)
                {
                    var onlineIds = Game1.getOnlineFarmers().Select(f => f.UniqueMultiplayerID).ToList();
                    var missing = onlineIds.Where(id => !pauseTimeAll!.ContainsKey(id)).ToList();
                    Check("pauseRequests_cover_online_players", missing.Count == 0,
                        missing.Count == 0 ? "" : $"missing={string.Join(",", missing)}");
                }

                // When paused, the host holds the clock at the sentinel; when not, it must not be held negative.
                Check("clock_matches_decision",
                    shouldPause ? Game1.gameTimeInterval == PausedTimeInterval : Game1.gameTimeInterval >= 0,
                    $"shouldPause={shouldPause} gameTimeInterval={Game1.gameTimeInterval}");
            }
            else
            {
                // Client mirrors the host's authoritative decision.
                Check("client_decision_matches_host_command", shouldPause == pauseCommand,
                    $"shouldPause={shouldPause} pauseCommand={pauseCommand}");
            }

            int passed = 0, failed = 0;
            foreach (var (name, pass, detail) in results)
            {
                if (pass) passed++; else failed++;
                this.Monitor.Log($"PIM_SELFTEST name={name} result={(pass ? "PASS" : "FAIL")}{(detail.Length > 0 ? " " + detail : "")}",
                    pass ? LogLevel.Info : LogLevel.Error);
            }

            this.Monitor.Log($"PIM_SELFTEST_SUMMARY passed={passed} failed={failed} skipped=0",
                failed == 0 ? LogLevel.Info : LogLevel.Error);
        }

        private void CmdVote(string[] args)
        {
            if (!Context.IsWorldReady) { this.Monitor.Log("pim_vote: load a save first.", LogLevel.Warn); return; }
            if (!TryResolveToggle(args, votePause.Value, out bool value)) return;

            ApplyVote(value);
            this.Monitor.Log($"PIM_VOTE set={value}", LogLevel.Info);
        }

        private void CmdOverride(string[] args)
        {
            if (!Context.IsWorldReady) { this.Monitor.Log("pim_override: load a save first.", LogLevel.Warn); return; }
            if (!Context.IsMainPlayer) { this.Monitor.Log("pim_override: host only.", LogLevel.Warn); return; }
            if (!TryResolveToggle(args, pauseOverride, out bool value)) return;

            SetOverride(value);
            this.Monitor.Log($"PIM_OVERRIDE set={pauseOverride}", LogLevel.Info);
        }

        private void CmdMenu(string[] args)
        {
            if (!Context.IsWorldReady) { this.Monitor.Log("pim_menu: load a save first.", LogLevel.Warn); return; }
            if (args.Length < 1) { this.Monitor.Log("Usage: pim_menu <open|close>", LogLevel.Warn); return; }

            switch (args[0].ToLowerInvariant())
            {
                case "open":
                    Game1.activeClickableMenu = new GameMenu();
                    this.Monitor.Log("PIM_MENU open", LogLevel.Info);
                    break;
                case "close":
                    if (Game1.activeClickableMenu != null)
                        Game1.exitActiveMenu();
                    this.Monitor.Log("PIM_MENU close", LogLevel.Info);
                    break;
                default:
                    this.Monitor.Log("Usage: pim_menu <open|close>", LogLevel.Warn);
                    break;
            }
        }

        /// <summary>Resolve an on/off/toggle argument against the current value.</summary>
        private bool TryResolveToggle(string[] args, bool current, out bool value)
        {
            value = current;
            string arg = args.Length > 0 ? args[0].ToLowerInvariant() : "toggle";
            switch (arg)
            {
                case "on": case "true": case "1": value = true; return true;
                case "off": case "false": case "0": value = false; return true;
                case "toggle": value = !current; return true;
                default:
                    this.Monitor.Log("Expected <on|off|toggle>.", LogLevel.Warn);
                    return false;
            }
        }
    }
}
