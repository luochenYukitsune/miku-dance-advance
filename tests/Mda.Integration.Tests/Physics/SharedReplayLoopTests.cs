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

public sealed class SharedReplayLoopTests
{
    private const double Tick = 1d / 120;

    [Fact]
    public void RebuildReplacesALoopWithAClampedClockBeforeChangingActors()
    {
        var token = TestContext.Current.CancellationToken;
        var model = FreeBall();
        var layout = new SceneCompositionEditor();
        var a = layout.Add("a", "a.pmx", ModelRole.Character, Rest(model)).Id;
        var b = layout.Add("b", "b.pmx", ModelRole.Character, Rest(model)).Id;
        layout.SetTransform(b, new(20, 0, 0), Quaternion.Identity, 1);
        var idle = new VmdMotion { BoneKeyframes = [new() { BoneName = "root", Frame = 8 }] };
        using var host = new SharedReplaySession(layout.Objects, [new(a, model, idle), new(b, model, idle)],
            () => ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.BepuMmd, Vector3.Zero, null),
            Vector3.Zero, cancellationToken: token);

        host.SetActorLoop(a, 1, 1.25, 1, cancellationToken: token);
        host.SetActorClock(a, 1, cancellationToken: token);
        host.Advance(Tick, token);
        Assert.Equal(1.25, host.Actors.Single(actor => actor.ObjectId == a).LocalFrame);
        host.ClearActorClock(a, token);
        host.SetActorLoop(b, 2, 2.5, 2, cancellationToken: token);
        using var ready = host.PrepareReplay(5, token);
        Assert.True(ready.TryPublish(token));
        host.Advance(Tick, token);
        Assert.Equal(6, host.CommandCount);
        Assert.Equal(2, host.SharedPhysicsStepCount);
        Assert.Equal(.5, host.CurrentFrame);
        Assert.Equal(.5, host.Actors.Single(actor => actor.ObjectId == a).LocalFrame);
        Assert.Equal(2, host.Actors.Single(actor => actor.ObjectId == b).LocalFrame);
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd)]
    [InlineData(ProjectPhysicsBackend.Bullet)]
    public void LoopReplayRestoresPartialTicksAndRejectsAnAbandonedBranchOfTheSameLength(ProjectPhysicsBackend backend)
    {
        var token = TestContext.Current.CancellationToken;
        var model = FreeBall();
        var layout = new SceneCompositionEditor();
        var a = layout.Add("a", "a.pmx", ModelRole.Character, Rest(model)).Id;
        var b = layout.Add("b", "b.pmx", ModelRole.Character, Rest(model)).Id;
        layout.SetTransform(b, new(20, 0, 0), Quaternion.Identity, 1);
        var push = new VmdMotion { MorphKeyframes = [
            new() { MorphName = "push" }, new() { MorphName = "push", Frame = 1, Weight = 1 }] };
        var idle = new VmdMotion { BoneKeyframes = [new() { BoneName = "root", Frame = 8 }] };
        SceneActorMotion[] motions = [new(a, model, push), new(b, model, idle)];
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
        var initial = host.GetBoneWorldMatrices(a)[0].M41;
        int active = 0;
        host.StabilizePhysicsAtCurrentFrame(1, token);
        Check(1, 0, 0, 0, 0);
        host.Advance(Tick / 2, token);
        Check(2, .125, .125, 0, 0);
        nested = () =>
        {
            nested = null;
            Assert.Throws<InvalidOperationException>(() => host.SetActorLoop(a, .25, .75, 1, .5, token));
        };
        using var before = host.PrepareReplay(2, token);
        Assert.Null(nested);
        Check(2, .125, .125, 0, 0);
        using var edit = new CancellationTokenSource();
        host.SetActorLoop(a, .25, .75, 1, .5, edit.Token);
        edit.Cancel(); // Replays must use their own token.
        Assert.Equal(1, worlds[1].DisposeCount);
        Assert.Equal(0, worlds[1].ImpulseCount);
        Assert.False(before.TryPublish(token));
        Check(3, .125, .5, 0, 0);

        using var after = host.PrepareReplay(3, token);
        var frame = host.Frame;
        var actors = host.Actors;
        void Unchanged()
        {
            Assert.Same(frame, host.Frame);
            Assert.Same(actors, host.Actors);
            Assert.Equal(0, worlds[2].DisposeCount);
            Check(3, .125, .5, 0, 0);
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => host.SetActorLoop(a, .25, .75, 1, .75, token));
        Unchanged();
        Assert.Throws<InvalidOperationException>(() => host.SetActorLoop(b, .25, .75, 1, null, token));
        Unchanged();
        var canceled = new CancellationToken(true);
        Assert.Equal(canceled, Assert.Throws<OperationCanceledException>(
            () => host.SetActorLoop(a, .25, .75, 2, null, canceled)).CancellationToken);
        Unchanged();
        Publish(after, 2);
        Check(3, .125, .5, 0, 0);
        host.Advance(Tick / 2, token);
        Check(4, .25, .625, 5, 0, 5);
        host.SetActorLoop(a, .25, .75, 0, cancellationToken: token);
        Check(5, .25, .625, 5, 0, 5);
        host.Advance(Tick, token);
        Check(6, .5, .625, 10, 0, 5, 0);
        Resume(1);
        Check(8, .75, .375, 18, 0, 5, 0, 3);
        CompareDirect(1, clear: false);
        var oldFrame = host.Frame;
        var oldVertex = oldFrame.Surface.Snapshot.Vertices[0].Position;
        var oldActors = host.Actors;

        using var stale = host.PrepareReplay(8, token);
        using var paused = host.PrepareReplay(6, token);
        Assert.Equal(1, worlds[3].DisposeCount);
        Assert.Equal(new[] { 0f, .625f, 0f, .375f }, worlds[3].Steps.Select(step => step.Impulse));
        Assert.Same(oldFrame, host.Frame);
        Check(8, .75, .375, 18, 0, 5, 0, 3);
        Publish(paused, 4);
        Check(6, .5, .625, 10, 0, 5, 0);
        Resume(.5);
        Check(8, .75, .25, 17, 0, 5, 0, 2);
        using var branch = host.PrepareReplay(8, token);
        // Equal command count, scene time and solver ticks do not identify a branch.
        Assert.False(stale.TryPublish(token));
        Check(8, .75, .25, 17, 0, 5, 0, 2);
        Publish(branch, 5);
        Check(8, .75, .25, 17, 0, 5, 0, 2);
        CompareDirect(.5, clear: false);
        host.ClearActorClock(a, token);
        Check(9, .75, .75, 17, 0, 5, 0, 2);
        host.Advance(Tick, token);
        Check(10, 1, 1, 32, 0, 5, 0, 2, 8);
        CompareDirect(.5, clear: true);

        host.Dispose();
        Assert.Equal(new[] { 1, 1, 4, 4, 4, 5 }, completed);
        Assert.All(worlds, world => Assert.Equal(1, world.DisposeCount));
        Assert.Empty(host.CleanupDiagnostics);
        Assert.Equal(oldVertex, oldFrame.Surface.Snapshot.Vertices[0].Position);
        Assert.Equal(.375, oldActors.Single(actor => actor.ObjectId == a).LocalFrame);

        void Publish(SharedReplaySession.PreparedReplay result, int next)
        {
            Assert.True(result.TryPublish(token));
            Assert.False(result.TryPublish(token));
            Assert.Equal(1, worlds[active].DisposeCount);
            active = next;
        }

        void Resume(double speed)
        {
            host.SetActorLoop(a, .25, .75, speed, cancellationToken: token);
            Check(7, .5, .625, 10, 0, 5, 0);
            host.Advance(Tick, token);
        }

        // Unit mass, no damping. Each tick adds its impulse to velocity, then integrates.
        // Express impulse in eighths and displacement in eighths of a tick at unit speed.
        void Check(int count, double scene, double local, int displacement, params int[] kicks)
        {
            Assert.False(host.IsFaulted);
            Assert.Equal(count, host.CommandCount);
            Assert.Equal(scene, host.CurrentFrame);
            Assert.Equal(local, host.Actors.Single(actor => actor.ObjectId == a).LocalFrame);
            Assert.Equal(scene, host.Actors.Single(actor => actor.ObjectId == b).LocalFrame);
            Assert.Equal(kicks.Length, host.SharedPhysicsStepCount);
            Assert.Equal(kicks.Length, completed[active]);
            var world = worlds[active];
            Assert.Equal(0, world.DisposeCount);
            Assert.Equal(kicks.Select(k => k / 8f), world.Steps.Select(step => step.Impulse));
            Assert.Equal(kicks.Count(k => k != 0), world.ImpulseCount);
            Assert.InRange(Math.Abs(host.GetBoneWorldMatrices(a)[0].M41 - initial - displacement * Tick / 8), 0, 1e-5);
        }

        void CompareDirect(double speed, bool clear)
        {
            using var scene = new SceneAnimationSession(layout.Objects, motions, _ => throw new InvalidOperationException(),
                sharedPhysicsFactory: () => ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null),
                sharedWorldGravity: Vector3.Zero, cancellationToken: token) { ContinueAfterMotionEnd = true, EnableSharedActorClocks = true };
            scene.StabilizePhysicsAtCurrentFrame(1, token);
            scene.Advance(Tick / 2, token);
            scene.SetActorLoop(a, .25, .75, 1, .5, token);
            scene.Advance(Tick / 2, token);
            scene.SetActorLoop(a, .25, .75, 0, cancellationToken: token);
            scene.Advance(Tick, token);
            scene.SetActorLoop(a, .25, .75, speed, cancellationToken: token);
            scene.Advance(Tick, token);
            if (clear)
            {
                scene.ClearActorClock(a, token);
                scene.Advance(Tick, token);
            }
            foreach (var id in new[] { a, b })
                Assert.Equal(scene.GetBoneWorldMatrices(id).ToArray(), host.GetBoneWorldMatrices(id).ToArray());
            Assert.Equal(scene.Frame.Surface.Snapshot.Vertices.ToArray().Select(v => v.Position),
                host.Frame.Surface.Snapshot.Vertices.ToArray().Select(v => v.Position));
        }
    }
}
