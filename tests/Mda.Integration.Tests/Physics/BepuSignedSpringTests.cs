// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Yukiori.Physics;
using Yukiori.Physics.Bepu;
using Yukiori.Physics.Bullet;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class BepuSignedSpringTests
{
    private const float Dt = 1f / 120;
    private const float Mass = 1f, Radius = .5f, Inertia = .4f * Mass * Radius * Radius;
    private static readonly PhysicsJointDefinition Free = new("spring", 0, 1, 0, Vector3.Zero, Vector3.Zero,
        Vector3.One, -Vector3.One, Vector3.One, -Vector3.One, Vector3.Zero, Vector3.Zero);

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void NegativeSingleSlotProducesTheSignedBulletImpulse(bool bullet, bool angular)
    {
        foreach (var (step, stiffness) in new[] { (Dt, -16f), (1f / 4096, -4096f) })
        foreach (float displacement in new[] { -.125f, .125f })
        {
            var joint = angular ? Free with { AngularSpring = new(0, 0, stiffness) }
                                : Free with { LinearSpring = new(stiffness, 0, 0) };
            using var world = Create(bullet, joint, angular ? Vector3.Zero : new(displacement, 0, 0),
                angular ? displacement : 0);
            var before = world.GetBodyWorldTransform(1);
            world.Step(step);
            var after = world.GetBodyWorldTransform(1);

            // Bullet 2.75 caps the motor impulse at |k*q|*dt. With stationary concentric
            // spheres and a free axis the motor reaches this cap on the first step.
            float delta = angular ? Angle(after) - Angle(before) : after.M41 - before.M41;
            float expectedImpulse = -stiffness * displacement * step;
            float measuredImpulse = delta * (angular ? Inertia : Mass) / step;
            Near(expectedImpulse, measuredImpulse, Math.Abs(expectedImpulse) * .002f);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void SignedMotorBrakesMotionFasterThanItsVelocityTarget(bool bullet, bool angular)
    {
        const float stiffness = -1f, offset = .125f, outgoingSpeed = 2f;
        var joint = angular ? Free with { AngularSpring = new(0, 0, stiffness) }
                            : Free with { LinearSpring = new(stiffness, 0, 0) };
        using var world = Create(bullet, joint, angular ? Vector3.Zero : new(offset, 0, 0), angular ? offset : 0);
        world.ApplyImpulse(1, angular ? Vector3.Zero : Vector3.UnitX * (Mass * outgoingSpeed),
            angular ? Vector3.UnitZ * (Inertia * outgoingSpeed) : Vector3.Zero);
        world.Step(Dt);
        var after = world.GetBodyWorldTransform(1);

        // The target speed is |k*q|/(10*dt) = 1.5. The body is moving outwards at 2,
        // so the powered row must brake by |k*q|*dt even with negative stiffness.
        float measured = ((angular ? Angle(after) : after.M41) - offset) / Dt;
        float expected = outgoingSpeed - Math.Abs(stiffness * offset) * Dt / (angular ? Inertia : Mass);
        Near(expected, measured, 1e-5f);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PositiveAndNegativeSlotsShareOneSixDofJoint(bool bullet)
    {
        const float x = .125f, y = -.1875f, zAngle = .125f;
        var joint = Free with { LinearSpring = new(-16, 12, 0), AngularSpring = new(0, 0, 8) };
        using var world = Create(bullet, joint, new(x, y, 0), zAngle);
        world.Step(Dt);
        var actual = world.GetBodyWorldTransform(1);
        Near(x + 16 * x * Dt * Dt / Mass, actual.M41, 2e-6f);
        Near(y - 12 * y * Dt * Dt / Mass, actual.M42, 2e-6f);
        Near(zAngle - 8 * zAngle * Dt * Dt / Inertia, Angle(actual), 2e-6f);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MixedSpringsReachTheirStopsAndRemainBoundedFor3600Steps(bool bullet)
    {
        var joint = Free with
        {
            LinearLower = new(-.35f, -.3f, 0), LinearUpper = new(.35f, .3f, 0),
            AngularLower = new(0, 0, -.3f), AngularUpper = new(0, 0, .3f),
            LinearSpring = new(-4, 9, 0), AngularSpring = new(0, 0, -.4f)
        };
        using var world = Create(bullet, joint, new(.12f, -.16f, 0), .13f);
        float peakX = 0, peakAngle = 0, closestY = float.MaxValue;
        for (int i = 0; i < 3600; ++i)
        {
            world.Step(Dt);
            var p = world.GetBodyWorldTransform(1);
            float angle = Angle(p);
            Assert.InRange(p.M41, -.37f, .37f);
            Assert.InRange(p.M42, -.31f, .31f);
            Assert.InRange(angle, -.32f, .32f);
            Assert.InRange(Math.Abs(p.M43), 0, 1e-5f);
            Assert.InRange(p.GetDeterminant(), .9999f, 1.0001f);
            peakX = Math.Max(peakX, p.M41);
            peakAngle = Math.Max(peakAngle, angle);
            closestY = Math.Min(closestY, Math.Abs(p.M42));
        }
        Assert.InRange(peakX, .33f, .37f);
        Assert.InRange(peakAngle, .28f, .32f);
        Assert.InRange(closestY, 0, .02f);
    }

    [Theory]
    [InlineData(true, -1f)]
    [InlineData(false, -1f)]
    [InlineData(true, 1f)]
    [InlineData(false, 1f)]
    public void ViolatedLinearAndAngularStopsRecoverEvenWithOutwardSprings(bool bullet, float sign)
    {
        var joint = Free with
        {
            LinearLower = new(-.25f, 0, 0), LinearUpper = new(.25f, 0, 0),
            AngularLower = new(0, 0, -.25f), AngularUpper = new(0, 0, .25f)
        };
        using var springs = Create(bullet, joint with { LinearSpring = new(-12, 0, 0), AngularSpring = new(0, 0, -1) },
            new(sign * .4f, 0, 0), sign * .4f);
        // Beyond a stop Bullet replaces the spring motor with the ordinary native limit row.
        using var limitOnly = Create(true, joint, new(sign * .4f, 0, 0), sign * .4f);
        springs.Step(Dt);
        limitOnly.Step(Dt);
        var first = springs.GetBodyWorldTransform(1);
        var control = limitOnly.GetBodyWorldTransform(1);
        Assert.InRange(sign * first.M41, .24f, .399f);
        Assert.InRange(sign * Angle(first), .24f, .399f);
        Near(control.M41, first.M41, 2e-6f);
        Near(Angle(control), Angle(first), 2e-6f);
        for (int i = 1; i < 240; ++i) springs.Step(Dt);
        var recovered = springs.GetBodyWorldTransform(1);
        Assert.InRange(recovered.M41, -.251f, .251f);
        Assert.InRange(Angle(recovered), -.251f, .251f);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ZeroPurePositiveAndFixedChannelsKeepTheirDistinctResponses(bool bullet)
    {
        const float start = .2f;
        using var idle = Create(bullet, Free, new(start, 0, 0), start);
        using var positive = Create(bullet, Free with { LinearSpring = new(8, 0, 0), AngularSpring = new(0, 0, 1) },
            new(start, 0, 0), start);
        var fixedAxes = Free with { LinearLower = Vector3.Zero, LinearUpper = Vector3.Zero,
            AngularLower = Vector3.Zero, AngularUpper = Vector3.Zero };
        using var locked = Create(bullet, fixedAxes, new(start, 0, 0), start);
        using var signedLocked = Create(bullet, fixedAxes with { LinearSpring = new(-8, 0, 0), AngularSpring = new(0, 0, -1) },
            new(start, 0, 0), start);
        for (int i = 0; i < 12; i++)
        {
            idle.Step(Dt);
            positive.Step(Dt);
            locked.Step(Dt);
            signedLocked.Step(Dt);
            var a = locked.GetBodyWorldTransform(1);
            var b = signedLocked.GetBodyWorldTransform(1);
            Near(a.M41, b.M41, 2e-6f);
            Near(Angle(a), Angle(b), 2e-6f);
        }
        Near(start, idle.GetBodyWorldTransform(1).M41, 2e-6f);
        Near(start, Angle(idle.GetBodyWorldTransform(1)), 2e-6f);
        Assert.InRange(positive.GetBodyWorldTransform(1).M41, 0, start - .001f);
        Assert.InRange(Angle(positive.GetBodyWorldTransform(1)), 0, start - .001f);
        Assert.InRange(Math.Abs(locked.GetBodyWorldTransform(1).M41), 0, .08f);
        Assert.InRange(Math.Abs(Angle(locked.GetBodyWorldTransform(1))), 0, .08f);
    }

    [Theory]
    [InlineData(1f, -1f)]
    [InlineData(-1e15f, 1e15f)]
    public void ExtremeNegativeLinearSpringKeepsBothBodyTransformsFinite(float lower, float upper)
    {
        const float initialSpeed = .25f;
        var joint = Free with { LinearLower = new(lower, 1, 1), LinearUpper = new(upper, -1, -1),
            LinearSpring = new(-1e30f, 0, 0) };
        using var world = Create(false, joint, Vector3.Zero, 0);
        world.ApplyImpulse(1, Vector3.UnitX * (Mass * initialSpeed), Vector3.Zero);
        for (int step = 1; step <= 3600; step++)
        {
            world.Step(Dt);
            for (int body = 0; body < 2; body++)
            {
                var pose = world.GetBodyWorldTransform(body);
                foreach (float component in MemoryMarshal.Cast<Matrix4x4, float>(new ReadOnlySpan<Matrix4x4>(in pose)))
                    if (!float.IsFinite(component)) Assert.Fail($"Nonfinite transform at step {step}, body {body}.");
            }
            // At step one the spring has zero displacement. At step two it must accelerate
            // the dynamic sphere beyond the distance explained by its initial impulse alone.
            if (step == 2)
                Assert.True(world.GetBodyWorldTransform(1).M41 > 2 * initialSpeed * Dt);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void FinitePositiveSpringFollowsTheBulletMotorForEightSteps(bool bullet, bool angular)
    {
        const float stiffness = 12f, start = .125f;
        var joint = angular
            ? Free with { AngularLower = new(0, 1, -.5f), AngularUpper = new(0, -1, .5f), AngularSpring = new(0, 0, stiffness) }
            : Free with { LinearLower = new(-.5f, 0, 1), LinearUpper = new(.5f, 0, -1), LinearSpring = new(stiffness, 0, 0) };
        var lockedNegative = angular ? joint with { AngularSpring = new(-3, 0, stiffness) }
                                     : joint with { LinearSpring = new(stiffness, -3, 0) };
        var translation = angular ? Vector3.Zero : new Vector3(start, 0, 0);
        float angle = angular ? start : 0;
        using var positive = Create(bullet, joint, translation, angle);
        using var withLockedNegative = Create(bullet, lockedNegative, translation, angle);

        // At these eight steps the centered sphere remains inside both stops, and the
        // target speed exceeds its current speed. The impulse cap is k*q*dt at each step.
        float position = start, velocity = 0;
        for (int step = 0; step < 8; step++)
        {
            velocity -= stiffness * position * Dt / (angular ? Inertia : Mass);
            position += velocity * Dt;
            positive.Step(Dt);
            withLockedNegative.Step(Dt);
            var a = positive.GetBodyWorldTransform(1);
            var b = withLockedNegative.GetBodyWorldTransform(1);
            Near(position, angular ? Angle(a) : a.M41, 2e-6f);
            Near(position, angular ? Angle(b) : b.M41, 2e-6f);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void LockedNegativeSlotPreservesTheFreePositiveSlotsTrajectory(bool bullet, bool angular)
    {
        var joint = angular
            ? Free with { AngularLower = new(0, 1, 1), AngularUpper = new(0, -1, -1), AngularSpring = new(0, 0, 4) }
            : Free with { LinearLower = new(1, 0, 1), LinearUpper = new(-1, 0, -1), LinearSpring = new(4, 0, 0) };
        var lockedNegative = angular ? joint with { AngularSpring = new(-3, 0, 4) }
                                     : joint with { LinearSpring = new(4, -3, 0) };
        const float start = .25f;
        var translation = angular ? Vector3.Zero : new Vector3(start, 0, 0);
        float angle = angular ? start : 0;
        using var original = Create(bullet, joint, translation, angle);
        using var signed = Create(bullet, lockedNegative, translation, angle);
        for (int i = 0; i < 30; i++)
        {
            original.Step(Dt);
            signed.Step(Dt);
            var a = original.GetBodyWorldTransform(1);
            var b = signed.GetBodyWorldTransform(1);
            Near(angular ? Angle(a) : a.M41, angular ? Angle(b) : b.M41, 2e-6f);
        }
        var last = signed.GetBodyWorldTransform(1);
        Assert.True((angular ? Angle(last) : last.M41) < start - .01f);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FullCirclePositiveSpringRetainsTheFreeAngularTrajectory(bool bullet)
    {
        var free = Free with { AngularSpring = new(0, 0, 2) };
        var fullCircle = free with { AngularLower = new(1, 1, -MathF.PI), AngularUpper = new(-1, -1, MathF.PI) };
        using var a = Create(bullet, free, Vector3.Zero, .2f);
        using var b = Create(bullet, fullCircle, Vector3.Zero, .2f);
        for (int step = 0; step < 30; step++)
        {
            a.Step(Dt);
            b.Step(Dt);
            Near(Angle(a.GetBodyWorldTransform(1)), Angle(b.GetBodyWorldTransform(1)), 2e-6f);
        }
        Assert.True(Angle(b.GetBodyWorldTransform(1)) < .18f);
    }

    [Fact]
    public void EulerLimitsFollowBulletBoundaryWrappingAtMinusThreeRadians()
    {
        var joint = Free with { Type = 1, AngularLower = new(2.7f, 0, 0), AngularUpper = new(3.0f, 0, 0) };
        static float XAngle(Matrix4x4 pose) => MathF.Atan2(-pose.M23, pose.M33);
        float StepWithX(bool bullet, float rx)
        {
            using var world = bullet ? new BulletCharacterPhysicsBackend(Vector3.Zero, groundY: null)
                                     : (ICharacterPhysicsMutableBackend)new MmdBepuPhysicsBackend(Vector3.Zero, groundY: null);
            world.Initialize(new([], [], []), []);
            var body = new PhysicsBodyDefinition("sphere", -1, PhysicsShapeKind.Sphere, new(Radius), Vector3.Zero,
                Vector3.Zero, Mass, 0, 0, 0, 0, 0, 0, PhysicsBodyMode.Dynamic);
            world.AddBody(body with { Mode = PhysicsBodyMode.Kinematic }, Matrix4x4.Identity);
            world.AddBody(body, Matrix4x4.CreateRotationX(-rx));
            world.AddJoint(joint, Matrix4x4.Identity, Matrix4x4.Identity);
            world.Step(Dt);
            return XAngle(world.GetBodyWorldTransform(1));
        }
        float expectedOut = StepWithX(true, -3f);
        float actualOut = StepWithX(false, -3f);
        Assert.InRange(expectedOut, -2.9f, 2.7f);
        Assert.InRange(actualOut, -2.9f, 2.7f);
        float inRange = StepWithX(false, 2.85f);
        Near(2.85f, inRange, 1e-6f);
    }

    [Fact]
    public void TinySubstepWithWeakPositiveAngularSpringRemainsFinite()
    {
        var joint = Free with { Type = 1, AngularSpring = new(0, 0, 1e-6f) };
        using var world = Create(false, joint, Vector3.Zero, .2f);
        for (int step = 0; step < 3; step++)
        {
            world.Step(1.2e-38f);
            for (int body = 0; body < 2; body++)
            {
                var pose = world.GetBodyWorldTransform(body);
                foreach (float component in MemoryMarshal.Cast<Matrix4x4, float>(new ReadOnlySpan<Matrix4x4>(in pose)))
                    Assert.True(float.IsFinite(component), $"Non-finite transform at step {step}, body {body}.");
            }
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => world.Step(1e-40f));
    }

    [Fact]
    public void SignedSpringNearPitchPoleUsesAtan2ConsistencyWithLimits()
    {
        const float yAngle = MathF.PI / 2f - .00010f;
        float StepWithY(float stiffness)
        {
            var joint = Free with
            {
                AngularLower = new(1, MathF.PI / 2f - .00015f, 1),
                AngularUpper = new(-1, MathF.PI / 2f - .00005f, -1),
                AngularSpring = new(0, stiffness, 0)
            };
            using var world = new MmdBepuPhysicsBackend(Vector3.Zero, groundY: null);
            world.Initialize(new([], [], []), []);
            var body = new PhysicsBodyDefinition("sphere", -1, PhysicsShapeKind.Sphere, new(Radius), Vector3.Zero,
                Vector3.Zero, Mass, 0, 0, 0, 0, 0, 0, PhysicsBodyMode.Dynamic);
            world.AddBody(body with { Mode = PhysicsBodyMode.Kinematic }, Matrix4x4.Identity);
            world.AddBody(body, Matrix4x4.CreateRotationY(-yAngle));
            world.AddJoint(joint, Matrix4x4.Identity, Matrix4x4.Identity);
            world.Step(Dt);
            var pose = world.GetBodyWorldTransform(1);
            return MathF.Atan2(pose.M13, MathF.Sqrt(pose.M11 * pose.M11 + pose.M12 * pose.M12));
        }
        float outward = StepWithY(-.05f);
        float inward = StepWithY(.05f);
        Assert.True(outward > yAngle, $"Expected negative spring inside limits to push outward from {yAngle}, got {outward}.");
        Assert.True(inward < yAngle, $"Expected positive spring inside limits to pull inward from {yAngle}, got {inward}.");
    }

    private static ICharacterPhysicsMutableBackend Create(bool bullet, PhysicsJointDefinition joint, Vector3 translation, float angle)
    {
        ICharacterPhysicsMutableBackend world = bullet ? new BulletCharacterPhysicsBackend(Vector3.Zero, groundY: null)
                                                     : new MmdBepuPhysicsBackend(Vector3.Zero, groundY: null);
        world.Initialize(new([], [], []), []);
        var body = new PhysicsBodyDefinition("sphere", -1, PhysicsShapeKind.Sphere, new(Radius), Vector3.Zero,
            Vector3.Zero, Mass, 0, 0, 0, 0, 0, 0, PhysicsBodyMode.Dynamic);
        world.AddBody(body with { Mode = PhysicsBodyMode.Kinematic }, Matrix4x4.Identity);
        world.AddBody(body, Matrix4x4.CreateRotationZ(angle) * Matrix4x4.CreateTranslation(translation));
        world.AddJoint(joint, Matrix4x4.Identity, Matrix4x4.Identity);
        return world;
    }

    private static float Angle(Matrix4x4 pose) => MathF.Atan2(pose.M12, pose.M11);
    private static void Near(float expected, float actual, float tolerance) =>
        Assert.InRange(Math.Abs(expected - actual), 0, tolerance);
}
