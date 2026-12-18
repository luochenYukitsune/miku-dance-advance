// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Core;
using Yukiori.Rendering.D3D12.ModernV2.RenderGraph;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Yukiori.Rendering.D3D12.ModernV2;

internal sealed partial class ModernV2Renderer
{
    private void AddShadowAndHairDepthPasses(
        OriginalFrameScene frame, in PreparedFrameContext frameCtx,
        ID3D12Resource? vertexBuffer, ID3D12Resource? indexBuffer,
        RgTextureHandle rgPcsm, RgTextureHandle[] rgCsm, RgTextureHandle rgHairDepth, RgTextureHandle rgNativeShadow,
        Func<ulong> getFrameCbv, Action<int> addSceneDraws, Action<int>? onNativeShadowDraws = null)
    {
        var options = frameCtx.Options;
        var prepared = frameCtx.Prepared;
        var prevWorld = frameCtx.PrevWorld;
        int width = frameCtx.RenderWidth;
        int height = frameCtx.RenderHeight;

        if (frameCtx.PcsmActive && rgPcsm.IsValid)
        {
            int res = prepared.Pcsm!.Resolution;
            bool pcsmFcc = prepared.Pcsm.WorldToLightClip.GetDeterminant() < 0f;
            renderGraph.AddPass("V2.Shadow.PCSM",
                b => b.Write(rgPcsm, RgResourceUsage.DepthWrite),
                ctx =>
                {
                    var dsv = ctx.GetDsv(rgPcsm);
                    ctx.Commands.ClearDepthStencilView(dsv, ClearFlags.Depth, 1f, 0);
                    addSceneDraws(geometryPasses.RecordShadowDepthPass(
                        ctx.RecordingContext, frame, prepared, prepared.PcsmCasters,
                        vertexBuffer!, indexBuffer!, dsv, res, res,
                        projectionMode: 0u, frontCounterClockwise: pcsmFcc, applyDepthBias: true,
                        getFrameCbv(), options, prevWorld));
                });
        }

        for (int c = 0; c < frameCtx.CsmCascadeCount; c++)
        {
            int cascadeIdx = c;
            var handle = rgCsm[c];
            int res = prepared.Csm!.Resolution;
            bool csmFcc = prepared.Csm.Cascades[c].WorldToLightClip.GetDeterminant() < 0f;
            renderGraph.AddPass($"V2.Shadow.CSM{c}",
                b => b.Write(handle, RgResourceUsage.DepthWrite),
                ctx =>
                {
                    var dsv = ctx.GetDsv(handle);
                    ctx.Commands.ClearDepthStencilView(dsv, ClearFlags.Depth, 1f, 0);
                    addSceneDraws(geometryPasses.RecordShadowDepthPass(
                        ctx.RecordingContext, frame, prepared, prepared.CsmCasters,
                        vertexBuffer!, indexBuffer!, dsv, res, res,
                        projectionMode: (uint)(1 + cascadeIdx), frontCounterClockwise: csmFcc, applyDepthBias: true,
                        getFrameCbv(), options, prevWorld));
                });
        }

        if (frameCtx.HairDepthActive && rgHairDepth.IsValid)
        {
            bool camFcc = D3D12RasterWinding.FrontCounterClockwise(frame);
            renderGraph.AddPass("V2.HairDepthPrePass",
                b => b.Write(rgHairDepth, RgResourceUsage.DepthWrite),
                ctx =>
                {
                    var dsv = ctx.GetDsv(rgHairDepth);
                    ctx.Commands.ClearDepthStencilView(dsv, ClearFlags.Depth, 0f, 0);
                    addSceneDraws(geometryPasses.RecordShadowDepthPass(
                        ctx.RecordingContext, frame, prepared, prepared.HairDepthDraws,
                        vertexBuffer!, indexBuffer!, dsv, width, height,
                        projectionMode: 4u, frontCounterClockwise: camFcc, applyDepthBias: false,
                        getFrameCbv(), options, prevWorld, reverseZ: true));
                });
        }

        if (frameCtx.NativeShadowActive && rgNativeShadow.IsValid)
        {
            renderGraph.AddPass("V2.Shadow.NativeLights",
                b => b.Write(rgNativeShadow, RgResourceUsage.DepthWrite),
                ctx =>
                {
                    var dsv = ctx.GetDsv(rgNativeShadow);
                    ctx.Commands.ClearDepthStencilView(dsv, ClearFlags.Depth, 1f, 0);
                    int d = geometryPasses.RecordNativeLightShadowAtlasPass(
                        ctx.RecordingContext, frame, prepared,
                        vertexBuffer!, indexBuffer!, dsv, getFrameCbv(), options, prevWorld);
                    addSceneDraws(d);
                    onNativeShadowDraws?.Invoke(d);
                });
        }
    }

    private void AddGeometryAndSkyWithOptionalMsaa(
        OriginalFrameScene frame, in PreparedFrameContext frameCtx,
        ID3D12Resource? vertexBuffer, ID3D12Resource? indexBuffer,
        D3D12SkyEnvironmentPass.PreparedSky? preparedSky,
        RgTextureHandle rgHdrColor1x, RgTextureHandle rgNormal1x, RgTextureHandle rgVelocity1x,
        RgTextureHandle rgSemantic1x, RgTextureHandle rgSceneDepth1x,
        RgTextureHandle rgPcsm, RgTextureHandle[] rgCsm, RgTextureHandle rgHairDepth, RgTextureHandle rgNativeShadow,
        Action<uint, uint, uint, uint, uint, uint> bindShadowSrvs,
        Func<ulong> getFrameCbv, Action<int> addSceneDraws, Action<int> addPostDraws)
    {
        int msaaSamples = frameCtx.MsaaSamples;
        if (msaaSamples <= 1)
        {
            AddGeometryAndSkyPasses(
                frame, in frameCtx, vertexBuffer, indexBuffer, preparedSky, sampleCount: 1,
                rgHdrColor1x, rgNormal1x, rgVelocity1x, rgSemantic1x, rgSceneDepth1x,
                rgPcsm, rgCsm, rgHairDepth, rgNativeShadow,
                bindShadowSrvs, getFrameCbv, addSceneDraws, addPostDraws);
            return;
        }

        int width = frameCtx.RenderWidth;
        int height = frameCtx.RenderHeight;
        var (rgHdrMs, rgNormMs, rgVelMs, rgSemMs, rgDepthMs) =
            DeclareGBufferTextures("V2.Msaa", width, height, frameCtx.BgClearColor, sampleCount: msaaSamples);

        AddGeometryAndSkyPasses(
            frame, in frameCtx, vertexBuffer, indexBuffer, preparedSky, sampleCount: msaaSamples,
            rgHdrMs, rgNormMs, rgVelMs, rgSemMs, rgDepthMs, rgPcsm, rgCsm, rgHairDepth, rgNativeShadow,
            bindShadowSrvs, getFrameCbv, addSceneDraws, addPostDraws);

        renderGraph.AddPass("V2.ResolveMsaa",
            b =>
            {
                b.Read(rgHdrMs, RgResourceUsage.PixelShaderRead);
                b.Read(rgNormMs, RgResourceUsage.PixelShaderRead);
                b.Read(rgVelMs, RgResourceUsage.PixelShaderRead);
                b.Read(rgSemMs, RgResourceUsage.PixelShaderRead);
                b.Read(rgDepthMs, RgResourceUsage.PixelShaderRead);
                WriteGeometryMrts(b, rgHdrColor1x, rgNormal1x, rgVelocity1x, rgSemantic1x);
                b.Write(rgSceneDepth1x, RgResourceUsage.DepthWrite);
            },
            ctx =>
            {
                uint cSrv = bindless.AllocateTex2DMsSrv(ctx.GetResource(rgHdrMs), Format.R16G16B16A16_Float);
                uint nSrv = bindless.AllocateTex2DMsSrv(ctx.GetResource(rgNormMs), Format.R16G16B16A16_Float);
                uint vSrv = bindless.AllocateTex2DMsSrv(ctx.GetResource(rgVelMs), Format.R32G32_Float);
                uint sSrv = bindless.AllocateTex2DMsSrv(ctx.GetResource(rgSemMs), Format.R8G8B8A8_UNorm);
                uint dSrv = bindless.AllocateTex2DMsSrv(ctx.GetResource(rgDepthMs), Format.R32_Float_X8X24_Typeless);
                var rtvs = GetGeometryRtvs(ctx, rgHdrColor1x, rgNormal1x, rgVelocity1x, rgSemantic1x);
                postPasses.RecordResolveMsaa(ctx.RecordingContext, rtvs, ctx.GetDsv(rgSceneDepth1x),
                    width, height, msaaSamples, getFrameCbv(), cSrv, nSrv, vSrv, sSrv, dSrv);
                addPostDraws(1);
            });
    }

    private void AddGeometryAndSkyPasses(
        OriginalFrameScene frame, in PreparedFrameContext frameCtx,
        ID3D12Resource? vertexBuffer, ID3D12Resource? indexBuffer,
        D3D12SkyEnvironmentPass.PreparedSky? preparedSky, int sampleCount,
        RgTextureHandle rgHdrColor, RgTextureHandle rgNormal, RgTextureHandle rgVelocity,
        RgTextureHandle rgSemantic, RgTextureHandle rgSceneDepth,
        RgTextureHandle rgPcsm, RgTextureHandle[] rgCsm, RgTextureHandle rgHairDepth, RgTextureHandle rgNativeShadow,
        Action<uint, uint, uint, uint, uint, uint> bindShadowSrvs,
        Func<ulong> getFrameCbv, Action<int> addSceneDraws, Action<int> addPostDraws)
    {
        var options = frameCtx.Options;
        var prepared = frameCtx.Prepared;
        var camera = frameCtx.Camera;
        var bgClearColor = frameCtx.BgClearColor;
        var prevWorld = frameCtx.PrevWorld;
        var prevVertexBuffer = frameCtx.PrevVertexBuffer;
        int width = frameCtx.RenderWidth;
        int height = frameCtx.RenderHeight;
        bool skyBgActive = frameCtx.SkyBgActive;
        bool pcsmActive = frameCtx.PcsmActive;
        int csmCascadeCount = frameCtx.CsmCascadeCount;
        bool hairDepthActive = frameCtx.HairDepthActive;
        bool nativeShadowActive = frameCtx.NativeShadowActive;

        // Pass: Clear GBuffer + HDR Sky Background
        renderGraph.AddPass("V2.ClearAndSky",
            b =>
            {
                WriteGeometryMrts(b, rgHdrColor, rgNormal, rgVelocity, rgSemantic);
                b.Write(rgSceneDepth, RgResourceUsage.DepthWrite);
            },
            ctx =>
            {
                ctx.Commands.ClearRenderTargetView(ctx.GetRtv(rgHdrColor), bgClearColor);
                ctx.Commands.ClearRenderTargetView(ctx.GetRtv(rgNormal), new Color4(0f, 0f, 0f, 0f));
                ctx.Commands.ClearRenderTargetView(ctx.GetRtv(rgVelocity), new Color4(0f, 0f, 0f, 0f));
                ctx.Commands.ClearRenderTargetView(ctx.GetRtv(rgSemantic), new Color4(0f, 0f, 0f, 0f));
                ctx.Commands.ClearDepthStencilView(ctx.GetDsv(rgSceneDepth), ClearFlags.Depth | ClearFlags.Stencil, 0f, 0);

                if (skyBgActive && preparedSky is not null && prepared.SkyRadianceCubeSrv != uint.MaxValue)
                {
                    postPasses.RecordSkyBackground(
                        ctx.RecordingContext, ctx.GetRtv(rgHdrColor), width, height,
                        getFrameCbv(), prepared.SkyRadianceCubeSrv, preparedSky.Descriptor,
                        isOrtho: camera.VerticalFovDegrees is null, bgAlpha: bgClearColor.A, sampleCount: sampleCount);
                    addPostDraws(1);
                }
            });

        if (frameCtx.EmptyScene)
            return;

        // Pass: Unified Opaque Base Pass (4 MRTs + Depth/Stencil Hair/Face Masking + PCSM + CSM + Hair-on-Face + Native Light Shadows + M4 Lighting)
        renderGraph.AddPass("V2.OpaqueBasePass",
            b =>
            {
                DeclareShadowReads(b, rgPcsm, rgCsm, rgHairDepth, rgNativeShadow, pcsmActive, csmCascadeCount, hairDepthActive, nativeShadowActive);
                WriteGeometryMrts(b, rgHdrColor, rgNormal, rgVelocity, rgSemantic);
                b.Write(rgSceneDepth, RgResourceUsage.DepthWrite);
            },
            ctx =>
            {
                var (pSrv, c0, c1, c2, hSrv, nSrv) = AllocateShadowSrvs(
                    ctx, rgPcsm, rgCsm, rgHairDepth, rgNativeShadow, pcsmActive, csmCascadeCount, hairDepthActive, nativeShadowActive);
                bindShadowSrvs(pSrv, c0, c1, c2, hSrv, nSrv);
                addSceneDraws(geometryPasses.RecordOpaqueBasePass(
                    ctx.RecordingContext, frame, prepared, vertexBuffer!, prevVertexBuffer ?? vertexBuffer!, indexBuffer!,
                    GetGeometryRtvs(ctx, rgHdrColor, rgNormal, rgVelocity, rgSemantic),
                    ctx.GetDsv(rgSceneDepth), width, height, getFrameCbv(), options, prevWorld, sampleCount));
            });

        // Pass: A.5.5 Ground Shadow Projection onto y = 0 plane
        if (frameCtx.GroundShadowActive && frame.Options?.GroundShadow is { } groundOpts)
        {
            bool straightAlpha = frameCtx.StraightAlpha;
            renderGraph.AddPass("V2.GroundShadow",
                b => { b.Write(rgHdrColor, RgResourceUsage.RenderTarget); b.Write(rgSceneDepth, RgResourceUsage.DepthWrite); },
                ctx => addSceneDraws(geometryPasses.RecordGroundShadowPass(
                    ctx.RecordingContext, frame, prepared, vertexBuffer!, indexBuffer!,
                    ctx.GetRtv(rgHdrColor), ctx.GetDsv(rgSceneDepth),
                    width, height, getFrameCbv(), groundOpts, straightAlpha, sampleCount)));
        }

        // Pass: M4 Smooth-Normal clip.w-Clamped Lightweight Pre-Outline Pass
        if (frameCtx.OutlineActive)
        {
            renderGraph.AddPass("V2.SmoothNormalPreOutline",
                b =>
                {
                    WriteGeometryMrts(b, rgHdrColor, rgNormal, rgVelocity, rgSemantic);
                    b.Write(rgSceneDepth, RgResourceUsage.DepthWrite);
                },
                ctx => addSceneDraws(geometryPasses.RecordPreOutlinePass(
                    ctx.RecordingContext, frame, prepared, vertexBuffer!, prevVertexBuffer ?? vertexBuffer!, indexBuffer!,
                    GetGeometryRtvs(ctx, rgHdrColor, rgNormal, rgVelocity, rgSemantic),
                    ctx.GetDsv(rgSceneDepth), width, height, getFrameCbv(), options, prevWorld, sampleCount)));
        }

        AddOpaqueContactShadowPass(width, height, sampleCount, options.EffectiveShadow,
            rgHdrColor, rgSceneDepth, rgNormal, rgSemantic, getFrameCbv, addPostDraws);

        // Pass: M2 Translucent Pass (DepthWriteMask.Zero; translucent Hair writes HairMaskBit stencil for Eye-over-Hair!)
        if (frameCtx.TranslucentActive)
        {
            renderGraph.AddPass("V2.TranslucentNoDepthWrite",
                b =>
                {
                    DeclareShadowReads(b, rgPcsm, rgCsm, rgHairDepth, rgNativeShadow, pcsmActive, csmCascadeCount, hairDepthActive, nativeShadowActive);
                    b.Write(rgSceneDepth, RgResourceUsage.DepthWrite);
                    WriteGeometryMrts(b, rgHdrColor, rgNormal, rgVelocity, rgSemantic);
                },
                ctx => addSceneDraws(geometryPasses.RecordTranslucentPass(
                    ctx.RecordingContext, frame, prepared, vertexBuffer!, prevVertexBuffer ?? vertexBuffer!, indexBuffer!,
                    GetGeometryRtvs(ctx, rgHdrColor, rgNormal, rgVelocity, rgSemantic),
                    ctx.GetDsv(rgSceneDepth), width, height, getFrameCbv(), options, prevWorld, sampleCount)));
        }

        // Pass: M4 Stencil Eye / Eyebrow-over-Hair Pass (runs after both opaque and translucent hair establish HairMaskBit)
        if (frameCtx.EyeOverHairActive)
        {
            renderGraph.AddPass("V2.StencilEyeOverHair",
                b =>
                {
                    DeclareShadowReads(b, rgPcsm, rgCsm, rgHairDepth, rgNativeShadow, pcsmActive, csmCascadeCount, hairDepthActive, nativeShadowActive);
                    b.Read(rgSceneDepth, RgResourceUsage.DepthRead);
                    WriteGeometryMrts(b, rgHdrColor, rgNormal, rgVelocity, rgSemantic);
                },
                ctx => addSceneDraws(geometryPasses.RecordEyeOverHairPass(
                    ctx.RecordingContext, frame, prepared, vertexBuffer!, prevVertexBuffer ?? vertexBuffer!, indexBuffer!,
                    GetGeometryRtvs(ctx, rgHdrColor, rgNormal, rgVelocity, rgSemantic),
                    ctx.GetReadOnlyDsv(rgSceneDepth), width, height, getFrameCbv(), options, prevWorld, sampleCount)));
        }
    }

    // Modulate the opaque HDR samples before any transparent color is blended into them.
    private void AddOpaqueContactShadowPass(
        int width, int height, int sampleCount, ModernV2ShadowOptions shadows,
        RgTextureHandle rgHdr, RgTextureHandle rgSceneDepth, RgTextureHandle rgNormal, RgTextureHandle rgSemantic,
        Func<ulong> getFrameCbv, Action<int> addPostDraws)
    {
        if (!IsContactShadowEnabled(shadows))
            return;

        renderGraph.AddPass("V2.ContactShadow",
            b =>
            {
                b.Read(rgSceneDepth, RgResourceUsage.PixelShaderRead);
                b.Read(rgNormal, RgResourceUsage.PixelShaderRead);
                b.Read(rgSemantic, RgResourceUsage.PixelShaderRead);
                b.Write(rgHdr, RgResourceUsage.RenderTarget);
            },
            ctx =>
            {
                uint AllocateSrv(RgTextureHandle texture, Format format) => sampleCount > 1
                    ? bindless.AllocateTex2DMsSrv(ctx.GetResource(texture), format)
                    : bindless.AllocateTex2DSrv(ctx.GetResource(texture), format);

                postPasses.RecordContactShadow(
                    ctx.RecordingContext, ctx.GetRtv(rgHdr), width, height, getFrameCbv(),
                    AllocateSrv(rgSceneDepth, Format.R32_Float_X8X24_Typeless),
                    AllocateSrv(rgNormal, Format.R16G16B16A16_Float),
                    AllocateSrv(rgSemantic, Format.R8G8B8A8_UNorm), shadows, sampleCount);
                addPostDraws(1);
            });
    }

    private RgTextureHandle AddLinearScreenSpacePasses(
        OriginalFrameScene frame, in PreparedFrameContext frameCtx, D3D12DepthRimOptions? depthRimOptions,
        RgTextureHandle currentHdr, RgTextureHandle rgSceneDepth, RgTextureHandle rgNormal, RgTextureHandle rgSemantic,
        Func<ulong> getFrameCbv, Action<int> addPostDraws, RgTextureHandle? finalOutputOverride = null)
    {
        int width = frameCtx.RenderWidth;
        int height = frameCtx.RenderHeight;
        bool ssaoActive = frameCtx.SsaoActive;
        bool depthRimActive = frameCtx.DepthRimActive;
        var lightOpts = frameCtx.Options.EffectiveLightingFeedback;
        var featureOpts = frameCtx.Options.EffectiveFeatures;

        int activeCount = (ssaoActive ? 1 : 0) + (depthRimActive ? 1 : 0);
        if (activeCount == 0)
            return currentHdr;

        int step = 0;
        RgTextureHandle NextOut(string name)
        {
            step++;
            if (step == activeCount && finalOutputOverride is { IsValid: true } ov)
                return ov;
            return renderGraph.CreateTransientTexture(new RgTextureDesc(
                name, width, height, Format.R16G16B16A16_Float, ResourceFlags.AllowRenderTarget));
        }

        // M4 2-Pass Semantic-Masked Bilateral-Denoised GTAO (shields Face/Eye/Eyebrow/Eyelash/Outline)
        if (ssaoActive)
        {
            var src = currentHdr;
            var rawAo = renderGraph.CreateTransientTexture(new RgTextureDesc(
                "V2.SsaoRawAo", width, height, Format.R8_UNorm, ResourceFlags.AllowRenderTarget));
            var dst = NextOut("V2.HdrAfterSsao");

            renderGraph.AddPass("V2.SemanticSsaoRaw",
                b =>
                {
                    b.Read(rgSceneDepth, RgResourceUsage.PixelShaderRead);
                    b.Read(rgNormal, RgResourceUsage.PixelShaderRead);
                    b.Read(rgSemantic, RgResourceUsage.PixelShaderRead);
                    b.Write(rawAo, RgResourceUsage.RenderTarget);
                },
                ctx =>
                {
                    uint depthSrv = bindless.AllocateTex2DSrv(ctx.GetResource(rgSceneDepth), Format.R32_Float_X8X24_Typeless);
                    uint normSrv = bindless.AllocateTex2DSrv(ctx.GetResource(rgNormal), Format.R16G16B16A16_Float);
                    uint semSrv = bindless.AllocateTex2DSrv(ctx.GetResource(rgSemantic), Format.R8G8B8A8_UNorm);
                    postPasses.RecordSsaoRaw(
                        ctx.RecordingContext, ctx.GetRtv(rawAo), width, height, getFrameCbv(),
                        depthSrv, normSrv, semSrv, frame.Options?.ScreenSpaceAo,
                        featureOpts.EnableSemanticMaskedSsao);
                    addPostDraws(1);
                });

            renderGraph.AddPass("V2.SemanticSsaoBilateralComposite",
                b =>
                {
                    b.Read(src, RgResourceUsage.PixelShaderRead);
                    b.Read(rawAo, RgResourceUsage.PixelShaderRead);
                    b.Read(rgSceneDepth, RgResourceUsage.PixelShaderRead);
                    b.Read(rgNormal, RgResourceUsage.PixelShaderRead);
                    b.Read(rgSemantic, RgResourceUsage.PixelShaderRead);
                    b.Write(dst, RgResourceUsage.RenderTarget);
                },
                ctx =>
                {
                    uint colorSrv = bindless.AllocateTex2DSrv(ctx.GetResource(src), Format.R16G16B16A16_Float);
                    uint rawAoSrv = bindless.AllocateTex2DSrv(ctx.GetResource(rawAo), Format.R8_UNorm);
                    uint depthSrv = bindless.AllocateTex2DSrv(ctx.GetResource(rgSceneDepth), Format.R32_Float_X8X24_Typeless);
                    uint normSrv = bindless.AllocateTex2DSrv(ctx.GetResource(rgNormal), Format.R16G16B16A16_Float);
                    uint semSrv = bindless.AllocateTex2DSrv(ctx.GetResource(rgSemantic), Format.R8G8B8A8_UNorm);
                    postPasses.RecordSsaoBilateralComposite(
                        ctx.RecordingContext, ctx.GetRtv(dst), width, height, getFrameCbv(),
                        colorSrv, rawAoSrv, depthSrv, normSrv, semSrv,
                        featureOpts.EnableSemanticMaskedSsao);
                    addPostDraws(1);
                });
            currentHdr = dst;
        }

        // M4 Semantic-Masked Scene-Aware DepthRim (characters ONLY!)
        if (depthRimActive)
        {
            var src = currentHdr;
            var dst = NextOut("V2.HdrAfterDepthRim");
            renderGraph.AddPass("V2.SemanticDepthRim",
                b =>
                {
                    b.Read(src, RgResourceUsage.PixelShaderRead);
                    b.Read(rgSceneDepth, RgResourceUsage.PixelShaderRead);
                    b.Read(rgNormal, RgResourceUsage.PixelShaderRead);
                    b.Read(rgSemantic, RgResourceUsage.PixelShaderRead);
                    b.Write(dst, RgResourceUsage.RenderTarget);
                },
                ctx =>
                {
                    uint colorSrv = bindless.AllocateTex2DSrv(ctx.GetResource(src), Format.R16G16B16A16_Float);
                    uint depthSrv = bindless.AllocateTex2DSrv(ctx.GetResource(rgSceneDepth), Format.R32_Float_X8X24_Typeless);
                    uint normSrv = bindless.AllocateTex2DSrv(ctx.GetResource(rgNormal), Format.R16G16B16A16_Float);
                    uint semSrv = bindless.AllocateTex2DSrv(ctx.GetResource(rgSemantic), Format.R8G8B8A8_UNorm);
                    postPasses.RecordDepthRim(
                        ctx.RecordingContext, ctx.GetRtv(dst), width, height, getFrameCbv(),
                        colorSrv, depthSrv, normSrv, semSrv, depthRimOptions, lightOpts,
                        featureOpts.EnableSemanticMaskedDepthRim);
                    addPostDraws(1);
                });
            currentHdr = dst;
        }

        return currentHdr;
    }

    private void AddExtractReactiveAndDepthPass(
        string passName, int width, int height,
        RgTextureHandle rgSemantic, RgTextureHandle rgSceneDepth, Format depthSrvFormat,
        RgTextureHandle rgReactiveOut, RgTextureHandle rgDepthOut,
        Func<ulong> getFrameCbv, Action<int>? addPostDraws, ID3D12Resource? fallbackSemantic = null)
    {
        renderGraph.AddPass(passName,
            b =>
            {
                if (rgSemantic.IsValid) b.Read(rgSemantic, RgResourceUsage.PixelShaderRead);
                b.Read(rgSceneDepth, RgResourceUsage.PixelShaderRead);
                b.Write(rgReactiveOut, RgResourceUsage.RenderTarget);
                b.Write(rgDepthOut, RgResourceUsage.RenderTarget);
            },
            ctx =>
            {
                var semRes = rgSemantic.IsValid ? ctx.GetResource(rgSemantic) : fallbackSemantic!;
                uint semSrv = bindless.AllocateTex2DSrv(semRes, Format.R8G8B8A8_UNorm);
                uint depthSrv = bindless.AllocateTex2DSrv(ctx.GetResource(rgSceneDepth), depthSrvFormat);
                postPasses.RecordExtractReactiveAndDepth(
                    ctx.RecordingContext, ctx.GetRtv(rgReactiveOut), ctx.GetRtv(rgDepthOut),
                    width, height, getFrameCbv(), semSrv, depthSrv);
                addPostDraws?.Invoke(1);
            });
    }

    private RgTextureHandle AddHdrBloomPasses(
        int width, int height, RgTextureHandle sceneHdr, RgTextureHandle semanticMask,
        D3D12BloomOptions bloomOptions, Func<ulong> getFrameCbv, Action<int> addPostDraws)
    {
        var mips = D3D12MipChainUtility.ComputeMipChain(width, height);
        int count = mips.Count;
        var downHandles = new RgTextureHandle[count];
        for (int i = 0; i < count; i++)
        {
            downHandles[i] = renderGraph.CreateTransientTexture(new RgTextureDesc(
                $"V2.BloomDown.{i}", mips[i].Width, mips[i].Height, Format.R16G16B16A16_Float, ResourceFlags.AllowRenderTarget));
        }

        // Prefilter -> downHandles[0] (passes SemanticMask to attenuate false bloom on Face/Skin/Eye)
        renderGraph.AddPass("V2.Bloom.Prefilter",
            b =>
            {
                b.Read(sceneHdr, RgResourceUsage.PixelShaderRead);
                if (semanticMask.IsValid) b.Read(semanticMask, RgResourceUsage.PixelShaderRead);
                b.Write(downHandles[0], RgResourceUsage.RenderTarget);
            },
            ctx =>
            {
                uint srcSrv = bindless.AllocateTex2DSrv(ctx.GetResource(sceneHdr), Format.R16G16B16A16_Float);
                uint semSrv = semanticMask.IsValid
                    ? bindless.AllocateTex2DSrv(ctx.GetResource(semanticMask), Format.R8G8B8A8_UNorm)
                    : uint.MaxValue;
                postPasses.RecordBloomPrefilter(
                    ctx.RecordingContext, ctx.GetRtv(downHandles[0]),
                    mips[0].Width, mips[0].Height, width, height, getFrameCbv(), srcSrv, bloomOptions, semSrv);
                addPostDraws(1);
            });

        // Downsample pyramid
        for (int i = 1; i < count; i++)
        {
            int idx = i;
            var src = downHandles[idx - 1];
            var dst = downHandles[idx];
            renderGraph.AddPass($"V2.Bloom.Down{idx}",
                b => { b.Read(src, RgResourceUsage.PixelShaderRead); b.Write(dst, RgResourceUsage.RenderTarget); },
                ctx =>
                {
                    uint srcSrv = bindless.AllocateTex2DSrv(ctx.GetResource(src), Format.R16G16B16A16_Float);
                    postPasses.RecordBloomDownsample(
                        ctx.RecordingContext, ctx.GetRtv(dst),
                        mips[idx].Width, mips[idx].Height, mips[idx - 1].Width, mips[idx - 1].Height,
                        getFrameCbv(), srcSrv);
                    addPostDraws(1);
                });
        }

        // Upsample pyramid
        var currentUp = downHandles[count - 1];
        for (int i = count - 2; i >= 0; i--)
        {
            int idx = i;
            var low = currentUp;
            var high = downHandles[idx];
            var dst = renderGraph.CreateTransientTexture(new RgTextureDesc(
                $"V2.BloomUp.{idx}", mips[idx].Width, mips[idx].Height, Format.R16G16B16A16_Float, ResourceFlags.AllowRenderTarget));
            renderGraph.AddPass($"V2.Bloom.Up{idx}",
                b =>
                {
                    b.Read(low, RgResourceUsage.PixelShaderRead);
                    b.Read(high, RgResourceUsage.PixelShaderRead);
                    b.Write(dst, RgResourceUsage.RenderTarget);
                },
                ctx =>
                {
                    uint lowSrv = bindless.AllocateTex2DSrv(ctx.GetResource(low), Format.R16G16B16A16_Float);
                    uint highSrv = bindless.AllocateTex2DSrv(ctx.GetResource(high), Format.R16G16B16A16_Float);
                    postPasses.RecordBloomUpsample(
                        ctx.RecordingContext, ctx.GetRtv(dst),
                        mips[idx].Width, mips[idx].Height, mips[idx + 1].Width, mips[idx + 1].Height,
                        getFrameCbv(), lowSrv, highSrv, MathF.Max(bloomOptions.Scatter * 1.6f, 0.6f));
                    addPostDraws(1);
                });
            currentUp = dst;
        }

        // Additive Linear HDR Composite
        var compositeOut = renderGraph.CreateTransientTexture(new RgTextureDesc(
            "V2.HdrAfterBloom", width, height, Format.R16G16B16A16_Float, ResourceFlags.AllowRenderTarget));
        var finalBloomMip = currentUp;
        renderGraph.AddPass("V2.Bloom.Composite",
            b =>
            {
                b.Read(sceneHdr, RgResourceUsage.PixelShaderRead);
                b.Read(finalBloomMip, RgResourceUsage.PixelShaderRead);
                b.Write(compositeOut, RgResourceUsage.RenderTarget);
            },
            ctx =>
            {
                uint sceneSrv = bindless.AllocateTex2DSrv(ctx.GetResource(sceneHdr), Format.R16G16B16A16_Float);
                uint bloomSrv = bindless.AllocateTex2DSrv(ctx.GetResource(finalBloomMip), Format.R16G16B16A16_Float);
                postPasses.RecordBloomComposite(
                    ctx.RecordingContext, ctx.GetRtv(compositeOut), width, height,
                    getFrameCbv(), sceneSrv, bloomSrv, bloomOptions.Intensity);
                addPostDraws(1);
            });
        return compositeOut;
    }

    private RgTextureHandle AddHdrDiffusionPasses(
        int width, int height, RgTextureHandle sceneHdr, D3D12DiffusionOptions diffusionOptions,
        Func<ulong> getFrameCbv, Action<int> addPostDraws)
    {
        var blurH = renderGraph.CreateTransientTexture(new RgTextureDesc(
            "V2.DiffusionH", width, height, Format.R16G16B16A16_Float, ResourceFlags.AllowRenderTarget));
        var outHdr = renderGraph.CreateTransientTexture(new RgTextureDesc(
            "V2.HdrAfterDiffusion", width, height, Format.R16G16B16A16_Float, ResourceFlags.AllowRenderTarget));

        renderGraph.AddPass("V2.Diffusion.H",
            b => { b.Read(sceneHdr, RgResourceUsage.PixelShaderRead); b.Write(blurH, RgResourceUsage.RenderTarget); },
            ctx =>
            {
                uint srcSrv = bindless.AllocateTex2DSrv(ctx.GetResource(sceneHdr), Format.R16G16B16A16_Float);
                postPasses.RecordDiffusion(ctx.RecordingContext, ctx.GetRtv(blurH), width, height,
                    getFrameCbv(), srcSrv, srcSrv, diffusionOptions, vertical: false);
                addPostDraws(1);
            });

        renderGraph.AddPass("V2.Diffusion.V",
            b =>
            {
                b.Read(blurH, RgResourceUsage.PixelShaderRead);
                b.Read(sceneHdr, RgResourceUsage.PixelShaderRead);
                b.Write(outHdr, RgResourceUsage.RenderTarget);
            },
            ctx =>
            {
                uint hSrv = bindless.AllocateTex2DSrv(ctx.GetResource(blurH), Format.R16G16B16A16_Float);
                uint origSrv = bindless.AllocateTex2DSrv(ctx.GetResource(sceneHdr), Format.R16G16B16A16_Float);
                postPasses.RecordDiffusion(ctx.RecordingContext, ctx.GetRtv(outHdr), width, height,
                    getFrameCbv(), hSrv, origSrv, diffusionOptions, vertical: true);
                addPostDraws(1);
            });
        return outHdr;
    }

    private void AddToneMappingPass(
        int width, int height, RgTextureHandle hdrInput, RgTextureHandle displaySrgbOut, Format displayFormat,
        ModernV2ToneMappingMode toneMapMode, float totalExposureEv, D3D12ToneCurveOptions? toneCurveOptions,
        int straightAlphaMode, Func<ulong> getFrameCbv, Action<int> addPostDraws)
    {
        renderGraph.AddPass("V2.ExposureAndToneMap",
            b => { b.Read(hdrInput, RgResourceUsage.PixelShaderRead); b.Write(displaySrgbOut, RgResourceUsage.RenderTarget); },
            ctx =>
            {
                uint hdrSrv = bindless.AllocateTex2DSrv(ctx.GetResource(hdrInput), Format.R16G16B16A16_Float);
                postPasses.RecordToneMapping(
                    ctx.RecordingContext, ctx.GetRtv(displaySrgbOut), displayFormat, width, height,
                    getFrameCbv(), hdrSrv, toneMapMode, totalExposureEv, toneCurveOptions, straightAlphaMode);
                addPostDraws(1);
            },
            allowCull: false);
    }
}
