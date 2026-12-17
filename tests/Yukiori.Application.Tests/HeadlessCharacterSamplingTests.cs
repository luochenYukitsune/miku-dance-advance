// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Formats;
using Xunit;

namespace Yukiori.Application.Tests;

public sealed class HeadlessCharacterSamplingTests
{
    [Fact]
    public void SampleAtCombinesFractionalBoneAndMorphTimeAcrossRepeatsAndSeeks()
    {
        using var controller = CreateController();

        foreach (float frame in new[] { 0f, 1.5f, 1.5f, 4f, .5f, 0f })
        {
            var sample = controller.SampleAt(frame);
            AssertPose(frame, controller.BoneWorldMatrices, sample);
        }
    }

    [Fact]
    public void PublishedPosesSurviveResamplingAndControllerDisposal()
    {
        using var controller = CreateController();
        Assert.Throws<InvalidOperationException>(() => controller.CurrentSample);
        var earlier = controller.SampleAt(1.5);
        Assert.Same(earlier.Surface, controller.CurrentSample.Surface);
        var earlierBones = controller.BoneWorldMatrices;

        Assert.Throws<ArgumentOutOfRangeException>(() => controller.SampleAt(double.NaN));
        AssertPose(1.5f, controller.BoneWorldMatrices, earlier);

        var latest = controller.SampleAt(4);
        var latestBones = controller.BoneWorldMatrices;
        AssertPose(1.5f, earlierBones, earlier);

        controller.Dispose();
        Assert.Throws<ObjectDisposedException>(() => controller.SampleAt(4));
        Assert.Throws<ObjectDisposedException>(() => controller.CurrentSample);
        AssertPose(1.5f, earlierBones, earlier);
        AssertPose(4, latestBones, latest);
    }

    [Fact]
    public void CurrentSampleKeepsTheDisplayUntilSameFrameSamplingAppliesNewOutsideParents()
    {
        using var actor = CreateSphereController();
        var prior = actor.SampleAt(1);
        var bones = actor.BoneWorldMatrices;
        actor.SetOutsideParents(new Dictionary<int, Matrix4x4> { [-1] = Matrix4x4.CreateTranslation(Vector3.UnitX) });

        Assert.Same(prior.Surface, actor.CurrentSample.Surface);
        Assert.Same(prior.Outline, actor.CurrentSample.Outline);
        Assert.Same(bones, actor.BoneWorldMatrices);
        var attached = actor.SampleAt(1);
        Assert.Equal(Vector3.UnitX, attached.Surface.Snapshot.GetVertex(0).Position);
        Assert.Equal(Vector3.UnitX, attached.Outline.Vertices[0].Position);
        Assert.Same(attached.Surface, actor.CurrentSample.Surface);
        Assert.Same(attached.Surface, actor.SampleAt(1).Surface);
        Assert.Equal(Matrix4x4.Identity, Assert.Single(bones));
        Assert.Equal(Vector3.Zero, prior.Surface.Snapshot.GetVertex(0).Position);
        Assert.Equal(Vector3.Zero, prior.Outline.Vertices[0].Position);
    }

    [Fact]
    public void CurrentSampleSurvivesAFailedAdvanceWithChangedOutsideParents()
    {
        using var actor = CreateSphereController();
        var world = new SceneAnimationSessionTests.FallingBackend();
        actor.EnablePhysics(world, 0);
        var prior = actor.Advance(1, 1d / 30);
        var bones = actor.BoneWorldMatrices;
        var position = prior.Surface.Snapshot.GetVertex(0).Position;
        Assert.InRange(Math.Abs(position.Y + 1d / 30), 0, 1e-6);

        actor.SetOutsideParents(new Dictionary<int, Matrix4x4> { [-1] = Matrix4x4.CreateTranslation(Vector3.UnitX) });
        world.FailStep = true;
        var error = Assert.Throws<InvalidOperationException>(() => actor.Advance(2, 1d / 30));
        Assert.Equal("fixture step failed", error.Message);
        Assert.Same(prior.Surface, actor.CurrentSample.Surface);
        Assert.Same(prior.Outline, actor.CurrentSample.Outline);
        Assert.Same(bones, actor.BoneWorldMatrices);
        Assert.True(actor.PhysicsFaulted);
        Assert.Equal(4, world.Steps);

        world.FailStep = false;
        var reset = actor.SampleAt(1);
        Assert.False(actor.PhysicsFaulted);
        Assert.Equal(0, world.Steps);
        Assert.Equal(Vector3.UnitX, reset.Surface.Snapshot.GetVertex(0).Position);
        Assert.Equal(Vector3.UnitX, Assert.Single(actor.BoneWorldMatrices).Translation);
        Assert.Same(reset.Surface, actor.CurrentSample.Surface);
        Assert.Same(reset.Outline, actor.CurrentSample.Outline);
        var replay = actor.Advance(2, 1d / 30);
        Assert.Equal(position + Vector3.UnitX, replay.Surface.Snapshot.GetVertex(0).Position);
        actor.Dispose();
        Assert.Equal(position, Assert.Single(bones).Translation);
        Assert.Equal(position, prior.Surface.Snapshot.GetVertex(0).Position);
        Assert.Equal(position, prior.Outline.Vertices[0].Position);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1.5)]
    public void AbsoluteSamplingReplacesTheSolvedPoseAndReusesOnlyTheResetResult(double frame)
    {
        using var actor = CreateSphereController();
        var world = new TrackingSharedBackend { Gravity = new(0, -120, 0) };
        actor.EnablePhysicsAt(world, frame - 1);
        int initializations = world.Initializations;
        var moved = actor.Advance(frame, 1d / 30);
        // Gravity adds -1 to velocity each tick. Four semi-implicit steps travel -(1+2+3+4)/120.
        Assert.InRange(Math.Abs(moved.Surface.Snapshot.GetVertex(0).Position.Y + 10d / 120), 0, 1e-6);
        var reset = frame == 1 ? actor.Sample(1) : actor.SampleAt(frame);
        Assert.Equal(Vector3.Zero, reset.Surface.Snapshot.GetVertex(0).Position);
        Assert.Equal(Matrix4x4.Identity, Assert.Single(actor.BoneWorldMatrices));
        Assert.Equal(0, actor.PhysicsLastStepCount);
        Assert.Same(reset.Surface, actor.SampleAt(frame).Surface);
        Assert.Equal(initializations + 1, world.Initializations);
        var replay = actor.Advance(frame + .25, 1d / 120);
        Assert.InRange(Math.Abs(replay.Surface.Snapshot.GetVertex(0).Position.Y + 1d / 120), 0, 1e-6);
        Assert.InRange(Math.Abs(moved.Surface.Snapshot.GetVertex(0).Position.Y + 10d / 120), 0, 1e-6);
    }

    [Fact]
    public void AbsoluteSamplingClearsEvenAPartialStepAndStatelessReadsStayCached()
    {
        using var actor = CreateSphereController();
        var first = actor.Advance(.125, 1d / 240);
        var bones = actor.BoneWorldMatrices;
        Assert.Same(first.Surface, actor.SampleAt(.125).Surface);
        Assert.Same(bones, actor.BoneWorldMatrices);

        actor.EnablePhysics(new TrackingSharedBackend(), 0);
        actor.Advance(.125, 1d / 240);
        Assert.Equal(0, actor.PhysicsLastStepCount);
        actor.SampleAt(.125);
        actor.Advance(.25, 1d / 240);
        Assert.Equal(0, actor.PhysicsLastStepCount);
        actor.Advance(.375, 1d / 240);
        Assert.Equal(1, actor.PhysicsLastStepCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AbsoluteSamplingRecoversAtTheLastPublishedFrameAfterStepAndResetFaults(bool advanced)
    {
        using var actor = CreateSphereController();
        var world = new SceneAnimationSessionTests.FallingBackend();
        actor.EnablePhysicsAt(world, advanced ? .5 : 1.5);
        if (advanced) actor.Advance(1.5, 1d / 30);
        var published = actor.BoneWorldMatrices;
        var current = actor.CurrentSample;
        world.FailStep = true;
        Assert.Throws<InvalidOperationException>(() => actor.Advance(2, 1d / 60));
        Assert.True(actor.PhysicsFaulted);
        world.FailStep = false;
        world.FailInitialize = true;
        Assert.Throws<InvalidOperationException>(() => actor.SampleAt(1.5));
        Assert.True(actor.PhysicsFaulted);
        Assert.Same(published, actor.BoneWorldMatrices);
        Assert.Same(current.Surface, actor.CurrentSample.Surface);
        Assert.Same(current.Outline, actor.CurrentSample.Outline);
        world.FailInitialize = false;
        Assert.Equal(Vector3.Zero, actor.SampleAt(1.5).Surface.Snapshot.GetVertex(0).Position);
        Assert.False(actor.PhysicsFaulted);
        Assert.Equal(0, actor.PhysicsLastStepCount);
        actor.Advance(2, 1d / 60);
        Assert.Equal(2, world.Steps);
        Assert.Equal(0, world.DisposeCount);
        actor.Dispose();
        Assert.Equal(1, world.DisposeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SceneReadsKeepSolverHistoryUntilAnExplicitSeek(bool shared)
    {
        var model = SharedPhysicsFixture.Model();
        var (layout, item, _) = SharedPhysicsFixture.Layout(model);
        var world = new TrackingSharedBackend { Gravity = new(0, -120, 0) };
        var token = TestContext.Current.CancellationToken;
        using var scene = new SceneAnimationSession(layout.Objects, [new(item.Id, model, SharedPhysicsFixture.Motion(2))],
            _ => world, sharedPhysicsFactory: shared ? () => world : null, cancellationToken: token);
        int initializations = world.Initializations;
        var sample = scene.Advance(1d / 30, token);
        Assert.Same(sample, scene.Frame);
        Assert.InRange(Math.Abs(scene.GetBoneWorldMatrices(item.Id)[0].M42 + 10d / 120), 0, 1e-6);
        Assert.Same(sample, scene.Advance(0, token));
        Assert.Equal(initializations, world.Initializations);
        scene.Advance(1d / 120, token);
        Assert.InRange(Math.Abs(scene.GetBoneWorldMatrices(item.Id)[0].M42 + 15d / 120), 0, 1e-6);
        scene.Seek(1, token);
        Assert.Equal(0, scene.GetBoneWorldMatrices(item.Id)[0].M42);
        Assert.Equal(initializations + 1, world.Initializations);
    }

    private static CharacterAnimationController CreateSphereController()
    {
        var model = SharedPhysicsFixture.Model();
        var (surface, outline) = PmxCharacterLoader.PrepareRestPose(model);
        return new(model, SharedPhysicsFixture.Motion(2), surface, outline);
    }

    private static void AssertPose(float frame, IReadOnlyList<Matrix4x4> bones,
        (OriginalStyleScene Surface, OriginalOutlineData Outline) sample)
    {
        // A 120-degree turn about (1, 1, 1) maps (x, y, z) to (z, x, y).
        float x = 1 + 2 * frame;
        Assert.Equal(new Matrix4x4(
            0, 1, 0, 0,
            0, 0, 1, 0,
            1, 0, 0, 0,
            x, -frame, 0, 1), Assert.Single(bones));

        // Rest vertex i is (i, 0, 0). Only vertex 1 moves by 4 * (frame / 4) along Y before skinning.
        Assert.Equal(3, sample.Surface.Snapshot.VertexCount);
        Assert.Equal(3, sample.Outline.VertexCount);
        var vertices = sample.Surface.Snapshot.Vertices;
        for (int i = 0; i < vertices.Length; i++)
        {
            var position = new Vector3(x, i - frame, i == 1 ? frame : 0);
            Assert.Equal(new SceneVertex(position, Vector3.UnitX, Vector2.Zero), vertices[i]);
            Assert.Equal(position, sample.Outline.Vertices[i].Position);
            Assert.Equal(Vector3.UnitX, sample.Outline.Vertices[i].Normal);
        }
    }

    private static CharacterAnimationController CreateController()
    {
        var model = MaterialMorphAdapterTests.Model([
            new() { Name = "lift", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Position,
                PositionOffsets = [new(1, new(0, 4, 0))] }
        ], rig: true);
        var rest = MaterialMorphAdapterTests.Baseline(model);
        var rotation = new Quaternion(.5f, .5f, .5f, .5f);
        var motion = new VmdMotion
        {
            BoneKeyframes = [
                new() { BoneName = "root", Translation = Vector3.UnitX, Rotation = rotation },
                new() { BoneName = "root", Frame = 4, Translation = new(9, -4, 0), Rotation = rotation }
            ],
            MorphKeyframes = [
                new() { MorphName = "lift" },
                new() { MorphName = "lift", Frame = 4, Weight = 1 }
            ]
        };
        return new(model, motion, rest.Surface, rest.Outline);
    }
}
