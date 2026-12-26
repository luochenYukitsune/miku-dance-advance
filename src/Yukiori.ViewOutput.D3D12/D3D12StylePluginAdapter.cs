// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.Numerics;
using Yukiori.Core;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;

namespace Yukiori.ViewOutput.D3D12;

/// <summary>
/// Immutable snapshot of active plugin-provided <see cref="IRenderingStyleDefinition"/> instances
/// and their translated <see cref="D3D12PluginStyleRegistration"/> descriptors.
/// </summary>
public sealed class D3D12ViewStyleCatalog
{
    private readonly IReadOnlyDictionary<string, D3D12PluginStyleRegistration> registrationsById;
    private readonly IReadOnlyDictionary<string, D3D12V2CompiledStyleEntry> v2EntriesById;

    public static D3D12ViewStyleCatalog Empty { get; } = new(null);

    public IReadOnlyList<IRenderingStyleDefinition> Styles { get; }
    public IReadOnlyList<D3D12PluginStyleRegistration> Registrations { get; }
    public bool HasV2Styles => v2EntriesById.Count > 0;

    public D3D12ViewStyleCatalog(IEnumerable<IRenderingStyleDefinition>? styles = null, string? displayLanguage = null)
    {
        var styleList = new List<IRenderingStyleDefinition>();
        var regList = new List<D3D12PluginStyleRegistration>();
        var regMap = new Dictionary<string, D3D12PluginStyleRegistration>(StringComparer.Ordinal);
        var v2Map = new Dictionary<string, D3D12V2CompiledStyleEntry>(StringComparer.Ordinal);

        if (styles is not null)
        {
            foreach (var style in styles)
            {
                if (style is null)
                    throw new ArgumentException("Style catalog cannot contain null entries.", nameof(styles));
                var registration = D3D12StylePluginAdapter.ToRegistration(style, displayLanguage, out var compiled);
                if (!v2Map.TryAdd(registration.StyleId, compiled))
                    throw new ArgumentException($"Duplicate rendering style definition '{style.StyleId}'.", nameof(styles));
                regMap.Add(registration.StyleId, registration);
                styleList.Add(style);
                regList.Add(registration);
            }
        }

        Styles = Array.AsReadOnly(styleList.ToArray());
        Registrations = Array.AsReadOnly(regList.ToArray());
        registrationsById = new ReadOnlyDictionary<string, D3D12PluginStyleRegistration>(regMap);
        v2EntriesById = new ReadOnlyDictionary<string, D3D12V2CompiledStyleEntry>(v2Map);
    }

    public IRenderingStyleDefinition? FindStyle(string styleId)
        => FindV2Style(styleId);

    public D3D12PluginStyleRegistration? FindRegistration(string styleId)
    {
        D3D12StylePresetDefinition.ValidateIdentifier(styleId, nameof(styleId));
        return registrationsById.TryGetValue(styleId, out var reg) ? reg : null;
    }

    public IModernV2RenderingStyleDefinition? FindV2Style(string styleId)
    {
        D3D12StylePresetDefinition.ValidateIdentifier(styleId, nameof(styleId));
        return v2EntriesById.TryGetValue(styleId, out var entry) ? entry.Style : null;
    }

    public IReadOnlyDictionary<string, StyleV2ShaderModule>? FindV2ShaderModules(string styleId)
    {
        D3D12StylePresetDefinition.ValidateIdentifier(styleId, nameof(styleId));
        return v2EntriesById.TryGetValue(styleId, out var entry) ? entry.ModulesById : null;
    }

    internal bool TryGetV2Entry(string styleId, out D3D12V2CompiledStyleEntry entry)
        => v2EntriesById.TryGetValue(styleId, out entry!);

    public D3D12StylePresetCatalog ToD3D12PresetCatalog(IEnumerable<D3D12StylePresetResult>? local = null)
        => D3D12StylePresetCatalog.WithPlugins(Registrations, local);

    public ViewStylePresetResult FindPreset(string stableId)
    {
        var raw = ToD3D12PresetCatalog().Find(stableId);
        return ToViewPresetResult(raw);
    }

    public IReadOnlyList<ViewStylePresetResult> ListPresets()
    {
        var list = ToD3D12PresetCatalog().List();
        var mapped = new ViewStylePresetResult[list.Count];
        for (int i = 0; i < list.Count; i++)
            mapped[i] = ToViewPresetResult(list[i]);
        return Array.AsReadOnly(mapped);
    }

    public bool IsPresetAvailable(string stableId) => FindPreset(stableId).IsAvailable;

    internal static ViewStylePresetResult ToViewPresetResult(D3D12StylePresetResult raw) => new(
        raw.StableId,
        (ViewStylePresetStatus)(int)raw.Status,
        raw.Definition is { } d
            ? new ViewStylePresetSummary(d.StableId, d.Name, d.PipelineId, d.CharacterOutlineStyle, d.CharacterToonResponse)
            : null,
        raw.Diagnostic);
}

/// <summary>
/// Pure translation and defensive-copy helpers bridging <see cref="Yukiori.Plugins.Contracts"/>
/// and <see cref="Yukiori.Rendering.D3D12"/> types.
/// </summary>
public static class D3D12StylePluginAdapter
{
    public static D3D12PluginStyleRegistration ToRegistration(IRenderingStyleDefinition style, string? displayLanguage = null)
        => ToRegistration(style, displayLanguage, out _);

    internal static D3D12PluginStyleRegistration ToRegistration(IRenderingStyleDefinition style,
        string? displayLanguage, out D3D12V2CompiledStyleEntry compiled)
    {
        ArgumentNullException.ThrowIfNull(style);
        ArgumentNullException.ThrowIfNull(style.DisplayName);
        ArgumentNullException.ThrowIfNull(style.DefaultOutline);
        ArgumentNullException.ThrowIfNull(style.DefaultToonResponse);
        ArgumentNullException.ThrowIfNull(style.DefaultStylizedShading);
        ArgumentNullException.ThrowIfNull(style.DefaultFaceEye);
        ArgumentNullException.ThrowIfNull(style.DefaultRoleTreatments);

        ValidateFaceEye(style.DefaultFaceEye);
        foreach (var pair in style.DefaultRoleTreatments)
        {
            if (!Enum.IsDefined(pair.Key))
                throw new ArgumentOutOfRangeException(nameof(style), "DefaultRoleTreatments contains an undefined role.");
            if (pair.Value is null)
                throw new ArgumentException("DefaultRoleTreatments cannot contain null values.", nameof(style));
            ToD3D12Treatment(pair.Value).Validate();
        }

        string resolvedName = style.DisplayName.Resolve(displayLanguage);
        if (string.IsNullOrWhiteSpace(resolvedName))
            resolvedName = style.DisplayName.DefaultText;

        if (style is not IModernV2RenderingStyleDefinition { SupportedShaderAbi: StyleShaderAbiVersion.V2 } modern)
            throw new NotSupportedException($"Style '{style.StyleId}' must implement {nameof(IModernV2RenderingStyleDefinition)} with shader ABI V2.");
        compiled = D3D12V2StylePluginAdapter.CompileStyleEntry(modern);

        var registration = new D3D12PluginStyleRegistration(
            StyleId: style.StyleId,
            DisplayName: resolvedName,
            DefaultOutline: ToD3D12Outline(style.DefaultOutline),
            DefaultToonResponse: ToD3D12ToonResponse(style.DefaultToonResponse),
            DefaultStylizedShading: ToD3D12StylizedShading(style.DefaultStylizedShading))
        {
            RespectMaterialEdgeFlag = style.DefaultOutline.RespectMaterialEdgeFlag,
            ModernV2Bridge = D3D12V2StylePluginAdapter.CreateSurfaceMapBridge(compiled),
        };
        registration.Validate();
        return registration;
    }

    public static D3D12CharacterMaterialRole ToD3D12Role(StyleMaterialRole role) => role switch
    {
        StyleMaterialRole.Body => D3D12CharacterMaterialRole.Body,
        StyleMaterialRole.Face => D3D12CharacterMaterialRole.Face,
        StyleMaterialRole.Eye => D3D12CharacterMaterialRole.Eye,
        StyleMaterialRole.Hair => D3D12CharacterMaterialRole.Hair,
        _ => throw new ArgumentOutOfRangeException(nameof(role), $"Unknown style material role '{role}'."),
    };

    public static StyleMaterialRole ToContractRole(D3D12CharacterMaterialRole role) => role switch
    {
        D3D12CharacterMaterialRole.Body => StyleMaterialRole.Body,
        D3D12CharacterMaterialRole.Face => StyleMaterialRole.Face,
        D3D12CharacterMaterialRole.Eye => StyleMaterialRole.Eye,
        D3D12CharacterMaterialRole.Hair => StyleMaterialRole.Hair,
        _ => throw new ArgumentOutOfRangeException(nameof(role), $"Unknown character material role '{role}'."),
    };

    public static CharacterOutlineStyle ToD3D12Outline(StyleOutlineDefaults outline)
    {
        ArgumentNullException.ThrowIfNull(outline);
        var result = new CharacterOutlineStyle(outline.Width, outline.Color, outline.Enabled);
        CharacterOutlineMath.Validate(result);
        return result;
    }

    public static CharacterToonResponse ToD3D12ToonResponse(StyleToonResponseDefaults toon)
    {
        ArgumentNullException.ThrowIfNull(toon);
        var result = new CharacterToonResponse(toon.Threshold, toon.TransitionWidth);
        CharacterToonMath.Validate(result);
        return result;
    }

    public static D3D12StylizedShading ToD3D12StylizedShading(StyleStylizedShadingParameters shading)
    {
        ArgumentNullException.ThrowIfNull(shading);
        var result = new D3D12StylizedShading(
            shading.ShadowStrength,
            shading.ShadowValue,
            shading.ShadowHue,
            shading.ShadowTint,
            shading.FaceFlatten,
            shading.WarmColor,
            shading.WarmStrength,
            shading.RimEdge,
            shading.RimStrength,
            shading.Saturation,
            shading.Contrast,
            shading.Brightness,
            shading.OutlineValue,
            shading.OutlineSaturation,
            CastShadowStrength: D3D12StylizedPolishDefaults.DefaultCastShadowStrength,
            FaceLightStrength: D3D12StylizedPolishDefaults.DefaultFaceLightStrength);
        result.Validate();
        return result;
    }

    public static StyleStylizedShadingParameters ToContractStylizedShading(D3D12StylizedShading shading)
    {
        ArgumentNullException.ThrowIfNull(shading);
        return new StyleStylizedShadingParameters(
            shading.ShadowStrength,
            shading.ShadowValue,
            shading.ShadowHue,
            shading.ShadowTint,
            shading.FaceFlatten,
            shading.WarmColor,
            shading.WarmStrength,
            shading.RimEdge,
            shading.RimStrength,
            shading.Saturation,
            shading.Contrast,
            shading.Brightness,
            shading.OutlineValue,
            shading.OutlineSaturation);
    }

    public static D3D12PmxMaterialTreatment ToD3D12Treatment(StyleMaterialTreatmentParameters treatment)
    {
        ArgumentNullException.ThrowIfNull(treatment);
        var result = new D3D12PmxMaterialTreatment(
            treatment.Saturation,
            treatment.TransitionWidthScale,
            treatment.ValueContrast,
            treatment.ShadeGamma,
            treatment.HairHighlightStrength,
            treatment.HairHighlightWidth);
        result.Validate();
        return result;
    }

    public static StyleMaterialTreatmentParameters ToContractTreatment(D3D12PmxMaterialTreatment treatment)
    {
        ArgumentNullException.ThrowIfNull(treatment);
        return new StyleMaterialTreatmentParameters(
            treatment.Saturation,
            treatment.TransitionWidthScale,
            treatment.ValueContrast,
            treatment.ShadeGamma,
            treatment.HairHighlightStrength,
            treatment.HairHighlightWidth);
    }

    public static D3D12PluginTextureEncoding ToD3D12TextureEncoding(StyleTextureEncoding encoding) => encoding switch
    {
        StyleTextureEncoding.Linear => D3D12PluginTextureEncoding.Linear,
        StyleTextureEncoding.SrgbColor => D3D12PluginTextureEncoding.SrgbColor,
        _ => throw new ArgumentOutOfRangeException(nameof(encoding)),
    };

    public static D3D12PluginTextureMipRule ToD3D12TextureMipRule(StyleTextureMipRule mipRule) => mipRule switch
    {
        StyleTextureMipRule.FromSource => D3D12PluginTextureMipRule.FromSource,
        StyleTextureMipRule.PreserveMips => D3D12PluginTextureMipRule.PreserveMips,
        StyleTextureMipRule.PointNoMip => D3D12PluginTextureMipRule.PointNoMip,
        StyleTextureMipRule.GenerateMips => D3D12PluginTextureMipRule.GenerateMips,
        _ => throw new ArgumentOutOfRangeException(nameof(mipRule)),
    };

    public static D3D12PluginTexturePixelFormat ToD3D12TexturePixelFormat(StyleTexturePixelFormat format) => format switch
    {
        StyleTexturePixelFormat.Rgba8Unorm => D3D12PluginTexturePixelFormat.Rgba8Unorm,
        StyleTexturePixelFormat.Rgba8UnormSrgb => D3D12PluginTexturePixelFormat.Rgba8UnormSrgb,
        StyleTexturePixelFormat.Rgba16Float => D3D12PluginTexturePixelFormat.Rgba16Float,
        StyleTexturePixelFormat.Rgba32Float => D3D12PluginTexturePixelFormat.Rgba32Float,
        StyleTexturePixelFormat.R8Unorm => D3D12PluginTexturePixelFormat.R8Unorm,
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };

    public static D3D12PluginInlineTexture ToD3D12InlineTexture(StyleInlineTexture texture)
    {
        ArgumentNullException.ThrowIfNull(texture);
        var result = new D3D12PluginInlineTexture(
            texture.AssetKey,
            texture.Width,
            texture.Height,
            ToD3D12TexturePixelFormat(texture.Format),
            texture.Pixels.IsEmpty ? ReadOnlyMemory<byte>.Empty : texture.Pixels.ToArray(),
            ToD3D12TextureMipRule(texture.MipRule));
        result.Validate();
        return result;
    }

    public static D3D12PluginTextureBinding ToD3D12TextureBinding(StyleTextureBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        var result = new D3D12PluginTextureBinding(
            binding.SlotIndex,
            binding.SceneTextureIndex,
            binding.InlineTexture is { } inline ? ToD3D12InlineTexture(inline) : null,
            ToD3D12TextureEncoding(binding.Encoding),
            ToD3D12TextureMipRule(binding.MipRule));
        result.Validate();
        return result;
    }

    public static D3D12PluginBufferKind ToD3D12BufferKind(StyleBufferKind kind) => kind switch
    {
        StyleBufferKind.MikkTangentCorners => D3D12PluginBufferKind.MikkTangentCorners,
        StyleBufferKind.CustomStructured => D3D12PluginBufferKind.CustomStructured,
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public static D3D12PluginBufferBinding ToD3D12BufferBinding(StyleBufferBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        var result = new D3D12PluginBufferBinding(
            binding.SlotIndex,
            ToD3D12BufferKind(binding.Kind),
            binding.DataKey,
            binding.ElementStrideBytes,
            binding.ElementCount,
            binding.Data.IsEmpty ? ReadOnlyMemory<byte>.Empty : binding.Data.ToArray());
        result.Validate();
        return result;
    }

    // Unbound defaults are produced by the frame provider. Do not turn their
    // role-dependent constants into an explicit material override.
    public static D3D12PluginDrawData? ToSurfaceOverride(StyleV2DrawData? draw, bool hasBinding)
    {
        if (draw is null) return null;
        if (draw is { ShaderModuleId: "default", TextureBindings: null or { Count: 0 },
            BufferBindings: null or { Count: 0 }, SourceTangentUvChannel: null, TrackSourceRadialSeeds: false,
            StylizedShadingOverride: null, TreatmentOverride: null, FaceEyeOverride: null,
            PreserveDirectLightPalette: null, FeatureOverride: null })
            return hasBinding ? new D3D12PluginDrawData(draw.ShaderModuleId) : null;
        return ToSurfaceDraw(draw);
    }

    public static D3D12PluginDrawData ToSurfaceDraw(StyleV2DrawData drawData)
    {
        ArgumentNullException.ThrowIfNull(drawData);
        if (drawData.TextureBindings?.Any(binding => binding is null ||
            (uint)binding.SlotIndex >= D3D12V2StylePluginAdapter.MaxPluginTextureSlots) == true)
            throw new ArgumentException("Invalid V2 texture binding.", nameof(drawData));
        var result = new D3D12PluginDrawData(
            drawData.ShaderModuleId,
            drawData.ConstantBufferData.ToArray(),
            drawData.TextureBindings is { Count: > 0 } textures
                ? Array.AsReadOnly(textures.Select(ToD3D12TextureBinding).ToArray()) : null,
            drawData.BufferBindings is { Count: > 0 } buffers
                ? Array.AsReadOnly(buffers.Select(ToD3D12BufferBinding).ToArray()) : null,
            StylizedShadingOverride: drawData.StylizedShadingOverride is { } shading ? ToD3D12StylizedShading(shading) : null,
            TreatmentOverride: drawData.TreatmentOverride is { } treatment ? ToD3D12Treatment(treatment) : null,
            PreserveDirectLightPalette: drawData.PreserveDirectLightPalette)
        {
            SurfaceOverride = D3D12V2StylePluginAdapter.ToMaterialOverride(drawData),
            FeatureOverride = (uint?)drawData.FeatureOverride,
            SourceTangentUvChannel = drawData.SourceTangentUvChannel,
            TrackSourceRadialSeeds = drawData.TrackSourceRadialSeeds,
        };
        result.Validate();
        return result;
    }

    public static StyleMaterialBindingData DetachBindingData(StyleMaterialBindingData binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        D3D12StylePresetDefinition.ValidateIdentifier(binding.StyleId, nameof(binding));
        D3D12StylePresetDefinition.ValidateIdentifier(binding.ModeId, nameof(binding));

        IReadOnlyDictionary<string, int>? textureSlots = null;
        if (binding.TextureSlots is { Count: > 0 } srcTex)
        {
            var copy = new Dictionary<string, int>(srcTex.Count, StringComparer.Ordinal);
            foreach (var (key, value) in srcTex)
            {
                ValidateKey(key, nameof(binding.TextureSlots));
                if (value < -1)
                    throw new ArgumentOutOfRangeException(nameof(binding), $"Texture slot '{key}' must be >= -1.");
                copy.Add(key, value);
            }
            textureSlots = new ReadOnlyDictionary<string, int>(copy);
        }

        IReadOnlyDictionary<string, double>? numberValues = null;
        if (binding.NumberValues is { Count: > 0 } srcNums)
        {
            var copy = new Dictionary<string, double>(srcNums.Count, StringComparer.Ordinal);
            foreach (var (key, value) in srcNums)
            {
                ValidateKey(key, nameof(binding.NumberValues));
                if (!double.IsFinite(value))
                    throw new ArgumentOutOfRangeException(nameof(binding), $"Numeric value '{key}' must be finite.");
                copy.Add(key, value);
            }
            numberValues = new ReadOnlyDictionary<string, double>(copy);
        }

        IReadOnlyDictionary<string, bool>? boolValues = null;
        if (binding.BoolValues is { Count: > 0 } srcBools)
        {
            var copy = new Dictionary<string, bool>(srcBools.Count, StringComparer.Ordinal);
            foreach (var (key, value) in srcBools)
            {
                ValidateKey(key, nameof(binding.BoolValues));
                copy.Add(key, value);
            }
            boolValues = new ReadOnlyDictionary<string, bool>(copy);
        }

        IReadOnlyDictionary<string, float[]>? vectorValues = null;
        if (binding.VectorValues is { Count: > 0 } srcVecs)
        {
            var copy = new Dictionary<string, float[]>(srcVecs.Count, StringComparer.Ordinal);
            foreach (var (key, value) in srcVecs)
            {
                ValidateKey(key, nameof(binding.VectorValues));
                if (value is null)
                    throw new ArgumentException($"Vector value '{key}' cannot be null.", nameof(binding));
                if (value.Length is < 1 or > 16)
                    throw new ArgumentException($"Vector value '{key}' must contain 1..16 elements.", nameof(binding));
                var cloned = new float[value.Length];
                for (int i = 0; i < value.Length; i++)
                {
                    if (!float.IsFinite(value[i]))
                        throw new ArgumentOutOfRangeException(nameof(binding), $"Vector value '{key}' contains non-finite element.");
                    cloned[i] = value[i];
                }
                copy.Add(key, cloned);
            }
            vectorValues = new ReadOnlyDictionary<string, float[]>(copy);
        }

        IReadOnlyDictionary<string, string>? stringValues = null;
        if (binding.StringValues is { Count: > 0 } srcStrings)
        {
            var copy = new Dictionary<string, string>(srcStrings.Count, StringComparer.Ordinal);
            foreach (var (key, value) in srcStrings)
            {
                ValidateKey(key, nameof(binding.StringValues));
                if (value is null)
                    throw new ArgumentException($"String value '{key}' cannot be null.", nameof(binding));
                copy.Add(key, value);
            }
            stringValues = new ReadOnlyDictionary<string, string>(copy);
        }

        StyleBoneAxisBinding? boneBinding = null;
        if (binding.BoneBinding is { } srcBone)
        {
            if (!Enum.IsDefined(srcBone.Mode))
                throw new ArgumentOutOfRangeException(nameof(binding), "Unknown StyleBoneTrackingMode.");
            ValidateOptionalVector(srcBone.LocalForward, nameof(srcBone.LocalForward));
            ValidateOptionalVector(srcBone.LocalUp, nameof(srcBone.LocalUp));
            ValidateOptionalVector(srcBone.FixedWorldForward, nameof(srcBone.FixedWorldForward));
            ValidateOptionalVector(srcBone.FixedWorldRight, nameof(srcBone.FixedWorldRight));
            boneBinding = srcBone with { };
        }

        return new StyleMaterialBindingData(
            binding.StyleId,
            binding.ModeId,
            textureSlots,
            numberValues,
            boolValues,
            vectorValues,
            stringValues,
            boneBinding);
    }

    public static bool BindingDataEquivalent(StyleMaterialBindingData? a, StyleMaterialBindingData? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        if (!string.Equals(a.StyleId, b.StyleId, StringComparison.Ordinal)
            || !string.Equals(a.ModeId, b.ModeId, StringComparison.Ordinal)
            || a.BoneBinding != b.BoneBinding)
            return false;

        return DictionaryEqual(a.TextureSlots, b.TextureSlots)
            && DictionaryEqual(a.NumberValues, b.NumberValues)
            && DictionaryEqual(a.BoolValues, b.BoolValues)
            && VectorDictionaryEqual(a.VectorValues, b.VectorValues)
            && DictionaryEqual(a.StringValues, b.StringValues);
    }

    internal static void ValidateFaceEye(StyleFaceEyeDefaults faceEye)
    {
        if (!float.IsFinite(faceEye.FaceNormalShadeStrength) || faceEye.FaceNormalShadeStrength is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(faceEye), "Face normal shade strength must be finite and in [0,1].");
        if (!float.IsFinite(faceEye.FaceGeometricShadowStrength) || faceEye.FaceGeometricShadowStrength is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(faceEye), "Face geometric shadow strength must be finite and in [0,1].");
        if (!float.IsFinite(faceEye.EyeGeometricShadowStrength) || faceEye.EyeGeometricShadowStrength is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(faceEye), "Eye geometric shadow strength must be finite and in [0,1].");
    }

    internal static bool IsIdentityTreatment(D3D12PmxMaterialTreatment? treatment)
        => treatment is null || (treatment.Saturation == 1f && treatment.TransitionWidthScale == 1f
            && treatment.ValueContrast == 0f && treatment.ShadeGamma == 1f && treatment.HairHighlightStrength == 0f);

    internal static bool IsIdentityTreatment(StyleMaterialTreatmentParameters? treatment)
        => treatment is null || (treatment.Saturation == 1f && treatment.TransitionWidthScale == 1f
            && treatment.ValueContrast == 0f && treatment.ShadeGamma == 1f && treatment.HairHighlightStrength == 0f);

    private static void ValidateKey(string key, string group)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 128)
            throw new ArgumentException($"Parameter key in '{group}' must be 1..128 non-whitespace characters.");
    }

    private static void ValidateOptionalVector(Vector3? value, string name)
    {
        if (value is { } v && (!float.IsFinite(v.X) || !float.IsFinite(v.Y) || !float.IsFinite(v.Z)))
            throw new ArgumentOutOfRangeException(name, "Bone basis vectors must be finite.");
    }

    private static bool DictionaryEqual<TValue>(
        IReadOnlyDictionary<string, TValue>? a,
        IReadOnlyDictionary<string, TValue>? b)
    {
        int countA = a?.Count ?? 0;
        int countB = b?.Count ?? 0;
        if (countA != countB) return false;
        if (countA == 0) return true;
        var comparer = EqualityComparer<TValue>.Default;
        foreach (var (key, valA) in a!)
        {
            if (!b!.TryGetValue(key, out var valB) || !comparer.Equals(valA, valB))
                return false;
        }
        return true;
    }

    private static bool VectorDictionaryEqual(
        IReadOnlyDictionary<string, float[]>? a,
        IReadOnlyDictionary<string, float[]>? b)
    {
        int countA = a?.Count ?? 0;
        int countB = b?.Count ?? 0;
        if (countA != countB) return false;
        if (countA == 0) return true;
        foreach (var (key, valA) in a!)
        {
            if (!b!.TryGetValue(key, out var valB) || !valA.AsSpan().SequenceEqual(valB))
                return false;
        }
        return true;
    }
}
