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

    internal bool NeedsDisplay(double solved, double display)
        => Steps == 0 || Discarded != 0 || solved != display;

    // Visit distinct local ends in source order. A final display can itself finish
    // an equal end. Before stepping, include an end reached by the previous grid
    // but not by its display (for example the representable value just before a key).
    internal static IEnumerable<uint> PendingEnds<T>(IEnumerable<T> actors,
        Func<T, CharacterAnimationController?> controllerOf, double through, bool beforeStep = false)
    {
        SortedSet<uint>? ends = null;
        foreach (var actor in actors)
        {
            if (controllerOf(actor) is not { HasFinalBonePose: false } controller) continue;
            uint end = controller.DurationFrames;
            if (end < through || beforeStep && end == through) (ends ??= []).Add(end);
        }
        return ends ?? Enumerable.Empty<uint>();
    }

    internal double GridAfter(double solved) => solved + Discarded * RealtimeAdvance.FramesPerTick;
}
