// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Formats;
using Xunit;
using static Yukiori.Application.Tests.WalkAndWaveFixture;

namespace Yukiori.Application.Tests;

public sealed partial class MotionTransitionTests
{
    // A walks and keeps a quarter smile. B starts with IK and visibility off, then enables both.
    private static VmdMotion A() => new()
    {
        BoneKeyframes = Walk().BoneKeyframes, MorphKeyframes = Walk().MorphKeyframes,
        IkKeyframes = [new() { Frame = 3, Switches = [new("goal", false)] },
            new() { Frame = 5, Switches = [new("goal", true)] }]
    };

    private static VmdMotion B() => new()
    {
        BoneKeyframes = Wave().BoneKeyframes,
        MorphKeyframes = [new() { MorphName = "smile", Weight = .5f },
            new() { MorphName = "smile", Frame = 4, Weight = 1 },
            new() { MorphName = "smile", Frame = 8, Weight = .5f }],
        IkKeyframes = [new() { Visible = false, Switches = [new("goal", false)] },
            new() { Frame = 3, Switches = [new("goal", true)] }]
    };

    [Theory]
    [InlineData(0, 0, 0, 20, true)]
    [InlineData(1, 5, 3.96875, 26.25, true)]
    [InlineData(2, 16, 11, 50, false)]
    [InlineData(3, 27, 17.34375, 87.5, true)]
    [InlineData(4, 32, 20, 120, true)]
    public void FullBodyTransitionUsesOriginalLocalInputs(int frame, int parts, float x, double degrees, bool enabled)
    {
        using var actor = Load(A());
        actor.SetMotionTransition(B(), durationFrames: 4);
        var pose = actor.SampleAt(frame);
        float weight = parts / 32f;
        Assert.Equal(x, actor.BoneWorldMatrices[0].Translation.X);
        AssertArm(actor, x, 2 + weight * (1 + frame), degrees);
        Assert.Equal(1 + weight * (1 + frame / 2f), pose.Surface.Snapshot.GetVertex(3).Position.Z);
        Assert.Equal(enabled, actor.IsVisible);
        Near(enabled ? x : x + 1, enabled ? 4 : 3, actor.BoneWorldMatrices[Effector].Translation);

        // Only A has the footR lift, peaking at frame 4. Full B must no longer lift the right foot.
        float lift = Math.Max(0, frame - 2) / 2f;
        float y = -2 + (1 - weight) * lift;
        Assert.Equal(y, actor.BoneWorldMatrices[4].Translation.Y);
        Assert.Equal(y, pose.Surface.Snapshot.GetVertex(1).Position.Y);
    }

    [Theory]
    [InlineData(0.5, 11, true)]
    [InlineData(1.5, 81, true)]
    [InlineData(2.5, 175, false)]
    [InlineData(3.5, 245, true)]
    public void FractionalFramesSampleBothClocksBeforeMixing(float t, int parts, bool enabled)
    {
        using var actor = Load(A());
        actor.SetMotionTransition(B(), durationFrames: 4);
        var pose = actor.Advance(t, 0);
        float a = parts / 256f;
        var arm = actor.BoneWorldMatrices[Arm];
        Assert.Equal(new Vector3(t + (20 - t) * a, 2 + (1 + t) * a, 0), arm.Translation);
        double angle = (20 + a * (20 + 20 * t)) * Math.PI / 180;
        Near(Math.Cos(angle), Math.Sin(angle), Vector3.TransformNormal(Vector3.UnitX, arm));
        Assert.Equal(1 + a * (1 + t / 2), pose.Surface.Snapshot.GetVertex(3).Position.Z);
        Assert.Equal(enabled, actor.IsVisible);
    }

    [Fact]
    public void MidpointUsesTimeAndIncomingSwitchesUseTheirLocalClock()
    {
        using var actor = Load(A());
        actor.SetMotionTransition(B(), durationFrames: 4);
        foreach (double t in new[] { Math.BitDecrement(2d), 2, Math.BitIncrement(2d), Math.BitDecrement(3d), 3, 2, 0 })
        {
            actor.SampleAt(t);
            bool enabled = t is < 2 or >= 3;
            Assert.Equal(enabled, actor.IsVisible);
            Assert.Equal(enabled ? 4 : 3, actor.BoneWorldMatrices[Effector].Translation.Y, 6);
        }
        actor.SetMotionTransition(B(), targetStartFrame: 2);
        actor.SampleAt(Math.BitDecrement(1d));
        Assert.False(actor.IsVisible);
        Assert.Equal(3, actor.BoneWorldMatrices[Effector].Translation.Y);
        actor.SampleAt(1);
        Assert.True(actor.IsVisible);
        Near(20, 4, actor.BoneWorldMatrices[Effector].Translation);

        var pose = actor.SampleAt(3, enableIk: false, enableMorphs: false);
        Assert.True(actor.IsVisible);
        Assert.Equal(3, actor.BoneWorldMatrices[Effector].Translation.Y);
        Assert.Equal(0, pose.Surface.Snapshot.GetVertex(3).Position.Z);
    }

    [Fact]
    public void HardCutAndReplacementInvalidateSameFrameWithoutMutatingOtherActors()
    {
        using var actor = Load(A());
        using var other = Load(A());
        var b = B();
        var bytes = VmdWriter.ToBytes(b);
        var before = actor.SampleAt(4);
        actor.SetMotionTransition(b, startFrame: 4);
        Assert.Same(before.Surface, actor.CurrentSample.Surface);
        actor.SampleAt(3.75);
        AssertArm(actor, 3.75f, 2, 20);
        actor.SampleAt(4);
        AssertArm(actor, 20, 3, 40);
        Assert.False(actor.IsVisible);
        Assert.Equal(12u, actor.DurationFrames);
        actor.SetMotionTransition(b, startFrame: 4, targetStartFrame: 4);
        actor.SampleAt(4);
        AssertArm(actor, 20, 7, 120);
        Assert.True(actor.IsVisible);
        Assert.Equal(8u, actor.DurationFrames);
        actor.SetMotionTransition(b, durationFrames: 4);
        var middle = actor.SampleAt(2);
        Assert.Same(middle.Surface, actor.SampleAt(2).Surface);
        actor.SampleAt(7);
        actor.SampleAt(2);
        AssertArm(actor, 11, 3.5f, 50);
        other.SampleAt(2);
        AssertArm(other, 2, 2, 20);
        actor.SetMotionTransition(null);
        actor.SampleAt(2);
        Assert.Equal(other.BoneWorldMatrices.ToArray(), actor.BoneWorldMatrices.ToArray());
        Assert.Equal(bytes, VmdWriter.ToBytes(b));
    }

    [Fact]
    public void EachSideHoldsItsOwnEndpointAndTheBlendCanOutlastBoth()
    {
        using var actor = Load(A());
        actor.SetMotionTransition(B(), startFrame: 7, durationFrames: 4, targetStartFrame: 7);
        Assert.Equal(11u, actor.DurationFrames);
        actor.SampleAt(9);
        // A@8 and B@8, each with weight 1/2. B has returned to 40 degrees.
        AssertArm(actor, 14, 2.5f, 30);
        Assert.Equal(1.5f, actor.CurrentSample.Surface.Snapshot.GetVertex(3).Position.Z);
        actor.SampleAt(15);
        AssertArm(actor, 20, 3, 40);
        actor.SetMotionTransition(B(), startFrame: 3, durationFrames: 2, targetStartFrame: 1);
        actor.SampleAt(4);
        // A@4 and B@2. Time remapping must also apply to visibility, IK and smile.
        AssertArm(actor, 12, 3.5f, 50);
        Assert.False(actor.IsVisible);
        Assert.Equal(2, actor.CurrentSample.Surface.Snapshot.GetVertex(3).Position.Z);
        Assert.Equal(10u, actor.DurationFrames);
        actor.SampleAt(10);
        AssertArm(actor, 20, 3, 40);
    }

    [Fact]
    public void BoneLayerRunsOnceOnTheBlendedBaseAndKeepsItsOwnClock()
    {
        using var actor = Load(A());
        actor.SetMotionTransition(B(), startFrame: 2, durationFrames: 4);
        var layer = new VmdMotion { BoneKeyframes = [Key("arm", 8, new(0, 10, 0), 160)] };
        actor.SetBoneLayer(new(MmdBoneMotionAdapter.Convert(layer), ["arm", "footR"]), .5f);
        actor.SampleAt(4);
        // A@4 + B@2 -> 50 degrees, arm Y=3.5. Layer@4 -> 80 degrees, Y=6.
        AssertArm(actor, 12, 4.75f, 65);
        Assert.Equal(-1.5f, actor.BoneWorldMatrices[4].Translation.Y);
        actor.ResetPhysics(4);
        AssertArm(actor, 12, 4.75f, 65);
        actor.SetBoneLayer(null);
        actor.SampleAt(4);
        AssertArm(actor, 12, 3.5f, 50);
    }

    [Fact]
    public void MissingTracksFadeBothWaysAndInvalidSchedulesDoNotReplaceTheLastOne()
    {
        using var actor = Load(A());
        var empty = new VmdMotion();
        actor.SetMotionTransition(empty, durationFrames: 4);
        actor.SampleAt(2);
        AssertArm(actor, 1, 1.5f, 10);
        Assert.Equal(.5f, actor.CurrentSample.Surface.Snapshot.GetVertex(3).Position.Z);
        actor.SampleAt(4);
        AssertArm(actor, 0, 1, 0);
        Assert.Equal(0, actor.CurrentSample.Surface.Snapshot.GetVertex(3).Position.Z);
        Assert.Throws<ArgumentOutOfRangeException>(() => actor.SetMotionTransition(B(), uint.MaxValue, 1));
        Assert.Throws<ArgumentOutOfRangeException>("targetStartFrame", () => actor.SetMotionTransition(B(), targetStartFrame: 9));
        Assert.Throws<ArgumentOutOfRangeException>("targetStartFrame", () => actor.SetMotionTransition(empty, targetStartFrame: 1));
        Assert.Throws<NotSupportedException>(() => actor.SetMotionTransition(new() { BoneKeyframes = [Key("unknown", 0, default)] }));
        Assert.Equal(4u, actor.DurationFrames);
        actor.SampleAt(2);
        AssertArm(actor, 1, 1.5f, 10);
        using var rest = Load(empty);
        rest.SetMotionTransition(B(), durationFrames: 4);
        rest.SampleAt(2);
        AssertArm(rest, 10, 3, 40);
        Assert.Equal(1.5f, rest.CurrentSample.Surface.Snapshot.GetVertex(3).Position.Z);
        actor.Dispose();
        Assert.Throws<ObjectDisposedException>(() => actor.SetMotionTransition(null));
    }

    private static VmdMotion Kick(uint end, float weight) => new()
    {
        MorphKeyframes = [new() { MorphName = "kick", Weight = weight },
            new() { MorphName = "kick", Frame = end, Weight = weight }]
    };

    [Fact]
    public void HoldingTheIncomingPoseDoesNotRepeatTheLastImpulse()
    {
        using var actor = Load(Kick(8, 0), ImpulseModel());
        var backend = new TrackingSharedBackend();
        actor.EnablePhysicsAt(backend, 0);
        actor.SetMotionTransition(Kick(2, 1), 0, 4);
        actor.SampleAt(1.75);
        actor.Advance(2, 0);
        Assert.Equal(0, backend.Steps);
        Assert.Equal(0, backend.Bodies[0].Velocity.X);
        for (int step = 1; step <= 3; step++)
        {
            actor.Advance(1.75 + step / 4d, 1d / 120);
            Assert.Equal(step, backend.Steps);
            Assert.Equal(Vector3.UnitX, Assert.Single(actor.MorphChannels.Impulses).TranslationVelocity);
            Assert.Equal(1, backend.Bodies[0].Velocity.X);
            Assert.Equal(step * (1f / 120), backend.GetBodyWorldTransform(0).Translation.X);
        }
        actor.ResetPhysics(1);
        Assert.Equal(0, backend.Bodies[0].Velocity.X);
        actor.Advance(2, 1d / 120, applyImpulses: false);
        Assert.Equal(0, backend.Bodies[0].Velocity.X);
        Assert.Single(actor.MorphChannels.Impulses);
    }

    [Fact]
    public void OnlyTheSelectedSourceCanApplyAnImpulseThroughItsLastFrame()
    {
        using var actor = Load(Kick(1, .25f), ImpulseModel());
        var backend = new TrackingSharedBackend();
        actor.EnablePhysicsAt(backend, 0);
        void Check(double frame, float display, float impulse)
        {
            actor.SampleAt(0);
            actor.Advance(frame, 1d / 120);
            Assert.Equal(display, Assert.Single(actor.MorphChannels.Impulses).TranslationVelocity.X);
            Assert.Equal(impulse, backend.Bodies[0].Velocity.X);
        }

        Check(2, .25f, .25f); // No schedule: preserve the existing clamped Advance.
        actor.SetMotionTransition(Kick(5, 1), 1, 4, 3);
        Check(1, .25f, .25f);
        Check(Math.BitIncrement(1), .25f, 0);
        Check(Math.BitDecrement(3), .25f, 0);
        Check(3, 1, 1);
        Check(Math.BitIncrement(3), 1, 0); // Adding the phase first would round back to 5.
        actor.SetMotionTransition(Kick(1, 1), 0, 4);
        Check(2, 1, 0);
        actor.SetMotionTransition(Kick(5, 1), 4, 0, 5);
        Check(Math.BitDecrement(4), .25f, 0);
        Check(4, 1, 1);
        Check(Math.BitIncrement(4), 1, 0); // Even past the entire schedule.
    }

    private static PmxModel ImpulseModel()
    {
        var triangle = SharedPhysicsFixture.Model();
        return new PmxModel
        {
            Header = new() { Version = 2.1f, HeaderDataSize = 8, TextEncoding = PmxTextEncoding.Utf8, AdditionalUvCount = 0,
                VertexIndexSize = 1, TextureIndexSize = 1, MaterialIndexSize = 1, BoneIndexSize = 1, MorphIndexSize = 1, RigidBodyIndexSize = 1 },
            Name = "switch", EnglishName = "", Comment = "", EnglishComment = "",
            Bones = triangle.Bones, Vertices = triangle.Vertices, Faces = triangle.Faces, Materials = triangle.Materials,
            Textures = [], RigidBodies = triangle.RigidBodies, Joints = [], DisplayFrames = [], SoftBodies = [],
            Morphs = [
                new() { Name = "lift", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Position,
                    PositionOffsets = [new(0, Vector3.UnitY)] },
                new() { Name = "select", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Flip,
                    FlipOffsets = [new(0, 2), new(0, 4)] },
                new() { Name = "face", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Group,
                    GroupOffsets = [new(1, 1)] },
                new() { Name = "push", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Impulse,
                    ImpulseOffsets = [new(0, false, Vector3.UnitX, Vector3.Zero)] },
                new() { Name = "kick", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Group,
                    GroupOffsets = [new(3, 1)] }
            ]
        };
    }

    [Fact]
    public void GroupsReachingFlipsOrImpulsesChangeSidesWithoutPartialCommands()
    {
        using var actor = Load(new(), ImpulseModel());
        actor.SetMotionTransition(new() { MorphKeyframes = [
            new() { MorphName = "face", Weight = 1 }, new() { MorphName = "kick", Weight = 1 }
        ] }, durationFrames: 4);
        var early = actor.SampleAt(1.5);
        Assert.Equal(Vector3.Zero, early.Surface.Snapshot.GetVertex(0).Position);
        Assert.Empty(actor.MorphChannels.Impulses);
        var middle = actor.SampleAt(2);
        Assert.Equal(4 * Vector3.UnitY, middle.Surface.Snapshot.GetVertex(0).Position);
        Assert.Equal(Vector3.UnitX, Assert.Single(actor.MorphChannels.Impulses).TranslationVelocity);
        actor.SampleAt(2, enableMorphs: false);
        Assert.Empty(actor.MorphChannels.Impulses);
    }

    [Fact]
    public void TargetCurveIsEvaluatedAtLocalTimeBeforeShortestArcBlend()
    {
        var controls = new byte[64];
        controls[8] = 127;
        using var actor = Load(new() { BoneKeyframes = [Key("root", 0, default, 170)] },
            SharedPhysicsFixture.Model(physics: false));
        actor.SetMotionTransition(new() { BoneKeyframes = [
            Key("root", 0, default, -170),
            new() { BoneName = "root", Frame = 8, Translation = new(8, 0, 0), Rotation = Turn(-170), Interpolation = controls }
        ] }, startFrame: 1, durationFrames: 4, targetStartFrame: 2);
        actor.SampleAt(3);
        // At B@4 the x Bezier parameter is 1/2 and progress is (1/2)^3. A has no translation.
        var bone = actor.BoneWorldMatrices[0];
        Assert.Equal(.5f, bone.Translation.X);
        Near(-1, 0, Vector3.TransformNormal(Vector3.UnitX, bone));
    }

    [Fact]
    public void RigidBackendReceivesMixedTargetsWithoutSteppingOnConfigurationOrSeek()
    {
        using var actor = Load(SharedPhysicsFixture.Motion(8, new(8, 0, 0)), SharedPhysicsFixture.Model(PmxRigidBodyOperation.Static));
        var backend = new TrackingSharedBackend();
        actor.EnablePhysicsAt(backend, 0);
        actor.SetMotionTransition(B(), durationFrames: 4);
        Assert.Equal(0, backend.Steps);
        actor.Advance(2, 1.0 / 30);
        Assert.Equal(11, Assert.Single(backend.Bodies).Transform.Translation.X);
        Assert.True(backend.Steps > 0);
        int steps = backend.Steps;
        Assert.Throws<ArgumentOutOfRangeException>(() => actor.Advance(1, 1.0 / 30));
        actor.SampleAt(1);
        Assert.Equal(3.96875f, Assert.Single(backend.Bodies).Transform.Translation.X);
        Assert.Equal(steps, backend.Steps);
        actor.SetMotionTransition(null);
        actor.ResetPhysics(1);
        Assert.Equal(1, Assert.Single(backend.Bodies).Transform.Translation.X);
        Assert.Equal(steps, backend.Steps);
    }
}
