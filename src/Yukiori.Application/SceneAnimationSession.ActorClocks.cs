// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Application;

public sealed partial class SceneAnimationSession
{
    // Seeking evaluates the latest mapping in either direction, without replaying past edits.
    private sealed record ActorClock(double SceneFrame, double LocalFrame, double Speed, LoopRange? Loop = null)
    {
        public double At(double frame) => Loop is { } range
            ? range.Sample(frame, this)
            : Math.FusedMultiplyAdd(frame - SceneFrame, Speed, LocalFrame);
    }

    private readonly record struct LoopRange(double Start, double End)
    {
        public double Sample(double frame, ActorClock anchor)
        {
            if (anchor.Speed == 0 || frame == anchor.SceneFrame) return anchor.LocalFrame;

            // Reduce before rounding. Even a finite speed can overflow a double product,
            // and rounding a point just inside the end to the seam would select the wrong pose.
            const int scale = -FrameRemainder.UnitExponent;
            BigInteger start = FrameRemainder.Units(Start);
            BigInteger period = (FrameRemainder.Units(End) - start) << scale;
            BigInteger delta = FrameRemainder.Units(frame) - FrameRemainder.Units(anchor.SceneFrame);
            BigInteger offset = ((FrameRemainder.Units(anchor.LocalFrame) - start) << scale)
                + delta * FrameRemainder.Units(anchor.Speed);
            BigInteger phase = offset % period;
            if (phase.Sign < 0) phase += period;
            double local = FrameRemainder.Round((start << scale) + phase, scale);
            return local == End ? Math.BitDecrement(End) : local;
        }
    }

    private bool HasActorClocks => Array.Exists(entries, static entry => entry.Clock is not null);

    /// <summary>Experimental session-only opt-in. With ContinueAfterMotionEnd, allow one
    /// independent motion clock in a shared world of at least two rigid characters.
    /// Use SetPairedActorClock for a second clock in a two-character shared world.
    /// The solver stays on scene time.</summary>
    public bool EnableSharedActorClocks { get; init; }

    /// <summary>Experimental, session-only playback for motion-bound characters with
    /// ContinueAfterMotionEnd enabled. Without a shared rigid world, exactly two characters
    /// with physics off are supported; with EnableSharedActorClocks, at least two active rigid
    /// characters in the shared world are supported when no other character holds a clock.
    /// No PMM controls, soft physics or outside parents. Clear clocks before changing bindings.
    /// A paused motion contributes no impulses, but its bodies still participate in every
    /// shared physics step.</summary>
    /// <param name="objectId">The actor to sample again at the current scene time.</param>
    /// <param name="speed">Nonnegative local frames per scene frame. Zero pauses this actor.
    /// Resume with a positive speed and omit localFrame to continue from the held pose.</param>
    /// <param name="localFrame">New fractional position in the clip, or the last published local frame.
    /// Subsequent advances and integer scene seeks use this latest anchor and clamp to the clip.</param>
    /// <param name="cancellationToken">Cancels sampling.</param>
    public void SetActorClock(Guid objectId, double speed, double? localFrame = null,
        CancellationToken cancellationToken = default)
        => SetClampedClock(objectId, speed, localFrame, cancellationToken, paired: false);

    /// <summary>Experimental. Add or re-anchor a clamped clock in an explicitly enabled
    /// shared rigid pair. The other actor must already have a clock set by SetActorClock
    /// or this method. Neither clock can loop. Speed and localFrame follow SetActorClock.
    /// ClearActorClock returns only the selected actor to scene time.</summary>
    public void SetPairedActorClock(Guid objectId, double speed, double? localFrame = null,
        CancellationToken cancellationToken = default)
        => SetClampedClock(objectId, speed, localFrame, cancellationToken, paired: true);

    private void SetClampedClock(Guid objectId, double speed, double? localFrame,
        CancellationToken cancellationToken, bool paired)
    {
        int index = RequireClockEdit(objectId, speed, cancellationToken, paired);
        double start = localFrame ?? entries[index].MotionFrame(CurrentFrame);
        if (!double.IsFinite(start) || start < 0 || start > states[index].DurationFrames)
            throw new ArgumentOutOfRangeException(nameof(localFrame));

        ChangeActorClock(index, new(CurrentFrame, start, speed), cancellationToken);
    }

    /// <summary>Loop one motion in an explicitly enabled shared rigid world of at least two
    /// active rigid characters. The half-open interval [startFrame, endFrame) must lie within
    /// the clip. Omit localFrame to start at startFrame or, for the same interval, continue
    /// from the published local frame. Speed is nonnegative. Zero holds the motion without
    /// impulses. Each active solver tick samples once, even across multiple periods. Seek resets
    /// physics and evaluates the latest anchor in either direction. SetActorClock replaces the
    /// loop with a clamped clock.</summary>
    public void SetActorLoop(Guid objectId, double startFrame, double endFrame, double speed,
        double? localFrame = null, CancellationToken cancellationToken = default)
    {
        int index = RequireClockEdit(objectId, speed, cancellationToken, paired: false);
        if (sharedWorld is null)
            throw new InvalidOperationException("Looping requires a shared rigid world.");
        if (!double.IsFinite(startFrame) || startFrame < 0)
            throw new ArgumentOutOfRangeException(nameof(startFrame));
        if (!double.IsFinite(endFrame) || endFrame <= startFrame || endFrame > states[index].DurationFrames)
            throw new ArgumentOutOfRangeException(nameof(endFrame));
        var loop = new LoopRange(startFrame, endFrame);
        double start = localFrame ?? (entries[index].Clock?.Loop == loop ? states[index].LocalFrame : startFrame);
        if (!double.IsFinite(start) || start < startFrame || start >= endFrame)
            throw new ArgumentOutOfRangeException(nameof(localFrame));

        ChangeActorClock(index, new(CurrentFrame, start, speed, loop), cancellationToken);
    }

    /// <summary>Return this character to the clamped scene frame immediately.</summary>
    public void ClearActorClock(Guid objectId, CancellationToken cancellationToken = default)
    {
        RequireHealthyWithoutPreviewCompletion();
        cancellationToken.ThrowIfCancellationRequested();
        int index = Index(objectId);
        if (entries[index].Clock is not null) ChangeActorClock(index, null, cancellationToken);
    }

    internal void RequireReplayPair()
    {
        RequireActorClockSupport(0, paired: false);
        if (entries.Length != 2)
            throw new InvalidOperationException("Shared replay requires exactly two active rigid characters.");
    }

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

    private int RequireClockEdit(Guid objectId, double speed, CancellationToken cancellationToken, bool paired)
    {
        RequireHealthyWithoutPreviewCompletion();
        cancellationToken.ThrowIfCancellationRequested();
        int index = Index(objectId);
        RequireActorClockSupport(index, paired);
        if (!double.IsFinite(speed) || speed < 0) throw new ArgumentOutOfRangeException(nameof(speed));
        return index;
    }

    private void RequireActorClockSupport(int index, bool paired)
    {
        if (!ContinueAfterMotionEnd || pmmControls is not null || coupledSoftBodies ||
            softPhysicsFactory is not null || outsideBindings.Length != 0 || entries.Length < 2 ||
            entries.Any(e => e.Object.Role != ModelRole.Character || e.Motion is null))
            throw new InvalidOperationException("Independent clocks require at least two realtime characters without PMM controls, soft physics or outside parents.");

        if (sharedPhysicsFactory is null && !paired)
        {
            if (entries.Length != 2)
                throw new InvalidOperationException("Independent clocks without a shared rigid world require exactly two realtime characters without PMM controls, soft physics or outside parents.");
            if (entries.Any(e => e.Motion!.PhysicsEnabled))
                throw new InvalidOperationException("Independent physics worlds do not support actor clocks.");
            return;
        }

        if (!EnableSharedActorClocks || sharedWorld is null || entries.Any(e =>
            !e.Motion!.PhysicsEnabled || e.Motion.Model.SoftBodies.Count != 0 || !sharedWorld.ContainsActor(e.Object.Id)))
            throw new InvalidOperationException("Shared actor clocks require explicit opt-in and active rigid characters.");
        if (paired)
        {
            if (entries.Length != 2)
                throw new InvalidOperationException("Paired clocks require exactly two active rigid characters.");
            if (entries[index].Clock?.Loop is not null || entries[1 - index].Clock is not { Loop: null })
                throw new InvalidOperationException("Paired clocks require a non-looping clock on the other character and no loops.");
        }
        else
        {
            for (int i = 0; i < entries.Length; i++)
                if (i != index && entries[i].Clock is not null)
                    throw new InvalidOperationException("Clear the active character clock before changing another character's clock.");
        }
    }

    // Pause holds authored input only. The body stays dynamic, and the shared solver
    // still steps. Test the unclamped time so holding a last pose cannot repeat a push.
    private bool ShouldApplySharedImpulses(Entry entry, BoundaryClock boundary)
    {
        if (entry.Clock is not { } clock) return ShouldApplyMotionImpulses(entry.Controller!, boundary.Frame);
        if (!boundary.Step || clock.Speed == 0) return false;
        if (clock.Loop is not null) return true;
        double local = clock.At(boundary.Frame);
        return local >= 0 && ShouldApplyMotionImpulses(entry.Controller!, local);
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
