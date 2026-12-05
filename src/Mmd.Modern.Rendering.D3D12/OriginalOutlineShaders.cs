using Vortice.D3DCompiler;

namespace Mmd.Modern.Rendering.D3D12;

/// <summary>Independently authored solid-colour outline transform. No textures, normals, toon or original FX.</summary>
internal static class OriginalOutlineShaders
{
    private static string Source => D3D12EmbeddedShaders.ReadWithLineDirective("OriginalOutline.hlsl");
    public static (byte[] Vertex,byte[] Pixel) Compile()=>(
        D3D12FxcShaderCache.Compile(Source,"VSMain","OriginalOutline.hlsl","vs_5_1",ShaderFlags.EnableStrictness|ShaderFlags.IeeeStrictness),
        D3D12FxcShaderCache.Compile(Source,"PSMain","OriginalOutline.hlsl","ps_5_1",ShaderFlags.EnableStrictness|ShaderFlags.IeeeStrictness));
}
