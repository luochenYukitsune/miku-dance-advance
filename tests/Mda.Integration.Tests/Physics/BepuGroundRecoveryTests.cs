// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Physics;
using Yukiori.Physics.Runtime;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class BepuGroundRecoveryTests
{
    private const float Step = 1f / 120;

    // Test both sides of the original one-unit slab and a spawn well below it.
    [Theory]
    [InlineData(PhysicsShapeKind.Sphere, .25f)]
    [InlineData(PhysicsShapeKind.Box, .8f)]
    [InlineData(PhysicsShapeKind.Capsule, 12f)]
    public void ABodyEmbeddedByCreationOrResetRecoversTowardTheStage(PhysicsShapeKind shape, float depth)
    {
        foreach (var solver in new[] { ProjectPhysicsBackend.Bullet, ProjectPhysicsBackend.BepuMmd })
        {
            const float groundY = 3.25f;
            var body = Body(shape);
            using var world = ProjectPhysicsRuntime.CreateRigid(solver, Vector3.Zero, groundY);
            world.Initialize(new CharacterPhysicsDefinition([], [], []), []);
            int slot = world.AddBody(body, Matrix4x4.CreateTranslation(0, groundY - depth, 0));
            CheckRecovery(groundY - depth);
            float teleportedY = groundY - 2 * depth - 2;
            world.ResetBody(slot, Matrix4x4.CreateTranslation(1, teleportedY, 0));
            CheckRecovery(teleportedY);

            void CheckRecovery(float start)
            {
                world.Step(Step);
                float y = world.GetBodyWorldTransform(slot).M42;
                Assert.True(y > start, $"{solver} {shape} moved from {start} to {y}");
                for (int i = 1; i < 480 && y < groundY; i++)
                {
                    world.Step(Step);
                    y = world.GetBodyWorldTransform(slot).M42;
                }
                Assert.True(y >= groundY, $"{solver} {shape} stayed below the stage at {y}");
            }
        }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, ushort.MaxValue)]
    public void AFilteredBodyBelowTheFloorKeepsItsPose(int group, int mask)
    {
        foreach (var solver in new[] { ProjectPhysicsBackend.Bullet, ProjectPhysicsBackend.BepuMmd })
        {
            var body = Body(PhysicsShapeKind.Sphere) with { CollisionGroup = (byte)group, CollisionMask = (ushort)mask };
            var pose = Matrix4x4.CreateTranslation(1, -8, 1);
            using var world = ProjectPhysicsRuntime.CreateRigid(solver, Vector3.Zero, 3.25f);
            world.Initialize(new CharacterPhysicsDefinition([], [], []), []);
            int slot = world.AddBody(body, pose);
            for (int i = 0; i < 60; i++) world.Step(Step);
            Assert.Equal(pose, world.GetBodyWorldTransform(slot));
        }
    }

    [Fact]
    public void AnExtremeDepthAtTheStageCenterStillProducesAnUpwardContact()
    {
        foreach (var solver in new[] { ProjectPhysicsBackend.Bullet, ProjectPhysicsBackend.BepuMmd })
        {
            using var world = ProjectPhysicsRuntime.CreateRigid(solver, Vector3.Zero, groundY: -2.5f);
            world.Initialize(new CharacterPhysicsDefinition([], [], []), []);
            int slot = world.AddBody(Body(PhysicsShapeKind.Sphere), Matrix4x4.CreateTranslation(0, -1024, 0));
            world.Step(Step);
            var p = world.GetBodyWorldTransform(slot).Translation;
            Assert.True(p.Y > -1024 && p.X == 0 && p.Z == 0, $"{solver} recovery reached {p}");
        }
    }

    [Fact]
    public void ABodyOutsideTheBepuStageFootprintKeepsItsPose()
    {
        using var world = ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.BepuMmd, Vector3.Zero, groundY: 0);
        world.Initialize(new CharacterPhysicsDefinition([], [], []), []);
        var pose = Matrix4x4.CreateTranslation(30000, -12, 0);
        int slot = world.AddBody(Body(PhysicsShapeKind.Box), pose);
        for (int i = 0; i < 60; i++) world.Step(Step);
        Assert.Equal(pose, world.GetBodyWorldTransform(slot));
    }

    [Theory]
    [InlineData(.1f, -1024f, "without changing the ground height")]
    [InlineData(0f, -33554432f, "deeper than its horizontal half span")]
    public void AnUnrepresentableDepthPreservesOtherTrajectoriesAndReportsOnce(float top, float deepY, string message)
    {
        var normal = Simulate(mask: 0);
        var extreme = Simulate(mask: ushort.MaxValue);
        Assert.Empty(normal.Diagnostics);
        Assert.Single(extreme.Diagnostics);
        Assert.Equal(normal.Poses, extreme.Poses);
        Assert.True(extreme.Poses[^1].M42 >= top, "The other sphere must stay above the stage.");

        (Matrix4x4[] Poses, string[] Diagnostics) Simulate(ushort mask)
        {
            var ball = Body(PhysicsShapeKind.Sphere);
            using var world = ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.BepuMmd, new(0, -10, 0), top);
            world.Initialize(new CharacterPhysicsDefinition([], [], []), []);
            int resting = world.AddBody(ball, Matrix4x4.CreateTranslation(0, top + .25f, 0));
            world.AddBody(ball with { CollisionMask = mask }, Matrix4x4.CreateTranslation(20, deepY, 0));
            int embedded = world.AddBody(ball, Matrix4x4.CreateTranslation(10, top - .1f, 0));
            var poses = new Matrix4x4[2 * 120];
            for (int i = 0; i < 120; i++)
            {
                world.Step(Step);
                poses[i * 2] = world.GetBodyWorldTransform(resting);
                poses[i * 2 + 1] = world.GetBodyWorldTransform(embedded);
            }
            return (poses, world.Diagnostics.Where(d => d.Contains(message, StringComparison.Ordinal)).ToArray());
        }
    }

    [Fact]
    public void DisablingGroundLeavesAnEmbeddedBodyInPlace()
    {
        using var world = ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.BepuMmd, Vector3.Zero, groundY: null);
        world.Initialize(new CharacterPhysicsDefinition([], [], []), []);
        var pose = Matrix4x4.CreateTranslation(0, -1024, 0);
        int slot = world.AddBody(Body(PhysicsShapeKind.Capsule), pose);
        for (int i = 0; i < 60; i++) world.Step(Step);
        Assert.Equal(pose, world.GetBodyWorldTransform(slot));
    }

    private static PhysicsBodyDefinition Body(PhysicsShapeKind shape) => new("body", -1, shape,
        new(.25f, .5f, .25f), Vector3.Zero, Vector3.Zero, 1, 0, 0, 0, 0, 0, ushort.MaxValue, PhysicsBodyMode.Dynamic);
}
