using Vortice.D3DCompiler;

namespace Mmd.Modern.Rendering.D3D12;

internal static class MeshShaders
{
    private static string Source => D3D12EmbeddedShaders.ReadWithLineDirective("Mesh.hlsl");

    public static (byte[] Vertex, byte[] Pixel) Compile() => (
        D3D12FxcShaderCache.Compile(Source, "VSMain", "D3D12Mesh.hlsl", "vs_5_1", ShaderFlags.EnableStrictness | ShaderFlags.IeeeStrictness),
        D3D12FxcShaderCache.Compile(Source, "PSMain", "D3D12Mesh.hlsl", "ps_5_1", ShaderFlags.EnableStrictness | ShaderFlags.IeeeStrictness));
}
