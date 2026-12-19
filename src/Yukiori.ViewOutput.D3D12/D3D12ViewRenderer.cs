// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Yukiori.Rendering.D3D12.ModernV2;

namespace Yukiori.ViewOutput.D3D12;

/// <summary>Independently owned complete-frame capture session; only explicit export requests perform readback.</summary>
public sealed class D3D12ViewRenderer : IViewRenderer, IViewRenderingStylePreflight, IViewSceneInputRequests, IViewSceneInputPreflight, IViewRendererDeviceInfoProvider
{
    private readonly D3D12FrameSession session;
    private readonly Func<D3D12RayGiCapabilities> queryCapabilities;
    private readonly ViewRenderRequest request;
    private readonly string? fsrLoaderPath;
    private readonly string? xessLibraryPath;
    private readonly D3D12ViewStyleCatalog styleCatalog;
    private readonly D3D12StylePresetCatalog stylePresets;
    private readonly IReadOnlyList<D3D12ViewCharacterMaterial> characterMaterials;
    private readonly IReadOnlyList<D3D12ViewPluginMaterialBinding> pluginBindings;
    private IReadOnlyDictionary<string, StyleMaterialBindingData>? styleGlobalParameters;
    private readonly IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, int>>? boneIndicesByObject;
    private readonly IReadOnlyList<D3D12ViewOutlineWidthBinding> outlineWidths;
    private readonly IReadOnlyList<ViewMaterialEmissionOverride> materialEmissions;
    private readonly bool enableStylizedPolish;
    private D3D12ViewPostProcessCatalog postProcessCatalog;
    private IReadOnlyList<PostProcessEntrySnapshot> postProcessStack;
    private D3D12ViewSkyCatalog skyCatalog;
    private SkyEnvironmentStateSnapshot? skyEnvironment;
    public IReadOnlyList<SceneObjectRenderRequest> SceneInputRequests { get; }
    private readonly D3D12ViewTemporalClock temporalClock = new();
    private readonly SemaphoreSlim gate = new(1, 1);
    // Pixel storage returned by disposed leases. It grows only to the number of leases consumers hold at once.
    private readonly Stack<byte[]> freePixels = new();
    private volatile bool disposed;
    public ViewRendererCapabilities Capabilities { get; }
    public string AdapterName => session.AdapterName;
    public bool IsWarp => session.IsWarp;
    public ViewRendererDeviceInfo DeviceInfo { get; }
    public D3D12FrameStatistics? Statistics => session.Statistics;
    public D3D12RayGiStatistics? RayGiStatistics => session.RayGiStatistics;
    public D3D12PathTracingStatistics? PathTracingStatistics => session.PathTracingStatistics;
    public D3D12GpuSkinningStatistics? GpuSkinningStatistics => session.GpuSkinningStatistics;
    public ModernV2FrameStatistics? ModernV2Statistics => session.ModernV2Statistics;
    public ModernV2CapabilityReport QueryModernV2Capabilities() => session.QueryModernV2Capabilities();

    public D3D12ViewRenderer(
        ViewRenderRequest request,
        string? fsrLoaderPath = null,
        string? xessLibraryPath = null,
        D3D12StylePresetCatalog? stylePresets = null,
        IEnumerable<D3D12ViewCharacterMaterial>? characterMaterials = null,
        IEnumerable<D3D12ViewPluginMaterialBinding>? pluginBindings = null,
        IEnumerable<D3D12ViewOutlineWidthBinding>? outlineWidths = null,
        D3D12ViewStyleCatalog? styleCatalog = null,
        IReadOnlyDictionary<string, StyleMaterialBindingData>? styleGlobalParameters = null,
        IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, int>>? boneIndicesByObject = null,
        bool enableStylizedPolish = false,
        D3D12ViewPostProcessCatalog? postProcessCatalog = null,
        IEnumerable<PostProcessEntrySnapshot>? postProcessStack = null,
        D3D12ViewSkyCatalog? skyCatalog = null,
        SkyEnvironmentStateSnapshot? skyEnvironment = null,
        IEnumerable<ViewMaterialEmissionOverride>? materialEmissions = null)
    {
        ArgumentNullException.ThrowIfNull(request); request.Validate();
        // These are the existing recorder's actual limits, even though D3D12 hardware permits larger textures.
        new ViewRendererCapabilities("d3d12", 4096, 4096, true, false).Validate(request, capture: true);
        if (fsrLoaderPath is not null && !Path.IsPathFullyQualified(fsrLoaderPath))
            throw new ArgumentException("The optional FSR loader path must be absolute.", nameof(fsrLoaderPath));
        if (xessLibraryPath is not null && !Path.IsPathFullyQualified(xessLibraryPath))
            throw new ArgumentException("The optional XeSS library path must be absolute.", nameof(xessLibraryPath));

        this.fsrLoaderPath = fsrLoaderPath;
        this.xessLibraryPath = xessLibraryPath;
        this.styleCatalog = styleCatalog ?? D3D12ViewStyleCatalog.Empty;
        this.stylePresets = D3D12ViewRenderingStyles.MergePresetCatalog(stylePresets ?? D3D12StylePresetCatalog.BuiltIn, this.styleCatalog);
        this.outlineWidths = D3D12ViewOutlineWidths.Detach(outlineWidths);
        this.materialEmissions = materialEmissions?.ToArray() ?? [];
        foreach (var em in this.materialEmissions)
            em.Validate();
        this.characterMaterials = D3D12ViewCharacterMaterials.Detach(characterMaterials);
        this.pluginBindings = D3D12ViewPluginMaterialBindings.Detach(pluginBindings);
        this.styleGlobalParameters = D3D12ViewPluginMaterialBindings.DetachGlobalParameters(styleGlobalParameters);
        this.boneIndicesByObject = D3D12RealtimeViewRenderer.DetachBoneIndices(boneIndicesByObject);
        this.enableStylizedPolish = enableStylizedPolish;
        this.postProcessCatalog = postProcessCatalog ?? D3D12ViewPostProcessCatalog.Empty;
        this.postProcessStack = D3D12PostProcessPluginAdapter.ToSnapshots(D3D12PostProcessPluginAdapter.DetachEntries(postProcessStack));
        this.skyCatalog = skyCatalog ?? D3D12ViewSkyCatalog.Empty;
        this.skyEnvironment = D3D12SkyPluginAdapter.DetachState(skyEnvironment);

        D3D12ViewPluginMaterialBindings.Validate(this.characterMaterials, this.pluginBindings, this.styleCatalog);
        SceneInputRequests = D3D12ViewPluginMaterialBindings.CreateRequests(
            this.pluginBindings, this.styleCatalog, this.characterMaterials, this.boneIndicesByObject);

        session = new();
        // Admit once on the capture adapter, before preflight. A sequence must not switch
        // coverage patterns as in-flight allocations change from one frame to the next.
        this.request = request.AllowMsaaFallback && request.EffectiveQuality.Antialiasing == FrameAntialiasing.Msaa4X
            ? AdmitAutomaticMsaa(request, session.IsWarp ? 0 : D3D12SsaaGiMemoryBudget.Query(session.Runtime).AvailableBytes)
            : request;
        queryCapabilities = session.QueryRayGiCapabilities;
        Capabilities = new(session.IsWarp ? "d3d12-warp" : "d3d12-hardware", 4096, 4096, true, false);
        DeviceInfo = new(Capabilities.BackendId, session.AdapterName, session.AdapterLuid, session.IsWarp);
    }

    internal static ViewRenderRequest AdmitAutomaticMsaa(ViewRenderRequest request, ulong availableBytes)
    {
        var quality = request.EffectiveQuality;
        if (availableBytes > 0 && request.CaptureMemory != ViewCaptureMemoryMode.LowMemory)
        {
            if (!PreviewQualityResourceEstimator.Estimate(quality, request.Width, request.Height, availableBytes).IsOverBudget)
                return request;
            var reduced = quality with { Antialiasing = FrameAntialiasing.Msaa2X };
            if (!PreviewQualityResourceEstimator.Estimate(reduced, request.Width, request.Height, availableBytes).IsOverBudget)
                return request with { Quality = reduced };
        }
        return request with { Quality = quality with { Antialiasing = FrameAntialiasing.Off } };
    }

    public ValueTask<FrameBufferLease> CaptureAsync(OfflineFrame frame, CancellationToken cancellationToken = default)
        => CaptureAsync(frame, new ViewTemporalFrameState(), cancellationToken);

    public void ValidateRenderingStyles(OriginalFrameScene scene, IReadOnlyList<SceneRenderingStyleBinding> bindings)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        D3D12ViewRenderingStyles.Preflight(
            scene, stylePresets, bindings, characterMaterials, pluginBindings, outlineWidths, styleCatalog).EnsureAvailable();
    }

    /// <summary>Explicit host seek/camera-cut markers; ordinary offline sequences also detect skipped/repeated samples.</summary>
    public async ValueTask<FrameBufferLease> CaptureAsync(OfflineFrame frame, ViewTemporalFrameState temporalState,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(temporalState); temporalState.Validate();
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this); ArgumentNullException.ThrowIfNull(frame);
            cancellationToken.ThrowIfCancellationRequested();
            if (frame.Width != request.Width || frame.Height != request.Height) throw new InvalidOperationException("The offline frame dimensions differ from this renderer's configured output.");
            var quality = D3D12ViewQuality.ResolvePhysicalStage(request.EffectiveQuality, frame.Scene, queryCapabilities);
            var scene = D3D12ViewScene.Resolve(frame.Scene, frame.Camera, frame.Light, frame.SelfShadow, frame.MorphChannels, quality, frame.ResolvedCamera, frame.CameraParentTransform);
            if (materialEmissions.Count > 0)
                scene = D3D12ViewRenderingStyles.ApplyMaterialEmissions(scene, frame.RenderingStyles, materialEmissions);
            var style = D3D12ViewRenderingStyles.Resolve(
                scene,
                stylePresets,
                frame.RenderingStyles,
                characterMaterials,
                pluginBindings,
                frame.SceneInputs,
                outlineWidths,
                styleCatalog,
                styleGlobalParameters,
                boneIndicesByObject: boneIndicesByObject);
            scene = D3D12ViewScene.ApplyPostStyleOutlineOverrides(style.Scene, quality, frame.RenderingStyles, outlineWidths);
            scene = NormalizeCaptureAlpha(scene);
            scene = D3D12ViewQuality.ApplyFocusedCharacterShadow(enableStylizedPolish, scene, style.SurfaceStyles);
            D3D12ViewQuality.ValidateDiffusion(scene, quality);
            var polish = D3D12ViewQuality.ResolveStylizedPolish(enableStylizedPolish, scene, style.SurfaceStyles, quality);
            // Resolve discontinuities once for both independent histories; capture itself does not reset GI.
            var state = temporalClock.Resolve(frame.Sample, temporalState);
            if (D3D12ViewQuality.PathTracing(quality, state, interactive: false, scenePathTracing: scene.Options?.PathTracing) is { } pathTracing && scene.Options is not null)
                scene = new(scene.Surface, scene.Outline, scene.OutlineOptions, scene.Options with { PathTracing = pathTracing },
                    scene.Materials, scene.Lighting, scene.EditorOverlay);
            var temporal = D3D12ViewQuality.Temporal(quality, state, fsrLoaderPath, xessLibraryPath);
            var upscaling = D3D12ViewQuality.Upscaling(quality);
            var (renderWidth, renderHeight) = D3D12PostProcessPluginAdapter.ResolveRenderDimensions(
                scene, request.Width, request.Height, upscaling, temporal);
            float timeSeconds = (float)frame.Sample.PresentationTime.ToDouble();
            uint frameIndex = frame.Sample.Index > 0 ? (uint)Math.Min(frame.Sample.Index, uint.MaxValue) : 0u;
            var postProcessDesc = D3D12PostProcessPluginAdapter.BuildStack(
                scene, renderWidth, renderHeight, request.Width, request.Height,
                timeSeconds, frameIndex, postProcessCatalog, postProcessStack, ToCameraSnapshot(frame.Camera));
            var skyDesc = D3D12SkyPluginAdapter.BuildDescriptor(
                scene, timeSeconds, frameIndex, skyCatalog, skyEnvironment, style.SurfaceStyles);
            int requiredBytes = checked(request.Width * request.Height * 4);
            byte[]? pixels = null;
            lock (freePixels)
            {
                while (freePixels.Count > 0)
                {
                    var candidate = freePixels.Pop();
                    if (candidate.Length == requiredBytes) { pixels = candidate; break; }
                }
            }
            pixels ??= new byte[requiredBytes];
            void Release()
            {
                lock (freePixels)
                {
                    if (disposed || pixels.Length != requiredBytes) return;
                    freePixels.Push(pixels);
                }
            }
            try
            {
                D3D12V2StylePluginAdapter.AttachToSession(session, style);
                session.CaptureInto(pixels, scene, request.Width, request.Height, rayGiOptions: D3D12ViewQuality.Gi(quality, state),
                    upscaling: upscaling, temporalUpscaling: temporal,
                    surfaceStyles: style.SurfaceStyles, diffusion: D3D12ViewQuality.Diffusion(quality),
                    captureMemory: D3D12ViewCaptureMemory.Map(request.CaptureMemory),
                    sharpening: D3D12ViewQuality.Sharpening(quality),
                    depthRim: polish.DepthRim,
                    bloom: polish.Bloom,
                    toneCurve: polish.ToneCurve,
                    postProcess: postProcessDesc,
                    skyEnvironment: skyDesc);
                temporalClock.Commit(frame.Sample);
                cancellationToken.ThrowIfCancellationRequested();
            }
            catch { Release(); throw; }
            // The storage is reused only after the consumer disposes this lease.
            return new(request.Width, request.Height, checked(request.Width * 4), pixels, Release);
        }
        finally { gate.Release(); }
    }

    public void ValidateSceneInputs(PreviewFrame frame)
    {
        ObjectDisposedException.ThrowIf(disposed, this); ArgumentNullException.ThrowIfNull(frame);
        if (pluginBindings.Count == 0 && !(request.EffectiveQuality.EffectiveDiffusion is { Enabled: true, Strength: > 0 }))
            return;
        var quality = D3D12ViewQuality.ResolvePhysicalStage(request.EffectiveQuality, frame.Scene, queryCapabilities);
        var scene = D3D12ViewScene.Resolve(frame.Scene, frame.Camera, frame.Light, frame.SelfShadow,
            frame.MorphChannels, quality, frame.ResolvedCamera, frame.CameraParentTransform);
        scene = NormalizeCaptureAlpha(scene);
        D3D12ViewQuality.ValidateDiffusion(scene, quality);
        _ = D3D12ViewRenderingStyles.Resolve(
            scene,
            stylePresets,
            frame.RenderingStyles,
            characterMaterials,
            pluginBindings,
            frame.SceneInputs,
            outlineWidths,
            styleCatalog,
            styleGlobalParameters,
            boneIndicesByObject: boneIndicesByObject);
    }

    private static OriginalFrameScene NormalizeCaptureAlpha(OriginalFrameScene scene)
        => scene.Options is { BackgroundColor: { W: not 1f } } options
            ? new(scene.Surface, scene.Outline, scene.OutlineOptions,
                options with { AlphaOutput = FrameAlphaOutput.Straight }, scene.Materials, scene.Lighting, scene.EditorOverlay)
            : scene;

    internal static Yukiori.Plugins.Contracts.CameraSnapshot? ToCameraSnapshot(PmmCameraPose? cam)
        => cam is { } c
            ? new Yukiori.Plugins.Contracts.CameraSnapshot(
                c.LookAt, c.Angle, c.Distance, c.Fov, c.Perspective,
                null, c.ParentBoneIndex >= 0 ? c.ParentBoneIndex : null,
                c.IgnoreParentRotation, c.ViewOffset)
            : null;

    public async ValueTask UpdateStyleGlobalParametersAsync(
        IReadOnlyDictionary<string, StyleMaterialBindingData>? styleGlobalParameters,
        CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            this.styleGlobalParameters = D3D12ViewPluginMaterialBindings.DetachGlobalParameters(styleGlobalParameters);
        }
        finally { gate.Release(); }
    }

    public ValueTask UpdatePostProcessStackAsync(
        IEnumerable<PostProcessEntrySnapshot>? postProcessStack,
        CancellationToken cancellationToken = default)
        => UpdatePostProcessStackAsync(postProcessStack, null, cancellationToken);

    public async ValueTask UpdatePostProcessStackAsync(
        IEnumerable<PostProcessEntrySnapshot>? postProcessStack,
        D3D12ViewPostProcessCatalog? postProcessCatalog,
        CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (postProcessCatalog is not null)
                this.postProcessCatalog = postProcessCatalog;
            this.postProcessStack = D3D12PostProcessPluginAdapter.ToSnapshots(
                D3D12PostProcessPluginAdapter.DetachEntries(postProcessStack));
        }
        finally { gate.Release(); }
    }

    public ValueTask UpdateSkyEnvironmentAsync(
        SkyEnvironmentStateSnapshot? skyEnvironment,
        CancellationToken cancellationToken = default)
        => UpdateSkyEnvironmentAsync(skyEnvironment, null, cancellationToken);

    public async ValueTask UpdateSkyEnvironmentAsync(
        SkyEnvironmentStateSnapshot? skyEnvironment,
        D3D12ViewSkyCatalog? skyCatalog,
        CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (skyCatalog is not null)
                this.skyCatalog = skyCatalog;
            this.skyEnvironment = D3D12SkyPluginAdapter.DetachState(skyEnvironment);
        }
        finally { gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (freePixels)
            {
                if (disposed) return;
                disposed = true;
                freePixels.Clear();
            }
            session.Dispose();
        }
        finally { gate.Release(); }
    }
}
