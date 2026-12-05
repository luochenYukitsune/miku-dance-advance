using Vortice.D3DCompiler;

namespace Mmd.Modern.Rendering.D3D12;

internal static partial class OriginalFrameShaders
{
    // Ordinary character materials opt in independently of GI and primary toon style.
    // The accepted no-native source and the four specialised families stay separate.
    internal static byte[] CompileCharacterDirectPalette(string entry, bool gi, bool textureMorph, bool subTexture, bool characterToon, bool clustered = false)
    {
        string source = CharacterDirectPaletteSource(gi, textureMorph, subTexture, characterToon);
        if (clustered) source = OriginalClusteredLightShader.Apply(source);
        return D3D12FxcShaderCache.Compile(source, entry,
            clustered ? "OriginalCharacterDirectPaletteClustered.hlsl" : "OriginalCharacterDirectPalette.hlsl", "ps_5_1", ShaderFlags.EnableStrictness | ShaderFlags.IeeeStrictness);
    }

    internal static string CharacterDirectPaletteSource(bool gi, bool textureMorph, bool subTexture, bool characterToon)
    {
        string source = characterToon ? CharacterToonSource(true, gi, textureMorph, subTexture) : SourceWithLine + "\n" + GiSourceWithLine + "\n" + NativeSourceWithLine;
        if (!characterToon)
        {
            if (subTexture) source = OriginalSubTextureShader.Apply(source, true, true, gi);
            else if (textureMorph) source = OriginalTextureMorphShader.Apply(source);
        }

        static string Replace(string text, string anchor, string replacement)
        {
            if (!text.Contains(anchor, StringComparison.Ordinal))
                throw new InvalidOperationException("Character direct palette shader anchor missing: " + anchor);
            return text.Replace(anchor, replacement, StringComparison.Ordinal);
        }

        // Reuse the actual generated GI diffuse endpoint and primary response, after
        // morph/SubTexture/explicit toon transformations. Native variants already link
        // this function even when GI is off; none of its GI settings enter the budget.
        int function = source.IndexOf("bool GiToonPaletteDelta(", StringComparison.Ordinal);
        int controlStart = function < 0 ? -1 : source.IndexOf("float3 q=", function, StringComparison.Ordinal);
        int endpointStart = controlStart < 0 ? -1 : source.IndexOf("precise float3 diffuseLit=", controlStart, StringComparison.Ordinal);
        int endpointEnd = endpointStart < 0 ? -1 : source.IndexOf("// ReferenceRadiance", endpointStart, StringComparison.Ordinal);
        if (function < 0 || controlStart < 0 || endpointStart < 0 || endpointEnd < 0)
            throw new InvalidOperationException("Character direct palette diffuse endpoint is missing.");
        string endpoint = source[endpointStart..endpointEnd].TrimEnd();
        string control = source[controlStart..endpointStart].Replace("return false;", "return 0;", StringComparison.Ordinal).TrimEnd();
        string helper = D3D12EmbeddedShaders.ReadWithLineDirective("OriginalCharacterDirectPaletteHelper.hlsl");
        helper = D3D12EmbeddedShaders.ReplaceAnchorWithLineSync(helper, "ENDPOINT", endpoint);
        helper = D3D12EmbeddedShaders.ReplaceAnchorWithLineSync(helper, "CONTROL", control);

        if (gi)
        {
            // Split the accepted GI function exactly as the stylized shared-budget
            // path does. AO, authored highlights and additive sphere stay in color;
            // only the new diffuse increments spend the remaining palette together.
            const string signature = "float4 PSSurfaceGi(SurfaceOutput v,uint primitive:SV_PrimitiveID):SV_Target";
            int functionStart = source.IndexOf(signature, StringComparison.Ordinal);
            int brace = functionStart < 0 ? -1 : source.IndexOf('{', functionStart);
            if (brace < 0) throw new InvalidOperationException("Character direct palette GI function is missing.");
            int depth = 1, position = brace + 1;
            for (; position < source.Length && depth > 0; position++)
            {
                if (source[position] == '{') depth++;
                else if (source[position] == '}') depth--;
            }
            if (depth != 0) throw new InvalidOperationException("Character direct palette GI function is incomplete.");
            var (giFile, giLine) = D3D12EmbeddedShaders.GetSourceLocationAt(source, functionStart);
            string giBase = source[functionStart..position];
            giBase = Replace(giBase, signature,
                "float4 CharacterGiSurfaceBase(SurfaceOutput v,uint primitive,out float3 giIncrement,out bool hasGiIncrement)");
            giBase = Replace(giBase, "float4 color=PSSurface(v);",
                "giIncrement=0; hasGiIncrement=false; float4 color=PSSurface(v);");
            giBase = Replace(giBase, "color.rgb+=increment;return color;",
                "giIncrement=increment; hasGiIncrement=true; return color;");
            giBase = Replace(giBase, "color.rgb+=transport.rgb*GiSurfaceStrength;",
                "giIncrement=transport.rgb*GiSurfaceStrength; hasGiIncrement=true;");
            if (giFile is not null)
                giBase = $"#line {giLine} \"{giFile}\"\n{giBase}";
            helper += "\n" + giBase;
            source = D3D12EmbeddedShaders.ReplaceAnchorWithLineSync(
                source,
                "float4 color=PSSurfaceGi(v,primitive); color.rgb=NativeAddSoft(color.rgb,NativeDirect(v)); return color;",
                D3D12EmbeddedShaders.ReadWithLineDirective("OriginalCharacterDirectPaletteGiBody.hlsl"));
        }
        source = D3D12EmbeddedShaders.ReplaceAnchorWithLineSync(
            source,
            "float4 color=PSSurface(v); color.rgb=NativeAddSoft(color.rgb,NativeDirect(v)); return color;",
            D3D12EmbeddedShaders.ReadWithLineDirective("OriginalCharacterDirectPaletteNativeBody.hlsl"));
        return D3D12EmbeddedShaders.InsertBeforeAnchorWithLineSync(source, "float4 PSSurfaceNative(SurfaceOutput v):SV_Target", helper);
    }
}

public sealed partial class D3D12OriginalStyleRenderer
{
    private readonly Dictionary<(string Entry, bool Gi, bool Morph, bool SubTexture, bool Toon, bool Clustered), byte[]> characterDirectPaletteShaders = [];

    private byte[] GetCharacterDirectPaletteShader(string entry, bool gi, bool textureMorph, bool subTexture, bool characterToon, bool clustered = false)
    {
        var key = (entry, gi, textureMorph, subTexture, characterToon, clustered);
        if (characterDirectPaletteShaders.TryGetValue(key, out var found)) return found;
        var compiled = OriginalFrameShaders.CompileCharacterDirectPalette(entry, gi, textureMorph, subTexture, characterToon, clustered);
        runtime.ShaderCompilations++;
        characterDirectPaletteShaders.Add(key, compiled);
        return compiled;
    }
}
