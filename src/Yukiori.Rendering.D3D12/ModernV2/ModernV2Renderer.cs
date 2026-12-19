// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.ExceptionServices;
using Yukiori.Core;
using Yukiori.Rendering.D3D12.ModernV2.Passes;
using Yukiori.Rendering.D3D12.ModernV2.RenderGraph;
using Vortice.Direct3D12;
using Vortice.Mathematics;

namespace Yukiori.Rendering.D3D12.ModernV2;

/// <summary>Observed diagnostics and feature execution summary for a recorded Modern V2 frame.</summary>
public sealed record ModernV2FrameStatistics(
    bool Active,
    bool UsedV1Fallback,
    string? FallbackReason,
    ModernV2ToneMappingMode ToneMappingMode,
    bool PcsmActive,
    int CsmCascadeCount,
    bool HairDepthPrePassActive,
    bool EyeOverHairStencilActive,
    bool SmoothNormalOutlineActive,
    bool ContactShadowActive,
    bool SemanticSsaoActive,
    bool SemanticDepthRimActive,
    bool HdrBloomActive,
    int SceneDrawCalls,
    int PostPassDrawCalls,
    RgExecutionStatistics? RenderGraph,
    int PipelineLibraryHits,
    int PipelineLibraryStores);

/// <summary>Temporal/RenderScale linear HDR bridge passed in from <see cref="D3D12FrameRenderer"/>.</summary>
internal delegate D3D12GpuTarget ModernV2HdrUpscaleCallback(
    D3D12GpuTarget renderHdrColor,
    D3D12TemporalInputs temporalInputs);

/// <summary>
/// Independent Modern V2 D3D12 rendering engine facade (M1-M4):
/// - M1: DXC SM6.0+ modular #include shaders, Single Global Root Signature 1.1 (zero StaticSamplers -> ID3D12PipelineLibrary),
///   Tier 2+ Simulated Bindless, DAG RenderGraph with ID3D12Heap Placed Resource aliasing.
/// - M2: R16G16B16A16_Float Linear HDR main RT, hardware _SRgb sampling + linear-space sRGB mipmaps, character mipmaps
///   with -0.5 MipBias, exact linear HDR pass order, Exposure -> Color-Preserving ToneMapping -> sRGB.
/// - M3: Four-layer anime shadows (PCSM + 2-3 cascade Scene CSM + Screen-Space Hair Depth Pre-Pass + Contact Shadow + Sphere-Normal Face).
/// - M4: Controlled PMX ambient convergence + floor, low-frequency chromatic Sky/RayGI ambient tint,
///   Direction C stylized pseudo-PBR surface shading &amp; prefiltered specular IBL (Face/Eye strictly excluded),
///   Warm Terminator + Shadow Hue Shift, Soft Anisotropic Hair Specular, Semantic-Masked GTAO/DepthRim, Stencil Eye-over-Hair,
///   Smooth-Normal clip.w-clamped lightweight Pre-Outline.
/// </summary>
internal sealed class ModernV2Renderer : IDisposable
{
    private readonly D3D12GpuRuntime runtime;
    private readonly ModernV2CapabilityReport capabilities;
    private readonly ModernV2Bindless bindless;
    private readonly ModernV2ShaderLibrary shaders;
    private readonly ModernV2TextureManager textures;
    private readonly ModernV2GeometryPasses geometryPasses;
    private readonly ModernV2RenderGraph renderGraph;
    private readonly ModernV2VelocityHistory velocityHistory;
    private readonly ModernV2FrameConstantsBuilder frameConstantsBuilder;
    private readonly ModernV2RenderGraphComposer graphComposer;
    private readonly ModernV2AuxiliaryModeRecorder auxiliaryModes;
    private bool disposed;

    internal ModernV2CapabilityReport Capabilities => capabilities;
    internal ModernV2FrameStatistics? LastStatistics { get; private set; }
    internal D3D12NativeLightStatistics? LastNativeLightStatistics { get; private set; }
    internal ModernV2ShaderLibrary ShaderLibrary => shaders;

    internal ModernV2Renderer(D3D12GpuRuntime runtime, D3D12GpuCache cache)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(cache);
        this.runtime = runtime;
        capabilities = ModernV2Capabilities.Inspect(runtime);
        if (!capabilities.Supported)
            throw new NotSupportedException(capabilities.FallbackReason ?? "Modern V2 requires SM6.0+, ResourceBindingTier 2+, Root Signature 1.1, and DXC.");

        ModernV2Bindless? createdBindless = null;
        ModernV2ShaderLibrary? createdShaders = null;
        ModernV2TextureManager? createdTextures = null;
        ModernV2GeometryPasses? createdGeometryPasses = null;
        ModernV2RenderGraph? createdRenderGraph = null;
        ModernV2VelocityHistory? createdVelocityHistory = null;
        try
        {
            createdBindless = new ModernV2Bindless(runtime);
            createdShaders = new ModernV2ShaderLibrary(runtime, createdBindless);
            createdTextures = new ModernV2TextureManager(runtime, createdBindless);
            var createdAnalyzer = new ModernV2SceneAnalyzer(cache, createdTextures);
            createdGeometryPasses = new ModernV2GeometryPasses(createdShaders, createdBindless);
            var createdPostPasses = new ModernV2PostPasses(createdShaders, createdBindless);
            createdRenderGraph = new ModernV2RenderGraph(runtime);
            createdVelocityHistory = new ModernV2VelocityHistory(runtime);
            var createdFrameConstantsBuilder = new ModernV2FrameConstantsBuilder(createdBindless, createdAnalyzer, createdVelocityHistory);
            var createdGraphComposer = new ModernV2RenderGraphComposer(runtime, createdRenderGraph, createdBindless, createdGeometryPasses, createdPostPasses);
            var createdAuxiliaryModes = new ModernV2AuxiliaryModeRecorder(
                runtime, createdBindless, createdTextures, createdAnalyzer, createdGeometryPasses,
                createdRenderGraph, createdVelocityHistory, createdFrameConstantsBuilder, createdGraphComposer);

            bindless = createdBindless;
            shaders = createdShaders;
            textures = createdTextures;
            geometryPasses = createdGeometryPasses;
            renderGraph = createdRenderGraph;
            velocityHistory = createdVelocityHistory;
            frameConstantsBuilder = createdFrameConstantsBuilder;
            graphComposer = createdGraphComposer;
            auxiliaryModes = createdAuxiliaryModes;
        }
        catch
        {
            DisposeOwnedResources(
                createdVelocityHistory,
                createdRenderGraph,
                createdGeometryPasses,
                createdTextures,
                createdShaders,
                createdBindless,
                suppressExceptions: true);
            throw;
        }
    }

    internal readonly record struct RecordResult(
        D3D12GpuTarget DisplaySrgbOutput,
        int SceneDrawCalls,
        int PostPassDrawCalls,
        ModernV2FrameStatistics Statistics);

    internal readonly record struct SsaaSampleResult(
        int SceneDrawCalls,
        int PostPassDrawCalls,
        bool PcsmActive,
        int CsmCascadeCount,
        bool HairDepthPrePassActive,
        bool EyeOverHairStencilActive,
        bool SmoothNormalOutlineActive,
        bool ContactShadowActive,
        bool SemanticSsaoActive,
        bool SemanticDepthRimActive,
        RgExecutionStatistics RenderGraph);

    internal static RgExecutionStatistics CombineRenderGraphStatistics(RgExecutionStatistics a, RgExecutionStatistics b) =>
        ModernV2RenderGraphComposer.CombineRenderGraphStatistics(a, b);

    internal void CommitFrame() => velocityHistory.CommitFrame();

    internal void AbortFrame() => velocityHistory.AbortFrame();

    internal void InvalidateHistory() => velocityHistory.InvalidateHistory();

    internal void BeginExternalFrame(int sceneTextureCount, int sampleCount, int sceneMaterialCount = 0)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        int perSample = Math.Max(1024, checked(sceneTextureCount * 4 + sceneMaterialCount * 15 + 1024));
        int estimatedSrvs = Math.Max(4096, checked(perSample * Math.Max(1, sampleCount) + 1024));
        bindless.BeginFrame(estimatedSrvs);
    }

    internal void PublishExternalStatistics(ModernV2FrameStatistics stats) => LastStatistics = stats;

    internal RecordResult Record(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        D3D12GpuTarget displayOutput,
        int renderWidth,
        int renderHeight,
        ID3D12Resource? vertexBuffer,
        ID3D12Resource? indexBuffer,
        D3D12SurfaceStyleMap? surfaceStyles = null,
        D3D12SkyEnvironmentPass.PreparedSky? preparedSky = null,
        D3D12DepthRimOptions? depthRimOptions = null,
        D3D12BloomOptions? bloomOptions = null,
        D3D12ToneCurveOptions? toneCurveOptions = null,
        D3D12DiffusionOptions? diffusionOptions = null,
        ID3D12Resource? rayGiBuffer = null,
        float rayGiStrength = 0f,
        int msaaSamples = 1,
        bool resetVelocityHistory = false,
        ModernV2HdrUpscaleCallback? hdrUpscaleOrTaa = null,
        Func<D3D12GpuTarget, D3D12GpuTarget, D3D12GpuTarget>? beforePostProcessHook = null,
        Func<D3D12GpuTarget, D3D12GpuTarget>? beforeBloomHook = null,
        Action<string, D3D12GpuTarget>? onChannelRecorded = null,
        IModernV2PluginStyleProvider? pluginStyles = null,
        bool deferStraightAlphaUnpremultiply = false,
        float? rayGiOcclusionStrength = null,
        RayGiComposition? rayGiComposition = null,
        RayGiToonResponse? rayGiToonResponse = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(displayOutput);

        var prepareOptions = new ModernV2FramePrepareOptions(
            BeginBindlessFrame: true,
            UseVelocityHistory: true,
            ResetVelocityHistory: resetVelocityHistory,
            RecordPendingVelocity: true);
        var frameCtx = frameConstantsBuilder.PrepareFrameContext(
            context, frame, renderWidth, renderHeight, vertexBuffer, indexBuffer, msaaSamples,
            surfaceStyles, preparedSky, depthRimOptions, pluginStyles, in prepareOptions,
            rayGiBuffer, rayGiStrength, rayGiOcclusionStrength, rayGiComposition, rayGiToonResponse);

        int displayWidth = displayOutput.Width;
        int displayHeight = displayOutput.Height;
        bool bloomActive = bloomOptions is { IsActive: true };
        bool diffusionActive = diffusionOptions is { IsActive: true };
        int sceneDraws = 0;
        int postDraws = 0;
        int libHitsBefore = runtime.PipelineLibrary.LibraryHits;
        int libStoresBefore = runtime.PipelineLibrary.LibraryStores;

        // If an external Linear HDR Temporal AA / FSR2 / XeSS / RenderScale callback or BeforePostProcess/BeforeBloom
        // plugin hook is active, split into Graph 1 (Render-Res HDR) -> External Hooks/AA/Scale -> Graph 2 (Display-Res Bloom + ToneMap).
        // Otherwise run everything in ONE unified DAG RenderGraph for maximum intra-frame Placed Resource aliasing!
        bool splitForExternal = hdrUpscaleOrTaa is not null || beforePostProcessHook is not null || beforeBloomHook is not null;
        int straightAlphaMode = frameCtx.StraightAlpha ? (deferStraightAlphaUnpremultiply ? 2 : 1) : 0;

        var bgSrgb = frameCtx.BgSrgb;
        bool finiteBg = float.IsFinite(bgSrgb.X) && float.IsFinite(bgSrgb.Y)
            && float.IsFinite(bgSrgb.Z) && float.IsFinite(bgSrgb.W);
        float clampedBgAlpha = finiteBg ? Math.Clamp(bgSrgb.W, 0f, 1f) : 1f;
        bool emptyStraightZeroAlpha = (straightAlphaMode == 1
                && (clampedBgAlpha <= 1e-4f || MathF.Round(clampedBgAlpha * 255f) <= 0f))
            || (straightAlphaMode == 2 && clampedBgAlpha <= 1e-4f);
        bool emptyBlackBackground = emptyStraightZeroAlpha
            || (bgSrgb.X <= 0f && bgSrgb.Y <= 0f && bgSrgb.Z <= 0f);
        bool identityDisplayGrading = !diffusionActive
            && MathF.Abs(frameCtx.TotalExposureEv) <= 1e-6f
            && frameCtx.Options.ToneMapping == ModernV2ToneMappingMode.None
            && toneCurveOptions is not { IsActive: true };
        bool emptyFastPathEquivalent = finiteBg && (emptyBlackBackground || identityDisplayGrading);

        if (frameCtx.EmptyScene && !frameCtx.SkyBgActive && !splitForExternal && emptyFastPathEquivalent)
        {
            float r = Math.Clamp(bgSrgb.X, 0f, 1f);
            float g = Math.Clamp(bgSrgb.Y, 0f, 1f);
            float b = Math.Clamp(bgSrgb.Z, 0f, 1f);
            var clearSrgb = emptyStraightZeroAlpha
                ? new Color4(0f, 0f, 0f, 0f)
                : straightAlphaMode switch
                {
                    2 => new Color4(r * clampedBgAlpha, g * clampedBgAlpha, b * clampedBgAlpha, clampedBgAlpha),
                    1 => new Color4(r, g, b, MathF.Round(clampedBgAlpha * 255f) / 255f),
                    _ => new Color4(r, g, b, clampedBgAlpha),
                };
            if (displayOutput.State != ResourceStates.RenderTarget)
            {
                context.Commands.ResourceBarrierTransition(displayOutput.Resource, displayOutput.State, ResourceStates.RenderTarget);
                displayOutput.State = ResourceStates.RenderTarget;
            }
            context.Commands.ClearRenderTargetView(displayOutput.Handle, clearSrgb);
            displayOutput.Initialized = true;
            onChannelRecorded?.Invoke("modern-v2:tonemap-srgb", displayOutput);
            velocityHistory.MarkPendingVertexCaptureSkipped();
            LastNativeLightStatistics = null;
            var emptyStats = new ModernV2FrameStatistics(
                Active: true, UsedV1Fallback: false, FallbackReason: null,
                ToneMappingMode: frameCtx.Options.ToneMapping,
                PcsmActive: false, CsmCascadeCount: 0, HairDepthPrePassActive: false,
                EyeOverHairStencilActive: false, SmoothNormalOutlineActive: false,
                ContactShadowActive: false, SemanticSsaoActive: false, SemanticDepthRimActive: false,
                HdrBloomActive: bloomActive, SceneDrawCalls: 0, PostPassDrawCalls: 0, RenderGraph: null,
                PipelineLibraryHits: runtime.PipelineLibrary.LibraryHits - libHitsBefore,
                PipelineLibraryStores: runtime.PipelineLibrary.LibraryStores - libStoresBefore);
            LastStatistics = emptyStats;
            return new RecordResult(displayOutput, 0, 0, emptyStats);
        }

        int nativeShadowDraws = 0;
        RgExecutionStatistics rgStats = !splitForExternal
            ? graphComposer.ExecuteUnifiedSingleGraph(
                context, frame, in frameCtx, displayOutput, vertexBuffer, indexBuffer, preparedSky,
                depthRimOptions, bloomOptions, toneCurveOptions, diffusionOptions,
                straightAlphaMode, ref sceneDraws, ref postDraws, d => nativeShadowDraws += d)
            : graphComposer.ExecuteSplitExternalGraphs(
                context, frame, in frameCtx, displayOutput, displayWidth, displayHeight,
                vertexBuffer, indexBuffer, preparedSky,
                depthRimOptions, bloomOptions, toneCurveOptions, diffusionOptions,
                hdrUpscaleOrTaa, beforePostProcessHook, beforeBloomHook,
                straightAlphaMode, ref sceneDraws, ref postDraws, onChannelRecorded, d => nativeShadowDraws += d);

        displayOutput.Initialized = true;
        onChannelRecorded?.Invoke("modern-v2:tonemap-srgb", displayOutput);

        LastNativeLightStatistics = ModernV2FrameConstantsBuilder.BuildNativeLightStatistics(
            frame, in frameCtx, nativeShadowDraws, rayGiBuffer is not null);
        velocityHistory.CompletePendingVertexCapture(context, frameCtx.Scene, vertexBuffer, frameCtx.TopologyHash, frameCtx.EmptyScene);

        var stats = new ModernV2FrameStatistics(
            Active: true, UsedV1Fallback: false, FallbackReason: null,
            ToneMappingMode: frameCtx.Options.ToneMapping,
            PcsmActive: frameCtx.PcsmActive, CsmCascadeCount: frameCtx.CsmCascadeCount,
            HairDepthPrePassActive: frameCtx.HairDepthActive, EyeOverHairStencilActive: frameCtx.EyeOverHairActive,
            SmoothNormalOutlineActive: frameCtx.OutlineActive && frameCtx.Options.EffectiveFeatures.EnableSmoothNormalOutline,
            ContactShadowActive: frameCtx.ContactShadowActive, SemanticSsaoActive: frameCtx.SsaoActive,
            SemanticDepthRimActive: frameCtx.DepthRimActive, HdrBloomActive: bloomActive,
            SceneDrawCalls: sceneDraws, PostPassDrawCalls: postDraws, RenderGraph: rgStats,
            PipelineLibraryHits: runtime.PipelineLibrary.LibraryHits - libHitsBefore,
            PipelineLibraryStores: runtime.PipelineLibrary.LibraryStores - libStoresBefore);
        LastStatistics = stats;
        return new RecordResult(displayOutput, sceneDraws, postDraws, stats);
    }

    internal SsaaSampleResult RecordSsaaSampleHdr(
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
        ObjectDisposedException.ThrowIf(disposed, this);
        var (result, nativeLightStats) = auxiliaryModes.RecordSsaaSampleHdr(
            context, frame, sampleHdrOut, exportDepthR32Out, exportSemanticOut, vertexBuffer, indexBuffer,
            msaaSamples, rayGiBuffer, rayGiStrength, surfaceStyles, preparedSky, depthRimOptions,
            resetVelocityHistory, recordPendingVelocity, pluginStyles,
            rayGiOcclusionStrength, rayGiComposition, rayGiToonResponse);
        LastNativeLightStatistics = nativeLightStats;
        return result;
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
        ObjectDisposedException.ThrowIf(disposed, this);
        return auxiliaryModes.RecordDisplayPostAndToneMap(
            context, frame, displayHdrInput, semanticMaskInput, displayOutput,
            bloomOptions, toneCurveOptions, diffusionOptions,
            deferStraightAlphaUnpremultiply, toneMappingOverride);
    }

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
        ObjectDisposedException.ThrowIf(disposed, this);
        return auxiliaryModes.RecordStyledOverlayOnPathTracing(
            context, frame, hdrTarget, depthTarget, vertexBuffer, indexBuffer,
            surfaceStyles, preparedSky, pluginStyles);
    }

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
        ObjectDisposedException.ThrowIf(disposed, this);
        return auxiliaryModes.RecordOutlineOverlayOnPathTracing(
            context, frame, hdrTarget, depthTarget, vertexBuffer, indexBuffer,
            surfaceStyles, pluginStyles);
    }

    internal void ExtractLinearDepthForPostProcess(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        D3D12GpuTarget reverseZDepth,
        D3D12GpuTarget linearDepthR32Out)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        auxiliaryModes.ExtractLinearDepthForPostProcess(context, frame, reverseZDepth, linearDepthR32Out);
    }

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
        ObjectDisposedException.ThrowIf(disposed, this);
        return auxiliaryModes.RecordEditorVisibilityDepth(
            context, frame, width, height, vertexBuffer, indexBuffer, surfaceStyles, pluginStyles);
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        DisposeOwnedResources(
            velocityHistory,
            renderGraph,
            geometryPasses,
            textures,
            shaders,
            bindless,
            suppressExceptions: false);
    }

    private static void DisposeOwnedResources(
        ModernV2VelocityHistory? velocityHistory,
        ModernV2RenderGraph? renderGraph,
        ModernV2GeometryPasses? geometryPasses,
        ModernV2TextureManager? textures,
        ModernV2ShaderLibrary? shaders,
        ModernV2Bindless? bindless,
        bool suppressExceptions)
    {
        List<Exception>? exceptions = null;
        void DisposeCollecting(IDisposable? disposable)
        {
            if (disposable is null)
                return;
            try
            {
                disposable.Dispose();
            }
            catch (Exception ex) when (!suppressExceptions)
            {
                (exceptions ??= []).Add(ex);
            }
            catch when (suppressExceptions)
            {
                // Preserve primary constructor failure while still releasing all other created resources.
            }
        }

        // Dispose in exact reverse-creation order so dependent collaborators release before shared low-level resources.
        DisposeCollecting(velocityHistory);
        DisposeCollecting(renderGraph);
        DisposeCollecting(geometryPasses);
        DisposeCollecting(textures);
        DisposeCollecting(shaders);
        DisposeCollecting(bindless);

        if (exceptions is { Count: 1 })
            ExceptionDispatchInfo.Capture(exceptions[0]).Throw();
        if (exceptions is { Count: > 1 })
            throw new AggregateException(exceptions);
    }
}
