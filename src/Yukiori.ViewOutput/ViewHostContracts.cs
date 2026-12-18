// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;
using Yukiori.Core;

namespace Yukiori.ViewOutput;

public enum ViewMemoryBudgetKind
{
    None = 0,
    RayGi = 1,
    ShadowAtlas = 2,
}

public sealed record ViewMemoryBudgetFailure(
    ViewMemoryBudgetKind Kind,
    ulong RequiredBytes,
    ulong AvailableBytes,
    int SpatialSamples = 0,
    string Message = "");

public sealed record ViewViewportBoundsBuildTiming(
    double CpuMilliseconds,
    long AllocatedBytes,
    long Calls);

public sealed record ViewSceneRecordTiming(
    ViewViewportBoundsBuildTiming SurfaceBoundsBuild,
    ViewViewportBoundsBuildTiming OutlineBoundsBuild);

public sealed record ViewTemporalRenderDimensions(
    int RenderWidth,
    int RenderHeight);

public sealed record ViewPathTracingStatistics(
    bool Active,
    bool ProgressiveAccumulation,
    int AccumulatedFrames,
    int MaxAccumulatedFrames,
    int RequestedSamplesPerFrame,
    int EffectiveSamplesPerFrame,
    bool HistoryReset,
    string HistoryResetReason)
{
    public bool CanContinueProgressiveAccumulation =>
        PathTracingHistoryKey.CanContinueProgressiveAccumulation(
            Active, ProgressiveAccumulation, AccumulatedFrames, MaxAccumulatedFrames, HistoryResetReason);

    public bool CanUpgradeInteractiveSamples =>
        PathTracingHistoryKey.CanUpgradeInteractiveSamples(
            Active, RequestedSamplesPerFrame, EffectiveSamplesPerFrame, HistoryResetReason);
}

public sealed record ViewViewportFrameStatistics
{
    public long FrameId { get; init; }
    public int SubmissionCount { get; init; }
    public ulong SubmittedFence { get; init; }
    public ulong CompletedFence { get; init; }
    public int PendingFrames { get; init; }
    public double RecordCpuMilliseconds { get; init; }
    public double GeometryCacheMilliseconds { get; init; }
    public long RecordAllocatedBytes { get; init; }
    public double LastSlotWaitMilliseconds { get; init; }
    public double SubmitCpuMilliseconds { get; init; }
    public ViewSceneRecordTiming? SceneRecordCpu { get; init; }
    public int SpatialSamples { get; init; } = 1;
    public FrameAntialiasing Antialiasing { get; init; }
    public SmaaQuality SmaaQuality { get; init; }
    public int UpscalingInputWidth { get; init; }
    public int UpscalingInputHeight { get; init; }
    public ViewTemporalRenderDimensions? TemporalUpscaling { get; init; }
    public ViewPathTracingStatistics? PathTracing { get; init; }
}

public sealed record ViewPresentationTiming(
    double RecordAndSubmitMilliseconds,
    double PresentWaitMilliseconds,
    double TotalMilliseconds)
{
    public double InterPresentMilliseconds { get; init; }
    public double PrePresentGateMilliseconds { get; init; }
}

public sealed record ViewPresentationStatistics(
    long PresentCount,
    long ExplicitCaptureCount,
    int ResizeCount,
    int IdleWaitCount,
    int Width,
    int Height,
    int BackbufferCount,
    ViewViewportFrameStatistics? Frame)
{
    public ViewPresentationTiming? Timing { get; init; }
    public int RequestedSpatialSamples { get; init; } = Frame?.SpatialSamples ?? 1;
    public int EffectiveSpatialSamples { get; init; } = Frame?.SpatialSamples ?? 1;
    public string? PreviewSamplingAdjustmentReason { get; init; }
}

/// <summary>GPU-neutral realtime swapchain/viewport renderer contract implemented by ViewOutput backends.</summary>
public interface IViewRealtimeViewportRenderer : IRealtimeViewRenderer
{
    string AdapterName { get; }
    long AdapterLuid { get; }
    bool IsWarp { get; }
    ViewPresentationStatistics PresentationStatistics { get; }
    IReadOnlyList<SceneObjectRenderRequest> SceneInputRequests { get; }
    ValueTask WaitForNextFrameAsync(CancellationToken cancellationToken = default);
    ValueTask PresentRecordedAheadAsync(PreviewFrame frame, CancellationToken cancellationToken = default);
    ValueTask UpdateQualityAsync(ViewQualityOptions quality, CancellationToken cancellationToken = default);
}

public sealed record ViewAdapterMemoryInfo(
    long AdapterLuid,
    string AdapterName,
    bool IsSoftware,
    ulong? ProcessLocalVideoMemoryUsageBytes,
    ulong? LocalVideoMemoryBudgetBytes,
    string? UnavailableReason = null);

public sealed record ViewRayGiCapabilitiesSnapshot(
    bool Compute,
    int ShaderModel,
    bool CompilerAvailable,
    bool SoftwareAvailable,
    bool HardwareAvailable,
    string? CompilerError = null,
    string? UnavailableReason = null);

public enum ViewFsrRuntimeStatus
{
    NotInstalled,
    NotSupported,
    LoadFailed,
    ContextCreated,
    Executed,
}

public sealed record ViewTemporalUpscalerProbeResult(
    bool Available,
    IReadOnlyList<int> SupportedQualities,
    string? UnavailableReason = null,
    bool NeedsUpdatedDriver = false);

public sealed record ViewPreviewCapabilitiesSnapshot(
    string AdapterName,
    bool IsWarp,
    long? AdapterLuid,
    ulong? LocalVideoMemoryBudgetBytes,
    ViewRayGiCapabilitiesSnapshot? Gi,
    ViewFsrRuntimeStatus? FsrStatus,
    bool FsrAvailable,
    ViewTemporalUpscalerProbeResult XeSs,
    string? DeviceUnavailableReason = null,
    string? GiUnavailableReason = null,
    string? FsrUnavailableReason = null,
    string? XeSsUnavailableReason = null);

/// <summary>GPU-neutral device/memory capability probing and exception classification service.</summary>
public interface IViewDeviceCapabilitiesService
{
    ViewRayGiCapabilitiesSnapshot QueryOutputRayGiCapabilities();

    Task<ViewPreviewCapabilitiesSnapshot> ProbePreviewCapabilitiesAsync(
        int width,
        int height,
        string? fsrLoaderPath,
        string? xessLibraryPath,
        CancellationToken cancellationToken = default);

    ViewAdapterMemoryInfo QueryLocalVideoMemory(ViewRendererDeviceInfo device);
    ulong? QueryLocalVideoMemoryBudget(long adapterLuid, bool isWarp);
    bool TryClassifyMemoryBudgetException(Exception? error, out ViewMemoryBudgetFailure? failure);
}
