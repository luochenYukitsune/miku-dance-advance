// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Formats;
using static Mda.Integration.Tests.RealtimeMotionBoundaryTests;
using Yukiori.Physics.Runtime;
using Yukiori.Physics;
using Yukiori.Physics.Bepu;
using Yukiori.Physics.Bullet;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class SharedCharacterPhysicsTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void PairedClocksChargeEachMovingActorOncePerWorldTick(bool split, bool fasterB)
    {
        const double h = CharacterPhysicsSession.FixedStepSeconds;
        var token = split ? TestContext.Current.CancellationToken : CancellationToken.None;
        var layout = new SceneCompositionEditor();
        var ball = Ball(0, Vector3.Zero, PmxRigidBodyOperation.Dynamic, collisionGroup: 0);
        var first = FreeBall(ball, 8);
        var second = FreeBall(ball, -8);
        var a = layout.Add("a", "a.pmx", ModelRole.Character, Rest(first)).Id;
        var b = layout.Add("b", "b.pmx", ModelRole.Character, Rest(second)).Id;
        layout.SetTransform(b, Vector3.UnitX, Quaternion.Identity, 1);
        var motion = new VmdMotion { MorphKeyframes = [
            new() { MorphName = "push" }, new() { MorphName = "push", Frame = 1, Weight = 1 }] };
        var world = new RealtimeRosterTests.TraceWorld();
        using var scene = new SceneAnimationSession(layout.Objects, [new(a, first, motion), new(b, second, motion)],
            _ => throw new InvalidOperationException(), sharedPhysicsFactory: () => world,
            sharedWorldGravity: Vector3.Zero, cancellationToken: token)
            { ContinueAfterMotionEnd = true, EnableSharedActorClocks = true };
        int slotA = world.Added[0], slotB = world.Added[1];

        scene.SetActorClock(a, 2, 0, token);
        scene.Advance(h / 2, token);
        var held = scene.Frame;
        Assert.Throws<InvalidOperationException>(() => scene.SetActorClock(b, fasterB ? 2 : 1, fasterB ? 0 : .25, token));
        Assert.Same(held, scene.Frame);
        scene.SetPairedActorClock(b, fasterB ? 2 : 1, fasterB ? 0 : .25, token);
        scene.Advance(0, token);
        Check(1, 2, fasterB ? 0 : 2);
        Advance(2);
        Check(3, 6, 4);
        CheckBall(a, slotA, 0, 4 * h);
        CheckBall(b, slotB, first.Vertices.Count, 1 - (fasterB ? 2 : 3) * h);

        scene.SetPairedActorClock(a, 0, cancellationToken: token);
        Advance(1);
        Check(4, 6, fasterB ? 6 : 5);
        CheckBall(a, slotA, 0, 8 * h);
        CheckBall(b, slotB, first.Vertices.Count, 1 - (fasterB ? 10 : 11) * h);
        scene.SetPairedActorClock(a, 1, cancellationToken: token);
        Advance(1);
        Check(5, 7, fasterB ? 8 : 6);
        scene.ClearActorClock(b, token);
        Check(5, 7, 5);
        Advance(5);
        Check(10, 8, 8);

        // Unit masses. Both B histories reach -8 after tick two, but travel different distances.
        Assert.Equal([(1, slotA, 4f), (1, slotB, fasterB ? -2f : -3f), (2, slotB, fasterB ? -6f : -5f),
            (3, slotA, 8f), (3, slotB, -6f), (4, slotB, -8f)], world.Kicks);
        Assert.All(world.Ticks, slots => Assert.Equal([slotA, slotB], slots));
        CheckBall(a, slotA, 0, (4 + 4 + 12 * 3) * h);
        CheckBall(b, slotB, first.Vertices.Count, 1 - ((fasterB ? 2 : 3) + 8 + 14 + 22 * 2) * h);
        scene.Dispose();
        Assert.Equal(1, world.Disposals);

        void Advance(int halves)
        {
            if (split)
                for (int i = 0; i < halves; i++) scene.Advance(h / 2, token);
            else scene.Advance(halves * h / 2, token);
        }

        // One half tick is one eighth of a motion frame.
        void Check(int time, int localA, int localB)
        {
            Assert.Equal(time / 8d, scene.CurrentFrame);
            Assert.Equal(localA / 8d, scene.Actors.Single(actor => actor.ObjectId == a).LocalFrame);
            Assert.Equal(localB / 8d, scene.Actors.Single(actor => actor.ObjectId == b).LocalFrame);
            Assert.Equal(time / 2, scene.SharedPhysicsStepCount);
            Assert.Equal(time / 2, world.Ticks.Count);
        }

        void CheckBall(Guid id, int slot, int vertex, double expected)
        {
            RealtimeRosterTests.Near(expected, world.GetBodyWorldTransform(slot).M41);
            float x = scene.GetBoneWorldMatrices(id)[0].M41;
            RealtimeRosterTests.Near(expected, x);
            Assert.Equal(x, scene.Frame.Surface.Snapshot.GetVertex(vertex).Position.X);
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.Bullet)]
    [InlineData(ProjectPhysicsBackend.BepuMmd)]
    public void CharactersCollideAcrossMembershipAndMasksExcludeContacts(ProjectPhysicsBackend selected)
    {
        float contact = Separation(selected, ushort.MaxValue), excluded = Separation(selected, 0);
        Assert.True(contact > .95f, $"Contact separation {contact}");
        Assert.InRange(excluded, .49f, .51f);
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.Bullet)]
    [InlineData(ProjectPhysicsBackend.BepuMmd)]
    public void RemovingOneActorKeepsOtherMomentumAndStableLocalMapping(ProjectPhysicsBackend selected)
    {
        using var world = new SharedCharacterPhysicsSession(ProjectPhysicsRuntime.CreateRigid(selected, Vector3.Zero, null));
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        world.AddActor(a, Definition(), Matrix4x4.Identity, [Matrix4x4.Identity]);
        world.AddActor(b, Definition(), Matrix4x4.CreateTranslation(10, 0, 0), [Matrix4x4.Identity]);
        SharedPhysicsActorSample[] sample = [new(a, [Matrix4x4.Identity]) { Impulses = [new(0, false, Vector3.UnitX, Vector3.Zero)] },
            new(b, [Matrix4x4.Identity])];
        world.Step(sample);
        float before = world.GetBodyWorldTransform(a, 0).Translation.X;
        world.RemoveActor(b);
        world.Step([new(a, [Matrix4x4.Identity])]);
        float after = world.GetBodyWorldTransform(a, 0).Translation.X;
        Assert.InRange(after - before, .0082f, .0085f);
        Assert.Throws<ArgumentException>(() => world.GetBodyWorldTransform(b, 0));
    }

    [Fact]
    public void FrozenActorRemainsAtItsPhysicalPoseWhileAnotherContinues()
    {
        using var world = new SharedCharacterPhysicsSession(new BulletCharacterPhysicsBackend(new(0, -12, 0), null));
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        world.AddActor(a, Definition(), Matrix4x4.Identity, [Matrix4x4.Identity]);
        world.AddActor(b, Definition(), Matrix4x4.CreateTranslation(10, 0, 0), [Matrix4x4.Identity]);
        var result = world.Step([new(a, [Matrix4x4.Identity]), new(b, [Matrix4x4.Identity])]);
        var frozen = result[a];
        for (int i = 0; i < 10; i++) result = world.Step([new(a, frozen) { Frozen = true }, new(b, [Matrix4x4.Identity])]);
        Assert.Equal(frozen, result[a]);
        Assert.True(result[b][0].Translation.Y < frozen[0].Translation.Y - .02f);
        Assert.Equal(11, world.StepCount);
    }

    [Fact]
    public void NonRigidPlacementIsRejectedWithoutChangingLiveBodies()
    {
        using var world = new SharedCharacterPhysicsSession(new BulletCharacterPhysicsBackend(Vector3.Zero, null));
        var a = Guid.NewGuid(); world.AddActor(a, Definition(), Matrix4x4.Identity, [Matrix4x4.Identity]);
        Assert.Throws<ArgumentException>(() => world.AddActor(Guid.NewGuid(), Definition(), Matrix4x4.CreateScale(2), [Matrix4x4.Identity]));
        Assert.Equal(Matrix4x4.Identity, world.GetBodyWorldTransform(a, 0));
        Assert.Single(world.ActorIds);
    }

    [Fact]
    public void RotatedPlacementPreservesModelSpaceBoneReflectionWithoutEulerConversion()
    {
        using var world = new SharedCharacterPhysicsSession(new BulletCharacterPhysicsBackend(Vector3.Zero, null));
        var id = Guid.NewGuid();
        var placement = Matrix4x4.CreateRotationZ(.73f) * Matrix4x4.CreateRotationX(-.29f) * Matrix4x4.CreateTranslation(7, -2, 4);
        var local = Matrix4x4.CreateRotationY(.47f) * Matrix4x4.CreateTranslation(1, 2, 3);
        world.AddActor(id, Definition(), placement, [local]);
        var result = world.Step([new(id, [local])]);
        Assert.InRange(Vector3.Distance(local.Translation, result[id][0].Translation), 0, 2e-5f);
        Assert.InRange(Vector3.Distance(Vector3.Transform(Vector3.UnitX, local), Vector3.Transform(Vector3.UnitX, result[id][0])), 0, 2e-5f);
        Assert.InRange(Vector3.Distance(Vector3.Transform(local.Translation, placement), world.GetBodyWorldTransform(id, 0).Translation), 0, 2e-5f);
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.Bullet)]
    [InlineData(ProjectPhysicsBackend.BepuMmd)]
    public void PerBoneDisableFollowsAnimationAndRestoresWithoutOldMomentum(ProjectPhysicsBackend selected)
    {
        using var world = new SharedCharacterPhysicsSession(ProjectPhysicsRuntime.CreateRigid(selected, Vector3.Zero, null));
        var id = Guid.NewGuid(); world.AddActor(id, Definition(), Matrix4x4.Identity, [Matrix4x4.Identity]);
        world.Step([new(id, [Matrix4x4.Identity]) { Impulses = [new(0, false, new(120, 0, 0), Vector3.Zero)] }]);
        var disabled = new HashSet<int> { 0 }; var target = Matrix4x4.CreateTranslation(3, 2, 1);
        var result = world.Step([new(id, [target]) { DisabledBoneIndices = disabled }]);
        Assert.Equal(target, result[id][0]); Assert.Equal(target, world.GetBodyWorldTransform(id, 0));
        result = world.Step([new(id, [target])]);
        Assert.Equal(target, result[id][0]);
    }

    [Fact]
    public void ReplacingActorKeepsUnrelatedBodyMomentum()
    {
        using var world = new SharedCharacterPhysicsSession(new BulletCharacterPhysicsBackend(Vector3.Zero, null));
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        world.AddActor(a, Definition(), Matrix4x4.Identity, [Matrix4x4.Identity]);
        world.AddActor(b, Definition(), Matrix4x4.CreateTranslation(10, 0, 0), [Matrix4x4.Identity]);
        world.Step([new(a, [Matrix4x4.Identity]) { Impulses = [new(0, false, Vector3.UnitX, Vector3.Zero)] }, new(b, [Matrix4x4.Identity])]);
        float before = world.GetBodyWorldTransform(a, 0).Translation.X;
        world.ReplaceActor(b, Definition(), Matrix4x4.CreateTranslation(20, 0, 0), [Matrix4x4.Identity]);
        world.Step([new(a, [Matrix4x4.Identity]), new(b, [Matrix4x4.Identity])]);
        Assert.InRange(world.GetBodyWorldTransform(a, 0).Translation.X - before, .0082f, .0085f);
        Assert.Equal(2, world.StepCount);
    }

    [Fact]
    public void FrozenUnboundDynamicColliderKeepsItsSimulatedPoseAndFollowsOnlyRootDelta()
    {
        using var world = new SharedCharacterPhysicsSession(new BulletCharacterPhysicsBackend(new(0, -12, 0), null));
        var id = Guid.NewGuid(); var original = Definition();
        var unbound = new CharacterPhysicsDefinition(original.Bones, [original.Bodies[0] with { BoneIndex = -1 }], []);
        world.AddActor(id, unbound, Matrix4x4.CreateTranslation(7, 0, 0), [Matrix4x4.Identity]);
        for (int i = 0; i < 12; i++) world.Step([new(id, [Matrix4x4.Identity])]);
        var fallen = world.GetBodyWorldTransform(id, 0);
        Assert.True(fallen.M42 < -.05f);
        world.Step([new(id, [Matrix4x4.Identity]) { Frozen = true }]);
        Assert.Equal(fallen, world.GetBodyWorldTransform(id, 0));
        world.Step([new(id, [Matrix4x4.CreateTranslation(3, 0, 0)]) { Frozen = true }]);
        Assert.InRange(Vector3.Distance(fallen.Translation + new Vector3(3, 0, 0), world.GetBodyWorldTransform(id, 0).Translation), 0, 1e-5f);
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd)]
    [InlineData(ProjectPhysicsBackend.Bullet)]
    public void SharedClockSwitchesIkAndVisibilityAtTheLocalContactKey(ProjectPhysicsBackend backend)
        => CheckLocalContact(backend, paired: false);

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd)]
    [InlineData(ProjectPhysicsBackend.Bullet)]
    public void PairedClockKeepsThePausedBallInContactWithTheMovingTip(ProjectPhysicsBackend backend)
        => CheckLocalContact(backend, paired: true);

    private static void CheckLocalContact(ProjectPhysicsBackend backend, bool paired)
    {
        // The tip starts at Y. Switching IK off puts it at X, overlapping the other
        // actor's free sphere by .05. The mask control has the same authored motion.
        foreach (bool collide in new[] { false, true })
        {
            var whole = Play(collide, split: false);
            var split = Play(collide, split: true);
            Assert.Equal(whole, split);
        }

        (Vector3 Tip, float FreeX)[] Play(bool collide, bool split)
        {
            var token = split ? TestContext.Current.CancellationToken : CancellationToken.None;
            var tip = IkRig([Ball(1, Vector3.UnitX, PmxRigidBodyOperation.Static,
                collide ? ushort.MaxValue : (ushort)0)]);
            var ball = FreeBall(center: new(1.15f, 0, 0));
            var layout = new SceneCompositionEditor();
            var a = layout.Add("tip", "tip.pmx", ModelRole.Character, Rest(tip));
            var b = layout.Add("ball", "ball.pmx", ModelRole.Character, Rest(ball));
            var turn = new VmdMotion { IkKeyframes = [
                new() { Visible = true, Switches = [new("goal", true)] },
                new() { Frame = 1, Visible = false, Switches = [new("goal", false)] }] };
            var idle = new VmdMotion { BoneKeyframes = [new() { BoneName = "root", Frame = 8 }] };
            var world = new ObservedWorld(ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null));
            using var scene = new SceneAnimationSession(layout.Objects, [new(a.Id, tip, turn), new(b.Id, ball, idle)],
                _ => throw new InvalidOperationException(), sharedPhysicsFactory: () => world, cancellationToken: token)
                { ContinueAfterMotionEnd = true, EnableSharedActorClocks = true };

            scene.SetActorClock(a.Id, 0, cancellationToken: token);
            scene.StabilizePhysicsAtCurrentFrame(2, token);
            scene.Advance(2d / 120, token);
            Assert.Equal(0, scene.Actors[0].LocalFrame);
            Assert.Equal(.5, scene.Actors[1].LocalFrame);
            if (paired)
            {
                scene.SetPairedActorClock(b.Id, 0, cancellationToken: token);
                scene.SetPairedActorClock(a.Id, 2, cancellationToken: token);
            }
            else scene.SetActorClock(a.Id, 2, cancellationToken: token);
            if (split)
            {
                scene.Advance(1.5 / 120, token);
                Assert.Equal(.75, scene.Actors[0].LocalFrame);
                Assert.True(scene.Actors[0].Visible);
                Assert.InRange(Vector3.Distance(Vector3.UnitY, scene.GetBoneWorldMatrices(a.Id)[1].Translation), 0, 1e-5f);
                scene.Advance(.5 / 120, token);
            }
            else scene.Advance(2d / 120, token);
            Assert.Equal(1, scene.CurrentFrame);
            Assert.False(scene.Actors[0].Visible);
            Assert.InRange(Vector3.Distance(Vector3.UnitX, scene.GetBoneWorldMatrices(a.Id)[1].Translation), 0, 1e-5f);
            scene.Advance(2d / 120, token);
            Assert.Equal(1, scene.Actors[0].LocalFrame);
            if (paired) Assert.Equal(.5, scene.Actors[1].LocalFrame);
            else Assert.Equal(1.5, scene.Actors[1].LocalFrame);
            Assert.Equal(8, scene.SharedPhysicsStepCount);
            Assert.Equal(8, world.ContactSteps.Count);
            Assert.All(world.ContactSteps, (step, i) =>
            {
                Assert.InRange(Vector3.Distance(i < 5 ? Vector3.UnitY : Vector3.UnitX, step.Tip), 0, 1e-5f);
                if (i < 5 || !collide) Assert.Equal(1.15f, step.FreeX);
            });
            if (collide) Assert.True(world.ContactSteps[^1].FreeX > 1.15001f);
            return world.ContactSteps.ToArray();
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd)]
    [InlineData(ProjectPhysicsBackend.Bullet)]
    public void SharedClockChargesImpulsesOnlyOnActiveLocalTicksThroughTheLastKey(ProjectPhysicsBackend backend)
    {
        foreach (double speed in new[] { Math.BitDecrement(4d), 4d, Math.BitIncrement(4d) })
        {
            using var scene = Create(out var world, out var id);
            scene.SetActorClock(id, speed, cancellationToken: TestContext.Current.CancellationToken);
            scene.Advance(2d / 120, TestContext.Current.CancellationToken);
            Assert.Equal(new[] { speed <= 4 ? 1f : 0f, 0f }, world.Steps.Select(s => s.Impulse));
        }

        // A half tick is already pending when the rate changes. All three
        // displays pay the tick at .25, mapped to the last local frame 1.
        const double half = 1d / 240;
        foreach (double tail in new[] { Math.BitDecrement(half), half, Math.BitIncrement(Math.BitIncrement(half)) })
        {
            using var scene = Create(out var world, out var id);
            scene.Advance(half, TestContext.Current.CancellationToken);
            scene.SetActorClock(id, 4, .5, TestContext.Current.CancellationToken);
            Assert.Empty(world.Steps);
            scene.Advance(tail, TestContext.Current.CancellationToken);
            double display = ExpectedFrame(0, [half, tail]);
            Assert.Equal(display, scene.CurrentFrame);
            Assert.Equal(Math.Min(1, display * 4), scene.Actors[0].LocalFrame);
            Assert.Equal(1, Assert.Single(world.Steps).Impulse);
            scene.Advance(1d / 120, TestContext.Current.CancellationToken);
            Assert.Equal(2, world.Steps.Count);
            Assert.Equal(0, world.Steps[1].Impulse);
        }

        // Four paused ticks, then four half-speed ticks from .5 to 1.
        // The fractional display and two warmup ticks cannot charge the solver.
        Assert.Equal(Play(false), Play(true));

        float Play(bool split)
        {
            var token = split ? TestContext.Current.CancellationToken : CancellationToken.None;
            using var scene = Create(out var world, out var id);
            scene.SetActorClock(id, 0, .5, token);
            scene.StabilizePhysicsAtCurrentFrame(2, token);
            scene.Advance(4d / 120, token);
            scene.SetActorClock(id, .5, cancellationToken: token);
            if (split) scene.Advance(.5 / 120, token);
            scene.Advance((split ? 4.5 : 5) / 120, token);
            Assert.Equal(1, scene.Actors[0].LocalFrame);
            Assert.Equal(2.25, scene.Actors[1].LocalFrame);
            Assert.Equal(11, scene.SharedPhysicsStepCount);
            Assert.Equal(4, world.ImpulseCount);
            float[] impulses = world.Steps.Select(s => s.Impulse).ToArray();
            Assert.Equal(new float[] { 0, 0, 0, 0, 0, 0, .625f, .75f, .875f, 1, 0 }, impulses);
            float x = world.GetBodyWorldTransform(world.ImpulseBody).M41;
            Assert.True(x > 0);
            scene.ClearActorClock(id, token);
            Assert.Equal(11, scene.SharedPhysicsStepCount);
            Assert.Equal(4, world.ImpulseCount);
            return x;
        }

        SceneAnimationSession Create(out ObservedWorld world, out Guid id)
        {
            var model = FreeBall();
            var layout = new SceneCompositionEditor();
            var a = layout.Add("a", "a.pmx", ModelRole.Character, Rest(model));
            var b = layout.Add("b", "b.pmx", ModelRole.Character, Rest(model));
            layout.SetTransform(b.Id, new(10, 0, 0), Quaternion.Identity, 1);
            var push = new VmdMotion { MorphKeyframes = [
                new() { MorphName = "push", Weight = 0 }, new() { MorphName = "push", Frame = 1, Weight = 1 }] };
            var idle = new VmdMotion { BoneKeyframes = [new() { BoneName = "root", Frame = 8 }] };
            var shared = new ObservedWorld(ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null));
            world = shared;
            id = a.Id;
            return new SceneAnimationSession(layout.Objects, [new(a.Id, model, push), new(b.Id, model, idle)],
                _ => throw new InvalidOperationException(), sharedPhysicsFactory: () => shared,
                cancellationToken: TestContext.Current.CancellationToken)
                { ContinueAfterMotionEnd = true, EnableSharedActorClocks = true };
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd)]
    [InlineData(ProjectPhysicsBackend.Bullet)]
    public void ReplayAcrossContactKeepsBothTrajectoriesAndChargesTheKickOnce(ProjectPhysicsBackend backend)
    {
        var token = TestContext.Current.CancellationToken;
        var model = FreeBall();
        var layout = new SceneCompositionEditor();
        var a = layout.Add("a", "a.pmx", ModelRole.Character, Rest(model));
        var b = layout.Add("b", "b.pmx", ModelRole.Character, Rest(model));
        layout.SetTransform(b.Id, new(.225f, 0, 0), Quaternion.Identity, 1);
        var idle = new VmdMotion { BoneKeyframes = [new() { BoneName = "root", Frame = 8 }] };
        var worlds = new List<ObservedWorld>();
        using var host = new SharedReplaySession(layout.Objects, [new(a.Id, model, idle), new(b.Id, model, idle)],
            () =>
            {
                worlds.Add(new(ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null)));
                return worlds[^1];
            }, Vector3.Zero, cancellationToken: token);

        host.StabilizePhysicsAtCurrentFrame(3, token);
        host.ApplyImpulse(a.Id, 0, new(3, 0, 0), default, token);
        host.Advance(1.5 / 120, token);
        host.SetActorClock(b.Id, 0, cancellationToken: token);
        host.Advance(2d / 120, token);
        Assert.Equal(6, host.SharedPhysicsStepCount);
        Assert.Equal(.875, host.CurrentFrame);
        Assert.Equal(.375, host.Actors[1].LocalFrame);
        int cut = host.CommandCount;
        var before = Sample();
        var expected = Follow();
        Assert.True(expected[^1].Body.X > .225f);
        Assert.Equal(1, worlds[0].ImpulseCount);
        using var ready = host.PrepareReplay(cut, token);
        Assert.Equal(2, worlds.Count);
        Assert.True(ready.TryPublish(token));
        Assert.Equal(before, Sample());
        Assert.Equal(expected, Follow());
        Assert.Equal(1, worlds[1].ImpulseCount);
        Assert.Equal(worlds[0].Steps.ToArray(), worlds[1].Steps.ToArray());

        (Vector3 A, Vector3 B, Vector3 Body, Vector3 Vertex) Sample() =>
            (host.GetBoneWorldMatrices(a.Id)[0].Translation, host.GetBoneWorldMatrices(b.Id)[0].Translation,
                worlds[^1].DynamicBodyPosition, host.Frame.Surface.Snapshot.Vertices[model.Vertices.Count].Position);

        (Vector3 A, Vector3 B, Vector3 Body, Vector3 Vertex)[] Follow()
        {
            host.Advance(.5 / 120, token);
            var next = Sample();
            Assert.Equal(7, host.SharedPhysicsStepCount);
            Assert.Equal(.375, host.Actors[1].LocalFrame);
            host.SetActorClock(b.Id, .5, cancellationToken: token);
            host.Advance(4d / 120, token);
            Assert.Equal(.875, host.Actors[1].LocalFrame);
            var last = Sample();
            host.ClearActorClock(b.Id, token);
            Assert.Equal(2, host.Actors[1].LocalFrame);
            host.Advance(1d / 120, token);
            Assert.Equal(12, host.SharedPhysicsStepCount);
            return [next, last, Sample()];
        }
    }

    [Fact]
    public void ReplayRejectsBackendSubstitutionBeforePlayingAnyInputs()
    {
        var token = TestContext.Current.CancellationToken;
        var model = FreeBall();
        var layout = new SceneCompositionEditor();
        var a = layout.Add("a", "a.pmx", ModelRole.Character, Rest(model));
        var b = layout.Add("b", "b.pmx", ModelRole.Character, Rest(model));
        var motion = new VmdMotion { BoneKeyframes = [new() { BoneName = "root", Frame = 8 }] };
        var live = new ObservedWorld(ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.BepuMmd, Vector3.Zero, null));
        var changed = new ObservedWorld(ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.Bullet, Vector3.Zero, null));
        var worlds = new Queue<ObservedWorld>([live, changed]);
        using var host = new SharedReplaySession(layout.Objects, [new(a.Id, model, motion), new(b.Id, model, motion)],
            worlds.Dequeue, Vector3.Zero, cancellationToken: token);
        host.Advance(1d / 120, token);
        var frame = host.Frame;
        Assert.Throws<InvalidOperationException>(() => host.PrepareReplay(1, token));
        Assert.Empty(changed.Steps);
        Assert.Same(frame, host.Frame);
        host.Advance(1d / 120, token);
        Assert.Equal(2, live.Steps.Count);
    }

    public enum Membership { Keep, Remove, Rebind }

    [Theory]
    [InlineData(Membership.Keep, true)]
    [InlineData(Membership.Keep, false)]
    [InlineData(Membership.Remove, true)]
    [InlineData(Membership.Remove, false)]
    [InlineData(Membership.Rebind, true)]
    [InlineData(Membership.Rebind, false)]
    public void MotionMembershipPreservesMomentumAndPendingTickAfterContact(Membership membership, bool collide)
    {
        var stepwise = PlayMembership(membership, collide, split: true);
        Assert.Equal(stepwise, PlayMembership(membership, collide, split: false));
    }

    private static (float A, float B) PlayMembership(Membership membership, bool collide, bool split)
    {
        const double h = CharacterPhysicsSession.FixedStepSeconds;
        const float spacing = .575f;
        var token = TestContext.Current.CancellationToken;
        var layout = new SceneCompositionEditor();
        const byte groupA = 2, groupB = 5;
        var a = AddBall(layout, "a", groupA, collide ? (ushort)(1 << groupB) : (ushort)0, mass: 2, kick: 6, key: 7);
        var b = AddBall(layout, "b", groupB, 1 << groupA, mass: 1, kick: -3, key: 6);
        int vertexB = a.Model.Vertices.Count;
        layout.SetTransform(b.ObjectId, new(spacing, 0, 0), Quaternion.Identity, 1);
        var world = new ObservedWorld(ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.BepuMmd, Vector3.Zero, null));
        using var scene = new SceneAnimationSession(layout.Objects, [a, b], _ => throw new InvalidOperationException(),
            sharedPhysicsFactory: () => world, sharedWorldGravity: Vector3.Zero, cancellationToken: token)
            { ContinueAfterMotionEnd = true, EnableSharedActorClocks = true };

        AdvanceToHalfTickAfterContact(scene, world, a.ObjectId, b.ObjectId, token);

        // Three free ticks at 6/2, then an elastic impact (1,4) or masked pass-through (3,0).
        float speedA = collide ? 1 : 3, speedB = collide ? 4 : 0;
        var before = scene.Frame.Surface.Snapshot;
        var oldBones = scene.GetBoneWorldMatrices(b.ObjectId);
        float oldB = oldBones[0].M41;
        Near(spacing + speedB * (float)h, oldB);
        float oldA = BoneAndVertexX(a, 0);
        Near((9 + speedA) * (float)h, oldA);
        int oldSlotB = Assert.Single(world.AddedBodies, item => item.X == spacing).Slot;
        if (membership != Membership.Keep)
        {
            scene.ClearMotion(b.ObjectId);
            scene.Advance(0, token);
            Assert.Equal(2, scene.Actors.Count);
            Assert.False(scene.Actors[1].HasMotion);
            Assert.False(scene.Actors[1].PhysicsEnabled);
            Assert.Equal(spacing, scene.Frame.Surface.Snapshot.GetVertex(vertexB).Position.X);
            Assert.Throws<InvalidOperationException>(() => scene.GetBoneWorldMatrices(b.ObjectId));
            Assert.Equal(oldSlotB, Assert.Single(world.RemovedBodies));
            Assert.Equal(oldA, BoneAndVertexX(a, 0));
        }
        Assert.Equal(1.125, scene.CurrentFrame);
        Assert.Equal(7, scene.SharedPhysicsStepCount);
        scene.Advance(h / 2, token);
        Assert.Equal(8, scene.SharedPhysicsStepCount);
        float startA = BoneAndVertexX(a, 0);
        Near(oldA + speedA * (float)h, startA);
        if (membership == Membership.Rebind)
        {
            scene.BindMotion(b, token);
            Assert.Equal(1.25, scene.Actors[1].LocalFrame);
            Assert.True(scene.Actors[1].PhysicsEnabled);
            Assert.Equal(spacing, BoneAndVertexX(b, vertexB));
            Assert.Equal(startA, BoneAndVertexX(a, 0));
            Assert.Equal(8, scene.SharedPhysicsStepCount);
        }
        if (membership != Membership.Keep)
            Assert.Throws<ArgumentOutOfRangeException>(() => world.GetBodyWorldTransform(oldSlotB));

        if (split)
        {
            for (int i = 0; i < 4; i++) scene.Advance(h, token);
        }
        else scene.Advance(4 * h, token);
        Assert.Equal(2.25, scene.CurrentFrame);
        Assert.Equal(12, scene.SharedPhysicsStepCount);
        Assert.Equal(12, world.Steps.Count);
        Assert.Equal(1, world.ImpulseCount);
        float endA = BoneAndVertexX(a, 0);
        float endB = membership == Membership.Remove
            ? scene.Frame.Surface.Snapshot.GetVertex(vertexB).Position.X
            : BoneAndVertexX(b, vertexB);
        if (membership == Membership.Rebind && collide)
        {
            // Contact redistributes momentum. Only A brings momentum into this new pair.
            Assert.True(endB > spacing);
            Near(2 * speedA * 4 * (float)h, 2 * (endA - startA) + (endB - spacing));
        }
        else
        {
            Near(startA + 4 * speedA * (float)h, endA);
            Near(membership == Membership.Keep ? oldB + 5 * speedB * (float)h : spacing, endB);
        }
        scene.Dispose();
        Assert.Equal(1, world.DisposeCount);
        Assert.Equal(1, world.Initializations);
        Assert.Equal(membership == Membership.Rebind ? 3 : 2, world.AddedBodies.Count);
        Assert.Empty(scene.CleanupDiagnostics);
        Assert.Equal(world.AddedBodies.Select(item => item.Slot).Order(), world.RemovedBodies.Order());
        Assert.Equal(oldB, oldBones[0].M41);
        Assert.Equal(oldA, before.GetVertex(0).Position.X);
        Assert.Equal(oldB, before.GetVertex(vertexB).Position.X);
        return (endA, endB);

        float BoneAndVertexX(SceneActorMotion actor, int vertex)
        {
            float x = scene.GetBoneWorldMatrices(actor.ObjectId)[0].M41;
            Assert.Equal(x, scene.Frame.Surface.Snapshot.GetVertex(vertex).Position.X);
            return x;
        }

        static void Near(float expected, float actual) => Assert.InRange(MathF.Abs(expected - actual), 0, 1e-6f);
    }

    private static void AdvanceToHalfTickAfterContact(SceneAnimationSession scene, ObservedWorld world,
        Guid a, Guid b, CancellationToken token)
    {
        const double h = CharacterPhysicsSession.FixedStepSeconds;
        // The first tick hits A's +6 key. Release its clock before holding B's motion at .625.
        scene.StabilizePhysicsAtCurrentFrame(3, token);
        scene.SetActorClock(a, 4, 6, token);
        scene.Advance(2.5 * h, token);
        scene.ClearActorClock(a, token);
        scene.SetActorClock(b, 0, cancellationToken: token);
        scene.Advance(1.5 * h, token);
        Assert.Equal(.625, scene.Actors[1].LocalFrame);
        var held = scene.Frame;
        var actors = scene.Actors;
        Assert.Throws<InvalidOperationException>(() => scene.ClearMotion(b));
        Assert.Same(held, scene.Frame);
        Assert.Same(actors, scene.Actors);
        Assert.Empty(world.RemovedBodies);
        scene.ClearActorClock(b, token);
        scene.Advance(h / 2, token);
    }

    private static SceneActorMotion AddBall(SceneCompositionEditor layout, string name, byte group, ushort mask,
        float mass, float kick, uint key)
    {
        var model = FreeBall(new PmxRigidBody
        {
            Name = name, EnglishName = "", BoneIndex = 0, Group = group, CollisionGroup = mask,
            Shape = PmxRigidBodyShape.Sphere, ShapeSize = new(.25f), Translation = default, Rotation = default,
            Mass = mass, TranslationDamping = 0, RotationDamping = 0, Repulsion = 1, Friction = 0,
            Operation = PmxRigidBodyOperation.Dynamic
        }, kick);
        var actor = layout.Add(name, name + ".pmx", ModelRole.Character, Rest(model));
        return new(actor.Id, model, new VmdMotion
        {
            BoneKeyframes = [new() { BoneName = "root", Frame = 30 }],
            MorphKeyframes = [new() { MorphName = "push", Frame = key - 1 },
                new() { MorphName = "push", Frame = key, Weight = 1 }, new() { MorphName = "push", Frame = key + 1 }]
        });
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void CoupledFaceTransfersMomentumBetweenActors(bool clothAllows, bool ballAllows)
    {
        const byte clothGroup = 1, ballGroup = 2;
        const float radius = .2f, margin = .01f, kick = -4;
        const double tick = 1d / 120;
        var token = TestContext.Current.CancellationToken;
        Vector3[] face = [new(0, 3, -2), new(0, 0, 4), new(0, -3, -2)];
        var cloth = FreeFace(face, clothGroup, clothAllows ? (ushort)(1 << ballGroup) : (ushort)0, margin);
        var ball = FreeBall(new PmxRigidBody
        {
            Name = "ball", EnglishName = "", BoneIndex = 0, Group = ballGroup,
            CollisionGroup = ballAllows ? (ushort)(1 << clothGroup) : (ushort)0,
            Shape = PmxRigidBodyShape.Sphere, ShapeSize = new(radius), Translation = new(.21f, 0, 0),
            Rotation = default, Mass = 1, TranslationDamping = 0, RotationDamping = 0,
            Repulsion = 0, Friction = 0, Operation = PmxRigidBodyOperation.Dynamic
        }, kick);
        var clothActor = new EditableSceneObject(new Guid("00000000-0000-0000-0000-000000000001"), "cloth", "cloth.pmx",
            ModelRole.Character, Rest(cloth), Vector3.Zero, Quaternion.Identity, 1);
        var ballActor = new EditableSceneObject(new Guid("00000000-0000-0000-0000-000000000002"), "ball", "ball.pmx",
            ModelRole.Character, Rest(ball), Vector3.Zero, Quaternion.Identity, 1);
        var idle = new VmdMotion { BoneKeyframes = [new() { BoneName = "root", Frame = 4 }] };
        var push = new VmdMotion { MorphKeyframes = [
            new() { MorphName = "push" }, new() { MorphName = "push", Frame = 1, Weight = 1 }] };
        MmdBepuPhysicsBackend? owner = null;
        using var scene = new SceneAnimationSession([clothActor, ballActor],
            [new(clothActor.Id, cloth, idle), new(ballActor.Id, ball, push)],
            _ => throw new InvalidOperationException(), cancellationToken: token, initialFrame: .75,
            sharedPhysicsFactory: () =>
            {
                Assert.Null(owner);
                return owner = new MmdBepuPhysicsBackend(Vector3.Zero, groundY: null, coupledSoftBodies: true);
            }, coupledSoftBodies: true) { ContinueAfterMotionEnd = true };
        Assert.NotNull(owner);
        Assert.True(owner.SupportsCoupledSoftBodies);
        Assert.True(scene.UsesSharedPhysicsWorld);
        bool contact = clothAllows && ballAllows;
        ReadPose(.75, 0);
        scene.Advance(tick / 2, token);
        ReadPose(.875, 0);
        var held = scene.Advance(tick / 2, token);
        Assert.Same(held, scene.Frame);
        var first = ReadPose(1, 1);
        var vertices = held.Surface.Snapshot.Vertices.ToArray();
        var bones = scene.GetBoneWorldMatrices(ballActor.Id);
        var root = bones[0];
        var actors = scene.Actors;
        var states = actors.ToArray();

        // Measure the tick after the last key, separately from the initial penetration correction.
        scene.Advance(tick, token);
        var next = ReadPose(1.25, 2);
        double speed = (next.Ball - first.Ball) / tick;
        double skinSpeed = (next.Skin - first.Skin) / tick;
        if (contact)
        {
            // Centroid weights 1/3, three unit nodes and a unit ball: effective inverse mass 4/3.
            // The ball gains 3 units of momentum. The face carries the opposite impulse.
            Assert.InRange(speed, -1.005, -.995);
            Assert.InRange(skinSpeed, -1.005, -.995);
            double momentum = 0;
            for (int i = 0; i < face.Length; i++)
            {
                Assert.True(next.Cloth[i] < first.Cloth[i]);
                momentum += (next.Cloth[i] - first.Cloth[i]) / tick;
            }
            Assert.InRange(momentum, -3.01, -2.99);
            Assert.InRange(Math.Abs(speed + momentum - kick), 0, .01);
        }
        else
        {
            Assert.InRange(Math.Abs(speed - kick), 0, 1e-5);
            Assert.InRange(Math.Abs(skinSpeed - kick), 0, 1e-5);
        }

        scene.Dispose();
        scene.Dispose();
        Assert.Empty(scene.CleanupDiagnostics);
        Assert.Throws<ObjectDisposedException>(() => scene.Frame);
        Assert.Throws<ObjectDisposedException>(owner.ValidateJointPullSupport);
        Assert.Equal(vertices, held.Surface.Snapshot.Vertices.ToArray());
        Assert.Equal(root, bones[0]);
        Assert.Equal(states, actors.ToArray());

        (float Ball, float Skin, float[] Cloth) ReadPose(double frame, int step)
        {
            Assert.False(scene.IsFaulted);
            Assert.Equal(frame, scene.CurrentFrame);
            Assert.Equal(step, scene.SharedPhysicsStepCount);
            Assert.Collection(scene.Actors,
                actor => { Assert.Equal(clothActor.Id, actor.ObjectId); Assert.Equal(frame, actor.LocalFrame); },
                actor => { Assert.Equal(ballActor.Id, actor.ObjectId); Assert.Equal(Math.Min(frame, 1), actor.LocalFrame); });
            Assert.All(scene.Actors, actor => Assert.True(actor.PhysicsEnabled));
            var points = scene.Frame.Surface.Snapshot.Vertices;
            Assert.Equal(6, points.Length);
            var bone = scene.GetBoneWorldMatrices(ballActor.Id)[0];
            float x = bone.M41;
            float skin = points[face.Length].Position.X;
            float center = Vector3.Transform(ball.RigidBodies[0].Translation, bone).X;
            Assert.InRange(Math.Abs(skin - x), 0, 1e-6f);
            Assert.Equal(0f, scene.GetBoneWorldMatrices(clothActor.Id)[0].M41);
            var nodes = new float[face.Length];
            for (int i = 0; i < face.Length; ++i)
            {
                var point = points[i].Position;
                nodes[i] = point.X;
                if (!contact || step == 0) Assert.InRange(Vector3.Distance(point, face[i]), 0, 1e-6f);
                else Assert.True(point.X < 0);
            }
            if (!contact || step == 0) Assert.InRange(Math.Abs(x - kick * step * tick), 0, 1e-6);
            else Assert.InRange(Math.Abs(center - nodes.Average() - (radius + margin)), 0, 1e-6f);
            TestContext.Current.TestOutputHelper?.WriteLine(FormattableString.Invariant(
                $"frame={frame} step={step} root={x:R} skin={skin:R} center={center:R} face={nodes[0]:R},{nodes[1]:R},{nodes[2]:R}"));
            return (x, skin, nodes);
        }
    }

    private static PmxModel FreeFace(Vector3[] points, byte group, ushort mask, float margin)
    {
        var source = BepuWorkflowFixture.Model();
        return new PmxModel
        {
            Header = source.Header, Name = "cloth", EnglishName = "", Comment = "", EnglishComment = "",
            Bones = [source.Bones[0]], RigidBodies = [], Joints = [], Morphs = [], DisplayFrames = [],
            Faces = [new(0, 1, 2)], Materials = source.Materials, Textures = [],
            Vertices = points.Select(p => new PmxVertex
            {
                Position = p, Normal = Vector3.UnitX, Uv = default, AdditionalUvs = [],
                WeightType = PmxVertexWeightType.Bdef1, BoneIndices = [0, -1, -1, -1],
                BoneWeights = [1, 0, 0, 0], EdgeScale = 1
            }).ToArray(),
            SoftBodies = [new()
            {
                Name = "face", EnglishName = "", Type = PmxSoftBodyType.TriMesh, MaterialIndex = 0,
                Group = group, CollisionGroup = mask, Flags = PmxSoftBodyFlags.None, BLinkLength = 2,
                ClusterCount = 0, TotalMass = 3, CollisionMargin = margin, AeroModel = 0,
                Config = new(1, 0, 0, 0, 0, 0, .5f, 0, 1, 1, 1, 1), ClusterConfig = new(1, .1f, .5f, .5f, .5f, .5f),
                Iterations = new(0, 1, 0, 0), MaterialConfig = new(0, 0, 0), Anchors = [], PinVertexIndices = []
            }]
        };
    }

    private static float Separation(ProjectPhysicsBackend selected, ushort mask)
    {
        using var world = new SharedCharacterPhysicsSession(ProjectPhysicsRuntime.CreateRigid(selected, Vector3.Zero, null));
        var a = Guid.NewGuid(); var b = Guid.NewGuid();
        world.AddActor(a, Definition(mask), Matrix4x4.Identity, [Matrix4x4.Identity]);
        world.AddActor(b, Definition(mask), Matrix4x4.CreateTranslation(.5f, 0, 0), [Matrix4x4.Identity]);
        for (int i = 0; i < 60; i++) world.Step([new(a, [Matrix4x4.Identity]), new(b, [Matrix4x4.Identity])]);
        return Vector3.Distance(world.GetBodyWorldTransform(a, 0).Translation, world.GetBodyWorldTransform(b, 0).Translation);
    }
    private static CharacterPhysicsDefinition Definition(ushort mask = ushort.MaxValue) => new([new(-1, Matrix4x4.Identity)],
        [new("sphere", 0, PhysicsShapeKind.Sphere, new(.5f), Vector3.Zero, Vector3.Zero, 1, 0, 0, 0, 0, 0, mask, PhysicsBodyMode.Dynamic)], []);
}
