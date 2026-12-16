// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier5;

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
            outlineWidth: 3.0f,
            outlineColor: new Vector4(0f, 0f, 0f, 1f),
            characterOutlineStyle: new CharacterOutlineStyle(2.5f, new Vector4(0f, 0f, 0f, 1f), true),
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

    private sealed class RawRadialCharacterOutlineStyle(string styleId, string outlineRgba)
        : RenderingStyleDefinitionBase, IModernV2RenderingStyleDefinition
    {
        public override string StyleId => styleId;
        public override LocalizedText DisplayName => LocalizedText.From(styleId);
        public override StyleOutlineDefaults DefaultOutline { get; } = new(Width: 2.5f, Color: new Vector4(0f, 0f, 0f, 1f), Enabled: true);
        public StyleShaderAbiVersion SupportedShaderAbi => StyleShaderAbiVersion.V2;

        public override IReadOnlyList<StyleShaderModule> GetShaderModules() =>
            [new StyleShaderModule("default", null, StyleShaderHookMask.None)];

        public override StyleDrawData? BuildMaterialDrawData(StyleDrawContext context)
            => new("default");

        public IReadOnlyList<StyleV2ShaderModule> GetV2ShaderModules() =>
        [
            new StyleV2ShaderModule(
                "raw-radial-surface",
                """
                MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData)
                {
                    MdaV2SurfaceOutput o = EvaluateBuiltInModernV2Surface(input);
                    float3 geomBias = saturate(abs(input.RawRadialSeed) * 0.05 + abs(input.ModelPosition) * 0.02 + abs(input.ModelNormal) * 0.02);
                    o.ColorLinear = max(o.ColorLinear + geomBias * 0.01, 0.0);
                    return o;
                }
                """,
                StyleV2ShaderAbi.DefaultSurfaceEntryPoint,
                StyleV2SurfaceFeatures.CustomSurfaceEval,
                StyleV2GeometryInputs.RawRadialSeeds
                    | StyleV2GeometryInputs.Uv1
                    | StyleV2GeometryInputs.ModelSpacePosition
                    | StyleV2GeometryInputs.ModelSpaceNormal),
            new StyleV2ShaderModule(
                "raw-radial-surface-outline",
                $$"""
                float3 MdaV2EvaluateOutlineColor(MdaV2OutlineInput input, DrawConstantsData drawData)
                {
                    return float4({{outlineRgba}}).rgb;
                }
                """,
                StyleV2ShaderAbi.DefaultOutlineColorEntryPoint,
                StyleV2SurfaceFeatures.CustomOutlineColor)
        ];

        public StyleV2DrawData? BuildV2MaterialDrawData(StyleDrawContext context, StyleV2SemanticRole semanticRole)
            => new(
                "raw-radial-surface",
                new StyleV2MaterialSurfaceContract(semanticRole));
    }
}
