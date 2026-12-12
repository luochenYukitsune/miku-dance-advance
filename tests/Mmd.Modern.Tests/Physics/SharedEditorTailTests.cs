using System.Numerics;
using Mmd.Modern.Application;
using Mmd.Modern.Formats;
using Mmd.Modern.Physics.Runtime;
using Xunit;
using static Mmd.Modern.Tests.RealtimeMotionBoundaryTests;

namespace Mmd.Modern.Tests;

public sealed class SharedEditorTailTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, 3u)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, 60u)]
    [InlineData(ProjectPhysicsBackend.Bullet, 3u)]
    [InlineData(ProjectPhysicsBackend.Bullet, 60u)]
    public void PreviewRebasesFromTheLastKeyEvenWithoutAFullTick(ProjectPhysicsBackend backend, uint end)
    {
        var model = FreeBall();
        var layout = new SceneCompositionEditor();
        var parent = layout.Add("parent", "parent.pmx", ModelRole.Character, Rest(model));
        var child = layout.Add("child", "child.pmx", ModelRole.Character, Rest(model));
        var clip = new VmdMotion
        {
            BoneKeyframes = new Travel(0, end, 0).Motion(false).BoneKeyframes,
            IkKeyframes = [new() { Visible = false }, new() { Frame = end, Visible = true }]
        };
        ObservedWorld world = null!;
        var provider = new ProjectSettingsBackendProvider((_, _) => throw new InvalidOperationException(),
            settings => world = new(ProjectPhysicsRuntime.CreateRigid(settings)));
        using var project = new SceneProjectSession(layout, new(),
            [new(parent.Id, model, new Travel(0, 65, 65).Motion(false), PhysicsEnabled: false), new(child.Id, model, clip)],
            provider, new() { Physics = new() { Backend = backend, SharedWorld = true, GravityY = -12, GroundEnabled = false } },
            outsideParents: [new(child.Id, 0, parent.Id, 0, Matrix4x4.Identity)], cancellationToken: Token);

        // At the tail the ball is at X=0. From there the parent travels one unit per frame.
        int ticks = end == 3 ? 12 : 18;
        foreach (var (split, read) in new[] { (false, true), (true, false), (true, true) })
        {
            if (split) project.Seek(0, Token);
            int before = world.Steps.Count;
            foreach (double seconds in BeforeEnd(end)) project.AdvancePreview(seconds, Token);
            Assert.Equal(Math.BitDecrement((double)end), project.CurrentFrame);
            Assert.Equal(ticks, world.Steps.Count - before);
            float height = world.GetBodyWorldTransform(0).M42;
            if (read) Assert.False(project.Actors[1].Visible);
            if (split)
            {
                project.AdvancePreview(.004, Token);
                if (read) Check(0, .12f);
            }
            project.AdvancePreview(split ? .005 : .009, Token);
            Check(1, .27f);
            project.AdvancePreview(1d / 120, Token);
            Check(2, .52f);

            void Check(int elapsedTicks, float displayed)
            {
                Assert.Equal(ticks + elapsedTicks, world.Steps.Count - before);
                Assert.True(project.Actors[1].Visible);
                Assert.Equal((double)end, project.Actors[1].LocalFrame);
                var body = world.GetBodyWorldTransform(0).Translation;
                Assert.Equal(height, body.Y);
                Assert.InRange(Math.Abs(body.X - .25f * elapsedTicks), 0, 1e-5f);
                Assert.InRange(Math.Abs(project.Frame.Surface.Snapshot.GetVertex(3).Position.X - displayed), 0, 1e-5f);
            }
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, 3u)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, 60u)]
    [InlineData(ProjectPhysicsBackend.Bullet, 3u)]
    [InlineData(ProjectPhysicsBackend.Bullet, 60u)]
    public void SwitchingIkAtTheTailCannotMoveAnUnboundBody(ProjectPhysicsBackend backend, uint end)
    {
        var model = IkRig([Ball(-1, new(0, 2, 0), PmxRigidBodyOperation.Dynamic, collisionGroup: 0)]);
        var layout = new SceneCompositionEditor();
        var actor = layout.Add("actor", "actor.pmx", ModelRole.Character, Rest(model));
        var other = layout.Add("other", "other.pmx", ModelRole.Character, Rest(model));
        foreach (bool split in new[] { true, false })
        {
            var world = ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null);
            using var scene = new SceneAnimationSession(layout.Objects,
                [new(actor.Id, model, SwitchOffAt(end)), new(other.Id, model, new Travel(0, 65, 0).Motion(false), PhysicsEnabled: false)],
                _ => throw new InvalidOperationException(), sharedPhysicsFactory: () => world, cancellationToken: Token);
            foreach (double seconds in BeforeEnd(end)) scene.Advance(seconds, Token);
            Assert.Equal(Math.BitDecrement((double)end), scene.CurrentFrame);
            Assert.InRange(Vector3.Distance(Vector3.UnitY, scene.GetBoneWorldMatrices(actor.Id)[1].Translation), 0, 1e-5f);
            var held = world.GetBodyWorldTransform(0).Translation;
            Assert.InRange(Vector3.Distance(new(-2, 0, 0), held), 0, 1e-5f);
            if (split) scene.Advance(1d / 240, Token);
            scene.Advance(split ? 1d / 240 : 1d / 120, Token);
            Assert.Equal(end == 3 ? 13 : 19, scene.SharedPhysicsStepCount);
            Assert.InRange(Vector3.Distance(Vector3.UnitX, scene.GetBoneWorldMatrices(actor.Id)[1].Translation), 0, 1e-5f);
            Assert.Equal(held, world.GetBodyWorldTransform(0).Translation);
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, 0)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, -1)]
    [InlineData(ProjectPhysicsBackend.Bullet, 0)]
    [InlineData(ProjectPhysicsBackend.Bullet, -1)]
    public void FrozenColliderFollowsTheParentByWholeTicksAcrossDisplays(ProjectPhysicsBackend backend, int bone)
    {
        var model = FreeBall(bone);
        var layout = new SceneCompositionEditor();
        var parent = layout.Add("parent", "parent.pmx", ModelRole.Character, Rest(model));
        var child = layout.Add("child", "child.pmx", ModelRole.Character, Rest(model));
        var world = ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null);
        using var scene = new SceneAnimationSession(layout.Objects,
            [new(parent.Id, model, new Travel(0, 65, 65).Motion(false), PhysicsEnabled: false),
             new(child.Id, model, new Travel(0, 3, 0).Motion(false))],
            _ => throw new InvalidOperationException(), sharedPhysicsFactory: () => world,
            outsideParents: [new(child.Id, 0, parent.Id, 0, Matrix4x4.Identity)], cancellationToken: Token);
        // Ten solved ticks, two discarded ticks and half a tick of display time.
        scene.Advance(3.125 / 30, Token);
        Check(0);
        scene.Advance(1d / 240, Token);
        Check(1);
        scene.Advance(1d / 240, Token);
        Check(1);
        scene.Advance(1d / 240, Token);
        Check(2);

        void Check(int ticks)
        {
            Assert.Equal(10 + ticks, scene.SharedPhysicsStepCount);
            Assert.Equal(.25f * ticks, world.GetBodyWorldTransform(0).M41);
            float x = (float)scene.CurrentFrame - (bone < 0 ? 0 : 3);
            Assert.Equal(x, scene.GetBoneWorldMatrices(child.Id)[0].M41);
            Assert.Equal(x, scene.Frame.Surface.Snapshot.GetVertex(3).Position.X);
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd)]
    [InlineData(ProjectPhysicsBackend.Bullet)]
    public void SkippingTwoAttachedTailsUsesTheirIndividualParentPositions(ProjectPhysicsBackend backend)
    {
        var model = FreeBall();
        var layout = new SceneCompositionEditor();
        var parent = layout.Add("parent", "parent.pmx", ModelRole.Character, Rest(model));
        var late = layout.Add("late", "late.pmx", ModelRole.Character, Rest(model));
        var early = layout.Add("early", "early.pmx", ModelRole.Character, Rest(model));
        var world = ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null);
        using var scene = new SceneAnimationSession(layout.Objects,
            [new(parent.Id, model, new Travel(0, 65, 65).Motion(false), PhysicsEnabled: false),
             new(late.Id, model, new Travel(0, 4, 0).Motion(false)), new(early.Id, model, new Travel(0, 3, 0).Motion(false))],
            _ => throw new InvalidOperationException(), sharedPhysicsFactory: () => world,
            outsideParents: [new(late.Id, 0, parent.Id, 0, Matrix4x4.Identity),
                new(early.Id, 0, parent.Id, 0, Matrix4x4.CreateTranslation(0, 4, 0))], cancellationToken: Token);
        // Both balls are still at X=0 at the last solved tick (frame 2.5). The parent moves
        // a further 1.125 or .125 after each child's own last key, in reverse scene order.
        scene.Advance(4.125 / 30, CancellationToken.None);
        Assert.Equal(10, scene.SharedPhysicsStepCount);
        Assert.Equal(0f, world.GetBodyWorldTransform(0).M41);
        Assert.Equal(0f, world.GetBodyWorldTransform(1).M41);
        Assert.Equal(.125f, scene.Frame.Surface.Snapshot.GetVertex(3).Position.X);
        Assert.Equal(1.125f, scene.Frame.Surface.Snapshot.GetVertex(6).Position.X);
        scene.Advance(1d / 240, CancellationToken.None);
        Assert.Equal(11, scene.SharedPhysicsStepCount);
        Assert.Equal(.25f, world.GetBodyWorldTransform(0).M41);
        Assert.Equal(1.25f, world.GetBodyWorldTransform(1).M41);
    }

    private static IEnumerable<double> BeforeEnd(uint end)
        => end == 3 ? Enumerable.Repeat(.01, 10) : [.072, 1.928];
}
