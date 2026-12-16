// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics.Bepu;
using Xunit;
using static Mda.Integration.Tests.RealtimeMotionBoundaryTests;

namespace Mda.Integration.Tests;

public sealed class CoupledContactSeekTests
{
    private const double Tick = 1d / 120;
    private const float Radius = .2f, Margin = .01f, BallOffset = .21f;
    private const byte ClothGroup = 1, BallGroup = 2;
    private static readonly Guid Cloth = new("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Ball = new("00000000-0000-0000-0000-000000000002");
    private static readonly Vector3[] Face = [new(0, 3, -2), new(0, 0, 4), new(0, -3, -2)];

    [Fact]
    public void FailedSeekKeepsContactAndHalfTickWhileCommittedSeekRestartsAtRest()
    {
        var token = TestContext.Current.CancellationToken;
        var owners = new List<MmdBepuPhysicsBackend>();
        using var scene = Open(.75, owners, rejectSecond: true);
        var history = ReplayPrefix();
        AssertRest(Read(scene, .75, 0));
        scene.StabilizePhysicsAtCurrentFrame(1, token);
        Compare(history[0], Read(scene, .75, 1));
        Pose AdvanceHalf(int half)
        {
            scene.Advance(Tick / 2, token);
            var pose = Read(scene, .75 + half / 8d, 1 + half / 2);
            Compare(history[half], pose);
            return pose;
        }

        AssertRest(AdvanceHalf(1));
        var hit = AdvanceHalf(2);
        AssertHeld(hit, AdvanceHalf(3));
        var coast = AdvanceHalf(4);
        AssertTransfer(hit, coast);
        var before = AdvanceHalf(5);
        AssertHeld(coast, before);
        var frame = scene.Frame;
        var actors = scene.Actors;
        var old = Assert.Single(owners);
        void AssertPreserved()
        {
            Assert.Same(frame, scene.Frame);
            Assert.Same(actors, scene.Actors);
            Compare(before, Read(scene, 1.375, 3));
            old.ValidateJointPullSupport();
        }

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var error = Assert.Throws<OperationCanceledException>(() => scene.Seek(1, cancelled.Token));
        Assert.Equal(cancelled.Token, error.CancellationToken);
        Assert.Single(owners);
        AssertPreserved();

        Assert.Throws<NotSupportedException>(() => scene.Seek(1, token));
        Assert.Equal(2, owners.Count);
        Assert.False(owners[1].SupportsCoupledSoftBodies);
        Assert.Throws<ObjectDisposedException>(owners[1].ValidateJointPullSupport);
        AssertPreserved();

        // The outstanding half tick belongs to the old world, even after both failed requests.
        var moving = AdvanceHalf(6);
        AssertTransfer(coast, moving);
        AssertHeld(moving, AdvanceHalf(7));
        var replacement = scene.Seek(1, token);
        Assert.Same(replacement, scene.Frame);
        Assert.NotSame(frame, replacement);
        Assert.Equal(3, owners.Count);
        Assert.Throws<ObjectDisposedException>(old.ValidateJointPullSupport);
        owners[2].ValidateJointPullSupport();

        var coldOwners = new List<MmdBepuPhysicsBackend>();
        using var cold = Open(1, coldOwners);
        for (int half = 0; half <= 4; half++)
        {
            if (half > 0)
            {
                cold.Advance(Tick / 2, token);
                scene.Advance(Tick / 2, token);
            }
            double target = 1 + half / 8d;
            var restart = Read(scene, target, half / 2);
            Compare(Read(cold, target, half / 2), restart);
            AssertRest(restart);
            if (half == 4)
            {
                Assert.Equal(moving.Frame, restart.Frame);
                Assert.True(moving.Root.M41 < restart.Root.M41);
                Assert.True(moving.Vertices[0].Position.X < restart.Vertices[0].Position.X);
            }
        }

        Close(cold, Assert.Single(coldOwners));
        Close(scene, owners[2]);
        Assert.Equal(before.Vertices, frame.Surface.Snapshot.Vertices.ToArray());
        Assert.Equal(1.375, Assert.Single(actors, a => a.ObjectId == Cloth).LocalFrame);
        Assert.Equal(1, Assert.Single(actors, a => a.ObjectId == Ball).LocalFrame);
    }

    private static Pose[] ReplayPrefix()
    {
        var token = TestContext.Current.CancellationToken;
        var owners = new List<MmdBepuPhysicsBackend>();
        using var control = Open(.75, owners);
        control.StabilizePhysicsAtCurrentFrame(1, token);
        var poses = new Pose[8];
        poses[0] = Read(control, .75, 1);
        for (int half = 1; half < poses.Length; half++)
        {
            control.Advance(Tick / 2, token);
            poses[half] = Read(control, .75 + half / 8d, 1 + half / 2);
        }
        Close(control, Assert.Single(owners));
        return poses;
    }

    private static void Close(SceneAnimationSession scene, MmdBepuPhysicsBackend owner)
    {
        scene.Dispose();
        Assert.Empty(scene.CleanupDiagnostics);
        Assert.Throws<ObjectDisposedException>(() => scene.Frame);
        Assert.Throws<ObjectDisposedException>(owner.ValidateJointPullSupport);
    }

    private sealed record Pose(double Frame, Matrix4x4 Root, SceneVertex[] Vertices);

    private static Pose Read(SceneAnimationSession scene, double frame, long steps)
    {
        Assert.False(scene.IsFaulted);
        Assert.Null(scene.FaultCause);
        Assert.Empty(scene.CleanupDiagnostics);
        Assert.True(scene.UsesSharedPhysicsWorld);
        Assert.Equal(frame, scene.CurrentFrame);
        Assert.Equal(steps, scene.SharedPhysicsStepCount);
        var actors = scene.Actors;
        Assert.Equal(2, actors.Count);
        var cloth = Assert.Single(actors, a => a.ObjectId == Cloth);
        var ball = Assert.Single(actors, a => a.ObjectId == Ball);
        Assert.True(cloth.PhysicsEnabled && ball.PhysicsEnabled);
        Assert.Equal(frame, cloth.LocalFrame);
        Assert.Equal(Math.Min(frame, 1), ball.LocalFrame);
        Assert.Equal(Matrix4x4.Identity, Assert.Single(scene.GetBoneWorldMatrices(Cloth)));
        var root = Assert.Single(scene.GetBoneWorldMatrices(Ball));
        var points = scene.Frame.Surface.Snapshot.Vertices.ToArray();
        Assert.Equal(6, points.Length);
        Assert.InRange(Math.Abs(points[3].Position.X - root.M41), 0, 1e-6f);
        var clock = FormattableString.Invariant(
            $"frame={scene.CurrentFrame:R} cloth={cloth.LocalFrame:R} ball={ball.LocalFrame:R} steps={scene.SharedPhysicsStepCount}");
        TestContext.Current.TestOutputHelper?.WriteLine(FormattableString.Invariant(
            $"{clock} root={root.M41:R} skin={points[3].Position.X:R} face={points[0].Position.X:R},{points[1].Position.X:R},{points[2].Position.X:R}"));
        return new(scene.CurrentFrame, root, points);
    }

    private static void Compare(Pose expected, Pose actual)
    {
        Assert.Equal(expected.Frame, actual.Frame);
        AssertHeld(expected, actual);
    }

    private static void AssertHeld(Pose expected, Pose actual)
    {
        Assert.Equal(expected.Root, actual.Root);
        Assert.Equal(expected.Vertices, actual.Vertices);
    }

    private static void AssertRest(Pose pose)
    {
        Assert.InRange(pose.Root.Translation.Length(), 0, 1e-6f);
        for (int i = 0; i < Face.Length; i++)
            Assert.InRange(Vector3.Distance(Face[i], pose.Vertices[i].Position), 0, 1e-6f);
    }

    private static void AssertTransfer(Pose first, Pose next)
    {
        // Centroid contact: inverse mass 1 + 3*(1/3)^2. One -4 push transfers -3 to the face.
        double speed = (next.Root.M41 - first.Root.M41) / Tick;
        Assert.InRange(speed, -1.005, -.995);
        Assert.InRange((next.Vertices[3].Position.X - first.Vertices[3].Position.X) / Tick, -1.005, -.995);
        double total = 0;
        for (int i = 0; i < Face.Length; i++)
        {
            float x = next.Vertices[i].Position.X;
            float prior = first.Vertices[i].Position.X;
            Assert.True(x < prior && prior < 0);
            total += (x - prior) / Tick;
        }
        AssertGap(first);
        AssertGap(next);
        Assert.InRange(total, -3.01, -2.99);
        Assert.InRange(Math.Abs(speed + total + 4), 0, .01);
    }

    private static void AssertGap(Pose pose)
    {
        float center = Vector3.Transform(BallOffset * Vector3.UnitX, pose.Root).X;
        float plane = pose.Vertices.Take(Face.Length).Average(v => v.Position.X);
        Assert.InRange(Math.Abs(center - plane - (Radius + Margin)), 0, 1e-6f);
    }

    private static SceneAnimationSession Open(double start, List<MmdBepuPhysicsBackend> owners, bool rejectSecond = false)
    {
        var cloth = FreeCloth();
        var ball = FreeBall(new PmxRigidBody
        {
            Name = "ball", EnglishName = "", BoneIndex = 0, Group = BallGroup, CollisionGroup = 1 << ClothGroup,
            Shape = PmxRigidBodyShape.Sphere, ShapeSize = new(Radius), Translation = new(BallOffset, 0, 0),
            Rotation = default, Mass = 1, TranslationDamping = 0, RotationDamping = 0,
            Repulsion = 0, Friction = 0, Operation = PmxRigidBodyOperation.Dynamic
        }, -4);
        var idle = new VmdMotion { BoneKeyframes = [new() { BoneName = "root", Frame = 4 }] };
        var push = new VmdMotion { MorphKeyframes = [
            new() { MorphName = "push" }, new() { MorphName = "push", Frame = 1, Weight = 1 }] };
        static EditableSceneObject Actor(Guid id, PmxModel model) =>
            new(id, model.Name, model.Name + ".pmx", ModelRole.Character, Rest(model), Vector3.Zero, Quaternion.Identity, 1);
        return new SceneAnimationSession([Actor(Cloth, cloth), Actor(Ball, ball)],
            [new(Cloth, cloth, idle), new(Ball, ball, push)], _ => throw new InvalidOperationException(),
            initialFrame: start, cancellationToken: TestContext.Current.CancellationToken, sharedPhysicsFactory: () =>
            {
                var backend = new MmdBepuPhysicsBackend(Vector3.Zero, groundY: null,
                    coupledSoftBodies: !rejectSecond || owners.Count != 1);
                owners.Add(backend);
                return backend;
            }, coupledSoftBodies: true) { ContinueAfterMotionEnd = true };
    }

    private static PmxModel FreeCloth()
    {
        var source = BepuWorkflowFixture.Model();
        return new PmxModel
        {
            Header = source.Header, Name = "cloth", EnglishName = "", Comment = "", EnglishComment = "",
            Bones = [source.Bones[0]], RigidBodies = [], Joints = [], Morphs = [], DisplayFrames = [],
            Faces = [new(0, 1, 2)], Materials = source.Materials, Textures = [],
            Vertices = Face.Select(p => new PmxVertex
            {
                Position = p, Normal = Vector3.UnitX, Uv = default, AdditionalUvs = [],
                WeightType = PmxVertexWeightType.Bdef1, BoneIndices = [0, -1, -1, -1],
                BoneWeights = [1, 0, 0, 0], EdgeScale = 1
            }).ToArray(),
            SoftBodies = [new()
            {
                Name = "face", EnglishName = "", Type = PmxSoftBodyType.TriMesh, MaterialIndex = 0,
                Group = ClothGroup, CollisionGroup = 1 << BallGroup, Flags = PmxSoftBodyFlags.None, BLinkLength = 2,
                ClusterCount = 0, TotalMass = 3, CollisionMargin = Margin, AeroModel = 0,
                Config = new(1, 0, 0, 0, 0, 0, .5f, 0, 1, 1, 1, 1), ClusterConfig = new(1, .1f, .5f, .5f, .5f, .5f),
                Iterations = new(0, 1, 0, 0), MaterialConfig = new(0, 0, 0), Anchors = [], PinVertexIndices = []
            }]
        };
    }
}
