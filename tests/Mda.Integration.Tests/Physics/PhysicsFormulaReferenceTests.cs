// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Physics;
using Yukiori.Physics.Bepu;
using Yukiori.Physics.Bullet;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class PhysicsFormulaReferenceTests
{
    private const float Step = 1f / 120;
    private const float Radius = .5f;
    private const float Mass = 1f;
    private const float Inertia = .4f * Mass * Radius * Radius;

    [Theory]
    [InlineData(1f / 512)]
    [InlineData(1f / 64)]
    [InlineData(1f / 16)]
    public void BulletRemovesOneFifthOfTheInitialPenetrationOnTheFirstStep(float depth)
    {
        // The two spheres are collinear. The normal row has no angular component, the
        // support is immovable, and gravity, restitution, damping, and friction are zero.
        // This isolates Bullet 2.75's default contact ERP of 0.2.
        using var world = new BulletCharacterPhysicsBackend(Vector3.Zero, groundY: null);
        var support = Sphere(Vector3.Zero, kinematic: true);
        var ball = Sphere(new(0, 2 * Radius - depth, 0));
        Initialize(world, [support, ball]);
        Vector3 start = world.GetBodyWorldTransform(1).Translation;
        world.Step(Step);
        Vector3 delta = world.GetBodyWorldTransform(1).Translation - start;
        Assert.InRange(MathF.Abs(delta.Y - .2f * depth), 0, 2e-6f);
        Assert.InRange(MathF.Abs(delta.X) + MathF.Abs(delta.Z), 0, 2e-6f);
    }

    [Fact]
    public void BulletLetsASeparatedSphereAdvanceBeforeTheFirstOverlap()
    {
        // The gap exceeds this step's travel. A position correction on this step
        // would confound the penetration measurement in the preceding fixture.
        using var world = new BulletCharacterPhysicsBackend(Vector3.Zero, groundY: null);
        var support = Sphere(Vector3.Zero, kinematic: true);
        var ball = Sphere(new(0, 2 * Radius + 1f / 32, 0));
        Initialize(world, [support, ball]);
        float start = world.GetBodyWorldTransform(1).M42;
        world.ApplyImpulse(1, -Vector3.UnitY * Mass, Vector3.Zero);
        world.Step(Step);
        Assert.InRange(MathF.Abs(world.GetBodyWorldTransform(1).M42 - (start - Step)), 0, 2e-6f);
    }

    [Theory]
    [InlineData(-.25f)]
    [InlineData(0f)]
    [InlineData(.25f)]
    public void BulletLinearLimitUsesTheAnchorOnBodyBForTheTorqueOnBodyA(float horizontalOffset)
    {
        // Only local Y is constrained. Both authored anchors coincide with their respective
        // body origins. Move the kinematic B away from its authored position after computing
        // the joint frames, so A's own anchor would give a zero angular Jacobian.
        const float verticalError = 1f / 32;
        var bodyA = Sphere(Vector3.Zero, mask: 0);
        var bodyB = Sphere(Vector3.Zero, kinematic: true, mask: 0);
        var joint = new PhysicsJointDefinition("Y lock", 0, 1, 1, Vector3.Zero, Vector3.Zero,
            new(1, 0, 1), new(-1, 0, -1), Vector3.One, -Vector3.One, Vector3.Zero, Vector3.Zero);
        var definition = new CharacterPhysicsDefinition([], [bodyA, bodyB], [joint]);
        Matrix4x4[] poses = definition.BodyRestWorldTransforms.ToArray();
        poses[1].Translation = new(horizontalOffset, verticalError, 0);

        using var world = new BulletCharacterPhysicsBackend(Vector3.Zero, groundY: null);
        world.Initialize(definition, poses);
        world.Step(Step);

        // v_target = ERP * error / dt, J_angular = (B anchor - A origin) × unitY.
        // One active row gives a closed-form impulse without a multirow iteration oracle.
        float inverseEffectiveMass = 1f / Mass + horizontalOffset * horizontalOffset / Inertia;
        float impulse = (.5f * verticalError / Step) / inverseEffectiveMass;
        float expectedY = Step * impulse / Mass;
        float expectedAngle = Step * horizontalOffset * impulse / Inertia;
        Matrix4x4 pose = world.GetBodyWorldTransform(0);
        float measuredAngle = MathF.Atan2(pose.M12, pose.M11);
        Assert.InRange(MathF.Abs(pose.M42 - expectedY), 0, 2e-6f);
        Assert.InRange(MathF.Abs(measuredAngle - expectedAngle), 0, 2e-5f);
    }

    [Fact]
    public void BulletSinglePointFrictionDoesNotBrakeSpinAroundTheContactNormal()
    {
        const float omega = 6f;
        const int steps = 240;
        var rough = TraceSpin(bullet: true, friction: .8f, resting: true, omega, steps);
        var smooth = TraceSpin(bullet: true, friction: 0, resting: true, omega, steps);
        Assert.InRange(MathF.Abs(rough.Angle - omega * steps * Step), 0, .001f);
        Assert.InRange(MathF.Abs(rough.Angle - smooth.Angle), 0, .001f);
        Assert.InRange(MathF.Abs(rough.EndPosition.Y - Radius), 0, .01f);
        Assert.InRange(new Vector2(rough.EndPosition.X, rough.EndPosition.Z).Length(), 0, .001f);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFreeSphereRetainsItsUndampedNormalAxisSpin(bool bullet)
    {
        const float omega = 6f;
        const int steps = 240;
        var result = TraceSpin(bullet, friction: .8f, resting: false, omega, steps);
        Assert.InRange(MathF.Abs(result.Angle - omega * steps * Step), 0, .001f);
        Assert.InRange(Vector3.Distance(result.EndPosition, new Vector3(0, 2, 0)), 0, 2e-6f);
    }

    private static (float Angle, Vector3 EndPosition) TraceSpin(bool bullet, float friction, bool resting, float omega, int steps)
    {
        Vector3 gravity = resting ? new(0, -9.8f, 0) : Vector3.Zero;
        using ICharacterPhysicsMutableBackend world = bullet
            ? new BulletCharacterPhysicsBackend(gravity, groundY: null)
            : new MmdBepuPhysicsBackend(gravity, groundY: null);
        var floor = Sphere(new(0, -.25f, 0), kinematic: true) with
        {
            Shape = PhysicsShapeKind.Box, Size = new(4, .25f, 4), Friction = friction
        };
        var ball = Sphere(new(0, resting ? Radius - 1f / 512 : 2f, 0)) with { Friction = friction };
        Initialize(world, [floor, ball]);
        world.ApplyImpulse(1, Vector3.Zero, Vector3.UnitY * (Inertia * omega));
        float previousYaw = 0;
        double angle = 0;
        Matrix4x4 pose = default;
        for (int i = 0; i < steps; i++)
        {
            world.Step(Step);
            pose = world.GetBodyWorldTransform(1);
            float yaw = MathF.Atan2(pose.M31, pose.M11);
            angle += Math.IEEERemainder((double)yaw - previousYaw, 2 * Math.PI);
            previousYaw = yaw;
        }
        return ((float)angle, pose.Translation);
    }

    private static PhysicsBodyDefinition Sphere(Vector3 center, bool kinematic = false, ushort mask = ushort.MaxValue) =>
        new("generated sphere", -1, PhysicsShapeKind.Sphere, new Vector3(Radius), center, Vector3.Zero,
            kinematic ? 0 : Mass, 0, 0, 0, 0, 0, mask, kinematic ? PhysicsBodyMode.Kinematic : PhysicsBodyMode.Dynamic);

    private static void Initialize(ICharacterPhysicsMutableBackend world, PhysicsBodyDefinition[] bodies)
    {
        var definition = new CharacterPhysicsDefinition([], bodies, []);
        world.Initialize(definition, definition.BodyRestWorldTransforms.ToArray());
    }
}
