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

namespace Mda.Plugins.E2E.Tests.Tier1;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F06")]
[Collection(E2EGpuCollection.Name)]
public sealed class T1_F06_PostProcessStackTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class SimplePostEffect(
        string effectId,
        PostProcessHookPoint hookPoint,
        bool needsDepth,
        IReadOnlyList<PostProcessSubPassDefinition> passes,
        Func<PostProcessBuildContext, PostProcessRenderData>? buildData = null,
        IReadOnlyList<StyleParameterDescriptor>? parameters = null) : IPostProcessEffectDefinition
    {
        public string EffectId => effectId;
        public LocalizedText DisplayName => LocalizedText.From(effectId);
        public LocalizedText? Description => null;
        public string? Author => "E2E";
        public Version Version { get; } = new(1, 0, 0);
        public PostProcessHookPoint HookPoint => hookPoint;
        public bool NeedsSceneDepth => needsDepth;
        public IReadOnlyList<StyleParameterDescriptor> Parameters => parameters ?? [];

        public IReadOnlyList<PostProcessSubPassDefinition> GetSubPasses() => passes;

        public PostProcessRenderData BuildRenderData(PostProcessBuildContext context)
            => buildData?.Invoke(context) ?? new PostProcessRenderData(
                passes.Select(p => new PostProcessSubPassDrawData(p.SubPassId)).ToArray());
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_F06_01_FinalOutputOnePassEffectTransformsViewportPixels()
    {
        const int width = 128, height = 96;
        var scene = D3D12GpuHarness.CreateSphereScene();
        var frame = D3D12GpuHarness.CreateOfflineFrame(width, height, scene);

        var invertEffect = new SimplePostEffect(
            "e2e.pp.invert",
            PostProcessHookPoint.FinalOutput,
            needsDepth: false,
            passes:
            [
                new PostProcessSubPassDefinition(
                    "invert",
                    """
                    float4 PSMain(MdaPostProcessVSOut v) : SV_Target
                    {
                        float4 c = MdaSampleSceneColor(v.Uv);
                        return float4(1.0 - c.rgb, c.a);
                    }
                    """)
            ]);

        byte[] cleanPixels;
        await using (var clean = D3D12GpuHarness.CreateHardwareRenderer(width, height))
        {
            using var lease = await clean.CaptureAsync(frame, Token);
            cleanPixels = lease.Pixels.ToArray();
        }

        byte[] postPixels = await RenderWithPostProcessAsync(
            width,
            height,
            frame,
            [invertEffect],
            [new PostProcessEntrySnapshot("e2e.pp.invert", Enabled: true)]);

        D3D12GpuHarness.AssertPixelsDiffer(cleanPixels, postPixels, minMeanAbsDiff: 20.0);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_F06_02_BeforePostProcessReadsSceneDepthSrvDistinguishingNearAndFarRegions()
    {
        const int width = 128, height = 96;
        var scene = D3D12GpuHarness.CreateSphereScene();
        var frame = D3D12GpuHarness.CreateOfflineFrame(width, height, scene);

        var depthViz = new SimplePostEffect(
            "e2e.pp.depth-viz",
            PostProcessHookPoint.BeforePostProcess,
            needsDepth: true,
            passes:
            [
                new PostProcessSubPassDefinition(
                    "depth",
                    """
                    float4 PSMain(MdaPostProcessVSOut v) : SV_Target
                    {
                        float d = MdaSampleSceneDepth(v.Uv);
                        return float4(d, d, d, 1.0);
                    }
                    """)
            ]);

        byte[] depthPixels = await RenderWithPostProcessAsync(
            width,
            height,
            frame,
            [depthViz],
            [new PostProcessEntrySnapshot("e2e.pp.depth-viz", Enabled: true)]);

        int centerIdx = ((height / 2) * width + (width / 2)) * 4;
        int cornerIdx = 0;
        Assert.NotEqual(depthPixels[centerIdx], depthPixels[cornerIdx]);
        Assert.True(depthPixels[centerIdx] < depthPixels[cornerIdx]);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_F06_03_BeforeBloomVsAfterToneCurveProduceDistinctHaloOutputs()
    {
        const int width = 128, height = 96;
        var scene = D3D12GpuHarness.CreateSphereScene(
            diffuse: new Vector4(4.0f, 3.5f, 3.0f, 1f),
            options: new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false, BackgroundColor: new Vector4(0f, 0f, 0f, 1f)));

        const string clampHlsl = """
            float4 PSMain(MdaPostProcessVSOut v) : SV_Target
            {
                float4 c = MdaSampleSceneColor(v.Uv);
                return float4(min(c.rgb, 0.4), c.a);
            }
            """;

        var beforeBloom = new SimplePostEffect(
            "e2e.pp.before-bloom",
            PostProcessHookPoint.BeforeBloom,
            needsDepth: false,
            passes: [new PostProcessSubPassDefinition("clamp", clampHlsl)]);

        var afterToneCurve = new SimplePostEffect(
            "e2e.pp.after-tone",
            PostProcessHookPoint.AfterToneCurve,
            needsDepth: false,
            passes: [new PostProcessSubPassDefinition("clamp", clampHlsl)]);

        var bloom = new D3D12BloomOptions(Enabled: true, Threshold: 0.6f, Intensity: 1.8f);
        var beforeStack = D3D12PostProcessPluginAdapter.BuildStack(
            scene, width, height, width, height, 0f, 0u,
            new D3D12ViewPostProcessCatalog([beforeBloom]),
            [new PostProcessEntrySnapshot("e2e.pp.before-bloom", Enabled: true)]);
        var afterStack = D3D12PostProcessPluginAdapter.BuildStack(
            scene, width, height, width, height, 0f, 0u,
            new D3D12ViewPostProcessCatalog([afterToneCurve]),
            [new PostProcessEntrySnapshot("e2e.pp.after-tone", Enabled: true)]);

        using var session = new D3D12FrameSession();
        Assert.False(session.IsWarp);
        var beforePixels = session.Capture(scene, width, height, bloom: bloom, postProcess: beforeStack).Rgba;
        var afterPixels = session.Capture(scene, width, height, bloom: bloom, postProcess: afterStack).Rgba;

        D3D12GpuHarness.AssertPixelsDiffer(beforePixels, afterPixels, minMeanAbsDiff: 0.5);

        long beforeOuterSum = 0;
        long afterOuterSum = 0;
        int outerCount = 0;
        int haloLitPixels = 0;
        for (int i = 0; i < beforePixels.Length; i += 4)
        {
            int beforeSum = beforePixels[i] + beforePixels[i + 1] + beforePixels[i + 2];
            int afterSum = afterPixels[i] + afterPixels[i + 1] + afterPixels[i + 2];
            if (beforeSum <= 15)
            {
                beforeOuterSum += beforeSum;
                afterOuterSum += afterSum;
                outerCount++;
                if (afterSum > beforeSum + 5)
                    haloLitPixels++;
            }
        }
        Assert.True(outerCount > 100, $"Expected > 100 dark outer pixels outside emitter core, actual {outerCount}.");
        double beforeOuterMean = beforeOuterSum / (3.0 * outerCount);
        double afterOuterMean = afterOuterSum / (3.0 * outerCount);
        Assert.True(afterOuterMean > beforeOuterMean + 0.5,
            $"Expected AfterToneCurve halo outer mean ({afterOuterMean:F2}) > BeforeBloom ({beforeOuterMean:F2}).");
        Assert.True(haloLitPixels >= 10, $"Expected >= 10 bloom halo pixels brighter in AfterToneCurve than BeforeBloom, actual {haloLitPixels}.");
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_F06_04_ThreeSerialSubPassesAccumulateRgbChannelsViaSpace2Abi()
    {
        const int width = 64, height = 64;
        var scene = D3D12GpuHarness.CreateSphereScene();
        var frame = D3D12GpuHarness.CreateOfflineFrame(width, height, scene);

        var threePass = new SimplePostEffect(
            "e2e.pp.three-pass",
            PostProcessHookPoint.FinalOutput,
            needsDepth: false,
            passes:
            [
                new PostProcessSubPassDefinition("p1", "float4 PSMain(MdaPostProcessVSOut v) : SV_Target { return float4(0.5, 0.0, 0.0, 1.0); }"),
                new PostProcessSubPassDefinition("p2", """
                    float4 PSMain(MdaPostProcessVSOut v) : SV_Target
                    {
                        float4 c = MdaSamplePrevPassColor(v.Uv);
                        return float4(c.r, 0.5, c.b, 1.0);
                    }
                    """),
                new PostProcessSubPassDefinition("p3", """
                    float4 PSMain(MdaPostProcessVSOut v) : SV_Target
                    {
                        float4 c = MdaSamplePrevPassColor(v.Uv);
                        return float4(c.r, c.g, 0.5, 1.0);
                    }
                    """)
            ]);

        byte[] pixels = await RenderWithPostProcessAsync(
            width,
            height,
            frame,
            [threePass],
            [new PostProcessEntrySnapshot("e2e.pp.three-pass", Enabled: true)]);

        Assert.InRange(pixels[0], 110, 145);
        Assert.InRange(pixels[1], 110, 145);
        Assert.InRange(pixels[2], 110, 145);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_F06_05_StackOrderingAndEnableToggleChangeOutputDeterministically()
    {
        const int width = 64, height = 64;
        var scene = D3D12GpuHarness.CreateSphereScene();
        var frame = D3D12GpuHarness.CreateOfflineFrame(width, height, scene);

        var clampEffect = new SimplePostEffect(
            "e2e.pp.clamp",
            PostProcessHookPoint.FinalOutput,
            false,
            [new("p", "float4 PSMain(MdaPostProcessVSOut v) : SV_Target { return float4(min(MdaSampleSceneColor(v.Uv).rgb, 0.2), 1.0); }")]);

        var scaleBiasEffect = new SimplePostEffect(
            "e2e.pp.bias",
            PostProcessHookPoint.FinalOutput,
            false,
            [new("p", "float4 PSMain(MdaPostProcessVSOut v) : SV_Target { return float4(saturate(MdaSampleSceneColor(v.Uv).rgb + 0.4), 1.0); }")]);

        byte[] orderAB = await RenderWithPostProcessAsync(
            width, height, frame, [clampEffect, scaleBiasEffect],
            [new("e2e.pp.clamp", true), new("e2e.pp.bias", true)]);

        byte[] orderBA = await RenderWithPostProcessAsync(
            width, height, frame, [clampEffect, scaleBiasEffect],
            [new("e2e.pp.bias", true), new("e2e.pp.clamp", true)]);

        byte[] onlyB = await RenderWithPostProcessAsync(
            width, height, frame, [clampEffect, scaleBiasEffect],
            [new("e2e.pp.clamp", false), new("e2e.pp.bias", true)]);

        D3D12GpuHarness.AssertPixelsDiffer(orderAB, orderBA, minMeanAbsDiff: 5.0);
        D3D12GpuHarness.AssertPixelsDiffer(orderAB, onlyB, minMeanAbsDiff: 2.0);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_F06_06_DeclarativeParameterUpdateModulatesPostProcessOutputIntensity()
    {
        const int width = 64, height = 64;
        var scene = D3D12GpuHarness.CreateSphereScene();
        var frame = D3D12GpuHarness.CreateOfflineFrame(width, height, scene);

        var gainEffect = new SimplePostEffect(
            "e2e.pp.gain",
            PostProcessHookPoint.FinalOutput,
            false,
            [
                new("p", """
                    cbuffer GainCb : register(b0, space2)
                    {
                        float Intensity;
                    };
                    float4 PSMain(MdaPostProcessVSOut v) : SV_Target
                    {
                        return float4(Intensity, Intensity, Intensity, 1.0);
                    }
                    """)
            ],
            buildData: ctx =>
            {
                var cb = new StyleConstantBufferBuilder();
                double intensity = ctx.Parameters?.NumberValues?.GetValueOrDefault("intensity", 0.5) ?? 0.5;
                cb.WriteFloat((float)intensity);
                return new PostProcessRenderData([new PostProcessSubPassDrawData("p", cb.ToArray())]);
            },
            parameters: [new StyleParameterDescriptor("intensity", LocalizedText.From("Intensity"), StyleParameterKind.Float, DefaultNumber: 0.5, MinNumber: 0.0, MaxNumber: 1.0)]);

        byte[] lowPixels = await RenderWithPostProcessAsync(
            width, height, frame, [gainEffect],
            [new("e2e.pp.gain", true, new StyleMaterialBindingData("e2e.pp.gain", "default", NumberValues: new Dictionary<string, double> { ["intensity"] = 0.2 }))]);

        byte[] highPixels = await RenderWithPostProcessAsync(
            width, height, frame, [gainEffect],
            [new("e2e.pp.gain", true, new StyleMaterialBindingData("e2e.pp.gain", "default", NumberValues: new Dictionary<string, double> { ["intensity"] = 0.9 }))]);

        Assert.True(highPixels[0] > lowPixels[0] + 100);
    }

    private async Task<byte[]> RenderWithPostProcessAsync(
        int width,
        int height,
        OfflineFrame frame,
        IReadOnlyList<IPostProcessEffectDefinition> effects,
        IReadOnlyList<PostProcessEntrySnapshot> stack)
    {
        var catalog = new D3D12ViewPostProcessCatalog(effects);
        await using var renderer = D3D12GpuHarness.CreateHardwareRenderer(
            width,
            height,
            postProcessCatalog: catalog,
            postProcessStack: stack);
        using var lease = await renderer.CaptureAsync(frame, Token);
        return lease.Pixels.ToArray();
    }
}
