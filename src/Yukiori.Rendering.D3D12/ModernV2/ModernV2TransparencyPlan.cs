// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;

namespace Yukiori.Rendering.D3D12.ModernV2;

/// <summary>Conservative screen bounds and allocation proof for exact tiled fragment lists.</summary>
internal sealed class ModernV2TransparencyPlan(int width, int height, int sampleCount, ModernV2TransparencyPlan.Tile[] tiles)
{
    // The buffer is reused across tiles and SSAA samples. The cap bounds scratch per GPU recording slot,
    // regardless of the viewport dimensions or the number of near-overlapping transparent materials.
    internal const int MaximumBufferBytes = 32 * 1024 * 1024;
    internal const int NodeBytes = 28;
    internal readonly record struct Rect(int Left, int Top, int Right, int Bottom)
    {
        internal int Width => Right - Left;
        internal int Height => Bottom - Top;
        internal bool IsEmpty => Width <= 0 || Height <= 0;
        internal long Area => IsEmpty ? 0 : (long)Width * Height;
        internal Rect Intersect(Rect other) => new(Math.Max(Left, other.Left), Math.Max(Top, other.Top),
            Math.Min(Right, other.Right), Math.Min(Bottom, other.Bottom));
    }

    internal readonly record struct Bounds(Rect Rect, float MinDepth, float MaxDepth)
    {
        internal bool Overlaps(Bounds other)
            => MinDepth <= other.MaxDepth && MaxDepth >= other.MinDepth && !Rect.Intersect(other.Rect).IsEmpty;
    }

    internal readonly record struct PrimitiveCoverage(Rect Rect, int Count);
    internal readonly record struct Tile(Rect Rect, int MaxFragments)
    {
        internal int Bytes(int samples) => checked((int)(4 + 4L * samples * Rect.Area + (long)MaxFragments * NodeBytes));
    }

    internal int Width { get; } = width;
    internal int Height { get; } = height;
    internal int SampleCount { get; } = sampleCount;
    internal Tile[] Tiles { get; } = tiles;

    internal static Bounds Project(OriginalVisibilityBounds bounds, Matrix4x4 projection, int width, int height)
    {
        var (min, max) = bounds;
        Span<Vector3> corners = stackalloc Vector3[8];
        for (int i = 0; i < corners.Length; i++)
            corners[i] = new((i & 1) == 0 ? min.X : max.X, (i & 2) == 0 ? min.Y : max.Y, (i & 4) == 0 ? min.Z : max.Z);
        return Project(corners, projection, width, height);
    }

    internal static Bounds Project(ReadOnlySpan<Vector3> points, Matrix4x4 projection, int width, int height)
    {
        Vector3 min = new(float.PositiveInfinity), max = new(float.NegativeInfinity);
        foreach (var point in points)
        {
            Vector4 clip = Vector4.Transform(new Vector4(point, 1f), projection);
            if (clip.W <= 1e-5f || !float.IsFinite(clip.X) || !float.IsFinite(clip.Y) || !float.IsFinite(clip.Z) || !float.IsFinite(clip.W))
                return new(new(0, 0, width, height), 0f, 1f);
            Vector3 ndc = new Vector3(clip.X, clip.Y, clip.Z) / clip.W;
            min = Vector3.Min(min, ndc);
            max = Vector3.Max(max, ndc);
        }

        // Cover raster snapping, supported multisample patterns and arithmetic differences
        // between CPU projection and the GPU vertex shader, including boundary pixels.
        const float rasterMargin = 2f;
        static int X(float ndc, int extent, bool upper)
            => (int)Math.Clamp((ndc * 0.5f + 0.5f) * extent + (upper ? rasterMargin + 1f : -rasterMargin), 0f, extent);
        static int Y(float ndc, int extent, bool upper)
            => (int)Math.Clamp((0.5f - ndc * 0.5f) * extent + (upper ? rasterMargin + 1f : -rasterMargin), 0f, extent);
        return new(new(X(min.X, width, false), Y(max.Y, height, false), X(max.X, width, true), Y(min.Y, height, true)),
            min.Z - 1e-5f, max.Z + 1e-5f);
    }

    internal static ModernV2TransparencyPlan Create(int width, int height, int samples, List<PrimitiveCoverage> coverage, List<Tile> scratch)
    {
        scratch.Clear();
        Split(new(0, 0, width, height));
        return new(width, height, samples, scratch.ToArray());

        void Split(Rect rect)
        {
            long maxFragments = 0;
            // A rasterized triangle contributes at most one fragment to each covered pixel/sample.
            long capacity = (MaximumBufferBytes - 4L - 4L * samples * rect.Area) / NodeBytes;
            foreach (var primitive in coverage)
            {
                maxFragments += rect.Intersect(primitive.Rect).Area * primitive.Count * samples;
                if (maxFragments > capacity) break;
            }
            if (maxFragments == 0 && capacity >= 0)
                return;
            if (maxFragments <= capacity)
            {
                scratch.Add(new(rect, checked((int)maxFragments)));
                return;
            }
            if (rect.Width >= rect.Height && rect.Width > 1)
            {
                int mid = rect.Left + rect.Width / 2;
                Split(rect with { Right = mid });
                Split(rect with { Left = mid });
            }
            else if (rect.Height > 1)
            {
                int mid = rect.Top + rect.Height / 2;
                Split(rect with { Bottom = mid });
                Split(rect with { Top = mid });
            }
            else
            {
                throw new InvalidOperationException("Transparent crossing geometry exceeds the exact fragment budget for one pixel.");
            }
        }
    }
}
