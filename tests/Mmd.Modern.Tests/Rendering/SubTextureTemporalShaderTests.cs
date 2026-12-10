using Mmd.Modern.Rendering.D3D12;
using Mmd.Modern.Rendering.D3D12.ModernV2;
using Xunit;

namespace Mmd.Modern.Tests;

public sealed class SubTextureTemporalShaderTests
{
    [Theory]
    [InlineData("BasePass.hlsl", "VSMainV2", "vs_6_0")]
    [InlineData("BasePass.hlsl", "PSMainV2", "ps_6_0")]
    [InlineData("OutlinePass.hlsl", "VSOutline", "vs_6_0")]
    [InlineData("OutlinePass.hlsl", "PSOutline", "ps_6_0")]
    [InlineData("PostExtractReactive.hlsl", "PSExtractReactive", "ps_6_0")]
    public void ModernV2TemporalVelocityAndReactiveShadersCompileCleanly(string fileName, string entry, string profile)
    {
        var dxc = DxcShaderCompiler.GetOrCreateShared();
        string source = ModernV2ShaderLibrary.ReadEmbedded(fileName);
        var compiled = profile.StartsWith("vs_", StringComparison.Ordinal)
            ? dxc.CompileVertex(source, entry, profile, ModernV2ShaderLibrary.SharedIncludeSource, sourceName: $"ModernV2/{fileName}")
            : dxc.CompilePixel(source, entry, profile, ModernV2ShaderLibrary.SharedIncludeSource, sourceName: $"ModernV2/{fileName}");
        Assert.NotEmpty(compiled.Dxil);

        if (fileName == "BasePass.hlsl")
        {
            Assert.Contains("ComputeVelocityPixels", source, StringComparison.Ordinal);
            Assert.Contains("EncodeSemanticMask", source, StringComparison.Ordinal);
        }
    }
}
