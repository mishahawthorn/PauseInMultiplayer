using System;

namespace PauseInMultiplayer
{
    /// <summary>
    /// Pure per-player pause arithmetic with no Stardew Valley dependencies. The mod reads the
    /// relevant values off the live game and passes them in, so the ordering/threshold logic that
    /// is easy to break can be unit tested without the game or SMAPI on the build machine.
    /// </summary>
    public static class PauseMath
    {
        /// <summary>
        /// Whether this player's local conditions call for time to pause. Order matters: a cast
        /// fishing rod unpauses, but the bobber minigame re-pauses on top of it.
        /// </summary>
        /// <param name="isPlayerFree"><c>Context.IsPlayerFree</c>.</param>
        /// <param name="canPlayerMove"><c>Context.CanPlayerMove</c>.</param>
        /// <param name="usingTool"><c>Game1.player.UsingTool</c>.</param>
        /// <param name="isFishingRodCast">The current item is a fishing rod that has been cast.</param>
        /// <param name="inBobberBar">The fishing "catch" minigame (<c>BobberBar</c>) is open.</param>
        /// <param name="inMinigame">Any minigame is active (<c>Game1.currentMinigame != null</c>).</param>
        public static bool ComputeLocalPause(
            bool isPlayerFree,
            bool canPlayerMove,
            bool usingTool,
            bool isFishingRodCast,
            bool inBobberBar,
            bool inMinigame)
        {
            bool pause = !isPlayerFree;

            if (!canPlayerMove)
                pause = true;

            //time should not be paused when using a tool
            if (usingTool)
                pause = false;

            //rod has been cast but we're not in the catch minigame yet; the bobber check re-pauses if needed
            if (isFishingRodCast)
                pause = false;

            if (inBobberBar)
                pause = true;

            if (inMinigame)
                pause = true;

            return pause;
        }

        /// <summary>Whether the Skull Cavern shaft-fall HP penalty should apply this tick.</summary>
        /// <param name="levelsDropped">Mine levels descended since the last check.</param>
        /// <param name="healthLocked">Whether health is currently locked (i.e. paused).</param>
        /// <param name="maxFall">
        /// Upper bound on a believable single shaft fall. Drops beyond this are teleports/warps (e.g. the
        /// quarry mine's huge level number, or the Skull Cavern Invasion event) and must not be penalised.
        /// </param>
        public static bool ShouldApplyShaftFallDamage(int levelsDropped, bool healthLocked, int maxFall)
            => levelsDropped > 1 && levelsDropped <= maxFall && healthLocked;

        /// <summary>Health after dropping <paramref name="levelsDropped"/> mine levels in one fall; never below 1.</summary>
        public static int ApplyShaftFallDamage(int currentHealth, int levelsDropped)
            => Math.Max(1, currentHealth - levelsDropped * 3);

        /// <summary>
        /// The duration to hold a buff at while paused so it doesn't tick down: the longest duration
        /// seen since the pause began. (If new food is eaten mid-pause with a longer duration, that wins.)
        /// </summary>
        public static int HeldBuffDuration(int rememberedDuration, int currentDuration)
            => Math.Max(rememberedDuration, currentDuration);

        /// <summary>
        /// The health value to lock the player to while paused: initialise to the current health, then
        /// never let it drop below the locked value (but allow it to rise, e.g. from healing).
        /// </summary>
        /// <param name="currentLock">The current lock, or <paramref name="unlockedSentinel"/> if not yet locked.</param>
        public static int LockedHealth(int currentLock, int currentHealth, int unlockedSentinel)
            => currentLock == unlockedSentinel
                ? currentHealth
                : Math.Max(currentLock, currentHealth);

        /// <summary>
        /// The energy (stamina) value to hold the player at while paused so it doesn't regenerate in bed:
        /// initialise to the current energy (passing <see cref="float.NaN"/> as the lock), then never let it
        /// drop below the locked value (but allow it to rise).
        /// </summary>
        public static float HeldEnergy(float currentLock, float currentEnergy)
            => float.IsNaN(currentLock) ? currentEnergy : Math.Max(currentLock, currentEnergy);

        /// <summary>
        /// The value to remember as the saved game-time interval when pausing: keep a real (non-negative)
        /// current interval, otherwise retain whatever was previously saved.
        /// </summary>
        public static int IntervalToSaveOnPause(int currentInterval, int previouslySaved)
            => currentInterval >= 0 ? currentInterval : previouslySaved;

        /// <summary>Whether the saved interval still needs restoring (the clock is still held at the paused sentinel).</summary>
        public static bool ShouldRestoreInterval(int currentInterval)
            => currentInterval < 0;

        /// <summary>
        /// The interval to restore the clock to when unpausing: the saved value, or 0 (start of the current
        /// 10-minute period) if nothing valid was saved. Never returns a negative value, which would re-freeze
        /// the clock.
        /// </summary>
        public static int RestoredInterval(int savedInterval)
            => savedInterval >= 0 ? savedInterval : 0;
    }
}
