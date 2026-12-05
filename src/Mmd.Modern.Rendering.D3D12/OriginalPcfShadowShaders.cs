using System.Text.RegularExpressions;
using Vortice.D3DCompiler;

namespace Mmd.Modern.Rendering.D3D12;

/// <summary>Opt-in PCF soft primary self-shadow shader transform.
/// Keeps OriginalFrameShaders.Source / GiSource / NativeSource byte-for-byte identical when Point/Linear is active.</summary>
internal static partial class OriginalPcfShadowShader
{
    private static string Helper => D3D12EmbeddedShaders.ReadWithLineDirective("OriginalPcfShadow.hlsl");

    [GeneratedRegex(
        @"precise float delta=max\(q\.z-ShadowMap\.Sample\(ShadowSampler,uv\),0\);\s*"
        + @"precise float weighted=delta\*\(ShadowOptions\.y>0\?8000:1500\);\s*"
        + @"if\(ShadowOptions\.y>0\) weighted=weighted\*uv\.y;\s*"
        + @"precise float visibility=1-saturate\(weighted-\.3\);",
        RegexOptions.CultureInvariant)]
    private static partial Regex LegacyVisibilityPattern();

    private const string PcfVisibilityLine = "precise float visibility=PrimaryShadowVisibilityPcf(uv,q.z,v.Position.xy);";

    internal static string Apply(string source)
    {
        string normalized = source.ReplaceLineEndings("\n");
        var matches = LegacyVisibilityPattern().Matches(normalized);
        if (matches.Count == 0)
            throw new InvalidOperationException("PCF shadow shader anchor missing.");
        for (int i = matches.Count - 1; i >= 0; i--)
        {
            var match = matches[i];
            normalized = D3D12EmbeddedShaders.ReplaceSpanWithLineSync(normalized, match.Index, match.Length, PcfVisibilityLine);
        }
        return D3D12EmbeddedShaders.InsertBeforeAnchorWithLineSync(
            normalized,
            "struct Input",
            Helper,
            "PCF shadow shader input declaration is missing.");
    }
}

internal static partial class OriginalFrameShaders
{
    internal static byte[] CompilePcfShadow(string entry, bool native, bool gi, bool textureMorph, bool subTexture,
        bool characterToon, bool characterDirectPalette, bool clustered = false)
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
        source = OriginalPcfShadowShader.Apply(source);
        if (native && clustered)
            source = OriginalClusteredLightShader.Apply(source);
        return D3D12FxcShaderCache.Compile(
            source,
            entry,
            clustered ? "OriginalFramePcfShadowClustered.hlsl" : "OriginalFramePcfShadow.hlsl",
            "ps_5_1",
            ShaderFlags.EnableStrictness | ShaderFlags.IeeeStrictness);
    }
}

public sealed partial class D3D12OriginalStyleRenderer
{
    private readonly Dictionary<(string Entry, bool Native, bool Gi, bool Morph, bool SubTexture, bool CharacterToon, bool CharacterDirectPalette, bool Clustered), byte[]> pcfShadowFrameShaders = [];

    private byte[] GetPcfShadowFrameShader(string entry, bool native, bool gi, bool textureMorph, bool subTexture,
        bool characterToon, bool characterDirectPalette, bool clustered = false)
    {
        var key = (entry, native, gi, textureMorph, subTexture, characterToon, characterDirectPalette, clustered);
        if (pcfShadowFrameShaders.TryGetValue(key, out var found)) return found;
        var compiled = OriginalFrameShaders.CompilePcfShadow(entry, native, gi, textureMorph, subTexture, characterToon, characterDirectPalette, clustered);
        runtime.ShaderCompilations++;
        pcfShadowFrameShaders.Add(key, compiled);
        return compiled;
    }
}
