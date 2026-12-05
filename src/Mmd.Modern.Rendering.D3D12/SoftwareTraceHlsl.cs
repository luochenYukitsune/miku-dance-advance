namespace Mmd.Modern.Rendering.D3D12;

internal static class SoftwareTraceHlsl
{
    internal static readonly string Source = D3D12EmbeddedShaders.ReadRaw("RayGiSoftwareTrace.hlsl");
}
