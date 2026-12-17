// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Animation;
using Yukiori.Application;
using Yukiori.Formats;
using Yukiori.Physics.Runtime;
using Xunit;
using static Mda.Integration.Tests.RealtimeMotionBoundaryTests;

namespace Mda.Integration.Tests;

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

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    public void EmptyClipCannotPushItsNeighborWhenTheRootTurnsAfterPhysics(ProjectPhysicsBackend backend, bool split)
    {
        // The two radius-.1 balls are far apart. Rotating the unbound ball with the IK
        // root would put it at (-2,0,0), only .15 from the second actor's dynamic body.
        var model = UnboundIk();
        var center = new Vector3(-2.15f, 0, 0);
        var neighbor = FreeBall(center: center);
        var layout = new SceneCompositionEditor();
        var actor = layout.Add("stopped", "stopped.pmx", ModelRole.Character, Rest(model));
        var other = layout.Add("active", "active.pmx", ModelRole.Character, Rest(neighbor));
        var world = ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null);
        using var scene = new SceneAnimationSession(layout.Objects,
            [new(actor.Id, model, new VmdMotion()), new(other.Id, neighbor, new Travel(0, 65, 0).Motion(false))],
            _ => throw new InvalidOperationException(), sharedPhysicsFactory: () => world, cancellationToken: Token);

        Check(0);
        if (split) scene.Advance(1d / 240, Token);
        scene.Advance(split ? 1d / 240 : 1d / 120, Token);
        Check(1);
        scene.Advance(3d / 120, Token);
        Check(4);

        void Check(int ticks)
        {
            Assert.Equal(ticks, scene.SharedPhysicsStepCount);
            Assert.Equal(ticks * .25, scene.CurrentFrame);
            var vertices = scene.Frame.Surface.Snapshot;
            Near(Vector3.UnitY, vertices.GetVertex(1).Position);
            Near(new(0, 4, 0), vertices.GetVertex(3).Position);
            Near(center, world.GetBodyWorldTransform(1).Translation);
            Near(new(0, 2, 0), world.GetBodyWorldTransform(0).Translation);
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, 3, 0)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, 4, 0)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, 3, 1)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, 3, 4)]
    [InlineData(ProjectPhysicsBackend.Bullet, 3, 0)]
    [InlineData(ProjectPhysicsBackend.Bullet, 4, 0)]
    [InlineData(ProjectPhysicsBackend.Bullet, 3, 1)]
    [InlineData(ProjectPhysicsBackend.Bullet, 3, 4)]
    public void SeekAndStabilizationPreserveTheStoppedCollider(ProjectPhysicsBackend backend, int frame, int warm)
    {
        var (layout, actor, other) = StoppedPair();
        var world = ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null);
        using var scene = new SceneAnimationSession(layout.Objects, [actor, other],
            _ => throw new InvalidOperationException(), sharedPhysicsFactory: () => world, cancellationToken: Token);
        if (warm == 0)
            scene.Seek(frame, Token);
        else
        {
            scene.Advance(.05, Token);
            scene.Advance(.05, Token);
            scene.StabilizePhysicsAtCurrentFrame(warm, Token);
        }
        long ticks = scene.SharedPhysicsStepCount;
        Near(new(0, 2, 0), world.GetBodyWorldTransform(0).Translation);
        scene.Advance(1d / 120, Token);
        Assert.Equal(ticks + 1, scene.SharedPhysicsStepCount);
        Assert.Equal(frame + .25, scene.CurrentFrame);
        Near(Vector3.UnitY, scene.GetBoneWorldMatrices(actor.ObjectId)[1].Translation);
        Near(new(0, 2, 0), world.GetBodyWorldTransform(0).Translation);
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    public void BindingAStoppedActorPreservesItsUnboundCollider(ProjectPhysicsBackend backend, bool replace)
    {
        var (layout, actor, other) = StoppedPair();
        var world = new ObservedWorld(ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null));
        using var scene = new SceneAnimationSession(layout.Objects,
            [actor with { Motion = other.Motion, PhysicsEnabled = replace }, other],
            _ => throw new InvalidOperationException(), sharedPhysicsFactory: () => world, initialFrame: 3, cancellationToken: Token);
        scene.BindMotion(actor, Token);
        Near(new(0, 2, 0), world.DynamicBodyPosition);
        scene.Advance(1d / 240, Token);
        scene.Advance(1d / 240, Token);
        Assert.Equal(1, scene.SharedPhysicsStepCount);
        Near(Vector3.UnitY, scene.GetBoneWorldMatrices(actor.ObjectId)[1].Translation);
        Near(new(0, 2, 0), world.DynamicBodyPosition);
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true, 0)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true, 4)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false, 0)]
    [InlineData(ProjectPhysicsBackend.Bullet, true, 0)]
    [InlineData(ProjectPhysicsBackend.Bullet, true, 4)]
    [InlineData(ProjectPhysicsBackend.Bullet, false, 0)]
    public void PreviewKeepsTheInitialColliderWithOrWithoutReadingTheHalfTick(
        ProjectPhysicsBackend backend, bool afterPhysics, int warm)
    {
        var (layout, actor, other) = StoppedPair(afterPhysics);
        ObservedWorld world = null!;
        var provider = new ProjectSettingsBackendProvider((_, _) => throw new InvalidOperationException(),
            settings => world = new(ProjectPhysicsRuntime.CreateRigid(settings)), poseInitializationSubsteps: warm);
        using var project = new SceneProjectSession(layout, new(), [actor, other],
            provider, new() { Physics = new() { Backend = backend, SharedWorld = true, GravityY = 0, GroundEnabled = false } },
            initialFrame: 3, cancellationToken: Token);
        // Only pre-physics IK has rotated the root when the solver creates the body.
        Vector3 center = afterPhysics ? new(0, 2, 0) : new(-2, 0, 0);
        foreach (bool read in new[] { false, true })
        {
            if (read) project.Seek(3, Token);
            Near(center, world.DynamicBodyPosition);
            project.AdvancePreview(1d / 240, Token);
            if (read) Near(Vector3.UnitY, project.Frame.Surface.Snapshot.GetVertex(1).Position);
            project.AdvancePreview(1d / 240, Token);
            Assert.Equal(3.25, project.CurrentFrame);
            Assert.Equal(3, project.Actors[0].LocalFrame);
            Near(Vector3.UnitY, project.Frame.Surface.Snapshot.GetVertex(1).Position);
            Near(center, world.DynamicBodyPosition);
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, -1)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, 0)]
    [InlineData(ProjectPhysicsBackend.Bullet, -1)]
    [InlineData(ProjectPhysicsBackend.Bullet, 0)]
    public void FrozenIkColliderFollowsOnlyTheMovingAttachment(ProjectPhysicsBackend backend, int subject)
    {
        var model = UnboundIk();
        var parentModel = FreeBall();
        var layout = new SceneCompositionEditor();
        var parent = layout.Add("parent", "parent.pmx", ModelRole.Character, Rest(parentModel));
        var child = layout.Add("child", "child.pmx", ModelRole.Character, Rest(model));
        ObservedWorld world = null!;
        using var scene = new SceneAnimationSession(layout.Objects,
            [new(parent.Id, parentModel, new Travel(0, 65, 65).Motion(false), PhysicsEnabled: false),
             new(child.Id, model, new VmdMotion())],
            _ => throw new InvalidOperationException(),
            sharedPhysicsFactory: () => world = new(ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null)),
            outsideParents: [new(child.Id, subject, parent.Id, 0, Matrix4x4.Identity)], cancellationToken: Token);

        // Moving just bone 0 changes the IK chain relative to its goal. Moving the whole
        // model does not. Neither should change the free ball's height or rotate its offset.
        scene.Advance(1d / 120, CancellationToken.None);
        Check(.25f, .25f);
        scene.Advance(1d / 240, Token);
        Check(.25f, .375f);
        scene.Advance(1d / 240, Token);
        Check(.5f, .5f);

        // Rebinding an attached actor replaces the graph at a nonzero parent position.
        scene.BindMotion(new(child.Id, model, new VmdMotion()), Token);
        Check(.5f, .5f);
        scene.Advance(1d / 120, Token);
        Check(.75f, .75f);

        void Check(float solved, float display)
        {
            Near(new(solved, 2, 0), world.DynamicBodyPosition);
            Near(new(display, 0, 0), scene.GetBoneWorldMatrices(child.Id)[0].Translation);
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, -1, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, -1, true)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, 0, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, 0, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, -1, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, -1, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, 0, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, 0, true)]
    public void GesturePreviewDoesNotConsumeTheFrozenChildsDisplacement(ProjectPhysicsBackend backend, int subject, bool ik)
    {
        var model = UnboundIk();
        var support = FreeBall();
        var layout = new SceneCompositionEditor();
        var parent = layout.Add("parent", "parent.pmx", ModelRole.Character, Rest(support));
        var child = layout.Add("child", "child.pmx", ModelRole.Character, Rest(model));
        using var project = new SceneProjectSession(layout, new(),
            [new(parent.Id, support, new Travel(0, 65, 0).Motion(false), PhysicsEnabled: false),
             new(child.Id, model, new VmdMotion(), IkEnabled: ik)],
            ProjectPhysicsRuntime.CreateProjectProvider(0),
            new() { Physics = new() { Backend = backend, SharedWorld = true, GravityY = 0, GroundEnabled = false } },
            outsideParents: [new(child.Id, subject, parent.Id, 0, Matrix4x4.Identity)], cancellationToken: Token);
        var request = project.CapturePosePreviewRequest(new Dictionary<Guid, VmdMotion>());
        ObservedWorld world = null!;
        var provider = new ProjectSettingsBackendProvider((_, _) => throw new InvalidOperationException(),
            settings => world = new(ProjectPhysicsRuntime.CreateRigid(settings)));

        // Release publishes the final draft with zero elapsed time before settling.
        // A drag can also split one fixed step between identical or changing drafts.
        foreach (var (first, draft, last, steps) in new[] { (0d, 1f, 2d / 120, 2),
                     (1d / 240, 1f, 1d / 240, 1), (1d / 240, .5f, 1d / 240, 1) })
        {
            using var preview = request.CreateSession(provider, Token);
            void Move(double seconds, float x) => preview.PreviewInteractiveBones(parent.Id,
                new Dictionary<int, BoneLocalTransform> { [0] = new(new(x, 0, 0), Quaternion.Identity) }, seconds, Token);
            Move(first, draft);
            Assert.Empty(world.Steps);
            Near(new(draft, 0, 0), preview.Frame.Surface.Snapshot.GetVertex(3).Position);
            Near(new(0, 2, 0), world.DynamicBodyPosition);
            Move(last, 1);
            Assert.Equal(steps, world.Steps.Count);
            Near(Vector3.UnitX, preview.Frame.Surface.Snapshot.GetVertex(3).Position);
            Near(new(1, 2, 0), world.DynamicBodyPosition);
            Assert.Equal(0, preview.CurrentFrame);
            Assert.True(request.IsCurrent(project));
            Near(Vector3.Zero, project.Frame.Surface.Snapshot.GetVertex(3).Position);
        }
    }

    private static PmxModel UnboundIk(bool afterPhysics = true)
        => IkRig([Ball(-1, new(0, 2, 0), PmxRigidBodyOperation.Dynamic)], afterPhysics, BallVertices(Vector3.Zero, 0));

    private static (SceneCompositionEditor Layout, SceneActorMotion Actor, SceneActorMotion Other) StoppedPair(bool afterPhysics = true)
    {
        var model = UnboundIk(afterPhysics);
        var layout = new SceneCompositionEditor();
        var actor = layout.Add("actor", "actor.pmx", ModelRole.Character, Rest(model));
        var other = layout.Add("other", "other.pmx", ModelRole.Character, Rest(model));
        var turn = new VmdMotion
        {
            BoneKeyframes = new Travel(0, 3, 0).Motion(false).BoneKeyframes,
            IkKeyframes = [new() { Visible = true, Switches = [new("goal", false)] },
                new() { Frame = 3, Visible = true, Switches = [new("goal", true)] }]
        };
        return (layout, new(actor.Id, model, turn), new(other.Id, model, new Travel(0, 65, 0).Motion(false), PhysicsEnabled: false));
    }

    private static void Near(Vector3 expected, Vector3 actual)
        => Assert.InRange(Vector3.Distance(expected, actual), 0, 1e-5f);

    private static IEnumerable<double> BeforeEnd(uint end)
        => end == 3 ? Enumerable.Repeat(.01, 10) : [.072, 1.928];
}
