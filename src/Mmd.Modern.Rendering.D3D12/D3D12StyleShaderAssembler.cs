using System.Collections.Concurrent;
using System.Text;
using Mmd.Modern.Core;
using Vortice.D3DCompiler;

namespace Mmd.Modern.Rendering.D3D12;

/// <summary>
/// Composes the host MMD/GI/Native/Stylized/PMX-Treatment HLSL contract with plugin shader modules
/// using universal space2 registers and structured preprocessor-guarded hook functions.
/// Baseline "mmd" rendering continues to use <see cref="OriginalFrameShaders"/> directly.
/// </summary>
internal static class D3D12StyleShaderAssembler
{
    private const ShaderFlags CompileFlags = ShaderFlags.EnableStrictness | ShaderFlags.IeeeStrictness;

    internal const D3D12StyleShaderHookMask VertexHookFlags =
        D3D12StyleShaderHookMask.VertexDeform | D3D12StyleShaderHookMask.VertexCustomData;

    internal const D3D12StyleShaderHookMask OutlineHookFlags =
        D3D12StyleShaderHookMask.OutlineVertex | D3D12StyleShaderHookMask.OutlineColor;

    private readonly record struct VertexCacheKey(
        string StyleId,
        string ModuleId,
        string ContentHash,
        D3D12StyleShaderHookMask VertexHooks,
        D3D12StyleGeometryRequirements Geometry,
        bool NativeLights,
        bool Gi,
        bool SubTexture);

    private readonly record struct PixelCacheKey(
        string StyleId,
        string ModuleId,
        string ContentHash,
        D3D12StyleShaderHookMask EffectiveHooks,
        D3D12StyleGeometryRequirements EffectiveGeometry,
        string EntryPoint,
        bool NativeLights,
        bool Gi,
        bool TextureMorph,
        bool SubTexture,
        bool CharacterToon,
        bool PreserveDirectLightPalette,
        bool ClusteredLights,
        bool SkyEnvironment);

    private readonly record struct CharacterOutlineCacheKey(
        string StyleId,
        string ModuleId,
        string ContentHash,
        D3D12StyleShaderHookMask EffectiveHooks,
        D3D12StyleGeometryRequirements EffectiveGeometry,
        bool SubTexture,
        bool SkyEnvironment);

    private readonly record struct OriginalOutlineCacheKey(
        string StyleId,
        string ModuleId,
        string ContentHash,
        D3D12StyleShaderHookMask EffectiveHooks,
        D3D12StyleGeometryRequirements EffectiveGeometry);

    private static readonly ConcurrentDictionary<VertexCacheKey, byte[]> VertexCache = new();
    private static readonly ConcurrentDictionary<PixelCacheKey, byte[]> PixelCache = new();
    private static readonly ConcurrentDictionary<CharacterOutlineCacheKey, (byte[] Vertex, byte[] Pixel)> CharacterOutlineCache = new();
    private static readonly ConcurrentDictionary<OriginalOutlineCacheKey, (byte[] Vertex, byte[] Pixel)> OriginalOutlineCache = new();

    internal static D3D12PluginShaderModule DefaultStylizedHostModule { get; } = new(
        ModuleId: "__host_stylized",
        HlslSource: null,
        Hooks: D3D12StyleShaderHookMask.AllowStylizedShadingWrapper
            | D3D12StyleShaderHookMask.DisableStylizedSphereMaps
            | D3D12StyleShaderHookMask.RequiresOutlineColorScale
            | D3D12StyleShaderHookMask.RequiresSkinShadeBlend,
        GeometryRequirements: D3D12StyleGeometryRequirements.None);

    internal static D3D12StyleShaderHookMask ResolveEffectiveHooks(
        D3D12PluginShaderModule module,
        D3D12PluginDrawData? drawData)
    {
        var hooks = drawData?.HookMaskOverride ?? module.EffectiveHooks;
        if (!string.IsNullOrWhiteSpace(module.HlslSource))
            hooks |= D3D12StyleShaderHookMask.HasStyleShaderCode;
        if (drawData?.DisableStylizedSphereMaps is { } disableSphere)
        {
            if (disableSphere) hooks |= D3D12StyleShaderHookMask.DisableStylizedSphereMaps;
            else hooks &= ~D3D12StyleShaderHookMask.DisableStylizedSphereMaps;
        }
        else if (module.DisableStylizedSphereMaps && drawData?.HookMaskOverride is null)
        {
            hooks |= D3D12StyleShaderHookMask.DisableStylizedSphereMaps;
        }
        if (drawData?.PreserveDirectLightPalette == true)
            hooks |= D3D12StyleShaderHookMask.PreserveDirectLightPalette;
        else if (drawData?.PreserveDirectLightPalette == false)
            hooks &= ~D3D12StyleShaderHookMask.PreserveDirectLightPalette;
        return hooks;
    }

    internal static D3D12StyleGeometryRequirements ResolveEffectiveGeometry(
        D3D12PluginShaderModule module,
        bool frameSubTexture)
    {
        var geom = module.GeometryRequirements;
        if (frameSubTexture)
            geom |= D3D12StyleGeometryRequirements.SubTextureUv;
        return geom;
    }

    internal static byte[] CompileVertex(
        D3D12PluginShaderModule module,
        D3D12StyleGeometryRequirements effectiveGeometry,
        bool nativeLights,
        bool gi,
        bool subTexture)
        => CompileVertex("", module, D3D12StyleShaderHookMask.None, effectiveGeometry, nativeLights, gi, subTexture);

    internal static byte[] CompileVertex(
        string styleId,
        D3D12PluginShaderModule module,
        D3D12StyleShaderHookMask effectiveHooks,
        D3D12StyleGeometryRequirements effectiveGeometry,
        bool nativeLights,
        bool gi,
        bool subTexture)
    {
        ArgumentNullException.ThrowIfNull(module);
        if (subTexture) effectiveGeometry |= D3D12StyleGeometryRequirements.SubTextureUv;
        var vertexHooks = effectiveHooks & VertexHookFlags;
        bool hasVsHooks = vertexHooks != 0;
        var key = new VertexCacheKey(
            hasVsHooks ? styleId : "",
            hasVsHooks ? module.ModuleId : "",
            hasVsHooks ? module.EffectiveContentHash : "",
            vertexHooks,
            effectiveGeometry & (D3D12StyleGeometryRequirements.SubTextureUv
                | D3D12StyleGeometryRequirements.RawRadialSeeds
                | D3D12StyleGeometryRequirements.ModelSpacePosition
                | D3D12StyleGeometryRequirements.ModelSpaceNormal),
            nativeLights,
            gi,
            subTexture);
        return VertexCache.GetOrAdd(key, k =>
        {
            string source = AssembleVertexSource(module, k.VertexHooks, k.Geometry, k.NativeLights, k.Gi, k.SubTexture);
            string fileName = k.VertexHooks != 0
                ? $"PluginStyleVs_{SanitizeFileToken(k.StyleId)}_{SanitizeFileToken(k.ModuleId)}.hlsl"
                : "PluginStyleVertex.hlsl";
            return D3D12FxcShaderCache.Compile(source, "VSSurface", fileName, "vs_5_1", CompileFlags);
        });
    }

    internal static byte[] CompilePixel(
        string styleId,
        string entryPoint,
        D3D12PluginShaderModule module,
        D3D12StyleShaderHookMask effectiveHooks,
        D3D12StyleGeometryRequirements effectiveGeometry,
        bool nativeLights,
        bool gi,
        bool textureMorph,
        bool subTexture,
        bool characterToon,
        bool preserveDirectLightPalette,
        bool clusteredLights = false,
        bool skyEnvironment = false)
    {
        ArgumentNullException.ThrowIfNull(module);
        if (entryPoint is not ("PSSurface" or "PSSurfaceGi" or "PSSurfaceNative" or "PSSurfaceGiNative"))
            throw new ArgumentOutOfRangeException(nameof(entryPoint));
        if (subTexture)
        {
            effectiveGeometry |= D3D12StyleGeometryRequirements.SubTextureUv;
            textureMorph = true;
        }
        bool directPalette = nativeLights && (preserveDirectLightPalette || effectiveHooks.HasFlag(D3D12StyleShaderHookMask.PreserveDirectLightPalette));
        bool useClustered = nativeLights && clusteredLights;
        var key = new PixelCacheKey(
            styleId,
            module.ModuleId,
            module.EffectiveContentHash,
            effectiveHooks,
            effectiveGeometry,
            entryPoint,
            nativeLights,
            gi,
            textureMorph,
            subTexture,
            characterToon,
            directPalette,
            useClustered,
            skyEnvironment);

        return PixelCache.GetOrAdd(key, k =>
        {
            string source = AssemblePixelSource(
                k.EntryPoint,
                module,
                k.EffectiveHooks,
                k.EffectiveGeometry,
                k.NativeLights,
                k.Gi,
                k.TextureMorph,
                k.SubTexture,
                k.CharacterToon,
                k.PreserveDirectLightPalette,
                k.ClusteredLights,
                k.SkyEnvironment);
            string fileName = $"PluginStyle_{SanitizeFileToken(k.StyleId)}_{SanitizeFileToken(k.ModuleId)}.hlsl";
            return D3D12FxcShaderCache.Compile(source, k.EntryPoint, fileName, "ps_5_1", CompileFlags);
        });
    }

    internal static (byte[] Vertex, byte[] Pixel) CompileCharacterOutline(
        string styleId,
        D3D12PluginShaderModule module,
        D3D12StyleShaderHookMask effectiveHooks,
        D3D12StyleGeometryRequirements effectiveGeometry,
        bool subTexture,
        bool skyEnvironment = false)
    {
        ArgumentNullException.ThrowIfNull(module);
        if (subTexture) effectiveGeometry |= D3D12StyleGeometryRequirements.SubTextureUv;
        var key = new CharacterOutlineCacheKey(
            styleId,
            module.ModuleId,
            module.EffectiveContentHash,
            effectiveHooks,
            effectiveGeometry,
            subTexture,
            skyEnvironment);
        return CharacterOutlineCache.GetOrAdd(key, k =>
        {
            string fileToken = $"PluginCharacterOutline_{SanitizeFileToken(k.StyleId)}_{SanitizeFileToken(k.ModuleId)}.hlsl";
            string vsSource = AssembleCharacterOutlineSource(module, k.EffectiveHooks, k.EffectiveGeometry, k.SubTexture, k.SkyEnvironment, vertexTarget: true);
            string psSource = AssembleCharacterOutlineSource(module, k.EffectiveHooks, k.EffectiveGeometry, k.SubTexture, k.SkyEnvironment, vertexTarget: false);
            return (
                D3D12FxcShaderCache.Compile(vsSource, "VSCharacterOutline", fileToken, "vs_5_1", CompileFlags),
                D3D12FxcShaderCache.Compile(psSource, "PSCharacterOutline", fileToken, "ps_5_1", CompileFlags));
        });
    }

    internal static (byte[] Vertex, byte[] Pixel) CompileOriginalOutline(
        string styleId,
        D3D12PluginShaderModule module,
        D3D12StyleShaderHookMask effectiveHooks,
        D3D12StyleGeometryRequirements effectiveGeometry)
    {
        ArgumentNullException.ThrowIfNull(module);
        var key = new OriginalOutlineCacheKey(
            styleId,
            module.ModuleId,
            module.EffectiveContentHash,
            effectiveHooks,
            effectiveGeometry);
        return OriginalOutlineCache.GetOrAdd(key, k =>
        {
            string fileToken = $"PluginOriginalOutline_{SanitizeFileToken(k.StyleId)}_{SanitizeFileToken(k.ModuleId)}.hlsl";
            string vsSource = AssembleOriginalOutlineSource(module, k.EffectiveHooks, k.EffectiveGeometry, vertexTarget: true);
            string psSource = AssembleOriginalOutlineSource(module, k.EffectiveHooks, k.EffectiveGeometry, vertexTarget: false);
            return (
                D3D12FxcShaderCache.Compile(vsSource, "VSOriginalOutline", fileToken, "vs_5_1", CompileFlags),
                D3D12FxcShaderCache.Compile(psSource, "PSOriginalOutline", fileToken, "ps_5_1", CompileFlags));
        });
    }

    private static string SanitizeFileToken(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (char c in value)
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_');
        return sb.Length == 0 ? "style" : sb.ToString();
    }

    internal static string AssembleVertexSource(
        D3D12StyleGeometryRequirements geometry,
        bool nativeLights,
        bool gi,
        bool subTexture)
        => AssembleVertexSource(DefaultStylizedHostModule, D3D12StyleShaderHookMask.None, geometry, nativeLights, gi, subTexture);

    internal static string AssembleVertexSource(
        D3D12PluginShaderModule module,
        D3D12StyleShaderHookMask hooks,
        D3D12StyleGeometryRequirements geometry,
        bool nativeLights,
        bool gi,
        bool subTexture)
    {
        var vertexHooks = hooks & VertexHookFlags;
        bool hasVsHooks = vertexHooks != 0;
        var sb = new StringBuilder(hasVsHooks ? 4096 : 2048);
        sb.AppendLine("#define MDA_STYLE_TARGET_VS 1");
        if (hasVsHooks)
        {
            sb.AppendLine("#define MDA_STYLE_ACTIVE 1");
            AppendHookDefines(sb, vertexHooks);
        }
        AppendGeometryDefines(sb, geometry, gi);
        if (subTexture) sb.AppendLine("#define MDA_HAS_SUB_TEXTURE 1");
        if (nativeLights) sb.AppendLine("#define MDA_HAS_NATIVE_LIGHTS 1");
        if (gi) sb.AppendLine("#define MDA_ENTRY_GI 1");
        if (hasVsHooks && module.Defines is not null)
        {
            foreach (var (macro, val) in module.Defines.OrderBy(static p => p.Key, StringComparer.Ordinal))
                sb.Append("#define ").Append(macro).Append(' ').AppendLine(val);
        }
        AppendCommonHeader(sb, skyEnvironment: false);
        AppendVertexStructs(sb);
        if (hasVsHooks && !string.IsNullOrWhiteSpace(module.HlslSource))
        {
            sb.AppendLine("// --- Begin Plugin Shader Module (VS): " + module.ModuleId + " ---");
            sb.Append("#line 1 \"PluginModule:").Append(SanitizeFileToken(module.ModuleId)).AppendLine(".hlsl\"");
            sb.AppendLine(module.HlslSource.ReplaceLineEndings("\n"));
            sb.AppendLine("// --- End Plugin Shader Module (VS) ---");
        }
        AppendVertexEntry(sb);
        return PruneInactivePreprocessorBranches(sb.ToString());
    }

    internal static string AssemblePixelSource(
        string entryPoint,
        D3D12PluginShaderModule module,
        D3D12StyleShaderHookMask hooks,
        D3D12StyleGeometryRequirements geometry,
        bool nativeLights,
        bool gi,
        bool textureMorph,
        bool subTexture,
        bool characterToon,
        bool preserveDirectLightPalette,
        bool clusteredLights = false,
        bool skyEnvironment = false)
    {
        var sb = new StringBuilder(8192);
        sb.AppendLine("#define MDA_STYLE_TARGET_PS 1");
        sb.AppendLine("#define MDA_STYLE_ACTIVE 1");
        if (gi) sb.AppendLine("#define MDA_ENTRY_GI 1");
        if (gi || nativeLights) sb.AppendLine("#define MDA_HAS_GI_RESOURCES 1");
        if (nativeLights) sb.AppendLine("#define MDA_HAS_NATIVE_LIGHTS 1");
        if (nativeLights && clusteredLights) sb.AppendLine("#define MDA_CLUSTERED_LIGHTS 1");
        if (textureMorph || subTexture) sb.AppendLine("#define MDA_HAS_TEXTURE_MORPH 1");
        if (subTexture) sb.AppendLine("#define MDA_HAS_SUB_TEXTURE 1");
        if (characterToon) sb.AppendLine("#define MDA_HAS_CHARACTER_TOON 1");
        if (preserveDirectLightPalette && nativeLights) sb.AppendLine("#define MDA_PRESERVE_DIRECT_LIGHT_PALETTE 1");
        if (skyEnvironment) sb.AppendLine("#define MDA_HAS_SKY_ENVIRONMENT 1");

        AppendHookDefines(sb, hooks);
        AppendGeometryDefines(sb, geometry, gi);

        if (module.Defines is not null)
        {
            foreach (var (macro, val) in module.Defines.OrderBy(static p => p.Key, StringComparer.Ordinal))
                sb.Append("#define ").Append(macro).Append(' ').AppendLine(val);
        }

        AppendCommonHeader(sb, skyEnvironment);
        AppendGiAndNativeHeaders(sb, gi || nativeLights, nativeLights);
        AppendTextureMorphHeader(sb, textureMorph || subTexture);
        AppendVertexDefinitions(sb);
        AppendPixelHostPrePlugin(sb);

        if (!string.IsNullOrWhiteSpace(module.HlslSource))
        {
            sb.AppendLine("// --- Begin Plugin Shader Module: " + module.ModuleId + " ---");
            sb.Append("#line 1 \"PluginModule:").Append(SanitizeFileToken(module.ModuleId)).AppendLine(".hlsl\"");
            sb.AppendLine(module.HlslSource.ReplaceLineEndings("\n"));
            sb.AppendLine("// --- End Plugin Shader Module ---");
        }

        AppendPixelHostPostPlugin(sb, entryPoint, hooks, geometry, gi, nativeLights, preserveDirectLightPalette, clusteredLights);
        return PruneInactivePreprocessorBranches(sb.ToString());
    }

    internal static string AssembleCharacterOutlineSource(
        D3D12PluginShaderModule module,
        D3D12StyleShaderHookMask hooks,
        D3D12StyleGeometryRequirements geometry,
        bool subTexture,
        bool skyEnvironment,
        bool vertexTarget)
    {
        var sb = new StringBuilder(8192);
        sb.AppendLine(vertexTarget ? "#define MDA_STYLE_TARGET_VS 1" : "#define MDA_STYLE_TARGET_PS 1");
        sb.AppendLine(vertexTarget ? "#define MDA_STYLE_TARGET_OUTLINE_VS 1" : "#define MDA_STYLE_TARGET_OUTLINE_PS 1");
        sb.AppendLine("#define MDA_STYLE_TARGET_OUTLINE 1");
        sb.AppendLine("#define MDA_STYLE_ACTIVE 1");
        sb.AppendLine("#define MDA_HAS_TEXTURE_MORPH 1");
        if (subTexture) sb.AppendLine("#define MDA_HAS_SUB_TEXTURE 1");
        if (skyEnvironment) sb.AppendLine("#define MDA_HAS_SKY_ENVIRONMENT 1");

        AppendHookDefines(sb, hooks);
        AppendGeometryDefines(sb, geometry, gi: false);

        if (module.Defines is not null)
        {
            foreach (var (macro, val) in module.Defines.OrderBy(static p => p.Key, StringComparer.Ordinal))
                sb.Append("#define ").Append(macro).Append(' ').AppendLine(val);
        }

        AppendCommonHeader(sb, skyEnvironment);
        AppendTextureMorphHeader(sb, hasTextureMorph: true);
        AppendVertexStructs(sb);
        sb.AppendLine(D3D12EmbeddedShaders.ReadWithLineDirective("StyleCharacterOutlineHeader.hlsl"));
        if (!vertexTarget)
            AppendPixelHostPrePlugin(sb);

        if (!string.IsNullOrWhiteSpace(module.HlslSource))
        {
            sb.AppendLine("// --- Begin Plugin Shader Module (Outline): " + module.ModuleId + " ---");
            sb.Append("#line 1 \"PluginModule:").Append(SanitizeFileToken(module.ModuleId)).AppendLine(".hlsl\"");
            sb.AppendLine(module.HlslSource.ReplaceLineEndings("\n"));
            sb.AppendLine("// --- End Plugin Shader Module (Outline) ---");
        }

        if (vertexTarget)
        {
            AppendVertexEntry(sb);
            sb.AppendLine(D3D12EmbeddedShaders.ReadWithLineDirective("StyleCharacterOutlineVs.hlsl"));
        }
        else
        {
            AppendPixelHostPostPlugin(sb, "PSSurface", hooks, geometry, gi: false, nativeLights: false, preserveDirectLightPalette: false, clusteredLights: false, emitSurfaceEntryPoint: false);
            sb.AppendLine(D3D12EmbeddedShaders.ReadWithLineDirective("StyleCharacterOutlinePs.hlsl"));
        }

        return PruneInactivePreprocessorBranches(sb.ToString());
    }

    internal static string AssembleOriginalOutlineSource(
        D3D12PluginShaderModule module,
        D3D12StyleShaderHookMask hooks,
        D3D12StyleGeometryRequirements geometry,
        bool vertexTarget)
    {
        var sb = new StringBuilder(4096);
        sb.AppendLine(vertexTarget ? "#define MDA_STYLE_TARGET_OUTLINE_VS 1" : "#define MDA_STYLE_TARGET_OUTLINE_PS 1");
        sb.AppendLine("#define MDA_STYLE_TARGET_OUTLINE 1");
        sb.AppendLine("#define MDA_STYLE_TARGET_ORIGINAL_OUTLINE 1");
        sb.AppendLine("#define MDA_STYLE_ACTIVE 1");

        AppendHookDefines(sb, hooks);
        AppendGeometryDefines(sb, geometry, gi: false);

        if (module.Defines is not null)
        {
            foreach (var (macro, val) in module.Defines.OrderBy(static p => p.Key, StringComparer.Ordinal))
                sb.Append("#define ").Append(macro).Append(' ').AppendLine(val);
        }

        sb.AppendLine(D3D12EmbeddedShaders.ReadWithLineDirective("StyleOriginalOutlineHeader.hlsl"));

        if (!string.IsNullOrWhiteSpace(module.HlslSource))
        {
            sb.AppendLine("// --- Begin Plugin Shader Module (Original Outline): " + module.ModuleId + " ---");
            sb.Append("#line 1 \"PluginModule:").Append(SanitizeFileToken(module.ModuleId)).AppendLine(".hlsl\"");
            sb.AppendLine(module.HlslSource.ReplaceLineEndings("\n"));
            sb.AppendLine("// --- End Plugin Shader Module (Original Outline) ---");
        }

        if (vertexTarget)
            sb.AppendLine(D3D12EmbeddedShaders.ReadWithLineDirective("StyleOriginalOutlineVs.hlsl"));
        else
            sb.AppendLine(D3D12EmbeddedShaders.ReadWithLineDirective("StyleOriginalOutlinePs.hlsl"));

        return PruneInactivePreprocessorBranches(sb.ToString());
    }

    private static string PruneInactivePreprocessorBranches(string source)
    {
        var defined = new Dictionary<string, string>(StringComparer.Ordinal);
        var stack = new Stack<(bool ParentActive, bool BranchActive, bool AnyTaken)>();
        var sb = new StringBuilder(source.Length);
        string? currentFile = null;
        int currentSourceLine = 1;
        bool needsLineSync = false;
        bool inInputContinuation = false;
        bool inEmittedContinuation = false;
        using var reader = new StringReader(source);
        while (reader.ReadLine() is { } line)
        {
            bool continues = line.EndsWith('\\');
            bool active = stack.Count == 0 || (stack.Peek().ParentActive && stack.Peek().BranchActive);
            if (inInputContinuation)
            {
                if (active)
                {
                    sb.Append(line).Append('\n');
                    inEmittedContinuation = continues;
                }
                else
                {
                    needsLineSync = true;
                }
                if (currentFile is not null)
                    currentSourceLine++;
                inInputContinuation = continues;
                continue;
            }

            string trimmed = line.Trim();
            if (trimmed.StartsWith('#'))
            {
                if (TryMatchDirective(trimmed, "ifdef", out string ifdefArg))
                {
                    string sym = ExtractFirstIdentifier(ifdefArg);
                    bool cond = sym.Length > 0 && defined.ContainsKey(sym);
                    stack.Push((active, active && cond, cond));
                    needsLineSync = true;
                    if (currentFile is not null) currentSourceLine++;
                    inInputContinuation = continues;
                    continue;
                }
                if (TryMatchDirective(trimmed, "ifndef", out string ifndefArg))
                {
                    string sym = ExtractFirstIdentifier(ifndefArg);
                    bool cond = sym.Length > 0 && !defined.ContainsKey(sym);
                    stack.Push((active, active && cond, cond));
                    needsLineSync = true;
                    if (currentFile is not null) currentSourceLine++;
                    inInputContinuation = continues;
                    continue;
                }
                if (TryMatchDirective(trimmed, "if", out string ifExpr))
                {
                    bool cond = active && EvaluateIfExpression(StripTrailingLineComment(ifExpr), defined);
                    stack.Push((active, active && cond, cond));
                    needsLineSync = true;
                    if (currentFile is not null) currentSourceLine++;
                    inInputContinuation = continues;
                    continue;
                }
                if (TryMatchDirective(trimmed, "elif", out string elifExpr))
                {
                    if (stack.Count > 0)
                    {
                        var (parent, _, anyTaken) = stack.Pop();
                        bool cond = !anyTaken && parent && EvaluateIfExpression(StripTrailingLineComment(elifExpr), defined);
                        stack.Push((parent, cond, anyTaken || cond));
                    }
                    needsLineSync = true;
                    if (currentFile is not null) currentSourceLine++;
                    inInputContinuation = continues;
                    continue;
                }
                if (IsBareDirective(trimmed, "else"))
                {
                    if (stack.Count > 0)
                    {
                        var (parent, _, anyTaken) = stack.Pop();
                        stack.Push((parent, parent && !anyTaken, true));
                    }
                    needsLineSync = true;
                    if (currentFile is not null) currentSourceLine++;
                    inInputContinuation = continues;
                    continue;
                }
                if (IsBareDirective(trimmed, "endif"))
                {
                    if (stack.Count > 0)
                        stack.Pop();
                    needsLineSync = true;
                    if (currentFile is not null) currentSourceLine++;
                    inInputContinuation = continues;
                    continue;
                }
            }

            if (!active)
            {
                needsLineSync = true;
                if (currentFile is not null) currentSourceLine++;
                inInputContinuation = continues;
                continue;
            }

            if (trimmed.StartsWith('#'))
            {
                if (D3D12EmbeddedShaders.TryParseLineDirective(trimmed, out int parsedLine, out string? parsedFile))
                {
                    currentSourceLine = parsedLine;
                    if (parsedFile is not null)
                        currentFile = parsedFile;
                    needsLineSync = currentFile is not null;
                    inInputContinuation = continues;
                    continue;
                }
                if (TryMatchDirective(trimmed, "define", out string defArg))
                {
                    string sym = ExtractFirstIdentifier(defArg);
                    if (sym.Length > 0 && !defArg[sym.Length..].TrimStart().StartsWith('('))
                    {
                        string val = StripTrailingLineComment(defArg[sym.Length..]).Trim();
                        defined[sym] = val.Length == 0 ? "1" : val;
                    }
                }
                else if (TryMatchDirective(trimmed, "undef", out string undefArg))
                {
                    string sym = ExtractFirstIdentifier(undefArg);
                    if (sym.Length > 0)
                        defined.Remove(sym);
                }
            }

            if (needsLineSync && currentFile is not null && !inEmittedContinuation)
            {
                sb.Append("#line ").Append(currentSourceLine).Append(" \"").Append(currentFile).Append("\"\n");
                needsLineSync = false;
            }
            sb.Append(line).Append('\n');
            if (currentFile is not null)
                currentSourceLine++;
            inInputContinuation = continues;
            inEmittedContinuation = continues;
        }
        return sb.ToString();
    }

    private static bool TryMatchDirective(string trimmedLine, string keyword, out string argument)
    {
        argument = "";
        if (!trimmedLine.StartsWith('#'))
            return false;
        var rest = trimmedLine.AsSpan(1).TrimStart();
        if (!rest.StartsWith(keyword, StringComparison.Ordinal))
            return false;
        var tail = rest[keyword.Length..];
        if (tail.Length > 0 && !char.IsWhiteSpace(tail[0]) && tail[0] != '(' && tail[0] != '!')
            return false;
        argument = tail.TrimStart().ToString();
        return true;
    }

    private static bool IsBareDirective(string trimmedLine, string keyword)
    {
        if (!trimmedLine.StartsWith('#'))
            return false;
        var rest = trimmedLine.AsSpan(1).TrimStart();
        if (!rest.StartsWith(keyword, StringComparison.Ordinal))
            return false;
        var tail = StripTrailingLineComment(rest[keyword.Length..].ToString()).Trim();
        return tail.Length == 0;
    }

    private static string ExtractFirstIdentifier(string text)
    {
        int i = 0;
        while (i < text.Length && (char.IsAsciiLetterOrDigit(text[i]) || text[i] == '_'))
            i++;
        return text[..i];
    }

    private static string StripTrailingLineComment(string text)
    {
        int idx = text.IndexOf("//", StringComparison.Ordinal);
        return idx >= 0 ? text[..idx] : text;
    }

    private static bool EvaluateIfExpression(string expr, IReadOnlyDictionary<string, string> defined)
    {
        int pos = 0;

        void SkipWs()
        {
            while (pos < expr.Length && char.IsWhiteSpace(expr[pos]))
                pos++;
        }

        bool Match(string token)
        {
            SkipWs();
            if (!expr.AsSpan(pos).StartsWith(token, StringComparison.Ordinal))
                return false;
            pos += token.Length;
            return true;
        }

        long ParseOr()
        {
            long left = ParseAnd();
            while (Match("||"))
            {
                long right = ParseAnd();
                left = (left != 0 || right != 0) ? 1 : 0;
            }
            return left;
        }

        long ParseAnd()
        {
            long left = ParseEquality();
            while (Match("&&"))
            {
                long right = ParseEquality();
                left = (left != 0 && right != 0) ? 1 : 0;
            }
            return left;
        }

        long ParseEquality()
        {
            long left = ParseUnary();
            while (true)
            {
                if (Match("=="))
                    left = left == ParseUnary() ? 1 : 0;
                else if (Match("!="))
                    left = left != ParseUnary() ? 1 : 0;
                else
                    break;
            }
            return left;
        }

        long ParseUnary()
        {
            SkipWs();
            if (pos < expr.Length && expr[pos] == '!')
            {
                if (pos + 1 < expr.Length && expr[pos + 1] == '=')
                    return ParsePrimary();
                pos++;
                return ParseUnary() == 0 ? 1 : 0;
            }
            return ParsePrimary();
        }

        long ParsePrimary()
        {
            SkipWs();
            if (pos >= expr.Length)
                return 0;
            if (expr[pos] == '(')
            {
                pos++;
                long inner = ParseOr();
                Match(")");
                return inner;
            }
            if (char.IsAsciiDigit(expr[pos]))
            {
                int start = pos;
                while (pos < expr.Length && char.IsAsciiDigit(expr[pos]))
                    pos++;
                return long.TryParse(expr.AsSpan(start, pos - start), out long num) ? num : 0;
            }
            if (char.IsAsciiLetter(expr[pos]) || expr[pos] == '_')
            {
                int start = pos;
                while (pos < expr.Length && (char.IsAsciiLetterOrDigit(expr[pos]) || expr[pos] == '_'))
                    pos++;
                string ident = expr[start..pos];
                if (ident == "defined")
                {
                    SkipWs();
                    bool hasParen = Match("(");
                    SkipWs();
                    int s = pos;
                    while (pos < expr.Length && (char.IsAsciiLetterOrDigit(expr[pos]) || expr[pos] == '_'))
                        pos++;
                    string target = expr[s..pos];
                    if (hasParen)
                        Match(")");
                    return target.Length > 0 && defined.ContainsKey(target) ? 1 : 0;
                }
                if (!defined.TryGetValue(ident, out string? raw))
                    return 0;
                return long.TryParse(raw, out long symVal) ? symVal : 1;
            }
            pos++;
            return 0;
        }

        return ParseOr() != 0;
    }

    private static void AppendHookDefines(StringBuilder sb, D3D12StyleShaderHookMask hooks)
    {
        if (hooks.HasFlag(D3D12StyleShaderHookMask.LightResponse)) sb.AppendLine("#define MDA_STYLE_HOOK_LIGHT_RESPONSE 1");
        if (hooks.HasFlag(D3D12StyleShaderHookMask.PaletteFactor)) sb.AppendLine("#define MDA_STYLE_HOOK_PALETTE_FACTOR 1");
        if (hooks.HasFlag(D3D12StyleShaderHookMask.Specular)) sb.AppendLine("#define MDA_STYLE_HOOK_SPECULAR 1");
        if (hooks.HasFlag(D3D12StyleShaderHookMask.AlbedoTransform)) sb.AppendLine("#define MDA_STYLE_HOOK_ALBEDO_TRANSFORM 1");
        if (hooks.HasFlag(D3D12StyleShaderHookMask.PrimarySurfacePost)) sb.AppendLine("#define MDA_STYLE_HOOK_PRIMARY_SURFACE_POST 1");
        if (hooks.HasFlag(D3D12StyleShaderHookMask.FinalEntryPre)) sb.AppendLine("#define MDA_STYLE_HOOK_FINAL_ENTRY_PRE 1");
        if (hooks.HasFlag(D3D12StyleShaderHookMask.FinalEntryPost)) sb.AppendLine("#define MDA_STYLE_HOOK_FINAL_ENTRY_POST 1");
        if (hooks.HasFlag(D3D12StyleShaderHookMask.AllowStylizedShadingWrapper)) sb.AppendLine("#define MDA_STYLE_ALLOW_STYLIZED_WRAPPER 1");
        if (hooks.HasFlag(D3D12StyleShaderHookMask.DisableStylizedSphereMaps)) sb.AppendLine("#define MDA_DISABLE_STYLIZED_SPHERE_MAPS 1");
        if (hooks.HasFlag(D3D12StyleShaderHookMask.HasStyleShaderCode)) sb.AppendLine("#define MDA_HAS_STYLE_SHADER_CODE 1");
        if (hooks.HasFlag(D3D12StyleShaderHookMask.VertexDeform)) sb.AppendLine("#define MDA_STYLE_HOOK_VERTEX_DEFORM 1");
        if (hooks.HasFlag(D3D12StyleShaderHookMask.VertexCustomData)) sb.AppendLine("#define MDA_STYLE_HOOK_VERTEX_CUSTOM_DATA 1");
        if (hooks.HasFlag(D3D12StyleShaderHookMask.OutlineVertex)) sb.AppendLine("#define MDA_STYLE_HOOK_OUTLINE_VERTEX 1");
        if (hooks.HasFlag(D3D12StyleShaderHookMask.OutlineColor)) sb.AppendLine("#define MDA_STYLE_HOOK_OUTLINE_COLOR 1");
    }

    private static void AppendGeometryDefines(StringBuilder sb, D3D12StyleGeometryRequirements geometry, bool gi)
    {
        if (geometry.HasFlag(D3D12StyleGeometryRequirements.SubTextureUv)) sb.AppendLine("#define MDA_STYLE_GEOM_SUB_TEXTURE_UV 1");
        if (geometry.HasFlag(D3D12StyleGeometryRequirements.FrontFace)) sb.AppendLine("#define MDA_STYLE_GEOM_FRONT_FACE 1");
        if (gi || geometry.HasFlag(D3D12StyleGeometryRequirements.PrimitiveId)) sb.AppendLine("#define MDA_STYLE_GEOM_PRIMITIVE_ID 1");
        if (geometry.HasFlag(D3D12StyleGeometryRequirements.MikkTangentCorners)) sb.AppendLine("#define MDA_STYLE_GEOM_MIKK_TANGENT_CORNERS 1");
        if (geometry.HasFlag(D3D12StyleGeometryRequirements.RawRadialSeeds)) sb.AppendLine("#define MDA_STYLE_GEOM_RAW_RADIAL_SEEDS 1");
        if (geometry.HasFlag(D3D12StyleGeometryRequirements.ModelSpacePosition)) sb.AppendLine("#define MDA_STYLE_GEOM_MODEL_POSITION 1");
        if (geometry.HasFlag(D3D12StyleGeometryRequirements.ModelSpaceNormal)) sb.AppendLine("#define MDA_STYLE_GEOM_MODEL_NORMAL 1");
    }

    private static void AppendCommonHeader(StringBuilder sb, bool skyEnvironment = false)
    {
        sb.AppendLine(D3D12EmbeddedShaders.ReadWithLineDirective("StyleCommonHeader.hlsl"));
        if (skyEnvironment)
            sb.AppendLine(OriginalSkyEnvironmentShader.Space4BindingsHlsl);
        else
            sb.AppendLine(D3D12EmbeddedShaders.ReadWithLineDirective("StyleSkyDiffuseStub.hlsl"));
    }

    private static void AppendGiAndNativeHeaders(StringBuilder sb, bool hasGiResources, bool hasNative)
    {
        if (hasGiResources)
            sb.AppendLine(D3D12EmbeddedShaders.ReadWithLineDirective("StyleGiHeader.hlsl"));
        if (hasNative)
        {
            sb.AppendLine(D3D12EmbeddedShaders.ReadWithLineDirective("StyleNativeLightHeader.hlsl"));
            sb.AppendLine(D3D12EmbeddedShaders.PrependLineDirective("NativeLightModel.hlsl", NativeLightModel.Hlsl));
        }
    }

    private static void AppendTextureMorphHeader(StringBuilder sb, bool hasTextureMorph)
    {
        if (hasTextureMorph)
            sb.AppendLine(OriginalTextureMorphShader.Constants);
        else
            sb.AppendLine(D3D12EmbeddedShaders.ReadWithLineDirective("StyleTextureMorphStub.hlsl"));
    }

    private static void AppendVertexDefinitions(StringBuilder sb)
    {
        AppendVertexStructs(sb);
        AppendVertexEntry(sb);
    }

    private static void AppendVertexStructs(StringBuilder sb)
    {
        sb.AppendLine(D3D12EmbeddedShaders.ReadWithLineDirective("StyleVertexStructs.hlsl"));
    }

    private static void AppendVertexEntry(StringBuilder sb)
    {
        sb.AppendLine(D3D12EmbeddedShaders.ReadWithLineDirective("StyleVertexEntry.hlsl"));
    }

    private static void AppendPixelHostPrePlugin(StringBuilder sb)
    {
        sb.AppendLine(D3D12EmbeddedShaders.ReadWithLineDirective("StyleSphereUv.hlsl"));
        sb.AppendLine(OriginalFrameShaders.PmxMaterialTreatmentHlsl);
        sb.AppendLine(D3D12EmbeddedShaders.ReadWithLineDirective("StylePixelHostPrePlugin.hlsl"));
    }

    private static void AppendPixelHostPostPlugin(
        StringBuilder sb,
        string entryPoint,
        D3D12StyleShaderHookMask hooks,
        D3D12StyleGeometryRequirements geometry,
        bool gi,
        bool nativeLights,
        bool preserveDirectLightPalette,
        bool clusteredLights,
        bool emitSurfaceEntryPoint = true)
    {
        if (!hooks.HasFlag(D3D12StyleShaderHookMask.LightResponse))
            sb.AppendLine(D3D12EmbeddedShaders.ReadWithLineDirective("StyleDefaultLightResponse.hlsl"));
        if (!hooks.HasFlag(D3D12StyleShaderHookMask.PaletteFactor))
            sb.AppendLine(D3D12EmbeddedShaders.ReadWithLineDirective("StyleDefaultPaletteFactor.hlsl"));

        sb.AppendLine(D3D12EmbeddedShaders.ReadWithLineDirective("StylePixelHostCore.hlsl"));

        if (hooks.HasFlag(D3D12StyleShaderHookMask.AllowStylizedShadingWrapper))
            sb.AppendLine(OriginalFrameShaders.StylizedShadingHlsl);

        sb.AppendLine(D3D12EmbeddedShaders.ReadWithLineDirective("StylePixelHostSurface.hlsl"));

        if (gi || nativeLights)
            sb.AppendLine(D3D12EmbeddedShaders.ReadWithLineDirective("StylePixelHostGi.hlsl"));

        if (nativeLights)
        {
            sb.AppendLine(D3D12EmbeddedShaders.ReadWithLineDirective("StylePixelHostNative.hlsl"));
            if (clusteredLights)
                sb.AppendLine(OriginalClusteredLightShader.HlslHeader);
            sb.AppendLine(D3D12EmbeddedShaders.ReadWithLineDirective("StylePixelHostNativeDirect.hlsl"));

            if (preserveDirectLightPalette)
                sb.AppendLine(D3D12EmbeddedShaders.ReadWithLineDirective("StylePixelHostDirectPalette.hlsl"));
        }

        if (!emitSurfaceEntryPoint) return;
        sb.AppendLine("#line 1 \"Generated/StyleSurfaceEntry.hlsl\"");

        // Emit the selected final entry point with optional SV_PrimitiveID, SV_IsFrontFace, FinalEntryPre, and FinalEntryPost.
        bool passPrimitive = gi || geometry.HasFlag(D3D12StyleGeometryRequirements.PrimitiveId);
        bool passFront = geometry.HasFlag(D3D12StyleGeometryRequirements.FrontFace);
        string innerCall = entryPoint switch
        {
            "PSSurface" => "MdaPSSurface(v)",
            "PSSurfaceGi" => "MdaPSSurfaceGi(v, mdaPrimitive)",
            "PSSurfaceNative" => preserveDirectLightPalette ? "MdaPSSurfaceNativeDirectPalette(v)" : "MdaPSSurfaceNative(v)",
            "PSSurfaceGiNative" => preserveDirectLightPalette ? "MdaPSSurfaceGiNativeDirectPalette(v, mdaPrimitive)" : "MdaPSSurfaceGiNative(v, mdaPrimitive)",
            _ => throw new ArgumentOutOfRangeException(nameof(entryPoint)),
        };

        sb.Append("float4 ").Append(entryPoint).Append("(SurfaceOutput v");
        if (passPrimitive) sb.Append(", uint mdaPrimitive : SV_PrimitiveID");
        if (passFront) sb.Append(", bool mdaFront : SV_IsFrontFace");
        sb.AppendLine(") : SV_Target {");
        if (!passPrimitive) sb.AppendLine("    uint mdaPrimitive = 0;");
        if (!passFront) sb.AppendLine("    bool mdaFront = true;");
        if (hooks.HasFlag(D3D12StyleShaderHookMask.FinalEntryPre))
            sb.AppendLine("    MdaStyleFinalEntryPre(v, mdaPrimitive, mdaFront);");
        sb.Append("    float4 color = ").Append(innerCall).AppendLine(";");
        if (hooks.HasFlag(D3D12StyleShaderHookMask.FinalEntryPost))
            sb.AppendLine("    color = MdaStyleFinalEntryPost(v, mdaPrimitive, mdaFront, color);");
        sb.AppendLine("    return color;");
        sb.AppendLine("}");
    }
}
