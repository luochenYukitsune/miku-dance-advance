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

public sealed class SharedReplayPairedClockTests
{
    private const double Tick = 1d / 120;

    [Fact]
    public void PairedClockAndLoopMutuallyRejectWithoutRecordingHistoryOrDiscardingPreparedReplay()
    {
        var token = TestContext.Current.CancellationToken;
        var model = FreeBall();
        var layout = new SceneCompositionEditor();
        var a = layout.Add("a", "a.pmx", ModelRole.Character, Rest(model)).Id;
        var b = layout.Add("b", "b.pmx", ModelRole.Character, Rest(model)).Id;
        layout.SetTransform(b, new(20, 0, 0), Quaternion.Identity, 1);
        var idle = new VmdMotion { BoneKeyframes = [new() { BoneName = "root", Frame = 8 }] };
        var worlds = new List<ObservedWorld>();
        ObservedWorld CreateWorld()
        {
            var world = new ObservedWorld(ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.BepuMmd, Vector3.Zero, null));
            worlds.Add(world);
            return world;
        }

        using var host = new SharedReplaySession(layout.Objects, [new(a, model, idle), new(b, model, idle)],
            CreateWorld, Vector3.Zero, cancellationToken: token);

        Assert.Throws<InvalidOperationException>(() => host.SetPairedActorClock(a, 1, cancellationToken: token));
        Assert.Throws<InvalidOperationException>(() => host.SetPairedActorClock(b, 1, cancellationToken: token));
        Assert.Equal(0, host.CommandCount);
        Assert.False(host.IsFaulted);

        // Direction 1: active loop rejects paired clocks on either actor without touching pending replay.
        host.SetActorLoop(a, .25, .75, 1, .5, token);
        using var loopPending = host.PrepareReplay(1, token);
        var loopFrame = host.Frame;
        var loopActors = host.Actors;
        Assert.Throws<InvalidOperationException>(() => host.SetPairedActorClock(b, 1, cancellationToken: token));
        Assert.Throws<InvalidOperationException>(() => host.SetPairedActorClock(a, 1, cancellationToken: token));
        Assert.Equal(1, host.CommandCount);
        Assert.False(host.IsFaulted);
        Assert.Same(loopFrame, host.Frame);
        Assert.Same(loopActors, host.Actors);
        Assert.Equal(0, worlds[1].DisposeCount);
        Assert.True(loopPending.TryPublish(token));
        Assert.Equal(1, worlds[0].DisposeCount);

        // Direction 2: active paired clamped clocks reject loops, single-clock edits, invalid ranges and canceled tokens.
        host.SetActorClock(a, .5, 1, token);
        host.SetPairedActorClock(b, 2, .5, token);
        using var pairedPending = host.PrepareReplay(3, token);
        var pairedFrame = host.Frame;
        var pairedActors = host.Actors;
        void VerifyPairedUnchanged()
        {
            Assert.Equal(3, host.CommandCount);
            Assert.False(host.IsFaulted);
            Assert.Same(pairedFrame, host.Frame);
            Assert.Same(pairedActors, host.Actors);
            Assert.Equal(0, worlds[2].DisposeCount);
            Assert.Equal(1, host.Actors.Single(actor => actor.ObjectId == a).LocalFrame);
            Assert.Equal(.5, host.Actors.Single(actor => actor.ObjectId == b).LocalFrame);
        }

        Assert.Throws<InvalidOperationException>(() => host.SetActorLoop(a, .25, .75, 1, cancellationToken: token));
        VerifyPairedUnchanged();
        Assert.Throws<InvalidOperationException>(() => host.SetActorLoop(b, .25, .75, 1, cancellationToken: token));
        VerifyPairedUnchanged();
        Assert.Throws<InvalidOperationException>(() => host.SetActorClock(a, 1, cancellationToken: token));
        VerifyPairedUnchanged();
        Assert.Throws<ArgumentOutOfRangeException>(() => host.SetPairedActorClock(b, -1, cancellationToken: token));
        VerifyPairedUnchanged();
        Assert.Throws<ArgumentOutOfRangeException>(() => host.SetPairedActorClock(b, 1, 9, cancellationToken: token));
        VerifyPairedUnchanged();
        var canceled = new CancellationToken(true);
        Assert.Equal(canceled, Assert.Throws<OperationCanceledException>(
            () => host.SetPairedActorClock(b, 1, null, canceled)).CancellationToken);
        VerifyPairedUnchanged();
        Assert.True(pairedPending.TryPublish(token));
        Assert.Equal(1, worlds[1].DisposeCount);

        // ClearActorClock returns only the selected actor; clearing the second unlocks looping again.
        host.Advance(Tick, token);
        Assert.Equal(.25, host.CurrentFrame);
        Assert.Equal(1.125, host.Actors.Single(actor => actor.ObjectId == a).LocalFrame);
        Assert.Equal(1, host.Actors.Single(actor => actor.ObjectId == b).LocalFrame);
        host.ClearActorClock(a, token);
        Assert.Equal(.25, host.Actors.Single(actor => actor.ObjectId == a).LocalFrame);
        Assert.Equal(1, host.Actors.Single(actor => actor.ObjectId == b).LocalFrame);
        Assert.Throws<InvalidOperationException>(() => host.SetActorLoop(a, .25, .75, 1, cancellationToken: token));
        host.SetPairedActorClock(a, 0, cancellationToken: token);
        host.ClearActorClock(b, token);
        Assert.Equal(.25, host.Actors.Single(actor => actor.ObjectId == b).LocalFrame);
        host.SetActorLoop(a, .25, .75, 1, .5, token);
        Assert.Throws<InvalidOperationException>(() => host.SetPairedActorClock(b, 1, cancellationToken: token));
        Assert.Equal(8, host.CommandCount);

        host.Dispose();
        Assert.All(worlds, world => Assert.Equal(1, world.DisposeCount));
        Assert.Empty(host.CleanupDiagnostics);
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd)]
    [InlineData(ProjectPhysicsBackend.Bullet)]
    public void PairedClockReplayPreservesPartialTicksBranchTruncationAndSingleClockFallback(ProjectPhysicsBackend backend)
    {
        var token = TestContext.Current.CancellationToken;
        var model = FreeBall();
        var layout = new SceneCompositionEditor();
        var a = layout.Add("a", "a.pmx", ModelRole.Character, Rest(model)).Id;
        var b = layout.Add("b", "b.pmx", ModelRole.Character, Rest(model)).Id;
        layout.SetTransform(b, new(20, 0, 0), Quaternion.Identity, 1);
        var push = new VmdMotion
        {
            MorphKeyframes = [new() { MorphName = "push" }, new() { MorphName = "push", Frame = 1, Weight = 1 }]
        };
        SceneActorMotion[] motions = [new(a, model, push), new(b, model, push)];
        var worlds = new List<ObservedWorld>();
        var completed = new List<int>();
        Action? nested = null;

        ObservedWorld CreateWorld()
        {
            int index = worlds.Count;
            var world = new ObservedWorld(ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null));
            worlds.Add(world);
            completed.Add(0);
            world.AfterStep = () =>
            {
                completed[index]++;
                nested?.Invoke();
            };
            return world;
        }

        using var host = new SharedReplaySession(layout.Objects, motions, CreateWorld, Vector3.Zero, cancellationToken: token);
        int active = 0;

        host.StabilizePhysicsAtCurrentFrame(1, token);
        host.Advance(Tick / 2, token);
        Assert.Equal(2, host.CommandCount);
        Assert.Equal(.125, host.CurrentFrame);
        Assert.Equal(1, host.SharedPhysicsStepCount);

        // Nested paired-clock edit during preparation must fail and never enter history.
        nested = () =>
        {
            nested = null;
            Assert.Throws<InvalidOperationException>(() => host.SetPairedActorClock(b, 2, .25, token));
        };
        using var before = host.PrepareReplay(2, token);
        Assert.Null(nested);
        Assert.Equal(2, host.CommandCount);

        using var edit = new CancellationTokenSource();
        host.SetActorClock(a, 1, .5, edit.Token);
        host.SetPairedActorClock(b, 2, .25, edit.Token);
        edit.Cancel(); // Subsequent replays must rely on their own cancellation token.
        Assert.Equal(1, worlds[1].DisposeCount);
        Assert.False(before.TryPublish(token));
        Assert.Equal(4, host.CommandCount);
        Assert.Equal(.5, LocalFrame(a));
        Assert.Equal(.25, LocalFrame(b));

        // Finish the pending half-tick with both paired clocks active.
        host.Advance(Tick / 2, token);
        Assert.Equal(.25, host.CurrentFrame);
        Assert.Equal(.625, LocalFrame(a));
        Assert.Equal(.5, LocalFrame(b));
        Assert.Equal(2, host.SharedPhysicsStepCount);
        int cut = host.CommandCount; // 5 commands

        // Branch A: pause A and run B at 1x across one tick.
        host.SetPairedActorClock(a, 0, cancellationToken: token);
        host.SetPairedActorClock(b, 1, cancellationToken: token);
        host.Advance(Tick, token);
        Assert.Equal(8, host.CommandCount);
        Assert.Equal(.5, host.CurrentFrame);
        Assert.Equal(.625, LocalFrame(a));
        Assert.Equal(.75, LocalFrame(b));
        Assert.Equal(3, host.SharedPhysicsStepCount);
        CompareDirect(branchA: true, clearA: false);

        // Separate observation: plain Seek resets physics and evaluates only the latest anchors.
        using (var seeked = CreateDirectSession())
        {
            seeked.SetActorClock(a, 0, .625, token);
            seeked.SetPairedActorClock(b, 1, .5, token);
            seeked.Seek(1, token);
            Assert.Equal(0, seeked.SharedPhysicsStepCount);
            Assert.NotEqual(host.GetBoneWorldMatrices(b)[0].M41, seeked.GetBoneWorldMatrices(b)[0].M41);
        }

        var oldFrame = host.Frame;
        var oldVertexB = oldFrame.Surface.Snapshot.Vertices[model.Vertices.Count].Position;
        var oldActors = host.Actors;

        using var stale = host.PrepareReplay(8, token);
        using var rollback = host.PrepareReplay(cut, token);
        Assert.Equal(1, worlds[2].DisposeCount);
        Assert.Same(oldFrame, host.Frame);

        // Publish rollback and take Branch B (same command length, scene frame, and solver step count as Branch A).
        Publish(rollback, 3);
        Assert.Equal(cut, host.CommandCount);
        Assert.Equal(.25, host.CurrentFrame);
        Assert.Equal(.625, LocalFrame(a));
        Assert.Equal(.5, LocalFrame(b));
        Assert.Equal(2, host.SharedPhysicsStepCount);

        host.SetPairedActorClock(a, 2, cancellationToken: token);
        host.SetPairedActorClock(b, 0, cancellationToken: token);
        host.Advance(Tick, token);
        Assert.Equal(8, host.CommandCount);
        Assert.Equal(.5, host.CurrentFrame);
        Assert.Equal(1, LocalFrame(a));
        Assert.Equal(.5, LocalFrame(b));
        Assert.Equal(3, host.SharedPhysicsStepCount);

        // Equal command count, scene time and solver steps cannot revalidate the abandoned branch.
        Assert.False(stale.TryPublish(token));
        Assert.Equal(1, LocalFrame(a));
        Assert.Equal(.5, LocalFrame(b));
        CompareDirect(branchA: false, clearA: false);

        // ClearActorClock(a) returns only A to scene time while B keeps its paused clock.
        host.ClearActorClock(a, token);
        Assert.Equal(.5, LocalFrame(a));
        Assert.Equal(.5, LocalFrame(b));
        host.Advance(Tick, token);
        Assert.Equal(10, host.CommandCount);
        Assert.Equal(.75, host.CurrentFrame);
        Assert.Equal(.75, LocalFrame(a));
        Assert.Equal(.5, LocalFrame(b));
        Assert.Equal(4, host.SharedPhysicsStepCount);
        CompareDirect(branchA: false, clearA: true);

        // Full-prefix replay after paired-to-single fallback must match bit-for-bit on the next step too.
        var beforeReplayA = host.GetBoneWorldMatrices(a)[0];
        var beforeReplayB = host.GetBoneWorldMatrices(b)[0];
        var beforeReplayVerts = host.Frame.Surface.Snapshot.Vertices.ToArray().Select(v => v.Position).ToArray();
        using var full = host.PrepareReplay(host.CommandCount, token);
        Publish(full, 4);
        Assert.Equal(beforeReplayA, host.GetBoneWorldMatrices(a)[0]);
        Assert.Equal(beforeReplayB, host.GetBoneWorldMatrices(b)[0]);
        Assert.Equal(beforeReplayVerts, host.Frame.Surface.Snapshot.Vertices.ToArray().Select(v => v.Position).ToArray());

        host.Dispose();
        Assert.Equal(new[] { 3, 1, 3, 4, 4 }, completed);
        Assert.All(worlds, world => Assert.Equal(1, world.DisposeCount));
        Assert.Empty(host.CleanupDiagnostics);
        Assert.Equal(oldVertexB, oldFrame.Surface.Snapshot.Vertices[model.Vertices.Count].Position);
        Assert.Equal(.75, oldActors.Single(actor => actor.ObjectId == b).LocalFrame);

        double LocalFrame(Guid id) => host.Actors.Single(actor => actor.ObjectId == id).LocalFrame;

        void Publish(SharedReplaySession.PreparedReplay result, int next)
        {
            Assert.True(result.TryPublish(token));
            Assert.False(result.TryPublish(token));
            Assert.Equal(1, worlds[active].DisposeCount);
            active = next;
        }

        SceneAnimationSession CreateDirectSession() => new(layout.Objects, motions, _ => throw new InvalidOperationException(),
            sharedPhysicsFactory: () => ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null),
            sharedWorldGravity: Vector3.Zero, cancellationToken: token)
        {
            ContinueAfterMotionEnd = true,
            EnableSharedActorClocks = true
        };

        void CompareDirect(bool branchA, bool clearA)
        {
            using var direct = CreateDirectSession();
            direct.StabilizePhysicsAtCurrentFrame(1, token);
            direct.Advance(Tick / 2, token);
            direct.SetActorClock(a, 1, .5, token);
            direct.SetPairedActorClock(b, 2, .25, token);
            direct.Advance(Tick / 2, token);
            if (branchA)
            {
                direct.SetPairedActorClock(a, 0, cancellationToken: token);
                direct.SetPairedActorClock(b, 1, cancellationToken: token);
            }
            else
            {
                direct.SetPairedActorClock(a, 2, cancellationToken: token);
                direct.SetPairedActorClock(b, 0, cancellationToken: token);
            }
            direct.Advance(Tick, token);
            if (clearA)
            {
                direct.ClearActorClock(a, token);
                direct.Advance(Tick, token);
            }

            foreach (var id in new[] { a, b })
                Assert.Equal(direct.GetBoneWorldMatrices(id).ToArray(), host.GetBoneWorldMatrices(id).ToArray());
            Assert.Equal(direct.Frame.Surface.Snapshot.Vertices.ToArray().Select(v => v.Position),
                host.Frame.Surface.Snapshot.Vertices.ToArray().Select(v => v.Position));
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd)]
    [InlineData(ProjectPhysicsBackend.Bullet)]
    public void PairedClockReplayAcrossContactMatchesDirectSessionOnNextSolverStep(ProjectPhysicsBackend backend)
    {
        var token = TestContext.Current.CancellationToken;
        var model = FreeBall();
        var layout = new SceneCompositionEditor();
        var a = layout.Add("a", "a.pmx", ModelRole.Character, Rest(model)).Id;
        var b = layout.Add("b", "b.pmx", ModelRole.Character, Rest(model)).Id;
        layout.SetTransform(b, new(.225f, 0, 0), Quaternion.Identity, 1);
        var idle = new VmdMotion { BoneKeyframes = [new() { BoneName = "root", Frame = 8 }] };
        var worlds = new List<ObservedWorld>();
        using var host = new SharedReplaySession(layout.Objects, [new(a, model, idle), new(b, model, idle)],
            () =>
            {
                var world = new ObservedWorld(ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null));
                worlds.Add(world);
                return world;
            }, Vector3.Zero, cancellationToken: token);

        host.StabilizePhysicsAtCurrentFrame(2, token);
        host.Advance(Tick / 2, token);
        host.SetActorClock(a, 2, 0, token);
        host.SetPairedActorClock(b, 0, .5, token);
        host.ApplyImpulse(a, 0, new(3, 0, 0), default, token);
        host.Advance(1.5 * Tick, token);
        Assert.Equal(4, host.SharedPhysicsStepCount);
        Assert.Equal(.5, host.CurrentFrame);
        Assert.Equal(.75, host.Actors.Single(actor => actor.ObjectId == a).LocalFrame);
        Assert.Equal(.5, host.Actors.Single(actor => actor.ObjectId == b).LocalFrame);

        int cut = host.CommandCount;
        var snapshot = Sample();
        var expectedNext = Follow();
        Assert.True(expectedNext.Body.X > .225f);
        Assert.Equal(1, worlds[0].ImpulseCount);

        using var ready = host.PrepareReplay(cut, token);
        Assert.Equal(2, worlds.Count);
        Assert.True(ready.TryPublish(token));
        Assert.Equal(1, worlds[0].DisposeCount);
        Assert.Equal(snapshot, Sample());
        Assert.Equal(expectedNext, Follow());
        Assert.Equal(1, worlds[1].ImpulseCount);
        Assert.Equal(worlds[0].Steps.ToArray(), worlds[1].Steps.ToArray());

        (Vector3 A, Vector3 B, Vector3 Body, Vector3 Vertex) Sample() =>
            (host.GetBoneWorldMatrices(a)[0].Translation,
                host.GetBoneWorldMatrices(b)[0].Translation,
                worlds[^1].DynamicBodyPosition,
                host.Frame.Surface.Snapshot.Vertices[model.Vertices.Count].Position);

        (Vector3 A, Vector3 B, Vector3 Body, Vector3 Vertex) Follow()
        {
            host.ClearActorClock(b, token);
            Assert.Equal(.5, host.Actors.Single(actor => actor.ObjectId == b).LocalFrame);
            host.Advance(Tick, token);
            Assert.Equal(5, host.SharedPhysicsStepCount);
            Assert.Equal(.75, host.CurrentFrame);
            Assert.Equal(1.25, host.Actors.Single(actor => actor.ObjectId == a).LocalFrame);
            Assert.Equal(.75, host.Actors.Single(actor => actor.ObjectId == b).LocalFrame);
            return Sample();
        }
    }
}
