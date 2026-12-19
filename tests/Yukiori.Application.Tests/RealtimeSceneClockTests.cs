// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Formats;
using Xunit;

namespace Yukiori.Application.Tests;

[Collection("PreviewAppContextSwitches")]
public sealed class RealtimeSceneClockTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void ProjectPreviewFreezesEachActorAndScrubSkipsTheFixedPoseWarmup()
    {
        var model = SharedPhysicsFixture.Model();
        var (layout, a, b) = SharedPhysicsFixture.Layout(model);
        var provider = new ProjectSettingsBackendProvider((_, _) => throw new InvalidOperationException(),
            _ => new TrackingSharedBackend(), poseInitializationSubsteps: 1);
        var settings = new ProjectSettings { FpsNumerator = 60, Physics = new() { SharedWorld = true, GravityY = -120 } };
        using var project = new SceneProjectSession(layout, new(),
            [new(a.Id, model, SharedPhysicsFixture.Motion(31)), new(b.Id, model, SharedPhysicsFixture.Motion(32))],
            provider, settings, initialFrame: 30.5, cancellationToken: Token);

        // Gravity adds -1 unit/s per 120 Hz tick. The initial settling tick leaves source time alone.
        Assert.Equal(30.5, project.CurrentFrame);
        AssertFallingPose(project.Frame, 0, 1);
        project.AdvancePreview(1d / 60, Token);
        Assert.Equal(31, project.CurrentFrame);
        AssertFallingPose(project.Frame, 0, 3);
        project.AdvancePreview(2d / 30, Token);
        Assert.Equal(32, project.CurrentFrame);
        Assert.Equal(31, project.Actors[0].LocalFrame);
        Assert.Equal(32, project.Actors[1].LocalFrame);
        var end = project.Frame;
        AssertFallingPose(end, 0, 3);
        AssertFallingPose(end, 3, 7);
        project.AdvancePreview(1, Token);
        Assert.Same(end, project.Advance(1, Token));
        Assert.Equal(32, project.CurrentFrame);

        AssertFallingPose(project.SeekWithoutPhysicsPreRoll(30, Token), 0, 0);
        AssertFallingPose(project.Seek(30, Token), 0, 1);
        Assert.Equal(30, project.CurrentFrame);
    }

    [Theory]
    [InlineData(true, true, .004)]
    [InlineData(true, true, .009)]
    [InlineData(true, false, .004)]
    [InlineData(true, false, .009)]
    [InlineData(false, false, .004)]
    [InlineData(false, false, .009)]
    public void ProjectPreviewShowsTheLastKeyAfterSkippingSharedTicks(bool attached, bool childPhysics, double seconds)
    {
        var parentModel = SharedPhysicsFixture.Model();
        var childModel = SharedPhysicsFixture.Model(PmxRigidBodyOperation.Static);
        var (layout, parent, child) = SharedPhysicsFixture.Layout(parentModel, spacing: 0);
        var world = new TrackingSharedBackend();
        var provider = new ProjectSettingsBackendProvider((_, _) => throw new InvalidOperationException(), _ => world);
        using var project = new SceneProjectSession(layout, new(),
            [new(parent.Id, parentModel, SharedPhysicsFixture.Motion(65)),
             new(child.Id, childModel, VisibleAtEnd(60), PhysicsEnabled: childPhysics)],
            provider, new() { Physics = new() { SharedWorld = true, GravityY = 0 } },
            outsideParents: attached ? [new(child.Id, 0, parent.Id, 0, Matrix4x4.Identity)] : [], cancellationToken: Token);

        // 8 ticks, then 10 solved and 222 skipped. Only the solver clock has reached frame 60.
        project.AdvancePreview(.072, Token);
        project.AdvancePreview(1.928, Token);
        Assert.Equal(18, world.Steps);
        Assert.Equal(Math.BitDecrement(60d), project.CurrentFrame);
        var hidden = project.Actors[1];
        Assert.False(hidden.Visible);
        Assert.Equal(project.CurrentFrame, hidden.LocalFrame);

        int stepsAtCrossing = seconds < 1d / 120 ? 18 : 19;
        project.AdvancePreview(seconds, Token);
        CheckTail(stepsAtCrossing);
        project.AdvancePreview(.01, Token);
        CheckTail(stepsAtCrossing + 1);
        Assert.False(hidden.Visible);

        void CheckTail(int steps)
        {
            Assert.False(project.IsFaulted);
            Assert.Equal(steps, world.Steps);
            Assert.True(project.CurrentFrame > 60);
            Assert.Equal(project.CurrentFrame, project.Actors[0].LocalFrame);
            Assert.Equal(60, project.Actors[1].LocalFrame);
            Assert.True(project.Actors[1].Visible);
            Assert.Equal(.25f, project.Frame.Surface.Snapshot.GetVertex(3).Position.X);
        }
    }

    [Theory]
    [InlineData(3u, .004)]
    [InlineData(3u, .009)]
    [InlineData(60u, .004)]
    [InlineData(60u, .009)]
    public void SharedEditorCompletesTheLastPoseWithoutSteppingTheStoppedBody(uint end, double seconds)
    {
        var parentModel = SharedPhysicsFixture.Model(PmxRigidBodyOperation.Static);
        var childModel = SharedPhysicsFixture.Model();
        var (layout, parent, child) = SharedPhysicsFixture.Layout(parentModel, spacing: 0);
        var world = new TrackingSharedBackend { Gravity = new(0, -120, 0) };
        using var scene = new SceneAnimationSession(layout.Objects,
            [new(parent.Id, parentModel, SharedPhysicsFixture.Motion(65)), new(child.Id, childModel, VisibleAtEnd(end))],
            _ => throw new InvalidOperationException(), sharedPhysicsFactory: () => world,
            outsideParents: [new(child.Id, 0, parent.Id, 0, Matrix4x4.Identity)], cancellationToken: Token);

        int solved;
        if (end == 3)
        {
            for (int i = 0; i < 10; i++) scene.Advance(.01, Token);
            solved = 12;
        }
        else
        {
            scene.Advance(.072, Token);
            scene.Advance(1.928, Token);
            solved = 18;
        }
        Assert.Equal(solved, world.Steps);
        Assert.Equal(Math.BitDecrement((double)end), scene.CurrentFrame);
        Assert.False(scene.Actors[1].Visible);
        float stoppedHeight = world.GetBodyWorldTransform(1).M42;

        int stepsAtCrossing = seconds < 1d / 120 ? solved : solved + 1;
        scene.Advance(seconds, Token);
        CheckTail(stepsAtCrossing);
        scene.Advance(.01, Token);
        CheckTail(stepsAtCrossing + 1);
        Assert.True(world.Bodies[1].Kinematic);

        void CheckTail(int steps)
        {
            Assert.False(scene.IsFaulted);
            Assert.Equal(steps, world.Steps);
            Assert.Equal((double)end, scene.Actors[1].LocalFrame);
            Assert.True(scene.Actors[1].Visible);
            Assert.Equal(stoppedHeight, world.GetBodyWorldTransform(1).M42);
            AssertFallingPose(scene.Frame, 3, solved);
        }
    }

    private static VmdMotion VisibleAtEnd(uint end) => new()
    {
        BoneKeyframes = SharedPhysicsFixture.Motion(end, new(.25f, 0, 0)).BoneKeyframes,
        IkKeyframes = [new() { Visible = false }, new() { Frame = end, Visible = true }]
    };

    [Fact]
    public async Task OfflinePlaybackResetsAtNonzeroSourceTimeAndPresentsFromZero()
    {
        var model = SharedPhysicsFixture.Model();
        var (layout, a, b) = SharedPhysicsFixture.Layout(model);
        var world = new TrackingSharedBackend { Gravity = new(0, -120, 0) };
        using var session = SharedPhysicsFixture.Session(layout, a, b, model, world, 31, 32);
        session.Seek(40, Token);
        var beyondEnd = session.Frame;
        Assert.Same(beyondEnd, session.Advance(1, Token));
        Assert.Equal(40, session.CurrentFrame);

        var samples = new List<OfflineFrame>();
        var run = await OfflineFrameRunner.RunAsync(session, new(16, 16, new(60), 30, 32),
            (frame, _) => { samples.Add(frame); return ValueTask.CompletedTask; }, cancellationToken: Token);

        Assert.Equal(5, samples.Count);
        Assert.Equal(8, run.SimulationTicks);
        Assert.Equal(8, session.SharedPhysicsStepCount);
        Assert.Equal(new OfflineFrameTime(0, 1), samples[0].Sample.PresentationTime);
        Assert.Equal(new OfflineFrameTime(1, 60), samples[1].Sample.PresentationTime);
        Assert.Equal(new OfflineFrameTime(61, 2), samples[1].Sample.SampledSourceFrame);
        AssertFallingPose(samples[1].Scene, 0, 2);
        AssertFallingPose(samples[^1].Scene, 0, 4);
        AssertFallingPose(samples[^1].Scene, 3, 8);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RealtimeSharesTicksBeyondBothClipsAndSeekClearsVelocityAndRemainder(bool cancellable)
    {
        var token = cancellable ? Token : CancellationToken.None;
        var model = SharedPhysicsFixture.Model();
        var (layout, a, b) = SharedPhysicsFixture.Layout(model);
        var world = new TrackingSharedBackend { Gravity = new(0, -120, 0) };
        using var session = new SceneAnimationSession(layout.Objects,
            [new(a.Id, model, SharedPhysicsFixture.Motion(31)), new(b.Id, model, SharedPhysicsFixture.Motion(32))],
            _ => throw new InvalidOperationException(), sharedPhysicsFactory: () => world,
            initialFrame: 30.5, cancellationToken: token) { ContinueAfterMotionEnd = true };

        session.Advance(1d / 30, token);
        Assert.Equal(31, session.Actors[0].LocalFrame);
        Assert.Equal(31.5, session.Actors[1].LocalFrame);
        AssertFallingPose(session.Frame, 0, 4);
        var prior = session.Frame;
        var next = session.Advance(1d / 30, token);
        Assert.Equal(32.5, session.CurrentFrame);
        Assert.Equal(32u, session.DurationFrames);
        Assert.Equal(32, session.Actors[1].LocalFrame);
        Assert.Equal(8, session.SharedPhysicsStepCount);
        AssertFallingPose(next, 0, 8);
        AssertFallingPose(next, 3, 8);
        AssertFallingPose(prior, 0, 4);
        Assert.Same(next, session.Advance(0, token));
        AssertFallingPose(session.StabilizePhysicsAtCurrentFrame(1, token), 0, 9);
        Assert.Equal(32.5, session.CurrentFrame);
        session.Advance(1d / 240, token);
        Assert.Equal(9, session.SharedPhysicsStepCount);

        Assert.Equal(1, world.Initializations);
        AssertFallingPose(session.Seek(30, token), 0, 0);
        Assert.Equal(0, session.SharedPhysicsStepCount);
        session.Advance(1d / 240, token);
        Assert.Equal(0, session.SharedPhysicsStepCount);
        AssertFallingPose(session.Advance(1d / 240, token), 0, 1);
        Assert.Equal(30.25, session.CurrentFrame);
        Assert.Equal(2, world.Initializations);
    }

    [Fact]
    public void RealtimeHoldsAuthoredPosesAndRebindsAtTheCurrentFractionalSourceFrame()
    {
        var model = SharedPhysicsFixture.Model(physics: false);
        var (layout, a, b) = SharedPhysicsFixture.Layout(model);
        using var session = new SceneAnimationSession(layout.Objects,
            [new(a.Id, model, SharedPhysicsFixture.Motion(2, new(2, 0, 0))),
             new(b.Id, model, SharedPhysicsFixture.Motion(4, new(4, 0, 0)))],
            _ => throw new InvalidOperationException(), initialFrame: 1.5, cancellationToken: Token)
            { ContinueAfterMotionEnd = true };

        var middle = session.Advance(1d / 30, Token);
        Assert.Equal(2, middle.Surface.Snapshot.Vertices[0].Position.X);
        Assert.InRange(MathF.Abs(middle.Surface.Snapshot.Vertices[3].Position.X - 22.5f), 0, 1e-5f);
        var end = session.Advance(2d / 30, Token);
        Assert.Equal(24, end.Surface.Snapshot.Vertices[3].Position.X);
        Assert.Same(end, session.Advance(1d / 30, Token));
        Assert.Equal(5.5, session.CurrentFrame);

        session.BindMotion(new(a.Id, model, SharedPhysicsFixture.Motion(8, new(0, 8, 0))), Token);
        Assert.InRange(MathF.Abs(session.GetBoneWorldMatrices(a.Id)[0].M42 - 5.5f), 0, 1e-5f);
        Assert.Equal(4, session.Actors[1].LocalFrame);
        var rebound = session.Advance(1d / 60, Token);
        Assert.InRange(MathF.Abs(rebound.Surface.Snapshot.Vertices[0].Position.Y - 6), 0, 1e-5f);
        Assert.Equal(24, rebound.Surface.Snapshot.Vertices[3].Position.X);
    }

    [Fact]
    public void RealtimeAttachmentObservesTheSolvedParentThroughAnIntermediateActorOnEveryTick()
    {
        var dynamicModel = SharedPhysicsFixture.Model();
        var childModel = SharedPhysicsFixture.Model(PmxRigidBodyOperation.Static);
        var (layout, child, parent) = SharedPhysicsFixture.Layout(childModel, spacing: 0);
        var middle = layout.Add("middle", "middle.pmx", ModelRole.Character, SharedPhysicsFixture.Rest(childModel));
        var falling = new TrackingSharedBackend { Gravity = new(0, -120, 0) };
        var targets = new List<Vector3>();
        var follower = new TrackingSharedBackend { OnTarget = transform => targets.Add(transform.Translation) };
        using var scene = new SceneAnimationSession(layout.Objects,
            [new(child.Id, childModel, SharedPhysicsFixture.Motion(1, Vector3.UnitX)),
             new(middle.Id, childModel, new(), PhysicsEnabled: false), new(parent.Id, dynamicModel, new())],
            item => item.Id == parent.Id ? falling : follower,
            outsideParents: [new(child.Id, 0, middle.Id, 0, Matrix4x4.Identity),
                new(middle.Id, 0, parent.Id, 0, Matrix4x4.Identity)],
            initialFrame: .125, cancellationToken: Token) { ContinueAfterMotionEnd = true };

        var original = scene.Frame;
        scene.Advance(.5 / 120, Token);
        Assert.Empty(targets);
        scene.Advance(8d / 120, Token);
        Assert.Equal(8, falling.Steps);
        Assert.Equal(8, targets.Count);
        Assert.All(targets, (target, index) =>
        {
            int step = index + 1;
            // Both bodies start at Y=2. The parent gains -1 velocity per tick, even past its own end.
            Assert.InRange(Math.Abs(target.Y - (2 - step * (step + 1) / 240d)), 0, 1e-6);
            Assert.InRange(Math.Abs(target.X - Math.Min(1, .125 + step / 4d)), 0, 1e-6);
        });
        AssertFallingPose(scene.Frame, 0, 8);
        AssertFallingPose(original, 0, 0);
        scene.Advance(.5 / 120, Token);
        AssertFallingPose(scene.Frame, 0, 9);
        Assert.Equal(9, targets.Count);
    }

    [Theory]
    [InlineData(300, 1, true)]
    [InlineData(300, 4, false)]
    [InlineData(100, 1, false)]
    [InlineData(100, 4, true)]
    public void ReboundAttachmentFinishesItsLocalMotionBeforeFollowingTheMovingParent(int rate, int steps, bool cancellable)
    {
        var token = cancellable ? Token : CancellationToken.None;
        // The attachment consumes the parent's solved bone. Use array-backed rig data so the
        // non-cancellable cases also qualify for parallel evaluation when supported.
        var source = SharedPhysicsFixture.Model();
        var model = new PmxModel
        {
            Header = source.Header, Name = source.Name, EnglishName = "", Comment = "", EnglishComment = "",
            Materials = source.Materials.ToArray(), Faces = source.Faces, Vertices = source.Vertices,
            RigidBodies = source.RigidBodies, Morphs = [], Textures = [], Joints = [], DisplayFrames = [], SoftBodies = [],
            Bones = new[] { new PmxBone { Name = "root", EnglishName = "", Position = Vector3.Zero,
                ParentIndex = -1, DeformDepth = 0, Flags = PmxBoneFlags.DeformAfterPhysics } }
        };
        var (layout, parent, child) = SharedPhysicsFixture.Layout(model, spacing: 0);
        var motion = SharedPhysicsFixture.Motion(10);
        uint end = (uint)(300 / rate);
        // Ten nominal intervals now reach the key. Their lower neighbours exercise
        // the last representable frame before it, including the solver rebind.
        static ulong Units(double seconds) => checked((ulong)Math.ScaleB(seconds, 61));
        foreach (double interval in new[] { 1d / rate, Math.BitDecrement(1d / rate), Math.BitIncrement(1d / rate) })
        {
            using var scene = new SceneAnimationSession(layout.Objects,
                [new(parent.Id, model, motion), new(child.Id, model, motion, PhysicsEnabled: false)],
                _ => throw new InvalidOperationException(),
                outsideParents: [new(child.Id, 0, parent.Id, 0, Matrix4x4.Identity)],
                sharedPhysicsFactory: () => new TrackingSharedBackend { Gravity = new(0, -120, 0) },
                cancellationToken: token) { ContinueAfterMotionEnd = true };
            for (int i = 0; i < 10; i++) scene.Advance(interval, token);
            // Every input is an integer multiple of 2^-61 seconds. Sum before rounding.
            ulong elapsed = 10 * Units(interval);
            double start = Math.ScaleB(checked(elapsed * 30), -61);
            Assert.Equal(start, scene.CurrentFrame);
            if (interval < 1d / rate) Assert.Equal(Math.BitDecrement((double)end), start);
            scene.BindMotion(new(child.Id, model, VisibleAtEnd(end), PhysicsEnabled: false), token);
            Assert.Equal(start >= end, scene.Actors[1].Visible);
            Assert.Equal(Math.Min(start, end), scene.Actors[1].LocalFrame);
            var original = scene.Frame;

            elapsed += Units(steps / 120d);
            scene.Advance(steps / 120d, token);
            CheckPose(steps);
            elapsed += Units(1d / 30);
            scene.Advance(1d / 30, token);
            CheckPose(steps + 4);
            AssertFallingPose(original, 0, 0);

            void CheckPose(int ticks)
            {
                Assert.False(scene.IsFaulted);
                Assert.True(scene.Actors[1].Visible);
                Assert.Equal(Math.ScaleB(checked(elapsed * 30), -61), scene.CurrentFrame);
                Assert.Equal((double)end, scene.Actors[1].LocalFrame);
                Assert.Equal(.25f, scene.GetBoneWorldMatrices(child.Id)[0].M41);
                Assert.Equal(.25f, scene.Frame.Surface.Snapshot.GetVertex(3).Position.X);
                AssertFallingPose(scene.Frame, 0, ticks);
                AssertFallingPose(scene.Frame, 3, ticks);
            }
        }
    }

    [Fact]
    public void RealtimeCatchUpKeepsTheDisplaySeparateAndRebindingResetsOnlyOneClock()
    {
        var model = SharedPhysicsFixture.Model(PmxRigidBodyOperation.Static);
        var (layout, first, second) = SharedPhysicsFixture.Layout(model);
        var motion = SharedPhysicsFixture.Motion(32, new(32, 0, 0));
        var a = new TrackingSharedBackend();
        var b = new TrackingSharedBackend();
        using var scene = new SceneAnimationSession(layout.Objects,
            [new(first.Id, model, motion), new(second.Id, model, motion)],
            item => item.Id == first.Id ? a : b, cancellationToken: Token) { ContinueAfterMotionEnd = true };

        scene.Advance(120.5 / 120, Token);
        Assert.Equal(10, a.Steps);
        Assert.InRange(Math.Abs(a.GetBodyWorldTransform(0).M41 - 2.5), 0, 1e-6);
        Assert.Equal(30.125, scene.CurrentFrame);
        Assert.InRange(Math.Abs(scene.GetBoneWorldMatrices(first.Id)[0].M41 - 30.125), 0, 1e-6);
        var original = b;
        b = new TrackingSharedBackend();
        scene.BindMotion(new(second.Id, model, motion), Token);
        Assert.Equal(1, original.Disposals);
        scene.Advance(.5 / 120, Token);
        Assert.Equal(11, a.Steps);
        Assert.Equal(0, b.Steps);
        Assert.InRange(Math.Abs(a.GetBodyWorldTransform(0).M41 - 30.25), 0, 1e-6);
        scene.Advance(.5 / 120, Token);
        Assert.Equal(11, a.Steps);
        Assert.Equal(1, b.Steps);
        Assert.InRange(Math.Abs(b.GetBodyWorldTransform(0).M41 - 30.375), 0, 1e-6);
    }

    [Fact]
    public void EmptyClipsKeepIndependentPhysicsAndRequireSeekAfterPartialFailure()
    {
        var model = SharedPhysicsFixture.Model();
        var (layout, a, b) = SharedPhysicsFixture.Layout(model);
        var first = new SceneAnimationSessionTests.FallingBackend();
        var second = new SceneAnimationSessionTests.FallingBackend();
        using var session = new SceneAnimationSession(layout.Objects,
            [new(a.Id, model, new()), new(b.Id, model, new())],
            item => item.Id == a.Id ? first : second, cancellationToken: Token) { ContinueAfterMotionEnd = true };

        var before = session.Advance(.1, Token);
        Assert.Equal(0u, session.DurationFrames);
        Assert.Equal(3, session.CurrentFrame);
        Assert.Equal(10, first.Steps);
        Assert.Equal(10, second.Steps);
        Assert.InRange(MathF.Abs(before.Surface.Snapshot.Vertices[0].Position.Y + 10f / 120), 0, 1e-6f);
        second.FailStep = true;
        var error = Assert.Throws<SceneActorAnimationException>(() => session.Advance(1d / 120, Token));
        Assert.Equal(b.Id, error.ObjectId);
        Assert.Equal(11, first.Steps);
        Assert.Same(error, session.FaultCause);
        Assert.Same(before, session.Frame);
        Assert.Equal(3, session.CurrentFrame);
        Assert.Throws<InvalidOperationException>(() => session.Advance(0, Token));
        second.FailStep = false;
        session.Seek(0, Token);
        Assert.False(session.IsFaulted);
        session.Advance(1d / 120, Token);
        Assert.Equal(1, first.Steps);
        Assert.Equal(1, second.Steps);
    }

    [Fact]
    public void RejectedTimeAndCancellationPreserveThePublishedSampleAndPendingHalfStep()
    {
        var model = SharedPhysicsFixture.Model();
        var (layout, a, _) = SharedPhysicsFixture.Layout(model);
        using var session = new SceneAnimationSession(layout.Objects, [new(a.Id, model, new())],
            _ => throw new InvalidOperationException(), sharedPhysicsFactory: () => new TrackingSharedBackend(),
            initialFrame: uint.MaxValue - .25, cancellationToken: Token) { ContinueAfterMotionEnd = true };
        var before = session.Advance(1d / 240, Token);
        var actors = session.Actors;
        foreach (double invalid in new[] { -1, double.NaN, double.PositiveInfinity, 1d / 120 })
            Assert.Throws<ArgumentOutOfRangeException>(() => session.Advance(invalid, Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.Seek(1.5, Token));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => session.Advance(1d / 240, cancelled.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => session.Seek(1, cancelled.Token));
        Assert.False(session.IsFaulted);
        Assert.Same(before, session.Frame);
        Assert.Same(actors, session.Actors);
        Assert.Equal(uint.MaxValue - .125, session.CurrentFrame);
        Assert.Equal(0, session.SharedPhysicsStepCount);
        session.Advance(1d / 240, Token);
        Assert.Equal((double)uint.MaxValue, session.CurrentFrame);
        Assert.Equal(1, session.SharedPhysicsStepCount);
        session.Seek(0, Token);
        Assert.Throws<ArgumentOutOfRangeException>(() => session.Advance(86401, Token));
        Assert.Equal(0, session.CurrentFrame);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SubframeTimeCanCompleteAPhysicsTickWithoutChangingTheDisplayedFrame(bool shared)
    {
        const double origin = 2147483648, tick = 1d / 120, quarterUlp = 1d / (2097152 * 120);
        var model = SharedPhysicsFixture.Model();
        var (layout, actor, _) = SharedPhysicsFixture.Layout(model);
        var world = new TrackingSharedBackend { Gravity = new(0, -120, 0) };
        using var scene = new SceneAnimationSession(layout.Objects, [new(actor.Id, model, new())], _ => world,
            sharedPhysicsFactory: shared ? () => world : null, initialFrame: origin, cancellationToken: Token)
            { ContinueAfterMotionEnd = true };

        scene.Advance(tick - quarterUlp, Token);
        Assert.Equal(origin + .25, scene.CurrentFrame);
        Assert.Equal(0, world.Steps);
        Assert.Throws<OperationCanceledException>(() => scene.Advance(quarterUlp, new CancellationToken(true)));
        Assert.Same(scene.Frame, scene.Advance(0, Token));
        Assert.Equal(0, world.Steps);
        scene.Advance(quarterUlp, Token);
        Assert.Equal(origin + .25, scene.CurrentFrame);
        Assert.Equal(1, world.Steps);
        Assert.Equal(-1, Assert.Single(world.Bodies).Velocity.Y);

        scene.Seek(origin, Token);
        scene.Advance(quarterUlp, Token);
        scene.Advance(quarterUlp, Token);
        Assert.Equal(origin, scene.CurrentFrame);
        scene.Advance(quarterUlp, Token);
        scene.Advance(quarterUlp, Token);
        Assert.Equal(Math.BitIncrement(origin), scene.CurrentFrame);
        Assert.Equal(1, world.Steps);
        scene.Advance(tick - 4 * quarterUlp, Token);
        Assert.Equal(2, world.Steps);
        Assert.Equal(-1, Assert.Single(world.Bodies).Velocity.Y);
    }

    [Fact]
    public void CoupledClothChecksTheFullRealtimeDeltaBeforeTouchingTheWorld()
    {
        var model = PmxSoftBodyTests.MaterialFixture();
        var layout = new SceneCompositionEditor();
        var actor = layout.Add("cloth", "cloth.pmx", ModelRole.Character, SharedPhysicsFixture.Rest(model));
        var world = new CoupledSoftBodyTests.Owner();
        using var session = new SceneAnimationSession(layout.Objects, [new(actor.Id, model, new())],
            _ => throw new InvalidOperationException(), sharedPhysicsFactory: () => world,
            coupledSoftBodies: true, cancellationToken: Token) { ContinueAfterMotionEnd = true };
        var before = session.Frame;
        Assert.Throws<ArgumentOutOfRangeException>(() => session.Advance(11, Token));
        Assert.Same(before, session.Frame);
        Assert.False(session.IsFaulted);
        Assert.Equal(0, session.SharedPhysicsStepCount);
        session.Advance(1d / 120, Token);
        Assert.Equal(1, session.SharedPhysicsStepCount);
        Assert.False(Assert.Single(world.Bindings).Frozen);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HeldPoseCarriesMomentumWithoutReplayingImpulseMorphs(bool shared)
    {
        var source = SharedPhysicsFixture.Model();
        var model = new PmxModel
        {
            Header = source.Header, Name = source.Name, EnglishName = "", Comment = "", EnglishComment = "",
            Vertices = source.Vertices, Faces = source.Faces, Textures = source.Textures, Materials = source.Materials,
            Bones = source.Bones, DisplayFrames = [], RigidBodies = source.RigidBodies, Joints = [], SoftBodies = [],
            Morphs = [new() { Name = "push", EnglishName = "", ControlPanel = 0, Type = PmxMorphType.Impulse,
                ImpulseOffsets = [new(0, false, Vector3.UnitX, Vector3.Zero)] }]
        };
        var motion = new VmdMotion
        {
            BoneKeyframes = SharedPhysicsFixture.Motion(1).BoneKeyframes,
            MorphKeyframes = [new() { MorphName = "push", Weight = 1 }]
        };
        var (layout, actor, _) = SharedPhysicsFixture.Layout(model);
        var world = new TrackingSharedBackend { Gravity = Vector3.Zero };
        using var session = new SceneAnimationSession(layout.Objects, [new(actor.Id, model, motion)], _ => world,
            sharedPhysicsFactory: shared ? () => world : null, cancellationToken: Token) { ContinueAfterMotionEnd = true };

        // Four unit impulses accelerate the unit mass. Four more ticks should coast at that speed.
        session.Advance(1d / 30, Token);
        Assert.Equal(4, Assert.Single(world.Bodies).Velocity.X);
        var held = session.Advance(1d / 30, Token);
        Assert.Equal(4, Assert.Single(world.Bodies).Velocity.X);
        Assert.InRange(MathF.Abs(held.Surface.Snapshot.Vertices[0].Position.X - 26f / 120), 0, 1e-6f);

        session.Seek(0, Token);
        session.StabilizePhysicsAtCurrentFrame(1, Token);
        Assert.Equal(0, Assert.Single(world.Bodies).Velocity.X);
        session.Advance(.064, Token);
        session.Advance(2d / 30 - .064, Token);
        Assert.Equal(2, session.CurrentFrame);
        Assert.Equal(4, Assert.Single(world.Bodies).Velocity.X);

        // A host update can straddle the clip boundary, including an earlier fractional tick.
        session.Seek(0, Token);
        session.Advance(1d / 240, Token);
        var crossing = session.Advance(15d / 240, Token);
        Assert.Equal(4, Assert.Single(world.Bodies).Velocity.X);
        Assert.InRange(MathF.Abs(crossing.Surface.Snapshot.Vertices[0].Position.X - 26f / 120), 0, 1e-6f);

        // A long update still has one ten-step budget. Four ticks accelerate and six coast.
        session.Seek(0, Token);
        var capped = session.Advance(1, Token);
        Assert.Equal(4, Assert.Single(world.Bodies).Velocity.X);
        Assert.InRange(MathF.Abs(capped.Surface.Snapshot.Vertices[0].Position.X - 34f / 120), 0, 1e-6f);

        // The first fixed tick falls beyond the clip when the host starts half a tick before its end.
        var lateWorld = new TrackingSharedBackend { Gravity = Vector3.Zero };
        using var late = new SceneAnimationSession(layout.Objects, [new(actor.Id, model, motion)], _ => lateWorld,
            sharedPhysicsFactory: shared ? () => lateWorld : null, initialFrame: .875, cancellationToken: Token)
            { ContinueAfterMotionEnd = true };
        late.Advance(1d / 120, Token);
        Assert.Equal(0, Assert.Single(lateWorld.Bodies).Velocity.X);
    }

    private static void AssertFallingPose(OriginalFrameScene frame, int vertex, int steps)
    {
        // The probe integrates velocity before position with zero initial velocity.
        float expected = -steps * (steps + 1) / 240f;
        Assert.InRange(MathF.Abs(frame.Surface.Snapshot.Vertices[vertex].Position.Y - expected), 0, 1e-6f);
    }
}
