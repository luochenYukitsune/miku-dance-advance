// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Physics;
using Yukiori.Physics.Bepu;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class BepuHandleTableTests
{
    private const float Dt = 1f / 120;
    private static PhysicsBodyDefinition Sphere => new("sphere", -1, PhysicsShapeKind.Sphere, new(.5f),
        Vector3.Zero, Vector3.Zero, 1, 0, 0, 1, 0, 0, ushort.MaxValue, PhysicsBodyMode.Dynamic);

    [Fact]
    public void RecycledHandleUsesTheNewFilterAndRestitutionWhilePublicSlotsRemainStable()
    {
        using var world = new MmdBepuPhysicsBackend(Vector3.Zero, groundY: null);
        var initial = new CharacterPhysicsDefinition([], [], []);
        world.Initialize(initial, []);
        int wall = world.AddBody(Sphere with { Mode = PhysicsBodyMode.Kinematic }, Matrix4x4.Identity);
        var start = Matrix4x4.CreateTranslation(-1, 0, 0);
        int discarded = world.AddBody(Sphere with { CollisionMask = 0 }, start);
        var spectatorPose = Matrix4x4.CreateTranslation(20, 0, 0);
        int spectator = world.AddBody(Sphere, spectatorPose);
        world.RemoveBody(discarded);
        for (int generation = 0; generation < 24; generation++)
        {
            bool bounce = generation % 2 == 0;
            int id = world.AddBody(Sphere with { CollisionMask = bounce ? ushort.MaxValue : (ushort)0 }, start);
            Assert.True(id > discarded);
            Assert.Throws<ArgumentOutOfRangeException>(() => world.GetBodyWorldTransform(discarded));
            world.ApplyImpulse(id, 6 * Vector3.UnitX, Vector3.Zero);
            world.Step(Dt);
            float expectedX = -1 + (bounce ? -6 : 6) * Dt;
            Assert.InRange(Math.Abs(expectedX - world.GetBodyWorldTransform(id).M41), 0, 1e-5f);
            Assert.Equal(spectatorPose, world.GetBodyWorldTransform(spectator));
            Assert.Equal(Matrix4x4.Identity, world.GetBodyWorldTransform(wall));
            world.RemoveBody(id);
            discarded = id;
        }
    }

    [Fact]
    public void ReaddingToAnEmptyWorldCanReuseAHighNativeHandle()
    {
        using var world = new MmdBepuPhysicsBackend(Vector3.Zero, groundY: null);
        world.Initialize(new CharacterPhysicsDefinition([], [], []), []);
        var retired = new int[32];
        for (int i = 0; i < retired.Length; i++)
            retired[i] = world.AddBody(Sphere, Matrix4x4.CreateTranslation(2 * i, 0, 0));
        // Returning the highest handle last puts it at the top of BEPU's free stack.
        foreach (int id in retired) world.RemoveBody(id);
        var pose = Matrix4x4.CreateTranslation(2, 3, 4);
        int added = world.AddBody(Sphere, pose);
        world.Step(Dt);
        Assert.True(added > retired[^1]);
        foreach (int id in retired)
            Assert.Throws<ArgumentOutOfRangeException>(() => world.GetBodyWorldTransform(id));
        Assert.Equal(pose, world.GetBodyWorldTransform(added));
    }

    [Fact]
    public void WarmedIsolatedWorldStepAndPoseReadbackAllocateNoManagedMemory()
    {
        using var world = new MmdBepuPhysicsBackend(new(0, -10, 0), groundY: 0);
        var asset = new CharacterPhysicsDefinition([], [Sphere], []);
        world.Initialize(asset, [Matrix4x4.CreateTranslation(0, .5f, 0)]);
        for (int i = 0; i < 120; i++) world.Step(Dt);
        _ = world.GetBodyWorldTransform(0);
        long start = GC.GetAllocatedBytesForCurrentThread();
        float lastY = 0;
        for (int i = 0; i < 120; i++)
        {
            world.Step(Dt);
            lastY = world.GetBodyWorldTransform(0).M42;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.InRange(lastY, .49f, .51f);
        Assert.Equal(0L, allocated);
    }
}
