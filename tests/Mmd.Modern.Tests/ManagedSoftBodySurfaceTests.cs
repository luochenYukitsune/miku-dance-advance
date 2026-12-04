using System.Numerics;
using Mmd.Modern.Physics;
using Mmd.Modern.Physics.Bepu;
using Xunit;

namespace Mmd.Modern.Tests;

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
}
