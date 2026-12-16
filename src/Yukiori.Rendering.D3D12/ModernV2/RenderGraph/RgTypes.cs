// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Yukiori.Rendering.D3D12.ModernV2.RenderGraph;

public readonly record struct RgTextureHandle(int Index)
{
    public bool IsValid => Index >= 0;
    public static RgTextureHandle Invalid => new(-1);
}

public readonly record struct RgBufferHandle(int Index)
{
    public bool IsValid => Index >= 0;
    public static RgBufferHandle Invalid => new(-1);
}

public sealed record RgTextureDesc(
    string Name,
    int Width,
    int Height,
    Format Format,
    ResourceFlags Flags = ResourceFlags.AllowRenderTarget,
    int MipLevels = 1,
    int ArraySize = 1,
    ClearValue? OptimizedClearValue = null,
    Format? DsvFormat = null,
    Format? SrvFormat = null,
    Format? RtvFormat = null,
    Format? UavFormat = null,
    int SampleCount = 1);

public sealed record RgBufferDesc(
    string Name,
    ulong SizeInBytes,
    ResourceFlags Flags = ResourceFlags.AllowUnorderedAccess);

public enum RgResourceUsage
{
    ShaderRead,
    PixelShaderRead,
    NonPixelShaderRead,
    RenderTarget,
    DepthWrite,
    DepthRead,
    UnorderedAccess,
    CopySource,
    CopyDest,
    Present,
}

public enum RgHeapCategory
{
    RtDsTexture,
    NonRtDsTexture,
    Buffer,
}

public enum RgResourceKind
{
    Texture,
    Buffer,
}

public readonly record struct RgResourceId(RgResourceKind Kind, int Index)
{
    public bool IsValid => Index >= 0;
    public RgTextureHandle AsTextureHandle() => Kind == RgResourceKind.Texture
        ? new(Index)
        : throw new InvalidOperationException($"Resource {this} is not a texture.");
    public RgBufferHandle AsBufferHandle() => Kind == RgResourceKind.Buffer
        ? new(Index)
        : throw new InvalidOperationException($"Resource {this} is not a buffer.");
    public override string ToString() => $"{Kind}#{Index}";
}

public readonly record struct RgAllocationInfo(ulong SizeInBytes, ulong Alignment);

public readonly record struct RgAllocationQuery(
    RgResourceId ResourceId,
    RgHeapCategory HeapCategory,
    RgTextureDesc? TextureDesc,
    RgBufferDesc? BufferDesc);

public sealed record RgExecutionStatistics(
    int TotalDeclaredPasses,
    int ExecutedPasses,
    int CulledPasses,
    int TransientResourceCount,
    int AliasedResourceCount,
    ulong TotalUnaliasedBytes,
    ulong AliasedHeapBytes,
    ulong AliasingSavingsBytes,
    int TransitionBarrierCount,
    int AliasingBarrierCount,
    int UavBarrierCount,
    int DiscardedAliasedResourceCount = 0);

internal static class RgResourceHelper
{
    internal const ulong DefaultPlacementAlignment = 65536UL;

    internal static ResourceStates ToResourceState(RgResourceUsage usage) => usage switch
    {
        RgResourceUsage.ShaderRead => ResourceStates.PixelShaderResource | ResourceStates.NonPixelShaderResource,
        RgResourceUsage.PixelShaderRead => ResourceStates.PixelShaderResource,
        RgResourceUsage.NonPixelShaderRead => ResourceStates.NonPixelShaderResource,
        RgResourceUsage.RenderTarget => ResourceStates.RenderTarget,
        RgResourceUsage.DepthWrite => ResourceStates.DepthWrite,
        RgResourceUsage.DepthRead => ResourceStates.DepthRead,
        RgResourceUsage.UnorderedAccess => ResourceStates.UnorderedAccess,
        RgResourceUsage.CopySource => ResourceStates.CopySource,
        RgResourceUsage.CopyDest => ResourceStates.CopyDest,
        RgResourceUsage.Present => ResourceStates.Present,
        _ => throw new ArgumentOutOfRangeException(nameof(usage), usage, "Unsupported RenderGraph resource usage."),
    };

    internal static bool IsReadOnlyState(ResourceStates state)
    {
        const ResourceStates readOnlyMask =
            ResourceStates.VertexAndConstantBuffer |
            ResourceStates.IndexBuffer |
            ResourceStates.DepthRead |
            ResourceStates.NonPixelShaderResource |
            ResourceStates.PixelShaderResource |
            ResourceStates.IndirectArgument |
            ResourceStates.CopySource |
            ResourceStates.ShadingRateSource;

        return state != ResourceStates.Common && (state & ~readOnlyMask) == 0;
    }

    internal static bool IsWriteCapableUsage(RgResourceUsage usage) => usage is
        RgResourceUsage.RenderTarget or
        RgResourceUsage.DepthWrite or
        RgResourceUsage.UnorderedAccess or
        RgResourceUsage.CopyDest;

    internal static ResourceStates CombinePassStates(
        string passName,
        string resourceName,
        ResourceStates existing,
        ResourceStates added)
    {
        if (existing == added) return existing;
        if (IsReadOnlyState(existing) && IsReadOnlyState(added))
            return existing | added;

        throw new InvalidOperationException(
            $"Pass '{passName}' declared incompatible states ({existing} and {added}) for resource '{resourceName}'.");
    }

    internal static RgHeapCategory ClassifyTexture(ResourceFlags flags)
        => (flags & (ResourceFlags.AllowRenderTarget | ResourceFlags.AllowDepthStencil)) != 0
            ? RgHeapCategory.RtDsTexture
            : RgHeapCategory.NonRtDsTexture;

    internal static HeapFlags ToHeapFlags(RgHeapCategory category) => category switch
    {
        RgHeapCategory.RtDsTexture => HeapFlags.AllowOnlyRtDomainShaderTextures,
        RgHeapCategory.NonRtDsTexture => HeapFlags.AllowOnlyNonRtDomainShaderTextures,
        RgHeapCategory.Buffer => HeapFlags.AllowOnlyBuffers,
        _ => throw new ArgumentOutOfRangeException(nameof(category), category, "Unsupported heap category."),
    };

    internal static ulong AlignUp(ulong value, ulong alignment)
    {
        if (alignment <= 1UL) return value;
        if ((alignment & (alignment - 1UL)) == 0UL)
        {
            ulong mask = alignment - 1UL;
            return checked(value + mask) & ~mask;
        }
        ulong remainder = value % alignment;
        return remainder == 0UL ? value : checked(value + (alignment - remainder));
    }

    internal static Format ResolveDsvFormat(RgTextureDesc desc)
    {
        if (desc.DsvFormat is Format explicitFormat) return explicitFormat;
        return desc.Format switch
        {
            Format.R32_Typeless => Format.D32_Float,
            Format.R24G8_Typeless => Format.D24_UNorm_S8_UInt,
            Format.R16_Typeless => Format.D16_UNorm,
            Format.R32G8X24_Typeless => Format.D32_Float_S8X24_UInt,
            _ => desc.Format,
        };
    }

    internal static Format ResolveSrvFormat(RgTextureDesc desc)
    {
        if (desc.SrvFormat is Format explicitFormat) return explicitFormat;
        return desc.Format switch
        {
            Format.R32_Typeless or Format.D32_Float => Format.R32_Float,
            Format.R24G8_Typeless or Format.D24_UNorm_S8_UInt => Format.R24_UNorm_X8_Typeless,
            Format.R16_Typeless or Format.D16_UNorm => Format.R16_UNorm,
            Format.R32G8X24_Typeless or Format.D32_Float_S8X24_UInt => Format.R32_Float_X8X24_Typeless,
            _ => desc.Format,
        };
    }

    internal static Format ResolveRtvFormat(RgTextureDesc desc) => desc.RtvFormat ?? desc.Format;

    internal static Format ResolveUavFormat(RgTextureDesc desc) => desc.UavFormat ?? desc.Format;

    internal static bool IsTypelessDepthFormat(Format format) => format is
        Format.R32_Typeless or
        Format.R24G8_Typeless or
        Format.R16_Typeless or
        Format.R32G8X24_Typeless;

    internal static bool HasStencil(Format dsvFormat) => dsvFormat is
        Format.D24_UNorm_S8_UInt or
        Format.D32_Float_S8X24_UInt;

    internal static void ValidateTextureDesc(RgTextureDesc desc)
    {
        ArgumentNullException.ThrowIfNull(desc);
        if (string.IsNullOrWhiteSpace(desc.Name))
            throw new ArgumentException("Texture name must not be empty.", nameof(desc));
        if (desc.Width <= 0)
            throw new ArgumentOutOfRangeException(nameof(desc), desc.Width, "Texture width must be positive.");
        if (desc.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(desc), desc.Height, "Texture height must be positive.");
        if (desc.MipLevels <= 0 || desc.MipLevels > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(desc), desc.MipLevels, "Texture mip levels must be in [1, 65535].");
        if (desc.ArraySize <= 0 || desc.ArraySize > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(desc), desc.ArraySize, "Texture array size must be in [1, 65535].");
        if (desc.SampleCount is not (1 or 2 or 4 or 8))
            throw new ArgumentOutOfRangeException(nameof(desc), desc.SampleCount, "Texture sample count must be 1, 2, 4, or 8.");
        if (desc.SampleCount > 1 && desc.MipLevels != 1)
            throw new ArgumentException("Multisampled textures must have MipLevels == 1.", nameof(desc));
        if ((desc.Flags & ResourceFlags.AllowRenderTarget) != 0 && (desc.Flags & ResourceFlags.AllowDepthStencil) != 0)
            throw new ArgumentException("A D3D12 texture cannot combine AllowRenderTarget and AllowDepthStencil.", nameof(desc));
    }

    internal static void ValidateBufferDesc(RgBufferDesc desc)
    {
        ArgumentNullException.ThrowIfNull(desc);
        if (string.IsNullOrWhiteSpace(desc.Name))
            throw new ArgumentException("Buffer name must not be empty.", nameof(desc));
        if (desc.SizeInBytes == 0UL)
            throw new ArgumentOutOfRangeException(nameof(desc), desc.SizeInBytes, "Buffer size must be positive.");
    }
}
