// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Yukiori.Rendering.D3D12.ModernV2.Passes;

/// <summary>
/// Fullscreen Modern V2 post-process passes (all SM6.0+ DXC + Global Root Signature 1.1 with zero StaticSamplers):
/// SkyBackground (HDR), Semantic-Masked GTAO, Screen-Space Contact Shadow, Semantic-Masked DepthRim,
/// Linear HDR Bloom pyramid, HDR Exposure + Color-Preserving ToneMapping -> sRGB, and Reactive Mask extraction.
/// </summary>
internal sealed class ModernV2PostPasses(ModernV2ShaderLibrary shaders, ModernV2Bindless bindless)
{
    private byte[]? fullscreenVs;
    private byte[]? skyPs;
    private byte[]? ssaoRawPs;
    private byte[]? ssaoCompositePs;
    private byte[]? contactShadowPs;
    private byte[]? contactShadowMsaaPs;
    private byte[]? depthRimPs;
    private byte[]? bloomPrefilterPs;
    private byte[]? bloomDownPs;
    private byte[]? bloomUpPs;
    private byte[]? bloomCompositePs;
    private byte[]? diffusionPs;
    private byte[]? toneMapPs;
    private byte[]? extractReactivePs;
    private byte[]? resolveMsaaPs;

    internal static float MapBloomThresholdToLinear(float threshold)
    {
        float t = Math.Clamp(threshold, 0.0f, 8.0f);
        if (t <= 0.25f) return t;
        // Maps standard sRGB UI threshold (0.80 default) cleanly above linear diffuse white (1.25 linear)
        // so ordinary lit skin/pastel hair/white clothes never falsely bloom.
        if (t <= 0.80f) return 0.25f + (t - 0.25f) * ((1.25f - 0.25f) / (0.80f - 0.25f));
        if (t <= 1.50f) return 1.25f + (t - 0.80f) * ((1.50f - 1.25f) / (1.50f - 0.80f));
        return t;
    }

    internal static float MapBloomSoftKneeToLinear(float softKnee, float linearThreshold)
    {
        float scaled = MathF.Max(softKnee, 0.02f) * 0.35f;
        if (linearThreshold > 1.05f)
            return MathF.Min(scaled, MathF.Max(linearThreshold - 1.05f, 0.05f));
        return MathF.Min(scaled, MathF.Max(linearThreshold * 0.5f, 0.05f));
    }

    internal void RecordSkyBackground(
        D3D12RecordingContext context,
        CpuDescriptorHandle dstRtv,
        int width,
        int height,
        ulong frameCbvAddress,
        uint skyRadianceCubeSrv,
        D3D12SkyEnvironmentDescriptor skyDesc,
        bool isOrtho,
        float bgAlpha,
        int sampleCount = 1)
    {
        var cb = new ModernV2PostConstants
        {
            Metrics = new Vector4(width, height, 1f / width, 1f / height),
            Params0 = new Vector4(skyDesc.RotationRadians, skyDesc.Intensity, isOrtho ? 1f : 0f, 0f),
            Color0 = new Vector4(skyDesc.LinearAmbientTint, bgAlpha),
            TexIndices0 = new UInt4(skyRadianceCubeSrv, uint.MaxValue, uint.MaxValue, uint.MaxValue),
        };
        string key = sampleCount > 1 ? $"v2:sky-bg:hdr16f:ms={sampleCount}" : "v2:sky-bg:hdr16f";
        RecordFullscreen(context, dstRtv, width, height, frameCbvAddress, cb,
            GetFullscreenPso(key, Format.R16G16B16A16_Float,
                () => skyPs ??= shaders.CompilePixel("SkyBackground.hlsl", "PSSkyBackground"),
                sampleCount));
    }

    internal void RecordSsaoRaw(
        D3D12RecordingContext context,
        CpuDescriptorHandle dstRtv,
        int width,
        int height,
        ulong frameCbvAddress,
        uint depthSrv,
        uint normalSrv,
        uint semanticMaskSrv,
        ScreenSpaceAoOptions? ssaoOptions,
        bool enableSemanticShield)
    {
        float strength = ssaoOptions is { IsActive: true } s ? s.Strength : 0.45f;
        float radius = ssaoOptions is { IsActive: true } s2 ? s2.Radius : 0.65f;
        float bias = 0.08f;
        float power = 1.20f;
        float samples = ssaoOptions is { IsActive: true } s3 ? s3.SampleCount : 8f;

        var cb = new ModernV2PostConstants
        {
            Metrics = new Vector4(width, height, 1f / width, 1f / height),
            Params0 = new Vector4(strength, radius, bias, power),
            Params1 = new Vector4(enableSemanticShield ? 1f : 0f, samples, 120f, 0f),
            TexIndices0 = new UInt4(depthSrv, normalSrv, semanticMaskSrv, uint.MaxValue),
        };
        RecordFullscreen(context, dstRtv, width, height, frameCbvAddress, cb,
            GetFullscreenPso("v2:ssao-raw:r8", Format.R8_UNorm,
                () => ssaoRawPs ??= shaders.CompilePixel("PostSsaoGtao.hlsl", "PSSsaoRaw")));
    }

    internal void RecordSsaoBilateralComposite(
        D3D12RecordingContext context,
        CpuDescriptorHandle dstRtv,
        int width,
        int height,
        ulong frameCbvAddress,
        uint colorHdrSrv,
        uint rawAoSrv,
        uint depthSrv,
        uint normalSrv,
        uint semanticMaskSrv,
        bool enableSemanticShield)
    {
        var cb = new ModernV2PostConstants
        {
            Metrics = new Vector4(width, height, 1f / width, 1f / height),
            Params1 = new Vector4(enableSemanticShield ? 1f : 0f, 0f, 0f, 0f),
            TexIndices0 = new UInt4(colorHdrSrv, rawAoSrv, depthSrv, normalSrv),
            TexIndices1 = new UInt4(semanticMaskSrv, uint.MaxValue, uint.MaxValue, uint.MaxValue),
        };
        RecordFullscreen(context, dstRtv, width, height, frameCbvAddress, cb,
            GetFullscreenPso("v2:ssao-composite:hdr16f", Format.R16G16B16A16_Float,
                () => ssaoCompositePs ??= shaders.CompilePixel("PostSsaoGtao.hlsl", "PSSsaoBilateralComposite")));
    }

    internal void RecordContactShadow(
        D3D12RecordingContext context,
        CpuDescriptorHandle dstRtv,
        int width,
        int height,
        ulong frameCbvAddress,
        uint depthSrv,
        uint normalSrv,
        uint semanticMaskSrv,
        ModernV2ShadowOptions shadowOptions,
        int sampleCount)
    {
        var cb = new ModernV2PostConstants
        {
            Metrics = new Vector4(width, height, 1f / width, 1f / height),
            Params0 = new Vector4(shadowOptions.ContactShadowStrength, shadowOptions.ContactShadowLength, 0.24f, 12f),
            TexIndices0 = new UInt4(depthSrv, normalSrv, semanticMaskSrv, uint.MaxValue),
        };
        RecordFullscreen(context, dstRtv, width, height, frameCbvAddress, cb,
            GetFullscreenPso($"v2:contact-shadow:rgb:ms={sampleCount}", Format.R16G16B16A16_Float,
                () => sampleCount > 1
                    ? (contactShadowMsaaPs ??= shaders.CompilePixel("PostContactShadow.hlsl", "PSContactShadow",
                        new Dictionary<string, string?> { ["MDA_V2_CONTACT_MSAA"] = "1" }))
                    : (contactShadowPs ??= shaders.CompilePixel("PostContactShadow.hlsl", "PSContactShadow")),
                sampleCount, CreateContactShadowBlend));
    }

    private static BlendDescription CreateContactShadowBlend()
    {
        var blend = new BlendDescription();
        blend.RenderTarget[0] = new RenderTargetBlendDescription
        {
            BlendEnable = true,
            SrcBlend = Blend.Zero,
            DestBlend = Blend.SourceColor,
            BlendOp = BlendOperation.Add,
            SrcBlendAlpha = Blend.Zero,
            DestBlendAlpha = Blend.One,
            BlendOpAlpha = BlendOperation.Add,
            RenderTargetWriteMask = ColorWriteEnable.Red | ColorWriteEnable.Green | ColorWriteEnable.Blue,
        };
        return blend;
    }

    internal void RecordDepthRim(
        D3D12RecordingContext context,
        CpuDescriptorHandle dstRtv,
        int width,
        int height,
        ulong frameCbvAddress,
        uint colorHdrSrv,
        uint depthSrv,
        uint normalSrv,
        uint semanticMaskSrv,
        D3D12DepthRimOptions? depthRimOptions,
        ModernV2LightingFeedbackOptions lightOptions,
        bool enableSemanticMask)
    {
        float strength = depthRimOptions is { IsActive: true } d ? d.Strength : lightOptions.RimStrength;
        float widthPx = depthRimOptions is { IsActive: true } d2 ? d2.WidthPixels : 2.2f;
        float depthThresh = depthRimOptions is { IsActive: true } d3 ? d3.DepthThreshold : 0.28f;
        float lightBias = depthRimOptions is { IsActive: true } d4 ? d4.LightBias : 0.65f;
        Vector3 customTint = depthRimOptions?.Color is { } rc ? D3D12ColorSpace.SrgbToLinear(rc) : Vector3.One;
        float tintMix = depthRimOptions?.Color is not null ? 0.45f : 0f;

        var cb = new ModernV2PostConstants
        {
            Metrics = new Vector4(width, height, 1f / width, 1f / height),
            Params0 = new Vector4(strength, widthPx, depthThresh, lightOptions.RimEdge),
            Params1 = new Vector4(enableSemanticMask ? 1f : 0f, lightBias, 0f, 0f),
            Color0 = new Vector4(customTint, tintMix),
            TexIndices0 = new UInt4(colorHdrSrv, depthSrv, normalSrv, semanticMaskSrv),
        };
        RecordFullscreen(context, dstRtv, width, height, frameCbvAddress, cb,
            GetFullscreenPso("v2:depth-rim:hdr16f", Format.R16G16B16A16_Float,
                () => depthRimPs ??= shaders.CompilePixel("PostDepthRim.hlsl", "PSDepthRim")));
    }

    internal void RecordBloomPrefilter(
        D3D12RecordingContext context,
        CpuDescriptorHandle dstRtv,
        int dstWidth,
        int dstHeight,
        int srcWidth,
        int srcHeight,
        ulong frameCbvAddress,
        uint srcHdrSrv,
        D3D12BloomOptions bloomOptions,
        uint semanticMaskSrv = uint.MaxValue)
    {
        // Map UI threshold cleanly into Linear HDR above diffuse white (<= 1.0 linear never triggers bloom).
        float linearThreshold = MapBloomThresholdToLinear(bloomOptions.Threshold);
        float linearKnee = MapBloomSoftKneeToLinear(bloomOptions.SoftKnee, linearThreshold);
        var cb = new ModernV2PostConstants
        {
            Metrics = new Vector4(dstWidth, dstHeight, 1f / srcWidth, 1f / srcHeight),
            Params0 = new Vector4(linearThreshold, linearKnee, bloomOptions.Intensity, 1f),
            TexIndices0 = new UInt4(srcHdrSrv, semanticMaskSrv, uint.MaxValue, uint.MaxValue),
        };
        RecordFullscreen(context, dstRtv, dstWidth, dstHeight, frameCbvAddress, cb,
            GetFullscreenPso("v2:bloom:prefilter", Format.R16G16B16A16_Float,
                () => bloomPrefilterPs ??= shaders.CompilePixel("PostBloom.hlsl", "PSBloomPrefilter")));
    }

    internal void RecordBloomDownsample(
        D3D12RecordingContext context,
        CpuDescriptorHandle dstRtv,
        int dstWidth,
        int dstHeight,
        int srcWidth,
        int srcHeight,
        ulong frameCbvAddress,
        uint srcMipSrv)
    {
        var cb = new ModernV2PostConstants
        {
            Metrics = new Vector4(dstWidth, dstHeight, 1f / srcWidth, 1f / srcHeight),
            TexIndices0 = new UInt4(srcMipSrv, uint.MaxValue, uint.MaxValue, uint.MaxValue),
        };
        RecordFullscreen(context, dstRtv, dstWidth, dstHeight, frameCbvAddress, cb,
            GetFullscreenPso("v2:bloom:down", Format.R16G16B16A16_Float,
                () => bloomDownPs ??= shaders.CompilePixel("PostBloom.hlsl", "PSBloomDownsample")));
    }

    internal void RecordBloomUpsample(
        D3D12RecordingContext context,
        CpuDescriptorHandle dstRtv,
        int dstWidth,
        int dstHeight,
        int lowWidth,
        int lowHeight,
        ulong frameCbvAddress,
        uint lowMipSrv,
        uint highMipSrv,
        float filterRadius)
    {
        var cb = new ModernV2PostConstants
        {
            Metrics = new Vector4(dstWidth, dstHeight, 1f / lowWidth, 1f / lowHeight),
            Params0 = new Vector4(0f, 0f, 0f, MathF.Max(filterRadius, 0.5f)),
            TexIndices0 = new UInt4(lowMipSrv, highMipSrv, uint.MaxValue, uint.MaxValue),
        };
        RecordFullscreen(context, dstRtv, dstWidth, dstHeight, frameCbvAddress, cb,
            GetFullscreenPso("v2:bloom:up", Format.R16G16B16A16_Float,
                () => bloomUpPs ??= shaders.CompilePixel("PostBloom.hlsl", "PSBloomUpsample")));
    }

    internal void RecordBloomComposite(
        D3D12RecordingContext context,
        CpuDescriptorHandle dstRtv,
        int width,
        int height,
        ulong frameCbvAddress,
        uint sceneHdrSrv,
        uint bloomMip0Srv,
        float intensity)
    {
        var cb = new ModernV2PostConstants
        {
            Metrics = new Vector4(width, height, 1f / width, 1f / height),
            Params0 = new Vector4(0f, 0f, intensity, 0f),
            TexIndices0 = new UInt4(sceneHdrSrv, bloomMip0Srv, uint.MaxValue, uint.MaxValue),
        };
        RecordFullscreen(context, dstRtv, width, height, frameCbvAddress, cb,
            GetFullscreenPso("v2:bloom:composite", Format.R16G16B16A16_Float,
                () => bloomCompositePs ??= shaders.CompilePixel("PostBloom.hlsl", "PSBloomComposite")));
    }

    internal void RecordDiffusion(
        D3D12RecordingContext context,
        CpuDescriptorHandle dstRtv,
        int width,
        int height,
        ulong frameCbvAddress,
        uint blurSrcSrv,
        uint originalHdrSrv,
        D3D12DiffusionOptions options,
        bool vertical)
    {
        var cb = new ModernV2PostConstants
        {
            Metrics = new Vector4(width, height, 1f / width, 1f / height),
            Params0 = new Vector4(options.Strength, options.Extent, vertical ? 1f : 0f, 0f),
            TexIndices0 = new UInt4(blurSrcSrv, originalHdrSrv, uint.MaxValue, uint.MaxValue),
        };
        RecordFullscreen(context, dstRtv, width, height, frameCbvAddress, cb,
            GetFullscreenPso("v2:diffusion:hdr16f", Format.R16G16B16A16_Float,
                () => diffusionPs ??= shaders.CompilePixel("PostBloom.hlsl", "PSDiffusionBlur")));
    }

    internal void RecordToneMapping(
        D3D12RecordingContext context,
        CpuDescriptorHandle dstRtv,
        Format dstFormat,
        int width,
        int height,
        ulong frameCbvAddress,
        uint hdrInputSrv,
        ModernV2ToneMappingMode mode,
        float totalExposureEv,
        D3D12ToneCurveOptions? toneCurveOptions,
        int straightAlphaMode)
    {
        float exposureMul = MathF.Pow(2f, Math.Clamp(totalExposureEv, -10f, 10f));
        bool hasGrading = toneCurveOptions is { IsActive: true };
        float contrastDelta = hasGrading ? toneCurveOptions!.Contrast : 0f;
        float shoulder = hasGrading ? toneCurveOptions!.Shoulder : 0f;
        float saturation = hasGrading ? toneCurveOptions!.Saturation : 1f;
        Vector3 shadowTint = hasGrading && toneCurveOptions!.ShadowTint is { } st ? st : Vector3.One;
        Vector3 highlightTint = hasGrading && toneCurveOptions!.HighlightTint is { } ht ? ht : Vector3.One;

        var cb = new ModernV2PostConstants
        {
            Metrics = new Vector4(width, height, 1f / width, 1f / height),
            Params0 = new Vector4(exposureMul, (float)(uint)mode, contrastDelta, saturation),
            Params1 = new Vector4(Math.Clamp(straightAlphaMode, 0, 2), hasGrading ? 1f : 0f, shoulder, 0f),
            Color0 = new Vector4(shadowTint, 1f),
            Color1 = new Vector4(highlightTint, 1f),
            TexIndices0 = new UInt4(hdrInputSrv, uint.MaxValue, uint.MaxValue, uint.MaxValue),
        };
        RecordFullscreen(context, dstRtv, width, height, frameCbvAddress, cb,
            GetFullscreenPso($"v2:tonemap:{dstFormat}", dstFormat,
                () => toneMapPs ??= shaders.CompilePixel("PostToneMap.hlsl", "PSToneMap")));
    }

    internal void RecordExtractReactiveAndDepth(
        D3D12RecordingContext context,
        CpuDescriptorHandle reactiveRtv,
        CpuDescriptorHandle depthR32Rtv,
        int width,
        int height,
        ulong frameCbvAddress,
        uint semanticMaskSrv,
        uint sceneDepthSrv)
    {
        var cb = new ModernV2PostConstants
        {
            Metrics = new Vector4(width, height, 1f / width, 1f / height),
            TexIndices0 = new UInt4(semanticMaskSrv, sceneDepthSrv, uint.MaxValue, uint.MaxValue),
        };
        var pso = shaders.GetOrCreateGraphicsPso("v2:extract-temporal:r8-r32f", () =>
        {
            fullscreenVs ??= shaders.CompileVertex("SkyBackground.hlsl", "FullscreenVSMain");
            extractReactivePs ??= shaders.CompilePixel("PostExtractReactive.hlsl", "PSExtractReactive");
            return new GraphicsPipelineStateDescription
            {
                VertexShader = fullscreenVs,
                PixelShader = extractReactivePs,
                BlendState = BlendDescription.Opaque,
                SampleMask = uint.MaxValue,
                RasterizerState = RasterizerDescription.CullNone,
                DepthStencilState = DepthStencilDescription.None,
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [Format.R8_UNorm, Format.R32_Float],
                SampleDescription = new(1, 0),
            };
        });

        var commands = context.Commands;
        bindless.BindGraphics(commands, frameCbvAddress);
        commands.OMSetRenderTargets([reactiveRtv, depthR32Rtv]);
        commands.RSSetViewport(0, 0, width, height, 0, 1);
        commands.RSSetScissorRect(new RawRect(0, 0, width, height));
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        commands.SetPipelineState(pso);
        commands.SetGraphicsRootConstantBufferView(ModernV2Bindless.RootParamPassCbv, context.UploadConstants(cb));
        commands.DrawInstanced(3, 1, 0, 0);
        commands.UnsetRenderTargets();
    }

    internal void RecordResolveMsaa(
        D3D12RecordingContext context,
        CpuDescriptorHandle[] dstRtvs,
        CpuDescriptorHandle dstDsv,
        int width,
        int height,
        int sampleCount,
        ulong frameCbvAddress,
        uint msaaColorSrv,
        uint msaaNormalSrv,
        uint msaaVelocitySrv,
        uint msaaSemanticSrv,
        uint msaaDepthSrv)
    {
        var cb = new ModernV2PostConstants
        {
            Metrics = new Vector4(width, height, 1f / width, 1f / height),
            Params0 = new Vector4(sampleCount, 0f, 0f, 0f),
            TexIndices0 = new UInt4(msaaColorSrv, msaaNormalSrv, msaaVelocitySrv, msaaSemanticSrv),
            TexIndices1 = new UInt4(msaaDepthSrv, uint.MaxValue, uint.MaxValue, uint.MaxValue),
        };
        var pso = shaders.GetOrCreateGraphicsPso("v2:resolve-msaa:mrt4-d32s8", () =>
        {
            fullscreenVs ??= shaders.CompileVertex("SkyBackground.hlsl", "FullscreenVSMain");
            resolveMsaaPs ??= shaders.CompilePixel("PostResolveMsaa.hlsl", "PSResolveMsaa");
            var ds = new DepthStencilDescription
            {
                DepthEnable = true,
                DepthWriteMask = DepthWriteMask.All,
                DepthFunc = ComparisonFunction.Always,
                StencilEnable = false,
            };
            return new GraphicsPipelineStateDescription
            {
                VertexShader = fullscreenVs,
                PixelShader = resolveMsaaPs,
                BlendState = BlendDescription.Opaque,
                SampleMask = uint.MaxValue,
                RasterizerState = RasterizerDescription.CullNone,
                DepthStencilState = ds,
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = ModernV2GeometryPasses.BaseMrtFormats,
                DepthStencilFormat = Format.D32_Float_S8X24_UInt,
                SampleDescription = new(1, 0),
            };
        });

        var commands = context.Commands;
        bindless.BindGraphics(commands, frameCbvAddress);
        commands.OMSetRenderTargets(dstRtvs, dstDsv);
        commands.RSSetViewport(0, 0, width, height, 0, 1);
        commands.RSSetScissorRect(new RawRect(0, 0, width, height));
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        commands.SetPipelineState(pso);
        commands.SetGraphicsRootConstantBufferView(ModernV2Bindless.RootParamPassCbv, context.UploadConstants(cb));
        commands.DrawInstanced(3, 1, 0, 0);
        commands.UnsetRenderTargets();
    }

    private void RecordFullscreen(
        D3D12RecordingContext context,
        CpuDescriptorHandle dstRtv,
        int width,
        int height,
        ulong frameCbvAddress,
        ModernV2PostConstants constants,
        ID3D12PipelineState pso)
    {
        var commands = context.Commands;
        bindless.BindGraphics(commands, frameCbvAddress);
        commands.OMSetRenderTargets(dstRtv);
        commands.RSSetViewport(0, 0, width, height, 0, 1);
        commands.RSSetScissorRect(new RawRect(0, 0, width, height));
        commands.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        commands.SetPipelineState(pso);
        commands.SetGraphicsRootConstantBufferView(ModernV2Bindless.RootParamPassCbv, context.UploadConstants(constants));
        commands.DrawInstanced(3, 1, 0, 0);
        commands.UnsetRenderTargets();
    }

    private ID3D12PipelineState GetFullscreenPso(
        string key, Format rtFormat, Func<byte[]> getPixelShader, int sampleCount = 1,
        Func<BlendDescription>? getBlendState = null)
    {
        return shaders.GetOrCreateGraphicsPso(key, () =>
        {
            fullscreenVs ??= shaders.CompileVertex("SkyBackground.hlsl", "FullscreenVSMain");
            return new GraphicsPipelineStateDescription
            {
                VertexShader = fullscreenVs,
                PixelShader = getPixelShader(),
                BlendState = getBlendState?.Invoke() ?? BlendDescription.Opaque,
                SampleMask = uint.MaxValue,
                RasterizerState = RasterizerDescription.CullNone,
                DepthStencilState = DepthStencilDescription.None,
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [rtFormat],
                SampleDescription = new(sampleCount, 0),
            };
        });
    }
}
