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

public sealed class MmdBepuWorldTests
{
    private const float Step = 1f / 120;
    private static PhysicsBodyDefinition Sphere => new("body", -1, PhysicsShapeKind.Sphere, new(.5f),
        Vector3.Zero, Vector3.Zero, 1, 0, 0, 0, .5f, 0, ushort.MaxValue, PhysicsBodyMode.Dynamic);

    [Fact]
    public void DampingUsesTheCurrentStepDurationAfterRepeatedAndChangedSteps()
    {
        using var backend = ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.BepuMmd, Vector3.Zero, groundY: null);
        var body = Sphere with { LinearDamping = .8f };
        var model = new CharacterPhysicsDefinition([], [body], []);
        backend.Initialize(model, [Matrix4x4.Identity]);
        backend.ApplyImpulse(0, Vector3.UnitX * body.Mass, Vector3.Zero);
        float velocity = 1, position = 0;
        foreach (float dt in new[] { Step, Step, 2 * Step, Step / 2, Step / 2, Step })
        {
            velocity *= MathF.Pow(1 - body.LinearDamping, dt);
            position += velocity * dt;
            backend.Step(dt);
            Assert.InRange(MathF.Abs(backend.GetBodyWorldTransform(0).Translation.X - position), 0, 1e-6f);
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.Bullet, 0, 2, true)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, 0, 2, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, 1, 65535, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, 1, 65535, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, 0, 1, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, 0, 1, false)]
    public void GroundHonorsBothSidesOfTheProductCollisionFilter(ProjectPhysicsBackend solver, int group, int mask, bool collides)
    {
        using var backend = ProjectPhysicsRuntime.CreateRigid(solver, new(0, -10, 0), groundY: 0);
        var source = Sphere with { CollisionGroup = group, CollisionMask = (ushort)mask, Position = new(0, 2, 0) };
        var definition = new CharacterPhysicsDefinition([], [source], []);
        backend.Initialize(definition, definition.BodyRestWorldTransforms.ToArray());
        for (int tick = 0; tick < 180; tick++) backend.Step(Step);
        float height = backend.GetBodyWorldTransform(0).Translation.Y;
        if (collides) Assert.InRange(height, .48f, .52f);
        else Assert.True(height < -8, $"Expected the masked body to fall through the ground, y = {height}.");
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(1.5f)]
    public void CapsuleRespondsToAngularImpulseWithTheProductInertia(float cylinderHeight)
    {
        // Measure the through-centre angular impulse on all three axes, independently of contacts and joints.
        var capsule = Sphere with { Shape = PhysicsShapeKind.Capsule, Size = new(.25f, cylinderHeight, 0), Mass = 2 };
        var definition = new CharacterPhysicsDefinition([], [capsule], []);
        foreach (Vector3 axis in new[] { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ })
        {
            Quaternion Orientation(ProjectPhysicsBackend solver)
            {
                using var world = ProjectPhysicsRuntime.CreateRigid(solver, Vector3.Zero, groundY: null);
                world.Initialize(definition, [Matrix4x4.Identity]);
                world.ApplyImpulse(0, Vector3.Zero, .2f * axis);
                world.Step(Step);
                return Quaternion.CreateFromRotationMatrix(world.GetBodyWorldTransform(0));
            }
            var reference = Orientation(ProjectPhysicsBackend.Bullet);
            var actual = Orientation(ProjectPhysicsBackend.BepuMmd);
            var referenceVector = new Vector3(reference.X, reference.Y, reference.Z);
            var actualVector = new Vector3(actual.X, actual.Y, actual.Z);
            Assert.True(Vector3.Dot(referenceVector, axis) > 0);
            Assert.InRange(Vector3.Distance(referenceVector, actualVector) / referenceVector.Length(), 0, .001f);
        }
    }

    [Fact]
    public void UnsupportedJointPreservesTheLiveWorldAndIncrementalSlots()
    {
        using var backend = ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.BepuMmd, Vector3.Zero, groundY: null);
        var bodies = new[] { Sphere, Sphere with { Position = new(3, 0, 0) } };
        var original = new CharacterPhysicsDefinition([], bodies, []);
        var unsupported = new PhysicsJointDefinition("unknown", 0, 1, 6, Vector3.Zero, Vector3.Zero,
            Vector3.Zero, Vector3.Zero, Vector3.Zero, Vector3.Zero, Vector3.Zero, Vector3.Zero);
        var replacement = new CharacterPhysicsDefinition([], bodies, [unsupported]);
        backend.Initialize(original, original.BodyRestWorldTransforms.ToArray());
        backend.ApplyImpulse(0, Vector3.UnitY, Vector3.Zero);
        Assert.Throws<NotSupportedException>(() => backend.Initialize(replacement, replacement.BodyRestWorldTransforms.ToArray()));
        Assert.Throws<NotSupportedException>(() => backend.AddJoint(unsupported, Matrix4x4.Identity, Matrix4x4.Identity));
        backend.Step(Step);
        Assert.InRange(backend.GetBodyWorldTransform(0).M42, Step - 1e-6f, Step + 1e-6f);
        Assert.Equal(0, backend.AddJoint(unsupported with { Type = 1 }, Matrix4x4.Identity, Matrix4x4.Identity));
    }
}
