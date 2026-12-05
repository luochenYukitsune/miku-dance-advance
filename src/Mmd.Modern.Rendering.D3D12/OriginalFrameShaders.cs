using Vortice.D3DCompiler;
namespace Mmd.Modern.Rendering.D3D12;

/// <summary>Independent SM5 implementation of the documented SM3 mathematical contract, with selected state.</summary>
internal static partial class OriginalFrameShaders
{
    internal static readonly string Source = D3D12EmbeddedShaders.ReadRaw("OriginalFrame.hlsl");
    // Kept separate so Off compiles exactly the accepted source and entry points.
    internal static readonly string GiSource = D3D12EmbeddedShaders.ReadRaw("OriginalFrameGi.hlsl");
    internal static string SourceWithLine => D3D12EmbeddedShaders.PrependLineDirective("OriginalFrame.hlsl", Source);
    internal static string GiSourceWithLine => D3D12EmbeddedShaders.PrependLineDirective("OriginalFrameGi.hlsl", GiSource);
    internal static string NativeSourceWithLine => D3D12EmbeddedShaders.ReplaceAnchorWithLineSync(
        D3D12EmbeddedShaders.ReadWithLineDirective("OriginalFrameNative.hlsl"),
        "NATIVE_LIGHT_MODEL",
        D3D12EmbeddedShaders.ReadWithLineDirective("NativeLightModel.hlsl"),
        "Native light model anchor missing.");
    public static byte[] Compile(string entry,bool vertex)=>D3D12FxcShaderCache.Compile(SourceWithLine,entry,"OriginalFrame.hlsl",vertex?"vs_5_1":"ps_5_1",ShaderFlags.EnableStrictness|ShaderFlags.IeeeStrictness);
    internal static byte[] CompileGi(string entry,bool vertex)=>D3D12FxcShaderCache.Compile(SourceWithLine+"\n"+GiSourceWithLine,entry,"OriginalFrameGi.hlsl",vertex?"vs_5_1":"ps_5_1",ShaderFlags.EnableStrictness|ShaderFlags.IeeeStrictness);
    // Native direct lights are a separate variant. Their shadow atlas never changes the
    // primary MMD shadow map or the independently optional GI transport/composition.
    internal static readonly string NativeSource=D3D12EmbeddedShaders.ReadRaw("OriginalFrameNative.hlsl").Replace("NATIVE_LIGHT_MODEL",NativeLightModel.Hlsl,StringComparison.Ordinal);
    internal static byte[] CompileNative(string entry,bool vertex,bool clustered=false)
    {
        string source=SourceWithLine+"\n"+GiSourceWithLine+"\n"+NativeSourceWithLine;
        if(clustered&&!vertex) source=OriginalClusteredLightShader.Apply(source);
        return D3D12FxcShaderCache.Compile(source,entry,clustered?"OriginalFrameNativeClustered.hlsl":"OriginalFrameNative.hlsl",vertex?"vs_5_1":"ps_5_1",ShaderFlags.EnableStrictness|ShaderFlags.IeeeStrictness);
    }
}
