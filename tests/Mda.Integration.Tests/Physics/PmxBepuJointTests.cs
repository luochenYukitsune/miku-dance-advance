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

public sealed class PmxBepuJointTests
{
    private const float Dt = 1f / 120;
    private static readonly Vector3 FreeLower = Vector3.One, FreeUpper = -Vector3.One;
    private static readonly PhysicsBodyDefinition Body = new("body", -1, PhysicsShapeKind.Sphere, new(.5f),
        Vector3.Zero, Vector3.Zero, 1, 0, 0, 0, 0, 0, 0, PhysicsBodyMode.Dynamic);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void CompoundPoseInsideAsymmetricLimitsStaysStillWithRotatedLocalFrames(byte type)
    {
        var frameA = Matrix4x4.CreateRotationY(.7f);
        var frameB = Matrix4x4.CreateRotationZ(-.43f);
        var poseA = Matrix4x4.CreateRotationX(.81f);
        var angle = new Vector3(.72f, -.61f, .93f);
        var poseB = Matrix4x4.Transpose(frameB) * RelativeRotation(angle) * frameA * poseA;
        using var world = Create(poseA, poseB);
        world.AddJoint(Joint(type, angle - new Vector3(.018f), angle + new Vector3(.027f)), frameA, frameB);
        Step(world);
        AssertPoseNear(poseB, world.GetBodyWorldTransform(1));
    }

    [Theory]
    [InlineData(-1, .63f)]
    [InlineData(1, -.17f)]
    public void ImpulseReachesCorrectSignedRollStopAtNonzeroPitchAndYaw(float direction, float expectedRoll)
    {
        var angle = new Vector3(.12f, .55f, -.7f);
        var initial = RelativeRotation(angle);
        using var world = Create(Matrix4x4.Identity, initial);
        world.AddJoint(Joint(1, angle with { X = -.17f }, angle with { X = .63f }), Matrix4x4.Identity, Matrix4x4.Identity);
        var bodyX = Vector3.TransformNormal(Vector3.UnitX, initial);
        world.ApplyImpulse(1, Vector3.Zero, bodyX * (.25f * direction));
        // A one-sided stop can release the undamped body after impact. Measure the turning point.
        var peakPose = initial;
        float peakRoll = angle.X;
        for (int i = 0; i < 240; i++)
        {
            world.Step(Dt);
            var pose = world.GetBodyWorldTransform(1);
            float roll = MathF.Atan2(-pose.M23, pose.M33);
            Assert.InRange(roll, -.17f - .003f, .63f + .003f);
            if (direction * (roll - peakRoll) < 0)
            {
                peakRoll = roll;
                peakPose = pose;
            }
        }
        AssertPoseNear(RelativeRotation(angle with { X = expectedRoll }), peakPose);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void PitchRecoversFromEitherEulerPole(float sign)
    {
        var initial = RelativeRotation(new(.3f, sign * MathF.PI / 2, -.2f));
        using var world = Create(Matrix4x4.Identity, initial);
        world.AddJoint(Joint(0, FreeLower with { Y = .23f }, FreeUpper with { Y = .23f }), Matrix4x4.Identity, Matrix4x4.Identity);
        for (int i = 0; i < 120; i++)
        {
            world.Step(Dt);
            var pose = world.GetBodyWorldTransform(1);
            Assert.True(float.IsFinite(pose.GetDeterminant()));
        }
        Assert.InRange(world.GetBodyWorldTransform(1).M13, MathF.Sin(.23f) - .003f, MathF.Sin(.23f) + .003f);
    }

    [Theory]
    [InlineData(0, 8f, true)]
    [InlineData(0, 0f, false)]
    [InlineData(1, -8f, false)]
    [InlineData(1, 8f, false)]
    public void AngularSpringUsesZeroEquilibriumOnlyOnSpringSixDof(byte type, float stiffness, bool restores)
    {
        var angle = new Vector3(0, 0, -.7f);
        var initial = RelativeRotation(angle);
        using var world = Create(Matrix4x4.Identity, initial);
        var joint = Joint(type, FreeLower, FreeUpper) with { AngularSpring = new(0, 0, stiffness) };
        world.AddJoint(joint, Matrix4x4.Identity, Matrix4x4.Identity);
        Step(world);
        AssertPoseNear(restores ? Matrix4x4.Identity : initial, world.GetBodyWorldTransform(1));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void NegativeAngularSpringAcceleratesAwayFromZeroOnAFreeAxis(float sign)
    {
        var initial = RelativeRotation(new(0, 0, sign * .7f));
        using var world = Create(Matrix4x4.Identity, initial);
        var joint = Joint(0, FreeLower, FreeUpper) with { AngularSpring = new(0, 0, -8f) };
        world.AddJoint(joint, Matrix4x4.Identity, Matrix4x4.Identity);
        for (int i = 0; i < 8; i++) world.Step(Dt);
        var pose = world.GetBodyWorldTransform(1);
        // The free axis starts at rest. The signed motor must accelerate outward for both signs.
        Assert.InRange(sign * MathF.Atan2(-pose.M12, pose.M11), .72f, MathF.PI / 2);
    }

    [Theory]
    [InlineData(2.9f, 3.5f, true)]
    [InlineData(-3.5f, -2.9f, true)]
    [InlineData(4f, 2.5f, false)]
    public void AngularEndpointsAreNormalizedIndependentlyBeforeTestingForAFreeAxis(float lower, float upper, bool free)
    {
        var initial = RelativeRotation(new(0, 0, 2.8f));
        using var world = Create(Matrix4x4.Identity, initial);
        world.AddJoint(Joint(1, FreeLower with { Z = lower }, FreeUpper with { Z = upper }), Matrix4x4.Identity, Matrix4x4.Identity);
        world.Step(Dt);
        var after = world.GetBodyWorldTransform(1);
        if (free) AssertPoseNear(initial, after);
        else Assert.InRange(MathF.Atan2(-after.M12, after.M11), 2.5f, 2.79f);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void SignedPiLockStartsTowardTheAuthoredEndpoint(float sign)
    {
        using var world = Create(Matrix4x4.Identity, Matrix4x4.Identity);
        var target = FreeLower with { Z = sign * MathF.PI };
        world.AddJoint(Joint(1, target, FreeUpper with { Z = target.Z }), Matrix4x4.Identity, Matrix4x4.Identity);
        world.Step(Dt);
        var after = world.GetBodyWorldTransform(1);
        Assert.True(sign * MathF.Atan2(-after.M12, after.M11) > 0);
    }

    [Fact]
    public void FullSignedPiRangeLetsTheBodyCrossTheSeam()
    {
        var initial = RelativeRotation(new(0, 0, MathF.PI - .03f));
        using var world = Create(Matrix4x4.Identity, initial);
        world.AddJoint(Joint(1, FreeLower with { Z = -MathF.PI }, FreeUpper with { Z = MathF.PI }), Matrix4x4.Identity, Matrix4x4.Identity);
        world.ApplyImpulse(1, Vector3.Zero, new(0, 0, -.24f));
        for (int i = 0; i < 10; i++) world.Step(Dt);
        var after = world.GetBodyWorldTransform(1);
        Assert.InRange(MathF.Atan2(-after.M12, after.M11), -MathF.PI, -MathF.PI + .4f);
    }

    private static MmdBepuPhysicsBackend Create(Matrix4x4 poseA, Matrix4x4 poseB)
    {
        var world = new MmdBepuPhysicsBackend(Vector3.Zero, null);
        world.Initialize(new([], [], []), []);
        world.AddBody(Body with { Mode = PhysicsBodyMode.Kinematic }, poseA);
        world.AddBody(Body, poseB);
        return world;
    }

    private static PhysicsJointDefinition Joint(byte type, Vector3 lower, Vector3 upper) =>
        new("joint", 0, 1, type, Vector3.Zero, Vector3.Zero, FreeLower, FreeUpper, lower, upper, Vector3.Zero, Vector3.Zero);

    // Generic6Dof's authored XYZ relative angles, expressed with System.Numerics row vectors.
    private static Matrix4x4 RelativeRotation(Vector3 angle) =>
        Matrix4x4.CreateRotationX(-angle.X) * Matrix4x4.CreateRotationY(-angle.Y) * Matrix4x4.CreateRotationZ(-angle.Z);

    private static void Step(MmdBepuPhysicsBackend world)
    {
        for (int i = 0; i < 240; i++) world.Step(Dt);
    }

    private static void AssertPoseNear(Matrix4x4 expected, Matrix4x4 actual)
    {
        foreach (var axis in new[] { Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ })
            Assert.InRange(Vector3.Distance(Vector3.TransformNormal(axis, expected), Vector3.TransformNormal(axis, actual)), 0, .003f);
    }
}
