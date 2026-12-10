using Mmd.Modern.Rendering.D3D12;
using Mmd.Modern.Rendering.D3D12.ModernV2;
using Xunit;

namespace Mmd.Modern.Tests;

public sealed class CharacterDirectLightPaletteShaderTests
{
    [Fact]
    public void ModernV2SurfaceAndMaterialCommonCompileCleanlyViaDxc()
    {
        var dxc = DxcShaderCompiler.GetOrCreateShared();
        var compiled = dxc.CompilePixel(
            ModernV2ShaderLibrary.ReadEmbedded("BasePass.hlsl"),
            "PSMainV2",
            "ps_6_0",
            ModernV2ShaderLibrary.SharedIncludeSource,
            sourceName: "ModernV2/BasePass.hlsl");

        Assert.True(compiled.Dxil.Length > 32);
        Assert.Equal("DXBC"u8.ToArray(), compiled.Dxil[..4]);
        string materialCommon = ModernV2ShaderLibrary.ReadEmbedded("MaterialCommon.hlsli");
        Assert.Contains("MdaV2MorphDiffuseColor", materialCommon, StringComparison.Ordinal);
        Assert.Contains("MdaV2MorphToonColor", materialCommon, StringComparison.Ordinal);
    }
}
