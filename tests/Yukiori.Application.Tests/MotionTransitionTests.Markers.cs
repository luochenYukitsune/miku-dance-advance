// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Animation;
using Xunit;
using static Yukiori.Application.MotionMarkerSource;
using static Yukiori.Application.Tests.WalkAndWaveFixture;

namespace Yukiori.Application.Tests;

public sealed partial class MotionTransitionTests
{
    private static string[] Cross(CharacterAnimationController actor, double frame, double seconds = 1d / 30)
        => actor.AdvanceWithMarkers(frame, seconds).Select(m => m.Id).ToArray();

    [Fact]
    public void MarkerOwnershipAtEachCrossingIsIndependentOfAdvanceSize()
    {
        using var actor = Load(A());
        actor.SetMotionTransition(B(), durationFrames: 4);
        actor.SetMotionMarkers([new(4, "B4", Target), new(2, "A2"), new(1, "B1", Target), new(2, "B2", Target)]);
        Assert.Equal(["B2", "B4"], Cross(actor, 4));
        Assert.True(actor.IsVisible);
        actor.SampleAt(0);
        Assert.Empty(Cross(actor, 1.5));
        Assert.Equal(["B2"], Cross(actor, 2));
        Assert.False(actor.IsVisible);
        Near(12, 3, actor.BoneWorldMatrices[Effector].Translation);
        Assert.Empty(Cross(actor, 2.5));
        Assert.Equal(["B4"], Cross(actor, 4));
        Assert.True(actor.IsVisible);
        Near(20, 4, actor.BoneWorldMatrices[Effector].Translation);
    }

    [Fact]
    public void MarkersFollowSourceTimeAndStableBindingOrderNotTheDisplayCache()
    {
        using var actor = Load(A());
        var table = new MotionMarker[] { new(2, "z"), new(0, "enter"), new(2, "a"), new(8, "tail"), new(6, "A6") };
        actor.SetMotionMarkers(table);
        Array.Clear(table);
        Assert.Empty(Cross(actor, 0, 0));
        actor.SampleAt(1.5);
        Assert.Empty(Cross(actor, 1.5, 0));
        var batch = actor.AdvanceWithMarkers(2, 1d / 60);
        Assert.Equal(["z", "a"], batch.Select(m => m.Id));
        _ = actor.CurrentSample;
        actor.SetGazeLayer(new Dictionary<string, Quaternion> { ["arm"] = Quaternion.Identity });
        Assert.Empty(Cross(actor, 2));
        actor.Sample(6);
        Assert.True(actor.IsVisible);
        Assert.Equal(["tail"], Cross(actor, 10));
        Assert.Empty(Cross(actor, 11));
        actor.SampleAt(0);
        Assert.Equal(["z", "a"], Cross(actor, 2));
        actor.Advance(6, 1d / 30);
        Assert.Equal(["tail"], Cross(actor, 8));
        actor.SetMotionMarkers(null);
        actor.SampleAt(0);
        Assert.Empty(Cross(actor, 8));
        Assert.Equal(["z", "a"], batch.Select(m => m.Id));
    }

    [Fact]
    public void BoneLayerGesturesAreBoundOnlyForTheSelectedInstance()
    {
        using var actor = Load(A());
        var wave = new BoneMotionLayer(MmdBoneMotionAdapter.Convert(B()), ["arm"]);
        actor.SetBoneLayer(wave, .5f);
        actor.SetMotionMarkers([new(4, "B4", BoneLayer), new(6, "A6"), new(2, "A2")]);
        Assert.Equal(["A2", "B4", "A6"], Cross(actor, 8));
        actor.Sample(0);
        actor.SetBoneLayer(wave);
        Assert.Equal(["A2", "B4", "A6"], new[] { 1, 2, 2, 4, 6, 8 }.SelectMany(t => Cross(actor, t)));
        actor.Sample(0);
        Assert.Equal(["A2"], Cross(actor, 3));
        actor.SetBoneLayer(wave, 0);
        Assert.Empty(Cross(actor, 4));
        actor.SetBoneLayer(wave);
        Assert.Equal(["A6"], Cross(actor, 8));
        actor.Sample(0);
        Assert.Equal(["A2", "A6"], Cross(actor, 8));
    }

    [Fact]
    public void PhaseAndCutExcludeTheEntryPointButIncludeTheFinalFrame()
    {
        using var actor = Load(A());
        actor.SetMotionTransition(B(), 3, 0, 4);
        actor.SetMotionMarkers([new(2, "A2"), new(3, "A3"), new(1, "past", Target), new(4, "entry", Target),
            new(4.125, "next", Target), new(8, "tail", Target)]);
        Assert.Equal(["A2"], Cross(actor, 3));
        Assert.Empty(Cross(actor, Math.BitDecrement(3.125)));
        Assert.Equal(["next"], Cross(actor, 3.125));
        Assert.Equal(["tail"], Cross(actor, 8));

        actor.SetMotionTransition(B(), 1, 3, 2);
        actor.SetMotionMarkers([new(2.25, "early"), new(2.5, "lost"), new(3.5, "tie", Target),
            new(Math.BitDecrement(3.5), "too early", Target)]);
        actor.Sample(0);
        Assert.Equal(["early", "tie"], Cross(actor, 5));
    }

    [Fact]
    public void InterruptRetiresTheOldTargetAndDoesNotReplayTheHeldSource()
    {
        using var actor = Load(A());
        actor.SetMotionTransition(B(), 0, 4);
        actor.SetMotionMarkers([new(2, "B2", Target), new(4, "B4", Target), new(6, "A6")]);
        Assert.Equal(["B2"], Cross(actor, 2));
        actor.InterruptMotionTransition(A(), 2, 2);
        actor.SetMotionMarkers([new(2, "new A2", Target), new(2.25, "frozen"), new(1, "original")]);
        Assert.Empty(Cross(actor, 2));
        Assert.Empty(Cross(actor, 2.25));
        Assert.Equal(["new A2"], Cross(actor, 4));
        actor.InterruptMotionTransition(B(), 4, 2);
        actor.SetMotionMarkers([new(2, "retired", Target), new(1, "original")]);
        actor.InterruptMotionTransition(A(), 4, 2);
        Assert.Empty(Cross(actor, 7));
        actor.Sample(0);
        Assert.Equal(["original"], Cross(actor, 7));
    }

    [Fact]
    public void MarkerTimesUseTheExactFractionalSpliceEvenWhenTheSumRoundsToAnotherMarker()
    {
        using var actor = Load(A());
        actor.SetMotionTransition(B());
        actor.InterruptMotionTransition(B(), Math.BitIncrement(2d), 4, 1);
        actor.SetBoneLayer(new BoneMotionLayer(MmdBoneMotionAdapter.Convert(B()), ["arm"]));
        actor.SetMotionMarkers([new(3, "middle", Target), new(4, "gesture", BoneLayer),
            new(3.5, "later", Target), new(Math.BitDecrement(3d), "before", Target)]);
        Assert.Equal(["gesture"], Cross(actor, 4));
        Assert.Equal(["middle"], Cross(actor, Math.BitIncrement(4d)));
        Assert.Empty(Cross(actor, 4.5));
        Assert.Equal(["later"], Cross(actor, Math.BitIncrement(4.5)));
        actor.Sample(0);
        Assert.Equal(["gesture", "middle", "later"], Cross(actor, 6));
    }

    [Fact]
    public void ExtendingAfterAHoldDoesNotEmitTheGapAtTheSamePlaybackTime()
    {
        using var actor = Load(A());
        actor.SetMotionMarkers([new(8, "tail")]);
        Assert.Equal(["tail"], Cross(actor, 10));
        actor.SetMotionTransition(B(), startFrame: 8);
        actor.SetMotionMarkers([new(1, "past", Target), new(2, "now", Target), new(3, "later", Target)]);
        Assert.Empty(Cross(actor, 10, 0));
        Assert.Equal(["later"], Cross(actor, 11));
        actor.SampleAt(8);
        Assert.Equal(["past", "now", "later"], Cross(actor, 11));
    }

    [Fact]
    public void EqualTimesAcrossSourcesRetainBindingOrderUntilSourceReplacement()
    {
        using var actor = Load(A());
        actor.SetMotionTransition(B(), 1, 2, 3);
        actor.SetBoneLayer(new BoneMotionLayer(MmdBoneMotionAdapter.Convert(B()), ["arm"]));
        actor.SetMotionMarkers([new(4, "one", Target), new(2, "two", BoneLayer), new(4, "three", Target),
            new(.5, "one")]);
        Assert.Throws<ArgumentOutOfRangeException>(() => actor.SetMotionTransition(B(), targetStartFrame: 9));
        Assert.Equal(["one", "one", "two", "three"], Cross(actor, 3));
        actor.Sample(0);
        actor.SetMotionTransition(null);
        Assert.Equal(["one", "two"], Cross(actor, 3));
    }

    [Fact]
    public void RejectedChangesAndFailedAdvancesLeaveTheOldMarkersAvailable()
    {
        using var actor = Load(A());
        using var other = Load(A());
        actor.SetMotionMarkers([new(2, "A2")]);
        var prior = actor.Sample(1);
        Assert.Throws<ArgumentException>(() => actor.SetMotionMarkers([new(1, "x"), new(2, "x")]));
        Assert.Throws<ArgumentException>(() => actor.SetMotionMarkers([new(1, "x", Target)]));
        Assert.Throws<ArgumentException>(() => actor.SetMotionMarkers([new(1, "x", BoneLayer)]));
        Assert.Throws<ArgumentException>(() => actor.SetMotionMarkers([default]));
        foreach (var invalid in new[] { -1, double.NaN, double.PositiveInfinity, Math.BitIncrement(8d) })
            Assert.Throws<ArgumentOutOfRangeException>(() => actor.SetMotionMarkers([new(invalid, "x")]));
        Assert.Throws<ArgumentOutOfRangeException>(() => actor.AdvanceWithMarkers(2, -1));
        Assert.Same(prior.Surface, actor.CurrentSample.Surface);
        Assert.Empty(Cross(other, 2));
        Assert.Equal(["A2"], Cross(actor, 2));
        Assert.Empty(Cross(actor, 2));
        actor.Dispose();
        Assert.Throws<ObjectDisposedException>(() => actor.SetMotionMarkers(null));
        Assert.Throws<ObjectDisposedException>(() => actor.AdvanceWithMarkers(3, 0));
    }

    [Fact]
    public void PhysicalFailureRequiresSilentRecoveryBeforeRetry()
    {
        using var actor = Load(Kick(8, 0), ImpulseModel());
        var backend = new SceneAnimationSessionTests.FallingBackend();
        actor.EnablePhysics(backend, 1);
        actor.SetMotionMarkers([new(1, "past"), new(2, "next")]);
        var prior = actor.CurrentSample;
        backend.FailStep = true;
        Assert.Throws<InvalidOperationException>(() => actor.AdvanceWithMarkers(2, 1d / 30));
        Assert.True(actor.PhysicsFaulted);
        Assert.Same(prior.Surface, actor.CurrentSample.Surface);
        backend.FailStep = false;
        actor.ResetPhysics(1);
        Assert.Equal(["next"], Cross(actor, 2));
        Assert.Empty(Cross(actor, 2, 0));
    }

    [Fact]
    public void MarkerDeliveryDoesNotDependOnPhysicalStepsOrRepeatTailImpulses()
    {
        using var actor = Load(Kick(8, 0), ImpulseModel());
        var backend = new TrackingSharedBackend();
        actor.EnablePhysics(backend, 0);
        actor.SetMotionTransition(Kick(2, 1), 0, 4);
        actor.SetMotionMarkers([new(.125, "P"), new(.5, "Q"), new(2, "end", Target)]);
        Assert.Equal(["P"], Cross(actor, .125, 1d / 240));
        Assert.Equal(0, backend.Steps);
        Assert.Equal(["Q"], Cross(actor, .5, 1d / 240));
        Assert.Equal(1, backend.Steps);
        Assert.Equal(["end"], Cross(actor, 2, 1d / 120));
        Assert.Empty(Cross(actor, 2.25, 1d / 120));
        Assert.Equal(3, backend.Steps);
        Assert.Equal(1, backend.Bodies[0].Velocity.X);
        Assert.Single(actor.MorphChannels.Impulses);
    }
}
