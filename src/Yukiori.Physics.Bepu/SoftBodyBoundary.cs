// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using ContactMaterial = Yukiori.Physics.Bepu.MmdBepuPhysicsBackend.ContactMaterial;

namespace Yukiori.Physics.Bepu;

internal interface ISoftBodyBoundary
{
    void Project(SoftBodyMesh mesh, float dt);
    void ProjectDrift(SoftBodyMesh mesh, float dt) => Project(mesh, dt);
    void Finish(SoftBodyMesh mesh, float dt);
}

internal readonly record struct SoftBodyClusterContact(float Hardness, float ImpulseSplit)
{
    // PMX cluster configuration order: SRHR, SKHR, SSHR, SR_SPLT, SK_SPLT, SS_SPLT.
    internal static SoftBodyClusterContact ForRigid(SoftBodySettings settings, bool staticOrKinematic)
    {
        int i = staticOrKinematic ? 1 : 0;
        return new(Math.Clamp(settings.ClusterConfig[i], 0, 1), Math.Clamp(settings.ClusterConfig[i + 3], 0, 1));
    }
}

internal sealed class SoftBodyBoundary : ISoftBodyBoundary
{
    private readonly record struct Anchor(int Node, int Body, Vector3 Offset, bool Near);
    private readonly record struct Proxy(int Index, PhysicsShapeKind Shape, Vector3 Size, float Friction);
    private readonly Matrix4x4[] poses, previousPoses, savedPoses;
    private readonly Proxy[] proxies;
    private readonly Anchor[][] anchors;
    private readonly int[] free;
    private readonly float? groundY;
    private readonly float margin, groundFriction, anchorHardness;
    private readonly bool clustered;
    private readonly float projectionFraction, impulseSplit;
    private readonly Vector3[] driftVelocity;

    internal static void ValidateAnchors(IReadOnlyList<SoftBodyDefinition> definitions, IReadOnlyList<PhysicsBodyDefinition> colliders)
    {
        foreach (var definition in definitions)
            foreach (var anchor in definition.Anchors)
            {
                if ((uint)anchor.BodyIndex >= (uint)colliders.Count)
                    throw new ArgumentException("Anchor rigid index exceeds collider count.", nameof(definitions));
                if (anchor.NearMode && colliders[anchor.BodyIndex].Mode != PhysicsBodyMode.Kinematic)
                    throw new NotSupportedException("Dynamic Near anchors require reverse rigid feedback. Enable coupled soft bodies.");
            }
    }

    internal SoftBodyBoundary(SoftBodyComponent component, SoftBodyMesh mesh, PhysicsBodyDefinition[] colliders,
        Matrix4x4[] poses, float? groundY)
    {
        this.poses = poses;
        var settings = mesh.Settings;
        var material = new ContactMaterial((ushort)(1 << settings.Group), settings.CollisionMask,
            Math.Max(0, settings.Config[6]), 0);
        this.groundY = material.CollidesWith(ContactMaterial.Ground) ? groundY : null;
        groundFriction = material.Friction * ContactMaterial.Ground.Friction;
        margin = settings.Margin;
        anchorHardness = Math.Clamp(settings.Config[11], 0, 1);
        // All independent proxies are externally driven, including those sampled from dynamic bodies.
        clustered = (settings.Flags & 2) != 0;
        var contact = SoftBodyClusterContact.ForRigid(settings, staticOrKinematic: true);
        projectionFraction = clustered ? 1 - MathF.Pow(1 - contact.Hardness, 1f / Math.Max(1, settings.Iterations[1])) : 1;
        impulseSplit = contact.ImpulseSplit;
        driftVelocity = new Vector3[mesh.Ids.Length];
        var enabled = new List<Proxy>();
        for (int i = 0; i < colliders.Length; ++i)
        {
            var collider = colliders[i];
            var other = new ContactMaterial(collider);
            if (material.CollidesWith(other))
                enabled.Add(new(i, collider.Shape, collider.Size, material.Friction * other.Friction));
        }
        proxies = enabled.ToArray();
        previousPoses = proxies.Select(p => poses[p.Index]).ToArray();
        savedPoses = new Matrix4x4[previousPoses.Length];

        var attached = new bool[mesh.Ids.Length];
        var bindings = new List<Anchor>();
        foreach (var a in component.Parts.SelectMany(p => p.Anchors).Distinct())
        {
            int node = component.Map[a.VertexIndex];
            attached[node] = true;
            var offset = SoftBodyBoundaryGeometry.ToLocal(mesh.Positions[node], poses[a.BodyIndex]);
            if (!PhysicsMath.Finite(offset)) throw new ArgumentException("Rigid-local soft anchor exceeds float storage.");
            bindings.Add(new(node, a.BodyIndex, offset, a.NearMode));
        }
        anchors = bindings.GroupBy(a => a.Node).Select(g => g.ToArray()).ToArray();
        free = Enumerable.Range(0, mesh.Ids.Length).Where(i => !attached[i] && !mesh.Pinned[i]).ToArray();
    }

    internal void SaveHistory() => previousPoses.CopyTo(savedPoses, 0);
    internal void RestoreHistory()
    {
        savedPoses.CopyTo(previousPoses, 0);
        Array.Clear(driftVelocity);
    }

    internal void ValidatePoseBatch(ReadOnlySpan<Matrix4x4> candidates)
    {
        foreach (var group in anchors)
            foreach (var a in group)
                if (!PhysicsMath.Finite(Vector3.Transform(a.Offset, candidates[a.Body])))
                    throw new ArgumentException("World-space soft anchor exceeds float storage.", nameof(candidates));
        foreach (var proxy in proxies)
        {
            ref readonly var p = ref candidates[proxy.Index];
            if (Math.Abs((double)p.M41) + Extent(proxy, p.M11, p.M21, p.M31) + margin > float.MaxValue
                || Math.Abs((double)p.M42) + Extent(proxy, p.M12, p.M22, p.M32) + margin > float.MaxValue
                || Math.Abs((double)p.M43) + Extent(proxy, p.M13, p.M23, p.M33) + margin > float.MaxValue)
                throw new ArgumentException("Soft rigid-proxy bounds exceed float storage.", nameof(candidates));
        }
    }

    private static double Extent(in Proxy proxy, float x, float y, float z) => proxy.Shape switch
    {
        PhysicsShapeKind.Sphere => proxy.Size.X,
        PhysicsShapeKind.Capsule => proxy.Size.X + .5 * proxy.Size.Y * Math.Abs(y),
        _ => (double)proxy.Size.X * Math.Abs(x) + (double)proxy.Size.Y * Math.Abs(y) + (double)proxy.Size.Z * Math.Abs(z)
    };

    public void Project(SoftBodyMesh mesh, float dt)
    {
        float driftScale = 1f - Math.Clamp(mesh.Settings.Config[1], 0, 1);
        SolveContacts(mesh, dt, finish: false, driftScale, allowEmbeddedDrift: true);
        ProjectAnchors(mesh);
    }

    public void ProjectDrift(SoftBodyMesh mesh, float dt)
    {
        SolveContacts(mesh, dt, finish: false, driftScale: mesh.Settings.Config[0], allowEmbeddedDrift: mesh.Settings.Iterations[1] == 0);
        ProjectAnchors(mesh);
    }

    private void ProjectAnchors(SoftBodyMesh mesh)
    {
        foreach (var group in anchors)
        {
            int node = group[0].Node;
            if (mesh.Pinned[node] || anchorHardness == 0) continue;
            // Several hard anchors on one node have a common least-squares target.
            var target = Vector3.Transform(group[0].Offset, poses[group[0].Body]);
            for (int i = 1; i < group.Length; ++i)
                target = Vector3.Lerp(target, Vector3.Transform(group[i].Offset, poses[group[i].Body]), 1f / (i + 1));
            mesh.Positions[node] = anchorHardness == 1 ? target : Vector3.Lerp(mesh.Positions[node], target, anchorHardness);
        }
    }

    public void Finish(SoftBodyMesh mesh, float dt)
    {
        // Remove depenetration and split-drift position projection contributions before resolving
        // contact velocities so resting embedded nodes do not bounce and existing outward speed stays intact.
        foreach (int node in free)
        {
            mesh.Velocities[node] -= driftVelocity[node];
            driftVelocity[node] = Vector3.Zero;
        }
        if (mesh.Settings.Iterations[1] > 0 || mesh.Settings.Iterations[2] > 0) SolveContacts(mesh, dt, finish: true);
        foreach (var group in anchors)
            foreach (var a in group)
                if (a.Near && !mesh.Pinned[a.Node])
                    mesh.Velocities[a.Node] += poses[a.Body].Translation - mesh.Positions[a.Node];
        for (int i = 0; i < proxies.Length; ++i) previousPoses[i] = poses[proxies[i].Index];
    }

    private void SolveContacts(SoftBodyMesh mesh, float dt, bool finish, float driftScale = 0, bool allowEmbeddedDrift = false)
    {
        // Allow the final reconstructed velocity to find a contact at a rounded projected surface.
        const float roundoff = 8f * 1.1920929e-7f;
        if (groundY is { } height)
        {
            foreach (int node in free)
            {
                float distance = SoftBodyBoundaryGeometry.StageDistance(mesh.Positions[node], height, out var normal);
                float depth = margin - distance;
                if (!finish)
                {
                    if (depth > 0)
                    {
                        bool embedded = !clustered && allowEmbeddedDrift && SoftBodyBoundaryGeometry.StageDistance(mesh.Previous[node], height, out _) < margin;
                        ProjectContact(mesh, dt, node, depth, normal, Vector3.Zero, groundFriction, driftScale, embedded);
                    }
                }
                else if (depth >= -roundoff * Math.Max(1, Math.Abs(height) + margin))
                {
                    ResolveNormalVelocity(mesh, node, normal, 0);
                }
            }
        }

        for (int i = 0; i < proxies.Length; ++i)
        {
            ref readonly var proxy = ref proxies[i];
            ref readonly var pose = ref poses[proxy.Index];
            ref readonly var oldPose = ref previousPoses[i];
            bool moved = pose != oldPose;
            var extent = new Vector3((float)Extent(proxy, pose.M11, pose.M21, pose.M31),
                (float)Extent(proxy, pose.M12, pose.M22, pose.M32), (float)Extent(proxy, pose.M13, pose.M23, pose.M33));
            float tolerance = finish ? roundoff * Math.Max(1, Math.Max(extent.X, Math.Max(extent.Y, extent.Z)) + margin) : 0;
            extent += new Vector3(margin + tolerance);
            var min = pose.Translation - extent;
            var max = pose.Translation + extent;
            foreach (int node in free)
            {
                var point = mesh.Positions[node];
                if (point.X < min.X || point.X > max.X || point.Y < min.Y || point.Y > max.Y || point.Z < min.Z || point.Z > max.Z)
                    continue;
                var local = SoftBodyBoundaryGeometry.ToLocal(point, pose);
                float distance = SoftBodyBoundaryGeometry.SignedDistance(proxy.Shape, proxy.Size, local, out var localNormal);
                float depth = margin - distance;
                if (depth < -tolerance || (!finish && depth == 0)) continue;
                var normal = Vector3.TransformNormal(localNormal, pose);
                var motion = Vector3.Zero;
                if (moved)
                {
                    var surface = local - distance * localNormal;
                    motion = Vector3.Transform(surface, pose) - Vector3.Transform(surface, oldPose);
                }
                if (!finish)
                {
                    var oldLocal = SoftBodyBoundaryGeometry.ToLocal(mesh.Previous[node], oldPose);
                    bool embedded = !clustered && allowEmbeddedDrift && SoftBodyBoundaryGeometry.SignedDistance(proxy.Shape, proxy.Size, oldLocal, out _) < margin;
                    ProjectContact(mesh, dt, node, depth, normal, motion, proxy.Friction, driftScale, embedded);
                }
                else
                {
                    ResolveNormalVelocity(mesh, node, normal, Vector3.Dot(motion, normal) / dt);
                }
            }
        }
    }

    private void ProjectContact(SoftBodyMesh mesh, float dt, int node, float depth, Vector3 normal, Vector3 surfaceMotion, float friction, float driftScale, bool embedded)
    {
        depth *= projectionFraction;
        if (driftScale != 0)
        {
            if (clustered) driftVelocity[node] += normal * (depth * impulseSplit * driftScale / dt);
            else if (embedded) driftVelocity[node] += normal * (depth * driftScale / dt);
        }
        var projected = mesh.Positions[node] + depth * normal;
        if (friction > 0)
        {
            var slip = projected - mesh.Previous[node] - surfaceMotion;
            var tangent = slip - Vector3.Dot(slip, normal) * normal;
            float length = tangent.Length();
            if (length > 0)
                projected -= tangent * Math.Min(1, friction * depth / length);
        }
        mesh.Positions[node] = projected;
    }

    private static void ResolveNormalVelocity(SoftBodyMesh mesh, int node, Vector3 normal, float surfaceSpeed)
    {
        float relative = Vector3.Dot(mesh.Velocities[node], normal) - surfaceSpeed;
        if (relative < 0) mesh.Velocities[node] -= normal * relative;
    }
}
