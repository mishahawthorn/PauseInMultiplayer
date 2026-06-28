using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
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
            Helper.ConsoleCommands.Add("pim_config", "Set a host config bool at runtime. Usage: pim_config <Field> <on|off>", (_, args) => CmdConfig(args));
            Helper.ConsoleCommands.Add("pim_warp", "Warp this player to a location. Usage: pim_warp <Location> <x> <y>", (_, args) => CmdWarp(args));
            Helper.ConsoleCommands.Add("pim_skull", "Enter a mine / Skull Cavern level (>120 = Skull Cavern). Usage: pim_skull <level>", (_, args) => CmdSkull(args));
            Helper.ConsoleCommands.Add("pim_join", "Start joining a host now. Usage: pim_join <ip> [auto]", (_, args) => CmdJoin(args));
        }

        /// <summary>Enter a mine level for this player (level &gt; 120 is the Skull Cavern), to exercise the shaft-fall / skull paths.</summary>
        private void CmdSkull(string[] args)
        {
            if (!Context.IsWorldReady) { this.Monitor.Log("pim_skull: load a save first.", LogLevel.Warn); return; }
            if (args.Length < 1 || !int.TryParse(args[0], out int level))
            {
                this.Monitor.Log("Usage: pim_skull <level>", LogLevel.Warn);
                return;
            }
            Game1.enterMine(level);
            this.Monitor.Log($"PIM_SKULL level={level}", LogLevel.Info);
        }

        /// <summary>Warp this player (for exercising pause behaviour across locations, e.g. the NPC null-guards).</summary>
        private void CmdWarp(string[] args)
        {
            if (!Context.IsWorldReady) { this.Monitor.Log("pim_warp: load a save first.", LogLevel.Warn); return; }
            if (args.Length < 3 || !int.TryParse(args[1], out int x) || !int.TryParse(args[2], out int y))
            {
                this.Monitor.Log("Usage: pim_warp <Location> <x> <y>", LogLevel.Warn);
                return;
            }
            Game1.warpFarmer(args[0], x, y, false);
            this.Monitor.Log($"PIM_WARP location={args[0]} x={x} y={y}", LogLevel.Info);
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
                + $"timeOfDay={Game1.timeOfDay} health={Game1.player.health} maxHealth={Game1.player.maxHealth} "
                + $"stamina={Game1.player.stamina:0} invincible={Game1.player.temporarilyInvincible} "
                + $"buffs={Game1.player.buffs.AppliedBuffs.Count} location={Game1.player.currentLocation?.Name} "
                + $"localInSkull={inSkull.Value} mineLevel={(Game1.player.currentLocation is MineShaft ms ? ms.mineLevel : -1)} "
                + $"pauseCommand={pauseCommand} onlineFarmers={Game1.getOnlineFarmers().Count} "
                + $"pauseRequests={DumpStates(pauseTimeAll)} votes={DumpStates(votePauseAll)} "
                + $"events={DumpStates(eventStatus)} inSkull={DumpStates(inSkullAll)}",
                LogLevel.Info);
        }

        /// <summary>Set a host-side bool config field at runtime and re-sync it (for driving config-dependent scenarios).</summary>
        private void CmdConfig(string[] args)
        {
            if (!Context.IsMainPlayer) { this.Monitor.Log("pim_config: host only.", LogLevel.Warn); return; }
            if (args.Length < 2) { this.Monitor.Log("Usage: pim_config <Field> <on|off>", LogLevel.Warn); return; }

            var prop = typeof(ModConfig).GetProperty(args[0], BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (prop == null || prop.PropertyType != typeof(bool))
            {
                this.Monitor.Log($"pim_config: no bool field named '{args[0]}'.", LogLevel.Warn);
                return;
            }
            if (!TryResolveToggle(new[] { args[1] }, false, out bool value))
                return;

            prop.SetValue(config, value);
            OnConfigSaved(); // persists + re-applies/re-syncs host-authoritative locks
            this.Monitor.Log($"PIM_CONFIG {prop.Name}={value}", LogLevel.Info);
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

                // When paused, the host holds the clock in the negative range (it re-pins to the sentinel each
                // tick while the game increments it, so it hovers just above -100 rather than sitting exactly
                // at it); when not paused it must not be held negative.
                Check("clock_matches_decision",
                    shouldPause ? Game1.gameTimeInterval < 0 : Game1.gameTimeInterval >= 0,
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
