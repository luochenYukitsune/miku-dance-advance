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

public sealed class ManagedSoftMechanicsTests
{
    private const float Dt = 1f / 120;
    private static readonly Vector3[] Triangle = [Vector3.Zero, Vector3.UnitX, Vector3.UnitY];
    private static readonly Vector3[] Tetra = [Vector3.Zero, Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ];
    private static readonly int[] Closed = [0, 2, 1, 0, 1, 3, 0, 3, 2, 1, 2, 3];

    private sealed class Boundary : ISoftBodyBoundary
    {
        public int Projects, Finishes;
        public Action<SoftBodyMesh>? OnProject, OnFinish;
        public void Project(SoftBodyMesh mesh, float dt) { ++Projects; OnProject?.Invoke(mesh); }
        public void Finish(SoftBodyMesh mesh, float dt) { ++Finishes; OnFinish?.Invoke(mesh); }
    }

    private static SoftBodySettings Material(float linear = 0, float angular = 0, float volume = 0, int positions = 1)
        => new() { Stiffness = [linear, angular, volume], Iterations = [0, positions, 0, 0] };

    private static SoftBodySettings Config(SoftBodySettings settings, int index, float value)
    {
        var c = settings.Config.ToArray(); c[index] = value;
        return settings with { Config = c };
    }

    private static SoftBodyMesh Mesh(Vector3[] nodes, int[] triangles, SoftBodySettings settings, params int[] pins)
    {
        var part = new SoftBodyDefinition("source", triangles.Length == 0 ? SoftBodyShape.Rope : SoftBodyShape.TriMesh,
            Enumerable.Range(0, nodes.Length), nodes, triangles, pins, [], settings);
        return new(SoftBodyComponent.Build([part])[0], default);
    }

    [Fact]
    public void CommonNodesAccumulateSourceMassAndAreaWeightedNormals()
    {
        Vector3 x = 2 * Vector3.UnitX, y = Vector3.UnitY, z = 2 * Vector3.UnitZ;
        var a = new SoftBodyDefinition("cloth", SoftBodyShape.TriMesh, [2, 5, 8], [Vector3.Zero, x, y],
            [0, 1, 2], [5], [], Material() with { Mass = 3 });
        var b = new SoftBodyDefinition("fold", SoftBodyShape.TriMesh, [2, 9, 5], [Vector3.Zero, z, x],
            [0, 1, 2], [], [], Material() with { Mass = 6 });
        var mesh = new SoftBodyMesh(SoftBodyComponent.Build([a, b])[0], default);
        int seam = Array.IndexOf(mesh.Ids, 2), pin = Array.IndexOf(mesh.Ids, 5);
        Assert.Equal(4, mesh.Ids.Length);
        Assert.Equal(1f / 3, mesh.InverseMass[seam]);
        Assert.Equal(0, mesh.InverseMass[pin]); Assert.True(mesh.Pinned[pin]);
        Assert.Equal(1, mesh.InverseMass[Array.IndexOf(mesh.Ids, 8)]);
        Assert.Equal(.5f, mesh.InverseMass[Array.IndexOf(mesh.Ids, 9)]);
        var sample = mesh.Sample();
        Assert.InRange(Vector3.Distance(Vector3.Normalize(new(0, 4, 2)), sample.Normals[seam]), 0, 1e-6f);
        sample.Positions[seam] = Vector3.One; sample.VertexIndices[pin] = 123;
        Assert.Equal(Vector3.Zero, mesh.Positions[seam]); Assert.Equal(5, mesh.Ids[pin]);
    }

    [Theory]
    [InlineData(0f, 2f)]
    [InlineData(.5f, 1.3333333f)]
    [InlineData(1f, 1f)]
    public void XpbdRopeHasAnalyticOneEdgeSolution(float stiffness, float expected)
    {
        Vector3[] rest = [Vector3.Zero, Vector3.UnitX];
        var mesh = Mesh(rest, [], Material(stiffness), 0);
        mesh.Positions[1] *= 2;
        mesh.Step(Dt, Vector3.Zero, rest, new Boundary());
        Assert.InRange(MathF.Abs(mesh.Positions[1].X - expected), 0, 1e-6f);
        Assert.Equal(Vector3.Zero, mesh.Sample().Normals[1]);
    }

    [Fact]
    public void BendingUsesShortestPathInAuthoredRope()
    {
        Vector3[] rest = [Vector3.Zero, Vector3.UnitX, Vector3.UnitX * 2, Vector3.UnitX * 3];
        float Run(bool bend)
        {
            var mesh = Mesh(rest, [], Material(angular: 1) with { Flags = bend ? 1 : 0, BendingDistance = 3 }, 0);
            mesh.Positions[3] = new(1, 1, 0);
            mesh.Step(Dt, Vector3.Zero, rest, new Boundary());
            Assert.Equal(rest[2], mesh.Positions[2]);
            return mesh.Positions[3].Length();
        }
        Assert.InRange(Run(false), 1.4142f, 1.4143f);
        Assert.InRange(Run(true), 2.99999f, 3.00001f);
    }

    [Fact]
    public void AreaAndEnclosedVolumeProjectIndependentMaterialTerms()
    {
        var surface = Mesh(Triangle, [0, 1, 2], Material(angular: 1), 0, 1);
        surface.Positions[2] *= 2;
        surface.Step(Dt, Vector3.Zero, Triangle, new Boundary());
        Assert.InRange(MathF.Abs(surface.Positions[2].Y - 1), 0, 1e-6f);
        float Volume(float stiffness, float control = 1)
        {
            var mesh = Mesh(Tetra, Closed, Config(Material(volume: stiffness), 5, control), 0, 1, 2);
            mesh.Positions[3] *= 2;
            mesh.Step(Dt, Vector3.Zero, Tetra, new Boundary());
            return mesh.Positions[3].Z / 6;
        }
        Assert.InRange(MathF.Abs(Volume(1) - 1f / 6), 0, 1e-6f);
        Assert.InRange(MathF.Abs(Volume(0) - 2f / 6), 0, 1e-6f);
        double weight = 4d / 36, compliance = Math.Pow(1d / 6, 4d / 3);
        float partial = (float)((2 - weight / (weight + compliance)) / 6);
        Assert.InRange(MathF.Abs(Volume(1, .5f) - partial), 0, 1e-6f);
    }

    [Fact]
    public void PressureExpandsAClosedShellWithEitherWindingAndSkipsOpenMesh()
    {
        float Run(int[] triangles)
        {
            var mesh = Mesh(Tetra, triangles, Config(Material(positions: 0), 4, 3), 0, 1, 2);
            mesh.Step(Dt, Vector3.Zero, Tetra, new Boundary());
            return mesh.Positions[3].Z;
        }
        Assert.InRange(Run(Closed), 1.00082f, 1.00085f);
        Assert.Equal(Run(Closed), Run(Closed.Reverse().ToArray()));
        Assert.Equal(1, Run(Closed[..^3]));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public void AerodynamicSidednessFollowsTheAuthoredModel(int model, bool affectsBack)
    {
        float Run(float speed)
        {
            var mesh = Mesh(Triangle, [0, 1, 2], Config(Material(positions: 0), 2, 2) with { AeroModel = model });
            Array.Fill(mesh.Velocities, Vector3.UnitZ * speed);
            mesh.Step(Dt, Vector3.Zero, Triangle, new Boundary());
            return MathF.Abs(mesh.Positions[0].Z / Dt);
        }
        Assert.InRange(Run(4), 3.9f, 3.999f);
        if (affectsBack) Assert.InRange(Run(-4), 3.9f, 3.999f);
        else Assert.Equal(4, Run(-4));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShapeAndClusterFitsPreserveRigidRotationAndRestoreRestDistances(bool cluster)
    {
        var settings = cluster ? Material(angular: 1) with { Flags = 2, ClusterCount = 1, Iterations = [0, 1, 0, 1] }
            : Config(Material(), 7, 1);
        var mesh = Mesh(Triangle, [], settings);
        var pose = Matrix4x4.CreateRotationY(MathF.PI) * Matrix4x4.CreateRotationZ(.7f) * Matrix4x4.CreateTranslation(2, 3, 4);
        var rigid = Triangle.Select(point => Vector3.Transform(point, pose)).ToArray();
        rigid.CopyTo(mesh.Positions, 0);
        mesh.Step(Dt, Vector3.Zero, Triangle, new Boundary());
        for (int i = 0; i < rigid.Length; ++i) Assert.InRange(Vector3.Distance(mesh.Positions[i], rigid[i]), 0, 2e-6f);
        mesh.Positions[2] += new Vector3(1, 2, 0); Array.Clear(mesh.Velocities);
        mesh.Step(Dt, Vector3.Zero, Triangle, new Boundary());
        Assert.InRange(MathF.Abs(Vector3.Distance(mesh.Positions[0], mesh.Positions[2]) - 1), 0, 2e-6f);
    }

    [Fact]
    public void ZeroPositionIterationsRetainExactlyOnePostStepVelocityKick()
    {
        Vector3[] rest = [2 * Vector3.UnitX, Vector3.UnitY];
        var mesh = Mesh(rest, [], Material(positions: 0), 1);
        var boundary = new Boundary { OnFinish = m => m.Velocities[0] -= 2 * Vector3.UnitX };
        mesh.Step(Dt, Vector3.Zero, rest, boundary);
        Assert.Equal(rest, mesh.Positions);
        mesh.Step(Dt, Vector3.Zero, rest, boundary);
        Assert.Equal(0, boundary.Projects); Assert.Equal(2, boundary.Finishes);
        Assert.Equal(2 - 2 * Dt, mesh.Positions[0].X);
    }

    [Fact]
    public void BoundaryFollowsEachPositionSweepAndPinsTakeFinalPrecedence()
    {
        Vector3[] rest = [Vector3.Zero, Vector3.UnitX];
        var mesh = Mesh(rest, [], Material(positions: 3), 0);
        var boundary = new Boundary { OnProject = m => m.Positions[0] = new(99) };
        mesh.Step(Dt, Vector3.Zero, rest, boundary);
        Assert.Equal(3, boundary.Projects); Assert.Equal(1, boundary.Finishes);
        Assert.Equal(rest[0], mesh.Positions[0]);
    }

    [Fact]
    public void InvalidTargetsBoundaryStateAndRebasePreserveAllHistory()
    {
        Vector3[] rest = [Vector3.Zero, Vector3.UnitX];
        var mesh = Mesh(rest, [], Material());
        mesh.Step(Dt, Vector3.UnitY, rest, new Boundary());
        var p = mesh.Positions.ToArray(); var q = mesh.Previous.ToArray(); var v = mesh.Velocities.ToArray();
        Assert.Throws<ArgumentException>(() => mesh.Step(Dt, Vector3.Zero, [rest[0], new(float.NaN)], new Boundary()));
        Assert.Throws<ArgumentException>(() => mesh.Step(Dt, Vector3.Zero, rest,
            new Boundary { OnFinish = m => m.Velocities[1] = new(float.PositiveInfinity) }));
        Assert.Throws<ArgumentException>(() => mesh.Rebase(Matrix4x4.CreateScale(2)));
        Assert.Equal(p, mesh.Positions); Assert.Equal(q, mesh.Previous); Assert.Equal(v, mesh.Velocities);
        var delta = Matrix4x4.CreateRotationZ(.5f) * Matrix4x4.CreateTranslation(1, 2, 3);
        mesh.Rebase(delta);
        for (int i = 0; i < p.Length; ++i)
        {
            Assert.Equal(Vector3.Transform(p[i], delta), mesh.Positions[i]);
            Assert.Equal(Vector3.Transform(q[i], delta), mesh.Previous[i]);
            Assert.Equal(Vector3.TransformNormal(v[i], delta), mesh.Velocities[i]);
        }
        Assert.Throws<ArgumentException>(() => Mesh(rest, [], Material() with { Mass = float.Epsilon }));
    }

    [Fact]
    public void CollapsedZeroLengthStretchEdgeRecoversAlongRestDirectionWhileZeroRestEdgeStaysSkipped()
    {
        Vector3[] rest = [Vector3.Zero, Vector3.UnitX];
        var mesh = Mesh(rest, [], Material(linear: 1), 0);
        mesh.Step(Dt, Vector3.Zero, [Vector3.UnitX, Vector3.UnitX], new Boundary());
        Assert.InRange(MathF.Abs(Vector3.Distance(mesh.Positions[0], mesh.Positions[1]) - 1), 0, 1e-6f);
        Assert.InRange(MathF.Abs(mesh.Positions[1].X - 2f), 0, 1e-6f);

        var degenerateRest = Mesh([Vector3.Zero, Vector3.Zero], [], Material(linear: 1), 0);
        degenerateRest.Step(Dt, Vector3.Zero, [Vector3.Zero, Vector3.Zero], new Boundary());
        Assert.Equal(Vector3.Zero, degenerateRest.Positions[1]);
    }

    [Fact]
    public void DriftIterationsProjectAfterSolvingAndKeepVelocityConsistentWithFloor()
    {
        var config = new SoftBodySettings().Config.ToArray();
        config[0] = 1f;
        var settings = new SoftBodySettings
        {
            Margin = .1f,
            Config = config,
            Stiffness = [1, 0, 0],
            Iterations = [0, 1, 1, 0]
        };
        Vector3[] rest = [new(0, 1.1f, 0), new(0, .1f, 0)];
        var rope = new SoftBodyDefinition("vertical", SoftBodyShape.Rope, [0, 1], rest, [], [0], [], settings);
        using var backend = new MmdBepuSoftBodyBackend(Vector3.Zero, groundY: 0);
        backend.Initialize([rope], []);
        backend.Reset(rest, []);
        Vector3[] lowered = [new(0, .5f, 0), new(0, .1f, 0)];
        backend.Step(Dt, lowered, []);
        var y = backend.Sample()[0].Positions[1].Y;
        Assert.True(y >= .09999f, $"Drift iteration pulled node below floor margin to Y={y}.");
        // Verify post-drift normal velocity directly on SoftBodyMesh + SoftBodyBoundary (must be ~0, neither downward nor upward).
        var component = SoftBodyComponent.Build([rope])[0];
        var mesh = new SoftBodyMesh(component, rest);
        var boundary = new SoftBodyBoundary(component, mesh, [], [], groundY: 0);
        mesh.Step(Dt, Vector3.Zero, lowered, boundary);
        Assert.True(mesh.Positions[1].Y >= .09999f, $"Direct boundary drift pulled node below floor margin to Y={mesh.Positions[1].Y}.");
        Assert.InRange(mesh.Velocities[1].Y, -1e-5f, 1e-5f);
    }

    [Fact]
    public void PositivePressureExpandsInvertedClosedShellAwayFromZeroVolume()
    {
        Vector3[] inverted = [Vector3.Zero, Vector3.UnitX, Vector3.UnitY, -Vector3.UnitZ];
        var part = new SoftBodyDefinition("inverted", SoftBodyShape.TriMesh, Enumerable.Range(0, 4), Tetra,
            Closed, [0, 1, 2], [], Config(Material(positions: 0), 4, 3));
        var mesh = new SoftBodyMesh(SoftBodyComponent.Build([part])[0], default);
        inverted.CopyTo(mesh.Positions, 0);
        mesh.Step(Dt, Vector3.Zero, inverted, new Boundary());
        Assert.True(mesh.Positions[3].Z < -1.0005f, $"Expected inverted shell to inflate |V| more negatively, got Z={mesh.Positions[3].Z}.");
    }

    [Fact]
    public void FanClothExceedingBendingLinkCapRejectsCleanlyBeforeExcessAllocation()
    {
        const int rim = 1100;
        var positions = new Vector3[rim + 1];
        positions[0] = Vector3.Zero;
        for (int i = 0; i < rim; ++i)
        {
            float angle = 2f * MathF.PI * i / rim;
            positions[i + 1] = new(MathF.Cos(angle), 0, MathF.Sin(angle));
        }
        var triangles = new int[rim * 3];
        for (int i = 0; i < rim; ++i)
        {
            triangles[i * 3] = 0;
            triangles[i * 3 + 1] = i + 1;
            triangles[i * 3 + 2] = (i + 1) % rim + 1;
        }
        var fan = new SoftBodyDefinition("fan", SoftBodyShape.TriMesh, Enumerable.Range(0, positions.Length), positions, triangles,
            [0], [], Material(angular: 1) with { Flags = 1, BendingDistance = 2 });
        Assert.Throws<ArgumentException>(() => new SoftBodyMesh(SoftBodyComponent.Build([fan])[0], default));
    }
}
