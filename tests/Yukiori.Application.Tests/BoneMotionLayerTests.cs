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

public sealed class BoneMotionLayerTests
{
    [Theory]
    [InlineData(49)]
    [InlineData(463)]
    public void StandaloneHalfLayerPreservesWristAfterInverseBind(int tick)
    {
        using var actor = Load(Walk());
        // Encode the 120-degree VMD key with cos(60°) exactly 0.5, not a rounded float angle.
        var wave = new VmdMotion
        {
            BoneKeyframes = [
                Key("root", 0, new(20, 0, 0)), Key("arm", 0, new(0, 2, 0), 40),
                new() { BoneName = "arm", Frame = 4, Translation = new(0, 6, 0),
                    Rotation = new(0, 0, MathF.Sqrt(3) / 2, .5f) },
                Key("arm", 8, new(0, 2, 0), 40)
            ]
        };
        actor.SetBoneLayer(new(MmdBoneMotionAdapter.Convert(wave), ["root", "arm"]), .5f);
        float frame = tick / 64f;
        float rise = Math.Min(frame, 8 - frame);
        actor.SampleAt(frame);
        AssertArm(actor, (20 + frame) / 2, 2.5f + rise / 2, 30 + 10 * rise);
        var wrist = actor.CurrentSample.Surface.Snapshot.GetVertex(2).Position;
        actor.SetMotionTransition(Walk());
        actor.SampleAt(frame);
        Assert.Equal(wrist, actor.CurrentSample.Surface.Snapshot.GetVertex(2).Position);
    }

    [Fact]
    public void MissingMotionIsRejectedBeforeReadingTheMask()
    {
        static IEnumerable<string> InvalidMask()
        {
            yield return "arm";
            throw new InvalidOperationException();
        }

        Assert.Throws<ArgumentNullException>("motion", () => new BoneMotionLayer(null!, InvalidMask()));
    }

    [Fact]
    public void WalkAndWavePreserveFeetAndBaseChannelsAtQuarterFrames()
    {
        var walk = Walk();
        var wave = Wave();
        var originalWalk = VmdWriter.ToBytes(walk);
        var originalWave = VmdWriter.ToBytes(wave);
        using var actor = Load(walk);
        using var other = Load(walk);
        // footL is in the mask but has no track in B.
        var mask = new[] { "arm", "footL" };
        var layer = new BoneMotionLayer(MmdBoneMotionAdapter.Convert(wave), mask);
        mask[0] = "root";

        for (int quarter = 0; quarter <= 32; quarter++)
        {
            float t = quarter / 4f;
            float g = Math.Min(t, 8 - t);
            actor.SetBoneLayer(layer, g / 4);
            var pose = actor.SampleAt(t);
            var baseline = other.SampleAt(t);
            var bones = actor.BoneWorldMatrices;
            float stride = t <= 2 ? t : t <= 6 ? 4 - t : t - 8;
            float liftL = Math.Max(0, 1 - Math.Min(Math.Abs(t - 1), Math.Abs(t - 7)));
            float liftR = Math.Max(0, 1 - Math.Abs(t - 4) / 2);
            Assert.Equal(new Vector3(t + stride, liftL - 2, -1), bones[3].Translation);
            Assert.Equal(new Vector3(t - stride, liftR - 2, 1), bones[4].Translation);
            Assert.Equal(bones[3].Translation, pose.Surface.Snapshot.GetVertex(0).Position);
            Assert.Equal(bones[4].Translation, pose.Surface.Snapshot.GetVertex(1).Position);
            foreach (int i in new[] { 0, 1, 2, 3, 4, 7, 8, 9, 10 })
                Assert.Equal(other.BoneWorldMatrices[i], bones[i]);
            foreach (int i in new[] { 0, 1, 3 })
                Assert.Equal(baseline.Surface.Snapshot.GetVertex(i), pose.Surface.Snapshot.GetVertex(i));

            // B contributes only arm. Smile stays at 1/4, and only A switches IK and visibility.
            Assert.Equal(new Vector3(t, 2, 1), pose.Surface.Snapshot.GetVertex(3).Position);
            // Visibility holds the first key backwards. IK defaults to enabled before its first key.
            Assert.Equal(t >= 5, actor.IsVisible);
            Assert.Equal(other.IsVisible, actor.IsVisible);
            bool ik = t is < 3 or >= 5;
            Near(ik ? t : t + 1, ik ? 4 : 3, bones[Effector].Translation);
            Assert.Equal(new Vector3(t, 2, 0), other.BoneWorldMatrices[Arm].Translation);
            AssertArm(actor, t, 2 + (1 + g) * g / 4, 20 + 5 * g + 5 * g * g);
        }
        Assert.Equal(originalWalk, VmdWriter.ToBytes(walk));
        Assert.Equal(originalWave, VmdWriter.ToBytes(wave));
    }

    [Fact]
    public void SameFrameChangesDoNotAccumulateAndOnlyPublishOnEvaluation()
    {
        using var actor = Load(Walk());
        var wave = MmdBoneMotionAdapter.Convert(Wave());
        var layer = new BoneMotionLayer(wave, ["arm"]);
        var original = actor.SampleAt(4);
        var originalBones = actor.BoneWorldMatrices;
        actor.SetBoneLayer(layer);
        Assert.Same(original.Surface, actor.CurrentSample.Surface);
        actor.Advance(4, 0);
        AssertArm(actor, 4, 7, 120);
        actor.SetBoneLayer(layer, .5f);
        var half = actor.SampleAt(4);
        AssertArm(actor, 4, 4.5f, 70);
        actor.SetBoneLayer(layer, .5f);
        Assert.Same(half.Surface, actor.SampleAt(4).Surface);

        actor.SetBoneLayer(new(wave, ["root"]));
        actor.SampleAt(4);
        Assert.Equal(20, actor.BoneWorldMatrices[3].Translation.X);
        Assert.Equal(20, actor.BoneWorldMatrices[4].Translation.X);
        actor.SetBoneLayer(new(wave, ["root", "legL", "legR"]));
        actor.SampleAt(4);
        Assert.Equal(30, actor.BoneWorldMatrices[3].Translation.X);
        Assert.Equal(10, actor.BoneWorldMatrices[4].Translation.X);

        actor.SetBoneLayer(layer);
        actor.SampleAt(1.75);
        AssertArm(actor, 1.75f, 4.75f, 75);
        actor.ResetPhysics(4);
        AssertArm(actor, 4, 7, 120);
        actor.SetBoneLayer(null);
        actor.SampleAt(4);
        Assert.Equal(originalBones.ToArray(), actor.BoneWorldMatrices.ToArray());
        Assert.Equal(original.Surface.Snapshot.GetVertex(2), actor.CurrentSample.Surface.Snapshot.GetVertex(2));
        Assert.Equal(new Vector3(4, 2, 0), originalBones[Arm].Translation);
    }

    [Fact]
    public void InactiveLayersAndMissingTracksRetainBasePose()
    {
        using var actor = Load(Walk());
        var clip = MmdBoneMotionAdapter.Convert(Wave());
        var layer = new BoneMotionLayer(clip, ["arm"]);
        var missing = new BoneMotionLayer(new MotionClip([new("arm", [])]), ["arm"]);
        foreach (double frame in new[] { 2.25, 3, 4, 4.75, 5, 5.25 })
        {
            actor.SetBoneLayer(null);
            var baseline = actor.SampleAt(frame);
            foreach (var empty in new BoneMotionLayer[] { new(clip, []), new(clip, ["tip"]), new(clip, ["ARM"]), missing })
            {
                actor.SetBoneLayer(layer);
                actor.SampleAt(frame);
                actor.SetBoneLayer(empty);
                Assert.Equal(baseline.Surface.Snapshot.Vertices.ToArray(), actor.SampleAt(frame).Surface.Snapshot.Vertices.ToArray());
            }
            actor.SetBoneLayer(layer);
            actor.SampleAt(frame);
            actor.SetBoneLayer(layer, 0);
            Assert.Equal(baseline.Surface.Snapshot.Vertices.ToArray(), actor.SampleAt(frame).Surface.Snapshot.Vertices.ToArray());
        }
    }

    [Fact]
    public void UnmaskedEffectorCanFollowMaskedGoalOnlyWhenBaseIkIsEnabled()
    {
        using var actor = Load(Walk());
        var motion = new VmdMotion { BoneKeyframes = [Key("goal", 0, new(0, -2, 0))] };
        actor.SetBoneLayer(new(MmdBoneMotionAdapter.Convert(motion), ["goal"]));
        actor.SampleAt(4.75);
        Near(5.75, 3, actor.BoneWorldMatrices[Effector].Translation);
        actor.SampleAt(5);
        Near(5, 2, actor.BoneWorldMatrices[Effector].Translation);
        var pose = actor.SampleAt(5, enableIk: false, enableMorphs: false);
        Near(6, 3, actor.BoneWorldMatrices[Effector].Translation);
        Assert.Equal(new Vector3(5, 2, 0), pose.Surface.Snapshot.GetVertex(3).Position);
    }

    [Fact]
    public void InvalidWeightDoesNotReplaceLayerAndDisposalRejectsChanges()
    {
        using var actor = Load(Walk());
        actor.SetBoneLayer(new(MmdBoneMotionAdapter.Convert(Wave()), ["arm"]));
        foreach (float weight in new[] { -.1f, 1.1f, float.NaN, float.PositiveInfinity, float.NegativeInfinity })
            Assert.Throws<ArgumentOutOfRangeException>(() => actor.SetBoneLayer(null, weight));
        actor.SampleAt(4);
        AssertArm(actor, 4, 7, 120);
        actor.Dispose();
        Assert.Throws<ObjectDisposedException>(() => actor.SetBoneLayer(null));
    }

    [Fact]
    public void LayerUsesOwnCurvesAndBaseClockAndBlendsAcrossTheShortArc()
    {
        var model = SharedPhysicsFixture.Model(physics: false);
        using var actor = Load(new() { BoneKeyframes = [Key("root", 0, default, 170), Key("root", 4, default, 170)] }, model);
        var ease = BoneCurves.Linear with { X = new(0, 0, 1, 0) };
        var rotation = Turn(-170);
        var clip = new MotionClip([new("root", [
            new(0, Vector3.Zero, rotation, ease), new(8, new(8, 0, 0), rotation, BoneCurves.Linear)
        ])], SegmentCurveOwnership.Previous);
        actor.SetBoneLayer(new(clip, ["root"]), .5f);
        actor.SampleAt(9);
        Assert.Equal(4u, actor.DurationFrames);
        var root = actor.BoneWorldMatrices[0];
        // At frame 4 the curve parameter is 1/2, y = (1/2)^3. The half turn faces -X.
        Assert.Equal(new Vector3(.5f, 0, 0), root.Translation);
        Near(-1, 0, Vector3.TransformNormal(Vector3.UnitX, root));
    }

    [Fact]
    public void PhysicsSeesLayerBeforeSteppingAndOnlyBaseControlsTime()
    {
        using var actor = Load(SharedPhysicsFixture.Motion(8, new(8, 0, 0)), SharedPhysicsFixture.Model(PmxRigidBodyOperation.Static));
        var backend = new TrackingSharedBackend();
        var layer = new BoneMotionLayer(MmdBoneMotionAdapter.Convert(Wave()), ["root"]);
        actor.SetBoneLayer(layer);
        actor.EnablePhysicsAt(backend, 0);
        Assert.Equal(20, Assert.Single(backend.Bodies).Transform.Translation.X);
        actor.SetBoneLayer(layer, .5f);
        Assert.Equal(0, backend.Steps);
        actor.Advance(1, 1.0 / 30);
        Assert.Equal(10.5f, Assert.Single(backend.Bodies).Transform.Translation.X);
        Assert.Equal(10.5f, actor.BoneWorldMatrices[0].Translation.X);
        Assert.Equal(actor.PhysicsLastStepCount, backend.Steps);
        Assert.True(backend.Steps > 0);
        int steps = backend.Steps;
        actor.SetBoneLayer(null);
        actor.SampleAt(1);
        Assert.Equal(1, Assert.Single(backend.Bodies).Transform.Translation.X);
        Assert.Equal(steps, backend.Steps);
    }
}

internal static class WalkAndWaveFixture
{
    internal const int Arm = 5, Tip = 6, Effector = 9;

    internal static void AssertArm(CharacterAnimationController actor, float x, float y, double degrees)
    {
        var arm = actor.BoneWorldMatrices[Arm];
        Assert.Equal(new Vector3(x, y, 0), arm.Translation);
        double angle = degrees * Math.PI / 180;
        double dx = Math.Cos(angle), dy = Math.Sin(angle);
        Near(dx, dy, Vector3.TransformNormal(Vector3.UnitX, arm));
        Near(x + dx, y + dy, actor.BoneWorldMatrices[Tip].Translation);
        Near(x + dx, y + dy, actor.CurrentSample.Surface.Snapshot.GetVertex(2).Position);
    }

    internal static void Near(double x, double y, Vector3 actual)
        => Assert.True(Math.Abs(x - actual.X) <= 1e-6 && Math.Abs(y - actual.Y) <= 1e-6 && Math.Abs(actual.Z) <= 1e-6,
            $"Expected ({x}, {y}, 0), got {actual}");

    internal static CharacterAnimationController Load(VmdMotion motion, PmxModel? model = null)
    {
        using var pmx = new MemoryStream(PmxWriter.ToBytes(model ?? Rig()));
        using var vmd = new MemoryStream(VmdWriter.ToBytes(motion));
        return PmxCharacterLoader.Load(pmx, vmd);
    }

    internal static PmxModel Rig()
    {
        var triangle = SharedPhysicsFixture.Model(physics: false);
        PmxBone Bone(string name, Vector3 position, int parent = 0) => new()
        {
            Name = name, EnglishName = "", Position = position, ParentIndex = parent, DeformDepth = 0,
            Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate
        };
        PmxBone[] bones = [
            Bone("root", default, -1), Bone("legL", new(0, -1, -1)), Bone("legR", new(0, -1, 1)),
            Bone("footL", new(0, -2, -1), 1), Bone("footR", new(0, -2, 1), 2),
            Bone("arm", Vector3.UnitY), Bone("tip", new(1, 1, 0), Arm), Bone("eye", new(0, 2, 0)),
            Bone("joint", new(0, 3, 0)), Bone("eff", new(1, 3, 0), 8),
            new() { Name = "goal", EnglishName = "", Position = new(0, 4, 0), ParentIndex = 0, DeformDepth = 0,
                Flags = PmxBoneFlags.Ik, IkTargetBoneIndex = Effector, IkIterationCount = 4, IkLimit = MathF.PI,
                IkLinks = [new(8, false, default, default)] }
        ];
        PmxVertex Vertex(int bone, Vector3 position) => new()
        {
            Position = position, Normal = Vector3.UnitZ, Uv = default, AdditionalUvs = [],
            WeightType = PmxVertexWeightType.Bdef1, BoneIndices = [bone, -1, -1, -1], BoneWeights = [1, 0, 0, 0], EdgeScale = 1
        };
        return new()
        {
            Header = triangle.Header, Name = "walk", EnglishName = "", Comment = "", EnglishComment = "",
            Textures = [], Materials = [triangle.Materials[0], triangle.Materials[0]], Faces = [new(0, 1, 2), new(0, 2, 3)],
            Bones = bones, Vertices = [Vertex(3, bones[3].Position), Vertex(4, bones[4].Position),
                Vertex(Tip, bones[Tip].Position), Vertex(0, new(0, 2, 0))],
            Morphs = [new() { Name = "smile", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Position,
                PositionOffsets = [new(3, new(0, 0, 4))] }],
            DisplayFrames = [], RigidBodies = [], Joints = [], SoftBodies = []
        };
    }

    internal static Quaternion Turn(float degrees) => Quaternion.CreateFromAxisAngle(Vector3.UnitZ, degrees * MathF.PI / 180);
    internal static VmdBoneKeyframe Key(string name, uint frame, Vector3 offset, float degrees = 0)
        => new() { BoneName = name, Frame = frame, Translation = offset, Rotation = Turn(degrees) };

    internal static VmdMotion Walk() => new()
    {
        BoneKeyframes = [
            Key("root", 8, new(8, 0, 0)), Key("arm", 0, Vector3.UnitY, 20),
            Key("legL", 2, new(2, 0, 0)), Key("legL", 6, new(-2, 0, 0)), Key("legL", 8, default),
            Key("legR", 2, new(-2, 0, 0)), Key("legR", 6, new(2, 0, 0)), Key("legR", 8, default),
            Key("footL", 1, Vector3.UnitY), Key("footL", 2, default), Key("footL", 6, default),
            Key("footL", 7, Vector3.UnitY), Key("footL", 8, default),
            Key("footR", 2, default), Key("footR", 4, Vector3.UnitY), Key("footR", 6, default)
        ],
        MorphKeyframes = [new() { MorphName = "smile", Weight = .25f }],
        IkKeyframes = [new() { Frame = 3, Visible = false, Switches = [new("goal", false)] },
            new() { Frame = 5, Switches = [new("goal", true)] }]
    };

    internal static VmdMotion Wave() => new()
    {
        BoneKeyframes = [
            Key("root", 0, new(20, 0, 0)), Key("legL", 0, new(10, 0, 0)), Key("legR", 0, new(-10, 0, 0)),
            Key("arm", 0, new(0, 2, 0), 40), Key("arm", 4, new(0, 6, 0), 120), Key("arm", 8, new(0, 2, 0), 40)
        ],
        MorphKeyframes = [new() { MorphName = "smile", Weight = 1 }],
        IkKeyframes = [new() { Visible = false, Switches = [new("goal", false)] }]
    };
}
