// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Vortice.DXGI;

namespace Yukiori.ViewOutput.D3D12;

/// <summary>GPU-neutral capture renderer interface implemented by D3D12ViewRenderer without exposing Rendering.D3D12 types.</summary>
public interface IViewPluginCaptureRenderer :
    IViewRenderer,
    IViewRenderingStylePreflight,
    IViewSceneInputRequests,
    IViewSceneInputPreflight,
    IViewRendererDeviceInfoProvider
{
    ValueTask UpdateStyleGlobalParametersAsync(
        IReadOnlyDictionary<string, StyleMaterialBindingData>? styleGlobalParameters,
        CancellationToken cancellationToken = default);

    ValueTask UpdatePostProcessStackAsync(
        IEnumerable<PostProcessEntrySnapshot>? postProcessStack,
        D3D12ViewPostProcessCatalog? postProcessCatalog,
        CancellationToken cancellationToken = default);

    ValueTask UpdateSkyEnvironmentAsync(
        SkyEnvironmentStateSnapshot? skyEnvironment,
        D3D12ViewSkyCatalog? skyCatalog,
        CancellationToken cancellationToken = default);
}

/// <summary>GPU-neutral realtime swapchain renderer interface implemented by D3D12 adapters without exposing Rendering.D3D12 types.</summary>
public interface IViewPluginRealtimeRenderer :
    IViewRealtimeViewportRenderer,
    IViewRenderingStylePreflight,
    IViewSceneInputRequests,
    IViewSceneInputPreflight
{
    ValueTask UpdateStyleGlobalParametersAsync(
        IReadOnlyDictionary<string, StyleMaterialBindingData>? styleGlobalParameters,
        CancellationToken cancellationToken = default);

    ValueTask UpdatePostProcessStackAsync(
        IEnumerable<PostProcessEntrySnapshot>? postProcessStack,
        D3D12ViewPostProcessCatalog? postProcessCatalog,
        CancellationToken cancellationToken = default);

    ValueTask UpdateSkyEnvironmentAsync(
        SkyEnvironmentStateSnapshot? skyEnvironment,
        D3D12ViewSkyCatalog? skyCatalog,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Neutral host facade over D3D12 ViewOutput renderers, shader warmup, and plugin adapters.
/// Every public signature uses only Core, Application, Plugins.Contracts, ViewOutput, and ViewOutput.D3D12 types
/// so application hosts can drop direct Rendering.D3D12 and Vortice.DXGI references.
/// </summary>
public static class D3D12ViewRendererHost
{
    public static IViewPluginCaptureRenderer CreateCaptureRenderer(
        ViewRenderRequest request,
        string? fsrLoaderPath = null,
        string? xessLibraryPath = null,
        string? dlssBridgePath = null,
        string? dlssSdkDirectory = null,
        D3D12ViewStyleCatalog? styleCatalog = null,
        IEnumerable<D3D12ViewCharacterMaterial>? characterMaterials = null,
        IEnumerable<D3D12ViewPluginMaterialBinding>? pluginBindings = null,
        IEnumerable<D3D12ViewOutlineWidthBinding>? outlineWidths = null,
        IReadOnlyDictionary<string, StyleMaterialBindingData>? styleGlobalParameters = null,
        IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, int>>? boneIndicesByObject = null,
        bool enableStylizedPolish = false,
        D3D12ViewPostProcessCatalog? postProcessCatalog = null,
        IEnumerable<PostProcessEntrySnapshot>? postProcessStack = null,
        D3D12ViewSkyCatalog? skyCatalog = null,
        SkyEnvironmentStateSnapshot? skyEnvironment = null,
        IEnumerable<ViewMaterialEmissionOverride>? materialEmissions = null)
    {
        var catalog = styleCatalog ?? D3D12ViewStyleCatalog.Empty;
        var native = new D3D12ViewRenderer(
            request,
            fsrLoaderPath,
            xessLibraryPath,
            dlssBridgePath,
            dlssSdkDirectory,
            catalog.ToD3D12PresetCatalog(),
            characterMaterials,
            pluginBindings,
            outlineWidths,
            catalog,
            styleGlobalParameters,
            boneIndicesByObject,
            enableStylizedPolish,
            postProcessCatalog,
            postProcessStack,
            skyCatalog,
            skyEnvironment,
            materialEmissions);
        return new CaptureWrapper(native);
    }

    public static IViewPluginRealtimeRenderer CreateRealtimeRenderer(
        nint windowHandle,
        ViewRenderRequest request,
        string? fsrLoaderPath = null,
        string? xessLibraryPath = null,
        string? dlssBridgePath = null,
        string? dlssSdkDirectory = null,
        D3D12ViewStyleCatalog? styleCatalog = null,
        IEnumerable<D3D12ViewCharacterMaterial>? characterMaterials = null,
        IEnumerable<D3D12ViewPluginMaterialBinding>? pluginBindings = null,
        IEnumerable<D3D12ViewOutlineWidthBinding>? outlineWidths = null,
        IReadOnlyDictionary<string, StyleMaterialBindingData>? styleGlobalParameters = null,
        IReadOnlyDictionary<Guid, IReadOnlyDictionary<string, int>>? boneIndicesByObject = null,
        bool enableStylizedPolish = false,
        D3D12ViewPostProcessCatalog? postProcessCatalog = null,
        IEnumerable<PostProcessEntrySnapshot>? postProcessStack = null,
        D3D12ViewSkyCatalog? skyCatalog = null,
        SkyEnvironmentStateSnapshot? skyEnvironment = null,
        IEnumerable<ViewMaterialEmissionOverride>? materialEmissions = null)
    {
        var catalog = styleCatalog ?? D3D12ViewStyleCatalog.Empty;
        var native = new D3D12RealtimeViewRenderer(
            windowHandle,
            request,
            fsrLoaderPath,
            xessLibraryPath,
            dlssBridgePath,
            dlssSdkDirectory,
            catalog.ToD3D12PresetCatalog(),
            characterMaterials,
            pluginBindings,
            outlineWidths,
            catalog,
            styleGlobalParameters,
            boneIndicesByObject,
            enableStylizedPolish,
            postProcessCatalog,
            postProcessStack,
            skyCatalog,
            skyEnvironment,
            materialEmissions);
        return new RealtimeWrapper(native);
    }

    public static Task PrewarmProjectAsync(
        ViewQualityOptions quality,
        D3D12ViewStyleCatalog? styleCatalog = null,
        IEnumerable<D3D12ViewCharacterMaterial>? characterMaterials = null,
        IEnumerable<D3D12ViewPluginMaterialBinding>? pluginBindings = null,
        bool hasNativeLights = false,
        bool hasTextureMorph = false,
        bool hasSubTexture = false,
        bool hasCharacterToon = false,
        bool hasCharacterDirectPalette = false,
        bool hasOutline = true,
        bool hasCharacterOutline = false,
        bool hasDynamicVertices = true,
        bool straightAlpha = false,
        bool hasLightGizmos = false,
        OriginalFrameOptions? sceneOptions = null,
        bool enableStylizedPolish = false,
        int delayMilliseconds = 0,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(quality);
        var catalog = styleCatalog ?? D3D12ViewStyleCatalog.Empty;
        var spec = D3D12ViewShaderPrewarm.BuildFromViewRequest(
            quality,
            styleCatalog: catalog,
            characterMaterials: characterMaterials,
            pluginBindings: pluginBindings,
            stylePresets: catalog.ToD3D12PresetCatalog(),
            hasNativeLights: hasNativeLights,
            hasTextureMorph: hasTextureMorph,
            hasSubTexture: hasSubTexture,
            hasCharacterToon: hasCharacterToon,
            hasCharacterDirectPalette: hasCharacterDirectPalette,
            hasOutline: hasOutline,
            hasCharacterOutline: hasCharacterOutline,
            hasDynamicVertices: hasDynamicVertices,
            straightAlpha: straightAlpha,
            hasLightGizmos: hasLightGizmos,
            sceneOptions: sceneOptions,
            enableStylizedPolish: enableStylizedPolish);
        return D3D12ShaderPrewarmer.PrewarmAsync(spec, delayMilliseconds, cancellationToken);
    }

    public static StyleMaterialRole ToContractRole(ViewCharacterMaterialRole role) => role switch
    {
        ViewCharacterMaterialRole.Face => StyleMaterialRole.Face,
        ViewCharacterMaterialRole.Hair => StyleMaterialRole.Hair,
        ViewCharacterMaterialRole.Eye => StyleMaterialRole.Eye,
        _ => StyleMaterialRole.Body,
    };

    public static ViewCharacterMaterialRole ToViewRole(StyleMaterialRole role) => role switch
    {
        StyleMaterialRole.Face => ViewCharacterMaterialRole.Face,
        StyleMaterialRole.Hair => ViewCharacterMaterialRole.Hair,
        StyleMaterialRole.Eye => ViewCharacterMaterialRole.Eye,
        _ => ViewCharacterMaterialRole.Body,
    };

    public static StyleMaterialTreatmentParameters ToContractTreatment(ViewPmxMaterialTreatment treatment)
    {
        ArgumentNullException.ThrowIfNull(treatment);
        return new(
            treatment.Saturation,
            treatment.TransitionWidthScale,
            treatment.ValueContrast,
            treatment.ShadeGamma,
            treatment.HairHighlightStrength,
            treatment.HairHighlightWidth);
    }

    public static ViewPmxMaterialTreatment ToViewTreatment(StyleMaterialTreatmentParameters treatment)
    {
        ArgumentNullException.ThrowIfNull(treatment);
        return new(
            treatment.Saturation,
            treatment.TransitionWidthScale,
            treatment.ValueContrast,
            treatment.ShadeGamma,
            treatment.HairHighlightStrength,
            treatment.HairHighlightWidth);
    }

    public static StyleMaterialBindingData DetachBindingData(StyleMaterialBindingData binding)
        => D3D12StylePluginAdapter.DetachBindingData(binding);

    public static IReadOnlyList<SceneRenderingStyleBinding> NormalizeRenderingStyles(
        IReadOnlyList<SceneRenderingStyleBinding> bindings,
        D3D12ViewStyleCatalog styleCatalog)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(styleCatalog);
        if (bindings.Count == 0)
            return bindings;
        var presets = styleCatalog.ToD3D12PresetCatalog();
        SceneRenderingStyleBinding[]? updated = null;
        for (int i = 0; i < bindings.Count; i++)
        {
            var binding = bindings[i];
            if (string.Equals(binding.Preset.StableId, ViewStyleConstants.DefaultStyleId, StringComparison.Ordinal))
                continue;
            if (!presets.Find(binding.Preset.StableId).IsAvailable)
            {
                updated ??= bindings.ToArray();
                updated[i] = binding with { Preset = RenderingPresetReference.BuiltIn(RenderingStyleId.Mmd) };
            }
        }
        return updated is null ? bindings : Array.AsReadOnly(updated);
    }

    private sealed class CaptureWrapper(D3D12ViewRenderer native) : IViewPluginCaptureRenderer
    {
        public ViewRendererCapabilities Capabilities => native.Capabilities;
        public ViewRendererDeviceInfo DeviceInfo => native.DeviceInfo;
        public IReadOnlyList<SceneObjectRenderRequest> SceneInputRequests => native.SceneInputRequests;
        public ValueTask<FrameBufferLease> CaptureAsync(OfflineFrame frame, CancellationToken cancellationToken = default)
            => native.CaptureAsync(frame, cancellationToken);
        public void ValidateRenderingStyles(OriginalFrameScene scene, IReadOnlyList<SceneRenderingStyleBinding> bindings)
            => native.ValidateRenderingStyles(scene, bindings);
        public void ValidateSceneInputs(PreviewFrame frame) => native.ValidateSceneInputs(frame);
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
    }

    private sealed class RealtimeWrapper(D3D12RealtimeViewRenderer native) : IViewPluginRealtimeRenderer
    {
        public string AdapterName => native.AdapterName;
        public long AdapterLuid => native.AdapterLuid;
        public bool IsWarp => native.IsWarp;
        public ViewPresentationStatistics PresentationStatistics => native.PresentationStatistics;
        public IReadOnlyList<SceneObjectRenderRequest> SceneInputRequests => native.SceneInputRequests;
        public ViewRendererCapabilities Capabilities => native.Capabilities;
        public ValueTask WaitForNextFrameAsync(CancellationToken cancellationToken = default)
            => native.WaitForNextFrameAsync(cancellationToken);
        public ValueTask PresentAsync(PreviewFrame frame, CancellationToken cancellationToken = default)
            => native.PresentAsync(frame, cancellationToken);
        public ValueTask PresentRecordedAheadAsync(PreviewFrame frame, CancellationToken cancellationToken = default)
            => ((IViewRealtimeViewportRenderer)native).PresentRecordedAheadAsync(frame, cancellationToken);
        public ValueTask ResizeAsync(int width, int height, CancellationToken cancellationToken = default)
            => native.ResizeAsync(width, height, cancellationToken);
        public ValueTask UpdateQualityAsync(ViewQualityOptions quality, CancellationToken cancellationToken = default)
            => native.UpdateQualityAsync(quality, cancellationToken);
        public void ValidateRenderingStyles(OriginalFrameScene scene, IReadOnlyList<SceneRenderingStyleBinding> bindings)
            => native.ValidateRenderingStyles(scene, bindings);
        public void ValidateSceneInputs(PreviewFrame frame) => native.ValidateSceneInputs(frame);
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
    }
}

/// <summary>D3D12/DXGI implementation of <see cref="IViewDeviceCapabilitiesService"/> keeping Vortice.DXGI
/// and Yukiori.Rendering.D3D12 encapsulated inside ViewOutput.D3D12.</summary>
public sealed class D3D12ViewDeviceCapabilitiesService : IViewDeviceCapabilitiesService
{
    public static D3D12ViewDeviceCapabilitiesService Instance { get; } = new();

    public ViewRayGiCapabilitiesSnapshot QueryOutputRayGiCapabilities()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            return new(false, 0, false, false, false, null, "设备检查需要 Windows 64 位 D3D12 运行环境。");
        }
        try
        {
            using var renderer = new D3D12FrameRenderer();
            var gi = renderer.QueryRayGiCapabilities();
            return new(
                gi.Compute,
                gi.ShaderModel,
                gi.CompilerAvailable,
                gi.SoftwareAvailable,
                gi.HardwareAvailable,
                null,
                gi.UnavailableReason);
        }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
        {
            return new(false, 0, false, false, false, null, "D3D12 设备检查未完成，可重试或检查显卡驱动。");
        }
    }

    public Task<ViewPreviewCapabilitiesSnapshot> ProbePreviewCapabilitiesAsync(
        int width,
        int height,
        string? fsrLoaderPath,
        string? xessLibraryPath,
        string? dlssBridgePath,
        string? dlssSdkDirectory,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(ProbeSync(width, height, fsrLoaderPath, xessLibraryPath, dlssBridgePath, dlssSdkDirectory, cancellationToken));
    }

    private ViewPreviewCapabilitiesSnapshot ProbeSync(
        int displayWidth,
        int displayHeight,
        string? fsrPath,
        string? xessPath,
        string? dlssBridge,
        string? dlssDirectory,
        CancellationToken cancellationToken)
    {
        string adapterName = "";
        bool isWarp = false;
        long? adapterLuid = null;
        ulong? vramBudget = null;
        ViewRayGiCapabilitiesSnapshot? giSnap = null;
        ViewFsrRuntimeStatus? fsrStatus = null;
        bool fsrAvailable = false;
        var xessResult = new ViewTemporalUpscalerProbeResult(false, []);
        var dlssResult = new ViewTemporalUpscalerProbeResult(false, []);
        string? deviceReason = null;
        string? giReason = null;
        string? fsrReason = fsrPath is null ? "FSR：未配置完整的可选运行时组件。" : null;
        string? xessReason = xessPath is null ? "XeSS：未配置可选运行时组件。" : null;
        bool dlssComponentsPresent = dlssBridge is not null && dlssDirectory is not null;
        string? dlssReason = dlssComponentsPresent ? null : "DLSS：未配置完整的可选桥接与运行时组件。";

        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            return new(
                adapterName, isWarp, adapterLuid, vramBudget, giSnap, fsrStatus, fsrAvailable,
                xessResult, dlssResult,
                DeviceUnavailableReason: "设备检查需要 Windows 64 位 D3D12 运行环境。",
                GiUnavailableReason: giReason, FsrUnavailableReason: fsrReason,
                XeSsUnavailableReason: xessReason, DlssUnavailableReason: dlssReason);
        }

        try
        {
            using var renderer = new D3D12FrameRenderer();
            adapterName = renderer.AdapterName;
            adapterLuid = renderer.AdapterLuid;
            isWarp = renderer.IsWarp;
            vramBudget = QueryLocalVideoMemoryBudget(renderer.AdapterLuid, renderer.IsWarp);
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var gi = renderer.QueryRayGiCapabilities();
                giSnap = new(gi.Compute, gi.ShaderModel, gi.CompilerAvailable, gi.SoftwareAvailable, gi.HardwareAvailable, null, gi.UnavailableReason);
                giReason = !gi.CompilerAvailable
                    ? "GI：未找到所需的 DXC 着色器组件。"
                    : !gi.SoftwareAvailable ? "GI：当前设备未通过软件光照检查。"
                    : !gi.HardwareAvailable ? "硬件 GI：当前设备未通过 DXR 检查，可使用软件 GI。" : null;
            }
            catch (Exception error) when (RecoverableProbeError(error))
            {
                giReason = "GI：设备查询未完成，当前未开放。";
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (xessPath is not null)
            {
                var supported = new List<int>();
                foreach (var quality in Enum.GetValues<D3D12XeSsQuality>())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var query = renderer.QueryXeSsCapabilities(displayWidth, displayHeight, new()
                        {
                            Mode = D3D12TemporalUpscalingMode.XeSs,
                            LoaderPath = xessPath,
                            XeSsQuality = quality,
                        });
                        if (query.Initialized && query.Failure is null)
                        {
                            supported.Add(quality == D3D12XeSsQuality.AntiAliasing
                                ? (int)ViewXeSsQuality.NativeAa
                                : (int)quality - 100);
                        }
                        if (query.CreateCode is { } createCode && createCode != 0)
                            break;
                    }
                    catch (Exception error) when (RecoverableProbeError(error))
                    {
                        // Ignore per-quality failures and continue/finish cleanly.
                    }
                }
                bool xessAvail = supported.Count > 0;
                xessReason = xessAvail ? null : "XeSS：安装的组件未通过当前设备与画质检查。";
                xessResult = new(xessAvail, Array.AsReadOnly(supported.Distinct().ToArray()), xessReason);
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (dlssComponentsPresent)
            {
                var supported = new List<int>();
                bool needsDriver = false;
                foreach (var quality in Enum.GetValues<D3D12DlssQuality>())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var query = renderer.QueryDlssCapabilities(displayWidth, displayHeight, new()
                        {
                            Mode = D3D12TemporalUpscalingMode.Dlss,
                            LoaderPath = dlssBridge,
                            DlssSdkDirectory = dlssDirectory,
                            DlssQuality = quality,
                        });
                        if (query.NeedsUpdatedDriver)
                            needsDriver = true;
                        if (query.Available && query.Initialized && query.Failure is null)
                            supported.Add((int)quality);
                        if (!query.Available || query.NeedsUpdatedDriver)
                            break;
                    }
                    catch (Exception error) when (RecoverableProbeError(error))
                    {
                        // Ignore per-quality failures.
                    }
                }
                bool dlssAvail = supported.Count > 0;
                dlssReason = dlssAvail
                    ? null
                    : needsDriver ? "DLSS：当前驱动需要更新。" : "DLSS：安装的组件未通过当前设备与画质检查。";
                dlssResult = new(dlssAvail, Array.AsReadOnly(supported.Distinct().ToArray()), dlssReason, needsDriver);
            }
        }
        catch (Exception error) when (RecoverableProbeError(error))
        {
            deviceReason = "D3D12 设备检查未完成，可重试或检查显卡驱动。";
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (fsrPath is not null)
        {
            try
            {
                var fsr = D3D12FsrRuntimeProbe.ProbeCurrentDevice(fsrPath, createContexts: true);
                fsrStatus = MapFsrRuntimeStatus(fsr.Status);
                fsrAvailable = fsr.Status is D3D12FsrRuntimeStatus.ContextCreated or D3D12FsrRuntimeStatus.Executed;
                fsrReason = fsr.Status switch
                {
                    D3D12FsrRuntimeStatus.ContextCreated or D3D12FsrRuntimeStatus.Executed => null,
                    D3D12FsrRuntimeStatus.NotInstalled => "FSR：可选运行时组件不完整。",
                    D3D12FsrRuntimeStatus.NotSupported => "FSR：安装的组件未通过当前设备检查。",
                    D3D12FsrRuntimeStatus.LoadFailed => "FSR：可选运行时组件加载失败。",
                    _ => "FSR：运行时查询或上下文初始化未通过。",
                };
            }
            catch (Exception error) when (RecoverableProbeError(error))
            {
                fsrReason = "FSR：设备查询未完成，当前未开放。";
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new(
            adapterName,
            isWarp,
            adapterLuid,
            vramBudget,
            giSnap,
            fsrStatus,
            fsrAvailable,
            xessResult,
            dlssResult,
            DeviceUnavailableReason: deviceReason,
            GiUnavailableReason: giReason,
            FsrUnavailableReason: fsrReason,
            XeSsUnavailableReason: xessReason,
            DlssUnavailableReason: dlssReason);
    }

    public ViewAdapterMemoryInfo QueryLocalVideoMemory(ViewRendererDeviceInfo device)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (!OperatingSystem.IsWindows() || device.IsSoftware)
            return new(device.AdapterLuid, device.AdapterName, device.IsSoftware, null, null, "Local GPU memory is unavailable for this renderer.");
        try
        {
            using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory4>();
            using var adapter = factory.EnumAdapterByLuid<IDXGIAdapter3>(Vortice.Luid.FromInt64(device.AdapterLuid));
            var memory = adapter.QueryVideoMemoryInfo(0, MemorySegmentGroup.Local);
            if (memory.Budget == 0)
                return new(device.AdapterLuid, device.AdapterName, device.IsSoftware, null, null, "The selected adapter did not report a local-memory budget.");
            return new(device.AdapterLuid, device.AdapterName, device.IsSoftware, memory.CurrentUsage, memory.Budget);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return new(device.AdapterLuid, device.AdapterName, device.IsSoftware, null, null, "DXGI local-memory query: " + error.Message);
        }
    }

    public ulong? QueryLocalVideoMemoryBudget(long adapterLuid, bool isWarp)
    {
        if (!OperatingSystem.IsWindows() || isWarp)
            return null;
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

    public bool TryClassifyMemoryBudgetException(Exception? error, out ViewMemoryBudgetFailure? failure)
    {
        if (error is D3D12GiMemoryBudgetExceededException gi)
        {
            failure = new(ViewMemoryBudgetKind.RayGi, gi.RequiredBytes, gi.AvailableBytes, gi.SpatialSamples, gi.Message);
            return true;
        }
        if (error is D3D12ShadowAtlasMemoryException atlas)
        {
            failure = new(ViewMemoryBudgetKind.ShadowAtlas, atlas.RequiredBytes, atlas.AvailableBytes, 0, atlas.Message);
            return true;
        }
        failure = null;
        return false;
    }

    private static bool RecoverableProbeError(Exception error) => error is not (OperationCanceledException or OutOfMemoryException);

    private static ViewFsrRuntimeStatus MapFsrRuntimeStatus(D3D12FsrRuntimeStatus status) => status switch
    {
        D3D12FsrRuntimeStatus.NotInstalled => ViewFsrRuntimeStatus.NotInstalled,
        D3D12FsrRuntimeStatus.NotSupported => ViewFsrRuntimeStatus.NotSupported,
        D3D12FsrRuntimeStatus.LoadFailed => ViewFsrRuntimeStatus.LoadFailed,
        D3D12FsrRuntimeStatus.ContextCreated => ViewFsrRuntimeStatus.ContextCreated,
        D3D12FsrRuntimeStatus.Executed => ViewFsrRuntimeStatus.Executed,
        D3D12FsrRuntimeStatus.QueryFailed or D3D12FsrRuntimeStatus.QuerySucceeded or D3D12FsrRuntimeStatus.ContextCreationFailed
            => ViewFsrRuntimeStatus.NotSupported,
        _ => ViewFsrRuntimeStatus.NotSupported,
    };
}
