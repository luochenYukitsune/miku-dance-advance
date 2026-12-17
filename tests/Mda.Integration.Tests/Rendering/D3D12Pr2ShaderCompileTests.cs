// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Yukiori.Rendering.D3D12.ModernV2;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Xunit;

namespace Mda.Integration.Tests;

/// <summary>Non-GPU CPU validation & HLSL compilation checks for all PR2 passes and variants.</summary>
public sealed class D3D12Pr2ShaderCompileTests
{
    [Fact]
    public void AllPr2PassShadersCompileCleanlyWithFxc()
    {
        var requests = new List<D3D12FxcShaderRequest>();
        requests.AddRange(D3D12FxaaPass.GetPrewarmRequests(alphaCoverage: false));
        requests.AddRange(D3D12FxaaPass.GetPrewarmRequests(alphaCoverage: true));
        requests.AddRange(D3D12NativeTaaPass.GetPrewarmRequests());
        requests.AddRange(D3D12RcasPass.GetPrewarmRequests());

        Assert.True(requests.Count >= 8);
        foreach (var req in requests)
        {
            byte[] bytecode = D3D12FxcShaderCache.Compile(req.Source, req.EntryPoint, req.SourceName, req.Profile, req.Flags,
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.NotEmpty(bytecode);
        }
    }

    [Fact]
    public async Task ModernV2CorePrewarmCompilesAllV2PostAndGeometryShadersViaDxc()
    {
        var compiler = DxcShaderCompiler.GetOrCreateShared();
        var requests = ModernV2ShaderLibrary.GetCorePrewarmRequests();
        Assert.True(requests.Count >= 27, $"Expected at least 27 V2 core prewarm requests, got {requests.Count}.");
        await compiler.PrewarmAsync(requests, maxParallelism: 2, cancellationToken: TestContext.Current.CancellationToken);
        foreach (var req in requests)
        {
            var include = req.IncludeSource ?? ModernV2ShaderLibrary.SharedIncludeSource;
            var result = req.Profile.StartsWith("vs_", StringComparison.Ordinal)
                ? compiler.CompileVertex(req.Source, req.EntryPoint, req.Profile, include, req.Defines, req.SourceName)
                : compiler.CompilePixel(req.Source, req.EntryPoint, req.Profile, include, req.Defines, req.SourceName);
            Assert.NotEmpty(result.Dxil);
        }
    }

    [Fact]
    public void PcfShadowAndReceiverPlaneBiasCompileAcrossV2CoreAndPluginShaders()
    {
        string shadowSampling = ModernV2ShaderLibrary.ReadEmbedded("ShadowSampling.hlsli");
        Assert.Contains("MdaV2ComputeReceiverPlaneDepthGradient", shadowSampling, StringComparison.Ordinal);
        Assert.Contains("MdaV2SampleShadowVogel16", shadowSampling, StringComparison.Ordinal);
        Assert.Contains("float maxRpdb = (max(filterTexels * 2.5, 3.5) * max(texelWorldSize, 1e-4)) / safeRange;", shadowSampling, StringComparison.Ordinal);
        Assert.Contains("clamp(dot(receiverDepthGrad, uvOff), -maxRpdb, maxRpdb)", shadowSampling, StringComparison.Ordinal);

        foreach (string styleId in new[] { T8cTestHelpers.EndfieldStyleId, T8cTestHelpers.WutheringStyleId, T8cTestHelpers.StarRailStyleId })
        {
            var v2 = (Yukiori.Plugins.Contracts.IModernV2RenderingStyleDefinition)TestStylePlugins.GetStyle(styleId);
            foreach (var module in v2.GetV2ShaderModules())
            {
                if (!string.Equals(module.EntryPoint, Yukiori.Plugins.Contracts.StyleV2ShaderAbi.DefaultSurfaceEntryPoint, StringComparison.Ordinal))
                    continue;
                byte[] dxil = T8cTestHelpers.CompilePluginV2Surface(styleId, module.ModuleId);
                Assert.NotEmpty(dxil);
            }
        }
        Assert.NotEmpty(T8cTestHelpers.CompileCoreV2Vertex(withExtras: true));
        Assert.NotEmpty(T8cTestHelpers.CompileCoreV2Pixel(withExtras: true));
    }

    [Fact]
    public void SharpeningOptionsValidateBounds()
    {
        Assert.False(D3D12SharpeningOptions.Off.IsActive);
        D3D12SharpeningOptions.Off.Validate();
        new D3D12SharpeningOptions(true, 0f).Validate();
        new D3D12SharpeningOptions(true, 0.2f).Validate();
        new D3D12SharpeningOptions(true, 2f).Validate();
        Assert.Throws<ArgumentOutOfRangeException>(() => new D3D12SharpeningOptions(true, -0.01f).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new D3D12SharpeningOptions(true, 2.01f).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new D3D12SharpeningOptions(true, float.NaN).Validate());
    }

    [Fact]
    public void ViewShaderPrewarmIncludesPr2PassesWhenConfigured()
    {
        var fxaaSpec = D3D12ViewShaderPrewarm.BuildFromViewRequest(new ViewQualityOptions(Antialiasing: FrameAntialiasing.Fxaa)
        {
            Sharpening = new(true, 0.3f),
            ScreenSpaceAo = new(true, 0.5f, 1.5f, 8),
        });
        Assert.True(fxaaSpec.IncludeFxaa);
        Assert.False(fxaaSpec.IncludeNativeTaa);
        Assert.True(fxaaSpec.IncludeStandaloneRcas);
        Assert.True(fxaaSpec.IncludeModernV2Core);

        var taaSpec = D3D12ViewShaderPrewarm.BuildFromViewRequest(new ViewQualityOptions(Antialiasing: FrameAntialiasing.Taa));
        Assert.True(taaSpec.IncludeModernV2Core);
        Assert.False(taaSpec.IncludeFxaa);
        Assert.False(taaSpec.IncludeStandaloneRcas);

        // Inherited scene options (FXAA, straight-alpha, active SSAO) are honored when view overrides are null.
        var inheritedScene = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false,
            Antialiasing: FrameAntialiasing.Fxaa, AlphaOutput: FrameAlphaOutput.Straight)
        {
            ScreenSpaceAo = new(Enabled: true, Strength: 0.4f),
        };
        var inheritedSpec = D3D12ViewShaderPrewarm.BuildFromViewRequest(new ViewQualityOptions(), sceneOptions: inheritedScene);
        Assert.True(inheritedSpec.IncludeFxaa);
        Assert.True(inheritedSpec.IncludeFxaaAlphaCoverage);
        Assert.True(inheritedSpec.IncludeModernV2Core);
    }
}
