// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Reflection;
using System.Runtime.CompilerServices;
using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class D3D12FrameRendererOptionsTests
{
    [Fact]
    public void DefaultOptionsAreAllNullAndSingleton()
    {
        var first = D3D12FrameRenderOptions.Default;
        var second = D3D12FrameRenderOptions.Default;

        Assert.Same(first, second);
        Assert.Equal(new D3D12FrameRenderOptions(), first);
        Assert.Null(first.RayGiOptions);
        Assert.Null(first.SpatialUpscaling);
        Assert.Null(first.TemporalUpscaling);
        Assert.Null(first.SurfaceStyles);
        Assert.Null(first.Diffusion);
        Assert.Null(first.CaptureMemory);
        Assert.Null(first.Sharpening);
        Assert.Null(first.DepthRim);
        Assert.Null(first.Bloom);
        Assert.Null(first.ToneCurve);
        Assert.Null(first.PostProcess);
        Assert.Null(first.SkyEnvironment);
    }

    [Fact]
    public void OptionsSupportInitOnlyImmutabilityAndValueEquality()
    {
        var properties = typeof(D3D12FrameRenderOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance);
        Assert.Equal(12, properties.Length);
        foreach (var property in properties)
        {
            Assert.NotNull(property.SetMethod);
            Assert.Contains(typeof(IsExternalInit), property.SetMethod!.ReturnParameter.GetRequiredCustomModifiers());
        }

        var rayGi = new RayGiOptions(LightingMode.HardwareRayTracing);
        var spatial = D3D12SpatialUpscalingOptions.Off;
        var temporal = D3D12TemporalUpscalingOptions.Off;
        var styles = new D3D12SurfaceStyleMap(["mmd"]);
        var diffusion = new D3D12DiffusionOptions(Enabled: true);
        var captureMemory = new D3D12CaptureMemoryOptions(D3D12CaptureMemoryMode.Auto);
        var sharpening = new D3D12SharpeningOptions(Enabled: true);
        var depthRim = new D3D12DepthRimOptions(Enabled: true);
        var bloom = new D3D12BloomOptions(Enabled: true);
        var toneCurve = new D3D12ToneCurveOptions(Enabled: true);
        var postProcess = D3D12PostProcessStackDescriptor.Empty;
        var sky = new D3D12SkyEnvironmentDescriptor();

        var a = new D3D12FrameRenderOptions
        {
            RayGiOptions = rayGi,
            SpatialUpscaling = spatial,
            TemporalUpscaling = temporal,
            SurfaceStyles = styles,
            Diffusion = diffusion,
            CaptureMemory = captureMemory,
            Sharpening = sharpening,
            DepthRim = depthRim,
            Bloom = bloom,
            ToneCurve = toneCurve,
            PostProcess = postProcess,
            SkyEnvironment = sky,
        };
        var b = a with { };
        var c = a with { Bloom = D3D12BloomOptions.Off };

        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
        Assert.Same(styles, a.SurfaceStyles);
        Assert.Same(postProcess, a.PostProcess);
        Assert.Equal(rayGi, a.RayGiOptions);
        Assert.Equal(captureMemory, a.CaptureMemory);
        Assert.Equal(sky, a.SkyEnvironment);
    }

    [Fact]
    public void RendererConsolidatedSignaturesAndPipelineStagesArePreserved()
    {
        var rendererType = typeof(D3D12FrameRenderer);

        var renderMethods = rendererType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Where(m => m.Name == nameof(D3D12FrameRenderer.Render))
            .ToArray();
        Assert.Single(renderMethods);
        var renderParams = renderMethods[0].GetParameters();
        Assert.Equal(4, renderParams.Length);
        Assert.Equal(typeof(D3D12FrameRenderOptions), renderParams[3].ParameterType);
        Assert.True(renderParams[3].HasDefaultValue);
        Assert.Null(renderParams[3].DefaultValue);

        var renderInto = rendererType.GetMethod("RenderInto", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(renderInto);
        var renderIntoParams = renderInto!.GetParameters();
        Assert.Equal(5, renderIntoParams.Length);
        Assert.Equal(typeof(D3D12FrameRenderOptions), renderIntoParams[4].ParameterType);
        Assert.True(renderIntoParams[4].HasDefaultValue);
        Assert.Null(renderIntoParams[4].DefaultValue);

        var recordGpu = rendererType.GetMethod("RecordGpu", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(recordGpu);
        var recordGpuParams = recordGpu!.GetParameters();
        Assert.Equal(5, recordGpuParams.Length);
        Assert.Equal(typeof(D3D12FrameRenderOptions), recordGpuParams[3].ParameterType);
        Assert.True(recordGpuParams[3].HasDefaultValue);
        Assert.Null(recordGpuParams[3].DefaultValue);
        Assert.True(recordGpuParams[4].HasDefaultValue);
        Assert.Null(recordGpuParams[4].DefaultValue);

        var renderCore = rendererType.GetMethod("RenderCore", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(renderCore);
        var renderCoreParams = renderCore!.GetParameters();
        Assert.Equal(7, renderCoreParams.Length);
        Assert.Equal(typeof(D3D12FrameRenderOptions), renderCoreParams[5].ParameterType);

        string[] expectedStages =
        [
            "ValidateAndResolveRequest",
            "PrepareMemoryAndTemporalState",
            "AllocateFrameResourcesAndBindInputs",
            "RecordSceneAndSamplingPasses",
            "RecordPostProcessAndOverlayPasses",
            "SubmitAndFinalizeFrame",
        ];
        foreach (string stage in expectedStages)
            Assert.NotNull(rendererType.GetMethod(stage, BindingFlags.NonPublic | BindingFlags.Instance));

        Assert.NotNull(rendererType.GetField("cache", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.NotNull(rendererType.GetMethod("TryGetModernV2Renderer", BindingFlags.NonPublic | BindingFlags.Instance));
        Assert.NotNull(rendererType.GetMethod("ComputeMipmapTextures", BindingFlags.NonPublic | BindingFlags.Static));
        Assert.NotNull(rendererType.GetNestedType("MipmapTextureCache", BindingFlags.NonPublic));
        Assert.NotNull(rendererType.GetNestedType("PostEffectTargetRecorder", BindingFlags.NonPublic));
    }

    [Fact]
    public void FrameSessionPreservesLegacyBoundarySignatures()
    {
        var sessionType = typeof(D3D12FrameSession);
        var allMethods = sessionType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);

        foreach (string name in new[] { "Render", "Capture", "CaptureInto", "RenderForPresent" })
        {
            var matches = allMethods.Where(m => m.Name == name).ToArray();
            Assert.Single(matches);
            var paramTypes = matches[0].GetParameters().Select(p => p.ParameterType).ToArray();
            Assert.Contains(typeof(RayGiOptions), paramTypes);
            Assert.Contains(typeof(D3D12SpatialUpscalingOptions), paramTypes);
            Assert.Contains(typeof(D3D12TemporalUpscalingOptions), paramTypes);
            Assert.Contains(typeof(D3D12SurfaceStyleMap), paramTypes);
            Assert.Contains(typeof(D3D12DiffusionOptions), paramTypes);
            Assert.Contains(typeof(D3D12SharpeningOptions), paramTypes);
            Assert.Contains(typeof(D3D12DepthRimOptions), paramTypes);
            Assert.Contains(typeof(D3D12BloomOptions), paramTypes);
            Assert.Contains(typeof(D3D12ToneCurveOptions), paramTypes);
            Assert.Contains(typeof(D3D12PostProcessStackDescriptor), paramTypes);
            Assert.Contains(typeof(D3D12SkyEnvironmentDescriptor), paramTypes);
            if (name is "Capture" or "CaptureInto")
                Assert.Contains(typeof(D3D12CaptureMemoryOptions), paramTypes);
        }
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void RenderIntoValidatesBoundsAndDestinationBeforeRenderCoreWithNullOrExplicitOptions()
    {
        using var renderer = new D3D12FrameRenderer();
        var emptyFrame = new OriginalFrameScene(
            new OriginalStyleScene(SceneSnapshot.CreateEmpty(), [], OriginalStyleProfile.SelectedReference));

        var widthZero = Assert.Throws<ArgumentOutOfRangeException>(() =>
            renderer.RenderInto(new byte[16], emptyFrame, 0, 2, options: null));
        Assert.Equal("width", widthZero.ParamName);

        var heightTooLarge = Assert.Throws<ArgumentOutOfRangeException>(() =>
            renderer.RenderInto(new byte[16], emptyFrame, 2, 4097, D3D12FrameRenderOptions.Default));
        Assert.Equal("width", heightTooLarge.ParamName);

        var shortBuffer = Assert.Throws<ArgumentException>(() =>
            renderer.RenderInto(new byte[12], emptyFrame, 2, 2, options: null));
        Assert.Equal("destination", shortBuffer.ParamName);
    }

    [Fact]
    [Trait("Category", "Gpu")]
    public void RendererCoalescesNullOptionsToDefaultAcrossEntrypoints()
    {
        using var renderer = new D3D12FrameRenderer();
        var emptyFrame = new OriginalFrameScene(
            new OriginalStyleScene(SceneSnapshot.CreateEmpty(), [], OriginalStyleProfile.SelectedReference));

        var threeArg = renderer.Render(emptyFrame, 16, 16);
        var explicitNull = renderer.Render(emptyFrame, 16, 16, options: null);
        var explicitDefault = renderer.Render(emptyFrame, 16, 16, D3D12FrameRenderOptions.Default);

        Assert.Equal(threeArg.Rgba, explicitNull.Rgba);
        Assert.Equal(threeArg.Rgba, explicitDefault.Rgba);

        byte[] intoBuffer = new byte[16 * 16 * 4];
        var intoResult = renderer.RenderInto(intoBuffer, emptyFrame, 16, 16, options: null);
        Assert.Empty(intoResult.Rgba);
        Assert.Equal(threeArg.Rgba, intoBuffer);

        using var gpuOutput = renderer.RecordGpu(emptyFrame, 16, 16, options: null);
        Assert.Equal(16, gpuOutput.Width);
        Assert.Equal(16, gpuOutput.Height);
    }
}
