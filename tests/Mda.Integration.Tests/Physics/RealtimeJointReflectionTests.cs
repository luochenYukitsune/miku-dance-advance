// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Animation;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Physics.Runtime;
using Xunit;
using static Mda.Integration.Tests.RealtimeMotionBoundaryTests;

namespace Mda.Integration.Tests;

public sealed class RealtimeJointReflectionTests
{
    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false, true)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, false, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, true, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true, true)]
    public void DisplayBetweenTicksPreservesTheSingleOrderedJointPull(ProjectPhysicsBackend backend, bool freeX, bool carry)
    {
        var model = Chain(freeX);
        var rest = Rest(model);
        var layout = new SceneCompositionEditor();
        var actor = layout.Add(model.Name, "chain.pmx", ModelRole.Character, rest);
        var motion = new VmdMotion
        {
            BoneKeyframes = [new() { BoneName = "A", Translation = new(10, 0, 0) },
                new() { BoneName = "A", Frame = 60, Translation = new(10, 0, 0) }]
        };

        // Solve the same constant input without a scene clock or any display samples.
        using var reference = new SharedCharacterPhysicsSession(ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null));
        var sample = AddChain(reference, actor.Id, model);
        var first = reference.Step([sample])[actor.Id];
        var second = reference.Step([sample])[actor.Id];
        if (freeX)
        {
            // With X free, B→C runs while both are at zero, then A→B pulls B to 10 - .1.
            // C can only move to 10 - .1 - .1 on the next physical tick.
            Assert.Equal(9.9f, first[1].M41);
            Assert.Equal(0f, first[2].M41);
            Assert.Equal(9.9f - .1f, second[2].M41);
        }

        var token = TestContext.Current.CancellationToken;
        double start = carry ? 3.75 : Math.BitDecrement(3.75);
        var world = ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null);
        using var scene = new SceneAnimationSession(layout.Objects, [new(actor.Id, model, motion)],
            _ => throw new InvalidOperationException(), cancellationToken: token, initialFrame: start,
            sharedPhysicsFactory: () => world) { ContinueAfterMotionEnd = true };
        Assert.Equal(backend == ProjectPhysicsBackend.Bullet, world is ICharacterPhysicsBatchedBackend { SupportsBatchedExecution: true });
        scene.Advance((carry ? 1.5 : 1) / 120, token);
        Assert.Equal(carry ? 4.125 : Math.BitDecrement(4d), scene.CurrentFrame);
        Check(1, first);
        scene.Advance(.25 / 120, token);
        Check(1, first);
        scene.Advance((carry ? .25 : .75) / 120, token);
        Assert.Equal(4.25, scene.CurrentFrame);
        Check(2, second);

        void Check(long steps, Matrix4x4[] expected)
        {
            Assert.Equal(steps, scene.SharedPhysicsStepCount);
            var shown = scene.GetBoneWorldMatrices(actor.Id);
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.Equal(expected[i].Translation, world.GetBodyWorldTransform(i).Translation);
                Assert.Equal(expected[i].Translation, shown[i].Translation);
            }
            Assert.Equal(expected[2].Translation, scene.Frame.Surface.Snapshot.GetVertex(0).Position);
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd)]
    [InlineData(ProjectPhysicsBackend.Bullet)]
    public void ExplicitSharedReflectionStillAppliesTheOrderedPull(ProjectPhysicsBackend backend)
    {
        using var world = new SharedCharacterPhysicsSession(ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null));
        var sample = AddChain(world, Guid.NewGuid(), Chain(freeX: true));
        Assert.Equal(0f, world.Reflect([sample])[sample.ActorId][2].M41);
        Assert.Equal(9.9f - .1f, world.Reflect([sample])[sample.ActorId][2].M41);
        Assert.Equal(0, world.StepCount);
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    public void EditorReflectsOnlyTheActiveChainWhenTheDisplayTrailsTheLastTick(ProjectPhysicsBackend backend, bool freeX)
    {
        var token = TestContext.Current.CancellationToken;
        var model = Chain(freeX);
        var layout = new SceneCompositionEditor();
        var stopped = layout.Add("short", "short.pmx", ModelRole.Character, Rest(model));
        var active = layout.Add("long", "long.pmx", ModelRole.Character, Rest(model));
        static VmdMotion Clip(uint end) => new()
        {
            BoneKeyframes = [new() { BoneName = "A", Translation = new(10, 0, 0) },
                new() { BoneName = "A", Frame = end, Translation = new(10, 0, 0) }],
            IkKeyframes = [new() { Visible = false }, new() { Frame = end, Visible = true }]
        };

        using var reference = new SharedCharacterPhysicsSession(ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null));
        var sample = AddChain(reference, stopped.Id, model);
        float held = reference.Step([sample])[stopped.Id][2].M41;
        float reflected = reference.Reflect([sample])[stopped.Id][2].M41;
        if (freeX)
        {
            Assert.Equal(0f, held);
            Assert.Equal(9.9f - .1f, reflected);
        }

        var world = ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null);
        using var scene = new SceneAnimationSession(layout.Objects,
            [new(stopped.Id, model, Clip(3)), new(active.Id, model, Clip(65))],
            _ => throw new InvalidOperationException(), sharedPhysicsFactory: () => world,
            initialFrame: 2.75, cancellationToken: token);
        double early = Math.BitDecrement(3d);
        scene.Advance((early - 2.75) / 30, token);
        Assert.Equal(early, scene.CurrentFrame);
        Assert.Equal(1, scene.SharedPhysicsStepCount);
        Assert.False(scene.Actors[0].Visible);
        Assert.Equal(reflected, world.GetBodyWorldTransform(5).M41);
        Assert.Equal(held, world.GetBodyWorldTransform(2).M41);
        scene.Advance((3.25 - early) / 30, token);
        Assert.Equal(3.25, scene.CurrentFrame);
        Assert.Equal(2, scene.SharedPhysicsStepCount);
        Assert.True(scene.Actors[0].Visible);
        Assert.Equal(held, world.GetBodyWorldTransform(2).M41);
        Assert.Equal(held, scene.GetBoneWorldMatrices(stopped.Id)[2].M41);
        Assert.Equal(held, scene.Frame.Surface.Snapshot.GetVertex(0).Position.X);
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd)]
    [InlineData(ProjectPhysicsBackend.Bullet)]
    public void ZeroTimeGestureStillReflectsTheEditedAndActiveChains(ProjectPhysicsBackend backend)
    {
        var token = TestContext.Current.CancellationToken;
        var model = Chain(freeX: true);
        var layout = new SceneCompositionEditor();
        var edited = layout.Add("edited", "edited.pmx", ModelRole.Character, Rest(model));
        var active = layout.Add("active", "active.pmx", ModelRole.Character, Rest(model));
        var pose = new Vector3(10, 0, 0);
        var stopped = new VmdMotion { BoneKeyframes = [new() { BoneName = "A", Translation = pose }] };
        var running = new VmdMotion
        {
            BoneKeyframes = [new() { BoneName = "A", Translation = pose },
                new() { BoneName = "A", Frame = 60, Translation = pose }]
        };
        using var project = new SceneProjectSession(layout, new(),
            [new(edited.Id, model, stopped), new(active.Id, model, running)], ProjectPhysicsRuntime.CreateProjectProvider(0),
            new() { Physics = new() { Backend = backend, SharedWorld = true, GravityY = 0, GroundEnabled = false } },
            cancellationToken: token);
        var request = project.CapturePosePreviewRequest(new Dictionary<Guid, VmdMotion>());
        ICharacterPhysicsMutableBackend world = null!;
        using var scene = request.CreateSession(new ProjectSettingsBackendProvider((_, _) => throw new InvalidOperationException(),
            settings => world = ProjectPhysicsRuntime.CreateRigid(settings)), token);

        // The first B→C pull sees B at zero, then A→B sets B to 9.9. The next
        // reflection can move C to 9.8 even though no solver tick has elapsed.
        var draft = new Dictionary<int, BoneLocalTransform> { [0] = new(pose, Quaternion.Identity) };
        foreach (float expected in new[] { 0f, 9.9f - .1f })
        {
            scene.PreviewInteractiveBones(edited.Id, draft, 0, token);
            Assert.Equal(0, scene.CurrentFrame);
            Assert.Equal(9.9f, world.GetBodyWorldTransform(1).M41);
            Assert.Equal(9.9f, world.GetBodyWorldTransform(4).M41);
            Assert.Equal(expected, world.GetBodyWorldTransform(2).M41);
            Assert.Equal(expected, world.GetBodyWorldTransform(5).M41);
            Assert.Equal(expected, scene.Frame.Surface.Snapshot.GetVertex(0).Position.X);
            Assert.Equal(expected, scene.Frame.Surface.Snapshot.GetVertex(3).Position.X);
        }
    }

    private static SharedPhysicsActorSample AddChain(SharedCharacterPhysicsSession world, Guid id, PmxModel model)
    {
        Matrix4x4[] bones = [Matrix4x4.CreateTranslation(10, 0, 0), Matrix4x4.Identity, Matrix4x4.Identity];
        world.AddActor(id, PmxCharacterPhysicsAdapter.Convert(model).Definition, Matrix4x4.Identity, bones);
        return new(id, bones);
    }

    private static PmxModel Chain(bool freeX)
    {
        var source = BepuWorkflowFixture.Model();
        var limit = new Vector3(freeX ? -.1f : .1f, 0, 0);
        PmxJoint Link(int a, int b) => new()
        {
            Name = $"link{a}", EnglishName = "", Type = PmxJointType.SpringDof6, RigidBodyAIndex = a, RigidBodyBIndex = b,
            Translation = Vector3.Zero, Rotation = Vector3.Zero, TranslationLowerLimit = -limit, TranslationUpperLimit = limit,
            RotationLowerLimit = Vector3.Zero, RotationUpperLimit = Vector3.Zero,
            SpringTranslationFactor = Vector3.Zero, SpringRotationFactor = Vector3.Zero
        };
        return new()
        {
            Header = source.Header, Name = "chain", EnglishName = "", Comment = "", EnglishComment = "",
            Faces = source.Faces, Materials = source.Materials, Textures = [], DisplayFrames = [], SoftBodies = [], Morphs = [],
            Bones = new[] { "A", "B", "C" }.Select(name => new PmxBone
            {
                Name = name, EnglishName = "", Position = Vector3.Zero, ParentIndex = -1, DeformDepth = 0, Flags = PmxBoneFlags.None
            }).ToArray(),
            RigidBodies = Enumerable.Range(0, 3).Select(i => Ball(i, Vector3.Zero,
                i == 0 ? PmxRigidBodyOperation.Static : PmxRigidBodyOperation.Dynamic, collisionGroup: 0)).ToArray(),
            Joints = [Link(1, 2), Link(0, 1)],
            Vertices = BallVertices(Vector3.Zero, 2)
        };
    }
}
