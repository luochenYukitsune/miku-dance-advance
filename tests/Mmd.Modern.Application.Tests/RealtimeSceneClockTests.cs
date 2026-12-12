using System.Numerics;
using Mmd.Modern.Core;
using Mmd.Modern.Formats;
using Xunit;

namespace Mmd.Modern.Application.Tests;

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
