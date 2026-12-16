// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using Yukiori.Core;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using static Mda.App.EditorLocalization;

namespace Mda.App;

/// <summary>A snapshot from the active viewport owner, never from a short-lived capability probe.</summary>
public sealed record EditorPreviewRuntimeInfo(string? AdapterName, bool IsWarp, int Width, int Height,
    EditorViewportPresentationStatistics? Statistics = null, ulong? LocalVideoMemoryBudgetBytes = null)
{
    public string DeviceSummary => string.IsNullOrWhiteSpace(AdapterName)
        ? Text("视口尚未启动，设备信息将在首次呈现后显示。")
        : Format("{0} · {1}", AdapterName, IsWarp ? Text("D3D12 软件渲染（WARP）") : Text("D3D12 硬件渲染"));
    public string ResolutionSummary
    {
        get
        {
            int width = Statistics?.Width ?? Width, height = Statistics?.Height ?? Height;
            if (Statistics?.Frame?.TemporalUpscaling is { } temporal)
                return Format("显示 {0} × {1} · 内部渲染 {2} × {3}", width, height, temporal.RenderWidth, temporal.RenderHeight);
            if (Statistics?.Frame is { UpscalingInputWidth: > 0, UpscalingInputHeight: > 0 } frame)
                return Format("显示 {0} × {1} · 内部渲染 {2} × {3}", width, height, frame.UpscalingInputWidth, frame.UpscalingInputHeight);
            return Format("视口 {0} × {1} 像素", width, height);
        }
    }
    public string PerformanceSummary => Statistics?.Timing is { } timing
        ? Format("最近呈现：CPU 提交 {0:0.0} ms · 呈现等待 {1:0.0} ms · 合计 {2:0.0} ms",
            timing.RecordAndSubmitMilliseconds, timing.PresentWaitMilliseconds, timing.TotalMilliseconds)
        : Text("尚无已呈现帧的耗时记录。");
    public string PerformanceHint => Text("这里记录 CPU 提交与等待时间，不是 GPU 耗时或显卡占用率。静止画面按需刷新。");
    public string SamplingSummary => Statistics is { } statistics
        ? EditorPreviewFeedback.SamplingSummary(statistics) : "";
}

public enum EditorCapabilityAvailability { Unknown, Available, Unavailable }

/// <summary>Observed SDK/device results supplied by the renderer owner, never inferred from an adapter name.</summary>
public sealed record EditorPreviewCapabilities(
    ViewRayGiCapabilitiesSnapshot? Gi = null,
    bool SpatialUpscalingAvailable = false,
    ViewFsrRuntimeStatus? FsrStatus = null,
    ViewTemporalUpscalerProbeResult? XeSs = null,
    ViewTemporalUpscalerProbeResult? Dlss = null)
{
    public bool FsrAvailable => FsrStatus is ViewFsrRuntimeStatus.ContextCreated or ViewFsrRuntimeStatus.Executed;
    public bool XeSsAvailable => XeSs is { Available: true };
    public bool DlssAvailable => Dlss is { Available: true };
    public EditorCapabilityAvailability PathTracingSoftwareAvailability
        => DeviceUnavailableReason is not null ? EditorCapabilityAvailability.Unavailable
            : Gi is { } gi ? (gi.SoftwareAvailable ? EditorCapabilityAvailability.Available : EditorCapabilityAvailability.Unavailable)
            : GiUnavailableReason is not null ? EditorCapabilityAvailability.Unavailable : EditorCapabilityAvailability.Unknown;
    public string? AdapterName { get; init; }
    internal long? AdapterLuid { get; init; }
    internal bool IsWarp { get; init; }
    public ulong? LocalVideoMemoryBudgetBytes { get; init; }
    public int QueryWidth { get; init; }
    public int QueryHeight { get; init; }
    public string? DeviceUnavailableReason { get; init; }
    public string? GiUnavailableReason { get; init; }
    public string? FsrUnavailableReason { get; init; }
    public string? XeSsUnavailableReason { get; init; }
    public string? DlssUnavailableReason { get; init; }
    /// <summary>Source templates, translated by the UI when read; native diagnostics remain in their query records.</summary>
    public IReadOnlyList<string> Reasons => new[] { DeviceUnavailableReason, GiUnavailableReason, FsrUnavailableReason, XeSsUnavailableReason, DlssUnavailableReason }
        .Where(reason => !string.IsNullOrWhiteSpace(reason)).Select(reason => reason!).ToArray();
    public string UnavailableReason => string.Join(Environment.NewLine, Reasons);

    private readonly record struct CapabilityCacheKey(
        string FsrPath,
        string XessPath,
        string DlssBridge,
        string DlssSdkDirectory,
        string AdapterName);

    private static readonly ConcurrentDictionary<CapabilityCacheKey, EditorPreviewCapabilities> CapabilityCache = new();

    private static string NormalizeKeyPart(string? value)
        => string.IsNullOrWhiteSpace(value) ? "" : value.Trim().ToUpperInvariant();

    private static CapabilityCacheKey MakeCacheKey(EditorOptionalRuntimePaths paths, string? adapterName) => new(
        NormalizeKeyPart(paths.FsrLoaderPath),
        NormalizeKeyPart(paths.XessLibraryPath),
        NormalizeKeyPart(paths.DlssBridgePath),
        NormalizeKeyPart(paths.DlssSdkDirectory),
        NormalizeKeyPart(adapterName));

    /// <summary>Returns cached hardware/component capability probe results for the current runtime paths and adapter.</summary>
    public static bool TryGetCached(EditorOptionalRuntimePaths paths, string? adapterName, out EditorPreviewCapabilities? cached)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return CapabilityCache.TryGetValue(MakeCacheKey(paths, adapterName), out cached);
    }

    internal static void ClearCapabilityCache() => CapabilityCache.Clear();

    internal static void CacheObserved(EditorOptionalRuntimePaths paths, string? adapterName, EditorPreviewCapabilities result)
    {
        if (result.PathTracingSoftwareAvailability == EditorCapabilityAvailability.Unknown &&
            !result.SpatialUpscalingAvailable && result.FsrStatus is null && result.XeSs is null && result.Dlss is null)
            return;

        CapabilityCache[MakeCacheKey(paths, adapterName)] = result;
        if (!string.IsNullOrWhiteSpace(result.AdapterName))
            CapabilityCache[MakeCacheKey(paths, result.AdapterName)] = result;
    }

    /// <summary>Reuses session-cached capabilities unless <paramref name="forceRefresh"/> is requested.</summary>
    public static EditorPreviewCapabilities QueryInstalledCached(int displayWidth, int displayHeight, string? adapterName,
        bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        var paths = EditorOptionalRuntimePaths.Resolve();
        if (!forceRefresh && TryGetCached(paths, adapterName, out var cached) && cached is not null)
        {
            if (cached.AdapterLuid is { } cachedLuid && cachedLuid != 0)
                cached = cached with { LocalVideoMemoryBudgetBytes = QueryLocalVideoMemoryBudget(cachedLuid, cached.IsWarp) };
            return cached;
        }

        var result = QueryInstalled(displayWidth, displayHeight, paths, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        CacheObserved(paths, adapterName, result);
        return result;
    }

    /// <summary>Blocking native probes; run on a worker. No application frame or project is created.</summary>
    public static EditorPreviewCapabilities QueryInstalled(CancellationToken cancellationToken = default)
        => QueryInstalled(1280, 720, cancellationToken);

    /// <summary>SDK quality initialization uses the requested display size, matching its actual device API.</summary>
    public static EditorPreviewCapabilities QueryInstalled(int displayWidth, int displayHeight, CancellationToken cancellationToken = default)
        => QueryInstalled(displayWidth, displayHeight, EditorOptionalRuntimePaths.Resolve(), cancellationToken);

    /// <summary>Uses the same installed component snapshot that the owner supplies to preview and export.</summary>
    public static EditorPreviewCapabilities QueryInstalled(int displayWidth, int displayHeight, EditorOptionalRuntimePaths paths,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (displayWidth is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(displayWidth));
        if (displayHeight is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(displayHeight));
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = D3D12ViewDeviceCapabilitiesService.Instance
            .ProbePreviewCapabilitiesAsync(
                displayWidth,
                displayHeight,
                paths.FsrLoaderPath,
                paths.XessLibraryPath,
                paths.DlssBridgePath,
                paths.DlssSdkDirectory,
                cancellationToken)
            .GetAwaiter()
            .GetResult();
        return new EditorPreviewCapabilities(
            Gi: snapshot.Gi,
            SpatialUpscalingAvailable: snapshot.DeviceUnavailableReason is null,
            FsrStatus: snapshot.FsrStatus,
            XeSs: snapshot.XeSs,
            Dlss: snapshot.Dlss)
        {
            QueryWidth = displayWidth,
            QueryHeight = displayHeight,
            AdapterName = string.IsNullOrWhiteSpace(snapshot.AdapterName) ? null : snapshot.AdapterName,
            AdapterLuid = snapshot.AdapterLuid,
            IsWarp = snapshot.IsWarp,
            LocalVideoMemoryBudgetBytes = snapshot.LocalVideoMemoryBudgetBytes,
            DeviceUnavailableReason = snapshot.DeviceUnavailableReason,
            GiUnavailableReason = snapshot.GiUnavailableReason,
            FsrUnavailableReason = snapshot.FsrUnavailableReason,
            XeSsUnavailableReason = snapshot.XeSsUnavailableReason,
            DlssUnavailableReason = snapshot.DlssUnavailableReason
        };
    }

    internal static ulong? QueryLocalVideoMemoryBudget(long adapterLuid, bool isWarp)
        => D3D12ViewDeviceCapabilitiesService.Instance.QueryLocalVideoMemoryBudget(adapterLuid, isWarp);
}
