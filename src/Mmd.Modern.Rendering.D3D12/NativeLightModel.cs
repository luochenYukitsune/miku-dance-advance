namespace Mmd.Modern.Rendering.D3D12;

/// <summary>The one native-light distance/cone model shared by direct light (every surface family) and
/// secondary GI. It mirrors <see cref="Mmd.Modern.Core.SceneLightFalloff"/>: intensity arrives already
/// aim-normalized from the CPU, so the shader only applies the unnormalized range window.</summary>
internal static class NativeLightModel
{
    internal static readonly string Hlsl = D3D12EmbeddedShaders.ReadRaw("NativeLightModel.hlsl");
}
