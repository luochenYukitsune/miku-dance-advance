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
/// Independent Modern V2 D3D12 rendering engine (M1-M4):
/// - M1: DXC SM6.0+ modular #include shaders, Single Global Root Signature 1.1 (zero StaticSamplers -> ID3D12PipelineLibrary),
///   Tier 2+ Simulated Bindless, DAG RenderGraph with ID3D12Heap Placed Resource aliasing.
/// - M2: R16G16B16A16_Float Linear HDR main RT, hardware _SRgb sampling + linear-space sRGB mipmaps, character mipmaps
///   with -0.5 MipBias, exact linear HDR pass order, Exposure -> Color-Preserving ToneMapping -> sRGB.
/// - M3: Four-layer anime shadows (PCSM + 2-3 cascade Scene CSM + Screen-Space Hair Depth Pre-Pass + Contact Shadow + Sphere-Normal Face).
/// - M4: Controlled PMX ambient convergence + floor, low-frequency chromatic Sky/RayGI ambient tint,
///   Direction C stylized pseudo-PBR surface shading & prefiltered specular IBL (Face/Eye strictly excluded),
///   Warm Terminator + Shadow Hue Shift, Soft Anisotropic Hair Specular, Semantic-Masked GTAO/DepthRim, Stencil Eye-over-Hair,
///   Smooth-Normal clip.w-clamped lightweight Pre-Outline.
/// </summary>
internal sealed partial class ModernV2Renderer : IDisposable
{
    private readonly D3D12GpuRuntime runtime;
    private readonly D3D12GpuCache cache;
    private readonly ModernV2CapabilityReport capabilities;
    private readonly ModernV2Bindless bindless;
    private readonly ModernV2ShaderLibrary shaders;
    private readonly ModernV2TextureManager textures;
    private readonly ModernV2SceneAnalyzer analyzer;
    private readonly ModernV2GeometryPasses geometryPasses;
    private readonly ModernV2PostPasses postPasses;
    private readonly ModernV2RenderGraph renderGraph;

    // Previous-frame motion state for unified BasePass velocity MRT.
    private Matrix4x4 committedPrevViewProj = Matrix4x4.Identity;
    private Matrix4x4 committedPrevWorld = Matrix4x4.Identity;
    private Vector2 committedPrevJitter = Vector2.Zero;
    private bool hasCommittedPrev;
    private Matrix4x4 pendingViewProj;
    private Matrix4x4 pendingWorld;
    private Vector2 pendingJitter;
    private bool hasPendingCommit;
    private ID3D12Resource? committedPrevVertexBuffer;
    private ulong committedPrevVertexCapacityBytes;
    private int committedPrevVertexCount;
    private int committedPrevIndexCount;
    private ulong committedPrevTopologyHash;
    private bool hasCommittedPrevVertices;
    private ID3D12Resource? stagingPrevVertexBuffer;
    private ulong stagingPrevVertexCapacityBytes;
    private ID3D12Resource? pendingNewStagingVertexBuffer;
    private ulong pendingNewStagingCapacityBytes;
    private int pendingPrevVertexCount;
    private int pendingPrevIndexCount;
    private ulong pendingPrevTopologyHash;
    private bool pendingPrevVertexCopied;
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
        this.cache = cache;
        capabilities = ModernV2Capabilities.Inspect(runtime);
        if (!capabilities.Supported)
            throw new NotSupportedException(capabilities.FallbackReason ?? "Modern V2 requires SM6.0+, ResourceBindingTier 2+, Root Signature 1.1, and DXC.");

        bindless = new ModernV2Bindless(runtime);
        shaders = new ModernV2ShaderLibrary(runtime, bindless);
        textures = new ModernV2TextureManager(runtime, bindless);
        analyzer = new ModernV2SceneAnalyzer(cache, textures);
        geometryPasses = new ModernV2GeometryPasses(shaders, bindless);
        postPasses = new ModernV2PostPasses(shaders, bindless);
        renderGraph = new ModernV2RenderGraph(runtime);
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

    private readonly record struct PreparedFrameContext(
        ModernV2Options Options,
        SceneSnapshot Scene,
        SceneCamera Camera,
        ModernV2PreparedScene Prepared,
        int RenderWidth, int RenderHeight, int MsaaSamples,
        bool EmptyScene, bool StraightAlpha,
        Vector4 BgSrgb, Color4 BgClearColor,
        Matrix4x4 PrevWorld, ulong TopologyHash, ID3D12Resource? PrevVertexBuffer,
        bool PcsmActive, int CsmCascadeCount, bool EyeOverHairActive, bool HairDepthActive,
        bool NativeShadowActive, bool OutlineActive, bool TranslucentActive, bool GroundShadowActive,
        bool SsaoActive, bool ContactShadowActive, bool DepthRimActive, bool SkyBgActive,
        float TotalExposureEv,
        ModernV2FrameConstants BaseFrameCb);

    private readonly record struct RenderResPassChainResult(
        RgTextureHandle HdrColor, RgTextureHandle Semantic, RgTextureHandle SceneDepth,
        Func<ulong> GetFrameCbv, Func<ModernV2FrameConstants> GetActiveFrameCb);

    internal void CommitFrame()
    {
        if (!hasPendingCommit) return;
        committedPrevViewProj = pendingViewProj;
        committedPrevWorld = pendingWorld;
        committedPrevJitter = pendingJitter;
        hasCommittedPrev = true;

        if (pendingPrevVertexCopied)
        {
            if (pendingNewStagingVertexBuffer is not null)
            {
                RetireBufferSafe(stagingPrevVertexBuffer);
                stagingPrevVertexBuffer = pendingNewStagingVertexBuffer;
                stagingPrevVertexCapacityBytes = pendingNewStagingCapacityBytes;
                pendingNewStagingVertexBuffer = null;
                pendingNewStagingCapacityBytes = 0;
            }
            (committedPrevVertexBuffer, stagingPrevVertexBuffer) = (stagingPrevVertexBuffer, committedPrevVertexBuffer);
            (committedPrevVertexCapacityBytes, stagingPrevVertexCapacityBytes) = (stagingPrevVertexCapacityBytes, committedPrevVertexCapacityBytes);
            committedPrevVertexCount = pendingPrevVertexCount;
            committedPrevIndexCount = pendingPrevIndexCount;
            committedPrevTopologyHash = pendingPrevTopologyHash;
            hasCommittedPrevVertices = true;
        }
        else
        {
            hasCommittedPrevVertices = false;
        }

        pendingPrevVertexCopied = false;
        hasPendingCommit = false;
    }

    internal void AbortFrame()
    {
        pendingNewStagingVertexBuffer?.Dispose();
        pendingNewStagingVertexBuffer = null;
        pendingNewStagingCapacityBytes = 0;
        pendingPrevVertexCopied = false;
        hasPendingCommit = false;
    }

    internal void InvalidateHistory()
    {
        AbortFrame();
        hasCommittedPrev = false;
        hasCommittedPrevVertices = false;
    }

    private void RetireBufferSafe(ID3D12Resource? resource)
    {
        if (resource is null) return;
        try { runtime.RetireAfterFence(resource, runtime.SubmittedFence); }
        catch (ObjectDisposedException) { resource.Dispose(); }
    }

    private static ulong ComputeVertexTopologyHash(SceneSnapshot scene)
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        ulong hash = offsetBasis;
        void Mix(int value) { hash ^= unchecked((uint)value); hash *= prime; }
        Mix(scene.VertexCount);
        Mix(scene.Indices.Length);
        Mix(scene.Materials.Count);
        for (int i = 0; i < scene.Materials.Count; i++)
        {
            var mat = scene.Materials[i];
            Mix((int)mat.StartIndex);
            Mix((int)mat.IndexCount);
        }
        return hash;
    }

    private ID3D12Resource? ResolvePreviousVertexBuffer(
        SceneSnapshot scene, ID3D12Resource? currentVertexBuffer, bool resetVelocityHistory, ulong topologyHash)
    {
        if (!resetVelocityHistory
            && hasCommittedPrev
            && hasCommittedPrevVertices
            && committedPrevVertexBuffer is not null
            && committedPrevVertexCount == scene.VertexCount
            && committedPrevIndexCount == scene.Indices.Length
            && committedPrevTopologyHash == topologyHash)
        {
            return committedPrevVertexBuffer;
        }
        return currentVertexBuffer;
    }

    private void CapturePreviousVertexBuffer(
        D3D12RecordingContext context, SceneSnapshot scene, ID3D12Resource vertexBuffer, ulong topologyHash)
    {
        ulong requiredBytes = checked((ulong)scene.VertexCount * 32UL);
        if (requiredBytes == 0UL) { pendingPrevVertexCopied = false; return; }

        if (pendingNewStagingVertexBuffer is not null)
        {
            RetireBufferSafe(pendingNewStagingVertexBuffer);
            pendingNewStagingVertexBuffer = null;
            pendingNewStagingCapacityBytes = 0;
        }

        ID3D12Resource dst;
        var commands = context.Commands;
        if (stagingPrevVertexBuffer is not null && stagingPrevVertexCapacityBytes >= requiredBytes)
        {
            dst = stagingPrevVertexBuffer;
            commands.ResourceBarrierTransition(dst, ResourceStates.VertexAndConstantBuffer, ResourceStates.CopyDest);
        }
        else
        {
            pendingNewStagingVertexBuffer = runtime.Device.CreateCommittedResource(
                HeapType.Default, ResourceDescription.Buffer(requiredBytes), ResourceStates.CopyDest);
            pendingNewStagingCapacityBytes = requiredBytes;
            dst = pendingNewStagingVertexBuffer;
        }

        commands.ResourceBarrierTransition(vertexBuffer, ResourceStates.VertexAndConstantBuffer, ResourceStates.CopySource);
        commands.CopyBufferRegion(dst, 0, vertexBuffer, 0, requiredBytes);
        commands.ResourceBarrierTransition(vertexBuffer, ResourceStates.CopySource, ResourceStates.VertexAndConstantBuffer);
        commands.ResourceBarrierTransition(dst, ResourceStates.CopyDest, ResourceStates.VertexAndConstantBuffer);

        pendingPrevVertexCount = scene.VertexCount;
        pendingPrevIndexCount = scene.Indices.Length;
        pendingPrevTopologyHash = topologyHash;
        pendingPrevVertexCopied = true;
    }

    internal void BeginExternalFrame(int sceneTextureCount, int sampleCount, int sceneMaterialCount = 0)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        int perSample = Math.Max(1024, checked(sceneTextureCount * 4 + sceneMaterialCount * 15 + 1024));
        int estimatedSrvs = Math.Max(4096, checked(perSample * Math.Max(1, sampleCount) + 1024));
        bindless.BeginFrame(estimatedSrvs);
    }

    internal void PublishExternalStatistics(ModernV2FrameStatistics stats) => LastStatistics = stats;

    private void UpdateNativeLightStatistics(
        OriginalFrameScene frame, in PreparedFrameContext frameCtx, int nativeShadowDraws, bool hasRayGi)
    {
        var prepared = frameCtx.Prepared;
        LastNativeLightStatistics = !frameCtx.EmptyScene && (prepared.NativeLightCount > 0 || OriginalStyleHelpers.HasNativeLights(frame))
            ? new D3D12NativeLightStatistics(
                (int)prepared.NativeLightCount, prepared.NativeShadowFaces.Count,
                nativeShadowDraws, NativeLightShadowAtlasLayout.TileSize, hasRayGi)
            {
                ShadowCasterDraws = prepared.NativeShadowFaces.Count * prepared.NativeShadowCasters.Count,
            }
            : null;
    }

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

        var frameCtx = PrepareFrameContext(
            context, frame, renderWidth, renderHeight, vertexBuffer, indexBuffer, msaaSamples,
            surfaceStyles, preparedSky, depthRimOptions, pluginStyles,
            rayGiBuffer, rayGiStrength, rayGiOcclusionStrength, rayGiComposition, rayGiToonResponse,
            beginBindlessFrame: true, useVelocityHistory: true, resetVelocityHistory: resetVelocityHistory,
            recordPendingVelocity: true);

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
            pendingPrevVertexCopied = false;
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
            ? ExecuteUnifiedSingleGraph(
                context, frame, in frameCtx, displayOutput, vertexBuffer, indexBuffer, preparedSky,
                depthRimOptions, bloomOptions, toneCurveOptions, diffusionOptions,
                straightAlphaMode, ref sceneDraws, ref postDraws, d => nativeShadowDraws += d)
            : ExecuteSplitExternalGraphs(
                context, frame, in frameCtx, displayOutput, displayWidth, displayHeight,
                vertexBuffer, indexBuffer, preparedSky,
                depthRimOptions, bloomOptions, toneCurveOptions, diffusionOptions,
                hdrUpscaleOrTaa, beforePostProcessHook, beforeBloomHook,
                straightAlphaMode, ref sceneDraws, ref postDraws, onChannelRecorded, d => nativeShadowDraws += d);

        displayOutput.Initialized = true;
        onChannelRecorded?.Invoke("modern-v2:tonemap-srgb", displayOutput);

        UpdateNativeLightStatistics(frame, in frameCtx, nativeShadowDraws, rayGiBuffer is not null);
        if (!frameCtx.EmptyScene)
            CapturePreviousVertexBuffer(context, frameCtx.Scene, vertexBuffer!, frameCtx.TopologyHash);
        else
            pendingPrevVertexCopied = false;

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

    private PreparedFrameContext PrepareFrameContext(
        D3D12RecordingContext context, OriginalFrameScene frame, int renderWidth, int renderHeight,
        ID3D12Resource? vertexBuffer, ID3D12Resource? indexBuffer, int msaaSamples,
        D3D12SurfaceStyleMap? surfaceStyles, D3D12SkyEnvironmentPass.PreparedSky? preparedSky,
        D3D12DepthRimOptions? depthRimOptions, IModernV2PluginStyleProvider? pluginStyles,
        ID3D12Resource? rayGiBuffer = null, float rayGiStrength = 0f, float? rayGiOcclusionStrength = null,
        RayGiComposition? rayGiComposition = null, RayGiToonResponse? rayGiToonResponse = null,
        bool beginBindlessFrame = false, bool useVelocityHistory = true, bool resetVelocityHistory = false,
        bool recordPendingVelocity = false, bool excludePhysicalStage = false,
        bool requireFaceReceiverForHairDepth = false, bool enableShadows = true)
    {
        msaaSamples = msaaSamples is 2 or 4 or 8 ? msaaSamples : 1;

        var options = frame.Options?.ModernV2 ?? ModernV2Options.Default;
        options.Validate();

        var shadowOpts = options.EffectiveShadow;
        var lightOpts = options.EffectiveLightingFeedback;
        var featureOpts = options.EffectiveFeatures;
        var scene = frame.Surface.Snapshot;
        var camera = frame.Options?.CameraOverride ?? scene.Camera;
        bool emptyScene = scene.IsEmpty || vertexBuffer is null || indexBuffer is null;
        bool straightAlpha = frame.Options?.AlphaOutput == FrameAlphaOutput.Straight;

        if (beginBindlessFrame)
        {
            int estimatedSrvs = Math.Max(4096, checked(scene.Textures.Count * 4 + scene.Materials.Count * 15 + 1024));
            bindless.BeginFrame(estimatedSrvs);
        }

        var (viewProj, invViewProj, viewMat, projMat) = ComputeCameraMatrices(camera, renderWidth, renderHeight);

        var prepared = analyzer.Prepare(
            context, frame, options, bindless, renderWidth, renderHeight, surfaceStyles, preparedSky, pluginStyles,
            cameraViewProjection: viewProj, excludePhysicalStage: excludePhysicalStage, transparentSamples: msaaSamples);

        Matrix4x4 prevViewProj = viewProj;
        Matrix4x4 prevWorld = scene.World;
        Vector2 prevJitter = Vector2.Zero;
        ulong topologyHash = 0UL;
        ID3D12Resource? prevVertexBuffer = emptyScene ? null : vertexBuffer;
        if (useVelocityHistory)
        {
            prevViewProj = (!resetVelocityHistory && hasCommittedPrev) ? committedPrevViewProj : viewProj;
            prevWorld = (!resetVelocityHistory && hasCommittedPrev) ? committedPrevWorld : scene.World;
            prevJitter = (!resetVelocityHistory && hasCommittedPrev) ? committedPrevJitter : camera.ProjectionJitterPixels;
            topologyHash = emptyScene ? 0UL : ComputeVertexTopologyHash(scene);
            prevVertexBuffer = emptyScene ? null : ResolvePreviousVertexBuffer(scene, vertexBuffer, resetVelocityHistory, topologyHash);
            if (recordPendingVelocity)
            {
                pendingViewProj = viewProj;
                pendingWorld = scene.World;
                pendingJitter = camera.ProjectionJitterPixels;
                hasPendingCommit = true;
                runtime.OnAbort(AbortFrame);
            }
        }

        var bgSrgb = frame.Options?.BackgroundColor ?? new Vector4(20f / 255f, 24f / 255f, 32f / 255f, 1f);
        var bgLinearVec = D3D12ColorSpace.SrgbToLinear(bgSrgb);
        if (straightAlpha)
            bgLinearVec = new Vector4(bgLinearVec.X * bgLinearVec.W, bgLinearVec.Y * bgLinearVec.W, bgLinearVec.Z * bgLinearVec.W, bgLinearVec.W);
        var bgClearColor = new Color4(bgLinearVec.X, bgLinearVec.Y, bgLinearVec.Z, bgLinearVec.W);

        bool pcsmActive = enableShadows && !emptyScene && shadowOpts.EnablePerCharacterShadow
            && prepared.Pcsm is not null && prepared.PcsmCasters.Count > 0;
        int csmCascadeCount = (enableShadows && !emptyScene && shadowOpts.EnableSceneCsm
            && prepared.Csm is { Cascades.Count: > 0 } && prepared.CsmCasters.Count > 0)
            ? prepared.Csm.Cascades.Count : 0;
        bool eyeOverHairActive = !emptyScene && featureOpts.EnableEyeOverHairStencil
            && prepared.EyeOverHairDraws.Count > 0 && prepared.HairDepthDraws.Count > 0;
        bool hairShadowNeeded = shadowOpts.EnableHairOnFaceShadow
            && (!requireFaceReceiverForHairDepth
                || prepared.Materials.Any(m => MaterialSemanticClassifier.ReceivesHairOnFaceShadow(m.CoreRole)));
        bool hairDepthActive = enableShadows && !emptyScene && (hairShadowNeeded || eyeOverHairActive)
            && prepared.HairDepthDraws.Count > 0;
        bool nativeShadowActive = enableShadows && !emptyScene && prepared.NativeShadowAtlasLayout.FaceCount > 0
            && prepared.NativeShadowFaces.Count > 0 && prepared.NativeShadowCasters.Count > 0
            && prepared.NativeShadowMatricesBufferSrv != uint.MaxValue;
        bool outlineActive = !emptyScene && prepared.OutlineDraws.Count > 0;
        bool translucentActive = !emptyScene && prepared.TranslucentDraws.Count > 0;
        bool groundShadowActive = !emptyScene && frame.Options?.GroundShadow is { } gs
            && gs.ProjectionDirection.Y < 0f && prepared.GroundShadowDraws.Count > 0;
        bool ssaoActive = !emptyScene && frame.Options?.ScreenSpaceAo is { IsActive: true };
        bool contactShadowActive = !emptyScene && IsContactShadowEnabled(shadowOpts);
        bool depthRimActive = !emptyScene && ((depthRimOptions is { IsActive: true })
            || (featureOpts.EnableSemanticMaskedDepthRim && lightOpts.RimStrength > 0f && depthRimOptions is null));
        bool skyBgActive = preparedSky is { Descriptor.RenderBackground: true } && !(straightAlpha && bgSrgb.W < 0.999f);

        float totalExposureEv = options.ExposureEv + (frame.Lighting?.Settings.ExposureEv ?? 0f);
        float effectiveGiOcclusion = Math.Clamp(
            rayGiOcclusionStrength ?? (frame.Options?.RayGi is { Enabled: true } rgiOpt ? rgiOpt.OcclusionStrength : 0f),
            0f, 1f);
        var effectiveGiComposition = rayGiComposition ?? frame.Options?.RayGi?.Composition ?? RayGiComposition.Additive;
        var effectiveGiToonResponse = rayGiToonResponse ?? frame.Options?.RayGi?.ToonResponse ?? RayGiToonResponse.Continuous;
        ulong giBytes = checked((ulong)renderWidth * (ulong)renderHeight * 16UL);
        uint rayGiBufSrv = rayGiBuffer is not null && (rayGiStrength > 1e-4f || effectiveGiOcclusion > 1e-4f)
            ? bindless.AllocateRawBufferSrv(rayGiBuffer, giBytes)
            : uint.MaxValue;

        var baseFrameCb = BuildFrameConstants(
            frame, options, prepared, camera, renderWidth, renderHeight,
            viewProj, invViewProj, prevViewProj, viewMat, projMat, prevJitter,
            totalExposureEv, rayGiBufSrv, rayGiStrength,
            pcsmActive, csmCascadeCount, hairDepthActive,
            effectiveGiOcclusion, effectiveGiComposition, effectiveGiToonResponse);

        return new PreparedFrameContext(
            options, scene, camera, prepared, renderWidth, renderHeight, msaaSamples,
            emptyScene, straightAlpha, bgSrgb, bgClearColor, prevWorld, topologyHash, prevVertexBuffer,
            pcsmActive, csmCascadeCount, eyeOverHairActive, hairDepthActive, nativeShadowActive,
            outlineActive, translucentActive, groundShadowActive, ssaoActive, contactShadowActive,
            depthRimActive, skyBgActive, totalExposureEv, baseFrameCb);
    }

    private static (Matrix4x4 ViewProj, Matrix4x4 InvViewProj, Matrix4x4 View, Matrix4x4 Proj) ComputeCameraMatrices(
        SceneCamera camera, int width, int height, bool reverseZ = true)
    {
        camera.Validate();
        var viewMat = camera.LeftHanded
            ? Matrix4x4.CreateLookAtLeftHanded(camera.Eye, camera.Target, camera.Up)
            : Matrix4x4.CreateLookAt(camera.Eye, camera.Target, camera.Up);
        float aspect = (float)width / height;
        var projMat = camera.LeftHanded
            ? (camera.VerticalFovDegrees is { } lhFov
                ? Matrix4x4.CreatePerspectiveFieldOfViewLeftHanded(lhFov * MathF.PI / 180f, aspect, camera.Near, camera.Far)
                : Matrix4x4.CreateOrthographicLeftHanded(camera.OrthographicHeight * aspect, camera.OrthographicHeight, camera.Near, camera.Far))
            : (camera.VerticalFovDegrees is { } rhFov
                ? Matrix4x4.CreatePerspectiveFieldOfView(rhFov * MathF.PI / 180f, aspect, camera.Near, camera.Far)
                : Matrix4x4.CreateOrthographic(camera.OrthographicHeight * aspect, camera.OrthographicHeight, camera.Near, camera.Far));
        if (reverseZ)
        {
            // Reverse-Z depth mapping: Near -> 1.0, Far -> 0.0 (z' = w - z)
            projMat.M13 = projMat.M14 - projMat.M13;
            projMat.M23 = projMat.M24 - projMat.M23;
            projMat.M33 = projMat.M34 - projMat.M33;
            projMat.M43 = projMat.M44 - projMat.M43;
        }
        var viewProj = viewMat * projMat;
        if (camera.ProjectionJitterPixels != Vector2.Zero)
            viewProj *= Matrix4x4.CreateTranslation(2f * camera.ProjectionJitterPixels.X / width, -2f * camera.ProjectionJitterPixels.Y / height, 0f);
        Matrix4x4.Invert(viewProj, out var invViewProj);
        return (viewProj, invViewProj, viewMat, projMat);
    }

    private static void PatchShadowFrameConstants(
        ref ModernV2FrameConstants frameCb, ModernV2PreparedScene prepared,
        uint pcsmSrv, uint csm0Srv, uint csm1Srv, uint csm2Srv, uint hairDepthSrv, uint nativeShadowSrv)
    {
        frameCb.ShadowTexIndices = new UInt4(pcsmSrv, csm0Srv, csm1Srv, csm2Srv);
        frameCb.AuxResourceIndices = new UInt4(
            hairDepthSrv, frameCb.AuxResourceIndices.Y, frameCb.AuxResourceIndices.Z, frameCb.AuxResourceIndices.W);
        frameCb.NativeShadowMeta = new UInt4(
            nativeShadowSrv, prepared.NativeShadowMatricesBufferSrv,
            (uint)prepared.NativeShadowAtlasLayout.Columns, (uint)prepared.NativeShadowAtlasLayout.Rows);
    }

    private static bool IsContactShadowEnabled(ModernV2ShadowOptions shadows) =>
        shadows.EnableContactShadow && shadows.ContactShadowStrength > 0f;

    private static ModernV2FrameConstants BuildFrameConstants(
        OriginalFrameScene frame, ModernV2Options options, ModernV2PreparedScene prepared, SceneCamera camera,
        int width, int height, Matrix4x4 viewProj, Matrix4x4 invViewProj, Matrix4x4 prevViewProj,
        Matrix4x4 viewMat, Matrix4x4 projMat, Vector2 prevJitter, float totalExposureEv,
        uint rayGiSrv, float rayGiStrength, bool pcsmActive, int csmCascadeCount, bool hairDepthActive,
        float rayGiOcclusionStrength = 0f,
        RayGiComposition rayGiComposition = RayGiComposition.Additive,
        RayGiToonResponse rayGiToonResponse = RayGiToonResponse.Continuous)
    {
        var scene = frame.Surface.Snapshot;
        var shadowOpts = options.EffectiveShadow;
        var lightOpts = options.EffectiveLightingFeedback;
        var featureOpts = options.EffectiveFeatures;

        Vector3 camForward = Vector3.Normalize(camera.Target - camera.Eye);
        Vector3 lightDir = Vector3.Normalize(scene.LightDirection);
        if (!float.IsFinite(lightDir.X) || lightDir.LengthSquared() < 1e-6f)
            lightDir = Vector3.Normalize(new Vector3(-0.3f, 0.7f, -1f));

        // Unclamped Linear HDR primary light derived from MMD profile:
        // MMD LightAmbient channels are linear RGB ratios (standard 0.602 -> 1.0 linear; >0.602 scales >1.0 without gamma-expanding tint).
        Vector3 profileLight = Vector3.Max(frame.Surface.Profile.LightAmbient, Vector3.Zero);
        float profilePeak = MathF.Max(profileLight.X, MathF.Max(profileLight.Y, profileLight.Z));
        Vector3 lightColorLinear = profilePeak <= 1e-5f ? Vector3.Zero : (profileLight / profilePeak) * (profilePeak / 0.602f);
        float primaryStrength = profilePeak <= 1e-5f ? 0f : 1.0f;

        var csm0 = csmCascadeCount > 0 ? prepared.Csm!.Cascades[0].LightViewProjection : Matrix4x4.Identity;
        var csm1 = csmCascadeCount > 1 ? prepared.Csm!.Cascades[1].LightViewProjection : Matrix4x4.Identity;
        var csm2 = csmCascadeCount > 2 ? prepared.Csm!.Cascades[2].LightViewProjection : Matrix4x4.Identity;
        float split0 = csmCascadeCount > 0 ? prepared.Csm!.Cascades[0].SplitFar : 120f;
        float split1 = csmCascadeCount > 1 ? prepared.Csm!.Cascades[1].SplitFar : 120f;
        float split2 = csmCascadeCount > 2 ? prepared.Csm!.Cascades[2].SplitFar : split1;
        float invCsmRes = csmCascadeCount > 0 ? 1f / prepared.Csm!.Resolution : 0f;

        var pcsmWorldMetrics = pcsmActive
            ? new Vector4(prepared.Pcsm!.TexelWorldSize.X, prepared.Pcsm.TexelWorldSize.Y, prepared.Pcsm.DepthRange, 1f)
            : Vector4.Zero;
        float csmWorldTex0 = csmCascadeCount > 0 ? prepared.Csm!.Cascades[0].TexelWorldSize : 0f;
        float csmWorldTex1 = csmCascadeCount > 1 ? prepared.Csm!.Cascades[1].TexelWorldSize : 0f;
        float csmWorldTex2 = csmCascadeCount > 2 ? prepared.Csm!.Cascades[2].TexelWorldSize : 0f;
        float csmRange0 = csmCascadeCount > 0 ? prepared.Csm!.Cascades[0].DepthRange : 0f;
        float csmRange1 = csmCascadeCount > 1 ? prepared.Csm!.Cascades[1].DepthRange : 0f;
        float csmRange2 = csmCascadeCount > 2 ? prepared.Csm!.Cascades[2].DepthRange : 0f;

        float outlineBaseWidth = frame.OutlineOptions?.ModelWidth ?? 1.0f;
        float multiLightBands = lightOpts.EnableToonMultiLightBanding ? lightOpts.MultiLightBands : 0f;
        float rayGiOcclusion = rayGiSrv != uint.MaxValue ? Math.Clamp(rayGiOcclusionStrength, 0f, 1f) : 0f;

        return new ModernV2FrameConstants
        {
            ViewProjection = viewProj,
            InvViewProjection = invViewProj,
            PrevViewProjection = prevViewProj,
            View = viewMat,
            Projection = projMat,
            SphereRotation = frame.Options?.SphereRotationOverride
                ?? (frame.Surface.Profile.SphereRotation != Matrix4x4.Identity ? frame.Surface.Profile.SphereRotation : viewMat),

            CameraEyeAndOrtho = new Vector4(camera.Eye, camera.VerticalFovDegrees is null ? 1f : 0f),
            CameraForwardAndNear = new Vector4(camForward, camera.Near),
            CameraUpAndFar = new Vector4(Vector3.Normalize(camera.Up), camera.Far),
            ViewportMetrics = new Vector4(width, height, 1f / width, 1f / height),
            JitterParams = new Vector4(camera.ProjectionJitterPixels.X, camera.ProjectionJitterPixels.Y, prevJitter.X, prevJitter.Y),

            PrimaryLightDirAndStrength = new Vector4(lightDir, primaryStrength),
            PrimaryLightColorAndFloor = new Vector4(lightColorLinear, lightOpts.DarkSceneAmbientFloor),
            AmbientTintAndStrength = new Vector4(prepared.AmbientSkyTintLinear, lightOpts.ChromaticAmbientTintStrength),
            SkyGroundAndIntensity = new Vector4(prepared.AmbientGroundTintLinear, prepared.SkyIntensity),

            PcsmLightViewProj = pcsmActive ? prepared.Pcsm!.LightViewProjection : Matrix4x4.Identity,
            PcsmMetrics = pcsmActive
                ? new Vector4(1f / prepared.Pcsm!.Resolution, 1f / prepared.Pcsm.Resolution, prepared.Pcsm.DepthRange, 1f)
                : Vector4.Zero,

            CsmLightViewProj0 = csm0,
            CsmLightViewProj1 = csm1,
            CsmLightViewProj2 = csm2,
            CsmSplitDepths = new Vector4(split0, split1, split2, csmCascadeCount),
            CsmTexelSizes = new Vector4(invCsmRes, csmCascadeCount > 1 ? invCsmRes : 0f, csmCascadeCount > 2 ? invCsmRes : 0f, csmCascadeCount > 0 ? 1f : 0f),
            PcsmWorldMetrics = pcsmWorldMetrics,
            CsmWorldTexelSizes = new Vector4(csmWorldTex0, csmWorldTex1, csmWorldTex2, csmCascadeCount > 0 ? 1f : 0f),
            CsmDepthRanges = new Vector4(csmRange0, csmRange1, csmRange2, 0f),

            ShadowTuning = new Vector4(shadowOpts.ShadowSoftness, shadowOpts.ShadowSoftness, shadowOpts.NormalOffsetBias, shadowOpts.HairOnFaceDepthThickness),
            ShadowTuning2 = new Vector4(shadowOpts.HairOnFaceShadowOffset, shadowOpts.HairOnFaceShadowStrength, shadowOpts.ContactShadowStrength, shadowOpts.ContactShadowLength),
            LightingFeedback = new Vector4(lightOpts.AmbientFloorConvergence, lightOpts.TerminatorWarmBandStrength, lightOpts.ShadowHueShift, lightOpts.HairAnisotropicSpecularStrength),
            LightingFeedback2 = new Vector4(lightOpts.RimStrength, multiLightBands, lightOpts.MultiLightMaxContribution, featureOpts.EyeOverHairOpacity),
            AmbientClampParams = new Vector4(lightOpts.AmbientClampMaxBrightness, lightOpts.AmbientMaxSaturation, lightOpts.RimEdge, rayGiSrv != uint.MaxValue ? rayGiStrength : 0f),
            ToneMapParams = new Vector4(MathF.Pow(2f, Math.Clamp(totalExposureEv, -10f, 10f)), (float)(uint)options.ToneMapping, 1f, 1f),
            ToneMapTints = new Vector4(1f, 1f, 1f, rayGiOcclusion),
            OutlineGlobal = new Vector4(outlineBaseWidth, featureOpts.OutlineClipWClampMin, featureOpts.OutlineClipWClampMax, 1f),

            GlobalTexIndices = new UInt4(prepared.WhiteTexSrv, prepared.FlatNormalTexSrv, prepared.SkyIrradianceCubeSrv, prepared.SkyRadianceCubeSrv),
            ShadowTexIndices = new UInt4(uint.MaxValue, uint.MaxValue, uint.MaxValue, uint.MaxValue),
            AuxResourceIndices = new UInt4(uint.MaxValue, rayGiSrv, prepared.NativeLightsBufferSrv, prepared.NativeLightGpuCount),
            FrameFeatureFlags = new UInt4(
                (prepared.SkyIrradianceCubeSrv != uint.MaxValue ? ModernV2FrameFeatureFlags.HasSkyEnv : 0u)
                | (prepared.AllowCharacterSkyDiffuseAmbient ? ModernV2FrameFeatureFlags.AllowCharacterSky : 0u)
                | (prepared.HasExplicitSkyOrEnvFill ? ModernV2FrameFeatureFlags.HasEnvFill : 0u)
                | (prepared.HasPhysicalStage ? ModernV2FrameFeatureFlags.HasPhysicalStage : 0u),
                (rayGiSrv != uint.MaxValue ? ModernV2FrameFeatureFlags.GiEnabled : 0u)
                | (rayGiComposition == RayGiComposition.Additive ? ModernV2FrameFeatureFlags.GiAdditive : 0u)
                | (rayGiComposition == RayGiComposition.ToonPalette && rayGiToonResponse == RayGiToonResponse.PreservePaletteBands
                    ? ModernV2FrameFeatureFlags.GiPreserveBands : 0u),
                hairDepthActive ? 1u : 0u,
                (prepared.VertexExtrasBuffer is not null ? 1u : 0u) | (featureOpts.UseWorldSpaceSphereMap ? 2u : 0u)),
            NativeShadowMeta = new UInt4(
                uint.MaxValue, prepared.NativeShadowMatricesBufferSrv,
                (uint)prepared.NativeShadowAtlasLayout.Columns, (uint)prepared.NativeShadowAtlasLayout.Rows),
            PbrIblParams = new Vector4(
                prepared.SkyPrefilterMaxMip, lightOpts.CharacterSpecularIblStrength,
                prepared.SkyPrefilterCubeSrv != uint.MaxValue ? 1f : 0f, lightOpts.SurfaceResponse),
            PbrResourceIndices = new UInt4(prepared.SkyPrefilterCubeSrv, 0u, 0u, 0u),
            CharacterAmbient = prepared.CharacterAmbient,
            SkyTintAndRotation = new Vector4(prepared.SkyTint, prepared.SkyRotationRadians),
        };
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        RetireBufferSafe(committedPrevVertexBuffer);
        committedPrevVertexBuffer = null;
        RetireBufferSafe(stagingPrevVertexBuffer);
        stagingPrevVertexBuffer = null;
        RetireBufferSafe(pendingNewStagingVertexBuffer);
        pendingNewStagingVertexBuffer = null;
        renderGraph.Dispose();
        geometryPasses.Dispose();
        textures.Dispose();
        shaders.Dispose();
        bindless.Dispose();
    }
}
