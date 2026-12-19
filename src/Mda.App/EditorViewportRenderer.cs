// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;

namespace Mda.App;

// Internal host boundary: production forwards directly to the native renderer. Tests
// can exercise the real host worker without constructing an HWND or a D3D device.
internal interface IEditorViewportRenderer : IRealtimeViewRenderer
{
    string AdapterName { get; }
    long AdapterLuid => 0;
    bool IsWarp { get; }
    EditorViewportPresentationStatistics Statistics { get; }
    IReadOnlyList<SceneObjectRenderRequest> SceneInputRequests { get; }
    ValueTask WaitForNextFrameAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    /// <summary>True when WaitForNextFrameAsync is a real present-cadence permit (for example a
    /// frame-latency waitable swapchain). Only then may playback be paced by this renderer.</summary>
    bool PacesPresentation => false;
    bool SupportsRecordingAhead => false;
    ValueTask PresentAheadAsync(PreviewFrame frame, CancellationToken cancellationToken) => throw new NotSupportedException();
    ValueTask UpdateQualityAsync(ViewQualityOptions quality, CancellationToken cancellationToken = default);
    ValueTask UpdateStyleGlobalParametersAsync(
        IReadOnlyDictionary<string, StyleMaterialBindingData>? styleGlobalParameters,
        CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    ValueTask UpdatePostProcessStackAsync(
        IEnumerable<PostProcessEntrySnapshot>? postProcessStack,
        D3D12ViewPostProcessCatalog? postProcessCatalog,
        CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
    ValueTask UpdateSkyEnvironmentAsync(
        SkyEnvironmentStateSnapshot? skyEnvironment,
        D3D12ViewSkyCatalog? skyCatalog,
        CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
}

internal sealed class EditorViewportRenderer(
    IViewPluginRealtimeRenderer native,
    D3D12ViewStyleCatalog? fallbackStyleCatalog = null) : IEditorViewportRenderer
{
    public string AdapterName => native.AdapterName;
    public long AdapterLuid => native.AdapterLuid;
    public bool IsWarp => native.IsWarp;
    public EditorViewportPresentationStatistics Statistics => ToPresentationStatistics(native.PresentationStatistics);
    public IReadOnlyList<SceneObjectRenderRequest> SceneInputRequests => ((IViewRealtimeViewportRenderer)native).SceneInputRequests;
    public ViewRendererCapabilities Capabilities => native.Capabilities;
    public ValueTask WaitForNextFrameAsync(CancellationToken cancellationToken = default)
        => native.WaitForNextFrameAsync(cancellationToken);
    public bool PacesPresentation => true;
    public ValueTask PresentAsync(PreviewFrame frame, CancellationToken cancellationToken = default)
        => native.PresentAsync(NormalizeFrame(frame), cancellationToken);
    public bool SupportsRecordingAhead => true;
    public ValueTask PresentAheadAsync(PreviewFrame frame, CancellationToken cancellationToken)
        => native.PresentRecordedAheadAsync(NormalizeFrame(frame), cancellationToken);

    private PreviewFrame NormalizeFrame(PreviewFrame frame)
    {
        if (fallbackStyleCatalog is null || frame.RenderingStyles.Count == 0)
            return frame;
        var normalized = D3D12ViewRendererHost.NormalizeRenderingStyles(frame.RenderingStyles, fallbackStyleCatalog);
        return ReferenceEquals(normalized, frame.RenderingStyles)
            ? frame
            : frame with { RenderingStyles = normalized };
    }
    public ValueTask ResizeAsync(int width, int height, CancellationToken cancellationToken = default)
        => native.ResizeAsync(width, height, cancellationToken);
    public ValueTask UpdateQualityAsync(ViewQualityOptions quality, CancellationToken cancellationToken = default)
        => native.UpdateQualityAsync(quality, cancellationToken);
    public ValueTask UpdateStyleGlobalParametersAsync(
        IReadOnlyDictionary<string, StyleMaterialBindingData>? styleGlobalParameters,
        CancellationToken cancellationToken = default)
        => native.UpdateStyleGlobalParametersAsync(styleGlobalParameters, cancellationToken);
    public ValueTask UpdatePostProcessStackAsync(
        IEnumerable<PostProcessEntrySnapshot>? postProcessStack,
        D3D12ViewPostProcessCatalog? postProcessCatalog,
        CancellationToken cancellationToken = default)
        => native.UpdatePostProcessStackAsync(postProcessStack, postProcessCatalog, cancellationToken);
    public ValueTask UpdateSkyEnvironmentAsync(
        SkyEnvironmentStateSnapshot? skyEnvironment,
        D3D12ViewSkyCatalog? skyCatalog,
        CancellationToken cancellationToken = default)
        => native.UpdateSkyEnvironmentAsync(skyEnvironment, skyCatalog, cancellationToken);
    public ValueTask DisposeAsync() => native.DisposeAsync();

    internal static EditorViewportPresentationStatistics ToPresentationStatistics(ViewPresentationStatistics statistics)
    {
        ArgumentNullException.ThrowIfNull(statistics);
        var frame = statistics.Frame;
        return new(statistics.PresentCount, statistics.ExplicitCaptureCount, statistics.ResizeCount,
            statistics.IdleWaitCount, statistics.Width, statistics.Height, statistics.BackbufferCount,
            frame is null ? null : new EditorViewportFrameStatistics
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
                SceneRecordCpu = frame.SceneRecordCpu is not { } scene ? null : new(
                    new(scene.SurfaceBoundsBuild.CpuMilliseconds, scene.SurfaceBoundsBuild.AllocatedBytes, (int)Math.Min(int.MaxValue, scene.SurfaceBoundsBuild.Calls)),
                    new(scene.OutlineBoundsBuild.CpuMilliseconds, scene.OutlineBoundsBuild.AllocatedBytes, (int)Math.Min(int.MaxValue, scene.OutlineBoundsBuild.Calls))),
                SpatialSamples = frame.SpatialSamples,
                Antialiasing = frame.Antialiasing,
                SmaaQuality = frame.SmaaQuality,
                UpscalingInputWidth = frame.UpscalingInputWidth,
                UpscalingInputHeight = frame.UpscalingInputHeight,
                TemporalUpscaling = frame.TemporalUpscaling is not { } temporal ? null : new(temporal.RenderWidth, temporal.RenderHeight),
                PathTracing = frame.PathTracing is not { } pathTracing ? null : new(
                    pathTracing.Active, pathTracing.ProgressiveAccumulation, pathTracing.AccumulatedFrames, pathTracing.MaxAccumulatedFrames,
                    pathTracing.RequestedSamplesPerFrame, pathTracing.EffectiveSamplesPerFrame, pathTracing.HistoryReset, pathTracing.HistoryResetReason)
            })
        {
            Timing = statistics.Timing is not { } timing ? null : new(timing.RecordAndSubmitMilliseconds,
                timing.PresentWaitMilliseconds, timing.TotalMilliseconds) { InterPresentMilliseconds = timing.InterPresentMilliseconds },
            RequestedSpatialSamples = statistics.RequestedSpatialSamples,
            EffectiveSpatialSamples = statistics.EffectiveSpatialSamples,
            PreviewSamplingAdjustmentReason = statistics.PreviewSamplingAdjustmentReason
        };
    }
}
