// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;
using Yukiori.Core;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier2;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F06")]
public sealed class T2_F06_PostProcessNegativeTests
{
    private sealed class BadPassCountEffect(int passCount) : IPostProcessEffectDefinition
    {
        public string EffectId => $"e2e.pp.count-{passCount}";
        public LocalizedText DisplayName => LocalizedText.From(EffectId);
        public LocalizedText? Description => null;
        public string? Author => null;
        public Version Version { get; } = new(1, 0, 0);
        public PostProcessHookPoint HookPoint => PostProcessHookPoint.FinalOutput;
        public bool NeedsSceneDepth => false;
        public IReadOnlyList<StyleParameterDescriptor> Parameters => [];
        public IReadOnlyList<PostProcessSubPassDefinition> GetSubPasses()
            => Enumerable.Range(0, passCount).Select(i => new PostProcessSubPassDefinition($"p{i}", "float4 PSMain(MdaPostProcessVSOut v) : SV_Target { return 1; }")).ToArray();
        public PostProcessRenderData BuildRenderData(PostProcessBuildContext context) => new([]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public void T2_F06_01_ZeroOrFiveSubPassesViolatingOneToFourLimitIsRejected(int count)
    {
        var scene = D3D12GpuHarness.CreateSphereScene();
        var effect = new BadPassCountEffect(count);
        var catalog = new D3D12ViewPostProcessCatalog([effect]);

        Assert.Throws<ArgumentOutOfRangeException>(() => D3D12PostProcessPluginAdapter.BuildStack(
            scene, 64, 64, 64, 64, 0f, 0u,
            catalog,
            [new PostProcessEntrySnapshot(effect.EffectId, Enabled: true)]));

        var subPasses = Enumerable.Range(0, count)
            .Select(i => new D3D12PostProcessSubPassDescriptor($"p{i}", "float4 PSMain(MdaPostProcessVSOut v) : SV_Target { return 1; }"))
            .ToArray();
        Assert.Throws<ArgumentOutOfRangeException>(() => new D3D12PostProcessEffectDescriptor(
            effect.EffectId,
            D3D12PostProcessHookPoint.FinalOutput,
            Enabled: true,
            NeedsSceneDepth: false,
            SubPasses: subPasses).Validate());
    }

    [Fact]
    public void T2_F06_05_SubPassExceedingSpace2QuotaIsRejectedBeforePipelineCreation()
    {
        var oversizeCb = new D3D12PostProcessSubPassDescriptor(
            "p0",
            "float4 PSMain(MdaPostProcessVSOut v) : SV_Target { return 1; }",
            ConstantBufferData: new byte[StyleResourceLimits.MaxConstantBufferBytes + 1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => oversizeCb.Validate());

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            D3D12StylePluginAdapter.ToD3D12TextureBinding(new StyleTextureBinding(StyleResourceLimits.MaxTextureSlots, 0)));
    }
}

[Trait("Tier", "Tier2")]
[Trait("Feature", "F06")]
[Collection(E2EGpuCollection.Name)]
public sealed class T2_F06_PostProcessGpuNegativeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private sealed class CallbackPostEffect(
        string id,
        PostProcessHookPoint hook,
        bool needsDepth,
        string hlsl,
        Func<PostProcessBuildContext, PostProcessRenderData>? onBuild = null) : IPostProcessEffectDefinition
    {
        public string EffectId => id;
        public LocalizedText DisplayName => LocalizedText.From(id);
        public LocalizedText? Description => null;
        public string? Author => null;
        public Version Version { get; } = new(1, 0, 0);
        public PostProcessHookPoint HookPoint => hook;
        public bool NeedsSceneDepth => needsDepth;
        public IReadOnlyList<StyleParameterDescriptor> Parameters => [];
        public IReadOnlyList<PostProcessSubPassDefinition> GetSubPasses() => [new("p0", hlsl)];
        public PostProcessRenderData BuildRenderData(PostProcessBuildContext context)
            => onBuild?.Invoke(context) ?? new PostProcessRenderData([new PostProcessSubPassDrawData("p0")]);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T2_F06_02_UndeclaredDepthOrBrokenHlslInPostProcessFailsSafelyWithoutDeviceRemoval()
    {
        const int width = 64, height = 64;
        var scene = D3D12GpuHarness.CreateSphereScene(
            options: new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false)
            {
                ModernV2 = new ModernV2Options(ToneMapping: ModernV2ToneMappingMode.None)
            });
        var frame = D3D12GpuHarness.CreateOfflineFrame(width, height, scene);

        var undeclaredDepth = new CallbackPostEffect(
            "e2e.pp.undeclared-depth",
            PostProcessHookPoint.BeforePostProcess,
            needsDepth: false,
            "float4 PSMain(MdaPostProcessVSOut v) : SV_Target { float d = MdaSampleSceneDepth(v.Uv); return float4(d, d, d, 1.0); }");

        var broken = new CallbackPostEffect(
            "e2e.pp.broken",
            PostProcessHookPoint.AfterToneCurve,
            needsDepth: false,
            "NOT VALID HLSL AT ALL");

        var catalog = new D3D12ViewPostProcessCatalog([undeclaredDepth, broken]);
        await using var renderer = D3D12GpuHarness.CreateHardwareRenderer(
            width,
            height,
            postProcessCatalog: catalog,
            postProcessStack: [new PostProcessEntrySnapshot("e2e.pp.undeclared-depth", Enabled: true)]);

        // When NeedsSceneDepth is false, MdaSceneDepth is bound to dummy 1.0 everywhere (no depth leak).
        using (var depthStubLease = await renderer.CaptureAsync(frame, Token))
        {
            int centerIdx = ((height / 2) * width + (width / 2)) * 4;
            Assert.Equal(255, depthStubLease.Pixels.Span[centerIdx]);
            Assert.Equal(255, depthStubLease.Pixels.Span[0]);
        }

        // Broken HLSL fails compilation cleanly without DXGI_ERROR_DEVICE_REMOVED.
        await renderer.UpdatePostProcessStackAsync([new PostProcessEntrySnapshot("e2e.pp.broken", Enabled: true)], Token);
        await Assert.ThrowsAnyAsync<Exception>(() => renderer.CaptureAsync(frame, Token).AsTask());

        await renderer.UpdatePostProcessStackAsync([], Token);
        using var recoveredLease = await renderer.CaptureAsync(frame, Token);
        Assert.Equal(width * height * 4, recoveredLease.Pixels.Length);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T2_F06_03_EmptyDisabledAndUnknownPostProcessStackMatchesBaselineBitForBit()
    {
        const int width = 64, height = 64;
        var scene = D3D12GpuHarness.CreateSphereScene();
        var frame = D3D12GpuHarness.CreateOfflineFrame(width, height, scene);

        byte[] clean;
        await using (var baseline = D3D12GpuHarness.CreateHardwareRenderer(width, height))
        {
            using var lease = await baseline.CaptureAsync(frame, Token);
            clean = lease.Pixels.ToArray();
        }

        var disabledEffect = new CallbackPostEffect("e2e.pp.off", PostProcessHookPoint.FinalOutput, false, "float4 PSMain(MdaPostProcessVSOut v) : SV_Target { return float4(1,0,0,1); }");
        var catalog = new D3D12ViewPostProcessCatalog([disabledEffect]);

        await using var withDisabled = D3D12GpuHarness.CreateHardwareRenderer(
            width,
            height,
            postProcessCatalog: catalog,
            postProcessStack:
            [
                new PostProcessEntrySnapshot("e2e.pp.off", Enabled: false),
                new PostProcessEntrySnapshot("unknown.missing.fx", Enabled: true, IsPluginMissing: true),
                new PostProcessEntrySnapshot("unknown.missing.fx", Enabled: true)
            ]);

        using var lease2 = await withDisabled.CaptureAsync(frame, Token);
        D3D12GpuHarness.AssertPixelsMatch(clean, lease2.Pixels.Span, maxChannelTolerance: 0);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T2_F06_04_ThrowingPostProcessBuildCallbackSurfacesCleanlyAndRecoversWithoutDeviceCrash()
    {
        const int width = 64, height = 64;
        var scene = D3D12GpuHarness.CreateSphereScene();
        var plan = new OfflineFramePlan(width, height, new(30), 0, 3);

        var throwing = new CallbackPostEffect(
            "e2e.pp.throw",
            PostProcessHookPoint.FinalOutput,
            false,
            "float4 PSMain(MdaPostProcessVSOut v) : SV_Target { return float4(0,1,0,1); }",
            _ => throw new InvalidOperationException("Simulated plugin draw callback failure"));

        var catalog = new D3D12ViewPostProcessCatalog([throwing]);
        await using var renderer = D3D12GpuHarness.CreateHardwareRenderer(
            width,
            height,
            postProcessCatalog: catalog,
            postProcessStack: [new PostProcessEntrySnapshot("e2e.pp.throw", Enabled: true)]);

        for (int i = 0; i < 3; i++)
        {
            var frame = new OfflineFrame(plan.GetSample(i), width, height, scene, null, null, null);
            await Assert.ThrowsAsync<InvalidOperationException>(() => renderer.CaptureAsync(frame, Token).AsTask());
        }

        // Disabling the faulting effect allows subsequent frames to render cleanly on the same D3D12 device.
        await renderer.UpdatePostProcessStackAsync([new PostProcessEntrySnapshot("e2e.pp.throw", Enabled: false)], Token);
        using var recovered = await renderer.CaptureAsync(new OfflineFrame(plan.GetSample(0), width, height, scene, null, null, null), Token);
        Assert.Equal(width * height * 4, recovered.Pixels.Length);
    }
}
