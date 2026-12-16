// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Core;

/// <summary>Reusable world-space surface queries for one immutable frame. Construction indexes
/// visible material blocks in a bounding volume hierarchy and retains the frame's vertex and texture storage.</summary>
public sealed class SceneSurfacePicker
{
    private const int IndicesPerBlock = 32 * 3;
    // Nodes are in preorder. Next skips the entire subtree on a miss, so concurrent queries
    // need neither a traversal stack nor shared scratch storage. Only leaves carry an index range.
    private readonly record struct Node(Vector3 Minimum, Vector3 Maximum, int Next, int Start, int Count, SurfacePickMaterial Surface);
    private readonly Node[] nodes = [];
    private readonly SceneSnapshot scene;
    private readonly Matrix4x4 inverse;
    private readonly uint visibleFront;
    private readonly OriginalTextureSampling sampling;

    public SceneSurfacePicker(OriginalFrameScene frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        scene = frame.Surface.Snapshot;
        sampling = frame.Surface.Profile.TextureSampling;
        if (scene.IsEmpty || !Matrix4x4.Invert(scene.World, out inverse)) return;
        visibleFront = scene.World.GetDeterminant() < 0 ? 0u : 1u;
        var leaves = new List<Node>();
        for (int m = 0; m < scene.Materials.Count; m++)
        {
            var material = scene.Materials[m];
            if (SurfacePickMaterial.From(material, frame.Materials[m], frame.Surface.Materials[m]) is not { } surface) continue;
            int start = material.StartIndex, end = start + material.IndexCount;
            while (start < end)
            {
                int count = Math.Min(IndicesPerBlock, end - start);
                var minimum = new Vector3(float.PositiveInfinity);
                var maximum = new Vector3(float.NegativeInfinity);
                foreach (uint index in scene.Indices.Slice(start, count))
                {
                    var position = scene.GetVertex((int)index).Position;
                    minimum = Vector3.Min(minimum, position);
                    maximum = Vector3.Max(maximum, position);
                }
                leaves.Add(new(minimum, maximum, 0, start, count, surface));
                start += count;
            }
        }
        if (leaves.Count == 0) return;
        nodes = new Node[checked(2 * leaves.Count - 1)];
        BuildSubtree(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(leaves), 0);
    }

    private int BuildSubtree(Span<Node> leaves, int index)
    {
        if (leaves.Length == 1)
        {
            nodes[index] = leaves[0] with { Next = index + 1 };
            return index + 1;
        }

        var minimum = leaves[0].Minimum;
        var maximum = leaves[0].Maximum;
        foreach (ref readonly var leaf in leaves[1..])
        {
            minimum = Vector3.Min(minimum, leaf.Minimum);
            maximum = Vector3.Max(maximum, leaf.Maximum);
        }
        double dx = (double)maximum.X - minimum.X, dy = (double)maximum.Y - minimum.Y, dz = (double)maximum.Z - minimum.Z;
        int axis = dx >= dy && dx >= dz ? 0 : dy >= dz ? 1 : 2;
        leaves.Sort((a, b) =>
        {
            double centreA = (double)a.Minimum[axis] + a.Maximum[axis];
            double centreB = (double)b.Minimum[axis] + b.Maximum[axis];
            int order = centreA.CompareTo(centreB);
            return order != 0 ? order : a.Start.CompareTo(b.Start);
        });
        int middle = leaves.Length / 2;
        int right = BuildSubtree(leaves[..middle], index + 1);
        int next = BuildSubtree(leaves[middle..], right);
        nodes[index] = new(minimum, maximum, next, 0, 0, default);
        return next;
    }

    /// <summary>Returns the closest visible surface on a world-space unit ray in the inclusive distance interval.</summary>
    public bool TryPickSurfaceDepth(Vector3 origin, Vector3 unitDirection, float near, float far, out float depth)
    {
        if (!float.IsFinite(origin.X) || !float.IsFinite(origin.Y) || !float.IsFinite(origin.Z))
            throw new ArgumentException("Ray origin must be finite.", nameof(origin));
        float lengthSquared = unitDirection.LengthSquared();
        if (!float.IsFinite(lengthSquared) || MathF.Abs(lengthSquared - 1) > 1e-5f)
            throw new ArgumentException("Ray direction must have unit length.", nameof(unitDirection));
        if (!float.IsFinite(near) || near < 0) throw new ArgumentOutOfRangeException(nameof(near));
        if (!float.IsFinite(far) || far < near) throw new ArgumentOutOfRangeException(nameof(far));
        var ray = new RayGiRay(origin, unitDirection, near, far).ToLocal(inverse);
        float closest = far;
        bool found = false;
        for (int i = 0; i < nodes.Length;)
        {
            ref readonly var node = ref nodes[i];
            if (!RayGiBvh.IntersectsBounds(node.Minimum, node.Maximum, ray, closest))
            {
                i = node.Next;
                continue;
            }
            if (node.Count != 0)
                found |= node.Surface.PickTriangles(scene, scene.Indices.Slice(node.Start, node.Count),
                    ray, visibleFront, sampling, ref closest);
            i++;
        }
        depth = found ? closest : 0;
        return found;
    }
}

internal readonly record struct SurfacePickMaterial(SceneMaterial Material, float Opacity, bool BothSides)
{
    internal static SurfacePickMaterial? From(SceneMaterial material, OriginalFrameMaterialFlags flags, OriginalStyleMaterialBinding binding)
    {
        float opacity = MathF.Min(material.Diffuse.W, 1);
        if (!flags.SurfaceEnabled || opacity <= 0 || opacity < material.AlphaCutoff) return null;
        return new SurfacePickMaterial(material, opacity, binding.DrawsBothSides(flags, opacity));
    }

    internal bool PickTriangles(SceneSnapshot scene, ReadOnlySpan<uint> triangles, RayGiRay ray,
        uint visibleFront, OriginalTextureSampling sampling, ref float closest)
    {
        bool found = false;
        for (int i = 0; i < triangles.Length; i += 3)
        {
            var a = scene.GetVertex((int)triangles[i]);
            var b = scene.GetVertex((int)triangles[i + 1]);
            var c = scene.GetVertex((int)triangles[i + 2]);
            if (!RayGiBvh.IntersectTriangle(a.Position, b.Position, c.Position, ray, closest, out float hit, out var bary, out uint front)
                || (!BothSides && front != visibleFront))
                continue;
            if (Material.DiffuseTexture >= 0)
            {
                var uv = a.Uv * (1 - bary.X - bary.Y) + b.Uv * bary.X + c.Uv * bary.Y;
                float alpha = Opacity * scene.Textures[Material.DiffuseTexture].SampleAlpha(uv, sampling);
                if (alpha <= 0 || alpha < Material.AlphaCutoff) continue;
            }
            closest = hit;
            found = true;
        }
        return found;
    }
}
