// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Formats;
using Yukiori.Physics.Runtime;
using Xunit;
using static Mda.Integration.Tests.RealtimeMotionBoundaryTests;

namespace Mda.Integration.Tests;

public sealed class SharedActorLoopTests
{
    private const double Tick = 1d / 120;

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd)]
    [InlineData(ProjectPhysicsBackend.Bullet)]
    public void WrappedIkContactUsesSolvedTicksEvenWhenTheLoopEndsBetweenDisplays(ProjectPhysicsBackend backend)
    {
        foreach (bool collide in new[] { false, true })
            Assert.Equal(Play(collide, false), Play(collide, true));

        (Vector3 Tip, float FreeX)[] Play(bool collide, bool split)
        {
            var tip = IkRig([Ball(1, Vector3.UnitX, PmxRigidBodyOperation.Static,
                collide ? ushort.MaxValue : (ushort)0)]);
            var motion = new VmdMotion { IkKeyframes = [
                new() { Visible = true, Switches = [new("goal", true)] },
                new() { Frame = 1, Visible = false, Switches = [new("goal", false)] },
                new() { Frame = 2, Visible = false, Switches = [new("goal", false)] }] };
            var token = split ? TestContext.Current.CancellationToken : CancellationToken.None;
            using var scene = Pair(backend, tip, motion, out var world, out var id);
            scene.SetActorLoop(id, 0, 2, 2, cancellationToken: token);
            scene.StabilizePhysicsAtCurrentFrame(2, token);
            if (split)
            {
                scene.Advance(3.5 * Tick, token);
                Assert.False(scene.Actors[0].Visible);
                Assert.Equal(1.75, scene.Actors[0].LocalFrame);
                Assert.InRange(Vector3.Distance(Vector3.UnitX, scene.GetBoneWorldMatrices(id)[1].Translation), 0, 1e-5f);
                scene.Advance(Tick / 2, token);
            }
            else scene.Advance(4 * Tick, token);
            Assert.True(scene.Actors[0].Visible);
            Assert.Equal(0, scene.Actors[0].LocalFrame);
            Assert.InRange(Vector3.Distance(Vector3.UnitY, scene.GetBoneWorldMatrices(id)[1].Translation), 0, 1e-5f);
            scene.Advance(4 * Tick, token);
            Assert.Equal(2, scene.Actors[1].LocalFrame);
            Assert.Equal(10, scene.SharedPhysicsStepCount);
            Assert.Equal(10, world.ContactSteps.Count);
            // Warm up twice, then visit .5, 1, 1.5, 0 twice. X overlaps the ball by .05.
            Assert.All(world.ContactSteps, (step, i) =>
            {
                var expected = i is 3 or 4 or 7 or 8 ? Vector3.UnitX : Vector3.UnitY;
                Assert.InRange(Vector3.Distance(expected, step.Tip), 0, 1e-5f);
                if (i < 3 || !collide) Assert.Equal(1.15f, step.FreeX);
            });
            if (collide) Assert.True(world.ContactSteps[^1].FreeX > 1.15001f);
            return world.ContactSteps.ToArray();
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd)]
    [InlineData(ProjectPhysicsBackend.Bullet)]
    public void FlipPaysOnlyTheActiveTickSampleIncludingTheWrappedStart(ProjectPhysicsBackend backend)
    {
        var token = TestContext.Current.CancellationToken;
        var model = FreeBall(Ball(0, new(0, 2, 0), PmxRigidBodyOperation.Dynamic), 1,
            new PmxMorph { Name = "flip", EnglishName = "", ControlPanel = 0,
                Type = PmxMorphType.Flip, FlipOffsets = [new(0, 2), new(0, 3)] });
        var motion = new VmdMotion { MorphKeyframes = [
            new() { MorphName = "flip", Weight = .5f },
            new() { MorphName = "flip", Frame = 1, Weight = 1 }] };
        using var scene = Pair(backend, model, motion, out var world, out var id);
        scene.SetActorLoop(id, 0, 1, 2, cancellationToken: token);
        scene.StabilizePhysicsAtCurrentFrame(1, cancellationToken: token);
        scene.Advance(Tick / 2, cancellationToken: token);
        Assert.Equal(.25, scene.Actors[0].LocalFrame);
        scene.Advance(0, cancellationToken: token);
        scene.SetActorLoop(id, 0, 1, 0, cancellationToken: token);
        scene.Advance(Tick, cancellationToken: token);
        Assert.Equal(.25, scene.Actors[0].LocalFrame);
        scene.SetActorLoop(id, 0, 1, 2, cancellationToken: token);
        scene.Advance(Tick / 2, cancellationToken: token);
        scene.Advance(Tick, cancellationToken: token);
        // The next tick crosses three whole periods, charging only its final sample.
        scene.SetActorLoop(id, 0, 1, 12, cancellationToken: token);
        scene.Advance(Tick, cancellationToken: token);
        Assert.Equal(0, scene.Actors[0].LocalFrame);
        Assert.Equal(1, scene.Actors[1].LocalFrame);
        Assert.Equal(new float[] { 0, 0, 3, 2, 2 }, world.Steps.Select(x => x.Impulse));
        Assert.Equal(3, world.ImpulseCount);
        scene.ClearActorClock(id, cancellationToken: token);
        Assert.Equal(1, scene.Actors[0].LocalFrame);
        scene.Advance(Tick, cancellationToken: token);
        Assert.Equal(3, world.ImpulseCount);
    }

    [Fact]
    public void DisplayCanStraddleTheSeamWhileTheSolverSamplesExactlyAtIt()
    {
        var token = TestContext.Current.CancellationToken;
        foreach (double seconds in new[] { Math.BitDecrement(Tick), Tick, Math.BitIncrement(Tick) })
        {
            using var scene = PushPair(out var world, out var id);
            scene.SetActorLoop(id, 0, 1, 4, cancellationToken: token);
            scene.Advance(seconds, token);
            // The public display uses the rounded scene frame, the owed physical tick uses .25.
            double local = seconds * 120;
            Assert.Equal(local < 1 ? local : local - 1, scene.Actors[0].LocalFrame);
            Assert.Equal(0, Assert.Single(world.Steps).Impulse);
            Assert.Equal(0, world.ImpulseCount);
        }
    }

    [Fact]
    public void WrapBeforeRoundingAndBeforeOverflowEvenWhenSeekingBackwards()
    {
        var token = TestContext.Current.CancellationToken;
        using var scene = PushPair(out var world, out var id);
        // 1 - 2^-53 + 2^-54 is inside the loop even though its rounded value would be 1.
        scene.SetActorLoop(id, .25, 1, Math.ScaleB(1, -52), Math.BitDecrement(1d), token);
        scene.Advance(Tick, token);
        Assert.Equal(Math.BitDecrement(1d), scene.Actors[0].LocalFrame);
        scene.Advance(Tick, token);
        Assert.Equal(.25, scene.Actors[0].LocalFrame);
        scene.SetActorLoop(id, .25, 1, 1, .5, token);
        scene.Seek(0, token);
        Assert.Equal(.75, scene.Actors[0].LocalFrame);
        scene.SetActorLoop(id, 0, 1, double.MaxValue, .5, token);
        scene.Seek(8, token);
        Assert.Equal(.5, scene.Actors[0].LocalFrame);
        Assert.Equal(2, world.Steps.Count);
        Assert.Equal(2, world.ImpulseCount);
        scene.SetActorClock(id, 1, cancellationToken: token);
        scene.Advance(3 * Tick, token);
        Assert.Equal(1, scene.Actors[0].LocalFrame);
    }

    [Fact]
    public void RejectionAndCancellationPreserveTheAnchorWorldAndPartialTick()
    {
        using var scene = PushPair(out var world, out var id);
        var token = TestContext.Current.CancellationToken;
        scene.SetActorLoop(id, .25, .75, 2, cancellationToken: token);
        scene.Advance(Tick / 2, token);
        var saved = scene.Frame;
        var actors = scene.Actors;
        foreach (double bad in new[] { -1, double.PositiveInfinity, double.NaN })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => scene.SetActorLoop(id, bad, 1, 1, null, token));
            Assert.Throws<ArgumentOutOfRangeException>(() => scene.SetActorLoop(id, 0, bad, 1, null, token));
            Assert.Throws<ArgumentOutOfRangeException>(() => scene.SetActorLoop(id, 0, 1, bad, null, token));
            Assert.Throws<ArgumentOutOfRangeException>(() => scene.SetActorLoop(id, 0, 1, 1, bad, token));
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => scene.SetActorLoop(id, 0, 0, 1, null, token));
        Assert.Throws<ArgumentOutOfRangeException>(() => scene.SetActorLoop(id, 0, 2, 1, null, token));
        Assert.Throws<ArgumentOutOfRangeException>(() => scene.SetActorLoop(id, 0, 1, 1, 1, token));
        Assert.Throws<InvalidOperationException>(() => scene.SetActorLoop(actors[1].ObjectId, 0, 1, 1, null, token));
        Assert.Throws<OperationCanceledException>(() => scene.SetActorLoop(id, 0, 1, 0, null, new(true)));
        Assert.Same(saved, scene.Frame);
        Assert.Same(actors, scene.Actors);
        Assert.Empty(world.Steps);
        scene.Advance(Tick / 2, token);
        Assert.Equal(.25, scene.Actors[0].LocalFrame);
        Assert.Equal(.25f, Assert.Single(world.Steps).Impulse);
        using var disabled = PushPair(out _, out var other, false);
        Assert.Throws<InvalidOperationException>(() => disabled.SetActorLoop(other, 0, 1, 1, null, token));
    }

    [Fact]
    public void DiscardedTicksAdvanceTheLoopButCannotPayImpulseDebt()
    {
        var token = TestContext.Current.CancellationToken;
        using var scene = PushPair(out var world, out var id);
        scene.SetActorLoop(id, 0, 1, 1, cancellationToken: token);
        scene.Advance(13.5 * Tick, token);
        Assert.Equal(.375, scene.Actors[0].LocalFrame);
        Assert.Equal(3.375, scene.Actors[1].LocalFrame);
        Assert.Equal(10, scene.SharedPhysicsStepCount);
        scene.Advance(Tick / 2, token);
        // The first ten ticks ran, then ticks 11–13 were discarded. Tick 14 samples .5.
        Assert.Equal(new float[] { .25f, .5f, .75f, 0, .25f, .5f, .75f, 0, .25f, .5f, .5f },
            world.Steps.Select(x => x.Impulse));
        Assert.Equal(9, world.ImpulseCount);
        scene.ClearActorClock(id, token);
        scene.SetActorLoop(scene.Actors[1].ObjectId, 1, 2, 1, cancellationToken: token);
        Assert.Equal(1, scene.Actors[0].LocalFrame);
        Assert.Equal(1, scene.Actors[1].LocalFrame);
        Assert.Equal(11, scene.SharedPhysicsStepCount);
    }

    [Fact]
    public void InterruptedSeamKeepsThePublishedAnchorButRequiresAPhysicsReset()
    {
        var token = TestContext.Current.CancellationToken;
        using var scene = PushPair(out var world, out var id);
        scene.SetActorLoop(id, .25, .75, 2, cancellationToken: token);
        var frame = scene.Frame;
        using var interrupted = new CancellationTokenSource();
        world.AfterStep = interrupted.Cancel;
        var error = Assert.Throws<OperationCanceledException>(() => scene.Advance(Tick, interrupted.Token));
        Assert.Same(error, scene.FaultCause);
        Assert.Same(frame, scene.Frame);
        Assert.Equal(0, scene.CurrentFrame);
        Assert.Equal(.25f, Assert.Single(world.Steps).Impulse);
        Assert.Throws<InvalidOperationException>(() => scene.ClearActorClock(id, token));
        Assert.Throws<InvalidOperationException>(() => scene.Advance(Tick, token));
        world.AfterStep = null;
        scene.Seek(1, token);
        Assert.False(scene.IsFaulted);
        Assert.Equal(.25, scene.Actors[0].LocalFrame);
        Assert.Equal(1, world.ImpulseCount);
        scene.Advance(Tick, token);
        Assert.Equal(2, world.ImpulseCount);
        Assert.Equal(1.25, scene.Actors[1].LocalFrame);
    }

    private static SceneAnimationSession PushPair(out ObservedWorld world, out Guid id, bool enable = true)
        => Pair(ProjectPhysicsBackend.BepuMmd, FreeBall(), new VmdMotion { MorphKeyframes = [
            new() { MorphName = "push" }, new() { MorphName = "push", Frame = 1, Weight = 1 }] },
            out world, out id, enable);

    private static SceneAnimationSession Pair(ProjectPhysicsBackend backend, PmxModel model, VmdMotion motion,
        out ObservedWorld world, out Guid id, bool enable = true)
    {
        var layout = new SceneCompositionEditor();
        var ball = FreeBall(center: new(1.15f, 0, 0));
        var a = layout.Add("a", "a.pmx", ModelRole.Character, Rest(model));
        var b = layout.Add("b", "b.pmx", ModelRole.Character, Rest(ball));
        var idle = new VmdMotion { BoneKeyframes = [new() { BoneName = "root", Frame = 8 }] };
        var shared = new ObservedWorld(ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null));
        world = shared;
        id = a.Id;
        return new SceneAnimationSession(layout.Objects, [new(a.Id, model, motion), new(b.Id, ball, idle)],
            _ => throw new InvalidOperationException(), sharedPhysicsFactory: () => shared,
            cancellationToken: TestContext.Current.CancellationToken)
            { ContinueAfterMotionEnd = true, EnableSharedActorClocks = enable };
    }
}
