// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers;
using Yukiori.Core;

namespace Yukiori.Rendering.D3D12;

internal readonly record struct D3D12TextureMipLevel(int Width, int Height, byte[] Pixels);

/// <summary>CPU 2x2 box mip-chain generator for straight-alpha RGBA8 UNorm textures (<see cref="SceneTexture"/>).
/// RGB averages are weighted by source alpha when nonzero so transparent cutout fringes never darken.</summary>
internal static class D3D12TextureMipmaps
{
    private const int LinearToSrgbLutSize = 4096;
    private static readonly float[] SrgbByteToLinearLut = CreateSrgbToLinearLut();
    private static readonly byte[] LinearToSrgbLut = CreateLinearToSrgbLut();

    private static float[] CreateSrgbToLinearLut()
    {
        var lut = new float[256];
        for (int i = 0; i < 256; i++)
        {
            float s = i / 255f;
            lut[i] = s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
        }
        return lut;
    }

    private static byte[] CreateLinearToSrgbLut()
    {
        var lut = new byte[LinearToSrgbLutSize + 1];
        for (int i = 0; i <= LinearToSrgbLutSize; i++)
        {
            float c = (float)i / LinearToSrgbLutSize;
            float s = c <= 0.0031308f ? c * 12.92f : 1.055f * MathF.Pow(c, 1f / 2.4f) - 0.055f;
            lut[i] = (byte)Math.Clamp((int)MathF.Round(s * 255f), 0, 255);
        }
        return lut;
    }

    internal static byte LinearToSrgbByte(float linear)
    {
        if (linear <= 0f) return 0;
        if (linear >= 1f) return 255;
        if (linear <= 0.0031308f)
            return (byte)Math.Clamp((int)(linear * (12.92f * 255f) + 0.5f), 0, 255);
        return LinearToSrgbLut[(int)(linear * LinearToSrgbLutSize + 0.5f)];
    }

    internal static int MipLevelCount(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        int levels = 1;
        while (width > 1 || height > 1)
        {
            width = Math.Max(1, width >> 1);
            height = Math.Max(1, height >> 1);
            levels++;
        }
        return levels;
    }

    internal static D3D12TextureMipLevel[] BuildMipChain(SceneTexture texture, bool srgb = false)
    {
        ArgumentNullException.ThrowIfNull(texture);
        return BuildMipChain(texture.Width, texture.Height, texture.Rgba, srgb);
    }

    internal static D3D12TextureMipLevel[] BuildMipChain(int width, int height, ReadOnlySpan<byte> rgba, bool srgb = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        long expected = (long)width * height * 4;
        if (rgba.Length != expected)
            throw new ArgumentException($"Expected {expected} RGBA8 bytes for {width}x{height}, got {rgba.Length}.", nameof(rgba));

        int count = MipLevelCount(width, height);
        var chain = new D3D12TextureMipLevel[count];
        chain[0] = new(width, height, rgba.ToArray());

        int srcWidth = width, srcHeight = height;
        for (int level = 1; level < count; level++)
        {
            int dstWidth = Math.Max(1, srcWidth >> 1);
            int dstHeight = Math.Max(1, srcHeight >> 1);
            var dst = new byte[checked(dstWidth * dstHeight * 4)];
            DownsampleBox2x2(srcWidth, srcHeight, chain[level - 1].Pixels, dstWidth, dstHeight, dst, srgb);
            chain[level] = new(dstWidth, dstHeight, dst);
            srcWidth = dstWidth;
            srcHeight = dstHeight;
        }
        return chain;
    }

    /// <summary>O(W*H) 8-connected BFS edge-color dilation into alpha==0 texels for textures containing mixed transparent and opaque texels.</summary>
    internal static void PadTransparentRgb(int width, int height, Span<byte> rgba)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        long expected = (long)width * height * 4;
        if (rgba.Length != expected)
            throw new ArgumentException($"Expected {expected} RGBA8 bytes for {width}x{height}, got {rgba.Length}.", nameof(rgba));

        int total = checked(width * height);
        bool hasZeroAlpha = false;
        bool hasNonZeroAlpha = false;
        for (int i = 0; i < total; i++)
        {
            byte a = rgba[i * 4 + 3];
            if (a == 0) hasZeroAlpha = true;
            else hasNonZeroAlpha = true;
            if (hasZeroAlpha && hasNonZeroAlpha) break;
        }
        if (!hasZeroAlpha || !hasNonZeroAlpha)
            return;

        byte[] visited = ArrayPool<byte>.Shared.Rent(total);
        int[] queue = ArrayPool<int>.Shared.Rent(total);
        try
        {
            visited.AsSpan(0, total).Clear();
            int head = 0;
            int tail = 0;

            for (int y = 0; y < height; y++)
            {
                int rowBase = y * width;
                for (int x = 0; x < width; x++)
                {
                    int idx = rowBase + x;
                    if (rgba[idx * 4 + 3] == 0)
                        continue;

                    visited[idx] = 1;
                    bool bordersTransparent =
                        (x > 0 && rgba[(idx - 1) * 4 + 3] == 0) ||
                        (x + 1 < width && rgba[(idx + 1) * 4 + 3] == 0) ||
                        (y > 0 && rgba[(idx - width) * 4 + 3] == 0) ||
                        (y + 1 < height && rgba[(idx + width) * 4 + 3] == 0);
                    if (bordersTransparent)
                        queue[tail++] = idx;
                }
            }

            while (head < tail)
            {
                int cur = queue[head++];
                int cx = cur % width;
                int cy = cur / width;
                int curByte = cur * 4;
                byte r = rgba[curByte];
                byte g = rgba[curByte + 1];
                byte b = rgba[curByte + 2];

                int yMin = Math.Max(0, cy - 1);
                int yMax = Math.Min(height - 1, cy + 1);
                int xMin = Math.Max(0, cx - 1);
                int xMax = Math.Min(width - 1, cx + 1);

                for (int ny = yMin; ny <= yMax; ny++)
                {
                    int nRow = ny * width;
                    for (int nx = xMin; nx <= xMax; nx++)
                    {
                        int nIdx = nRow + nx;
                        if (visited[nIdx] != 0)
                            continue;
                        visited[nIdx] = 1;
                        int nByte = nIdx * 4;
                        rgba[nByte] = r;
                        rgba[nByte + 1] = g;
                        rgba[nByte + 2] = b;
                        queue[tail++] = nIdx;
                    }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(visited);
            ArrayPool<int>.Shared.Return(queue);
        }
    }

    internal static void DownsampleBox2x2(
        int srcWidth, int srcHeight, ReadOnlySpan<byte> srcRgba,
        int dstWidth, int dstHeight, Span<byte> dstRgba,
        bool srgb = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(srcWidth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(srcHeight, 1);
        int expectedWidth = Math.Max(1, srcWidth >> 1);
        int expectedHeight = Math.Max(1, srcHeight >> 1);
        if (dstWidth != expectedWidth || dstHeight != expectedHeight)
            throw new ArgumentException($"Expected destination dimensions {expectedWidth}x{expectedHeight}, got {dstWidth}x{dstHeight}.");
        if (srcRgba.Length != (long)srcWidth * srcHeight * 4)
            throw new ArgumentException("Source buffer length does not match source texture dimensions.", nameof(srcRgba));
        if (dstRgba.Length != (long)dstWidth * dstHeight * 4)
            throw new ArgumentException("Destination buffer length does not match destination mip dimensions.", nameof(dstRgba));

        int sampleXCount = srcWidth > 1 ? 2 : 1;
        int sampleYCount = srcHeight > 1 ? 2 : 1;
        int sampleCount = sampleXCount * sampleYCount;
        int halfSamples = sampleCount >> 1;
        int srcStride = checked(srcWidth * 4);
        int dstStride = checked(dstWidth * 4);
        int degree = Math.Clamp(Environment.ProcessorCount, 1, 8);

        unsafe
        {
            fixed (byte* srcPtr = srcRgba)
            fixed (byte* dstPtr = dstRgba)
            {
                if ((long)dstWidth * dstHeight < 16_384 || degree == 1 || dstHeight <= 1 || srcRgba.Overlaps(dstRgba))
                {
                    if (srgb)
                        DownsampleRowRangeSrgb(srcPtr, dstPtr, 0, dstHeight, dstWidth, srcStride, dstStride,
                            sampleXCount, sampleYCount, sampleCount, halfSamples);
                    else
                        DownsampleRowRange(srcPtr, dstPtr, 0, dstHeight, dstWidth, srcStride, dstStride,
                            sampleXCount, sampleYCount, sampleCount, halfSamples);
                }
                else
                {
                    nint srcAddress = (nint)srcPtr;
                    nint dstAddress = (nint)dstPtr;
                    int rowsPerChunk = Math.Clamp(dstHeight / (degree * 4), 4, 64);
                    int chunkCount = (dstHeight + rowsPerChunk - 1) / rowsPerChunk;
                    // Buffers remain pinned until every worker joins; each chunk writes disjoint destination rows.
                    Parallel.For(0, chunkCount,
                        new ParallelOptions { MaxDegreeOfParallelism = degree, TaskScheduler = TaskScheduler.Default },
                        chunk =>
                        {
                            int startY = chunk * rowsPerChunk;
                            int endY = Math.Min(startY + rowsPerChunk, dstHeight);
                            if (srgb)
                                DownsampleRowRangeSrgb((byte*)srcAddress, (byte*)dstAddress, startY, endY, dstWidth,
                                    srcStride, dstStride, sampleXCount, sampleYCount, sampleCount, halfSamples);
                            else
                                DownsampleRowRange((byte*)srcAddress, (byte*)dstAddress, startY, endY, dstWidth,
                                    srcStride, dstStride, sampleXCount, sampleYCount, sampleCount, halfSamples);
                        });
                }
            }
        }
    }

    private static unsafe void DownsampleRowRange(
        byte* src, byte* dst, int startY, int endY, int dstWidth,
        int srcStride, int dstStride, int sampleXCount, int sampleYCount, int sampleCount, int halfSamples)
    {
        for (int dy = startY; dy < endY; dy++)
        {
            int sy0 = dy * 2;
            byte* dstRow = dst + (nuint)(long)dy * (nuint)dstStride;
            for (int dx = 0; dx < dstWidth; dx++)
            {
                int sx0 = dx * 2;
                int sumR = 0, sumG = 0, sumB = 0, sumA = 0;
                int rawR = 0, rawG = 0, rawB = 0;
                int nonZeroRgb = 0;
                for (int oy = 0; oy < sampleYCount; oy++)
                {
                    byte* rowBase = src + (nuint)((long)(sy0 + oy) * srcStride + (long)sx0 * 4);
                    for (int ox = 0; ox < sampleXCount; ox++)
                    {
                        byte* p = rowBase + ox * 4;
                        int r = p[0];
                        int g = p[1];
                        int b = p[2];
                        int a = p[3];
                        if ((r | g | b) != 0)
                        {
                            rawR += r;
                            rawG += g;
                            rawB += b;
                            nonZeroRgb++;
                        }
                        sumR += r * a;
                        sumG += g * a;
                        sumB += b * a;
                        sumA += a;
                    }
                }

                byte* dstPixel = dstRow + dx * 4;
                int outA = (sumA + halfSamples) / sampleCount;
                if (sumA > 0)
                {
                    int halfWeight = sumA >> 1;
                    dstPixel[0] = (byte)Math.Clamp((sumR + halfWeight) / sumA, 0, 255);
                    dstPixel[1] = (byte)Math.Clamp((sumG + halfWeight) / sumA, 0, 255);
                    dstPixel[2] = (byte)Math.Clamp((sumB + halfWeight) / sumA, 0, 255);
                }
                else if (nonZeroRgb > 0)
                {
                    int halfNz = nonZeroRgb >> 1;
                    dstPixel[0] = (byte)Math.Clamp((rawR + halfNz) / nonZeroRgb, 0, 255);
                    dstPixel[1] = (byte)Math.Clamp((rawG + halfNz) / nonZeroRgb, 0, 255);
                    dstPixel[2] = (byte)Math.Clamp((rawB + halfNz) / nonZeroRgb, 0, 255);
                }
                else
                {
                    dstPixel[0] = 0;
                    dstPixel[1] = 0;
                    dstPixel[2] = 0;
                }
                dstPixel[3] = (byte)Math.Clamp(outA, 0, 255);
            }
        }
    }

    /// <summary>Alpha-weighted 2x2 box filter in linear light space for sRGB textures, re-encoded to sRGB.
    /// Alpha remains linear so opacity coverage is preserved without darkening far mips.</summary>
    private static unsafe void DownsampleRowRangeSrgb(
        byte* src, byte* dst, int startY, int endY, int dstWidth,
        int srcStride, int dstStride, int sampleXCount, int sampleYCount, int sampleCount, int halfSamples)
    {
        float[] toLinear = SrgbByteToLinearLut;
        byte[] toSrgb = LinearToSrgbLut;
        float invSamples = 1f / sampleCount;
        for (int dy = startY; dy < endY; dy++)
        {
            int sy0 = dy * 2;
            byte* dstRow = dst + (nuint)(long)dy * (nuint)dstStride;
            for (int dx = 0; dx < dstWidth; dx++)
            {
                int sx0 = dx * 2;
                float sumR = 0f, sumG = 0f, sumB = 0f;
                float rawR = 0f, rawG = 0f, rawB = 0f;
                int sumA = 0;
                int nonZeroRgb = 0;
                for (int oy = 0; oy < sampleYCount; oy++)
                {
                    byte* rowBase = src + (nuint)((long)(sy0 + oy) * srcStride + (long)sx0 * 4);
                    for (int ox = 0; ox < sampleXCount; ox++)
                    {
                        byte* p = rowBase + ox * 4;
                        float r = toLinear[p[0]];
                        float g = toLinear[p[1]];
                        float b = toLinear[p[2]];
                        int a = p[3];
                        if ((p[0] | p[1] | p[2]) != 0)
                        {
                            rawR += r;
                            rawG += g;
                            rawB += b;
                            nonZeroRgb++;
                        }
                        sumR += r * a;
                        sumG += g * a;
                        sumB += b * a;
                        sumA += a;
                    }
                }

                byte* dstPixel = dstRow + dx * 4;
                int outA = (sumA + halfSamples) / sampleCount;
                float linR, linG, linB;
                if (sumA > 0)
                {
                    float invW = 1f / sumA;
                    linR = sumR * invW;
                    linG = sumG * invW;
                    linB = sumB * invW;
                }
                else if (nonZeroRgb > 0)
                {
                    float invNz = 1f / nonZeroRgb;
                    linR = rawR * invNz;
                    linG = rawG * invNz;
                    linB = rawB * invNz;
                }
                else
                {
                    linR = 0f;
                    linG = 0f;
                    linB = 0f;
                }
                dstPixel[0] = linR <= 0.0031308f ? (byte)Math.Clamp((int)(linR * (12.92f * 255f) + 0.5f), 0, 255) : toSrgb[Math.Clamp((int)(linR * LinearToSrgbLutSize + 0.5f), 0, LinearToSrgbLutSize)];
                dstPixel[1] = linG <= 0.0031308f ? (byte)Math.Clamp((int)(linG * (12.92f * 255f) + 0.5f), 0, 255) : toSrgb[Math.Clamp((int)(linG * LinearToSrgbLutSize + 0.5f), 0, LinearToSrgbLutSize)];
                dstPixel[2] = linB <= 0.0031308f ? (byte)Math.Clamp((int)(linB * (12.92f * 255f) + 0.5f), 0, 255) : toSrgb[Math.Clamp((int)(linB * LinearToSrgbLutSize + 0.5f), 0, LinearToSrgbLutSize)];
                dstPixel[3] = (byte)Math.Clamp(outA, 0, 255);
            }
        }
    }
}
