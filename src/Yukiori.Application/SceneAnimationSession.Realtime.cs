// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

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

public sealed partial class SceneAnimationSession
{
    private void EvaluateRealtimeBoundary(Entry entry, RealtimeBoundary tick, bool suppliesParent)
    {
        var controller = entry.Controller!;
        var motion = entry.Motion!;
        controller.EvaluateRealtimeBoundary(tick, motion.IkEnabled, motion.MorphsEnabled, suppliesParent,
            applyImpulses: tick.Step && ShouldApplyMotionImpulses(controller, tick.Frame));
    }

    private void AdvanceRealtimeAttachments(Entry[] source, double frame, double elapsed, CancellationToken token)
    {
        // An attached graph is always rebuilt together. Each solver charges the same interval once.
        // Finish the parent at each tick before resolving the child's effective outside parents.
        var topology = GetSharedBoundaryTopology(source, outsideBindings);
        RealtimeAdvance? clock = null;
        foreach (var entry in source)
        {
            if (entry.Backend is null) continue;
            var timing = entry.Controller!.BeginRealtimeAdvance(CurrentFrame, elapsed);
            clock ??= timing;
            if (clock != timing) throw new InvalidOperationException("Attached physics clocks must start at the same boundary.");
        }
        var plan = clock!.Value;
        var ticks = plan.Boundaries(frame, elapsed, stackalloc RealtimeBoundary[plan.Steps + 1]);
        foreach (var tick in ticks)
        {
            foreach (int index in topology.TopologicalOrder)
            {
                token.ThrowIfCancellationRequested();
                var entry = source[index];
                if (entry.Controller is not { } controller) continue;
                var motion = entry.Motion!;
                bool suppliesParent = topology.ParentObjectIds.Contains(entry.Object.Id);
                if (!tick.Display && entry.Backend is null && !controller.SoftBodiesEnabled && !suppliesParent) continue;
                try
                {
                    var parents = BuildBoundaryOutsideParents(source, entry, topology.BindingsByIndex[index],
                        topology.ParentActorIndicesByBinding[index], [], (parent, _) => source[parent].Controller!.BoneWorldMatrices);
                    if (parents is not null) controller.SetOutsideParents(parents);
                    if (entry.Backend is not null)
                        EvaluateRealtimeBoundary(entry, tick, suppliesParent);
                    else
                    {
                        // The solver origin can round past the source limit even for a valid display time.
                        double localFrame = Math.Min(tick.Frame, controller.DurationFrames);
                        if (!tick.Display && !controller.SoftBodiesEnabled)
                            controller.SampleRigidInitializationBoneWorlds(localFrame, motion.IkEnabled, motion.MorphsEnabled);
                        else
                            controller.Advance(localFrame, tick.SoftElapsed, motion.IkEnabled, motion.MorphsEnabled);
                    }
                    if (tick.Display && LocalFrameIfPoseChanged(entry, controller.CurrentSample) is { } local)
                        source[index] = entry with { LocalFrame = local };
                }
                catch (Exception error) when (error is not OperationCanceledException)
                { throw new SceneActorAnimationException(entry.Object.Id, "advance", error); }
            }
        }
    }
}
