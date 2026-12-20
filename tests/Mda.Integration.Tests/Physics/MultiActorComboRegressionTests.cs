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
using Yukiori.Physics.Bepu;
using Yukiori.Physics.Bullet;
using Yukiori.Physics.Runtime;
using Xunit;
using static Mda.Integration.Tests.RealtimeMotionBoundaryTests;

namespace Mda.Integration.Tests;

public sealed class MultiActorComboRegressionTests
{
    private const double Tick = 1d / 120;
    private const double HalfTick = 1d / 240;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    public void OutsideParentCoupledClothSeekRestartsAtRestWhileFailedSeekAndClockGuardsPreserveHalfTick(
        ProjectPhysicsBackend backend, bool attached)
    {
        // Actor order deliberately places cloth (child) before driver (parent).
        // Start at 0.75, step by 1/240s; driver's +6 impulse at frame 1 yields v = 3 u/s (0.025 per 1/120s tick).
        const float travel = 3f / 120;
        var worlds = new List<ObservedCoupledWorld>();
        using var scene = OpenOutsideParentCoupledScene(backend, attached, .75, worlds,
            ("active", true), ("degraded", false), ("recovered", true));
        var clothId = scene.Actors[0].ObjectId;
        var driverId = scene.Actors[1].ObjectId;
        int clothVertexCount = PinnedClothModel().Vertices.Count;

        // Advance 5 half-ticks: frame 0.75 -> 1.375, 2 solved ticks + 1 carried half-tick remainder.
        for (int half = 1; half <= 5; half++)
        {
            scene.Advance(HalfTick, Token);
            AssertCoupledPinStep(scene, clothId, driverId, clothVertexCount, attached, .75 + half / 8d, half / 2, travel);
        }

        var heldFrame = scene.Frame;
        var heldActors = scene.Actors;
        var heldVertices = heldFrame.Surface.Snapshot.Vertices.ToArray();
        var heldDriverBones = scene.GetBoneWorldMatrices(driverId).ToArray();
        var heldClothBones = scene.GetBoneWorldMatrices(clothId).ToArray();
        var activeWorld = Assert.Single(worlds);

        void AssertPreserved()
        {
            Assert.False(scene.IsFaulted);
            Assert.Null(scene.FaultCause);
            Assert.Same(heldFrame, scene.Frame);
            Assert.Same(heldActors, scene.Actors);
            Assert.Equal(heldVertices, scene.Frame.Surface.Snapshot.Vertices.ToArray());
            Assert.Equal(heldDriverBones, scene.GetBoneWorldMatrices(driverId).ToArray());
            Assert.Equal(heldClothBones, scene.GetBoneWorldMatrices(clothId).ToArray());
            Assert.Equal(1.375, scene.CurrentFrame);
            Assert.Equal(2, scene.SharedPhysicsStepCount);
            Assert.Equal(2, activeWorld.Solved);
            Assert.Equal(0, activeWorld.Disposals);
            activeWorld.Inner.ValidateJointPullSupport();
        }

        // Unsupported combo: actor clocks and loops must be rejected without touching the world or half-tick.
        Assert.Throws<InvalidOperationException>(() => scene.SetActorClock(driverId, 0, cancellationToken: Token));
        AssertPreserved();
        Assert.Throws<InvalidOperationException>(() => scene.SetActorClock(clothId, .5, cancellationToken: Token));
        AssertPreserved();
        Assert.Throws<InvalidOperationException>(() => scene.SetActorLoop(driverId, 0, 1, 1, cancellationToken: Token));
        AssertPreserved();
        Assert.Throws<InvalidOperationException>(() => scene.SetPairedActorClock(clothId, 1, cancellationToken: Token));
        AssertPreserved();

        // Failed ordinary Seek #1: pre-canceled token allocates no candidate world.
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var canceledError = Assert.Throws<OperationCanceledException>(() => scene.Seek(1, canceled.Token));
        Assert.Equal(canceled.Token, canceledError.CancellationToken);
        Assert.Single(worlds);
        AssertPreserved();

        // Failed ordinary Seek #2: degraded backend without coupled soft bodies is rejected and disposed once.
        Assert.Throws<NotSupportedException>(() => scene.Seek(1, Token));
        Assert.Equal(2, worlds.Count);
        Assert.False(worlds[1].SupportsCoupledSoftBodies);
        Assert.Equal(1, worlds[1].Disposals);
        Assert.Equal(0, worlds[1].Solved);
        Assert.Throws<ObjectDisposedException>(worlds[1].Inner.ValidateJointPullSupport);
        AssertPreserved();

        // 6th half-tick consumes the carried remainder and completes step 3 on the preserved world.
        scene.Advance(HalfTick, Token);
        AssertCoupledPinStep(scene, clothId, driverId, clothVertexCount, attached, 1.5, 3, travel);
        var movingFrame = scene.Frame;
        var movingVertices = movingFrame.Surface.Snapshot.Vertices.ToArray();
        var movingDriverX = scene.GetBoneWorldMatrices(driverId)[0].M41;
        var movingClothPinX = movingVertices[6].Position.X;

        // Committed ordinary Seek(1): cold-restarts physics at frame 1, clears momentum and half-tick remainder.
        var resetFrame = scene.Seek(1, Token);
        Assert.Same(resetFrame, scene.Frame);
        Assert.NotSame(movingFrame, resetFrame);
        Assert.Equal(3, worlds.Count);
        Assert.Equal(1, activeWorld.Disposals);
        Assert.Throws<ObjectDisposedException>(activeWorld.Inner.ValidateJointPullSupport);
        Assert.Equal(0, worlds[2].Disposals);

        // Compare every half-tick from 1.0 -> 1.5 against an independent cold-start session at frame 1.
        var coldWorlds = new List<ObservedCoupledWorld>();
        using var cold = OpenOutsideParentCoupledScene(backend, attached, 1, coldWorlds, ("cold", true));
        var coldClothId = cold.Actors[0].ObjectId;
        var coldDriverId = cold.Actors[1].ObjectId;
        for (int half = 0; half <= 4; half++)
        {
            if (half > 0)
            {
                scene.Advance(HalfTick, Token);
                cold.Advance(HalfTick, Token);
            }
            double target = 1 + half / 8d;
            long expectedSteps = half / 2;
            Assert.Equal(target, scene.CurrentFrame);
            Assert.Equal(expectedSteps, scene.SharedPhysicsStepCount);
            Assert.Equal(cold.GetBoneWorldMatrices(coldDriverId).ToArray(), scene.GetBoneWorldMatrices(driverId).ToArray());
            Assert.Equal(cold.GetBoneWorldMatrices(coldClothId).ToArray(), scene.GetBoneWorldMatrices(clothId).ToArray());
            Assert.Equal(cold.Frame.Surface.Snapshot.Vertices.ToArray(), scene.Frame.Surface.Snapshot.Vertices.ToArray());
            AssertNear(0, scene.GetBoneWorldMatrices(driverId)[0].M41);
            AssertNear(0, scene.Frame.Surface.Snapshot.GetVertex(6).Position.X);
        }

        // Strict semantic boundary at the identical scene frame 1.5: ordinary Seek diverges from continuous history.
        Assert.Equal(1.5, scene.CurrentFrame);
        Assert.Equal(2, scene.SharedPhysicsStepCount);
        Assert.True(movingDriverX - scene.GetBoneWorldMatrices(driverId)[0].M41 > .07f);
        if (attached)
            Assert.True(movingClothPinX - scene.Frame.Surface.Snapshot.GetVertex(6).Position.X > .049f);
        else
            AssertNear(0, movingClothPinX);

        cold.Dispose();
        scene.Dispose();
        scene.Dispose();
        Assert.Empty(scene.CleanupDiagnostics);
        Assert.All(worlds, w => Assert.Equal(1, w.Disposals));
        Assert.All(coldWorlds, w => Assert.Equal(1, w.Disposals));
        Assert.Equal(heldVertices, heldFrame.Surface.Snapshot.Vertices.ToArray());
        Assert.Equal(movingVertices, movingFrame.Surface.Snapshot.Vertices.ToArray());
        Assert.Equal(1.375, heldActors.Single(a => a.ObjectId == clothId).LocalFrame);
        Assert.Equal(1, heldActors.Single(a => a.ObjectId == driverId).LocalFrame);
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    public void PlainSeekWithActiveActorLoopRestartsPhysicsAndDivergesFromFullHistoryReplay(
        ProjectPhysicsBackend backend, bool collide)
    {
        // Actor A (mass 2, radius 0.25 at X=0) loops push ramp [0.25, 1.0) starting at local 0.75.
        // Actor B (mass 1, radius 0.25 at X=0.5625, surface gap 0.0625) starts at rest.
        const float spacing = .5625f;
        var (layout, aId, bId, motions) = BuildLoopCollisionPair(collide, spacing);

        SceneAnimationSession OpenSession(out ObservedWorld world)
        {
            world = new ObservedWorld(ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null));
            var observed = world;
            return new SceneAnimationSession(layout.Objects, motions, _ => throw new InvalidOperationException(),
                sharedPhysicsFactory: () => observed, sharedWorldGravity: Vector3.Zero, cancellationToken: Token)
                { ContinueAfterMotionEnd = true, EnableSharedActorClocks = true };
        }

        using var continuous = OpenSession(out var continuousWorld);
        using var seeked = OpenSession(out var seekedWorld);

        continuous.SetActorLoop(aId, .25, 1, 1, .75, Token);
        seeked.SetActorLoop(aId, .25, 1, 1, .75, Token);

        // Carry a half-tick at frame 0.125 and verify SetOutsideParent is rejected while a loop is active.
        continuous.Advance(HalfTick, Token);
        seeked.Advance(HalfTick, Token);
        var heldFrame = continuous.Frame;
        var heldActors = continuous.Actors;
        Assert.Throws<InvalidOperationException>(() =>
            continuous.SetOutsideParent(bId, 0, aId, 0, keepWorld: false, offset: Matrix4x4.Identity, token: Token));
        Assert.False(continuous.IsFaulted);
        Assert.Same(heldFrame, continuous.Frame);
        Assert.Same(heldActors, continuous.Actors);
        Assert.Equal(.125, continuous.CurrentFrame);
        Assert.Equal(.875, continuous.Actors.Single(a => a.ObjectId == aId).LocalFrame);
        Assert.Equal(0, continuous.SharedPhysicsStepCount);
        Assert.Empty(continuous.OutsideParents);

        // Finish step 1 (frame 0.25) and advance 3 more ticks to frame 1.0 (4 steps total).
        continuous.Advance(HalfTick, Token);
        seeked.Advance(HalfTick, Token);
        for (int i = 0; i < 3; i++)
        {
            continuous.Advance(Tick, Token);
            seeked.Advance(Tick, Token);
        }
        Assert.Equal(4, continuous.SharedPhysicsStepCount);
        Assert.Equal(continuous.GetBoneWorldMatrices(aId)[0], seeked.GetBoneWorldMatrices(aId)[0]);
        Assert.Equal(continuous.GetBoneWorldMatrices(bId)[0], seeked.GetBoneWorldMatrices(bId)[0]);

        var beforeSeekFrame = seeked.Frame;
        var beforeSeekB = seeked.GetBoneWorldMatrices(bId)[0].M41;

        // Continuous path advances 2 more ticks to frame 1.5 (steps 5 & 6).
        continuous.Advance(Tick, Token);
        continuous.Advance(Tick, Token);

        // Ordinary Seek path cold-restarts at frame 1, evaluates latest loop anchor (local 0.25), then advances to 1.5.
        var afterSeek = seeked.Seek(1, Token);
        Assert.NotSame(beforeSeekFrame, afterSeek);
        Assert.Equal(1, seeked.CurrentFrame);
        Assert.Equal(.25, seeked.Actors.Single(a => a.ObjectId == aId).LocalFrame);
        Assert.Equal(1, seeked.Actors.Single(a => a.ObjectId == bId).LocalFrame);
        Assert.Equal(0, seeked.SharedPhysicsStepCount);
        AssertNear(0, seeked.GetBoneWorldMatrices(aId)[0].M41);
        AssertNear(spacing, seeked.GetBoneWorldMatrices(bId)[0].M41);

        seeked.Advance(Tick, Token);
        seeked.Advance(Tick, Token);

        // Same scene frame 1.5, same active loop local frame 0.75, strictly different physics history.
        Assert.Equal(1.5, continuous.CurrentFrame);
        Assert.Equal(1.5, seeked.CurrentFrame);
        Assert.Equal(.75, continuous.Actors.Single(a => a.ObjectId == aId).LocalFrame);
        Assert.Equal(.75, seeked.Actors.Single(a => a.ObjectId == aId).LocalFrame);
        Assert.Equal(6, continuous.SharedPhysicsStepCount);
        Assert.Equal(2, seeked.SharedPhysicsStepCount);

        // Analytic check for seeked path (2 steps from rest: impulses 3.0 and 4.5 on mass 2 -> dx = (1.5 + 3.75)/120 = 0.04375 < 0.0625).
        float seekedAx = seeked.GetBoneWorldMatrices(aId)[0].M41;
        float seekedBx = seeked.GetBoneWorldMatrices(bId)[0].M41;
        AssertNear(5.25f / 120f, seekedAx, 1e-4f);
        AssertNear(spacing, seekedBx, 1e-5f);

        float contAx = continuous.GetBoneWorldMatrices(aId)[0].M41;
        float contBx = continuous.GetBoneWorldMatrices(bId)[0].M41;
        Assert.True(contAx > seekedAx + .05f);
        if (collide)
        {
            Assert.True(contBx > spacing + .04f);
            Assert.True(contBx > seekedBx + .04f);
        }
        else
        {
            AssertNear(spacing, contBx, 1e-5f);
            // Without collision, A advances freely: v after steps 1..6 = (1.5, 4.5, 9, 10.5, 13.5, 18)/2 -> sum = 28.5/120 = 0.2375.
            AssertNear(28.5f / 120f, contAx, 1e-4f);
        }

        continuous.Dispose();
        seeked.Dispose();
        Assert.Equal(1, continuousWorld.DisposeCount);
        Assert.Equal(1, seekedWorld.DisposeCount);
        Assert.Equal(beforeSeekB, beforeSeekFrame.Surface.Snapshot.GetVertex(3).Position.X);
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, true, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, false, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, false, true)]
    public void SharedReplaySessionRejectsSoftBodyActorsBeforeAllocatingBackend(
        ProjectPhysicsBackend backend, bool softFirst, bool enumerableCtor)
    {
        var rigidModel = FreeBall();
        var softModel = PinnedClothModel();
        var rigidActor = new RealtimeRosterActor(Guid.NewGuid(), rigidModel,
            new VmdMotion { BoneKeyframes = [new() { BoneName = "root", Frame = 4 }] }, source: Rest(rigidModel), name: "rigid");
        var softActor = new RealtimeRosterActor(Guid.NewGuid(), softModel,
            new VmdMotion { BoneKeyframes = [new() { BoneName = "root", Frame = 4 }] }, source: Rest(softModel), name: "cloth");
        var first = softFirst ? softActor : rigidActor;
        var second = softFirst ? rigidActor : softActor;

        int allocations = 0;
        ICharacterPhysicsMutableBackend Factory()
        {
            allocations++;
            return ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null, coupledSoftBodies: true);
        }

        if (enumerableCtor)
            Assert.Throws<ArgumentException>(() => new SharedReplaySession([first, second], Factory, Vector3.Zero, cancellationToken: Token));
        else
            Assert.Throws<ArgumentException>(() => new SharedReplaySession(first, second, Factory, Vector3.Zero, cancellationToken: Token));

        Assert.Equal(0, allocations);
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    public void SharedReplaySessionLoopAndImpulseCollisionRollbackMatchesControlAndDivergesFromSeek(
        ProjectPhysicsBackend backend, bool collide)
    {
        const float spacing = .5625f;
        var (aActor, bActor) = BuildNeutralCollisionActors(collide, spacing);
        var aId = aActor.Id;
        var bId = bActor.Id;
        var worlds = new List<ObservedWorld>();
        ObservedWorld CreateWorld()
        {
            var world = new ObservedWorld(ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null));
            worlds.Add(world);
            return world;
        }

        using var replay = new SharedReplaySession(aActor, bActor, CreateWorld, Vector3.Zero, cancellationToken: Token);

        // Prefix: Stabilize(1), half-tick carry, loop on A, explicit world impulse +6 on A (mass 2 -> v=3), finish step 2.
        replay.StabilizePhysicsAtCurrentFrame(1, Token);
        replay.Advance(HalfTick, Token);
        replay.SetActorLoop(aId, .25, .75, 1, .5, Token);
        replay.ApplyImpulse(aId, 0, new Vector3(6, 0, 0), Vector3.Zero, Token);
        replay.Advance(HalfTick, Token);
        int cut = replay.CommandCount; // 5 commands, frame 0.25, 2 steps (1 stabilize + 1 impulse-driven step)
        Assert.Equal(5, cut);
        Assert.Equal(.25, replay.CurrentFrame);
        Assert.Equal(.625, replay.Actors.Single(a => a.ObjectId == aId).LocalFrame);
        Assert.Equal(2, replay.SharedPhysicsStepCount);

        // Branch 1: keep loop active and advance 3 ticks (steps 3, 4, 5) through elastic impact.
        replay.Advance(Tick, Token);
        replay.Advance(Tick, Token);
        replay.Advance(Tick, Token);
        Assert.Equal(8, replay.CommandCount);
        Assert.Equal(1, replay.CurrentFrame);
        Assert.Equal(5, replay.SharedPhysicsStepCount);
        float branch1Ax = replay.GetBoneWorldMatrices(aId)[0].M41;
        float branch1Bx = replay.GetBoneWorldMatrices(bId)[0].M41;
        // Total impulse is +6 on mass 2; over 4 post-impulse ticks total center-of-mass momentum sum 2*xA + (xB - spacing) = 6 * 4 / 120 = 0.2.
        AssertNear(6f * 4f / 120f, 2f * branch1Ax + (branch1Bx - spacing), 1e-4f);
        if (collide) Assert.True(branch1Bx > spacing + .03f);
        else AssertNear(spacing, branch1Bx, 1e-5f);

        var branch1Frame = replay.Frame;
        var branch1Actors = replay.Actors;
        var branch1Vertices = branch1Frame.Surface.Snapshot.Vertices.ToArray();

        using var staleBranch1 = replay.PrepareReplay(8, Token);
        using var rollback = replay.PrepareReplay(cut, Token);
        Assert.Equal(1, worlds[1].DisposeCount);
        Assert.Same(branch1Frame, replay.Frame);

        // Publish rollback to cut (world[0] retired, world[2] active).
        Assert.True(rollback.TryPublish(Token));
        Assert.False(rollback.TryPublish(Token));
        Assert.Equal(1, worlds[0].DisposeCount);
        Assert.Equal(cut, replay.CommandCount);
        Assert.Equal(.25, replay.CurrentFrame);
        Assert.Equal(2, replay.SharedPhysicsStepCount);

        // Branch 2: replace loop with clamped clock on A, add paired clock pausing B, advance 1 tick to frame 0.5 (same CommandCount 8!).
        replay.SetActorClock(aId, 2, .5, Token);
        replay.SetPairedActorClock(bId, 0, cancellationToken: Token);
        replay.Advance(Tick, Token);
        Assert.Equal(8, replay.CommandCount);
        Assert.Equal(.5, replay.CurrentFrame);
        Assert.Equal(1, replay.Actors.Single(a => a.ObjectId == aId).LocalFrame);
        Assert.Equal(.25, replay.Actors.Single(a => a.ObjectId == bId).LocalFrame);
        Assert.Equal(3, replay.SharedPhysicsStepCount);

        // Stale Branch 1 handle of the exact same CommandCount=8 must be rejected.
        Assert.False(staleBranch1.TryPublish(Token));

        // Advance 2 more ticks on Branch 2 to reach frame 1.0 (step 5, through collision).
        replay.Advance(Tick, Token);
        replay.Advance(Tick, Token);
        Assert.Equal(1, replay.CurrentFrame);
        Assert.Equal(5, replay.SharedPhysicsStepCount);
        float branch2Ax = replay.GetBoneWorldMatrices(aId)[0].M41;
        float branch2Bx = replay.GetBoneWorldMatrices(bId)[0].M41;
        AssertNear(6f * 4f / 120f, 2f * branch2Ax + (branch2Bx - spacing), 1e-4f);
        if (collide) Assert.True(branch2Bx > spacing + .03f);
        else AssertNear(spacing, branch2Bx, 1e-5f);

        // Verify Branch 2 matches a fresh independent SharedReplaySession executing the exact truncated history.
        using (var control = new SharedReplaySession(aActor, bActor,
            () => ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null), Vector3.Zero, cancellationToken: Token))
        {
            control.StabilizePhysicsAtCurrentFrame(1, Token);
            control.Advance(HalfTick, Token);
            control.SetActorLoop(aId, .25, .75, 1, .5, Token);
            control.ApplyImpulse(aId, 0, new Vector3(6, 0, 0), Vector3.Zero, Token);
            control.Advance(HalfTick, Token);
            control.SetActorClock(aId, 2, .5, Token);
            control.SetPairedActorClock(bId, 0, cancellationToken: Token);
            control.Advance(Tick, Token);
            control.Advance(Tick, Token);
            control.Advance(Tick, Token);
            Assert.Equal(control.GetBoneWorldMatrices(aId).ToArray(), replay.GetBoneWorldMatrices(aId).ToArray());
            Assert.Equal(control.GetBoneWorldMatrices(bId).ToArray(), replay.GetBoneWorldMatrices(bId).ToArray());
        }

        // Contrast against ordinary Seek(1) on a direct SceneAnimationSession with the same final clocks:
        // ordinary Seek has zero prior impulse momentum and zero collision displacement.
        var layout = new SceneCompositionEditor();
        var editA = layout.Add(aActor.Name, aActor.Name + ".pmx", ModelRole.Character, aActor.Source!);
        var editB = layout.Add(bActor.Name, bActor.Name + ".pmx", ModelRole.Character, bActor.Source!);
        layout.SetTransform(editB.Id, bActor.Position, bActor.Rotation, bActor.Scale);
        using (var directSeek = new SceneAnimationSession(layout.Objects,
            [new(editA.Id, aActor.Model, aActor.Motion), new(editB.Id, bActor.Model, bActor.Motion)],
            _ => throw new InvalidOperationException(),
            sharedPhysicsFactory: () => ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null),
            sharedWorldGravity: Vector3.Zero, cancellationToken: Token)
            { ContinueAfterMotionEnd = true, EnableSharedActorClocks = true })
        {
            directSeek.SetActorClock(editA.Id, 2, .5, Token);
            directSeek.SetPairedActorClock(editB.Id, 0, .25, Token);
            directSeek.Seek(1, Token);
            Assert.Equal(0, directSeek.SharedPhysicsStepCount);
            AssertNear(0, directSeek.GetBoneWorldMatrices(editA.Id)[0].M41);
            AssertNear(spacing, directSeek.GetBoneWorldMatrices(editB.Id)[0].M41);
            Assert.True(branch2Ax - directSeek.GetBoneWorldMatrices(editA.Id)[0].M41 > .07f);
            if (collide) Assert.True(branch2Bx - directSeek.GetBoneWorldMatrices(editB.Id)[0].M41 > .03f);
        }

        replay.Dispose();
        Assert.All(worlds, w => Assert.Equal(1, w.DisposeCount));
        Assert.Empty(replay.CleanupDiagnostics);
        Assert.Equal(branch1Vertices, branch1Frame.Surface.Snapshot.Vertices.ToArray());
        Assert.Equal(.375, branch1Actors.Single(a => a.ObjectId == aId).LocalFrame);
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    public void CallerMaintainedFullHistoryReplayReproducesOutsideParentCoupledClothAndDivergesFromSeek(
        ProjectPhysicsBackend backend, bool attached)
    {
        // Caller-maintained operation log on an outside-parent + coupled soft-body scene:
        // Stabilize(1), then 6 half-ticks (0.75 -> 1.5, 4 total solver ticks including stabilize).
        const float travel = 3f / 120;
        var originalWorlds = new List<ObservedCoupledWorld>();
        using var original = OpenOutsideParentCoupledScene(backend, attached, .75, originalWorlds, ("original", true));
        var clothId = original.Actors[0].ObjectId;
        var driverId = original.Actors[1].ObjectId;

        var log = new List<Action<SceneAnimationSession>>
        {
            s => s.StabilizePhysicsAtCurrentFrame(1, Token),
            s => s.Advance(HalfTick, Token),
            s => s.Advance(HalfTick, Token),
            s => s.Advance(HalfTick, Token),
            s => s.Advance(HalfTick, Token),
            s => s.Advance(HalfTick, Token),
            s => s.Advance(HalfTick, Token),
        };

        // Run live session through mid-point (index 4: frame 1.25 + half-tick at index 5: frame 1.375) and end (frame 1.5).
        SceneVertex[]? liveMidVertices = null;
        Matrix4x4[]? liveMidClothBones = null;
        for (int i = 0; i < log.Count; i++)
        {
            log[i](original);
            if (i == 5)
            {
                liveMidVertices = original.Frame.Surface.Snapshot.Vertices.ToArray();
                liveMidClothBones = original.GetBoneWorldMatrices(clothId).ToArray();
            }
        }
        var liveEndVertices = original.Frame.Surface.Snapshot.Vertices.ToArray();
        var liveEndDriverBones = original.GetBoneWorldMatrices(driverId).ToArray();
        var liveEndClothBones = original.GetBoneWorldMatrices(clothId).ToArray();
        Assert.Equal(1.5, original.CurrentFrame);
        Assert.Equal(4, original.SharedPhysicsStepCount); // 1 stabilize + 3 advance steps

        // Replay the exact recorded history from scratch on a fresh world.
        var replayWorlds = new List<ObservedCoupledWorld>();
        using var replayed = OpenOutsideParentCoupledScene(backend, attached, .75, replayWorlds, ("replay", true));
        var replayClothId = replayed.Actors[0].ObjectId;
        var replayDriverId = replayed.Actors[1].ObjectId;
        for (int i = 0; i < log.Count; i++)
        {
            log[i](replayed);
            if (i == 5)
            {
                Assert.Equal(1.375, replayed.CurrentFrame);
                Assert.Equal(3, replayed.SharedPhysicsStepCount);
                Assert.Equal(liveMidVertices, replayed.Frame.Surface.Snapshot.Vertices.ToArray());
                Assert.Equal(liveMidClothBones, replayed.GetBoneWorldMatrices(replayClothId).ToArray());
            }
        }
        Assert.Equal(1.5, replayed.CurrentFrame);
        Assert.Equal(4, replayed.SharedPhysicsStepCount);
        Assert.Equal(liveEndDriverBones, replayed.GetBoneWorldMatrices(replayDriverId).ToArray());
        Assert.Equal(liveEndClothBones, replayed.GetBoneWorldMatrices(replayClothId).ToArray());
        Assert.Equal(liveEndVertices, replayed.Frame.Surface.Snapshot.Vertices.ToArray());
        AssertNear(3 * travel, liveEndDriverBones[0].M41);
        AssertNear(attached ? 2 * travel : 0, liveEndVertices[6].Position.X);

        // Contrast against ordinary Seek(1) + 4 half-ticks to the exact same scene frame 1.5.
        original.Seek(1, Token);
        for (int half = 0; half < 4; half++) original.Advance(HalfTick, Token);
        Assert.Equal(1.5, original.CurrentFrame);
        Assert.Equal(2, original.SharedPhysicsStepCount);
        AssertNear(0, original.GetBoneWorldMatrices(driverId)[0].M41);
        AssertNear(0, original.Frame.Surface.Snapshot.GetVertex(6).Position.X);
        Assert.NotEqual(liveEndDriverBones[0].M41, original.GetBoneWorldMatrices(driverId)[0].M41);
        if (attached)
            Assert.NotEqual(liveEndVertices[6].Position.X, original.Frame.Surface.Snapshot.GetVertex(6).Position.X);

        replayed.Dispose();
        original.Dispose();
        Assert.All(replayWorlds, w => Assert.Equal(1, w.Disposals));
        Assert.All(originalWorlds, w => Assert.Equal(1, w.Disposals));
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true, true)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false, true)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, true, false)]
    public void CoupledFrozenClothReprojectsWithMovingOutsideParentCollidesAndResetsOnSeek(
        ProjectPhysicsBackend backend, bool collide, bool attached)
    {
        // Editor mode (ContinueAfterMotionEnd = false):
        // - parent moves X: 0 (frame 0) -> -20 (frame 2), holds through frame 20 (non-physical).
        // - cloth (Duration = 1) starts at X = 20, Y = 2; after frame 1 it freezes and reprojects with parent to X = 0.
        // - ball (Duration = 20, dynamic sphere radius 0.5 at (0, 3, 0), g = -9.8) falls onto the reprojected frozen cloth.
        var parentModel = StaticRootModel();
        var clothModel = FrozenSurfaceClothModel(collide ? ushort.MaxValue : (ushort)0);
        var ballModel = FallingBallModel(collide ? ushort.MaxValue : (ushort)0);

        var layout = new SceneCompositionEditor();
        var parentObj = layout.Add("parent", "parent.pmx", ModelRole.Character, Rest(parentModel));
        var clothObj = layout.Add("cloth", "cloth.pmx", ModelRole.Character, Rest(clothModel));
        var ballObj = layout.Add("ball", "ball.pmx", ModelRole.Character, Rest(ballModel));

        var parentMotion = new VmdMotion
        {
            BoneKeyframes =
            [
                new() { BoneName = "root", Frame = 0, Translation = Vector3.Zero },
                new() { BoneName = "root", Frame = 2, Translation = new Vector3(-20, 0, 0) },
                new() { BoneName = "root", Frame = 20, Translation = new Vector3(-20, 0, 0) }
            ]
        };
        var clothMotion = new VmdMotion { BoneKeyframes = [new() { BoneName = "root", Frame = 1 }] };
        var ballMotion = new VmdMotion { BoneKeyframes = [new() { BoneName = "root", Frame = 20 }] };

        var worlds = new List<ObservedCoupledWorld>();
        var gravity = new Vector3(0, -9.8f, 0);
        using var scene = new SceneAnimationSession(
            layout.Objects,
            [
                new(parentObj.Id, parentModel, parentMotion, PhysicsEnabled: false),
                new(clothObj.Id, clothModel, clothMotion, PhysicsEnabled: true),
                new(ballObj.Id, ballModel, ballMotion, PhysicsEnabled: true)
            ],
            _ => throw new InvalidOperationException(),
            outsideParents: attached ? [new(clothObj.Id, 0, parentObj.Id, 0, Matrix4x4.Identity)] : [],
            sharedPhysicsFactory: () =>
            {
                var w = new ObservedCoupledWorld("frozen-" + worlds.Count, backend, coupled: true, gravity);
                worlds.Add(w);
                return w;
            },
            sharedWorldGravity: gravity,
            coupledSoftBodies: true,
            cancellationToken: Token);

        // Advance 15 frames (0.5s, 60 ticks): cloth freezes at frame 1, reprojects to X=0 by frame 2, ball hits by frame ~10.
        for (int f = 0; f < 15; f++) scene.Advance(1d / 30, Token);

        Assert.Equal(15, scene.CurrentFrame);
        Assert.Equal(1, scene.Actors.Single(a => a.ObjectId == clothObj.Id).LocalFrame);
        Assert.Equal(60, scene.SharedPhysicsStepCount);

        var collidedFrame = scene.Frame;
        var collidedVertices = collidedFrame.Surface.Snapshot.Vertices.ToArray();
        int clothOffset = parentModel.Vertices.Count;
        // Cloth node 0 started at (20, 2, 0). When attached, parent's X=-20 reprojects it to X=0; unattached stays at X=20.
        float clothVertex0X = collidedVertices[clothOffset].Position.X;
        AssertNear(attached ? 0f : 20f, clothVertex0X, 1e-3f);
        for (int i = 0; i < clothModel.Vertices.Count; i++)
        {
            var n = collidedVertices[clothOffset + i].Normal;
            Assert.True(float.IsFinite(n.X) && float.IsFinite(n.Y) && float.IsFinite(n.Z));
        }

        // Analytic free-fall over t = 0.5s with g = -9.8: y = 3 - 0.5 * 9.8 * 0.25 = 1.775 (ball starts at 3, bone offset 0).
        // Ball bone root translation Y is the delta from rest (rest sphere center is (0, 3, 0), bone is at origin).
        float ballCenterY = 3f + scene.GetBoneWorldMatrices(ballObj.Id)[0].M42;
        if (attached && collide)
        {
            // Reprojected frozen cloth at Y~2 intercepts the radius-0.5 sphere well above free-fall Y=1.775.
            Assert.True(ballCenterY > 2.0f, $"Expected {backend} reprojected frozen cloth to catch falling ball; got Y={ballCenterY}.");
        }
        else
        {
            AssertInRange(ballCenterY, 1.70f, 1.85f);
        }

        // Ordinary Seek(0) cold-restarts world, restoring ball to Y=3 and cloth to X=20.
        var resetFrame = scene.Seek(0, Token);
        Assert.NotSame(collidedFrame, resetFrame);
        Assert.Equal(2, worlds.Count);
        Assert.Equal(1, worlds[0].Disposals);
        Assert.Equal(0, worlds[1].Disposals);
        Assert.Equal(0, scene.CurrentFrame);
        Assert.Equal(0, scene.SharedPhysicsStepCount);
        AssertNear(3f, 3f + scene.GetBoneWorldMatrices(ballObj.Id)[0].M42, 1e-5f);
        AssertNear(20f, resetFrame.Surface.Snapshot.GetVertex(clothOffset).Position.X, 1e-5f);

        scene.Dispose();
        scene.Dispose();
        Assert.Empty(scene.CleanupDiagnostics);
        Assert.All(worlds, w => Assert.Equal(1, w.Disposals));
        Assert.Equal(collidedVertices, collidedFrame.Surface.Snapshot.Vertices.ToArray());
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd)]
    [InlineData(ProjectPhysicsBackend.Bullet)]
    public void CoupledSoftBodyDegradationRejectionAndPostSolveFaultRecovery(ProjectPhysicsBackend backend)
    {
        // (a) Legacy Bepu explicitly rejects coupledSoftBodies with a typed capability exception.
        var capabilityError = Assert.Throws<ProjectPhysicsCapabilityException>(() =>
            ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.Bepu, Vector3.Zero, null, coupledSoftBodies: true));
        Assert.Equal(ProjectPhysicsBackend.Bepu, capabilityError.Backend);
        Assert.Equal("coupledSoftBodies", capabilityError.Capability);

        // (b) Construction-time degraded backend (coupledSoftBodies: false) rejects and disposes candidate once.
        var degradedAtInit = new List<ObservedCoupledWorld>();
        Assert.Throws<NotSupportedException>(() =>
            OpenOutsideParentCoupledScene(backend, attached: true, .75, degradedAtInit, ("init-degraded", false)));
        var rejectedInit = Assert.Single(degradedAtInit);
        Assert.False(rejectedInit.SupportsCoupledSoftBodies);
        Assert.Equal(1, rejectedInit.Disposals);
        Assert.Throws<ObjectDisposedException>(rejectedInit.Inner.ValidateJointPullSupport);

        // (c) Live post-solve reflection fault on outside-parent + coupled soft body (scalar Bepu & batched Bullet).
        const float travel = 3f / 120;
        var worlds = new List<ObservedCoupledWorld>();
        using var scene = OpenOutsideParentCoupledScene(backend, attached: true, .75, worlds,
            ("active", true), ("seek-degraded", false), ("recovered", true));
        var clothId = scene.Actors[0].ObjectId;
        var driverId = scene.Actors[1].ObjectId;
        int clothVertexCount = PinnedClothModel().Vertices.Count;
        var active = Assert.Single(worlds);

        // Advance 5 half-ticks (0.75 -> 1.375, 2 ticks + half-tick carry).
        for (int half = 1; half <= 5; half++)
        {
            scene.Advance(HalfTick, Token);
            AssertCoupledPinStep(scene, clothId, driverId, clothVertexCount, attached: true, .75 + half / 8d, half / 2, travel);
        }

        var lastGoodFrame = scene.Frame;
        var lastGoodActors = scene.Actors;
        var lastGoodVertices = lastGoodFrame.Surface.Snapshot.Vertices.ToArray();

        // Inject fault on step 3 readback (intercepts both scalar GetBodyWorldTransform and batched CorrectJointsAndGetBodyTransforms).
        var injected = new IOException($"Injected {backend} post-solve reflection fault.");
        active.FailNextReflection = injected;
        var thrown = Assert.Throws<IOException>(() => scene.Advance(HalfTick, Token));
        Assert.Same(injected, thrown);
        Assert.Null(active.FailNextReflection);
        Assert.Equal(1, active.Injections);
        Assert.Equal(3, active.Solved);
        Assert.Equal(backend == ProjectPhysicsBackend.Bullet, active.UsedBatchReadback);

        void AssertFaultBlocked()
        {
            Assert.True(scene.IsFaulted);
            Assert.Same(injected, scene.FaultCause);
            Assert.Same(lastGoodFrame, scene.Frame);
            Assert.Same(lastGoodActors, scene.Actors);
            Assert.Equal(lastGoodVertices, lastGoodFrame.Surface.Snapshot.Vertices.ToArray());
            Assert.Equal(1.375, scene.CurrentFrame);
            Assert.Equal(3, active.Solved);
            Assert.Same(injected, Assert.Throws<InvalidOperationException>(() => scene.Advance(0, Token)).InnerException);
            Assert.Same(injected, Assert.Throws<InvalidOperationException>(() => scene.Advance(HalfTick, Token)).InnerException);
            Assert.Same(injected, Assert.Throws<InvalidOperationException>(() => scene.StabilizePhysicsAtCurrentFrame(1, Token)).InnerException);
            Assert.Same(injected, Assert.Throws<InvalidOperationException>(() => scene.GetBoneWorldMatrices(driverId)).InnerException);
            Assert.Same(injected, Assert.Throws<InvalidOperationException>(() => scene.SetActorClock(driverId, 0, cancellationToken: Token)).InnerException);
            Assert.Same(injected, Assert.Throws<InvalidOperationException>(() => scene.SetActorLoop(driverId, 0, 1, 1, cancellationToken: Token)).InnerException);
            Assert.Same(injected, Assert.Throws<InvalidOperationException>(() => scene.RemoveOutsideParent(clothId, 0, Token)).InnerException);
            Assert.Equal(3, active.Solved);
            Assert.Same(injected, scene.FaultCause);
        }

        AssertFaultBlocked();

        // Degraded Seek(1) fails and disposes degraded candidate once, leaving FaultCause intact.
        Assert.Throws<NotSupportedException>(() => scene.Seek(1, Token));
        Assert.Equal(2, worlds.Count);
        Assert.Equal(1, worlds[1].Disposals);
        Assert.Equal(0, worlds[1].Solved);
        AssertFaultBlocked();

        // Healthy cold Seek(1) recovers, retires faulted world once, and matches an independent cold session.
        var recoveredFrame = scene.Seek(1, Token);
        Assert.False(scene.IsFaulted);
        Assert.Null(scene.FaultCause);
        Assert.Same(recoveredFrame, scene.Frame);
        Assert.NotSame(lastGoodFrame, recoveredFrame);
        Assert.Equal(3, worlds.Count);
        Assert.Equal(1, active.Disposals);
        Assert.Throws<ObjectDisposedException>(active.Inner.ValidateJointPullSupport);
        Assert.Equal(0, worlds[2].Disposals);

        var coldWorlds = new List<ObservedCoupledWorld>();
        using var cold = OpenOutsideParentCoupledScene(backend, attached: true, 1, coldWorlds, ("cold", true));
        var coldClothId = cold.Actors[0].ObjectId;
        var coldDriverId = cold.Actors[1].ObjectId;
        for (int half = 0; half <= 4; half++)
        {
            if (half > 0)
            {
                scene.Advance(HalfTick, Token);
                cold.Advance(HalfTick, Token);
            }
            Assert.Equal(cold.CurrentFrame, scene.CurrentFrame);
            Assert.Equal(cold.SharedPhysicsStepCount, scene.SharedPhysicsStepCount);
            Assert.Equal(cold.GetBoneWorldMatrices(coldDriverId).ToArray(), scene.GetBoneWorldMatrices(driverId).ToArray());
            Assert.Equal(cold.GetBoneWorldMatrices(coldClothId).ToArray(), scene.GetBoneWorldMatrices(clothId).ToArray());
            Assert.Equal(cold.Frame.Surface.Snapshot.Vertices.ToArray(), scene.Frame.Surface.Snapshot.Vertices.ToArray());
        }

        cold.Dispose();
        scene.Dispose();
        scene.Dispose();
        Assert.Empty(scene.CleanupDiagnostics);
        Assert.All(worlds, w => Assert.Equal(1, w.Disposals));
        Assert.All(coldWorlds, w => Assert.Equal(1, w.Disposals));
        Assert.Equal(lastGoodVertices, lastGoodFrame.Surface.Snapshot.Vertices.ToArray());
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd)]
    [InlineData(ProjectPhysicsBackend.Bullet)]
    public void CoupledOutsideParentDynamicRebindRollbackAndClockGuard(ProjectPhysicsBackend backend)
    {
        // Start unattached at frame 0.75, carry a half-tick, reject canceled/invalid outside-parent edits,
        // then dynamically attach cloth to driver's post-physics bone, advance, and detach again.
        var worlds = new List<ObservedCoupledWorld>();
        using var scene = OpenOutsideParentCoupledScene(backend, attached: false, .75, worlds,
            ("initial", true), ("attached", true), ("seeked", true), ("detached", true));
        var clothId = scene.Actors[0].ObjectId;
        var driverId = scene.Actors[1].ObjectId;

        scene.Advance(HalfTick, Token);
        Assert.Equal(.875, scene.CurrentFrame);
        Assert.Equal(0, scene.SharedPhysicsStepCount);
        var heldFrame = scene.Frame;

        // Canceled SetOutsideParent allocates no world and keeps half-tick.
        var canceledToken = new CancellationToken(true);
        Assert.Throws<OperationCanceledException>(() =>
            scene.SetOutsideParent(clothId, 0, driverId, 1, keepWorld: false, offset: Matrix4x4.Identity, token: canceledToken));
        Assert.Single(worlds);
        Assert.Same(heldFrame, scene.Frame);
        Assert.Empty(scene.OutsideParents);

        // Self-parenting is rejected before world allocation.
        Assert.Throws<ArgumentException>(() =>
            scene.SetOutsideParent(clothId, 0, clothId, 0, keepWorld: false, offset: Matrix4x4.Identity, token: Token));
        Assert.Single(worlds);
        Assert.Same(heldFrame, scene.Frame);

        // Valid dynamic attach rebuilds coupled world cleanly at frame 0.875 and retires old world once.
        scene.SetOutsideParent(clothId, 0, driverId, 1, keepWorld: false, offset: Matrix4x4.Identity, token: Token);
        Assert.Equal(2, worlds.Count);
        Assert.Equal(1, worlds[0].Disposals);
        Assert.Equal(0, worlds[1].Disposals);
        Assert.Single(scene.OutsideParents);
        Assert.Equal(0, scene.SharedPhysicsStepCount);

        // ActorClock/Loop remains guarded on the newly attached coupled graph.
        Assert.Throws<InvalidOperationException>(() => scene.SetActorClock(driverId, 0, cancellationToken: Token));
        Assert.Throws<InvalidOperationException>(() => scene.SetActorLoop(driverId, 0, 1, 1, cancellationToken: Token));
        Assert.False(scene.IsFaulted);

        // Seek(0) preserves the dynamically added outside-parent binding and restarts the coupled world at rest.
        scene.Seek(0, Token);
        Assert.Single(scene.OutsideParents);
        Assert.Equal(3, worlds.Count);
        Assert.Equal(1, worlds[1].Disposals);

        // 6 ticks (frame 0 -> 1.5): ramp impulses on mass 2 at ticks 1..4 are 1.5, 3.0, 4.5, 6.0 (0 on ticks 5..6).
        // Analytic velocities: 0.75, 2.25, 4.5, 7.5, 7.5, 7.5; x5 = 22.5/120 = 0.1875, x6 = 30.0/120 = 0.25.
        for (int i = 0; i < 6; i++) scene.Advance(Tick, Token);
        float attachedDriverX = scene.GetBoneWorldMatrices(driverId)[0].M41;
        float attachedClothBoneX = scene.GetBoneWorldMatrices(clothId)[0].M41;
        float attachedPinX = scene.Frame.Surface.Snapshot.GetVertex(6).Position.X;
        AssertNear(30f / 120f, attachedDriverX, 1e-5f);
        AssertNear(30f / 120f, attachedClothBoneX, 1e-5f);
        AssertNear(22.5f / 120f, attachedPinX, 1e-5f);

        // Detach outside parent: old world disposed once, cloth returns to origin.
        scene.RemoveOutsideParent(clothId, 0, Token);
        Assert.Empty(scene.OutsideParents);
        Assert.Equal(4, worlds.Count);
        Assert.Equal(1, worlds[2].Disposals);
        AssertNear(0, scene.GetBoneWorldMatrices(clothId)[0].M41, 1e-5f);

        scene.Dispose();
        scene.Dispose();
        Assert.Empty(scene.CleanupDiagnostics);
        Assert.All(worlds, w => Assert.Equal(1, w.Disposals));
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    public void CoupledAnchoredClothTransmitsOutsideParentPullToDynamicRigidAndResetsOnSeek(
        ProjectPhysicsBackend backend, bool attached)
    {
        // Parent moves bone 0 along +X from 0 (frame 0) to 4 (frame 4).
        // Child has bone 0 (attached to parent when attached=true, carrying pinned vertex 1 of a coupled rope)
        // and bone 1 (driven by a free dynamic sphere at rest X=0, anchored to rope vertex 0).
        // Pulling vertex 1 via outside parent must pull the dynamic rigid body along +X on both BepuMmd and Bullet;
        // ordinary Seek(0) must cold-restart both the rigid body and rope back to rest.
        var parentModel = StaticRootModel();
        var childModel = AnchoredRopeActorModel();
        var layout = new SceneCompositionEditor();
        var parentObj = layout.Add("parent", "parent.pmx", ModelRole.Character, Rest(parentModel));
        var childObj = layout.Add("anchored-rope", "anchored-rope.pmx", ModelRole.Character, Rest(childModel));
        var parentMotion = new VmdMotion
        {
            BoneKeyframes =
            [
                new() { BoneName = "root", Frame = 0, Translation = Vector3.Zero },
                new() { BoneName = "root", Frame = 4, Translation = new Vector3(4, 0, 0) }
            ]
        };
        var childMotion = new VmdMotion { BoneKeyframes = [new() { BoneName = "root", Frame = 4 }] };
        var worlds = new List<ObservedCoupledWorld>();
        using var scene = new SceneAnimationSession(
            layout.Objects,
            [new(parentObj.Id, parentModel, parentMotion, PhysicsEnabled: false),
             new(childObj.Id, childModel, childMotion, PhysicsEnabled: true)],
            _ => throw new InvalidOperationException(),
            outsideParents: attached ? [new(childObj.Id, 0, parentObj.Id, 0, Matrix4x4.Identity)] : [],
            sharedPhysicsFactory: () =>
            {
                var w = new ObservedCoupledWorld("anchor-" + worlds.Count, backend, coupled: true, Vector3.Zero);
                worlds.Add(w);
                return w;
            },
            sharedWorldGravity: Vector3.Zero,
            coupledSoftBodies: true,
            cancellationToken: Token) { ContinueAfterMotionEnd = true };

        // Advance 12 ticks (3 frames): parent moves to X=3; pinned vertex pulls rope and anchored dynamic rigid body.
        for (int step = 0; step < 12; step++) scene.Advance(Tick, Token);
        Assert.Equal(3, scene.CurrentFrame);
        Assert.Equal(12, scene.SharedPhysicsStepCount);
        float pulledRigidBoneX = scene.GetBoneWorldMatrices(childObj.Id)[1].M41;
        var pulledFrame = scene.Frame;
        var pulledVertices = pulledFrame.Surface.Snapshot.Vertices.ToArray();
        int childVertexOffset = parentModel.Vertices.Count;
        float pulledPinX = pulledVertices[childVertexOffset + 1].Position.X;
        if (attached)
        {
            // Pin at rest X=1 follows parent X=3 -> ~4; anchored dynamic rigid body at rest X=0 is pulled strictly +X.
            Assert.True(pulledPinX > 3.5f, $"Expected {backend} pinned vertex to follow parent; got X={pulledPinX}.");
            Assert.True(pulledRigidBoneX > .05f, $"Expected {backend} anchored dynamic rigid body to be pulled along +X; got X={pulledRigidBoneX}.");
        }
        else
        {
            AssertNear(1f, pulledPinX, 1e-4f);
            AssertNear(0f, pulledRigidBoneX, 1e-4f);
        }

        // Ordinary Seek(0) cold-restarts world, restoring both dynamic rigid body and rope vertices to rest.
        var resetFrame = scene.Seek(0, Token);
        Assert.NotSame(pulledFrame, resetFrame);
        Assert.Equal(2, worlds.Count);
        Assert.Equal(1, worlds[0].Disposals);
        Assert.Equal(0, scene.CurrentFrame);
        Assert.Equal(0, scene.SharedPhysicsStepCount);
        AssertNear(0f, scene.GetBoneWorldMatrices(childObj.Id)[1].M41, 1e-5f);
        AssertNear(1f, resetFrame.Surface.Snapshot.GetVertex(childVertexOffset + 1).Position.X, 1e-5f);

        scene.Dispose();
        scene.Dispose();
        Assert.Empty(scene.CleanupDiagnostics);
        Assert.All(worlds, w => Assert.Equal(1, w.Disposals));
        Assert.Equal(pulledVertices, pulledFrame.Surface.Snapshot.Vertices.ToArray());
    }

    private static void AssertCoupledPinStep(SceneAnimationSession scene, Guid clothId, Guid driverId,
        int clothVertexCount, bool attached, double frame, int steps, float travel)
    {
        Assert.False(scene.IsFaulted);
        Assert.Equal(frame, scene.CurrentFrame);
        Assert.Equal(steps, scene.SharedPhysicsStepCount);
        Assert.Equal(Math.Min(frame, 1), scene.Actors.Single(a => a.ObjectId == driverId).LocalFrame);
        Assert.Equal(frame, scene.Actors.Single(a => a.ObjectId == clothId).LocalFrame);

        var driverBones = scene.GetBoneWorldMatrices(driverId);
        var solvedX = steps * travel;
        AssertNear(solvedX, driverBones[0].M41);
        AssertNear(solvedX, driverBones[1].M41);

        var clothBoneX = scene.GetBoneWorldMatrices(clothId)[0].M41;
        float expectedAttached = attached ? solvedX : 0;
        AssertNear(expectedAttached, clothBoneX);

        var snapshot = scene.Frame.Surface.Snapshot;
        // Non-soft vertex 0 follows completed post-physics outside parent immediately.
        AssertNear(expectedAttached, snapshot.GetVertex(0).Position.X);
        // Active coupled soft-body pin at vertex 6 reflects the pre-solve target (previous solved step).
        float expectedPin = attached ? Math.Max(0, steps - 1) * travel : 0;
        AssertNear(expectedPin, snapshot.GetVertex(6).Position.X, 1e-5f);
        // Driver's first vertex follows driver's solved pose.
        AssertNear(solvedX, snapshot.GetVertex(clothVertexCount).Position.X);
    }

    private static SceneAnimationSession OpenOutsideParentCoupledScene(ProjectPhysicsBackend backend, bool attached,
        double initialFrame, List<ObservedCoupledWorld> worlds, params (string Role, bool Coupled)[] plan)
    {
        var cloth = PinnedClothModel();
        var driver = ImpulseDriverModel();
        var layout = new SceneCompositionEditor();
        var leaf = layout.Add("cloth", "cloth.pmx", ModelRole.Character, Rest(cloth));
        var parent = layout.Add("driver", "driver.pmx", ModelRole.Character, Rest(driver));
        var hold = new VmdMotion { BoneKeyframes = [new() { BoneName = "root", Frame = 4 }] };
        var push = new VmdMotion
        {
            MorphKeyframes = [new() { MorphName = "push" }, new() { MorphName = "push", Frame = 1, Weight = 1 }]
        };
        int next = 0;
        ObservedCoupledWorld Create()
        {
            var (role, coupled) = next < plan.Length ? plan[next] : ($"extra-{next}", true);
            next++;
            var world = new ObservedCoupledWorld(role, backend, coupled, Vector3.Zero);
            worlds.Add(world);
            return world;
        }
        return new SceneAnimationSession(
            layout.Objects,
            [new(leaf.Id, cloth, hold), new(parent.Id, driver, push)],
            _ => throw new InvalidOperationException(),
            initialFrame: initialFrame,
            cancellationToken: Token,
            outsideParents: attached ? [new(leaf.Id, 0, parent.Id, 1, Matrix4x4.Identity)] : [],
            sharedPhysicsFactory: Create,
            sharedWorldGravity: Vector3.Zero,
            coupledSoftBodies: true) { ContinueAfterMotionEnd = true, EnableSharedActorClocks = true };
    }

    private static (SceneCompositionEditor Layout, Guid A, Guid B, SceneActorMotion[] Motions) BuildLoopCollisionPair(
        bool collide, float spacing)
    {
        const byte groupA = 2, groupB = 5;
        var modelA = FreeBall(new PmxRigidBody
        {
            Name = "ballA", EnglishName = "", BoneIndex = 0, Group = groupA,
            CollisionGroup = collide ? (ushort)(1 << groupB) : (ushort)0,
            Shape = PmxRigidBodyShape.Sphere, ShapeSize = new(.25f), Translation = Vector3.Zero,
            Rotation = default, Mass = 2, TranslationDamping = 0, RotationDamping = 0,
            Repulsion = 1, Friction = 0, Operation = PmxRigidBodyOperation.Dynamic
        }, 6);
        var modelB = FreeBall(new PmxRigidBody
        {
            Name = "ballB", EnglishName = "", BoneIndex = 0, Group = groupB,
            CollisionGroup = collide ? (ushort)(1 << groupA) : (ushort)0,
            Shape = PmxRigidBodyShape.Sphere, ShapeSize = new(.25f), Translation = Vector3.Zero,
            Rotation = default, Mass = 1, TranslationDamping = 0, RotationDamping = 0,
            Repulsion = 1, Friction = 0, Operation = PmxRigidBodyOperation.Dynamic
        }, 0);
        var layout = new SceneCompositionEditor();
        var a = layout.Add("a", "a.pmx", ModelRole.Character, Rest(modelA));
        var b = layout.Add("b", "b.pmx", ModelRole.Character, Rest(modelB));
        layout.SetTransform(b.Id, new(spacing, 0, 0), Quaternion.Identity, 1);
        var pushRamp = new VmdMotion
        {
            BoneKeyframes = [new() { BoneName = "root", Frame = 8 }],
            MorphKeyframes = [new() { MorphName = "push", Frame = 0, Weight = 0 },
                new() { MorphName = "push", Frame = 1, Weight = 1 }]
        };
        var idle = new VmdMotion { BoneKeyframes = [new() { BoneName = "root", Frame = 8 }] };
        return (layout, a.Id, b.Id, [new(a.Id, modelA, pushRamp), new(b.Id, modelB, idle)]);
    }

    private static (RealtimeRosterActor A, RealtimeRosterActor B) BuildNeutralCollisionActors(bool collide, float spacing)
    {
        const byte groupA = 2, groupB = 5;
        var modelA = FreeBall(new PmxRigidBody
        {
            Name = "ballA", EnglishName = "", BoneIndex = 0, Group = groupA,
            CollisionGroup = collide ? (ushort)(1 << groupB) : (ushort)0,
            Shape = PmxRigidBodyShape.Sphere, ShapeSize = new(.25f), Translation = Vector3.Zero,
            Rotation = default, Mass = 2, TranslationDamping = 0, RotationDamping = 0,
            Repulsion = 1, Friction = 0, Operation = PmxRigidBodyOperation.Dynamic
        }, 0);
        var modelB = FreeBall(new PmxRigidBody
        {
            Name = "ballB", EnglishName = "", BoneIndex = 0, Group = groupB,
            CollisionGroup = collide ? (ushort)(1 << groupA) : (ushort)0,
            Shape = PmxRigidBodyShape.Sphere, ShapeSize = new(.25f), Translation = Vector3.Zero,
            Rotation = default, Mass = 1, TranslationDamping = 0, RotationDamping = 0,
            Repulsion = 1, Friction = 0, Operation = PmxRigidBodyOperation.Dynamic
        }, 0);
        var idle = new VmdMotion { BoneKeyframes = [new() { BoneName = "root", Frame = 8 }] };
        var actorA = new RealtimeRosterActor(Guid.NewGuid(), modelA, idle, source: Rest(modelA), name: "a");
        var actorB = new RealtimeRosterActor(Guid.NewGuid(), modelB, idle, source: Rest(modelB),
            position: new Vector3(spacing, 0, 0), name: "b");
        return (actorA, actorB);
    }

    private static PmxModel ImpulseDriverModel()
    {
        var ball = FreeBall(new PmxRigidBody
        {
            Name = "ball", EnglishName = "", BoneIndex = 0, Group = 2, CollisionGroup = 0,
            Shape = PmxRigidBodyShape.Sphere, ShapeSize = new(.25f), Translation = Vector3.Zero,
            Rotation = Vector3.Zero, Mass = 2, TranslationDamping = 0, RotationDamping = 0,
            Repulsion = 1, Friction = 0, Operation = PmxRigidBodyOperation.Dynamic
        }, 6);
        return new PmxModel
        {
            Header = ball.Header, Name = "driver", EnglishName = "", Comment = "", EnglishComment = "",
            Vertices = BallVertices(Vector3.Zero, 0), Faces = ball.Faces, Materials = ball.Materials,
            Bones =
            [
                ball.Bones[0],
                new()
                {
                    Name = "late", EnglishName = "", Position = Vector3.Zero, ParentIndex = 0,
                    DeformDepth = 1, Flags = PmxBoneFlags.DeformAfterPhysics
                }
            ],
            RigidBodies = ball.RigidBodies, Morphs = ball.Morphs, Joints = [], SoftBodies = [],
            Textures = [], DisplayFrames = []
        };
    }

    private static PmxModel PinnedClothModel()
    {
        var source = BepuWorkflowFixture.Model(cloth: true);
        var settings = source.SoftBodies.Single();
        Vector3[] points = [Vector3.Zero, Vector3.UnitX, Vector3.UnitY, new(99), new(0, 3, 0), new(1, 3, 0), new(0, 3, 1)];
        var patch = new PmxSoftBody
        {
            Name = "patch", EnglishName = "", Type = PmxSoftBodyType.TriMesh, MaterialIndex = 1,
            Group = 0, CollisionGroup = ushort.MaxValue, Flags = PmxSoftBodyFlags.None, BLinkLength = 2,
            ClusterCount = 0, TotalMass = 1, CollisionMargin = .02f, AeroModel = 0,
            Config = settings.Config, ClusterConfig = settings.ClusterConfig,
            Iterations = settings.Iterations, MaterialConfig = settings.MaterialConfig,
            Anchors = [], PinVertexIndices = [6]
        };
        return new PmxModel
        {
            Header = source.Header, Name = "cloth", EnglishName = "", Comment = "", EnglishComment = "",
            Vertices = points.Select(p => new PmxVertex
            {
                Position = p, Normal = Vector3.UnitZ, Uv = Vector2.Zero, AdditionalUvs = [],
                WeightType = PmxVertexWeightType.Bdef1, BoneIndices = [0, -1, -1, -1],
                BoneWeights = [1, 0, 0, 0], EdgeScale = 1
            }).ToArray(),
            Faces = [new(0, 1, 2), new(4, 5, 6)], Materials = [source.Materials[0], source.Materials[0]],
            Bones = [source.Bones[0]], SoftBodies = [patch], Morphs = [], RigidBodies = [], Joints = [],
            Textures = [], DisplayFrames = []
        };
    }

    private static PmxModel StaticRootModel()
    {
        var source = BepuWorkflowFixture.Model();
        return new PmxModel
        {
            Header = source.Header, Name = "parent", EnglishName = "", Comment = "", EnglishComment = "",
            Vertices = source.Vertices, Faces = source.Faces, Materials = source.Materials,
            Bones = [source.Bones[0]], RigidBodies = [], Joints = [], SoftBodies = [],
            Morphs = [], Textures = [], DisplayFrames = []
        };
    }

    private static PmxModel FrozenSurfaceClothModel(ushort collisionMask)
    {
        var source = BepuWorkflowFixture.Model(cloth: true);
        var settings = source.SoftBodies.Single();
        // Vertex 0 at (20, 2, 0) reprojects to (0, 2, 0) directly under the falling sphere at (0, 3, 0),
        // ensuring both Bullet SDF_RS vertex-vs-rigid contact and BepuMmd face-vs-sphere contact engage.
        Vector3[] points = [new(20, 2, 0), new(22, 2.1f, 0), new(20, 2, 2)];
        var patch = new PmxSoftBody
        {
            Name = "frozen-patch", EnglishName = "", Type = PmxSoftBodyType.TriMesh, MaterialIndex = 0,
            Group = 1, CollisionGroup = collisionMask, Flags = PmxSoftBodyFlags.None, BLinkLength = 2,
            ClusterCount = 1, TotalMass = 1, CollisionMargin = .05f, AeroModel = 0,
            Config = settings.Config, ClusterConfig = settings.ClusterConfig,
            Iterations = settings.Iterations, MaterialConfig = settings.MaterialConfig,
            Anchors = [], PinVertexIndices = [0, 1, 2]
        };
        return new PmxModel
        {
            Header = source.Header, Name = "frozen-cloth", EnglishName = "", Comment = "", EnglishComment = "",
            Vertices = points.Select(p => new PmxVertex
            {
                Position = p, Normal = Vector3.UnitY, Uv = Vector2.Zero, AdditionalUvs = [],
                WeightType = PmxVertexWeightType.Bdef1, BoneIndices = [0, -1, -1, -1],
                BoneWeights = [1, 0, 0, 0], EdgeScale = 1
            }).ToArray(),
            Faces = [new(0, 1, 2)], Materials = [source.Materials[0]],
            Bones = [source.Bones[0]], SoftBodies = [patch], Morphs = [], RigidBodies = [], Joints = [],
            Textures = [], DisplayFrames = []
        };
    }

    private static PmxModel FallingBallModel(ushort collisionMask)
    {
        var source = BepuWorkflowFixture.Model();
        var body = new PmxRigidBody
        {
            Name = "falling", EnglishName = "", BoneIndex = 0, Group = 2, CollisionGroup = collisionMask,
            Shape = PmxRigidBodyShape.Sphere, ShapeSize = new(.5f), Translation = new(0, 3, 0),
            Rotation = Vector3.Zero, Mass = 1, TranslationDamping = 0, RotationDamping = 0,
            Repulsion = 0, Friction = .5f, Operation = PmxRigidBodyOperation.Dynamic
        };
        return new PmxModel
        {
            Header = source.Header, Name = "falling-ball", EnglishName = "", Comment = "", EnglishComment = "",
            Vertices = BallVertices(new(0, 3, 0), 0), Faces = source.Faces, Materials = source.Materials,
            Bones = [source.Bones[0]], RigidBodies = [body], Joints = [], SoftBodies = [],
            Morphs = [], Textures = [], DisplayFrames = []
        };
    }

    private static PmxModel AnchoredRopeActorModel()
    {
        var source = BepuWorkflowFixture.Model(cloth: true);
        var settings = source.SoftBodies.Single();
        var dynamicBone = new PmxBone
        {
            Name = "free", EnglishName = "", Position = Vector3.Zero, ParentIndex = -1,
            DeformDepth = 0, Flags = PmxBoneFlags.None
        };
        var body = new PmxRigidBody
        {
            Name = "pulled", EnglishName = "", BoneIndex = 1, Group = 3, CollisionGroup = 0,
            Shape = PmxRigidBodyShape.Sphere, ShapeSize = new(.1f), Translation = new(0, 3, 0),
            Rotation = Vector3.Zero, Mass = 1, TranslationDamping = 0, RotationDamping = 0,
            Repulsion = 0, Friction = .5f, Operation = PmxRigidBodyOperation.Dynamic
        };
        // Rope vertices 0=(0,3,0) anchored to dynamic rigid body 0, vertex 1=(1,3,0) pinned to bone 0, vertex 2=(2,3,0) tail.
        Vector3[] points = [new(0, 3, 0), new(1, 3, 0), new(2, 3, 0)];
        var rope = new PmxSoftBody
        {
            Name = "anchored-rope", EnglishName = "", Type = PmxSoftBodyType.Rope, MaterialIndex = 0,
            Group = 3, CollisionGroup = 0, Flags = PmxSoftBodyFlags.None, BLinkLength = 1,
            ClusterCount = 0, TotalMass = 1, CollisionMargin = .02f, AeroModel = 0,
            Config = new(1, 0, 0, 0, 0, 0, .5f, 0, 1, 1, 1, 1),
            ClusterConfig = settings.ClusterConfig,
            Iterations = new(0, 4, 0, 0),
            MaterialConfig = new(1, 1, 1),
            Anchors = [new(0, 0, NearMode: false)],
            PinVertexIndices = [1]
        };
        return new PmxModel
        {
            Header = source.Header, Name = "anchored-rope", EnglishName = "", Comment = "", EnglishComment = "",
            Vertices = points.Select(p => new PmxVertex
            {
                Position = p, Normal = Vector3.UnitZ, Uv = Vector2.Zero, AdditionalUvs = [],
                WeightType = PmxVertexWeightType.Bdef1, BoneIndices = [0, -1, -1, -1],
                BoneWeights = [1, 0, 0, 0], EdgeScale = 1
            }).ToArray(),
            Faces = [new(0, 1, 2)], Materials = [source.Materials[0]],
            Bones = [source.Bones[0], dynamicBone], RigidBodies = [body], Joints = [],
            SoftBodies = [rope], Morphs = [], Textures = [], DisplayFrames = []
        };
    }

    private static void AssertNear(float expected, float actual, float tolerance = 1e-6f)
        => Assert.InRange(MathF.Abs(expected - actual), 0, tolerance);

    private static void AssertInRange(float actual, float low, float high)
        => Assert.InRange(actual, low, high);

    // Unified dual-backend coupled world observer supporting both scalar (BepuMmd) and batched (Bullet 2.75) reflection.
    private sealed class ObservedCoupledWorld : ICharacterPhysicsBatchedBackend,
        ICharacterPhysicsJointPullBackend, ICharacterSoftBodyProvider
    {
        private readonly ICharacterPhysicsMutableBackend inner;
        private bool awaitingReflection;

        public ObservedCoupledWorld(string role, ProjectPhysicsBackend backend, bool coupled, Vector3 gravity)
        {
            Role = role;
            inner = ProjectPhysicsRuntime.CreateRigid(backend, gravity, groundY: null, coupledSoftBodies: coupled);
        }

        public string Role { get; }
        public ICharacterPhysicsJointPullBackend Inner => (ICharacterPhysicsJointPullBackend)inner;
        public bool SupportsCoupledSoftBodies => inner is MmdBepuPhysicsBackend { SupportsCoupledSoftBodies: true }
            or BulletCharacterPhysicsBackend { SupportsCoupledSoftBodies: true };
        public bool SupportsBatchedExecution => inner is ICharacterPhysicsBatchedBackend { SupportsBatchedExecution: true };
        public string Name => inner.Name;
        public IReadOnlyList<string> Diagnostics => inner.Diagnostics;
        public bool SupportsConcurrentIndependentWorlds => inner.SupportsConcurrentIndependentWorlds;
        public int Solved { get; private set; }
        public int Disposals { get; private set; }
        public int BindingAttempts { get; private set; }
        public int Injections { get; private set; }
        public bool UsedBatchReadback { get; private set; }
        public IOException? FailNextReflection { get; set; }

        public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> bodyWorldTransforms)
            => inner.Initialize(definition, bodyWorldTransforms);

        public ICharacterSoftBodyBinding CreateSoftBodyBinding(IReadOnlyList<int> rigidBodySlots)
        {
            BindingAttempts++;
            return ((ICharacterSoftBodyProvider)inner).CreateSoftBodyBinding(rigidBodySlots);
        }

        public void Step(float stepSeconds)
        {
            inner.Step(stepSeconds);
            Solved++;
            awaitingReflection = true;
        }

        public Matrix4x4 GetBodyWorldTransform(int bodyIndex)
        {
            var transform = inner.GetBodyWorldTransform(bodyIndex);
            if (!awaitingReflection) return transform;
            awaitingReflection = false;
            if (FailNextReflection is { } fault)
            {
                FailNextReflection = null;
                Injections++;
                throw fault;
            }
            return transform;
        }

        public void ApplyKinematicTargetsBatch(ReadOnlySpan<PhysicsKinematicTargetBatchItem> targets, float stepSeconds)
            => ((ICharacterPhysicsBatchedBackend)inner).ApplyKinematicTargetsBatch(targets, stepSeconds);

        public void CorrectJointsAndGetBodyTransforms(ReadOnlySpan<PhysicsJointPullBatchItem> joints,
            ReadOnlySpan<int> bodyIndices, Span<Matrix4x4> worldTransforms)
        {
            UsedBatchReadback = true;
            ((ICharacterPhysicsBatchedBackend)inner).CorrectJointsAndGetBodyTransforms(joints, bodyIndices, worldTransforms);
            if (!awaitingReflection) return;
            awaitingReflection = false;
            if (FailNextReflection is { } fault)
            {
                FailNextReflection = null;
                Injections++;
                throw fault;
            }
        }

        public void ValidateJointPullSupport() => Inner.ValidateJointPullSupport();
        public void CorrectJointOverextension(int bodyA, int bodyB, float maximumDistance)
            => Inner.CorrectJointOverextension(bodyA, bodyB, maximumDistance);
        public int AddBody(PhysicsBodyDefinition body, Matrix4x4 worldTransform) => inner.AddBody(body, worldTransform);
        public int AddJoint(PhysicsJointDefinition joint, Matrix4x4 localFrameA, Matrix4x4 localFrameB)
            => inner.AddJoint(joint, localFrameA, localFrameB);
        public void RemoveJoint(int jointIndex) => inner.RemoveJoint(jointIndex);
        public void RemoveBody(int bodyIndex) => inner.RemoveBody(bodyIndex);
        public void ResetBody(int bodyIndex, Matrix4x4 worldTransform) => inner.ResetBody(bodyIndex, worldTransform);
        public void SetBodyKinematic(int bodyIndex, bool kinematic) => inner.SetBodyKinematic(bodyIndex, kinematic);
        public void SetKinematicTarget(int bodyIndex, Matrix4x4 worldTransform, float stepSeconds)
            => inner.SetKinematicTarget(bodyIndex, worldTransform, stepSeconds);
        public void ApplyImpulse(int bodyIndex, Vector3 linearImpulse, Vector3 angularImpulse)
            => inner.ApplyImpulse(bodyIndex, linearImpulse, angularImpulse);
        public void SetGravity(Vector3 gravity) => inner.SetGravity(gravity);
        public void Dispose() { Disposals++; inner.Dispose(); }
    }
}
