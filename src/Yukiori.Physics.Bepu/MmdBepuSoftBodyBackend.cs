// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Physics.Bepu;

/// <summary>Managed PMX soft-body world with externally driven rigid collision proxies.</summary>
public sealed class MmdBepuSoftBodyBackend : ISoftBodyBackend, ISoftBodyRigidProxyUpdater
{
    private readonly float? groundY;
    private Vector3 gravity;
    private World? world;
    private bool ready, disposed;

    public IReadOnlyList<string> Diagnostics { get; private set; } = Array.Empty<string>();

    public MmdBepuSoftBodyBackend(Vector3? gravity = null, float? groundY = 0)
    {
        this.gravity = gravity ?? new Vector3(0, -98, 0);
        if (!PhysicsMath.Finite(this.gravity) || groundY is { } height && !float.IsFinite(height))
            throw new ArgumentException("Soft-world gravity and ground height must be finite.");
        this.groundY = groundY;
    }

    private sealed class World
    {
        public readonly SoftBodyComponent[] Components;
        public readonly PhysicsBodyDefinition[] Colliders;
        public readonly Matrix4x4[] Poses;
        public readonly SoftBodyMesh[] Meshes;
        public readonly SoftBodyBoundary[] Boundaries;
        private readonly Matrix4x4[] savedPoses;
        private readonly (Vector3[] Positions, Vector3[] Previous, Vector3[] Velocities)[] savedNodes;

        public World(SoftBodyComponent[] components, PhysicsBodyDefinition[] colliders, Matrix4x4[] poses,
            ReadOnlySpan<Vector3> targets, float? groundY)
        {
            Components = components;
            Colliders = colliders;
            Poses = poses;
            Meshes = new SoftBodyMesh[components.Length];
            Boundaries = new SoftBodyBoundary[components.Length];
            savedPoses = new Matrix4x4[poses.Length];
            savedNodes = new (Vector3[], Vector3[], Vector3[])[components.Length];
            for (int i = 0; i < components.Length; i++)
            {
                var mesh = new SoftBodyMesh(components[i], targets);
                Meshes[i] = mesh;
                Boundaries[i] = new SoftBodyBoundary(components[i], mesh, colliders, poses, groundY);
                Boundaries[i].ValidatePoseBatch(poses);
                int count = mesh.Positions.Length;
                savedNodes[i] = (new Vector3[count], new Vector3[count], new Vector3[count]);
            }
        }

        public void Save()
        {
            Poses.CopyTo(savedPoses, 0);
            for (int i = 0; i < Meshes.Length; i++)
            {
                Meshes[i].Positions.CopyTo(savedNodes[i].Positions, 0);
                Meshes[i].Previous.CopyTo(savedNodes[i].Previous, 0);
                Meshes[i].Velocities.CopyTo(savedNodes[i].Velocities, 0);
                Boundaries[i].SaveHistory();
            }
        }

        public void Restore()
        {
            savedPoses.CopyTo(Poses, 0);
            for (int i = 0; i < Meshes.Length; i++)
            {
                savedNodes[i].Positions.CopyTo(Meshes[i].Positions, 0);
                savedNodes[i].Previous.CopyTo(Meshes[i].Previous, 0);
                savedNodes[i].Velocities.CopyTo(Meshes[i].Velocities, 0);
                Boundaries[i].RestoreHistory();
            }
        }

        public void ValidatePoses(ReadOnlySpan<Matrix4x4> poses, bool replacingLive = true)
        {
            if (poses.Length != Poses.Length)
                throw new ArgumentException("Rigid proxy pose count mismatch.", nameof(poses));
            foreach (var pose in poses) PhysicsMath.ValidateRigid(pose, nameof(poses));
            if (replacingLive)
                foreach (var boundary in Boundaries) boundary.ValidatePoseBatch(poses);
        }
    }

    public void Initialize(IReadOnlyList<SoftBodyDefinition> definitions, IReadOnlyList<PhysicsBodyDefinition> colliders)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(definitions);
        ArgumentNullException.ThrowIfNull(colliders);
        var source = definitions.ToArray();
        var proxies = colliders.ToArray();
        if (source.Any(d => d is null) || proxies.Any(p => p is null))
            throw new ArgumentException("Soft definitions and colliders must be present.");
        var rigid = new CharacterPhysicsDefinition([], proxies.Select(p => p with { BoneIndex = -1 }), []);
        SoftBodyBoundary.ValidateAnchors(source, proxies);
        var components = SoftBodyComponent.Build(source);
        var candidate = new World(components, proxies, rigid.BodyRestWorldTransforms.ToArray(), default, groundY);
        var diagnostics = proxies.Length == 0 ? Array.Empty<string>() : new[]
        {
            "Independent soft bodies follow external rigid proxies. Enable coupled soft bodies to transfer impulses to dynamic rigid bodies."
        };
        world = candidate;
        Diagnostics = Array.AsReadOnly(diagnostics);
        ready = false;
    }

    public void Reset(ReadOnlySpan<Vector3> globalSkinnedPositions, ReadOnlySpan<Matrix4x4> rigidWorlds)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var current = world ?? throw new InvalidOperationException("Initialize the soft world before resetting it.");
        SoftBodyComponent.ValidateTargets(current.Components, globalSkinnedPositions);
        current.ValidatePoses(rigidWorlds, replacingLive: false);
        world = new World(current.Components, current.Colliders, rigidWorlds.ToArray(), globalSkinnedPositions, groundY);
        ready = true;
    }

    public void Step(float seconds, ReadOnlySpan<Vector3> globalSkinnedPositions, ReadOnlySpan<Matrix4x4> rigidWorlds)
    {
        var current = ReadyWorld();
        if (!float.IsFinite(seconds) || seconds <= 0 || seconds > .1f || !float.IsFinite(1 / seconds))
            throw new ArgumentOutOfRangeException(nameof(seconds));
        SoftBodyComponent.ValidateTargets(current.Components, globalSkinnedPositions);
        current.ValidatePoses(rigidWorlds);
        current.Save();
        try
        {
            rigidWorlds.CopyTo(current.Poses);
            int substeps = (int)MathF.Ceiling(seconds / (float)CharacterPhysicsSession.FixedStepSeconds);
            float step = seconds / substeps;
            for (int substep = 0; substep < substeps; substep++)
            {
                for (int i = 0; i < current.Meshes.Length; i++)
                    current.Meshes[i].Step(step, gravity, globalSkinnedPositions, current.Boundaries[i]);
                for (int i = 1; i < current.Meshes.Length; i++)
                    for (int j = 0; j < i; j++)
                        SoftBodySurface.Collide(current.Meshes[j], current.Meshes[i], step);
                if (current.Meshes.Length > 1)
                    foreach (var mesh in current.Meshes) mesh.ValidateCurrentState();
            }
        }
        catch
        {
            current.Restore();
            throw;
        }
    }

    public void UpdateRigidProxies(ReadOnlySpan<Matrix4x4> rigidWorlds)
    {
        var current = ReadyWorld();
        current.ValidatePoses(rigidWorlds);
        rigidWorlds.CopyTo(current.Poses);
    }

    public IReadOnlyList<SoftBodySample> Sample()
    {
        var meshes = ReadyWorld().Meshes;
        var result = new SoftBodySample[meshes.Length];
        for (int i = 0; i < result.Length; i++) result[i] = meshes[i].Sample();
        return result;
    }

    public void SetGravity(Vector3 gravity)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!PhysicsMath.Finite(gravity)) throw new ArgumentException("Gravity must be finite.", nameof(gravity));
        this.gravity = gravity;
    }

    private World ReadyWorld()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return ready ? world! : throw new InvalidOperationException("Reset the soft world before stepping or sampling.");
    }

    public void Dispose()
    {
        world = null;
        ready = false;
        disposed = true;
    }
}
