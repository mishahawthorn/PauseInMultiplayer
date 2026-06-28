using FluentAssertions;
using NUnit.Framework;
using PauseInMultiplayer;

namespace PauseInMultiplayer.Tests
{
    [TestFixture]
    public class PauseMathTests
    {
        private const int Unlocked = -100;

        // --- ComputeLocalPause ---
        // Args: isPlayerFree, canPlayerMove, usingTool, isFishingRodCast, inBobberBar, inMinigame

        [Test]
        public void Free_and_idle_does_not_pause()
        {
            PauseMath.ComputeLocalPause(true, true, false, false, false, false).Should().BeFalse();
        }

        [Test]
        public void Not_player_free_pauses()
        {
            // e.g. menu open, dialogue, shopping
            PauseMath.ComputeLocalPause(false, true, false, false, false, false).Should().BeTrue();
        }

        [Test]
        public void Cannot_move_pauses_even_when_player_free()
        {
            PauseMath.ComputeLocalPause(true, false, false, false, false, false).Should().BeTrue();
        }

        [Test]
        public void Using_tool_does_not_pause_even_if_not_free()
        {
            // swinging a tool keeps time running
            PauseMath.ComputeLocalPause(false, false, true, false, false, false).Should().BeFalse();
        }

        [Test]
        public void Cast_fishing_rod_does_not_pause()
        {
            // rod cast and waiting for a bite: time keeps running
            PauseMath.ComputeLocalPause(false, true, false, true, false, false).Should().BeFalse();
        }

        [Test]
        public void Bobber_minigame_pauses_even_while_rod_is_cast()
        {
            // the critical ordering: rod-cast unpauses, then the catch minigame re-pauses on top
            PauseMath.ComputeLocalPause(false, true, false, true, true, false).Should().BeTrue();
        }

        [Test]
        public void Minigame_pauses()
        {
            PauseMath.ComputeLocalPause(true, true, false, false, false, true).Should().BeTrue();
        }

        [Test]
        public void Minigame_pauses_even_when_using_tool()
        {
            // minigame check is last, so it wins over the tool unpause
            PauseMath.ComputeLocalPause(true, true, true, false, false, true).Should().BeTrue();
        }

        // --- Shaft fall damage ---

        private const int MaxFall = 50;

        [TestCase(1, false)]    // one level: not a shaft fall
        [TestCase(2, true)]     // dropped 2+ levels
        [TestCase(10, true)]
        [TestCase(0, false)]
        [TestCase(50, true)]    // at the cap
        [TestCase(51, false)]   // just over the cap: a warp, not a fall
        [TestCase(77256, false)] // quarry-mine / Skull Cavern Invasion warp: must NOT penalise
        public void ShouldApplyShaftFallDamage_requires_sane_multi_level_drop_and_lock(int levels, bool expected)
        {
            PauseMath.ShouldApplyShaftFallDamage(levels, healthLocked: true, maxFall: MaxFall).Should().Be(expected);
        }

        [Test]
        public void ShouldApplyShaftFallDamage_false_when_not_locked()
        {
            PauseMath.ShouldApplyShaftFallDamage(5, healthLocked: false, maxFall: MaxFall).Should().BeFalse();
        }

        [TestCase(100, 3, 91)]    // 100 - 3*3
        [TestCase(10, 5, 1)]      // 10 - 15 -> clamped to 1
        [TestCase(5, 100, 1)]     // never below 1
        public void ApplyShaftFallDamage_subtracts_three_per_level_min_one(int health, int levels, int expected)
        {
            PauseMath.ApplyShaftFallDamage(health, levels).Should().Be(expected);
        }

        // --- Held buff duration ---

        [TestCase(1000, 800, 1000)]   // ticked down: restore to remembered
        [TestCase(1000, 1000, 1000)]  // unchanged
        [TestCase(1000, 1200, 1200)]  // new longer food mid-pause wins
        public void HeldBuffDuration_holds_longest_seen(int remembered, int current, int expected)
        {
            PauseMath.HeldBuffDuration(remembered, current).Should().Be(expected);
        }

        // --- Locked health ---

        [Test]
        public void LockedHealth_initialises_to_current_when_unlocked()
        {
            PauseMath.LockedHealth(Unlocked, 80, Unlocked).Should().Be(80);
        }

        [Test]
        public void LockedHealth_holds_when_health_would_drop()
        {
            PauseMath.LockedHealth(80, 50, Unlocked).Should().Be(80);
        }

        [Test]
        public void LockedHealth_rises_when_player_heals()
        {
            PauseMath.LockedHealth(80, 95, Unlocked).Should().Be(95);
        }

        // --- Held energy ---

        [Test]
        public void HeldEnergy_initialises_to_current_when_unlocked()
        {
            PauseMath.HeldEnergy(float.NaN, 120f).Should().Be(120f);
        }

        [Test]
        public void HeldEnergy_holds_when_energy_would_drop()
        {
            PauseMath.HeldEnergy(120f, 100f).Should().Be(120f);
        }

        [Test]
        public void HeldEnergy_rises_when_player_gains_energy()
        {
            PauseMath.HeldEnergy(120f, 150f).Should().Be(150f);
        }

        // --- Interval save / restore ---

        [Test]
        public void IntervalToSaveOnPause_keeps_real_current_interval()
        {
            PauseMath.IntervalToSaveOnPause(currentInterval: 4200, previouslySaved: -100).Should().Be(4200);
        }

        [Test]
        public void IntervalToSaveOnPause_retains_saved_when_current_is_negative()
        {
            // already paused (negative sentinel): don't overwrite the saved interval with garbage
            PauseMath.IntervalToSaveOnPause(currentInterval: -100, previouslySaved: 4200).Should().Be(4200);
        }

        [TestCase(-100, true)]
        [TestCase(-1, true)]
        [TestCase(0, false)]
        [TestCase(4200, false)]
        public void ShouldRestoreInterval_true_only_while_clock_held(int current, bool expected)
        {
            PauseMath.ShouldRestoreInterval(current).Should().Be(expected);
        }

        [TestCase(4200, 4200)]   // restores the saved value
        [TestCase(0, 0)]
        [TestCase(-100, 0)]      // unsaved sentinel must not re-freeze the clock
        [TestCase(-1, 0)]
        public void RestoredInterval_never_returns_negative(int saved, int expected)
        {
            PauseMath.RestoredInterval(saved).Should().Be(expected);
        }
    }
}
