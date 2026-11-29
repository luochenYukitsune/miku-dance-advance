namespace Mmd.Modern.Rendering.D3D12;

using Vortice.D3DCompiler;

/// <summary>
/// Opt-in sky irradiance sampling helper injected into baseline "mmd" frame shaders ONLY when
/// an active <see cref="D3D12SkyEnvironmentDescriptor"/> is enabled. Default OFF leaves the
/// accepted baseline HLSL source completely untouched.
/// </summary>
internal static class OriginalSkyEnvironmentShader
{
    internal const string Space4BindingsHlsl = """
        cbuffer MdaSkyConstants : register(b0, space4) {
            float4 MdaSkyTintIntensity; // rgb=ambientTint, w=intensity
            float4 MdaSkyFlags;         // x=rotationRadians, y=isEnvironmentMaterial, z=canSampleDiffuse, w=reserved
        };
        TextureCube<float4> MdaSkyIrradianceCube : register(t0, space4);
        TextureCube<float4> MdaSkyRadianceCube : register(t1, space4);
        SamplerState MdaSkySampler : register(s0, space4);
        float3 MdaSampleSkyDiffuse(float3 worldNormal) {
            if (MdaSkyFlags.z <= 0.5) return float3(0, 0, 0);
            float s = sin(MdaSkyFlags.x), c = cos(MdaSkyFlags.x);
            float3 n = normalize(worldNormal);
            float3 d = float3(n.x * c - n.z * s, n.y, n.x * s + n.z * c);
            return max(MdaSkyIrradianceCube.SampleLevel(MdaSkySampler, d, 0).rgb, 0) * MdaSkyTintIntensity.rgb * MdaSkyTintIntensity.w;
        }
        float3 MdaApplySceneSkyDiffuse(float3 baseColor, float3 worldNormal) {
            if (MdaSkyFlags.y <= 0.5) return float3(0, 0, 0);
            return baseColor * MdaSampleSkyDiffuse(worldNormal);
        }
        """;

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

        source = source.Replace(shadowSamplerAnchor, shadowSamplerAnchor + "\n" + Space4BindingsHlsl, StringComparison.Ordinal);
        source = source.Replace(earlyReturnAnchor,
            "if(uv.x<0||uv.x>1||uv.y<0||uv.y>1) { clip(alpha-Options.x); return float4(baseColor+highlight+MdaApplySceneSkyDiffuse(baseColor,n),alpha); }",
            StringComparison.Ordinal);
        source = source.Replace(mainReturnAnchor,
            "color += MdaApplySceneSkyDiffuse(baseColor, n);\n            " + mainReturnAnchor,
            StringComparison.Ordinal);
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
            source = Source + (native || gi ? GiSource : "") + (native ? NativeSource : "");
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
