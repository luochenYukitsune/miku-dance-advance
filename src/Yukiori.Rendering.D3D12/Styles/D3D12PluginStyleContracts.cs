// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using Yukiori.Core;

namespace Yukiori.Rendering.D3D12;

/// <summary>Limits for material resources during scene preparation.</summary>
public static class D3D12PluginResourceLimits
{
    public const int MaxTextureSlots = 12;
    public const int MaxStructuredBufferSlots = 4;
    public const int MaxConstantBufferBytes = 4096;
}

public enum D3D12PluginTextureEncoding
{
    Linear,
    SrgbColor,
}

public enum D3D12PluginTextureMipRule
{
    FromSource,
    PreserveMips,
    PointNoMip,
    GenerateMips,
}

public enum D3D12PluginTexturePixelFormat
{
    Rgba8Unorm,
    Rgba8UnormSrgb,
    Rgba16Float,
    Rgba32Float,
    R8Unorm,
}

public sealed record D3D12PluginInlineTexture(
    string AssetKey,
    int Width,
    int Height,
    D3D12PluginTexturePixelFormat Format,
    ReadOnlyMemory<byte> Pixels,
    D3D12PluginTextureMipRule MipRule = D3D12PluginTextureMipRule.FromSource)
{
    public void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(AssetKey);
        if (Width is < 1 or > 16384)
            throw new ArgumentOutOfRangeException(nameof(Width), "Inline texture width must be in 1..16384.");
        if (Height is < 1 or > 16384)
            throw new ArgumentOutOfRangeException(nameof(Height), "Inline texture height must be in 1..16384.");
        if (!Enum.IsDefined(Format))
            throw new ArgumentOutOfRangeException(nameof(Format));
        if (!Enum.IsDefined(MipRule))
            throw new ArgumentOutOfRangeException(nameof(MipRule));
        long expectedBytes = (long)Width * Height * BytesPerPixel(Format);
        if (Pixels.Length != expectedBytes)
            throw new ArgumentException($"Inline texture '{AssetKey}' expects {expectedBytes} pixel bytes for {Width}x{Height} {Format}, got {Pixels.Length}.", nameof(Pixels));
    }

    internal static int BytesPerPixel(D3D12PluginTexturePixelFormat format) => format switch
    {
        D3D12PluginTexturePixelFormat.Rgba8Unorm => 4,
        D3D12PluginTexturePixelFormat.Rgba8UnormSrgb => 4,
        D3D12PluginTexturePixelFormat.Rgba16Float => 8,
        D3D12PluginTexturePixelFormat.Rgba32Float => 16,
        D3D12PluginTexturePixelFormat.R8Unorm => 1,
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    internal static bool Equivalent(D3D12PluginInlineTexture? a, D3D12PluginInlineTexture? b)
        => ReferenceEquals(a, b) || (a is not null && b is not null
            && string.Equals(a.AssetKey, b.AssetKey, StringComparison.Ordinal)
            && a.Width == b.Width
            && a.Height == b.Height
            && a.Format == b.Format
            && a.MipRule == b.MipRule
            && a.Pixels.Span.SequenceEqual(b.Pixels.Span));
}

public sealed record D3D12PluginTextureBinding
{
    private readonly int slotIndex;

    public D3D12PluginTextureBinding(
        int SlotIndex,
        int SceneTextureIndex = -1,
        D3D12PluginInlineTexture? InlineTexture = null,
        D3D12PluginTextureEncoding Encoding = D3D12PluginTextureEncoding.Linear,
        D3D12PluginTextureMipRule MipRule = D3D12PluginTextureMipRule.FromSource)
    {
        this.SlotIndex = SlotIndex;
        this.SceneTextureIndex = SceneTextureIndex;
        this.InlineTexture = InlineTexture;
        this.Encoding = Encoding;
        this.MipRule = MipRule;
    }

    public int SlotIndex
    {
        get => slotIndex;
        init
        {
            if (value < 0 || value >= D3D12PluginResourceLimits.MaxTextureSlots)
                throw new ArgumentOutOfRangeException(nameof(SlotIndex),
                    $"Plugin texture slot index must be in 0..{D3D12PluginResourceLimits.MaxTextureSlots - 1}.");
            slotIndex = value;
        }
    }

    public int SceneTextureIndex { get; init; }
    public D3D12PluginInlineTexture? InlineTexture { get; init; }
    public D3D12PluginTextureEncoding Encoding { get; init; }
    public D3D12PluginTextureMipRule MipRule { get; init; }

    public void Validate()
    {
        if (SlotIndex < 0 || SlotIndex >= D3D12PluginResourceLimits.MaxTextureSlots)
            throw new ArgumentOutOfRangeException(nameof(SlotIndex),
                $"Plugin texture slot index must be in 0..{D3D12PluginResourceLimits.MaxTextureSlots - 1}.");
        if (SceneTextureIndex < -1)
            throw new ArgumentOutOfRangeException(nameof(SceneTextureIndex));
        if (SceneTextureIndex >= 0 && InlineTexture is not null)
            throw new ArgumentException("A plugin texture binding cannot specify both SceneTextureIndex and InlineTexture.");
        if (!Enum.IsDefined(Encoding))
            throw new ArgumentOutOfRangeException(nameof(Encoding));
        if (!Enum.IsDefined(MipRule))
            throw new ArgumentOutOfRangeException(nameof(MipRule));
        InlineTexture?.Validate();
    }

    internal static bool Equivalent(D3D12PluginTextureBinding a, D3D12PluginTextureBinding b, bool compareSceneIndex)
        => a.SlotIndex == b.SlotIndex
            && (!compareSceneIndex || a.SceneTextureIndex == b.SceneTextureIndex)
            && a.Encoding == b.Encoding
            && a.MipRule == b.MipRule
            && D3D12PluginInlineTexture.Equivalent(a.InlineTexture, b.InlineTexture);
}

public enum D3D12PluginBufferKind
{
    MikkTangentCorners,
    CustomStructured,
}

public sealed record D3D12PluginBufferBinding
{
    private readonly int slotIndex;

    public D3D12PluginBufferBinding(
        int SlotIndex,
        D3D12PluginBufferKind Kind,
        string? DataKey = null,
        int ElementStrideBytes = 0,
        int ElementCount = 0,
        ReadOnlyMemory<byte> Data = default)
    {
        this.SlotIndex = SlotIndex;
        this.Kind = Kind;
        this.DataKey = DataKey;
        this.ElementStrideBytes = ElementStrideBytes;
        this.ElementCount = ElementCount;
        this.Data = Data;
    }

    public int SlotIndex
    {
        get => slotIndex;
        init
        {
            if (value < 0 || value >= D3D12PluginResourceLimits.MaxStructuredBufferSlots)
                throw new ArgumentOutOfRangeException(nameof(SlotIndex),
                    $"Plugin structured buffer slot index must be in 0..{D3D12PluginResourceLimits.MaxStructuredBufferSlots - 1}.");
            slotIndex = value;
        }
    }

    public D3D12PluginBufferKind Kind { get; init; }
    public string? DataKey { get; init; }
    public int ElementStrideBytes { get; init; }
    public int ElementCount { get; init; }
    public ReadOnlyMemory<byte> Data { get; init; }

    public void Validate()
    {
        if (SlotIndex < 0 || SlotIndex >= D3D12PluginResourceLimits.MaxStructuredBufferSlots)
            throw new ArgumentOutOfRangeException(nameof(SlotIndex),
                $"Plugin structured buffer slot index must be in 0..{D3D12PluginResourceLimits.MaxStructuredBufferSlots - 1}.");
        if (!Enum.IsDefined(Kind))
            throw new ArgumentOutOfRangeException(nameof(Kind));
        if (ElementStrideBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(ElementStrideBytes));
        if (ElementCount < 0)
            throw new ArgumentOutOfRangeException(nameof(ElementCount));

        if (Kind == D3D12PluginBufferKind.CustomStructured)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(DataKey);
            if (Data.IsEmpty)
            {
                if (ElementStrideBytes <= 0 || ElementCount <= 0)
                    throw new ArgumentException("CustomStructured buffer without inline Data requires positive ElementStrideBytes and ElementCount.");
            }
            else if (ElementStrideBytes > 0 && ElementCount > 0)
            {
                long expected = (long)ElementStrideBytes * ElementCount;
                if (Data.Length != expected)
                    throw new ArgumentException($"CustomStructured buffer '{DataKey}' expects {expected} bytes, got {Data.Length}.", nameof(Data));
            }
        }
        else
        {
            _ = D3D12TangentCornerGeometry.ResolveUvChannel(this);
            if (!Data.IsEmpty && Data.Length % 64 != 0)
                throw new ArgumentException("Explicit MikkTangentCorners buffer bytes must be a multiple of 64 bytes.", nameof(Data));
        }
    }

    internal static bool Equivalent(D3D12PluginBufferBinding a, D3D12PluginBufferBinding b)
        => a.SlotIndex == b.SlotIndex
            && a.Kind == b.Kind
            && string.Equals(a.DataKey, b.DataKey, StringComparison.Ordinal)
            && a.ElementStrideBytes == b.ElementStrideBytes
            && a.ElementCount == b.ElementCount
            && a.Data.Span.SequenceEqual(b.Data.Span);
}

public sealed record D3D12PluginDrawData(
    string ShaderModuleId,
    ReadOnlyMemory<byte> ConstantBufferData = default,
    IReadOnlyList<D3D12PluginTextureBinding>? TextureBindings = null,
    IReadOnlyList<D3D12PluginBufferBinding>? BufferBindings = null,
    D3D12StylizedShading? StylizedShadingOverride = null,
    D3D12PmxMaterialTreatment? TreatmentOverride = null,
    bool? PreserveDirectLightPalette = null)
{
    public int? SourceTangentUvChannel { get; init; }
    public bool TrackSourceRadialSeeds { get; init; }

    internal ModernV2.ModernV2PluginMaterialOverride? SurfaceOverride { get; init; }
    internal uint? FeatureOverride { get; init; }

    internal IEnumerable<int> SourceTangentChannels()
    {
        if (SourceTangentUvChannel is int uv) yield return uv;
        if (BufferBindings is null) yield break;
        foreach (var binding in BufferBindings)
            if (binding.Kind == D3D12PluginBufferKind.MikkTangentCorners && binding.Data.IsEmpty)
                yield return D3D12TangentCornerGeometry.ResolveUvChannel(binding);
    }

    public void Validate()
    {
        D3D12StylePresetDefinition.ValidateIdentifier(ShaderModuleId, nameof(ShaderModuleId));
        if (SourceTangentUvChannel is < 0 or > 4)
            throw new ArgumentOutOfRangeException(nameof(SourceTangentUvChannel));
        if (ConstantBufferData.Length > D3D12PluginResourceLimits.MaxConstantBufferBytes)
            throw new ArgumentOutOfRangeException(nameof(ConstantBufferData),
                $"Plugin constant buffer exceeds {D3D12PluginResourceLimits.MaxConstantBufferBytes} bytes.");
        if (TextureBindings is not null)
        {
            if (TextureBindings.Count > D3D12PluginResourceLimits.MaxTextureSlots)
                throw new ArgumentOutOfRangeException(nameof(TextureBindings),
                    $"Plugin texture bindings exceed {D3D12PluginResourceLimits.MaxTextureSlots} slots.");
            int usedMask = 0;
            foreach (var binding in TextureBindings)
            {
                if (binding is null) throw new ArgumentException("TextureBindings cannot contain null.", nameof(TextureBindings));
                binding.Validate();
                int bit = 1 << binding.SlotIndex;
                if ((usedMask & bit) != 0)
                    throw new ArgumentException($"Duplicate plugin texture binding for slot {binding.SlotIndex}.", nameof(TextureBindings));
                usedMask |= bit;
            }
        }
        if (BufferBindings is not null)
        {
            if (BufferBindings.Count > D3D12PluginResourceLimits.MaxStructuredBufferSlots)
                throw new ArgumentOutOfRangeException(nameof(BufferBindings),
                    $"Plugin buffer bindings exceed {D3D12PluginResourceLimits.MaxStructuredBufferSlots} slots.");
            int usedMask = 0;
            foreach (var binding in BufferBindings)
            {
                if (binding is null) throw new ArgumentException("BufferBindings cannot contain null.", nameof(BufferBindings));
                binding.Validate();
                int bit = 1 << binding.SlotIndex;
                if ((usedMask & bit) != 0)
                    throw new ArgumentException($"Duplicate plugin structured buffer binding for slot {binding.SlotIndex}.", nameof(BufferBindings));
                usedMask |= bit;
            }
        }
        StylizedShadingOverride?.Validate();
        TreatmentOverride?.Validate();
    }
}

internal interface IModernV2MaterialSlotBridge
{
    ModernV2.ModernV2PluginSurfaceShaderSpec? FindSurface(string moduleId);

    ModernV2.ModernV2PluginMaterialDrawData? ResolveMaterial(
        OriginalFrameScene frame,
        D3D12SurfaceStyleMap surfaceStyles,
        int materialIndex,
        MaterialSemanticRole defaultRole);
}

public sealed record D3D12PluginStyleRegistration(
    string StyleId,
    string DisplayName,
    CharacterOutlineStyle? DefaultOutline = null,
    CharacterToonResponse? DefaultToonResponse = null,
    D3D12StylizedShading? DefaultStylizedShading = null,
    string? Diagnostic = null)
{
    public bool RespectMaterialEdgeFlag { get; init; }
    internal IModernV2MaterialSlotBridge? ModernV2Bridge { get; init; }

    public void Validate()
    {
        D3D12StylePresetDefinition.ValidateIdentifier(StyleId, nameof(StyleId));
        if (string.Equals(StyleId, D3D12SurfaceStyleMap.DefaultStyleId, StringComparison.Ordinal))
            throw new ArgumentException($"Plugin style cannot override reserved built-in '{D3D12SurfaceStyleMap.DefaultStyleId}'.", nameof(StyleId));
        if (string.IsNullOrWhiteSpace(DisplayName) || DisplayName.Length > D3D12StylePresetDefinition.MaxNameLength || DisplayName.Any(char.IsControl))
            throw new ArgumentException("Plugin DisplayName must contain 1 to 128 characters without control characters.", nameof(DisplayName));
        if (DefaultOutline is not null) CharacterOutlineMath.Validate(DefaultOutline);
        if (DefaultToonResponse is not null) CharacterToonMath.Validate(DefaultToonResponse);
        DefaultStylizedShading?.Validate();
    }

    internal static IReadOnlyDictionary<string, D3D12PluginStyleRegistration> BuildDictionary(IEnumerable<D3D12PluginStyleRegistration>? plugins)
    {
        if (plugins is null) return new ReadOnlyDictionary<string, D3D12PluginStyleRegistration>(new Dictionary<string, D3D12PluginStyleRegistration>(StringComparer.Ordinal));
        var map = new Dictionary<string, D3D12PluginStyleRegistration>(StringComparer.Ordinal);
        foreach (var plugin in plugins)
        {
            if (plugin is null) throw new ArgumentException("Plugin registrations cannot contain null entries.", nameof(plugins));
            plugin.Validate();
            if (!map.TryAdd(plugin.StyleId, plugin))
                throw new ArgumentException($"Duplicate plugin style registration '{plugin.StyleId}'.", nameof(plugins));
        }
        return new ReadOnlyDictionary<string, D3D12PluginStyleRegistration>(map);
    }
}
