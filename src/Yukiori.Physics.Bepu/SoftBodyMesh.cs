// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Physics.Bepu;

internal sealed partial class SoftBodyMesh
{
    public Vector3[] Positions { get; }
    public Vector3[] Previous { get; }
    public Vector3[] Velocities { get; }
    public float[] InverseMass { get; }
    public int[] Ids { get; }
    public bool[] Pinned { get; }
    public SoftBodySettings Settings { get; }
    public int[] Triangles { get; }
    public int[][] Clusters { get; }

    private readonly Vector3[] rest, oldPositions, oldPrevious, oldVelocities;
    private readonly float[] nodeMass;
    private readonly int[] allNodes;
    private readonly Edge[] edges;
    private readonly Face[] faces;
    private readonly Shell[] shells;
    private readonly float[] clusterStiffness;
    private readonly Vector3[] normals, forces, gradients;
    private readonly float[] areas;

    public SoftBodyMesh(SoftBodyComponent component, ReadOnlySpan<Vector3> globalTargets)
    {
        Ids = component.Ids.ToArray();
        Settings = component.Parts[0].Settings;
        int n = Ids.Length;
        Positions = new Vector3[n]; Velocities = new Vector3[n];
        InverseMass = new float[n]; Pinned = new bool[n]; nodeMass = new float[n];
        allNodes = Enumerable.Range(0, n).ToArray();
        var masses = new double[n];
        double totalMass = 0;
        foreach (var part in component.Parts)
        {
            var settings = part.Settings;
            totalMass += settings.Mass;
            for (int i = 0; i < part.VertexIndices.Count; ++i)
            {
                int id = part.VertexIndices[i], node = component.Map[id];
                masses[node] += (double)settings.Mass / part.VertexIndices.Count;
                if (!globalTargets.IsEmpty && (uint)id >= (uint)globalTargets.Length)
                    throw new ArgumentException("Missing soft-node reset target.", nameof(globalTargets));
                Positions[node] = globalTargets.IsEmpty ? part.Positions[i] : globalTargets[id];
                RequireFinite(Positions[node]);
            }
            foreach (int id in part.PinVertexIndices) Pinned[component.Map[id]] = true;
        }
        if (totalMass > float.MaxValue) throw new ArgumentException("Soft component total mass exceeds float storage.");
        for (int i = 0; i < n; ++i)
        {
            float m = (float)masses[i];
            if (!(m > 0) || !float.IsFinite(1f / m)) throw new ArgumentException("Soft-node mass has no finite inverse.");
            nodeMass[i] = m;
            InverseMass[i] = Pinned[i] ? 0 : 1f / m;
        }
        rest = Positions.ToArray(); Previous = Positions.ToArray();
        oldPositions = new Vector3[n]; oldPrevious = new Vector3[n]; oldVelocities = new Vector3[n];
        normals = new Vector3[n]; forces = new Vector3[n]; gradients = new Vector3[n]; areas = new float[n];
        (edges, faces, Triangles, Clusters, clusterStiffness) = BuildTopology(component);
        shells = BuildShells();
        ValidateSurface(Positions);
    }

    public void Step(float dt, Vector3 gravity, ReadOnlySpan<Vector3> globalTargets, ISoftBodyBoundary boundary)
    {
        if (!float.IsFinite(dt) || dt <= 0 || dt > .1f || !float.IsFinite(1f / dt)) throw new ArgumentOutOfRangeException(nameof(dt));
        RequireFinite(gravity);
        ArgumentNullException.ThrowIfNull(boundary);
        foreach (int id in Ids)
        {
            if ((uint)id >= (uint)globalTargets.Length) throw new ArgumentException("Missing soft-node target.", nameof(globalTargets));
            RequireFinite(globalTargets[id]);
        }
        Positions.CopyTo(oldPositions, 0); Previous.CopyTo(oldPrevious, 0); Velocities.CopyTo(oldVelocities, 0);
        try
        {
            ApplyForces(dt);
            for (int i = 0; i < Positions.Length; ++i)
            {
                Previous[i] = Positions[i];
                if (Pinned[i])
                {
                    Positions[i] = globalTargets[Ids[i]];
                    Velocities[i] = Vector3.Zero;
                }
                else Velocities[i] += gravity * dt;
            }
            for (int pass = 0; pass < Settings.Iterations[0]; ++pass) SolveVelocities();
            for (int i = 0; i < Positions.Length; ++i)
                if (!Pinned[i]) Positions[i] = Previous[i] + Velocities[i] * dt;

            foreach (ref var edge in edges.AsSpan()) edge.Lambda = 0;
            foreach (ref var face in faces.AsSpan()) face.Lambda = 0;
            foreach (var shell in shells) shell.Lambda = 0;
            int passes = Settings.Iterations[1];
            for (int pass = 0; pass < passes; ++pass)
            {
                if (boundary is ISoftBodyAnchorSolver anchors) anchors.SolveBeforeInternalConstraints(dt);
                SolveInternal(dt);
                MatchShape(allNodes, PerPass(Settings.Config[7], passes));
                if (Clusters.Length > 0)
                {
                    int clusterPasses = Settings.Iterations[3];
                    int begin = pass * clusterPasses / passes, end = (pass + 1) * clusterPasses / passes;
                    for (int sweep = begin; sweep < end; ++sweep)
                        for (int i = 0; i < Clusters.Length; ++i)
                            MatchShape(Clusters[i], PerPass(clusterStiffness[i], clusterPasses));
                }
                boundary.Project(this, dt);
                RestorePins(globalTargets);
            }
            RestorePins(globalTargets);
            if (passes > 0)
            {
                float damping = 1f - Math.Clamp(Settings.Config[1], 0f, 1f);
                for (int i = 0; i < Positions.Length; ++i)
                    if (!Pinned[i]) Velocities[i] = (Positions[i] - Previous[i]) / dt * damping;
            }
            int drift = Settings.Iterations[2];
            if (drift > 0)
            {
                Positions.CopyTo(forces, 0);
                for (int pass = 0; pass < drift; ++pass)
                {
                    SolveInternal(dt);
                    boundary.ProjectDrift(this, dt);
                    RestorePins(globalTargets);
                }
                for (int i = 0; i < Positions.Length; ++i)
                    if (!Pinned[i]) Velocities[i] += (Positions[i] - forces[i]) / dt * Settings.Config[0];
            }
            boundary.Finish(this, dt);
            for (int i = 0; i < Positions.Length; ++i)
                if (Pinned[i]) Velocities[i] = Vector3.Zero;
            ValidateCurrentState();
        }
        catch
        {
            oldPositions.CopyTo(Positions, 0); oldPrevious.CopyTo(Previous, 0); oldVelocities.CopyTo(Velocities, 0);
            throw;
        }
    }

    private void RestorePins(ReadOnlySpan<Vector3> targets)
    {
        for (int i = 0; i < Positions.Length; ++i)
            if (Pinned[i]) Positions[i] = targets[Ids[i]];
    }

    public SoftBodySample Sample()
    {
        UpdateNormals();
        return new(Ids.ToArray(), Positions.ToArray(), normals.ToArray());
    }

    private void UpdateNormals()
    {
        Array.Clear(normals); Array.Clear(areas);
        foreach (ref readonly var f in faces.AsSpan())
        {
            var cross = Vector3.Cross(Positions[f.B] - Positions[f.A], Positions[f.C] - Positions[f.A]);
            normals[f.A] += cross; normals[f.B] += cross; normals[f.C] += cross;
            float areaShare = Length(cross) / 6f;
            areas[f.A] += areaShare; areas[f.B] += areaShare; areas[f.C] += areaShare;
        }
        for (int i = 0; i < normals.Length; ++i)
        {
            float length = Length(normals[i]);
            if (length > 0) normals[i] /= length;
        }
    }

    internal void ValidateCurrentState()
    {
        for (int i = 0; i < Positions.Length; ++i)
        {
            RequireFinite(Positions[i]); RequireFinite(Previous[i]); RequireFinite(Velocities[i]);
        }
        ValidateSurface(Positions);
    }

    private void ValidateSurface(Vector3[] positions)
    {
        foreach (ref readonly var f in faces.AsSpan())
        {
            var cross = Vector3.Cross(positions[f.B] - positions[f.A], positions[f.C] - positions[f.A]);
            if (!float.IsFinite(cross.LengthSquared())) throw new ArgumentException("Soft face area exceeds float storage.");
        }
    }

    public void ValidateRebase(Matrix4x4 delta)
    {
        PhysicsMath.ValidateRigid(delta, nameof(delta));
        for (int i = 0; i < Positions.Length; ++i)
        {
            RequireFinite(Vector3.Transform(Positions[i], delta)); RequireFinite(Vector3.Transform(Previous[i], delta));
            RequireFinite(Vector3.Transform(rest[i], delta)); RequireFinite(Vector3.TransformNormal(Velocities[i], delta));
        }
        foreach (ref readonly var f in faces.AsSpan())
        {
            var a = Vector3.Transform(Positions[f.A], delta);
            var b = Vector3.Transform(Positions[f.B], delta);
            var c = Vector3.Transform(Positions[f.C], delta);
            if (!float.IsFinite(Vector3.Cross(b - a, c - a).LengthSquared())) throw new ArgumentException("Rebased soft face area exceeds float storage.");
        }
    }

    public void Rebase(Matrix4x4 delta)
    {
        ValidateRebase(delta);
        for (int i = 0; i < Positions.Length; ++i)
        {
            Positions[i] = Vector3.Transform(Positions[i], delta); Previous[i] = Vector3.Transform(Previous[i], delta);
            rest[i] = Vector3.Transform(rest[i], delta); Velocities[i] = Vector3.TransformNormal(Velocities[i], delta);
        }
    }

    private static float Length(Vector3 v)
    {
        double squared = (double)v.X * v.X + (double)v.Y * v.Y + (double)v.Z * v.Z;
        float result = (float)Math.Sqrt(squared);
        if (!float.IsFinite(result)) throw new ArgumentException("Soft geometry exceeds float storage.");
        return result;
    }

    private static void RequireFinite(Vector3 v)
    {
        if (!float.IsFinite(v.X) || !float.IsFinite(v.Y) || !float.IsFinite(v.Z))
            throw new ArgumentException("Soft-node state must be finite.");
    }

    private static float PerPass(float strength, int passes)
        => 1f - MathF.Pow(1f - Math.Clamp(strength, 0, 1), 1f / passes);
}
