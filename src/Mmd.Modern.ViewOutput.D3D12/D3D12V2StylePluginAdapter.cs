using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using Mmd.Modern.Core;
using Mmd.Modern.Plugins.Contracts;
using Mmd.Modern.Rendering.D3D12;
using Mmd.Modern.Rendering.D3D12.ModernV2;

namespace Mmd.Modern.ViewOutput.D3D12;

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

        string hash = ComputeV2ModuleHash(styleId, module, virtualIncludes, extraDefines);
        string uniqueModuleId = $"v2:{styleId}:{module.ModuleId}:{hash[..12]}";
        return new ModernV2PluginSurfaceShaderSpec(
            ModuleId: uniqueModuleId,
            SurfaceHlslSource: module.HlslSource.ReplaceLineEndings("\n"),
            VirtualIncludes: virtualIncludes,
            ExtraDefines: extraDefines);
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
                if (defaultOutlineSpec is null || string.Equals(mod.ModuleId, "outline", StringComparison.Ordinal))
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

                if (tb.SceneTextureIndex < 0)
                    continue;

                textures.Add(new ModernV2PluginTextureSlot(
                    SlotIndex: tb.SlotIndex,
                    SceneTextureIndex: tb.SceneTextureIndex,
                    IsLinearData: tb.Encoding != StyleTextureEncoding.SrgbColor,
                    GenerateMipmaps: tb.MipRule == StyleTextureMipRule.GenerateMips));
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
            FeatureFlags: (uint)effectiveFeatures);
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

    private sealed class ResolvedV2PluginStyleProvider(D3D12V2MaterialSlotContext?[] slots)
        : IModernV2PluginStyleProvider, IModernV2PluginStyleEquatable
    {
        private readonly D3D12V2MaterialSlotContext?[] slots = slots;
        private readonly ConcurrentDictionary<(int MaterialIndex, MaterialSemanticRole Role), ModernV2PluginMaterialDrawData?> cache = new();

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
                    if (!Equals(aTex[t], bTex[t]))
                        return false;
                }
            }
            return true;
        }
    }
}
