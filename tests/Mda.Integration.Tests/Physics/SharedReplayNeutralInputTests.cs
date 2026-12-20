// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Physics.Runtime;
using Xunit;
using static Mda.Integration.Tests.RealtimeMotionBoundaryTests;

namespace Mda.Integration.Tests;

public sealed class SharedReplayNeutralInputTests
{
    private const double H = CharacterPhysicsSession.FixedStepSeconds;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NeutralAndEditableCompatPathsMatchExactPhysicsTrajectoryAcrossReplayLoopAndPairedClocks(bool collide)
    {
        // Fixed pair setup:
        // - Actor A: mass=2, x=0, group=2, mask=(collide ? 1<<5 : 0), sphere r=0.25, repulsion=1, friction=0, push=+6 at frame 7.
        // - Actor B: mass=1, x=0.575, group=5, mask=1<<2, sphere r=0.25, repulsion=1, friction=0, push=-3 at frame 6.
        // - Gravity=0, initialFrame=0, half-step carry=0.5H across loop, paired clocks, impulse, full-history replay and next solver step.
        var neutralPairAuto = RunParitySequence(collide, InputMode.NeutralPairAutoSource);
        var neutralSeqExplicit = RunParitySequence(collide, InputMode.NeutralEnumerableExplicitSource);
        var editableCompat = RunParitySequence(collide, InputMode.EditableCompat);

        AssertSameTrajectory(editableCompat, neutralPairAuto);
        AssertSameTrajectory(editableCompat, neutralSeqExplicit);
        AssertSameTrajectory(editableCompat, RunParitySequence(collide, InputMode.NeutralGroup));

        // Collision switch must produce an observable divergence on the post-contact trajectory.
        if (collide)
            Assert.True(neutralPairAuto.NextAfterReplay.Bx > 0.575f);
        else
            Assert.True(neutralPairAuto.NextAfterReplay.Bx < 0.575f);
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd)]
    [InlineData(ProjectPhysicsBackend.Bullet)]
    public void NeutralSessionSupportsLoopPairedClockAndFullReplayAcrossBackends(ProjectPhysicsBackend backend)
    {
        // Fixed setup on real BepuMmd and Bullet backends:
        // - Actor A: mass=2, x=0, group=2, mask=1<<5 (collide=true), push=+6 at frame 7.
        // - Actor B: mass=1, x=0.575, group=5, mask=1<<2, push=-3 at frame 6.
        // - Non-zero initialFrame=1.25, gravity=0, half-step remainder=0.5H.
        const double startFrame = 1.25;
        var (actorA, actorB) = NeutralPair(collide: true, Guid.NewGuid(), Guid.NewGuid(), prepareSource: false);
        var worlds = new List<ReplayTraceWorld>();

        ReplayTraceWorld CreateWorld()
        {
            var world = new ReplayTraceWorld(backend);
            worlds.Add(world);
            return world;
        }

        using var host = new SharedReplaySession(actorA, actorB, CreateWorld, Vector3.Zero, startFrame, Token);
        int active = 0;

        host.StabilizePhysicsAtCurrentFrame(2, Token);
        host.Advance(0.5 * H, Token); // Carry 0.5H remainder; CurrentFrame=1.375, Steps=2.
        Assert.Equal(1.375, host.CurrentFrame);
        Assert.Equal(2, host.SharedPhysicsStepCount);

        // 1) Loop branch: loop A over [6, 8) at 4x, consume carried 0.5H + 1.5H = 2 full steps (remainder=0).
        host.SetActorLoop(actorA.Id, 6, 8, 4, 6, Token);
        host.Advance(1.5 * H, Token);
        Assert.Equal(4, host.SharedPhysicsStepCount);
        Assert.Equal(1.75, host.CurrentFrame);
        Assert.Equal(7.5, LocalFrame(actorA.Id));

        int loopCut = host.CommandCount;
        host.Advance(H, Token); // Wrap A across [6, 8) seam: 7.5 + 1.0 -> 6.5.
        Assert.Equal(6.5, LocalFrame(actorA.Id));
        var oldLoopFrame = host.Frame;
        var oldLoopVertexA = oldLoopFrame.Surface.Snapshot.GetVertex(0).Position;

        using var rollbackLoop = host.PrepareReplay(loopCut, Token);
        Assert.Equal(2, worlds.Count);
        Assert.True(rollbackLoop.TryPublish(Token));
        Assert.False(rollbackLoop.TryPublish(Token));
        Assert.Equal(1, worlds[active].Disposals);
        active = 1;
        Assert.Equal(loopCut, host.CommandCount);
        Assert.Equal(7.5, LocalFrame(actorA.Id));
        Assert.Equal(4, host.SharedPhysicsStepCount);

        // 2) Replace loop with paired clocks + external impulse + half-step carry.
        host.SetActorClock(actorA.Id, 0, cancellationToken: Token);
        host.SetPairedActorClock(actorB.Id, 4, 5, Token);
        host.ApplyImpulse(actorB.Id, 0, new(-1.5f, 0, 0), Vector3.Zero, Token);
        host.Advance(1.5 * H, Token); // 1 step fired (Steps=5), 0.5H carried into replay cut.
        Assert.Equal(5, host.SharedPhysicsStepCount);
        Assert.Equal(2.125, host.CurrentFrame);

        int pairedCut = host.CommandCount;
        var snapshotAtCut = CaptureStepState(host, actorA, actorB, worlds[active]);

        // Advance past carried half-step and execute one additional full solver step to observe next step.
        host.Advance(0.5 * H, Token);
        host.Advance(H, Token);
        Assert.Equal(7, host.SharedPhysicsStepCount);
        var expectedNext = CaptureStepState(host, actorA, actorB, worlds[active]);

        // Full-history replay to pairedCut and verify next solver step matches bit-for-bit.
        using var fullReplay = host.PrepareReplay(pairedCut, Token);
        Assert.Equal(3, worlds.Count);
        Assert.True(fullReplay.TryPublish(Token));
        Assert.Equal(1, worlds[active].Disposals);
        active = 2;

        AssertSameStepState(snapshotAtCut, CaptureStepState(host, actorA, actorB, worlds[active]));
        host.Advance(0.5 * H, Token);
        host.Advance(H, Token);
        var actualNext = CaptureStepState(host, actorA, actorB, worlds[active]);
        AssertSameStepState(expectedNext, actualNext);
        Assert.All(actualNext.ParticipantsPerStep, step => Assert.Equal([0, 1], step));

        // Plain Seek observation: resetting to the same scene frame clears physics history and diverges from replay.
        var (aEditable, bEditable) = RealtimeRosterTests.Pair(collide: true);
        using (var direct = new SceneAnimationSession(
            [aEditable.Item, bEditable.Item],
            [aEditable.Motion, bEditable.Motion],
            _ => throw new InvalidOperationException("Unexpected independent physics allocation."),
            cancellationToken: Token,
            initialFrame: startFrame,
            sharedPhysicsFactory: () => ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null),
            sharedWorldGravity: Vector3.Zero)
        {
            ContinueAfterMotionEnd = true,
            EnableSharedActorClocks = true
        })
        {
            direct.SetActorClock(aEditable.Item.Id, 0, LocalFrame(actorA.Id), Token);
            direct.SetPairedActorClock(bEditable.Item.Id, 4, LocalFrame(actorB.Id), Token);
            direct.Seek(Math.Round(host.CurrentFrame), Token);
            Assert.Equal(0, direct.SharedPhysicsStepCount);
            Assert.NotEqual(actualNext.Ax, direct.GetBoneWorldMatrices(aEditable.Item.Id)[0].M41);
        }

        host.Dispose();
        Assert.All(worlds, world => Assert.Equal(1, world.Disposals));
        Assert.Empty(host.CleanupDiagnostics);
        Assert.Equal(oldLoopVertexA, oldLoopFrame.Surface.Snapshot.GetVertex(0).Position);

        double LocalFrame(Guid id) => host.Actors.Single(actor => actor.ObjectId == id).LocalFrame;
    }

    [Fact]
    public void NeutralValidationAndFailurePathsRejectInvalidInputsAndDisposeEveryWorldOnce()
    {
        var (a, b) = NeutralPair(collide: false, Guid.NewGuid(), Guid.NewGuid(), prepareSource: false);
        int created = 0;
        var worlds = new List<ReplayTraceWorld>();

        ReplayTraceWorld CreateWorld()
        {
            created++;
            var world = new ReplayTraceWorld(ProjectPhysicsBackend.BepuMmd);
            worlds.Add(world);
            return world;
        }

        // Pre-construction validation must reject before allocating any backend.
        Assert.Throws<OperationCanceledException>(() => new SharedReplaySession(a, b, CreateWorld, Vector3.Zero, 0, new CancellationToken(true)));
        Assert.Throws<OperationCanceledException>(() => new SharedReplaySession([a, b], CreateWorld, Vector3.Zero, 0, new CancellationToken(true)));
        Assert.Throws<ArgumentNullException>(() => new SharedReplaySession((RealtimeRosterActor)null!, b, CreateWorld, Vector3.Zero, 0, Token));
        Assert.Throws<ArgumentNullException>(() => new SharedReplaySession(a, (RealtimeRosterActor)null!, CreateWorld, Vector3.Zero, 0, Token));
        Assert.Throws<ArgumentNullException>(() => new SharedReplaySession((IEnumerable<RealtimeRosterActor>)null!, CreateWorld, Vector3.Zero, 0, Token));
        Assert.Throws<ArgumentNullException>(() => new SharedReplaySession(a, b, null!, Vector3.Zero, 0, Token));
        Assert.Throws<ArgumentException>(() => new SharedReplaySession([a], CreateWorld, Vector3.Zero, 0, Token));
        Assert.Throws<ArgumentException>(() => new SharedReplaySession([a, b, b with { Id = Guid.NewGuid() }], CreateWorld, Vector3.Zero, 0, Token));
        Assert.Throws<ArgumentException>(() => new SharedReplaySession(a, a, CreateWorld, Vector3.Zero, 0, Token));
        Assert.Throws<ArgumentException>(() => new SharedReplaySession(a with { Id = Guid.Empty }, b, CreateWorld, Vector3.Zero, 0, Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SharedReplaySession(a with { Scale = 0f }, b, CreateWorld, Vector3.Zero, 0, Token));

        var noRigidModel = new PmxModel
        {
            Header = a.Model.Header, Name = "empty", EnglishName = "", Comment = "", EnglishComment = "",
            Faces = a.Model.Faces, Materials = a.Model.Materials, Textures = [], DisplayFrames = [],
            SoftBodies = [], Joints = [], Bones = a.Model.Bones, Vertices = a.Model.Vertices,
            Morphs = [], RigidBodies = []
        };
        Assert.Throws<ArgumentException>(() => new SharedReplaySession(a with { Model = noRigidModel }, b, CreateWorld, Vector3.Zero, 0, Token));

        var baseSource = RealtimeRosterActor.PrepareRestSource(a.Model);
        var dynamicSource = new OriginalFrameScene(
            new(baseSource.Surface.Snapshot.WithDeformedVertices(baseSource.Surface.Snapshot.Vertices.ToArray()),
                baseSource.Surface.Materials,
                baseSource.Surface.Profile),
            baseSource.Outline,
            baseSource.OutlineOptions,
            materials: baseSource.Materials);
        Assert.Throws<ArgumentException>(() => new SharedReplaySession(a with { Source = dynamicSource }, b, CreateWorld, Vector3.Zero, 0, Token));
        Assert.Equal(0, created);

        // Live fault recovery and abandoned/cancelled replay candidates each dispose exactly once.
        using var host = new SharedReplaySession(a, b, CreateWorld, Vector3.Zero, 0, Token);
        host.ApplyImpulse(a.Id, 0, new(2f, 0, 0), Vector3.Zero, Token);
        var beforeFault = host.Frame;
        worlds[0].StepFailure = new InvalidOperationException("simulated live solver fault");

        Assert.Throws<InvalidOperationException>(() => host.Advance(H, Token));
        Assert.True(host.IsFaulted);
        Assert.Same(beforeFault, host.Frame);
        Assert.Equal(1, host.CommandCount);

        using var abandoned = host.PrepareReplay(1, Token);
        abandoned.Dispose();
        Assert.False(abandoned.TryPublish(Token));
        Assert.Equal(1, worlds[1].Disposals);

        using var cancelled = host.PrepareReplay(1, Token);
        Assert.Throws<OperationCanceledException>(() => cancelled.TryPublish(new CancellationToken(true)));
        Assert.False(cancelled.TryPublish(Token));
        Assert.Equal(1, worlds[2].Disposals);

        using var recovered = host.PrepareReplay(1, Token);
        Assert.True(recovered.TryPublish(Token));
        Assert.False(host.IsFaulted);
        Assert.Equal(1, worlds[0].Disposals);

        host.Advance(H, Token);
        Assert.Equal(1, host.SharedPhysicsStepCount);
        RealtimeRosterTests.Near((float)H, host.GetBoneWorldMatrices(a.Id)[0].M41);

        host.Dispose();
        Assert.Equal(4, worlds.Count);
        Assert.All(worlds, world => Assert.Equal(1, world.Disposals));
        Assert.Empty(host.CleanupDiagnostics);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FixedGroupReplayRestoresHalfTickBeforeSecondContact(bool collide)
    {
        // Three unit masses, radius 8/32. A closes the first 3/32 gap in three ticks.
        // With contact enabled B travels another 3/32 before passing the impulse to C.
        var a = CreateNeutralActor(Guid.NewGuid(), "a", 0, 2, collide ? (ushort)(1 << 5) : (ushort)0, 1, 0, 7, false);
        var b = CreateNeutralActor(Guid.NewGuid(), "b", 19f / 32, 5, (1 << 2) | (1 << 6), 1, 0, 7, false);
        var c = CreateNeutralActor(Guid.NewGuid(), "c", 38f / 32, 6, 1 << 5, 1, 0, 7, false);
        var input = new[] { b, c, a };
        var worlds = new List<ReplayTraceWorld>();
        ReplayTraceWorld CreateWorld()
        {
            var world = new ReplayTraceWorld(ProjectPhysicsBackend.BepuMmd);
            worlds.Add(world);
            return world;
        }

        using var host = SharedReplaySession.CreateGroup(input, CreateWorld, Vector3.Zero, cancellationToken: Token);
        Array.Reverse(input); // The host must retain the original order through reconstruction.
        host.StabilizePhysicsAtCurrentFrame(1, Token);
        host.SetActorClock(a.Id, 0, 4, Token);
        host.ApplyImpulse(a.Id, 0, new(3.75f, 0, 0), default, Token);
        host.Advance(6.5 * H, Token);
        int cut = host.CommandCount;
        Assert.Equal(4, cut);
        Check(6, 1.625);
        var held = host.Frame;
        var heldC = held.Surface.Snapshot.GetVertex(b.Model.Vertices.Count).Position;
        Continue();

        using var ready = host.PrepareReplay(cut, Token);
        var live = host.Frame;
        Assert.Throws<InvalidOperationException>(() => host.SetPairedActorClock(b.Id, 1, cancellationToken: Token));
        Assert.Throws<InvalidOperationException>(() => host.SetActorLoop(c.Id, 0, 2, 1, cancellationToken: Token));
        Assert.Throws<OperationCanceledException>(() => host.Advance(H, new(true)));
        Assert.Same(live, host.Frame);
        Assert.Equal(cut + 2, host.CommandCount);
        Assert.True(ready.TryPublish(Token));
        Assert.False(ready.TryPublish(Token));
        Assert.Equal(cut, host.CommandCount);
        Check(6, 1.625);
        Continue();

        host.Dispose();
        Assert.Equal(2, worlds.Count);
        Assert.All(worlds, world =>
        {
            Assert.Equal(9, world.Ticks.Count);
            Assert.Equal([(2, world.Ticks[0][2], 3.75f)], world.Kicks);
            Assert.Equal(1, world.Disposals);
        });
        Assert.Equal(heldC, held.Surface.Snapshot.GetVertex(b.Model.Vertices.Count).Position);

        void Continue()
        {
            host.Advance(H / 2, Token);
            Check(7, 1.75);
            host.Advance(H, Token);
            Check(8, 2);
        }

        void Check(int ticks, double frame)
        {
            Assert.Equal(ticks + 1, host.SharedPhysicsStepCount);
            Assert.Equal(frame, host.CurrentFrame);
            Assert.Equal([b.Id, c.Id, a.Id], host.Actors.Select(actor => actor.ObjectId));
            Assert.Equal(4, host.Actors.Single(actor => actor.ObjectId == a.Id).LocalFrame);
            RealtimeRosterTests.Near((collide ? 3 : ticks) / 32d, host.GetBoneWorldMatrices(a.Id)[0].M41);
            RealtimeRosterTests.Near((collide ? 22 : 19) / 32d, host.GetBoneWorldMatrices(b.Id)[0].M41);
            double expectedC = (38 + (collide ? ticks - 6 : 0)) / 32d;
            RealtimeRosterTests.Near(expectedC, host.GetBoneWorldMatrices(c.Id)[0].M41);
            RealtimeRosterTests.Near(expectedC, host.Frame.Surface.Snapshot.GetVertex(b.Model.Vertices.Count).Position.X);
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd)]
    [InlineData(ProjectPhysicsBackend.Bullet)]
    public void FixedGroupReplayRetriesFourthActorsLoopImpulseOnlyInFreshWorld(ProjectPhysicsBackend backend)
    {
        var (a, b) = NeutralPair(false, Guid.NewGuid(), Guid.NewGuid(), false);
        var c = CreateNeutralActor(Guid.NewGuid(), "c", 2, 6, 0, 1, 0, 7, false);
        var d = CreateNeutralActor(Guid.NewGuid(), "d", 4, 7, 0, 1, 3, 7, false);
        var failed = new ReplayTraceWorld(backend);
        var fresh = new ReplayTraceWorld(backend);
        var worlds = new Queue<ReplayTraceWorld>([failed, fresh]);
        using var host = SharedReplaySession.CreateGroup([a, b, c, d], worlds.Dequeue, Vector3.Zero, cancellationToken: Token);
        host.SetActorLoop(d.Id, 6, 8, 4, cancellationToken: Token);
        host.Advance(H / 2, Token);
        var frame = host.Frame;
        var actors = host.Actors;
        var error = new InvalidOperationException("after impulse");
        failed.StepFailure = error;
        Assert.Same(error, Assert.Throws<InvalidOperationException>(() => host.Advance(H / 2, Token)));
        Assert.True(host.IsFaulted);
        Assert.Same(frame, host.Frame);
        Assert.Same(actors, host.Actors);
        Assert.Empty(failed.Ticks);
        Assert.Equal(2, host.CommandCount);
        Assert.Throws<InvalidOperationException>(() => host.Advance(H, Token));

        using var recovery = host.PrepareReplay(2, Token);
        Assert.True(recovery.TryPublish(Token));
        Assert.False(host.IsFaulted);
        Assert.Equal(1, failed.Disposals);
        Assert.Empty(fresh.Kicks);
        Assert.Equal(6.5, host.Actors.Single(actor => actor.ObjectId == d.Id).LocalFrame);
        host.Advance(H / 2, Token);
        Assert.Equal(1, host.SharedPhysicsStepCount);
        RealtimeRosterTests.Near(4 + 3 * H, host.GetBoneWorldMatrices(d.Id)[0].M41);
        host.Advance(H, Token);
        Assert.Equal(6, host.Actors.Single(actor => actor.ObjectId == d.Id).LocalFrame);
        RealtimeRosterTests.Near(4 + 6 * H, host.GetBoneWorldMatrices(d.Id)[0].M41);
        Assert.Equal(2, host.GetBoneWorldMatrices(c.Id)[0].M41);
        Assert.Equal([(1, fresh.Ticks[0][3], 3f)], fresh.Kicks);
        Assert.Equal([(1, failed.SlotsAtFailure[3], 3f)], failed.Kicks);
        host.Dispose();
        Assert.Equal(1, fresh.Disposals);
        Assert.Equal(6.5, actors.Single(actor => actor.ObjectId == d.Id).LocalFrame);
    }

    [Fact]
    public void FixedGroupRejectsInvalidMembersBeforeAllocatingWorld()
    {
        var (a, b) = NeutralPair(false, Guid.NewGuid(), Guid.NewGuid(), false);
        var cloth = a with { Id = Guid.NewGuid(), Model = BepuWorkflowFixture.Model(cloth: true) };
        ICharacterPhysicsMutableBackend Unexpected() => throw new InvalidOperationException("Allocated backend");
        Assert.Throws<ArgumentException>(() => SharedReplaySession.CreateGroup([a], Unexpected, Vector3.Zero, cancellationToken: Token));
        Assert.Throws<ArgumentException>(() => SharedReplaySession.CreateGroup([a, b, a], Unexpected, Vector3.Zero, cancellationToken: Token));
        Assert.Throws<ArgumentException>(() => SharedReplaySession.CreateGroup([a, b, cloth], Unexpected, Vector3.Zero, cancellationToken: Token));
        Assert.Throws<OperationCanceledException>(() =>
            SharedReplaySession.CreateGroup([a, b, cloth], Unexpected, Vector3.Zero, cancellationToken: new(true)));

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        IEnumerable<RealtimeRosterActor> CancelDuringEnumeration()
        {
            yield return a;
            stop.Cancel();
            yield return b;
            throw new InvalidOperationException("Read past cancellation");
        }
        var error = Assert.Throws<OperationCanceledException>(() =>
            SharedReplaySession.CreateGroup(CancelDuringEnumeration(), Unexpected, Vector3.Zero, cancellationToken: stop.Token));
        Assert.Equal(stop.Token, error.CancellationToken);
    }

    private enum InputMode
    {
        NeutralGroup,
        NeutralPairAutoSource,
        NeutralEnumerableExplicitSource,
        EditableCompat
    }

    private sealed record StepState(
        double CurrentFrame,
        double LocalFrameA,
        double LocalFrameB,
        long Steps,
        float Ax,
        float Bx,
        Vector3 VertexA,
        Vector3 VertexB,
        (int Step, int Slot, float X)[] Kicks,
        int[][] ParticipantsPerStep);

    private sealed record ParitySummary(
        StepState AfterLoop,
        StepState AtCut,
        StepState NextBeforeReplay,
        StepState AfterPublishCut,
        StepState NextAfterReplay,
        int TotalWorldsCreated);

    private static ParitySummary RunParitySequence(bool collide, InputMode mode)
    {
        var (aEditable, bEditable) = RealtimeRosterTests.Pair(collide);
        var (aNeutral, bNeutral) = NeutralPair(collide, aEditable.Item.Id, bEditable.Item.Id,
            prepareSource: mode == InputMode.NeutralEnumerableExplicitSource);

        var worlds = new List<ReplayTraceWorld>();
        ReplayTraceWorld CreateWorld()
        {
            var world = new ReplayTraceWorld(ProjectPhysicsBackend.BepuMmd);
            worlds.Add(world);
            return world;
        }

        using var host = mode switch
        {
            InputMode.NeutralGroup => SharedReplaySession.CreateGroup([aNeutral, bNeutral], CreateWorld, Vector3.Zero, 0, Token),
            InputMode.NeutralPairAutoSource => new SharedReplaySession(aNeutral, bNeutral, CreateWorld, Vector3.Zero, 0, Token),
            InputMode.NeutralEnumerableExplicitSource => new SharedReplaySession([aNeutral, bNeutral], CreateWorld, Vector3.Zero, 0, Token),
            _ => new SharedReplaySession([aEditable.Item, bEditable.Item], [aEditable.Motion, bEditable.Motion], CreateWorld, Vector3.Zero, 0, Token)
        };

        int active = 0;
        var idA = aEditable.Item.Id;
        var idB = bEditable.Item.Id;

        // 1) Warmup + carried half-step remainder (0.5H).
        host.StabilizePhysicsAtCurrentFrame(3, Token);
        host.Advance(0.5 * H, Token);
        Assert.Equal(3, host.SharedPhysicsStepCount);
        Assert.Equal(0.125, host.CurrentFrame);

        // 2) Loop A over [6, 8) at 4x while consuming carried half-step and retaining a new 0.5H remainder.
        host.SetActorLoop(idA, 6, 8, 4, 6, Token);
        host.Advance(2.0 * H, Token); // Total elapsed=2.5H -> 2 steps fired (Steps=5), 0.5H carried; A wraps 6 -> 8 -> 6.
        Assert.Equal(5, host.SharedPhysicsStepCount);
        Assert.Equal(0.625, host.CurrentFrame);
        Assert.Equal(6.0, host.Actors.Single(actor => actor.ObjectId == idA).LocalFrame);
        var afterLoop = CaptureStepState(host, aNeutral, bNeutral, worlds[active]);

        // 3) Replace loop with paired clocks (A paused, B at 4x from frame 5) + external impulse.
        host.SetActorClock(idA, 0, cancellationToken: Token);
        host.SetPairedActorClock(idB, 4, 5, Token);
        host.Advance(1.5 * H, Token); // Carried 0.5H + 1.5H = 2 full steps (Steps=7), B crosses frame 6 (-3 kick).
        Assert.Equal(7, host.SharedPhysicsStepCount);
        Assert.Equal(1.0, host.CurrentFrame);
        host.ApplyImpulse(idB, 0, new(1.25f, 0, 0), Vector3.Zero, Token);

        int cut = host.CommandCount;
        var cutFrame = host.Frame;
        var cutActors = host.Actors;
        var cutVertexA = cutFrame.Surface.Snapshot.GetVertex(0).Position;
        var atCut = CaptureStepState(host, aNeutral, bNeutral, worlds[active]);

        // 4) Observe the next actual solver step (including a half-step carry) on the live world.
        host.Advance(0.5 * H, Token); // Carried 0.5H, still 7 steps.
        Assert.Equal(7, host.SharedPhysicsStepCount);
        host.Advance(1.0 * H, Token); // Fires step 8 and carries 0.5H.
        Assert.Equal(8, host.SharedPhysicsStepCount);
        var nextBeforeReplay = CaptureStepState(host, aNeutral, bNeutral, worlds[active]);

        // 5) Separate plain Seek observation: Seek resets physics history and diverges from replay.
        using (var seeked = new SceneAnimationSession(
            [aEditable.Item, bEditable.Item],
            [aEditable.Motion, bEditable.Motion],
            _ => throw new InvalidOperationException("Unexpected independent physics allocation."),
            cancellationToken: Token,
            initialFrame: 0,
            sharedPhysicsFactory: () => ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.BepuMmd, Vector3.Zero, null),
            sharedWorldGravity: Vector3.Zero)
        {
            ContinueAfterMotionEnd = true,
            EnableSharedActorClocks = true
        })
        {
            seeked.SetActorClock(idA, 0, 6.0, Token);
            seeked.SetPairedActorClock(idB, 4, 6.5, Token);
            seeked.Seek(1, Token);
            Assert.Equal(0, seeked.SharedPhysicsStepCount);
            Assert.NotEqual(atCut.Ax, seeked.GetBoneWorldMatrices(idA)[0].M41);
        }

        // 6) Full-history replay to cut + publish + re-observe the next actual solver step.
        using var prepared = host.PrepareReplay(cut, Token);
        Assert.Equal(2, worlds.Count);
        Assert.Equal(0, worlds[0].Disposals);
        Assert.True(prepared.TryPublish(Token));
        Assert.False(prepared.TryPublish(Token));
        Assert.Equal(1, worlds[0].Disposals);
        active = 1;

        var afterPublishCut = CaptureStepState(host, aNeutral, bNeutral, worlds[active]);
        AssertSameStepState(atCut, afterPublishCut);

        host.Advance(0.5 * H, Token);
        host.Advance(1.0 * H, Token);
        var nextAfterReplay = CaptureStepState(host, aNeutral, bNeutral, worlds[active]);
        AssertSameStepState(nextBeforeReplay, nextAfterReplay);

        // Every solver tick must include both actors [0, 1].
        Assert.All(nextAfterReplay.ParticipantsPerStep, participants => Assert.Equal([0, 1], participants));

        host.Dispose();
        Assert.All(worlds, world => Assert.Equal(1, world.Disposals));
        Assert.Empty(host.CleanupDiagnostics);
        Assert.Equal(cutVertexA, cutFrame.Surface.Snapshot.GetVertex(0).Position);
        Assert.Equal(6.0, cutActors.Single(actor => actor.ObjectId == idA).LocalFrame);

        return new ParitySummary(afterLoop, atCut, nextBeforeReplay, afterPublishCut, nextAfterReplay, worlds.Count);
    }

    private static StepState CaptureStepState(
        SharedReplaySession host, RealtimeRosterActor actorA, RealtimeRosterActor actorB, ReplayTraceWorld world)
    {
        int vertexCountA = actorA.Model.Vertices.Count;
        float ax = host.GetBoneWorldMatrices(actorA.Id)[0].M41;
        float bx = host.GetBoneWorldMatrices(actorB.Id)[0].M41;
        var vertexA = host.Frame.Surface.Snapshot.GetVertex(0).Position;
        var vertexB = host.Frame.Surface.Snapshot.GetVertex(vertexCountA).Position;
        Assert.Equal(ax, vertexA.X);
        Assert.Equal(bx, vertexB.X);
        return new StepState(
            host.CurrentFrame,
            host.Actors.Single(actor => actor.ObjectId == actorA.Id).LocalFrame,
            host.Actors.Single(actor => actor.ObjectId == actorB.Id).LocalFrame,
            host.SharedPhysicsStepCount,
            ax,
            bx,
            vertexA,
            vertexB,
            world.Kicks.ToArray(),
            world.Ticks.ToArray());
    }

    private static void AssertSameTrajectory(ParitySummary expected, ParitySummary actual)
    {
        Assert.Equal(expected.TotalWorldsCreated, actual.TotalWorldsCreated);
        AssertSameStepState(expected.AfterLoop, actual.AfterLoop);
        AssertSameStepState(expected.AtCut, actual.AtCut);
        AssertSameStepState(expected.NextBeforeReplay, actual.NextBeforeReplay);
        AssertSameStepState(expected.AfterPublishCut, actual.AfterPublishCut);
        AssertSameStepState(expected.NextAfterReplay, actual.NextAfterReplay);
    }

    private static void AssertSameStepState(StepState expected, StepState actual)
    {
        Assert.Equal(expected.CurrentFrame, actual.CurrentFrame);
        Assert.Equal(expected.LocalFrameA, actual.LocalFrameA);
        Assert.Equal(expected.LocalFrameB, actual.LocalFrameB);
        Assert.Equal(expected.Steps, actual.Steps);
        RealtimeRosterTests.Near(expected.Ax, actual.Ax);
        RealtimeRosterTests.Near(expected.Bx, actual.Bx);
        Assert.Equal(expected.VertexA, actual.VertexA);
        Assert.Equal(expected.VertexB, actual.VertexB);
        Assert.Equal(expected.Kicks, actual.Kicks);
        Assert.Equal(expected.ParticipantsPerStep.Length, actual.ParticipantsPerStep.Length);
        for (int i = 0; i < expected.ParticipantsPerStep.Length; i++)
            Assert.Equal(expected.ParticipantsPerStep[i], actual.ParticipantsPerStep[i]);
    }

    private static (RealtimeRosterActor A, RealtimeRosterActor B) NeutralPair(
        bool collide, Guid idA, Guid idB, bool prepareSource)
    {
        const byte groupA = 2, groupB = 5;
        return (
            CreateNeutralActor(idA, "a", 0, groupA, collide ? (ushort)(1 << groupB) : (ushort)0, 2, 6, 7, prepareSource),
            CreateNeutralActor(idB, "b", 0.575f, groupB, 1 << groupA, 1, -3, 6, prepareSource)
        );
    }

    private static RealtimeRosterActor CreateNeutralActor(
        Guid id, string name, float x, byte group, ushort mask, float mass, float kick, uint key, bool prepareSource)
    {
        var source = BepuWorkflowFixture.Model();
        var model = new PmxModel
        {
            Header = source.Header, Name = name, EnglishName = "", Comment = "", EnglishComment = "",
            Faces = source.Faces, Materials = source.Materials, Textures = [], DisplayFrames = [], SoftBodies = [], Joints = [],
            Bones = [source.Bones[0]], Vertices = source.Vertices,
            Morphs = [new()
            {
                Name = "push", EnglishName = "", ControlPanel = 0, Type = PmxMorphType.Impulse,
                ImpulseOffsets = [new(0, false, new(kick, 0, 0), Vector3.Zero)]
            }],
            RigidBodies = [new()
            {
                Name = name, EnglishName = "", BoneIndex = 0, Group = group, CollisionGroup = mask,
                Shape = PmxRigidBodyShape.Sphere, ShapeSize = new(0.25f), Translation = default, Rotation = default,
                Mass = mass, TranslationDamping = 0, RotationDamping = 0, Repulsion = 1, Friction = 0,
                Operation = PmxRigidBodyOperation.Dynamic
            }]
        };
        var motion = new VmdMotion
        {
            BoneKeyframes = [new() { BoneName = "root", Frame = 30 }],
            MorphKeyframes =
            [
                new() { MorphName = "push", Frame = key - 1 },
                new() { MorphName = "push", Frame = key, Weight = 1 },
                new() { MorphName = "push", Frame = key + 1 }
            ]
        };
        OriginalFrameScene? prepared = prepareSource ? RealtimeRosterActor.PrepareRestSource(model) : null;
        return new RealtimeRosterActor(id, model, motion, source: prepared, position: new(x, 0, 0), name: name);
    }

    private sealed class ReplayTraceWorld(ProjectPhysicsBackend backend) : ICharacterPhysicsMutableBackend
    {
        private readonly ICharacterPhysicsMutableBackend inner =
            ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null);
        private readonly List<int> active = [];
        public List<int[]> Ticks { get; } = [];
        public List<(int Step, int Slot, float X)> Kicks { get; } = [];
        public int Disposals { get; private set; }
        public Exception? StepFailure { get; set; }
        public int[] SlotsAtFailure { get; private set; } = [];
        public string Name => inner.Name;
        public IReadOnlyList<string> Diagnostics => inner.Diagnostics;

        public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> poses)
        {
            active.Clear();
            inner.Initialize(definition, poses);
            for (int i = 0; i < definition.Bodies.Count; i++) active.Add(i);
        }

        public int AddBody(PhysicsBodyDefinition body, Matrix4x4 pose)
        {
            int slot = inner.AddBody(body, pose);
            active.Add(slot);
            return slot;
        }

        public void RemoveBody(int slot)
        {
            inner.RemoveBody(slot);
            active.Remove(slot);
        }

        public void ApplyImpulse(int slot, Vector3 linear, Vector3 angular)
        {
            inner.ApplyImpulse(slot, linear, angular);
            Kicks.Add((Ticks.Count + 1, slot, linear.X));
        }

        public void Step(float seconds)
        {
            if (StepFailure is { } error)
            {
                SlotsAtFailure = active.ToArray();
                StepFailure = null;
                throw error;
            }
            inner.Step(seconds);
            Ticks.Add(active.ToArray());
        }

        public void Dispose()
        {
            Disposals++;
            inner.Dispose();
        }

        public void SetGravity(Vector3 gravity) => inner.SetGravity(gravity);
        public void SetBodyKinematic(int slot, bool kinematic) => inner.SetBodyKinematic(slot, kinematic);
        public void SetKinematicTarget(int slot, Matrix4x4 pose, float seconds) => inner.SetKinematicTarget(slot, pose, seconds);
        public Matrix4x4 GetBodyWorldTransform(int slot) => inner.GetBodyWorldTransform(slot);
        public void ResetBody(int slot, Matrix4x4 pose) => inner.ResetBody(slot, pose);
        public int AddJoint(PhysicsJointDefinition joint, Matrix4x4 a, Matrix4x4 b) => inner.AddJoint(joint, a, b);
        public void RemoveJoint(int slot) => inner.RemoveJoint(slot);
    }
}
