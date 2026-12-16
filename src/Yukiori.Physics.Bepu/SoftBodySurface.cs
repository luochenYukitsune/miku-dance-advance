// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Physics.Bepu;

/// <summary>Vertex/face contacts between separate PMX soft components. Barycentric weights
/// distribute the correction and friction impulse onto the contacted face.</summary>
internal static class SoftBodySurface
{
    internal static Vector3 ClosestPoint(Vector3 point, Vector3 a, Vector3 b, Vector3 c, out Vector3 weights)
    {
        var ab = b - a;
        var ac = c - a;
        var ap = point - a;
        float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
        if (d1 <= 0 && d2 <= 0) { weights = Vector3.UnitX; return a; }

        var bp = point - b;
        float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
        if (d3 >= 0 && d4 <= d3) { weights = Vector3.UnitY; return b; }
        float vc = d1 * d4 - d3 * d2;
        if (vc <= 0 && d1 >= 0 && d3 <= 0)
        {
            float v = d1 / (d1 - d3);
            weights = new(1 - v, v, 0);
            return a + ab * v;
        }
        var cp = point - c;
        float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
        if (d6 >= 0 && d5 <= d6) { weights = Vector3.UnitZ; return c; }
        float vb = d5 * d2 - d1 * d6;
        if (vb <= 0 && d2 >= 0 && d6 <= 0)
        {
            float w = d2 / (d2 - d6);
            weights = new(1 - w, 0, w);
            return a + ac * w;
        }
        float va = d3 * d6 - d5 * d4;
        if (va <= 0 && d4 - d3 >= 0 && d5 - d6 >= 0)
        {
            float w = (d4 - d3) / ((d4 - d3) + (d5 - d6));
            weights = new(0, 1 - w, w);
            return b + (c - b) * w;
        }
        float sum = va + vb + vc;
        if (!(sum > 0) || !float.IsFinite(sum)) { weights = Vector3.UnitX; return a; }
        weights = new(va / sum, vb / sum, vc / sum);
        return a + ab * weights.Y + ac * weights.Z;
    }

    internal static void Collide(SoftBodyMesh first, SoftBodyMesh second, float dt)
    {
        var a = first.Settings;
        var b = second.Settings;
        if ((a.CollisionMask & (1 << b.Group)) == 0 || (b.CollisionMask & (1 << a.Group)) == 0) return;
        bool clustered = (a.Flags & 2) != 0;
        if (clustered != ((b.Flags & 2) != 0)) return;
        float margin = a.Margin + b.Margin;
        Bounds(first, out var firstMin, out var firstMax);
        Bounds(second, out var secondMin, out var secondMax);
        var padding = new Vector3(margin);
        if (!Overlaps(firstMin - padding, firstMax + padding, secondMin, secondMax)) return;
        float friction = Math.Clamp(clustered ? Math.Min(a.Config[6], b.Config[6]) : Math.Max(a.Config[6], b.Config[6]), 0, 1);
        float split = clustered ? (Math.Clamp(a.ClusterConfig[5], 0, 1) + Math.Clamp(b.ClusterConfig[5], 0, 1)) * .5f : 1;
        float clusterHardness = Math.Clamp(Math.Max(a.ClusterConfig[2], b.ClusterConfig[2]), 0, 1);
        float hardnessA = clustered ? clusterHardness : Math.Clamp(a.Config[10], 0, 1);
        float hardnessB = clustered ? clusterHardness : Math.Clamp(b.Config[10], 0, 1);
        VertexFaces(first, second, firstMin, firstMax, secondMin, secondMax, margin, friction, hardnessA, hardnessB, split, dt);
        Bounds(first, out firstMin, out firstMax);
        Bounds(second, out secondMin, out secondMax);
        VertexFaces(second, first, secondMin, secondMax, firstMin, firstMax, margin, friction, hardnessB, hardnessA, split, dt);
    }

    private struct BvhNode
    {
        public Vector3 Min, Max;
        public int Left, Right;
    }

    private static void Bounds(SoftBodyMesh mesh, out Vector3 lower, out Vector3 upper)
    {
        lower = new Vector3(float.MaxValue);
        upper = new Vector3(float.MinValue);
        for (int i = 0; i < mesh.Positions.Length; i++)
        {
            lower = Vector3.Min(lower, Vector3.Min(mesh.Previous[i], mesh.Positions[i]));
            upper = Vector3.Max(upper, Vector3.Max(mesh.Previous[i], mesh.Positions[i]));
        }
    }

    private static bool Overlaps(Vector3 aMin, Vector3 aMax, Vector3 bMin, Vector3 bMax)
        => aMin.X <= bMax.X && bMin.X <= aMax.X && aMin.Y <= bMax.Y && bMin.Y <= aMax.Y
            && aMin.Z <= bMax.Z && bMin.Z <= aMax.Z;

    private static int BuildBvh(int[] indices, Vector3[] mins, Vector3[] maxs, int start, int count, BvhNode[] nodes, ref int nodeCount, int depth = 0)
    {
        int nodeIndex = nodeCount++;
        var bMin = new Vector3(float.MaxValue);
        var bMax = new Vector3(float.MinValue);
        var cMin = new Vector3(float.MaxValue);
        var cMax = new Vector3(float.MinValue);
        for (int i = start; i < start + count; ++i)
        {
            int idx = indices[i];
            bMin = Vector3.Min(bMin, mins[idx]);
            bMax = Vector3.Max(bMax, maxs[idx]);
            var center = mins[idx] * .5f + maxs[idx] * .5f;
            cMin = Vector3.Min(cMin, center);
            cMax = Vector3.Max(cMax, center);
        }
        nodes[nodeIndex].Min = bMin;
        nodes[nodeIndex].Max = bMax;
        if (count <= 8)
        {
            nodes[nodeIndex].Left = ~start;
            nodes[nodeIndex].Right = count;
            return nodeIndex;
        }
        var extent = cMax - cMin;
        int axis = extent.X >= extent.Y && extent.X >= extent.Z ? 0 : extent.Y >= extent.Z ? 1 : 2;
        float mid = axis == 0 ? cMin.X * .5f + cMax.X * .5f : axis == 1 ? cMin.Y * .5f + cMax.Y * .5f : cMin.Z * .5f + cMax.Z * .5f;
        int left = start, right = start + count - 1;
        while (left <= right)
        {
            int idx = indices[left];
            float c = axis == 0 ? mins[idx].X * .5f + maxs[idx].X * .5f : axis == 1 ? mins[idx].Y * .5f + maxs[idx].Y * .5f : mins[idx].Z * .5f + maxs[idx].Z * .5f;
            if (c < mid) ++left;
            else { (indices[left], indices[right]) = (indices[right], indices[left]); --right; }
        }
        int leftCount = depth >= 24 ? count / 2 : left - start;
        if (leftCount == 0 || leftCount == count) leftCount = count / 2;
        nodes[nodeIndex].Left = BuildBvh(indices, mins, maxs, start, leftCount, nodes, ref nodeCount, depth + 1);
        nodes[nodeIndex].Right = BuildBvh(indices, mins, maxs, start + leftCount, count - leftCount, nodes, ref nodeCount, depth + 1);
        return nodeIndex;
    }

    private static void QueryBvh(BvhNode[] nodes, int[] indices, Vector3[] mins, Vector3[] maxs,
        Vector3 qMin, Vector3 qMax, List<int> results)
    {
        Span<int> stack = stackalloc int[64];
        int top = 0;
        stack[top++] = 0;
        while (top > 0)
        {
            ref readonly var node = ref nodes[stack[--top]];
            if (!Overlaps(node.Min, node.Max, qMin, qMax)) continue;
            if (node.Left < 0)
            {
                int start = ~node.Left, count = node.Right;
                for (int i = 0; i < count; ++i)
                {
                    int idx = indices[start + i];
                    if (Overlaps(mins[idx], maxs[idx], qMin, qMax)) results.Add(idx);
                }
            }
            else
            {
                stack[top++] = node.Left;
                stack[top++] = node.Right;
            }
        }
    }

    private static void VertexFaces(SoftBodyMesh points, SoftBodyMesh surface, Vector3 pointsMin, Vector3 pointsMax,
        Vector3 surfaceMin, Vector3 surfaceMax, float margin, float friction,
        float pointHardness, float faceHardness, float split, float dt)
    {
        int vertexCount = points.Positions.Length;
        if (vertexCount == 0 || surface.Triangles.Length == 0) return;

        // Filter vertices whose swept AABBs overlap the opposing surface AABB and index them in a BVH
        // so large meshes avoid O(V * T) pairs while keeping deterministic vertex iteration order.
        var queryPad = new Vector3(Math.Max(margin * 2f, 1e-3f));
        var surfMinPad = surfaceMin - queryPad;
        var surfMaxPad = surfaceMax + queryPad;
        var active = new int[vertexCount];
        var vMins = new Vector3[vertexCount];
        var vMaxs = new Vector3[vertexCount];
        int activeCount = 0;
        for (int n = 0; n < vertexCount; ++n)
        {
            var p = points.Positions[n];
            var q = points.Previous[n];
            var vMin = Vector3.Min(q, p);
            var vMax = Vector3.Max(q, p);
            vMins[n] = vMin; vMaxs[n] = vMax;
            if (Overlaps(surfMinPad, surfMaxPad, vMin, vMax)) active[activeCount++] = n;
        }
        if (activeCount == 0) return;

        BvhNode[]? bvh = null;
        if (activeCount > 16)
        {
            bvh = new BvhNode[Math.Max(1, 2 * activeCount)];
            int nodeCount = 0;
            BuildBvh(active, vMins, vMaxs, 0, activeCount, bvh, ref nodeCount);
        }

        var padding = new Vector3(margin);
        var ptsMinPad = pointsMin - queryPad;
        var ptsMaxPad = pointsMax + queryPad;
        var candidates = new List<int>(Math.Min(activeCount, 32));

        for (int f = 0; f < surface.Triangles.Length; f += 3)
        {
            int a = surface.Triangles[f], b = surface.Triangles[f + 1], c = surface.Triangles[f + 2];
            var pa = surface.Positions[a]; var pb = surface.Positions[b]; var pc = surface.Positions[c];
            var oldA = surface.Previous[a]; var oldB = surface.Previous[b]; var oldC = surface.Previous[c];
            var lower = Vector3.Min(Vector3.Min(pa, Vector3.Min(pb, pc)), Vector3.Min(oldA, Vector3.Min(oldB, oldC)));
            var upper = Vector3.Max(Vector3.Max(pa, Vector3.Max(pb, pc)), Vector3.Max(oldA, Vector3.Max(oldB, oldC)));
            var qMin = lower - queryPad;
            var qMax = upper + queryPad;
            if (!Overlaps(qMin, qMax, ptsMinPad, ptsMaxPad)) continue;

            candidates.Clear();
            if (bvh is null)
            {
                for (int i = 0; i < activeCount; ++i)
                {
                    int idx = active[i];
                    if (Overlaps(vMins[idx], vMaxs[idx], qMin, qMax)) candidates.Add(idx);
                }
            }
            else
            {
                QueryBvh(bvh, active, vMins, vMaxs, qMin, qMax, candidates);
                if (candidates.Count > 1) candidates.Sort();
            }

            for (int ci = 0; ci < candidates.Count; ++ci)
            {
                int n = candidates[ci];
                pa = surface.Positions[a]; pb = surface.Positions[b]; pc = surface.Positions[c];
                var point = points.Positions[n];
                var previous = points.Previous[n];
                lower = Vector3.Min(Vector3.Min(pa, Vector3.Min(pb, pc)), Vector3.Min(oldA, Vector3.Min(oldB, oldC)));
                upper = Vector3.Max(Vector3.Max(pa, Vector3.Max(pb, pc)), Vector3.Max(oldA, Vector3.Max(oldB, oldC)));
                if (!Overlaps(lower - padding, upper + padding, Vector3.Min(previous, point), Vector3.Max(previous, point))) continue;
                var axis = Vector3.Cross(pb - pa, pc - pa);
                float length = axis.Length();
                if (!(length > 0) || !float.IsFinite(length)) continue;
                var closest = ClosestPoint(point, pa, pb, pc, out var bary);
                var offset = point - closest;
                float distance = offset.Length();
                var normal = distance > 0 ? offset / distance : axis / length;
                if (distance >= margin)
                {
                    // A fast vertex can traverse the whole thickness in one substep. Intersect the
                    // swept segment with the moving face and check the finite triangle at the hit.
                    var oldAxis = Vector3.Cross(oldB - oldA, oldC - oldA);
                    float oldLength = oldAxis.Length();
                    if (!(oldLength > 0)) continue;
                    var faceNormal = axis / length;
                    float start = Vector3.Dot(previous - oldA, oldAxis / oldLength);
                    float end = Vector3.Dot(point - pa, faceNormal);
                    if (margin == 0 && distance == 0)
                    {
                        // Zero-margin discrete resting/grazing contact on the triangle surface.
                        normal = start < 0 ? -faceNormal : faceNormal;
                        distance = 0;
                    }
                    else if (margin == 0 && start == 0 && end < 0)
                    {
                        var onOld = ClosestPoint(previous, oldA, oldB, oldC, out bary);
                        float oldTolSq = 1e-10f * Math.Max(1f, Math.Max((oldB - oldA).LengthSquared(), (oldC - oldA).LengthSquared()));
                        if (Vector3.DistanceSquared(previous, onOld) > oldTolSq) continue;
                        normal = faceNormal;
                        distance = Vector3.Dot(point - (pa * bary.X + pb * bary.Y + pc * bary.Z), normal);
                    }
                    else
                    {
                        if (start * end >= 0) continue;
                        float fraction = start / (start - end);
                        var hit = Vector3.Lerp(previous, point, fraction);
                        var ha = Vector3.Lerp(oldA, pa, fraction);
                        var hb = Vector3.Lerp(oldB, pb, fraction);
                        var hc = Vector3.Lerp(oldC, pc, fraction);
                        var onFace = ClosestPoint(hit, ha, hb, hc, out bary);
                        float hitTolSq = margin > 0 ? margin * margin : 1e-10f * Math.Max(1f, Math.Max((hb - ha).LengthSquared(), (hc - ha).LengthSquared()));
                        if (Vector3.DistanceSquared(hit, onFace) > hitTolSq) continue;
                        normal = start > 0 ? faceNormal : -faceNormal;
                        distance = Vector3.Dot(point - (pa * bary.X + pb * bary.Y + pc * bary.Z), normal);
                    }
                }
                else
                {
                    var prev = oldA * bary.X + oldB * bary.Y + oldC * bary.Z;
                    if (Vector3.Dot(normal, previous - prev) < 0) { normal = -normal; distance = -distance; }
                }

                float wn = points.InverseMass[n];
                float wa = surface.InverseMass[a] * bary.X, wb = surface.InverseMass[b] * bary.Y, wc = surface.InverseMass[c] * bary.Z;
                float inverseMass = wn + wa * bary.X + wb * bary.Y + wc * bary.Z;
                if (!(inverseMass > 0) || !float.IsFinite(inverseMass)) continue;
                float depth = margin - distance;
                var correction = normal * (depth * split / inverseMass);
                points.Positions[n] += correction * (wn * pointHardness);
                surface.Positions[a] -= correction * (wa * faceHardness);
                surface.Positions[b] -= correction * (wb * faceHardness);
                surface.Positions[c] -= correction * (wc * faceHardness);
                var relative = points.Velocities[n] - (surface.Velocities[a] * bary.X + surface.Velocities[b] * bary.Y + surface.Velocities[c] * bary.Z);
                float approach = Vector3.Dot(relative, normal);
                float bias = depth * (1 - split) * pointHardness / dt;
                if (approach >= bias) continue;
                var tangent = relative - normal * approach;
                float speed = tangent.Length();
                var impulse = normal * (bias - approach);
                if (speed > 0) impulse -= tangent * MathF.Min(1, friction * (bias - approach) / speed);
                impulse /= inverseMass;
                points.Velocities[n] += impulse * wn;
                surface.Velocities[a] -= impulse * wa;
                surface.Velocities[b] -= impulse * wb;
                surface.Velocities[c] -= impulse * wc;
            }
        }
    }
}
