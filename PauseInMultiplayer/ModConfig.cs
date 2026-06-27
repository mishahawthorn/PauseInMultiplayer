using StardewModdingAPI;

namespace PauseInMultiplayer
{
    /// <summary>The mod's user-configurable settings, persisted to <c>config.json</c>.</summary>
    public class ModConfig
    {
        public bool ShowPauseX { get; set; } = true;

        public bool FixSkullTime { get; set; } = true;

        public bool DisableSkullShaftFix { get; set; } = false;

        public bool LockMonsters { get; set; } = true;

        /// <summary>Hold each player's energy while paused so it doesn't regenerate (e.g. standing in bed).</summary>
        public bool LockEnergy { get; set; } = false;

        public bool AnyCutscenePauses { get; set; } = false;

        /// <summary>Pause when any single player's local conditions call for it, instead of requiring all players.</summary>
        public bool AnyPlayerPauses { get; set; } = false;

        /// <summary>Exclude the host's own pause state from the normal rule (for dedicated-server / idle-host setups).</summary>
        public bool IgnoreHostPauseState { get; set; } = false;

        /// <summary>Slow Skull Cavern time when any player is down there, instead of requiring all players.</summary>
        public bool FixSkullTimeAnyPlayer { get; set; } = false;

        public bool EnableVotePause { get; set; } = true;

        /// <summary>Allow any single vote to pause, instead of requiring a unanimous vote.</summary>
        public bool VoteAnyPlayer { get; set; } = false;

        public bool JoinVoteMatchesHost { get; set; } = true;

        public SButton VotePauseHotkey { get; set; } = SButton.Pause;

        public bool EnablePauseOverride { get; set; } = true;

        public SButton PauseOverrideHotkey { get; set; } = SButton.Scroll;

        public bool DisplayVotePauseMessages { get; set; } = true;
    }
}
