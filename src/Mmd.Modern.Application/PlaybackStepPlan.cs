using Mmd.Modern.Physics;

namespace Mmd.Modern.Application;

// The host supplies elapsed seconds. Discarded whole ticks move the sampling grid,
// never the solver. Keep the last actual sample separate until display is complete.
internal readonly record struct PlaybackStepPlan(int Steps, int Discarded, double RemainderSeconds)
{
    internal static PlaybackStepPlan Create(double pendingSeconds, double elapsedSeconds)
    {
        double available = pendingSeconds + elapsedSeconds;
        int requested = CharacterPhysicsSession.CountFixedSteps(available);
        int steps = Math.Min(CharacterPhysicsSession.MaximumSubsteps, requested);
        return new(steps, requested - steps,
            Math.Max(0, available - requested * CharacterPhysicsSession.FixedStepSeconds));
    }

    internal double DiscardedSeconds => Discarded * CharacterPhysicsSession.FixedStepSeconds;

    internal static double NextTick(double grid, bool realtime = false)
    {
        double next = grid + RealtimeAdvance.FramesPerTick;
        return realtime ? RealtimeAdvance.NormalizeTick(next) : next;
    }

    internal double GridAfter(double solved) => solved + Discarded * RealtimeAdvance.FramesPerTick;
}
