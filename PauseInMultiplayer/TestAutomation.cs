using System;
using System.Collections;
using System.Reflection;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewValley;
using StardewValley.Menus;
using StardewValley.Network;

namespace PauseInMultiplayer
{
    /// <summary>
    /// Optional, strictly env-gated automation for the local multiplayer test harness: auto-host a save or
    /// auto-join a host at launch, so two instances can reach the in-world multiplayer state with no human
    /// clicks. Activated only when PIM_TEST_HOST / PIM_TEST_JOIN are set, so normal play is never affected.
    ///
    ///   PIM_TEST_HOST=&lt;saveFolderName&gt;   e.g. easef_372813580  -> load + host on LAN
    ///   PIM_TEST_JOIN=&lt;ip&gt;               e.g. 127.0.0.1            -> join that host
    ///
    /// This pokes title-menu / multiplayer internals and is version-fragile by nature; it logs each step at
    /// WARN so failures are obvious.
    /// </summary>
    public partial class PauseInMultiplayer
    {
        private const int JoinInitialDelayTicks = 600;  // ~10s: let the host finish loading before the first connect
        private const int JoinRetryTicks = 1200;        // ~20s between attempts (longer than the connect timeout,
                                                        // so we don't abandon a connection that's still negotiating)
        private const int JoinMaxAttempts = 12;         // ~4 min of retries total

        private string? testHostSave;
        private string? testJoinIp;
        private bool testAutoSelect;   // auto-click the farmhand vs. wait for a manual click
        private bool testJoinReady;    // connect immediately (host confirmed ready), skipping the initial delay
        private bool testSubscribed;
        private bool testActionStarted;
        private int testTicks;
        private int testJoinNextTick;
        private int testJoinAttempts;
        private bool testJoinClicked;

        private void SetupTestAutomation()
        {
            testHostSave = Environment.GetEnvironmentVariable("PIM_TEST_HOST");
            testJoinIp = Environment.GetEnvironmentVariable("PIM_TEST_JOIN");
            testAutoSelect = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PIM_TEST_AUTOSELECT"));

            if (string.IsNullOrWhiteSpace(testHostSave) && string.IsNullOrWhiteSpace(testJoinIp))
                return; // not env-driven; the pim_join console command can still enable join mode on demand

            this.Monitor.Log($"[test-automation] enabled (host='{testHostSave}', join='{testJoinIp}'). NOT for normal play.", LogLevel.Warn);
            EnsureTestMode();
        }

        /// <summary>Console-command entry point: start joining a host now (used by the orchestrator once the host is in-world).</summary>
        private void CmdJoin(string[] args)
        {
            if (args.Length < 1) { this.Monitor.Log("Usage: pim_join <ip> [auto]", LogLevel.Warn); return; }

            testJoinIp = args[0];
            testAutoSelect = args.Length > 1 && args[1].Equals("auto", StringComparison.OrdinalIgnoreCase);
            testJoinReady = true; // the orchestrator only calls this after the host is in-world, so connect now
            testJoinClicked = false;
            testJoinAttempts = 0;
            testJoinNextTick = 0;
            this.Monitor.Log($"[test-automation] pim_join {testJoinIp} (auto={testAutoSelect}).", LogLevel.Warn);
            EnsureTestMode();
        }

        private void EnsureTestMode()
        {
            if (testSubscribed) return;
            testSubscribed = true;
            Helper.Events.GameLoop.UpdateTicked += TestAutomation_Tick;
        }

        private void TestAutomation_Tick(object? sender, UpdateTickedEventArgs e)
        {
            // Done once we're in-world; tear down so we never interfere afterwards.
            if (Context.IsWorldReady)
            {
                this.Monitor.Log("[test-automation] in-world; automation complete.", LogLevel.Warn);
                Helper.Events.GameLoop.UpdateTicked -= TestAutomation_Tick;
                return;
            }

            // Only act once the title menu is up and settled (skip the first ~1s of boot / language select).
            if (Game1.activeClickableMenu is not TitleMenu titleMenu)
                return;
            if (testTicks++ < 60)
                return;

            try
            {
                if (!string.IsNullOrWhiteSpace(testHostSave))
                    HostTick();
                else if (!string.IsNullOrWhiteSpace(testJoinIp))
                    JoinTick(titleMenu);
            }
            catch (Exception ex)
            {
                this.Monitor.Log($"[test-automation] error: {ex}", LogLevel.Error);
                Helper.Events.GameLoop.UpdateTicked -= TestAutomation_Tick;
            }
        }

        /// <summary>Load the target save in host mode.</summary>
        private void HostTick()
        {
            if (testActionStarted) return;
            testActionStarted = true;

            this.Monitor.Log($"[test-automation] hosting save '{testHostSave}'...", LogLevel.Warn);
            Game1.multiplayerMode = Game1.multiplayerServer;
            SaveGame.Load(testHostSave);
            // SaveGame.Load starts the server but leaves us on the title menu; force the load transition so
            // the world actually loads into playing mode (otherwise the host "hosts" from the title screen).
            Game1.activeClickableMenu = null;
            Game1.gameMode = Game1.loadingMode;
        }

        /// <summary>
        /// Connect to the host IP and join the first farmhand. The host may still be loading when we first try,
        /// so this retries the connection until the farmhand list appears, then simulates a real click on the
        /// slot (which runs the proper connect→approve→load handshake; calling the slot's Activate() directly
        /// skips approval and crashes). It waits a generous grace before re-clicking so it doesn't reset an
        /// in-progress approval.
        /// </summary>
        private void JoinTick(TitleMenu titleMenu)
        {
            var sub = TitleMenu.subMenu;

            // Step 4: the farmhand list is up — select the first farmhand.
            if (sub is FarmhandMenu farmhandMenu)
            {
                if (testJoinClicked)
                    return; // committed; let the approve→load flow finish

                if (farmhandMenu.gettingFarmhands
                    || GetMenuSlots(farmhandMenu) is not IList slots || slots.Count == 0
                    || farmhandMenu.slotButtons.Count == 0)
                    return;

                if (!testAutoSelect)
                {
                    this.Monitor.Log($"[test-automation] connected to host ({slots.Count} farmhand slot(s)). Click a farmhand in the CLIENT window to continue.", LogLevel.Warn);
                    testJoinClicked = true;
                    return;
                }

                var bounds = farmhandMenu.slotButtons[0].bounds;
                this.Monitor.Log($"[test-automation] clicking farmhand 1 of {slots.Count}.", LogLevel.Warn);
                farmhandMenu.receiveLeftClick(bounds.Center.X, bounds.Center.Y, playSound: false);
                testJoinClicked = true;
                return;
            }

            // Step 3: the IP-entry box is up — submit the IP through the game's own callback (which builds the
            // FarmhandMenu via Game1.multiplayer.InitClient, exactly as a real Co-Op → Join LAN does).
            if (sub is TitleTextInputMenu ipMenu)
            {
                this.Monitor.Log($"[test-automation] entering IP {testJoinIp}.", LogLevel.Warn);
                ipMenu.doneNaming(testJoinIp);
                return;
            }

            // Step 2: the Co-Op menu is up — once it has finished setup and shown the "Join LAN Game" slot, activate it.
            if (sub is CoopMenu coopMenu)
            {
                var lan = FindSlot(GetMenuSlots(coopMenu), "LanSlot");
                if (lan == null)
                    return; // still setting up (waiting on Program.sdk.ConnectionFinished)
                this.Monitor.Log("[test-automation] activating 'Join LAN Game'.", LogLevel.Warn);
                lan.GetType().GetMethod("Activate", BindingFlags.Public | BindingFlags.Instance)?.Invoke(lan, null);
                return;
            }

            // Step 1: nothing open yet. Wait for the host (pim_join / initial delay), then open the Co-Op (Join) menu —
            // going through the real flow so the LAN/SDK networking is initialised the same way a player's would be.
            if (testJoinAttempts == 0 && !testJoinReady && testTicks < JoinInitialDelayTicks)
                return;
            if (testTicks < testJoinNextTick)
                return;
            if (testJoinAttempts >= JoinMaxAttempts)
            {
                this.Monitor.Log($"[test-automation] gave up joining {testJoinIp} after {testJoinAttempts} attempts.", LogLevel.Error);
                Helper.Events.GameLoop.UpdateTicked -= TestAutomation_Tick;
                return;
            }

            testJoinAttempts++;
            testJoinNextTick = testTicks + JoinRetryTicks;
            this.Monitor.Log($"[test-automation] opening Co-Op (Join LAN) for {testJoinIp} (attempt {testJoinAttempts}/{JoinMaxAttempts})...", LogLevel.Warn);
            // Do NOT set multiplayerMode=client here: the join's loadForNewGame reads Game1.MasterPlayer, which on
            // a client (multiplayerMode==1) dereferences the not-yet-received serverHost and NREs. The game itself
            // flips multiplayerMode to client inside setUpGame() at the very end of the handshake; leave it alone.
            titleMenu.ForceSubmenu(new CoopMenu(tooManyFarms: false, splitScreen: false, initialTab: CoopMenu.Tab.JOIN_TAB));
        }

        /// <summary>Find a menu slot by its runtime type name (e.g. the protected nested "LanSlot").</summary>
        private static object? FindSlot(IList? slots, string typeName)
        {
            if (slots == null) return null;
            foreach (var slot in slots)
                if (slot?.GetType().Name == typeName)
                    return slot;
            return null;
        }

        /// <summary>Reflectively read the private LoadGameMenu.menuSlots list (FarmhandMenu inherits it).</summary>
        private static IList? GetMenuSlots(LoadGameMenu menu)
        {
            var field = typeof(LoadGameMenu).GetField("menuSlots", BindingFlags.NonPublic | BindingFlags.Instance);
            return field?.GetValue(menu) as IList;
        }
    }
}
