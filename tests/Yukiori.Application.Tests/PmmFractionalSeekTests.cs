// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Formats.Pmx.Editing;
using Xunit;

namespace Yukiori.Application.Tests;

public sealed class PmmFractionalSeekTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AbsoluteSeekMatchesContinuousBoneAndMorphAtThePublishedTime(bool projectPhysics)
    {
        using var continuous = Playback();
        if (projectPhysics) continuous.SetPhysics(true);
        continuous.Seek(0);
        continuous.Advance(2.5, 2.5 / 30);
        AssertPose(continuous, 2.5, 2.5f, 1.25f);

        using var direct = Playback();
        Assert.False(direct.SupportsPhysics);
        if (projectPhysics) direct.SetPhysics(true);
        direct.Seek(2.5);
        AssertPose(direct, 2.5, 2.5f, 1.25f);
        Assert.Equal(continuous.Frame.Surface.Snapshot.Vertices.ToArray(), direct.Frame.Surface.Snapshot.Vertices.ToArray());
    }

    [Fact]
    public void BackwardSeekResetsMorphOptionsAndAdvancesFromTheFractionalPose()
    {
        using var playback = Playback();
        playback.Seek(7);
        playback.Seek(2.5, morphs: false);
        AssertPose(playback, 2.5, 2.5f, 0);
        playback.Reset();
        AssertPose(playback, 2.5, 2.5f, 1.25f);
        playback.Advance(2.75, 1d / 120);
        AssertPose(playback, 2.75, 2.75f, 1.375f);
        playback.Seek(2.5);
        AssertPose(playback, 2.5, 2.5f, 1.25f);
    }

    [Fact]
    public void InvalidSeekPreservesThePublishedPoseAndTheNextAdvanceAfterARewind()
    {
        using var playback = Playback();
        playback.Seek(7);
        playback.Seek(2.5);
        var published = playback.Frame;
        foreach (double invalid in new[] { -1, double.NaN, double.PositiveInfinity })
            Assert.Throws<ArgumentOutOfRangeException>(() => playback.Seek(invalid));
        Assert.Same(published, playback.Frame);
        Assert.Equal(2.5, playback.CurrentFrame);
        playback.Advance(2.75, 1d / 120);
        AssertPose(playback, 2.75, 2.75f, 1.375f);
    }

    [Fact]
    public void SavedPoseVisibilityAndClipEndsRemainIndependentOfContinuousSampling()
    {
        using var playback = Playback();
        playback.Reset();
        Assert.True(playback.IsSavedPose);
        AssertPose(playback, 2, 9, 3);
        playback.Seek(2);
        Assert.False(playback.IsSavedPose);
        AssertPose(playback, 2, 2, 1);
        playback.Seek(3);
        Assert.Empty(playback.Frame.Surface.Snapshot.Vertices.ToArray());
        playback.Seek(3.75);
        Assert.Empty(playback.Frame.Surface.Snapshot.Vertices.ToArray());
        playback.Seek(4);
        AssertPose(playback, 4, 4, 2);
        playback.Seek(9.5);
        AssertPose(playback, 9.5, 8, 4);
        playback.Advance(13, 3.5 / 30);
        AssertPose(playback, 12, 8, 4);
    }

    [Fact]
    public void LegacyRigidSeekClearsHistoryBeforeTheNextFixedStep()
    {
        var backend = new TrackingSharedBackend();
        using var playback = Playback(backend);
        playback.Seek(2.5);
        playback.SetPhysics(true);
        var start = playback.GetBoneWorldTransform(0, 0);
        playback.Advance(2.75, 1d / 120);
        var next = playback.GetBoneWorldTransform(0, 0);
        Assert.Equal(1, playback.PhysicsLastStepCount);
        Assert.True(next.Translation.Y < start.Translation.Y);
        playback.Seek(2.5);
        Assert.Equal(0, playback.PhysicsLastStepCount);
        Assert.Equal(start, playback.GetBoneWorldTransform(0, 0));
        playback.Advance(2.75, 1d / 120);
        Assert.Equal(next, playback.GetBoneWorldTransform(0, 0));
        playback.SetPhysics(false);
        AssertPose(playback, 2.75, 2.75f, 1.375f);
    }

    [Theory]
    [InlineData(5.375)]
    [InlineData(1.625)]
    [InlineData(5)]
    public void IndependentRigidSeekStartsTheNextStepsAtTheExactLocalPose(double frame)
    {
        var backend = new TrackingSharedBackend { Gravity = new(0, -225, 0) };
        using var playback = Playback(backend);
        playback.Seek(7);
        playback.SetPhysics(true);
        playback.Seek(frame);

        // A free dynamic body retains its initial X. Gravity moves it by -1/64 then -2/64.
        // Only the vertex continues to rise by the animated morph, half a unit per frame.
        float x = (float)frame;
        Check(0, 0);
        playback.Advance(frame + .25, 1d / 120);
        Check(1, -1f / 64);
        playback.Advance(frame + .5, 1d / 120);
        Check(2, -3f / 64);
        playback.Seek(frame);
        Check(0, 0);

        void Check(int steps, float fall)
        {
            double time = frame + steps * .25;
            var root = new Vector3(x, fall, 0);
            Assert.Equal(time, playback.CurrentFrame);
            Assert.Equal(steps == 0 ? 0 : 1, playback.PhysicsLastStepCount);
            Assert.Equal(root, playback.GetBoneWorldTransform(0, 0).Translation);
            Assert.Equal(root + 2 * Vector3.UnitY, backend.GetBodyWorldTransform(0).Translation);
            Assert.Equal(root + (float)time / 2 * Vector3.UnitY, playback.Frame.Surface.Snapshot.GetVertex(0).Position);
        }
    }

    [Fact]
    public void EnableAndRepeatedResetAtFractionalTimeClearUnpublishedMomentum()
    {
        var backend = new TrackingSharedBackend { Gravity = Vector3.Zero };
        using var playback = Playback(backend);
        playback.Seek(1.625);
        playback.SetPhysics(true);
        AssertPose(playback, 1.625, 1.625f, .8125f);
        backend.ApplyImpulse(0, Vector3.UnitX, Vector3.Zero);
        playback.Reset();
        playback.Advance(1.875, 1d / 120);
        Assert.Equal(1, playback.PhysicsLastStepCount);
        AssertPose(playback, 1.875, 1.625f, .9375f);
        playback.SetPhysics(false);
        AssertPose(playback, 1.875, 1.875f, .9375f);
        Assert.Equal(1, backend.Disposals);
    }

    [Fact]
    public void FailedIndependentEnableAtFractionalTimeRetiresTheCandidateAndKeepsThePublication()
    {
        var backend = new TrackingSharedBackend
        {
            OnAccess = name =>
            {
                if (name == nameof(TrackingSharedBackend.Initialize)) throw new InvalidOperationException();
            }
        };
        using var playback = Playback(backend);
        playback.Seek(5.375);
        var before = playback.Frame;
        Assert.Throws<InvalidOperationException>(() => playback.SetPhysics(true));
        Assert.Same(before, playback.Frame);
        Assert.Equal(1, backend.Disposals);
        playback.SetPhysics(false);
        AssertPose(playback, 5.375, 5.375f, 2.6875f);
        Assert.Equal(1, backend.Disposals);
    }

    static void AssertPose(PmmProjectPlayback playback, double frame, float x, float y)
    {
        Assert.Equal(frame, playback.CurrentFrame);
        Assert.Equal(new Vector3(x, y, 0), playback.Frame.Surface.Snapshot.GetVertex(0).Position);
        Assert.Equal(new Vector3(x, 0, 0), playback.GetBoneWorldTransform(0, 0).Translation);
    }

    static PmmProjectPlayback Playback(TrackingSharedBackend? backend = null)
    {
        // The root moves one unit per frame. Vertex zero also rises four units over eight frames.
        var patch = new PmxMorphEditPatch
        {
            AddedMorphs = [new() { Name = "lift", EnglishName = "", ControlPanel = 4,
                Type = PmxMorphType.Position, PositionOffsets = [new(0, 4 * Vector3.UnitY)] }]
        };
        var model = patch.Apply(SharedPhysicsFixture.Model(physics: backend is not null));
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            using (var output = File.Create(Path.Combine(folder.FullName, "actor.pmx")))
                PmxWriter.Write(output, model);
            var plan = PmmProjectImport.Prepare(Document(), Path.Combine(folder.FullName, "scene.pmm"),
                cancellationToken: TestContext.Current.CancellationToken);
            var actor = Assert.Single(plan.Models);
            return new(plan, new Dictionary<int, OriginalFrameScene> { [0] = SharedPhysicsFixture.Rest(actor.Model) },
                (_, _) => backend ?? throw new InvalidOperationException("Unexpected physics allocation."));
        }
        finally { folder.Delete(recursive: true); }
    }

    static PmmDocument Document()
    {
        static byte[] Linear(int channels) => Enumerable.Range(0, channels)
            .SelectMany(_ => new byte[] { 20, 20, 107, 107 }).ToArray();
        var actor = new PmmModel
        {
            Path = new(0, "actor.pmx", []), Visible = true, LastFrame = 8,
            BoneNames = [new(0, "root", [])], MorphNames = [new(0, "lift", [])],
            BoneStates = [new(0, 9 * Vector3.UnitX, Quaternion.Identity, true, false, 0)],
            MorphStates = [new(0, .75f)],
            InitialBoneKeyframes = [new() { NextIndex = 1, Rotation = Quaternion.Identity, Interpolation = Linear(4) }],
            BoneKeyframes = [new() { RecordIndex = 1, ObjectIndex = 1, Frame = 8, Translation = 8 * Vector3.UnitX,
                Rotation = Quaternion.Identity, Interpolation = Linear(4) }],
            InitialMorphKeyframes = [new() { NextIndex = 1 }],
            MorphKeyframes = [new() { RecordIndex = 1, ObjectIndex = 1, Frame = 8, Weight = 1 }],
            InitialModelKeyframe = new() { Visible = true, NextIndex = 1 },
            ModelKeyframes = [new() { RecordIndex = 1, ObjectIndex = 1, NextIndex = 2, Frame = 3, Visible = false },
                new() { RecordIndex = 2, ObjectIndex = 2, PreviousIndex = 1, Frame = 4, Visible = true }]
        };
        return new()
        {
            Models = [actor], CurrentFrame = 2, OutputWidth = 640, OutputHeight = 480, CameraFov = 30,
            Settings = new() { PhysicsSimulationMode = 0, CameraLookAtModelIndex = -1 },
            Camera = new() { Position = new(0, 0, -10), Perspective = true,
                InitialKeyframe = new() { Distance = -10, Fov = 30, Perspective = true, ParentModelIndex = -1,
                    Interpolation = Linear(6) } },
            Light = new() { Color = Vector3.One, Direction = -Vector3.UnitY,
                InitialKeyframe = new() { Color = Vector3.One, Direction = -Vector3.UnitY } },
            SelfShadow = new() { Keyframes = [new() { Frame = 12 }] }
        };
    }
}
