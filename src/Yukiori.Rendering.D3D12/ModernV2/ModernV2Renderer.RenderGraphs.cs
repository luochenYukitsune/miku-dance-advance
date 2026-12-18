// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Rendering.D3D12.ModernV2.RenderGraph;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Yukiori.Rendering.D3D12.ModernV2;

internal sealed partial class ModernV2Renderer
{
    internal static RgExecutionStatistics CombineRenderGraphStatistics(RgExecutionStatistics a, RgExecutionStatistics b) => new(
        TotalDeclaredPasses: a.TotalDeclaredPasses + b.TotalDeclaredPasses,
        ExecutedPasses: a.ExecutedPasses + b.ExecutedPasses,
        CulledPasses: a.CulledPasses + b.CulledPasses,
        TransientResourceCount: a.TransientResourceCount + b.TransientResourceCount,
        AliasedResourceCount: a.AliasedResourceCount + b.AliasedResourceCount,
        TotalUnaliasedBytes: a.TotalUnaliasedBytes + b.TotalUnaliasedBytes,
        AliasedHeapBytes: a.AliasedHeapBytes + b.AliasedHeapBytes,
        AliasingSavingsBytes: a.AliasingSavingsBytes + b.AliasingSavingsBytes,
        TransitionBarrierCount: a.TransitionBarrierCount + b.TransitionBarrierCount,
        AliasingBarrierCount: a.AliasingBarrierCount + b.AliasingBarrierCount,
        UavBarrierCount: a.UavBarrierCount + b.UavBarrierCount,
        DiscardedAliasedResourceCount: a.DiscardedAliasedResourceCount + b.DiscardedAliasedResourceCount);

    private RgExecutionStatistics ExecuteUnifiedSingleGraph(
        D3D12RecordingContext context, OriginalFrameScene frame, in PreparedFrameContext frameCtx,
        D3D12GpuTarget displayOutput, ID3D12Resource? vertexBuffer, ID3D12Resource? indexBuffer,
        D3D12SkyEnvironmentPass.PreparedSky? preparedSky, D3D12DepthRimOptions? depthRimOptions,
        D3D12BloomOptions? bloomOptions, D3D12ToneCurveOptions? toneCurveOptions,
        D3D12DiffusionOptions? diffusionOptions, int straightAlphaMode,
        ref int sceneDraws, ref int postDraws, Action<int>? onNativeShadowDraws = null)
    {
        renderGraph.BeginGraph();
        var rgOutput = renderGraph.ImportTexture(
            displayOutput.Name, displayOutput.Resource,
            displayOutput.State, ResourceStates.RenderTarget,
            frameCtx.RenderWidth, frameCtx.RenderHeight, displayOutput.Format,
            rtv: displayOutput.Handle);

        int localSceneDraws = 0;
        int localPostDraws = 0;

        var chain = AddRenderResPassChain(
            context, frame, in frameCtx, vertexBuffer, indexBuffer, preparedSky, depthRimOptions,
            d => localSceneDraws += d, d => localPostDraws += d, onNativeShadowDraws);

        AddDisplayPostChain(
            frameCtx.RenderWidth, frameCtx.RenderHeight,
            chain.HdrColor, chain.Semantic, rgOutput, displayOutput.Format,
            frameCtx.Options.ToneMapping, frameCtx.TotalExposureEv,
            diffusionOptions, bloomOptions, toneCurveOptions, straightAlphaMode,
            chain.GetFrameCbv, d => localPostDraws += d);

        var stats = renderGraph.Execute(context);
        displayOutput.State = ResourceStates.RenderTarget;
        sceneDraws += localSceneDraws;
        postDraws += localPostDraws;
        return stats;
    }

    private RgExecutionStatistics ExecuteSplitExternalGraphs(
        D3D12RecordingContext context, OriginalFrameScene frame, in PreparedFrameContext frameCtx,
        D3D12GpuTarget displayOutput, int displayWidth, int displayHeight,
        ID3D12Resource? vertexBuffer, ID3D12Resource? indexBuffer,
        D3D12SkyEnvironmentPass.PreparedSky? preparedSky, D3D12DepthRimOptions? depthRimOptions,
        D3D12BloomOptions? bloomOptions, D3D12ToneCurveOptions? toneCurveOptions,
        D3D12DiffusionOptions? diffusionOptions, ModernV2HdrUpscaleCallback? hdrUpscaleOrTaa,
        Func<D3D12GpuTarget, D3D12GpuTarget, D3D12GpuTarget>? beforePostProcessHook,
        Func<D3D12GpuTarget, D3D12GpuTarget>? beforeBloomHook, int straightAlphaMode,
        ref int sceneDraws, ref int postDraws, Action<string, D3D12GpuTarget>? onChannelRecorded,
        Action<int>? onNativeShadowDraws = null)
    {
        int renderWidth = frameCtx.RenderWidth;
        int renderHeight = frameCtx.RenderHeight;
        int localSceneDraws = 0;
        int localPostDraws = 0;

        bool needTemporalStreams = hdrUpscaleOrTaa is not null;
        bool needDepthExport = needTemporalStreams || beforePostProcessHook is not null;
        bool needSemanticExport = bloomOptions is { IsActive: true };

        // Allocate external handoff targets for Linear HDR Hooks / AA / Temporal Upscaler / RenderScale.
        var rtvHeap = runtime.Transients.Heap(new(DescriptorHeapType.RenderTargetView, 5));
        int rtvStride = context.Device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);
        D3D12GpuTarget AllocExport(string name, int w, int h, Format fmt, int rtvIdx)
        {
            var res = runtime.Transients.Resource(context, HeapType.Default,
                ResourceDescription.Texture2D(fmt, (uint)w, (uint)h, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget),
                ResourceStates.RenderTarget);
            var hRtv = rtvHeap.GetCPUDescriptorHandleForHeapStart().Offset(rtvIdx, rtvStride);
            context.Device.CreateRenderTargetView(res, null, hRtv);
            return runtime.Transients.Track(new D3D12GpuTarget(name, res, hRtv, w, h, fmt, false));
        }

        var exportHdr = AllocExport("$v2-hdr-pre-aa", renderWidth, renderHeight, Format.R16G16B16A16_Float, 0);
        var exportVel = needTemporalStreams ? AllocExport("$v2-velocity", renderWidth, renderHeight, Format.R32G32_Float, 1) : null;
        var exportReactive = needDepthExport ? AllocExport("$v2-reactive", renderWidth, renderHeight, Format.R8_UNorm, 2) : null;
        var exportDepthR32 = needDepthExport ? AllocExport("$v2-depth-r32", renderWidth, renderHeight, Format.R32_Float, 3) : null;
        var exportSemantic = needSemanticExport ? AllocExport("$v2-semantic", renderWidth, renderHeight, Format.R8G8B8A8_UNorm, 4) : null;

        // --- Graph 1: Render-Resolution Shadows + Unified Geometry (+ optional MSAA Resolve) + Semantic Screen-Space Passes ---
        renderGraph.BeginGraph();
        var rgExportHdr = renderGraph.ImportTexture(exportHdr.Name, exportHdr.Resource, exportHdr.State, ResourceStates.PixelShaderResource,
            renderWidth, renderHeight, exportHdr.Format, rtv: exportHdr.Handle);
        RgTextureHandle? rgExportVel = exportVel is not null
            ? renderGraph.ImportTexture(exportVel.Name, exportVel.Resource, exportVel.State, D3D12TemporalInputs.ShaderReadState,
                renderWidth, renderHeight, exportVel.Format, rtv: exportVel.Handle)
            : null;
        RgTextureHandle? rgExportSemantic = exportSemantic is not null
            ? renderGraph.ImportTexture(exportSemantic.Name, exportSemantic.Resource, exportSemantic.State, ResourceStates.PixelShaderResource,
                renderWidth, renderHeight, exportSemantic.Format, rtv: exportSemantic.Handle)
            : null;

        var chain = AddRenderResPassChain(
            context, frame, in frameCtx, vertexBuffer, indexBuffer, preparedSky, depthRimOptions,
            d => localSceneDraws += d, d => localPostDraws += d, onNativeShadowDraws,
            exportHdrOverride: rgExportHdr, exportVelocityOverride: rgExportVel, exportSemanticOverride: rgExportSemantic);

        // Extract typed R8_UNorm Reactive Mask + R32_Float DeviceDepth for TAA / FSR2 / XeSS / BeforePostProcess depth hooks.
        if (needDepthExport && exportReactive is not null && exportDepthR32 is not null)
        {
            var rgExportReactive = renderGraph.ImportTexture(exportReactive.Name, exportReactive.Resource, exportReactive.State,
                D3D12TemporalInputs.ShaderReadState, renderWidth, renderHeight, exportReactive.Format, rtv: exportReactive.Handle);
            var rgExportDepthR32 = renderGraph.ImportTexture(exportDepthR32.Name, exportDepthR32.Resource, exportDepthR32.State,
                needTemporalStreams ? D3D12TemporalInputs.ShaderReadState : ResourceStates.PixelShaderResource,
                renderWidth, renderHeight, exportDepthR32.Format, rtv: exportDepthR32.Handle);
            AddExtractReactiveAndDepthPass(
                "V2.ExtractTemporalInputs", renderWidth, renderHeight,
                chain.Semantic, chain.SceneDepth, Format.R32_Float_X8X24_Typeless,
                rgExportReactive, rgExportDepthR32, chain.GetFrameCbv, d => localPostDraws += d);
        }

        var stats1 = renderGraph.Execute(context);
        exportHdr.Initialized = true; exportHdr.State = ResourceStates.PixelShaderResource;
        if (exportVel is not null) { exportVel.Initialized = true; exportVel.State = D3D12TemporalInputs.ShaderReadState; }
        if (exportReactive is not null) { exportReactive.Initialized = true; exportReactive.State = D3D12TemporalInputs.ShaderReadState; }
        if (exportDepthR32 is not null) { exportDepthR32.Initialized = true; exportDepthR32.State = needTemporalStreams ? D3D12TemporalInputs.ShaderReadState : ResourceStates.PixelShaderResource; }
        if (exportSemantic is not null) { exportSemantic.Initialized = true; exportSemantic.State = ResourceStates.PixelShaderResource; }

        // --- External BeforePostProcess Hook (Render-Res Linear HDR + 1x Scene Depth) ---
        D3D12GpuTarget currentHdrTarget = exportHdr;
        if (beforePostProcessHook is not null)
        {
            currentHdrTarget = beforePostProcessHook(currentHdrTarget, exportDepthR32!);
            onChannelRecorded?.Invoke("modern-v2:before-postprocess-hdr", currentHdrTarget);
            if (needTemporalStreams && exportDepthR32 is not null)
                context.Transition(exportDepthR32, D3D12TemporalInputs.ShaderReadState);
        }

        // --- External Linear FP16 HDR TAA / FSR2 / XeSS / RenderScale ---
        if (hdrUpscaleOrTaa is not null)
        {
            var temporalInputs = new D3D12TemporalInputs(exportDepthR32!.Resource, exportVel!.Resource, renderWidth, renderHeight)
            {
                ReactiveMask = exportReactive!.Resource,
            };
            currentHdrTarget = hdrUpscaleOrTaa(currentHdrTarget, temporalInputs);
            onChannelRecorded?.Invoke("modern-v2:hdr-temporal-or-scale", currentHdrTarget);
        }

        // --- External BeforeBloom Hook (Display-Res Linear HDR) ---
        if (beforeBloomHook is not null)
        {
            currentHdrTarget = beforeBloomHook(currentHdrTarget);
            onChannelRecorded?.Invoke("modern-v2:before-bloom-hdr", currentHdrTarget);
        }

        // --- Graph 2: Display-Resolution Linear HDR Diffusion/Bloom -> Exposure + Color-Preserving ToneMapping -> sRGB ---
        var displayFrameCb = chain.GetActiveFrameCb();
        displayFrameCb.ViewportMetrics = new Vector4(displayWidth, displayHeight, 1f / displayWidth, 1f / displayHeight);
        ulong displayFrameCbv = context.UploadConstants(displayFrameCb);
        var stats2 = ExecuteDisplayPostGraph(
            context, currentHdrTarget, exportSemantic, displayOutput, displayWidth, displayHeight,
            frameCtx.Options.ToneMapping, frameCtx.TotalExposureEv,
            diffusionOptions, bloomOptions, toneCurveOptions, straightAlphaMode,
            () => displayFrameCbv, d => localPostDraws += d);

        sceneDraws += localSceneDraws;
        postDraws += localPostDraws;
        return CombineRenderGraphStatistics(stats1, stats2);
    }

    private RgExecutionStatistics ExecuteDisplayPostGraph(
        D3D12RecordingContext context, D3D12GpuTarget displayHdrInput, D3D12GpuTarget? semanticMaskInput,
        D3D12GpuTarget displayOutput, int displayWidth, int displayHeight,
        ModernV2ToneMappingMode toneMapMode, float totalExposureEv,
        D3D12DiffusionOptions? diffusionOptions, D3D12BloomOptions? bloomOptions,
        D3D12ToneCurveOptions? toneCurveOptions, int straightAlphaMode,
        Func<ulong> getFrameCbv, Action<int> addPostDraws)
    {
        renderGraph.BeginGraph();
        var rgDisplayHdrIn = renderGraph.ImportTexture(
            displayHdrInput.Name, displayHdrInput.Resource, displayHdrInput.State, ResourceStates.PixelShaderResource,
            displayWidth, displayHeight, displayHdrInput.Format, rtv: displayHdrInput.Handle);
        var rgDisplayOut = renderGraph.ImportTexture(
            displayOutput.Name, displayOutput.Resource, displayOutput.State, ResourceStates.RenderTarget,
            displayWidth, displayHeight, displayOutput.Format, rtv: displayOutput.Handle);
        var rgSemanticIn = semanticMaskInput is not null
            ? renderGraph.ImportTexture(
                semanticMaskInput.Name, semanticMaskInput.Resource, semanticMaskInput.State, ResourceStates.PixelShaderResource,
                semanticMaskInput.Width, semanticMaskInput.Height, semanticMaskInput.Format, rtv: semanticMaskInput.Handle)
            : RgTextureHandle.Invalid;

        AddDisplayPostChain(
            displayWidth, displayHeight, rgDisplayHdrIn, rgSemanticIn, rgDisplayOut, displayOutput.Format,
            toneMapMode, totalExposureEv, diffusionOptions, bloomOptions, toneCurveOptions, straightAlphaMode,
            getFrameCbv, addPostDraws);

        var stats = renderGraph.Execute(context);
        displayHdrInput.State = ResourceStates.PixelShaderResource;
        if (semanticMaskInput is not null) semanticMaskInput.State = ResourceStates.PixelShaderResource;
        displayOutput.State = ResourceStates.RenderTarget;
        return stats;
    }

    private RenderResPassChainResult AddRenderResPassChain(
        D3D12RecordingContext context, OriginalFrameScene frame, in PreparedFrameContext frameCtx,
        ID3D12Resource? vertexBuffer, ID3D12Resource? indexBuffer,
        D3D12SkyEnvironmentPass.PreparedSky? preparedSky, D3D12DepthRimOptions? depthRimOptions,
        Action<int> addSceneDraws, Action<int> addPostDraws, Action<int>? onNativeShadowDraws = null,
        RgTextureHandle? exportHdrOverride = null, RgTextureHandle? exportVelocityOverride = null,
        RgTextureHandle? exportSemanticOverride = null)
    {
        var (rgHdrA, rgNormal, rgVelocityTransient, rgSemanticTransient, rgSceneDepth, rgPcsm, rgCsm, rgHairDepth, rgNativeShadow) =
            DeclareRenderResResources(in frameCtx);

        var rgVelocity = exportVelocityOverride is { IsValid: true } expVel ? expVel : rgVelocityTransient;
        var rgSemantic = exportSemanticOverride is { IsValid: true } expSem ? expSem : rgSemanticTransient;

        bool hasExportHdr = exportHdrOverride is { IsValid: true };
        bool needsPostTarget = frameCtx.SsaoActive || frameCtx.DepthRimActive;
        var baseHdrTarget = (!hasExportHdr || needsPostTarget) ? rgHdrA : exportHdrOverride!.Value;

        // Shared mutable state captured across passes executed strictly sequentially by RenderGraph.
        var activeFrameCb = frameCtx.BaseFrameCb;
        ulong activeFrameCbv = context.UploadConstants(activeFrameCb);
        var prepared = frameCtx.Prepared;

        void RefreshFrameCb(uint pSrv, uint c0, uint c1, uint c2, uint hSrv, uint nSrv)
        {
            PatchShadowFrameConstants(ref activeFrameCb, prepared, pSrv, c0, c1, c2, hSrv, nSrv);
            activeFrameCbv = context.UploadConstants(activeFrameCb);
        }

        // M3 Shadow Passes (PCSM + CSM + Hair Depth Pre-Pass + Native Scene Light Atlas)
        AddShadowAndHairDepthPasses(
            frame, in frameCtx, vertexBuffer, indexBuffer,
            rgPcsm, rgCsm, rgHairDepth, rgNativeShadow,
            () => activeFrameCbv, addSceneDraws, onNativeShadowDraws);

        // Clear + Sky + Opaque Base + Ground Shadow + Pre-Outline + Contact Shadow + Translucent + Eye-over-Hair (+ optional MSAA Resolve)
        AddGeometryAndSkyWithOptionalMsaa(
            frame, in frameCtx, vertexBuffer, indexBuffer, preparedSky,
            baseHdrTarget, rgNormal, rgVelocity, rgSemantic, rgSceneDepth, rgPcsm, rgCsm, rgHairDepth, rgNativeShadow,
            RefreshFrameCb, () => activeFrameCbv, addSceneDraws, addPostDraws);

        // Screen-Space Linear HDR Passes (Semantic-Masked SSAO -> Semantic-Masked DepthRim)
        RgTextureHandle currentHdr = !hasExportHdr
            ? AddLinearScreenSpacePasses(
                frame, in frameCtx, depthRimOptions, baseHdrTarget, rgSceneDepth, rgNormal, rgSemantic,
                () => activeFrameCbv, addPostDraws)
            : needsPostTarget
                ? AddLinearScreenSpacePasses(
                    frame, in frameCtx, depthRimOptions, baseHdrTarget, rgSceneDepth, rgNormal, rgSemantic,
                    () => activeFrameCbv, addPostDraws, finalOutputOverride: exportHdrOverride!.Value)
                : exportHdrOverride!.Value;

        return new RenderResPassChainResult(
            currentHdr, rgSemantic, rgSceneDepth, () => activeFrameCbv, () => activeFrameCb);
    }

    private void AddDisplayPostChain(
        int width, int height, RgTextureHandle hdrInput, RgTextureHandle semanticMask,
        RgTextureHandle displaySrgbOut, Format displayFormat, ModernV2ToneMappingMode toneMapMode,
        float totalExposureEv, D3D12DiffusionOptions? diffusionOptions, D3D12BloomOptions? bloomOptions,
        D3D12ToneCurveOptions? toneCurveOptions, int straightAlphaMode,
        Func<ulong> getFrameCbv, Action<int> addPostDraws)
    {
        var currentHdr = hdrInput;
        if (diffusionOptions is { IsActive: true })
            currentHdr = AddHdrDiffusionPasses(width, height, currentHdr, diffusionOptions, getFrameCbv, addPostDraws);
        if (bloomOptions is { IsActive: true })
            currentHdr = AddHdrBloomPasses(width, height, currentHdr, semanticMask, bloomOptions, getFrameCbv, addPostDraws);
        AddToneMappingPass(
            width, height, currentHdr, displaySrgbOut, displayFormat,
            toneMapMode, totalExposureEv, toneCurveOptions, straightAlphaMode, getFrameCbv, addPostDraws);
    }

    private (RgTextureHandle Hdr, RgTextureHandle Normal, RgTextureHandle Velocity, RgTextureHandle Semantic, RgTextureHandle Depth)
        DeclareGBufferTextures(string prefix, int width, int height, Color4 bgClearColor, int sampleCount = 1, bool includeHdrAndDepth = true)
    {
        var rgHdr = includeHdrAndDepth
            ? renderGraph.CreateTransientTexture(new RgTextureDesc(
                $"{prefix}HdrColor{(sampleCount > 1 ? "" : "A")}", width, height, Format.R16G16B16A16_Float,
                ResourceFlags.AllowRenderTarget, OptimizedClearValue: new ClearValue(Format.R16G16B16A16_Float, bgClearColor), SampleCount: sampleCount))
            : RgTextureHandle.Invalid;
        var rgNormal = renderGraph.CreateTransientTexture(new RgTextureDesc(
            $"{prefix}WorldNormal", width, height, Format.R16G16B16A16_Float,
            ResourceFlags.AllowRenderTarget, OptimizedClearValue: new ClearValue(Format.R16G16B16A16_Float, new Color4(0f, 0f, 0f, 0f)), SampleCount: sampleCount));
        var rgVelocity = renderGraph.CreateTransientTexture(new RgTextureDesc(
            $"{prefix}Velocity", width, height, Format.R32G32_Float,
            ResourceFlags.AllowRenderTarget, OptimizedClearValue: new ClearValue(Format.R32G32_Float, new Color4(0f, 0f, 0f, 0f)), SampleCount: sampleCount));
        var rgSemantic = renderGraph.CreateTransientTexture(new RgTextureDesc(
            $"{prefix}SemanticMask", width, height, Format.R8G8B8A8_UNorm,
            ResourceFlags.AllowRenderTarget, OptimizedClearValue: new ClearValue(Format.R8G8B8A8_UNorm, new Color4(0f, 0f, 0f, 0f)), SampleCount: sampleCount));
        var rgDepth = includeHdrAndDepth
            ? renderGraph.CreateTransientTexture(new RgTextureDesc(
                $"{prefix}SceneDepthStencil", width, height, Format.R32G8X24_Typeless,
                ResourceFlags.AllowDepthStencil, OptimizedClearValue: new ClearValue(Format.D32_Float_S8X24_UInt, new DepthStencilValue(0f, 0)),
                DsvFormat: Format.D32_Float_S8X24_UInt, SrvFormat: Format.R32_Float_X8X24_Typeless, SampleCount: sampleCount))
            : RgTextureHandle.Invalid;
        return (rgHdr, rgNormal, rgVelocity, rgSemantic, rgDepth);
    }

    private (RgTextureHandle HdrA, RgTextureHandle Normal, RgTextureHandle Velocity, RgTextureHandle Semantic,
        RgTextureHandle SceneDepth, RgTextureHandle Pcsm, RgTextureHandle[] Csm, RgTextureHandle HairDepth, RgTextureHandle NativeShadow)
        DeclareRenderResResources(in PreparedFrameContext frameCtx, bool includeHdrAndDepth = true, string prefix = "V2.")
    {
        int width = frameCtx.RenderWidth;
        int height = frameCtx.RenderHeight;
        var prepared = frameCtx.Prepared;
        var (rgHdrA, rgNormal, rgVelocity, rgSemantic, rgSceneDepth) =
            DeclareGBufferTextures(prefix, width, height, frameCtx.BgClearColor, sampleCount: 1, includeHdrAndDepth: includeHdrAndDepth);

        var depth32Clear = new ClearValue(Format.D32_Float, new DepthStencilValue(1f, 0));
        var hairDepthClear = new ClearValue(Format.D32_Float, new DepthStencilValue(0f, 0));

        var rgPcsm = frameCtx.PcsmActive
            ? renderGraph.CreateTransientTexture(new RgTextureDesc(
                $"{prefix}PCSM", prepared.Pcsm!.Resolution, prepared.Pcsm.Resolution, Format.R32_Typeless,
                ResourceFlags.AllowDepthStencil, OptimizedClearValue: depth32Clear, DsvFormat: Format.D32_Float, SrvFormat: Format.R32_Float))
            : RgTextureHandle.Invalid;

        var rgCsm = new RgTextureHandle[3] { RgTextureHandle.Invalid, RgTextureHandle.Invalid, RgTextureHandle.Invalid };
        for (int c = 0; c < frameCtx.CsmCascadeCount; c++)
        {
            rgCsm[c] = renderGraph.CreateTransientTexture(new RgTextureDesc(
                $"{prefix}SceneCSM.{c}", prepared.Csm!.Resolution, prepared.Csm.Resolution, Format.R32_Typeless,
                ResourceFlags.AllowDepthStencil, OptimizedClearValue: depth32Clear, DsvFormat: Format.D32_Float, SrvFormat: Format.R32_Float));
        }

        var rgHairDepth = frameCtx.HairDepthActive
            ? renderGraph.CreateTransientTexture(new RgTextureDesc(
                $"{prefix}HairDepthPrePass", width, height, Format.R32_Typeless,
                ResourceFlags.AllowDepthStencil, OptimizedClearValue: hairDepthClear, DsvFormat: Format.D32_Float, SrvFormat: Format.R32_Float))
            : RgTextureHandle.Invalid;

        var rgNativeShadow = frameCtx.NativeShadowActive
            ? renderGraph.CreateTransientTexture(new RgTextureDesc(
                $"{prefix}NativeLightShadowAtlas", prepared.NativeShadowAtlasLayout.Width, prepared.NativeShadowAtlasLayout.Height,
                Format.R32_Typeless, ResourceFlags.AllowDepthStencil, OptimizedClearValue: depth32Clear,
                DsvFormat: Format.D32_Float, SrvFormat: Format.R32_Float))
            : RgTextureHandle.Invalid;

        return (rgHdrA, rgNormal, rgVelocity, rgSemantic, rgSceneDepth, rgPcsm, rgCsm, rgHairDepth, rgNativeShadow);
    }

    private static void WriteGeometryMrts(
        RgPassBuilder b, RgTextureHandle rgHdr, RgTextureHandle rgNormal, RgTextureHandle rgVelocity, RgTextureHandle rgSemantic)
    {
        b.Write(rgHdr, RgResourceUsage.RenderTarget);
        b.Write(rgNormal, RgResourceUsage.RenderTarget);
        b.Write(rgVelocity, RgResourceUsage.RenderTarget);
        b.Write(rgSemantic, RgResourceUsage.RenderTarget);
    }

    private static CpuDescriptorHandle[] GetGeometryRtvs(
        RgPassContext ctx, RgTextureHandle rgHdr, RgTextureHandle rgNormal, RgTextureHandle rgVelocity, RgTextureHandle rgSemantic) =>
        [ctx.GetRtv(rgHdr), ctx.GetRtv(rgNormal), ctx.GetRtv(rgVelocity), ctx.GetRtv(rgSemantic)];

    private static void DeclareShadowReads(
        RgPassBuilder b, RgTextureHandle rgPcsm, RgTextureHandle[] rgCsm, RgTextureHandle rgHairDepth, RgTextureHandle rgNativeShadow,
        bool pcsmActive, int csmCascadeCount, bool hairDepthActive, bool nativeShadowActive)
    {
        if (pcsmActive && rgPcsm.IsValid) b.Read(rgPcsm, RgResourceUsage.PixelShaderRead);
        for (int c = 0; c < csmCascadeCount; c++)
            if (rgCsm[c].IsValid) b.Read(rgCsm[c], RgResourceUsage.PixelShaderRead);
        if (hairDepthActive && rgHairDepth.IsValid) b.Read(rgHairDepth, RgResourceUsage.PixelShaderRead);
        if (nativeShadowActive && rgNativeShadow.IsValid) b.Read(rgNativeShadow, RgResourceUsage.PixelShaderRead);
    }

    private (uint Pcsm, uint Csm0, uint Csm1, uint Csm2, uint HairDepth, uint NativeShadow) AllocateShadowSrvs(
        RgPassContext ctx, RgTextureHandle rgPcsm, RgTextureHandle[] rgCsm, RgTextureHandle rgHairDepth, RgTextureHandle rgNativeShadow,
        bool pcsmActive, int csmCascadeCount, bool hairDepthActive, bool nativeShadowActive) => (
            (pcsmActive && rgPcsm.IsValid) ? bindless.AllocateTex2DSrv(ctx.GetResource(rgPcsm), Format.R32_Float) : uint.MaxValue,
            (csmCascadeCount > 0 && rgCsm[0].IsValid) ? bindless.AllocateTex2DSrv(ctx.GetResource(rgCsm[0]), Format.R32_Float) : uint.MaxValue,
            (csmCascadeCount > 1 && rgCsm[1].IsValid) ? bindless.AllocateTex2DSrv(ctx.GetResource(rgCsm[1]), Format.R32_Float) : uint.MaxValue,
            (csmCascadeCount > 2 && rgCsm[2].IsValid) ? bindless.AllocateTex2DSrv(ctx.GetResource(rgCsm[2]), Format.R32_Float) : uint.MaxValue,
            (hairDepthActive && rgHairDepth.IsValid) ? bindless.AllocateTex2DSrv(ctx.GetResource(rgHairDepth), Format.R32_Float) : uint.MaxValue,
            (nativeShadowActive && rgNativeShadow.IsValid) ? bindless.AllocateTex2DSrv(ctx.GetResource(rgNativeShadow), Format.R32_Float) : uint.MaxValue);
}
