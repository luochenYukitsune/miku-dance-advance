using System.Numerics;
using Yukiori.Application;
using Yukiori.Formats;
using static Mda.Integration.Tests.RealtimeMotionBoundaryTests;
using Yukiori.Physics.Runtime;
using Yukiori.Physics;
using Yukiori.Physics.Bullet;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class SharedCharacterPhysicsTests
{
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
            scene.SetActorClock(a.Id, 2, cancellationToken: token);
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
            Assert.Equal(1.5, scene.Actors[1].LocalFrame);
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
