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
internal sealed class ModernV2Renderer : IDisposable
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
        pendingNewStagingVertexBuffer?.Dispose();
        pendingNewStagingVertexBuffer = null;
        pendingNewStagingCapacityBytes = 0;
        hasCommittedPrev = false;
        hasCommittedPrevVertices = false;
        pendingPrevVertexCopied = false;
        hasPendingCommit = false;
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
        void Mix(int value)
        {
            hash ^= unchecked((uint)value);
            hash *= prime;
        }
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
        SceneSnapshot scene,
        ID3D12Resource? currentVertexBuffer,
        bool resetVelocityHistory,
        ulong topologyHash)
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
        D3D12RecordingContext context,
        SceneSnapshot scene,
        ID3D12Resource vertexBuffer,
        ulong topologyHash)
    {
        ulong requiredBytes = checked((ulong)scene.VertexCount * 32UL);
        if (requiredBytes == 0UL)
        {
            pendingPrevVertexCopied = false;
            return;
        }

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

    internal void BeginExternalFrame(int sceneTextureCount, int sampleCount, int sceneMaterialCount = 0)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        int perSample = Math.Max(1024, checked(sceneTextureCount * 4 + sceneMaterialCount * 15 + 1024));
        int estimatedSrvs = Math.Max(4096, checked(perSample * Math.Max(1, sampleCount) + 1024));
        bindless.BeginFrame(estimatedSrvs);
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
        msaaSamples = msaaSamples is 2 or 4 or 8 ? msaaSamples : 1;

        var options = frame.Options?.ModernV2 ?? ModernV2Options.Default;
        options.Validate();

        var shadowOpts = options.EffectiveShadow;
        var lightOpts = options.EffectiveLightingFeedback;
        var featureOpts = options.EffectiveFeatures;
        var scene = frame.Surface.Snapshot;
        var camera = frame.Options?.CameraOverride ?? scene.Camera;
        int displayWidth = displayOutput.Width;
        int displayHeight = displayOutput.Height;
        bool emptyScene = scene.IsEmpty || vertexBuffer is null || indexBuffer is null;
        bool straightAlpha = frame.Options?.AlphaOutput == FrameAlphaOutput.Straight;

        // Compute estimated bindless SRV slots and initialize per-slot ring once per frame.
        int estimatedSrvs = Math.Max(4096, checked(scene.Textures.Count * 4 + scene.Materials.Count * 15 + 1024));
        bindless.BeginFrame(estimatedSrvs);

        // Camera & previous-frame velocity matrices and previous-frame deformed vertices
        var (viewProj, invViewProj, viewMat, projMat) = ComputeCameraMatrices(camera, renderWidth, renderHeight);

        var prepared = analyzer.Prepare(
            context, frame, options, bindless, renderWidth, renderHeight, surfaceStyles, preparedSky, pluginStyles,
            cameraViewProjection: viewProj, transparentSamples: msaaSamples);

        var prevViewProj = (!resetVelocityHistory && hasCommittedPrev) ? committedPrevViewProj : viewProj;
        var prevWorld = (!resetVelocityHistory && hasCommittedPrev) ? committedPrevWorld : scene.World;
        var prevJitter = (!resetVelocityHistory && hasCommittedPrev) ? committedPrevJitter : camera.ProjectionJitterPixels;
        ulong topologyHash = emptyScene ? 0UL : ComputeVertexTopologyHash(scene);
        var prevVertexBuffer = emptyScene ? null : ResolvePreviousVertexBuffer(scene, vertexBuffer, resetVelocityHistory, topologyHash);
        pendingViewProj = viewProj;
        pendingWorld = scene.World;
        pendingJitter = camera.ProjectionJitterPixels;
        hasPendingCommit = true;
        runtime.OnAbort(AbortFrame);

        var bgSrgb = frame.Options?.BackgroundColor ?? new Vector4(20f / 255f, 24f / 255f, 32f / 255f, 1f);
        var bgLinearVec = D3D12ColorSpace.SrgbToLinear(bgSrgb);
        if (straightAlpha)
            bgLinearVec = new Vector4(bgLinearVec.X * bgLinearVec.W, bgLinearVec.Y * bgLinearVec.W, bgLinearVec.Z * bgLinearVec.W, bgLinearVec.W);
        var bgClearColor = new Color4(bgLinearVec.X, bgLinearVec.Y, bgLinearVec.Z, bgLinearVec.W);

        // Determine active optional passes
        bool pcsmActive = !emptyScene && prepared.Pcsm is not null && prepared.PcsmCasters.Count > 0;
        int csmCascadeCount = (!emptyScene && prepared.Csm is not null && prepared.CsmCasters.Count > 0)
            ? prepared.Csm.Cascades.Count : 0;
        bool eyeOverHairActive = !emptyScene && featureOpts.EnableEyeOverHairStencil
            && prepared.EyeOverHairDraws.Count > 0 && prepared.HairDepthDraws.Count > 0;
        bool hairDepthActive = !emptyScene && (shadowOpts.EnableHairOnFaceShadow || eyeOverHairActive)
            && prepared.HairDepthDraws.Count > 0;
        bool nativeShadowActive = !emptyScene && prepared.NativeShadowAtlasLayout.FaceCount > 0
            && prepared.NativeShadowFaces.Count > 0 && prepared.NativeShadowCasters.Count > 0
            && prepared.NativeShadowMatricesBufferSrv != uint.MaxValue;
        bool outlineActive = !emptyScene && prepared.OutlineDraws.Count > 0;
        bool translucentActive = !emptyScene && prepared.TranslucentDraws.Count > 0;
        bool groundShadowActive = !emptyScene && frame.Options?.GroundShadow is { } gs && gs.ProjectionDirection.Y < 0f && prepared.GroundShadowDraws.Count > 0;
        bool ssaoActive = !emptyScene && frame.Options?.ScreenSpaceAo is { IsActive: true };
        bool contactShadowActive = !emptyScene && IsContactShadowEnabled(shadowOpts);
        bool depthRimActive = !emptyScene && ((depthRimOptions is { IsActive: true })
            || (featureOpts.EnableSemanticMaskedDepthRim && lightOpts.RimStrength > 0f && depthRimOptions is null));
        bool bloomActive = bloomOptions is { IsActive: true };
        bool diffusionActive = diffusionOptions is { IsActive: true };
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

        int sceneDraws = 0;
        int postDraws = 0;
        int libHitsBefore = runtime.PipelineLibrary.LibraryHits;
        int libStoresBefore = runtime.PipelineLibrary.LibraryStores;

        // Build base FrameConstants (shadow & hair depth SRV indices patched inside graph once resources are realized).
        var baseFrameCb = BuildFrameConstants(
            frame, options, prepared, camera, renderWidth, renderHeight,
            viewProj, invViewProj, prevViewProj, viewMat, projMat, prevJitter,
            totalExposureEv, rayGiBufSrv, rayGiStrength,
            pcsmActive, csmCascadeCount, hairDepthActive,
            effectiveGiOcclusion, effectiveGiComposition, effectiveGiToonResponse);

        // If an external Linear HDR Temporal AA / FSR2 / XeSS / DLSS / RenderScale callback or BeforePostProcess/BeforeBloom
        // plugin hook is active, split into Graph 1 (Render-Res HDR) -> External Hooks/AA/Scale -> Graph 2 (Display-Res Bloom + ToneMap).
        // Otherwise run everything in ONE unified DAG RenderGraph for maximum intra-frame Placed Resource aliasing!
        bool splitForExternal = hdrUpscaleOrTaa is not null || beforePostProcessHook is not null || beforeBloomHook is not null;
        int straightAlphaMode = straightAlpha ? (deferStraightAlphaUnpremultiply ? 2 : 1) : 0;

        bool finiteBg = float.IsFinite(bgSrgb.X) && float.IsFinite(bgSrgb.Y)
            && float.IsFinite(bgSrgb.Z) && float.IsFinite(bgSrgb.W);
        float clampedBgAlpha = finiteBg ? Math.Clamp(bgSrgb.W, 0f, 1f) : 1f;
        bool emptyStraightZeroAlpha = (straightAlphaMode == 1
                && (clampedBgAlpha <= 1e-4f || MathF.Round(clampedBgAlpha * 255f) <= 0f))
            || (straightAlphaMode == 2 && clampedBgAlpha <= 1e-4f);
        bool emptyBlackBackground = emptyStraightZeroAlpha
            || (bgSrgb.X <= 0f && bgSrgb.Y <= 0f && bgSrgb.Z <= 0f);
        bool identityDisplayGrading = !diffusionActive
            && MathF.Abs(totalExposureEv) <= 1e-6f
            && options.ToneMapping == ModernV2ToneMappingMode.None
            && toneCurveOptions is not { IsActive: true };
        bool emptyFastPathEquivalent = finiteBg && (emptyBlackBackground || identityDisplayGrading);

        if (emptyScene && !skyBgActive && !splitForExternal && emptyFastPathEquivalent)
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
                Active: true,
                UsedV1Fallback: false,
                FallbackReason: null,
                ToneMappingMode: options.ToneMapping,
                PcsmActive: false,
                CsmCascadeCount: 0,
                HairDepthPrePassActive: false,
                EyeOverHairStencilActive: false,
                SmoothNormalOutlineActive: false,
                ContactShadowActive: false,
                SemanticSsaoActive: false,
                SemanticDepthRimActive: false,
                HdrBloomActive: bloomActive,
                SceneDrawCalls: 0,
                PostPassDrawCalls: 0,
                RenderGraph: null,
                PipelineLibraryHits: runtime.PipelineLibrary.LibraryHits - libHitsBefore,
                PipelineLibraryStores: runtime.PipelineLibrary.LibraryStores - libStoresBefore);
            LastStatistics = emptyStats;
            return new RecordResult(displayOutput, 0, 0, emptyStats);
        }

        int nativeShadowDraws = 0;
        RgExecutionStatistics rgStats;
        if (!splitForExternal)
        {
            rgStats = ExecuteUnifiedSingleGraph(
                context, frame, options, prepared, displayOutput, renderWidth, renderHeight, msaaSamples,
                vertexBuffer, prevVertexBuffer, indexBuffer, baseFrameCb, bgClearColor, prevWorld,
                preparedSky, depthRimOptions, bloomOptions, toneCurveOptions, diffusionOptions,
                emptyScene, straightAlphaMode, skyBgActive, pcsmActive, csmCascadeCount,
                hairDepthActive, nativeShadowActive, eyeOverHairActive, outlineActive, translucentActive, groundShadowActive,
                ssaoActive, depthRimActive, bloomActive, diffusionActive, totalExposureEv,
                ref sceneDraws, ref postDraws, d => nativeShadowDraws += d);
            displayOutput.Initialized = true;
            onChannelRecorded?.Invoke("modern-v2:tonemap-srgb", displayOutput);
        }
        else
        {
            rgStats = ExecuteSplitExternalGraphs(
                context, frame, options, prepared, displayOutput, renderWidth, renderHeight, displayWidth, displayHeight, msaaSamples,
                vertexBuffer, prevVertexBuffer, indexBuffer, baseFrameCb, bgClearColor, prevWorld,
                preparedSky, depthRimOptions, bloomOptions, toneCurveOptions, diffusionOptions,
                hdrUpscaleOrTaa, beforePostProcessHook, beforeBloomHook,
                emptyScene, straightAlphaMode, skyBgActive, pcsmActive, csmCascadeCount,
                hairDepthActive, nativeShadowActive, eyeOverHairActive, outlineActive, translucentActive, groundShadowActive,
                ssaoActive, depthRimActive, bloomActive, diffusionActive, totalExposureEv,
                ref sceneDraws, ref postDraws, onChannelRecorded, d => nativeShadowDraws += d);
            displayOutput.Initialized = true;
            onChannelRecorded?.Invoke("modern-v2:tonemap-srgb", displayOutput);
        }

        LastNativeLightStatistics = !emptyScene && (prepared.NativeLightCount > 0 || OriginalStyleHelpers.HasNativeLights(frame))
            ? new D3D12NativeLightStatistics(
                (int)prepared.NativeLightCount,
                prepared.NativeShadowFaces.Count,
                nativeShadowDraws,
                NativeLightShadowAtlasLayout.TileSize,
                rayGiBuffer is not null)
            {
                ShadowCasterDraws = prepared.NativeShadowFaces.Count * prepared.NativeShadowCasters.Count,
            }
            : null;

        if (!emptyScene)
            CapturePreviousVertexBuffer(context, scene, vertexBuffer!, topologyHash);
        else
            pendingPrevVertexCopied = false;

        var stats = new ModernV2FrameStatistics(
            Active: true,
            UsedV1Fallback: false,
            FallbackReason: null,
            ToneMappingMode: options.ToneMapping,
            PcsmActive: pcsmActive,
            CsmCascadeCount: csmCascadeCount,
            HairDepthPrePassActive: hairDepthActive,
            EyeOverHairStencilActive: eyeOverHairActive,
            SmoothNormalOutlineActive: outlineActive && featureOpts.EnableSmoothNormalOutline,
            ContactShadowActive: contactShadowActive,
            SemanticSsaoActive: ssaoActive,
            SemanticDepthRimActive: depthRimActive,
            HdrBloomActive: bloomActive,
            SceneDrawCalls: sceneDraws,
            PostPassDrawCalls: postDraws,
            RenderGraph: rgStats,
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
        msaaSamples = msaaSamples is 2 or 4 or 8 ? msaaSamples : 1;

        var options = frame.Options?.ModernV2 ?? ModernV2Options.Default;
        options.Validate();
        var shadowOpts = options.EffectiveShadow;
        var lightOpts = options.EffectiveLightingFeedback;
        var featureOpts = options.EffectiveFeatures;
        var scene = frame.Surface.Snapshot;
        var camera = frame.Options?.CameraOverride ?? scene.Camera;
        int renderWidth = sampleHdrOut.Width;
        int renderHeight = sampleHdrOut.Height;
        bool emptyScene = scene.IsEmpty || vertexBuffer is null || indexBuffer is null;
        bool straightAlpha = frame.Options?.AlphaOutput == FrameAlphaOutput.Straight;

        var (viewProj, invViewProj, viewMat, projMat) = ComputeCameraMatrices(camera, renderWidth, renderHeight);
        var prepared = analyzer.Prepare(
            context, frame, options, bindless, renderWidth, renderHeight, surfaceStyles, preparedSky, pluginStyles,
            cameraViewProjection: viewProj, transparentSamples: msaaSamples);
        var prevViewProj = (!resetVelocityHistory && hasCommittedPrev) ? committedPrevViewProj : viewProj;
        var prevWorld = (!resetVelocityHistory && hasCommittedPrev) ? committedPrevWorld : scene.World;
        var prevJitter = (!resetVelocityHistory && hasCommittedPrev) ? committedPrevJitter : camera.ProjectionJitterPixels;
        ulong topologyHash = emptyScene ? 0UL : ComputeVertexTopologyHash(scene);
        var prevVertexBuffer = emptyScene ? null : ResolvePreviousVertexBuffer(scene, vertexBuffer, resetVelocityHistory, topologyHash);
        if (recordPendingVelocity)
        {
            pendingViewProj = viewProj;
            pendingWorld = scene.World;
            pendingJitter = camera.ProjectionJitterPixels;
            hasPendingCommit = true;
            runtime.OnAbort(AbortFrame);
        }

        var bgSrgb = frame.Options?.BackgroundColor ?? new Vector4(20f / 255f, 24f / 255f, 32f / 255f, 1f);
        var bgLinearVec = D3D12ColorSpace.SrgbToLinear(bgSrgb);
        if (straightAlpha)
            bgLinearVec = new Vector4(bgLinearVec.X * bgLinearVec.W, bgLinearVec.Y * bgLinearVec.W, bgLinearVec.Z * bgLinearVec.W, bgLinearVec.W);
        var bgClearColor = new Color4(bgLinearVec.X, bgLinearVec.Y, bgLinearVec.Z, bgLinearVec.W);

        bool pcsmActive = !emptyScene && prepared.Pcsm is not null && prepared.PcsmCasters.Count > 0;
        int csmCascadeCount = (!emptyScene && prepared.Csm is not null && prepared.CsmCasters.Count > 0) ? prepared.Csm.Cascades.Count : 0;
        bool eyeOverHairActive = !emptyScene && featureOpts.EnableEyeOverHairStencil && prepared.EyeOverHairDraws.Count > 0 && prepared.HairDepthDraws.Count > 0;
        bool hairDepthActive = !emptyScene && (shadowOpts.EnableHairOnFaceShadow || eyeOverHairActive) && prepared.HairDepthDraws.Count > 0;
        bool nativeShadowActive = !emptyScene && prepared.NativeShadowAtlasLayout.FaceCount > 0
            && prepared.NativeShadowFaces.Count > 0 && prepared.NativeShadowCasters.Count > 0
            && prepared.NativeShadowMatricesBufferSrv != uint.MaxValue;
        bool outlineActive = !emptyScene && prepared.OutlineDraws.Count > 0;
        bool translucentActive = !emptyScene && prepared.TranslucentDraws.Count > 0;
        bool groundShadowActive = !emptyScene && frame.Options?.GroundShadow is { } gs && gs.ProjectionDirection.Y < 0f && prepared.GroundShadowDraws.Count > 0;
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

        var activeFrameCb = BuildFrameConstants(
            frame, options, prepared, camera, renderWidth, renderHeight,
            viewProj, invViewProj, prevViewProj, viewMat, projMat, prevJitter,
            totalExposureEv, rayGiBufSrv, rayGiStrength,
            pcsmActive, csmCascadeCount, hairDepthActive,
            effectiveGiOcclusion, effectiveGiComposition, effectiveGiToonResponse);
        ulong activeFrameCbv = context.UploadConstants(activeFrameCb);

        int localSceneDraws = 0;
        int localPostDraws = 0;

        renderGraph.BeginGraph();
        var (rgHdrA, rgNormal, rgVelocity, rgSemanticTransient, rgSceneDepth, rgPcsm, rgCsm, rgHairDepth, rgNativeShadow) =
            DeclareRenderResResources(renderWidth, renderHeight, bgClearColor, prepared, pcsmActive, csmCascadeCount, hairDepthActive, nativeShadowActive);

        var rgExportHdr = renderGraph.ImportTexture(sampleHdrOut.Name, sampleHdrOut.Resource, sampleHdrOut.State, ResourceStates.NonPixelShaderResource,
            renderWidth, renderHeight, sampleHdrOut.Format, rtv: sampleHdrOut.Handle);
        var rgSemantic = exportSemanticOut is not null
            ? renderGraph.ImportTexture(exportSemanticOut.Name, exportSemanticOut.Resource, exportSemanticOut.State, ResourceStates.PixelShaderResource,
                renderWidth, renderHeight, exportSemanticOut.Format, rtv: exportSemanticOut.Handle)
            : rgSemanticTransient;

        bool needsPostTarget = ssaoActive || depthRimActive;
        var baseHdrTarget = needsPostTarget ? rgHdrA : rgExportHdr;

        uint pcsmSrv = uint.MaxValue;
        uint[] csmSrvs = [uint.MaxValue, uint.MaxValue, uint.MaxValue];
        uint hairDepthSrv = uint.MaxValue;
        uint nativeShadowSrv = uint.MaxValue;
        void RefreshFrameCb()
        {
            activeFrameCb.ShadowTexIndices = new UInt4(pcsmSrv, csmSrvs[0], csmSrvs[1], csmSrvs[2]);
            activeFrameCb.AuxResourceIndices = new UInt4(hairDepthSrv, activeFrameCb.AuxResourceIndices.Y,
                activeFrameCb.AuxResourceIndices.Z, activeFrameCb.AuxResourceIndices.W);
            activeFrameCb.NativeShadowMeta = new UInt4(
                nativeShadowSrv,
                prepared.NativeShadowMatricesBufferSrv,
                (uint)prepared.NativeShadowAtlasLayout.Columns,
                (uint)prepared.NativeShadowAtlasLayout.Rows);
            activeFrameCbv = context.UploadConstants(activeFrameCb);
        }

        int nativeShadowDraws = 0;
        AddShadowAndHairDepthPasses(
            frame, options, prepared, vertexBuffer, indexBuffer, prevWorld,
            rgPcsm, rgCsm, rgHairDepth, rgNativeShadow, renderWidth, renderHeight,
            pcsmActive, csmCascadeCount, hairDepthActive, nativeShadowActive,
            () => activeFrameCbv, d => localSceneDraws += d, d => nativeShadowDraws += d);

        AddGeometryAndSkyWithOptionalMsaa(
            frame, options, prepared, vertexBuffer, prevVertexBuffer, indexBuffer, prevWorld, bgClearColor,
            preparedSky, renderWidth, renderHeight, msaaSamples, emptyScene, skyBgActive,
            pcsmActive, csmCascadeCount, hairDepthActive, nativeShadowActive, eyeOverHairActive, outlineActive, translucentActive, groundShadowActive,
            baseHdrTarget, rgNormal, rgVelocity, rgSemantic, rgSceneDepth, rgPcsm, rgCsm, rgHairDepth, rgNativeShadow,
            (pSrv, c0, c1, c2, hSrv, nSrv) =>
            {
                pcsmSrv = pSrv; csmSrvs[0] = c0; csmSrvs[1] = c1; csmSrvs[2] = c2; hairDepthSrv = hSrv; nativeShadowSrv = nSrv;
                RefreshFrameCb();
            },
            () => activeFrameCbv, d => localSceneDraws += d, d => localPostDraws += d);

        if (needsPostTarget)
        {
            _ = AddLinearScreenSpacePasses(
                frame, options, renderWidth, renderHeight, depthRimOptions,
                ssaoActive, depthRimActive,
                baseHdrTarget, rgSceneDepth, rgNormal, rgSemantic,
                () => activeFrameCbv, d => localPostDraws += d, finalOutputOverride: rgExportHdr);
        }

        if (exportDepthR32Out is not null)
        {
            var rgDepthR32 = renderGraph.ImportTexture(exportDepthR32Out.Name, exportDepthR32Out.Resource,
                exportDepthR32Out.State, ResourceStates.PixelShaderResource,
                renderWidth, renderHeight, exportDepthR32Out.Format, rtv: exportDepthR32Out.Handle);
            var rgScratchReactive = renderGraph.CreateTransientTexture(new RgTextureDesc(
                "V2.SsaaScratchReactive", renderWidth, renderHeight, Format.R8_UNorm, ResourceFlags.AllowRenderTarget));
            renderGraph.AddPass("V2.ExtractDepthForHook",
                b =>
                {
                    b.Read(rgSemantic, RgResourceUsage.PixelShaderRead);
                    b.Read(rgSceneDepth, RgResourceUsage.PixelShaderRead);
                    b.Write(rgScratchReactive, RgResourceUsage.RenderTarget);
                    b.Write(rgDepthR32, RgResourceUsage.RenderTarget);
                },
                ctx =>
                {
                    uint semSrv = bindless.AllocateTex2DSrv(ctx.GetResource(rgSemantic), Format.R8G8B8A8_UNorm);
                    uint depthSrv = bindless.AllocateTex2DSrv(ctx.GetResource(rgSceneDepth), Format.R32_Float_X8X24_Typeless);
                    postPasses.RecordExtractReactiveAndDepth(ctx.RecordingContext,
                        ctx.GetRtv(rgScratchReactive), ctx.GetRtv(rgDepthR32),
                        renderWidth, renderHeight, activeFrameCbv, semSrv, depthSrv);
                    localPostDraws++;
                });
        }

        var stats = renderGraph.Execute(context);
        LastNativeLightStatistics = !emptyScene && (prepared.NativeLightCount > 0 || OriginalStyleHelpers.HasNativeLights(frame))
            ? new D3D12NativeLightStatistics(
                (int)prepared.NativeLightCount,
                prepared.NativeShadowFaces.Count,
                nativeShadowDraws,
                NativeLightShadowAtlasLayout.TileSize,
                rayGiBuffer is not null)
            {
                ShadowCasterDraws = prepared.NativeShadowFaces.Count * prepared.NativeShadowCasters.Count,
            }
            : null;
        if (recordPendingVelocity)
        {
            if (!emptyScene)
                CapturePreviousVertexBuffer(context, scene, vertexBuffer!, topologyHash);
            else
                pendingPrevVertexCopied = false;
        }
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

        return new SsaaSampleResult(
            localSceneDraws, localPostDraws,
            pcsmActive, csmCascadeCount, hairDepthActive, eyeOverHairActive,
            outlineActive && featureOpts.EnableSmoothNormalOutline,
            contactShadowActive, ssaoActive, depthRimActive, stats);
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
        bindless.BeginFrame(256);
        var options = frame.Options?.ModernV2 ?? ModernV2Options.Default;
        var effectiveToneMapping = toneMappingOverride ?? options.ToneMapping;
        int displayWidth = displayOutput.Width;
        int displayHeight = displayOutput.Height;
        bool straightAlpha = frame.Options?.AlphaOutput == FrameAlphaOutput.Straight;
        int straightAlphaMode = straightAlpha ? (deferStraightAlphaUnpremultiply ? 2 : 1) : 0;
        bool bloomActive = bloomOptions is { IsActive: true };
        bool diffusionActive = diffusionOptions is { IsActive: true };
        float totalExposureEv = options.ExposureEv + (frame.Lighting?.Settings.ExposureEv ?? 0f);

        var dummyFrameCb = new ModernV2FrameConstants
        {
            ViewportMetrics = new Vector4(displayWidth, displayHeight, 1f / displayWidth, 1f / displayHeight),
            ToneMapParams = new Vector4(MathF.Pow(2f, Math.Clamp(totalExposureEv, -10f, 10f)), (float)(uint)effectiveToneMapping, 1f, 1f),
            ToneMapTints = Vector4.One,
            NativeShadowMeta = new UInt4(uint.MaxValue, uint.MaxValue, 0u, 0u),
        };
        ulong frameCbv = context.UploadConstants(dummyFrameCb);
        int localPostDraws = 0;

        renderGraph.BeginGraph();
        var rgDisplayHdrIn = renderGraph.ImportTexture(
            displayHdrInput.Name, displayHdrInput.Resource,
            displayHdrInput.State, ResourceStates.PixelShaderResource,
            displayWidth, displayHeight, displayHdrInput.Format,
            rtv: displayHdrInput.Handle);
        var rgDisplayOut = renderGraph.ImportTexture(
            displayOutput.Name, displayOutput.Resource,
            displayOutput.State, ResourceStates.RenderTarget,
            displayWidth, displayHeight, displayOutput.Format,
            rtv: displayOutput.Handle);
        var rgSemanticIn = semanticMaskInput is not null
            ? renderGraph.ImportTexture(
                semanticMaskInput.Name, semanticMaskInput.Resource,
                semanticMaskInput.State, ResourceStates.PixelShaderResource,
                semanticMaskInput.Width, semanticMaskInput.Height, semanticMaskInput.Format,
                rtv: semanticMaskInput.Handle)
            : RgTextureHandle.Invalid;

        var postHdr = rgDisplayHdrIn;
        if (diffusionActive && diffusionOptions is not null)
            postHdr = AddHdrDiffusionPasses(displayWidth, displayHeight, postHdr, diffusionOptions, () => frameCbv, d => localPostDraws += d);
        if (bloomActive && bloomOptions is not null)
            postHdr = AddHdrBloomPasses(displayWidth, displayHeight, postHdr, rgSemanticIn, bloomOptions, () => frameCbv, d => localPostDraws += d);

        AddToneMappingPass(
            displayWidth, displayHeight, postHdr, rgDisplayOut, displayOutput.Format,
            effectiveToneMapping, totalExposureEv, toneCurveOptions, straightAlphaMode,
            () => frameCbv, d => localPostDraws += d);

        var stats = renderGraph.Execute(context);
        displayHdrInput.State = ResourceStates.PixelShaderResource;
        if (semanticMaskInput is not null) semanticMaskInput.State = ResourceStates.PixelShaderResource;
        displayOutput.State = ResourceStates.RenderTarget;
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
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(hdrTarget);
        ArgumentNullException.ThrowIfNull(depthTarget);
        if (hdrTarget.Format != Format.R16G16B16A16_Float || depthTarget.Format != Format.D32_Float_S8X24_UInt)
            throw new ArgumentException("Path tracing styled overlay requires R16G16B16A16_Float HDR target and D32_Float_S8X24_UInt depth.", nameof(hdrTarget));

        var scene = frame.Surface.Snapshot;
        if (scene.IsEmpty || vertexBuffer is null || indexBuffer is null)
            return (0, null);

        var options = frame.Options?.ModernV2 ?? ModernV2Options.Default;
        options.Validate();
        var shadowOpts = options.EffectiveShadow;
        var featureOpts = options.EffectiveFeatures;
        var camera = frame.Options?.CameraOverride ?? scene.Camera;
        int width = hdrTarget.Width;
        int height = hdrTarget.Height;

        bindless.BeginFrame(Math.Max(4096, checked(scene.Textures.Count * 4 + scene.Materials.Count * 15 + 1024)));
        var (viewProj, invViewProj, viewMat, projMat) = ComputeCameraMatrices(camera, width, height);
        var prepared = analyzer.Prepare(
            context, frame, options, bindless, width, height, surfaceStyles, preparedSky, pluginStyles,
            cameraViewProjection: viewProj, excludePhysicalStage: true, transparentSamples: 1);

        if (prepared.OpaqueDraws.Count == 0 && prepared.TranslucentDraws.Count == 0
            && prepared.OutlineDraws.Count == 0 && prepared.EyeOverHairDraws.Count == 0)
            return (0, null);

        bool pcsmActive = shadowOpts.EnablePerCharacterShadow && prepared.Pcsm is not null && prepared.PcsmCasters.Count > 0;
        int csmCascadeCount = shadowOpts.EnableSceneCsm && prepared.Csm is { Cascades.Count: > 0 } && prepared.CsmCasters.Count > 0
            ? prepared.Csm.Cascades.Count : 0;
        bool hairDepthActive = prepared.HairDepthDraws.Count > 0
            && ((featureOpts.EnableEyeOverHairStencil && prepared.EyeOverHairDraws.Count > 0)
                || (shadowOpts.EnableHairOnFaceShadow && prepared.Materials.Any(m => MaterialSemanticClassifier.ReceivesHairOnFaceShadow(m.CoreRole))));
        bool nativeShadowActive = prepared.NativeShadowFaces.Count > 0 && prepared.NativeShadowCasters.Count > 0;
        bool eyeOverHairActive = featureOpts.EnableEyeOverHairStencil && prepared.EyeOverHairDraws.Count > 0 && hairDepthActive;
        bool outlineActive = prepared.OutlineDraws.Count > 0;
        bool translucentActive = prepared.TranslucentDraws.Count > 0;
        float totalExposureEv = options.ExposureEv + (frame.Lighting?.Settings.ExposureEv ?? 0f);

        var frameCbTemplate = BuildFrameConstants(
            frame, options, prepared, camera, width, height, viewProj, invViewProj, viewProj, viewMat, projMat,
            Vector2.Zero, totalExposureEv, uint.MaxValue, 0f,
            pcsmActive, csmCascadeCount, hairDepthActive);
        var activeFrameCb = frameCbTemplate;
        ulong activeFrameCbv = context.UploadConstants(activeFrameCb);

        renderGraph.BeginGraph();
        var rgHdr = renderGraph.ImportTexture(
            hdrTarget.Name, hdrTarget.Resource,
            hdrTarget.State, ResourceStates.PixelShaderResource,
            width, height, hdrTarget.Format, rtv: hdrTarget.Handle);
        var rgSceneDepth = renderGraph.ImportTexture(
            depthTarget.Name, depthTarget.Resource,
            depthTarget.State, ResourceStates.DepthWrite,
            width, height, depthTarget.Format, dsv: depthTarget.Handle);

        var zeroClearF4 = new ClearValue(Format.R16G16B16A16_Float, new Color4(0f, 0f, 0f, 0f));
        var zeroClearF2 = new ClearValue(Format.R32G32_Float, new Color4(0f, 0f, 0f, 0f));
        var zeroClearU4 = new ClearValue(Format.R8G8B8A8_UNorm, new Color4(0f, 0f, 0f, 0f));
        var depth32Clear = new ClearValue(Format.D32_Float, new DepthStencilValue(1f, 0));
        var hairDepthClear = new ClearValue(Format.D32_Float, new DepthStencilValue(0f, 0));

        var rgNormal = renderGraph.CreateTransientTexture(new RgTextureDesc("V2.PtNormal", width, height, Format.R16G16B16A16_Float, ResourceFlags.AllowRenderTarget, OptimizedClearValue: zeroClearF4));
        var rgVelocity = renderGraph.CreateTransientTexture(new RgTextureDesc("V2.PtVelocity", width, height, Format.R32G32_Float, ResourceFlags.AllowRenderTarget, OptimizedClearValue: zeroClearF2));
        var rgSemantic = renderGraph.CreateTransientTexture(new RgTextureDesc("V2.PtSemantic", width, height, Format.R8G8B8A8_UNorm, ResourceFlags.AllowRenderTarget, OptimizedClearValue: zeroClearU4));
        var rgPcsm = pcsmActive
            ? renderGraph.CreateTransientTexture(new RgTextureDesc("V2.PtPCSM", prepared.Pcsm!.Resolution, prepared.Pcsm.Resolution, Format.R32_Typeless, ResourceFlags.AllowDepthStencil, OptimizedClearValue: depth32Clear, DsvFormat: Format.D32_Float, SrvFormat: Format.R32_Float))
            : RgTextureHandle.Invalid;
        var rgCsm = new RgTextureHandle[3] { RgTextureHandle.Invalid, RgTextureHandle.Invalid, RgTextureHandle.Invalid };
        for (int c = 0; c < csmCascadeCount; c++)
        {
            rgCsm[c] = renderGraph.CreateTransientTexture(new RgTextureDesc($"V2.PtCSM.{c}", prepared.Csm!.Resolution, prepared.Csm.Resolution, Format.R32_Typeless, ResourceFlags.AllowDepthStencil, OptimizedClearValue: depth32Clear, DsvFormat: Format.D32_Float, SrvFormat: Format.R32_Float));
        }
        var rgHairDepth = hairDepthActive
            ? renderGraph.CreateTransientTexture(new RgTextureDesc("V2.PtHairDepth", width, height, Format.R32_Typeless, ResourceFlags.AllowDepthStencil, OptimizedClearValue: hairDepthClear, DsvFormat: Format.D32_Float, SrvFormat: Format.R32_Float))
            : RgTextureHandle.Invalid;
        var rgNativeShadow = nativeShadowActive
            ? renderGraph.CreateTransientTexture(new RgTextureDesc("V2.PtNativeShadow", prepared.NativeShadowAtlasLayout.Width, prepared.NativeShadowAtlasLayout.Height, Format.R32_Typeless, ResourceFlags.AllowDepthStencil, OptimizedClearValue: depth32Clear, DsvFormat: Format.D32_Float, SrvFormat: Format.R32_Float))
            : RgTextureHandle.Invalid;

        int localDraws = 0;
        AddShadowAndHairDepthPasses(
            frame, options, prepared, vertexBuffer, indexBuffer, scene.World,
            rgPcsm, rgCsm, rgHairDepth, rgNativeShadow, width, height,
            pcsmActive, csmCascadeCount, hairDepthActive, nativeShadowActive,
            () => activeFrameCbv, d => localDraws += d);

        renderGraph.AddPass("V2.PtStyled.ClearScratch",
            b =>
            {
                b.Write(rgNormal, RgResourceUsage.RenderTarget);
                b.Write(rgVelocity, RgResourceUsage.RenderTarget);
                b.Write(rgSemantic, RgResourceUsage.RenderTarget);
                b.Write(rgSceneDepth, RgResourceUsage.DepthWrite);
            },
            ctx =>
            {
                ctx.Commands.ClearRenderTargetView(ctx.GetRtv(rgNormal), new Color4(0f, 0f, 0f, 0f));
                ctx.Commands.ClearRenderTargetView(ctx.GetRtv(rgVelocity), new Color4(0f, 0f, 0f, 0f));
                ctx.Commands.ClearRenderTargetView(ctx.GetRtv(rgSemantic), new Color4(0f, 0f, 0f, 0f));
                ctx.Commands.ClearDepthStencilView(ctx.GetDsv(rgSceneDepth), ClearFlags.Stencil, 0f, 0);
            });

        bool boundShadows = false;
        void EnsureShadowSrvsBound(RgPassContext ctx)
        {
            if (boundShadows) return;
            boundShadows = true;
            uint pSrv = (pcsmActive && rgPcsm.IsValid) ? bindless.AllocateTex2DSrv(ctx.GetResource(rgPcsm), Format.R32_Float) : uint.MaxValue;
            uint c0 = (csmCascadeCount > 0 && rgCsm[0].IsValid) ? bindless.AllocateTex2DSrv(ctx.GetResource(rgCsm[0]), Format.R32_Float) : uint.MaxValue;
            uint c1 = (csmCascadeCount > 1 && rgCsm[1].IsValid) ? bindless.AllocateTex2DSrv(ctx.GetResource(rgCsm[1]), Format.R32_Float) : uint.MaxValue;
            uint c2 = (csmCascadeCount > 2 && rgCsm[2].IsValid) ? bindless.AllocateTex2DSrv(ctx.GetResource(rgCsm[2]), Format.R32_Float) : uint.MaxValue;
            uint hSrv = (hairDepthActive && rgHairDepth.IsValid) ? bindless.AllocateTex2DSrv(ctx.GetResource(rgHairDepth), Format.R32_Float) : uint.MaxValue;
            uint nSrv = (nativeShadowActive && rgNativeShadow.IsValid) ? bindless.AllocateTex2DSrv(ctx.GetResource(rgNativeShadow), Format.R32_Float) : uint.MaxValue;
            activeFrameCb.ShadowTexIndices = new UInt4(pSrv, c0, c1, c2);
            activeFrameCb.AuxResourceIndices = new UInt4(hSrv, activeFrameCb.AuxResourceIndices.Y, activeFrameCb.AuxResourceIndices.Z, activeFrameCb.AuxResourceIndices.W);
            activeFrameCb.NativeShadowMeta = new UInt4(nSrv, prepared.NativeShadowMatricesBufferSrv, (uint)prepared.NativeShadowAtlasLayout.Columns, (uint)prepared.NativeShadowAtlasLayout.Rows);
            activeFrameCbv = context.UploadConstants(activeFrameCb);
        }

        void DeclareShadowReads(RgPassBuilder b)
        {
            if (pcsmActive && rgPcsm.IsValid) b.Read(rgPcsm, RgResourceUsage.PixelShaderRead);
            for (int c = 0; c < csmCascadeCount; c++)
                if (rgCsm[c].IsValid) b.Read(rgCsm[c], RgResourceUsage.PixelShaderRead);
            if (hairDepthActive && rgHairDepth.IsValid) b.Read(rgHairDepth, RgResourceUsage.PixelShaderRead);
            if (nativeShadowActive && rgNativeShadow.IsValid) b.Read(rgNativeShadow, RgResourceUsage.PixelShaderRead);
        }

        if (prepared.OpaqueDraws.Count > 0)
        {
            renderGraph.AddPass("V2.PtStyled.OpaqueBase",
                b =>
                {
                    DeclareShadowReads(b);
                    b.Write(rgHdr, RgResourceUsage.RenderTarget);
                    b.Write(rgNormal, RgResourceUsage.RenderTarget);
                    b.Write(rgVelocity, RgResourceUsage.RenderTarget);
                    b.Write(rgSemantic, RgResourceUsage.RenderTarget);
                    b.Write(rgSceneDepth, RgResourceUsage.DepthWrite);
                },
                ctx =>
                {
                    EnsureShadowSrvsBound(ctx);
                    CpuDescriptorHandle[] rtvs = [ctx.GetRtv(rgHdr), ctx.GetRtv(rgNormal), ctx.GetRtv(rgVelocity), ctx.GetRtv(rgSemantic)];
                    localDraws += geometryPasses.RecordOpaqueBasePass(
                        ctx.RecordingContext, frame, prepared, vertexBuffer, vertexBuffer, indexBuffer,
                        rtvs, ctx.GetDsv(rgSceneDepth), width, height, activeFrameCbv, options, scene.World, sampleCount: 1);
                });
        }

        if (outlineActive)
        {
            renderGraph.AddPass("V2.PtStyled.PreOutline",
                b =>
                {
                    b.Read(rgSceneDepth, RgResourceUsage.DepthRead);
                    b.Write(rgHdr, RgResourceUsage.RenderTarget);
                    b.Write(rgNormal, RgResourceUsage.RenderTarget);
                    b.Write(rgVelocity, RgResourceUsage.RenderTarget);
                    b.Write(rgSemantic, RgResourceUsage.RenderTarget);
                },
                ctx =>
                {
                    CpuDescriptorHandle[] rtvs = [ctx.GetRtv(rgHdr), ctx.GetRtv(rgNormal), ctx.GetRtv(rgVelocity), ctx.GetRtv(rgSemantic)];
                    localDraws += geometryPasses.RecordPreOutlinePass(
                        ctx.RecordingContext, frame, prepared, vertexBuffer, vertexBuffer, indexBuffer,
                        rtvs, ctx.GetReadOnlyDsv(rgSceneDepth), width, height, activeFrameCbv, options, scene.World, sampleCount: 1);
                });
        }

        AddOpaqueContactShadowPass(width, height, sampleCount: 1, shadowOpts,
            rgHdr, rgSceneDepth, rgNormal, rgSemantic, () => activeFrameCbv, _ => { });

        if (translucentActive)
        {
            renderGraph.AddPass("V2.PtStyled.Translucent",
                b =>
                {
                    DeclareShadowReads(b);
                    b.Write(rgSceneDepth, RgResourceUsage.DepthWrite);
                    b.Write(rgHdr, RgResourceUsage.RenderTarget);
                    b.Write(rgNormal, RgResourceUsage.RenderTarget);
                    b.Write(rgVelocity, RgResourceUsage.RenderTarget);
                    b.Write(rgSemantic, RgResourceUsage.RenderTarget);
                },
                ctx =>
                {
                    EnsureShadowSrvsBound(ctx);
                    CpuDescriptorHandle[] rtvs = [ctx.GetRtv(rgHdr), ctx.GetRtv(rgNormal), ctx.GetRtv(rgVelocity), ctx.GetRtv(rgSemantic)];
                    localDraws += geometryPasses.RecordTranslucentPass(
                        ctx.RecordingContext, frame, prepared, vertexBuffer, vertexBuffer, indexBuffer,
                        rtvs, ctx.GetDsv(rgSceneDepth), width, height, activeFrameCbv, options, scene.World, sampleCount: 1);
                });
        }

        if (eyeOverHairActive)
        {
            renderGraph.AddPass("V2.PtStyled.EyeOverHair",
                b =>
                {
                    DeclareShadowReads(b);
                    b.Read(rgSceneDepth, RgResourceUsage.DepthRead);
                    b.Write(rgHdr, RgResourceUsage.RenderTarget);
                    b.Write(rgNormal, RgResourceUsage.RenderTarget);
                    b.Write(rgVelocity, RgResourceUsage.RenderTarget);
                    b.Write(rgSemantic, RgResourceUsage.RenderTarget);
                },
                ctx =>
                {
                    EnsureShadowSrvsBound(ctx);
                    CpuDescriptorHandle[] rtvs = [ctx.GetRtv(rgHdr), ctx.GetRtv(rgNormal), ctx.GetRtv(rgVelocity), ctx.GetRtv(rgSemantic)];
                    localDraws += geometryPasses.RecordEyeOverHairPass(
                        ctx.RecordingContext, frame, prepared, vertexBuffer, vertexBuffer, indexBuffer,
                        rtvs, ctx.GetReadOnlyDsv(rgSceneDepth), width, height, activeFrameCbv, options, scene.World, sampleCount: 1);
                });
        }

        bool ssaoActive = frame.Options?.ScreenSpaceAo is { IsActive: true };
        bool depthRimActive = featureOpts.EnableSemanticMaskedDepthRim && options.EffectiveLightingFeedback.RimStrength > 0f;
        if (ssaoActive || depthRimActive)
        {
            var postHdr = AddLinearScreenSpacePasses(
                frame, options, width, height, depthRimOptions: null,
                ssaoActive, depthRimActive,
                rgHdr, rgSceneDepth, rgNormal, rgSemantic,
                () => activeFrameCbv, _ => { });
            if (postHdr != rgHdr)
            {
                renderGraph.AddPass("V2.PtStyled.CopyBack",
                    b =>
                    {
                        b.Read(postHdr, RgResourceUsage.CopySource);
                        b.Write(rgHdr, RgResourceUsage.CopyDest);
                    },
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
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(hdrTarget);
        ArgumentNullException.ThrowIfNull(depthTarget);
        if (hdrTarget.Format != Format.R16G16B16A16_Float || depthTarget.Format != Format.D32_Float_S8X24_UInt)
            throw new ArgumentException("Path tracing outline overlay requires R16G16B16A16_Float HDR target and D32_Float_S8X24_UInt depth.", nameof(hdrTarget));

        var scene = frame.Surface.Snapshot;
        if (scene.IsEmpty || vertexBuffer is null || indexBuffer is null)
            return (0, null);

        var options = frame.Options?.ModernV2 ?? ModernV2Options.Default;
        options.Validate();
        var camera = frame.Options?.CameraOverride ?? scene.Camera;
        int width = hdrTarget.Width;
        int height = hdrTarget.Height;

        bindless.BeginFrame(Math.Max(4096, checked(scene.Textures.Count * 4 + scene.Materials.Count * 15 + 1024)));
        var (viewProj, invViewProj, viewMat, projMat) = ComputeCameraMatrices(camera, width, height);
        var prepared = analyzer.Prepare(
            context, frame, options, bindless, width, height, surfaceStyles, preparedSky: null, pluginStyles,
            cameraViewProjection: viewProj);
        if (prepared.OutlineDraws.Count == 0)
            return (0, null);

        float totalExposureEv = options.ExposureEv + (frame.Lighting?.Settings.ExposureEv ?? 0f);
        var frameCb = BuildFrameConstants(
            frame, options, prepared, camera, width, height, viewProj, invViewProj, viewProj, viewMat, projMat,
            Vector2.Zero, totalExposureEv, uint.MaxValue, 0f, false, 0, false);
        ulong frameCbv = context.UploadConstants(frameCb);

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
                b.Write(rgHdr, RgResourceUsage.RenderTarget);
                b.Write(rgNormal, RgResourceUsage.RenderTarget);
                b.Write(rgVelocity, RgResourceUsage.RenderTarget);
                b.Write(rgSemantic, RgResourceUsage.RenderTarget);
            },
            ctx =>
            {
                CpuDescriptorHandle[] rtvs = [ctx.GetRtv(rgHdr), ctx.GetRtv(rgNormal), ctx.GetRtv(rgVelocity), ctx.GetRtv(rgSemantic)];
                localDraws += geometryPasses.RecordPreOutlinePass(
                    ctx.RecordingContext, frame, prepared, vertexBuffer, vertexBuffer, indexBuffer,
                    rtvs, ctx.GetReadOnlyDsv(rgSceneDepth), width, height, frameCbv, options, scene.World, sampleCount: 1);
            });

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
        ObjectDisposedException.ThrowIf(disposed, this);
        int width = reverseZDepth.Width;
        int height = reverseZDepth.Height;
        bindless.BeginFrame(64);
        var blackSemantic = textures.GetBlackLinear();
        var dummyCb = new ModernV2FrameConstants
        {
            ViewportMetrics = new Vector4(width, height, 1f / width, 1f / height),
            NativeShadowMeta = new UInt4(uint.MaxValue, uint.MaxValue, 0u, 0u),
        };
        ulong frameCbv = context.UploadConstants(dummyCb);

        renderGraph.BeginGraph();
        var rgDepthIn = renderGraph.ImportTexture(reverseZDepth.Name, reverseZDepth.Resource, reverseZDepth.State, ResourceStates.PixelShaderResource, width, height, reverseZDepth.Format, dsv: reverseZDepth.Handle);
        var rgDepthOut = renderGraph.ImportTexture(linearDepthR32Out.Name, linearDepthR32Out.Resource, linearDepthR32Out.State, ResourceStates.PixelShaderResource, width, height, linearDepthR32Out.Format, rtv: linearDepthR32Out.Handle);
        var rgScratchReactive = renderGraph.CreateTransientTexture(new RgTextureDesc("V2.PtScratchReactive", width, height, Format.R8_UNorm, ResourceFlags.AllowRenderTarget));

        renderGraph.AddPass("V2.PtExtractDepthForHook",
            b =>
            {
                b.Read(rgDepthIn, RgResourceUsage.PixelShaderRead);
                b.Write(rgScratchReactive, RgResourceUsage.RenderTarget);
                b.Write(rgDepthOut, RgResourceUsage.RenderTarget);
            },
            ctx =>
            {
                uint semSrv = bindless.AllocateTex2DSrv(blackSemantic, Format.R8G8B8A8_UNorm);
                uint depthSrv = bindless.AllocateTex2DSrv(ctx.GetResource(rgDepthIn), D3D12DepthFormatUtility.DepthSrvFormat(reverseZDepth.Format));
                postPasses.RecordExtractReactiveAndDepth(
                    ctx.RecordingContext, ctx.GetRtv(rgScratchReactive), ctx.GetRtv(rgDepthOut),
                    width, height, frameCbv, semSrv, depthSrv);
            });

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
        ObjectDisposedException.ThrowIf(disposed, this);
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
        var stdViewProj = viewMat * projMat;

        bindless.BeginFrame(Math.Max(512, checked(scene.Textures.Count * 2 + scene.Materials.Count * 15 + 256)));
        var prepared = analyzer.Prepare(context, frame, options, bindless, width, height, surfaceStyles,
            preparedSky: null, pluginStyles, cameraViewProjection: stdViewProj);
        Matrix4x4.Invert(stdViewProj, out var invStdViewProj);
        var frameCb = BuildFrameConstants(
            frame, options, prepared, camera, width, height,
            stdViewProj, invStdViewProj, stdViewProj, viewMat, projMat,
            Vector2.Zero, 0f, uint.MaxValue, 0f,
            pcsmActive: false, csmCascadeCount: 0, hairDepthActive: false);
        ulong frameCbv = context.UploadConstants(frameCb);

        context.Commands.ClearDepthStencilView(dsv, ClearFlags.Depth, 1f, 0);
        bool fcc = D3D12RasterWinding.FrontCounterClockwise(frame);
        if (prepared.OpaqueDraws.Count > 0)
        {
            geometryPasses.RecordShadowDepthPass(
                context, frame, prepared, prepared.OpaqueDraws,
                vertexBuffer, indexBuffer, dsv, width, height,
                projectionMode: 4u, frontCounterClockwise: fcc, applyDepthBias: false,
                frameCbv, options, scene.World, reverseZ: false);
        }
        if (prepared.TranslucentDraws.Count > 0)
        {
            geometryPasses.RecordShadowDepthPass(
                context, frame, prepared, prepared.TranslucentDraws,
                vertexBuffer, indexBuffer, dsv, width, height,
                projectionMode: 4u, frontCounterClockwise: fcc, applyDepthBias: false,
                frameCbv, options, scene.World, reverseZ: false);
        }
        if (prepared.OutlineDraws.Count > 0)
        {
            geometryPasses.RecordOutlineDepthPass(
                context, frame, prepared,
                vertexBuffer, indexBuffer, dsv, width, height,
                frameCbv, options, scene.World);
        }
        target.Initialized = true;
        return target;
    }

    internal void PublishExternalStatistics(ModernV2FrameStatistics stats) => LastStatistics = stats;

    private static (Matrix4x4 ViewProj, Matrix4x4 InvViewProj, Matrix4x4 View, Matrix4x4 Proj) ComputeCameraMatrices(
        SceneCamera camera, int width, int height)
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
        // Reverse-Z depth mapping: Near -> 1.0, Far -> 0.0 (z' = w - z)
        projMat.M13 = projMat.M14 - projMat.M13;
        projMat.M23 = projMat.M24 - projMat.M23;
        projMat.M33 = projMat.M34 - projMat.M33;
        projMat.M43 = projMat.M44 - projMat.M43;
        var viewProj = viewMat * projMat;
        if (camera.ProjectionJitterPixels != Vector2.Zero)
            viewProj *= Matrix4x4.CreateTranslation(2f * camera.ProjectionJitterPixels.X / width, -2f * camera.ProjectionJitterPixels.Y / height, 0f);
        Matrix4x4.Invert(viewProj, out var invViewProj);
        return (viewProj, invViewProj, viewMat, projMat);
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

    private RgExecutionStatistics ExecuteUnifiedSingleGraph(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        ModernV2Options options,
        ModernV2PreparedScene prepared,
        D3D12GpuTarget displayOutput,
        int width,
        int height,
        int msaaSamples,
        ID3D12Resource? vertexBuffer,
        ID3D12Resource? prevVertexBuffer,
        ID3D12Resource? indexBuffer,
        ModernV2FrameConstants frameCbTemplate,
        Color4 bgClearColor,
        Matrix4x4 prevWorld,
        D3D12SkyEnvironmentPass.PreparedSky? preparedSky,
        D3D12DepthRimOptions? depthRimOptions,
        D3D12BloomOptions? bloomOptions,
        D3D12ToneCurveOptions? toneCurveOptions,
        D3D12DiffusionOptions? diffusionOptions,
        bool emptyScene,
        int straightAlphaMode,
        bool skyBgActive,
        bool pcsmActive,
        int csmCascadeCount,
        bool hairDepthActive,
        bool nativeShadowActive,
        bool eyeOverHairActive,
        bool outlineActive,
        bool translucentActive,
        bool groundShadowActive,
        bool ssaoActive,
        bool depthRimActive,
        bool bloomActive,
        bool diffusionActive,
        float totalExposureEv,
        ref int sceneDraws,
        ref int postDraws,
        Action<int>? onNativeShadowDraws = null)
    {
        renderGraph.BeginGraph();

        var rgOutput = renderGraph.ImportTexture(
            displayOutput.Name, displayOutput.Resource,
            displayOutput.State, ResourceStates.RenderTarget,
            width, height, displayOutput.Format,
            rtv: displayOutput.Handle);

        int localSceneDraws = 0;
        int localPostDraws = 0;

        // 1. Declare transient resources (eligible for intra-frame ID3D12Heap Placed Resource aliasing!)
        var (rgHdrA, rgNormal, rgVelocity, rgSemantic, rgSceneDepth, rgPcsm, rgCsm, rgHairDepth, rgNativeShadow) =
            DeclareRenderResResources(width, height, bgClearColor, prepared, pcsmActive, csmCascadeCount, hairDepthActive, nativeShadowActive);

        // Shared mutable state captured across passes executed strictly sequentially by RenderGraph.
        uint pcsmSrv = uint.MaxValue;
        uint[] csmSrvs = [uint.MaxValue, uint.MaxValue, uint.MaxValue];
        uint hairDepthSrv = uint.MaxValue;
        uint nativeShadowSrv = uint.MaxValue;
        ulong activeFrameCbv = context.UploadConstants(frameCbTemplate);
        var activeFrameCb = frameCbTemplate;

        void RefreshFrameCb()
        {
            activeFrameCb.ShadowTexIndices = new UInt4(pcsmSrv, csmSrvs[0], csmSrvs[1], csmSrvs[2]);
            activeFrameCb.AuxResourceIndices = new UInt4(hairDepthSrv, activeFrameCb.AuxResourceIndices.Y,
                activeFrameCb.AuxResourceIndices.Z, activeFrameCb.AuxResourceIndices.W);
            activeFrameCb.NativeShadowMeta = new UInt4(
                nativeShadowSrv,
                prepared.NativeShadowMatricesBufferSrv,
                (uint)prepared.NativeShadowAtlasLayout.Columns,
                (uint)prepared.NativeShadowAtlasLayout.Rows);
            activeFrameCbv = context.UploadConstants(activeFrameCb);
        }

        // 2. M3 Shadow Passes (PCSM + CSM + Hair Depth Pre-Pass + Native Scene Light Atlas)
        AddShadowAndHairDepthPasses(
            frame, options, prepared, vertexBuffer, indexBuffer, prevWorld,
            rgPcsm, rgCsm, rgHairDepth, rgNativeShadow, width, height,
            pcsmActive, csmCascadeCount, hairDepthActive, nativeShadowActive,
            () => activeFrameCbv,
            d => localSceneDraws += d,
            onNativeShadowDraws);

        // 3. Clear + Sky + Opaque Base + Ground Shadow + Pre-Outline + Contact Shadow + Translucent + Eye-over-Hair (+ optional MSAA Resolve)
        AddGeometryAndSkyWithOptionalMsaa(
            frame, options, prepared, vertexBuffer, prevVertexBuffer, indexBuffer, prevWorld, bgClearColor,
            preparedSky, width, height, msaaSamples, emptyScene, skyBgActive,
            pcsmActive, csmCascadeCount, hairDepthActive, nativeShadowActive, eyeOverHairActive, outlineActive, translucentActive, groundShadowActive,
            rgHdrA, rgNormal, rgVelocity, rgSemantic, rgSceneDepth, rgPcsm, rgCsm, rgHairDepth, rgNativeShadow,
            (pSrv, c0, c1, c2, hSrv, nSrv) =>
            {
                pcsmSrv = pSrv; csmSrvs[0] = c0; csmSrvs[1] = c1; csmSrvs[2] = c2; hairDepthSrv = hSrv; nativeShadowSrv = nSrv;
                RefreshFrameCb();
            },
            () => activeFrameCbv,
            d => localSceneDraws += d,
            d => localPostDraws += d);

        // 4. Screen-Space Linear HDR Passes (Semantic-Masked SSAO -> Semantic-Masked DepthRim)
        var currentHdr = AddLinearScreenSpacePasses(
            frame, options, width, height, depthRimOptions,
            ssaoActive, depthRimActive,
            rgHdrA, rgSceneDepth, rgNormal, rgSemantic,
            () => activeFrameCbv,
            d => localPostDraws += d);

        // 5. M2 Linear FP16 HDR Bloom & Diffusion (aliases seamlessly with Shadow Maps & Normal/Velocity!)
        if (diffusionActive && diffusionOptions is not null)
        {
            currentHdr = AddHdrDiffusionPasses(
                width, height, currentHdr, diffusionOptions, () => activeFrameCbv, d => localPostDraws += d);
        }
        if (bloomActive && bloomOptions is not null)
        {
            currentHdr = AddHdrBloomPasses(
                width, height, currentHdr, rgSemantic, bloomOptions, () => activeFrameCbv, d => localPostDraws += d);
        }

        // 6. M2 HDR Exposure -> Color-Preserving ToneMapping -> Exact Linear-to-sRGB OETF
        AddToneMappingPass(
            width, height, currentHdr, rgOutput, displayOutput.Format,
            options.ToneMapping, totalExposureEv, toneCurveOptions, straightAlphaMode,
            () => activeFrameCbv, d => localPostDraws += d);

        var stats = renderGraph.Execute(context);
        displayOutput.State = ResourceStates.RenderTarget;
        sceneDraws += localSceneDraws;
        postDraws += localPostDraws;
        return stats;
    }

    private RgExecutionStatistics ExecuteSplitExternalGraphs(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        ModernV2Options options,
        ModernV2PreparedScene prepared,
        D3D12GpuTarget displayOutput,
        int renderWidth,
        int renderHeight,
        int displayWidth,
        int displayHeight,
        int msaaSamples,
        ID3D12Resource? vertexBuffer,
        ID3D12Resource? prevVertexBuffer,
        ID3D12Resource? indexBuffer,
        ModernV2FrameConstants frameCbTemplate,
        Color4 bgClearColor,
        Matrix4x4 prevWorld,
        D3D12SkyEnvironmentPass.PreparedSky? preparedSky,
        D3D12DepthRimOptions? depthRimOptions,
        D3D12BloomOptions? bloomOptions,
        D3D12ToneCurveOptions? toneCurveOptions,
        D3D12DiffusionOptions? diffusionOptions,
        ModernV2HdrUpscaleCallback? hdrUpscaleOrTaa,
        Func<D3D12GpuTarget, D3D12GpuTarget, D3D12GpuTarget>? beforePostProcessHook,
        Func<D3D12GpuTarget, D3D12GpuTarget>? beforeBloomHook,
        bool emptyScene,
        int straightAlphaMode,
        bool skyBgActive,
        bool pcsmActive,
        int csmCascadeCount,
        bool hairDepthActive,
        bool nativeShadowActive,
        bool eyeOverHairActive,
        bool outlineActive,
        bool translucentActive,
        bool groundShadowActive,
        bool ssaoActive,
        bool depthRimActive,
        bool bloomActive,
        bool diffusionActive,
        float totalExposureEv,
        ref int sceneDraws,
        ref int postDraws,
        Action<string, D3D12GpuTarget>? onChannelRecorded,
        Action<int>? onNativeShadowDraws = null)
    {
        int localSceneDraws = 0;
        int localPostDraws = 0;

        bool needTemporalStreams = hdrUpscaleOrTaa is not null;
        bool needDepthExport = needTemporalStreams || beforePostProcessHook is not null;
        bool needSemanticExport = bloomActive;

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
        var (rgHdrA, rgNormal, rgVelocityTransient, rgSemanticTransient, rgSceneDepth, rgPcsm, rgCsm, rgHairDepth, rgNativeShadow) =
            DeclareRenderResResources(renderWidth, renderHeight, bgClearColor, prepared, pcsmActive, csmCascadeCount, hairDepthActive, nativeShadowActive);

        var rgExportHdr = renderGraph.ImportTexture(exportHdr.Name, exportHdr.Resource, exportHdr.State, ResourceStates.PixelShaderResource,
            renderWidth, renderHeight, exportHdr.Format, rtv: exportHdr.Handle);
        var rgVelocity = exportVel is not null
            ? renderGraph.ImportTexture(exportVel.Name, exportVel.Resource, exportVel.State, D3D12TemporalInputs.ShaderReadState,
                renderWidth, renderHeight, exportVel.Format, rtv: exportVel.Handle)
            : rgVelocityTransient;
        var rgSemantic = exportSemantic is not null
            ? renderGraph.ImportTexture(exportSemantic.Name, exportSemantic.Resource, exportSemantic.State, ResourceStates.PixelShaderResource,
                renderWidth, renderHeight, exportSemantic.Format, rtv: exportSemantic.Handle)
            : rgSemanticTransient;

        bool needsPostTarget = ssaoActive || depthRimActive;
        var baseHdrTarget = needsPostTarget ? rgHdrA : rgExportHdr;

        uint pcsmSrv = uint.MaxValue;
        uint[] csmSrvs = [uint.MaxValue, uint.MaxValue, uint.MaxValue];
        uint hairDepthSrv = uint.MaxValue;
        uint nativeShadowSrv = uint.MaxValue;
        ulong activeFrameCbv = context.UploadConstants(frameCbTemplate);
        var activeFrameCb = frameCbTemplate;
        void RefreshFrameCb()
        {
            activeFrameCb.ShadowTexIndices = new UInt4(pcsmSrv, csmSrvs[0], csmSrvs[1], csmSrvs[2]);
            activeFrameCb.AuxResourceIndices = new UInt4(hairDepthSrv, activeFrameCb.AuxResourceIndices.Y,
                activeFrameCb.AuxResourceIndices.Z, activeFrameCb.AuxResourceIndices.W);
            activeFrameCb.NativeShadowMeta = new UInt4(
                nativeShadowSrv,
                prepared.NativeShadowMatricesBufferSrv,
                (uint)prepared.NativeShadowAtlasLayout.Columns,
                (uint)prepared.NativeShadowAtlasLayout.Rows);
            activeFrameCbv = context.UploadConstants(activeFrameCb);
        }

        AddShadowAndHairDepthPasses(
            frame, options, prepared, vertexBuffer, indexBuffer, prevWorld,
            rgPcsm, rgCsm, rgHairDepth, rgNativeShadow, renderWidth, renderHeight,
            pcsmActive, csmCascadeCount, hairDepthActive, nativeShadowActive,
            () => activeFrameCbv, d => localSceneDraws += d, onNativeShadowDraws);

        AddGeometryAndSkyWithOptionalMsaa(
            frame, options, prepared, vertexBuffer, prevVertexBuffer, indexBuffer, prevWorld, bgClearColor,
            preparedSky, renderWidth, renderHeight, msaaSamples, emptyScene, skyBgActive,
            pcsmActive, csmCascadeCount, hairDepthActive, nativeShadowActive, eyeOverHairActive, outlineActive, translucentActive, groundShadowActive,
            baseHdrTarget, rgNormal, rgVelocity, rgSemantic, rgSceneDepth, rgPcsm, rgCsm, rgHairDepth, rgNativeShadow,
            (pSrv, c0, c1, c2, hSrv, nSrv) =>
            {
                pcsmSrv = pSrv; csmSrvs[0] = c0; csmSrvs[1] = c1; csmSrvs[2] = c2; hairDepthSrv = hSrv; nativeShadowSrv = nSrv;
                RefreshFrameCb();
            },
            () => activeFrameCbv,
            d => localSceneDraws += d, d => localPostDraws += d);

        if (needsPostTarget)
        {
            _ = AddLinearScreenSpacePasses(
                frame, options, renderWidth, renderHeight, depthRimOptions,
                ssaoActive, depthRimActive,
                baseHdrTarget, rgSceneDepth, rgNormal, rgSemantic,
                () => activeFrameCbv, d => localPostDraws += d, finalOutputOverride: rgExportHdr);
        }

        // Extract typed R8_UNorm Reactive Mask + R32_Float DeviceDepth for TAA / FSR2 / XeSS / DLSS / BeforePostProcess depth hooks.
        if (needDepthExport && exportReactive is not null && exportDepthR32 is not null)
        {
            var rgExportReactive = renderGraph.ImportTexture(exportReactive.Name, exportReactive.Resource, exportReactive.State, D3D12TemporalInputs.ShaderReadState,
                renderWidth, renderHeight, exportReactive.Format, rtv: exportReactive.Handle);
            var rgExportDepthR32 = renderGraph.ImportTexture(exportDepthR32.Name, exportDepthR32.Resource, exportDepthR32.State,
                needTemporalStreams ? D3D12TemporalInputs.ShaderReadState : ResourceStates.PixelShaderResource,
                renderWidth, renderHeight, exportDepthR32.Format, rtv: exportDepthR32.Handle);

            renderGraph.AddPass("V2.ExtractTemporalInputs",
                b =>
                {
                    b.Read(rgSemantic, RgResourceUsage.PixelShaderRead);
                    b.Read(rgSceneDepth, RgResourceUsage.PixelShaderRead);
                    b.Write(rgExportReactive, RgResourceUsage.RenderTarget);
                    b.Write(rgExportDepthR32, RgResourceUsage.RenderTarget);
                },
                ctx =>
                {
                    uint semSrv = bindless.AllocateTex2DSrv(ctx.GetResource(rgSemantic), Format.R8G8B8A8_UNorm);
                    uint depthSrv = bindless.AllocateTex2DSrv(ctx.GetResource(rgSceneDepth), Format.R32_Float_X8X24_Typeless);
                    postPasses.RecordExtractReactiveAndDepth(ctx.RecordingContext,
                        ctx.GetRtv(rgExportReactive), ctx.GetRtv(rgExportDepthR32),
                        renderWidth, renderHeight, activeFrameCbv, semSrv, depthSrv);
                    localPostDraws++;
                });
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

        // --- External Linear FP16 HDR TAA / FSR2 / XeSS / DLSS / RenderScale ---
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
        activeFrameCb.ViewportMetrics = new Vector4(displayWidth, displayHeight, 1f / displayWidth, 1f / displayHeight);
        activeFrameCbv = context.UploadConstants(activeFrameCb);
        renderGraph.BeginGraph();
        var rgDisplayHdrIn = renderGraph.ImportTexture(
            currentHdrTarget.Name, currentHdrTarget.Resource,
            currentHdrTarget.State, ResourceStates.PixelShaderResource,
            displayWidth, displayHeight, currentHdrTarget.Format,
            rtv: currentHdrTarget.Handle);
        var rgDisplayOut = renderGraph.ImportTexture(
            displayOutput.Name, displayOutput.Resource,
            displayOutput.State, ResourceStates.RenderTarget,
            displayWidth, displayHeight, displayOutput.Format,
            rtv: displayOutput.Handle);
        var rgDisplaySemantic = exportSemantic is not null
            ? renderGraph.ImportTexture(
                exportSemantic.Name, exportSemantic.Resource,
                exportSemantic.State, ResourceStates.PixelShaderResource,
                exportSemantic.Width, exportSemantic.Height, exportSemantic.Format,
                rtv: exportSemantic.Handle)
            : RgTextureHandle.Invalid;

        var postHdr = rgDisplayHdrIn;
        if (diffusionActive && diffusionOptions is not null)
        {
            postHdr = AddHdrDiffusionPasses(displayWidth, displayHeight, postHdr, diffusionOptions, () => activeFrameCbv, d => localPostDraws += d);
        }
        if (bloomActive && bloomOptions is not null)
        {
            postHdr = AddHdrBloomPasses(displayWidth, displayHeight, postHdr, rgDisplaySemantic, bloomOptions, () => activeFrameCbv, d => localPostDraws += d);
        }

        AddToneMappingPass(
            displayWidth, displayHeight, postHdr, rgDisplayOut, displayOutput.Format,
            options.ToneMapping, totalExposureEv, toneCurveOptions, straightAlphaMode,
            () => activeFrameCbv, d => localPostDraws += d);

        var stats2 = renderGraph.Execute(context);
        currentHdrTarget.State = ResourceStates.PixelShaderResource;
        if (exportSemantic is not null) exportSemantic.State = ResourceStates.PixelShaderResource;
        displayOutput.State = ResourceStates.RenderTarget;

        sceneDraws += localSceneDraws;
        postDraws += localPostDraws;

        return CombineRenderGraphStatistics(stats1, stats2);
    }

    private (RgTextureHandle HdrA, RgTextureHandle Normal, RgTextureHandle Velocity, RgTextureHandle Semantic,
        RgTextureHandle SceneDepth, RgTextureHandle Pcsm, RgTextureHandle[] Csm, RgTextureHandle HairDepth, RgTextureHandle NativeShadow)
        DeclareRenderResResources(
            int width, int height, Color4 bgClearColor, ModernV2PreparedScene prepared,
            bool pcsmActive, int csmCascadeCount, bool hairDepthActive, bool nativeShadowActive)
    {
        var hdrClear = new ClearValue(Format.R16G16B16A16_Float, bgClearColor);
        var zeroClearF4 = new ClearValue(Format.R16G16B16A16_Float, new Color4(0f, 0f, 0f, 0f));
        var zeroClearF2 = new ClearValue(Format.R32G32_Float, new Color4(0f, 0f, 0f, 0f));
        var zeroClearU4 = new ClearValue(Format.R8G8B8A8_UNorm, new Color4(0f, 0f, 0f, 0f));
        var depthStencilClear = new ClearValue(Format.D32_Float_S8X24_UInt, new DepthStencilValue(0f, 0));
        var depth32Clear = new ClearValue(Format.D32_Float, new DepthStencilValue(1f, 0));
        var hairDepthClear = new ClearValue(Format.D32_Float, new DepthStencilValue(0f, 0));

        var rgHdrA = renderGraph.CreateTransientTexture(new RgTextureDesc(
            "V2.HdrColorA", width, height, Format.R16G16B16A16_Float,
            ResourceFlags.AllowRenderTarget, OptimizedClearValue: hdrClear));
        var rgNormal = renderGraph.CreateTransientTexture(new RgTextureDesc(
            "V2.WorldNormal", width, height, Format.R16G16B16A16_Float,
            ResourceFlags.AllowRenderTarget, OptimizedClearValue: zeroClearF4));
        var rgVelocity = renderGraph.CreateTransientTexture(new RgTextureDesc(
            "V2.Velocity", width, height, Format.R32G32_Float,
            ResourceFlags.AllowRenderTarget, OptimizedClearValue: zeroClearF2));
        var rgSemantic = renderGraph.CreateTransientTexture(new RgTextureDesc(
            "V2.SemanticMask", width, height, Format.R8G8B8A8_UNorm,
            ResourceFlags.AllowRenderTarget, OptimizedClearValue: zeroClearU4));
        var rgSceneDepth = renderGraph.CreateTransientTexture(new RgTextureDesc(
            "V2.SceneDepthStencil", width, height, Format.R32G8X24_Typeless,
            ResourceFlags.AllowDepthStencil, OptimizedClearValue: depthStencilClear,
            DsvFormat: Format.D32_Float_S8X24_UInt, SrvFormat: Format.R32_Float_X8X24_Typeless));

        var rgPcsm = pcsmActive
            ? renderGraph.CreateTransientTexture(new RgTextureDesc(
                "V2.PCSM", prepared.Pcsm!.Resolution, prepared.Pcsm.Resolution, Format.R32_Typeless,
                ResourceFlags.AllowDepthStencil, OptimizedClearValue: depth32Clear,
                DsvFormat: Format.D32_Float, SrvFormat: Format.R32_Float))
            : RgTextureHandle.Invalid;

        var rgCsm = new RgTextureHandle[3] { RgTextureHandle.Invalid, RgTextureHandle.Invalid, RgTextureHandle.Invalid };
        for (int c = 0; c < csmCascadeCount; c++)
        {
            rgCsm[c] = renderGraph.CreateTransientTexture(new RgTextureDesc(
                $"V2.SceneCSM.{c}", prepared.Csm!.Resolution, prepared.Csm.Resolution, Format.R32_Typeless,
                ResourceFlags.AllowDepthStencil, OptimizedClearValue: depth32Clear,
                DsvFormat: Format.D32_Float, SrvFormat: Format.R32_Float));
        }

        var rgHairDepth = hairDepthActive
            ? renderGraph.CreateTransientTexture(new RgTextureDesc(
                "V2.HairDepthPrePass", width, height, Format.R32_Typeless,
                ResourceFlags.AllowDepthStencil, OptimizedClearValue: hairDepthClear,
                DsvFormat: Format.D32_Float, SrvFormat: Format.R32_Float))
            : RgTextureHandle.Invalid;

        var rgNativeShadow = nativeShadowActive
            ? renderGraph.CreateTransientTexture(new RgTextureDesc(
                "V2.NativeLightShadowAtlas", prepared.NativeShadowAtlasLayout.Width, prepared.NativeShadowAtlasLayout.Height,
                Format.R32_Typeless, ResourceFlags.AllowDepthStencil, OptimizedClearValue: depth32Clear,
                DsvFormat: Format.D32_Float, SrvFormat: Format.R32_Float))
            : RgTextureHandle.Invalid;

        return (rgHdrA, rgNormal, rgVelocity, rgSemantic, rgSceneDepth, rgPcsm, rgCsm, rgHairDepth, rgNativeShadow);
    }

    private void AddShadowAndHairDepthPasses(
        OriginalFrameScene frame,
        ModernV2Options options,
        ModernV2PreparedScene prepared,
        ID3D12Resource? vertexBuffer,
        ID3D12Resource? indexBuffer,
        Matrix4x4 prevWorld,
        RgTextureHandle rgPcsm,
        RgTextureHandle[] rgCsm,
        RgTextureHandle rgHairDepth,
        RgTextureHandle rgNativeShadow,
        int width,
        int height,
        bool pcsmActive,
        int csmCascadeCount,
        bool hairDepthActive,
        bool nativeShadowActive,
        Func<ulong> getFrameCbv,
        Action<int> addSceneDraws,
        Action<int>? onNativeShadowDraws = null)
    {
        if (pcsmActive && rgPcsm.IsValid)
        {
            int res = prepared.Pcsm!.Resolution;
            bool pcsmFcc = prepared.Pcsm.WorldToLightClip.GetDeterminant() < 0f;
            renderGraph.AddPass("V2.Shadow.PCSM",
                b => b.Write(rgPcsm, RgResourceUsage.DepthWrite),
                ctx =>
                {
                    var dsv = ctx.GetDsv(rgPcsm);
                    ctx.Commands.ClearDepthStencilView(dsv, ClearFlags.Depth, 1f, 0);
                    int d = geometryPasses.RecordShadowDepthPass(
                        ctx.RecordingContext, frame, prepared, prepared.PcsmCasters,
                        vertexBuffer!, indexBuffer!, dsv, res, res,
                        projectionMode: 0u, frontCounterClockwise: pcsmFcc, applyDepthBias: true,
                        getFrameCbv(), options, prevWorld);
                    addSceneDraws(d);
                });
        }

        for (int c = 0; c < csmCascadeCount; c++)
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
                    int d = geometryPasses.RecordShadowDepthPass(
                        ctx.RecordingContext, frame, prepared, prepared.CsmCasters,
                        vertexBuffer!, indexBuffer!, dsv, res, res,
                        projectionMode: (uint)(1 + cascadeIdx), frontCounterClockwise: csmFcc, applyDepthBias: true,
                        getFrameCbv(), options, prevWorld);
                    addSceneDraws(d);
                });
        }

        if (hairDepthActive && rgHairDepth.IsValid)
        {
            bool camFcc = D3D12RasterWinding.FrontCounterClockwise(frame);
            renderGraph.AddPass("V2.HairDepthPrePass",
                b => b.Write(rgHairDepth, RgResourceUsage.DepthWrite),
                ctx =>
                {
                    var dsv = ctx.GetDsv(rgHairDepth);
                    ctx.Commands.ClearDepthStencilView(dsv, ClearFlags.Depth, 0f, 0);
                    int d = geometryPasses.RecordShadowDepthPass(
                        ctx.RecordingContext, frame, prepared, prepared.HairDepthDraws,
                        vertexBuffer!, indexBuffer!, dsv, width, height,
                        projectionMode: 4u, frontCounterClockwise: camFcc, applyDepthBias: false,
                        getFrameCbv(), options, prevWorld, reverseZ: true);
                    addSceneDraws(d);
                });
        }

        if (nativeShadowActive && rgNativeShadow.IsValid)
        {
            renderGraph.AddPass("V2.Shadow.NativeLights",
                b => b.Write(rgNativeShadow, RgResourceUsage.DepthWrite),
                ctx =>
                {
                    var dsv = ctx.GetDsv(rgNativeShadow);
                    ctx.Commands.ClearDepthStencilView(dsv, ClearFlags.Depth, 1f, 0);
                    int d = geometryPasses.RecordNativeLightShadowAtlasPass(
                        ctx.RecordingContext, frame, prepared,
                        vertexBuffer!, indexBuffer!, dsv,
                        getFrameCbv(), options, prevWorld);
                    addSceneDraws(d);
                    onNativeShadowDraws?.Invoke(d);
                });
        }
    }

    private void AddGeometryAndSkyWithOptionalMsaa(
        OriginalFrameScene frame,
        ModernV2Options options,
        ModernV2PreparedScene prepared,
        ID3D12Resource? vertexBuffer,
        ID3D12Resource? prevVertexBuffer,
        ID3D12Resource? indexBuffer,
        Matrix4x4 prevWorld,
        Color4 bgClearColor,
        D3D12SkyEnvironmentPass.PreparedSky? preparedSky,
        int width,
        int height,
        int msaaSamples,
        bool emptyScene,
        bool skyBgActive,
        bool pcsmActive,
        int csmCascadeCount,
        bool hairDepthActive,
        bool nativeShadowActive,
        bool eyeOverHairActive,
        bool outlineActive,
        bool translucentActive,
        bool groundShadowActive,
        RgTextureHandle rgHdrColor1x,
        RgTextureHandle rgNormal1x,
        RgTextureHandle rgVelocity1x,
        RgTextureHandle rgSemantic1x,
        RgTextureHandle rgSceneDepth1x,
        RgTextureHandle rgPcsm,
        RgTextureHandle[] rgCsm,
        RgTextureHandle rgHairDepth,
        RgTextureHandle rgNativeShadow,
        Action<uint, uint, uint, uint, uint, uint> bindShadowSrvs,
        Func<ulong> getFrameCbv,
        Action<int> addSceneDraws,
        Action<int> addPostDraws)
    {
        if (msaaSamples <= 1)
        {
            AddGeometryAndSkyPasses(
                frame, options, prepared, vertexBuffer, prevVertexBuffer, indexBuffer, prevWorld, bgClearColor,
                preparedSky, width, height, sampleCount: 1, emptyScene, skyBgActive,
                pcsmActive, csmCascadeCount, hairDepthActive, nativeShadowActive, eyeOverHairActive, outlineActive, translucentActive, groundShadowActive,
                rgHdrColor1x, rgNormal1x, rgVelocity1x, rgSemantic1x, rgSceneDepth1x, rgPcsm, rgCsm, rgHairDepth, rgNativeShadow,
                bindShadowSrvs, getFrameCbv, addSceneDraws, addPostDraws);
            return;
        }

        var hdrClear = new ClearValue(Format.R16G16B16A16_Float, bgClearColor);
        var zeroClearF4 = new ClearValue(Format.R16G16B16A16_Float, new Color4(0f, 0f, 0f, 0f));
        var zeroClearF2 = new ClearValue(Format.R32G32_Float, new Color4(0f, 0f, 0f, 0f));
        var zeroClearU4 = new ClearValue(Format.R8G8B8A8_UNorm, new Color4(0f, 0f, 0f, 0f));
        var depthStencilClear = new ClearValue(Format.D32_Float_S8X24_UInt, new DepthStencilValue(0f, 0));

        var rgHdrMs = renderGraph.CreateTransientTexture(new RgTextureDesc(
            "V2.MsaaHdrColor", width, height, Format.R16G16B16A16_Float,
            ResourceFlags.AllowRenderTarget, OptimizedClearValue: hdrClear, SampleCount: msaaSamples));
        var rgNormMs = renderGraph.CreateTransientTexture(new RgTextureDesc(
            "V2.MsaaWorldNormal", width, height, Format.R16G16B16A16_Float,
            ResourceFlags.AllowRenderTarget, OptimizedClearValue: zeroClearF4, SampleCount: msaaSamples));
        var rgVelMs = renderGraph.CreateTransientTexture(new RgTextureDesc(
            "V2.MsaaVelocity", width, height, Format.R32G32_Float,
            ResourceFlags.AllowRenderTarget, OptimizedClearValue: zeroClearF2, SampleCount: msaaSamples));
        var rgSemMs = renderGraph.CreateTransientTexture(new RgTextureDesc(
            "V2.MsaaSemanticMask", width, height, Format.R8G8B8A8_UNorm,
            ResourceFlags.AllowRenderTarget, OptimizedClearValue: zeroClearU4, SampleCount: msaaSamples));
        var rgDepthMs = renderGraph.CreateTransientTexture(new RgTextureDesc(
            "V2.MsaaSceneDepthStencil", width, height, Format.R32G8X24_Typeless,
            ResourceFlags.AllowDepthStencil, OptimizedClearValue: depthStencilClear,
            DsvFormat: Format.D32_Float_S8X24_UInt, SrvFormat: Format.R32_Float_X8X24_Typeless, SampleCount: msaaSamples));

        AddGeometryAndSkyPasses(
            frame, options, prepared, vertexBuffer, prevVertexBuffer, indexBuffer, prevWorld, bgClearColor,
            preparedSky, width, height, sampleCount: msaaSamples, emptyScene, skyBgActive,
            pcsmActive, csmCascadeCount, hairDepthActive, nativeShadowActive, eyeOverHairActive, outlineActive, translucentActive, groundShadowActive,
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
                b.Write(rgHdrColor1x, RgResourceUsage.RenderTarget);
                b.Write(rgNormal1x, RgResourceUsage.RenderTarget);
                b.Write(rgVelocity1x, RgResourceUsage.RenderTarget);
                b.Write(rgSemantic1x, RgResourceUsage.RenderTarget);
                b.Write(rgSceneDepth1x, RgResourceUsage.DepthWrite);
            },
            ctx =>
            {
                uint cSrv = bindless.AllocateTex2DMsSrv(ctx.GetResource(rgHdrMs), Format.R16G16B16A16_Float);
                uint nSrv = bindless.AllocateTex2DMsSrv(ctx.GetResource(rgNormMs), Format.R16G16B16A16_Float);
                uint vSrv = bindless.AllocateTex2DMsSrv(ctx.GetResource(rgVelMs), Format.R32G32_Float);
                uint sSrv = bindless.AllocateTex2DMsSrv(ctx.GetResource(rgSemMs), Format.R8G8B8A8_UNorm);
                uint dSrv = bindless.AllocateTex2DMsSrv(ctx.GetResource(rgDepthMs), Format.R32_Float_X8X24_Typeless);
                CpuDescriptorHandle[] rtvs = [ctx.GetRtv(rgHdrColor1x), ctx.GetRtv(rgNormal1x), ctx.GetRtv(rgVelocity1x), ctx.GetRtv(rgSemantic1x)];
                postPasses.RecordResolveMsaa(ctx.RecordingContext, rtvs, ctx.GetDsv(rgSceneDepth1x),
                    width, height, msaaSamples, getFrameCbv(), cSrv, nSrv, vSrv, sSrv, dSrv);
                addPostDraws(1);
            });
    }

    private void AddGeometryAndSkyPasses(
        OriginalFrameScene frame,
        ModernV2Options options,
        ModernV2PreparedScene prepared,
        ID3D12Resource? vertexBuffer,
        ID3D12Resource? prevVertexBuffer,
        ID3D12Resource? indexBuffer,
        Matrix4x4 prevWorld,
        Color4 bgClearColor,
        D3D12SkyEnvironmentPass.PreparedSky? preparedSky,
        int width,
        int height,
        int sampleCount,
        bool emptyScene,
        bool skyBgActive,
        bool pcsmActive,
        int csmCascadeCount,
        bool hairDepthActive,
        bool nativeShadowActive,
        bool eyeOverHairActive,
        bool outlineActive,
        bool translucentActive,
        bool groundShadowActive,
        RgTextureHandle rgHdrColor,
        RgTextureHandle rgNormal,
        RgTextureHandle rgVelocity,
        RgTextureHandle rgSemantic,
        RgTextureHandle rgSceneDepth,
        RgTextureHandle rgPcsm,
        RgTextureHandle[] rgCsm,
        RgTextureHandle rgHairDepth,
        RgTextureHandle rgNativeShadow,
        Action<uint, uint, uint, uint, uint, uint> bindShadowSrvs,
        Func<ulong> getFrameCbv,
        Action<int> addSceneDraws,
        Action<int> addPostDraws)
    {
        var camera = frame.Options?.CameraOverride ?? frame.Surface.Snapshot.Camera;

        // Pass: Clear GBuffer + HDR Sky Background
        renderGraph.AddPass("V2.ClearAndSky",
            b =>
            {
                b.Write(rgHdrColor, RgResourceUsage.RenderTarget);
                b.Write(rgNormal, RgResourceUsage.RenderTarget);
                b.Write(rgVelocity, RgResourceUsage.RenderTarget);
                b.Write(rgSemantic, RgResourceUsage.RenderTarget);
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

        if (emptyScene)
            return;

        // Pass: Unified Opaque Base Pass (4 MRTs + Depth/Stencil Hair/Face Masking + PCSM + CSM + Hair-on-Face + Native Light Shadows + M4 Lighting)
        renderGraph.AddPass("V2.OpaqueBasePass",
            b =>
            {
                if (pcsmActive && rgPcsm.IsValid) b.Read(rgPcsm, RgResourceUsage.PixelShaderRead);
                for (int c = 0; c < csmCascadeCount; c++)
                    if (rgCsm[c].IsValid) b.Read(rgCsm[c], RgResourceUsage.PixelShaderRead);
                if (hairDepthActive && rgHairDepth.IsValid) b.Read(rgHairDepth, RgResourceUsage.PixelShaderRead);
                if (nativeShadowActive && rgNativeShadow.IsValid) b.Read(rgNativeShadow, RgResourceUsage.PixelShaderRead);
                b.Write(rgHdrColor, RgResourceUsage.RenderTarget);
                b.Write(rgNormal, RgResourceUsage.RenderTarget);
                b.Write(rgVelocity, RgResourceUsage.RenderTarget);
                b.Write(rgSemantic, RgResourceUsage.RenderTarget);
                b.Write(rgSceneDepth, RgResourceUsage.DepthWrite);
            },
            ctx =>
            {
                uint pSrv = (pcsmActive && rgPcsm.IsValid) ? bindless.AllocateTex2DSrv(ctx.GetResource(rgPcsm), Format.R32_Float) : uint.MaxValue;
                uint c0 = (csmCascadeCount > 0 && rgCsm[0].IsValid) ? bindless.AllocateTex2DSrv(ctx.GetResource(rgCsm[0]), Format.R32_Float) : uint.MaxValue;
                uint c1 = (csmCascadeCount > 1 && rgCsm[1].IsValid) ? bindless.AllocateTex2DSrv(ctx.GetResource(rgCsm[1]), Format.R32_Float) : uint.MaxValue;
                uint c2 = (csmCascadeCount > 2 && rgCsm[2].IsValid) ? bindless.AllocateTex2DSrv(ctx.GetResource(rgCsm[2]), Format.R32_Float) : uint.MaxValue;
                uint hSrv = (hairDepthActive && rgHairDepth.IsValid) ? bindless.AllocateTex2DSrv(ctx.GetResource(rgHairDepth), Format.R32_Float) : uint.MaxValue;
                uint nSrv = (nativeShadowActive && rgNativeShadow.IsValid) ? bindless.AllocateTex2DSrv(ctx.GetResource(rgNativeShadow), Format.R32_Float) : uint.MaxValue;
                bindShadowSrvs(pSrv, c0, c1, c2, hSrv, nSrv);

                CpuDescriptorHandle[] rtvs = [ctx.GetRtv(rgHdrColor), ctx.GetRtv(rgNormal), ctx.GetRtv(rgVelocity), ctx.GetRtv(rgSemantic)];
                int d = geometryPasses.RecordOpaqueBasePass(
                    ctx.RecordingContext, frame, prepared, vertexBuffer!, prevVertexBuffer ?? vertexBuffer!, indexBuffer!,
                    rtvs, ctx.GetDsv(rgSceneDepth), width, height, getFrameCbv(), options, prevWorld, sampleCount);
                addSceneDraws(d);
            });

        // Pass: A.5.5 Ground Shadow Projection onto y = 0 plane
        if (groundShadowActive && frame.Options?.GroundShadow is { } groundOpts)
        {
            bool straightAlpha = frame.Options?.AlphaOutput == FrameAlphaOutput.Straight;
            renderGraph.AddPass("V2.GroundShadow",
                b =>
                {
                    b.Write(rgHdrColor, RgResourceUsage.RenderTarget);
                    b.Write(rgSceneDepth, RgResourceUsage.DepthWrite);
                },
                ctx =>
                {
                    int d = geometryPasses.RecordGroundShadowPass(
                        ctx.RecordingContext, frame, prepared, vertexBuffer!, indexBuffer!,
                        ctx.GetRtv(rgHdrColor), ctx.GetDsv(rgSceneDepth),
                        width, height, getFrameCbv(), groundOpts, straightAlpha, sampleCount);
                    addSceneDraws(d);
                });
        }

        // Pass: M4 Smooth-Normal clip.w-Clamped Lightweight Pre-Outline Pass
        if (outlineActive)
        {
            renderGraph.AddPass("V2.SmoothNormalPreOutline",
                b =>
                {
                    b.Write(rgHdrColor, RgResourceUsage.RenderTarget);
                    b.Write(rgNormal, RgResourceUsage.RenderTarget);
                    b.Write(rgVelocity, RgResourceUsage.RenderTarget);
                    b.Write(rgSemantic, RgResourceUsage.RenderTarget);
                    b.Write(rgSceneDepth, RgResourceUsage.DepthWrite);
                },
                ctx =>
                {
                    CpuDescriptorHandle[] rtvs = [ctx.GetRtv(rgHdrColor), ctx.GetRtv(rgNormal), ctx.GetRtv(rgVelocity), ctx.GetRtv(rgSemantic)];
                    int d = geometryPasses.RecordPreOutlinePass(
                        ctx.RecordingContext, frame, prepared, vertexBuffer!, prevVertexBuffer ?? vertexBuffer!, indexBuffer!,
                        rtvs, ctx.GetDsv(rgSceneDepth), width, height, getFrameCbv(), options, prevWorld, sampleCount);
                    addSceneDraws(d);
                });
        }

        AddOpaqueContactShadowPass(width, height, sampleCount, options.EffectiveShadow,
            rgHdrColor, rgSceneDepth, rgNormal, rgSemantic, getFrameCbv, addPostDraws);

        // Pass: M2 Translucent Pass (DepthWriteMask.Zero; translucent Hair writes HairMaskBit stencil for Eye-over-Hair!)
        if (translucentActive)
        {
            renderGraph.AddPass("V2.TranslucentNoDepthWrite",
                b =>
                {
                    if (pcsmActive && rgPcsm.IsValid) b.Read(rgPcsm, RgResourceUsage.PixelShaderRead);
                    for (int c = 0; c < csmCascadeCount; c++)
                        if (rgCsm[c].IsValid) b.Read(rgCsm[c], RgResourceUsage.PixelShaderRead);
                    if (hairDepthActive && rgHairDepth.IsValid) b.Read(rgHairDepth, RgResourceUsage.PixelShaderRead);
                    if (nativeShadowActive && rgNativeShadow.IsValid) b.Read(rgNativeShadow, RgResourceUsage.PixelShaderRead);
                    b.Write(rgSceneDepth, RgResourceUsage.DepthWrite);
                    b.Write(rgHdrColor, RgResourceUsage.RenderTarget);
                    b.Write(rgNormal, RgResourceUsage.RenderTarget);
                    b.Write(rgVelocity, RgResourceUsage.RenderTarget);
                    b.Write(rgSemantic, RgResourceUsage.RenderTarget);
                },
                ctx =>
                {
                    CpuDescriptorHandle[] rtvs = [ctx.GetRtv(rgHdrColor), ctx.GetRtv(rgNormal), ctx.GetRtv(rgVelocity), ctx.GetRtv(rgSemantic)];
                    int d = geometryPasses.RecordTranslucentPass(
                        ctx.RecordingContext, frame, prepared, vertexBuffer!, prevVertexBuffer ?? vertexBuffer!, indexBuffer!,
                        rtvs, ctx.GetDsv(rgSceneDepth), width, height, getFrameCbv(), options, prevWorld, sampleCount);
                    addSceneDraws(d);
                });
        }

        // Pass: M4 Stencil Eye / Eyebrow-over-Hair Pass (runs after both opaque and translucent hair establish HairMaskBit)
        if (eyeOverHairActive)
        {
            renderGraph.AddPass("V2.StencilEyeOverHair",
                b =>
                {
                    if (pcsmActive && rgPcsm.IsValid) b.Read(rgPcsm, RgResourceUsage.PixelShaderRead);
                    for (int c = 0; c < csmCascadeCount; c++)
                        if (rgCsm[c].IsValid) b.Read(rgCsm[c], RgResourceUsage.PixelShaderRead);
                    if (hairDepthActive && rgHairDepth.IsValid) b.Read(rgHairDepth, RgResourceUsage.PixelShaderRead);
                    if (nativeShadowActive && rgNativeShadow.IsValid) b.Read(rgNativeShadow, RgResourceUsage.PixelShaderRead);
                    b.Read(rgSceneDepth, RgResourceUsage.DepthRead);
                    b.Write(rgHdrColor, RgResourceUsage.RenderTarget);
                    b.Write(rgNormal, RgResourceUsage.RenderTarget);
                    b.Write(rgVelocity, RgResourceUsage.RenderTarget);
                    b.Write(rgSemantic, RgResourceUsage.RenderTarget);
                },
                ctx =>
                {
                    CpuDescriptorHandle[] rtvs = [ctx.GetRtv(rgHdrColor), ctx.GetRtv(rgNormal), ctx.GetRtv(rgVelocity), ctx.GetRtv(rgSemantic)];
                    int d = geometryPasses.RecordEyeOverHairPass(
                        ctx.RecordingContext, frame, prepared, vertexBuffer!, prevVertexBuffer ?? vertexBuffer!, indexBuffer!,
                        rtvs, ctx.GetReadOnlyDsv(rgSceneDepth), width, height, getFrameCbv(), options, prevWorld, sampleCount);
                    addSceneDraws(d);
                });
        }
    }

    private static bool IsContactShadowEnabled(ModernV2ShadowOptions shadows) =>
        shadows.EnableContactShadow && shadows.ContactShadowStrength > 0f;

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
        OriginalFrameScene frame,
        ModernV2Options options,
        int width,
        int height,
        D3D12DepthRimOptions? depthRimOptions,
        bool ssaoActive,
        bool depthRimActive,
        RgTextureHandle currentHdr,
        RgTextureHandle rgSceneDepth,
        RgTextureHandle rgNormal,
        RgTextureHandle rgSemantic,
        Func<ulong> getFrameCbv,
        Action<int> addPostDraws,
        RgTextureHandle? finalOutputOverride = null)
    {
        var lightOpts = options.EffectiveLightingFeedback;
        var featureOpts = options.EffectiveFeatures;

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
                b =>
                {
                    b.Read(src, RgResourceUsage.PixelShaderRead);
                    b.Write(dst, RgResourceUsage.RenderTarget);
                },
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
            b =>
            {
                b.Read(sceneHdr, RgResourceUsage.PixelShaderRead);
                b.Write(blurH, RgResourceUsage.RenderTarget);
            },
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
            b =>
            {
                b.Read(hdrInput, RgResourceUsage.PixelShaderRead);
                b.Write(displaySrgbOut, RgResourceUsage.RenderTarget);
            },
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

    private static ModernV2FrameConstants BuildFrameConstants(
        OriginalFrameScene frame,
        ModernV2Options options,
        ModernV2PreparedScene prepared,
        SceneCamera camera,
        int width,
        int height,
        Matrix4x4 viewProj,
        Matrix4x4 invViewProj,
        Matrix4x4 prevViewProj,
        Matrix4x4 viewMat,
        Matrix4x4 projMat,
        Vector2 prevJitter,
        float totalExposureEv,
        uint rayGiSrv,
        float rayGiStrength,
        bool pcsmActive,
        int csmCascadeCount,
        bool hairDepthActive,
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
        Vector3 lightColorLinear;
        float primaryStrength;
        if (profilePeak <= 1e-5f)
        {
            lightColorLinear = Vector3.Zero;
            primaryStrength = 0f;
        }
        else
        {
            Vector3 chroma = profileLight / profilePeak;
            lightColorLinear = chroma * (profilePeak / 0.602f);
            primaryStrength = 1.0f;
        }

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
                uint.MaxValue,
                prepared.NativeShadowMatricesBufferSrv,
                (uint)prepared.NativeShadowAtlasLayout.Columns,
                (uint)prepared.NativeShadowAtlasLayout.Rows),
            PbrIblParams = new Vector4(
                prepared.SkyPrefilterMaxMip,
                lightOpts.CharacterSpecularIblStrength,
                prepared.SkyPrefilterCubeSrv != uint.MaxValue ? 1f : 0f,
                lightOpts.SurfaceResponse),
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
