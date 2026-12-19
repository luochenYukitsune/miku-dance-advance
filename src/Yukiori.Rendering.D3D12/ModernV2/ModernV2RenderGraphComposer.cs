// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Rendering.D3D12.ModernV2.Passes;
using Yukiori.Rendering.D3D12.ModernV2.RenderGraph;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Yukiori.Rendering.D3D12.ModernV2;

/// <summary>Result handles and frame-constant accessors produced by the render-resolution Modern V2 pass chain.</summary>
internal readonly record struct ModernV2RenderResPassChainResult(
    RgTextureHandle HdrColor,
    RgTextureHandle Semantic,
    RgTextureHandle SceneDepth,
    Func<ulong> GetFrameCbv,
    Func<ModernV2FrameConstants> GetActiveFrameCb);

/// <summary>Transient G-Buffer and depth-stencil handles declared for a Modern V2 geometry pass.</summary>
internal readonly record struct ModernV2GBufferHandles(
    RgTextureHandle Hdr,
    RgTextureHandle Normal,
    RgTextureHandle Velocity,
    RgTextureHandle Semantic,
    RgTextureHandle Depth);

/// <summary>Transient render-resolution color, G-Buffer, depth, and shadow-map handles for a Modern V2 frame.</summary>
internal readonly record struct ModernV2RenderResHandles(
    RgTextureHandle HdrA,
    RgTextureHandle Normal,
    RgTextureHandle Velocity,
    RgTextureHandle Semantic,
    RgTextureHandle SceneDepth,
    RgTextureHandle Pcsm,
    RgTextureHandle[] Csm,
    RgTextureHandle HairDepth,
    RgTextureHandle NativeShadow);

/// <summary>Bindless SRV indices for active Modern V2 shadow maps and hair depth pre-pass.</summary>
internal readonly record struct ModernV2ShadowSrvBindings(
    uint Pcsm,
    uint Csm0,
    uint Csm1,
    uint Csm2,
    uint HairDepth,
    uint NativeShadow);

/// <summary>
/// Composes and executes Modern V2 RenderGraph DAGs and individual shadow, geometry, screen-space,
/// bloom/diffusion, and tone-mapping pass chains with explicit collaborator dependencies.
/// </summary>
internal sealed class ModernV2RenderGraphComposer
{
    private readonly D3D12GpuRuntime runtime;
    private readonly ModernV2RenderGraph renderGraph;
    private readonly ModernV2Bindless bindless;
    private readonly ModernV2GeometryPasses geometryPasses;
    private readonly ModernV2PostPasses postPasses;

    internal ModernV2RenderGraphComposer(
        D3D12GpuRuntime runtime,
        ModernV2RenderGraph renderGraph,
        ModernV2Bindless bindless,
        ModernV2GeometryPasses geometryPasses,
        ModernV2PostPasses postPasses)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(renderGraph);
        ArgumentNullException.ThrowIfNull(bindless);
        ArgumentNullException.ThrowIfNull(geometryPasses);
        ArgumentNullException.ThrowIfNull(postPasses);
        this.runtime = runtime;
        this.renderGraph = renderGraph;
        this.bindless = bindless;
        this.geometryPasses = geometryPasses;
        this.postPasses = postPasses;
    }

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

    internal static void WriteGeometryMrts(
        RgPassBuilder b,
        RgTextureHandle rgHdr,
        RgTextureHandle rgNormal,
        RgTextureHandle rgVelocity,
        RgTextureHandle rgSemantic)
    {
        b.Write(rgHdr, RgResourceUsage.RenderTarget);
        b.Write(rgNormal, RgResourceUsage.RenderTarget);
        b.Write(rgVelocity, RgResourceUsage.RenderTarget);
        b.Write(rgSemantic, RgResourceUsage.RenderTarget);
    }

    internal static CpuDescriptorHandle[] GetGeometryRtvs(
        RgPassContext ctx,
        RgTextureHandle rgHdr,
        RgTextureHandle rgNormal,
        RgTextureHandle rgVelocity,
        RgTextureHandle rgSemantic) =>
        [ctx.GetRtv(rgHdr), ctx.GetRtv(rgNormal), ctx.GetRtv(rgVelocity), ctx.GetRtv(rgSemantic)];

    internal static void DeclareShadowReads(
        RgPassBuilder b,
        RgTextureHandle rgPcsm,
        RgTextureHandle[] rgCsm,
        RgTextureHandle rgHairDepth,
        RgTextureHandle rgNativeShadow,
        bool pcsmActive,
        int csmCascadeCount,
        bool hairDepthActive,
        bool nativeShadowActive)
    {
        if (pcsmActive && rgPcsm.IsValid) b.Read(rgPcsm, RgResourceUsage.PixelShaderRead);
        for (int c = 0; c < csmCascadeCount; c++)
            if (rgCsm[c].IsValid) b.Read(rgCsm[c], RgResourceUsage.PixelShaderRead);
        if (hairDepthActive && rgHairDepth.IsValid) b.Read(rgHairDepth, RgResourceUsage.PixelShaderRead);
        if (nativeShadowActive && rgNativeShadow.IsValid) b.Read(rgNativeShadow, RgResourceUsage.PixelShaderRead);
    }

    internal ModernV2ShadowSrvBindings AllocateShadowSrvs(
        RgPassContext ctx,
        RgTextureHandle rgPcsm,
        RgTextureHandle[] rgCsm,
        RgTextureHandle rgHairDepth,
        RgTextureHandle rgNativeShadow,
        bool pcsmActive,
        int csmCascadeCount,
        bool hairDepthActive,
        bool nativeShadowActive) => new(
            Pcsm: (pcsmActive && rgPcsm.IsValid) ? bindless.AllocateTex2DSrv(ctx.GetResource(rgPcsm), Format.R32_Float) : uint.MaxValue,
            Csm0: (csmCascadeCount > 0 && rgCsm[0].IsValid) ? bindless.AllocateTex2DSrv(ctx.GetResource(rgCsm[0]), Format.R32_Float) : uint.MaxValue,
            Csm1: (csmCascadeCount > 1 && rgCsm[1].IsValid) ? bindless.AllocateTex2DSrv(ctx.GetResource(rgCsm[1]), Format.R32_Float) : uint.MaxValue,
            Csm2: (csmCascadeCount > 2 && rgCsm[2].IsValid) ? bindless.AllocateTex2DSrv(ctx.GetResource(rgCsm[2]), Format.R32_Float) : uint.MaxValue,
            HairDepth: (hairDepthActive && rgHairDepth.IsValid) ? bindless.AllocateTex2DSrv(ctx.GetResource(rgHairDepth), Format.R32_Float) : uint.MaxValue,
            NativeShadow: (nativeShadowActive && rgNativeShadow.IsValid) ? bindless.AllocateTex2DSrv(ctx.GetResource(rgNativeShadow), Format.R32_Float) : uint.MaxValue);

    internal RgExecutionStatistics ExecuteUnifiedSingleGraph(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        in ModernV2PreparedFrameContext frameCtx,
        D3D12GpuTarget displayOutput,
        ID3D12Resource? vertexBuffer,
        ID3D12Resource? indexBuffer,
        D3D12SkyEnvironmentPass.PreparedSky? preparedSky,
        D3D12DepthRimOptions? depthRimOptions,
        D3D12BloomOptions? bloomOptions,
        D3D12ToneCurveOptions? toneCurveOptions,
        D3D12DiffusionOptions? diffusionOptions,
        int straightAlphaMode,
        ref int sceneDraws,
        ref int postDraws,
        Action<int>? onNativeShadowDraws = null)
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

    internal RgExecutionStatistics ExecuteSplitExternalGraphs(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        in ModernV2PreparedFrameContext frameCtx,
        D3D12GpuTarget displayOutput,
        int displayWidth,
        int displayHeight,
        ID3D12Resource? vertexBuffer,
        ID3D12Resource? indexBuffer,
        D3D12SkyEnvironmentPass.PreparedSky? preparedSky,
        D3D12DepthRimOptions? depthRimOptions,
        D3D12BloomOptions? bloomOptions,
        D3D12ToneCurveOptions? toneCurveOptions,
        D3D12DiffusionOptions? diffusionOptions,
        ModernV2HdrUpscaleCallback? hdrUpscaleOrTaa,
        Func<D3D12GpuTarget, D3D12GpuTarget, D3D12GpuTarget>? beforePostProcessHook,
        Func<D3D12GpuTarget, D3D12GpuTarget>? beforeBloomHook,
        int straightAlphaMode,
        ref int sceneDraws,
        ref int postDraws,
        Action<string, D3D12GpuTarget>? onChannelRecorded,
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

    internal RgExecutionStatistics ExecuteDisplayPostGraph(
        D3D12RecordingContext context,
        D3D12GpuTarget displayHdrInput,
        D3D12GpuTarget? semanticMaskInput,
        D3D12GpuTarget displayOutput,
        int displayWidth,
        int displayHeight,
        ModernV2ToneMappingMode toneMapMode,
        float totalExposureEv,
        D3D12DiffusionOptions? diffusionOptions,
        D3D12BloomOptions? bloomOptions,
        D3D12ToneCurveOptions? toneCurveOptions,
        int straightAlphaMode,
        Func<ulong> getFrameCbv,
        Action<int> addPostDraws)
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

    internal ModernV2RenderResPassChainResult AddRenderResPassChain(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        in ModernV2PreparedFrameContext frameCtx,
        ID3D12Resource? vertexBuffer,
        ID3D12Resource? indexBuffer,
        D3D12SkyEnvironmentPass.PreparedSky? preparedSky,
        D3D12DepthRimOptions? depthRimOptions,
        Action<int> addSceneDraws,
        Action<int> addPostDraws,
        Action<int>? onNativeShadowDraws = null,
        RgTextureHandle? exportHdrOverride = null,
        RgTextureHandle? exportVelocityOverride = null,
        RgTextureHandle? exportSemanticOverride = null)
    {
        var resources = DeclareRenderResResources(in frameCtx);

        var rgVelocity = exportVelocityOverride is { IsValid: true } expVel ? expVel : resources.Velocity;
        var rgSemantic = exportSemanticOverride is { IsValid: true } expSem ? expSem : resources.Semantic;

        bool hasExportHdr = exportHdrOverride is { IsValid: true };
        bool needsPostTarget = frameCtx.SsaoActive || frameCtx.DepthRimActive;
        var baseHdrTarget = (!hasExportHdr || needsPostTarget) ? resources.HdrA : exportHdrOverride!.Value;

        // Shared mutable state captured across passes executed strictly sequentially by RenderGraph.
        var activeFrameCb = frameCtx.BaseFrameCb;
        ulong activeFrameCbv = context.UploadConstants(activeFrameCb);
        var prepared = frameCtx.Prepared;

        void RefreshFrameCb(ModernV2ShadowSrvBindings srvs)
        {
            ModernV2FrameConstantsBuilder.PatchShadowFrameConstants(ref activeFrameCb, prepared, in srvs);
            activeFrameCbv = context.UploadConstants(activeFrameCb);
        }

        // M3 Shadow Passes (PCSM + CSM + Hair Depth Pre-Pass + Native Scene Light Atlas)
        AddShadowAndHairDepthPasses(
            frame, in frameCtx, vertexBuffer, indexBuffer,
            resources.Pcsm, resources.Csm, resources.HairDepth, resources.NativeShadow,
            () => activeFrameCbv, addSceneDraws, onNativeShadowDraws);

        // Clear + Sky + Opaque Base + Ground Shadow + Pre-Outline + Contact Shadow + Translucent + Eye-over-Hair (+ optional MSAA Resolve)
        AddGeometryAndSkyWithOptionalMsaa(
            frame, in frameCtx, vertexBuffer, indexBuffer, preparedSky,
            baseHdrTarget, resources.Normal, rgVelocity, rgSemantic, resources.SceneDepth,
            resources.Pcsm, resources.Csm, resources.HairDepth, resources.NativeShadow,
            RefreshFrameCb, () => activeFrameCbv, addSceneDraws, addPostDraws);

        // Screen-Space Linear HDR Passes (Semantic-Masked SSAO -> Semantic-Masked DepthRim)
        RgTextureHandle currentHdr = !hasExportHdr
            ? AddLinearScreenSpacePasses(
                frame, in frameCtx, depthRimOptions, baseHdrTarget, resources.SceneDepth, resources.Normal, rgSemantic,
                () => activeFrameCbv, addPostDraws)
            : needsPostTarget
                ? AddLinearScreenSpacePasses(
                    frame, in frameCtx, depthRimOptions, baseHdrTarget, resources.SceneDepth, resources.Normal, rgSemantic,
                    () => activeFrameCbv, addPostDraws, finalOutputOverride: exportHdrOverride!.Value)
                : exportHdrOverride!.Value;

        return new ModernV2RenderResPassChainResult(
            currentHdr, rgSemantic, resources.SceneDepth, () => activeFrameCbv, () => activeFrameCb);
    }

    internal ModernV2RenderResHandles DeclareRenderResResources(
        in ModernV2PreparedFrameContext frameCtx,
        bool includeHdrAndDepth = true,
        string prefix = "V2.")
    {
        int width = frameCtx.RenderWidth;
        int height = frameCtx.RenderHeight;
        var prepared = frameCtx.Prepared;
        var gbuffer = DeclareGBufferTextures(prefix, width, height, frameCtx.BgClearColor, sampleCount: 1, includeHdrAndDepth: includeHdrAndDepth);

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

        return new ModernV2RenderResHandles(
            gbuffer.Hdr, gbuffer.Normal, gbuffer.Velocity, gbuffer.Semantic, gbuffer.Depth,
            rgPcsm, rgCsm, rgHairDepth, rgNativeShadow);
    }

    internal void AddShadowAndHairDepthPasses(
        OriginalFrameScene frame,
        in ModernV2PreparedFrameContext frameCtx,
        ID3D12Resource? vertexBuffer,
        ID3D12Resource? indexBuffer,
        RgTextureHandle rgPcsm,
        RgTextureHandle[] rgCsm,
        RgTextureHandle rgHairDepth,
        RgTextureHandle rgNativeShadow,
        Func<ulong> getFrameCbv,
        Action<int> addSceneDraws,
        Action<int>? onNativeShadowDraws = null)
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

    // Modulate the opaque HDR samples before any transparent color is blended into them.
    internal void AddOpaqueContactShadowPass(
        int width,
        int height,
        int sampleCount,
        ModernV2ShadowOptions shadows,
        RgTextureHandle rgHdr,
        RgTextureHandle rgSceneDepth,
        RgTextureHandle rgNormal,
        RgTextureHandle rgSemantic,
        Func<ulong> getFrameCbv,
        Action<int> addPostDraws)
    {
        if (!ModernV2FrameConstantsBuilder.IsContactShadowEnabled(shadows))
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

    internal RgTextureHandle AddLinearScreenSpacePasses(
        OriginalFrameScene frame,
        in ModernV2PreparedFrameContext frameCtx,
        D3D12DepthRimOptions? depthRimOptions,
        RgTextureHandle currentHdr,
        RgTextureHandle rgSceneDepth,
        RgTextureHandle rgNormal,
        RgTextureHandle rgSemantic,
        Func<ulong> getFrameCbv,
        Action<int> addPostDraws,
        RgTextureHandle? finalOutputOverride = null)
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

    internal void AddExtractReactiveAndDepthPass(
        string passName,
        int width,
        int height,
        RgTextureHandle rgSemantic,
        RgTextureHandle rgSceneDepth,
        Format depthSrvFormat,
        RgTextureHandle rgReactiveOut,
        RgTextureHandle rgDepthOut,
        Func<ulong> getFrameCbv,
        Action<int>? addPostDraws,
        ID3D12Resource? fallbackSemantic = null)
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

    private void AddDisplayPostChain(
        int width,
        int height,
        RgTextureHandle hdrInput,
        RgTextureHandle semanticMask,
        RgTextureHandle displaySrgbOut,
        Format displayFormat,
        ModernV2ToneMappingMode toneMapMode,
        float totalExposureEv,
        D3D12DiffusionOptions? diffusionOptions,
        D3D12BloomOptions? bloomOptions,
        D3D12ToneCurveOptions? toneCurveOptions,
        int straightAlphaMode,
        Func<ulong> getFrameCbv,
        Action<int> addPostDraws)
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

    private ModernV2GBufferHandles DeclareGBufferTextures(
        string prefix,
        int width,
        int height,
        Color4 bgClearColor,
        int sampleCount = 1,
        bool includeHdrAndDepth = true)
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
        return new ModernV2GBufferHandles(rgHdr, rgNormal, rgVelocity, rgSemantic, rgDepth);
    }

    private void AddGeometryAndSkyWithOptionalMsaa(
        OriginalFrameScene frame,
        in ModernV2PreparedFrameContext frameCtx,
        ID3D12Resource? vertexBuffer,
        ID3D12Resource? indexBuffer,
        D3D12SkyEnvironmentPass.PreparedSky? preparedSky,
        RgTextureHandle rgHdrColor1x,
        RgTextureHandle rgNormal1x,
        RgTextureHandle rgVelocity1x,
        RgTextureHandle rgSemantic1x,
        RgTextureHandle rgSceneDepth1x,
        RgTextureHandle rgPcsm,
        RgTextureHandle[] rgCsm,
        RgTextureHandle rgHairDepth,
        RgTextureHandle rgNativeShadow,
        Action<ModernV2ShadowSrvBindings> bindShadowSrvs,
        Func<ulong> getFrameCbv,
        Action<int> addSceneDraws,
        Action<int> addPostDraws)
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
        var msaa = DeclareGBufferTextures("V2.Msaa", width, height, frameCtx.BgClearColor, sampleCount: msaaSamples);

        AddGeometryAndSkyPasses(
            frame, in frameCtx, vertexBuffer, indexBuffer, preparedSky, sampleCount: msaaSamples,
            msaa.Hdr, msaa.Normal, msaa.Velocity, msaa.Semantic, msaa.Depth,
            rgPcsm, rgCsm, rgHairDepth, rgNativeShadow,
            bindShadowSrvs, getFrameCbv, addSceneDraws, addPostDraws);

        renderGraph.AddPass("V2.ResolveMsaa",
            b =>
            {
                b.Read(msaa.Hdr, RgResourceUsage.PixelShaderRead);
                b.Read(msaa.Normal, RgResourceUsage.PixelShaderRead);
                b.Read(msaa.Velocity, RgResourceUsage.PixelShaderRead);
                b.Read(msaa.Semantic, RgResourceUsage.PixelShaderRead);
                b.Read(msaa.Depth, RgResourceUsage.PixelShaderRead);
                WriteGeometryMrts(b, rgHdrColor1x, rgNormal1x, rgVelocity1x, rgSemantic1x);
                b.Write(rgSceneDepth1x, RgResourceUsage.DepthWrite);
            },
            ctx =>
            {
                uint cSrv = bindless.AllocateTex2DMsSrv(ctx.GetResource(msaa.Hdr), Format.R16G16B16A16_Float);
                uint nSrv = bindless.AllocateTex2DMsSrv(ctx.GetResource(msaa.Normal), Format.R16G16B16A16_Float);
                uint vSrv = bindless.AllocateTex2DMsSrv(ctx.GetResource(msaa.Velocity), Format.R32G32_Float);
                uint sSrv = bindless.AllocateTex2DMsSrv(ctx.GetResource(msaa.Semantic), Format.R8G8B8A8_UNorm);
                uint dSrv = bindless.AllocateTex2DMsSrv(ctx.GetResource(msaa.Depth), Format.R32_Float_X8X24_Typeless);
                var rtvs = GetGeometryRtvs(ctx, rgHdrColor1x, rgNormal1x, rgVelocity1x, rgSemantic1x);
                postPasses.RecordResolveMsaa(ctx.RecordingContext, rtvs, ctx.GetDsv(rgSceneDepth1x),
                    width, height, msaaSamples, getFrameCbv(), cSrv, nSrv, vSrv, sSrv, dSrv);
                addPostDraws(1);
            });
    }

    private void AddGeometryAndSkyPasses(
        OriginalFrameScene frame,
        in ModernV2PreparedFrameContext frameCtx,
        ID3D12Resource? vertexBuffer,
        ID3D12Resource? indexBuffer,
        D3D12SkyEnvironmentPass.PreparedSky? preparedSky,
        int sampleCount,
        RgTextureHandle rgHdrColor,
        RgTextureHandle rgNormal,
        RgTextureHandle rgVelocity,
        RgTextureHandle rgSemantic,
        RgTextureHandle rgSceneDepth,
        RgTextureHandle rgPcsm,
        RgTextureHandle[] rgCsm,
        RgTextureHandle rgHairDepth,
        RgTextureHandle rgNativeShadow,
        Action<ModernV2ShadowSrvBindings> bindShadowSrvs,
        Func<ulong> getFrameCbv,
        Action<int> addSceneDraws,
        Action<int> addPostDraws)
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
                var shadowSrvs = AllocateShadowSrvs(
                    ctx, rgPcsm, rgCsm, rgHairDepth, rgNativeShadow, pcsmActive, csmCascadeCount, hairDepthActive, nativeShadowActive);
                bindShadowSrvs(shadowSrvs);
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

    private RgTextureHandle AddHdrBloomPasses(
        int width,
        int height,
        RgTextureHandle sceneHdr,
        RgTextureHandle semanticMask,
        D3D12BloomOptions bloomOptions,
        Func<ulong> getFrameCbv,
        Action<int> addPostDraws)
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
        int width,
        int height,
        RgTextureHandle sceneHdr,
        D3D12DiffusionOptions diffusionOptions,
        Func<ulong> getFrameCbv,
        Action<int> addPostDraws)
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
        int width,
        int height,
        RgTextureHandle hdrInput,
        RgTextureHandle displaySrgbOut,
        Format displayFormat,
        ModernV2ToneMappingMode toneMapMode,
        float totalExposureEv,
        D3D12ToneCurveOptions? toneCurveOptions,
        int straightAlphaMode,
        Func<ulong> getFrameCbv,
        Action<int> addPostDraws)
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
