// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Xunit;
using SceneSnapshot = Yukiori.Core.SceneSnapshot;

namespace Mda.Integration.Tests;

[Collection(RayGiTimingEnvironmentCollection.Name)]
public sealed class PluginPostProcessD3D12Tests
{
    [Fact, Trait("Category", "Gpu")]
    public void BypassAndEmptyOrDisabledStack_ProducesBitExactOutputAndZeroDrawCalls()
    {
        using var session = new D3D12FrameSession();
        var frame = QuadFrame();
        var baseline = session.Capture(frame, 64, 64);
        var warm = session.Capture(frame, 64, 64);
        Assert.Equal(baseline.Rgba, warm.Rgba);

        var disabledEffect = new D3D12PostProcessEffectDescriptor(
            "disabled-fx",
            D3D12PostProcessHookPoint.FinalOutput,
            Enabled: false,
            NeedsSceneDepth: false,
            SubPasses: [new D3D12PostProcessSubPassDescriptor("p0", "float4 PSMain(MdaPostProcessVSOut v) : SV_Target { return float4(1, 0, 0, 1); }")]);
        var missingEffect = new D3D12PostProcessEffectDescriptor(
            "missing-fx",
            D3D12PostProcessHookPoint.BeforeBloom,
            Enabled: true,
            NeedsSceneDepth: false,
            SubPasses: [],
            IsMissing: true);

        foreach (var stack in new D3D12PostProcessStackDescriptor?[]
        {
            null,
            D3D12PostProcessStackDescriptor.Empty,
            new D3D12PostProcessStackDescriptor([disabledEffect, missingEffect]),
        })
        {
            var result = session.Capture(frame, 64, 64, postProcess: stack);
            Assert.Equal(baseline.Rgba, result.Rgba);
            Assert.Equal(baseline.DrawCalls, result.DrawCalls);
            Assert.Equal(0, session.Statistics!.PluginPostProcessDrawCalls);
            Assert.DoesNotContain(session.LastRecordings, r => r.Channel.StartsWith("postprocess:", StringComparison.Ordinal));
        }
    }

    [Fact, Trait("Category", "Gpu")]
    public void AllFourHookPoints_ExecuteInOrderAtExpectedResolutionsWithSpace2()
    {
        static D3D12PostProcessEffectDescriptor MakeMarkerEffect(
            string id,
            D3D12PostProcessHookPoint hook,
            float rScale,
            float gAdd)
        {
            byte[] cb = new byte[16];
            BitConverter.TryWriteBytes(cb.AsSpan(0, 4), rScale);
            BitConverter.TryWriteBytes(cb.AsSpan(4, 4), gAdd);
            string hlsl = """
                cbuffer Params : register(b0, space2) {
                    float4 ScaleAdd;
                };
                float4 PSMain(MdaPostProcessVSOut v) : SV_Target {
                    float4 col = MdaSampleSceneColor(v.Uv);
                    return float4(saturate(col.r * ScaleAdd.x), saturate(col.g + ScaleAdd.y), col.b, col.a);
                }
                """;
            return new(id, hook, true, false, [new D3D12PostProcessSubPassDescriptor("pass0", hlsl, ConstantBufferData: cb)]);
        }

        var stack = new D3D12PostProcessStackDescriptor(
        [
            MakeMarkerEffect("fx-before-pp", D3D12PostProcessHookPoint.BeforePostProcess, 1f, 0.1f),
            MakeMarkerEffect("fx-before-bloom", D3D12PostProcessHookPoint.BeforeBloom, 1f, 0.1f),
            MakeMarkerEffect("fx-after-tc", D3D12PostProcessHookPoint.AfterToneCurve, 1f, 0.2f),
            MakeMarkerEffect("fx-final", D3D12PostProcessHookPoint.FinalOutput, 0.5f, 0.2f),
        ]);

        using var session = new D3D12FrameSession();
        var source = QuadFrame();
        var scaledFrame = new OriginalFrameScene(source.Surface, options: source.Options! with { RenderScale = 0.5f });

        var baseline = session.Capture(scaledFrame, 64, 64);
        var actual = session.Capture(scaledFrame, 64, 64, postProcess: stack);

        Assert.Equal(4, session.Statistics!.PluginPostProcessDrawCalls);
        Assert.Equal(baseline.DrawCalls + 4, actual.DrawCalls);

        var ppTargets = session.LastTargets.Where(t => t.Name.StartsWith("$pp-", StringComparison.Ordinal)).ToArray();
        Assert.Contains(ppTargets, t => t.Width == 32 && t.Height == 32); // BeforePostProcess at render res
        Assert.Contains(ppTargets, t => t.Width == 64 && t.Height == 64); // Display-res hooks

        string[] order = session.LastRecordings
            .Where(r => r.Channel.StartsWith("postprocess:", StringComparison.Ordinal))
            .Select(r => r.Channel)
            .ToArray();
        Assert.Equal(
        [
            "postprocess:before-postprocess:fx-before-pp:pass0",
            "postprocess:before-bloom:fx-before-bloom:pass0",
            "postprocess:after-tone-curve:fx-after-tc:pass0",
            "postprocess:final-output:fx-final:pass0",
        ], order);

        // Background green channel goes from 24/255 (~0.094) + 4*0.2 = ~0.89 (~228/255).
        int corner = 0;
        Assert.InRange(actual.Rgba[corner + 1], 215, 240);
    }

    [Fact, Trait("Category", "Gpu")]
    public void BeforePostProcessNeedsSceneDepth_SamplesDepthOn1xAndMsaa4x_AndRejectsWriteDepthFalse()
    {
        const string depthVisualizeHlsl = """
            float4 PSMain(MdaPostProcessVSOut v) : SV_Target {
                float d = MdaSampleSceneDepth(v.Uv);
                return float4(d, d, d, 1.0);
            }
            """;
        var depthFx = new D3D12PostProcessEffectDescriptor(
            "depth-viz",
            D3D12PostProcessHookPoint.BeforePostProcess,
            Enabled: true,
            NeedsSceneDepth: true,
            SubPasses: [new("d0", depthVisualizeHlsl)]);
        var stack = new D3D12PostProcessStackDescriptor([depthFx]);

        using var session = new D3D12FrameSession();
        var q = QuadFrame();
        var frame1x = new OriginalFrameScene(q.Surface, options: q.Options! with { ModernV2 = new(ToneMapping: ModernV2ToneMappingMode.None) });
        var noDepthFrame = new OriginalFrameScene(frame1x.Surface, options: frame1x.Options! with { WriteDepth = false });
        Assert.Throws<NotSupportedException>(() => session.Capture(noDepthFrame, 64, 64, postProcess: stack));

        var res1x = session.Capture(frame1x, 64, 64, postProcess: stack);
        int bgPixel = 0;
        int fgPixel = (32 * 64 + 32) * 4;
        Assert.Equal(255, res1x.Rgba[bgPixel]); // far depth = 1.0
        Assert.True(res1x.Rgba[fgPixel] < 245, $"Expected foreground depth < 245, got {res1x.Rgba[fgPixel]}");

        var msaaFrame = new OriginalFrameScene(frame1x.Surface, options: frame1x.Options! with { Antialiasing = FrameAntialiasing.Msaa4X });
        var resMsaa = session.Capture(msaaFrame, 64, 64, postProcess: stack);
        Assert.Equal(255, resMsaa.Rgba[bgPixel]);
        Assert.True(resMsaa.Rgba[fgPixel] < 245, $"Expected MSAA foreground depth < 245, got {resMsaa.Rgba[fgPixel]}");
    }

    [Fact, Trait("Category", "Gpu")]
    public void MultiSubPassAndStraightAlpha_PreservesAlphaAndChainsPrevPassColor()
    {
        const string p0 = "float4 PSMain(MdaPostProcessVSOut v) : SV_Target { float4 c = MdaSampleSceneColor(v.Uv); return float4(0.1, c.g, c.b, c.a); }";
        const string p1 = "float4 PSMain(MdaPostProcessVSOut v) : SV_Target { float4 p = MdaSamplePrevPassColor(v.Uv); return float4(p.r + 0.2, p.g, p.b, p.a); }";
        const string p2 = "float4 PSMain(MdaPostProcessVSOut v) : SV_Target { float4 p = MdaSamplePrevPassColor(v.Uv); return float4(p.r + 0.2, p.g, p.b, p.a); }";
        const string p3 = "float4 PSMain(MdaPostProcessVSOut v) : SV_Target { float4 p = MdaSamplePrevPassColor(v.Uv); return float4(p.r + 0.2, p.g, p.b, p.a); }";

        var fx = new D3D12PostProcessEffectDescriptor(
            "four-pass",
            D3D12PostProcessHookPoint.FinalOutput,
            Enabled: true,
            NeedsSceneDepth: false,
            SubPasses: [new("s0", p0), new("s1", p1), new("s2", p2), new("s3", p3)]);
        var stack = new D3D12PostProcessStackDescriptor([fx]);

        using var session = new D3D12FrameSession();
        var frame = QuadFrame();
        var straightFrame = new OriginalFrameScene(frame.Surface, options: frame.Options! with
        {
            AlphaOutput = FrameAlphaOutput.Straight,
            BackgroundColor = new(0, 0, 0, 0),
        });

        var result = session.Capture(straightFrame, 64, 64, postProcess: stack);
        Assert.Equal(4, session.Statistics!.PluginPostProcessDrawCalls);
        // Corner background alpha stays 0, center quad alpha stays 255, red accumulates 0.1+0.6=0.7 (~178)
        Assert.Equal(0, result.Rgba[3]);
        int center = (32 * 64 + 32) * 4;
        Assert.Equal(255, result.Rgba[center + 3]);
        Assert.InRange(result.Rgba[center + 0], 172, 185);
    }

    [Fact]
    public void PostProcessPluginAdapter_TranslatesContractDefinitionsAndSkipsMissingSafely()
    {
        var def = new StubPostProcessDef("stub-fx", PostProcessHookPoint.AfterToneCurve, needsSceneDepth: false);
        var catalog = new D3D12ViewPostProcessCatalog([def]);
        var frame = QuadFrame();

        PostProcessEntrySnapshot[] entries =
        [
            new("missing-fx", Enabled: true),
            new("stub-fx", Enabled: false),
            new("stub-fx", Enabled: true),
        ];

        var stack = D3D12PostProcessPluginAdapter.BuildStack(frame, 64, 64, 64, 64, 1.5f, 3u, catalog, entries);
        Assert.NotNull(stack);
        Assert.Equal(1.5f, stack!.TimeSeconds);
        Assert.Equal(3u, stack.FrameIndex);
        Assert.Single(stack.Effects);
        Assert.Equal("stub-fx", stack.Effects[0].EffectId);
        Assert.Equal(D3D12PostProcessHookPoint.AfterToneCurve, stack.Effects[0].HookPoint);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task PostProcessPluginAdapter_PropagatesMdaTimingAndViewRendererUpdateRebuildsStackAsync()
    {
        const string timingHlsl = """
            float4 PSMain(MdaPostProcessVSOut v) : SV_Target {
                return float4(saturate(MdaTiming.x), saturate(MdaTiming.y * 0.25), 0.0, 1.0);
            }
            """;
        const string blueHlsl = """
            float4 PSMain(MdaPostProcessVSOut v) : SV_Target {
                return float4(0.0, 0.0, 1.0, 1.0);
            }
            """;

        var timingDef = new CustomHlslPostProcessDef("timing-fx", PostProcessHookPoint.FinalOutput, timingHlsl);
        var blueDef = new CustomHlslPostProcessDef("blue-fx", PostProcessHookPoint.FinalOutput, blueHlsl);
        var catalog1 = new D3D12ViewPostProcessCatalog([timingDef]);
        var catalog2 = new D3D12ViewPostProcessCatalog([blueDef]);

        var frame = QuadFrame();
        var plan = new OfflineFramePlan(64, 64, new(2), 0, 30);
        var ct = TestContext.Current.CancellationToken;

        await using var baselineRenderer = new D3D12ViewRenderer(new ViewRenderRequest(64, 64));
        using var baselineImg = await baselineRenderer.CaptureAsync(new OfflineFrame(plan.GetSample(1), 64, 64, frame, null, null, null), ct);

        await using var renderer = new D3D12ViewRenderer(
            new ViewRenderRequest(64, 64),
            postProcessCatalog: catalog1,
            postProcessStack: [new PostProcessEntrySnapshot("timing-fx", Enabled: true)]);

        int center = (32 * 64 + 32) * 4;

        // Sample 1: PresentationTime = 0.5s -> MdaTiming.x = 0.5 (~128), FrameIndex = 1 -> MdaTiming.y * 0.25 = 0.25 (~64)
        using var img1 = await renderer.CaptureAsync(new OfflineFrame(plan.GetSample(1), 64, 64, frame, null, null, null), ct);
        Assert.InRange(img1.Pixels.Span[center + 0], 120, 136);
        Assert.InRange(img1.Pixels.Span[center + 1], 58, 70);
        Assert.Equal(0, img1.Pixels.Span[center + 2]);

        // Sample 2: PresentationTime = 1.0s -> MdaTiming.x = 1.0 (255), FrameIndex = 2 -> MdaTiming.y * 0.25 = 0.5 (~128)
        using var img2 = await renderer.CaptureAsync(new OfflineFrame(plan.GetSample(2), 64, 64, frame, null, null, null), ct);
        Assert.InRange(img2.Pixels.Span[center + 0], 250, 255);
        Assert.InRange(img2.Pixels.Span[center + 1], 120, 136);
        Assert.Equal(0, img2.Pixels.Span[center + 2]);

        // Disable via UpdatePostProcessStackAsync -> matches baseline bit-for-bit
        await renderer.UpdatePostProcessStackAsync([new PostProcessEntrySnapshot("timing-fx", Enabled: false)], ct);
        using var imgDisabled = await renderer.CaptureAsync(new OfflineFrame(plan.GetSample(1), 64, 64, frame, null, null, null), ct);
        Assert.Equal(baselineImg.Pixels.ToArray(), imgDisabled.Pixels.ToArray());

        // Swap catalog + stack via UpdatePostProcessStackAsync -> blue output
        await renderer.UpdatePostProcessStackAsync([new PostProcessEntrySnapshot("blue-fx", Enabled: true)], catalog2, ct);
        using var imgBlue = await renderer.CaptureAsync(new OfflineFrame(plan.GetSample(1), 64, 64, frame, null, null, null), ct);
        Assert.Equal(0, imgBlue.Pixels.Span[center + 0]);
        Assert.Equal(0, imgBlue.Pixels.Span[center + 1]);
        Assert.Equal(255, imgBlue.Pixels.Span[center + 2]);
    }

    private sealed class CustomHlslPostProcessDef(string id, PostProcessHookPoint hook, string hlsl) : IPostProcessEffectDefinition
    {
        public string EffectId => id;
        public LocalizedText DisplayName => new(id);
        public LocalizedText? Description => null;
        public string? Author => null;
        public Version Version => new(1, 0, 0);
        public PostProcessHookPoint HookPoint => hook;
        public bool NeedsSceneDepth => false;
        public IReadOnlyList<StyleParameterDescriptor> Parameters => [];
        public IReadOnlyList<PostProcessSubPassDefinition> GetSubPasses()
            => [new("main", hlsl)];
        public PostProcessRenderData BuildRenderData(PostProcessBuildContext context)
            => new([new("main")]);
    }

    private sealed class StubPostProcessDef(string id, PostProcessHookPoint hook, bool needsSceneDepth) : IPostProcessEffectDefinition
    {
        public string EffectId => id;
        public LocalizedText DisplayName => new("Stub");
        public LocalizedText? Description => null;
        public string? Author => null;
        public Version Version => new(1, 0, 0);
        public PostProcessHookPoint HookPoint => hook;
        public bool NeedsSceneDepth => needsSceneDepth;
        public IReadOnlyList<StyleParameterDescriptor> Parameters => [];
        public IReadOnlyList<PostProcessSubPassDefinition> GetSubPasses()
            => [new("main", "float4 PSMain(MdaPostProcessVSOut v) : SV_Target { return MdaSampleSceneColor(v.Uv); }")];
        public PostProcessRenderData BuildRenderData(PostProcessBuildContext context)
            => new([new("main")]);
    }

    private static OriginalFrameScene QuadFrame()
    {
        SceneVertex[] vertices =
        [
            new(new(-0.8f, -0.8f, 0), -Vector3.UnitZ, new(0, 1)),
            new(new(0.8f, -0.8f, 0), -Vector3.UnitZ, new(1, 1)),
            new(new(0.8f, 0.8f, 0), -Vector3.UnitZ, new(1, 0)),
            new(new(-0.8f, 0.8f, 0), -Vector3.UnitZ, new(0, 0)),
        ];
        byte[] white = [255, 255, 255, 255];
        var scene = new SceneSnapshot(
            vertices,
            [0, 2, 1, 0, 3, 2],
            [new("q", 0, 6, Vector4.One, Vector3.Zero, Vector3.Zero, 1, 0)],
            [new("w", 1, 1, white)],
            camera: new(new(0, 0, -5), Vector3.Zero, Vector3.UnitY, 3, 0.1f, 30),
            lightDirection: -Vector3.UnitZ);
        return new(
            new(scene, [new(Vector3.One, DoubleSided: true)], new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.PointClamp)),
            options: new(OriginalAlphaBlendMode.Normal, true, false));
    }
}
