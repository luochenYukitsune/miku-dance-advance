// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Yukiori.Core;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Yukiori.Rendering.D3D12.ModernV2;

/// <summary>
/// Modern V2 texture cache:
/// - Color textures (Diffuse, Toon, Sphere) use <see cref="Format.R8G8B8A8_UNorm_SRgb"/> hardware linear sampling
///   and linear-space sRGB mipmap downsampling (<see cref="D3D12TextureMipmaps"/> with <c>srgb: true</c>).
/// - Character diffuse textures get full mip chains (eliminating far-field aliasing/shimmering).
/// - Numerical/data textures (SDF, masks, normals) stay <see cref="Format.R8G8B8A8_UNorm"/>.
/// </summary>
internal sealed class ModernV2TextureManager(D3D12GpuRuntime runtime, ModernV2Bindless? bindless = null) : IDisposable
{
    private sealed record IdentityEntry(string Key, ID3D12Resource Resource);

    private readonly Dictionary<string, ID3D12Resource> resources = new(StringComparer.Ordinal);
    private readonly ConditionalWeakTable<SceneTexture, string> sha256Cache = new();
    private readonly ConditionalWeakTable<SceneTexture, IdentityEntry> srgbMipIdentities = new();
    private readonly ConditionalWeakTable<SceneTexture, IdentityEntry> srgbSingleIdentities = new();
    private readonly ConditionalWeakTable<SceneTexture, IdentityEntry> linearMipIdentities = new();
    private readonly ConditionalWeakTable<SceneTexture, IdentityEntry> linearSingleIdentities = new();

    private ID3D12Resource? whiteLinear;
    private ID3D12Resource? flatNormal;
    private ID3D12Resource? blackLinear;
    private bool disposed;

    internal ID3D12Resource GetWhiteLinear()
        => whiteLinear ??= UploadSolidTexture("v2:solid-white-linear", Format.R8G8B8A8_UNorm, [255, 255, 255, 255]);

    internal ID3D12Resource GetFlatNormal()
        => flatNormal ??= UploadSolidTexture("v2:solid-flat-normal", Format.R8G8B8A8_UNorm, [128, 128, 255, 255]);

    internal ID3D12Resource GetBlackLinear()
        => blackLinear ??= UploadSolidTexture("v2:solid-black-linear", Format.R8G8B8A8_UNorm, [0, 0, 0, 255]);

    internal ID3D12Resource GetColorSrgbTexture(SceneTexture texture, bool generateMipmaps)
        => GetTextureInternal(texture, isSrgb: true, generateMipmaps: generateMipmaps);

    internal ID3D12Resource GetLinearDataTexture(SceneTexture texture, bool generateMipmaps = false)
        => GetTextureInternal(texture, isSrgb: false, generateMipmaps: generateMipmaps);

    internal uint ResolveInlineTextureSrv(ModernV2InlineTexture inlineTexture, bool isLinearData, bool generateMipmaps)
    {
        var (gpu, format) = GetOrCreateInlineTexture(inlineTexture, isLinearData, generateMipmaps);
        if (bindless is null)
            throw new InvalidOperationException("ModernV2TextureManager requires a ModernV2Bindless instance to allocate inline texture SRVs.");
        return bindless.AllocateTex2DSrv(gpu, format);
    }

    internal (ID3D12Resource Resource, Format Format) GetOrCreateInlineTexture(
        ModernV2InlineTexture inlineTexture,
        bool isLinearData,
        bool generateMipmaps)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(inlineTexture);
        if (!runtime.IsRecording)
            throw new InvalidOperationException("Modern V2 texture uploads require an open GPU frame.");
        if (string.IsNullOrWhiteSpace(inlineTexture.AssetKey))
            throw new ArgumentException("Inline texture AssetKey must not be empty.", nameof(inlineTexture));
        if (inlineTexture.Width <= 0 || inlineTexture.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(inlineTexture), "Inline texture dimensions must be positive.");

        (Format format, int bpp, bool isRgba8, bool isSrgb) = inlineTexture.Format switch
        {
            ModernV2InlineTextureFormat.Rgba8UnormSrgb => (Format.R8G8B8A8_UNorm_SRgb, 4, true, true),
            ModernV2InlineTextureFormat.Rgba8Unorm => isLinearData
                ? (Format.R8G8B8A8_UNorm, 4, true, false)
                : (Format.R8G8B8A8_UNorm_SRgb, 4, true, true),
            ModernV2InlineTextureFormat.Rgba16Float => (Format.R16G16B16A16_Float, 8, false, false),
            ModernV2InlineTextureFormat.Rgba32Float => (Format.R32G32B32A32_Float, 16, false, false),
            ModernV2InlineTextureFormat.R8Unorm => (Format.R8_UNorm, 1, false, false),
            _ => throw new ArgumentOutOfRangeException(nameof(inlineTexture), $"Unsupported inline texture format: {inlineTexture.Format}"),
        };

        int expectedBytes = checked(inlineTexture.Width * inlineTexture.Height * bpp);
        ReadOnlySpan<byte> pixelSpan = inlineTexture.Pixels.Span;
        if (pixelSpan.Length != expectedBytes)
            throw new ArgumentException(
                $"Inline texture '{inlineTexture.AssetKey}' pixel buffer size {pixelSpan.Length} does not match expected {expectedBytes} bytes ({inlineTexture.Width}x{inlineTexture.Height}x{bpp}).",
                nameof(inlineTexture));

        bool useMips = isRgba8 && generateMipmaps && (inlineTexture.Width > 1 || inlineTexture.Height > 1);
        string pixelHashHex = Convert.ToHexStringLower(SHA256.HashData(pixelSpan));
        string key = $"v2-inline:{inlineTexture.AssetKey}:{format}:{(useMips ? "mip" : "m1")}:{inlineTexture.Width}x{inlineTexture.Height}:{pixelHashHex}";
        if (!resources.TryGetValue(key, out var gpu))
        {
            gpu = isRgba8
                ? UploadRgba8Texture(inlineTexture.Width, inlineTexture.Height, format, pixelSpan, useMips, srgbDownsample: isSrgb)
                : UploadRawTexture2D(inlineTexture.Width, inlineTexture.Height, bpp, format, pixelSpan);
            resources.Add(key, gpu);
            runtime.TextureUploads++;
            runtime.OnAbort(() =>
            {
                if (resources.Remove(key, out var aborted))
                    aborted.Dispose();
            });
        }

        return (gpu, format);
    }

    private ID3D12Resource GetTextureInternal(SceneTexture texture, bool isSrgb, bool generateMipmaps)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(texture);
        if (!runtime.IsRecording)
            throw new InvalidOperationException("Modern V2 texture uploads require an open GPU frame.");

        bool useMips = generateMipmaps && (texture.Width > 1 || texture.Height > 1);
        var table = (isSrgb, useMips) switch
        {
            (true, true) => srgbMipIdentities,
            (true, false) => srgbSingleIdentities,
            (false, true) => linearMipIdentities,
            (false, false) => linearSingleIdentities,
        };

        if (table.TryGetValue(texture, out var id))
        {
            if (resources.TryGetValue(id.Key, out var live) && ReferenceEquals(live, id.Resource))
                return id.Resource;
            table.Remove(texture);
        }

        string hash = sha256Cache.GetValue(texture, static t => Convert.ToHexString(SHA256.HashData(t.Rgba)));
        string key = $"{(isSrgb ? "v2-srgb" : "v2-lin")}:{(useMips ? "mip" : "m1")}:{texture.Width}x{texture.Height}:{hash}";
        if (resources.TryGetValue(key, out var existing))
        {
            table.Add(texture, new IdentityEntry(key, existing));
            return existing;
        }

        Format format = isSrgb ? Format.R8G8B8A8_UNorm_SRgb : Format.R8G8B8A8_UNorm;
        var gpu = UploadRgba8Texture(texture.Width, texture.Height, format, texture.Rgba, useMips, srgbDownsample: isSrgb);
        resources.Add(key, gpu);
        table.Add(texture, new IdentityEntry(key, gpu));
        runtime.TextureUploads++;
        runtime.OnAbort(() =>
        {
            table.Remove(texture);
            if (resources.Remove(key, out var aborted))
                aborted.Dispose();
        });
        return gpu;
    }

    private ID3D12Resource UploadSolidTexture(string key, Format format, ReadOnlySpan<byte> rgba)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (resources.TryGetValue(key, out var existing))
            return existing;
        var gpu = UploadRgba8Texture(1, 1, format, rgba, useMips: false, srgbDownsample: false);
        resources.Add(key, gpu);
        runtime.TextureUploads++;
        runtime.OnAbort(() =>
        {
            if (ReferenceEquals(whiteLinear, gpu)) whiteLinear = null;
            if (ReferenceEquals(flatNormal, gpu)) flatNormal = null;
            if (ReferenceEquals(blackLinear, gpu)) blackLinear = null;
            if (resources.Remove(key, out var aborted))
                aborted.Dispose();
        });
        return gpu;
    }

    private ID3D12Resource UploadRgba8Texture(
        int width, int height, Format format, ReadOnlySpan<byte> pixels, bool useMips, bool srgbDownsample)
    {
        ushort mipCount = useMips ? checked((ushort)D3D12TextureMipmaps.MipLevelCount(width, height)) : (ushort)1;
        byte[]? paddedScratch = null;
        ReadOnlySpan<byte> mip0Pixels = pixels;
        if (mipCount > 1 && srgbDownsample && width > 0 && height > 0)
        {
            bool hasTransparent = false;
            bool hasOpaque = false;
            for (int i = 3; i < pixels.Length; i += 4)
            {
                if (pixels[i] == 0)
                    hasTransparent = true;
                else
                    hasOpaque = true;
                if (hasTransparent && hasOpaque)
                    break;
            }
            if (hasTransparent && hasOpaque)
            {
                paddedScratch = ArrayPool<byte>.Shared.Rent(pixels.Length);
                pixels.CopyTo(paddedScratch);
                D3D12TextureMipmaps.PadTransparentRgb(width, height, paddedScratch.AsSpan(0, pixels.Length));
                mip0Pixels = paddedScratch.AsSpan(0, pixels.Length);
            }
        }

        var desc = ResourceDescription.Texture2D(format, (uint)width, (uint)height, mipLevels: mipCount);
        var gpu = runtime.Device.CreateCommittedResource(HeapType.Default, desc, ResourceStates.CopyDest);
        try
        {
            var layouts = new PlacedSubresourceFootPrint[mipCount];
            var rows = new int[mipCount];
            var sizes = new ulong[mipCount];
            runtime.Device.GetCopyableFootprints(desc, 0, mipCount, 0, layouts, rows, sizes, out ulong totalSize);

            var upload = runtime.Own(runtime.Device.CreateCommittedResource(
                HeapType.Upload, ResourceDescription.Buffer(totalSize), ResourceStates.GenericRead));
            var mapped = upload.Map<byte>(0, checked((int)totalSize));
            try
            {
                CopyMipRows(width, height, mip0Pixels, mapped, layouts[0]);
                if (mipCount > 1)
                {
                    int prevW = width, prevH = height;
                    byte[]? prevPixels = null;
                    byte[]? nextPixels = null;
                    for (int mip = 1; mip < mipCount; mip++)
                    {
                        int mipW = Math.Max(1, prevW >> 1);
                        int mipH = Math.Max(1, prevH >> 1);
                        int byteCount = checked(mipW * mipH * 4);
                        byte[] dstBuf = nextPixels is not null && nextPixels.Length >= byteCount ? nextPixels : new byte[byteCount];
                        var dstSpan = dstBuf.AsSpan(0, byteCount);
                        ReadOnlySpan<byte> srcSpan = prevPixels is null ? mip0Pixels : prevPixels.AsSpan(0, checked(prevW * prevH * 4));
                        D3D12TextureMipmaps.DownsampleBox2x2(prevW, prevH, srcSpan, mipW, mipH, dstSpan, srgb: srgbDownsample);
                        CopyMipRows(mipW, mipH, dstSpan, mapped, layouts[mip]);
                        nextPixels = prevPixels;
                        prevPixels = dstBuf;
                        prevW = mipW;
                        prevH = mipH;
                    }
                }
            }
            finally
            {
                upload.Unmap(0);
            }

            for (int mip = 0; mip < mipCount; mip++)
                runtime.Commands.CopyTextureRegion(new TextureCopyLocation(gpu, mip), 0, 0, 0, new TextureCopyLocation(upload, layouts[mip]));

            runtime.Commands.ResourceBarrierTransition(
                gpu, ResourceStates.CopyDest, ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource);
            return gpu;
        }
        catch
        {
            gpu.Dispose();
            throw;
        }
        finally
        {
            if (paddedScratch is not null)
                ArrayPool<byte>.Shared.Return(paddedScratch);
        }
    }

    private ID3D12Resource UploadRawTexture2D(
        int width, int height, int bytesPerPixel, Format format, ReadOnlySpan<byte> pixels)
    {
        var desc = ResourceDescription.Texture2D(format, (uint)width, (uint)height, mipLevels: 1);
        var gpu = runtime.Device.CreateCommittedResource(HeapType.Default, desc, ResourceStates.CopyDest);
        try
        {
            var layouts = new PlacedSubresourceFootPrint[1];
            var rows = new int[1];
            var sizes = new ulong[1];
            runtime.Device.GetCopyableFootprints(desc, 0, 1, 0, layouts, rows, sizes, out ulong totalSize);

            var upload = runtime.Own(runtime.Device.CreateCommittedResource(
                HeapType.Upload, ResourceDescription.Buffer(totalSize), ResourceStates.GenericRead));
            var mapped = upload.Map<byte>(0, checked((int)totalSize));
            try
            {
                int rowBytes = checked(width * bytesPerPixel);
                int baseOffset = checked((int)layouts[0].Offset);
                int pitch = layouts[0].Footprint.RowPitch;
                for (int y = 0; y < height; y++)
                    pixels.Slice(y * rowBytes, rowBytes).CopyTo(mapped.Slice(baseOffset + y * pitch, rowBytes));
            }
            finally
            {
                upload.Unmap(0);
            }

            runtime.Commands.CopyTextureRegion(new TextureCopyLocation(gpu, 0), 0, 0, 0, new TextureCopyLocation(upload, layouts[0]));
            runtime.Commands.ResourceBarrierTransition(
                gpu, ResourceStates.CopyDest, ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource);
            return gpu;
        }
        catch
        {
            gpu.Dispose();
            throw;
        }
    }

    private static void CopyMipRows(int width, int height, ReadOnlySpan<byte> pixels, Span<byte> mapped, PlacedSubresourceFootPrint layout)
    {
        int rowBytes = checked(width * 4);
        int baseOffset = checked((int)layout.Offset);
        int pitch = layout.Footprint.RowPitch;
        for (int y = 0; y < height; y++)
            pixels.Slice(y * rowBytes, rowBytes).CopyTo(mapped.Slice(baseOffset + y * pitch, rowBytes));
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (var resource in resources.Values)
            resource.Dispose();
        resources.Clear();
        whiteLinear = null;
        flatNormal = null;
        blackLinear = null;
    }
}
