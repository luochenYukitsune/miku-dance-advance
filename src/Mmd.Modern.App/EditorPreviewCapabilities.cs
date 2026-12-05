using System.Collections.Concurrent;
using Mmd.Modern.Core;
using Mmd.Modern.Rendering.D3D12;
using Mmd.Modern.ViewOutput;
using Vortice.DXGI;
using static Mmd.Modern.App.EditorLocalization;

namespace Mmd.Modern.App;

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

/// <summary>Observed SDK/device results supplied by the renderer owner, never inferred from an adapter name.</summary>
public sealed record EditorPreviewCapabilities(
    D3D12RayGiCapabilities? Gi = null,
    bool SpatialUpscalingAvailable = false,
    D3D12FsrRuntimeProbeResult? Fsr = null,
    IReadOnlyList<D3D12XeSsDeviceQuery>? XeSsQueries = null,
    IReadOnlyList<D3D12DlssDeviceQuery>? DlssQueries = null)
{
    public bool FsrAvailable => Fsr?.Status is D3D12FsrRuntimeStatus.ContextCreated or D3D12FsrRuntimeStatus.Executed;
    public bool XeSsAvailable => XeSsQueries?.Any(query => query.Initialized && query.Failure is null) == true;
    public bool DlssAvailable => DlssQueries?.Any(query => query.Available && query.Initialized && query.Failure is null) == true;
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
        if (result.DeviceUnavailableReason is null)
        {
            if (!string.IsNullOrWhiteSpace(adapterName) || string.IsNullOrWhiteSpace(result.AdapterName))
                CapabilityCache[MakeCacheKey(paths, adapterName)] = result;
            else
                CapabilityCache[MakeCacheKey(paths, "")] = result;

            if (!string.IsNullOrWhiteSpace(result.AdapterName))
                CapabilityCache[MakeCacheKey(paths, result.AdapterName)] = result;
        }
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
        var result = new EditorPreviewCapabilities() { QueryWidth = displayWidth, QueryHeight = displayHeight };
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            return result with { DeviceUnavailableReason = "设备检查需要 Windows 64 位 D3D12 运行环境。" };

        string? fsrPath = paths.FsrLoaderPath;
        string? xessPath = paths.XessLibraryPath;
        string? dlssBridge = paths.DlssBridgePath;
        string? dlssDirectory = paths.DlssSdkDirectory;
        bool dlssComponentsPresent = dlssBridge is not null && dlssDirectory is not null;
        result = result with
        {
            FsrUnavailableReason = fsrPath is null ? "FSR：未配置完整的可选运行时组件。" : null,
            XeSsUnavailableReason = xessPath is null ? "XeSS：未配置可选运行时组件。" : null,
            DlssUnavailableReason = dlssComponentsPresent ? null : "DLSS：未配置完整的可选桥接与运行时组件。"
        };

        try
        {
            using var renderer = new D3D12FrameRenderer();
            result = result with
            {
                AdapterName = renderer.AdapterName,
                AdapterLuid = renderer.AdapterLuid,
                IsWarp = renderer.IsWarp,
                SpatialUpscalingAvailable = true,
                LocalVideoMemoryBudgetBytes = QueryLocalVideoMemoryBudget(renderer.AdapterLuid, renderer.IsWarp)
            };
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var gi = renderer.QueryRayGiCapabilities();
                result = result with { Gi = gi, GiUnavailableReason = !gi.CompilerAvailable
                    ? "GI：未找到所需的 DXC 着色器组件。"
                    : !gi.SoftwareAvailable ? "GI：当前设备未通过软件光照检查。"
                    : !gi.HardwareAvailable ? "硬件 GI：当前设备未通过 DXR 检查，可使用软件 GI。" : null };
            }
            catch (Exception error) when (RecoverableProbeError(error))
            { result = result with { GiUnavailableReason = "GI：设备查询未完成，当前未开放。" }; }
            cancellationToken.ThrowIfCancellationRequested();

            if (xessPath is not null)
            {
                var queries = new List<D3D12XeSsDeviceQuery>();
                foreach (var quality in Enum.GetValues<D3D12XeSsQuality>())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var query = renderer.QueryXeSsCapabilities(displayWidth, displayHeight, new()
                        {
                            Mode = D3D12TemporalUpscalingMode.XeSs, LoaderPath = xessPath, XeSsQuality = quality
                        });
                        queries.Add(query);
                        if (query.CreateCode is { } createCode && createCode != 0)
                            break;
                    }
                    catch (Exception error) when (RecoverableProbeError(error))
                    { queries.Add(new(renderer.AdapterName, quality) { Failure = error.Message }); }
                }
                result = result with { XeSsQueries = queries.AsReadOnly(), XeSsUnavailableReason =
                    queries.Any(query => query.Initialized && query.Failure is null) ? null
                    : "XeSS：安装的组件未通过当前设备与画质检查。" };
            }
            cancellationToken.ThrowIfCancellationRequested();

            if (dlssComponentsPresent)
            {
                var queries = new List<D3D12DlssDeviceQuery>();
                foreach (var quality in Enum.GetValues<D3D12DlssQuality>())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var query = renderer.QueryDlssCapabilities(displayWidth, displayHeight, new()
                        {
                            Mode = D3D12TemporalUpscalingMode.Dlss, LoaderPath = dlssBridge,
                            DlssSdkDirectory = dlssDirectory, DlssQuality = quality
                        });
                        queries.Add(query);
                        if (!query.Available || query.NeedsUpdatedDriver)
                            break;
                    }
                    catch (Exception error) when (RecoverableProbeError(error))
                    { queries.Add(new(renderer.AdapterName, quality) { Failure = error.Message }); }
                }
                result = result with { DlssQueries = queries.AsReadOnly(), DlssUnavailableReason =
                    queries.Any(query => query.Available && query.Initialized && query.Failure is null) ? null
                    : queries.Any(query => query.NeedsUpdatedDriver) ? "DLSS：当前驱动需要更新。"
                    : "DLSS：安装的组件未通过当前设备与画质检查。" };
            }
        }
        catch (Exception error) when (RecoverableProbeError(error))
        { result = result with { DeviceUnavailableReason = "D3D12 设备检查未完成，可重试或检查显卡驱动。" }; }
        cancellationToken.ThrowIfCancellationRequested();

        if (fsrPath is not null)
        {
            try
            {
                var fsr = D3D12FsrRuntimeProbe.ProbeCurrentDevice(fsrPath, createContexts: true);
                result = result with { Fsr = fsr, FsrUnavailableReason = fsr.Status switch
                {
                    D3D12FsrRuntimeStatus.ContextCreated or D3D12FsrRuntimeStatus.Executed => null,
                    D3D12FsrRuntimeStatus.NotInstalled => "FSR：可选运行时组件不完整。",
                    D3D12FsrRuntimeStatus.NotSupported => "FSR：安装的组件未通过当前设备检查。",
                    D3D12FsrRuntimeStatus.LoadFailed => "FSR：可选运行时组件加载失败。",
                    _ => "FSR：运行时查询或上下文初始化未通过。"
                } };
            }
            catch (Exception error) when (RecoverableProbeError(error))
            { result = result with { FsrUnavailableReason = "FSR：设备查询未完成，当前未开放。" }; }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    internal static ulong? QueryLocalVideoMemoryBudget(long adapterLuid, bool isWarp)
    {
        if (!OperatingSystem.IsWindows() || isWarp) return null;
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory4>();
            using var adapter = factory.EnumAdapterByLuid<IDXGIAdapter3>(Vortice.Luid.FromInt64(adapterLuid));
            var memory = adapter.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local);
            return memory.Budget > 0 ? memory.Budget : null;
        }
        catch (Exception error) when (RecoverableProbeError(error))
        {
            return null;
        }
    }

    private static bool RecoverableProbeError(Exception error) => error is not (OperationCanceledException or OutOfMemoryException);
}
