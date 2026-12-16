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

public sealed class ManagedCoupledWorldTests
{
    private const float Dt = 1f / 120;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnExternalRopeLandsOnTheDeformedFrozenSurfaceOnlyWhenMasksMatch(bool collide)
    {
        using var world = new MmdBepuPhysicsBackend(new Vector3(0, -9.8f, 0), null, coupledSoftBodies: true);
        world.Initialize(new([], [], []), []);
        using var floor = world.CreateSoftBodyBinding([]);
        using var rope = world.CreateSoftBodyBinding([]);
        Vector3[] tri = [new(-3, 0, -2), new(0, 0, 3), new(3, 0, -2)];
        var cloth = new SoftBodyDefinition("surface", SoftBodyShape.TriMesh, [0, 1, 2], tri, [0, 1, 2], [], [],
            new() { Group = 1, CollisionMask = collide ? (ushort)4 : (ushort)0, Margin = .03f });
        floor.Initialize([cloth], tri);
        floor.SetFrozen(true);
        var lifted = tri.Select(v => v + Vector3.UnitY).ToArray();
        floor.SetFrozenCollisionSurface(lifted);
        Vector3[] edge = [new(-.1f, 1.6f, 0), new(.1f, 1.6f, 0)];
        // Global IDs in another character's binding intentionally overlap the floor IDs.
        rope.Initialize([new("rope", SoftBodyShape.Rope, [0, 1], edge, [], [], [],
            new() { Group = 2, CollisionMask = 2, Margin = .02f })], edge);
        for (int step = 0; step < 120; step++) world.Step(Dt);
        foreach (var point in rope.Sample()[0].Positions)
        {
            if (collide) Assert.InRange(point.Y, 1.0498f, 1.0502f);
            else Assert.True(point.Y < .5f);
        }
        Assert.Equal(lifted, floor.Sample()[0].Positions);
        floor.SetFrozen(false);
        Assert.Equal(tri, floor.Sample()[0].Positions);
    }

    [Fact]
    public void AnUnrepresentableNumericalStepRequiresAFreshOwnerInitialization()
    {
        using var world = new MmdBepuPhysicsBackend(Vector3.Zero, null, coupledSoftBodies: true);
        world.Initialize(new([], [], []), []);
        using var old = world.CreateSoftBodyBinding([]);
        Vector3[] points = [Vector3.Zero, Vector3.UnitX];
        var particles = new SoftBodyDefinition("free fall", SoftBodyShape.Rope, [0, 1], points, [], [], [],
            new() { CollisionMask = 0, Iterations = [0, 0, 0, 0] });
        old.Initialize([particles], points);
        // With zero damping and no constraints, velocity equals g*t. It exceeds float storage
        // after one simulated second at this finite acceleration.
        world.SetGravity(new Vector3(0, float.MaxValue, 0));
        Assert.Throws<ArgumentException>(() =>
        {
            for (int i = 0; i < 240; i++) world.Step(Dt);
        });
        Assert.Throws<InvalidOperationException>(() => world.Step(Dt));
        world.SetGravity(Vector3.Zero);
        world.Initialize(new([], [], []), []);
        Assert.Throws<ObjectDisposedException>(() => old.Sample());
        using var fresh = world.CreateSoftBodyBinding([]);
        fresh.Initialize([particles], points);
        world.Step(Dt);
        Assert.Equal(points, fresh.Sample()[0].Positions);
    }
}
