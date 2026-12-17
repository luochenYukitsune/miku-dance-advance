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

public sealed class ManagedSoftBoundaryTests
{
    private const float Dt = 1f / 120;
    private static SoftBodySettings Settings(float friction = 0, float hardness = 1, int iterations = 1)
        => new() { Margin = .05f, Config = [1, 0, 0, 0, 0, 0, friction, 0, 1, 1, 1, hardness],
            Stiffness = [0, 0, 0], Iterations = [0, iterations, 0, 0] };

    private static PhysicsBodyDefinition Proxy(PhysicsShapeKind shape, Vector3 size)
        => new("proxy", -1, shape, size, Vector3.Zero, Vector3.Zero, 1, 0, 0, 0, 1, 0, ushort.MaxValue, PhysicsBodyMode.Kinematic);

    private static SoftBodyDefinition Rope(Vector3 start, SoftBodySettings settings, SoftBodyAnchor[]? anchors = null, bool pin = false)
        => new("rope", SoftBodyShape.Rope, [0, 1], [start, start + 2 * Vector3.UnitZ], [],
            pin ? [0] : [], anchors ?? [], settings);

    private static void Close(Vector3 expected, Vector3 actual, float tolerance = 2e-5f)
        => Assert.InRange(Vector3.Distance(expected, actual), 0, tolerance);

    [Theory]
    [InlineData(PhysicsShapeKind.Sphere, .2f, 0, .55f, 0)]
    [InlineData(PhysicsShapeKind.Box, .4f, .5f, .55f, .5f)]
    [InlineData(PhysicsShapeKind.Capsule, .1f, .7f, .55f, .7f)]
    [InlineData(PhysicsShapeKind.Capsule, 0, 1.2f, 0, 1.55f)]
    public void RotatedAndTranslatedProxiesProjectToTheirAuthoredSurfaceAndMargin(PhysicsShapeKind shape,
        float x, float y, float expectedX, float expectedY)
    {
        var pose = Matrix4x4.CreateRotationZ(.72f) * Matrix4x4.CreateTranslation(4, 3, -1);
        var d = Rope(Vector3.Transform(new Vector3(x, y, 0), pose), Settings());
        var body = Proxy(shape, new(.5f, 2, .9f));
        using var backend = new MmdBepuSoftBodyBackend(Vector3.Zero, null);
        backend.Initialize([d], [body]);
        var targets = d.Positions.ToArray();
        backend.Reset(targets, [pose]);
        var expected = Vector3.Transform(new Vector3(expectedX, expectedY, 0), pose);
        for (int i = 0; i < 3; ++i)
        {
            backend.Step(Dt, targets, [pose]);
            Close(expected, backend.Sample()[0].Positions[0]);
        }
    }

    [Fact]
    public void BoxCornersAndCapsuleAxisHaveAnalyticNormalsAndSignedDistances()
    {
        float outside = SoftBodyBoundaryGeometry.SignedDistance(PhysicsShapeKind.Box, Vector3.One, new(1.3f, 1.4f, .5f), out var corner);
        Assert.InRange(Math.Abs(outside - .5f), 0, 1e-6f);
        Close(new(.6f, .8f, 0), corner);
        float inside = SoftBodyBoundaryGeometry.SignedDistance(PhysicsShapeKind.Box, new(2, 1, 3), new(.1f, -.75f, 0), out var face);
        Assert.Equal(-.25f, inside);
        Assert.Equal(-Vector3.UnitY, face);
        float axis = SoftBodyBoundaryGeometry.SignedDistance(PhysicsShapeKind.Capsule, new(.25f, 2, 0), new(0, .4f, 0), out var normal);
        Assert.Equal(-.25f, axis);
        Assert.Equal(Vector3.UnitX, normal);
    }

    [Theory]
    [InlineData(1f, 4)]
    [InlineData(.7f, 1)]
    [InlineData(.7f, 4)]
    [InlineData(0f, 4)]
    public void AnchorHardnessControlsConvergenceToRotatedResetOffset(float hardness, int iterations)
    {
        var initial = Matrix4x4.CreateRotationZ(.3f) * Matrix4x4.CreateTranslation(2, 4, 0);
        var moved = Matrix4x4.CreateRotationZ(1.2f) * Matrix4x4.CreateTranslation(4, -1, 0);
        var offset = new Vector3(1, -.2f, .3f);
        var start = Vector3.Transform(offset, initial);
        var d = Rope(start, Settings(hardness: hardness, iterations: iterations), [new(0, 0)]);
        var targets = d.Positions.ToArray();
        using var backend = new MmdBepuSoftBodyBackend(Vector3.Zero, null);
        backend.Initialize([d], [Proxy(PhysicsShapeKind.Sphere, new(.1f))]);
        backend.Reset(targets, [initial]);
        backend.Step(Dt, targets, [moved]);
        var resolved = Vector3.Transform(offset, moved);
        Close(Vector3.Lerp(resolved, start, MathF.Pow(1 - hardness, iterations)), backend.Sample()[0].Positions[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NearAddsExactlyOnePostStepVelocityAndPinsKeepTheirSkinnedTarget(bool pin)
    {
        var start = new Vector3(2, 3, 0);
        var d = Rope(start, Settings(iterations: 0), [new(0, 0, true)], pin);
        var targets = d.Positions.ToArray();
        var pose = Matrix4x4.CreateTranslation(0, 3, 0);
        using var backend = new MmdBepuSoftBodyBackend(Vector3.Zero, null);
        backend.Initialize([d], [Proxy(PhysicsShapeKind.Sphere, new(.1f))]);
        backend.Reset(targets, [pose]);
        backend.Step(Dt, targets, [pose]);
        Assert.Equal(start, backend.Sample()[0].Positions[0]);
        Assert.Equal(start, backend.Sample()[0].Positions[0]);
        backend.Step(Dt, targets, [pose]);
        Close(pin ? start : start - 2 * Dt * Vector3.UnitX, backend.Sample()[0].Positions[0], 1e-6f);
    }

    [Theory]
    [InlineData(PhysicsBodyMode.Dynamic)]
    [InlineData(PhysicsBodyMode.DynamicAligned)]
    public void DynamicNearRejectsBeforeReplacingTheIndependentWorld(PhysicsBodyMode mode)
    {
        var ordinary = Rope(Vector3.UnitY, Settings(), [new(0, 0)]);
        var near = Rope(Vector3.UnitY, Settings(), [new(0, 0, true)]);
        var body = Proxy(PhysicsShapeKind.Sphere, new(.1f)) with { Mode = mode };
        var poses = new[] { Matrix4x4.Identity };
        var targets = ordinary.Positions.ToArray();
        using var backend = new MmdBepuSoftBodyBackend(Vector3.Zero, null);
        backend.Initialize([ordinary], [body]);
        backend.Reset(targets, poses);
        var error = Assert.Throws<NotSupportedException>(() => backend.Initialize([near], [body]));
        Assert.Contains("reverse", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("coupled", error.Message, StringComparison.OrdinalIgnoreCase);
        backend.Step(Dt, targets, poses);
        Assert.Equal(targets, backend.Sample()[0].Positions);
    }

    [Theory]
    [InlineData(true, true, .55f)]
    [InlineData(true, false, .25f)]
    [InlineData(false, true, .25f)]
    public void SoftAndRigidMasksMustBothPermitContact(bool allowSoft, bool allowRigid, float expectedX)
    {
        var settings = Settings() with { Group = 3, CollisionMask = allowSoft ? (ushort)(1 << 6) : (ushort)0 };
        var body = Proxy(PhysicsShapeKind.Sphere, new(.5f)) with
        { CollisionGroup = 6, CollisionMask = allowRigid ? (ushort)(1 << 3) : (ushort)0 };
        var d = Rope(new(.25f, 0, 0), settings);
        var targets = d.Positions.ToArray();
        using var backend = new MmdBepuSoftBodyBackend(Vector3.Zero, null);
        backend.Initialize([d], [body]);
        backend.Reset(targets, [Matrix4x4.Identity]);
        backend.Step(Dt, targets, [Matrix4x4.Identity]);
        Close(new(expectedX, 0, 0), backend.Sample()[0].Positions[0]);
    }

    [Theory]
    [InlineData(0, 2, 1.3f)]
    [InlineData(1, 2, 1f)]
    [InlineData(0, 1, 1f)]
    public void StagePlaneUsesStaticFilterAndTheSoftMargin(int group, int mask, float expectedY)
    {
        var d = Rope(Vector3.UnitY, Settings() with { Group = group, CollisionMask = (ushort)mask });
        var targets = d.Positions.ToArray();
        using var backend = new MmdBepuSoftBodyBackend(Vector3.Zero, 1.25f);
        backend.Initialize([d], []);
        backend.Reset(targets, []);
        backend.Step(Dt, targets, []);
        Close(new(0, expectedY, 0), backend.Sample()[0].Positions[0]);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(-1, 0)]
    [InlineData(0, 1)]
    [InlineData(0, -1)]
    public void NodesBeyondTheFiniteStageFallThroughItsHeight(int x, int z)
    {
        const float beyond = MmdBepuPhysicsBackend.FloorWidth * .5f + 1;
        var start = new Vector3(x * beyond, .25f, z * beyond);
        var d = Rope(start, Settings());
        var targets = d.Positions.ToArray();
        using var backend = new MmdBepuSoftBodyBackend(new(0, -120, 0), 0);
        backend.Initialize([d], []);
        backend.Reset(targets, []);
        for (int i = 0; i < 16; i++) backend.Step(Dt, targets, []);
        Close(start - Vector3.UnitY * (120 * Dt * Dt * 136), backend.Sample()[0].Positions[0]);
    }

    [Fact]
    public void StageEdgeMarginProjectsAlongTheClosestPerimeterNormal()
    {
        const float half = MmdBepuPhysicsBackend.FloorWidth * .5f;
        var start = new Vector3(half + .046875f, .0625f, 0);
        var d = Rope(start, Settings() with { Margin = .125f });
        var targets = d.Positions.ToArray();
        using var backend = new MmdBepuSoftBodyBackend(Vector3.Zero, 0);
        backend.Initialize([d], []);
        backend.Reset(targets, []);
        backend.Step(Dt, targets, []);
        // The 3:4 radial offset reaches .125 at (.075, .1), with float spacing 1/512 in X.
        Close(new(half + .075f, .1f, 0), backend.Sample()[0].Positions[0]);
    }

    [Theory]
    [InlineData(true, 0f, .5f, false)]
    [InlineData(true, 1f, .5f, true)]
    [InlineData(false, 0f, 1f, false)]
    [InlineData(false, 1f, 0f, false)]
    [InlineData(false, 1f, 1f, true)]
    public void GroundAndRigidFrictionLimitSlidingByTheContactLoad(bool plane, float softFriction, float rigidFriction, bool sticks)
    {
        var d = Rope(new(0, .05f, 0), Settings(friction: softFriction));
        var targets = d.Positions.ToArray();
        PhysicsBodyDefinition[] bodies = plane ? [] : [Proxy(PhysicsShapeKind.Box, new(8, 1, 8)) with { Friction = rigidFriction }];
        Matrix4x4[] poses = plane ? [] : [Matrix4x4.CreateTranslation(0, -1, 0)];
        using var backend = new MmdBepuSoftBodyBackend(new(15, -60, 0), plane ? 0f : null);
        backend.Initialize([d], bodies);
        backend.Reset(targets, poses);
        for (int i = 0; i < 30; ++i) backend.Step(Dt, targets, poses);
        var point = backend.Sample()[0].Positions[0];
        float freeSlide = 15 * Dt * Dt * (30 * 31 / 2);
        Close(new(sticks ? 0 : freeSlide, .05f, 0), point, 1e-4f);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MovingProxyFrictionUsesTheMotionOfTheContactPoint(bool rotate)
    {
        var start = new Vector3(2, .05f, 0);
        var d = Rope(start, Settings(friction: 1));
        var targets = d.Positions.ToArray();
        var rest = Matrix4x4.CreateTranslation(0, -1, 0);
        var moved = rotate ? Matrix4x4.CreateRotationY(.002f) * rest : rest * Matrix4x4.CreateTranslation(.002f, 0, 0);
        using var backend = new MmdBepuSoftBodyBackend(new(0, -120, 0), null);
        backend.Initialize([d], [Proxy(PhysicsShapeKind.Box, new(8, 1, 8))]);
        backend.Reset(targets, [rest]);
        backend.Step(Dt, targets, [moved]);
        var expected = rotate ? Vector3.Transform(start, Matrix4x4.CreateRotationY(.002f)) : start + new Vector3(.002f, 0, 0);
        Close(expected, backend.Sample()[0].Positions[0], 1e-5f);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FiniteProxyMatricesWithUnrepresentableWorldBoundsOrAnchorTargetsFailBeforePublication(bool anchor)
    {
        var start = anchor ? new Vector3(2e38f, 1, 0) : Vector3.UnitY;
        var d = Rope(start, Settings(), anchor ? [new(0, 0)] : []);
        var targets = d.Positions.ToArray();
        var body = Proxy(PhysicsShapeKind.Sphere, new(anchor ? 1 : 2e38f));
        using var backend = new MmdBepuSoftBodyBackend(Vector3.Zero, null);
        backend.Initialize([d], [body]);
        backend.Reset(targets, [Matrix4x4.Identity]);
        var expected = backend.Sample()[0].Positions;
        var invalid = new[] { Matrix4x4.CreateTranslation(2e38f, 0, 0) };
        Assert.Throws<ArgumentException>(() => backend.UpdateRigidProxies(invalid));
        Assert.Throws<ArgumentException>(() => backend.Step(Dt, targets, invalid));
        Assert.Equal(expected, backend.Sample()[0].Positions);
    }

    [Fact]
    public void ClusterContactSelectsEffectiveRigidMobilityForHardnessAndImpulseSplit()
    {
        var settings = Settings() with { ClusterConfig = [.2f, .3f, .4f, .5f, .6f, .7f] };
        Assert.Equal(new SoftBodyClusterContact(.2f, .5f), SoftBodyClusterContact.ForRigid(settings, false));
        Assert.Equal(new SoftBodyClusterContact(.3f, .6f), SoftBodyClusterContact.ForRigid(settings, true));
    }

    [Theory]
    [InlineData(true, 0f, 1f, 1)]
    [InlineData(true, .25f, 1f, 4)]
    [InlineData(false, .5f, 1f, 4)]
    [InlineData(true, 1f, 0f, 1)]
    [InlineData(true, 1f, .5f, 4)]
    [InlineData(false, 1f, .25f, 4)]
    [InlineData(false, 1f, 1f, 1)]
    public void ClusterHardnessControlsDepthAndOnlyUnsplitRecoveryCarriesVelocity(bool ground, float hardness, float split, int passes)
    {
        var settings = Settings() with { Flags = 2, ClusterCount = 1, Iterations = [0, passes, 0, 4],
            ClusterConfig = [1 - hardness, hardness, 1, 1 - split, split, 0] };
        const float start = -.2f;
        var d = Rope(new(0, start, 0), settings);
        var targets = d.Positions.ToArray();
        PhysicsBodyDefinition[] bodies = ground ? [] : [Proxy(PhysicsShapeKind.Box, new(3, 1, 3)) with { Mode = PhysicsBodyMode.Dynamic }];
        Matrix4x4[] poses = ground ? [] : [Matrix4x4.CreateTranslation(0, -1, 0)];
        using var backend = new MmdBepuSoftBodyBackend(Vector3.Zero, ground ? 0f : null);
        backend.Initialize([d], bodies);
        backend.Reset(targets, poses);
        float correction = (settings.Margin - start) * hardness;
        backend.Step(Dt, targets, poses);
        Close(new(0, start + correction, 0), backend.Sample()[0].Positions[0]);
        float predicted = start + correction + correction * (1 - split);
        backend.Step(Dt, targets, poses);
        float corrected = predicted + hardness * Math.Max(0, settings.Margin - predicted);
        Close(new(0, corrected, 0), backend.Sample()[0].Positions[0]);
    }

    [Fact]
    public void DriftOnlyClusterProjectionDoesNotConvertSplitDisplacementIntoUpwardVelocity()
    {
        var config = new SoftBodySettings().Config.ToArray();
        config[0] = 1f;
        config[1] = .5f;
        var settings = new SoftBodySettings
        {
            Flags = 2,
            ClusterCount = 1,
            Margin = .1f,
            Config = config,
            ClusterConfig = [1, 1, 1, 1, 1, 1],
            Stiffness = [0, 0, 0],
            Iterations = [0, 0, 1, 0]
        };
        Vector3[] rest = [new(0, .05f, 0), new(1, .05f, 0)];
        var rope = new SoftBodyDefinition("cluster-drift", SoftBodyShape.Rope, [0, 1], rest, [], [], [], settings);

        using var independent = new MmdBepuSoftBodyBackend(Vector3.Zero, groundY: 0);
        independent.Initialize([rope], []);
        independent.Reset(rest, []);
        independent.Step(Dt, rest, []);
        Close(new(0, .1f, 0), independent.Sample()[0].Positions[0]);
        independent.Step(Dt, rest, []);
        Close(new(0, .1f, 0), independent.Sample()[0].Positions[0]);

        using var coupled = new MmdBepuPhysicsBackend(Vector3.Zero, groundY: 0, coupledSoftBodies: true);
        coupled.Initialize(new CharacterPhysicsDefinition([], [], []), []);
        using var binding = coupled.CreateSoftBodyBinding([]);
        binding.Initialize([rope], rest);
        coupled.Step(Dt);
        Close(new(0, .1f, 0), binding.Sample()[0].Positions[0]);
        coupled.Step(Dt);
        Close(new(0, .1f, 0), binding.Sample()[0].Positions[0]);
    }

    [Fact]
    public void IndependentNonClusterEmbeddedNodePreservesSeparatingVelocityWithoutRestingBounce()
    {
        var config = Settings(hardness: 1, iterations: 1).Config.ToArray();
        config[1] = 0f;
        var settings = new SoftBodySettings { Margin = .05f, Config = config, Stiffness = [0, 0, 0], Iterations = [0, 1, 0, 0] };
        Vector3[] rest = [new(0, .04f, 0), new(1, .04f, 0)];
        var rope = new SoftBodyDefinition("embedded-indep", SoftBodyShape.Rope, [0, 1], rest, [], [], [], settings);

        using var rising = new MmdBepuSoftBodyBackend(new Vector3(0, 120, 0), groundY: 0);
        rising.Initialize([rope], []);
        rising.Reset(rest, []);
        rising.Step(Dt, rest, []);
        Close(new(0, .05f, 0), rising.Sample()[0].Positions[0]);
        rising.Step(Dt, rest, []);
        Assert.True(rising.Sample()[0].Positions[0].Y > .05f + 1.5f * Dt,
            $"Expected preserved + accelerating separating motion, got Y={rising.Sample()[0].Positions[0].Y}.");

        using var resting = new MmdBepuSoftBodyBackend(Vector3.Zero, groundY: 0);
        resting.Initialize([rope], []);
        resting.Reset(rest, []);
        resting.Step(Dt, rest, []);
        Close(new(0, .05f, 0), resting.Sample()[0].Positions[0]);
        resting.Step(Dt, rest, []);
        Close(new(0, .05f, 0), resting.Sample()[0].Positions[0]);
    }
}
