using Yukiori.Core;

namespace Yukiori.Application;

public sealed partial class SceneAnimationSession
{
    // Seeking evaluates the latest mapping in either direction, without replaying past edits.
    private sealed record ActorClock(double SceneFrame, double LocalFrame, double Speed)
    {
        public double At(double frame) => Math.FusedMultiplyAdd(frame - SceneFrame, Speed, LocalFrame);
    }

    private bool HasActorClocks => entries.Length == 2 && (entries[0].Clock is not null || entries[1].Clock is not null);

    /// <summary>Experimental, session-only playback for two motion-bound characters with
    /// ContinueAfterMotionEnd enabled and both PhysicsEnabled options off. No shared world, PMM,
    /// soft-body factory or outside parents. Clear both clocks before changing the bindings.</summary>
    /// <param name="objectId">The actor to sample again at the current scene time.</param>
    /// <param name="speed">Nonnegative local frames per scene frame. Zero pauses this actor.
    /// Resume with a positive speed and omit localFrame to continue from the held pose.</param>
    /// <param name="localFrame">New fractional position in the clip, or the last published local frame.
    /// Subsequent advances and integer scene seeks use this latest anchor and clamp to the clip.</param>
    /// <param name="cancellationToken">Cancels sampling.</param>
    public void SetActorClock(Guid objectId, double speed, double? localFrame = null,
        CancellationToken cancellationToken = default)
    {
        RequireHealthyWithoutPreviewCompletion();
        cancellationToken.ThrowIfCancellationRequested();
        int index = Index(objectId);
        if (!ContinueAfterMotionEnd || pmmControls is not null || sharedPhysicsFactory is not null ||
            coupledSoftBodies || softPhysicsFactory is not null || outsideBindings.Length != 0 ||
            entries.Length != 2 || entries.Any(e => e.Object.Role != ModelRole.Character || e.Motion is not { PhysicsEnabled: false }))
            throw new InvalidOperationException("Independent clocks require two realtime characters without physics, PMM controls or outside parents.");
        if (!double.IsFinite(speed) || speed < 0) throw new ArgumentOutOfRangeException(nameof(speed));
        double start = localFrame ?? states[index].LocalFrame;
        if (!double.IsFinite(start) || start < 0 || start > states[index].DurationFrames)
            throw new ArgumentOutOfRangeException(nameof(localFrame));

        ChangeActorClock(index, new(CurrentFrame, start, speed), cancellationToken);
    }

    /// <summary>Return this character to the clamped scene frame immediately.</summary>
    public void ClearActorClock(Guid objectId, CancellationToken cancellationToken = default)
    {
        RequireHealthyWithoutPreviewCompletion();
        cancellationToken.ThrowIfCancellationRequested();
        int index = Index(objectId);
        if (entries[index].Clock is not null) ChangeActorClock(index, null, cancellationToken);
    }

    // Keep both the product and addition errors. Reconstructing the remainder from the
    // difference of two published frames can lose the low bits again at a discrete key.
    private OriginalFrameScene AdvanceActorClocks(double elapsedSeconds, CancellationToken token)
    {
        if (elapsedSeconds == 0) return published;
        double delta = elapsedSeconds * FramesPerSecond;
        double productError = Math.FusedMultiplyAdd(elapsedSeconds, FramesPerSecond, -delta);
        var (frame, sumError) = TwoSum(CurrentFrame, delta);
        var (target, remainder) = TwoSum(frame, sourceFrameCorrection + (sumError + productError));
        if (target > uint.MaxValue) throw new ArgumentOutOfRangeException(nameof(elapsedSeconds));
        if (target == CurrentFrame)
        {
            sourceFrameCorrection = remainder;
            return published;
        }
        return EvaluateIndependent((Entry[])entries.Clone(), target, elapsedSeconds, false, token, remainder);

        static (double Sum, double Error) TwoSum(double a, double b)
        {
            double sum = a + b;
            double part = sum - a;
            return (sum, (a - (sum - part)) + (b - part));
        }
    }

    private void ChangeActorClock(int index, ActorClock? clock, CancellationToken token)
    {
        var next = (Entry[])entries.Clone();
        next[index] = next[index] with { Clock = clock };
        // Resample at the exact scene time, even when it is fractional or the old pose was held.
        bool wasIndependent = HasActorClocks;
        EvaluateIndependent(next, CurrentFrame, 0, reset: false, token);
        if (!wasIndependent || !HasActorClocks) sourceFrameCorrection = 0;
    }
}
