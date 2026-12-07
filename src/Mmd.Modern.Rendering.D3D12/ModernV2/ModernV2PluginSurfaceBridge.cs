using Mmd.Modern.Core;

namespace Mmd.Modern.Rendering.D3D12.ModernV2;

/// <summary>
/// Frozen V2 Style Plugin shader compilation & registration bridge for <see cref="ModernV2ShaderLibrary"/>.
/// Allows Wave 2 V2 Style Plugins (ABI v2) to compile modular <c>.hlsli</c>/<c>.hlsl</c> surface modules
/// directly against <c>BasePass.hlsl</c> and <c>OutlinePass.hlsl</c> via DXC SM6.0+ and virtual
/// <see cref="IDxcIncludeSource"/> with ZERO string patching or Regex surgery.
/// </summary>
public sealed record ModernV2PluginSurfaceShaderSpec(
    string ModuleId,
    string SurfaceHlslSource,
    IReadOnlyDictionary<string, string>? VirtualIncludes = null,
    IReadOnlyDictionary<string, string?>? ExtraDefines = null);

/// <summary>Bindless Texture2D slot [0..7] bound by a V2 Style Plugin for a material.</summary>
public sealed record ModernV2PluginTextureSlot(
    int SlotIndex,
    int SceneTextureIndex,
    bool IsLinearData = true,
    bool GenerateMipmaps = false);

/// <summary>Per-material Modern V2 semantic/mask/shadow overrides provided by a V2 Style Plugin.</summary>
public sealed record ModernV2PluginMaterialOverride(
    MaterialSemanticRole? SemanticRole = null,
    float? HairOnFaceShadowReceiveStrength = null,
    float? SphereNormalBlendStrength = null,
    float? RimMaskWeight = null,
    float? SsaoMaskWeight = null,
    float? ReactiveMaskWeight = null,
    bool? EnableEyeOverHairStencil = null,
    bool? UseSmoothNormalOutline = null,
    float? AmbientFeedbackStrength = null,
    bool? EnableCharacterMipmaps = null,
    float? MipBias = null);

/// <summary>Runtime per-material draw binding resolved by a V2 Style Plugin for <see cref="ModernV2Renderer"/>.</summary>
public sealed record ModernV2PluginMaterialDrawData(
    ModernV2PluginSurfaceShaderSpec? SurfaceShader = null,
    ModernV2PluginSurfaceShaderSpec? OutlineShader = null,
    ReadOnlyMemory<byte> ConstantBytes = default,
    IReadOnlyList<ModernV2PluginTextureSlot>? Textures = null,
    ModernV2PluginMaterialOverride? Overrides = null,
    uint FeatureFlags = 0u);

/// <summary>
/// Frozen runtime plugin provider interface consumed by <see cref="D3D12FrameRenderer.ModernV2PluginStyles"/>.
/// Wave 2 V2 Style Plugins bridge <c>IModernV2RenderingStyleDefinition</c> into Modern V2 through this contract.
/// </summary>
public interface IModernV2PluginStyleProvider
{
    ModernV2PluginMaterialDrawData? ResolveMaterial(int materialIndex, MaterialSemanticRole defaultRole);
}

/// <summary>Optional structural equivalence contract so fresh per-frame V2 provider instances with identical GPU state do not force-reset temporal history.</summary>
public interface IModernV2PluginStyleEquatable
{
    bool Matches(IModernV2PluginStyleProvider other);
}

public static class ModernV2PluginStyleEquivalence
{
    public static bool Equivalent(IModernV2PluginStyleProvider? a, IModernV2PluginStyleProvider? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        if (a is IModernV2PluginStyleEquatable eqA && eqA.Matches(b)) return true;
        if (b is IModernV2PluginStyleEquatable eqB && eqB.Matches(a)) return true;
        return false;
    }
}

public static class ModernV2ShaderAbi
{
    public const string ShaderInteropHeader = "ModernV2/ShaderInterop.hlsli";
    public const string CommonHeader = "ModernV2/Common.hlsli";
    public const string SurfaceContractHeader = "ModernV2/SurfaceContract.hlsli";
    public const string MaterialCommonHeader = "ModernV2/MaterialCommon.hlsli";
    public const string ShadowSamplingHeader = "ModernV2/ShadowSampling.hlsli";
    public const string LightingFeedbackHeader = "ModernV2/LightingFeedback.hlsli";
    public const string PluginSurfaceVirtualPath = "PluginV2Surface.hlsli";
    public const string PluginSurfaceMacro = "MDA_V2_HAS_PLUGIN_SURFACE";
    public const string PluginOutlineVirtualPath = "PluginV2Outline.hlsli";
    public const string PluginOutlineMacro = "MDA_V2_HAS_PLUGIN_OUTLINE";
    public const string DefaultVertexEntry = "VSMainV2";
    public const string DefaultPixelEntry = "PSMainV2";
    public const string DefaultEyeOverHairEntry = "PSEyeOverHair";
    public const string DefaultOutlinePixelEntry = "PSOutline";
    public const string DefaultSurfaceHookFunction = "MdaV2EvaluateSurface";
    public const string DefaultOutlineHookFunction = "MdaV2EvaluateOutlineColor";

    /// <summary>Creates an isolated virtual <see cref="IDxcIncludeSource"/> overlaying embedded Modern V2
    /// headers with a plugin's <c>PluginV2Surface.hlsli</c> and additional virtual includes.</summary>
    public static IDxcIncludeSource CreatePluginIncludeSource(ModernV2PluginSurfaceShaderSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentException.ThrowIfNullOrWhiteSpace(spec.ModuleId);
        ArgumentException.ThrowIfNullOrWhiteSpace(spec.SurfaceHlslSource);
        return new CompositePluginIncludeSource(spec);
    }

    /// <summary>Compiles a V2 Style Plugin pixel shader against <c>BasePass.hlsl</c> using DXC SM6.0+
    /// and virtual <see cref="IDxcIncludeSource"/> (no string concatenation or Regex).</summary>
    public static DxcCompilationResult CompilePluginPixel(
        DxcShaderCompiler compiler,
        ModernV2PluginSurfaceShaderSpec spec,
        bool hasVertexExtras = true,
        string entryPoint = DefaultPixelEntry,
        string profile = "ps_6_0")
    {
        ArgumentNullException.ThrowIfNull(compiler);
        ArgumentNullException.ThrowIfNull(spec);

        var defines = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [PluginSurfaceMacro] = "1",
        };
        if (hasVertexExtras)
            defines["MDA_V2_HAS_VERTEX_EXTRAS"] = "1";
        if (spec.ExtraDefines is not null)
        {
            foreach (var pair in spec.ExtraDefines)
                defines[pair.Key] = pair.Value;
        }

        string basePassSource = ModernV2ShaderLibrary.ReadEmbedded("BasePass.hlsl");
        var includeSource = CreatePluginIncludeSource(spec);
        return compiler.CompilePixel(
            basePassSource, entryPoint, profile, includeSource, defines,
            sourceName: $"ModernV2/BasePass.hlsl");
    }

    /// <summary>Compiles an optional V2 Style Plugin custom outline pixel shader against <c>OutlinePass.hlsl</c>.</summary>
    public static DxcCompilationResult CompilePluginOutlinePixel(
        DxcShaderCompiler compiler,
        ModernV2PluginSurfaceShaderSpec spec,
        string entryPoint = DefaultOutlinePixelEntry,
        string profile = "ps_6_0")
    {
        ArgumentNullException.ThrowIfNull(compiler);
        ArgumentNullException.ThrowIfNull(spec);

        var defines = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [PluginOutlineMacro] = "1",
        };
        if (spec.ExtraDefines is not null)
        {
            foreach (var pair in spec.ExtraDefines)
                defines[pair.Key] = pair.Value;
        }

        string outlineSource = ModernV2ShaderLibrary.ReadEmbedded("OutlinePass.hlsl");
        var includeSource = CreatePluginIncludeSource(spec, PluginOutlineVirtualPath);
        return compiler.CompilePixel(
            outlineSource, entryPoint, profile, includeSource, defines,
            sourceName: $"ModernV2/OutlinePass.hlsl");
    }

    private static IDxcIncludeSource CreatePluginIncludeSource(ModernV2PluginSurfaceShaderSpec spec, string rootVirtualPath)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentException.ThrowIfNullOrWhiteSpace(spec.ModuleId);
        ArgumentException.ThrowIfNullOrWhiteSpace(spec.SurfaceHlslSource);
        return new CompositePluginIncludeSource(spec, rootVirtualPath);
    }

    private sealed class CompositePluginIncludeSource : IDxcIncludeSource
    {
        private readonly Dictionary<string, string> overlay;

        internal CompositePluginIncludeSource(ModernV2PluginSurfaceShaderSpec spec, string rootVirtualPath = PluginSurfaceVirtualPath)
        {
            overlay = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [DxcIncludePathUtility.Normalize(rootVirtualPath)] = spec.SurfaceHlslSource.ReplaceLineEndings("\n"),
            };
            if (spec.VirtualIncludes is not null)
            {
                foreach (var pair in spec.VirtualIncludes)
                    overlay[DxcIncludePathUtility.Normalize(pair.Key)] = pair.Value.ReplaceLineEndings("\n");
            }
        }

        public bool TryResolveInclude(string normalizedPath, out string content)
        {
            string norm = DxcIncludePathUtility.Normalize(normalizedPath);
            if (overlay.TryGetValue(norm, out content!))
                return true;
            return ModernV2ShaderLibrary.TryReadEmbedded(norm, out content);
        }
    }
}
