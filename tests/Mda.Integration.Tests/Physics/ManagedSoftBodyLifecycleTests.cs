// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using Yukiori.Physics;
using Yukiori.Physics.Bepu;
using Yukiori.Physics.Bullet;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class ManagedSoftBodyLifecycleTests(ITestOutputHelper output)
{
    private const float Dt = 1f / 120;
    private static readonly Vector3 Gravity = new(0, -9.8f, 0);

    [Fact]
    public void SharingAnIdTransmitsTensionAcrossMaterialsWhileCoincidentDistinctIdsStayIndependent()
    {
        float[] ends = new float[2];
        for (int variant = 0; variant < ends.Length; ++variant)
        {
            bool shared = variant == 0;
            Vector3[] targets = [new(-1, 2, 0), new(0, 2, 0), new(1, 2, 0), new(0, 2, 0)];
            SoftBodyDefinition Rope(int a, int b, int[] pins) => new("part", SoftBodyShape.Rope,
                [a, b], [targets[a], targets[b]], [], pins, [], new());
            using var world = new MmdBepuSoftBodyBackend(Vector3.Zero, null);
            world.Initialize([Rope(0, 1, [0]), Rope(shared ? 1 : 3, 2, [])], []);
            world.Reset(targets, []);
            for (int step = 1; step <= 120; step++)
            {
                targets[0].X = -1 - Math.Min(step / 60f, 1);
                world.Step(Dt, targets, []);
                var nodes = Nodes(world);
                Assert.Equal(shared ? 3 : 4, nodes.Count);
                Assert.Equal(targets[0], nodes[0]);
            }
            ends[variant] = Nodes(world)[2].X;
        }
        Assert.True(ends[0] < .5f, $"A unit pin displacement did not reach the second material: {ends[0]}");
        Assert.Equal(1, ends[1]);
    }

    [Theory]
    [InlineData("initialize")]
    [InlineData("reset")]
    [InlineData("proxy")]
    public void InvalidReplacementPreservesTheRunningTrajectory(string operation)
    {
        var definition = Fixture(SoftBodyShape.TriMesh, pinned: true);
        var targets = definition.Positions.ToArray();
        PhysicsBodyDefinition Proxy(string name) => new(name, -1, PhysicsShapeKind.Sphere, new(.1f),
            Vector3.Zero, Vector3.Zero, 0, 0, 0, 0, .5f, 0, ushort.MaxValue, PhysicsBodyMode.Kinematic);
        PhysicsBodyDefinition[] colliders = [Proxy("first"), Proxy("second")];
        Matrix4x4[] poses = [Matrix4x4.CreateTranslation(-8, 2, 0), Matrix4x4.CreateTranslation(8, 2, 0)];
        using var active = new MmdBepuSoftBodyBackend(Gravity, null);
        using var control = new MmdBepuSoftBodyBackend(Gravity, null);
        foreach (var world in new[] { active, control })
        {
            world.Initialize([definition], colliders);
            world.Reset(targets, poses);
            for (int step = 0; step < 8; step++) world.Step(Dt, targets, poses);
        }
        var before = Bytes(active.Sample());
        switch (operation)
        {
            case "initialize":
                var invalid = new SoftBodyDefinition("bad anchor", SoftBodyShape.Rope, [0, 1],
                    [targets[0], targets[1]], [], [], [new(colliders.Length, 0)], new());
                Assert.ThrowsAny<ArgumentException>(() => active.Initialize([definition, invalid], colliders));
                break;
            case "reset":
                var invalidTargets = targets.Select(p => p + Vector3.One).ToArray();
                invalidTargets[^1] = new(float.NaN, 0, 0);
                Assert.ThrowsAny<ArgumentException>(() => active.Reset(invalidTargets, poses));
                break;
            case "proxy":
                Matrix4x4[] invalidPoses = [Matrix4x4.CreateTranslation(targets[1]), Matrix4x4.CreateScale(0)];
                Assert.ThrowsAny<ArgumentException>(() => ((ISoftBodyRigidProxyUpdater)active).UpdateRigidProxies(invalidPoses));
                break;
        }
        Assert.Equal(before, Bytes(active.Sample()));
        for (int step = 0; step < 60; step++)
        {
            active.Step(Dt, targets, poses);
            control.Step(Dt, targets, poses);
            Assert.Equal(Bytes(control.Sample()), Bytes(active.Sample()));
        }
    }

    [Fact]
    public void ResetClearsMomentumAndRepeatsEveryNodePositionAndNormal()
    {
        var cloth = Fixture(SoftBodyShape.TriMesh, pinned: true);
        var rope = Fixture(SoftBodyShape.Rope, pinned: true);
        using var world = new MmdBepuSoftBodyBackend(Gravity, null);
        using var all = new MemoryStream();
        foreach (var part in new[] { cloth, rope })
        {
            world.Initialize([part], []);
            byte[] Record()
            {
                var targets = part.Positions.ToArray();
                world.Reset(targets, []);
                using var trajectory = new MemoryStream();
                for (int step = 0; step < 120; step++)
                {
                    targets[0].X = step < 60 ? step / 120f : (120 - step) / 120f;
                    world.Step(Dt, targets, []);
                    trajectory.Write(Bytes(world.Sample()));
                }
                return trajectory.ToArray();
            }
            var first = Record();
            Assert.Equal(first, Record());
            all.Write(first);
        }
        SaveEvidence("trajectory.bin", all.ToArray());
    }

    [Fact]
    public void RepeatedCreationAndDisposalReleaseAllHundredWorlds()
    {
        var handles = new List<string> { "cycles,handles,liveManagedBytes" };
        var references = new List<WeakReference>();
        // Warm JIT and the process handle sampler before recording the first point.
        CreateAndRelease();
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        _ = process.HandleCount;
        for (int cycle = 0; cycle <= 100; cycle++)
        {
            if (cycle > 0) references.Add(CreateAndRelease());
            if (cycle % 10 != 0) continue;
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            process.Refresh();
            handles.Add(FormattableString.Invariant($"{cycle},{process.HandleCount},{GC.GetTotalMemory(false)}"));
            Assert.DoesNotContain(references, r => r.IsAlive);
        }
        SaveEvidence("release.csv", System.Text.Encoding.UTF8.GetBytes(string.Join("\n", handles) + "\n"));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference CreateAndRelease()
    {
        using var world = new MmdBepuSoftBodyBackend(Gravity, null);
        var cloth = Fixture(SoftBodyShape.TriMesh, pinned: true);
        var targets = cloth.Positions.ToArray();
        world.Initialize([cloth], []);
        world.Reset(targets, []);
        world.Step(Dt, targets, []);
        _ = world.Sample();
        return new WeakReference(world);
    }

    [Theory]
    [InlineData(SoftBodyShape.TriMesh)]
    [InlineData(SoftBodyShape.Rope)]
    public void FallingMaterialSettlesInTheBulletGroundRangeFor3600Steps(SoftBodyShape shape)
    {
        var definition = Fixture(shape, pinned: false);
        var targets = definition.Positions.ToArray();
        using var managed = new MmdBepuSoftBodyBackend(Gravity, 0);
        using var bullet = new SoftBodyBulletBackend(Gravity, 0);
        var ranges = new List<(float Lowest, float Highest, float FinalHeight)>();
        foreach (ISoftBodyBackend world in new ISoftBodyBackend[] { managed, bullet })
        {
            world.Initialize([definition], []);
            world.Reset(targets, []);
            float lowest = float.MaxValue, highest = float.MinValue;
            for (int step = 0; step < 3600; step++)
            {
                world.Step(Dt, targets, []);
                var sample = Assert.Single(world.Sample());
                foreach (var point in sample.Positions)
                {
                    Assert.True(Finite(point));
                    lowest = Math.Min(lowest, point.Y); highest = Math.Max(highest, point.Y);
                }
                Assert.All(sample.Normals, n => Assert.True(Finite(n)));
            }
            float margin = definition.Settings.Margin;
            Assert.InRange(lowest, -margin, margin * 2);
            Assert.InRange(highest, targets[0].Y - margin, targets[0].Y + margin);
            var final = Assert.Single(world.Sample());
            Assert.All(final.Positions, p => Assert.InRange(p.Y, -margin, 2 * margin));
            ranges.Add((lowest, highest, final.Positions.Average(p => p.Y)));
        }
        Assert.InRange(Math.Abs(ranges[0].FinalHeight - ranges[1].FinalHeight), 0, definition.Settings.Margin);
        output.WriteLine($"Managed min/max/finalY {ranges[0]}; Bullet {ranges[1]}");
    }

    private static SoftBodyDefinition Fixture(SoftBodyShape shape, bool pinned)
    {
        Vector3[] positions = shape == SoftBodyShape.TriMesh
            ? [new(0, 2, 0), new(1, 2, 0), new(0, 2, 1), new(1, 2, 1)]
            : [new(0, 2, 0), new(1, 2, 0), new(2, 2, 0), new(3, 2, 0)];
        return new("fixture", shape, [0, 1, 2, 3], positions,
            shape == SoftBodyShape.TriMesh ? [0, 2, 1, 1, 2, 3] : [], pinned ? [0] : [], [], new());
    }

    private static Dictionary<int, Vector3> Nodes(ISoftBodyBackend world)
    {
        var result = new Dictionary<int, Vector3>();
        foreach (var sample in world.Sample())
            for (int i = 0; i < sample.VertexIndices.Length; i++) result.Add(sample.VertexIndices[i], sample.Positions[i]);
        return result;
    }

    private static bool Finite(Vector3 p) => float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z);

    private static byte[] Bytes(IReadOnlyList<SoftBodySample> samples)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        foreach (var sample in samples)
        {
            writer.Write(sample.VertexIndices.Length);
            for (int i = 0; i < sample.VertexIndices.Length; i++)
            {
                writer.Write(sample.VertexIndices[i]);
                foreach (var v in new[] { sample.Positions[i], sample.Normals[i] })
                {
                    Assert.True(Finite(v));
                    writer.Write(v.X); writer.Write(v.Y); writer.Write(v.Z);
                }
            }
        }
        return stream.ToArray();
    }

    private static void SaveEvidence(string name, byte[] content)
    {
        if (Environment.GetEnvironmentVariable("MMD_SOFT_AUDIT_DIRECTORY") is { Length: > 0 } path)
            File.WriteAllBytes(Path.Combine(path, name), content);
    }
}
