using Vortice.D3DCompiler;

namespace Mmd.Modern.Rendering.D3D12;

internal static partial class OriginalFrameShaders
{
    /// <summary>Modern hull fragment coverage samples diffuse/sphere alpha directly without re-running
    /// full surface lighting (PSSurface). SubTexture toon alpha and Transp overrides remain supported.</summary>
    internal static string AssembleCharacterOutlineSource(bool subTexture)
        => (subTexture ? "#define MDA_SUB_TEXTURE 1\n" : "")
            + (subTexture ? OriginalSubTextureShader.Apply(SourceWithLine, true) : OriginalTextureMorphShader.Apply(SourceWithLine))
            + "\n"
            + D3D12EmbeddedShaders.ReadWithLineDirective("ModernCharacterOutline.hlsl");

    internal static (byte[] Vertex, byte[] Pixel) CompileCharacterOutline(bool subTexture)
    {
        string source = AssembleCharacterOutlineSource(subTexture);
        return (
            D3D12FxcShaderCache.Compile(source, "VSCharacterOutline", "ModernCharacterOutline.hlsl", "vs_5_1",
                ShaderFlags.EnableStrictness | ShaderFlags.IeeeStrictness),
            D3D12FxcShaderCache.Compile(source, "PSCharacterOutline", "ModernCharacterOutline.hlsl", "ps_5_1",
                ShaderFlags.EnableStrictness | ShaderFlags.IeeeStrictness));
    }
}
