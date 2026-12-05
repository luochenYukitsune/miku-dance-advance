using Vortice.D3DCompiler;

namespace Mmd.Modern.Rendering.D3D12;

/// <summary>Independently authored SM5.1 character surface slice from the documented mathematical contract.</summary>
internal static partial class OriginalStyleShaders
{
    internal static readonly string Source = D3D12EmbeddedShaders.ReadRaw("OriginalStyle.hlsl");
    private static string SourceWithLine => D3D12EmbeddedShaders.PrependLineDirective("OriginalStyle.hlsl", Source);
    public static (byte[] Vertex,byte[] Pixel) Compile()=>(
        D3D12FxcShaderCache.Compile(SourceWithLine,"VSMain","OriginalSurface.hlsl","vs_5_1",ShaderFlags.EnableStrictness|ShaderFlags.IeeeStrictness),
        D3D12FxcShaderCache.Compile(SourceWithLine,"PSMain","OriginalSurface.hlsl","ps_5_1",ShaderFlags.EnableStrictness|ShaderFlags.IeeeStrictness));
}
