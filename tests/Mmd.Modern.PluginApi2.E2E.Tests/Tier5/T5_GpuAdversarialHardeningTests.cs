using System.Numerics;
using Mmd.Modern.Application;
using Mmd.Modern.Core;
using Mmd.Modern.PluginApi2.E2E.Tests.Harness;
using Mmd.Modern.Plugins.Contracts;
using Mmd.Modern.Rendering.D3D12;
using Mmd.Modern.ViewOutput;
using Mmd.Modern.ViewOutput.D3D12;
using Xunit;

namespace Mmd.Modern.PluginApi2.E2E.Tests.Tier5;

[Trait("Tier", "Tier5")]
[Trait("Category", "Gpu")]
[Collection(E2EGpuCollection.Name)]
public sealed class T5_GpuAdversarialHardeningTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact, Trait("Category", "Gpu")]
    public async Task T5_09_CharacterOutlineWithRawRadialSeedsAndOutlineHooksCompilesAndRenders()
    {
        const int width = 128, height = 96;
        var baseScene = WithGeometryStreams(D3D12GpuHarness.CreateSphereScene(
            options: new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, true),
            includeOutline: false));
        var outlineScene = WithGeometryStreams(D3D12GpuHarness.CreateSphereScene(
            options: new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, true),
            includeOutline: true,
            outlineWidth: 0.25f,
            outlineColor: new Vector4(0f, 0f, 0f, 1f),
            characterOutlineStyle: new CharacterOutlineStyle(0.18f, new Vector4(0f, 0f, 0f, 1f), true),
            outlineWidthScale: 2f));

        var greenOutlineStyle = new RawRadialCharacterOutlineStyle(
            "e2e.t509.rawradial-green",
            "0.05, 0.95, 0.15, 1.0");
        var redOutlineStyle = new RawRadialCharacterOutlineStyle(
            "e2e.t509.rawradial-red",
            "0.95, 0.10, 0.15, 1.0");

        byte[] unoutlinedPixels = await RenderWithSingleStyleAsync(width, height, baseScene, greenOutlineStyle);
        byte[] greenOutlinedPixels = await RenderWithSingleStyleAsync(width, height, outlineScene, greenOutlineStyle);
        byte[] redOutlinedPixels = await RenderWithSingleStyleAsync(width, height, outlineScene, redOutlineStyle);

        D3D12GpuHarness.AssertPixelsDiffer(unoutlinedPixels, greenOutlinedPixels, minMeanAbsDiff: 1.0);
        D3D12GpuHarness.AssertPixelsDiffer(greenOutlinedPixels, redOutlinedPixels, minMeanAbsDiff: 1.0);

        int unoutlinedGreenCount = CountDominantGreenPixels(unoutlinedPixels);
        int greenOutlineCount = CountDominantGreenPixels(greenOutlinedPixels);
        int redOutlineGreenCount = CountDominantGreenPixels(redOutlinedPixels);
        int redOutlineRedCount = CountDominantRedPixels(redOutlinedPixels);

        Assert.Equal(0, unoutlinedGreenCount);
        Assert.Equal(0, redOutlineGreenCount);
        Assert.True(greenOutlineCount >= 20, $"Expected bright green outline pixels >= 20, actual {greenOutlineCount}.");
        Assert.True(redOutlineRedCount >= 20, $"Expected bright red outline pixels >= 20, actual {redOutlineRedCount}.");
    }

    private static OriginalFrameScene WithGeometryStreams(OriginalFrameScene scene)
    {
        var baseSnap = scene.Surface.Snapshot;
        var extraUvs = new SceneAdditionalUvVertex[baseSnap.VertexCount];
        var seeds = new Vector3[baseSnap.VertexCount];
        for (int i = 0; i < baseSnap.VertexCount; i++)
        {
            var v = baseSnap.Vertices[i];
            extraUvs[i] = new SceneAdditionalUvVertex(new Vector4(v.Uv.X, v.Uv.Y, 0f, 0f), Vector4.Zero, Vector4.Zero, Vector4.Zero);
            seeds[i] = v.Normal;
        }
        var enriched = baseSnap
            .WithAdditionalUvs(new SceneAdditionalUvs(1, extraUvs))
            .WithRawRadialSeeds(new SceneRawRadialSeeds(seeds));
        var surface = new OriginalStyleScene(enriched, scene.Surface.Materials, scene.Surface.Profile);
        return new OriginalFrameScene(
            surface,
            scene.Outline,
            scene.OutlineOptions,
            scene.Options,
            scene.Materials.ToArray(),
            scene.Lighting,
            scene.EditorOverlay);
    }

    private static int CountDominantGreenPixels(ReadOnlySpan<byte> pixels)
    {
        int count = 0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i + 3] > 0 && pixels[i + 1] > pixels[i] + 40 && pixels[i + 1] > pixels[i + 2] + 40 && pixels[i + 1] >= 120)
                count++;
        }
        return count;
    }

    private static int CountDominantRedPixels(ReadOnlySpan<byte> pixels)
    {
        int count = 0;
        for (int i = 0; i < pixels.Length; i += 4)
        {
            if (pixels[i + 3] > 0 && pixels[i] > pixels[i + 1] + 40 && pixels[i] > pixels[i + 2] + 40 && pixels[i] >= 120)
                count++;
        }
        return count;
    }

    private static async Task<byte[]> RenderWithSingleStyleAsync(
        int width,
        int height,
        OriginalFrameScene scene,
        IRenderingStyleDefinition style)
    {
        var catalog = new D3D12ViewStyleCatalog([style]);
        var frame = D3D12GpuHarness.CreateOfflineFrame(width, height, scene, styleId: style.StyleId);
        await using var renderer = D3D12GpuHarness.CreateHardwareRenderer(
            width,
            height,
            styleCatalog: catalog);
        using var lease = await renderer.CaptureAsync(frame, Token);
        return lease.Pixels.ToArray();
    }

    private sealed class RawRadialCharacterOutlineStyle(string styleId, string outlineRgba) : RenderingStyleDefinitionBase
    {
        public override string StyleId => styleId;
        public override LocalizedText DisplayName => LocalizedText.From(styleId);
        public override StyleOutlineDefaults DefaultOutline { get; } = new(Width: 0.2f, Color: new Vector4(0f, 0f, 0f, 1f), Enabled: true);

        public override StyleDrawData? BuildMaterialDrawData(StyleDrawContext context)
            => new("raw-radial-outline");

        public override IReadOnlyList<StyleShaderModule> GetShaderModules() =>
        [
            new StyleShaderModule(
                "raw-radial-outline",
                $$"""
                #ifdef MDA_STYLE_TARGET_OUTLINE_VS
                void MdaStyleOutlineVertex(MdaOutlineVertexInput ov, inout float3 position)
                {
                    position += ov.Normal * 0.25;
                }
                #endif
                #ifdef MDA_STYLE_TARGET_OUTLINE_PS
                float4 MdaStyleOutlineColor(SurfaceOutput v, float4 outlineColor)
                {
                    return float4({{outlineRgba}});
                }
                #endif
                #ifdef MDA_STYLE_TARGET_PS
                float4 MdaStyleFinalEntryPost(SurfaceOutput v, uint primId, bool isFront, float4 color)
                {
                    float3 geomBias = saturate(abs(v.RawSeed) * 0.05 + abs(v.ModelPosition) * 0.02 + abs(v.ModelNormal) * 0.02);
                    return float4(saturate(color.rgb + geomBias * 0.01), color.a);
                }
                #endif
                """,
                StyleShaderHookMask.HasStyleShaderCode
                    | StyleShaderHookMask.AllowStylizedShadingWrapper
                    | StyleShaderHookMask.FinalEntryPost
                    | StyleShaderHookMask.OutlineVertex
                    | StyleShaderHookMask.OutlineColor,
                StyleGeometryRequirements.RawRadialSeeds
                    | StyleGeometryRequirements.SubTextureUv
                    | StyleGeometryRequirements.ModelSpacePosition
                    | StyleGeometryRequirements.ModelSpaceNormal)
        ];
    }
}
