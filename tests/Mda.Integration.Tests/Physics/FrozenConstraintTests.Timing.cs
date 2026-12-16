// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Physics.Runtime;
using Xunit;
using static Mda.Integration.Tests.RealtimeMotionBoundaryTests;

namespace Mda.Integration.Tests;

public sealed partial class FrozenConstraintTests
{
    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    public void DroppedTicksDoNotFreezeAnUnfinishedPose(ProjectPhysicsBackend backend, bool shared)
    {
        using var playback = ShortMotion(backend, shared, moving: false, out var world);
        foreach (double display in new[] { 3d, 3.125, 4 })
        {
            playback.Seek(0);
            playback.Advance(display, display / 30);
            Assert.Equal(10, playback.PhysicsLastStepCount);
            Assert.Equal((Math.Floor(display * 4) - 10) / 120, playback.PhysicsDiscardedSeconds, 12);
            double next = Math.Floor(display * 4 + 1) / 4;
            playback.Advance(next, (next - display) / 30);
            Assert.Equal(next, playback.CurrentFrame);
            Assert.Equal(1, playback.PhysicsLastStepCount);
            Assert.Equal(Vector3.Zero, playback.GetBoneWorldTransform(0, 0).Translation);
            Assert.Equal(new Vector3(0, 2, 0), world.GetBodyWorldTransform(0).Translation);
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    public void LastPoseIsVisibleBeforeTheNextColliderTick(ProjectPhysicsBackend backend, bool shared)
    {
        using var playback = ShortMotion(backend, shared, moving: true, out var world);
        playback.Seek(0);
        playback.Advance(3, 3d / 30);
        Assert.Equal(3, playback.CurrentFrame);
        Assert.Equal(3, playback.GetBoneWorldTransform(0, 0).M41);
        Assert.Equal(3, playback.Frame.Surface.Snapshot.GetVertex(0).Position.X);
        Assert.Equal(2.5f, world.GetBodyWorldTransform(0).M41, 5);
        playback.Advance(3.25, 1d / 120);
        Assert.Equal(3, world.GetBodyWorldTransform(0).M41);
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    public void MissingSlotAtMotionEndIsAValidAnchor(ProjectPhysicsBackend backend, bool shared)
    {
        foreach (int subject in new[] { -1, 0 })
        foreach (double display in new[] { 4d, 4.125 })
        {
            var world = ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null);
            using var scene = Switching(Model([Bone("root")], 0, 0), Vector3.UnitX, subject, true, shared,
                world, childMotion: new Travel(0, 3, 0).Motion(false), firstSlot: 4);
            scene.Advance(display / 30, Token);
            var id = scene.Actors[1].ObjectId;
            Assert.Equal(1, scene.GetBoneWorldMatrices(id)[0].M41);
            Assert.Equal(1, scene.Frame.Surface.Snapshot.GetVertex(3).Position.X);
            Assert.Equal(0, world.GetBodyWorldTransform(0).M41);
            scene.Advance(1d / 120, Token);
            Assert.Equal(1, world.GetBodyWorldTransform(0).M41);
            if (shared) Assert.Equal(11, scene.SharedPhysicsStepCount);
        }
    }

    private static PmmProjectPlayback ShortMotion(ProjectPhysicsBackend backend, bool shared, bool moving,
        out ICharacterPhysicsMutableBackend world)
    {
        var child = Model([Bone("root")], 0, 0, operation: moving ? PmxRigidBodyOperation.Static : PmxRigidBodyOperation.Dynamic);
        byte[] linear = Enumerable.Repeat(new byte[] { 20, 20, 107, 107 }, 4).SelectMany(curve => curve).ToArray();
        // The gravity track keeps the controlled timeline running after the last bone key.
        var plan = Import(ControlledProject(5, [new()
        {
            Name = new(0, "child", []), Path = new(0, "child.pmx", []), Visible = true, LastFrame = 3,
            SelectedMorphIndices = [-1, -1, -1, -1], InitialModelKeyframe = new() { Visible = true },
            BoneNames = [new(0, "root", [])], BoneStates = [new(0, Vector3.Zero, Quaternion.Identity, false, false, 0)],
            InitialBoneKeyframes = [new() { NextIndex = 1, Rotation = Quaternion.Identity, Interpolation = linear }],
            BoneKeyframes = [new() { RecordIndex = 1, ObjectIndex = 1, Frame = 3, Translation = moving ? 3 * Vector3.UnitX : Vector3.Zero,
                Rotation = Quaternion.Identity, Interpolation = linear }]
        }]), child);
        var rigid = world = ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null);
        return new(plan, new Dictionary<int, OriginalFrameScene> { [0] = Rest(child) }, (_, _) => rigid, shared);
    }
}
