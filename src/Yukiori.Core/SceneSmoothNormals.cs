// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Core;

/// <summary>
/// Immutable vertex-order smooth normal stream baked across welded spatial positions for crack-free
/// anime inverted-hull outlines across UV seams and hard edges.
/// Absence is represented by null; renderers gracefully fall back to raw vertex normals.
/// </summary>
public sealed class SceneSmoothNormals
{
    private readonly Vector3[] normals;
    public ReadOnlySpan<Vector3> Normals => normals;

    public SceneSmoothNormals(ReadOnlySpan<Vector3> normals)
    {
        foreach (var n in normals)
            if (!Finite(n))
                throw new ArgumentException("Smooth normals must be finite.", nameof(normals));
        this.normals = normals.ToArray();
    }

    /// <summary>Returns a copy transformed by an invertible world matrix (inverse-transpose for normals).</summary>
    public SceneSmoothNormals Transform(Matrix4x4 world)
    {
        if (world == Matrix4x4.Identity)
            return this;
        if (!Matrix4x4.Invert(world, out var inverse))
            throw new ArgumentException("World transform must be invertible.", nameof(world));
        var normalTransform = Matrix4x4.Transpose(inverse);
        var transformed = new Vector3[normals.Length];
        for (int i = 0; i < normals.Length; i++)
        {
            var n = Vector3.TransformNormal(normals[i], normalTransform);
            float lenSq = n.LengthSquared();
            transformed[i] = float.IsFinite(lenSq) && lenSq > 1e-12f ? Vector3.Normalize(n) : Vector3.Zero;
        }
        return new SceneSmoothNormals(transformed);
    }

    private static bool Finite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);
}

/// <summary>
/// Pure CPU load-time smooth normal baker. Welds split vertices sharing the same 3D position
/// (across UV seams and hard edges) and averages angle-weighted incident face normals so
/// inverted-hull outlines expand smoothly without cracking.
/// </summary>
public static class SmoothNormalBaker
{
    public const float DefaultWeldEpsilon = 1e-4f;

    public static SceneSmoothNormals Bake(
        ReadOnlySpan<SceneVertex> vertices,
        ReadOnlySpan<uint> indices,
        float weldEpsilon = DefaultWeldEpsilon)
    {
        if (!float.IsFinite(weldEpsilon) || weldEpsilon < 0f)
            throw new ArgumentOutOfRangeException(nameof(weldEpsilon), "Weld epsilon must be finite and nonnegative.");
        if (indices.Length % 3 != 0)
            throw new ArgumentException("Indices must form complete triangles.", nameof(indices));

        int vertexCount = vertices.Length;
        if (vertexCount == 0)
            return new SceneSmoothNormals(ReadOnlySpan<Vector3>.Empty);

        // Step 1: assign each vertex to a welded spatial position group.
        var groupIds = new int[vertexCount];
        int groupCount = 0;
        if (weldEpsilon == 0f)
        {
            var exactMap = new Dictionary<(int X, int Y, int Z), int>(vertexCount);
            for (int i = 0; i < vertexCount; i++)
            {
                var p = vertices[i].Position;
                var key = (CanonicalBits(p.X), CanonicalBits(p.Y), CanonicalBits(p.Z));
                if (!exactMap.TryGetValue(key, out int id))
                {
                    id = groupCount++;
                    exactMap.Add(key, id);
                }
                groupIds[i] = id;
            }
        }
        else
        {
            double invEps = 1.0 / weldEpsilon;
            var quantMap = new Dictionary<(long X, long Y, long Z), int>(vertexCount);
            for (int i = 0; i < vertexCount; i++)
            {
                var p = vertices[i].Position;
                var key = (
                    (long)Math.Round(p.X * invEps),
                    (long)Math.Round(p.Y * invEps),
                    (long)Math.Round(p.Z * invEps));
                if (!quantMap.TryGetValue(key, out int id))
                {
                    id = groupCount++;
                    quantMap.Add(key, id);
                }
                groupIds[i] = id;
            }
        }

        // Step 2: accumulate angle-weighted triangle face normals into each welded position group.
        var groupNormals = new Vector3[groupCount];
        for (int t = 0; t < indices.Length; t += 3)
        {
            uint ia = indices[t];
            uint ib = indices[t + 1];
            uint ic = indices[t + 2];
            if (ia >= (uint)vertexCount || ib >= (uint)vertexCount || ic >= (uint)vertexCount)
                throw new ArgumentException("Triangle index out of range.", nameof(indices));

            Vector3 pa = vertices[(int)ia].Position;
            Vector3 pb = vertices[(int)ib].Position;
            Vector3 pc = vertices[(int)ic].Position;

            Vector3 ab = pb - pa;
            Vector3 ac = pc - pa;
            Vector3 faceCross = Vector3.Cross(ab, ac);
            float crossLenSq = faceCross.LengthSquared();
            if (!float.IsFinite(crossLenSq) || crossLenSq <= 1e-20f)
                continue;

            Vector3 faceNormal = faceCross / MathF.Sqrt(crossLenSq);
            // Align face normal with authored vertex normals so baking is invariant to LH CW vs RH CCW winding.
            Vector3 authoredSum = vertices[(int)ia].Normal + vertices[(int)ib].Normal + vertices[(int)ic].Normal;
            if (authoredSum.LengthSquared() > 1e-12f && Vector3.Dot(faceNormal, authoredSum) < 0f)
                faceNormal = -faceNormal;
            Vector3 bc = pc - pb;

            float angleA = CornerAngle(ab, ac);
            float angleB = CornerAngle(-ab, bc);
            float angleC = CornerAngle(-ac, -bc);

            groupNormals[groupIds[(int)ia]] += faceNormal * angleA;
            groupNormals[groupIds[(int)ib]] += faceNormal * angleB;
            groupNormals[groupIds[(int)ic]] += faceNormal * angleC;
        }

        // Step 3: normalize group normals with safe fallback to each vertex's own normalized render normal
        // (handles unreferenced vertices or opposing double-sided sheets whose face normals cancel).
        var result = new Vector3[vertexCount];
        for (int i = 0; i < vertexCount; i++)
        {
            Vector3 smoothed = groupNormals[groupIds[i]];
            float lenSq = smoothed.LengthSquared();
            if (float.IsFinite(lenSq) && lenSq > 1e-12f)
            {
                result[i] = smoothed / MathF.Sqrt(lenSq);
            }
            else
            {
                Vector3 raw = vertices[i].Normal;
                float rawLenSq = raw.LengthSquared();
                result[i] = float.IsFinite(rawLenSq) && rawLenSq > 1e-12f
                    ? raw / MathF.Sqrt(rawLenSq)
                    : Vector3.Zero;
            }
        }

        return new SceneSmoothNormals(result);
    }

    private static float CornerAngle(Vector3 u, Vector3 v)
    {
        float lu = u.LengthSquared();
        float lv = v.LengthSquared();
        if (lu <= 1e-20f || lv <= 1e-20f)
            return 0f;
        float cos = Math.Clamp(Vector3.Dot(u, v) / MathF.Sqrt(lu * lv), -1f, 1f);
        return MathF.Acos(cos);
    }

    private static int CanonicalBits(float value) => BitConverter.SingleToInt32Bits(value == 0f ? 0f : value);
}
