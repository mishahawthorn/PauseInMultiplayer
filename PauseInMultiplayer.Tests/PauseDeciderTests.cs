using System.Collections.Generic;
using FluentAssertions;
using NUnit.Framework;
using PauseInMultiplayer;

namespace PauseInMultiplayer.Tests
{
    [TestFixture]
    public class PauseDeciderTests
    {
        private static Dictionary<long, bool> Players(params bool[] values)
        {
            var dict = new Dictionary<long, bool>();
            for (int i = 0; i < values.Length; i++)
                dict[i] = values[i];
            return dict;
        }

        private static readonly Dictionary<long, bool> None = new Dictionary<long, bool>();

        private static PauseState State(
            Dictionary<long, bool>? pauseRequests = null,
            Dictionary<long, bool>? votePauses = null,
            Dictionary<long, bool>? eventStatus = null,
            bool pauseOverride = false)
            => new PauseState(
                pauseRequests ?? None,
                votePauses ?? None,
                eventStatus ?? None,
                pauseOverride);

        private static PauseRules Rules(
            bool enablePauseOverride = false,
            bool enableVotePause = false,
            bool voteAnyPlayer = false,
            bool anyCutscenePauses = false,
            bool anyPlayerPauses = false,
            bool ignoreHostPause = false,
            long hostId = 0)
            => new PauseRules(
                enablePauseOverride,
                enableVotePause,
                voteAnyPlayer,
                anyCutscenePauses,
                anyPlayerPauses,
                ignoreHostPause,
                hostId);

        // --- Normal "all players request pause" rule ---

        [Test]
        public void Pauses_when_all_players_request_pause()
        {
            var state = State(pauseRequests: Players(true, true, true));
            PauseDecider.ShouldPause(state, Rules()).Should().BeTrue();
        }

        [Test]
        public void Does_not_pause_when_any_player_does_not_request_pause()
        {
            var state = State(pauseRequests: Players(true, false, true));
            PauseDecider.ShouldPause(state, Rules()).Should().BeFalse();
        }

        [Test]
        public void Does_not_pause_with_no_players()
        {
            var state = State(pauseRequests: None);
            PauseDecider.ShouldPause(state, Rules()).Should().BeFalse();
        }

        [Test]
        public void Pauses_for_single_player_requesting_pause()
        {
            var state = State(pauseRequests: Players(true));
            PauseDecider.ShouldPause(state, Rules()).Should().BeTrue();
        }

        // --- Manual override ---

        [Test]
        public void Override_forces_pause_even_when_no_one_requests()
        {
            var state = State(pauseRequests: Players(false, false), pauseOverride: true);
            PauseDecider.ShouldPause(state, Rules(enablePauseOverride: true)).Should().BeTrue();
        }

        [Test]
        public void Override_is_ignored_when_disabled()
        {
            var state = State(pauseRequests: Players(false), pauseOverride: true);
            PauseDecider.ShouldPause(state, Rules(enablePauseOverride: false)).Should().BeFalse();
        }

        // --- Vote to pause ---

        [Test]
        public void Unanimous_vote_forces_pause()
        {
            var state = State(pauseRequests: Players(false), votePauses: Players(true, true));
            PauseDecider.ShouldPause(state, Rules(enableVotePause: true)).Should().BeTrue();
        }

        [Test]
        public void Partial_vote_does_not_force_pause()
        {
            var state = State(pauseRequests: Players(false), votePauses: Players(true, false));
            PauseDecider.ShouldPause(state, Rules(enableVotePause: true)).Should().BeFalse();
        }

        [Test]
        public void Empty_vote_set_does_not_force_pause()
        {
            var state = State(pauseRequests: Players(false), votePauses: None);
            PauseDecider.ShouldPause(state, Rules(enableVotePause: true)).Should().BeFalse();
        }

        [Test]
        public void Unanimous_vote_is_ignored_when_voting_disabled()
        {
            var state = State(pauseRequests: Players(false), votePauses: Players(true, true));
            PauseDecider.ShouldPause(state, Rules(enableVotePause: false)).Should().BeFalse();
        }

        // --- Any-cutscene-pauses ---

        [Test]
        public void Any_cutscene_forces_pause_when_enabled()
        {
            var state = State(pauseRequests: Players(false), eventStatus: Players(false, true));
            PauseDecider.ShouldPause(state, Rules(anyCutscenePauses: true)).Should().BeTrue();
        }

        [Test]
        public void Cutscene_does_not_force_pause_when_disabled()
        {
            var state = State(pauseRequests: Players(false), eventStatus: Players(true));
            PauseDecider.ShouldPause(state, Rules(anyCutscenePauses: false)).Should().BeFalse();
        }

        [Test]
        public void No_cutscene_in_progress_does_not_force_pause()
        {
            var state = State(pauseRequests: Players(false), eventStatus: Players(false, false));
            PauseDecider.ShouldPause(state, Rules(anyCutscenePauses: true)).Should().BeFalse();
        }

        // --- Any single vote pauses (VoteAnyPlayer) ---

        [Test]
        public void Any_single_vote_pauses_when_VoteAnyPlayer()
        {
            var state = State(pauseRequests: Players(false), votePauses: Players(true, false));
            PauseDecider.ShouldPause(state, Rules(enableVotePause: true, voteAnyPlayer: true)).Should().BeTrue();
        }

        [Test]
        public void No_votes_does_not_pause_when_VoteAnyPlayer()
        {
            var state = State(pauseRequests: Players(false), votePauses: Players(false, false));
            PauseDecider.ShouldPause(state, Rules(enableVotePause: true, voteAnyPlayer: true)).Should().BeFalse();
        }

        // --- Any player pauses (AnyPlayerPauses) ---

        [Test]
        public void Any_player_request_pauses_when_AnyPlayerPauses()
        {
            var state = State(pauseRequests: Players(true, false, false));
            PauseDecider.ShouldPause(state, Rules(anyPlayerPauses: true)).Should().BeTrue();
        }

        [Test]
        public void No_player_request_does_not_pause_when_AnyPlayerPauses()
        {
            var state = State(pauseRequests: Players(false, false));
            PauseDecider.ShouldPause(state, Rules(anyPlayerPauses: true)).Should().BeFalse();
        }

        // --- Ignore host pause (dedicated server) ---

        [Test]
        public void IgnoreHostPause_excludes_host_from_all_rule()
        {
            // host (id 0) is never paused, farmhand (id 1) is; without the host blocking, this should pause
            var requests = new Dictionary<long, bool> { [0] = false, [1] = true };
            var state = new PauseState(requests, None, None, false);
            PauseDecider.ShouldPause(state, Rules(ignoreHostPause: true, hostId: 0)).Should().BeTrue();
        }

        [Test]
        public void IgnoreHostPause_with_only_host_does_not_pause()
        {
            // dedicated host alone: nobody real to pause for
            var requests = new Dictionary<long, bool> { [0] = true };
            var state = new PauseState(requests, None, None, false);
            PauseDecider.ShouldPause(state, Rules(ignoreHostPause: true, hostId: 0)).Should().BeFalse();
        }

        [Test]
        public void Without_IgnoreHostPause_host_request_still_counts()
        {
            var requests = new Dictionary<long, bool> { [0] = false, [1] = true };
            var state = new PauseState(requests, None, None, false);
            PauseDecider.ShouldPause(state, Rules(hostId: 0)).Should().BeFalse();
        }

        // --- AllInSkull / AnyInSkull ---

        [Test]
        public void AllInSkull_true_when_every_player_in_skull()
        {
            PauseDecider.AllInSkull(Players(true, true)).Should().BeTrue();
        }

        [Test]
        public void AnyInSkull_true_when_one_player_in_skull()
        {
            PauseDecider.AnyInSkull(Players(false, true)).Should().BeTrue();
        }

        [Test]
        public void AnyInSkull_false_when_none_in_skull()
        {
            PauseDecider.AnyInSkull(Players(false, false)).Should().BeFalse();
        }

        [Test]
        public void AllInSkull_false_when_null()
        {
            // a client has no host aggregation dictionary; must not throw
            PauseDecider.AllInSkull(null!).Should().BeFalse();
        }

        [Test]
        public void AnyInSkull_false_when_null()
        {
            PauseDecider.AnyInSkull(null!).Should().BeFalse();
        }

        [Test]
        public void AllInSkull_false_when_any_player_out()
        {
            PauseDecider.AllInSkull(Players(true, false)).Should().BeFalse();
        }

        [Test]
        public void AllInSkull_false_when_empty()
        {
            PauseDecider.AllInSkull(None).Should().BeFalse();
        }

        // --- CountVotesToPause ---

        [TestCase(0, false, false, false)]
        [TestCase(1, true, false, false)]
        [TestCase(2, true, false, true)]
        [TestCase(3, true, true, true)]
        public void CountVotesToPause_counts_yes_votes(int expected, bool a, bool b, bool c)
        {
            PauseDecider.CountVotesToPause(Players(a, b, c)).Should().Be(expected);
        }
    }
}
