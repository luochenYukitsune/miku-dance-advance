// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Xunit;
using Yukiori.Formats;
using static Yukiori.Application.Tests.WalkAndWaveFixture;

namespace Yukiori.Application.Tests;

public sealed class SceneActorClockTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static SceneAnimationSession Pair(double start = 0, bool realtime = true)
    {
        var model = Rig();
        var (layout, a, b) = SharedPhysicsFixture.Layout(model, spacing: 4);
        var motion = new VmdMotion
        {
            BoneKeyframes = [Key("root", 0, default), Key("root", 8, new(8, 0, 0))],
            MorphKeyframes = [new() { MorphName = "smile" }, new() { MorphName = "smile", Frame = 8, Weight = 1 }],
            IkKeyframes = [
                new() { Visible = true, Switches = [new("goal", true)] },
                new() { Frame = 2, Visible = false, Switches = [new("goal", false)] },
                new() { Frame = 3, Visible = true, Switches = [new("goal", false)] },
                new() { Frame = 5, Visible = true, Switches = [new("goal", true)] }
            ]
        };
        return new(layout.Objects,
            [new(a.Id, model, motion, PhysicsEnabled: false), new(b.Id, model, motion, PhysicsEnabled: false)],
            _ => throw new InvalidOperationException("Unexpected physics."), initialFrame: start, cancellationToken: Token)
            { ContinueAfterMotionEnd = realtime };
    }

    // The root moves one unit per local frame. Smile moves vertex 3 by four units at weight one.
    // A single hinge turns the effector up to the goal unless its VMD switch is off.
    private static void Pose(SceneAnimationSession scene, double frame, double a, double b)
    {
        Assert.Equal(frame, scene.CurrentFrame);
        int vertex = 0;
        for (int i = 0; i < 2; i++)
        {
            double t = i == 0 ? a : b;
            var state = scene.Actors[i];
            Assert.Equal(t, state.LocalFrame);
            Assert.False(state.PhysicsEnabled);
            bool visible = t is < 2 or >= 3, ik = t is < 2 or >= 5;
            Assert.Equal(visible, state.Visible);
            var bones = scene.GetBoneWorldMatrices(state.ObjectId);
            double x = 4 * i + t;
            Near(x, 0, bones[0].Translation);
            Near(ik ? x : x + 1, ik ? 4 : 3, bones[Effector].Translation);
            if (!visible) continue;
            Assert.Equal(new Vector3((float)x, 2, (float)(t / 2)),
                scene.Frame.Surface.Snapshot.GetVertex(vertex + 3).Position);
            vertex += 4;
        }
        Assert.Equal(vertex, scene.Frame.Surface.Snapshot.Vertices.Length);
    }

    [Fact]
    public void FractionalAnchorsPauseOnlyOneCharacterAndResumeWithoutCatchingUp()
    {
        using var scene = Pair(3.125);
        Guid a = scene.Actors[0].ObjectId, b = scene.Actors[1].ObjectId;
        scene.SetActorClock(a, .5, 1, Token);
        scene.SetActorClock(b, 2, 3, Token);
        Pose(scene, 3.125, 1, 3);
        scene.Advance(1d / 240, Token);
        Pose(scene, 3.25, 1.0625, 3.25);
        scene.SetActorClock(b, 0, cancellationToken: Token);
        var held = scene.Actors;
        Assert.Same(scene.Frame, scene.Advance(0, Token));
        scene.Advance(2d / 30, Token);
        Pose(scene, 5.25, 2.0625, 3.25);
        scene.SetActorClock(b, 2, cancellationToken: Token);
        scene.Advance(1d / 30, Token);
        Pose(scene, 6.25, 2.5625, 5.25);
        Assert.Equal(1.0625, held[0].LocalFrame);
        Assert.Equal(3.25, held[1].LocalFrame);
        scene.Advance(2d / 30, Token);
        Pose(scene, 8.25, 3.5625, 8);
        scene.Advance(1d / 30, Token);
        Pose(scene, 9.25, 4.0625, 8);
    }

    [Fact]
    public void SameFrameRepositionAndSceneSeekUseOnlyTheLatestAnchor()
    {
        using var scene = Pair(4);
        Guid b = scene.Actors[1].ObjectId;
        scene.SetActorClock(b, 1.5, 6, Token);
        Pose(scene, 4, 4, 6);
        var old = scene.GetBoneWorldMatrices(b);
        scene.SetActorClock(b, 1.5, 2.25, Token);
        Pose(scene, 4, 4, 2.25);
        scene.Seek(4, Token);
        Pose(scene, 4, 4, 2.25);
        scene.Seek(3, Token);
        Pose(scene, 3, 3, .75);
        scene.Seek(0, Token);
        Pose(scene, 0, 0, 0);
        scene.Seek(5, Token);
        Pose(scene, 5, 5, 3.75);
        scene.Advance(1d / 120, Token);
        scene.ClearActorClock(b, Token);
        Pose(scene, 5.25, 5.25, 5.25);
        Assert.Equal(10, old[0].Translation.X);
        scene.ClearMotion(b);
        Assert.False(scene.Actors[1].HasMotion);
    }

    [Fact]
    public void PartitionedTimeHitsTheSameDiscreteKeysAndSubsequentPose()
    {
        using var whole = Pair();
        using var split = Pair();
        foreach (var scene in new[] { whole, split })
        {
            scene.SetActorClock(scene.Actors[0].ObjectId, 2, 0, Token);
            scene.SetActorClock(scene.Actors[1].ObjectId, .5, 4.5, Token);
        }
        whole.Advance(1d / 30, Token);
        for (int i = 0; i < 10; i++) split.Advance(1d / 300, CancellationToken.None);
        foreach (var scene in new[] { whole, split })
        {
            Pose(scene, 1, 2, 5);
            scene.Advance(1d / 60, Token);
            Pose(scene, 1.5, 3, 5.25);
        }
        Assert.Equal(whole.Frame.Surface.Snapshot.Vertices, split.Frame.Surface.Snapshot.Vertices);
    }

    [Fact]
    public void TinyPartitionsAtALargeOriginCarryIntoTheNextRepresentableFrame()
    {
        const double origin = 2147483648;
        const double unit = 1d / 2097152; // Distance between consecutive doubles at 2^31.
        using var whole = Pair(origin);
        using var split = Pair(origin);
        foreach (var scene in new[] { whole, split })
            scene.SetActorClock(scene.Actors[0].ObjectId, 1 / unit, 0, Token);
        whole.Advance(unit / 30, Token);
        for (int i = 0; i < 4; i++)
        {
            split.Advance(unit / 120, Token);
            Assert.Same(split.Frame, split.Advance(0, Token));
        }
        Pose(whole, origin + unit, 1, 8);
        Pose(split, origin + unit, 1, 8);
    }

    [Theory]
    [InlineData(5, .135, false)]
    [InlineData(5, .135, true)]
    [InlineData(1, .032, false)]
    [InlineData(1, .032, true)]
    [InlineData(1, .018, false)]
    [InlineData(1, .018, true)]
    public void ExactSplitsReachBothActorsKeysAndPositiveTimeNeverRewinds(int frame, double tail, bool cancellable)
    {
        var token = cancellable ? Token : CancellationToken.None;
        double total = frame / 30d, head = total - tail;
        Assert.Equal(total, head + tail);
        int speed = frame == 1 ? 2 : 1;
        foreach (double[] steps in new[] { new[] { total }, new[] { head, tail }, new[] { tail, head } })
        {
            using var scene = Pair();
            scene.SetActorClock(scene.Actors[0].ObjectId, speed, 0, token);
            foreach (double step in steps) scene.Advance(step, token);
            Pose(scene, frame, speed * frame, frame);
            var held = scene.Frame;
            Assert.Same(held, scene.Advance(0, token));
            Assert.Same(held, scene.Advance(Math.ScaleB(1d, -65), token));
            Pose(scene, frame, speed * frame, frame);
        }
    }

    [Fact]
    public void AdjacentTimesRemainOnTheirOwnSideOfTheIkKey()
    {
        const double key = 5d / 30;
        foreach (var (seconds, frame) in new[] {
            (Math.BitDecrement(key), Math.BitDecrement(5d)),
            (key, 5d),
            (Math.BitIncrement(key), Math.BitIncrement(5d)) })
        {
            using var scene = Pair();
            scene.SetActorClock(scene.Actors[0].ObjectId, 1, 0, Token);
            scene.Advance(seconds, Token);
            Pose(scene, frame, frame, frame);
        }
    }

    [Theory]
    [InlineData(1, false, false)]
    [InlineData(1, true, false)]
    [InlineData(1, true, true)]
    [InlineData(2, true, false)]
    public void ProductTailKeepsBothActorsOnTheCorrectSideOfTheKey(int speed, bool set, bool clear)
    {
        double key = 2d / speed, start = Math.BitDecrement(key);
        double step = (key - start) / 60;
        // In units of 2^-109 / speed, the three products miss the midpoint
        // by -16, -1 and +14 respectively. Only the last rounds to the key.
        foreach (var (seconds, expected) in new[] {
            (Math.BitDecrement(step), start), (step, start), (Math.BitIncrement(step), key) })
        {
            using var scene = Pair(start);
            var actor = scene.Actors[0].ObjectId;
            if (set) scene.SetActorClock(actor, speed, speed * start, Token);
            if (clear) scene.ClearActorClock(actor, Token);
            scene.Advance(seconds, Token);
            Pose(scene, expected, speed * expected, expected);
            scene.Advance(step, CancellationToken.None);
            Pose(scene, key, 2, key);
        }
    }

    [Theory]
    [InlineData(8)]
    [InlineData(9)]
    public void ExactMidpointsChooseTheEvenFrameAndRetainSmallerSteps(int distance)
    {
        // Below 2 the spacing is 2^-52. Exactly 30 * 2^-54 advances 7.5 spacings.
        double spacing = Math.ScaleB(1, -52);
        double lower = 2 - (distance - 7) * spacing, upper = lower + spacing;
        double even = distance == 8 ? upper : lower;
        double step = Math.ScaleB(1, -54);
        foreach (var (seconds, expected) in new[] {
            (Math.BitDecrement(step), lower), (step, even), (Math.BitIncrement(step), upper) })
        {
            using var scene = Pair(2 - distance * spacing);
            scene.Advance(seconds, Token);
            Pose(scene, expected, expected, expected);
            if (seconds != step) continue;
            scene.Advance(Math.BitIncrement(0d), Token);
            Pose(scene, upper, upper, upper);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LastFrameRejectsOnlyAfterRoundingAndPreservesTheTailForRetry(bool reverse)
    {
        // In 2^-80 frame units the product falls 4 short of the midpoint.
        // One full small step adds 30, one boundary decrement subtracts 60.
        double boundary = Math.ScaleB(1, -22) / 30, small = Math.ScaleB(1, -80);
        using var scene = Pair(uint.MaxValue);
        double first = reverse ? boundary : small, last = reverse ? small : boundary;
        var held = scene.Frame;
        Assert.Same(held, scene.Advance(first, Token));
        Assert.Throws<OperationCanceledException>(() => scene.Advance(last, new CancellationToken(true)));
        Assert.Throws<ArgumentOutOfRangeException>(() => scene.Advance(last, Token));
        Assert.Same(held, scene.Advance(0, Token));
        Assert.Equal(uint.MaxValue, scene.CurrentFrame);
        Assert.False(scene.IsFaulted);

        // Leave 34 or 2.125 units, then 4 or 0.25. One more step must overflow.
        double retry = reverse ? small / 16 : Math.BitDecrement(boundary);
        double extra = reverse ? small / 16 : small;
        Assert.Same(held, scene.Advance(retry, Token));
        Assert.Same(held, scene.Advance(extra, Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => scene.Advance(extra, Token));
        Assert.Same(held, scene.Frame);
        scene.Seek(uint.MaxValue, Token);
        scene.Advance(boundary, Token);
        Assert.Equal(uint.MaxValue, scene.CurrentFrame);
        Assert.Throws<ArgumentOutOfRangeException>(() => scene.Advance(small, Token));
    }

    [Fact]
    public void ClockEditsAndRejectedAdvancesRetainSubframeTimeButSeekStartsFresh()
    {
        const double origin = 2147483648, unit = 1d / 2097152;
        const double step = unit / 120;
        using var scene = Pair(origin);
        Guid a = scene.Actors[0].ObjectId;
        scene.SetActorClock(a, 0, 2, Token);
        scene.Advance(step, Token);
        scene.SetActorClock(a, 1 / unit, 0, Token);
        Assert.Throws<ArgumentOutOfRangeException>(() => scene.Advance(86401, Token));
        Assert.Throws<OperationCanceledException>(() => scene.Advance(step, new CancellationToken(true)));
        scene.Advance(step, Token);
        Pose(scene, origin, 0, 8);
        scene.Advance(step, Token);
        Pose(scene, origin + unit, 1, 8);
        scene.Seek(origin, Token);
        scene.Advance(step, Token);
        scene.Advance(step, Token);
        Pose(scene, origin, 0, 8);
        scene.ClearActorClock(a, Token);
        scene.SetActorClock(a, 1 / unit, 0, Token);
        Pose(scene, origin, 0, 8);
        scene.Advance(step, Token);
        Pose(scene, origin + unit, 1, 8);
        scene.Seek(origin, Token);
        scene.Advance(step, Token);
        Pose(scene, origin, 0, 8);
    }

    [Theory]
    [InlineData(1.5)]
    [InlineData(2.5)]
    [InlineData(3)]
    [InlineData(3.5)]
    [InlineData(5.5)]
    public void MaterialCaptureRetainsSceneTimeAndEachActorsAcceptedLocalTime(double local)
    {
        using var scene = Pair(3);
        Guid a = scene.Actors[0].ObjectId, b = scene.Actors[1].ObjectId;
        scene.SetActorClock(a, 0, local, Token);
        var held = scene.Frame;
        var mapped = SharedRigidPlaybackTests.CaptureCurrentMaterialInputs(scene, a);
        var ordinary = SharedRigidPlaybackTests.CaptureCurrentMaterialInputs(scene, b);
        Assert.Equal(3, mapped.SourceFrame);
        Assert.Equal(local, mapped.LocalFrame);
        Assert.Equal(local is < 2 or >= 3, mapped.Visible);
        Assert.Equal(3, ordinary.SourceFrame);
        Assert.Equal(3, ordinary.LocalFrame);
        Assert.True(ordinary.Visible);
        Assert.Same(held, scene.Frame);
        Pose(scene, 3, local, 3);
        scene.ClearActorClock(a, Token);
        Assert.Equal(3, SharedRigidPlaybackTests.CaptureCurrentMaterialInputs(scene, a).LocalFrame);
        Assert.Equal(local, mapped.LocalFrame);
    }

    [Theory]
    [InlineData(.06)]
    [InlineData(.064)]
    [InlineData(.036)]
    public void SceneTimeSurvivesSplitsAndClockChangesAcrossTheHiddenInterval(double tail)
    {
        // Each pair sums exactly to the binary64 value of 2/30. Its exact frame is
        // 2 - 2^-55, which rounds to 2. The neighbouring seconds are distinct samples.
        const double total = 2d / 30;
        foreach (var (seconds, frame) in new[] {
            (Math.BitDecrement(total), Math.BitDecrement(Math.BitDecrement(2d))),
            (total, 2d),
            (Math.BitIncrement(total), Math.BitIncrement(2d)) })
        {
            using var whole = Pair();
            whole.Advance(seconds, Token);
            Pose(whole, frame, frame, frame);
            double head = seconds - tail;
            foreach (var (first, last) in new[] { (head, tail), (tail, head) })
            {
                using var scene = Pair();
                scene.Advance(first, Token);
                scene.Advance(last, Token);
                Pose(scene, frame, frame, frame);
                Assert.Equal(whole.Frame.Surface.Snapshot.Vertices, scene.Frame.Surface.Snapshot.Vertices);
            }
        }

        foreach (var (first, last) in new[] { (total - tail, tail), (tail, total - tail) })
        foreach (var (start, keep) in new[] { (false, false), (true, false), (true, true) })
        {
            using var scene = Pair();
            Guid a = scene.Actors[0].ObjectId, b = scene.Actors[1].ObjectId;
            if (start) scene.SetActorClock(a, 1, 0, Token);
            if (keep) scene.SetActorClock(b, 1, 0, Token);
            scene.Advance(first, Token);
            if (start) scene.ClearActorClock(a, Token);
            else scene.SetActorClock(a, 1, cancellationToken: Token);
            Assert.Same(scene.Frame, scene.Advance(0, Token));
            scene.Advance(last, Token);
            Pose(scene, 2, 2, 2);
            scene.Advance(1d / 30, Token);
            Pose(scene, 3, 3, 3);
        }
    }

    [Fact]
    public void PausingAnActorMidSplitPreservesTheSceneRemainderAndResumesFromTheHeldPose()
    {
        using var scene = Pair();
        Guid a = scene.Actors[0].ObjectId;
        scene.Advance(.064, Token);
        scene.SetActorClock(a, 0, 1.5, Token);
        var held = scene.Frame;
        Assert.Throws<OperationCanceledException>(() => scene.ClearActorClock(a, new CancellationToken(true)));
        Assert.Throws<ArgumentOutOfRangeException>(() => scene.Advance(double.NaN, Token));
        Assert.Same(held, scene.Frame);
        scene.Advance(2d / 30 - .064, Token);
        Pose(scene, 2, 1.5, 2);
        scene.SetActorClock(a, 2, cancellationToken: Token);
        scene.Advance(1d / 120, Token);
        Pose(scene, 2.25, 2, 2.25);
        scene.ClearActorClock(a, Token);
        Pose(scene, 2.25, 2.25, 2.25);
    }

    [Fact]
    public void BothBindingsMustBePresentAndExplicitlyNonphysical()
    {
        using var scene = Pair();
        Guid a = scene.Actors[0].ObjectId, b = scene.Actors[1].ObjectId;
        scene.SetActorOptions(a, true, true, true, Token);
        Assert.False(scene.Actors[0].PhysicsEnabled); // No bodies, but the binding requested a solver.
        Assert.Throws<InvalidOperationException>(() => scene.SetPairedActorClock(b, 0, cancellationToken: Token));
        Assert.Throws<InvalidOperationException>(() => scene.SetActorClock(b, 0, cancellationToken: Token));
        scene.SetActorOptions(a, true, true, false, Token);
        scene.ClearMotion(a);
        Assert.Throws<InvalidOperationException>(() => scene.SetActorClock(b, 0, cancellationToken: Token));
        Assert.False(scene.IsFaulted);
    }

    [Fact]
    public void RejectedEditsKeepThePublishedPoseAndTheNextSample()
    {
        using var scene = Pair();
        Guid a = scene.Actors[0].ObjectId, b = scene.Actors[1].ObjectId;
        scene.SetActorClock(a, .5, 1.25, Token);
        var frame = scene.Frame;
        var actors = scene.Actors;
        foreach (var invalid in new[] { -1, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            Assert.Throws<ArgumentOutOfRangeException>("speed", () => scene.SetActorClock(a, invalid, 3, Token));
            Assert.Throws<ArgumentOutOfRangeException>("localFrame", () => scene.SetActorClock(a, 1, invalid, Token));
        }
        Assert.Throws<ArgumentOutOfRangeException>("localFrame", () => scene.SetActorClock(a, 1, 8.01, Token));
        Assert.Throws<ArgumentException>(() => scene.SetActorClock(Guid.Empty, 0, cancellationToken: Token));
        Assert.Throws<OperationCanceledException>(() => scene.SetActorClock(a, 0, 2, new CancellationToken(true)));
        Assert.Throws<InvalidOperationException>(() => scene.SetActorOptions(b, true, true, true, Token));
        Assert.Throws<InvalidOperationException>(() => scene.SetOutsideParent(a, 0, b, 0, false, token: Token));
        Assert.Throws<InvalidOperationException>(() => scene.ClearMotion(a));
        Assert.False(scene.IsFaulted);
        Assert.Same(frame, scene.Frame);
        Assert.Same(actors, scene.Actors);
        Pose(scene, 0, 1.25, 0);
        scene.Advance(1d / 30, Token);
        Pose(scene, 1, 1.75, 1);
    }

    [Fact]
    public void EditorClockAndOutsideParentsCannotEnterIndependentPlayback()
    {
        using var editor = Pair(realtime: false);
        Assert.Throws<InvalidOperationException>(() => editor.SetPairedActorClock(editor.Actors[0].ObjectId, 0, cancellationToken: Token));
        Assert.Throws<InvalidOperationException>(() => editor.SetActorClock(editor.Actors[0].ObjectId, 0, cancellationToken: Token));
        editor.Advance(1, Token);
        Pose(editor, 8, 8, 8);
        using var scene = Pair();
        var outsideHistory = new SceneOutsideParentHistory(scene);
        Guid a = scene.Actors[0].ObjectId, b = scene.Actors[1].ObjectId;
        outsideHistory.SetOutsideParent(a, 0, b, 0, false, token: Token);
        Assert.Throws<InvalidOperationException>(() => scene.SetActorClock(a, .5, cancellationToken: Token));
        Assert.Single(scene.OutsideParents);
        outsideHistory.RemoveOutsideParent(a, 0, Token);
        scene.SetActorClock(a, .5, cancellationToken: Token);
        Assert.Throws<InvalidOperationException>(() => outsideHistory.Undo(Token));
        Assert.Empty(scene.OutsideParents);
        scene.ClearActorClock(a, Token);
        Assert.True(outsideHistory.Undo(Token));
        Assert.Single(scene.OutsideParents);
    }

    [Fact]
    public void AnEmptySharedWorldIsStillIneligible()
    {
        var model = SharedPhysicsFixture.Model();
        var (layout, a, b) = SharedPhysicsFixture.Layout(model);
        var motion = SharedPhysicsFixture.Motion(30);
        using var scene = new SceneAnimationSession(layout.Objects,
            [new(a.Id, model, motion, PhysicsEnabled: false), new(b.Id, model, motion, PhysicsEnabled: false)],
            _ => throw new InvalidOperationException(), sharedPhysicsFactory: () => new TrackingSharedBackend(),
            cancellationToken: Token) { ContinueAfterMotionEnd = true };
        Assert.True(scene.UsesSharedPhysicsWorld);
        Assert.All(scene.Actors, state => Assert.False(state.PhysicsEnabled));
        Assert.Throws<InvalidOperationException>(() => scene.SetActorClock(a.Id, 2, cancellationToken: Token));
    }

    [Fact]
    public void AVisibilityOnlyChangeRecomposesTheSameSceneFrame()
    {
        var model = SharedPhysicsFixture.Model(physics: false);
        var (layout, a, b) = SharedPhysicsFixture.Layout(model);
        var motion = new VmdMotion
        {
            IkKeyframes = [new() { Visible = true }, new() { Frame = 2, Visible = false }]
        };
        using var scene = new SceneAnimationSession(layout.Objects,
            [new(a.Id, model, motion, PhysicsEnabled: false), new(b.Id, model, motion, PhysicsEnabled: false)],
            _ => throw new InvalidOperationException(), cancellationToken: Token) { ContinueAfterMotionEnd = true };
        scene.SetActorClock(a.Id, 0, 2, Token);
        Assert.Equal(3, scene.Frame.Surface.Snapshot.Vertices.Length);
        Assert.Equal(20, scene.Frame.Surface.Snapshot.GetVertex(0).Position.X);
        scene.SetActorClock(b.Id, 0, 2, Token);
        Assert.Equal(0, scene.Frame.Surface.Snapshot.Vertices.Length);
        scene.SetActorClock(a.Id, 0, 1.5, Token);
        Assert.Equal(3, scene.Frame.Surface.Snapshot.Vertices.Length);
        Assert.Equal(0, scene.Frame.Surface.Snapshot.GetVertex(0).Position.X);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedClockEditsPreserveThePendingTickAndBothDynamicBodies(bool cancellable)
    {
        var token = cancellable ? Token : CancellationToken.None;
        var model = SharedPhysicsFixture.Model();
        var (layout, a, b) = SharedPhysicsFixture.Layout(model);
        var backend = new TrackingSharedBackend();
        var motion = SharedPhysicsFixture.Motion(4);
        using var scene = new SceneAnimationSession(layout.Objects,
            [new(a.Id, model, motion), new(b.Id, model, motion)], _ => throw new InvalidOperationException(),
            sharedPhysicsFactory: () => backend, cancellationToken: token)
            { ContinueAfterMotionEnd = true, EnableSharedActorClocks = true };

        scene.Advance(1d / 240, token);
        scene.SetActorClock(b.Id, 0, 1.5, token);
        Assert.Equal(0, backend.Steps);
        var material = SharedRigidPlaybackTests.CaptureCurrentMaterialInputs(scene, b.Id);
        Assert.Equal(.125, material.SourceFrame);
        Assert.Equal(1.5, material.LocalFrame);
        var held = scene.Frame;
        var actors = scene.Actors;
        Assert.Throws<ArgumentOutOfRangeException>(() => scene.SetActorClock(b.Id, double.NaN, cancellationToken: token));
        Assert.Throws<ArgumentOutOfRangeException>(() => scene.SetActorClock(b.Id, 1, 5, token));
        Assert.Throws<InvalidOperationException>(() => scene.SetActorClock(a.Id, 2, cancellationToken: token));
        Assert.Throws<InvalidOperationException>(() => scene.ClearMotion(a.Id));
        Assert.Throws<OperationCanceledException>(() => scene.ClearActorClock(b.Id, new CancellationToken(true)));
        Assert.Throws<OperationCanceledException>(() => scene.Advance(1d / 240, new CancellationToken(true)));
        Assert.Same(held, scene.Advance(0, token));
        Assert.Same(actors, scene.Actors);
        Assert.False(scene.IsFaulted);
        scene.Advance(1d / 240, token);
        Assert.Equal(1, scene.SharedPhysicsStepCount);
        Assert.Equal(.25, scene.Actors[0].LocalFrame);
        Assert.Equal(1.5, scene.Actors[1].LocalFrame);
        Assert.All(backend.Bodies, body => Assert.True(!body.Kinematic && body.Velocity.Y < 0));
        var velocity = backend.Bodies[1].Velocity;
        scene.SetActorClock(b.Id, .5, cancellationToken: token);
        Assert.Equal(velocity, backend.Bodies[1].Velocity);
        scene.Advance(1d / 60, token);
        Assert.Equal(1.75, scene.Actors[1].LocalFrame);
        Assert.True(backend.Bodies[1].Velocity.Y < velocity.Y);
        scene.ClearActorClock(b.Id, token);
        Assert.All(scene.Actors, actor => Assert.Equal(.75, actor.LocalFrame));
        Assert.Equal(3, backend.Steps);
        Assert.Equal(1, backend.Initializations);
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, true, false)]
    [InlineData(true, true, false, true)]
    public void SharedClockOptInRequiresTwoRigidMembersWithoutAttachmentsOrSoftPhysics(
        bool first, bool second, bool attached, bool soft)
    {
        var model = SharedPhysicsFixture.Model();
        var (layout, a, b) = SharedPhysicsFixture.Layout(model);
        var backend = new TrackingSharedBackend();
        var motion = SharedPhysicsFixture.Motion(4);
        using var scene = new SceneAnimationSession(layout.Objects,
            [new(a.Id, model, motion, PhysicsEnabled: first), new(b.Id, model, motion, PhysicsEnabled: second)],
            _ => throw new InvalidOperationException(), sharedPhysicsFactory: () => backend,
            outsideParents: attached ? [new(b.Id, -1, a.Id, 0, Matrix4x4.Identity)] : [],
            softPhysicsFactory: soft ? _ => throw new InvalidOperationException() : null, cancellationToken: Token)
            { ContinueAfterMotionEnd = true, EnableSharedActorClocks = true };
        var frame = scene.Frame;
        Assert.Throws<InvalidOperationException>(() => scene.SetPairedActorClock(a.Id, 0, cancellationToken: Token));
        Assert.Throws<InvalidOperationException>(() => scene.SetActorClock(a.Id, 0, cancellationToken: Token));
        Assert.Same(frame, scene.Frame);
        Assert.Equal(0, backend.Steps);
        Assert.False(scene.IsFaulted);
    }

    [Fact]
    public void FailedSharedClockReflectionKeepsThePublishedMappingUntilSeek()
    {
        var backend = new TrackingSharedBackend();
        var model = SharedPhysicsFixture.Model();
        var (layout, a, b) = SharedPhysicsFixture.Layout(model);
        var motion = SharedPhysicsFixture.Motion(4);
        using var scene = new SceneAnimationSession(layout.Objects,
            [new(a.Id, model, motion), new(b.Id, model, motion)], _ => throw new InvalidOperationException(),
            sharedPhysicsFactory: () => backend, cancellationToken: Token)
            { ContinueAfterMotionEnd = true, EnableSharedActorClocks = true };
        scene.SetActorClock(a.Id, 0, 1, Token);
        var frame = scene.Frame;
        var actors = scene.Actors;
        backend.Bodies[0].Removed = true; // Force the backend read during display reflection to fail.
        Assert.Throws<ArgumentOutOfRangeException>(() => scene.SetActorClock(a.Id, 2, 3, Token));
        Assert.True(scene.IsFaulted);
        Assert.Same(frame, scene.Frame);
        Assert.Same(actors, scene.Actors);
        Assert.Equal(0, backend.Steps);
        scene.Seek(2, Token);
        Assert.Equal(1, scene.Actors[0].LocalFrame);
        Assert.Equal(2, scene.Actors[1].LocalFrame);
    }

    [Fact]
    public void PairedClockRequiresAnOrdinaryPartnerAndRetainsBothAnchorsOnRejectedEdits()
    {
        var model = SharedPhysicsFixture.Model();
        var (layout, a, b) = SharedPhysicsFixture.Layout(model);
        var backend = new TrackingSharedBackend();
        var motion = SharedPhysicsFixture.Motion(4);
        using var scene = new SceneAnimationSession(layout.Objects,
            [new(a.Id, model, motion), new(b.Id, model, motion)], _ => throw new InvalidOperationException(),
            sharedPhysicsFactory: () => backend, cancellationToken: Token)
            { ContinueAfterMotionEnd = true, EnableSharedActorClocks = true };

        Assert.Throws<InvalidOperationException>(() => scene.SetPairedActorClock(a.Id, 1, cancellationToken: Token));
        scene.SetActorLoop(b.Id, 0, 2, 1, cancellationToken: Token);
        var loop = scene.Frame;
        Assert.Throws<InvalidOperationException>(() => scene.SetPairedActorClock(a.Id, 0, cancellationToken: Token));
        Assert.Same(loop, scene.Frame);
        scene.SetActorClock(b.Id, .5, 1, Token);
        Assert.Throws<InvalidOperationException>(() => scene.SetPairedActorClock(b.Id, 0, cancellationToken: Token));
        scene.Advance(1d / 240, Token);
        scene.SetPairedActorClock(a.Id, 2, cancellationToken: Token);
        var frame = scene.Frame;
        var actors = scene.Actors;
        Assert.Equal(.125, actors[0].LocalFrame);
        Assert.Equal(1.0625, actors[1].LocalFrame);
        Assert.Throws<InvalidOperationException>(() => scene.SetActorClock(a.Id, 1, cancellationToken: Token));
        Assert.Throws<InvalidOperationException>(() => scene.SetActorLoop(b.Id, 0, 2, 1, cancellationToken: Token));
        Assert.Throws<InvalidOperationException>(() => scene.ClearMotion(b.Id));
        Assert.Throws<ArgumentOutOfRangeException>(() => scene.SetPairedActorClock(a.Id, -1, cancellationToken: Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => scene.SetPairedActorClock(b.Id, double.NaN, cancellationToken: Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => scene.SetPairedActorClock(a.Id, 1, Math.BitIncrement(4), Token));
        var cancelled = new CancellationToken(true);
        Assert.Equal(cancelled, Assert.Throws<OperationCanceledException>(
            () => scene.SetPairedActorClock(b.Id, 0, 2, cancelled)).CancellationToken);
        Assert.Same(frame, scene.Frame);
        Assert.Same(actors, scene.Actors);
        Assert.False(scene.IsFaulted);
        Assert.Equal(0, backend.Steps);
        scene.Advance(1d / 240, Token);
        Assert.Equal(1, backend.Steps);
        Assert.Equal(.375, scene.Actors[0].LocalFrame);
        Assert.Equal(1.125, scene.Actors[1].LocalFrame);

        // A failed edit faults the world, but seek uses the two last published mappings.
        frame = scene.Frame;
        backend.Bodies[0].Removed = true;
        var cause = Assert.Throws<ArgumentOutOfRangeException>(() => scene.SetPairedActorClock(b.Id, 0, 3, Token));
        Assert.True(scene.IsFaulted);
        Assert.Same(cause, scene.FaultCause);
        Assert.Same(frame, scene.Frame);
        Assert.Throws<InvalidOperationException>(() => scene.SetPairedActorClock(a.Id, 1, cancellationToken: Token));
        scene.Seek(1, Token);
        Assert.Equal(1.875, scene.Actors[0].LocalFrame);
        Assert.Equal(1.5, scene.Actors[1].LocalFrame);
        scene.Seek(0, Token);
        Assert.Equal(0, scene.Actors[0].LocalFrame);
        Assert.Equal(1, scene.Actors[1].LocalFrame);
        scene.ClearActorClock(a.Id, Token);
        Assert.Throws<InvalidOperationException>(() => scene.SetPairedActorClock(b.Id, 2, cancellationToken: Token));
        scene.SetActorClock(b.Id, 0, cancellationToken: Token);
        scene.Advance(1d / 120, Token);
        Assert.Equal(.25, scene.Actors[0].LocalFrame);
        Assert.Equal(1, scene.Actors[1].LocalFrame);
    }

    [Fact]
    public void PairedClockDoesNotReplaceTheExistingNonphysicalPair()
    {
        using var scene = Pair();
        Guid a = scene.Actors[0].ObjectId, b = scene.Actors[1].ObjectId;
        scene.SetActorClock(a, .5, 1, Token);
        var frame = scene.Frame;
        Assert.Throws<InvalidOperationException>(() => scene.SetPairedActorClock(b, 2, 3, Token));
        Assert.Same(frame, scene.Frame);
        scene.SetActorClock(b, 2, 3, Token);
        scene.Advance(1d / 120, Token);
        Pose(scene, .25, 1.125, 3.5);
    }

    [Fact]
    public void SharedWorldRejectsClocksWithoutConsumingAPhysicsStep()
    {
        var model = SharedPhysicsFixture.Model();
        var (layout, a, b) = SharedPhysicsFixture.Layout(model);
        var backend = new TrackingSharedBackend();
        var motion = SharedPhysicsFixture.Motion(30);
        using var scene = new SceneAnimationSession(layout.Objects,
            [new(a.Id, model, motion), new(b.Id, model, motion)], _ => throw new InvalidOperationException(),
            sharedPhysicsFactory: () => backend, cancellationToken: Token) { ContinueAfterMotionEnd = true };
        Assert.True(scene.UsesSharedPhysicsWorld);
        scene.Advance(1d / 120, Token);
        var held = scene.Frame;
        Assert.Throws<InvalidOperationException>(() => scene.SetPairedActorClock(b.Id, 0, cancellationToken: Token));
        Assert.Throws<InvalidOperationException>(() => scene.SetActorClock(b.Id, 0, cancellationToken: Token));
        Assert.Same(held, scene.Frame);
        Assert.Equal(1, backend.Steps);
        scene.Advance(1d / 120, Token);
        Assert.Equal(2, backend.Steps);
        Assert.All(scene.Actors, state => Assert.Equal(.5, state.LocalFrame));
    }
}
