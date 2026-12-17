// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Animation;
using Yukiori.Application;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Physics.Runtime;
using Xunit;
using static Mda.Integration.Tests.RealtimeMotionBoundaryTests;

namespace Mda.Integration.Tests;

public sealed partial class FrozenConstraintTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true, 0, 1)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false, 0, 1)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true, 1, 1)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true, 0, 0)]
    [InlineData(ProjectPhysicsBackend.Bullet, true, 0, 1)]
    [InlineData(ProjectPhysicsBackend.Bullet, false, 0, 1)]
    [InlineData(ProjectPhysicsBackend.Bullet, true, 1, 1)]
    [InlineData(ProjectPhysicsBackend.Bullet, true, 0, 0)]
    public void DynamicLinkRetainsTheSpaceAtItsActualSolve(ProjectPhysicsBackend backend, bool ik, int layer, int iterations)
    {
        // The auxiliary IK causes a late rebuild of bone 1 in layer zero. Only a
        // running main IK in that same layer holds bone 0 before that rebuild.
        bool held = ik && layer == 0 && iterations != 0;
        var child = HeldChain(layer, iterations);
        foreach (bool halves in new[] { false, true })
        {
            var world = ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null);
            using var scene = Mounted(child, ik, Vector3.UnitX, world);
            for (int step = 1; step <= 4; step++)
            {
                Tick(scene, halves);
                var bones = scene.GetBoneWorldMatrices(scene.Actors[1].ObjectId);
                float x = held ? step / 4f : 0;
                Assert.Equal(0, bones[1].M41);
                Assert.Equal(x, bones[0].M41);
                Assert.Equal(x + 2, bones[3].M41);
                Assert.Equal(x, scene.Frame.Surface.Snapshot.GetVertex(3).Position.X);
                Assert.Equal(x, world.GetBodyWorldTransform(0).M41);
            }
            scene.Seek(1, Token);
            var located = scene.GetBoneWorldMatrices(scene.Actors[1].ObjectId);
            Assert.Equal(0, located[1].M41);
            Assert.Equal(held ? 1 : 0, located[0].M41);
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    public void HeldLinkClosesOnlyTheNearGap(ProjectPhysicsBackend backend, bool halves)
    {
        foreach (float distance in new[] { 3f, .4f })
        {
            var world = ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null);
            using var scene = Mounted(HeldChain(0, 1), true, Vector3.UnitX, world, distance);
            Tick(scene, halves);
            Assert.Equal(.25f, world.GetBodyWorldTransform(0).M41);
            scene.Advance(3d / 120, Token);
            Assert.Equal(4, scene.SharedPhysicsStepCount);
            float other = world.GetBodyWorldTransform(1).M41;
            float skin = scene.Frame.Surface.Snapshot.GetVertex(6).Position.X;
            // The gap is .15 at the first tick for the near pair, below the sum of radii .2.
            if (distance == .4f)
            {
                Assert.True(other > distance);
                Assert.True(skin > 0);
            }
            else
            {
                Assert.Equal(distance, other);
                Assert.Equal(0, skin);
            }
        }
    }

    [Theory]
    [InlineData(null, true, true)]
    [InlineData(null, false, true)]
    [InlineData(null, true, false)]
    [InlineData(null, false, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true, true)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false, true)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, true, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, false, false)]
    public void UnitLinkReachesAcrossDifferentlyAttachedRoots(ProjectPhysicsBackend? backend, bool moveGoal, bool ik)
    {
        var model = SplitChain(moveGoal);
        var delta = moveGoal ? new Vector3(-1, 1, 0) : new Vector3(1, -1, 0);
        var pivot = moveGoal ? Vector3.Zero : delta;
        var goal = moveGoal ? Vector3.UnitY : Vector3.UnitX;
        foreach (bool split in new[] { false, true })
        {
            var world = backend is { } kind ? ProjectPhysicsRuntime.CreateRigid(kind, Vector3.Zero, null) : null;
            using var scene = Mounted(model, ik, delta, world);
            if (split) for (int i = 0; i < 4; i++) Tick(scene, halves: true);
            else scene.Advance(1d / 30, Token);
            CheckPose();
            scene.Seek(1, Token);
            CheckPose();

            void CheckPose()
            {
                var bones = scene.GetBoneWorldMatrices(scene.Actors[1].ObjectId);
                Assert.Equal(Vector3.Zero, bones[0].Translation);
                Assert.Equal(pivot, bones[1].Translation);
                Assert.Equal(goal, bones[^1].Translation);
                // In either orientation the target is one unit directly above the pivot.
                var tip = ik ? goal : pivot + Vector3.UnitX;
                Near(tip, bones[2].Translation);
                Near(tip, scene.Frame.Surface.Snapshot.GetVertex(4).Position);
            }
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true, true)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, true, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, false, true)]
    public void BoundColliderUsesTheCompletedDraftOnTheFirstStep(ProjectPhysicsBackend backend, bool late, bool publish)
    {
        var model = Model([late ? Append(1, after: true) : Bone("root"),
            Bone("source"), Bone("tip", 1, 1), Goal("goal", 2, 1, [1])], 0, 0);
        var parent = FreeBall();
        var neighbor = FreeBall(center: new(.4f, 2, 0));
        var layout = new SceneCompositionEditor();
        var a = layout.Add("parent", "parent.pmx", ModelRole.Character, Rest(parent));
        var b = layout.Add("child", "child.pmx", ModelRole.Character, Rest(model));
        var c = layout.Add("other", "other.pmx", ModelRole.Character, Rest(neighbor));
        var motion = new Travel(0, 65, 0).Motion(false);
        using var project = new SceneProjectSession(layout, new(),
            [new(a.Id, parent, motion, PhysicsEnabled: false), new(b.Id, model, new VmdMotion()), new(c.Id, neighbor, motion)],
            ProjectPhysicsRuntime.CreateProjectProvider(0),
            new() { Physics = new() { Backend = backend, SharedWorld = true, GravityY = 0, GroundEnabled = false } },
            outsideParents: [new(b.Id, 0, a.Id, 0, Matrix4x4.Identity)], cancellationToken: Token);
        var request = project.CapturePosePreviewRequest(new Dictionary<Guid, VmdMotion>());
        ICharacterPhysicsMutableBackend world = null!;
        using var scene = request.CreateSession(new ProjectSettingsBackendProvider((_, _) => throw new InvalidOperationException(),
            settings => world = ProjectPhysicsRuntime.CreateRigid(settings)), Token);
        var draft = new Dictionary<int, BoneLocalTransform> { [0] = new(new(.25f, 0, 0), Quaternion.Identity) };
        if (publish) scene.PreviewInteractiveBones(a.Id, draft, 0, Token);
        Assert.Equal(0, world.GetBodyWorldTransform(0).M41);
        for (int i = 0; i < 2; i++)
        {
            scene.PreviewInteractiveBones(a.Id, draft, 1d / 120, Token);
            float x = late ? 0 : .25f;
            Assert.Equal(x, scene.Frame.Surface.Snapshot.GetVertex(3).Position.X);
            Assert.Equal(x, world.GetBodyWorldTransform(0).M41);
        }
        float other = world.GetBodyWorldTransform(1).M41;
        float skin = scene.Frame.Surface.Snapshot.GetVertex(6).Position.X;
        if (late)
        {
            Assert.Equal(.4f, other);
            Assert.Equal(0, skin);
        }
        else
        {
            Assert.True(other > .4f);
            Assert.True(skin > 0);
        }
        Assert.Equal(0, scene.CurrentFrame);
        Assert.True(request.IsCurrent(project));
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd)]
    [InlineData(ProjectPhysicsBackend.Bullet)]
    public void ReachingTheMovingGoalPreservesTheSimulatedOffset(ProjectPhysicsBackend backend)
    {
        var model = Model([Append(3), Bone("pivot", 0), Bone("tip", 1, 1), Bone("aux"), Bone("end", 3, 1),
            Goal("auxGoal", 4, 1, [3]), Goal("goal", 2, 1, [1], 1, 8), Bone("free")], 7, 2, impulse: true);
        var layout = new SceneCompositionEditor();
        var parent = FreeBall();
        var a = layout.Add("parent", "parent.pmx", ModelRole.Character, Rest(parent));
        var b = layout.Add("child", "child.pmx", ModelRole.Character, Rest(model));
        var delta = new Vector3(-1, 1, 0);
        var move = new VmdMotion { BoneKeyframes = [new() { BoneName = "root", Frame = 1 },
            new() { BoneName = "root", Frame = 2, Translation = delta }, new() { BoneName = "root", Frame = 65, Translation = delta }] };
        var push = new VmdMotion { MorphKeyframes = [new() { MorphName = "push", Weight = 1 },
            new() { MorphName = "push", Frame = 1, Weight = 1 }] };
        var world = ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null);
        using var scene = new SceneAnimationSession(layout.Objects,
            [new(a.Id, parent, move, PhysicsEnabled: false), new(b.Id, model, push)],
            _ => throw new InvalidOperationException(), sharedPhysicsFactory: () => world,
            outsideParents: [new(b.Id, -1, a.Id, 0, Matrix4x4.Identity)], cancellationToken: Token);
        // Four unit impulses on a unit mass integrate to (1+2+3+4)/120 before freezing.
        var offset = new Vector3(10f / 120, 0, 0);
        scene.Advance(1d / 30, Token);
        Near(offset, scene.GetBoneWorldMatrices(b.Id)[7].Translation);
        for (int i = 0; i < 2; i++)
        {
            scene.Advance(1d / 30, Token);
            Near(offset + delta, scene.GetBoneWorldMatrices(b.Id)[7].Translation);
            Near(offset + delta + new Vector3(0, 2, 0), world.GetBodyWorldTransform(0).Translation);
            Near(Vector3.UnitY, scene.Frame.Surface.Snapshot.GetVertex(4).Position);
        }
    }

    private static void Near(Vector3 expected, Vector3 actual)
        => Assert.InRange(Vector3.Distance(expected, actual), 0, 1e-5f);

    private static void Tick(SceneAnimationSession scene, bool halves)
    {
        if (halves) scene.Advance(1d / 240, Token);
        scene.Advance(halves ? 1d / 240 : 1d / 120, Token);
    }

    private static SceneAnimationSession Mounted(PmxModel child, bool ik, Vector3 delta,
        ICharacterPhysicsMutableBackend? world, float? other = null)
    {
        var layout = new SceneCompositionEditor();
        var parent = FreeBall();
        var a = layout.Add("parent", "parent.pmx", ModelRole.Character, Rest(parent));
        var b = layout.Add("child", "child.pmx", ModelRole.Character, Rest(child));
        var motion = new VmdMotion { BoneKeyframes = [new() { BoneName = "root" },
            new() { BoneName = "root", Frame = 1, Translation = delta },
            new() { BoneName = "root", Frame = 65, Translation = delta }] };
        var actors = new List<SceneActorMotion>
        {
            new(a.Id, parent, motion, PhysicsEnabled: false), new(b.Id, child, new VmdMotion(), PhysicsEnabled: world is not null, IkEnabled: ik)
        };
        if (other is float x)
        {
            var neighbor = FreeBall(center: new(x, 2, 0));
            var c = layout.Add("other", "other.pmx", ModelRole.Character, Rest(neighbor));
            actors.Add(new(c.Id, neighbor, new Travel(0, 65, 0).Motion(false)));
        }
        return new(layout.Objects, actors, _ => throw new InvalidOperationException(),
            sharedPhysicsFactory: world is null ? null : () => world,
            outsideParents: [new(b.Id, -1, a.Id, 0, Matrix4x4.Identity)], cancellationToken: Token);
    }

    private static PmxModel HeldChain(int layer, int iterations) => Model([
        Bone("link", 1, after: true), Append(5, after: true), Bone("second", 0, 1, true), Bone("tip", 2, 2, true),
        Goal("goal", 3, 2, [2, 0], layer, iterations, true), Bone("aux", after: true),
        Bone("end", 5, 1, true), Goal("auxGoal", 6, 1, [5], after: true)], 0, 0);

    private static PmxModel SplitChain(bool moveGoal) => Model(moveGoal
        ? [Append(3), Bone("pivot", 0), Bone("tip", 1, 1), Bone("aux"), Bone("end", 3, 1),
            Goal("auxGoal", 4, 1, [3]), Goal("goal", 2, 1, [1], 1, 8)]
        : [Append(1), Bone("pivot"), Bone("tip", 1, 1), Goal("goal", 2, 1, [1], 1, 8, parent: 0)], -1, 2);

    private static PmxBone Bone(string name, int parent = -1, float x = 0, bool after = false) => new()
    {
        Name = name, EnglishName = "", Position = new(x, 0, 0), ParentIndex = parent, DeformDepth = 0,
        Flags = after ? PmxBoneFlags.DeformAfterPhysics : PmxBoneFlags.None
    };

    private static PmxBone Append(int source, bool after = false) => new()
    {
        Name = "root", EnglishName = "", Position = Vector3.Zero, ParentIndex = -1, DeformDepth = 0,
        Flags = PmxBoneFlags.AppendTranslate | (after ? PmxBoneFlags.DeformAfterPhysics : PmxBoneFlags.None),
        AppendBoneIndex = source, AppendWeight = .5f
    };

    private static PmxBone Goal(string name, int tip, float x, int[] links, int layer = 0, int iterations = 1, bool after = false, int parent = -1) => new()
    {
        Name = name, EnglishName = "", Position = new(x, 0, 0), ParentIndex = parent, DeformDepth = layer,
        Flags = PmxBoneFlags.Ik | (after ? PmxBoneFlags.DeformAfterPhysics : PmxBoneFlags.None),
        IkTargetBoneIndex = tip, IkIterationCount = iterations, IkLimit = iterations == 0 ? 0 : MathF.PI,
        IkLinks = links.Select(i => new PmxIkLink(i, false, Vector3.Zero, Vector3.Zero)).ToArray()
    };

    private static PmxModel Model(PmxBone[] bones, int? body, int vertex, bool impulse = false,
        PmxRigidBodyOperation operation = PmxRigidBodyOperation.Dynamic, Vector3? center = null)
    {
        var source = BepuWorkflowFixture.Model();
        var model = new PmxModel
        {
            Header = source.Header, Name = "child", EnglishName = "", Comment = "", EnglishComment = "",
            Faces = source.Faces, Materials = source.Materials, Textures = [], DisplayFrames = [], SoftBodies = [], Joints = [],
            Bones = bones, Vertices = BallVertices(Vector3.Zero, vertex), Morphs = impulse ? FreeBall().Morphs : [],
            RigidBodies = body is int bone ? [Ball(bone, center ?? new(0, 2, 0), operation)] : []
        };
        return PmxReader.Read(new MemoryStream(PmxWriter.ToBytes(model)));
    }
}
