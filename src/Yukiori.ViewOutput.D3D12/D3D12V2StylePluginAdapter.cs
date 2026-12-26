// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Yukiori.Core;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Yukiori.Rendering.D3D12.ModernV2;

namespace Yukiori.ViewOutput.D3D12;

/// <summary>
/// Pre-validated Modern V2 shader specs for a single <see cref="IModernV2RenderingStyleDefinition"/>.
/// Cached once inside <see cref="D3D12ViewStyleCatalog"/> so per-frame dispatch avoids re-hashing HLSLI modules.
/// </summary>
internal sealed class D3D12V2CompiledStyleEntry
{
    internal IModernV2RenderingStyleDefinition Style { get; }
    internal IReadOnlyDictionary<string, StyleV2ShaderModule> ModulesById { get; }
    internal IReadOnlyDictionary<string, ModernV2PluginSurfaceShaderSpec> SurfaceSpecsById { get; }
    internal IReadOnlyDictionary<string, ModernV2PluginSurfaceShaderSpec> OutlineSpecsById { get; }
    internal ModernV2PluginSurfaceShaderSpec? DefaultOutlineSpec { get; }

    internal D3D12V2CompiledStyleEntry(
        IModernV2RenderingStyleDefinition style,
        IReadOnlyDictionary<string, StyleV2ShaderModule> modulesById,
        IReadOnlyDictionary<string, ModernV2PluginSurfaceShaderSpec> surfaceSpecsById,
        IReadOnlyDictionary<string, ModernV2PluginSurfaceShaderSpec> outlineSpecsById,
        ModernV2PluginSurfaceShaderSpec? defaultOutlineSpec)
    {
        Style = style;
        ModulesById = modulesById;
        SurfaceSpecsById = surfaceSpecsById;
        OutlineSpecsById = outlineSpecsById;
        DefaultOutlineSpec = defaultOutlineSpec;
    }
}

/// <summary>Per-frame material slot binding feeding <see cref="D3D12V2StylePluginAdapter.CreateProvider"/>.</summary>
internal readonly record struct D3D12V2MaterialSlotContext(
    int FrameMaterialIndex,
    D3D12V2CompiledStyleEntry Entry,
    StyleDrawContext DrawContext);

/// <summary>
/// Bridges <see cref="IModernV2RenderingStyleDefinition"/> (ABI v2 modular <c>.hlsli</c> style plugins)
/// into <see cref="IModernV2PluginStyleProvider"/> consumed by <see cref="D3D12FrameRenderer.ModernV2PluginStyles"/>.
/// </summary>
public static class D3D12V2StylePluginAdapter
{
    public const int MaxPluginTextureSlots = 8;
    public const int MaxPluginBufferSlots = StyleResourceLimits.MaxStructuredBufferSlots;

    private const StyleV2GeometryInputs AllSupportedGeometryInputs =
        StyleV2GeometryInputs.Uv1
        | StyleV2GeometryInputs.Uv2
        | StyleV2GeometryInputs.Uv3
        | StyleV2GeometryInputs.Uv4
        | StyleV2GeometryInputs.VertexColor
        | StyleV2GeometryInputs.SmoothNormal
        | StyleV2GeometryInputs.Tangent
        | StyleV2GeometryInputs.RawRadialSeeds
        | StyleV2GeometryInputs.FrontFace
        | StyleV2GeometryInputs.ModelSpacePosition
        | StyleV2GeometryInputs.ModelSpaceNormal;

    public static StyleV2SemanticRole ToV2SemanticRole(MaterialSemanticRole role)
    {
        if (!Enum.IsDefined(role))
            throw new ArgumentOutOfRangeException(nameof(role), $"Unknown MaterialSemanticRole '{role}'.");
        return (StyleV2SemanticRole)(byte)role;
    }

    public static MaterialSemanticRole ToCoreSemanticRole(StyleV2SemanticRole role)
    {
        if (!Enum.IsDefined(role))
            throw new ArgumentOutOfRangeException(nameof(role), $"Unknown StyleV2SemanticRole '{role}'.");
        return (MaterialSemanticRole)(byte)role;
    }

    public static bool SupportsV2(IRenderingStyleDefinition? style)
        => style is IModernV2RenderingStyleDefinition { SupportedShaderAbi: StyleShaderAbiVersion.V2 };

    /// <summary>
    /// Validates and translates a plugin's <see cref="StyleV2ShaderModule"/> into a globally unique
    /// <see cref="ModernV2PluginSurfaceShaderSpec"/> suitable for DXC SM6.0+ compilation and PSO caching.
    /// </summary>
    public static ModernV2PluginSurfaceShaderSpec ToSurfaceShaderSpec(string styleId, StyleV2ShaderModule module)
    {
        D3D12StylePresetDefinition.ValidateIdentifier(styleId, nameof(styleId));
        ArgumentNullException.ThrowIfNull(module);
        D3D12StylePresetDefinition.ValidateIdentifier(module.ModuleId, nameof(module));
        if (string.IsNullOrWhiteSpace(module.HlslSource))
            throw new ArgumentException($"V2 shader module '{module.ModuleId}' in style '{styleId}' must provide non-empty HLSL source.", nameof(module));
        if (string.IsNullOrWhiteSpace(module.EntryPoint))
            throw new ArgumentException($"V2 shader module '{module.ModuleId}' in style '{styleId}' must declare an entry point.", nameof(module));

        IReadOnlyDictionary<string, string>? virtualIncludes = null;
        if (module.IncludeFiles is { Count: > 0 } includes)
        {
            var copy = new Dictionary<string, string>(includes.Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < includes.Count; i++)
            {
                var inc = includes[i];
                if (inc is null)
                    throw new ArgumentException($"V2 shader module '{module.ModuleId}' in style '{styleId}' contains a null include file.", nameof(module));
                if (string.IsNullOrWhiteSpace(inc.VirtualPath))
                    throw new ArgumentException($"V2 shader module '{module.ModuleId}' in style '{styleId}' contains an empty include virtual path.", nameof(module));
                if (inc.HlslSource is null)
                    throw new ArgumentException($"V2 shader include '{inc.VirtualPath}' in style '{styleId}' has null HLSL source.", nameof(module));
                string normalizedPath = NormalizeVirtualPath(inc.VirtualPath);
                if (!copy.TryAdd(normalizedPath, inc.HlslSource.ReplaceLineEndings("\n")))
                    throw new ArgumentException($"V2 shader module '{module.ModuleId}' in style '{styleId}' declared duplicate include '{normalizedPath}'.", nameof(module));
            }
            virtualIncludes = new ReadOnlyDictionary<string, string>(copy);
        }

        IReadOnlyDictionary<string, string?>? extraDefines = null;
        if (module.Defines is { Count: > 0 } defines)
        {
            var copy = new Dictionary<string, string?>(defines.Count, StringComparer.Ordinal);
            foreach (var (key, value) in defines)
            {
                if (string.IsNullOrWhiteSpace(key))
                    throw new ArgumentException($"V2 shader module '{module.ModuleId}' in style '{styleId}' contains an empty macro name.", nameof(module));
                if (value is null)
                    throw new ArgumentException($"V2 shader macro '{key}' in style '{styleId}' cannot be null.", nameof(module));
                if (!copy.TryAdd(key, value))
                    throw new ArgumentException($"V2 shader module '{module.ModuleId}' in style '{styleId}' declared duplicate macro '{key}'.", nameof(module));
            }
            extraDefines = new ReadOnlyDictionary<string, string?>(copy);
        }

        if ((module.GeometryInputs & ~AllSupportedGeometryInputs) != 0)
            throw new ArgumentOutOfRangeException(nameof(module), $"V2 shader module '{module.ModuleId}' in style '{styleId}' declares unsupported GeometryInputs flags.");

        string hash = ComputeV2ModuleHash(styleId, module, virtualIncludes, extraDefines);
        string uniqueModuleId = $"v2:{styleId}:{module.ModuleId}:{hash[..12]}";
        return new ModernV2PluginSurfaceShaderSpec(
            ModuleId: uniqueModuleId,
            SurfaceHlslSource: module.HlslSource.ReplaceLineEndings("\n"),
            VirtualIncludes: virtualIncludes,
            ExtraDefines: extraDefines,
            GeometryInputs: (ModernV2GeometryInputs)(int)module.GeometryInputs);
    }

    internal static D3D12V2CompiledStyleEntry CompileStyleEntry(IModernV2RenderingStyleDefinition style)
    {
        ArgumentNullException.ThrowIfNull(style);
        D3D12StylePresetDefinition.ValidateIdentifier(style.StyleId, nameof(style));

        var rawModules = style.GetV2ShaderModules()
            ?? throw new ArgumentException($"V2 style '{style.StyleId}' returned a null V2 shader module list.", nameof(style));
        if (rawModules.Count == 0)
            throw new ArgumentException($"V2 style '{style.StyleId}' must declare at least one V2 shader module.", nameof(style));

        var modulesById = new Dictionary<string, StyleV2ShaderModule>(rawModules.Count, StringComparer.Ordinal);
        var surfaceSpecs = new Dictionary<string, ModernV2PluginSurfaceShaderSpec>(StringComparer.Ordinal);
        var outlineSpecs = new Dictionary<string, ModernV2PluginSurfaceShaderSpec>(StringComparer.Ordinal);
        ModernV2PluginSurfaceShaderSpec? defaultOutlineSpec = null;

        for (int i = 0; i < rawModules.Count; i++)
        {
            var mod = rawModules[i];
            if (mod is null)
                throw new ArgumentException($"V2 style '{style.StyleId}' returned a null V2 shader module.", nameof(style));
            if (!modulesById.TryAdd(mod.ModuleId, mod))
                throw new ArgumentException($"V2 style '{style.StyleId}' declared duplicate V2 shader module '{mod.ModuleId}'.", nameof(style));

            var spec = ToSurfaceShaderSpec(style.StyleId, mod);
            if (IsOutlineOnlyModule(mod))
            {
                outlineSpecs.Add(mod.ModuleId, spec);
                bool isModeSpecificOutline = mod.ModuleId.EndsWith("-outline", StringComparison.Ordinal)
                    && !string.Equals(mod.ModuleId, "default-outline", StringComparison.Ordinal);
                if (string.Equals(mod.ModuleId, "outline", StringComparison.Ordinal)
                    || string.Equals(mod.ModuleId, "default-outline", StringComparison.Ordinal)
                    || (defaultOutlineSpec is null && !isModeSpecificOutline))
                    defaultOutlineSpec = spec;
            }
            else
            {
                surfaceSpecs.Add(mod.ModuleId, spec);
            }
        }

        return new D3D12V2CompiledStyleEntry(
            style,
            new ReadOnlyDictionary<string, StyleV2ShaderModule>(modulesById),
            new ReadOnlyDictionary<string, ModernV2PluginSurfaceShaderSpec>(surfaceSpecs),
            new ReadOnlyDictionary<string, ModernV2PluginSurfaceShaderSpec>(outlineSpecs),
            defaultOutlineSpec);
    }

    /// <summary>
    /// Converts a plugin's <see cref="StyleV2DrawData"/> into <see cref="ModernV2PluginMaterialDrawData"/>
    /// with validated slots, overrides, and defensive constant buffer copy.
    /// </summary>
    public static ModernV2PluginMaterialDrawData ToMaterialDrawData(
        string styleId,
        StyleV2DrawData drawData,
        IReadOnlyDictionary<string, ModernV2PluginSurfaceShaderSpec> surfaceSpecs,
        IReadOnlyDictionary<string, ModernV2PluginSurfaceShaderSpec>? outlineSpecs = null,
        ModernV2PluginSurfaceShaderSpec? defaultOutlineSpec = null,
        IReadOnlyDictionary<string, StyleV2ShaderModule>? modulesById = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(styleId);
        ArgumentNullException.ThrowIfNull(drawData);
        ArgumentNullException.ThrowIfNull(surfaceSpecs);
        ArgumentNullException.ThrowIfNull(drawData.SurfaceContract);

        if (string.IsNullOrWhiteSpace(drawData.ShaderModuleId) || !surfaceSpecs.TryGetValue(drawData.ShaderModuleId, out var surfaceSpec))
        {
            throw new InvalidOperationException(
                $"V2 style '{styleId}' referenced unknown V2 surface shader module '{drawData.ShaderModuleId}'.");
        }

        var contract = drawData.SurfaceContract;
        ValidateUnitFloat(contract.AmbientFeedbackStrength, nameof(contract.AmbientFeedbackStrength), max: 4f);
        ValidateUnitFloat(contract.HairOnFaceShadowReceiveStrength, nameof(contract.HairOnFaceShadowReceiveStrength));
        ValidateUnitFloat(contract.SphereNormalBlendStrength, nameof(contract.SphereNormalBlendStrength));
        ValidateUnitFloat(contract.RimMaskWeight, nameof(contract.RimMaskWeight));
        ValidateUnitFloat(contract.SsaoMaskWeight, nameof(contract.SsaoMaskWeight));
        ValidateUnitFloat(contract.ReactiveMaskWeight, nameof(contract.ReactiveMaskWeight));
        if (!float.IsFinite(contract.MipBias) || contract.MipBias is < -4f or > 4f)
            throw new ArgumentOutOfRangeException(nameof(drawData), "StyleV2MaterialSurfaceContract.MipBias must be finite and in [-4, 4].");

        List<ModernV2PluginTextureSlot>? textures = null;
        if (drawData.TextureBindings is { Count: > 0 } rawTextures)
        {
            textures = new List<ModernV2PluginTextureSlot>(rawTextures.Count);
            Span<bool> usedSlots = stackalloc bool[MaxPluginTextureSlots];
            for (int i = 0; i < rawTextures.Count; i++)
            {
                var tb = rawTextures[i];
                if (tb is null)
                    throw new ArgumentException($"V2 style '{styleId}' returned a null texture binding.", nameof(drawData));
                if (tb.SlotIndex < 0 || tb.SlotIndex >= MaxPluginTextureSlots)
                    throw new ArgumentOutOfRangeException(nameof(drawData), $"V2 texture slot {tb.SlotIndex} in style '{styleId}' must be in [0, {MaxPluginTextureSlots - 1}].");
                if (usedSlots[tb.SlotIndex])
                    throw new ArgumentException($"V2 style '{styleId}' bound duplicate texture slot {tb.SlotIndex}.", nameof(drawData));
                usedSlots[tb.SlotIndex] = true;

                bool generateMipmaps = ResolveGenerateMipmaps(tb.MipRule, tb.InlineTexture?.MipRule);
                ModernV2InlineTexture? inlineTex = tb.InlineTexture is { } srcInline
                    ? ToModernV2InlineTexture(styleId, tb.SlotIndex, srcInline, generateMipmaps)
                    : null;
                if (tb.SceneTextureIndex < 0 && inlineTex is null)
                    continue;

                textures.Add(new ModernV2PluginTextureSlot(
                    SlotIndex: tb.SlotIndex,
                    SceneTextureIndex: tb.SceneTextureIndex,
                    IsLinearData: tb.Encoding != StyleTextureEncoding.SrgbColor,
                    GenerateMipmaps: generateMipmaps,
                    InlineTexture: inlineTex));
            }
        }

        List<ModernV2PluginBufferSlot>? buffers = null;
        if (drawData.BufferBindings is { Count: > 0 } rawBuffers)
        {
            buffers = new List<ModernV2PluginBufferSlot>(rawBuffers.Count);
            Span<bool> usedBufferSlots = stackalloc bool[MaxPluginBufferSlots];
            for (int i = 0; i < rawBuffers.Count; i++)
            {
                var bb = rawBuffers[i];
                if (bb is null)
                    throw new ArgumentException($"V2 style '{styleId}' returned a null buffer binding.", nameof(drawData));
                if (bb.SlotIndex < 0 || bb.SlotIndex >= MaxPluginBufferSlots)
                    throw new ArgumentOutOfRangeException(nameof(drawData), $"V2 buffer slot {bb.SlotIndex} in style '{styleId}' must be in [0, {MaxPluginBufferSlots - 1}].");
                if (usedBufferSlots[bb.SlotIndex])
                    throw new ArgumentException($"V2 style '{styleId}' bound duplicate buffer slot {bb.SlotIndex}.", nameof(drawData));
                usedBufferSlots[bb.SlotIndex] = true;

                buffers.Add(ToModernV2BufferSlot(styleId, bb));
            }
        }

        ModernV2PluginSurfaceShaderSpec? outlineSpec = null;
        if (drawData.FeatureOverride is not { } overrideFlags || overrideFlags.HasFlag(StyleV2SurfaceFeatures.CustomOutlineColor))
        {
            if (outlineSpecs is not null && outlineSpecs.TryGetValue(drawData.ShaderModuleId + "-outline", out var specificOutline))
                outlineSpec = specificOutline;
            else
                outlineSpec = defaultOutlineSpec;
        }

        var overrides = new ModernV2PluginMaterialOverride(
            SemanticRole: ToCoreSemanticRole(contract.SemanticRole),
            HairOnFaceShadowReceiveStrength: contract.HairOnFaceShadowReceiveStrength,
            SphereNormalBlendStrength: contract.SphereNormalBlendStrength,
            RimMaskWeight: contract.RimMaskWeight,
            SsaoMaskWeight: contract.SsaoMaskWeight,
            ReactiveMaskWeight: contract.ReactiveMaskWeight,
            EnableEyeOverHairStencil: contract.EnableEyeOverHairStencil,
            UseSmoothNormalOutline: contract.UseSmoothNormalOutline,
            AmbientFeedbackStrength: contract.AmbientFeedbackStrength,
            EnableCharacterMipmaps: contract.EnableCharacterMipmaps,
            MipBias: contract.MipBias);

        ReadOnlyMemory<byte> constantBytes = drawData.ConstantBufferData.IsEmpty
            ? ReadOnlyMemory<byte>.Empty
            : drawData.ConstantBufferData.ToArray();

        StyleV2SurfaceFeatures effectiveFeatures = drawData.FeatureOverride
            ?? (modulesById is not null && modulesById.TryGetValue(drawData.ShaderModuleId, out var mod)
                ? mod.Features
                : StyleV2SurfaceFeatures.None);

        return new ModernV2PluginMaterialDrawData(
            SurfaceShader: surfaceSpec,
            OutlineShader: outlineSpec,
            ConstantBytes: constantBytes,
            Textures: textures is { Count: > 0 } ? Array.AsReadOnly(textures.ToArray()) : null,
            Overrides: overrides,
            FeatureFlags: (uint)effectiveFeatures,
            Buffers: buffers is { Count: > 0 } ? Array.AsReadOnly(buffers.ToArray()) : null);
    }

    /// <summary>
    /// Creates a standalone <see cref="IModernV2PluginStyleProvider"/> directly from one V2 style and a
    /// material-index to <see cref="StyleDrawContext"/> map (useful for direct <see cref="D3D12FrameRenderer"/> callers and tests).
    /// </summary>
    public static IModernV2PluginStyleProvider? CreateProvider(
        IModernV2RenderingStyleDefinition style,
        int totalMaterials,
        IReadOnlyDictionary<int, StyleDrawContext> materialContexts)
    {
        ArgumentNullException.ThrowIfNull(style);
        ArgumentNullException.ThrowIfNull(materialContexts);
        if (totalMaterials <= 0 || materialContexts.Count == 0 || style.SupportedShaderAbi != StyleShaderAbiVersion.V2)
            return null;

        var entry = CompileStyleEntry(style);
        var slots = new List<D3D12V2MaterialSlotContext>(materialContexts.Count);
        foreach (var (matIndex, ctx) in materialContexts)
        {
            if ((uint)matIndex < (uint)totalMaterials && ctx is not null)
                slots.Add(new D3D12V2MaterialSlotContext(matIndex, entry, ctx));
        }
        return CreateProvider(totalMaterials, slots);
    }

    internal static void ApplyEffectiveToonResponses(
        List<D3D12V2MaterialSlotContext>? slots,
        OriginalFrameScene transformedScene,
        D3D12SurfaceStyleMap surfaceStyles)
    {
        if (slots is null || slots.Count == 0)
            return;

        for (int i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            int matIdx = slot.FrameMaterialIndex;
            var rawToon = transformedScene.Materials[matIdx].CharacterToonResponse
                ?? surfaceStyles.CharacterMaterials[matIdx].ToonResponse;
            if (rawToon is null)
                continue;

            var effToon = surfaceStyles.EffectiveToonResponse(matIdx, rawToon);
            if (effToon is not null)
            {
                slots[i] = slot with
                {
                    DrawContext = slot.DrawContext with
                    {
                        CustomToonResponse = new StyleToonResponseDefaults(effToon.Threshold, effToon.TransitionWidth),
                    }
                };
            }
        }
    }

    internal static IModernV2PluginStyleProvider WithSceneToonResponses(
        IModernV2PluginStyleProvider provider,
        OriginalFrameScene transformedScene,
        D3D12SurfaceStyleMap surfaceStyles)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(transformedScene);
        ArgumentNullException.ThrowIfNull(surfaceStyles);
        return provider is IModernV2FrameBindablePluginStyleProvider bindable
            ? bindable.BindToFrame(transformedScene, surfaceStyles)
            : provider;
    }

    internal static IModernV2PluginStyleProvider? CreateProvider(
        int totalMaterials,
        IReadOnlyList<D3D12V2MaterialSlotContext>? slots)
    {
        if (totalMaterials <= 0 || slots is null || slots.Count == 0)
            return null;

        var byMaterial = new D3D12V2MaterialSlotContext?[totalMaterials];
        bool any = false;
        for (int i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            if ((uint)slot.FrameMaterialIndex < (uint)totalMaterials)
            {
                byMaterial[slot.FrameMaterialIndex] = slot;
                any = true;
            }
        }
        return any ? new ResolvedV2PluginStyleProvider(byMaterial) : null;
    }

    /// <summary>Returns the resolved Modern V2 plugin style provider from a <see cref="D3D12ViewRenderingStylesResult"/>, or null when no V2 style plugin is active.</summary>
    public static IModernV2PluginStyleProvider? ResolveProvider(D3D12ViewRenderingStylesResult? styleResult)
        => styleResult?.ModernV2PluginStyles;

    /// <summary>Attaches a resolved <see cref="D3D12ViewRenderingStylesResult"/>'s V2 plugin style provider onto a <see cref="D3D12FrameRenderer"/>.</summary>
    public static void AttachToRenderer(D3D12FrameRenderer renderer, D3D12ViewRenderingStylesResult? styleResult)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        renderer.ModernV2PluginStyles = styleResult?.ModernV2PluginStyles;
    }

    /// <summary>Attaches a <see cref="IModernV2PluginStyleProvider"/> directly onto a <see cref="D3D12FrameRenderer"/>.</summary>
    public static void AttachToRenderer(D3D12FrameRenderer renderer, IModernV2PluginStyleProvider? provider)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        renderer.ModernV2PluginStyles = provider;
    }

    /// <summary>Attaches a resolved <see cref="D3D12ViewRenderingStylesResult"/>'s V2 plugin style provider onto a <see cref="D3D12FrameSession"/>.</summary>
    public static void AttachToSession(D3D12FrameSession session, D3D12ViewRenderingStylesResult? styleResult)
    {
        ArgumentNullException.ThrowIfNull(session);
        session.ModernV2PluginStyles = styleResult?.ModernV2PluginStyles;
    }

    /// <summary>Attaches a <see cref="IModernV2PluginStyleProvider"/> directly onto a <see cref="D3D12FrameSession"/>.</summary>
    public static void AttachToSession(D3D12FrameSession session, IModernV2PluginStyleProvider? provider)
    {
        ArgumentNullException.ThrowIfNull(session);
        session.ModernV2PluginStyles = provider;
    }

    /// <summary>Attaches a resolved <see cref="D3D12ViewRenderingStylesResult"/>'s V2 plugin style provider onto a <see cref="D3D12SwapchainPresenter"/>.</summary>
    public static void AttachToPresenter(D3D12SwapchainPresenter presenter, D3D12ViewRenderingStylesResult? styleResult)
    {
        ArgumentNullException.ThrowIfNull(presenter);
        presenter.ModernV2PluginStyles = styleResult?.ModernV2PluginStyles;
    }

    /// <summary>Attaches a <see cref="IModernV2PluginStyleProvider"/> directly onto a <see cref="D3D12SwapchainPresenter"/>.</summary>
    public static void AttachToPresenter(D3D12SwapchainPresenter presenter, IModernV2PluginStyleProvider? provider)
    {
        ArgumentNullException.ThrowIfNull(presenter);
        presenter.ModernV2PluginStyles = provider;
    }

    private static bool IsOutlineOnlyModule(StyleV2ShaderModule module)
        => string.Equals(module.EntryPoint, StyleV2ShaderAbi.DefaultOutlineColorEntryPoint, StringComparison.Ordinal)
            || (module.Features.HasFlag(StyleV2SurfaceFeatures.CustomOutlineColor)
                && !module.Features.HasFlag(StyleV2SurfaceFeatures.CustomSurfaceEval));

    private static string NormalizeVirtualPath(string path)
    {
        string p = path.Trim().Replace('\\', '/');
        while (p.StartsWith("./", StringComparison.Ordinal))
            p = p[2..];
        while (p.StartsWith('/'))
            p = p[1..];
        return p;
    }

    private static void ValidateUnitFloat(float value, string name, float max = 1f)
    {
        if (!float.IsFinite(value) || value < 0f || value > max)
            throw new ArgumentOutOfRangeException(name, $"{name} must be finite and in [0, {max}].");
    }

    private static string ComputeV2ModuleHash(
        string styleId,
        StyleV2ShaderModule module,
        IReadOnlyDictionary<string, string>? virtualIncludes,
        IReadOnlyDictionary<string, string?>? extraDefines)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        static void Feed(IncrementalHash h, string? s)
        {
            byte[] bytes = s is null ? [] : Encoding.UTF8.GetBytes(s);
            Span<byte> len = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(len, s is null ? -1 : bytes.Length);
            h.AppendData(len);
            if (bytes.Length > 0) h.AppendData(bytes);
        }

        Feed(hash, styleId);
        Feed(hash, module.ModuleId);
        Feed(hash, module.EntryPoint);
        Feed(hash, module.HlslSource.ReplaceLineEndings("\n"));
        Feed(hash, module.CacheKeySuffix);
        Span<byte> geomBytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(geomBytes, (int)module.GeometryInputs);
        hash.AppendData(geomBytes);
        if (virtualIncludes is not null && virtualIncludes.Count > 0)
        {
            foreach (var pair in virtualIncludes.OrderBy(static p => p.Key, StringComparer.OrdinalIgnoreCase))
            {
                Feed(hash, pair.Key);
                Feed(hash, pair.Value);
            }
        }
        if (extraDefines is not null && extraDefines.Count > 0)
        {
            foreach (var pair in extraDefines.OrderBy(static p => p.Key, StringComparer.Ordinal))
            {
                Feed(hash, pair.Key);
                Feed(hash, pair.Value);
            }
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static bool ResolveGenerateMipmaps(StyleTextureMipRule bindingRule, StyleTextureMipRule? inlineRule) => bindingRule switch
    {
        StyleTextureMipRule.GenerateMips => true,
        StyleTextureMipRule.PointNoMip or StyleTextureMipRule.PreserveMips => false,
        _ => inlineRule == StyleTextureMipRule.GenerateMips,
    };

    private static bool ResolveGenerateMipmaps(D3D12PluginTextureMipRule bindingRule, D3D12PluginTextureMipRule? inlineRule) => bindingRule switch
    {
        D3D12PluginTextureMipRule.GenerateMips => true,
        D3D12PluginTextureMipRule.PointNoMip or D3D12PluginTextureMipRule.PreserveMips => false,
        _ => inlineRule == D3D12PluginTextureMipRule.GenerateMips,
    };

    private static ModernV2InlineTexture ToModernV2InlineTexture(
        string styleId,
        int slotIndex,
        StyleInlineTexture inline,
        bool generateMipmaps)
    {
        if (string.IsNullOrWhiteSpace(inline.AssetKey))
            throw new ArgumentException($"V2 style '{styleId}' inline texture at slot {slotIndex} must specify a non-empty AssetKey.");
        if (inline.Width is < 1 or > 16384 || inline.Height is < 1 or > 16384)
            throw new ArgumentOutOfRangeException(nameof(inline), $"V2 inline texture '{inline.AssetKey}' in style '{styleId}' dimensions {inline.Width}x{inline.Height} must be in [1, 16384].");

        (ModernV2InlineTextureFormat fmt, int bpp) = inline.Format switch
        {
            StyleTexturePixelFormat.Rgba8Unorm => (ModernV2InlineTextureFormat.Rgba8Unorm, 4),
            StyleTexturePixelFormat.Rgba8UnormSrgb => (ModernV2InlineTextureFormat.Rgba8UnormSrgb, 4),
            StyleTexturePixelFormat.Rgba16Float => (ModernV2InlineTextureFormat.Rgba16Float, 8),
            StyleTexturePixelFormat.Rgba32Float => (ModernV2InlineTextureFormat.Rgba32Float, 16),
            StyleTexturePixelFormat.R8Unorm => (ModernV2InlineTextureFormat.R8Unorm, 1),
            _ => throw new ArgumentOutOfRangeException(nameof(inline), $"Unsupported V2 inline texture format '{inline.Format}' in style '{styleId}'."),
        };

        int expectedBytes = checked(inline.Width * inline.Height * bpp);
        if (inline.Pixels.Length != expectedBytes)
            throw new ArgumentException($"V2 inline texture '{inline.AssetKey}' in style '{styleId}' has {inline.Pixels.Length} bytes, expected {expectedBytes} bytes.");

        byte[] pixelCopy = inline.Pixels.ToArray();
        return new ModernV2InlineTexture(
            inline.AssetKey,
            inline.Width,
            inline.Height,
            fmt,
            pixelCopy,
            generateMipmaps);
    }

    private static ModernV2InlineTexture ToModernV2InlineTexture(D3D12PluginInlineTexture srcInline, bool generateMipmaps)
        => new(
            srcInline.AssetKey,
            srcInline.Width,
            srcInline.Height,
            (ModernV2InlineTextureFormat)(int)srcInline.Format,
            srcInline.Pixels,
            generateMipmaps);

    private static bool TryConvertPluginTextureBinding(D3D12PluginTextureBinding tb, out ModernV2PluginTextureSlot slot, int? slotIndexOverride = null)
    {
        bool genMips = ResolveGenerateMipmaps(tb.MipRule, tb.InlineTexture?.MipRule);
        ModernV2InlineTexture? inlineTex = tb.InlineTexture is { } srcInline
            ? ToModernV2InlineTexture(srcInline, genMips)
            : null;
        if (tb.SceneTextureIndex < 0 && inlineTex is null)
        {
            slot = default!;
            return false;
        }
        slot = new ModernV2PluginTextureSlot(
            slotIndexOverride ?? tb.SlotIndex,
            tb.SceneTextureIndex,
            tb.Encoding != D3D12PluginTextureEncoding.SrgbColor,
            genMips,
            inlineTex);
        return true;
    }

    private static IReadOnlyList<ModernV2PluginTextureSlot>? ConvertPluginTextureBindings(IReadOnlyList<D3D12PluginTextureBinding>? rawTex)
    {
        if (rawTex is not { Count: > 0 })
            return null;
        var texSlots = new List<ModernV2PluginTextureSlot>(rawTex.Count);
        for (int t = 0; t < rawTex.Count; t++)
        {
            if (TryConvertPluginTextureBinding(rawTex[t], out var slot))
                texSlots.Add(slot);
        }
        return texSlots.Count > 0 ? Array.AsReadOnly(texSlots.ToArray()) : null;
    }

    private static ModernV2PluginBufferSlot ToModernV2BufferSlot(string styleId, StyleBufferBinding bb)
    {
        ModernV2PluginBufferKind kind = bb.Kind switch
        {
            StyleBufferKind.MikkTangentCorners => ModernV2PluginBufferKind.MikkTangentCorners,
            StyleBufferKind.CustomStructured => ModernV2PluginBufferKind.CustomStructured,
            _ => throw new ArgumentOutOfRangeException(nameof(bb), $"Unsupported V2 buffer kind '{bb.Kind}' in style '{styleId}'."),
        };

        ValidateMikkRecordAlignment(styleId, bb.SlotIndex, kind, bb.Data.Length);
        if (kind == ModernV2PluginBufferKind.CustomStructured)
        {
            if (bb.ElementStrideBytes <= 0 || (bb.ElementStrideBytes & 3) != 0)
                throw new ArgumentOutOfRangeException(nameof(bb), $"V2 custom structured buffer slot {bb.SlotIndex} in style '{styleId}' requires a positive 4-byte-aligned stride.");
            if (bb.ElementCount <= 0)
                throw new ArgumentOutOfRangeException(nameof(bb), $"V2 custom structured buffer slot {bb.SlotIndex} in style '{styleId}' requires ElementCount > 0.");
            int expectedBytes = checked(bb.ElementStrideBytes * bb.ElementCount);
            if (bb.Data.Length != expectedBytes)
                throw new ArgumentException($"V2 custom structured buffer slot {bb.SlotIndex} in style '{styleId}' has {bb.Data.Length} bytes, expected {expectedBytes} bytes.");
        }

        ReadOnlyMemory<byte> dataCopy = bb.Data.IsEmpty ? ReadOnlyMemory<byte>.Empty : bb.Data.ToArray();
        return new ModernV2PluginBufferSlot(
            bb.SlotIndex,
            kind,
            bb.DataKey,
            bb.ElementStrideBytes,
            bb.ElementCount,
            dataCopy);
    }

    private static void ValidateMikkRecordAlignment(string styleId, int slotIndex, ModernV2PluginBufferKind kind, int bytes)
    {
        int stride = Unsafe.SizeOf<D3D12TangentCorner>();
        if (kind == ModernV2PluginBufferKind.MikkTangentCorners && bytes % stride != 0)
            throw new ArgumentException($"V2 Mikk tangent buffer slot {slotIndex} in style '{styleId}' must contain whole {stride}-byte corner records.");
    }

    internal static IModernV2MaterialSlotBridge CreateSurfaceMapBridge(D3D12V2CompiledStyleEntry entry)
        => new SurfaceMapSlotBridge(entry);

    private sealed class SurfaceMapSlotBridge(D3D12V2CompiledStyleEntry entry) : IModernV2MaterialSlotBridge
    {
        public ModernV2PluginSurfaceShaderSpec? FindSurface(string moduleId)
            => entry.SurfaceSpecsById.GetValueOrDefault(moduleId);

        public ModernV2PluginMaterialDrawData? ResolveMaterial(
            OriginalFrameScene frame,
            D3D12SurfaceStyleMap surfaceStyles,
            int materialIndex,
            MaterialSemanticRole defaultRole)
        {
            var charMat = surfaceStyles.CharacterMaterials[materialIndex];
            if (charMat.PluginDraw is { } pd
                && (!pd.ConstantBufferData.IsEmpty
                    || pd.TextureBindings is { Count: > 0 }
                    || pd.BufferBindings is { Count: > 0 }))
            {
                if (!entry.SurfaceSpecsById.TryGetValue(pd.ShaderModuleId, out var surfaceSpec))
                    return null;

                if (pd.IsShaderAbiV1)
                    return TranslateV1PluginDrawToV2(frame, surfaceStyles, materialIndex, defaultRole, charMat, pd, surfaceSpec);

                ReadOnlyMemory<byte> constBytes = pd.ConstantBufferData;
                if (string.Equals(pd.ShaderModuleId, "face-sdf", StringComparison.Ordinal)
                    && constBytes.Length >= 48
                    && charMat.FaceNormalShadeStrength > 0f
                    && BitConverter.ToSingle(constBytes.Span.Slice(44, 4)) == 0f)
                {
                    var patched = constBytes.ToArray();
                    BitConverter.TryWriteBytes(patched.AsSpan(44, 4), 1f);
                    constBytes = patched;
                }

                var texSlots = ConvertPluginTextureBindings(pd.TextureBindings);

                List<ModernV2PluginBufferSlot>? bufSlots = null;
                if (pd.BufferBindings is { Count: > 0 } rawBuf)
                {
                    bufSlots = new List<ModernV2PluginBufferSlot>(rawBuf.Count);
                    for (int b = 0; b < rawBuf.Count; b++)
                    {
                        var bb = rawBuf[b];
                        var kind = (ModernV2PluginBufferKind)(int)bb.Kind;
                        ValidateMikkRecordAlignment(entry.Style.StyleId, bb.SlotIndex, kind, bb.Data.Length);
                        bufSlots.Add(new ModernV2PluginBufferSlot(
                            bb.SlotIndex,
                            kind,
                            bb.DataKey,
                            bb.ElementStrideBytes,
                            bb.ElementCount,
                            bb.Data));
                    }
                }

                ModernV2PluginSurfaceShaderSpec? outlineSpec =
                    entry.OutlineSpecsById.TryGetValue(pd.ShaderModuleId + "-outline", out var specificOutline)
                        ? specificOutline
                        : entry.DefaultOutlineSpec;

                bool isFaceSdf = string.Equals(pd.ShaderModuleId, "face-sdf", StringComparison.Ordinal);
                var overrides = new ModernV2PluginMaterialOverride(
                    SemanticRole: isFaceSdf ? MaterialSemanticRole.Face : defaultRole,
                    HairOnFaceShadowReceiveStrength: (isFaceSdf || defaultRole == MaterialSemanticRole.Face) ? 1f : 0f,
                    SphereNormalBlendStrength: defaultRole == MaterialSemanticRole.Face && !isFaceSdf ? 0.94f : 0f,
                    UseSmoothNormalOutline: true);

                uint featureFlags = entry.ModulesById.TryGetValue(pd.ShaderModuleId, out var mod)
                    ? (uint)mod.Features
                    : 0u;

                return new ModernV2PluginMaterialDrawData(
                    surfaceSpec,
                    outlineSpec,
                    constBytes,
                    texSlots,
                    overrides,
                    featureFlags,
                    bufSlots is { Count: > 0 } ? Array.AsReadOnly(bufSlots.ToArray()) : null);
            }

            var effShading = surfaceStyles.EffectiveStylizedShading(materialIndex);

            var snapshot = frame.Surface.Snapshot;
            var mat = snapshot.Materials[materialIndex];
            var surfaceMat = frame.Surface.Materials[materialIndex];
            var flags = frame.Materials[materialIndex];
            var effTreatment = surfaceStyles.EffectivePmxMaterialTreatment(materialIndex);
            var camera = frame.Options?.CameraOverride ?? snapshot.Camera;
            var rawToon = flags.CharacterToonResponse ?? charMat.ToonResponse;
            var effToon = rawToon is not null
                ? surfaceStyles.EffectiveToonResponse(materialIndex, rawToon)
                : null;

            var ctx = new StyleDrawContext(
                ObjectId: Guid.Empty,
                MaterialIndex: materialIndex,
                MaterialName: mat.Name,
                ResolvedRole: D3D12StylePluginAdapter.ToContractRole(charMat.Role),
                Bindings: Array.Empty<StyleMaterialBindingData>(),
                BaseDiffuseColor: mat.Diffuse,
                BaseSpecularColor: mat.Specular,
                BaseSpecularPower: mat.Shininess,
                BaseAmbientColor: mat.Ambient,
                BaseTextureIndex: mat.DiffuseTexture,
                SphereTextureIndex: surfaceMat.SphereTexture,
                SphereMode: (int)surfaceMat.SphereMode,
                ToonTextureIndex: mat.ToonTexture,
                SubTextureIndex: surfaceMat.SphereMode == OriginalSphereMode.SubTexture ? surfaceMat.SphereTexture : -1,
                IsTransparent: mat.Diffuse.W < 1f || flags.CullTransparentSurface,
                PrimaryLightDirection: Vector3.Normalize(snapshot.LightDirection),
                PrimaryLightColor: frame.Surface.Profile.LightAmbient,
                CameraPosition: camera.Eye,
                StylizedShading: effShading is not null ? D3D12StylePluginAdapter.ToContractStylizedShading(effShading) : null,
                Treatment: effTreatment is not null ? D3D12StylePluginAdapter.ToContractTreatment(effTreatment) : null,
                FaceEyeDefaults: new StyleFaceEyeDefaults(
                    charMat.FaceNormalShadeStrength,
                    charMat.FaceGeometricShadowStrength,
                    charMat.EyeGeometricShadowStrength),
                CustomToonResponse: effToon is not null
                    ? new StyleToonResponseDefaults(effToon.Threshold, effToon.TransitionWidth)
                    : null);

            var v2Draw = entry.Style.BuildV2MaterialDrawData(ctx, ToV2SemanticRole(defaultRole));
            if (v2Draw is null)
                return null;

            return ToMaterialDrawData(
                entry.Style.StyleId,
                v2Draw,
                entry.SurfaceSpecsById,
                entry.OutlineSpecsById,
                entry.DefaultOutlineSpec,
                entry.ModulesById);
        }

        private ModernV2PluginMaterialDrawData TranslateV1PluginDrawToV2(
            OriginalFrameScene frame,
            D3D12SurfaceStyleMap surfaceStyles,
            int materialIndex,
            MaterialSemanticRole defaultRole,
            D3D12CharacterMaterialStyle charMat,
            D3D12PluginDrawData pd,
            ModernV2PluginSurfaceShaderSpec surfaceSpec)
        {
            string styleId = entry.Style.StyleId;
            string modId = pd.ShaderModuleId;
            ModernV2PluginSurfaceShaderSpec? outlineSpec =
                entry.OutlineSpecsById.TryGetValue(modId + "-outline", out var specificOutline)
                    ? specificOutline
                    : entry.DefaultOutlineSpec;
            uint featureFlags = entry.ModulesById.TryGetValue(modId, out var mod)
                ? (uint)mod.Features
                : 0u;

            if (string.Equals(styleId, "endfield", StringComparison.Ordinal)
                && !string.Equals(modId, "default", StringComparison.Ordinal)
                && !string.Equals(modId, "face-sdf", StringComparison.Ordinal)
                && IsEndfieldComposableModule(modId, out bool hasHair, out bool hasRim, out bool hasMatcap, out bool hasPalette, out bool hasBaseImage))
            {
                return TranslateEndfieldV1ComposableToV2(
                    frame, surfaceStyles, materialIndex, defaultRole, pd, surfaceSpec, outlineSpec, featureFlags,
                    hasHair, hasRim, hasMatcap, hasPalette, hasBaseImage);
            }

            ReadOnlyMemory<byte> constBytes = pd.ConstantBufferData;
            float customRimStrength = 0f;
            bool isFaceSdf = string.Equals(modId, "face-sdf", StringComparison.Ordinal);

            if (isFaceSdf && constBytes.Length >= 48)
            {
                var buf = constBytes.ToArray();
                if (string.Equals(styleId, "endfield", StringComparison.Ordinal))
                {
                    float weight = charMat.FaceNormalShadeStrength > 0f ? charMat.FaceNormalShadeStrength : 1f;
                    BitConverter.TryWriteBytes(buf.AsSpan(40, 4), weight);
                }
                else
                {
                    BitConverter.TryWriteBytes(buf.AsSpan(44, 4), charMat.FaceNormalShadeStrength > 0f ? 1f : 0f);
                    if (string.Equals(styleId, "wuthering-waves", StringComparison.Ordinal) && buf.Length >= 64)
                    {
                        var faceGrade = surfaceStyles.EffectiveStylizedShading(materialIndex) ?? pd.StylizedShadingOverride;
                        BitConverter.TryWriteBytes(buf.AsSpan(48, 4), faceGrade?.Saturation ?? 1f);
                        BitConverter.TryWriteBytes(buf.AsSpan(52, 4), faceGrade?.Contrast ?? 0f);
                        BitConverter.TryWriteBytes(buf.AsSpan(56, 4), faceGrade?.Brightness ?? 1f);
                        BitConverter.TryWriteBytes(buf.AsSpan(60, 4), faceGrade?.WarmStrength ?? 0f);
                    }
                }
                constBytes = buf;
            }
            else if (string.Equals(modId, "body", StringComparison.Ordinal) && constBytes.Length >= 64)
            {
                var buf = constBytes.ToArray();
                ConvertRgbSrgbToLinearInPlace(buf.AsSpan(32, 12));
                ConvertRgbSrgbToLinearInPlace(buf.AsSpan(48, 12));
                customRimStrength = BitConverter.ToSingle(buf.AsSpan(60, 4));
                constBytes = buf;
            }

            var texSlots = ConvertPluginTextureBindings(pd.TextureBindings);
            MaterialSemanticRole resolvedRole = isFaceSdf
                ? MaterialSemanticRole.Face
                : (string.Equals(modId, "hair", StringComparison.Ordinal) ? MaterialSemanticRole.Hair : defaultRole);
            var overrides = BuildTranslatedOverride(styleId, resolvedRole, isFaceSdf, customRimStrength);

            return new ModernV2PluginMaterialDrawData(
                surfaceSpec,
                outlineSpec,
                constBytes,
                texSlots,
                overrides,
                featureFlags,
                Buffers: null);
        }

        private static ModernV2PluginMaterialDrawData TranslateEndfieldV1ComposableToV2(
            OriginalFrameScene frame,
            D3D12SurfaceStyleMap surfaceStyles,
            int materialIndex,
            MaterialSemanticRole defaultRole,
            D3D12PluginDrawData pd,
            ModernV2PluginSurfaceShaderSpec surfaceSpec,
            ModernV2PluginSurfaceShaderSpec? outlineSpec,
            uint featureFlags,
            bool hasHair,
            bool hasRim,
            bool hasMatcap,
            bool hasPalette,
            bool hasBaseImage)
        {
            var srcSpan = pd.ConstantBufferData.Span;
            int cursor = 0;
            static Vector4 ReadVec4(ReadOnlySpan<byte> span, ref int offset)
            {
                if (offset + 16 > span.Length)
                    return Vector4.Zero;
                var v = new Vector4(
                    BitConverter.ToSingle(span.Slice(offset, 4)),
                    BitConverter.ToSingle(span.Slice(offset + 4, 4)),
                    BitConverter.ToSingle(span.Slice(offset + 8, 4)),
                    BitConverter.ToSingle(span.Slice(offset + 12, 4)));
                offset += 16;
                return v;
            }

            int baseTextureIndex = frame.Surface.Snapshot.Materials[materialIndex].DiffuseTexture;
            var textures = new List<ModernV2PluginTextureSlot>(8);
            var rawTexBySlot = new Dictionary<int, D3D12PluginTextureBinding>();
            if (pd.TextureBindings is { Count: > 0 } rawBindings)
            {
                for (int i = 0; i < rawBindings.Count; i++)
                    rawTexBySlot[rawBindings[i].SlotIndex] = rawBindings[i];
            }

            int AllocSlot(int v1Slot, bool allowDiffuseAlias = false)
            {
                if (!rawTexBySlot.TryGetValue(v1Slot, out var tb))
                    return -1;

                if (!TryConvertPluginTextureBinding(tb, out var converted, slotIndexOverride: textures.Count))
                    return -1;

                if (allowDiffuseAlias && converted.InlineTexture is null && tb.SceneTextureIndex == baseTextureIndex && !converted.IsLinearData)
                    return 8;

                if (converted.InlineTexture is null)
                {
                    for (int i = 0; i < textures.Count; i++)
                    {
                        if (textures[i].InlineTexture is null
                            && textures[i].SceneTextureIndex == tb.SceneTextureIndex
                            && textures[i].IsLinearData == converted.IsLinearData
                            && textures[i].GenerateMipmaps == converted.GenerateMipmaps)
                            return textures[i].SlotIndex;
                    }
                }

                if (textures.Count < 8)
                {
                    textures.Add(converted);
                    return converted.SlotIndex;
                }

                if (converted.InlineTexture is null && tb.SceneTextureIndex == baseTextureIndex)
                    return 8;

                return -1;
            }

            var blocks = new Vector4[25];
            int hairGreenSlot = -1;
            int matcapNormalSlot = -1, matcapPSlot = -1, matcapColorSlot = -1;
            int paletteEmissionSlot = -1, paletteReceivedSlot = -1;
            int baseImageColorSlot = -1, baseImageDetailSlot = -1, baseImageShadowSlot = -1;
            float customRimStrength = 0f;

            if (hasHair)
            {
                hairGreenSlot = AllocSlot(0);
                var v = ReadVec4(srcSpan, ref cursor);
                blocks[3] = new Vector4(SrgbToLinearV2(v.X), SrgbToLinearV2(v.Y), SrgbToLinearV2(v.Z), v.W);
            }

            if (hasRim)
            {
                var r0 = ReadVec4(srcSpan, ref cursor);
                var r1 = ReadVec4(srcSpan, ref cursor);
                var r2 = ReadVec4(srcSpan, ref cursor);
                customRimStrength = r2.Y;
                blocks[4] = new Vector4(SrgbToLinearV2(r0.X), SrgbToLinearV2(r0.Y), SrgbToLinearV2(r0.Z), r0.W);
                blocks[5] = new Vector4(SrgbToLinearV2(r1.X), SrgbToLinearV2(r1.Y), SrgbToLinearV2(r1.Z), r1.W);
                blocks[6] = r2;
            }

            if (hasMatcap)
            {
                matcapNormalSlot = AllocSlot(1);
                matcapPSlot = AllocSlot(2);
                matcapColorSlot = AllocSlot(3);
                var m0 = ReadVec4(srcSpan, ref cursor);
                var m1 = ReadVec4(srcSpan, ref cursor);
                blocks[7] = new Vector4(SrgbToLinearV2(m0.X), SrgbToLinearV2(m0.Y), SrgbToLinearV2(m0.Z), m0.W);
                blocks[8] = new Vector4(SrgbToLinearV2(m1.X), SrgbToLinearV2(m1.Y), SrgbToLinearV2(m1.Z), m1.W);
                blocks[9] = ReadVec4(srcSpan, ref cursor);
                blocks[10] = ReadVec4(srcSpan, ref cursor);
                blocks[11] = ReadVec4(srcSpan, ref cursor);
                blocks[12] = ReadVec4(srcSpan, ref cursor);
                blocks[13] = ReadVec4(srcSpan, ref cursor);
            }

            if (hasPalette)
            {
                paletteEmissionSlot = AllocSlot(4);
                paletteReceivedSlot = AllocSlot(5);
                blocks[14] = ReadVec4(srcSpan, ref cursor);
                blocks[15] = ReadVec4(srcSpan, ref cursor);
                var p2 = ReadVec4(srcSpan, ref cursor);
                blocks[16] = p2.X >= 1.5f
                    ? new Vector4(p2.X, SrgbToLinearV2(p2.Y), SrgbToLinearV2(p2.Z), SrgbToLinearV2(p2.W))
                    : p2;
            }

            if (hasBaseImage)
            {
                baseImageColorSlot = AllocSlot(6, allowDiffuseAlias: true);
                baseImageDetailSlot = AllocSlot(7);
                baseImageShadowSlot = AllocSlot(8);
                blocks[17] = ReadVec4(srcSpan, ref cursor);
                var b1 = ReadVec4(srcSpan, ref cursor);
                var b2 = ReadVec4(srcSpan, ref cursor);
                blocks[18] = new Vector4(SrgbToLinearV2(b1.X), SrgbToLinearV2(b1.Y), SrgbToLinearV2(b1.Z), b1.W);
                blocks[19] = new Vector4(SrgbToLinearV2(b2.X), SrgbToLinearV2(b2.Y), SrgbToLinearV2(b2.Z), b2.W);
                blocks[20] = ReadVec4(srcSpan, ref cursor);
                blocks[21] = ReadVec4(srcSpan, ref cursor);
                blocks[22] = ReadVec4(srcSpan, ref cursor);
                blocks[23] = ReadVec4(srcSpan, ref cursor);
                blocks[24] = ReadVec4(srcSpan, ref cursor);
            }

            var effTreatment = surfaceStyles.EffectivePmxMaterialTreatment(materialIndex);
            var effToon = surfaceStyles.EffectiveToonResponse(materialIndex, frame.Materials[materialIndex].CharacterToonResponse);
            float transitionWidth = effToon?.TransitionWidth ?? (0.05f * (effTreatment?.TransitionWidthScale ?? 0.6f));
            float threshold = effToon?.Threshold ?? 0.5f;

            blocks[0] = new Vector4(hairGreenSlot, matcapNormalSlot, matcapPSlot, matcapColorSlot);
            blocks[1] = new Vector4(paletteEmissionSlot, paletteReceivedSlot, baseImageColorSlot, baseImageDetailSlot);
            blocks[2] = new Vector4(baseImageShadowSlot, transitionWidth, threshold, 0f);

            var outBytes = new byte[blocks.Length * 16];
            for (int i = 0; i < blocks.Length; i++)
            {
                int off = i * 16;
                BitConverter.TryWriteBytes(outBytes.AsSpan(off, 4), blocks[i].X);
                BitConverter.TryWriteBytes(outBytes.AsSpan(off + 4, 4), blocks[i].Y);
                BitConverter.TryWriteBytes(outBytes.AsSpan(off + 8, 4), blocks[i].Z);
                BitConverter.TryWriteBytes(outBytes.AsSpan(off + 12, 4), blocks[i].W);
            }

            MaterialSemanticRole resolvedRole = (hasHair && !hasMatcap) ? MaterialSemanticRole.Hair : defaultRole;
            var overrides = BuildTranslatedOverride("endfield", resolvedRole, isFaceSdf: false, customRimStrength);

            return new ModernV2PluginMaterialDrawData(
                surfaceSpec,
                outlineSpec,
                outBytes,
                textures.Count > 0 ? Array.AsReadOnly(textures.ToArray()) : null,
                overrides,
                featureFlags,
                Buffers: null);
        }

        private static bool IsEndfieldComposableModule(
            string moduleId,
            out bool hasHair,
            out bool hasRim,
            out bool hasMatcap,
            out bool hasPalette,
            out bool hasBaseImage)
        {
            hasHair = false;
            hasRim = false;
            hasMatcap = false;
            hasPalette = false;
            hasBaseImage = false;
            foreach (var part in moduleId.Split('-'))
            {
                switch (part)
                {
                    case "hair": hasHair = true; break;
                    case "rim": hasRim = true; break;
                    case "matcap": hasMatcap = true; break;
                    case "palette": hasPalette = true; break;
                    case "base": hasBaseImage = true; break;
                }
            }
            return hasHair || hasRim || hasMatcap;
        }

        private static ModernV2PluginMaterialOverride BuildTranslatedOverride(
            string styleId,
            MaterialSemanticRole role,
            bool isFaceSdf,
            float customRimStrength)
        {
            bool isFace = role == MaterialSemanticRole.Face;
            bool isEye = role == MaterialSemanticRole.Eye;
            bool isBrowOrLash = role is MaterialSemanticRole.Eyebrow or MaterialSemanticRole.Eyelash;
            bool isEyeDetail = isEye || isBrowOrLash;
            bool isHair = role == MaterialSemanticRole.Hair;
            bool isStage = role == MaterialSemanticRole.Stage;
            bool isTranslucent = role == MaterialSemanticRole.Translucent;

            float hairReceive = isFace ? 1f : 0f;
            float sphereBlend = isFace && !isFaceSdf ? 0.94f : 0f;
            float rimBase = string.Equals(styleId, "endfield", StringComparison.Ordinal) ? 1.0f : 0.85f;
            float faceRim = string.Equals(styleId, "endfield", StringComparison.Ordinal) ? 0.40f : 0.35f;
            float rimWeight = (isEyeDetail || isStage || isTranslucent)
                ? 0f
                : (isFace ? faceRim : Math.Clamp(rimBase - Math.Clamp(customRimStrength, 0f, 0.85f), 0f, 1f));
            float ssaoWeight = (isFace || isEyeDetail) ? 0f : (isHair || role == MaterialSemanticRole.Skin ? 0.55f : (isStage ? 1f : 0.75f));
            float reactive = isTranslucent ? 0.80f : (isEyeDetail ? 0.65f : (isHair ? (string.Equals(styleId, "wuthering-waves", StringComparison.Ordinal) ? 0.30f : 0.35f) : 0.20f));

            return new ModernV2PluginMaterialOverride(
                SemanticRole: role,
                AmbientFeedbackStrength: 1f,
                HairOnFaceShadowReceiveStrength: hairReceive,
                SphereNormalBlendStrength: sphereBlend,
                RimMaskWeight: rimWeight,
                SsaoMaskWeight: ssaoWeight,
                ReactiveMaskWeight: reactive,
                EnableEyeOverHairStencil: isBrowOrLash,
                UseSmoothNormalOutline: true,
                EnableCharacterMipmaps: true,
                MipBias: -0.5f);
        }

        private static float SrgbToLinearV2(float c)
        {
            float v = Math.Clamp(c, 0f, 1f);
            return v <= 0.04045f ? v / 12.92f : MathF.Pow((v + 0.055f) / 1.055f, 2.4f);
        }

        private static void ConvertRgbSrgbToLinearInPlace(Span<byte> rgbBytes)
        {
            for (int c = 0; c < 3; c++)
            {
                float srgb = BitConverter.ToSingle(rgbBytes.Slice(c * 4, 4));
                BitConverter.TryWriteBytes(rgbBytes.Slice(c * 4, 4), SrgbToLinearV2(srgb));
            }
        }
    }

    private sealed class ResolvedV2PluginStyleProvider(D3D12V2MaterialSlotContext?[] slots)
        : IModernV2PluginStyleProvider, IModernV2PluginStyleEquatable, IModernV2FrameBindablePluginStyleProvider
    {
        private readonly D3D12V2MaterialSlotContext?[] slots = slots;
        private readonly ConcurrentDictionary<(int MaterialIndex, MaterialSemanticRole Role), ModernV2PluginMaterialDrawData?> cache = new();

        public IModernV2PluginStyleProvider BindToFrame(OriginalFrameScene frame, D3D12SurfaceStyleMap surfaceStyles)
        {
            D3D12V2MaterialSlotContext?[]? updated = null;
            int maxCount = Math.Min(slots.Length, Math.Min(frame.Materials.Count, surfaceStyles.Count));
            for (int i = 0; i < maxCount; i++)
            {
                if (slots[i] is not { } slot)
                    continue;

                int matIdx = slot.FrameMaterialIndex;
                if ((uint)matIdx >= (uint)frame.Materials.Count || (uint)matIdx >= (uint)surfaceStyles.Count)
                    continue;

                var rawToon = frame.Materials[matIdx].CharacterToonResponse
                    ?? surfaceStyles.CharacterMaterials[matIdx].ToonResponse;
                var effToon = rawToon is not null
                    ? surfaceStyles.EffectiveToonResponse(matIdx, rawToon)
                    : null;
                StyleToonResponseDefaults? targetToon = effToon is not null
                    ? new StyleToonResponseDefaults(effToon.Threshold, effToon.TransitionWidth)
                    : null;

                if (Equals(slot.DrawContext.CustomToonResponse, targetToon))
                    continue;

                updated ??= (D3D12V2MaterialSlotContext?[])slots.Clone();
                updated[i] = slot with
                {
                    DrawContext = slot.DrawContext with { CustomToonResponse = targetToon }
                };
            }

            return updated is null ? this : new ResolvedV2PluginStyleProvider(updated);
        }

        public ModernV2PluginMaterialDrawData? ResolveMaterial(int materialIndex, MaterialSemanticRole defaultRole)
        {
            if ((uint)materialIndex >= (uint)slots.Length || slots[materialIndex] is not { } slot)
                return null;

            return cache.GetOrAdd((materialIndex, defaultRole), key =>
            {
                var v2Role = ToV2SemanticRole(key.Role);
                var drawData = slot.Entry.Style.BuildV2MaterialDrawData(slot.DrawContext, v2Role);
                if (drawData is null)
                    return null;

                return ToMaterialDrawData(
                    slot.Entry.Style.StyleId,
                    drawData,
                    slot.Entry.SurfaceSpecsById,
                    slot.Entry.OutlineSpecsById,
                    slot.Entry.DefaultOutlineSpec,
                    slot.Entry.ModulesById);
            });
        }

        public bool Matches(IModernV2PluginStyleProvider other)
        {
            if (ReferenceEquals(this, other)) return true;
            if (other is not ResolvedV2PluginStyleProvider o || o.slots.Length != slots.Length)
                return false;

            for (int i = 0; i < slots.Length; i++)
            {
                var aSlot = slots[i];
                var bSlot = o.slots[i];
                if (aSlot is null != bSlot is null)
                    return false;
                if (aSlot is null)
                    continue;

                var aVal = aSlot.Value;
                var bVal = bSlot!.Value;
                if (!string.Equals(aVal.Entry.Style.StyleId, bVal.Entry.Style.StyleId, StringComparison.Ordinal)
                    || aVal.DrawContext.ResolvedRole != bVal.DrawContext.ResolvedRole)
                    return false;

                var role = MapStyleRole(aVal.DrawContext.ResolvedRole);
                if (!DrawDataEquivalent(ResolveMaterial(i, role), o.ResolveMaterial(i, role)))
                    return false;
            }
            return true;
        }

        private static MaterialSemanticRole MapStyleRole(StyleMaterialRole role) => role switch
        {
            StyleMaterialRole.Face => MaterialSemanticRole.Face,
            StyleMaterialRole.Eye => MaterialSemanticRole.Eye,
            StyleMaterialRole.Hair => MaterialSemanticRole.Hair,
            StyleMaterialRole.Body => MaterialSemanticRole.Body,
            _ => MaterialSemanticRole.Body,
        };

        private static bool DrawDataEquivalent(ModernV2PluginMaterialDrawData? a, ModernV2PluginMaterialDrawData? b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a is null || b is null) return false;
            if (!string.Equals(a.SurfaceShader?.ModuleId, b.SurfaceShader?.ModuleId, StringComparison.Ordinal)
                || !string.Equals(a.OutlineShader?.ModuleId, b.OutlineShader?.ModuleId, StringComparison.Ordinal)
                || a.FeatureFlags != b.FeatureFlags
                || !Equals(a.Overrides, b.Overrides)
                || !a.ConstantBytes.Span.SequenceEqual(b.ConstantBytes.Span))
                return false;

            var aTex = a.Textures;
            var bTex = b.Textures;
            if (aTex is null != bTex is null)
                return false;
            if (aTex is not null)
            {
                if (aTex.Count != bTex!.Count)
                    return false;
                for (int t = 0; t < aTex.Count; t++)
                {
                    if (!TextureSlotEquivalent(aTex[t], bTex[t]))
                        return false;
                }
            }

            var aBuf = a.Buffers;
            var bBuf = b.Buffers;
            if (aBuf is null != bBuf is null)
                return false;
            if (aBuf is not null)
            {
                if (aBuf.Count != bBuf!.Count)
                    return false;
                for (int i = 0; i < aBuf.Count; i++)
                {
                    if (!BufferSlotEquivalent(aBuf[i], bBuf[i]))
                        return false;
                }
            }
            return true;
        }

        private static bool TextureSlotEquivalent(ModernV2PluginTextureSlot a, ModernV2PluginTextureSlot b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a.SlotIndex != b.SlotIndex
                || a.SceneTextureIndex != b.SceneTextureIndex
                || a.IsLinearData != b.IsLinearData
                || a.GenerateMipmaps != b.GenerateMipmaps)
                return false;
            return InlineTextureEquivalent(a.InlineTexture, b.InlineTexture);
        }

        private static bool InlineTextureEquivalent(ModernV2InlineTexture? a, ModernV2InlineTexture? b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a is null || b is null) return false;
            return string.Equals(a.AssetKey, b.AssetKey, StringComparison.Ordinal)
                && a.Width == b.Width
                && a.Height == b.Height
                && a.Format == b.Format
                && a.GenerateMipmaps == b.GenerateMipmaps
                && a.Pixels.Span.SequenceEqual(b.Pixels.Span);
        }

        private static bool BufferSlotEquivalent(ModernV2PluginBufferSlot a, ModernV2PluginBufferSlot b)
        {
            if (ReferenceEquals(a, b)) return true;
            return a.SlotIndex == b.SlotIndex
                && a.Kind == b.Kind
                && string.Equals(a.DataKey, b.DataKey, StringComparison.Ordinal)
                && a.ElementStrideBytes == b.ElementStrideBytes
                && a.ElementCount == b.ElementCount
                && a.Data.Span.SequenceEqual(b.Data.Span);
        }
    }
}
