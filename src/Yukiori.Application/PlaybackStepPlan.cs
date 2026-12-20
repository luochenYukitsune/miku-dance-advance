// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Physics;

namespace Yukiori.Application;

internal readonly record struct RealtimeBoundary(double Frame, bool Step, bool Display, double SoftElapsed);

internal readonly record struct RealtimeAdvance(double Start, int Steps, double PendingSeconds)
{
    internal const double FramesPerTick = CharacterPhysicsSession.FixedStepSeconds * SceneAnimationSession.FramesPerSecond;
    internal double FrameAt(int tick) => NormalizeTick(Start + tick * FramesPerTick);

    // All discrete keys on a physical tick must agree with the precision used to count it.
    // Display samples keep their requested time, even one representable value before a key.
    internal static double NormalizeTick(double frame)
    {
        double whole = Math.Round(frame);
        return Math.Abs(frame - whole) <= CharacterPhysicsSession.StepToleranceSeconds * SceneAnimationSession.FramesPerSecond
            ? whole : frame;
    }

    // Sample every executed tick. A fractional remainder or discarded interval only needs a
    // display reflection. Standalone cloth still receives the complete elapsed interval once.
    internal ReadOnlySpan<RealtimeBoundary> Boundaries(double frame, double elapsed, Span<RealtimeBoundary> buffer)
    {
        double consumed = 0;
        for (int i = 1; i <= Steps; i++)
        {
            double boundary = FrameAt(i);
            bool display = i == Steps && boundary == frame;
            double through = display ? elapsed : Math.Min(elapsed, i * CharacterPhysicsSession.FixedStepSeconds - PendingSeconds);
            buffer[i - 1] = new(boundary, true, display, through - consumed);
            if (display) return buffer[..Steps];
            consumed = through;
        }
        buffer[Steps] = new(frame, false, true, elapsed - consumed);
        return buffer[..(Steps + 1)];
    }
}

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

    // Execute in order so a solved boundary can discharge an end before the
    // display pass collects it. The caller commits the returned grid on success.
    internal double Execute<T>(double grid, double display, PlaybackTiming timing,
        IEnumerable<T> actors, Func<T, CharacterAnimationController?> controllerOf, Action<BoundaryClock> evaluate)
    {
        bool realtime = timing == PlaybackTiming.Realtime;
        bool explicitFrame = timing == PlaybackTiming.ExplicitFrame;
        if (!realtime && Steps > 0)
            CompleteEnds(actors, controllerOf, grid, beforeStep: true, evaluate);

        double cursor = grid;
        for (int i = 0; i < Steps; i++)
        {
            double target = cursor + RealtimeAdvance.FramesPerTick;
            if (realtime) target = RealtimeAdvance.NormalizeTick(target);
            if (explicitFrame) target = Math.Min(display, target);
            evaluate(new(target, cursor, BoundaryAction.Step)
                { Intermediate = i + 1 < Steps || NeedsDisplay(target, display) });
            cursor = target;
        }

        double nextGrid = cursor + Discarded * RealtimeAdvance.FramesPerTick;
        if (explicitFrame) nextGrid = Math.Min(display, nextGrid);
        if (NeedsDisplay(cursor, display))
        {
            if (!realtime) CompleteEnds(actors, controllerOf, display, beforeStep: false, evaluate);
            evaluate(new(display, cursor, realtime ? BoundaryAction.Display : BoundaryAction.Reflect)
                { StoppedThrough = nextGrid });
        }
        return nextGrid;
    }

    private bool NeedsDisplay(double cursor, double display)
        => Steps == 0 || Discarded != 0 || cursor != display;

    // Visit distinct local ends in source order. A final display can itself finish
    // an equal end. Before stepping, include an end reached by the previous grid
    // but not by its display (for example the representable value just before a key).
    private static void CompleteEnds<T>(IEnumerable<T> actors,
        Func<T, CharacterAnimationController?> controllerOf, double through, bool beforeStep, Action<BoundaryClock> evaluate)
    {
        SortedSet<uint>? ends = null;
        foreach (var actor in actors)
        {
            if (controllerOf(actor) is not { HasFinalBonePose: false } controller) continue;
            uint end = controller.DurationFrames;
            if (end < through || beforeStep && end == through) (ends ??= []).Add(end);
        }
        if (ends is null) return;
        foreach (uint end in ends)
            evaluate(new(end, end, BoundaryAction.CompleteEnd) { Intermediate = true });
    }
}

internal enum PlaybackTiming { Editor, Realtime, ExplicitFrame }
internal enum BoundaryAction { Reset, Step, Reflect, Display, CompleteEnd }

internal readonly record struct BoundaryClock(double Frame, double Prior, BoundaryAction Action)
{
    public bool Reset => Action == BoundaryAction.Reset;
    public bool Step => Action == BoundaryAction.Step;
    public bool DisplayOnly => Action is BoundaryAction.Display or BoundaryAction.CompleteEnd;
    public bool Intermediate { get; init; }

    // A display may have reached the end while a real tick still owes its last
    // motion input. Only a tick that starts at or beyond that end can freeze.
    public bool CanFreeze(CharacterAnimationController actor, bool realtime = false)
        => !Reset && actor.CanFreezeAt(Step ? Prior : Frame, realtime);

    // During editor playback only actors still running on the physics clock may pull joints.
    public double? StoppedThrough { get; init; }

    // A gesture has no playback clock. Its zero-step draft may move a frozen
    // attachment on screen, but only a step can consume that displacement.
    public bool IsDisplayOnly(bool frozen, uint durationFrames)
        => DisplayOnly || Action == BoundaryAction.Reflect && (frozen || StoppedThrough >= durationFrames);

    public IReadOnlyDictionary<Guid, Matrix4x4[]> Resolve(SharedCharacterPhysicsSession world,
        SharedPhysicsActorSample[] samples, Vector3? gravity)
    {
        if (!DisplayOnly && gravity is { } value) world.SetGravity(value);
        return Step ? world.Step(samples) : world.Reflect(samples);
    }

    public double? SoftElapsed(bool frozen) => Reset ? null : Step && !frozen ? CharacterPhysicsSession.FixedStepSeconds : 0;
}
