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

public sealed class BepuRestitutionTests
{
    private const float Dt = 1f / 120;
    private static readonly ProjectPhysicsBackend[] Solvers = [ProjectPhysicsBackend.Bullet, ProjectPhysicsBackend.BepuMmd];

    private static PhysicsBodyDefinition Sphere(Vector3 position, float restitution) => new("body", -1,
        PhysicsShapeKind.Sphere, new(.5f), position, Vector3.Zero, 1, 0, 0, restitution, 0,
        0, ushort.MaxValue, PhysicsBodyMode.Dynamic);

    private static ICharacterPhysicsMutableBackend World(ProjectPhysicsBackend solver, params PhysicsBodyDefinition[] bodies)
    {
        var world = ProjectPhysicsRuntime.CreateRigid(solver, Vector3.Zero, groundY: null);
        var definition = new CharacterPhysicsDefinition([], bodies, []);
        world.Initialize(definition, definition.BodyRestWorldTransforms.ToArray());
        return world;
    }

    [Theory]
    [InlineData(.25f, .5f, .75f)]
    [InlineData(.5f, .8f, 12)]
    [InlineData(1, 1, 35)]
    public void UnequalMassImpactConservesMomentumAndUsesBothMaterials(float eA, float eB, float speed)
    {
        foreach (var solver in Solvers)
        {
            var a = Sphere(new(-.5f, 0, 0), eA);
            var b = Sphere(new(.5f, 0, 0), eB) with { Mass = 3 };
            using var world = World(solver, a, b);
            world.ApplyImpulse(0, speed * Vector3.UnitX, Vector3.Zero);
            world.Step(Dt);
            float va = (world.GetBodyWorldTransform(0).M41 - a.Position.X) / Dt;
            float vb = (world.GetBodyWorldTransform(1).M41 - b.Position.X) / Dt;
            Assert.InRange(Math.Abs((vb - va) / speed - eA * eB), 0, .001f);
            Assert.InRange(Math.Abs((va + b.Mass * vb) / speed - 1), 0, .001f);
        }
    }

    [Fact]
    public void FrictionlessObliqueImpactPreservesTangentialVelocity()
    {
        foreach (var solver in Solvers)
        {
            var ball = Sphere(new(-1, 0, 0), .75f);
            var wall = Sphere(Vector3.Zero, .8f) with { Shape = PhysicsShapeKind.Box, Mode = PhysicsBodyMode.Kinematic };
            using var world = World(solver, ball, wall);
            world.ApplyImpulse(0, new(4, 2, 0), Vector3.Zero);
            world.Step(Dt);
            var velocity = (world.GetBodyWorldTransform(0).Translation - ball.Position) / Dt;
            Assert.InRange(Vector3.Distance(velocity, new(-2.4f, 2, 0)), 0, .002f);
        }
    }

    [Theory]
    [InlineData(4, .5f, .75f)]
    [InlineData(12, 1, .8f)]
    public void ReboundHeightFollowsAuthoredCoefficientAndImpactSpeed(float speed, float ballMaterial, float floorMaterial)
    {
        const float gravity = 10;
        float launch = speed * ballMaterial * floorMaterial;
        int ascentTicks = (int)(launch / (gravity * Dt));
        // The first (impact) step has no gravity. The remaining trajectory uses semi-implicit Euler.
        float expected = .5f + (1 + ascentTicks) * Dt * launch - .5f * gravity * Dt * Dt * ascentTicks * (ascentTicks + 1);
        foreach (var solver in Solvers)
        {
            var ball = Sphere(new(0, .5f, 0), ballMaterial);
            var floor = Sphere(new(0, -.5f, 0), floorMaterial) with { Shape = PhysicsShapeKind.Box, Mode = PhysicsBodyMode.Kinematic };
            using var world = World(solver, ball, floor);
            world.ApplyImpulse(0, -speed * Vector3.UnitY, Vector3.Zero);
            world.Step(Dt);
            world.SetGravity(new(0, -gravity, 0));
            float peak = world.GetBodyWorldTransform(0).M42;
            for (int i = 0; i < ascentTicks + 2; i++)
            {
                world.Step(Dt);
                peak = Math.Max(peak, world.GetBodyWorldTransform(0).M42);
            }
            Assert.InRange(Math.Abs(peak - expected), 0, .001f);
        }
    }

    [Fact]
    public void OffCenterImpulseTransfersAngularMomentumToTheBox()
    {
        const float offset = .35f, boxInertia = 1f / 3;
        float impulse = 4 * (1 + .75f) / (1 + .5f + offset * offset / boxInertia);
        foreach (var solver in Solvers)
        {
            var ball = Sphere(new(-.75f, offset, 0), .75f) with { Size = new(.25f) };
            var box = Sphere(Vector3.Zero, 1) with { Shape = PhysicsShapeKind.Box, Mass = 2 };
            using var world = World(solver, ball, box);
            world.ApplyImpulse(0, new(4, 0, 0), Vector3.Zero);
            world.Step(Dt);
            var pose = world.GetBodyWorldTransform(1);
            float angularSpeed = MathF.Atan2(pose.M12, pose.M11) / Dt;
            Assert.InRange(Math.Abs(pose.M41 / Dt - impulse / 2), 0, .002f);
            Assert.InRange(Math.Abs(angularSpeed + offset * impulse / boxInertia), 0, .003f);
        }
    }

    [Fact]
    public void FourPointFaceImpactBouncesOnceWithoutSpinning()
    {
        foreach (var solver in Solvers)
        {
            var box = Sphere(new(0, .5f, 0), .5f) with { Shape = PhysicsShapeKind.Box };
            var floor = box with { Position = new(0, -.5f, 0), Restitution = 1, Mode = PhysicsBodyMode.Kinematic };
            using var world = World(solver, box, floor);
            world.ApplyImpulse(0, new(0, -8, 0), Vector3.Zero);
            for (int i = 1; i <= 8; i++)
            {
                world.Step(Dt);
                var pose = world.GetBodyWorldTransform(0);
                Assert.InRange(Math.Abs((pose.M42 - .5f) / (Dt * i) - 4), 0, .004f);
                Assert.InRange(Vector3.Distance(Vector3.TransformNormal(Vector3.UnitY, pose), Vector3.UnitY), 0, .001f);
            }
        }
    }

    [Fact]
    public void RotationAloneCanProduceARebound()
    {
        foreach (var solver in Solvers)
        {
            var box = Sphere(Vector3.Zero, .75f) with { Shape = PhysicsShapeKind.Box, Mass = 2 };
            var pin = Sphere(new(.75f, .35f, 0), 1) with { Size = new(.25f), Mode = PhysicsBodyMode.Kinematic };
            using var world = World(solver, box, pin);
            world.ApplyImpulse(0, Vector3.Zero, -Vector3.UnitZ);
            world.Step(Dt);
            var pose = world.GetBodyWorldTransform(0);
            float angularSpeed = MathF.Atan2(pose.M12, pose.M11) / Dt;
            // A cube of mass 2 and side 1 has Iz = 1/3. Initially w = -3 and the tip closes at 1.05.
            float tipVelocity = pose.M41 / Dt - .35f * angularSpeed;
            Assert.InRange(Math.Abs(tipVelocity + .75f * 1.05f), 0, .002f);
        }
    }

    [Fact]
    public void SpeculationPreservesIncomingSpeedUntilTheShapesTouch()
    {
        var ball = Sphere(new(-1.025f, 0, 0), 1);
        var wall = Sphere(Vector3.Zero, .5f) with { Mode = PhysicsBodyMode.Kinematic };
        using var world = World(ProjectPhysicsBackend.BepuMmd, ball, wall);
        world.ApplyImpulse(0, new(12, 0, 0), Vector3.Zero);
        world.Step(Dt);
        float hit = world.GetBodyWorldTransform(0).M41;
        Assert.InRange(hit, -1.001f, -.99f);
        world.Step(Dt);
        float after = world.GetBodyWorldTransform(0).M41;
        Assert.InRange((after - hit) / Dt, -6.01f, -5.99f);
        world.Step(Dt);
        Assert.InRange((world.GetBodyWorldTransform(0).M41 - after) / Dt, -6.01f, -5.99f);
    }

    [Fact]
    public void GroundAndZeroMaterialProductPreserveTheInelasticResponse()
    {
        foreach (var solver in Solvers)
        foreach (bool stage in new[] { false, true })
        {
            float RestHeight(float coefficient)
            {
                var ball = Sphere(new(0, 1, 0), coefficient);
                var floor = Sphere(new(0, -.5f, 0), 0) with { Shape = PhysicsShapeKind.Box, Mode = PhysicsBodyMode.Kinematic };
                using var world = ProjectPhysicsRuntime.CreateRigid(solver, new(0, -10, 0), stage ? 0 : null);
                var definition = new CharacterPhysicsDefinition([], stage ? [ball] : [ball, floor], []);
                world.Initialize(definition, definition.BodyRestWorldTransforms.ToArray());
                for (int i = 0; i < 45; i++) world.Step(Dt);
                return world.GetBodyWorldTransform(0).M42;
            }
            float height = RestHeight(1);
            Assert.InRange(height, .49f, .52f);
            Assert.Equal(RestHeight(0), height);
        }
    }

    [Fact]
    public void MaskRejectsAnOtherwiseElasticCollision()
    {
        foreach (var solver in Solvers)
        {
            var a = Sphere(new(-.5f, 0, 0), 1) with { CollisionMask = 0 };
            using var world = World(solver, a, Sphere(new(.5f, 0, 0), 1));
            world.ApplyImpulse(0, new(12, 0, 0), Vector3.Zero);
            for (int i = 0; i < 20; i++) world.Step(Dt);
            Assert.InRange(world.GetBodyWorldTransform(0).M41, 1.499f, 1.501f);
            Assert.Equal(.5f, world.GetBodyWorldTransform(1).M41);
        }
    }

    [Fact]
    public void PersistentContactStaysAtRestAndAResetStartsANewImpact()
    {
        foreach (var solver in Solvers)
        {
            var ball = Sphere(new(0, .5f, 0), 1);
            var floor = Sphere(new(0, -.5f, 0), 1) with { Shape = PhysicsShapeKind.Box, Mode = PhysicsBodyMode.Kinematic };
            using var world = World(solver, ball, floor);
            world.SetGravity(new(0, -10, 0));
            for (int i = 0; i < 240; i++)
            {
                world.Step(Dt);
                Assert.InRange(world.GetBodyWorldTransform(0).M42, .495f, .505f);
            }
            world.SetGravity(Vector3.Zero);
            world.ResetBody(0, Matrix4x4.CreateTranslation(ball.Position));
            world.ApplyImpulse(0, new(0, -6, 0), Vector3.Zero);
            world.Step(Dt);
            Assert.InRange((world.GetBodyWorldTransform(0).M42 - .5f) / Dt, 5.99f, 6.01f);
        }
    }

    [Fact]
    public void DampedGravityThresholdDistinguishesRestingContactFromSlowImpact()
    {
        const float step = 1f / 16f, gravity = -16f, damping = .99f;
        foreach (float speed in new[] { 0f, .25f })
        {
            var ball = Sphere(new(0, .5f, 0), 1) with { LinearDamping = damping };
            var floor = Sphere(new(0, -.5f, 0), 1) with { Shape = PhysicsShapeKind.Box, Mode = PhysicsBodyMode.Kinematic };
            using var world = World(ProjectPhysicsBackend.BepuMmd, ball, floor);
            world.SetGravity(new(0, gravity, 0));
            if (speed > 0) world.ApplyImpulse(0, new(0, -speed, 0), Vector3.Zero);
            world.Step(step);
            float y = world.GetBodyWorldTransform(0).M42;
            if (speed == 0) Assert.InRange(y, .4999f, .5001f);
            else Assert.True(y > .5f, $"Expected damped slow impact to rebound above 0.5, got {y}.");
        }
    }

    [Fact]
    public void GapFrameClearsTouchingSoLaterInwardImpulseRebounds()
    {
        var ball = Sphere(new(0, .5f, 0), 1);
        var floor = Sphere(new(0, -.5f, 0), 1) with { Shape = PhysicsShapeKind.Box, Mode = PhysicsBodyMode.Kinematic };
        using var world = World(ProjectPhysicsBackend.BepuMmd, ball, floor);
        world.ApplyImpulse(0, new(0, .24f, 0), Vector3.Zero);
        world.Step(Dt);
        world.ApplyImpulse(0, new(0, -.84f, 0), Vector3.Zero);
        world.Step(Dt);
        float y2 = world.GetBodyWorldTransform(0).M42;
        world.Step(Dt);
        float velocityY = (world.GetBodyWorldTransform(0).M42 - y2) / Dt;
        Assert.InRange(velocityY, .58f, .62f);
    }

    [Fact]
    public void SpinningRoughSpherePreservesAngularVelocityOnZeroPenetrationRebound()
    {
        foreach (var solver in Solvers)
        {
            var ball = Sphere(new(0, .5f, 0), 1) with { Friction = 1 };
            var floor = Sphere(new(0, -.5f, 0), 1) with { Shape = PhysicsShapeKind.Box, Mode = PhysicsBodyMode.Kinematic, Friction = 1 };
            using var world = World(solver, ball, floor);
            world.ApplyImpulse(0, new(0, -10, 0), new(0, 1, 0));
            world.Step(Dt);
            var pose = world.GetBodyWorldTransform(0);
            Assert.InRange((pose.M42 - .5f) / Dt, 9.95f, 10.05f);
            float spinAngle = MathF.Atan2(-pose.M13, pose.M11);
            Assert.InRange(spinAngle / Dt, 9.95f, 10.05f);
        }
    }
}
