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
    [Theory]
    [InlineData(2, 11, 3.5, 50, 2, false)]
    [InlineData(2.5, 9.359375, 3.265625, 45.3125, 1.84375, false)]
    [InlineData(3, 6, 2.75, 35, 1.5, true)]
    [InlineData(4, 2, 2, 20, 1, true)]
    public void InterruptedWalkRestartsAtLocalZero(double frame, float x, float armY, double angle, float z, bool enabled)
    {
        using var actor = Load(A());
        actor.SetMotionTransition(B(), durationFrames: 4);
        // Neither the displayed frame nor transient channel switches define the source.
        actor.SampleAt(1, enableMorphs: false, enableIk: false);
        actor.InterruptMotionTransition(A(), 2, 2);
        Assert.Equal(10u, actor.DurationFrames);
        var pose = actor.SampleAt(frame);
        AssertArm(actor, x, armY, angle);
        Assert.Equal(z, pose.Surface.Snapshot.GetVertex(3).Position.Z);
        Assert.Equal(enabled, actor.IsVisible);
        Near(enabled ? x : x + 1, enabled ? 4 : 3, actor.BoneWorldMatrices[Effector].Translation);
    }

    [Fact]
    public void SameFrameInterruptionsKeepOnlyTheRawBaseAndApplyTheLayerOnce()
    {
        using var actor = Load(A());
        actor.SetMotionTransition(B(), durationFrames: 4);
        actor.SetBoneLayer(new(MmdBoneMotionAdapter.Convert(Wave()), ["arm", "footR"]), .5f);
        actor.SampleAt(2);
        // Base 50 degrees, override 80 at half weight, not an additive turn.
        AssertArm(actor, 11, 4.25f, 65);
        var bones = actor.BoneWorldMatrices.ToArray();
        for (int i = 0; i < 3; i++)
        {
            actor.InterruptMotionTransition(A(), 2, 2);
            var pose = actor.SampleAt(2);
            Assert.Equal(bones, actor.BoneWorldMatrices.ToArray());
            Assert.Equal(2, pose.Surface.Snapshot.GetVertex(3).Position.Z);
            Assert.False(actor.IsVisible);
        }
        actor.SampleAt(3);
        AssertArm(actor, 6, 4.375f, 67.5);
        actor.SetBoneLayer(null);
        actor.SampleAt(3);
        AssertArm(actor, 6, 2.75f, 35);

        // Interrupt the second blend again with a third, distinct motion.
        var stop = new VmdMotion { BoneKeyframes = [Key("root", 0, new(-4, 0, 0)), Key("arm", 0, default, -35)] };
        actor.InterruptMotionTransition(stop, 3, 2);
        actor.SampleAt(3);
        AssertArm(actor, 6, 2.75f, 35);
        actor.SampleAt(4);
        AssertArm(actor, 1, 1.875f, 0);
        Assert.Equal(.75f, actor.CurrentSample.Surface.Snapshot.GetVertex(3).Position.Z);
        actor.SampleAt(5);
        AssertArm(actor, -4, 1, -35);
    }

    [Fact]
    public void NewTargetUsesItsOwnPhaseWithoutChangingTheOtherActorOrInput()
    {
        var stop = new VmdMotion { BoneKeyframes = [Key("root", 0, default), Key("root", 4, new(-8, 0, 0))] };
        var bytes = VmdWriter.ToBytes(stop);
        using var actor = Load(A());
        using var other = Load(A());
        actor.SetMotionTransition(B(), durationFrames: 4);
        other.SetMotionTransition(B(), durationFrames: 4);
        actor.InterruptMotionTransition(stop, 2, 2, targetStartFrame: 1);
        actor.SampleAt(2);
        AssertArm(actor, 11, 3.5f, 50);
        actor.SampleAt(3);
        // Target at local frame 2 is x=-4 with no arm or smile track.
        AssertArm(actor, 3.5f, 2.25f, 25);
        Assert.Equal(1, actor.CurrentSample.Surface.Snapshot.GetVertex(3).Position.Z);
        other.SampleAt(3);
        AssertArm(other, 17.34375f, 5.375f, 87.5);
        Assert.Equal(bytes, VmdWriter.ToBytes(stop));
    }

    [Fact]
    public void HeldFlipIsExpandedOnceAndReleasedAtTheNewMidpoint()
    {
        using var actor = Load(new(), ImpulseModel());
        actor.SetMotionTransition(new() { MorphKeyframes = [new() { MorphName = "face", Weight = 1 }] },
            durationFrames: 4);
        actor.InterruptMotionTransition(new(), 2, 2);
        foreach (double t in new[] { 2, Math.BitDecrement(3) })
            Assert.Equal(4 * Vector3.UnitY, actor.SampleAt(t).Surface.Snapshot.GetVertex(0).Position);
        Assert.Equal(Vector3.Zero, actor.SampleAt(3).Surface.Snapshot.GetVertex(0).Position);
    }

    [Fact]
    public void FractionalSplicePreservesLocalPhaseAndRetiresPreviousSchedule()
    {
        using var actor = Load(A());
        actor.SetMotionTransition(B(), durationFrames: 4);
        actor.SampleAt(2.5);
        var bones = actor.BoneWorldMatrices.ToArray();
        var old = actor.CurrentSample.Surface;
        actor.InterruptMotionTransition(A(), 2.5, 2, targetStartFrame: 1);
        Assert.Same(old, actor.CurrentSample.Surface);
        Assert.Equal(10u, actor.DurationFrames);
        actor.SampleAt(2.5);
        Assert.Equal(bones, actor.BoneWorldMatrices.ToArray());
        actor.SampleAt(Math.BitDecrement(3.5));
        Assert.False(actor.IsVisible);
        actor.SampleAt(3.5);
        Assert.True(actor.IsVisible);
        Assert.Equal((2.5f + (20 - 2.5f) * 175 / 256 + 2) / 2, actor.BoneWorldMatrices[0].Translation.X);
        actor.SampleAt(Math.BitDecrement(4.5));
        Assert.Equal(4, actor.BoneWorldMatrices[Effector].Translation.Y, 6);
        actor.SampleAt(4.5);
        Assert.Equal(3, actor.BoneWorldMatrices[Effector].Translation.Y, 6);
        actor.SampleAt(1);
        AssertArm(actor, 1, 2, 20);
        actor.SampleAt(2.5);
        Assert.Equal(bones, actor.BoneWorldMatrices.ToArray());
        actor.InterruptMotionTransition(B(), 2.5, 0, 4);
        actor.SampleAt(2.5);
        AssertArm(actor, 20, 7, 120);
        Assert.True(actor.IsVisible);
        actor.SetMotionTransition(B(), startFrame: 4);
        actor.SampleAt(2.5);
        AssertArm(actor, 2.5f, 2, 20);
        actor.SetMotionTransition(null);
        actor.SampleAt(5);
        AssertArm(actor, 5, 2, 20);
    }

    [Fact]
    public void InvalidInterruptionsDoNotPublishAnyPartOfTheNewSchedule()
    {
        using var actor = Load(A());
        Assert.Throws<InvalidOperationException>(() => actor.InterruptMotionTransition(B(), 0, 2));
        actor.SetMotionTransition(B(), durationFrames: 4);
        actor.InterruptMotionTransition(A(), 2, 2);
        var sample = actor.SampleAt(2);
        Assert.Throws<ArgumentNullException>(() => actor.InterruptMotionTransition(null!, 3, 2));
        foreach (double t in new[] { double.NaN, double.PositiveInfinity, -1, 1.5, 10.5 })
            Assert.Throws<ArgumentOutOfRangeException>(() => actor.InterruptMotionTransition(A(), t, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => actor.InterruptMotionTransition(B(), 3, 2, 9));
        Assert.Throws<ArgumentOutOfRangeException>(() => actor.InterruptMotionTransition(B(), 3, uint.MaxValue));
        Assert.Throws<NotSupportedException>(() => actor.InterruptMotionTransition(
            new() { BoneKeyframes = [Key("unknown", 0, default)] }, 3, 2));
        Assert.Same(sample.Surface, actor.SampleAt(2).Surface);
        Assert.Equal(10u, actor.DurationFrames);
        actor.SampleAt(3);
        AssertArm(actor, 6, 2.75f, 35);
        actor.Dispose();
        Assert.Throws<ObjectDisposedException>(() => actor.InterruptMotionTransition(A(), 3, 2));
    }

    [Theory]
    [InlineData(4, 4)]
    [InlineData(5, 4.5)]
    public void FractionalSpliceKeepsTheOldSideUntilTheExactMidpoint(int duration, double boundary)
    {
        using var actor = Load(A());
        actor.SetMotionTransition(B(), durationFrames: 4);
        // One ULP at 2 is half an ULP at either query. The exact midpoint lies between them.
        actor.InterruptMotionTransition(A(), Math.BitIncrement(2d), (uint)duration);
        actor.SampleAt(boundary);
        Assert.False(actor.IsVisible);
        Assert.Equal(3, actor.BoneWorldMatrices[Effector].Translation.Y, 6);
        actor.SampleAt(Math.BitIncrement(boundary));
        Assert.True(actor.IsVisible);
        Assert.Equal(4, actor.BoneWorldMatrices[Effector].Translation.Y, 6);
    }

    [Fact]
    public void AShiftedHardCutDoesNotPromoteTheNextIkKey()
    {
        using var actor = Load(A());
        actor.SetMotionTransition(B(), durationFrames: 4);
        actor.InterruptMotionTransition(A(), Math.BitIncrement(2d), 0, targetStartFrame: 1);
        actor.SampleAt(4);
        Assert.Equal(4, actor.BoneWorldMatrices[Effector].Translation.Y, 6);
        actor.SampleAt(Math.BitIncrement(4d));
        Assert.Equal(3, actor.BoneWorldMatrices[Effector].Translation.Y, 6);
    }

    [Fact]
    public void DurationRoundsUpTheSpliceBeforeAddingWholeFrames()
    {
        using var actor = Load(A());
        actor.SetMotionTransition(B(), durationFrames: 4);
        actor.InterruptMotionTransition(A(), Math.BitIncrement(2d), 4);
        Assert.Equal(11u, actor.DurationFrames);
        actor.InterruptMotionTransition(A(), 3, uint.MaxValue - 3);
        Assert.Equal(uint.MaxValue, actor.DurationFrames);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            actor.InterruptMotionTransition(A(), Math.BitIncrement(3d), uint.MaxValue - 3));
        Assert.Equal(uint.MaxValue, actor.DurationFrames);
    }

    [Fact]
    public void AShortSpliceOffsetSurvivesRoundingOfBothSumAndDifference()
    {
        using var actor = Load(Kick(8, 0), ImpulseModel());
        var backend = new TrackingSharedBackend();
        actor.EnablePhysicsAt(backend, 0);
        actor.SetMotionTransition(Kick(8, 1));
        // Start + 2 and 2 - Start both round to 2. The frozen source still owns frame 2.
        actor.InterruptMotionTransition(Kick(8, .25f), Math.ScaleB(1d, -54), 4);
        actor.Advance(2, 1d / 120);
        Assert.Equal(Vector3.UnitX, Assert.Single(actor.MorphChannels.Impulses).TranslationVelocity);
        Assert.Equal(0, backend.Bodies[0].Velocity.X);
        actor.Advance(Math.BitIncrement(2d), 1d / 120);
        Assert.Equal(.25f, backend.Bodies[0].Velocity.X);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void ImpulseTailIncludesOnlySamplesAtOrBeforeTheExactEnd(int k)
    {
        using var actor = Load(Kick(8, 0), ImpulseModel());
        var backend = new TrackingSharedBackend();
        actor.EnablePhysicsAt(backend, 0);
        actor.SetMotionTransition(Kick(8, 1), durationFrames: 4);
        actor.InterruptMotionTransition(Kick(3, .25f), 2 + Math.ScaleB(k, -51), 2, targetStartFrame: 1);
        for (int j = 0; j <= 3; j++)
        {
            double frame = 4 + Math.ScaleB(j, -50);
            actor.SampleAt(frame - .25);
            actor.Advance(frame, 1d / 120);
            // The request advances twice as many 2^-51 units per tick as the splice.
            Assert.Equal(2 * j <= k ? .25f : 0, backend.Bodies[0].Velocity.X);
            Assert.Equal(.25f, Assert.Single(actor.MorphChannels.Impulses).TranslationVelocity.X);
        }
    }

    [Fact]
    public void AnElapsedTimeRoundedDownToTheTailCannotKickAgain()
    {
        using var actor = Load(Kick(8, 0), ImpulseModel());
        var backend = new TrackingSharedBackend();
        actor.EnablePhysicsAt(backend, 0);
        actor.SetMotionTransition(Kick(8, 1));
        actor.InterruptMotionTransition(Kick(3, .25f), Math.BitDecrement(1d), 2, targetStartFrame: 1);
        actor.SampleAt(2.75);
        // The exact tail is below 3, even though 3 - Start rounds to 2.
        actor.Advance(3, 1d / 120);
        Assert.Equal(.25f, Assert.Single(actor.MorphChannels.Impulses).TranslationVelocity.X);
        Assert.Equal(0, backend.Bodies[0].Velocity.X);
    }

    [Fact]
    public void HeldImpulseRemainsVisibleWithoutKickingAgainOrResettingPhysics()
    {
        using var actor = Load(Kick(8, 0), ImpulseModel());
        var backend = new TrackingSharedBackend();
        actor.EnablePhysicsAt(backend, 0);
        actor.SetMotionTransition(Kick(2, 1), 0, 4);
        actor.SampleAt(1.75);
        actor.Advance(2, 1d / 120);
        int initializations = backend.Initializations;
        actor.InterruptMotionTransition(Kick(3, .25f), 2, 2, 2);
        actor.InterruptMotionTransition(Kick(3, .25f), 2, 2, 2);
        Assert.Equal(1, backend.Steps);
        Assert.Equal(1, backend.Bodies[0].Velocity.X);
        actor.Advance(2, 0);
        actor.Advance(2.25, 1d / 120);
        Assert.Equal(Vector3.UnitX, Assert.Single(actor.MorphChannels.Impulses).TranslationVelocity);
        Assert.Equal(1, backend.Bodies[0].Velocity.X);
        actor.Advance(3, 1d / 120);
        Assert.Equal(1.25f, backend.Bodies[0].Velocity.X);
        actor.Advance(Math.BitIncrement(3), 1d / 120);
        Assert.Equal(.25f * Vector3.UnitX, Assert.Single(actor.MorphChannels.Impulses).TranslationVelocity);
        Assert.Equal(1.25f, backend.Bodies[0].Velocity.X);
        Assert.Equal(initializations, backend.Initializations);
        Assert.Equal(4, backend.Steps);
        Assert.Throws<ArgumentOutOfRangeException>(() => actor.Advance(2, 1d / 120));
        actor.SampleAt(2);
        Assert.Equal(0, backend.Bodies[0].Velocity.X);
    }
}
