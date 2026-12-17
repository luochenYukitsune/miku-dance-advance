// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Yukiori.Rendering.D3D12.ModernV2;

namespace Yukiori.ViewOutput.D3D12;

/// <summary>Backend-only HWND binding. Present uses the existing GPU swapchain path with no routine CPU capture.</summary>
public sealed class D3D12RealtimeViewRenderer : IViewRealtimeViewportRenderer, IViewRenderingStylePreflight, IViewSceneInputRequests, IViewSceneInputPreflight
{
    private readonly D3D12SwapchainPresenter presenter;
    private readonly Func<D3D12RayGiCapabilities> queryCapabilities;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly D3D12PreviewAdaptiveSampling previewSampling = new();
    private ViewRenderRequest request;
    private readonly string? fsrLoaderPath;
    private readonly string? xessLibraryPath;
    private readonly string? dlssBridgePath;
    private readonly string? dlssSdkDirectory;
    private readonly D3D12ViewStyleCatalog styleCatalog;
    private readonly D3D12StylePresetCatalog stylePresets;
    private readonly IReadOnlyList<D3D12ViewCharacterMaterial> characterMaterials;
    private readonly IReadOnlyList<D3D12ViewPluginMaterialBinding> pluginBindings;
    private IReadOnlyDictionary<string, StyleMaterialBindingData>? styleGlobalParameters;
    private readonly IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, int>>? boneIndicesByObject;
    private readonly IReadOnlyList<D3D12ViewOutlineWidthBinding> outlineWidths;
    private readonly IReadOnlyList<ViewMaterialEmissionOverride> materialEmissions;
    private readonly D3D12ViewRenderingStylesCache styleCache;
    private readonly bool enableStylizedPolish;
    private D3D12ViewPostProcessCatalog postProcessCatalog;
    private IReadOnlyList<PostProcessEntrySnapshot> postProcessStack;
    private D3D12ViewSkyCatalog skyCatalog;
    private SkyEnvironmentStateSnapshot? skyEnvironment;
    public IReadOnlyList<SceneObjectRenderRequest> SceneInputRequests { get; }
    private readonly object prewarmGate = new();
    private CancellationTokenSource? prewarmCts;
    private Task prewarmTask = Task.CompletedTask;
    private bool disposed;
    public ViewRendererCapabilities Capabilities { get; }
    public string AdapterName => presenter.AdapterName;
    public long AdapterLuid => presenter.AdapterLuid;
    public bool IsWarp => presenter.IsWarp;
    internal bool LastNativeTaaReset => presenter.LastNativeTaaReset;
    internal int NativeTaaPhase => presenter.NativeTaaPhase;
    public ModernV2FrameStatistics? ModernV2Statistics => presenter.ModernV2Statistics;
    public ModernV2CapabilityReport QueryModernV2Capabilities() => presenter.QueryModernV2Capabilities();
    public D3D12PresentationStatistics Statistics => presenter.Statistics with
    {
        RequestedSpatialSamples = previewSampling.LastRequestedSpatialSamples,
        EffectiveSpatialSamples = previewSampling.LastEffectiveSpatialSamples,
        PreviewSamplingAdjustmentReason = previewSampling.LastAdjustmentReason
    };
    public ViewPresentationStatistics PresentationStatistics => ToViewPresentationStatistics(Statistics);

    private static ViewPresentationStatistics ToViewPresentationStatistics(D3D12PresentationStatistics stats)
    {
        var frame = stats.Frame;
        return new ViewPresentationStatistics(
            stats.PresentCount,
            stats.ExplicitCaptureCount,
            stats.ResizeCount,
            stats.IdleWaitCount,
            stats.Width,
            stats.Height,
            stats.BackbufferCount,
            frame is null ? null : new ViewViewportFrameStatistics
            {
                FrameId = frame.FrameId,
                SubmissionCount = frame.SubmissionCount,
                SubmittedFence = frame.SubmittedFence,
                CompletedFence = frame.CompletedFence,
                PendingFrames = frame.PendingFrames,
                RecordCpuMilliseconds = frame.RecordCpuMilliseconds,
                GeometryCacheMilliseconds = frame.GeometryCacheMilliseconds,
                RecordAllocatedBytes = frame.RecordAllocatedBytes,
                LastSlotWaitMilliseconds = frame.LastSlotWaitMilliseconds,
                SubmitCpuMilliseconds = frame.SubmitCpuMilliseconds,
                SceneRecordCpu = frame.SceneRecordCpu is not { } sc ? null : new ViewSceneRecordTiming(
                    new ViewViewportBoundsBuildTiming(sc.SurfaceBoundsBuild.CpuMilliseconds, sc.SurfaceBoundsBuild.AllocatedBytes, sc.SurfaceBoundsBuild.Calls),
                    new ViewViewportBoundsBuildTiming(sc.OutlineBoundsBuild.CpuMilliseconds, sc.OutlineBoundsBuild.AllocatedBytes, sc.OutlineBoundsBuild.Calls)),
                SpatialSamples = frame.SpatialSamples,
                Antialiasing = frame.Antialiasing,
                SmaaQuality = frame.SmaaQuality,
                UpscalingInputWidth = frame.UpscalingInputWidth,
                UpscalingInputHeight = frame.UpscalingInputHeight,
                TemporalUpscaling = frame.TemporalUpscaling is not { } tu ? null : new ViewTemporalRenderDimensions(tu.RenderWidth, tu.RenderHeight),
            })
        {
            Timing = stats.Timing is not { } t ? null : new ViewPresentationTiming(
                t.RecordAndSubmitMilliseconds, t.PresentWaitMilliseconds, t.TotalMilliseconds)
            {
                InterPresentMilliseconds = t.InterPresentMilliseconds,
                PrePresentGateMilliseconds = t.PrePresentGateMilliseconds,
            },
            RequestedSpatialSamples = stats.RequestedSpatialSamples,
            EffectiveSpatialSamples = stats.EffectiveSpatialSamples,
            PreviewSamplingAdjustmentReason = stats.PreviewSamplingAdjustmentReason,
        };
    }

    public D3D12RealtimeViewRenderer(
        nint windowHandle,
        ViewRenderRequest request,
        string? fsrLoaderPath = null,
        string? xessLibraryPath = null,
        string? dlssBridgePath = null,
        string? dlssSdkDirectory = null,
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
        ArgumentNullException.ThrowIfNull(request);
        new ViewRendererCapabilities("d3d12", 4096, 4096, false, true).Validate(request, capture: false);
        if (fsrLoaderPath is not null && !Path.IsPathFullyQualified(fsrLoaderPath))
            throw new ArgumentException("The optional FSR loader path must be absolute.", nameof(fsrLoaderPath));
        if (xessLibraryPath is not null && !Path.IsPathFullyQualified(xessLibraryPath))
            throw new ArgumentException("The optional XeSS library path must be absolute.", nameof(xessLibraryPath));
        if (dlssBridgePath is not null && !Path.IsPathFullyQualified(dlssBridgePath))
            throw new ArgumentException("The optional DLSS bridge path must be absolute.", nameof(dlssBridgePath));
        if (dlssSdkDirectory is not null && !Path.IsPathFullyQualified(dlssSdkDirectory))
            throw new ArgumentException("The optional DLSS component directory must be absolute.", nameof(dlssSdkDirectory));

        this.request = request;
        this.fsrLoaderPath = fsrLoaderPath;
        this.xessLibraryPath = xessLibraryPath;
        this.dlssBridgePath = dlssBridgePath;
        this.dlssSdkDirectory = dlssSdkDirectory;
        this.styleCatalog = styleCatalog ?? D3D12ViewStyleCatalog.Empty;
        this.stylePresets = D3D12ViewRenderingStyles.MergePresetCatalog(stylePresets ?? D3D12StylePresetCatalog.BuiltIn, this.styleCatalog);
        this.outlineWidths = D3D12ViewOutlineWidths.Detach(outlineWidths);
        this.materialEmissions = materialEmissions?.ToArray() ?? [];
        foreach (var em in this.materialEmissions)
            em.Validate();
        this.characterMaterials = D3D12ViewCharacterMaterials.Detach(characterMaterials);
        this.pluginBindings = D3D12ViewPluginMaterialBindings.Detach(pluginBindings);
        this.styleGlobalParameters = D3D12ViewPluginMaterialBindings.DetachGlobalParameters(styleGlobalParameters);
        this.boneIndicesByObject = DetachBoneIndices(boneIndicesByObject);
        this.enableStylizedPolish = enableStylizedPolish;
        this.postProcessCatalog = postProcessCatalog ?? D3D12ViewPostProcessCatalog.Empty;
        this.postProcessStack = D3D12PostProcessPluginAdapter.ToSnapshots(D3D12PostProcessPluginAdapter.DetachEntries(postProcessStack));
        this.skyCatalog = skyCatalog ?? D3D12ViewSkyCatalog.Empty;
        this.skyEnvironment = D3D12SkyPluginAdapter.DetachState(skyEnvironment);

        D3D12ViewPluginMaterialBindings.Validate(this.characterMaterials, this.pluginBindings, this.styleCatalog);
        styleCache = new D3D12ViewRenderingStylesCache(
            this.stylePresets,
            this.characterMaterials,
            this.pluginBindings,
            this.outlineWidths,
            this.styleCatalog,
            this.styleGlobalParameters,
            guessMaterialRoles: true,
            this.boneIndicesByObject);
        SceneInputRequests = D3D12ViewPluginMaterialBindings.CreateRequests(
            this.pluginBindings, this.styleCatalog, this.characterMaterials, this.boneIndicesByObject);

        presenter = new(windowHandle, request.Width, request.Height);
        queryCapabilities = presenter.QueryRayGiCapabilities;
        Capabilities = new(presenter.IsWarp ? "d3d12-warp" : "d3d12-hardware", 4096, 4096, false, true);
        StartShaderPrewarm(request.EffectiveQuality);
    }

    /// <summary>Wait for DXGI to admit a new frame before the caller captures current scene state.</summary>
    public ValueTask WaitForNextFrameAsync(CancellationToken cancellationToken = default)
        => presenter.WaitForNextFrameAsync(cancellationToken);

    public ValueTask PresentAsync(PreviewFrame frame, CancellationToken cancellationToken = default)
        => PresentCoreAsync(frame, false, cancellationToken);

    internal ValueTask PresentRecordedAheadAsync(PreviewFrame frame, CancellationToken cancellationToken)
        => PresentCoreAsync(frame, true, cancellationToken);

    ValueTask IViewRealtimeViewportRenderer.PresentRecordedAheadAsync(PreviewFrame frame, CancellationToken cancellationToken)
        => PresentRecordedAheadAsync(frame, cancellationToken);

    private async ValueTask PresentCoreAsync(PreviewFrame frame, bool recordAhead, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this); ArgumentNullException.ThrowIfNull(frame); cancellationToken.ThrowIfCancellationRequested();
            if (frame.Width != request.Width || frame.Height != request.Height) throw new InvalidOperationException("Resize the realtime renderer before presenting new dimensions.");
            var quality = D3D12ViewQuality.ResolvePhysicalStage(request.EffectiveQuality, frame.Scene, queryCapabilities);
            var scene = D3D12ViewScene.Resolve(frame.Scene, frame.Camera, frame.Light, frame.SelfShadow, frame.MorphChannels, quality, frame.ResolvedCamera, frame.CameraParentTransform);
            if (materialEmissions.Count > 0)
                scene = D3D12ViewRenderingStyles.ApplyMaterialEmissions(scene, frame.RenderingStyles, materialEmissions);
            var style = styleCache.Resolve(scene, frame.RenderingStyles, frame.SceneInputs);
            scene = D3D12ViewScene.ApplyPostStyleOutlineOverrides(style.Scene, quality, frame.RenderingStyles, outlineWidths);
            scene = D3D12ViewQuality.ApplyFocusedCharacterShadow(enableStylizedPolish, scene, style.SurfaceStyles);
            D3D12ViewQuality.ValidateDiffusion(scene, quality);
            var polish = D3D12ViewQuality.ResolveStylizedPolish(enableStylizedPolish, scene, style.SurfaceStyles, quality);
            previewSampling.Prepare(frame.Width, frame.Height, quality, scene, style.SurfaceStyles, style.ModernV2PluginStyles);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var prepared = previewSampling.ApplyTo(scene);
                    if (D3D12ViewQuality.PathTracing(quality, frame.TemporalState, interactive: false, scenePathTracing: prepared.Options?.PathTracing) is { } pathTracing && prepared.Options is not null)
                        prepared = new(prepared.Surface, prepared.Outline, prepared.OutlineOptions, prepared.Options with { PathTracing = pathTracing },
                            prepared.Materials, prepared.Lighting, prepared.EditorOverlay);
                    var gi = D3D12ViewQuality.Gi(quality, frame.TemporalState, allowPreviewAcceleration: true);
                    var upscaling = D3D12ViewQuality.Upscaling(quality);
                    var temporal = D3D12ViewQuality.Temporal(quality, frame.TemporalState, fsrLoaderPath, xessLibraryPath, dlssBridgePath, dlssSdkDirectory);
                    var diffusion = D3D12ViewQuality.Diffusion(quality);
                    var sharpening = D3D12ViewQuality.Sharpening(quality);
                    var (renderWidth, renderHeight) = D3D12PostProcessPluginAdapter.ResolveRenderDimensions(
                        prepared, frame.Width, frame.Height, upscaling, temporal);
                    float timeSeconds = (float)(frame.SourceFrame / 30.0);
                    uint frameIndex = frame.SourceFrame > 0 ? (uint)Math.Min((long)Math.Round(frame.SourceFrame), uint.MaxValue) : 0u;
                    var postProcessDesc = D3D12PostProcessPluginAdapter.BuildStack(
                        prepared, renderWidth, renderHeight, frame.Width, frame.Height,
                        timeSeconds, frameIndex, postProcessCatalog, postProcessStack,
                        D3D12ViewRenderer.ToCameraSnapshot(frame.Camera));
                    var skyDesc = D3D12SkyPluginAdapter.BuildDescriptor(
                        prepared, timeSeconds, frameIndex, skyCatalog, skyEnvironment, style.SurfaceStyles);
                    D3D12V2StylePluginAdapter.AttachToPresenter(presenter, style);
                    if (recordAhead)
                    {
                        if (quality.EffectiveTemporalUpscaling.Mode != ViewTemporalUpscalingMode.Off)
                            throw new InvalidOperationException("Recording ahead requires vendor temporal upscaling to be off.");
                        presenter.PresentRecordedAhead(prepared, frame.Width, frame.Height, gi, upscaling, style.SurfaceStyles, diffusion, cancellationToken, sharpening, temporal, polish.DepthRim, polish.Bloom, polish.ToneCurve, postProcessDesc, skyDesc);
                    }
                    else presenter.Present(prepared, frame.Width, frame.Height, gi, upscaling, temporal,
                        style.SurfaceStyles, diffusion, sharpening, polish.DepthRim, polish.Bloom, polish.ToneCurve, postProcessDesc, skyDesc);
                    previewSampling.CommitPresentation();
                    break;
                }
                // This exception is owned by pre-submit GI admission. Device/recording failures
                // and unrelated unsupported features must escape without replaying GPU work.
                catch (D3D12GiMemoryBudgetExceededException error) when (error.IsPreSubmit && previewSampling.Reduce(error.Message)) { }
            }
        }
        finally { gate.Release(); }
    }

    public void ValidateRenderingStyles(OriginalFrameScene scene, IReadOnlyList<SceneRenderingStyleBinding> bindings)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        D3D12ViewRenderingStyles.Preflight(
            scene, stylePresets, bindings, characterMaterials, pluginBindings, outlineWidths, styleCatalog).EnsureAvailable();
    }

    /// <summary>Drains in-flight GPU work now. The existing presenter applies its native backbuffer resize on the next Present.</summary>
    public async ValueTask ResizeAsync(int width, int height, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this); cancellationToken.ThrowIfCancellationRequested();
            var next = request with { Width = width, Height = height }; Capabilities.Validate(next, capture: false);
            presenter.WaitForIdle();
            if (request.Width != width || request.Height != height) previewSampling.Reset();
            request = next;
        }
        finally { gate.Release(); }
    }

    /// <summary>Changes per-view processing on the existing presenter. In particular, final filters
    /// do not recreate the renderer or reset GI / temporal reconstruction histories.</summary>
    public async ValueTask UpdateQualityAsync(ViewQualityOptions quality, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(quality); quality.Validate();
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this); cancellationToken.ThrowIfCancellationRequested();
            var next = request with { Quality = quality };
            Capabilities.Validate(next, capture: false);
            if (request.EffectiveQuality != quality)
            {
                previewSampling.Reset();
                StartShaderPrewarm(quality);
            }
            request = next;
        }
        finally { gate.Release(); }
    }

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
            styleCache.UpdateStyleGlobalParameters(this.styleGlobalParameters);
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

    public void ValidateSceneInputs(PreviewFrame frame)
    {
        ObjectDisposedException.ThrowIf(disposed, this); ArgumentNullException.ThrowIfNull(frame);
        if (pluginBindings.Count == 0 && !(request.EffectiveQuality.EffectiveDiffusion is { Enabled: true, Strength: > 0 }))
            return;
        var quality = D3D12ViewQuality.ResolvePhysicalStage(request.EffectiveQuality, frame.Scene, queryCapabilities);
        var scene = D3D12ViewScene.Resolve(frame.Scene, frame.Camera, frame.Light, frame.SelfShadow,
            frame.MorphChannels, quality, frame.ResolvedCamera, frame.CameraParentTransform);
        D3D12ViewQuality.ValidateDiffusion(scene, quality);
        _ = styleCache.Resolve(scene, frame.RenderingStyles, frame.SceneInputs);
    }

    private void StartShaderPrewarm(ViewQualityOptions quality)
    {
        var spec = D3D12ViewShaderPrewarm.BuildFromViewRequest(
            quality, styleCatalog, characterMaterials, pluginBindings, stylePresets,
            enableStylizedPolish: enableStylizedPolish);
        CancellationTokenSource? prior;
        CancellationTokenSource next;
        lock (prewarmGate)
        {
            if (disposed) return;
            prior = prewarmCts;
            next = new();
            prewarmCts = next;
            prewarmTask = D3D12ShaderPrewarmer.PrewarmAsync(spec, 0, next.Token);
        }
        try { prior?.Cancel(); prior?.Dispose(); } catch { }
    }

    internal static IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, int>>? DetachBoneIndices(
        IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, int>>? boneIndicesByObject)
    {
        if (boneIndicesByObject is null || boneIndicesByObject.Count == 0)
            return null;

        var copy = new Dictionary<Guid, IReadOnlyDictionary<string, int>>(boneIndicesByObject.Count);
        foreach (var (objectId, bones) in boneIndicesByObject)
        {
            if (objectId == Guid.Empty)
                throw new ArgumentException("Bone index map requires nonempty object identities.", nameof(boneIndicesByObject));
            if (bones is null)
                throw new ArgumentException("Bone index map entries cannot be null.", nameof(boneIndicesByObject));
            var boneCopy = new Dictionary<string, int>(bones.Count, StringComparer.Ordinal);
            foreach (var (name, idx) in bones)
            {
                if (string.IsNullOrWhiteSpace(name))
                    throw new ArgumentException("Bone names cannot be null or whitespace.", nameof(boneIndicesByObject));
                if (idx < 0)
                    throw new ArgumentOutOfRangeException(nameof(boneIndicesByObject), "Bone indices must be nonnegative.");
                boneCopy.Add(name, idx);
            }
            copy.Add(objectId, new ReadOnlyDictionary<string, int>(boneCopy));
        }
        return new ReadOnlyDictionary<Guid, IReadOnlyDictionary<string, int>>(copy);
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            CancellationTokenSource? cts;
            Task task;
            lock (prewarmGate)
            {
                if (disposed) return;
                disposed = true;
                cts = prewarmCts;
                prewarmCts = null;
                task = prewarmTask;
                prewarmTask = Task.CompletedTask;
            }
            if (cts is not null)
            {
                try { cts.Cancel(); } catch { }
                try { await task.ConfigureAwait(false); } catch { }
                cts.Dispose();
            }
            presenter.Dispose();
        }
        finally { gate.Release(); }
    }
}
