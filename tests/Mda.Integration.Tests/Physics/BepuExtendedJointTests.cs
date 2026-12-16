// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Runtime.InteropServices;
using Yukiori.Application;
using Yukiori.Physics;
using Yukiori.Physics.Runtime;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class BepuExtendedJointTests
{
    private const float Dt = 1f / 120;
    private static readonly PhysicsBodyDefinition Body = new("sphere", -1, PhysicsShapeKind.Sphere, new(.5f),
        Vector3.Zero, Vector3.Zero, 1, 0, 0, 0, 0, 0, 0, PhysicsBodyMode.Dynamic);

    [Theory]
    [InlineData(ProjectPhysicsBackend.Bullet)]
    [InlineData(ProjectPhysicsBackend.BepuMmd)]
    public void PointToPointUsesOnlyBothLocalPivotsAndLeavesEveryRotationFree(ProjectPhysicsBackend backend)
    {
        var frameA = Matrix4x4.CreateRotationZ(.7f) * Matrix4x4.CreateTranslation(1, 2, 3);
        var frameB = Matrix4x4.CreateRotationY(.4f);
        var start = Matrix4x4.CreateTranslation(1.1f, 1.8f, 3.3f);
        var joint = Joint(2) with { AngularLower = new(.7f), AngularUpper = new(.7f), AngularSpring = new(5) };
        using var world = Create(backend, joint, start, frameA, frameB);
        Vector3 axis = Vector3.Normalize(new Vector3(1, -2, 3));
        world.ApplyImpulse(1, Vector3.Zero, .1f * axis);
        world.Step(Dt);
        var result = world.GetBodyWorldTransform(1);
        // Bullet's positional ERP resolves one fifth of the vector from pivot B to pivot A.
        AssertNear(Vector3.Lerp(start.Translation, frameA.Translation, .2f), result.Translation, 2e-6f);
        var rotation = Quaternion.CreateFromRotationMatrix(result);
        AssertNear(axis * MathF.Sin(Dt / 2), new(rotation.X, rotation.Y, rotation.Z), 2e-6f);
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.Bullet, 60)]
    [InlineData(ProjectPhysicsBackend.Bullet, 120)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, 60)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, 120)]
    public void SliderUsesIndependentSignedMotorVelocitiesAndFpsScaledImpulseCaps(ProjectPhysicsBackend backend, int frequency)
    {
        float dt = 1f / frequency;
        const float cap = .0002f;
        var joint = Joint(4) with { LinearSpring = new(1, 9, cap), AngularSpring = new(1, 9, cap) };
        var frame = Matrix4x4.CreateRotationZ(.7f);
        using var world = Create(backend, joint, Matrix4x4.Identity, frame, frame);
        world.Step(dt);
        var pose = world.GetBodyWorldTransform(1);
        var axis = Vector3.TransformNormal(Vector3.UnitX, frame);
        AssertNear(axis * cap, pose.Translation, 5e-7f);
        var rotation = Quaternion.CreateFromRotationMatrix(pose);
        // I = 2/5*m*r^2 = 0.1. Slider angular motor targets A minus B, opposite its linear motor.
        AssertNear(-axis * MathF.Sin(10 * cap / 2), new(rotation.X, rotation.Y, rotation.Z), 5e-7f);
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.Bullet, 60)]
    [InlineData(ProjectPhysicsBackend.Bullet, 120)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, 60)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, 120)]
    public void HingeUsesFrameZAndAnImpulseCapPerStep(ProjectPhysicsBackend backend, int frequency)
    {
        float dt = 1f / frequency;
        var joint = Joint(5) with { AngularSpring = new(1, 3, .012f) };
        var frame = Matrix4x4.CreateRotationX(.62f);
        using var world = Create(backend, joint, Matrix4x4.Identity, frame, frame);
        world.Step(dt);
        var pose = world.GetBodyWorldTransform(1);
        var axis = Vector3.TransformNormal(Vector3.UnitZ, frame);
        var rotation = Quaternion.CreateFromRotationMatrix(pose);
        AssertNear(axis * MathF.Sin(.12f * dt / 2), new(rotation.X, rotation.Y, rotation.Z), 5e-7f);
        AssertNear(Vector3.Zero, pose.Translation, 5e-7f);
    }

    [Theory]
    [InlineData(3, .55f, .37f, .81f)] // Compound elliptical swing and twist, non-unit softness/bias/relaxation.
    [InlineData(3, .75f, 0f, 0f)]     // Pure twist.
    [InlineData(3, 0f, .82f, 0f)]     // Short semiaxis.
    [InlineData(3, 0f, 0f, 1.03f)]    // Long semiaxis.
    [InlineData(4, .71f, 0f, 0f)]     // Independent linear and angular slider limits.
    [InlineData(5, 0f, 0f, -.72f)]    // Signed asymmetric hinge limit.
    public void DisplacedStopsMatchNativeVelocityResponse(byte type, float rx, float ry, float rz)
    {
        var initial = Matrix4x4.CreateRotationX(rx) * Matrix4x4.CreateRotationY(ry) * Matrix4x4.CreateRotationZ(rz);
        var joint = Joint(type) with
        {
            LinearLower = new(-.4f, 0, 0), LinearUpper = new(.2f, 0, 0),
            AngularLower = type == 3 ? new(.30f, .41f, .80f) : new(-.24f, 1, 1),
            AngularUpper = new(.35f, -1, -1),
            LinearSpring = type == 4 ? Vector3.Zero : new(.82f, .31f, .91f)
        };
        if (type == 4) initial.Translation = new(.43f, .04f, -.02f);
        var reference = OneStep(ProjectPhysicsBackend.Bullet, joint, initial);
        var actual = OneStep(ProjectPhysicsBackend.BepuMmd, joint, initial);
        Assert.True(RotationDifference(initial, reference) > .001f);
        AssertNear(reference.Translation, actual.Translation, 1e-5f);
        Assert.InRange(RotationDifference(reference, actual), 0, .001f);
    }

    [Theory]
    [InlineData(0f, 0f)] // Both spans below fix threshold.
    [InlineData(.4f, 0f)]
    [InlineData(0f, .4f)]
    public void ConeFixThresholdBranchesMatchNative(float swingY, float swingZ)
    {
        var joint = Joint(3) with
        {
            LinearUpper = new(.1f, 0, 0), AngularLower = new(-1, swingY, swingZ),
            LinearSpring = new(.8f, .24f, .5f)
        };
        var initial = Matrix4x4.CreateRotationY(.16f) * Matrix4x4.CreateRotationZ(.23f);
        var native = OneStep(ProjectPhysicsBackend.Bullet, joint, initial);
        var candidate = OneStep(ProjectPhysicsBackend.BepuMmd, joint, initial);
        Assert.True(RotationDifference(initial, native) > .001f);
        Assert.InRange(RotationDifference(native, candidate), 0, .001f);
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.Bullet)]
    [InlineData(ProjectPhysicsBackend.BepuMmd)]
    public void ConeTargetCapAndDampingStayInactiveInTheProductSolver(ProjectPhysicsBackend backend)
    {
        var cone = Joint(3) with { AngularLower = new(1), LinearUpper = new(.1f, 0, 1), LinearSpring = Vector3.One };
        var configured = cone with { LinearLower = new(.7f, 0, 0), AngularSpring = new(.3f, -.41f, .2f) };
        var initial = Matrix4x4.CreateRotationX(.2f);
        Matrix4x4 Run(PhysicsJointDefinition definition)
        {
            using var world = Create(backend, definition, initial);
            world.ApplyImpulse(1, Vector3.Zero, new(.02f, 0, 0));
            for (int i = 0; i < 10; i++) world.Step(Dt);
            return world.GetBodyWorldTransform(1);
        }
        var result = Run(configured);
        Assert.True(RotationDifference(initial, result) > .01f);
        Assert.InRange(RotationDifference(Run(cone), result), 0, 2e-6f);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    public void DisabledMotorsAndWrappedFreeLimitsLeaveAxialMotionFree(byte type)
    {
        var joint = Joint(type) with { AngularLower = new(2.9f), AngularUpper = new(3.5f), AngularSpring = new(0, -24, 5) };
        var axis = type == 4 ? Vector3.UnitX : Vector3.UnitZ;
        foreach (var backend in new[] { ProjectPhysicsBackend.Bullet, ProjectPhysicsBackend.BepuMmd })
        {
            using var world = Create(backend, joint, Matrix4x4.Identity);
            world.ApplyImpulse(1, new(.1f, .4f, 0), .1f * axis);
            world.Step(Dt);
            var pose = world.GetBodyWorldTransform(1);
            AssertNear(type == 4 ? new(.1f * Dt, 0, 0) : Vector3.Zero, pose.Translation, 1e-6f);
            var rotation = Quaternion.CreateFromRotationMatrix(pose);
            AssertNear(axis * MathF.Sin(Dt / 2), new(rotation.X, rotation.Y, rotation.Z), 1e-6f);
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void InitializedConstraintRebuildsAfterFreezeAndReleasesAfterRemoval(byte type)
    {
        var joint = Joint(type) with { AngularLower = Vector3.One, LinearSpring = type == 3 ? Vector3.One : Vector3.Zero };
        var definition = new CharacterPhysicsDefinition([], [Body with { Mode = PhysicsBodyMode.Kinematic }, Body], [joint]);
        using var world = ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.BepuMmd, Vector3.Zero, groundY: null);
        world.Initialize(definition, definition.BodyRestWorldTransforms.ToArray());
        world.SetBodyKinematic(1, true);
        world.ResetBody(1, Matrix4x4.Identity);
        world.SetBodyKinematic(1, false);
        world.ApplyImpulse(1, Vector3.UnitY, Vector3.Zero);
        world.Step(Dt);
        AssertNear(Vector3.Zero, world.GetBodyWorldTransform(1).Translation, 1e-6f);
        world.RemoveJoint(0);
        world.ApplyImpulse(1, Vector3.UnitY, Vector3.Zero);
        world.Step(Dt);
        AssertNear(Dt * Vector3.UnitY, world.GetBodyWorldTransform(1).Translation, 1e-6f);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    public void NegativePoweredMotorCapsAreReportedAndProduceNoImpulse(byte type)
    {
        var joint = Joint(type) with { LinearSpring = new(1, 4, -1), AngularSpring = new(1, 3, -1) };
        using var world = Create(ProjectPhysicsBackend.BepuMmd, joint, Matrix4x4.Identity);
        Assert.Contains(world.Diagnostics, text => text.Contains("Negative impulse caps", StringComparison.Ordinal));
        world.Step(Dt);
        AssertNear(Vector3.Zero, world.GetBodyWorldTransform(1).Translation, 1e-7f);
        Assert.InRange(RotationDifference(Matrix4x4.Identity, world.GetBodyWorldTransform(1)), 0, 1e-7f);
    }

    [Theory]
    [InlineData(-1f)]
    [InlineData(1f)]
    public void HingeRelaxationReflectsIncomingVelocityAtEitherActiveStop(float sign)
    {
        var joint = Joint(5) with { AngularLower = new(-.15f), AngularUpper = new(.15f), LinearSpring = new(.17f, .5f, .8f) };
        // The initial angle is already outside the stop, making the incoming velocity visible to this substep's RHS.
        var start = Matrix4x4.CreateRotationZ(sign * .16f);
        foreach (var backend in new[] { ProjectPhysicsBackend.Bullet, ProjectPhysicsBackend.BepuMmd })
        {
            using var world = Create(backend, joint, start);
            world.ApplyImpulse(1, Vector3.Zero, .4f * sign * Vector3.UnitZ);
            world.Step(Dt);
            var pose = world.GetBodyWorldTransform(1);
            float angle = MathF.Atan2(pose.M12, pose.M11);
            // I=0.1 gives 4 rad/s incoming. Bias times relaxation produces 1.6 rad/s reflected.
            Assert.InRange(Math.Abs(angle - sign * (.16f - 1.6f * Dt)), 0, 5e-6f);
        }
    }

    [Theory]
    [InlineData(-1f, false)]
    [InlineData(1f, false)]
    [InlineData(-1f, true)]
    [InlineData(1f, true)]
    public void HingeImpactUsesIncomingVelocityBeforeAnAdjacentMotorSolves(float sign, bool reverse)
    {
        foreach (var backend in new[] { ProjectPhysicsBackend.Bullet, ProjectPhysicsBackend.BepuMmd })
        {
            using var world = ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, groundY: null);
            world.Initialize(new([], [], []), []);
            var fixedBody = Body with { Mode = PhysicsBodyMode.Kinematic };
            world.AddBody(fixedBody, Matrix4x4.Identity);
            world.AddBody(Body, Matrix4x4.CreateRotationZ(sign * .16f));
            world.AddBody(fixedBody, Matrix4x4.Identity);
            var brake = Joint(5) with { AngularSpring = new(1, 0, .05f) };
            var stop = Joint(5) with { BodyA = 2, AngularLower = new(-.15f), AngularUpper = new(.15f),
                LinearSpring = new(.17f, .5f, .8f) };
            world.AddJoint(reverse ? stop : brake, Matrix4x4.Identity, Matrix4x4.Identity);
            world.AddJoint(reverse ? brake : stop, Matrix4x4.Identity, Matrix4x4.Identity);
            world.ApplyImpulse(1, Vector3.Zero, .4f * sign * Vector3.UnitZ);
            world.Step(Dt);
            var pose = world.GetBodyWorldTransform(1);
            Assert.InRange(Math.Abs(MathF.Atan2(pose.M12, pose.M11) - sign * (.16f - 1.6f * Dt)), 0, 5e-6f);
        }
    }

    [Theory]
    [InlineData(.2f, .3f, .3f, .4f, .5f, .6f)]    // Normal elliptical swing + twist.
    [InlineData(.2f, .01f, .5f, .2f, .3f, .4f)]   // One small span.
    [InlineData(.2f, .01f, .01f, 0f, .2f, .2f)]   // Two small spans.
    public void ConeWithOverflowingRelaxationKeepsAllBodyTransformsFinite(float twistSpan, float swingY, float swingZ,
        float rx, float ry, float rz)
    {
        var joint = Joint(3) with
        {
            LinearUpper = new(.05f, 0, 0),
            AngularLower = new(twistSpan, swingY, swingZ),
            LinearSpring = new(.8f, .5f, 1e20f)
        };
        var initial = Matrix4x4.CreateRotationX(rx) * Matrix4x4.CreateRotationY(ry) * Matrix4x4.CreateRotationZ(rz);
        using var world = Create(ProjectPhysicsBackend.BepuMmd, joint, initial);
        for (int step = 0; step < 5; step++)
        {
            world.Step(Dt);
            for (int body = 0; body < 2; body++)
            {
                var pose = world.GetBodyWorldTransform(body);
                foreach (float component in MemoryMarshal.Cast<Matrix4x4, float>(new ReadOnlySpan<Matrix4x4>(in pose)))
                    Assert.True(float.IsFinite(component), $"Non-finite transform at step {step}, body {body}.");
            }
        }
    }

    private static PhysicsJointDefinition Joint(byte type) => new("joint", 0, 1, type, Vector3.Zero, Vector3.Zero,
        Vector3.One, -Vector3.One, Vector3.One, -Vector3.One, Vector3.Zero, Vector3.Zero);

    private static ICharacterPhysicsMutableBackend Create(ProjectPhysicsBackend backend, PhysicsJointDefinition joint, Matrix4x4 b,
        Matrix4x4? frameA = null, Matrix4x4? frameB = null)
    {
        var world = ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, groundY: null);
        world.Initialize(new([], [], []), []);
        world.AddBody(Body with { Mode = PhysicsBodyMode.Kinematic }, Matrix4x4.Identity);
        world.AddBody(Body, b);
        world.AddJoint(joint, frameA ?? Matrix4x4.Identity, frameB ?? Matrix4x4.Identity);
        return world;
    }

    private static Matrix4x4 OneStep(ProjectPhysicsBackend backend, PhysicsJointDefinition joint, Matrix4x4 start)
    {
        using var world = Create(backend, joint, start);
        world.Step(Dt);
        return world.GetBodyWorldTransform(1);
    }

    private static float RotationDifference(Matrix4x4 a, Matrix4x4 b)
    {
        var delta = Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(a) * Quaternion.Conjugate(Quaternion.CreateFromRotationMatrix(b)));
        return 2 * MathF.Atan2(new Vector3(delta.X, delta.Y, delta.Z).Length(), Math.Abs(delta.W));
    }

    private static void AssertNear(Vector3 expected, Vector3 actual, float tolerance) =>
        Assert.True(Vector3.Distance(expected, actual) <= tolerance, $"Expected {expected}, got {actual}, tolerance {tolerance}.");
}
