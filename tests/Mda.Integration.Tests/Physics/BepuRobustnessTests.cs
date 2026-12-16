// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Runtime.InteropServices;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Physics.Runtime;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class BepuRobustnessTests
{
    private const float Dt = 1f / 120;
    private static readonly Vector3 Rest = new(0, 2, 0);
    private static PhysicsBodyDefinition Body => new("ball", 0, PhysicsShapeKind.Sphere, new(.1f), Rest,
        Vector3.Zero, 1, .2f, .2f, 0, .4f, 0, ushort.MaxValue, PhysicsBodyMode.Dynamic);

    private static CharacterPhysicsDefinition Definition(PhysicsBodyDefinition body) =>
        new([new(-1, Matrix4x4.CreateTranslation(Rest))], [body], []);

    private static void Finite(Matrix4x4 matrix)
    {
        foreach (float value in MemoryMarshal.Cast<Matrix4x4, float>(new ReadOnlySpan<Matrix4x4>(in matrix)))
            Assert.True(float.IsFinite(value), "A body or bone matrix contains a non-finite component.");
    }

    [Theory]
    [InlineData(PhysicsShapeKind.Sphere, 0f, .1f, 0f)]
    [InlineData(PhysicsShapeKind.Sphere, 1e-10f, .1f, 0f)]
    [InlineData(PhysicsShapeKind.Box, 1f, .0001f, .0001f)]
    [InlineData(PhysicsShapeKind.Sphere, 1f, .0001f, 0f)]
    [InlineData(PhysicsShapeKind.Capsule, 1f, .1f, 0f)]
    [InlineData(PhysicsShapeKind.Capsule, 1f, .01f, .00001f)]
    public void RepresentableExtremesRemainFiniteOnImpact(PhysicsShapeKind shape, float mass, float radius, float height)
    {
        var body = Body with { Shape = shape, Size = new(radius, height, radius), Mass = mass };
        var rest = Matrix4x4.CreateTranslation(Rest);
        using var session = new CharacterPhysicsSession(Definition(body),
            ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.BepuMmd, new(0, -10, 0), 0), [rest]);
        for (int i = 0; i < 120; ++i)
        {
            var bones = session.Advance(Dt, [rest]);
            Finite(bones[0]);
            Finite(session.GetBodyWorldTransform(0));
        }
        float y = session.GetBodyWorldTransform(0).Translation.Y;
        if (mass == 0) Assert.Equal(Rest.Y, y);
        else Assert.True(y < Rest.Y - .5f);
    }

    [Theory]
    [InlineData(PhysicsShapeKind.Sphere, 0f, 0f, 0f)]
    [InlineData(PhysicsShapeKind.Box, .1f, 0f, .1f)]
    [InlineData(PhysicsShapeKind.Capsule, 0f, 1f, 0f)]
    public void InvalidZeroDimensionsHaveAnExplicitError(PhysicsShapeKind shape, float x, float y, float z)
    {
        var error = Assert.Throws<ArgumentException>(() => Definition(Body with { Shape = shape, Size = new(x, y, z) }));
        Assert.Equal("bodies", error.ParamName);
    }

    [Theory]
    [InlineData(1f, float.Epsilon)]
    [InlineData(float.Epsilon, 1f)]
    public void UnrepresentableInertiaLeavesTheCurrentWorldIntact(float mass, float radius)
    {
        using var backend = ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.BepuMmd, Vector3.Zero, null);
        var good = Definition(Body);
        backend.Initialize(good, good.BodyRestWorldTransforms.ToArray());
        backend.ApplyImpulse(0, Vector3.UnitX, Vector3.Zero);
        var bad = Definition(Body with { Mass = mass, Size = new(radius) });
        Assert.Throws<ArgumentOutOfRangeException>(() => backend.Initialize(bad, bad.BodyRestWorldTransforms.ToArray()));
        backend.Step(Dt);
        var pose = backend.GetBodyWorldTransform(0);
        Finite(pose);
        Assert.True(pose.Translation.X > 0);
    }

    [Theory]
    [InlineData(false, 1e15f, 1e30f)]
    [InlineData(true, 1f, 0f)]
    [InlineData(false, .1f, -2f)]
    public void ExtremeLimitsStiffnessAndMassRatioRemainFinite(bool free, float range, float stiffness)
    {
        var a = Body with { BoneIndex = 0, Mass = 100 };
        var b = Body with { BoneIndex = 1, Mass = .01f, Position = Rest + Vector3.UnitX };
        var lower = new Vector3(free ? range : -range);
        var joint = new PhysicsJointDefinition("edge", 0, 1, 0, Rest + Vector3.UnitX * .5f, Vector3.Zero,
            lower, -lower, lower, -lower, new(stiffness), new(stiffness));
        var rest = new[] { Matrix4x4.CreateTranslation(a.Position), Matrix4x4.CreateTranslation(b.Position) };
        var model = new CharacterPhysicsDefinition([new(-1, rest[0]), new(-1, rest[1])], [a, b], [joint]);
        var backend = ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.BepuMmd, Vector3.Zero, null);
        using var session = new CharacterPhysicsSession(model, backend, rest);
        backend.ApplyImpulse(1, .02f * Vector3.UnitY, .0001f * Vector3.UnitZ);
        if (stiffness < 0) Assert.Contains(session.Diagnostics, d => d.Contains("Negative stiffness", StringComparison.Ordinal));
        for (int i = 0; i < 120; i++)
        {
            foreach (var bone in session.Advance(Dt, rest)) Finite(bone);
            Finite(session.GetBodyWorldTransform(0));
            Finite(session.GetBodyWorldTransform(1));
        }
        if (free) Assert.True(session.GetBodyWorldTransform(1).Translation.Y > Rest.Y + .5f);
    }

    [Fact]
    public void InvalidPmxJointPairsAreReportedWithoutDroppingTheValidJoint()
    {
        var source = MorphApplicationTests.Model([]);
        PmxRigidBody BodyAt(float x) => new() { Name = "body", EnglishName = "", BoneIndex = 0, Group = 0, CollisionGroup = 0,
            Shape = PmxRigidBodyShape.Sphere, ShapeSize = new(.1f), Translation = new(x, 0, 0), Rotation = Vector3.Zero,
            Mass = 1, TranslationDamping = 0, RotationDamping = 0, Repulsion = 0, Friction = 0, Operation = PmxRigidBodyOperation.Dynamic };
        PmxJoint Link(string name, int a, int b) => new() { Name = name, EnglishName = "", Type = PmxJointType.SpringDof6,
            RigidBodyAIndex = a, RigidBodyBIndex = b, Translation = Vector3.Zero, Rotation = Vector3.Zero,
            TranslationLowerLimit = Vector3.Zero, TranslationUpperLimit = Vector3.Zero, RotationLowerLimit = Vector3.Zero,
            RotationUpperLimit = Vector3.Zero, SpringTranslationFactor = Vector3.Zero, SpringRotationFactor = Vector3.Zero };
        var model = new PmxModel { Header = source.Header, Name = "fixture", EnglishName = "", Comment = "", EnglishComment = "",
            Vertices = source.Vertices, Faces = source.Faces, Materials = source.Materials, Textures = [], Bones = source.Bones,
            Morphs = [], DisplayFrames = [], SoftBodies = [], RigidBodies = [BodyAt(0), BodyAt(1)],
            Joints = [Link("self", 1, 1), Link("before", -1, 0), Link("after", 0, 2), Link("valid", 0, 1)] };
        var adapted = PmxCharacterPhysicsAdapter.Convert(model);
        Assert.Equal("valid", Assert.Single(adapted.Definition.Joints).Name);
        Assert.Equal(3, adapted.Diagnostics.Count);
        foreach (var name in new[] { "self", "before", "after" })
            Assert.Contains(adapted.Diagnostics, d => d.Contains("'" + name + "'", StringComparison.Ordinal));
        using var backend = ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.BepuMmd);
        backend.Initialize(adapted.Definition, adapted.Definition.BodyRestWorldTransforms.ToArray());
        backend.Step(Dt);
        Finite(backend.GetBodyWorldTransform(0));
        Finite(backend.GetBodyWorldTransform(1));
    }

    [Fact]
    public void AClockHitchTeleportAndAbruptStopRespectTheSessionBoundary()
    {
        var rest = Matrix4x4.CreateTranslation(Rest);
        using var session = new CharacterPhysicsSession(Definition(Body with { Mode = PhysicsBodyMode.Kinematic }),
            ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.BepuMmd, Vector3.Zero, null), [rest]);
        Finite(session.Advance(0, [rest])[0]);
        Assert.Equal(0, session.LastStepCount);
        var target = Matrix4x4.CreateTranslation(100, 20, -30);
        Finite(session.Advance(30, [target])[0]);
        Assert.Equal(CharacterPhysicsSession.MaximumSubsteps, session.LastStepCount);
        Assert.True(session.DiscardedSeconds > 29);
        var arrived = session.GetBodyWorldTransform(0);
        Assert.Equal(target.Translation, arrived.Translation);
        session.Advance(Dt, [target]);
        Assert.Equal(arrived, session.GetBodyWorldTransform(0));
        session.Reset([rest]);
        Assert.Equal(rest, session.GetBodyWorldTransform(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => session.Advance(86401, [rest]));
        Finite(session.Advance(Dt, [rest])[0]);
    }

    [Fact]
    public void AConnectedDynamicBodySurvivesWholeCharacterTeleportAndAbruptStop()
    {
        var root = Body with { Mode = PhysicsBodyMode.Kinematic };
        var tip = Body with { BoneIndex = 1, Position = Rest + Vector3.UnitY };
        var bones = new[] { Matrix4x4.CreateTranslation(root.Position), Matrix4x4.CreateTranslation(tip.Position) };
        var joint = new PhysicsJointDefinition("lock", 0, 1, 0, tip.Position, Vector3.Zero,
            Vector3.Zero, Vector3.Zero, Vector3.Zero, Vector3.Zero, Vector3.Zero, Vector3.Zero);
        var definition = new CharacterPhysicsDefinition([new(-1, bones[0]), new(0, bones[1])], [root, tip], [joint]);
        using var world = new SharedCharacterPhysicsSession(ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.BepuMmd, Vector3.Zero, null));
        var id = Guid.NewGuid();
        world.AddActor(id, definition, Matrix4x4.Identity, bones);
        var destination = Matrix4x4.CreateTranslation(100, 20, -30);
        var translated = bones.Select(b => b * destination).ToArray();
        for (int i = 0; i < 240; i++)
        {
            var sample = i == 0 ? bones : translated;
            foreach (var bone in world.Step([new(id, sample)])[id]) Finite(bone);
            Finite(world.GetBodyWorldTransform(id, 0));
            Finite(world.GetBodyWorldTransform(id, 1));
        }
        Assert.Equal(translated[0].Translation, world.GetBodyWorldTransform(id, 0).Translation);
        Assert.InRange(Vector3.Distance(translated[1].Translation, world.GetBodyWorldTransform(id, 1).Translation), 0, .01f);
    }

    [Fact]
    public void NonRigidSharedPlacementIsRejectedBeforeTheActorIsAdded()
    {
        var definition = Definition(Body);
        var rest = Matrix4x4.CreateTranslation(Rest);
        using var world = new SharedCharacterPhysicsSession(ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.BepuMmd));
        var id = Guid.NewGuid();
        Assert.Throws<ArgumentException>(() => world.AddActor(id, definition, Matrix4x4.CreateScale(2), [rest]));
        Assert.False(world.IsFaulted);
        Assert.False(world.ContainsActor(id));
        world.AddActor(id, definition, Matrix4x4.Identity, [rest]);
        var result = world.Step([new(id, [rest])]);
        Finite(result[id][0]);
        Finite(world.GetBodyWorldTransform(id, 0));
    }

    private static PmxRigidBody FallingSphere(float radius) => new()
    {
        Name = "ball", EnglishName = "", BoneIndex = 0, Shape = PmxRigidBodyShape.Sphere,
        Group = 0, CollisionGroup = ushort.MaxValue, ShapeSize = new(radius), Translation = new(0, 2, 0),
        Rotation = Vector3.Zero, Mass = 1, TranslationDamping = 0, RotationDamping = 0,
        Repulsion = 0, Friction = .5f, Operation = PmxRigidBodyOperation.Dynamic
    };

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static SceneProjectSession CreateBallProject(bool shared = true)
    {
        var model = MorphApplicationTests.Model([], [FallingSphere(.5f)]);
        var scene = new OriginalFrameScene(PmxOriginalStyleAdapter.FromRestPose(model).Scene,
            PmxOriginalOutlineAdapter.FromRestPose(model), new(Vector4.Zero, Matrix4x4.Identity, new(0, 0, 10), 30, 1));
        var layout = new SceneCompositionEditor();
        var id = layout.Add("ball", Path.GetFullPath("ball.pmx"), ModelRole.Character, scene).Id;
        var motion = new VmdMotion { BoneKeyframes = [new() { BoneName = "root" }, new() { BoneName = "root", Frame = 600 }] };
        var settings = new ProjectSettings { Physics = new() { Backend = ProjectPhysicsBackend.BepuMmd, SharedWorld = shared,
            GravityY = -10, GroundEnabled = true } };
        return new SceneProjectSession(layout, new(), [new(id, model, motion)], ProjectPhysicsRuntime.CreateProjectProvider(0), settings, cancellationToken: Token);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(float.Epsilon)]
    public void AnInvalidPmxColliderCannotReplaceTheRunningProject(float radius)
    {
        using var project = CreateBallProject();
        var frame = project.Advance(1d / 30, Token);
        var badModel = MorphApplicationTests.Model([], [FallingSphere(radius)]);
        Assert.ThrowsAny<ArgumentException>(() => project.Edit(edit => edit.Motions[0] = edit.Motions[0] with { Model = badModel }, Token));
        Assert.Same(frame, project.Frame);
        Assert.False(project.CanUndo);
        Assert.Equal(1d, project.CurrentFrame);
        var next = project.Advance(1d / 30, Token);
        Assert.Equal(2d, project.CurrentFrame);
        foreach (var vertex in next.Surface.Snapshot.Vertices)
        {
            Assert.True(float.IsFinite(vertex.Position.X));
            Assert.True(float.IsFinite(vertex.Position.Y));
            Assert.True(float.IsFinite(vertex.Position.Z));
        }
    }

    [Fact]
    public void LiveProjectAddsAndRemovesASimulatedCharacterWhileTheClockAdvances()
    {
        using var project = CreateBallProject();
        var original = Assert.Single(project.Objects);
        var model = MorphApplicationTests.Model([], [FallingSphere(.5f)]);
        var motion = new VmdMotion { BoneKeyframes = [new() { BoneName = "root" }, new() { BoneName = "root", Frame = 600 }] };
        for (int cycle = 0; cycle < 3; cycle++)
        {
            Guid added = default;
            project.Edit(edit =>
            {
                added = edit.Composition.Add("visitor", original.SourcePath, ModelRole.Character, original.Source).Id;
                edit.Composition.SetTransform(added, new(4, 0, 0), Quaternion.Identity, 1);
                edit.Motions.Add(new(added, model, motion));
            }, Token);
            Assert.Equal(2, project.Objects.Count);
            Assert.Contains(project.Actors, a => a.ObjectId == added && a.PhysicsEnabled);
            Assert.True(float.IsFinite(project.Advance(1d / 30, Token).Surface.Snapshot.Vertices[^1].Position.Y));
            project.Edit(edit => edit.RemoveObject(added), Token);
            Assert.Equal(original.Id, Assert.Single(project.Objects).Id);
            Assert.DoesNotContain(project.Actors, a => a.ObjectId == added);
            Assert.True(float.IsFinite(project.Advance(1d / 30, Token).Surface.Snapshot.Vertices[0].Position.Y));
            Assert.Equal((cycle + 1) * 2d, project.CurrentFrame);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ScalingAnActivePhysicsCharacterRespectsTheProjectWorldMode(bool shared)
    {
        using var project = CreateBallProject(shared);
        var before = project.Advance(1d / 30, Token);
        var actor = Assert.Single(project.Objects);
        void ChangeScale(SceneProjectEdit edit) =>
            edit.Composition.SetTransform(actor.Id, actor.Position, actor.Rotation, 1.5f);

        if (shared)
        {
            Assert.Throws<ArgumentException>(() => project.Edit(ChangeScale, Token));
            Assert.Same(before, project.Frame);
            Assert.Equal(1f, Assert.Single(project.Objects).Scale);
            Assert.False(project.CanUndo);
        }
        else
        {
            project.Edit(ChangeScale, Token);
            Assert.Equal(1.5f, Assert.Single(project.Objects).Scale);
            Assert.True(project.CanUndo);
        }

        Assert.Equal(1d, project.CurrentFrame);
        Assert.True(Assert.Single(project.Actors).PhysicsEnabled);
        float startY = project.Frame.Surface.Snapshot.Vertices[0].Position.Y;
        for (int frame = 0; frame < 45; frame++)
        {
            foreach (var vertex in project.Advance(1d / 30, Token).Surface.Snapshot.Vertices)
            {
                Assert.True(float.IsFinite(vertex.Position.X));
                Assert.True(float.IsFinite(vertex.Position.Y));
                Assert.True(float.IsFinite(vertex.Position.Z));
            }
        }
        Assert.Equal(46d, project.CurrentFrame);
        Assert.True(project.Frame.Surface.Snapshot.Vertices[0].Position.Y < startY - .1f);
    }

    [Fact]
    public void ChangingGroundInALiveProjectRebuildsTheCollisionPlane()
    {
        using var project = CreateBallProject();
        foreach (bool ground in new[] { true, false, true })
        {
            if (project.Settings.Physics.GroundEnabled != ground)
                project.Edit(edit => edit.Settings = edit.Settings with { Physics = edit.Settings.Physics with { GroundEnabled = ground } }, Token);
            float lastY = 0;
            for (int i = 0; i < 45; i++)
            {
                lastY = project.Advance(1d / 30, Token).Surface.Snapshot.Vertices[0].Position.Y;
                Assert.True(float.IsFinite(lastY));
            }
            if (ground) Assert.InRange(lastY, -1.52f, -1.48f);
            else Assert.True(lastY < -5);
        }
    }
}
