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

public sealed class ManagedSoftBodySurfaceTests
{
    [Theory]
    [InlineData(0f, 1f, .005f, 0f)]
    [InlineData(1f, 1f, .025f, 0f)]
    [InlineData(1f, 0f, .005f, 2.4f)]
    public void ClusterSoftContactSeparatesPositionDriftFromVelocityBias(float hardness, float split, float expectedY, float expectedSpeed)
    {
        SoftBodySettings Material() => new() { Flags = 2, Margin = .0125f, ClusterConfig = [1, 1, hardness, 1, 1, split] };
        Vector3[] plane = [new(-2, 0, -1), new(0, 0, 1), new(2, 0, -1)];
        var face = new SoftBodyDefinition("surface", SoftBodyShape.TriMesh, [0, 1, 2], plane, [0, 1, 2], [0, 1, 2], [], Material());
        var rope = new SoftBodyDefinition("nodes", SoftBodyShape.Rope, [3, 4], [new(-.1f, .005f, 0), new(.1f, .005f, 0)], [], [], [], Material());
        var surface = new SoftBodyMesh(SoftBodyComponent.Build([face])[0], default);
        var points = new SoftBodyMesh(SoftBodyComponent.Build([rope])[0], default);
        SoftBodySurface.Collide(surface, points, 1f / 120);
        for (int i = 0; i < points.Ids.Length; i++)
        {
            Assert.InRange(Math.Abs(points.Positions[i].Y - expectedY), 0, 1e-6f);
            Assert.InRange(Math.Abs(points.Velocities[i].Y - expectedSpeed), 0, 1e-5f);
        }
    }

    [Fact]
    public void FailedLastComponentRestoresEarlierParticlesAndMomentum()
    {
        Vector3[] targets = [new(0, 2, 0), new(1, 2, 0), new(5, 3, 0), new(6, 3, 0), new(5, 4, 0)];
        var free = new SoftBodyDefinition("free", SoftBodyShape.Rope, [0, 1], targets[..2],
            [], [], [], new() { CollisionMask = 0 });
        var pinned = new SoftBodyDefinition("driven", SoftBodyShape.TriMesh, [2, 3, 4], targets[2..],
            [0, 1, 2], [2, 3, 4], [], new() { CollisionMask = 0 });
        using var test = new MmdBepuSoftBodyBackend(groundY: null);
        using var reference = new MmdBepuSoftBodyBackend(groundY: null);
        foreach (var world in new[] { test, reference })
        {
            world.Initialize([free, pinned], []);
            world.Reset(targets, []);
            world.Step(1f / 30, targets, []);
        }
        var extreme = targets.ToArray();
        extreme[3].X = float.MaxValue;
        extreme[4].Y = float.MaxValue;
        Assert.Throws<ArgumentException>(() => test.Step(1f / 30, extreme, []));
        for (int i = 0; i < 2; i++) Assert.Equal(reference.Sample()[i].Positions, test.Sample()[i].Positions);
        test.Step(1f / 30, targets, []);
        reference.Step(1f / 30, targets, []);
        for (int i = 0; i < 2; i++) Assert.Equal(reference.Sample()[i].Positions, test.Sample()[i].Positions);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void SeparateRopeHitsTheInteriorOfAWideClothTriangleWhenBothMasksAllowIt(bool hitRope, bool hitCloth)
    {
        Vector3[] positions = [new(-4, 0, -3), new(0, 0, 3), new(4, 0, -3), new(-.1f, .6f, 0), new(.1f, .6f, 0)];
        var cloth = new SoftBodyDefinition("pinned face", SoftBodyShape.TriMesh, [0, 1, 2], positions[..3],
            [0, 1, 2], [0, 1, 2], [], new() { Group = 1, CollisionMask = hitRope ? (ushort)4 : (ushort)0, Margin = .03f });
        var rope = new SoftBodyDefinition("falling edge", SoftBodyShape.Rope, [3, 4], positions[3..],
            [], [], [], new() { Group = 2, CollisionMask = hitCloth ? (ushort)2 : (ushort)0, Margin = .02f });
        using var backend = new MmdBepuSoftBodyBackend(new Vector3(0, -9.8f, 0), groundY: null);
        backend.Initialize([cloth, rope], []);
        backend.Reset(positions, []);
        for (int step = 0; step < 120; step++) backend.Step(1f / 120, positions, []);
        var result = backend.Sample();
        Assert.Equal(positions[..3], result[0].Positions);
        foreach (var point in result[1].Positions)
        {
            if (hitRope && hitCloth) Assert.InRange(point.Y, .0499f, .0501f);
            else Assert.True(point.Y < -.5f, $"Unfiltered free-fall control ended at {point.Y}.");
        }
    }

    [Fact]
    public void LargeOverlappingMeshesResolveLocalContactsThroughSpatialBroadphase()
    {
        SoftBodyMesh Grid(int idOffset, Vector3 origin, float zShift, bool pinned)
        {
            const int n = 40;
            var pos = new Vector3[n * n];
            for (int r = 0; r < n; ++r)
                for (int c = 0; c < n; ++c)
                    pos[r * n + c] = origin + new Vector3(c * .1f, 0, r * .1f + zShift);
            var tris = new int[(n - 1) * (n - 1) * 6];
            int k = 0;
            for (int r = 0; r < n - 1; ++r)
                for (int c = 0; c < n - 1; ++c)
                {
                    int i = r * n + c;
                    tris[k++] = i; tris[k++] = i + 1; tris[k++] = i + n;
                    tris[k++] = i + 1; tris[k++] = i + n + 1; tris[k++] = i + n;
                }
            var pins = pinned ? Enumerable.Range(idOffset, pos.Length) : Enumerable.Empty<int>();
            var def = new SoftBodyDefinition($"grid-{idOffset}", SoftBodyShape.TriMesh, Enumerable.Range(idOffset, pos.Length),
                pos, tris, pins, [], new() { Margin = .05f });
            return new(SoftBodyComponent.Build([def])[0], default);
        }

        var floor = Grid(0, Vector3.Zero, 0, pinned: true);
        var upper = Grid(2000, new(3.75f, .01f, 3.75f), 0, pinned: false);
        SoftBodySurface.Collide(floor, upper, 1f / 120);
        Assert.InRange(upper.Positions[0].Y, .0999f, .1001f);
        Assert.InRange(upper.Positions[^1].Y, .0099f, .0101f);
    }

    [Theory]
    [InlineData(0f, -.2f, -5f, true)]
    [InlineData(0f, .2f, 5f, false)]
    [InlineData(0f, 0f, -5f, true)]
    [InlineData(0f, 0f, 5f, false)]
    public void ZeroMarginEndpointContactsBlockEnteringAndRestingWhileAllowingSeparation(float prevY, float endY, float velY, bool blocked)
    {
        Vector3[] plane = [new(-2, 0, -1), new(0, 0, 1), new(2, 0, -1)];
        var surfaceDef = new SoftBodyDefinition("surface", SoftBodyShape.TriMesh, [0, 1, 2], plane, [0, 1, 2], [0, 1, 2], [], new() { Margin = 0 });
        var pointDef = new SoftBodyDefinition("node", SoftBodyShape.Rope, [3, 4], [new(0, prevY, 0), new(.2f, prevY, 0)], [], [4], [], new() { Margin = 0 });
        var surface = new SoftBodyMesh(SoftBodyComponent.Build([surfaceDef])[0], default);
        var point = new SoftBodyMesh(SoftBodyComponent.Build([pointDef])[0], default);
        point.Previous[0] = new(0, prevY, 0);
        point.Positions[0] = new(0, endY, 0);
        point.Velocities[0] = new(0, velY, 0);

        SoftBodySurface.Collide(surface, point, 1f / 120);
        if (blocked)
        {
            Assert.InRange(point.Positions[0].Y, -1e-5f, 1e-5f);
            Assert.True(point.Velocities[0].Y >= -1e-5f, $"Expected non-negative normal velocity, got {point.Velocities[0].Y}.");
        }
        else
        {
            Assert.Equal(endY, point.Positions[0].Y);
            Assert.Equal(velY, point.Velocities[0].Y);
        }
    }
}
