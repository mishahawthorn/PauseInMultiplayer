using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewModdingAPI.Utilities;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Monsters;
using StardewValley.Tools;

namespace PauseInMultiplayer
{
    public partial class PauseInMultiplayer : Mod
    {
        // Skull Cavern detection / single-player-style time fix.
        private const int SkullCavernMinArea = 120;
        private const int InitialSkullLevel = 121;
        private const int SkullTimeThreshold = 6000;
        private const int SkullTimeReduction = 2000;
        private const int MaxShaftFall = 50; // larger "drops" are warps/teleports, not real shaft falls

        // Sentinel values (all -100, but named for intent).
        private const int PausedTimeInterval = -100; // Game1.gameTimeInterval value while we hold time.
        private const int NoSavedInterval = -100;    // "no interval saved to restore".
        private const int HealthUnlocked = -100;     // "health is not currently locked".

        // Invincibility applied to the local player while paused so they can't take damage.
        private const int PauseInvincibilityTimer = -1000000000;
        private const int PauseInvincibilityThreshold = -100000000;

        // Per-player state aggregated by the host only (null on clients; initialised in SaveLoaded on the host).
        private Dictionary<long, bool> eventStatus = null!;
        private Dictionary<long, bool> pauseTimeAll = null!;
        private Dictionary<long, bool> inSkullAll = null!;
        private Dictionary<long, bool> votePauseAll = null!;

        // Per-player local state. Wrapped in PerScreen so split-screen players each get their own value
        // instead of sharing one (the cause of the shared-vote / stuck local co-op bugs).
        private readonly PerScreen<bool> lastEventCheck = new PerScreen<bool>(() => false);
        private readonly PerScreen<bool> pauseTime = new PerScreen<bool>(() => false); // local pause request, mirrored to host
        private readonly PerScreen<bool> inSkull = new PerScreen<bool>(() => false);
        private readonly PerScreen<bool> inSkullLast = new PerScreen<bool>(() => false);
        private readonly PerScreen<int> lastSkullLevel = new PerScreen<int>(() => InitialSkullLevel);
        private readonly PerScreen<int> healthLock = new PerScreen<int>(() => HealthUnlocked);
        private readonly PerScreen<float> energyLock = new PerScreen<float>(() => float.NaN); // NaN = not currently locked
        private readonly PerScreen<bool> votePause = new PerScreen<bool>(() => false);
        private readonly PerScreen<Dictionary<string, int>> buffDurations = new PerScreen<Dictionary<string, int>>(() => new Dictionary<string, int>());

        // Client-side mirror of the host's authoritative pause decision (the same for every player, so shared).
        private bool pauseCommand = false;

        // Host-only world-control state (only ever runs on the main player's screen).
        private int timeInterval = NoSavedInterval;
        private bool shouldPauseLast = false;
        private bool extraTimeAdded = false;
        private readonly Dictionary<Monster, Vector2> monsterLocks = new Dictionary<Monster, Vector2>();
        private bool lockMonsters = false;
        private bool lockEnergy = false; // host-authoritative, synced to clients like lockMonsters
        private bool pauseOverride = false;

        private ModConfig config = null!; // set in Entry before any event fires

        public override void Entry(IModHelper helper)
        {
            this.config = Helper.ReadConfig<ModConfig>();

            bool skullElevatorMod = Helper.ModRegistry.Get("SkullCavernElevator") != null;
            if (skullElevatorMod)
            {
                this.Monitor.Log("DisableSkullShaftFix set to true due to SkullCavernElevator mod.", LogLevel.Debug);
                this.config.DisableSkullShaftFix = true;
            }

            Helper.Events.GameLoop.SaveLoaded += GameLoop_SaveLoaded;
            Helper.Events.GameLoop.UpdateTicking += GameLoop_UpdateTicking;
            Helper.Events.GameLoop.Saving += GameLoop_Saving;
            Helper.Events.GameLoop.DayEnding += GameLoop_DayEnding;

            Helper.Events.Multiplayer.ModMessageReceived += Multiplayer_ModMessageReceived;
            Helper.Events.Multiplayer.PeerConnected += Multiplayer_PeerConnected;
            Helper.Events.Multiplayer.PeerDisconnected += Multiplayer_PeerDisconnected;

            Helper.Events.Display.RenderedHud += Display_Rendered;

            Helper.Events.Input.ButtonPressed += Input_ButtonPressed;

            Helper.Events.GameLoop.GameLaunched += GameLoop_GameLaunched;

            RegisterDevCommands();
            SetupTestAutomation();

            // Test harness display tweaks: windowed mode + keep updating while unfocused. Two local instances
            // can't both be focused, and a backgrounded instance that pauses updates can't complete the join
            // handshake — so the client otherwise needs its window manually activated during connection.
            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("PIM_TEST_WINDOWED")))
                Helper.Events.GameLoop.UpdateTicked += TestDisplayTick;
        }

        private void TestDisplayTick(object? sender, UpdateTickedEventArgs e)
        {
            if (Game1.options == null) return;
            // Keep running while backgrounded so the connection/handshake completes without an active window.
            Game1.options.pauseWhenOutOfFocus = false;
            // Re-apply windowed: the game sets its fullscreen pref a few ticks after launch, so a one-shot no-ops.
            if (Game1.graphics != null && Game1.graphics.IsFullScreen)
                Game1.options.setWindowedOption("Windowed");
        }

        private void GameLoop_GameLaunched(object? sender, GameLaunchedEventArgs e)
        {
            //GMCM support
            var configMenu = this.Helper.ModRegistry.GetApi<GenericModConfigMenu.IGenericModConfigMenuApi>("spacechase0.GenericModConfigMenu");
            if (configMenu == null) return;

            configMenu.Register(mod: this.ModManifest, reset: () => this.config = new ModConfig(), save: OnConfigSaved);

            configMenu.AddSectionTitle(
                mod: this.ModManifest,
                text: () => "Local Settings"
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Show X while paused",
                tooltip: () => "Toggles whether or not to display an X over the clock while paused.",
                getValue: () => this.config.ShowPauseX,
                setValue: value => this.config.ShowPauseX = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Show vote messages",
                tooltip: () => "Toggles whether or not to update the chat with vote pause messages.",
                getValue: () => this.config.DisplayVotePauseMessages,
                setValue: value => this.config.DisplayVotePauseMessages = value
            );

            configMenu.AddKeybind(
                mod: this.ModManifest,
                name: () => "Vote to pause keybind",
                tooltip: () => "Set as a key that you won't use for other purposes.",
                getValue: () => this.config.VotePauseHotkey,
                setValue: value => this.config.VotePauseHotkey = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Disable Skull Cavern shaft fix",
                tooltip: () => "Only set this to true if you have a specific reason to, such as using the Skull Cavern elevator mod.",
                getValue: () => this.config.DisableSkullShaftFix,
                setValue: value => this.config.DisableSkullShaftFix = value
            );

            configMenu.AddSectionTitle(
                mod: this.ModManifest,
                text: () => "Host-Only Settings"
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Fix Skull Cavern time",
                tooltip: () => "(host only)\nToggles whether or not to slow down time like in single-player if all players are in the Skull Cavern.",
                getValue: () => this.config.FixSkullTime,
                setValue: value => this.config.FixSkullTime = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Monster/HP pause lock",
                tooltip: () => "(host only)\nToggles whether or not monsters will freeze and health will lock while paused.",
                getValue: () => this.config.LockMonsters,
                setValue: value => this.config.LockMonsters = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Energy pause lock",
                tooltip: () => "(host only)\nWhen enabled, energy will not regenerate (e.g. standing in bed) while paused.",
                getValue: () => this.config.LockEnergy,
                setValue: value => this.config.LockEnergy = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Any player pauses",
                tooltip: () => "(host only)\nWhen enabled, time pauses if any single player meets a pause condition, instead of requiring all players.",
                getValue: () => this.config.AnyPlayerPauses,
                setValue: value => this.config.AnyPlayerPauses = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Ignore host pause state",
                tooltip: () => "(host only)\nWhen enabled, the host's own pause state is ignored in the normal rule. Useful for dedicated-server / always-on host setups.",
                getValue: () => this.config.IgnoreHostPauseState,
                setValue: value => this.config.IgnoreHostPauseState = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Slow Skull Cavern time for any player",
                tooltip: () => "(host only)\nWhen enabled, Skull Cavern time slows if any player is down there, instead of requiring all players.",
                getValue: () => this.config.FixSkullTimeAnyPlayer,
                setValue: value => this.config.FixSkullTimeAnyPlayer = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Enable vote to pause",
                tooltip: () => "(host only)\nToggles vote to pause functionality.\nThis is in addition to normal pause functionality.",
                getValue: () => this.config.EnableVotePause,
                setValue: value => this.config.EnableVotePause = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Any single vote pauses",
                tooltip: () => "(host only)\nWhen enabled, any one player's vote pauses the game, instead of requiring a unanimous vote.",
                getValue: () => this.config.VoteAnyPlayer,
                setValue: value => this.config.VoteAnyPlayer = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Match joining player vote to host",
                tooltip: () => "(host only)\nToggles whether or not joining players will automatically have their vote to pause set to the host's.",
                getValue: () => this.config.JoinVoteMatchesHost,
                setValue: value => this.config.JoinVoteMatchesHost = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Enable pause override key",
                tooltip: () => "(host only)\nToggles whether or not pressing the pause override key will toggle pausing the game.",
                getValue: () => this.config.EnablePauseOverride,
                setValue: value => this.config.EnablePauseOverride = value
            );

            configMenu.AddKeybind(
                mod: this.ModManifest,
                name: () => "Override pause hotkey",
                tooltip: () => "(host only)\nSet as a key that you won't use for other purposes.",
                getValue: () => this.config.PauseOverrideHotkey,
                setValue: value => this.config.PauseOverrideHotkey = value
            );

            configMenu.AddBoolOption(
                mod: this.ModManifest,
                name: () => "Any cutscene pauses",
                tooltip: () => "(host only)\nWhen enabled, time will pause if any player is in a cutscene.",
                getValue: () => this.config.AnyCutscenePauses,
                setValue: value => this.config.AnyCutscenePauses = value
            );
        }

        /// <summary>Persist the config and, on the host, apply and propagate host-authoritative lock settings immediately.</summary>
        private void OnConfigSaved()
        {
            this.Helper.WriteConfig(this.config);

            //refresh the host's lock settings mid-session and re-sync to connected clients so GMCM changes take effect now
            if (Context.IsWorldReady && Context.IsMainPlayer)
            {
                lockMonsters = this.config.LockMonsters;
                lockEnergy = this.config.LockEnergy;
                this.Helper.Multiplayer.SendMessage(lockMonsters, "lockMonsters", new[] { this.ModManifest.UniqueID });
                this.Helper.Multiplayer.SendMessage(lockEnergy, "lockEnergy", new[] { this.ModManifest.UniqueID });
            }
        }

        private void Input_ButtonPressed(object? sender, ButtonPressedEventArgs e)
        {
            if (!Context.IsWorldReady) return;

            if (e.Button == config.VotePauseHotkey)
            {
                votePauseToggle();
            }
            else if (e.Button == config.PauseOverrideHotkey && Context.IsMainPlayer && config.EnablePauseOverride)
            {
                SetOverride(!pauseOverride);
            }
        }

        /// <summary>Host: set the manual pause override and announce it (no-op if override is disabled or not host).</summary>
        private void SetOverride(bool value)
        {
            if (!Context.IsMainPlayer || !config.EnablePauseOverride) return;

            pauseOverride = value;

            if (!config.DisplayVotePauseMessages) return;

            BroadcastInfo(pauseOverride
                ? "The host has paused via override."
                : "The host has unpaused their override.");
        }

        private void GameLoop_DayEnding(object? sender, DayEndingEventArgs e)
        {
            //reset invincibility settings while saving to help prevent future potential errors if the mod is disabled later
            //redundant with Saving to handle farmhand inconsistency
            ResetInvincibility();
        }

        private void GameLoop_Saving(object? sender, SavingEventArgs e)
        {
            //reset invincibility settings while saving to help prevent future potential errors if the mod is disabled later
            //redundant with DayEnding to handle farmhand inconsistency
            ResetInvincibility();
        }

        private static void ResetInvincibility()
        {
            Game1.player.temporaryInvincibilityTimer = 0;
            Game1.player.currentTemporaryInvincibilityDuration = 0;
            Game1.player.temporarilyInvincible = false;
        }

        private void Display_Rendered(object? sender, RenderedHudEventArgs e)
        {
            if (!Context.IsWorldReady) return;

            Game1.PushUIMode();

            //draw X over time indicator
            if (ShouldPause() && this.config.ShowPauseX && Game1.displayHUD)
            {
                Game1.spriteBatch.Draw(
                    Game1.mouseCursors,
                    updatePosition(),
                    new Rectangle(269, 471, 15, 15),
                    new Color(0, 0, 0, 64),
                    0f,
                    Vector2.Zero,
                    4f,
                    SpriteEffects.None,
                    0.91f);
            }

            Game1.PopUIMode();
        }

        private void Multiplayer_PeerDisconnected(object? sender, PeerDisconnectedEventArgs e)
        {
            if (!Context.IsMainPlayer) return;

            pauseTimeAll.Remove(e.Peer.PlayerID);
            inSkullAll.Remove(e.Peer.PlayerID);
            votePauseAll.Remove(e.Peer.PlayerID);
            eventStatus.Remove(e.Peer.PlayerID);
        }

        private void Multiplayer_PeerConnected(object? sender, PeerConnectedEventArgs e)
        {
            if (!Context.IsMainPlayer) return;

            long id = e.Peer.PlayerID;
            pauseTimeAll[id] = false;
            inSkullAll[id] = false;
            votePauseAll[id] = false;
            eventStatus[id] = false;

            //send current pause state
            this.Helper.Multiplayer.SendMessage(shouldPauseLast, "pauseCommand", new[] { this.ModManifest.UniqueID }, new[] { id });

            //send messages denoting whether monsters/health and energy will be locked
            this.Helper.Multiplayer.SendMessage(lockMonsters, "lockMonsters", modIDs: new[] { this.ModManifest.UniqueID }, playerIDs: new[] { id });
            this.Helper.Multiplayer.SendMessage(lockEnergy, "lockEnergy", modIDs: new[] { this.ModManifest.UniqueID }, playerIDs: new[] { id });

            VerifyPeerVersion(e.Peer);

            //sets the joined player's vote to pause as the host's if enabled
            if (this.config.JoinVoteMatchesHost && this.config.EnableVotePause)
            {
                votePauseAll[id] = votePause.Value;

                //sync votePause to local client for joining player
                this.Helper.Multiplayer.SendMessage(votePause.Value, "setVotePause", new[] { this.ModManifest.UniqueID }, new[] { id });

                if (votePause.Value)
                    BroadcastInfo($"{FarmerName(id)} joined with a vote to pause. {VoteTally()}");
                //joining without a vote needs no announcement
            }
        }

        /// <summary>Warn the host in chat if a connecting peer is missing the mod or has a mismatched version.</summary>
        private void VerifyPeerVersion(IMultiplayerPeer peer)
        {
            string name = FarmerName(peer.PlayerID);
            IMultiplayerPeerMod? pauseMod = peer.GetMod(this.ModManifest.UniqueID);

            if (pauseMod == null)
                Game1.chatBox.addErrorMessage($"Farmhand {name} does not have Pause in Multiplayer mod.");
            else if (!pauseMod.Version.Equals(this.ModManifest.Version))
            {
                Game1.chatBox.addErrorMessage($"Farmhand {name} has mismatched Pause in Multiplayer version.");
                Game1.chatBox.addErrorMessage($"Host Version: {this.ModManifest.Version} | {name} Version: {pauseMod.Version}");
            }
        }

        private void Multiplayer_ModMessageReceived(object? sender, ModMessageReceivedEventArgs e)
        {
            if (e.FromModID != this.ModManifest.UniqueID) return;

            if (e.Type == "info")
            {
                if (config.DisplayVotePauseMessages)
                    Game1.chatBox.addInfoMessage(e.ReadAs<string>());
                return;
            }

            if (Context.IsMainPlayer)
            {
                switch (e.Type)
                {
                    case "pauseTime":
                        pauseTimeAll[e.FromPlayerID] = e.ReadAs<bool>();
                        break;
                    case "inSkull":
                        inSkullAll[e.FromPlayerID] = e.ReadAs<bool>();
                        break;
                    case "votePause":
                        HandleVoteMessage(e);
                        break;
                    case "eventUp":
                        eventStatus[e.FromPlayerID] = e.ReadAs<bool>();
                        break;
                }
            }
            else
            {
                switch (e.Type)
                {
                    case "pauseCommand":
                        pauseCommand = e.ReadAs<bool>();
                        break;
                    case "lockMonsters":
                        lockMonsters = e.ReadAs<bool>();
                        break;
                    case "lockEnergy":
                        lockEnergy = e.ReadAs<bool>();
                        break;
                    case "setVotePause":
                        votePause.Value = e.ReadAs<bool>();
                        break;
                }
            }
        }

        /// <summary>Record an incoming vote on the host and announce the new tally.</summary>
        private void HandleVoteMessage(ModMessageReceivedEventArgs e)
        {
            if (!config.EnableVotePause) return;

            bool vote = e.ReadAs<bool>();
            votePauseAll[e.FromPlayerID] = vote;
            AnnounceVote(FarmerName(e.FromPlayerID), vote);
        }

        private void GameLoop_SaveLoaded(object? sender, SaveLoadedEventArgs e)
        {
            //only the main player will use these dictionaries
            if (!Context.IsMainPlayer) return;

            long hostId = Game1.player.UniqueMultiplayerID;

            pauseTimeAll = new Dictionary<long, bool> { [hostId] = false };
            inSkullAll = new Dictionary<long, bool> { [hostId] = false };
            votePauseAll = new Dictionary<long, bool> { [hostId] = false };
            eventStatus = new Dictionary<long, bool> { [hostId] = false };

            //setup host-authoritative lock settings for main player
            lockMonsters = this.config.LockMonsters;
            lockEnergy = this.config.LockEnergy;
        }

        private void GameLoop_UpdateTicking(object? sender, UpdateTickingEventArgs e)
        {
            //this mod does nothing if a game isn't running
            if (!Context.IsWorldReady) return;

            try
            {
                SyncEventStatus();

                bool pauseRequest = ComputeLocalPauseRequest();

                HandleSkullCavern();

                PublishLocalPauseRequest(pauseRequest);

                bool shouldPauseNow = ShouldPause();

                //this logic only applies for the main player to control the state of the world
                if (Context.IsMainPlayer)
                {
                    if (shouldPauseNow)
                        ApplyWorldPause();
                    else
                        ApplyWorldUnpause();

                    if (shouldPauseNow != shouldPauseLast)
                    {
                        this.Helper.Multiplayer.SendMessage(shouldPauseNow, "pauseCommand", new[] { this.ModManifest.UniqueID });
                        this.Monitor.Log($"[pause] host decision {shouldPauseLast} -> {shouldPauseNow}; pauseRequests={DumpStates(pauseTimeAll)} votes={DumpStates(votePauseAll)} events={DumpStates(eventStatus)} override={pauseOverride}", LogLevel.Trace);
                    }

                    shouldPauseLast = shouldPauseNow;
                }

                HandleSkullShaftFix();

                FreezeBuffsAndHealth(shouldPauseNow);
            }
            catch (Exception ex)
            {
                //A fault mid-tick must never leave the clock frozen at the paused sentinel (the cause of
                //the recurring "time stuck at 6/7 AM, can't unpause" reports). Release it and surface the error.
                RecoverFrozenClock();
                //One concise console line, but the full detail goes to the log file every tick so a *persistent*
                //per-tick fault (which can silently break pausing) is always diagnosable rather than hidden.
                this.Monitor.LogOnce("Pause in Multiplayer encountered an error and released the clock to avoid freezing time. See the TRACE log for details.", LogLevel.Error);
                this.Monitor.Log($"UpdateTicking error (IsMainPlayer={Context.IsMainPlayer}): {ex}", LogLevel.Trace);
            }
        }

        /// <summary>
        /// Safety net for the host: if something left the clock held at the paused sentinel, restore it so
        /// time can never freeze permanently. Falls back to 0 (start of the current 10-minute period) if no
        /// interval was saved.
        /// </summary>
        private void RecoverFrozenClock()
        {
            if (!Context.IsMainPlayer) return;

            if (PauseMath.ShouldRestoreInterval(Game1.gameTimeInterval))
            {
                Game1.gameTimeInterval = PauseMath.RestoredInterval(timeInterval);
                timeInterval = NoSavedInterval;
                shouldPauseLast = false;
            }
        }

        /// <summary>Notify the host whenever this player's event/cutscene status changes.</summary>
        private void SyncEventStatus()
        {
            if (lastEventCheck.Value == Game1.eventUp) return;

            if (Context.IsMainPlayer)
                eventStatus[Game1.player.UniqueMultiplayerID] = Game1.eventUp;
            else
                this.Helper.Multiplayer.SendMessage(Game1.eventUp, "eventUp", modIDs: new[] { this.ModManifest.UniqueID }, playerIDs: new[] { Game1.MasterPlayer.UniqueMultiplayerID });

            lastEventCheck.Value = Game1.eventUp;
        }

        /// <summary>Compute whether this player's local conditions call for time to pause.</summary>
        private bool ComputeLocalPauseRequest()
            => PauseMath.ComputeLocalPause(
                isPlayerFree: Context.IsPlayerFree,
                canPlayerMove: Context.CanPlayerMove,
                usingTool: Game1.player.UsingTool,
                isFishingRodCast: Game1.player.CurrentItem is FishingRod rod && rod.isFishing,
                inBobberBar: Game1.activeClickableMenu is BobberBar,
                inMinigame: Game1.currentMinigame != null);

        /// <summary>Track Skull Cavern presence and replicate single-player's slower clock when everyone is down there.</summary>
        private void HandleSkullCavern()
        {
            //skip skull cavern fix logic if not multiplayer, or if the host has it disabled
            if (!Game1.IsMultiplayer) return;
            if (Context.IsMainPlayer && !this.config.FixSkullTime) return;

            inSkull.Value = Game1.player.currentLocation is MineShaft shaft && shaft.getMineArea() > SkullCavernMinArea;

            if (inSkull.Value != inSkullLast.Value)
            {
                if (Context.IsMainPlayer)
                    inSkullAll[Game1.player.UniqueMultiplayerID] = inSkull.Value;
                else
                    this.Helper.Multiplayer.SendMessage(inSkull.Value, "inSkull", modIDs: new[] { this.ModManifest.UniqueID }, playerIDs: new[] { Game1.MasterPlayer.UniqueMultiplayerID });

                //On fresh entry, reset the shaft-fall baseline to the current depth so entering deals no fall
                //damage. Without this, the first tick computes a huge drop from the stale baseline and nukes
                //the player to 1 HP (the reported quarry-mine / Skull Cavern Invasion bug).
                if (inSkull.Value && Game1.player.currentLocation is MineShaft entered)
                    lastSkullLevel.Value = entered.mineLevel;

                inSkullLast.Value = inSkull.Value;
            }

            //remove time from the interval once per 10-minute period while players are in the skull cavern
            //(all players by default, or any single player when FixSkullTimeAnyPlayer is set).
            //NOTE: inSkullAll only exists on the host, so the skull check MUST stay inside the IsMainPlayer
            //guard — evaluating it on a client would dereference a null dictionary every tick.
            if (Context.IsMainPlayer && Game1.gameTimeInterval > SkullTimeThreshold)
            {
                bool skullSlowdown = config.FixSkullTimeAnyPlayer
                    ? PauseDecider.AnyInSkull(inSkullAll)
                    : PauseDecider.AllInSkull(inSkullAll);
                if (skullSlowdown && !extraTimeAdded)
                {
                    extraTimeAdded = true;
                    Game1.gameTimeInterval -= SkullTimeReduction;
                }
            }

            if (Context.IsMainPlayer && Game1.gameTimeInterval < 10)
                extraTimeAdded = false;
        }

        /// <summary>Publish this player's pause request to the host (or record it directly when host).</summary>
        private void PublishLocalPauseRequest(bool pauseRequest)
        {
            if (pauseTime.Value == pauseRequest) return;

            pauseTime.Value = pauseRequest;

            if (Context.IsMainPlayer)
                pauseTimeAll[Game1.player.UniqueMultiplayerID] = pauseTime.Value;
            else
                this.Helper.Multiplayer.SendMessage(pauseTime.Value, "pauseTime", modIDs: new[] { this.ModManifest.UniqueID }, playerIDs: new[] { Game1.MasterPlayer.UniqueMultiplayerID });

            this.Monitor.Log($"[pause] local request -> {pauseTime.Value} (isMainPlayer={Context.IsMainPlayer})", LogLevel.Trace);
        }

        /// <summary>Host: freeze the clock, NPCs, animals and (optionally) monsters.</summary>
        private void ApplyWorldPause()
        {
            //save the last time interval, if it's not already saved
            timeInterval = PauseMath.IntervalToSaveOnPause(Game1.gameTimeInterval, timeInterval);

            Game1.gameTimeInterval = PausedTimeInterval;

            PauseCharacters();

            if (lockMonsters)
                LockMonsters();
        }

        /// <summary>Host: restore the clock and clear monster locks once unpaused.</summary>
        private void ApplyWorldUnpause()
        {
            //reset time interval if it hasn't been fixed from the last pause; never write back a negative
            //(unsaved) value, which would leave the clock frozen
            if (PauseMath.ShouldRestoreInterval(Game1.gameTimeInterval))
            {
                Game1.gameTimeInterval = PauseMath.RestoredInterval(timeInterval);
                timeInterval = NoSavedInterval;
            }

            monsterLocks.Clear();
        }

        /// <summary>Pause all NPCs and farm animals across every location.</summary>
        private void PauseCharacters()
        {
            foreach (GameLocation location in Game1.locations)
            {
                //I don't know if the game stores null locations, and at this point I'm too afraid to ask
                if (location?.characters == null) continue;

                //pause all NPCs, doesn't seem to work for animals or monsters
                foreach (Character character in location.characters)
                    character.movementPause = 1;

                //pause all farm animals
                if (location is Farm farm)
                    foreach (FarmAnimal animal in farm.getAllFarmAnimals())
                        animal.pauseTimer = 100;
                else if (location is AnimalHouse animalHouse)
                    foreach (FarmAnimal animal in animalHouse.animals.Values)
                        animal.pauseTimer = 100;
            }
        }

        /// <summary>Hold monsters in place at every online farmer's location.</summary>
        private void LockMonsters()
        {
            foreach (Farmer f in Game1.getOnlineFarmers())
            {
                GameLocation location = f.currentLocation;
                if (location?.characters == null) continue;

                foreach (Character c in location.characters)
                {
                    if (c is Monster monster)
                    {
                        if (!monsterLocks.ContainsKey(monster))
                            monsterLocks.Add(monster, monster.Position);
                        monster.Position = monsterLocks[monster];
                    }
                }
            }
        }

        /// <summary>Apply lost-HP penalty when this player drops down a Skull Cavern shaft while paused.</summary>
        private void HandleSkullShaftFix()
        {
            if (this.config.DisableSkullShaftFix || !inSkull.Value) return;

            //inSkull can be stale (HandleSkullCavern early-returns when the skull-time fix is off), so verify the
            //location is actually a MineShaft rather than casting unconditionally and risking an InvalidCastException
            if (Game1.player.currentLocation is not MineShaft shaft) return;

            int levelsDropped = shaft.mineLevel - lastSkullLevel.Value;

            if (PauseMath.ShouldApplyShaftFallDamage(levelsDropped, healthLock.Value != HealthUnlocked, MaxShaftFall))
            {
                Game1.player.health = PauseMath.ApplyShaftFallDamage(Game1.player.health, levelsDropped);
                healthLock.Value = Game1.player.health;
            }

            lastSkullLevel.Value = shaft.mineLevel;
        }

        /// <summary>Hold per-player state while paused: buff durations, and (per config) health and energy.</summary>
        private void FreezeBuffsAndHealth(bool shouldPauseNow)
        {
            //pause food and drink buff durations; this must run for each player independently
            if (shouldPauseNow)
            {
                //set temporary duration locks when newly paused and/or refresh if new food is consumed during pause
                var durations = buffDurations.Value;
                foreach (KeyValuePair<string, Buff> buff in Game1.player.buffs.AppliedBuffs)
                {
                    if (!durations.ContainsKey(buff.Key))
                        durations.Add(buff.Key, buff.Value.millisecondsDuration);
                    else
                        buff.Value.millisecondsDuration = PauseMath.HeldBuffDuration(durations[buff.Key], buff.Value.millisecondsDuration);
                }

                if (lockMonsters)
                {
                    //health lock: initialise to current health, then hold it (allowing increases)
                    healthLock.Value = PauseMath.LockedHealth(healthLock.Value, Game1.player.health, HealthUnlocked);
                    Game1.player.health = healthLock.Value;
                    Game1.player.temporarilyInvincible = true;
                    Game1.player.temporaryInvincibilityTimer = PauseInvincibilityTimer;
                }

                if (lockEnergy)
                {
                    //energy lock: hold stamina so it doesn't regenerate (e.g. standing in bed) while paused
                    energyLock.Value = PauseMath.HeldEnergy(energyLock.Value, Game1.player.stamina);
                    Game1.player.stamina = energyLock.Value;
                }
            }
            else
            {
                buffDurations.Value.Clear();
                healthLock.Value = HealthUnlocked;
                energyLock.Value = float.NaN;

                if (Game1.player.temporaryInvincibilityTimer < PauseInvincibilityThreshold)
                    ResetInvincibility();
            }
        }

        public void votePauseToggle() => ApplyVote(!votePause.Value);

        /// <summary>Set this player's vote and propagate it (host records and announces; client sends to the host).</summary>
        private void ApplyVote(bool value)
        {
            votePause.Value = value;
            if (Context.IsMainPlayer)
            {
                if (!config.EnableVotePause) return;

                votePauseAll[Game1.player.UniqueMultiplayerID] = votePause.Value;
                AnnounceVote(Game1.player.Name, votePause.Value);
            }
            else
            {
                this.Helper.Multiplayer.SendMessage(votePause.Value, "votePause", modIDs: new[] { this.ModManifest.UniqueID }, playerIDs: new[] { Game1.MasterPlayer.UniqueMultiplayerID });
            }
        }

        /// <summary>Host: announce a vote change to all players with the current tally.</summary>
        private void AnnounceVote(string farmerName, bool votedPause)
        {
            string verb = votedPause ? "pause" : "unpause";
            BroadcastInfo($"{farmerName} voted to {verb} the game. {VoteTally()}");
        }

        /// <summary>The "(yes/total)" vote tally string for chat messages.</summary>
        private string VoteTally()
            => $"({PauseDecider.CountVotesToPause(votePauseAll)}/{Game1.getOnlineFarmers().Count})";

        /// <summary>Format a per-player state dictionary for TRACE diagnostics, e.g. "[1234=true, 5678=false]".</summary>
        private static string DumpStates(IReadOnlyDictionary<long, bool> states)
            => states == null ? "null" : "[" + string.Join(", ", states.Select(kv => $"{kv.Key}={kv.Value}")) + "]";

        /// <summary>The display name of an online farmer by id, falling back to the host.</summary>
        private static string FarmerName(long id)
            => (Game1.GetPlayer(id, true) ?? Game1.MasterPlayer).Name;

        /// <summary>Send an info message to every other player and show it locally.</summary>
        private void BroadcastInfo(string message)
        {
            this.Helper.Multiplayer.SendMessage(message, "info", new[] { this.ModManifest.UniqueID });
            Game1.chatBox.addInfoMessage(message);
        }

        private bool ShouldPause()
        {
            if (!Context.IsMainPlayer)
                return pauseCommand;

            //the host's aggregation dictionaries aren't ready until a save has loaded
            if (pauseTimeAll == null)
                return false;

            return PauseDecider.ShouldPause(
                new PauseState(pauseTimeAll, votePauseAll, eventStatus, pauseOverride),
                new PauseRules(
                    enablePauseOverride: config.EnablePauseOverride,
                    enableVotePause: config.EnableVotePause,
                    voteAnyPlayer: config.VoteAnyPlayer,
                    anyCutscenePauses: config.AnyCutscenePauses,
                    anyPlayerPauses: config.AnyPlayerPauses,
                    ignoreHostPause: config.IgnoreHostPauseState,
                    hostId: Game1.player.UniqueMultiplayerID));
        }

        private Vector2 updatePosition()
        {
            var position = new Vector2(Game1.uiViewport.Width - 300, 8f);
            if (Game1.isOutdoorMapSmallerThanViewport())
            {
                position = new Vector2(Math.Min(position.X, -Game1.uiViewport.X + Game1.currentLocation.map.Layers[0].LayerWidth * 64 - 300), 8f);
            }

            position.X += 23;
            position.Y += 55;

            Utility.makeSafe(ref position, 60, 60);

            return position;
        }
    }
}
