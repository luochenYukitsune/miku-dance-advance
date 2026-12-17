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

public sealed class ManagedCoupledImpulseTests
{
    private const float Dt = 1f / 120;
    private static PhysicsBodyDefinition Rigid(Vector3 origin, PhysicsShapeKind shape = PhysicsShapeKind.Sphere,
        PhysicsBodyMode mode = PhysicsBodyMode.Dynamic, float mass = 1, ushort mask = 0, Vector3? size = null)
        => new("rigid", -1, shape, size ?? Vector3.One, origin, Vector3.Zero, mass, 0, 0, 0, .5f, 0, mask, mode);

    private static MmdBepuPhysicsBackend Owner(PhysicsBodyDefinition body, Vector3? gravity = null)
    {
        var owner = new MmdBepuPhysicsBackend(gravity ?? Vector3.Zero, null, coupledSoftBodies: true);
        var definition = new CharacterPhysicsDefinition([], [body], []);
        owner.Initialize(definition, definition.BodyRestWorldTransforms.ToArray());
        return owner;
    }

    private static SoftBodySettings Soft(float mass = 2, float stiffness = 0, ushort mask = 0, int passes = 1)
    {
        var config = new SoftBodySettings().Config.ToArray();
        config[1] = 0; config[6] = .5f; config[8] = config[9] = config[11] = 1;
        return new() { Mass = mass, Margin = .01f, CollisionMask = mask, Config = config,
            Stiffness = [stiffness, 0, 0], Iterations = [0, passes, 0, 0] };
    }

    private static SoftBodyDefinition Rope(Vector3[] points, SoftBodySettings settings, int[] pins, params SoftBodyAnchor[] anchors)
        => new("rope", SoftBodyShape.Rope, [0, 1], points, [], pins, anchors, settings);

    [Fact]
    public void CenterAnchorSharesAnAppliedImpulseAccordingToBothMasses()
    {
        using var owner = Owner(Rigid(Vector3.Zero));
        using var binding = owner.CreateSoftBodyBinding([0]);
        Vector3[] rest = [Vector3.Zero, 3 * Vector3.UnitX];
        binding.Initialize([Rope(rest, Soft(), [], new SoftBodyAnchor(0, 0))], rest);
        owner.ApplyImpulse(0, 2 * Vector3.UnitX, Vector3.Zero);
        owner.Step(Dt);
        float rigid = owner.GetBodyWorldTransform(0).Translation.X;
        var soft = binding.Sample()[0].Positions;
        Assert.InRange(Math.Abs(rigid - Dt), 0, 1e-6f);
        Assert.InRange(Math.Abs(soft[0].X - rigid), 0, 1e-6f);
        Assert.Equal(rest[1], soft[1]);
        owner.Step(Dt);
        float rigidVelocity = (owner.GetBodyWorldTransform(0).Translation.X - rigid) / Dt;
        float nodeVelocity = (binding.Sample()[0].Positions[0].X - soft[0].X) / Dt;
        Assert.InRange(Math.Abs(rigidVelocity + nodeVelocity - 2), 0, 1e-5f);
    }

    [Fact]
    public void OffsetAnchorRotatesAnActualSphereByItsPointInertia()
    {
        float Angle(float y)
        {
            using var owner = Owner(Rigid(Vector3.Zero));
            using var binding = owner.CreateSoftBodyBinding([0]);
            Vector3[] rest = [y * Vector3.UnitY, new(4, 2, 0)];
            binding.Initialize([Rope(rest, Soft(), [], new SoftBodyAnchor(0, 0))], rest);
            owner.ApplyImpulse(0, 2 * Vector3.UnitX, Vector3.Zero);
            owner.Step(Dt);
            var pose = owner.GetBodyWorldTransform(0);
            return MathF.Atan2(pose.M12, pose.M11);
        }
        Assert.Equal(0, Angle(0));
        // Unit sphere I = 2/5. A unit lever adds 2.5 to the two inverse translational masses.
        float predicted = 2 * Dt * 2.5f / 4.5f;
        Assert.InRange(MathF.Abs(Angle(1) - predicted), 0, 1e-5f);
        Assert.InRange(MathF.Abs(Angle(-1) + predicted), 0, 1e-5f);
    }

    [Fact]
    public void AFixedRopeSuspendsAHeavyRigidAgainstGravity()
    {
        Vector3[] rest = [Vector3.UnitY, 2 * Vector3.UnitY];
        using var owner = Owner(Rigid(rest[0], mass: 4), -9.8f * Vector3.UnitY);
        using var control = Owner(Rigid(rest[0], mass: 4), -9.8f * Vector3.UnitY);
        using var binding = owner.CreateSoftBodyBinding([0]);
        binding.Initialize([Rope(rest, Soft(stiffness: 1, passes: 8), [1], new SoftBodyAnchor(0, 0))], rest);
        for (int i = 0; i < 180; ++i) { owner.Step(Dt); control.Step(Dt); }
        var points = binding.Sample()[0].Positions;
        Assert.Equal(rest[1], points[1]);
        Assert.InRange(owner.GetBodyWorldTransform(0).Translation.Y, .98f, 1.005f);
        Assert.InRange(Vector3.Distance(points[0], owner.GetBodyWorldTransform(0).Translation), 0, 1e-4f);
        Assert.True(control.GetBodyWorldTransform(0).Translation.Y < -9);
    }

    [Theory]
    [InlineData(PhysicsBodyMode.Dynamic)]
    [InlineData(PhysicsBodyMode.DynamicAligned)]
    public void DynamicNearRunsAfterOrdinaryStepAndRespectsTheTemporaryOverride(PhysicsBodyMode mode)
    {
        using var owner = Owner(Rigid(Vector3.Zero, mode: mode));
        using var binding = owner.CreateSoftBodyBinding([0]);
        Vector3[] rest = [new(2, 3, 0), new(4, 3, 0)];
        binding.Initialize([Rope(rest, Soft(passes: 0), [0], new SoftBodyAnchor(0, 0, true))], rest);
        owner.ApplyImpulse(0, Vector3.Zero, Vector3.UnitZ); owner.Step(Dt);
        var followed = owner.GetBodyWorldTransform(0);
        Assert.Equal(rest[0], followed.Translation); Assert.True(followed.M12 > 0);
        owner.SetBodyKinematic(0, true);
        var target = Matrix4x4.CreateTranslation(7, 5, 3);
        owner.SetKinematicTarget(0, target, Dt); owner.Step(Dt);
        Assert.Equal(target, owner.GetBodyWorldTransform(0));
        owner.SetBodyKinematic(0, false);
        owner.Step(Dt); Assert.Equal(rest[0], owner.GetBodyWorldTransform(0).Translation);
    }

    [Fact]
    public void KinematicNearAddsOnlyOneVelocityKickPerStep()
    {
        using var owner = Owner(Rigid(Vector3.Zero, mode: PhysicsBodyMode.Kinematic));
        using var binding = owner.CreateSoftBodyBinding([0]);
        Vector3[] rest = [2 * Vector3.UnitX, 4 * Vector3.UnitX];
        binding.Initialize([Rope(rest, Soft(passes: 0), [], new SoftBodyAnchor(0, 0, true))], rest);
        owner.Step(Dt); Assert.Equal(rest, binding.Sample()[0].Positions);
        _ = binding.Sample(); owner.Step(Dt);
        Assert.Equal(2 - 2 * Dt, binding.Sample()[0].Positions[0].X);
        Assert.Equal(Matrix4x4.Identity, owner.GetBodyWorldTransform(0));
    }

    private static readonly Vector3[] Face = [new(-3, 0, -2), new(0, 0, 4), new(3, 0, -2)];

    [Theory]
    [InlineData(PhysicsShapeKind.Sphere, false)]
    [InlineData(PhysicsShapeKind.Sphere, true)]
    [InlineData(PhysicsShapeKind.Box, false)]
    [InlineData(PhysicsShapeKind.Box, true)]
    [InlineData(PhysicsShapeKind.Capsule, false)]
    [InlineData(PhysicsShapeKind.Capsule, true)]
    public void ForeignRigidHitsWideFrozenTriangleOfEitherWinding(PhysicsShapeKind shape, bool reverse)
    {
        var size = shape == PhysicsShapeKind.Capsule ? new Vector3(.12f, .4f, 0) : new Vector3(.2f);
        float Run(ushort mask)
        {
            using var owner = Owner(Rigid(new(0, .7f, 0), shape, mask: ushort.MaxValue, size: size));
            using var binding = owner.CreateSoftBodyBinding([]);
            var cloth = new SoftBodyDefinition("face", SoftBodyShape.TriMesh, [0, 1, 2], Face, reverse ? [2, 1, 0] : [0, 1, 2],
                [], [], Soft(mask: mask));
            binding.Initialize([cloth], Face); binding.SetFrozen(true);
            owner.ApplyImpulse(0, -5 * Vector3.UnitY, Vector3.Zero);
            for (int i = 0; i < 36; ++i) owner.Step(Dt);
            Assert.Equal(Face, binding.Sample()[0].Positions);
            return owner.GetBodyWorldTransform(0).Translation.Y;
        }
        float halfHeight = shape == PhysicsShapeKind.Capsule ? .32f : .2f;
        Assert.InRange(Run(ushort.MaxValue), halfHeight - .002f, halfHeight + .02f);
        Assert.InRange(Run(0), -.801f, -.798f);
    }

    [Fact]
    public void FreeFaceAcceptsEqualAndOppositeNormalMomentumAtItsCentroid()
    {
        using var owner = Owner(Rigid(new(0, .21f, 0), mask: ushort.MaxValue, size: new(.2f)));
        using var binding = owner.CreateSoftBodyBinding([]);
        var settings = Soft(mass: 3, mask: ushort.MaxValue);
        var cloth = new SoftBodyDefinition("free", SoftBodyShape.TriMesh, [0, 1, 2], Face, [0, 1, 2], [], [], settings);
        binding.Initialize([cloth], Face);
        owner.ApplyImpulse(0, -4 * Vector3.UnitY, Vector3.Zero); owner.Step(Dt);
        var a = binding.Sample()[0].Positions;
        float y = owner.GetBodyWorldTransform(0).Translation.Y;
        owner.Step(Dt);
        var b = binding.Sample()[0].Positions;
        float rigidSpeed = (owner.GetBodyWorldTransform(0).Translation.Y - y) / Dt;
        float softMomentum = Enumerable.Range(0, 3).Sum(i => (b[i].Y - a[i].Y) / Dt);
        Assert.InRange(rigidSpeed, -1.005f, -.995f);
        Assert.InRange(softMomentum, -3.01f, -2.99f);
        Assert.InRange(MathF.Abs(rigidSpeed + softMomentum + 4), 0, .01f);
    }

    [Fact]
    public void TangentialContactImpulseReducesSlidingAndSpinsTheActualRigid()
    {
        (float Speed, float Spin) Run(float friction)
        {
            var body = Rigid(new(0, .21f, 0), mask: ushort.MaxValue, size: new(.2f)) with { Friction = friction };
            using var owner = Owner(body);
            using var binding = owner.CreateSoftBodyBinding([]);
            var cloth = new SoftBodyDefinition("floor", SoftBodyShape.TriMesh, [0, 1, 2], Face, [0, 1, 2], [], [],
                Soft(mask: ushort.MaxValue));
            binding.Initialize([cloth], Face); binding.SetFrozen(true);
            owner.ApplyImpulse(0, new(2, -4, 0), Vector3.Zero); owner.Step(Dt);
            float x = owner.GetBodyWorldTransform(0).Translation.X;
            owner.Step(Dt);
            var pose = owner.GetBodyWorldTransform(0);
            return ((pose.Translation.X - x) / Dt, MathF.Atan2(pose.M12, pose.M11) / Dt);
        }
        var free = Run(0); var rubbing = Run(1);
        Assert.InRange(Math.Abs(free.Speed - 2), 0, 1e-5f);
        Assert.InRange(Math.Abs(free.Spin), 0, 1e-3f);
        Assert.InRange(rubbing.Speed, 1.2f, 1.6f);
        Assert.InRange(rubbing.Spin, -9f, -5f);
    }

    [Fact]
    public void ACompletedKinematicTargetStillImpartsItsPointVelocity()
    {
        using var owner = Owner(Rigid(Vector3.Zero, mode: PhysicsBodyMode.Kinematic, mask: ushort.MaxValue));
        using var binding = owner.CreateSoftBodyBinding([]);
        Vector3[] rest = [new(1.1f, 0, 0), new(3, 0, 0)];
        binding.Initialize([Rope(rest, Soft(mask: ushort.MaxValue), [1])], rest);
        owner.SetKinematicTarget(0, Matrix4x4.CreateTranslation(.2f, 0, 0), Dt);
        owner.Step(Dt);
        float x = binding.Sample()[0].Positions[0].X;
        owner.Step(Dt);
        Assert.InRange(MathF.Abs(x - 1.21f), 0, .0001f);
        Assert.InRange(MathF.Abs((binding.Sample()[0].Positions[0].X - x) / Dt - .2f / Dt), 0, .001f);
        Assert.Equal(.2f, owner.GetBodyWorldTransform(0).Translation.X);
    }

    [Fact]
    public void AConcaveGapDoesNotAcquireAnInvisibleConvexHull()
    {
        Vector3[] fan = [new(-3, 0, -3), new(-1, 0, -3), new(0, 0, 4), new(1, 0, -3), new(3, 0, -3)];
        using var owner = Owner(Rigid(new(0, .4f, 0), mask: ushort.MaxValue, size: new(.1f)));
        using var binding = owner.CreateSoftBodyBinding([]);
        var cloth = new SoftBodyDefinition("gap", SoftBodyShape.TriMesh, [0, 1, 2, 3, 4], fan, [0, 1, 2, 2, 3, 4],
            [], [], Soft(mask: ushort.MaxValue));
        binding.Initialize([cloth], fan); binding.SetFrozen(true);
        owner.ApplyImpulse(0, new(0, -8, 0), Vector3.Zero);
        for (int i = 0; i < 12; ++i) owner.Step(Dt);
        Assert.InRange(Math.Abs(owner.GetBodyWorldTransform(0).Translation.Y + .4f), 0, 1e-5f);
    }

    [Fact]
    public void FastSphereStaysOnItsOriginalSideWhenItTraversesAWholeFaceInOneStep()
    {
        using var owner = Owner(Rigid(new(0, .7f, 0), mask: ushort.MaxValue, size: new(.1f)));
        using var binding = owner.CreateSoftBodyBinding([]);
        var cloth = new SoftBodyDefinition("floor", SoftBodyShape.TriMesh, [0, 1, 2], Face, [0, 1, 2], [], [],
            Soft(mask: ushort.MaxValue));
        binding.Initialize([cloth], Face); binding.SetFrozen(true);
        owner.ApplyImpulse(0, -180 * Vector3.UnitY, Vector3.Zero);
        owner.Step(Dt);
        float y = owner.GetBodyWorldTransform(0).Translation.Y;
        Assert.InRange(y, .1099f, .1101f);
        owner.Step(Dt);
        Assert.InRange(Math.Abs(owner.GetBodyWorldTransform(0).Translation.Y - y), 0, 1e-5f);
    }


    [Fact]
    public void DynamicNearCannotStretchALockedMaterialLinkAfterItsLastIteration()
    {
        using var owner = Owner(Rigid(Vector3.Zero, mass: 4));
        using var binding = owner.CreateSoftBodyBinding([0]);
        Vector3[] rest = [Vector3.UnitX, Vector3.Zero];
        var material = Soft(stiffness: 1, passes: 4);
        var config = material.Config.ToArray(); config[11] = .7f;
        binding.Initialize([Rope(rest, material with { Config = config }, [1], new SoftBodyAnchor(0, 0, true))], rest);
        // Near moves the origin onto the free node. On the next step the nonzero rigid-local
        // anchor and the fixed link disagree; the link must still finish its authored sweep.
        for (int step = 0; step < 24; ++step)
        {
            owner.Step(Dt);
            var nodes = binding.Sample()[0].Positions;
            Assert.Equal(rest[1], nodes[1]);
            Assert.Equal(nodes[0], owner.GetBodyWorldTransform(0).Translation);
            Assert.InRange(Math.Abs(Vector3.Distance(nodes[0], nodes[1]) - 1), 0, 1e-5f);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LaterBindingDynamicNearSelectsImpulseFeedbackForTheSameRigidAcrossBindings(bool active)
    {
        using var owner = Owner(Rigid(Vector3.Zero));
        using var ordinary = owner.CreateSoftBodyBinding([0]);
        using var near = owner.CreateSoftBodyBinding([0]);
        Vector3[] tether = [Vector3.UnitY, new(4, 2, 0)];
        ordinary.Initialize([Rope(tether, Soft(), [], new SoftBodyAnchor(0, 0))], tether);
        Vector3[] points = [new(3, 0, 0), new(4, 0, 0)];
        near.Initialize([Rope(points, Soft(passes: 0), [0, 1], new SoftBodyAnchor(0, 0, true))], points);
        if (!active) near.SetFrozen(true);
        owner.ApplyImpulse(0, 2 * Vector3.UnitX, Vector3.Zero); owner.Step(Dt);
        var after = owner.GetBodyWorldTransform(0);
        if (!active)
        {
            // Frozen binding has no post-step origin command; retain ordinary position feedback.
            Assert.InRange(MathF.Abs(MathF.Atan2(after.M12, after.M11) - 2 * Dt * 2.5f / 4.5f), 0, 1e-5f);
            Assert.InRange(after.Translation.X, .0125f, .0135f);
            return;
        }
        Assert.Equal(points[0], after.Translation);
        Assert.Equal(0, after.M12);
        ordinary.SetFrozen(true); near.SetFrozen(true);
        owner.Step(Dt);
        var released = owner.GetBodyWorldTransform(0);
        // The first binding saw the pending overwrite of its body's origin. Its ordinary
        // attachment exchanged momentum at r=(0,1,0) without a second pose integration.
        float impulse = 4f / 4.5f;
        Assert.InRange(Math.Abs((released.Translation.X - after.Translation.X) / Dt - (2 - impulse)), 0, 1e-4f);
        Assert.InRange(Math.Abs(MathF.Atan2(released.M12, released.M11) / Dt - 2.5f * impulse), 0, .001f);
    }

    [Fact]
    public void EmbeddedNonClusterNodePreservesOutwardVelocityWhileRestingEmbeddedNodeDoesNotBounce()
    {
        var restingConfig = new SoftBodySettings().Config.ToArray();
        restingConfig[1] = 0; restingConfig[8] = restingConfig[9] = 1;
        var softSettings = new SoftBodySettings { Margin = .1f, Config = restingConfig, Iterations = [0, 1, 0, 0] };
        Vector3[] start = [new(0, .06f, 0), new(1, .06f, 0)];

        using var risingOwner = new MmdBepuPhysicsBackend(Vector3.Zero, groundY: 0, coupledSoftBodies: true);
        var kickerDef = new CharacterPhysicsDefinition([], [Rigid(new(0, 1.06f, 0), mode: PhysicsBodyMode.Kinematic)], []);
        risingOwner.Initialize(kickerDef, kickerDef.BodyRestWorldTransforms.ToArray());
        using var risingBinding = risingOwner.CreateSoftBodyBinding([0]);
        var driven = new SoftBodyDefinition("embedded-up", SoftBodyShape.Rope, [0, 1], start, [], [], [new(0, 0, true)], softSettings with { Margin = .2f });
        risingBinding.Initialize([driven], start);
        risingOwner.Step(Dt);
        risingOwner.Step(Dt);
        Assert.InRange(risingBinding.Sample()[0].Positions[0].Y, .2f, .25f);

        using var risingControl = new MmdBepuPhysicsBackend(Vector3.Zero, groundY: 0, coupledSoftBodies: true);
        risingControl.Initialize(new CharacterPhysicsDefinition([], [], []), []);
        using var restingBinding = risingControl.CreateSoftBodyBinding([]);
        restingBinding.Initialize([new("resting", SoftBodyShape.Rope, [0, 1], start, [], [], [], softSettings)], start);
        restingBinding.SetTargets(start);
        risingControl.Step(Dt);
        Assert.InRange(Math.Abs(restingBinding.Sample()[0].Positions[0].Y - .1f), 0, 1e-5f);
        risingControl.Step(Dt);
        Assert.InRange(Math.Abs(restingBinding.Sample()[0].Positions[0].Y - .1f), 0, 1e-5f);
    }

    [Fact]
    public void NonClusterNodeInsideMarginWithInitialUpwardVelocityDoesNotLoseSeparatingSpeed()
    {
        var config = new SoftBodySettings().Config.ToArray();
        config[1] = 0; config[8] = config[9] = 1;
        config[9] = .2f;
        config[11] = 0;
        using var partialWorld = new MmdBepuPhysicsBackend(Vector3.Zero, groundY: 0, coupledSoftBodies: true);
        var partialDef = new CharacterPhysicsDefinition([], [Rigid(new(0, 1.05f, 0), mode: PhysicsBodyMode.Kinematic)], []);
        partialWorld.Initialize(partialDef, partialDef.BodyRestWorldTransforms.ToArray());
        using var psb = partialWorld.CreateSoftBodyBinding([0]);
        Vector3[] deepRest = [new(0, .05f, 0), new(2, .05f, 0)];
        psb.Initialize([new("rope", SoftBodyShape.Rope, [0, 1], deepRest, [], [], [new SoftBodyAnchor(0, 0, true)],
            new() { Margin = .5f, Config = config, Stiffness = [0, 0, 0], Iterations = [0, 1, 0, 0] })], deepRest);
        // Step 1: hardness 0.2 pushes .05 -> .14 (inside .5 margin), driftVelocity removes projection speed, Near gives +(1.05 - .14) = +.91 upward velocity.
        partialWorld.Step(Dt);
        float y1 = psb.Sample()[0].Positions[0].Y;
        float x2Pred = y1 + .91f * Dt;
        float y2Expected = x2Pred + .2f * (.5f - x2Pred);
        // Step 2: move Near rigid to y2Expected so post-Finish Near adds 0; node starts at y1 (.14) still inside .5 margin with +.91 upward velocity.
        partialWorld.SetKinematicTarget(0, Matrix4x4.CreateTranslation(0, y2Expected, 0), Dt);
        partialWorld.Step(Dt);
        float y2 = psb.Sample()[0].Positions[0].Y;
        partialWorld.Step(Dt);
        float y3 = psb.Sample()[0].Positions[0].Y;
        float expectedWithoutVelocity = y2 + .2f * (.5f - y2);
        Assert.True(y3 - expectedWithoutVelocity > .7f * Dt,
            $"Expected separating velocity preserved inside margin, got excess={y3 - expectedWithoutVelocity} vs {Dt}.");
    }

    [Fact]
    public void SweptVertexHitOnFrozenTriangleStopsFastSphere()
    {
        using var owner = Owner(Rigid(new(0, 1, 0), mask: ushort.MaxValue, size: new(.1f)));
        using var control = Owner(Rigid(new(0, 1, 0), mask: ushort.MaxValue, size: new(.1f)));
        using var binding = owner.CreateSoftBodyBinding([]);
        using var silent = control.CreateSoftBodyBinding([]);
        Vector3[] tri = [Vector3.Zero, new(2, 0, -1), new(2, 0, 1)];
        binding.Initialize([new("tri", SoftBodyShape.TriMesh, [0, 1, 2], tri, [0, 1, 2], [], [], Soft(mask: ushort.MaxValue))], tri);
        silent.Initialize([new("tri", SoftBodyShape.TriMesh, [0, 1, 2], tri, [0, 1, 2], [], [], Soft(mask: 0))], tri);
        binding.SetFrozen(true); silent.SetFrozen(true);
        owner.ApplyImpulse(0, -240 * Vector3.UnitY, Vector3.Zero);
        control.ApplyImpulse(0, -240 * Vector3.UnitY, Vector3.Zero);
        owner.Step(Dt); control.Step(Dt);
        Assert.True(control.GetBodyWorldTransform(0).Translation.Y < -.9f);
        Assert.True(owner.GetBodyWorldTransform(0).Translation.Y > 0,
            $"Sphere tunneled through frozen vertex to Y={owner.GetBodyWorldTransform(0).Translation.Y}.");
    }

    [Fact]
    public void ZeroDistanceSphereCenterInsideWideFrozenTriangleResolvesOverlap()
    {
        using var owner = Owner(Rigid(Vector3.Zero, mask: ushort.MaxValue, size: new(.2f)));
        using var binding = owner.CreateSoftBodyBinding([]);
        var cloth = new SoftBodyDefinition("wide", SoftBodyShape.TriMesh, [0, 1, 2], Face, [0, 1, 2], [], [], Soft(mask: ushort.MaxValue));
        binding.Initialize([cloth], Face); binding.SetFrozen(true);
        owner.Step(Dt);
        float y = owner.GetBodyWorldTransform(0).Translation.Y;
        Assert.True(MathF.Abs(y) >= .209f, $"Expected sphere pushed out from zero-distance triangle plane, got Y={y}.");
    }

    [Fact]
    public void DeformingTriangleSweptCrossingOccursAtExactInterpolatedTime()
    {
        var bodies = new[]
        {
            Rigid(new(.5f, .25f, 0), mask: ushort.MaxValue, size: new(.05f)),
            Rigid(new(1, 0, 0), mode: PhysicsBodyMode.Kinematic, size: new(.01f))
        };
        var definition = new CharacterPhysicsDefinition([], bodies, []);
        using var owner = new MmdBepuPhysicsBackend(Vector3.Zero, groundY: null, coupledSoftBodies: true);
        owner.Initialize(definition, definition.BodyRestWorldTransforms.ToArray());
        using var binding = owner.CreateSoftBodyBinding([1]);
        Vector3[] tri = [Vector3.Zero, new(1, 0, 0), new(0, 0, 1)];
        var cloth = new SoftBodyDefinition("deform", SoftBodyShape.TriMesh, [0, 1, 2], tri, [0, 1, 2],
            [0, 2], [new SoftBodyAnchor(0, 1)], Soft(mask: ushort.MaxValue));
        binding.Initialize([cloth], tri);
        owner.SetKinematicTarget(1, Matrix4x4.CreateTranslation(1, 1, 0), Dt);
        owner.Step(Dt);
        var center = owner.GetBodyWorldTransform(0).Translation;
        Assert.True(center.X < .5f && center.Y > .25f,
            $"Expected deforming triangle crossing at t=0.5 to push sphere toward y > x side, got ({center.X}, {center.Y}, {center.Z}).");
    }

    [Fact]
    public void SameSignEndpointsStillDetectSweptTriangleDoubleCrossing()
    {
        var bodies = new[]
        {
            Rigid(new(3f, -3.1f, 0f), mask: ushort.MaxValue, size: new(.05f)),
            Rigid(new(4, -4, 0), mode: PhysicsBodyMode.Kinematic, size: new(.01f))
        };
        var definition = new CharacterPhysicsDefinition([], bodies, []);
        using var owner = new MmdBepuPhysicsBackend(Vector3.Zero, groundY: null, coupledSoftBodies: true);
        owner.Initialize(definition, definition.BodyRestWorldTransforms.ToArray());
        using var binding = owner.CreateSoftBodyBinding([1]);
        Vector3[] tri = [new(0, 0, -2), new(4, -4, 0), new(0, 0, 2)];
        var cloth = new SoftBodyDefinition("sweep", SoftBodyShape.TriMesh, [0, 1, 2], tri, [0, 1, 2],
            [0, 2], [new SoftBodyAnchor(0, 1)], Soft(mask: ushort.MaxValue));
        binding.Initialize([cloth], tri);

        using var control = new MmdBepuPhysicsBackend(Vector3.Zero, groundY: null, coupledSoftBodies: true);
        control.Initialize(definition, definition.BodyRestWorldTransforms.ToArray());
        using var silent = control.CreateSoftBodyBinding([1]);
        silent.Initialize([new("sweep", SoftBodyShape.TriMesh, [0, 1, 2], tri, [0, 1, 2], [0, 2], [new SoftBodyAnchor(0, 1)], Soft(mask: 0))], tri);

        owner.ApplyImpulse(0, new(60, 786, 72), Vector3.Zero);
        control.ApplyImpulse(0, new(60, 786, 72), Vector3.Zero);
        owner.SetKinematicTarget(1, Matrix4x4.CreateTranslation(4, 4, 0), Dt);
        control.SetKinematicTarget(1, Matrix4x4.CreateTranslation(4, 4, 0), Dt);
        owner.Step(Dt);
        control.Step(Dt);

        float diff = Vector3.Distance(owner.GetBodyWorldTransform(0).Translation, control.GetBodyWorldTransform(0).Translation);
        Assert.True(diff > 1e-5f, $"Same-sign double crossing missed contact; diff={diff}.");
    }

    [Fact]
    public void SweptHitOnPinnedVertexWithKinematicRigidFallsBackToDiscreteTriangleContact()
    {
        var kinematic = Rigid(new(0, 1f, 1f), mode: PhysicsBodyMode.Kinematic, mask: ushort.MaxValue, size: new(.5f));
        var definition = new CharacterPhysicsDefinition([], [kinematic], []);
        using var owner = new MmdBepuPhysicsBackend(Vector3.Zero, groundY: null, coupledSoftBodies: true);
        owner.Initialize(definition, definition.BodyRestWorldTransforms.ToArray());
        using var binding = owner.CreateSoftBodyBinding([]);
        Vector3[] tri = [Vector3.Zero, new(-1, 0, -1), new(1, 0, -1)];
        var settings = Soft(mask: ushort.MaxValue);
        // Kinematic sphere sweeps through pinned vertex (0,0,0) at t=1/1.3 (effective inverse mass = 0),
        // ending at (0, -0.3f, -0.3f) where it overlaps the triangle interior near free vertices 1 & 2.
        var cloth = new SoftBodyDefinition("pinned-tip", SoftBodyShape.TriMesh, [0, 1, 2], tri, [0, 1, 2], [0], [], settings);
        binding.Initialize([cloth], tri);
        owner.SetKinematicTarget(0, Matrix4x4.CreateTranslation(0, -.3f, -.3f), Dt);
        owner.Step(Dt);
        var nodes = binding.Sample()[0].Positions;
        Assert.Equal(Vector3.Zero, nodes[0]);
        Assert.True(nodes[1].Y > .01f && nodes[2].Y > .01f,
            $"Discrete fallback skipped free vertices after zero-mass swept tip hit: y1={nodes[1].Y}, y2={nodes[2].Y}.");
    }

    [Fact]
    public void RotatingFaceSweptCrossingProducesNonZeroResponseEvenWhenEndCenterIsOutsideEndPlane()
    {
        var bodies = new[]
        {
            Rigid(new(.5f, .4f, 0), mask: ushort.MaxValue, size: new(.05f)),
            Rigid(new(2f, .2f, 0), mode: PhysicsBodyMode.Kinematic, size: new(.01f))
        };
        var definition = new CharacterPhysicsDefinition([], bodies, []);
        using var owner = new MmdBepuPhysicsBackend(Vector3.Zero, groundY: null, coupledSoftBodies: true);
        owner.Initialize(definition, definition.BodyRestWorldTransforms.ToArray());
        using var binding = owner.CreateSoftBodyBinding([1]);
        Vector3[] tri = [new(0, 0, -2), new(2f, .2f, 0), new(0, 0, 2)];
        binding.Initialize([new("rotating", SoftBodyShape.TriMesh, [0, 1, 2], tri, [0, 1, 2], [0, 2],
            [new SoftBodyAnchor(0, 1)], Soft(mask: ushort.MaxValue))], tri);

        using var control = new MmdBepuPhysicsBackend(Vector3.Zero, groundY: null, coupledSoftBodies: true);
        control.Initialize(definition, definition.BodyRestWorldTransforms.ToArray());
        using var silent = control.CreateSoftBodyBinding([1]);
        silent.Initialize([new("rotating", SoftBodyShape.TriMesh, [0, 1, 2], tri, [0, 1, 2], [0, 2],
            [new SoftBodyAnchor(0, 1)], Soft(mask: 0))], tri);

        owner.ApplyImpulse(0, new(0, -120, 0), Vector3.Zero);
        control.ApplyImpulse(0, new(0, -120, 0), Vector3.Zero);
        // Flip vertex b across X so the face normal rotates through >90 deg, placing the step-end sphere
        // outside the step-end plane normal while having crossed the interpolated interior around t~0.25.
        owner.SetKinematicTarget(1, Matrix4x4.CreateTranslation(-.5f, .2f, 0), Dt);
        control.SetKinematicTarget(1, Matrix4x4.CreateTranslation(-.5f, .2f, 0), Dt);
        owner.Step(Dt);
        control.Step(Dt);

        float diff = Vector3.Distance(owner.GetBodyWorldTransform(0).Translation, control.GetBodyWorldTransform(0).Translation);
        Assert.True(diff > .01f, $"Rotating swept crossing produced no response; diff={diff}.");
    }

    [Fact]
    public void DriftOnlyAnchorConservesLinearMomentumAcrossSoftAndRigid()
    {
        var body = Rigid(Vector3.Zero, mass: 1);
        var definition = new CharacterPhysicsDefinition([], [body], []);
        using var owner = new MmdBepuPhysicsBackend(Vector3.Zero, groundY: null, coupledSoftBodies: true);
        owner.Initialize(definition, definition.BodyRestWorldTransforms.ToArray());
        using var binding = owner.CreateSoftBodyBinding([0]);
        var config = Soft().Config.ToArray();
        config[0] = 1f; config[1] = 0f; config[11] = 1f;
        Vector3[] rest = [Vector3.Zero, 10 * Vector3.UnitY];
        var rope = new SoftBodyDefinition("drift-anchor", SoftBodyShape.Rope, [0, 1], rest, [], [],
            [new SoftBodyAnchor(0, 0)], new()
            {
                Mass = 2,
                Margin = .01f,
                CollisionMask = 0,
                Config = config,
                Stiffness = [0, 0, 0],
                Iterations = [0, 0, 1, 0]
            });
        binding.Initialize([rope], rest);
        owner.ApplyImpulse(0, 2 * Vector3.UnitX, Vector3.Zero);

        owner.Step(Dt);
        float x1 = owner.GetBodyWorldTransform(0).Translation.X;
        float sx1 = binding.Sample()[0].Positions[0].X;
        owner.Step(Dt);
        float rigidSpeed = (owner.GetBodyWorldTransform(0).Translation.X - x1) / Dt;
        float softSpeed = (binding.Sample()[0].Positions[0].X - sx1) / Dt;
        Assert.InRange(MathF.Abs(rigidSpeed - 1f), 0, 1e-4f);
        Assert.InRange(MathF.Abs(softSpeed - 1f), 0, 1e-4f);
        Assert.InRange(MathF.Abs(rigidSpeed + softSpeed - 2f), 0, 1e-4f);
    }

    [Fact]
    public void SweptSphereCrossingFrozenFaceAcquiresZeroSpuriousTorque()
    {
        var sphere = Rigid(new(0, 1, 0), mask: ushort.MaxValue, size: new(.1f)) with { Friction = 0 };
        using var owner = Owner(sphere);
        using var binding = owner.CreateSoftBodyBinding([]);
        var settings = Soft(mask: ushort.MaxValue);
        var zeroFriction = settings.Config.ToArray();
        zeroFriction[6] = 0;
        var cloth = new SoftBodyDefinition("floor", SoftBodyShape.TriMesh, [0, 1, 2], Face, [0, 1, 2], [], [],
            settings with { Config = zeroFriction });
        binding.Initialize([cloth], Face);
        binding.SetFrozen(true);

        owner.ApplyImpulse(0, new(120, -240, 0), Vector3.Zero);
        owner.Step(Dt);
        var pose = owner.GetBodyWorldTransform(0);
        Assert.True(pose.Translation.Y > 0, $"Sphere crossed frozen floor to Y={pose.Translation.Y}.");
        Assert.True(MathF.Abs(pose.M12) < 1e-5f && MathF.Abs(pose.M13) < 1e-5f && MathF.Abs(pose.M23) < 1e-5f,
            $"Frictionless swept hit generated spurious rotation: M12={pose.M12}, M13={pose.M13}, M23={pose.M23}.");
    }

    [Fact]
    public void SweptFaceContinuesToLaterValidRootAfterZeroMassPinnedEdgeRoot()
    {
        var bodies = new[]
        {
            Rigid(new(.25f, -.1875f, -.25f), mode: PhysicsBodyMode.Kinematic, mask: ushort.MaxValue, size: new(.05f)),
            Rigid(new(0, 0, 1), mode: PhysicsBodyMode.Kinematic, size: new(.01f))
        };
        var definition = new CharacterPhysicsDefinition([], bodies, []);
        Vector3[] tri = [Vector3.Zero, Vector3.UnitX, Vector3.UnitZ];
        var settings = Soft(mask: ushort.MaxValue) with { Margin = .01f };

        using var owner = new MmdBepuPhysicsBackend(Vector3.Zero, groundY: null, coupledSoftBodies: true);
        owner.Initialize(definition, definition.BodyRestWorldTransforms.ToArray());
        using var binding = owner.CreateSoftBodyBinding([1]);
        binding.Initialize([new("multi-root", SoftBodyShape.TriMesh, [0, 1, 2], tri, [0, 1, 2],
            [0, 1], [new SoftBodyAnchor(0, 2)], settings)], tri);

        using var control = new MmdBepuPhysicsBackend(Vector3.Zero, groundY: null, coupledSoftBodies: true);
        control.Initialize(definition, definition.BodyRestWorldTransforms.ToArray());
        using var silent = control.CreateSoftBodyBinding([1]);
        silent.Initialize([new("multi-root", SoftBodyShape.TriMesh, [0, 1, 2], tri, [0, 1, 2],
            [0, 1], [new SoftBodyAnchor(0, 2)], settings with { CollisionMask = 0 })], tri);

        owner.SetKinematicTarget(0, Matrix4x4.CreateTranslation(.25f, .5625f, .75f), Dt);
        control.SetKinematicTarget(0, Matrix4x4.CreateTranslation(.25f, .5625f, .75f), Dt);
        owner.SetKinematicTarget(1, Matrix4x4.CreateTranslation(0, 1, 1), Dt);
        control.SetKinematicTarget(1, Matrix4x4.CreateTranslation(0, 1, 1), Dt);
        owner.Step(Dt);
        control.Step(Dt);

        float diff = Vector3.Distance(binding.Sample()[0].Positions[2], silent.Sample()[0].Positions[2]);
        Assert.True(diff > .02f, $"SweptFace aborted on zero-mass root at t=0.25 instead of handling t=0.75; diff={diff}.");
    }

    [Fact]
    public void SweptSphereWithFrictionAcquiresRollingTorque()
    {
        (Matrix4x4 AfterHit, Matrix4x4 Integrated) StepDiagonal(float friction)
        {
            var sphere = Rigid(new(0, 1, 0), mask: ushort.MaxValue, size: new(.1f)) with { Friction = friction };
            using var owner = Owner(sphere);
            using var binding = owner.CreateSoftBodyBinding([]);
            var settings = Soft(mask: ushort.MaxValue);
            var config = settings.Config.ToArray();
            config[6] = friction;
            var cloth = new SoftBodyDefinition("floor", SoftBodyShape.TriMesh, [0, 1, 2], Face, [0, 1, 2], [], [],
                settings with { Config = config });
            binding.Initialize([cloth], Face);
            binding.SetFrozen(true);

            owner.ApplyImpulse(0, new(12, -240, 0), Vector3.Zero);
            owner.Step(Dt);
            var afterHit = owner.GetBodyWorldTransform(0);
            owner.Step(Dt);
            return (afterHit, owner.GetBodyWorldTransform(0));
        }

        var (afterHit, pose) = StepDiagonal(1);
        var (_, controlPose) = StepDiagonal(0);
        float spinZ = MathF.Atan2(pose.M12, pose.M11);
        Assert.True(afterHit.Translation.Y > 0, $"Sphere crossed frozen floor to Y={afterHit.Translation.Y}.");
        Assert.True(spinZ < -.01f, $"Frictional swept hit failed to acquire negative Z rolling spin: spinZ={spinZ}.");
        Assert.True(pose.Translation.X < controlPose.Translation.X - .01f,
            $"Frictional swept hit did not slow horizontal travel: X={pose.Translation.X}, controlX={controlPose.Translation.X}.");
    }
}
