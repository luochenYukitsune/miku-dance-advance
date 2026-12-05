using Vortice.D3DCompiler;

namespace Mmd.Modern.Rendering.D3D12;

internal static partial class OriginalFrameShaders
{
    /// <summary>Modern hull fragment coverage uses the same surface alpha implementation,
    /// including the raw sphere alpha, UV1 technique, shadow-dependent toon alpha and Transp.
    /// Only the final line RGB is replaced. The accepted original source and entry points stay intact.</summary>
    internal static (byte[] Vertex, byte[] Pixel) CompileCharacterOutline(bool subTexture)
    {
        string source = (subTexture ? "#define MDA_SUB_TEXTURE 1\n" : "")
            + (subTexture ? OriginalSubTextureShader.Apply(SourceWithLine, true) : OriginalTextureMorphShader.Apply(SourceWithLine))
            + "\n"
            + D3D12EmbeddedShaders.ReadWithLineDirective("ModernCharacterOutline.hlsl");
        return (
            D3D12FxcShaderCache.Compile(source, "VSCharacterOutline", "ModernCharacterOutline.hlsl", "vs_5_1",
                ShaderFlags.EnableStrictness | ShaderFlags.IeeeStrictness),
            D3D12FxcShaderCache.Compile(source, "PSCharacterOutline", "ModernCharacterOutline.hlsl", "ps_5_1",
                ShaderFlags.EnableStrictness | ShaderFlags.IeeeStrictness));
    }
}
