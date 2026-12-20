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

/// <summary>
/// Records auxiliary Modern V2 rendering modes (SSAA HDR samples, standalone display post/tonemap,
/// PathTracing styled &amp; outline overlays, linear depth extraction, and unjittered editor visibility depth)
/// through explicit constructor-injected collaborators.
/// </summary>
internal sealed class ModernV2AuxiliaryModeRecorder
{
    private readonly D3D12GpuRuntime runtime;
    private readonly ModernV2Bindless bindless;
    private readonly ModernV2TextureManager textures;
    private readonly ModernV2SceneAnalyzer analyzer;
    private readonly ModernV2GeometryPasses geometryPasses;
    private readonly ModernV2RenderGraph renderGraph;
    private readonly ModernV2VelocityHistory velocityHistory;
    private readonly ModernV2FrameConstantsBuilder frameConstantsBuilder;
    private readonly ModernV2RenderGraphComposer graphComposer;

    internal ModernV2AuxiliaryModeRecorder(
        D3D12GpuRuntime runtime,
        ModernV2Bindless bindless,
        ModernV2TextureManager textures,
        ModernV2SceneAnalyzer analyzer,
        ModernV2GeometryPasses geometryPasses,
        ModernV2RenderGraph renderGraph,
        ModernV2VelocityHistory velocityHistory,
        ModernV2FrameConstantsBuilder frameConstantsBuilder,
        ModernV2RenderGraphComposer graphComposer)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(bindless);
        ArgumentNullException.ThrowIfNull(textures);
        ArgumentNullException.ThrowIfNull(analyzer);
        ArgumentNullException.ThrowIfNull(geometryPasses);
        ArgumentNullException.ThrowIfNull(renderGraph);
        ArgumentNullException.ThrowIfNull(velocityHistory);
        ArgumentNullException.ThrowIfNull(frameConstantsBuilder);
        ArgumentNullException.ThrowIfNull(graphComposer);
        this.runtime = runtime;
        this.bindless = bindless;
        this.textures = textures;
        this.analyzer = analyzer;
        this.geometryPasses = geometryPasses;
        this.renderGraph = renderGraph;
        this.velocityHistory = velocityHistory;
        this.frameConstantsBuilder = frameConstantsBuilder;
        this.graphComposer = graphComposer;
    }

    internal (ModernV2Renderer.SsaaSampleResult Result, D3D12NativeLightStatistics? NativeLightStatistics) RecordSsaaSampleHdr(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        D3D12GpuTarget sampleHdrOut,
        D3D12GpuTarget? exportDepthR32Out,
        D3D12GpuTarget? exportSemanticOut,
        ID3D12Resource? vertexBuffer,
        ID3D12Resource? indexBuffer,
        int msaaSamples = 1,
        ID3D12Resource? rayGiBuffer = null,
        float rayGiStrength = 0f,
        D3D12SurfaceStyleMap? surfaceStyles = null,
        D3D12SkyEnvironmentPass.PreparedSky? preparedSky = null,
        D3D12DepthRimOptions? depthRimOptions = null,
        bool resetVelocityHistory = false,
        bool recordPendingVelocity = false,
        IModernV2PluginStyleProvider? pluginStyles = null,
        float? rayGiOcclusionStrength = null,
        RayGiComposition? rayGiComposition = null,
        RayGiToonResponse? rayGiToonResponse = null)
    {
        int renderWidth = sampleHdrOut.Width;
        int renderHeight = sampleHdrOut.Height;
        var prepareOptions = new ModernV2FramePrepareOptions(
            BeginBindlessFrame: false,
            UseVelocityHistory: true,
            ResetVelocityHistory: resetVelocityHistory,
            RecordPendingVelocity: recordPendingVelocity);
        var frameCtx = frameConstantsBuilder.PrepareFrameContext(
            context, frame, renderWidth, renderHeight, vertexBuffer, indexBuffer, msaaSamples,
            surfaceStyles, preparedSky, depthRimOptions, pluginStyles, in prepareOptions,
            rayGiBuffer, rayGiStrength, rayGiOcclusionStrength, rayGiComposition, rayGiToonResponse);

        int localSceneDraws = 0;
        int localPostDraws = 0;
        int nativeShadowDraws = 0;

        renderGraph.BeginGraph();
        var rgExportHdr = renderGraph.ImportTexture(sampleHdrOut.Name, sampleHdrOut.Resource, sampleHdrOut.State,
            ResourceStates.NonPixelShaderResource, renderWidth, renderHeight, sampleHdrOut.Format, rtv: sampleHdrOut.Handle);
        RgTextureHandle? rgExportSemantic = exportSemanticOut is not null
            ? renderGraph.ImportTexture(exportSemanticOut.Name, exportSemanticOut.Resource, exportSemanticOut.State,
                ResourceStates.PixelShaderResource, renderWidth, renderHeight, exportSemanticOut.Format, rtv: exportSemanticOut.Handle)
            : null;

        var chain = graphComposer.AddRenderResPassChain(
            context, frame, in frameCtx, vertexBuffer, indexBuffer, preparedSky, depthRimOptions,
            d => localSceneDraws += d, d => localPostDraws += d, d => nativeShadowDraws += d,
            exportHdrOverride: rgExportHdr, exportSemanticOverride: rgExportSemantic);

        if (exportDepthR32Out is not null)
        {
            var rgDepthR32 = renderGraph.ImportTexture(exportDepthR32Out.Name, exportDepthR32Out.Resource,
                exportDepthR32Out.State, ResourceStates.PixelShaderResource,
                renderWidth, renderHeight, exportDepthR32Out.Format, rtv: exportDepthR32Out.Handle);
            var rgScratchReactive = renderGraph.CreateTransientTexture(new RgTextureDesc(
                "V2.SsaaScratchReactive", renderWidth, renderHeight, Format.R8_UNorm, ResourceFlags.AllowRenderTarget));
            graphComposer.AddExtractReactiveAndDepthPass(
                "V2.ExtractDepthForHook", renderWidth, renderHeight,
                chain.Semantic, chain.SceneDepth, Format.R32_Float_X8X24_Typeless,
                rgScratchReactive, rgDepthR32, chain.GetFrameCbv, d => localPostDraws += d);
        }

        var stats = renderGraph.Execute(context);
        var nativeLightStats = ModernV2FrameConstantsBuilder.BuildNativeLightStatistics(
            frame, in frameCtx, nativeShadowDraws, rayGiBuffer is not null);
        if (recordPendingVelocity)
            velocityHistory.CompletePendingVertexCapture(context, frameCtx.Scene, vertexBuffer, frameCtx.TopologyHash, frameCtx.EmptyScene);

        sampleHdrOut.Initialized = true;
        sampleHdrOut.State = ResourceStates.NonPixelShaderResource;
        if (exportDepthR32Out is not null)
        {
            exportDepthR32Out.Initialized = true;
            exportDepthR32Out.State = ResourceStates.PixelShaderResource;
        }
        if (exportSemanticOut is not null)
        {
            exportSemanticOut.Initialized = true;
            exportSemanticOut.State = ResourceStates.PixelShaderResource;
        }

        var result = new ModernV2Renderer.SsaaSampleResult(
            localSceneDraws, localPostDraws,
            frameCtx.PcsmActive, frameCtx.CsmCascadeCount, frameCtx.HairDepthActive, frameCtx.EyeOverHairActive,
            frameCtx.OutlineActive && frameCtx.Options.EffectiveFeatures.EnableSmoothNormalOutline,
            frameCtx.ContactShadowActive, frameCtx.SsaoActive, frameCtx.DepthRimActive, stats);
        return (result, nativeLightStats);
    }

    internal (int PostDraws, RgExecutionStatistics RenderGraph) RecordDisplayPostAndToneMap(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        D3D12GpuTarget displayHdrInput,
        D3D12GpuTarget? semanticMaskInput,
        D3D12GpuTarget displayOutput,
        D3D12BloomOptions? bloomOptions,
        D3D12ToneCurveOptions? toneCurveOptions,
        D3D12DiffusionOptions? diffusionOptions,
        bool deferStraightAlphaUnpremultiply = false,
        ModernV2ToneMappingMode? toneMappingOverride = null)
    {
        bindless.BeginFrame(256);
        var options = frame.Options?.ModernV2 ?? ModernV2Options.Default;
        var effectiveToneMapping = toneMappingOverride ?? options.ToneMapping;
        int displayWidth = displayOutput.Width;
        int displayHeight = displayOutput.Height;
        bool straightAlpha = frame.Options?.AlphaOutput == FrameAlphaOutput.Straight;
        int straightAlphaMode = straightAlpha ? (deferStraightAlphaUnpremultiply ? 2 : 1) : 0;
        float totalExposureEv = options.ExposureEv + (frame.Lighting?.Settings.ExposureEv ?? 0f);

        var dummyFrameCb = ModernV2FrameConstantsBuilder.BuildDisplayOnlyFrameConstants(
            displayWidth, displayHeight, totalExposureEv, effectiveToneMapping);
        ulong frameCbv = context.UploadConstants(dummyFrameCb);
        int localPostDraws = 0;

        var stats = graphComposer.ExecuteDisplayPostGraph(
            context, displayHdrInput, semanticMaskInput, displayOutput, displayWidth, displayHeight,
            effectiveToneMapping, totalExposureEv, diffusionOptions, bloomOptions, toneCurveOptions,
            straightAlphaMode, () => frameCbv, d => localPostDraws += d);
        displayOutput.Initialized = true;
        return (localPostDraws, stats);
    }

    /// <summary>
    /// Renders non-PhysicalStage stylized surfaces, shadows, and outlines on top of PathTracing's linear HDR color + Reverse-Z depth.
    /// </summary>
    internal (int SceneDraws, RgExecutionStatistics? RenderGraph) RecordStyledOverlayOnPathTracing(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        D3D12GpuTarget hdrTarget,
        D3D12GpuTarget depthTarget,
        ID3D12Resource? vertexBuffer,
        ID3D12Resource? indexBuffer,
        D3D12SurfaceStyleMap? surfaceStyles = null,
        D3D12SkyEnvironmentPass.PreparedSky? preparedSky = null,
        IModernV2PluginStyleProvider? pluginStyles = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(hdrTarget);
        ArgumentNullException.ThrowIfNull(depthTarget);
        if (hdrTarget.Format != Format.R16G16B16A16_Float || depthTarget.Format != Format.D32_Float_S8X24_UInt)
            throw new ArgumentException("Path tracing styled overlay requires R16G16B16A16_Float HDR target and D32_Float_S8X24_UInt depth.", nameof(hdrTarget));

        var scene = frame.Surface.Snapshot;
        if (scene.IsEmpty || vertexBuffer is null || indexBuffer is null)
            return (0, null);

        int width = hdrTarget.Width;
        int height = hdrTarget.Height;
        var prepareOptions = new ModernV2FramePrepareOptions(
            BeginBindlessFrame: true,
            UseVelocityHistory: false,
            ExcludePhysicalStage: true,
            RequireFaceReceiverForHairDepth: true);
        var frameCtx = frameConstantsBuilder.PrepareFrameContext(
            context, frame, width, height, vertexBuffer, indexBuffer, msaaSamples: 1,
            surfaceStyles, preparedSky, depthRimOptions: null, pluginStyles, in prepareOptions,
            rayGiBuffer: null, rayGiStrength: 0f, rayGiOcclusionStrength: 0f,
            rayGiComposition: RayGiComposition.Additive, rayGiToonResponse: RayGiToonResponse.Continuous);

        var prepared = frameCtx.Prepared;
        if (prepared.OpaqueDraws.Count == 0 && prepared.TranslucentDraws.Count == 0
            && prepared.OutlineDraws.Count == 0 && prepared.EyeOverHairDraws.Count == 0)
            return (0, null);

        var options = frameCtx.Options;
        bool pcsmActive = frameCtx.PcsmActive;
        int csmCascadeCount = frameCtx.CsmCascadeCount;
        bool hairDepthActive = frameCtx.HairDepthActive;
        bool nativeShadowActive = frameCtx.NativeShadowActive;

        var activeFrameCb = frameCtx.BaseFrameCb;
        ulong activeFrameCbv = context.UploadConstants(activeFrameCb);

        renderGraph.BeginGraph();
        var rgHdr = renderGraph.ImportTexture(hdrTarget.Name, hdrTarget.Resource, hdrTarget.State,
            ResourceStates.PixelShaderResource, width, height, hdrTarget.Format, rtv: hdrTarget.Handle);
        var rgSceneDepth = renderGraph.ImportTexture(depthTarget.Name, depthTarget.Resource, depthTarget.State,
            ResourceStates.DepthWrite, width, height, depthTarget.Format, dsv: depthTarget.Handle);
        var resources = graphComposer.DeclareRenderResResources(in frameCtx, includeHdrAndDepth: false, prefix: "V2.Pt");

        int localDraws = 0;
        graphComposer.AddShadowAndHairDepthPasses(
            frame, in frameCtx, vertexBuffer, indexBuffer,
            resources.Pcsm, resources.Csm, resources.HairDepth, resources.NativeShadow,
            () => activeFrameCbv, d => localDraws += d);

        renderGraph.AddPass("V2.PtStyled.ClearScratch",
            b =>
            {
                b.Write(resources.Normal, RgResourceUsage.RenderTarget);
                b.Write(resources.Velocity, RgResourceUsage.RenderTarget);
                b.Write(resources.Semantic, RgResourceUsage.RenderTarget);
                b.Write(rgSceneDepth, RgResourceUsage.DepthWrite);
            },
            ctx =>
            {
                ctx.Commands.ClearRenderTargetView(ctx.GetRtv(resources.Normal), new Color4(0f, 0f, 0f, 0f));
                ctx.Commands.ClearRenderTargetView(ctx.GetRtv(resources.Velocity), new Color4(0f, 0f, 0f, 0f));
                ctx.Commands.ClearRenderTargetView(ctx.GetRtv(resources.Semantic), new Color4(0f, 0f, 0f, 0f));
                ctx.Commands.ClearDepthStencilView(ctx.GetDsv(rgSceneDepth), ClearFlags.Stencil, 0f, 0);
            });

        bool boundShadows = false;
        void EnsureShadowSrvsBound(RgPassContext ctx)
        {
            if (boundShadows) return;
            boundShadows = true;
            var shadowSrvs = graphComposer.AllocateShadowSrvs(
                ctx, resources.Pcsm, resources.Csm, resources.HairDepth, resources.NativeShadow,
                pcsmActive, csmCascadeCount, hairDepthActive, nativeShadowActive);
            ModernV2FrameConstantsBuilder.PatchShadowFrameConstants(ref activeFrameCb, prepared, in shadowSrvs);
            activeFrameCbv = context.UploadConstants(activeFrameCb);
        }

        if (prepared.OpaqueDraws.Count > 0)
        {
            renderGraph.AddPass("V2.PtStyled.OpaqueBase",
                b =>
                {
                    ModernV2RenderGraphComposer.DeclareShadowReads(
                        b, resources.Pcsm, resources.Csm, resources.HairDepth, resources.NativeShadow,
                        pcsmActive, csmCascadeCount, hairDepthActive, nativeShadowActive);
                    ModernV2RenderGraphComposer.WriteGeometryMrts(b, rgHdr, resources.Normal, resources.Velocity, resources.Semantic);
                    b.Write(rgSceneDepth, RgResourceUsage.DepthWrite);
                },
                ctx =>
                {
                    EnsureShadowSrvsBound(ctx);
                    localDraws += geometryPasses.RecordOpaqueBasePass(
                        ctx.RecordingContext, frame, prepared, vertexBuffer, vertexBuffer, indexBuffer,
                        ModernV2RenderGraphComposer.GetGeometryRtvs(ctx, rgHdr, resources.Normal, resources.Velocity, resources.Semantic),
                        ctx.GetDsv(rgSceneDepth), width, height, activeFrameCbv, options, scene.World, sampleCount: 1);
                });
        }

        if (frameCtx.OutlineActive)
        {
            renderGraph.AddPass("V2.PtStyled.PreOutline",
                b =>
                {
                    b.Read(rgSceneDepth, RgResourceUsage.DepthRead);
                    ModernV2RenderGraphComposer.WriteGeometryMrts(b, rgHdr, resources.Normal, resources.Velocity, resources.Semantic);
                },
                ctx => localDraws += geometryPasses.RecordPreOutlinePass(
                    ctx.RecordingContext, frame, prepared, vertexBuffer, vertexBuffer, indexBuffer,
                    ModernV2RenderGraphComposer.GetGeometryRtvs(ctx, rgHdr, resources.Normal, resources.Velocity, resources.Semantic),
                    ctx.GetReadOnlyDsv(rgSceneDepth), width, height, activeFrameCbv, options, scene.World, sampleCount: 1));
        }

        graphComposer.AddOpaqueContactShadowPass(width, height, sampleCount: 1, options.EffectiveShadow,
            rgHdr, rgSceneDepth, resources.Normal, resources.Semantic, () => activeFrameCbv, _ => { });

        if (frameCtx.TranslucentActive)
        {
            renderGraph.AddPass("V2.PtStyled.Translucent",
                b =>
                {
                    ModernV2RenderGraphComposer.DeclareShadowReads(
                        b, resources.Pcsm, resources.Csm, resources.HairDepth, resources.NativeShadow,
                        pcsmActive, csmCascadeCount, hairDepthActive, nativeShadowActive);
                    b.Write(rgSceneDepth, RgResourceUsage.DepthWrite);
                    ModernV2RenderGraphComposer.WriteGeometryMrts(b, rgHdr, resources.Normal, resources.Velocity, resources.Semantic);
                },
                ctx =>
                {
                    EnsureShadowSrvsBound(ctx);
                    localDraws += geometryPasses.RecordTranslucentPass(
                        ctx.RecordingContext, frame, prepared, vertexBuffer, vertexBuffer, indexBuffer,
                        ModernV2RenderGraphComposer.GetGeometryRtvs(ctx, rgHdr, resources.Normal, resources.Velocity, resources.Semantic),
                        ctx.GetDsv(rgSceneDepth), width, height, activeFrameCbv, options, scene.World, sampleCount: 1);
                });
        }

        if (frameCtx.EyeOverHairActive)
        {
            renderGraph.AddPass("V2.PtStyled.EyeOverHair",
                b =>
                {
                    ModernV2RenderGraphComposer.DeclareShadowReads(
                        b, resources.Pcsm, resources.Csm, resources.HairDepth, resources.NativeShadow,
                        pcsmActive, csmCascadeCount, hairDepthActive, nativeShadowActive);
                    b.Read(rgSceneDepth, RgResourceUsage.DepthRead);
                    ModernV2RenderGraphComposer.WriteGeometryMrts(b, rgHdr, resources.Normal, resources.Velocity, resources.Semantic);
                },
                ctx =>
                {
                    EnsureShadowSrvsBound(ctx);
                    localDraws += geometryPasses.RecordEyeOverHairPass(
                        ctx.RecordingContext, frame, prepared, vertexBuffer, vertexBuffer, indexBuffer,
                        ModernV2RenderGraphComposer.GetGeometryRtvs(ctx, rgHdr, resources.Normal, resources.Velocity, resources.Semantic),
                        ctx.GetReadOnlyDsv(rgSceneDepth), width, height, activeFrameCbv, options, scene.World, sampleCount: 1);
                });
        }

        if (frameCtx.SsaoActive || frameCtx.DepthRimActive)
        {
            var postHdr = graphComposer.AddLinearScreenSpacePasses(
                frame, in frameCtx, depthRimOptions: null,
                rgHdr, rgSceneDepth, resources.Normal, resources.Semantic, () => activeFrameCbv, _ => { });
            if (postHdr != rgHdr)
            {
                renderGraph.AddPass("V2.PtStyled.CopyBack",
                    b => { b.Read(postHdr, RgResourceUsage.CopySource); b.Write(rgHdr, RgResourceUsage.CopyDest); },
                    ctx => ctx.Commands.CopyResource(ctx.GetResource(rgHdr), ctx.GetResource(postHdr)));
            }
        }

        var rgStats = renderGraph.Execute(context);
        hdrTarget.State = ResourceStates.PixelShaderResource;
        depthTarget.State = ResourceStates.DepthWrite;
        return (localDraws, rgStats);
    }

    /// <summary>
    /// Renders V2 outlines on top of PathTracing ToonHybrid linear HDR color + Reverse-Z depth.
    /// </summary>
    internal (int SceneDraws, RgExecutionStatistics? RenderGraph) RecordOutlineOverlayOnPathTracing(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        D3D12GpuTarget hdrTarget,
        D3D12GpuTarget depthTarget,
        ID3D12Resource? vertexBuffer,
        ID3D12Resource? indexBuffer,
        D3D12SurfaceStyleMap? surfaceStyles = null,
        IModernV2PluginStyleProvider? pluginStyles = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(hdrTarget);
        ArgumentNullException.ThrowIfNull(depthTarget);
        if (hdrTarget.Format != Format.R16G16B16A16_Float || depthTarget.Format != Format.D32_Float_S8X24_UInt)
            throw new ArgumentException("Path tracing outline overlay requires R16G16B16A16_Float HDR target and D32_Float_S8X24_UInt depth.", nameof(hdrTarget));

        var scene = frame.Surface.Snapshot;
        if (scene.IsEmpty || vertexBuffer is null || indexBuffer is null)
            return (0, null);

        int width = hdrTarget.Width;
        int height = hdrTarget.Height;
        var prepareOptions = new ModernV2FramePrepareOptions(
            BeginBindlessFrame: true,
            UseVelocityHistory: false,
            EnableShadows: false);
        var frameCtx = frameConstantsBuilder.PrepareFrameContext(
            context, frame, width, height, vertexBuffer, indexBuffer, msaaSamples: 1,
            surfaceStyles, preparedSky: null, depthRimOptions: null, pluginStyles, in prepareOptions,
            rayGiBuffer: null, rayGiStrength: 0f, rayGiOcclusionStrength: 0f,
            rayGiComposition: RayGiComposition.Additive, rayGiToonResponse: RayGiToonResponse.Continuous);
        if (!frameCtx.OutlineActive)
            return (0, null);

        ulong frameCbv = context.UploadConstants(frameCtx.BaseFrameCb);

        renderGraph.BeginGraph();
        var rgHdr = renderGraph.ImportTexture(hdrTarget.Name, hdrTarget.Resource, hdrTarget.State, ResourceStates.PixelShaderResource, width, height, hdrTarget.Format, rtv: hdrTarget.Handle);
        var rgSceneDepth = renderGraph.ImportTexture(depthTarget.Name, depthTarget.Resource, depthTarget.State, ResourceStates.DepthRead, width, height, depthTarget.Format, dsv: depthTarget.Handle);
        var rgNormal = renderGraph.CreateTransientTexture(new RgTextureDesc("V2.PtOutlineNormal", width, height, Format.R16G16B16A16_Float, ResourceFlags.AllowRenderTarget));
        var rgVelocity = renderGraph.CreateTransientTexture(new RgTextureDesc("V2.PtOutlineVelocity", width, height, Format.R32G32_Float, ResourceFlags.AllowRenderTarget));
        var rgSemantic = renderGraph.CreateTransientTexture(new RgTextureDesc("V2.PtOutlineSemantic", width, height, Format.R8G8B8A8_UNorm, ResourceFlags.AllowRenderTarget));

        int localDraws = 0;
        renderGraph.AddPass("V2.PtToonOutline",
            b =>
            {
                b.Read(rgSceneDepth, RgResourceUsage.DepthRead);
                ModernV2RenderGraphComposer.WriteGeometryMrts(b, rgHdr, rgNormal, rgVelocity, rgSemantic);
            },
            ctx => localDraws += geometryPasses.RecordPreOutlinePass(
                ctx.RecordingContext, frame, frameCtx.Prepared, vertexBuffer, vertexBuffer, indexBuffer,
                ModernV2RenderGraphComposer.GetGeometryRtvs(ctx, rgHdr, rgNormal, rgVelocity, rgSemantic),
                ctx.GetReadOnlyDsv(rgSceneDepth), width, height, frameCbv, frameCtx.Options, scene.World, sampleCount: 1));

        var rgStats = renderGraph.Execute(context);
        hdrTarget.State = ResourceStates.PixelShaderResource;
        depthTarget.State = ResourceStates.DepthRead;
        return (localDraws, rgStats);
    }

    internal void ExtractLinearDepthForPostProcess(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        D3D12GpuTarget reverseZDepth,
        D3D12GpuTarget linearDepthR32Out)
    {
        int width = reverseZDepth.Width;
        int height = reverseZDepth.Height;
        bindless.BeginFrame(64);
        var blackSemantic = textures.GetBlackLinear();
        var dummyCb = ModernV2FrameConstantsBuilder.BuildMinimalViewportFrameConstants(width, height);
        ulong frameCbv = context.UploadConstants(dummyCb);

        renderGraph.BeginGraph();
        var rgDepthIn = renderGraph.ImportTexture(reverseZDepth.Name, reverseZDepth.Resource, reverseZDepth.State,
            ResourceStates.PixelShaderResource, width, height, reverseZDepth.Format, dsv: reverseZDepth.Handle);
        var rgDepthOut = renderGraph.ImportTexture(linearDepthR32Out.Name, linearDepthR32Out.Resource, linearDepthR32Out.State,
            ResourceStates.PixelShaderResource, width, height, linearDepthR32Out.Format, rtv: linearDepthR32Out.Handle);
        var rgScratchReactive = renderGraph.CreateTransientTexture(new RgTextureDesc(
            "V2.PtScratchReactive", width, height, Format.R8_UNorm, ResourceFlags.AllowRenderTarget));

        graphComposer.AddExtractReactiveAndDepthPass(
            "V2.PtExtractDepthForHook", width, height,
            RgTextureHandle.Invalid, rgDepthIn, D3D12DepthFormatUtility.DepthSrvFormat(reverseZDepth.Format),
            rgScratchReactive, rgDepthOut, () => frameCbv, addPostDraws: null, fallbackSemantic: blackSemantic);

        _ = renderGraph.Execute(context);
        reverseZDepth.State = ResourceStates.PixelShaderResource;
        linearDepthR32Out.Initialized = true;
        linearDepthR32Out.State = ResourceStates.PixelShaderResource;
    }

    /// <summary>
    /// Renders unjittered standard-Z [0..1] D32_Float depth for EditorOverlay depth-tested world guides.
    /// </summary>
    internal D3D12GpuTarget RecordEditorVisibilityDepth(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        int width,
        int height,
        ID3D12Resource? vertexBuffer,
        ID3D12Resource? indexBuffer,
        D3D12SurfaceStyleMap? surfaceStyles = null,
        IModernV2PluginStyleProvider? pluginStyles = null)
    {
        var depthRes = runtime.Transients.Resource(context, HeapType.Default,
            ResourceDescription.Texture2D(Format.D32_Float, (uint)width, (uint)height, mipLevels: 1, flags: ResourceFlags.AllowDepthStencil),
            ResourceStates.DepthWrite);
        var dsvHeap = runtime.Transients.Heap(new(DescriptorHeapType.DepthStencilView, 1));
        var dsv = dsvHeap.GetCPUDescriptorHandleForHeapStart();
        context.Device.CreateDepthStencilView(depthRes, null, dsv);
        var target = runtime.Transients.Track(new D3D12GpuTarget("$editor-visibility-depth", depthRes, dsv, width, height, Format.D32_Float, true));

        var scene = frame.Surface.Snapshot;
        if (scene.IsEmpty || vertexBuffer is null || indexBuffer is null || !(frame.Options?.WriteDepth ?? true))
        {
            context.Commands.ClearDepthStencilView(dsv, ClearFlags.Depth, 1f, 0);
            target.Initialized = true;
            return target;
        }

        var options = frame.Options?.ModernV2 ?? ModernV2Options.Default;
        var camera = (frame.Options?.CameraOverride ?? scene.Camera) with { ProjectionJitterPixels = Vector2.Zero };
        var matrices = ModernV2FrameConstantsBuilder.ComputeCameraMatrices(camera, width, height, reverseZ: false);

        bindless.BeginFrame(Math.Max(512, checked(scene.Textures.Count * 2 + scene.Materials.Count * 15 + 256)));
        var prepared = analyzer.Prepare(context, frame, options, bindless, width, height, surfaceStyles,
            preparedSky: null, pluginStyles, cameraViewProjection: matrices.ViewProj);
        var frameCb = ModernV2FrameConstantsBuilder.BuildFrameConstants(
            frame, options, prepared, camera, width, height,
            matrices.ViewProj, matrices.InvViewProj, matrices.ViewProj, matrices.View, matrices.Proj,
            Vector2.Zero, 0f, uint.MaxValue, 0f, pcsmActive: false, csmCascadeCount: 0, hairDepthActive: false);
        ulong frameCbv = context.UploadConstants(frameCb);

        context.Commands.ClearDepthStencilView(dsv, ClearFlags.Depth, 1f, 0);
        bool fcc = D3D12RasterWinding.FrontCounterClockwise(frame);
        if (prepared.OpaqueDraws.Count > 0)
        {
            geometryPasses.RecordShadowDepthPass(
                context, frame, prepared, prepared.OpaqueDraws, vertexBuffer, indexBuffer, dsv, width, height,
                projectionMode: 4u, frontCounterClockwise: fcc, applyDepthBias: false,
                frameCbv, options, scene.World, reverseZ: false);
        }
        if (prepared.TranslucentDraws.Count > 0)
        {
            geometryPasses.RecordShadowDepthPass(
                context, frame, prepared, prepared.TranslucentDraws, vertexBuffer, indexBuffer, dsv, width, height,
                projectionMode: 4u, frontCounterClockwise: fcc, applyDepthBias: false,
                frameCbv, options, scene.World, reverseZ: false);
        }
        if (prepared.OutlineDraws.Count > 0)
        {
            geometryPasses.RecordOutlineDepthPass(
                context, frame, prepared, vertexBuffer, indexBuffer, dsv, width, height, frameCbv, options, scene.World);
        }
        target.Initialized = true;
        return target;
    }
}
