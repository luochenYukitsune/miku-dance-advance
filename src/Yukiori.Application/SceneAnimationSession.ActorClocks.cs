using System.Numerics;

namespace Yukiori.Application;

public sealed partial class SceneAnimationSession
{
    // Seeking evaluates the latest mapping in either direction, without replaying past edits.
    private sealed record ActorClock(double SceneFrame, double LocalFrame, double Speed)
    {
        public double At(double frame) => Math.FusedMultiplyAdd(frame - SceneFrame, Speed, LocalFrame);
    }

    private bool HasActorClocks => entries.Length == 2 && (entries[0].Clock is not null || entries[1].Clock is not null);

    /// <summary>Experimental session-only opt-in. With ContinueAfterMotionEnd, allow one
    /// independent motion clock in a shared world of exactly two rigid characters.
    /// The other character and the solver keep following scene time.</summary>
    public bool EnableSharedActorClocks { get; init; }

    /// <summary>Experimental, session-only playback for two motion-bound characters with
    /// ContinueAfterMotionEnd enabled. Both must have physics off, or both must belong to
    /// the rigid world selected by EnableSharedActorClocks. No PMM controls, soft physics
    /// or outside parents. Clear clocks before changing bindings. A paused motion contributes
    /// no impulses, but its bodies still participate in every shared physics step.</summary>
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
        RequireActorClockSupport(index);
        if (!double.IsFinite(speed) || speed < 0) throw new ArgumentOutOfRangeException(nameof(speed));
        double start = localFrame ?? entries[index].MotionFrame(CurrentFrame);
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

    internal void RequireReplayPair() => RequireActorClockSupport(0);

    internal void ApplyReplayImpulse(Guid actorId, int localBodyIndex, Vector3 linear, Vector3 angular)
    {
        RequireHealthy();
        var world = sharedWorld ?? throw new InvalidOperationException("Replay requires a shared world.");
        try { world.ApplyWorldImpulse(actorId, localBodyIndex, linear, angular); }
        catch (Exception error) when (world.IsFaulted)
        {
            MarkFault(error);
            sharedStatus!.IsFaulted = true;
            throw;
        }
    }

    private void RequireActorClockSupport(int index)
    {
        if (!ContinueAfterMotionEnd || pmmControls is not null || coupledSoftBodies ||
            softPhysicsFactory is not null || outsideBindings.Length != 0 || entries.Length != 2 ||
            entries.Any(e => e.Object.Role != ModelRole.Character || e.Motion is null))
            throw new InvalidOperationException("Independent clocks require two realtime characters without PMM controls, soft physics or outside parents.");

        if (sharedPhysicsFactory is null)
        {
            if (entries.Any(e => e.Motion!.PhysicsEnabled))
                throw new InvalidOperationException("Independent physics worlds do not support actor clocks.");
            return;
        }

        if (!EnableSharedActorClocks || sharedWorld is null || entries.Any(e =>
            !e.Motion!.PhysicsEnabled || e.Motion.Model.SoftBodies.Count != 0 || !sharedWorld.ContainsActor(e.Object.Id)))
            throw new InvalidOperationException("Shared actor clocks require explicit opt-in and two active rigid characters.");
        if (entries[1 - index].Clock is not null)
            throw new InvalidOperationException("Clear the other character's clock before changing this one.");
    }

    // Pause holds authored input only. The body stays dynamic, and the shared solver
    // still steps. Test the unclamped time so holding a last pose cannot repeat a push.
    private bool ShouldApplySharedImpulses(Entry entry, BoundaryClock boundary)
    {
        if (entry.Clock is not { } clock) return ShouldApplyMotionImpulses(entry.Controller!, boundary.Frame);
        double local = clock.At(boundary.Frame);
        return boundary.Step && clock.Speed > 0 && local >= 0 && ShouldApplyMotionImpulses(entry.Controller!, local);
    }

    private void ChangeActorClock(int index, ActorClock? clock, CancellationToken token)
    {
        CompletePreviewLeaves(token);
        var next = (Entry[])entries.Clone();
        next[index] = next[index] with { Clock = clock };
        // Resample at the exact scene time, even when it is fractional or the old pose was held.
        if (sharedWorld is not null)
            EvaluateShared(CurrentFrame, 0, reset: false, token, CurrentRemainder, next);
        else
            EvaluateIndependent(next, CurrentFrame, 0, reset: false, token, CurrentRemainder);
    }
}
