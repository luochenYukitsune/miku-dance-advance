// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Runtime.CompilerServices;
using Yukiori.Physics;
using Yukiori.Physics.Bepu;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class ManagedCoupledBindingTests
{
    private const float Dt = 1f / 120;

    private static MmdBepuPhysicsBackend Owner(Vector3 gravity, params PhysicsBodyDefinition[] bodies)
    {
        var owner = new MmdBepuPhysicsBackend(gravity, groundY: null, coupledSoftBodies: true);
        var definition = new CharacterPhysicsDefinition([], bodies, []);
        owner.Initialize(definition, definition.BodyRestWorldTransforms.ToArray());
        return owner;
    }

    private static PhysicsBodyDefinition Sphere(Vector3 center, ushort mask = 0, PhysicsBodyMode mode = PhysicsBodyMode.Dynamic)
        => new("rigid", -1, PhysicsShapeKind.Sphere, new(.2f), center, Vector3.Zero, 1, 0, 0, 0, .3f, 0, mask, mode);

    private static SoftBodyDefinition Cloth(int flags, int first = 0, ushort mask = 0, bool pin = false)
        => new("surface", SoftBodyShape.TriMesh, [first, first + 1, first + 2],
            [new(-4, -8, -4), new(0, -8, 4), new(4, -8, -4)], [0, 1, 2], pin ? [first] : [], [],
            new() { Flags = flags, ClusterCount = 1, Margin = .03f, CollisionMask = mask });

    [Fact]
    public void BindingReservesLiveSlotsThroughFailedCandidatesAndOwnerReplacementInvalidatesIt()
    {
        var rigid = Sphere(Vector3.UnitY);
        using var owner = Owner(Vector3.Zero, rigid);
        var binding = owner.CreateSoftBodyBinding([0]);
        Assert.Throws<InvalidOperationException>(() => binding.Sample());
        Assert.Throws<InvalidOperationException>(() => owner.RemoveBody(0));
        var cloth = Cloth(0);
        Assert.Throws<ArgumentException>(() => binding.Initialize([cloth], []));
        Assert.Throws<InvalidOperationException>(() => owner.RemoveBody(0));
        var targets = cloth.Positions.ToArray();
        binding.Initialize([cloth], targets);
        Assert.Throws<ArgumentException>(() => owner.Initialize(new([], [rigid], []), [Matrix4x4.CreateScale(2)]));
        Assert.Equal(targets, binding.Sample()[0].Positions);
        owner.Initialize(new([], [rigid], []), [Matrix4x4.Identity]);
        Assert.Throws<ObjectDisposedException>(() => binding.SetFrozen(true));
        binding.Dispose();
        using var replacement = owner.CreateSoftBodyBinding([0]);
        replacement.Dispose();
        owner.RemoveBody(0);
    }

    [Fact]
    public void DisposedBindingReleasesTheBorrowedOwnerAndAttachedDefinitions()
    {
        var (binding, weakOwner, weakDefinition) = Detached();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        Assert.False(weakOwner.IsAlive);
        Assert.False(weakDefinition.IsAlive);
        Assert.Throws<ObjectDisposedException>(() => binding.Sample());
        binding.Dispose();
        GC.KeepAlive(binding);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (ICharacterSoftBodyBinding Binding, WeakReference Owner, WeakReference Definition) Detached()
    {
        var owner = Owner(Vector3.Zero);
        var binding = owner.CreateSoftBodyBinding([]);
        var cloth = Cloth(0);
        binding.Initialize([cloth], cloth.Positions.ToArray());
        binding.SetFrozen(true);
        owner.Dispose();
        return (binding, new(owner), new(cloth));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void ProjectedFrozenSurfaceAndRebaseRetainExactUnadvancedHistory(int flags)
    {
        using var owner = Owner(new(0, -9.8f, 0));
        using var control = Owner(new(0, -9.8f, 0));
        using var binding = owner.CreateSoftBodyBinding([]);
        using var reference = control.CreateSoftBodyBinding([]);
        var cloth = Cloth(flags, pin: true);
        var targets = cloth.Positions.ToArray();
        binding.Initialize([cloth], targets);
        reference.Initialize([cloth], targets);
        targets[0] += new Vector3(.5f, .75f, .25f);
        reference.SetTargets(targets);
        binding.SetTargets(targets);
        Assert.Equal(targets[0], binding.Sample()[0].Positions[0]);
        for (int i = 0; i < 8; i++) { owner.Step(Dt); control.Step(Dt); }

        var projected = new[] { new Vector3(1, 2, 3), new(1, 2, 3), new(1, 2, 3) };
        binding.ValidateFrozenCollisionSurface(projected);
        binding.SetFrozen(true);
        binding.SetFrozenCollisionSurface(projected);
        Assert.All(binding.Sample()[0].Normals, n => Assert.Equal(Vector3.Zero, n));
        binding.SetTargets(cloth.Positions.ToArray());
        var delta = Matrix4x4.CreateRotationY(.6f) * Matrix4x4.CreateTranslation(3, 1, -2);
        binding.Rebase(delta);
        reference.Rebase(delta);
        var projectedWorld = projected.Select(p => Vector3.Transform(p, delta)).ToArray();
        for (int i = 0; i < 6; i++) owner.Step(Dt);
        Assert.Equal(projectedWorld, binding.Sample()[0].Positions);
        binding.SetFrozen(false);
        for (int i = 0; i < 12; i++)
        {
            Assert.Equal(reference.Sample()[0].Positions, binding.Sample()[0].Positions);
            owner.Step(Dt); control.Step(Dt);
        }
    }

    [Fact]
    public void SurfaceAndTargetBatchesRejectTheirLastComponentBeforePublishingTheirFirst()
    {
        using var owner = Owner(Vector3.Zero);
        using var binding = owner.CreateSoftBodyBinding([]);
        var first = Cloth(0, pin: true);
        var second = Cloth(0, first: 5, pin: true);
        Vector3[] points = [.. first.Positions, Vector3.Zero, Vector3.Zero, .. second.Positions];
        binding.Initialize([first, second], points);
        var bad = points.ToArray();
        bad[0] += Vector3.UnitX;
        bad[7] = new(float.NaN, 0, 0);
        Assert.Throws<ArgumentException>(() => binding.SetTargets(bad));
        Assert.Throws<ArgumentException>(() => binding.Initialize([first, second], bad));
        Assert.Throws<ArgumentException>(() => binding.ValidateFrozenCollisionSurface(bad));
        Assert.Equal(points[0], binding.Sample()[0].Positions[0]);
        Assert.Throws<InvalidOperationException>(() => binding.SetFrozenCollisionSurface(points));
        binding.SetFrozen(true);
        bad[5] = Vector3.Zero;
        bad[6] = new(1e30f, 0, 0);
        bad[7] = new(0, 0, 1e30f);
        Assert.Throws<ArgumentException>(() => binding.SetFrozenCollisionSurface(bad));
        Assert.Throws<ArgumentException>(() => binding.Rebase(Matrix4x4.CreateScale(2)));
        Assert.Equal(first.Positions.ToArray(), binding.Sample()[0].Positions);
        Assert.Equal(second.Positions.ToArray(), binding.Sample()[1].Positions);

        binding.Initialize([first], points);
        var projected = first.Positions.Select(p => p + Vector3.UnitY).ToArray();
        binding.SetFrozenCollisionSurface(projected);
        Assert.Equal(projected, binding.Sample()[0].Positions);
        binding.SetFrozen(false);
        Assert.Equal(first.Positions.ToArray(), binding.Sample()[0].Positions);
    }

    [Fact]
    public void ActorLocalNearCommandsFollowOriginalInterleavedRecordsAfterGrouping()
    {
        using var owner = Owner(Vector3.Zero, Sphere(new(10, 0, 0)), Sphere(Vector3.Zero));
        using var binding = owner.CreateSoftBodyBinding([1, 0]);
        SoftBodyDefinition Part(string name, int[] ids, int target)
            => new(name, SoftBodyShape.Rope, ids, ids.Select(id => new Vector3(id, 3, 0)), [], ids, [new(0, target, true)],
                new() { CollisionMask = 0 });
        var points = Enumerable.Range(0, 10).Select(id => new Vector3(id, 3, 0)).ToArray();
        binding.Initialize([Part("A0", [9, 8], 9), Part("B", [6, 5], 6), Part("A1", [8, 1], 1)], points);
        Assert.Contains(binding.Diagnostics, d => d.Contains("multiple pull") && d.Contains("A1"));
        owner.Step(Dt);
        Assert.Equal(points[1], owner.GetBodyWorldTransform(1).Translation);
        Assert.Equal(new Vector3(10, 0, 0), owner.GetBodyWorldTransform(0).Translation);
        Assert.Equal(5, binding.Sample().Sum(s => s.VertexIndices.Length));

        binding.SetFrozen(true);
        owner.ResetBody(1, Matrix4x4.CreateTranslation(2, 3, 0));
        owner.Step(Dt);
        Assert.Equal(new Vector3(2, 3, 0), owner.GetBodyWorldTransform(1).Translation);
    }

    [Fact]
    public void KinematicNearExecutesRepeatedAuthoredCommandsOncePerOwnerStep()
    {
        using var owner = Owner(Vector3.Zero, Sphere(Vector3.Zero, mode: PhysicsBodyMode.Kinematic));
        using var binding = owner.CreateSoftBodyBinding([0]);
        Vector3[] targets = [new(2, 0, 0), new(3, 0, 0)];
        var rope = new SoftBodyDefinition("duplicate Near", SoftBodyShape.Rope, [0, 1], targets, [], [],
            [new(0, 0, true), new(0, 0, true)], new() { CollisionMask = 0, Iterations = [0, 0, 0, 0] });
        binding.Initialize([rope], targets);
        owner.Step(Dt);
        Assert.Equal(targets, binding.Sample()[0].Positions);
        _ = binding.Sample();
        owner.Step(Dt);
        Assert.InRange(Math.Abs(binding.Sample()[0].Positions[0].X - (2 - 4 * Dt)), 0, 1e-6f);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void InteriorOfWideProjectedFrozenFaceStopsAnUnmappedRigid(int flags)
    {
        var rigid = Sphere(new(0, .8f, 0), ushort.MaxValue);
        using var owner = Owner(new(0, -9.8f, 0), rigid);
        using var masked = Owner(new(0, -9.8f, 0), rigid);
        using var original = Owner(new(0, -9.8f, 0), rigid);
        using var live = owner.CreateSoftBodyBinding([]);
        using var silent = masked.CreateSoftBodyBinding([]);
        using var old = original.CreateSoftBodyBinding([]);
        var cloth = Cloth(flags, mask: ushort.MaxValue);
        var rest = cloth.Positions.ToArray();
        live.Initialize([cloth], rest);
        silent.Initialize([Cloth(flags, mask: 0)], rest);
        old.Initialize([cloth], rest);
        live.SetFrozen(true); silent.SetFrozen(true); old.SetFrozen(true);
        var projected = rest.Select(p => p + 8 * Vector3.UnitY).ToArray();
        live.SetFrozenCollisionSurface(projected);
        silent.SetFrozenCollisionSurface(projected);
        for (int i = 0; i < 70; i++) { owner.Step(Dt); masked.Step(Dt); original.Step(Dt); }
        Assert.Equal(masked.GetBodyWorldTransform(0), original.GetBodyWorldTransform(0));
        Assert.True(masked.GetBodyWorldTransform(0).M42 < -.5f);
        Assert.True(owner.GetBodyWorldTransform(0).M42 >= .18f);
        Assert.Equal(projected, live.Sample()[0].Positions);
    }

    [Fact]
    public void MultipleNearDiagnosticsIgnoreZeroMassBodiesWhileKeepingTemporarilyFrozenDynamicOnes()
    {
        var zeroMass = new PhysicsBodyDefinition("zero", -1, PhysicsShapeKind.Sphere, new(.2f), Vector3.Zero,
            Vector3.Zero, 0, 0, 0, 0, .3f, 0, 0, PhysicsBodyMode.Dynamic);
        var frozenDynamic = Sphere(new(2, 0, 0), mode: PhysicsBodyMode.Dynamic);
        using var owner = Owner(Vector3.Zero, zeroMass, frozenDynamic);
        owner.SetBodyKinematic(1, true);
        using var binding = owner.CreateSoftBodyBinding([0, 1]);
        var zeroRope = new SoftBodyDefinition("zero-near", SoftBodyShape.Rope, [0, 1],
            [Vector3.Zero, Vector3.UnitX], [], [], [new SoftBodyAnchor(0, 0, true), new SoftBodyAnchor(0, 1, true)], new() { CollisionMask = 0 });
        var frozenRope = new SoftBodyDefinition("frozen-near", SoftBodyShape.Rope, [2, 3],
            [new(2, 0, 0), new(3, 0, 0)], [], [], [new SoftBodyAnchor(1, 2, true), new SoftBodyAnchor(1, 3, true)], new() { CollisionMask = 0 });
        binding.Initialize([zeroRope, frozenRope], [Vector3.Zero, Vector3.UnitX, new(2, 0, 0), new(3, 0, 0)]);
        Assert.Single(binding.Diagnostics);
        Assert.Contains("frozen-near", binding.Diagnostics[0]);
        Assert.DoesNotContain(binding.Diagnostics, d => d.Contains("zero-near"));
    }
}
