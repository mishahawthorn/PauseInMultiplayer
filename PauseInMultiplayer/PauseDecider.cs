using System.Collections.Generic;
using System.Linq;

namespace PauseInMultiplayer
{
    /// <summary>
    /// Pure pause-decision logic with no Stardew Valley dependencies, so it can be unit tested
    /// without the game or SMAPI on the build machine. The host aggregates per-player state
    /// collected from the game and asks these methods what to do.
    /// </summary>
    public static class PauseDecider
    {
        /// <summary>Whether the host should pause the world, given the aggregated player state and rules.</summary>
        public static bool ShouldPause(PauseState state, PauseRules rules)
        {
            // A manual host override beats everything else.
            if (rules.EnablePauseOverride && state.PauseOverride)
                return true;

            // Vote to pause: unanimous by default, or any single vote when VoteAnyPlayer is set.
            if (rules.EnableVotePause && state.VotePauses.Count > 0)
            {
                bool votePassed = rules.VoteAnyPlayer
                    ? state.VotePauses.Values.Any(v => v)
                    : state.VotePauses.Values.All(v => v);
                if (votePassed)
                    return true;
            }

            // Any player is in a cutscene (opt-in).
            if (rules.AnyCutscenePauses && state.EventStatus.Values.Any(up => up))
                return true;

            // Normal rule over per-player pause requests. Optionally exclude the host's own request
            // (dedicated-server setups where the host is an idle bystander), and optionally pause when
            // ANY player requests rather than requiring all.
            var requests = state.PauseRequests
                .Where(kv => !rules.IgnoreHostPause || kv.Key != rules.HostId)
                .Select(kv => kv.Value)
                .ToList();

            if (requests.Count == 0)
                return false;

            return rules.AnyPlayerPauses
                ? requests.Any(p => p)
                : requests.All(p => p);
        }

        /// <summary>Whether every player is currently in the Skull Cavern. Null (no host data) is treated as false.</summary>
        public static bool AllInSkull(IReadOnlyDictionary<long, bool> inSkull)
            => inSkull != null && inSkull.Count > 0 && inSkull.Values.All(v => v);

        /// <summary>Whether at least one player is currently in the Skull Cavern. Null (no host data) is treated as false.</summary>
        public static bool AnyInSkull(IReadOnlyDictionary<long, bool> inSkull)
            => inSkull != null && inSkull.Values.Any(v => v);

        /// <summary>Number of players currently voting to pause.</summary>
        public static int CountVotesToPause(IReadOnlyDictionary<long, bool> votePauses)
            => votePauses.Values.Count(v => v);
    }

    /// <summary>The host-controlled rules that shape the pause decision (a game-free view of the relevant config).</summary>
    public readonly struct PauseRules
    {
        public bool EnablePauseOverride { get; }
        public bool EnableVotePause { get; }
        /// <summary>Pause when any single player votes, instead of requiring a unanimous vote.</summary>
        public bool VoteAnyPlayer { get; }
        public bool AnyCutscenePauses { get; }
        /// <summary>Pause when any single player's local conditions call for it, instead of requiring all.</summary>
        public bool AnyPlayerPauses { get; }
        /// <summary>Exclude the host's own pause request from the normal rule (dedicated-server setups).</summary>
        public bool IgnoreHostPause { get; }
        /// <summary>The host's player id, used when <see cref="IgnoreHostPause"/> is set.</summary>
        public long HostId { get; }

        public PauseRules(
            bool enablePauseOverride,
            bool enableVotePause,
            bool voteAnyPlayer,
            bool anyCutscenePauses,
            bool anyPlayerPauses,
            bool ignoreHostPause,
            long hostId)
        {
            EnablePauseOverride = enablePauseOverride;
            EnableVotePause = enableVotePause;
            VoteAnyPlayer = voteAnyPlayer;
            AnyCutscenePauses = anyCutscenePauses;
            AnyPlayerPauses = anyPlayerPauses;
            IgnoreHostPause = ignoreHostPause;
            HostId = hostId;
        }
    }

    /// <summary>An immutable snapshot of the per-player state the host uses to decide pausing.</summary>
    public readonly struct PauseState
    {
        /// <summary>Whether each player's local conditions (menus, dialogue, etc.) call for a pause.</summary>
        public IReadOnlyDictionary<long, bool> PauseRequests { get; }

        /// <summary>Whether each player has voted to pause.</summary>
        public IReadOnlyDictionary<long, bool> VotePauses { get; }

        /// <summary>Whether each player is currently in an event/cutscene.</summary>
        public IReadOnlyDictionary<long, bool> EventStatus { get; }

        /// <summary>Whether the host has toggled the manual pause override on.</summary>
        public bool PauseOverride { get; }

        public PauseState(
            IReadOnlyDictionary<long, bool> pauseRequests,
            IReadOnlyDictionary<long, bool> votePauses,
            IReadOnlyDictionary<long, bool> eventStatus,
            bool pauseOverride)
        {
            PauseRequests = pauseRequests;
            VotePauses = votePauses;
            EventStatus = eventStatus;
            PauseOverride = pauseOverride;
        }
    }
}
