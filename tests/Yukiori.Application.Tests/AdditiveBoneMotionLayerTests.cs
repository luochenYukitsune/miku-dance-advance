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

public sealed class AdditiveBoneMotionLayerTests
{
    [Fact]
    public void RestAndClipReferencesKeepTheBaseAndShareTheOverrideSlot()
    {
        using var actor = Load(Walk());
        var clip = MmdBoneMotionAdapter.Convert(Wave());
        var fromStart = BoneMotionLayer.CreateAdditive(clip, ["arm"], 0);
        actor.SetBoneLayer(fromStart, .5f);
        actor.SampleAt(2);
        AssertArm(actor, 2, 3, 40);
        actor.SetBoneLayer(fromStart);
        actor.SampleAt(2);
        AssertArm(actor, 2, 4, 60);
        actor.SampleAt(4);
        AssertArm(actor, 4, 6, 100);
        actor.SetBoneLayer(BoneMotionLayer.CreateAdditive(clip, ["arm"]));
        actor.SampleAt(4);
        AssertArm(actor, 4, 8, 140);
        actor.SetBoneLayer(new(clip, ["arm"]));
        actor.SampleAt(4);
        AssertArm(actor, 4, 7, 120);
        actor.SetBoneLayer(fromStart, 0);
        actor.SampleAt(4);
        AssertArm(actor, 4, 2, 20);
    }

    [Fact]
    public void FractionalReferenceAndSeeksLeaveMissingAndMaskedBonesAndBaseChannelsAlone()
    {
        var wave = Wave();
        var bytes = VmdWriter.ToBytes(wave);
        var mask = new[] { "arm", "footR", "unknown" };
        var layer = BoneMotionLayer.CreateAdditive(MmdBoneMotionAdapter.Convert(wave), mask, 1.25);
        mask[0] = "root";
        using var actor = Load(Walk());
        using var other = Load(Walk());
        actor.SetBoneLayer(layer, .5f);
        foreach (float t in new[] { 3.25f, 1.25f, 4.5f, 0, 3.25f })
        {
            var pose = actor.SampleAt(t);
            var original = other.SampleAt(t);
            float rise = Math.Min(t, 8 - t) - 1.25f;
            AssertArm(actor, t, 2 + rise / 2, 20 + rise * 10);
            AssertArm(other, t, 2, 20);
            foreach (int index in new[] { 0, 1, 2, 3, 4, Effector })
                Assert.Equal(other.BoneWorldMatrices[index], actor.BoneWorldMatrices[index]);
            foreach (int vertex in new[] { 0, 1, 3 })
                Assert.Equal(original.Surface.Snapshot.GetVertex(vertex).Position, pose.Surface.Snapshot.GetVertex(vertex).Position);
            Assert.Equal(other.IsVisible, actor.IsVisible);
            if (t == 1.25f) Assert.Equal(other.BoneWorldMatrices.ToArray(), actor.BoneWorldMatrices.ToArray());
        }
        Assert.Equal(bytes, VmdWriter.ToBytes(wave));
    }

    [Fact]
    public void LocalRotationDifferenceActsBeforeTheBaseRotationForEveryQuaternionSign()
    {
        // The endpoint (1,1,1,1)/2 represents X90 * Y90. Removing X90 leaves Y90.
        // Base Z90 takes the resulting +X to +Y. Left multiplication would leave +X.
        foreach (float baseSign in new[] { 1f, -1f })
        foreach (float referenceSign in new[] { 1f, -1f })
        foreach (float endSign in new[] { 1f, -1f })
        {
            var motion = new VmdMotion { BoneKeyframes = [
                new() { BoneName = "root", Rotation = Turn(90) * baseSign },
                new() { BoneName = "root", Frame = 2, Rotation = Turn(90) * baseSign }
            ] };
            using var actor = Load(motion, SharedPhysicsFixture.Model(physics: false));
            var clip = new MotionClip([new("root", [
                new(0, Vector3.UnitX, new Quaternion(referenceSign, 0, 0, referenceSign), BoneCurves.Linear),
                new(2, new(3, 0, 0), new Quaternion(endSign, endSign, endSign, endSign), BoneCurves.Linear)
            ])]);
            var layer = BoneMotionLayer.CreateAdditive(clip, ["root"], 0);
            foreach (float weight in new[] { 0f, .5f, 1f })
            {
                actor.SetBoneLayer(layer, weight);
                actor.SampleAt(2);
                var root = actor.BoneWorldMatrices[0];
                Assert.Equal(2 * weight * Vector3.UnitX, root.Translation);
                var direction = Vector3.TransformNormal(Vector3.UnitZ, root);
                double angle = weight * Math.PI / 2;
                Near(Math.Sin(angle), Math.Cos(angle), new(direction.Y, direction.Z, direction.X));
            }
        }
    }

    [Fact]
    public void OppositeRepresentationsPassThroughAndHalfTurnsChooseTheSameAxis()
    {
        using var actor = Load(Walk());
        actor.SampleAt(4);
        var original = actor.BoneWorldMatrices.ToArray();
        foreach (float sign in new[] { 1f, -1f })
        {
            var rotation = Turn(37);
            var neutral = new MotionClip([new("arm", [
                new(0, Vector3.One, rotation, BoneCurves.Linear),
                new(4, Vector3.One, rotation * sign, BoneCurves.Linear)
            ])]);
            actor.SetBoneLayer(BoneMotionLayer.CreateAdditive(neutral, ["arm"], 0));
            actor.SampleAt(4);
            Assert.Equal(original, actor.BoneWorldMatrices.ToArray());
            var halfTurn = new MotionClip([new("arm", [new(0, default, new(0, 0, sign, 0), BoneCurves.Linear)])]);
            actor.SetBoneLayer(BoneMotionLayer.CreateAdditive(halfTurn, ["arm"]), .5f);
            actor.SampleAt(4);
            AssertArm(actor, 4, 2, 110);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void AnExactHalfTurnBetweenKeysUsesTheSameArcForTheLayerAndItsReference(float sign)
    {
        using var actor = Load(Walk());
        var clip = new MotionClip([new("arm", [
            new(0, default, Quaternion.Identity, BoneCurves.Linear),
            new(4, default, new(0, 0, sign, 0), BoneCurves.Linear)
        ])]);
        actor.SetBoneLayer(BoneMotionLayer.CreateAdditive(clip, ["arm"], 1));
        actor.SampleAt(2);
        // The fixed reference is +45 and the sampled turn is +90 for either encoding.
        AssertArm(actor, 2, 2, 65);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HalfTurnsFromRotatedKeysKeepTheirLocalAxisThroughTheLastKey(bool aroundY)
    {
        // Right multiplication by +Y180 or +Z180 permutes the components with signs.
        var start = new Quaternion(1, 2, 3, aroundY ? 19 : 1);
        var end = aroundY ? new Quaternion(-3, 19, 1, -2) : new Quaternion(2, -1, 1, -3);
        using var actor = Load(Walk());
        foreach (float a in new[] { 1f, -1f })
        foreach (float b in new[] { 1f, -1f })
        {
            var layer = RootDelta(start * a, end * b);
            foreach (float weight in new[] { 1f, .5f })
            {
                actor.SetBoneLayer(layer, weight);
                foreach (double frame in new[] { 2, 3.9999, Math.BitDecrement(4d), 4, 4.5, 2 })
                {
                    actor.SampleAt(frame);
                    var input = aroundY ? Vector3.UnitZ : Vector3.UnitX;
                    var v = Vector3.TransformNormal(input, actor.BoneWorldMatrices[0]);
                    double angle = Math.PI * Math.Min(4, frame) / 4 * weight;
                    Near(Math.Cos(angle), Math.Sin(angle), aroundY ? new(v.Z, v.X, v.Y) : v);
                }
            }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void NonzeroDotOnEitherSideOfAHalfTurnStillSelectsTheShortArc(int sign)
    {
        // The +/-1 terms cancel. The remaining dot has the sign of the tiny Y component.
        // Both endpoints approach the same half-turn about Y, but their midpoints are opposite.
        using var actor = Load(Walk());
        var layer = RootDelta(new(1, MathF.ScaleB(sign, -60), 1, 1), new(-1, 1, 1, 0));
        foreach (int frame in new[] { 2, 4 })
        {
            actor.SetBoneLayer(layer, frame == 2 ? 1 : .5f);
            actor.SampleAt(frame);
            Near(sign, 0, Vector3.TransformNormal(Vector3.UnitZ, actor.BoneWorldMatrices[0]));
        }
    }

    private static BoneMotionLayer RootDelta(Quaternion start, Quaternion end)
    {
        var clip = new MotionClip([new("root", [
            new(0, default, start, BoneCurves.Linear),
            new(4, default, end, BoneCurves.Linear)
        ])]);
        return BoneMotionLayer.CreateAdditive(clip, ["root"], 0);
    }

    [Fact]
    public void ReferenceUsesClipCurvesAndTheRelativeRotationTakesTheShortArc()
    {
        using var actor = Load(Walk());
        var ease = BoneCurves.Linear with { X = new(0, 0, 1, 0) };
        var clip = new MotionClip([
            new("root", [new(0, default, Quaternion.Identity, ease), new(8, new(8, 0, 0), Quaternion.Identity, BoneCurves.Linear)]),
            new("arm", [new(4, default, Turn(170), BoneCurves.Linear), new(8, default, Turn(-170), BoneCurves.Linear)])
        ], SegmentCurveOwnership.Previous);
        actor.SetBoneLayer(BoneMotionLayer.CreateAdditive(clip, ["root", "arm"], 4), .5f);
        actor.SampleAt(8);
        // The reference curve gives X=1, so the delta is 7. The short arc adds 10 degrees.
        AssertArm(actor, 11.5f, 2, 30);
    }

    [Fact]
    public void InterruptionsFreezeTheBaseWithoutBakingInTheAdditiveLayer()
    {
        using var actor = Load(Walk());
        var wave = Wave();
        actor.SetMotionTransition(wave, durationFrames: 4);
        actor.SetBoneLayer(BoneMotionLayer.CreateAdditive(MmdBoneMotionAdapter.Convert(wave), ["arm"], 0));
        actor.SampleAt(2);
        // Base 50 plus (80 - 40), never the double application that would give 130.
        AssertArm(actor, 11, 5.5f, 90);
        var before = actor.BoneWorldMatrices.ToArray();
        for (int i = 0; i < 2; i++)
        {
            actor.InterruptMotionTransition(Walk(), 2, 2);
            actor.SampleAt(2);
            Assert.Equal(before, actor.BoneWorldMatrices.ToArray());
        }
        actor.SampleAt(3);
        AssertArm(actor, 6, 5.75f, 95);
        actor.SetBoneLayer(null);
        actor.SampleAt(3);
        AssertArm(actor, 6, 2.75f, 35);
    }

    [Fact]
    public void InvalidInputsKeepTheInstalledLayerAndTheLastPublishedPose()
    {
        using var actor = Load(Walk());
        var clip = MmdBoneMotionAdapter.Convert(Wave());
        var layer = BoneMotionLayer.CreateAdditive(clip, ["arm"], 0);
        actor.SetBoneLayer(layer);
        var old = actor.SampleAt(2);
        foreach (double frame in new[] { -1, double.NaN, double.PositiveInfinity, Math.BitIncrement(8d) })
            Assert.Throws<ArgumentOutOfRangeException>("referenceFrame", () =>
                actor.SetBoneLayer(BoneMotionLayer.CreateAdditive(clip, ["arm"], frame)));
        Assert.Throws<ArgumentOutOfRangeException>("weight", () => actor.SetBoneLayer(layer, float.NaN));
        Assert.Same(old.Surface, actor.SampleAt(2).Surface);
        actor.SampleAt(4);
        AssertArm(actor, 4, 6, 100);
        actor.SetBoneLayer(BoneMotionLayer.CreateAdditive(clip, [], 8));
        actor.SampleAt(4);
        AssertArm(actor, 4, 2, 20);
    }

    [Fact]
    public void KinematicTargetUsesTheDeltaAndOverflowIsRejectedBeforeStepping()
    {
        using var actor = Load(SharedPhysicsFixture.Motion(8, new(8, 0, 0)), SharedPhysicsFixture.Model(PmxRigidBodyOperation.Static));
        var backend = new TrackingSharedBackend();
        actor.EnablePhysicsAt(backend, 0);
        var clip = MmdBoneMotionAdapter.Convert(SharedPhysicsFixture.Motion(4, new(12, 0, 0)));
        actor.SetBoneLayer(BoneMotionLayer.CreateAdditive(clip, ["root"], 1), .5f);
        actor.Advance(2, 1d / 30);
        Assert.Equal(3.5f, Assert.Single(backend.Bodies).Transform.Translation.X);
        int steps = backend.Steps;
        var old = actor.CurrentSample;
        var extreme = new MotionClip([new("root", [
            new(0, new(-float.MaxValue, 0, 0), Quaternion.Identity, BoneCurves.Linear),
            new(3, new(float.MaxValue, 0, 0), Quaternion.Identity, BoneCurves.Linear)
        ])]);
        actor.SetBoneLayer(BoneMotionLayer.CreateAdditive(extreme, ["root"], 0));
        Assert.Throws<InvalidOperationException>(() => actor.Advance(3, 1d / 30));
        Assert.Equal(steps, backend.Steps);
        Assert.Same(old.Surface, actor.CurrentSample.Surface);
        actor.SetBoneLayer(null);
        actor.Advance(3, 1d / 30);
        Assert.Equal(3, Assert.Single(backend.Bodies).Transform.Translation.X);
    }
}
