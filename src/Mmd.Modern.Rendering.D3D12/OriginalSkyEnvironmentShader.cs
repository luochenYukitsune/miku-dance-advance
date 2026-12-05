namespace Mmd.Modern.Rendering.D3D12;

using Vortice.D3DCompiler;

/// <summary>
/// Opt-in sky irradiance sampling helper injected into baseline "mmd" frame shaders ONLY when
/// an active <see cref="D3D12SkyEnvironmentDescriptor"/> is enabled. Default OFF leaves the
/// accepted baseline HLSL source completely untouched.
/// </summary>
internal static class OriginalSkyEnvironmentShader
{
    internal static string Space4BindingsHlsl => D3D12EmbeddedShaders.ReadWithLineDirective("OriginalSkyEnvironment.hlsl");

    internal static string Apply(string source)
    {
        const string shadowSamplerAnchor = "SamplerState ShadowSampler:register(s1);";
        const string earlyReturnAnchor = "if(uv.x<0||uv.x>1||uv.y<0||uv.y>1) { clip(alpha-Options.x); return float4(baseColor+highlight,alpha); }";
        const string mainReturnAnchor = "if(Options.w>0) alpha=.5; clip(alpha-Options.x); return float4(color,alpha);";

        if (!source.Contains(shadowSamplerAnchor, StringComparison.Ordinal))
            throw new InvalidOperationException("Sky shader injection anchor missing: ShadowSampler.");
        if (!source.Contains(earlyReturnAnchor, StringComparison.Ordinal))
            throw new InvalidOperationException("Sky shader injection anchor missing: PSSurface early return.");
        if (!source.Contains(mainReturnAnchor, StringComparison.Ordinal))
            throw new InvalidOperationException("Sky shader injection anchor missing: PSSurface main return.");

        source = D3D12EmbeddedShaders.InsertAfterAnchorWithLineSync(
            source,
            shadowSamplerAnchor,
            Space4BindingsHlsl,
            "Sky shader injection anchor missing: ShadowSampler.");
        source = source.Replace(earlyReturnAnchor,
            "if(uv.x<0||uv.x>1||uv.y<0||uv.y>1) { clip(alpha-Options.x); return float4(baseColor+highlight+MdaApplySceneSkyDiffuse(baseColor,n),alpha); }",
            StringComparison.Ordinal);
        source = D3D12EmbeddedShaders.InsertBeforeAnchorWithLineSync(
            source,
            mainReturnAnchor,
            "color += MdaApplySceneSkyDiffuse(baseColor, n);",
            "Sky shader injection anchor missing: PSSurface main return.");
        return source;
    }
}

internal static partial class OriginalFrameShaders
{
    internal static byte[] CompileWithSkyEnvironment(
        string entry,
        bool native,
        bool gi,
        bool textureMorph,
        bool subTexture,
        bool characterToon,
        bool characterDirectPalette,
        bool pcfSoftShadow,
        bool clustered)
    {
        string source;
        if (characterDirectPalette)
            source = CharacterDirectPaletteSource(gi, textureMorph, subTexture, characterToon);
        else if (characterToon)
            source = CharacterToonSource(native, gi, textureMorph, subTexture);
        else
        {
            source = SourceWithLine + (native || gi ? "\n" + GiSourceWithLine : "") + (native ? "\n" + NativeSourceWithLine : "");
            if (subTexture) source = OriginalSubTextureShader.Apply(source, true, native, gi);
            else if (textureMorph) source = OriginalTextureMorphShader.Apply(source);
        }
        if (pcfSoftShadow)
            source = OriginalPcfShadowShader.Apply(source);
        if (native && clustered)
            source = OriginalClusteredLightShader.Apply(source);
        source = OriginalSkyEnvironmentShader.Apply(source);
        return D3D12FxcShaderCache.Compile(
            source,
            entry,
            clustered ? "OriginalFrameSkyClustered.hlsl" : "OriginalFrameSky.hlsl",
            "ps_5_1",
            ShaderFlags.EnableStrictness | ShaderFlags.IeeeStrictness);
    }
}
