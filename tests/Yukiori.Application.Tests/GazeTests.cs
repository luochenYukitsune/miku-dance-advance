// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Animation;
using Yukiori.Formats;
using Xunit;
using static Yukiori.Application.Tests.WalkAndWaveFixture;

namespace Yukiori.Application.Tests;

public sealed class GazeTests
{
    private const int Shared = 2, Left = 3, Right = 4;
    private static Quaternion Yaw(float degrees) => Quaternion.CreateFromAxisAngle(Vector3.UnitY, degrees * MathF.PI / 180);
    private static Dictionary<string, Quaternion> Aim(string name, float degrees) => new() { [name] = Yaw(degrees) };

    private static VmdMotion Motion(float shared = 0, float left = 0, float right = 0) => new()
    {
        BoneKeyframes = [
            new() { BoneName = "neck", Rotation = Yaw(5) },
            new() { BoneName = "head", Rotation = Yaw(10) },
            new() { BoneName = "control", Rotation = Yaw(shared) },
            new() { BoneName = "left", Rotation = Yaw(left), Translation = new(0, .25f, 0) },
            new() { BoneName = "right", Rotation = Yaw(right) }
        ],
        MorphKeyframes = [new() { MorphName = "blink" }, new() { MorphName = "blink", Frame = 4, Weight = 1 }]
    };

    private static PmxModel Rig()
    {
        var triangle = SharedPhysicsFixture.Model(physics: false);
        PmxBone Bone(string name, int parent, int grant = -1, int depth = 0) => new()
        {
            Name = name, EnglishName = "", ParentIndex = parent, Position = Vector3.Zero, DeformDepth = depth,
            Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate |
                (grant >= 0 ? PmxBoneFlags.AppendRotate : PmxBoneFlags.None),
            AppendBoneIndex = grant, AppendWeight = grant >= 0 ? 1 : 0
        };
        PmxVertex Vertex(int bone) => new()
        {
            Position = new(0, 1, 1), Normal = Vector3.UnitZ, Uv = default, AdditionalUvs = [],
            WeightType = PmxVertexWeightType.Bdef1, BoneIndices = [bone, -1, -1, -1],
            BoneWeights = [1, 0, 0, 0], EdgeScale = 1
        };
        return new()
        {
            Header = triangle.Header, Name = "eyes", EnglishName = "", Comment = "", EnglishComment = "",
            Materials = triangle.Materials, Faces = triangle.Faces, Textures = [], DisplayFrames = [],
            RigidBodies = [], Joints = [], SoftBodies = [],
            Bones = [
                Bone("neck", -1), Bone("head", 0), Bone("control", 1),
                Bone("left", 1, Shared, 1), Bone("right", 1, Shared, 1),
                Bone("indirect", 1, Left, 2), Bone("child", Left, depth: 2)
            ],
            Vertices = [Vertex(Left), Vertex(Right), Vertex(1)],
            Morphs = [new() { Name = "blink", EnglishName = "", ControlPanel = 2, Type = PmxMorphType.Position,
                PositionOffsets = [new(0, -Vector3.UnitY), new(1, -Vector3.UnitY)] }]
        };
    }

    private static void CheckEye(CharacterAnimationController actor, int index, double yaw, double lid)
    {
        double angle = yaw * Math.PI / 180;
        double x = Math.Sin(angle), z = Math.Cos(angle);
        var direction = Vector3.TransformNormal(Vector3.UnitZ, actor.BoneWorldMatrices[index]);
        Near(x, z, new(direction.X, direction.Z, direction.Y));
        Vector3 vertex = actor.CurrentSample.Surface.Snapshot.GetVertex(index - Left).Position;
        Near(x, z, new(vertex.X, vertex.Z, vertex.Y - (float)lid));
    }

    [Fact]
    public void SharedControlPreservesIndividualMotionBlinkAndTranslation()
    {
        using var actor = Load(Motion(left: 8, right: -4), Rig());
        var map = Aim("control", 15);
        Assert.Empty(actor.SetGazeLayer(map));
        map["control"] = Yaw(-60);
        foreach (double t in new[] { 2, 1.25, 4, 2 })
        {
            actor.SampleAt(t);
            CheckEye(actor, Left, 38, 1.25 - t / 4);
            CheckEye(actor, Right, 26, 1 - t / 4);
        }
        actor.SetExpressionLayer(new() { MorphKeyframes = [new() { MorphName = "blink", Weight = 1 }] }, ["blink"]);
        actor.SampleAt(2);
        CheckEye(actor, Left, 38, .25);
        actor.SampleAt(2, enableMorphs: false);
        CheckEye(actor, Left, 38, 1.25);
    }

    [Fact]
    public void PitchActsBeforeParentYawAndTheLidMovesInTheRotatedEyeFrame()
    {
        using var actor = Load(Motion(), Rig());
        actor.SetGazeLayer(new Dictionary<string, Quaternion>
        {
            ["left"] = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 3)
        });
        var pose = actor.SampleAt(2);
        double s = Math.Sin(Math.PI / 12), c = Math.Cos(Math.PI / 12);
        double u = .5, v = Math.Sqrt(3) / 2; // cos and sin of 60 degrees
        var ray = Vector3.TransformNormal(Vector3.UnitZ, actor.BoneWorldMatrices[Left]);
        Near(s * u, -v, new(ray.X, ray.Y, (float)(ray.Z - c * u)));
        // The eyelid point (0, .5, 1) is pitched, then translated .25 along Y.
        double depth = .5 * v + u;
        var point = pose.Surface.Snapshot.GetVertex(0).Position;
        Near(s * depth, .25 + .5 * u - v, new(point.X, point.Y, (float)(point.Z - c * depth)));
        CheckEye(actor, Right, 15, .5);
    }

    [Fact]
    public void EquivalentTargetsUseTheSameShortArcEvenAtExtremeScales()
    {
        using var actor = Load(Motion(), Rig());
        foreach (float scale in new[] { float.Epsilon, -float.Epsilon, float.MaxValue, -float.MaxValue })
        {
            actor.SetGazeLayer(new Dictionary<string, Quaternion> { ["left"] = new(0, scale, 0, scale) }, .5f);
            actor.SampleAt(2);
            CheckEye(actor, Left, 60, .75);
            actor.SetGazeLayer(new Dictionary<string, Quaternion> { ["left"] = new(0, scale, 0, 0) }, .5f);
            actor.SampleAt(2);
            CheckEye(actor, Left, 105, .75);
        }
    }

    [Fact]
    public void IndependentEyesKeepTheUnselectedControlAndClearBackToTheSameFrame()
    {
        using var actor = Load(Motion(6, 8, -4), Rig());
        using var other = Load(Motion(6, 8, -4), Rig());
        other.SampleAt(2);
        var targets = new Dictionary<string, Quaternion> { ["left"] = Yaw(16), ["right"] = Yaw(-14) };
        actor.SetGazeLayer(targets, .5f);
        actor.SampleAt(2);
        CheckEye(actor, Left, 33, .75);
        CheckEye(actor, Right, 12, .5);
        Assert.Equal(other.BoneWorldMatrices[Shared], actor.BoneWorldMatrices[Shared]);
        actor.SetGazeLayer(targets, 0);
        actor.SampleAt(2);
        Assert.Equal(other.BoneWorldMatrices.ToArray(), actor.BoneWorldMatrices.ToArray());
        actor.SetGazeLayer(targets);
        actor.SampleAt(2);
        CheckEye(actor, Left, 37, .75);
        CheckEye(actor, Right, 7, .5);
        actor.SetGazeLayer(null);
        actor.SampleAt(2);
        Assert.Equal(other.BoneWorldMatrices.ToArray(), actor.BoneWorldMatrices.ToArray());
    }

    [Theory]
    [InlineData("control", "left")]
    [InlineData("right", "control")]
    [InlineData("head", "left")]
    [InlineData("indirect", "control")]
    [InlineData("control", "child")]
    public void InheritedTargetsAreRejectedWithoutReplacingTheActiveGaze(string first, string second)
    {
        using var actor = Load(Motion(), Rig());
        actor.SetGazeLayer(Aim("control", 15));
        var sample = actor.SampleAt(2);
        CheckEye(actor, Left, 30, .75);
        Assert.Throws<ArgumentException>(() => actor.SetGazeLayer(
            new Dictionary<string, Quaternion> { [first] = Yaw(15), [second] = Yaw(15) }));
        Assert.Same(sample.Surface, actor.SampleAt(2).Surface);
        actor.SampleAt(1);
        CheckEye(actor, Left, 30, 1);
    }

    [Fact]
    public void MissingNamesAreReportedAndInvalidInputsDoNotChangeTheBinding()
    {
        using var actor = Load(Motion(), Rig());
        var pair = new Dictionary<string, Quaternion> { ["left"] = Yaw(15), ["RIGHT"] = Yaw(15) };
        Assert.Contains("RIGHT", Assert.Single(actor.SetGazeLayer(pair)));
        foreach (var invalid in new[] { Quaternion.Zero, new Quaternion(0, 0, float.NaN, 1) })
            Assert.Throws<ArgumentException>(() => actor.SetGazeLayer(new Dictionary<string, Quaternion> { ["left"] = invalid }));
        foreach (float weight in new[] { -1, float.PositiveInfinity, float.NaN, MathF.BitIncrement(1) })
            Assert.Throws<ArgumentOutOfRangeException>(() => actor.SetGazeLayer(null, weight));
        pair.Add("control", Yaw(15));
        Assert.Throws<ArgumentException>(() => actor.SetGazeLayer(pair));
        actor.SampleAt(2);
        CheckEye(actor, Left, 30, .75);
        CheckEye(actor, Right, 15, .5);
        Assert.Contains("unknown", Assert.Single(actor.SetGazeLayer(Aim("unknown", 30))));
        actor.SampleAt(2);
        CheckEye(actor, Left, 15, .75);
        actor.Dispose();
        Assert.Throws<ObjectDisposedException>(() => actor.SetGazeLayer(null));
    }

    [Fact]
    public void SplicesFreezeNeitherTheBoneLayerNorGaze()
    {
        using var actor = Load(Motion(left: 8), Rig());
        actor.SetMotionTransition(Motion(left: 28), durationFrames: 4);
        actor.SetBoneLayer(BoneMotionLayer.CreateAdditive(new MotionClip([new("left", [
            new(0, default, Yaw(10), BoneCurves.Linear)
        ])]), ["left"]));
        actor.SetGazeLayer(Aim("left", 48), .5f);
        for (int i = 0; i < 3; i++)
        {
            if (i > 0) actor.InterruptMotionTransition(Motion(), 2, 2);
            actor.SampleAt(2);
            // 15 parent + midpoint(18 base + 10 layer, 48 gaze)
            CheckEye(actor, Left, 53, .75);
        }
        actor.SetGazeLayer(Aim("left", -8));
        actor.SampleAt(2);
        CheckEye(actor, Left, 7, .75);
        actor.SetGazeLayer(null);
        actor.SampleAt(2);
        CheckEye(actor, Left, 43, .75);
        actor.SetBoneLayer(null);
        actor.SampleAt(2);
        CheckEye(actor, Left, 33, .75);
        actor.SampleAt(1);
        CheckEye(actor, Left, 23, 1);
    }
}
