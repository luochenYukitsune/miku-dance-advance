// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;

namespace Yukiori.Application;

/// <summary>Owns the soft solver; callers feed post-skinning model-space targets and actual rigid worlds.
/// Fixed 120Hz advancement holds input targets within this call. Seek resets to the supplied pose.
/// If reset or advancement fails in the solver, reset successfully before reading or advancing nodes.
/// No rigid reverse impulse feedback or original MMD soft-body equivalence is claimed.</summary>
public sealed class PmxSoftBodyPlayback : IDisposable
{
    public const double FixedStepSeconds = 1d / 120;
    private readonly ISoftBodyBackend backend;
    private readonly int vertexCount;
    private readonly Matrix4x4[] restRigids;
    private double remainder;
    private bool disposed, initialized;
    internal bool IsFaulted { get; private set; }
    internal void MarkFaulted() => IsFaulted = true;
    public IReadOnlyList<string> Diagnostics => backend.Diagnostics;
    public bool SupportsRigidProxyUpdates => backend is ISoftBodyRigidProxyUpdater;
    public PmxSoftBodyPlayback(PmxModel model, ISoftBodyBackend backend)
    {
        ArgumentNullException.ThrowIfNull(model); this.backend = backend ?? throw new ArgumentNullException(nameof(backend));
        vertexCount = model.Vertices.Count;
        try
        {
            var adaptation = PmxSoftBodyAdapter.Convert(model);
            restRigids = adaptation.RigidRestWorlds.ToArray();
            backend.Initialize(adaptation.Definitions, adaptation.Colliders);
        }
        catch (Exception error) { PhysicsCleanup.DisposeAfterFailure(backend, error); throw; }
    }
    public void Reset(ReadOnlySpan<SceneVertex> skinned, ReadOnlySpan<Matrix4x4> rigidWorlds)
    {
        RequireAlive();
        ResetTargets(Targets(skinned), rigidWorlds);
    }

    private void ResetTargets(ReadOnlySpan<Vector3> positions, ReadOnlySpan<Matrix4x4> rigidWorlds)
    {
        // A backend may throw after storing some or all nodes. Only a complete reset is a recovery.
        IsFaulted = true;
        backend.Reset(positions, rigidWorlds);
        remainder = 0;
        initialized = true;
        IsFaulted = false;
    }
    public void Reset(ReadOnlySpan<SceneVertex> skinned) => Reset(skinned, restRigids);
    public SceneVertex[] Advance(double seconds, ReadOnlySpan<SceneVertex> skinned, ReadOnlySpan<Matrix4x4> rigidWorlds)
    {
        RequireAlive();
        if (!double.IsFinite(seconds) || seconds < 0 || seconds > 10) throw new ArgumentOutOfRangeException(nameof(seconds));
        RequireHealthy();
        var positions = Targets(skinned);
        if (!initialized) ResetTargets(positions, rigidWorlds);
        try
        {
            double remaining = remainder + seconds;
            int steps = (int)Math.Floor(remaining / FixedStepSeconds + 1e-9);
            for (int i = 0; i < steps; i++) backend.Step((float)FixedStepSeconds, positions, rigidWorlds);
            remainder = Math.Max(0, remaining - steps * FixedStepSeconds);
            return SampleNodes(skinned);
        }
        catch
        {
            MarkFaulted();
            throw;
        }
    }
    public SceneVertex[] Advance(double seconds, ReadOnlySpan<SceneVertex> skinned) => Advance(seconds, skinned, restRigids);
    public SceneVertex[] Apply(ReadOnlySpan<SceneVertex> skinned)
    {
        RequireAlive();
        RequireHealthy();
        if (!initialized) throw new InvalidOperationException("Reset the soft solver before sampling.");
        _ = Targets(skinned);
        return SampleNodes(skinned);
    }

    private SceneVertex[] SampleNodes(ReadOnlySpan<SceneVertex> skinned)
    {
        var output = skinned.ToArray(); var claimed = new HashSet<int>();
        foreach (var sample in backend.Sample())
        {
            if (sample.Positions.Length != sample.VertexIndices.Length || sample.Normals.Length != sample.VertexIndices.Length)
                throw new InvalidOperationException("Soft backend returned mismatched node arrays.");
            for (int i = 0; i < sample.VertexIndices.Length; i++)
            {
                int id = sample.VertexIndices[i];
                if ((uint)id >= (uint)output.Length) throw new InvalidOperationException("Soft backend returned an unknown global vertex.");
                if (!claimed.Add(id)) throw new InvalidOperationException("Soft backend returned duplicate output ownership; shared vertices require one common solver node.");
                Vector3 normal = sample.Normals[i];
                if (!Finite(sample.Positions[i]) || !Finite(normal)) throw new InvalidOperationException("Soft backend returned nonfinite nodes.");
                // Ropes have no faces. Keep the skinned normal if Bullet has no surface normal for a node.
                output[id] = output[id] with { Position = sample.Positions[i], Normal = normal.LengthSquared() > 1e-12f ? Vector3.Normalize(normal) : output[id].Normal };
            }
        }
        return output;
    }
    // Seek configures gravity before resetting nodes. This does not validate or publish them.
    public void SetGravity(Vector3 gravity) { RequireAlive(); backend.SetGravity(gravity); }
    /// <summary>Atomically refreshes the existing collider poses, preserving nodes, velocities and remainder.</summary>
    public void UpdateRigidProxies(ReadOnlySpan<Matrix4x4> rigidWorlds)
    {
        RequireAlive();
        RequireHealthy();
        if (!initialized) throw new InvalidOperationException("Reset the soft solver before updating rigid proxies.");
        if (rigidWorlds.Length != restRigids.Length) throw new ArgumentException("Rigid proxy pose count mismatch.", nameof(rigidWorlds));
        foreach (var world in rigidWorlds) PhysicsMath.ValidateRigid(world, nameof(rigidWorlds));
        if (backend is not ISoftBodyRigidProxyUpdater updater)
            throw new NotSupportedException("The soft backend cannot atomically update rigid proxies while preserving soft history.");
        updater.UpdateRigidProxies(rigidWorlds);
    }
    private Vector3[] Targets(ReadOnlySpan<SceneVertex> skinned)
    {
        if (skinned.Length != vertexCount) throw new ArgumentException("Skinned vertex count differs from PMX.", nameof(skinned));
        var result = new Vector3[skinned.Length];
        for (int i = 0; i < result.Length; i++)
        { if (!Finite(skinned[i].Position)) throw new ArgumentException("Nonfinite skinned vertex.", nameof(skinned)); result[i] = skinned[i].Position; }
        return result;
    }
    private static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
    private void RequireHealthy()
    {
        if (IsFaulted) throw new InvalidOperationException("Reset the soft solver after a failed update.");
    }
    private void RequireAlive() => ObjectDisposedException.ThrowIf(disposed, this);
    public void Dispose() { if (disposed) return; disposed = true; backend.Dispose(); }
}
