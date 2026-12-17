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

public sealed partial class MotionTransitionTests
{
    private static float FaceZ(CharacterAnimationController actor, double frame, bool enabled = true)
        => actor.SampleAt(frame, enableMorphs: enabled).Surface.Snapshot.GetVertex(3).Position.Z;

    [Fact]
    public void ExpressionUsesTheCharacterClockAndLeavesBoneLayerAndOtherInstancesAlone()
    {
        using var actor = Load(A());
        using var other = Load(A());
        var expression = B();
        var mask = new[] { "smile" };
        actor.SetBoneLayer(BoneMotionLayer.CreateAdditive(MmdBoneMotionAdapter.Convert(expression), ["arm"], 0), .5f);
        actor.SetExpressionLayer(expression, mask, .5f);
        mask[0] = "absent";
        Assert.Equal(2, FaceZ(actor, 2)); // 4 * lerp(1/4, 3/4, 1/2)
        AssertArm(actor, 2, 3, 40);
        Assert.True(actor.IsVisible);
        Assert.Equal(1, FaceZ(other, 2));
        Assert.Equal(0, FaceZ(actor, 2, enabled: false));
        AssertArm(actor, 2, 3, 40);
        Assert.Equal(2, FaceZ(actor, 2));
        var displayed = actor.CurrentSample.Surface;
        actor.SetExpressionLayer(expression, ["smile"]);
        Assert.Same(displayed, actor.CurrentSample.Surface);
        Assert.Equal(3, FaceZ(actor, 2));
        Assert.Equal(4, FaceZ(actor, 4));
        Assert.Equal(2, FaceZ(actor, 10));
        Assert.Equal(2.625f, FaceZ(actor, 1.25));
        actor.SetExpressionLayer(expression, ["smile"], 0);
        Assert.Equal(1, FaceZ(actor, 1.25));
        actor.SetExpressionLayer(expression, ["smile"], .5f, referenceFrame: 0);
        Assert.Equal(1, FaceZ(actor, 0));
        Assert.Equal(1.5f, FaceZ(actor, 2));
        actor.SetExpressionLayer(expression, ["smile"], referenceFrame: 1.5);
        Assert.Equal(2.25f, FaceZ(actor, 4));
        Assert.Equal(1, FaceZ(actor, 1.5));
        actor.SetExpressionLayer(null);
        Assert.Equal(1, FaceZ(actor, 4));
        AssertArm(actor, 4, 4, 60);
    }

    [Fact]
    public void MissingRootsPassThroughAndShortExpressionTracksHoldTheirOwnEndpoints()
    {
        using var actor = Load(new() { BoneKeyframes = Walk().BoneKeyframes });
        var keys = new VmdMorphKeyframe[] {
            new() { MorphName = "smile", Frame = 2, Weight = -.25f },
            new() { MorphName = "smile", Frame = 4, Weight = .5f },
            new() { MorphName = "smile", Frame = 4, Weight = 1.25f }
        };
        actor.SetExpressionLayer(new() { MorphKeyframes = keys }, ["smile", "absent"], .5f);
        keys[2] = new() { MorphName = "smile" };
        Assert.Equal(-.5f, FaceZ(actor, 0));
        Assert.Equal(1, FaceZ(actor, 3));
        Assert.Equal(2.5f, FaceZ(actor, 8));
        Assert.Equal(0, actor.MatchedMorphTrackCount);
        Assert.Equal(8u, actor.DurationFrames);
        using var walk = Load(A());
        walk.SetExpressionLayer(B(), ["smile"]);
        walk.SetExpressionLayer(new(), ["smile"]);
        Assert.Equal(1, FaceZ(walk, 4));
        walk.SetExpressionLayer(B(), []);
        Assert.Equal(1, FaceZ(walk, 4));
        walk.SetExpressionLayer(B(), ["Smile"]);
        Assert.Equal(1, FaceZ(walk, 4));
    }

    [Fact]
    public void InterruptionsFreezeOnlyBaseWeightsAndKeepTheAbsoluteExpressionClock()
    {
        using var actor = Load(A());
        actor.SetMotionTransition(B(), durationFrames: 4);
        actor.SetExpressionLayer(B(), ["smile"], .5f);
        Assert.Equal(2.5f, FaceZ(actor, 2)); // Base 1/2, expression 3/4.
        for (int i = 0; i < 2; i++)
        {
            actor.InterruptMotionTransition(A(), 2, 2);
            Assert.Equal(2.5f, FaceZ(actor, 2));
        }
        actor.SetExpressionLayer(B(), ["smile"], 1);
        Assert.Equal(3, FaceZ(actor, 2));
        actor.SetExpressionLayer(null);
        Assert.Equal(2, FaceZ(actor, 2));
        Assert.Equal(1.5f, FaceZ(actor, 3));
        Assert.Equal(1, FaceZ(actor, 1));
        actor.SetExpressionLayer(B(), ["smile"], referenceFrame: 0);
        Assert.Equal(3, FaceZ(actor, 3)); // (3/8 + 7/8 - 1/2) * 4
        actor.InterruptMotionTransition(A(), 3, 1);
        Assert.Equal(3, FaceZ(actor, 3));
        actor.SetMotionTransition(B(), 3, 0);
        Assert.Equal(3.5f, FaceZ(actor, 3)); // New base B@0, expression B@3.
        actor.SetMotionTransition(null);
        Assert.Equal(2.5f, FaceZ(actor, 3));
    }

    private static PmxModel GroupRig()
    {
        var model = ImpulseModel();
        return new()
        {
            Header = model.Header, Name = "groups", EnglishName = "", Comment = "", EnglishComment = "",
            Bones = model.Bones, Vertices = model.Vertices, Faces = model.Faces, Materials = model.Materials,
            Textures = [], RigidBodies = model.RigidBodies, Joints = [], DisplayFrames = [], SoftBodies = [],
            Morphs = [.. model.Morphs,
                new() { Name = "half", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Group,
                    GroupOffsets = [new(0, .5f)] },
                new() { Name = "joy", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Group,
                    GroupOffsets = [new(5, 2), new(0, .25f)] },
                new() { Name = "mixed", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Group,
                    GroupOffsets = [new(6, 1), new(4, 0)] },
                new() { Name = "empty", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Flip, FlipOffsets = [] }
            ]
        };
    }

    [Fact]
    public void RootOverridesPrecedeNestedGroupExpansionAndPreserveSharedLeaves()
    {
        using var actor = Load(new() { MorphKeyframes = [
            new() { MorphName = "lift", Weight = .125f },
            new() { MorphName = "joy", Weight = .25f },
            new() { MorphName = "half", Weight = .25f }
        ] }, GroupRig());
        var layer = new VmdMotion { MorphKeyframes = [
            new() { MorphName = "joy", Weight = 1.25f },
            new() { MorphName = "half", Weight = 1.25f },
            new() { MorphName = "kick", Weight = 1 },
            new() { MorphName = "lift", Weight = 8 }
        ] };
        actor.SetExpressionLayer(layer, ["joy", "half"], .5f);
        // Own lift + half's root contribution + both paths through joy.
        Assert.Equal(.125f + .75f * .5f + .75f * (2 * .5f + .25f),
            actor.Sample(0).Surface.Snapshot.GetVertex(0).Position.Y);
        Assert.Empty(actor.MorphChannels.Impulses);
        actor.SetExpressionLayer(null);
        Assert.Equal(.5625f, actor.Sample(0).Surface.Snapshot.GetVertex(0).Position.Y);
    }

    [Theory]
    [InlineData("empty", "Flip[8]")]
    [InlineData("push", "Impulse[3]")]
    [InlineData("kick", "Group[4] -> Impulse[3]")]
    [InlineData("select", "Flip[1]")]
    [InlineData("face", "Group[2] -> Flip[1]")]
    [InlineData("mixed", "Group[7] -> Group[4] -> Impulse[3]")]
    public void ExplicitDiscreteSelectionsFailEvenWithoutKeysAndKeepTheInstalledLayer(string root, string path)
    {
        using var actor = Load(Kick(8, .25f), GroupRig());
        actor.SetExpressionLayer(new() { MorphKeyframes = [new() { MorphName = "lift", Weight = 2 }] }, ["lift"]);
        var display = actor.Sample(0);
        var error = Assert.Throws<ArgumentException>(() => actor.SetExpressionLayer(new(), ["lift", root]));
        Assert.Contains(root, error.Message);
        Assert.Contains(path, error.Message);
        Assert.Same(display.Surface, actor.Sample(0).Surface);
        Assert.Equal(2, actor.Sample(1).Surface.Snapshot.GetVertex(0).Position.Y);
        Assert.Equal(.25f, Assert.Single(actor.MorphChannels.Impulses).TranslationVelocity.X);
    }

    [Fact]
    public void UnselectedDiscreteRootsStillSwitchAtTheMidpointAndStopApplyingAfterTheEnd()
    {
        using var actor = Load(Kick(8, 0), ImpulseModel());
        var backend = new TrackingSharedBackend();
        actor.EnablePhysicsAt(backend, 0);
        actor.SetMotionTransition(new() { MorphKeyframes = [
            new() { MorphName = "face", Frame = 2, Weight = 1 },
            new() { MorphName = "kick", Frame = 2, Weight = 1 }
        ] }, durationFrames: 4);
        actor.SetExpressionLayer(new() { MorphKeyframes = [
            new() { MorphName = "lift", Weight = .5f },
            new() { MorphName = "kick", Weight = 9 }
        ] }, ["lift"]);
        Assert.Equal(.5f, actor.SampleAt(Math.BitDecrement(2d)).Surface.Snapshot.GetVertex(0).Position.Y);
        Assert.Empty(actor.MorphChannels.Impulses);
        Assert.Equal(4.5f, actor.Advance(2, 0).Surface.Snapshot.GetVertex(0).Position.Y);
        Assert.Equal(0, backend.Steps);
        actor.Advance(2, 1d / 120);
        Assert.Equal(1, backend.Bodies[0].Velocity.X);
        actor.SetExpressionLayer(null);
        actor.Advance(2.25, 1d / 120);
        Assert.Equal(2, backend.Steps);
        Assert.Equal(1, backend.Bodies[0].Velocity.X);
        Assert.Equal(Vector3.UnitX, Assert.Single(actor.MorphChannels.Impulses).TranslationVelocity);
    }

    [Fact]
    public void DifferenceOverflowLeavesTheDisplayAndPhysicsUntouched()
    {
        using var actor = Load(Kick(8, 0), ImpulseModel());
        var backend = new TrackingSharedBackend();
        actor.EnablePhysicsAt(backend, 0);
        var previous = actor.CurrentSample;
        actor.SetExpressionLayer(new() { MorphKeyframes = [
            new() { MorphName = "lift", Weight = -float.MaxValue },
            new() { MorphName = "lift", Frame = 2, Weight = float.MaxValue }
        ] }, ["lift"], referenceFrame: 0);
        Assert.Throws<InvalidOperationException>(() => actor.Advance(2, 1d / 120));
        Assert.Same(previous.Surface, actor.CurrentSample.Surface);
        Assert.Equal(0, backend.Steps);
        actor.SetExpressionLayer(null);
        actor.Advance(2, 1d / 120);
        Assert.Equal(1, backend.Steps);
    }

    [Fact]
    public void InvalidExpressionInputPreservesThePreviousSampleAndBinding()
    {
        using var actor = Load(A());
        actor.SetExpressionLayer(B(), ["smile"]);
        var original = actor.Sample(2);
        Assert.Throws<ArgumentNullException>(() => actor.SetExpressionLayer(B()));
        foreach (float weight in new[] { -1, float.NaN, float.PositiveInfinity, MathF.BitIncrement(1) })
            Assert.Throws<ArgumentOutOfRangeException>(() => actor.SetExpressionLayer(B(), ["smile"], weight));
        foreach (double t in new[] { -1, double.NaN, Math.BitIncrement(8d) })
            Assert.Throws<ArgumentOutOfRangeException>(() => actor.SetExpressionLayer(B(), ["smile"], referenceFrame: t));
        Assert.Throws<ArgumentException>(() => actor.SetExpressionLayer(new() {
            MorphKeyframes = [new() { MorphName = "smile", Weight = float.NaN }]
        }, ["smile"]));
        Assert.Same(original.Surface, actor.Sample(2).Surface);
        Assert.Equal(4, FaceZ(actor, 4));
        actor.Dispose();
        Assert.Throws<ObjectDisposedException>(() => actor.SetExpressionLayer(null));
    }
}
