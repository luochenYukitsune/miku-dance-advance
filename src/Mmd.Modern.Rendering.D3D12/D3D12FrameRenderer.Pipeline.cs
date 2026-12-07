using System.Numerics;
using Mmd.Modern.Core;
using Vortice;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Mmd.Modern.Rendering.D3D12;

public sealed partial class D3D12FrameRenderer
{
    private ModernV2.ModernV2CapabilityReport? cachedModernV2Capabilities;

    /// <summary>Observed diagnostics for the most recently recorded Modern V2 frame (null when Forward/PathTracing).</summary>
    public ModernV2.ModernV2FrameStatistics? ModernV2Statistics { get; private set; }

    /// <summary>Optional Modern V2 Style Plugin provider (ABI v2) resolving per-material DXC SM6.0+ surface/outline shaders &amp; bindless data.</summary>
    public ModernV2.IModernV2PluginStyleProvider? ModernV2PluginStyles { get; set; }

    /// <summary>Queries hardware and DXC capability for <see cref="RenderPipelineMode.ModernV2"/> on this device.</summary>
    public ModernV2.ModernV2CapabilityReport QueryModernV2Capabilities()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return cachedModernV2Capabilities ??= ModernV2.ModernV2Capabilities.Inspect(runtime);
    }

    private ModernV2.ModernV2Renderer GetOrCreateModernV2Renderer()
        => cache.Get("modern-v2:renderer", () => new ModernV2.ModernV2Renderer(runtime, cache));

    private ModernV2.ModernV2Renderer? TryGetModernV2Renderer()
        => cache.TryGet<ModernV2.ModernV2Renderer>("modern-v2:renderer", out var renderer) ? renderer : null;

    private sealed class FrameExecutionState
    {
        public OriginalFrameScene Frame = null!;
        public int Width;
        public int Height;
        public int DisplayWidth;
        public int DisplayHeight;
        public bool Capture;
        public Action<D3D12RecordingContext, D3D12GpuTarget>? AppendPresent;
        public Memory<byte>? Destination;

        public RayGiOptions? RayGiOptions;
        public D3D12SpatialUpscalingOptions Upscaling = D3D12SpatialUpscalingOptions.Off;
        public D3D12TemporalUpscalingOptions? TemporalUpscaling;
        public D3D12SurfaceStyleMap? SurfaceStyles;
        public D3D12DiffusionOptions? Diffusion;
        public D3D12CaptureMemoryOptions CaptureMemory = D3D12CaptureMemoryOptions.Default;
        public D3D12SharpeningOptions? Sharpening;
        public D3D12DepthRimOptions? DepthRim;
        public D3D12BloomOptions? Bloom;
        public D3D12ToneCurveOptions? ToneCurve;
        public D3D12PostProcessStackDescriptor? PostProcess;
        public D3D12SkyEnvironmentDescriptor? SkyEnvironment;

        // Stage 1: Validated & resolved request state
        public bool DiffusionActive;
        public bool BloomActive;
        public bool ToneCurveActive;
        public float ExposureEv;
        public RenderPipelineMode PipelineMode;
        public bool PathTracing;
        public bool ModernV2Requested;
        public bool ModernV2Active;
        public string? ModernV2FallbackReason;
        public bool DepthRimActive;
        public SceneSnapshot Scene = null!;
        public RayGiOptions? HistoryRayGiOptions;
        public bool SurfaceStyleChanged;
        public bool EmptyScene;
        public bool RetainTriangleScratch;
        public bool StraightAlpha;
        public ulong DisplayReservation;
        public bool AdditionalValidatedEarly;
        public D3D12SpatialUpscalingDimensions Dimensions;
        public bool Temporal;
        public float RenderScale;
        public bool Upscale;
        public bool UseRenderScale;
        public bool HasRenderScaleTarget;
        public int SpatialSamples;
        public SmaaQuality SmaaQuality;
        public FrameAntialiasing Antialiasing;
        public bool SsaoActive;
        public ScreenSpaceAoOptions? SsaoOptions;
        public Format ColorFormat;
        public Format DepthFormat;
        public int MsaaSamples;
        public ulong DepthRimReservation;
        public ulong AdditionalReservation;

        // Stage 2: Memory & temporal state
        public D3D12TemporalGiMemoryBudget.Admission? TemporalGiAdmission;
        public bool CaptureLowMemory;
        public double CaptureRetirementMilliseconds;
        public bool TemporalReset;
        public string TemporalResetReason = "None";
        public int TemporalPhase;
        public int TemporalPhaseCount = 1;
        public Vector2 TemporalJitter;
        public bool NativeTaa;
        public bool TaaReset;
        public string TaaResetReason = "None";
        public int TaaPhase;
        public const int TaaPhaseCount = 8;
        public Vector2 TaaJitter;
        public ShadowFilterMode EffectiveShadowFilter;

        // Stage 3+: Frame recording, descriptor heaps, targets & bindings
        public long RecordAllocatedStart;
        public System.Diagnostics.Stopwatch RecordTimer = null!;
        public D3D12RecordingContext Context = null!;
        public double BeginFrameMilliseconds;
        public double GeometryMilliseconds;
        public double TextureMilliseconds;
        public double SceneMilliseconds;
        public double SubmitMilliseconds;
        public double FrameTargetMilliseconds;
        public double AntialiasingMilliseconds;
        public double EditorVisibilityMilliseconds;
        public double EditorOverlayMilliseconds;
        public double AppendPresentMilliseconds;
        public long SceneAllocatedBytes;
        public long EditorVisibilityAllocatedBytes;
        public int AntialiasingDrawCalls;
        public int SpatialResolveDrawCalls;
        public int UpscalingDrawCalls;
        public int SsaoPassDrawCalls;
        public int DepthRimPassDrawCalls;
        public int BloomPassDrawCalls;
        public int ToneCurvePassDrawCalls;
        public int SharpeningPassDrawCalls;
        public int PluginPostProcessDrawCalls;
        public int SkyBackgroundDrawCalls;
        public readonly List<D3D12RecordingRecord> RecordingRecords = new();

        public const int TextureSlots = 0;
        public int DescriptorCount;
        public int GiNextSlot;
        public D3D12FrameDescriptorHeaps.Set Heaps = null!;
        public ID3D12DescriptorHeap RtvHeap = null!;
        public ID3D12DescriptorHeap DsvHeap = null!;
        public ID3D12DescriptorHeap SrvHeap = null!;
        public int SrvStride;
        public int RtvStride;
        public int DsvStride;
        public int DescriptorWrites;
        public int DescriptorSkips;
        public bool PostProcessNeedsDepth;
        public bool NeedsDepthSrv;
        public D3D12GpuTarget Output = null!;
        public D3D12GpuTarget DefaultDepth = null!;
        public D3D12GpuTarget? MsaaColor;
        public D3D12GpuTarget? MsaaDepth;
        public ID3D12Resource? Vb;
        public ID3D12Resource? Ib;
        public D3D12SkyEnvironmentPass.PreparedSky? PreparedSky;
        public D3D12OriginalStyleRenderer.PreparedFrame? PreparedFrame;
        public D3D12RayGiWorkspace? SharedGiWorkspace;
        public D3D12GpuTarget Current = null!;
        public D3D12GpuTarget CurrentDepth = null!;
        public D3D12GpuTarget SceneDepth1x = null!;
        public Vector4 Background;
        public D3D12ScreenSpaceAoPass.Result? SsaoReusable;
        public D3D12GpuTarget? DepthRimReusable;
    }

    private void ValidateAndResolveRequest(FrameExecutionState state)
    {
        if (state.Frame.Options is not null) OriginalFrameMath.Validate(state.Frame.Options);
        state.Sharpening?.Validate();
        state.CaptureMemory.Validate();
        CaptureMemoryStatistics = null;
        state.Diffusion?.ValidateFrame(state.Frame); // Before captures, SDK recreation or any recording.
        state.DepthRim?.ValidateFrame(state.Frame);
        state.Bloom?.ValidateFrame(state.Frame);
        state.ToneCurve?.Validate();
        state.PostProcess?.Validate(state.Frame);
        state.SkyEnvironment?.Validate(state.Frame.Materials.Count);
        state.DiffusionActive = state.Diffusion?.IsActive == true;
        state.BloomActive = state.Bloom is { IsActive: true };
        state.ToneCurveActive = state.ToneCurve is { IsActive: true };
        state.ExposureEv = state.Frame.Lighting?.Settings.ExposureEv ?? 0;
        state.PipelineMode = state.Frame.Options?.PipelineMode ?? RenderPipelineMode.Forward;
        state.PathTracing = state.PipelineMode == RenderPipelineMode.PathTracing;
        state.ModernV2Requested = state.PipelineMode == RenderPipelineMode.ModernV2;
        if (state.ModernV2Requested)
        {
            var v2Options = state.Frame.Options?.ModernV2 ?? ModernV2Options.Default;
            v2Options.Validate();
            var v2Caps = QueryModernV2Capabilities();
            if (v2Caps.Supported)
            {
                state.ModernV2Active = true;
            }
            else if (v2Options.EffectiveFeatures.AllowV1FallbackOnUnsupportedHardware)
            {
                state.ModernV2Active = false;
                state.ModernV2FallbackReason = v2Caps.FallbackReason;
            }
            else
            {
                throw new NotSupportedException(v2Caps.FallbackReason ?? "Modern V2 pipeline is unsupported on this adapter.");
            }
        }
        state.DepthRimActive = !state.PathTracing && state.DepthRim is { IsActive: true };
        if (state.PathTracing)
        {
            state.Frame.Options?.PathTracing?.Validate();
            state.RayGiOptions = null;
        }
        else
        {
            state.RayGiOptions ??= state.Frame.Options?.RayGi;
            if (state.Capture && state.RayGiOptions is { PreviewAcceleration: true })
                state.RayGiOptions = state.RayGiOptions with { PreviewAcceleration = false };
            state.RayGiOptions = D3D12SceneLighting.ResolveGi(state.Frame, state.RayGiOptions);
        }
        state.SurfaceStyles?.Validate(state.Frame, state.RayGiOptions);
        state.SurfaceStyles = state.SurfaceStyles?.CaptureResolvedInputs(state.Frame);
        state.Scene = state.Frame.Surface.Snapshot;
        ulong radialReservation = D3D12SsaaGiMemoryBudget.MeasureRadialSeeds(runtime, state.Scene,
            state.SurfaceStyles?.HasGeometryRequirement(D3D12StyleGeometryRequirements.RawRadialSeeds) == true);
        ulong pluginStyleReservation = MeasurePluginStyleMemory(runtime, state.Scene, state.SurfaceStyles);
        // These request-only resets must not become the next AA configuration comparison.
        // Commit the requested GI settings and actual families only after successful Submit.
        state.HistoryRayGiOptions = state.RayGiOptions;
        bool v2PluginStyleChanged = state.ModernV2Active && !ModernV2.ModernV2PluginStyleEquivalence.Equivalent(lastSubmittedModernV2PluginStyles, ModernV2PluginStyles);
        state.SurfaceStyleChanged = !D3D12SurfaceStyleMap.Equivalent(lastSubmittedSurfaceStyles, state.SurfaceStyles) || v2PluginStyleChanged;
        if (state.SurfaceStyleChanged && state.RayGiOptions is not null)
            state.RayGiOptions = state.RayGiOptions with { ResetTemporalHistory = true };
        D3D12OriginalStyleRenderer.ValidateSubTexture(state.Frame, state.RayGiOptions, state.TemporalUpscaling);
        if (state.RayGiOptions is not null) D3D12RayGiRenderer.Validate(state.Frame, state.RayGiOptions);
        if ((state.RayGiOptions?.Enabled == true || D3D12OriginalStyleRenderer.HasNativeLights(state.Frame) || state.Frame.UsesSceneLighting || state.SkyEnvironment is { IsActive: true }) && state.Frame.Options is null)
            state.Frame = new OriginalFrameScene(state.Frame.Surface, state.Frame.Outline, state.Frame.OutlineOptions, new(OriginalAlphaBlendMode.Normal, true, false), state.Frame.Materials, state.Frame.Lighting, state.Frame.EditorOverlay);
        state.EmptyScene = state.Scene.Indices.Length == 0;
        state.RetainTriangleScratch = !state.EmptyScene && D3D12RayGiRenderer.UsesTriangleScratch(state.Scene, state.RayGiOptions, state.Capture);
        rayGiRenderer?.BeginFrame(state.RetainTriangleScratch);
        pathTracingRenderer?.BeginFrame();
        originalRecorder.ResetClusteredLightStatistics();
        if (state.Width is < 1 or > 4096 || state.Height is < 1 or > 4096) throw new ArgumentOutOfRangeException("width");
        state.StraightAlpha = state.Frame.Options?.AlphaOutput == FrameAlphaOutput.Straight;
        ulong diffusionReservation = D3D12DiffusionMemoryBudget.Measure(runtime, state.Width, state.Height, state.DiffusionActive,
            alphaCoverage: state.StraightAlpha);
        ulong bloomReservation = D3D12BloomPass.Measure(runtime, state.Width, state.Height, state.BloomActive, alphaCoverage: state.StraightAlpha);
        ulong toneCurveReservation = D3D12ToneCurvePass.Measure(runtime, state.Width, state.Height, state.ToneCurveActive);
        state.DisplayReservation = checked(radialReservation + pluginStyleReservation + diffusionReservation + bloomReservation + toneCurveReservation
            + D3D12ExposurePass.Measure(runtime, state.Width, state.Height, state.ExposureEv != 0));
        state.AdditionalValidatedEarly = state.DisplayReservation > 0 && (!state.Capture || state.CaptureMemory.Mode == D3D12CaptureMemoryMode.Default);
        if (state.AdditionalValidatedEarly) D3D12SsaaGiMemoryBudget.RequireFits(new(0, 0, state.DisplayReservation), D3D12SsaaGiMemoryBudget.Query(runtime), state.Width, state.Height, 1);
        var dimensions = state.Upscaling.GetDimensions(state.Width, state.Height);
        state.TemporalUpscaling ??= D3D12TemporalUpscalingOptions.Off;
        if (state.SurfaceStyleChanged) state.TemporalUpscaling = state.TemporalUpscaling with { ResetHistory = true };
        state.TemporalUpscaling.Validate(state.Width, state.Height);
        var temporalDimensions = state.TemporalUpscaling.Mode is D3D12TemporalUpscalingMode.XeSs or D3D12TemporalUpscalingMode.Dlss
            ? new D3D12SpatialUpscalingDimensions(state.Width, state.Height, state.Width, state.Height) : state.TemporalUpscaling.GetDimensions(state.Width, state.Height);
        state.Temporal = state.TemporalUpscaling.Mode != D3D12TemporalUpscalingMode.Off;
        state.RenderScale = state.Frame.Options?.RenderScale ?? 1f;
        ValidateOutputModes(state.Frame, state.Capture, state.Upscaling.Mode, state.TemporalUpscaling.Mode, state.RayGiOptions, state.RenderScale, state.DepthRim, state.PostProcess, state.Upscaling.EnableRcas, state.Sharpening);
        if (state.Temporal) dimensions = temporalDimensions;
        state.Upscale = state.Upscaling.Mode == D3D12SpatialUpscalingMode.Fsr1;
        state.UseRenderScale = !state.Upscale && !state.Temporal && state.RenderScale != 1f;
        if (state.UseRenderScale)
        {
            float clampedScale = Math.Min(state.RenderScale, 4096f / Math.Max(state.Width, state.Height));
            dimensions = new(Math.Clamp((int)MathF.Round(state.Width * clampedScale), 1, 4096),
                Math.Clamp((int)MathF.Round(state.Height * clampedScale), 1, 4096), state.Width, state.Height);
        }
        state.DisplayWidth = state.Width; state.DisplayHeight = state.Height;
        state.Width = dimensions.RenderWidth; state.Height = dimensions.RenderHeight;
        state.Dimensions = dimensions;
        state.HasRenderScaleTarget = state.UseRenderScale && (state.Width != state.DisplayWidth || state.Height != state.DisplayHeight);
        state.SpatialSamples = state.Frame.Options?.SpatialSamples ?? 1;
        state.SmaaQuality = state.Frame.Options?.SmaaQuality ?? SmaaQuality.High;
        state.Antialiasing = state.Frame.Options?.Antialiasing ?? FrameAntialiasing.Off;
        state.SsaoActive = !state.PathTracing && state.Frame.Options?.ScreenSpaceAo is { IsActive: true };
        state.SsaoOptions = state.Frame.Options?.ScreenSpaceAo;
        state.ColorFormat = state.StraightAlpha ? Format.R16G16B16A16_Float : Format.R8G8B8A8_UNorm;
        state.DepthFormat = state.Frame.Options?.GroundShadow?.UseStencil == true ? Format.D24_UNorm_S8_UInt : Format.D32_Float;
        state.MsaaSamples = state.ModernV2Active
            ? ResolveSupportedMsaaSamples(device, Format.R16G16B16A16_Float, Format.D24_UNorm_S8_UInt, OriginalFrameMath.MsaaSampleCount(state.Antialiasing))
            : ResolveSupportedMsaaSamples(device, state.ColorFormat, state.DepthFormat, OriginalFrameMath.MsaaSampleCount(state.Antialiasing));
        state.DepthRimReservation = D3D12DepthRimPass.Measure(runtime, state.Width, state.Height, state.DepthRimActive, alphaCoverage: state.StraightAlpha, msaaResolve: state.MsaaSamples > 1 && !state.SsaoActive);
        state.AdditionalReservation = checked(state.DisplayReservation + state.DepthRimReservation);
    }

    private void PrepareMemoryAndTemporalState(FrameExecutionState state)
    {
        if (!state.Temporal) SelectCaptureMemory(state);
        if ((state.SpatialSamples > 1 || state.CaptureLowMemory) && state.RayGiOptions?.Enabled == true && !D3D12RayGiRenderer.IsTemporalEnabled(state.RayGiOptions))
            D3D12SsaaGiMemoryBudget.Validate(runtime, state.Width, state.Height, state.DisplayWidth, state.DisplayHeight, state.SpatialSamples, state.RayGiOptions, state.Capture,
                state.Frame.Options?.Antialiasing == FrameAntialiasing.Smaa1X, state.Upscale, state.StraightAlpha, state.Frame, additionalInFlightBytes: state.AdditionalReservation,
                reuseReceiverWorkspace: state.CaptureLowMemory, inFlightFrames: state.CaptureLowMemory ? 1 : D3D12SsaaGiMemoryBudget.MaximumInFlightFrames,
                renderScalePass: state.HasRenderScaleTarget);
        // In the SSAA/GI-only path the render dimensions are already authoritative. Reject
        // the complete reservation before changing any retained temporal-AA SDK owner.
        if (!state.Temporal && D3D12RayGiRenderer.IsTemporalEnabled(state.RayGiOptions))
            state.TemporalGiAdmission = D3D12TemporalGiMemoryBudget.Validate(runtime, state.Width, state.Height, state.DisplayWidth, state.DisplayHeight, state.RayGiOptions!, state.Capture,
                state.StraightAlpha, state.Frame, spatialSamples: state.SpatialSamples, additionalInFlightBytes: state.AdditionalReservation,
                allowBoundedFlight: state.Capture, forceBoundedFlight: state.CaptureLowMemory, reuseReceiverWorkspace: state.CaptureLowMemory,
                spatialUpscaling: state.Upscale, renderScalePass: state.HasRenderScaleTarget);
        if (!state.Temporal) RecordTemporalCaptureMemory(state);
        var temporalUpscaling = state.TemporalUpscaling!;
        if (state.Temporal)
        {
            bool xess = temporalUpscaling.Mode == D3D12TemporalUpscalingMode.XeSs;
            bool dlss = temporalUpscaling.Mode == D3D12TemporalUpscalingMode.Dlss;
            var dlssPaths = dlss ? temporalUpscaling.ResolveDlssPaths() : default;
            string loader = dlss ? dlssPaths.Bridge : temporalUpscaling.LoaderPath ?? Environment.GetEnvironmentVariable(xess ? "MMD_XESS_RUNTIME_PATH" : "MMD_FSR_LOADER_PATH")
                ?? throw new InvalidOperationException(xess
                    ? "Set LoaderPath to the installed official libxess.dll before enabling XeSS."
                    : "Set LoaderPath to the installed amd_fidelityfx_loader_dx12.dll before enabling temporal FSR.");
            bool hdrInput = state.ModernV2Active;
            var configuration = (state.DisplayWidth, state.DisplayHeight, Path.GetFullPath(loader), temporalUpscaling.Mode, temporalUpscaling.QualityPreset,
                temporalUpscaling.XeSsQuality, temporalUpscaling.DlssQuality, dlss ? Path.GetFullPath(dlssPaths.SdkDirectory) : null, hdrInput);
            bool needsRecreation = temporalPass?.RequiresRecreation == true || xeSsTemporalPass?.RequiresRecreation == true || dlssTemporalPass?.RequiresRecreation == true;
            if ((dlss ? dlssTemporalPass is null : xess ? xeSsTemporalPass is null : temporalPass is null) || needsRecreation || temporalConfiguration != configuration)
            {
                string reason = needsRecreation ? "AbortedFrame" : temporalConfiguration is null ? temporalHistory.InvalidationReason
                    : temporalConfiguration.Value.Mode != temporalUpscaling.Mode ? "ModeChanged" : "ConfigurationChanged";
                DisposeTemporalPasses();
                temporalConfiguration = null; temporalHistory.Invalidate(reason);
                if (dlss) dlssTemporalPass = new(runtime, loader, dlssPaths.SdkDirectory, state.DisplayWidth, state.DisplayHeight, temporalUpscaling.DlssQuality, hdrInput);
                else if (xess) xeSsTemporalPass = new(runtime, loader, state.DisplayWidth, state.DisplayHeight, temporalUpscaling.XeSsQuality, responsivePixelMask: true, hdrInput: hdrInput);
                else temporalPass = new(runtime, loader, state.Width, state.Height, state.DisplayWidth, state.DisplayHeight, hdrInput: hdrInput);
                temporalConfiguration = configuration;
            }
            if (xess || dlss)
            {
                state.Width = dlss ? dlssTemporalPass!.InputWidth : xeSsTemporalPass!.InputWidth;
                state.Height = dlss ? dlssTemporalPass!.InputHeight : xeSsTemporalPass!.InputHeight;
                state.Dimensions = new(state.Width, state.Height, state.DisplayWidth, state.DisplayHeight);
            }
            state.TemporalReset = temporalHistory.ShouldReset(state.Frame, temporalUpscaling, state.HistoryRayGiOptions);
            state.TemporalResetReason = temporalHistory.ResetReason(state.Frame, temporalUpscaling, state.HistoryRayGiOptions);
            state.TemporalPhase = state.TemporalReset ? 0 : temporalHistory.Phase;
            state.TemporalPhaseCount = Math.Max(1, (int)(8f * state.DisplayWidth * state.DisplayWidth / ((float)state.Width * state.Width)));
            state.TemporalJitter = D3D12TemporalHistory.Jitter(state.TemporalPhase);
            var effectiveCamera = (state.Frame.Options?.CameraOverride ?? state.Scene.Camera) with { ProjectionJitterPixels = state.TemporalJitter };
            if (state.Frame.Options is { } options)
                state.Frame = new(state.Frame.Surface, state.Frame.Outline, state.Frame.OutlineOptions, options with { CameraOverride = effectiveCamera }, state.Frame.Materials, state.Frame.Lighting, state.Frame.EditorOverlay);
            else
            {
                // A null frame Options selects the established original-style surface technique.
                // Change only its immutable camera; manufacturing frame options would select a different shader/blend path.
                state.Scene = state.Scene.WithCamera(effectiveCamera);
                state.Frame = new(new OriginalStyleScene(state.Scene, state.Frame.Surface.Materials, state.Frame.Surface.Profile), state.Frame.Outline, state.Frame.OutlineOptions,
                    null, state.Frame.Materials, state.Frame.Lighting, state.Frame.EditorOverlay);
            }
        }
        else if (temporalPass is not null || xeSsTemporalPass is not null || dlssTemporalPass is not null)
        { DisposeTemporalPasses(); temporalConfiguration = null; temporalHistory.Invalidate("ModeChanged"); }
        state.NativeTaa = state.Antialiasing == FrameAntialiasing.Taa;
        if (state.NativeTaa)
        {
            bool taaStyleChanged = state.SurfaceStyleChanged
                || !D3D12SurfaceStyleMap.Equivalent(lastSubmittedNativeTaaSurfaceStyles, state.SurfaceStyles)
                || (state.ModernV2Active && !ModernV2.ModernV2PluginStyleEquivalence.Equivalent(lastSubmittedNativeTaaModernV2PluginStyles, ModernV2PluginStyles));
            var taaOptions = taaStyleChanged
                ? temporalUpscaling with { ResetHistory = true }
                : temporalUpscaling;
            state.TaaReset = taaStyleChanged || nativeTaaHistory.ShouldReset(state.Frame, taaOptions, state.HistoryRayGiOptions);
            state.TaaResetReason = nativeTaaHistory.Previous is null
                ? nativeTaaHistory.InvalidationReason
                : taaStyleChanged
                    ? "SurfaceStyleChanged"
                    : nativeTaaHistory.ResetReason(state.Frame, temporalUpscaling, state.HistoryRayGiOptions);
            state.TaaPhase = state.TaaReset ? 0 : nativeTaaHistory.Phase;
            state.TaaJitter = D3D12TemporalHistory.Jitter(state.TaaPhase);
            var effectiveCamera = (state.Frame.Options?.CameraOverride ?? state.Scene.Camera) with { ProjectionJitterPixels = state.TaaJitter };
            if (state.Frame.Options is { } options)
                state.Frame = new(state.Frame.Surface, state.Frame.Outline, state.Frame.OutlineOptions, options with { CameraOverride = effectiveCamera }, state.Frame.Materials, state.Frame.Lighting, state.Frame.EditorOverlay);
            else
            {
                state.Scene = state.Scene.WithCamera(effectiveCamera);
                state.Frame = new(new OriginalStyleScene(state.Scene, state.Frame.Surface.Materials, state.Frame.Surface.Profile), state.Frame.Outline, state.Frame.OutlineOptions,
                    null, state.Frame.Materials, state.Frame.Lighting, state.Frame.EditorOverlay);
            }
        }
        else if (nativeTaaPass is not null)
        {
            nativeTaaPass.InvalidateHistory();
            nativeTaaHistory.Invalidate("ModeChanged");
            lastSubmittedNativeTaaSurfaceStyles = null;
            lastSubmittedNativeTaaModernV2PluginStyles = null;
        }
        state.DepthRimReservation = D3D12DepthRimPass.Measure(runtime, state.Width, state.Height, state.DepthRimActive, alphaCoverage: state.StraightAlpha, msaaResolve: state.MsaaSamples > 1 && !state.SsaoActive);
        ulong postProcessReservation = D3D12PostProcessPass.Measure(runtime, state.Width, state.Height, state.DisplayWidth, state.DisplayHeight,
            state.ModernV2Active ? Format.R16G16B16A16_Float : state.ColorFormat, state.ColorFormat, state.PostProcess, state.Scene);
        ulong skyReservation = D3D12SkyEnvironmentPass.Measure(runtime, state.SkyEnvironment);
        state.AdditionalReservation = checked(state.DisplayReservation + state.DepthRimReservation + postProcessReservation + skyReservation);
        state.EffectiveShadowFilter = state.Frame.Options?.SelfShadow is { } shadowSpec
            ? state.Frame.Options.ResolveShadowFilter(shadowSpec)
            : (state.Frame.Options?.ShadowFilter ?? ShadowFilterMode.Linear);
        if (state.Temporal) SelectCaptureMemory(state);
        if (state.Temporal && state.CaptureLowMemory && state.RayGiOptions?.Enabled == true && !D3D12RayGiRenderer.IsTemporalEnabled(state.RayGiOptions))
            D3D12SsaaGiMemoryBudget.Validate(runtime, state.Width, state.Height, state.DisplayWidth, state.DisplayHeight, state.SpatialSamples, state.RayGiOptions, state.Capture,
                false, false, state.StraightAlpha, state.Frame, additionalInFlightBytes: state.AdditionalReservation,
                reuseReceiverWorkspace: true, inFlightFrames: 1, temporalUpscaling: true);
        if (state.Temporal && D3D12RayGiRenderer.IsTemporalEnabled(state.RayGiOptions))
            state.TemporalGiAdmission = D3D12TemporalGiMemoryBudget.Validate(runtime, state.Width, state.Height, state.DisplayWidth, state.DisplayHeight, state.RayGiOptions!, state.Capture,
                state.StraightAlpha, state.Frame, temporalUpscaling: state.Temporal, spatialSamples: state.SpatialSamples, additionalInFlightBytes: state.AdditionalReservation,
                allowBoundedFlight: state.Capture, forceBoundedFlight: state.CaptureLowMemory, reuseReceiverWorkspace: state.CaptureLowMemory,
                spatialUpscaling: false, renderScalePass: false);
        if (state.Temporal) RecordTemporalCaptureMemory(state);
        if (state.AdditionalReservation > 0 && (!state.AdditionalValidatedEarly || state.DepthRimReservation > 0))
            D3D12SsaaGiMemoryBudget.RequireFits(new(0, 0, state.AdditionalReservation), D3D12SsaaGiMemoryBudget.Query(runtime), state.Width, state.Height, 1);
    }

    private void SelectCaptureMemory(FrameExecutionState state)
    {
        if (!state.Capture) return;
        bool temporalGi = D3D12RayGiRenderer.IsTemporalEnabled(state.RayGiOptions);
        ulong? MeasureGi(bool lowMemory)
        {
            if (state.RayGiOptions?.Enabled != true) return null;
            // The default single-sample API did not require this SSAA preflight. Auto and
            // LowMemory explicitly request it so their selected policy can be explained.
            if (!temporalGi && state.SpatialSamples == 1 && state.CaptureMemory.Mode == D3D12CaptureMemoryMode.Default) return null;
            if (temporalGi)
            {
                var estimate = D3D12TemporalGiMemoryBudget.WithAdditionalReservation(
                    D3D12TemporalGiMemoryBudget.Measure(runtime, state.Width, state.Height, state.DisplayWidth, state.DisplayHeight, state.RayGiOptions!, state.Capture,
                        state.StraightAlpha, state.Frame, state.Temporal, state.SpatialSamples, reuseReceiverWorkspace: lowMemory,
                        spatialUpscaling: state.Upscale, renderScalePass: state.HasRenderScaleTarget), state.AdditionalReservation);
                return lowMemory ? D3D12TemporalGiMemoryBudget.ForBoundedFlight(estimate).InFlightBytes : estimate.InFlightBytes;
            }
            return D3D12SsaaGiMemoryBudget.WithAdditionalReservation(
                D3D12SsaaGiMemoryBudget.Measure(runtime, state.Width, state.Height, state.DisplayWidth, state.DisplayHeight, state.SpatialSamples, state.RayGiOptions!, state.Capture,
                    state.Frame.Options?.Antialiasing == FrameAntialiasing.Smaa1X, state.Upscale, state.StraightAlpha, state.Frame,
                    reuseReceiverWorkspace: lowMemory, inFlightFrames: lowMemory ? 1 : D3D12SsaaGiMemoryBudget.MaximumInFlightFrames,
                    temporalUpscaling: state.Temporal, renderScalePass: state.HasRenderScaleTarget),
                state.AdditionalReservation).InFlightBytes;
        }
        ulong? ordinary = MeasureGi(false);
        var budget = D3D12SsaaGiMemoryBudget.Query(runtime);
        var selected = state.CaptureMemory.Select(ordinary, budget.AvailableBytes);
        state.CaptureLowMemory = selected == D3D12CaptureMemoryMode.LowMemory;
        if (state.CaptureLowMemory && !temporalGi)
        {
            var retirement = System.Diagnostics.Stopwatch.StartNew();
            // Capture has already waited for completion, but completed slots retain their
            // resources until retirement. Do this before EVERY reduced-window recording.
            runtime.WaitForIdle();
            state.CaptureRetirementMilliseconds = retirement.Elapsed.TotalMilliseconds;
            budget = D3D12SsaaGiMemoryBudget.Query(runtime);
        }
        CaptureMemoryStatistics = new(state.CaptureMemory.Mode, selected, ordinary, state.CaptureLowMemory ? MeasureGi(true) : ordinary,
            budget.AvailableBytes, state.CaptureLowMemory ? 1 : D3D12SsaaGiMemoryBudget.MaximumInFlightFrames, state.CaptureRetirementMilliseconds);
    }

    private void RecordTemporalCaptureMemory(FrameExecutionState state)
    {
        if (!state.Capture || CaptureMemoryStatistics is null || state.TemporalGiAdmission is not { } admission) return;
        state.CaptureRetirementMilliseconds += admission.RetirementMilliseconds;
        CaptureMemoryStatistics = CaptureMemoryStatistics with
        {
            SelectedEstimatedGiReservationBytes = admission.Reservation.InFlightBytes,
            AvailableReservationBytes = admission.Budget.AvailableBytes,
            InFlightFrames = admission.Reservation.InFlightFrames,
            RetirementMilliseconds = state.CaptureRetirementMilliseconds
        };
    }

    private void BeginFrameRecording(FrameExecutionState state)
    {
        TemporalUpscalingStatistics = null;
        LastSceneDrawCalls = LastPassDrawCalls = LastReadbackCount = LastSubmissionCount = 0;
        EditorOverlayDrawCalls = 0;
        LastPasses = [];
        state.RecordAllocatedStart = GC.GetAllocatedBytesForCurrentThread();
        state.RecordTimer = System.Diagnostics.Stopwatch.StartNew();
        state.Context = runtime.Begin();
        originalRecorder.ResetSceneRecordCpuStatistics();
        state.BeginFrameMilliseconds = state.RecordTimer.Elapsed.TotalMilliseconds - runtime.LastSlotWaitMilliseconds;
        rendering = true;
    }

    private void AllocateFrameResourcesAndBindInputs(FrameExecutionState state)
    {
        var frame = state.Frame;
        var scene = state.Scene;
        var context = state.Context;
        cache.BeginFrame(!state.EmptyScene && state.RayGiOptions is { Enabled: true, Strength: > 0 });
        long frameTargetStart = System.Diagnostics.Stopwatch.GetTimestamp();
        D3D12ShadowTargets.ReleaseInactive(cache, frame);
        debugQueue?.ClearStoredMessages();
        if (state.ModernV2Active)
        {
            targetRecorder.Begin();
            int v2OutW = state.Upscale ? state.Width : state.DisplayWidth;
            int v2OutH = state.Upscale ? state.Height : state.DisplayHeight;
            bool deferStraightAlpha = state.StraightAlpha && (state.Upscale || state.Antialiasing is FrameAntialiasing.Smaa1X or FrameAntialiasing.Fxaa);
            Format v2OutFormat = deferStraightAlpha ? Format.R16G16B16A16_Float : Format.R8G8B8A8_UNorm;
            var outRes = runtime.Transients.Resource(context, HeapType.Default,
                ResourceDescription.Texture2D(v2OutFormat, (uint)v2OutW, (uint)v2OutH, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget),
                ResourceStates.RenderTarget);
            var outRtvHeap = runtime.Transients.Heap(new(DescriptorHeapType.RenderTargetView, 1));
            var outRtv = outRtvHeap.GetCPUDescriptorHandleForHeapStart();
            device.CreateRenderTargetView(outRes, null, outRtv);
            state.Output = runtime.Transients.Track(new D3D12GpuTarget("$output", outRes, outRtv, v2OutW, v2OutH, v2OutFormat, false));
            targetRecorder.Add("$output", v2OutW, v2OutH, v2OutFormat);

            var depthRes = runtime.Transients.Resource(context, HeapType.Default,
                ResourceDescription.Texture2D(Format.D24_UNorm_S8_UInt, (uint)v2OutW, (uint)v2OutH, mipLevels: 1, flags: ResourceFlags.AllowDepthStencil),
                ResourceStates.DepthWrite);
            var depthDsvHeap = runtime.Transients.Heap(new(DescriptorHeapType.DepthStencilView, 1));
            var depthDsv = depthDsvHeap.GetCPUDescriptorHandleForHeapStart();
            device.CreateDepthStencilView(depthRes, null, depthDsv);
            state.DefaultDepth = runtime.Transients.Track(new D3D12GpuTarget("$depth", depthRes, depthDsv, v2OutW, v2OutH, Format.D24_UNorm_S8_UInt, true));
            state.Current = state.Output;
            state.CurrentDepth = state.DefaultDepth;
            state.SceneDepth1x = state.DefaultDepth;
            state.FrameTargetMilliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(frameTargetStart).TotalMilliseconds;

            var v2StageTimer = System.Diagnostics.Stopwatch.StartNew();
            var v2Geometry = state.EmptyScene ? null : GetGeometry(scene);
            state.Vb = v2Geometry?.Vertex;
            state.Ib = v2Geometry?.Index;
            state.GeometryMilliseconds = v2StageTimer.Elapsed.TotalMilliseconds;
            v2StageTimer.Restart();
            state.PreparedSky = state.SkyEnvironment is { IsActive: true } v2SkyEnv
                ? (skyEnvironmentPass ??= new(runtime, cache)).Prepare(context, frame, v2SkyEnv)
                : null;
            if (!state.EmptyScene && state.RayGiOptions?.Enabled == true)
            {
                // Prepare minimal V1 texture descriptors required by D3D12RayGiRenderer's alpha-aware receiver G-buffer.
                state.GiNextSlot = checked(FrameExecutionState.TextureSlots + scene.Textures.Count + 4);
                state.DescriptorCount = checked(state.GiNextSlot + 2 * state.SpatialSamples);
                state.Heaps = frameDescriptors.Get(state.DescriptorCount);
                state.Heaps.UseLayout((scene.Textures.Count, 0, 0, 0));
                state.SrvHeap = state.Heaps.Srv;
                state.SrvStride = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView);
                runtime.DescriptorHighWater = Math.Max(runtime.DescriptorHighWater, state.DescriptorCount);

                bool[] mipmapTextures = GetMipmapTextures(frame, state.SurfaceStyles);
                void CountedGi(bool written) { if (written) state.DescriptorWrites++; else state.DescriptorSkips++; }
                CountedGi(state.Heaps.WriteSrv(device, FrameExecutionState.TextureSlots, cache.Texture(WhiteTexture, false), state.SrvStride, Format.R8G8B8A8_UNorm));
                CountedGi(state.Heaps.WriteSrv(device, FrameExecutionState.TextureSlots + 1, cache.Texture(WhiteSphereTexture, false), state.SrvStride, Format.R8G8B8A8_UNorm));
                for (int i = 0; i < scene.Textures.Count; i++)
                    CountedGi(state.Heaps.WriteSrv(device, FrameExecutionState.TextureSlots + i + 2, cache.Texture(scene.Textures[i], mipmapTextures[i]), state.SrvStride, Format.R8G8B8A8_UNorm));
            }
            state.TextureMilliseconds = v2StageTimer.Elapsed.TotalMilliseconds;
            return;
        }
        int nativeDescriptors = D3D12OriginalStyleRenderer.HasNativeLights(frame) ? 2 : 0;
        int pluginSlotBase = checked(FrameExecutionState.TextureSlots + scene.Textures.Count + 4 + nativeDescriptors);
        int[]? pluginTableSlots = D3D12OriginalStyleRenderer.ComputePluginTextureTableSlots(state.SurfaceStyles, pluginSlotBase, out int pluginDescriptors);
        int skySlotBase = checked(pluginSlotBase + pluginDescriptors);
        int skyDescriptors = state.SkyEnvironment is { IsActive: true } ? 2 : 0;
        state.GiNextSlot = checked(skySlotBase + skyDescriptors);
        // Each recorded GI receiver keeps its own SRV pair for the whole submission. Later
        // SSAA samples must not overwrite descriptors referenced by earlier queued work.
        int giRecordings = state.SpatialSamples;
        int giDescriptors = state.RayGiOptions?.Enabled == true ? checked(2 * giRecordings) : 0;
        state.DescriptorCount = checked(state.GiNextSlot + giDescriptors);
        state.Heaps = frameDescriptors.Get(state.DescriptorCount);
        state.Heaps.UseLayout((scene.Textures.Count, nativeDescriptors, pluginDescriptors, skyDescriptors));
        state.RtvHeap = state.Heaps.Rtv;
        state.DsvHeap = state.Heaps.Dsv;
        state.SrvHeap = state.Heaps.Srv;
        runtime.DescriptorHighWater = Math.Max(runtime.DescriptorHighWater, state.DescriptorCount);
        state.SrvStride = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView);
        state.RtvStride = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);
        state.DsvStride = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.DepthStencilView);
        targetRecorder.Begin();
        int colorIndex = 0, depthIndex = 0;
        void Counted(bool written) { if (written) state.DescriptorWrites++; else state.DescriptorSkips++; }
        D3D12GpuTarget Allocate(string name, int w, int h, Format format, bool depth)
        {
            // Both targets are cleared before use; the pool reuses them after their last fence.
            var resource = runtime.Transients.Resource(context, HeapType.Default, ResourceDescription.Texture2D(format, (uint)w, (uint)h,
                mipLevels: 1, flags: depth ? ResourceFlags.AllowDepthStencil : ResourceFlags.AllowRenderTarget),
                depth ? ResourceStates.DepthWrite : ResourceStates.RenderTarget);
            var handle = depth ? state.DsvHeap.GetCPUDescriptorHandleForHeapStart().Offset(depthIndex++, state.DsvStride)
                : state.RtvHeap.GetCPUDescriptorHandleForHeapStart().Offset(colorIndex++, state.RtvStride);
            Counted(state.Heaps.WriteTarget(device, resource, depth));
            var target = runtime.Transients.Track(new D3D12GpuTarget(name, resource, handle, w, h, format, depth));
            targetRecorder.Add(name, w, h, format);
            return target;
        }
        D3D12GpuTarget AllocateDepthTarget(string name, int w, int h, Format dsvFormat, bool typelessForSrv, int sampleCount)
        {
            Format resourceFormat = typelessForSrv ? D3D12ScreenSpaceAoPass.DepthResourceFormat(dsvFormat) : dsvFormat;
            var resource = runtime.Transients.Resource(context, HeapType.Default, ResourceDescription.Texture2D(resourceFormat, (uint)w, (uint)h,
                mipLevels: 1, sampleCount: sampleCount, sampleQuality: 0, flags: ResourceFlags.AllowDepthStencil),
                ResourceStates.DepthWrite);
            CpuDescriptorHandle handle;
            if (!typelessForSrv && sampleCount == 1)
            {
                handle = state.DsvHeap.GetCPUDescriptorHandleForHeapStart().Offset(depthIndex++, state.DsvStride);
                Counted(state.Heaps.WriteTarget(device, resource, true));
            }
            else
            {
                var localDsv = runtime.Transients.Heap(new(DescriptorHeapType.DepthStencilView, 1));
                handle = localDsv.GetCPUDescriptorHandleForHeapStart();
                device.CreateDepthStencilView(resource, new DepthStencilViewDescription
                {
                    Format = dsvFormat,
                    ViewDimension = sampleCount > 1 ? DepthStencilViewDimension.Texture2DMultisampled : DepthStencilViewDimension.Texture2D,
                }, handle);
            }
            var target = runtime.Transients.Track(new D3D12GpuTarget(name, resource, handle, w, h, dsvFormat, true, sampleCount));
            targetRecorder.Add(name, w, h, dsvFormat);
            return target;
        }
        state.PostProcessNeedsDepth = state.PostProcess is { NeedsSceneDepthAtBeforePostProcess: true };
        state.NeedsDepthSrv = state.SsaoActive || state.DepthRimActive || state.PostProcessNeedsDepth;
        state.Output = Allocate("$output", state.Width, state.Height, state.ColorFormat, false);
        state.DefaultDepth = AllocateDepthTarget("$depth", state.Width, state.Height, state.DepthFormat, state.NeedsDepthSrv && state.MsaaSamples == 1, 1);
        if (state.MsaaSamples > 1)
        {
            var msaaColorRes = runtime.Transients.Resource(context, HeapType.Default, ResourceDescription.Texture2D(state.ColorFormat, (uint)state.Width, (uint)state.Height,
                mipLevels: 1, sampleCount: state.MsaaSamples, sampleQuality: 0, flags: ResourceFlags.AllowRenderTarget),
                ResourceStates.RenderTarget);
            var msaaRtv = runtime.Transients.Heap(new(DescriptorHeapType.RenderTargetView, 1));
            var msaaRtvHandle = msaaRtv.GetCPUDescriptorHandleForHeapStart();
            device.CreateRenderTargetView(msaaColorRes, null, msaaRtvHandle);
            state.MsaaColor = runtime.Transients.Track(new D3D12GpuTarget("$msaa-color", msaaColorRes, msaaRtvHandle, state.Width, state.Height, state.ColorFormat, false, state.MsaaSamples));
            targetRecorder.Add("$msaa-color", state.Width, state.Height, state.ColorFormat);
            state.MsaaDepth = AllocateDepthTarget("$msaa-depth", state.Width, state.Height, state.DepthFormat, state.NeedsDepthSrv, state.MsaaSamples);
        }
        commands.SetDescriptorHeaps(state.SrvHeap);
        state.FrameTargetMilliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(frameTargetStart).TotalMilliseconds;
        var stageTimer = System.Diagnostics.Stopwatch.StartNew();
        var geometry = state.EmptyScene ? null : GetGeometry(scene);
        state.Vb = geometry?.Vertex; state.Ib = geometry?.Index;
        state.GeometryMilliseconds = stageTimer.Elapsed.TotalMilliseconds; stageTimer.Restart();
        if (!state.ModernV2Active)
        {
            bool[] mipmapTextures = GetMipmapTextures(frame, state.SurfaceStyles);
            void UploadTexture(SceneTexture texture, int slot, bool generateMipmaps)
                => Counted(state.Heaps.WriteSrv(device, slot, cache.Texture(texture, generateMipmaps), state.SrvStride, Format.R8G8B8A8_UNorm));
            var whiteGpu = cache.Texture(WhiteTexture, false);
            Counted(state.Heaps.WriteSrv(device, FrameExecutionState.TextureSlots, whiteGpu, state.SrvStride, Format.R8G8B8A8_UNorm));
            UploadTexture(WhiteSphereTexture, FrameExecutionState.TextureSlots + 1, false);
            for (int i = 0; i < scene.Textures.Count; i++) UploadTexture(scene.Textures[i], FrameExecutionState.TextureSlots + i + 2, mipmapTextures[i]);
            if (pluginDescriptors > 0)
            {
                for (int s = 0; s < D3D12PluginResourceLimits.MaxTextureSlots; s++)
                    Counted(state.Heaps.WriteSrv(device, pluginSlotBase + s, whiteGpu, state.SrvStride, Format.R8G8B8A8_UNorm));
                for (int i = 0; i < state.SurfaceStyles!.Count; i++)
                {
                    int tableSlot = pluginTableSlots![i];
                    if (tableSlot == pluginSlotBase) continue;
                    var bindings = state.SurfaceStyles.GetPluginDraw(i)?.TextureBindings;
                    for (int s = 0; s < D3D12PluginResourceLimits.MaxTextureSlots; s++)
                    {
                        D3D12PluginTextureBinding? found = null;
                        if (bindings is not null)
                            for (int j = 0; j < bindings.Count; j++)
                                if (bindings[j].SlotIndex == s) { found = bindings[j]; break; }
                        if (found is null || (found.SceneTextureIndex < 0 && found.InlineTexture is null))
                        {
                            Counted(state.Heaps.WriteSrv(device, tableSlot + s, whiteGpu, state.SrvStride, Format.R8G8B8A8_UNorm));
                            continue;
                        }
                        if (found.InlineTexture is { } inlineTex)
                        {
                            var effectiveMip = found.MipRule != D3D12PluginTextureMipRule.FromSource ? found.MipRule : inlineTex.MipRule;
                            var gpuTex = cache.PluginInlineTexture(inlineTex, found.Encoding, effectiveMip);
                            int mipOverride = effectiveMip == D3D12PluginTextureMipRule.PointNoMip ? 1 : -1;
                            Counted(state.Heaps.WriteSrv(device, tableSlot + s, gpuTex, state.SrvStride, gpuTex.Description.Format, mipOverride));
                        }
                        else
                        {
                            var sceneTex = scene.Textures[found.SceneTextureIndex];
                            bool genMips = found.MipRule == D3D12PluginTextureMipRule.GenerateMips && sceneTex.Kind == SceneTextureKind.Image;
                            if (found.MipRule == D3D12PluginTextureMipRule.FromSource) genMips = mipmapTextures[found.SceneTextureIndex];
                            var gpuTex = cache.TextureColor(sceneTex, found.Encoding, genMips);
                            int mipOverride = found.MipRule == D3D12PluginTextureMipRule.PointNoMip ? 1 : -1;
                            Format viewFormat = found.Encoding == D3D12PluginTextureEncoding.SrgbColor
                                ? Format.R8G8B8A8_UNorm_SRgb : Format.R8G8B8A8_UNorm;
                            Counted(state.Heaps.WriteSrv(device, tableSlot + s, gpuTex, state.SrvStride, viewFormat, mipOverride));
                        }
                    }
                }
            }
        }
        state.TextureMilliseconds = stageTimer.Elapsed.TotalMilliseconds;
        state.PreparedSky = state.SkyEnvironment is { IsActive: true } skyEnv ? (skyEnvironmentPass ??= new(runtime, cache)).Prepare(context, frame, skyEnv) : null;
        if (!state.ModernV2Active && state.PreparedSky is not null)
        {
            Counted(state.Heaps.WriteCubemapSrv(device, skySlotBase, state.PreparedSky.IrradianceCube, state.SrvStride, Format.R16G16B16A16_Float));
            Counted(state.Heaps.WriteCubemapSrv(device, skySlotBase + 1, state.PreparedSky.RadianceCube, state.SrvStride, state.PreparedSky.RadianceFormat));
            commands.SetDescriptorHeaps(state.SrvHeap);
        }
        state.Current = state.Output;
        state.CurrentDepth = state.DefaultDepth;
        state.SceneDepth1x = state.DefaultDepth;
    }

    private void RecordSceneAndSamplingPasses(FrameExecutionState state)
    {
        if (state.ModernV2Active)
        {
            RecordModernV2Pipeline(state);
            return;
        }
        var background = state.Frame.Options?.BackgroundColor ?? new Vector4(20f / 255, 24f / 255, 32f / 255, 1);
        if (state.StraightAlpha) background = new(background.X * background.W, background.Y * background.W, background.Z * background.W, background.W);
        state.Background = background;

        if (state.MsaaSamples > 1)
        {
            var msaaColor = state.MsaaColor!;
            var msaaDepth = state.MsaaDepth!;
            state.Current = msaaColor;
            state.CurrentDepth = msaaDepth;
            commands.ClearRenderTargetView(msaaColor.Handle, new Color4(background.X, background.Y, background.Z, background.W));
            commands.ClearDepthStencilView(msaaDepth.Handle, ClearFlags.Depth | (msaaDepth.Format == Format.D24_UNorm_S8_UInt ? ClearFlags.Stencil : 0), 1, 0);
            msaaColor.Initialized = true; msaaDepth.Initialized = true;
            msaaDepth.StencilInitialized = msaaDepth.Format == Format.D24_UNorm_S8_UInt;
            RecordSkyBackgroundIfNeeded(state, msaaColor, msaaDepth, state.Frame);
            RecordSceneTimed(state);
            commands.UnsetRenderTargets();
            Transition(msaaColor, ResourceStates.ResolveSource);
            Transition(state.Output, ResourceStates.ResolveDest);
            commands.ResolveSubresource(state.Output.Resource, 0, msaaColor.Resource, 0, state.Output.Format);
            state.Output.Initialized = true;
            Recorded(state, "msaa:resolve", state.Output, state.DefaultDepth);
            if (state.SsaoActive || state.DepthRimActive || state.PostProcessNeedsDepth)
            {
                var depth1x = (ssaoPass ??= new(runtime, cache)).ResolveMsaaDepth(state.Context, msaaDepth, state.MsaaSamples);
                Recorded(state, "msaa:depth-resolve", state.Output, depth1x);
                targetRecorder.Add(depth1x);
                if (state.SsaoActive) state.SsaoPassDrawCalls++;
                else if (state.DepthRimActive) state.DepthRimPassDrawCalls++;
                LastPassDrawCalls++;
                state.SceneDepth1x = depth1x;
                if (state.SsaoActive) state.Output = RunSsao(state, state.Output, depth1x, state.Frame);
                if (state.DepthRimActive) state.Output = RunDepthRim(state, state.Output, depth1x, state.Frame);
            }
        }
        else
        {
            commands.ClearRenderTargetView(state.Output.Handle, new Color4(background.X, background.Y, background.Z, background.W));
            commands.ClearDepthStencilView(state.DefaultDepth.Handle, ClearFlags.Depth | (state.DefaultDepth.Format == Format.D24_UNorm_S8_UInt ? ClearFlags.Stencil : 0), 1, 0);
            state.Output.Initialized = true; state.DefaultDepth.Initialized = true;
            state.DefaultDepth.StencilInitialized = state.DefaultDepth.Format == Format.D24_UNorm_S8_UInt;
            if (state.SpatialSamples == 1)
            {
                RecordSkyBackgroundIfNeeded(state, state.Output, state.DefaultDepth, state.Frame);
                RecordSceneTimed(state);
                if (state.SsaoActive) state.Output = RunSsao(state, state.Output, state.DefaultDepth, state.Frame);
                if (state.DepthRimActive) state.Output = RunDepthRim(state, state.Output, state.DefaultDepth, state.Frame);
            }
            else
            {
                var sourceFrame = state.Frame;
                var sourceOptions = sourceFrame.Options!;
                var camera = sourceOptions.CameraOverride ?? state.Scene.Camera;
                var accumulation = (spatialPass ??= new(runtime, cache)).Begin(state.Context, state.Width, state.Height, state.SpatialSamples, state.Output.Format);
                for (int sample = 0; sample < state.SpatialSamples; sample++)
                {
                    if (sample > 0)
                    {
                        Transition(state.Output, ResourceStates.RenderTarget);
                        Transition(state.DefaultDepth, ResourceStates.DepthWrite);
                        commands.ClearRenderTargetView(state.Output.Handle, new Color4(background.X, background.Y, background.Z, background.W));
                        commands.ClearDepthStencilView(state.DefaultDepth.Handle, ClearFlags.Depth | (state.DefaultDepth.Format == Format.D24_UNorm_S8_UInt ? ClearFlags.Stencil : 0), 1, 0);
                    }
                    state.Frame = new(sourceFrame.Surface, sourceFrame.Outline, sourceFrame.OutlineOptions,
                        sourceOptions with { CameraOverride = camera with { ProjectionJitterPixels = camera.ProjectionJitterPixels + SpatialSampling.JitterPixels(state.SpatialSamples, sample) } },
                        sourceFrame.Materials, sourceFrame.Lighting, sourceFrame.EditorOverlay);
                    commands.SetDescriptorHeaps(state.SrvHeap);
                    RecordSkyBackgroundIfNeeded(state, state.Output, state.DefaultDepth, state.Frame);
                    RecordSceneTimed(state, sample);
                    var sampleColor = state.SsaoActive ? RunSsao(state, state.Output, state.DefaultDepth, state.Frame, reuseAcrossSamples: true) : state.Output;
                    if (state.DepthRimActive) sampleColor = RunDepthRim(state, sampleColor, state.DefaultDepth, state.Frame, reuseAcrossSamples: true);
                    accumulation.Accumulate(state.Context, sampleColor, sample);
                    Recorded(state, "ssaa:accumulate", sampleColor, state.DefaultDepth);
                }
                state.Frame = sourceFrame;
                state.Output = accumulation.Resolve(state.Context);
                state.SpatialResolveDrawCalls = 1;
                Recorded(state, "ssaa:resolve", state.Output, state.DefaultDepth);
                targetRecorder.Add(state.Output.Name, state.Width, state.Height, state.Output.Format);
            }
        }
    }

    private void RecordModernV2Pipeline(FrameExecutionState state)
    {
        long allocatedStart = GC.GetAllocatedBytesForCurrentThread();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            originalRecorder.ResetNativeLightStatistics();
            var v2 = GetOrCreateModernV2Renderer();

            ModernV2.ModernV2HdrUpscaleCallback? hdrUpscaleOrTaa = null;
            if (state.NativeTaa)
            {
                hdrUpscaleOrTaa = (hdrColor, inputs) =>
                {
                    long aaStart = System.Diagnostics.Stopwatch.GetTimestamp();
                    var taaRes = (nativeTaaPass ??= new(runtime, cache)).RecordDirect(
                        state.Context, hdrColor, inputs.Depth, Format.R32_Float, inputs.MotionVectors, inputs.ReactiveMask,
                        state.TaaJitter, state.TaaReset);
                    Recorded(state, "modern-v2:taa-hdr", taaRes.Output, state.DefaultDepth);
                    targetRecorder.Add(taaRes.Output);
                    state.AntialiasingDrawCalls = 1;
                    state.AntialiasingMilliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(aaStart).TotalMilliseconds;
                    var result = taaRes.Output;
                    if (state.UseRenderScale && (result.Width != state.DisplayWidth || result.Height != state.DisplayHeight))
                    {
                        result = (renderScalePass ??= new(runtime, cache)).Record(state.Context, result, state.DisplayWidth, state.DisplayHeight);
                        Recorded(state, "modern-v2:render-scale-hdr", result, state.DefaultDepth);
                        targetRecorder.Add(result);
                        state.UpscalingDrawCalls = 1;
                    }
                    return result;
                };
            }
            else if (state.Temporal)
            {
                hdrUpscaleOrTaa = (hdrColor, inputs) =>
                {
                    var camera = state.Frame.Options?.CameraOverride ?? state.Frame.Surface.Snapshot.Camera;
                    var tu = state.TemporalUpscaling!;
                    bool xess = tu.Mode == D3D12TemporalUpscalingMode.XeSs;
                    bool dlss = tu.Mode == D3D12TemporalUpscalingMode.Dlss;
                    var rec = dlss ? dlssTemporalPass!.Record(state.Context, hdrColor, inputs, state.TemporalJitter, tu.FrameTimeMilliseconds, state.TemporalReset)
                        : xess ? xeSsTemporalPass!.Record(state.Context, hdrColor, inputs, state.TemporalJitter, 1, state.TemporalReset)
                        : temporalPass!.Record(state.Context, hdrColor, inputs, state.TemporalJitter, tu.FrameTimeMilliseconds,
                            state.TemporalReset, camera.Near, camera.Far, camera.VerticalFovDegrees!.Value * MathF.PI / 180f);
                    string vendor = dlss ? "dlss" : xess ? "xess" : "fsr";
                    Recorded(state, $"modern-v2:{vendor}-hdr", rec, state.DefaultDepth);
                    targetRecorder.Add(rec);
                    state.UpscalingDrawCalls = 1;
                    return rec;
                };
            }
            else if (state.UseRenderScale && (state.Width != state.DisplayWidth || state.Height != state.DisplayHeight))
            {
                hdrUpscaleOrTaa = (hdrColor, _) =>
                {
                    var scaled = (renderScalePass ??= new(runtime, cache)).Record(state.Context, hdrColor, state.DisplayWidth, state.DisplayHeight);
                    Recorded(state, "modern-v2:render-scale-hdr", scaled, state.DefaultDepth);
                    targetRecorder.Add(scaled);
                    state.UpscalingDrawCalls = 1;
                    return scaled;
                };
            }

            // Modern V2 PostToneMap emits sRGB R8G8B8A8_UNorm directly, or premultiplied sRGB RGBA16F when deferring straight-alpha resolve until after SMAA/FXAA.
            bool deferStraightAlpha = state.StraightAlpha && (state.Upscale || state.Antialiasing is FrameAntialiasing.Smaa1X or FrameAntialiasing.Fxaa);
            D3D12GpuTarget v2DisplayTarget = state.Output;
            if (hdrUpscaleOrTaa is not null && (state.Output.Width != state.DisplayWidth || state.Output.Height != state.DisplayHeight))
            {
                Format dispFormat = deferStraightAlpha ? Format.R16G16B16A16_Float : Format.R8G8B8A8_UNorm;
                var dispRes = runtime.Transients.Resource(state.Context, HeapType.Default,
                    ResourceDescription.Texture2D(dispFormat, (uint)state.DisplayWidth, (uint)state.DisplayHeight,
                        mipLevels: 1, flags: ResourceFlags.AllowRenderTarget),
                    ResourceStates.RenderTarget);
                var dispRtv = runtime.Transients.Heap(new(DescriptorHeapType.RenderTargetView, 1));
                device.CreateRenderTargetView(dispRes, null, dispRtv.GetCPUDescriptorHandleForHeapStart());
                v2DisplayTarget = runtime.Transients.Track(new D3D12GpuTarget(
                    "$v2-display-output", dispRes, dispRtv.GetCPUDescriptorHandleForHeapStart(),
                    state.DisplayWidth, state.DisplayHeight, dispFormat, false));
                targetRecorder.Add(v2DisplayTarget);
            }

            bool hasBeforePostHook = state.PostProcess?.HasActiveAt(D3D12PostProcessHookPoint.BeforePostProcess) == true;
            bool hasBeforeBloomHook = state.PostProcess?.HasActiveAt(D3D12PostProcessHookPoint.BeforeBloom) == true;
            Func<D3D12GpuTarget, D3D12GpuTarget, D3D12GpuTarget>? beforePostHook = hasBeforePostHook
                ? (hdrColor, depth1x) => RunPostProcessHook(state, hdrColor, depth1x, D3D12PostProcessHookPoint.BeforePostProcess)
                : null;
            Func<D3D12GpuTarget, D3D12GpuTarget>? beforeBloomHook = hasBeforeBloomHook
                ? hdrColor => RunPostProcessHook(state, hdrColor, null, D3D12PostProcessHookPoint.BeforeBloom)
                : null;

            if (state.SpatialSamples > 1)
            {
                RecordModernV2SsaaPipeline(state, v2, v2DisplayTarget, hdrUpscaleOrTaa, beforePostHook, beforeBloomHook);
                return;
            }

            var gi = RecordModernV2RayGiIfNeeded(state, sampleIndex: 0);

            var v2Result = v2.Record(
                state.Context,
                state.Frame,
                v2DisplayTarget,
                state.Width,
                state.Height,
                state.Vb,
                state.Ib,
                surfaceStyles: state.SurfaceStyles,
                preparedSky: state.PreparedSky,
                depthRimOptions: state.DepthRim,
                bloomOptions: state.Bloom,
                toneCurveOptions: state.ToneCurve,
                diffusionOptions: state.Diffusion,
                rayGiBuffer: gi?.Indirect,
                rayGiStrength: gi?.Strength ?? 0f,
                msaaSamples: state.MsaaSamples,
                resetVelocityHistory: state.SurfaceStyleChanged || state.TaaReset || state.TemporalReset,
                hdrUpscaleOrTaa: hdrUpscaleOrTaa,
                beforePostProcessHook: beforePostHook,
                beforeBloomHook: beforeBloomHook,
                onChannelRecorded: (channel, target) => Recorded(state, channel, target, state.DefaultDepth),
                pluginStyles: ModernV2PluginStyles,
                deferStraightAlphaUnpremultiply: deferStraightAlpha);

            state.Output = v2Result.DisplaySrgbOutput;
            LastSceneDrawCalls += v2Result.SceneDrawCalls;
            LastPassDrawCalls += v2Result.PostPassDrawCalls;
            ModernV2Statistics = v2Result.Statistics;
            if (v2Result.Statistics.SemanticSsaoActive) state.SsaoPassDrawCalls = 1;
            if (v2Result.Statistics.SemanticDepthRimActive) state.DepthRimPassDrawCalls = 1;
            if (v2Result.Statistics.HdrBloomActive) state.BloomPassDrawCalls = 1;
            state.ToneCurvePassDrawCalls = 1;
        }
        finally
        {
            state.SceneMilliseconds += timer.Elapsed.TotalMilliseconds;
            state.SceneAllocatedBytes += GC.GetAllocatedBytesForCurrentThread() - allocatedStart;
        }
    }

    private D3D12RayGiRenderer.Prepared? RecordModernV2RayGiIfNeeded(FrameExecutionState state, int sampleIndex)
    {
        if (state.EmptyScene || state.RayGiOptions?.Enabled != true)
            return null;
        if (state.GiNextSlot > state.DescriptorCount - 2)
            throw new InvalidOperationException("The GI recording exceeds its frame descriptor reservation.");

        if (D3D12OriginalStyleRenderer.HasSubTexture(state.Frame))
            LastSceneDrawCalls += originalRecorder.PrepareGiFrame(state.Context, state.Frame, state.DefaultDepth.Format,
                state.Vb!, state.Ib!, state.SrvHeap, state.SrvStride, FrameExecutionState.TextureSlots, cache, ref state.PreparedFrame, state.SurfaceStyles);

        rayGiRenderer ??= new(runtime, cache);
        if (state.CaptureLowMemory)
            state.SharedGiWorkspace ??= new(state.Context, state.Width, state.Height);

        var giTargetProxy = (state.Output.Width == state.Width && state.Output.Height == state.Height && state.Output.Format == Format.R8G8B8A8_UNorm)
            ? state.Output
            : new D3D12GpuTarget("$v2-gi-proxy", state.Output.Resource, state.Output.Handle, state.Width, state.Height, Format.R8G8B8A8_UNorm, false);

        var gi = rayGiRenderer.Record(
            state.Context, state.Frame, giTargetProxy, state.DefaultDepth, state.RayGiOptions,
            originalRecorder, state.Vb!, state.Ib!, state.SrvHeap, state.SrvStride,
            FrameExecutionState.TextureSlots, state.GiNextSlot, state.Capture, state.PreparedFrame,
            sampleIndex, state.SpatialSamples, state.SharedGiWorkspace, state.PreparedSky);
        state.GiNextSlot += 2;
        Recorded(state, "modern-v2:ray-gi", giTargetProxy, state.DefaultDepth);
        return gi;
    }

    private void RecordModernV2SsaaPipeline(
        FrameExecutionState state,
        ModernV2.ModernV2Renderer v2,
        D3D12GpuTarget v2DisplayTarget,
        ModernV2.ModernV2HdrUpscaleCallback? hdrUpscaleOrTaa,
        Func<D3D12GpuTarget, D3D12GpuTarget, D3D12GpuTarget>? beforePostHook,
        Func<D3D12GpuTarget, D3D12GpuTarget>? beforeBloomHook)
    {
        var sourceFrame = state.Frame;
        var sourceOptions = sourceFrame.Options!;
        var baseCamera = sourceOptions.CameraOverride ?? state.Scene.Camera;
        int libHitsBefore = runtime.PipelineLibrary.LibraryHits;
        int libStoresBefore = runtime.PipelineLibrary.LibraryStores;

        v2.BeginExternalFrame(state.Scene.Textures.Count, state.SpatialSamples, state.Scene.Materials.Count);

        // Allocate ONE reused FP16 Linear HDR sample target so D3D12SpatialAccumulationPass averages
        // premultiplied linear HDR samples accurately (exact gamma & StraightAlpha!) before ToneMap.
        var ssaaRtvHeap = runtime.Transients.Heap(new(DescriptorHeapType.RenderTargetView, 3));
        int rtvStride = device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);
        D3D12GpuTarget AllocSsaaTarget(string name, Format fmt, int slot)
        {
            var res = runtime.Transients.Resource(state.Context, HeapType.Default,
                ResourceDescription.Texture2D(fmt, (uint)state.Width, (uint)state.Height, mipLevels: 1, flags: ResourceFlags.AllowRenderTarget),
                ResourceStates.RenderTarget);
            var hRtv = ssaaRtvHeap.GetCPUDescriptorHandleForHeapStart().Offset(slot, rtvStride);
            device.CreateRenderTargetView(res, null, hRtv);
            return runtime.Transients.Track(new D3D12GpuTarget(name, res, hRtv, state.Width, state.Height, fmt, false));
        }

        var sampleHdr = AllocSsaaTarget("$v2-ssaa-sample-hdr", Format.R16G16B16A16_Float, 0);
        var sampleDepthR32 = beforePostHook is not null ? AllocSsaaTarget("$v2-ssaa-depth-r32", Format.R32_Float, 1) : null;
        var sampleSemantic = state.BloomActive ? AllocSsaaTarget("$v2-ssaa-semantic", Format.R8G8B8A8_UNorm, 2) : null;

        var accumulation = (spatialPass ??= new(runtime, cache)).Begin(
            state.Context, state.Width, state.Height, state.SpatialSamples, Format.R16G16B16A16_Float);

        int totalSceneDraws = 0;
        int totalPostDraws = 0;
        bool pcsmActive = false, hairDepthActive = false, eyeOverHairActive = false, smoothOutlineActive = false;
        bool contactShadowActive = false, ssaoActive = false, depthRimActive = false;
        int csmCascadeCount = 0;
        ModernV2.RenderGraph.RgExecutionStatistics? combinedRg = null;

        try
        {
            for (int sample = 0; sample < state.SpatialSamples; sample++)
            {
                state.Frame = new(sourceFrame.Surface, sourceFrame.Outline, sourceFrame.OutlineOptions,
                    sourceOptions with { CameraOverride = baseCamera with { ProjectionJitterPixels = baseCamera.ProjectionJitterPixels + SpatialSampling.JitterPixels(state.SpatialSamples, sample) } },
                    sourceFrame.Materials, sourceFrame.Lighting, sourceFrame.EditorOverlay);

                var gi = RecordModernV2RayGiIfNeeded(state, sampleIndex: sample);
                var sampleRes = v2.RecordSsaaSampleHdr(
                    state.Context,
                    state.Frame,
                    sampleHdr,
                    sample == 0 ? sampleDepthR32 : null,
                    sample == 0 ? sampleSemantic : null,
                    state.Vb,
                    state.Ib,
                    msaaSamples: state.MsaaSamples,
                    rayGiBuffer: gi?.Indirect,
                    rayGiStrength: gi?.Strength ?? 0f,
                    surfaceStyles: state.SurfaceStyles,
                    preparedSky: state.PreparedSky,
                    depthRimOptions: state.DepthRim,
                    resetVelocityHistory: state.SurfaceStyleChanged || sample == 0,
                    recordPendingVelocity: sample == 0,
                    pluginStyles: ModernV2PluginStyles);

                accumulation.Accumulate(state.Context, sampleHdr, sample);
                Recorded(state, "modern-v2:ssaa-accumulate", sampleHdr, state.DefaultDepth);

                totalSceneDraws += sampleRes.SceneDrawCalls;
                totalPostDraws += sampleRes.PostPassDrawCalls;
                pcsmActive |= sampleRes.PcsmActive;
                csmCascadeCount = Math.Max(csmCascadeCount, sampleRes.CsmCascadeCount);
                hairDepthActive |= sampleRes.HairDepthPrePassActive;
                eyeOverHairActive |= sampleRes.EyeOverHairStencilActive;
                smoothOutlineActive |= sampleRes.SmoothNormalOutlineActive;
                contactShadowActive |= sampleRes.ContactShadowActive;
                ssaoActive |= sampleRes.SemanticSsaoActive;
                depthRimActive |= sampleRes.SemanticDepthRimActive;
                combinedRg = combinedRg is null
                    ? sampleRes.RenderGraph
                    : ModernV2.ModernV2Renderer.CombineRenderGraphStatistics(combinedRg, sampleRes.RenderGraph);
            }
        }
        finally
        {
            state.Frame = sourceFrame;
        }

        var currentHdr = accumulation.Resolve(state.Context);
        state.SpatialResolveDrawCalls = 1;
        Recorded(state, "modern-v2:ssaa-resolve", currentHdr, state.DefaultDepth);
        targetRecorder.Add(currentHdr);

        if (beforePostHook is not null)
            currentHdr = beforePostHook(currentHdr, sampleDepthR32!);

        if (hdrUpscaleOrTaa is not null)
        {
            // RenderScale >1x/<1x linear HDR down/upsampling on resolved SSAA HDR image.
            var dummyInputs = new D3D12TemporalInputs(state.DefaultDepth.Resource, state.DefaultDepth.Resource, state.Width, state.Height);
            currentHdr = hdrUpscaleOrTaa(currentHdr, dummyInputs);
        }

        if (beforeBloomHook is not null)
            currentHdr = beforeBloomHook(currentHdr);

        bool deferStraightAlpha = state.StraightAlpha && (state.Upscale || state.Antialiasing is FrameAntialiasing.Smaa1X or FrameAntialiasing.Fxaa);
        var (displayPostDraws, displayRg) = v2.RecordDisplayPostAndToneMap(
            state.Context, state.Frame, currentHdr, sampleSemantic, v2DisplayTarget,
            state.Bloom, state.ToneCurve, state.Diffusion, deferStraightAlphaUnpremultiply: deferStraightAlpha);
        totalPostDraws += displayPostDraws;
        combinedRg = combinedRg is null
            ? displayRg
            : ModernV2.ModernV2Renderer.CombineRenderGraphStatistics(combinedRg, displayRg);

        Recorded(state, "modern-v2:tonemap-srgb", v2DisplayTarget, state.DefaultDepth);

        var v2Opts = state.Frame.Options?.ModernV2 ?? ModernV2Options.Default;
        var stats = new ModernV2.ModernV2FrameStatistics(
            Active: true,
            UsedV1Fallback: false,
            FallbackReason: null,
            ToneMappingMode: v2Opts.ToneMapping,
            PcsmActive: pcsmActive,
            CsmCascadeCount: csmCascadeCount,
            HairDepthPrePassActive: hairDepthActive,
            EyeOverHairStencilActive: eyeOverHairActive,
            SmoothNormalOutlineActive: smoothOutlineActive,
            ContactShadowActive: contactShadowActive,
            SemanticSsaoActive: ssaoActive,
            SemanticDepthRimActive: depthRimActive,
            HdrBloomActive: state.BloomActive,
            SceneDrawCalls: totalSceneDraws,
            PostPassDrawCalls: totalPostDraws,
            RenderGraph: combinedRg,
            PipelineLibraryHits: runtime.PipelineLibrary.LibraryHits - libHitsBefore,
            PipelineLibraryStores: runtime.PipelineLibrary.LibraryStores - libStoresBefore);

        v2.PublishExternalStatistics(stats);
        state.Output = v2DisplayTarget;
        LastSceneDrawCalls += totalSceneDraws;
        LastPassDrawCalls += totalPostDraws;
        ModernV2Statistics = stats;
        if (ssaoActive) state.SsaoPassDrawCalls = 1;
        if (depthRimActive) state.DepthRimPassDrawCalls = 1;
        if (state.BloomActive) state.BloomPassDrawCalls = 1;
        state.ToneCurvePassDrawCalls = 1;
    }

    private void RecordPostProcessAndOverlayPasses(FrameExecutionState state)
    {
        if (state.ModernV2Active)
        {
            RecordModernV2PostTonemapLdrPasses(state);
            return;
        }
        state.Output = RunPostProcessHook(state, state.Output, state.SceneDepth1x, D3D12PostProcessHookPoint.BeforePostProcess);
        if (state.Antialiasing == FrameAntialiasing.Smaa1X)
        {
            long antialiasingStart = System.Diagnostics.Stopwatch.GetTimestamp();
            var aa = (smaaPass ??= new(runtime, cache)).Record(state.Context, state.Output, state.SmaaQuality, alphaCoverage: state.StraightAlpha);
            Recorded(state, "smaa:edges", aa.Edges, state.DefaultDepth);
            Recorded(state, "smaa:weights", aa.Weights, state.DefaultDepth);
            Recorded(state, "smaa:neighborhood", aa.Output, state.DefaultDepth);
            targetRecorder.Add(aa.Edges);
            targetRecorder.Add(aa.Weights);
            targetRecorder.Add(aa.Output);
            state.Output = aa.Output; state.AntialiasingDrawCalls = 3;
            state.AntialiasingMilliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(antialiasingStart).TotalMilliseconds;
        }
        else if (state.Antialiasing == FrameAntialiasing.Fxaa)
        {
            long antialiasingStart = System.Diagnostics.Stopwatch.GetTimestamp();
            var fxaaOut = (fxaaPass ??= new(runtime, cache)).Record(state.Context, state.Output, alphaCoverage: state.StraightAlpha);
            Recorded(state, "fxaa:apply", fxaaOut, state.DefaultDepth);
            targetRecorder.Add(fxaaOut);
            state.Output = fxaaOut; state.AntialiasingDrawCalls = 1;
            state.AntialiasingMilliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(antialiasingStart).TotalMilliseconds;
        }
        else if (state.NativeTaa)
        {
            long antialiasingStart = System.Diagnostics.Stopwatch.GetTimestamp();
            var currentTaaFrame = state.Frame;
            var prevTaaFrame = state.TaaReset ? currentTaaFrame : nativeTaaHistory.Previous!;
            var skinningForTaa = (currentTaaFrame.Surface.Snapshot.HasDeferredDeformation || prevTaaFrame.Surface.Snapshot.HasDeferredDeformation)
                ? cache.GpuSkinning : null;
            var coverage = (temporalInputs ??= new(runtime)).Record(state.Context, currentTaaFrame, prevTaaFrame, state.Width, state.Height, state.PreparedFrame, skinningForTaa, state.Vb);
            var taaResult = (nativeTaaPass ??= new(runtime, cache)).Record(state.Context, state.Output, coverage, state.TaaJitter, state.TaaReset);
            Recorded(state, "taa:resolve", taaResult.Output, state.DefaultDepth);
            targetRecorder.Add(taaResult.Output);
            state.Output = taaResult.Output; state.AntialiasingDrawCalls = 1;
            state.AntialiasingMilliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(antialiasingStart).TotalMilliseconds;
        }
        if (state.Upscale)
        {
            var reconstructed = (fsr1Pass ??= new(runtime, cache)).Record(state.Context, state.Output, state.DisplayWidth, state.DisplayHeight, state.Upscaling);
            Recorded(state, "fsr1:easu", reconstructed.Easu, state.DefaultDepth);
            targetRecorder.Add(reconstructed.Easu);
            if (reconstructed.Rcas is { } rcas)
            {
                Recorded(state, "fsr1:rcas", rcas, state.DefaultDepth);
                targetRecorder.Add(rcas);
            }
            state.Output = reconstructed.Output; state.UpscalingDrawCalls = state.Upscaling.EnableRcas ? 2 : 1;
        }
        if (state.Temporal)
        {
            var currentFrame = state.Frame;
            var prevTemporalFrame = state.TemporalReset ? currentFrame : temporalHistory.Previous!;
            var skinningForTemporal = (currentFrame.Surface.Snapshot.HasDeferredDeformation || prevTemporalFrame.Surface.Snapshot.HasDeferredDeformation)
                ? cache.GpuSkinning : null;
            var coverage = (temporalInputs ??= new(runtime)).Record(state.Context, currentFrame, prevTemporalFrame, state.Width, state.Height, state.PreparedFrame, skinningForTemporal, state.Vb);
            var transfer = temporalColor ??= new(runtime, cache);
            var linear = transfer.Decode(state.Context, state.Output);
            var camera = currentFrame.Options?.CameraOverride ?? currentFrame.Surface.Snapshot.Camera;
            var temporalUpscaling = state.TemporalUpscaling!;
            bool xess = temporalUpscaling.Mode == D3D12TemporalUpscalingMode.XeSs;
            bool dlss = temporalUpscaling.Mode == D3D12TemporalUpscalingMode.Dlss;
            var reconstructed = dlss ? dlssTemporalPass!.Record(state.Context, linear, coverage, state.TemporalJitter, temporalUpscaling.FrameTimeMilliseconds, state.TemporalReset)
                : xess ? xeSsTemporalPass!.Record(state.Context, linear, coverage, state.TemporalJitter, 1, state.TemporalReset)
                : temporalPass!.Record(state.Context, linear, coverage, state.TemporalJitter, temporalUpscaling.FrameTimeMilliseconds,
                    state.TemporalReset, camera.Near, camera.Far, camera.VerticalFovDegrees!.Value * MathF.PI / 180);
            state.Output = transfer.Encode(state.Context, reconstructed);
            string vendor = dlss ? "dlss" : xess ? "xess" : "fsr";
            Recorded(state, vendor + ":decode", linear, state.DefaultDepth);
            Recorded(state, vendor + ":temporal", reconstructed, state.DefaultDepth);
            Recorded(state, vendor + ":encode", state.Output, state.DefaultDepth);
            targetRecorder.Add(linear);
            targetRecorder.Add(reconstructed);
            targetRecorder.Add(state.Output);
            state.UpscalingDrawCalls = 2;
        }
        if (state.UseRenderScale && (state.Output.Width != state.DisplayWidth || state.Output.Height != state.DisplayHeight))
        {
            state.Output = (renderScalePass ??= new(runtime, cache)).Record(state.Context, state.Output, state.DisplayWidth, state.DisplayHeight);
            Recorded(state, "render-scale", state.Output, state.DefaultDepth);
            targetRecorder.Add(state.Output);
            state.UpscalingDrawCalls = 1;
        }
        if (state.DiffusionActive)
        {
            var filtered = (diffusionPass ??= new(runtime, cache)).Record(state.Context, state.Output, state.Diffusion!);
            Recorded(state, "diffusion:x", filtered.Horizontal, state.DefaultDepth);
            Recorded(state, "diffusion:y", filtered.Output, state.DefaultDepth);
            targetRecorder.Add(filtered.Horizontal);
            targetRecorder.Add(filtered.Output);
            state.Output = filtered.Output; LastPassDrawCalls += 2;
        }
        state.Output = RunPostProcessHook(state, state.Output, null, D3D12PostProcessHookPoint.BeforeBloom);
        if (state.BloomActive)
        {
            var bloomResult = (bloomPass ??= new(runtime, cache)).Record(state.Context, state.Output, state.Bloom!);
            Recorded(state, "bloom:composite", bloomResult.Output, state.DefaultDepth);
            targetRecorder.Add(bloomResult.Output);
            state.Output = bloomResult.Output;
            state.BloomPassDrawCalls += bloomResult.DrawCalls;
            LastPassDrawCalls += bloomResult.DrawCalls;
        }
        if (state.StraightAlpha)
        {
            state.Output = (alphaResolvePass ??= new(runtime, cache)).Record(state.Context, state.Output);
            LastPassDrawCalls++; Recorded(state, "alpha:straight", state.Output, state.DefaultDepth);
            targetRecorder.Add(state.Output);
        }
        if (state.ToneCurveActive)
        {
            state.Output = (toneCurvePass ??= new(runtime, cache)).Record(state.Context, state.Output, state.ToneCurve!);
            state.ToneCurvePassDrawCalls++;
            LastPassDrawCalls++;
            Recorded(state, "tone-curve:apply", state.Output, state.DefaultDepth);
            targetRecorder.Add(state.Output);
        }
        state.Output = RunPostProcessHook(state, state.Output, null, D3D12PostProcessHookPoint.AfterToneCurve);
        if (state.Sharpening is { IsActive: true } sharpening)
        {
            state.Output = (rcasPass ??= new(runtime, cache)).Record(state.Context, state.Output, sharpening, alphaCoverage: state.StraightAlpha);
            state.SharpeningPassDrawCalls = 1; LastPassDrawCalls++;
            Recorded(state, "sharpening:rcas", state.Output, state.DefaultDepth);
            targetRecorder.Add(state.Output);
        }
        if (state.ExposureEv != 0)
        {
            state.Output = (exposurePass ??= new(runtime, cache)).Record(state.Context, state.Output, state.ExposureEv);
            LastPassDrawCalls++; Recorded(state, "lighting:exposure", state.Output, state.DefaultDepth);
            targetRecorder.Add(state.Output);
        }
        state.Output = RunPostProcessHook(state, state.Output, null, D3D12PostProcessHookPoint.FinalOutput);
        RecordEditorOverlayIfNeeded(state);
    }

    private void RecordModernV2PostTonemapLdrPasses(FrameExecutionState state)
    {
        // Modern V2 already ran Linear HDR Sky -> Geometry -> Shadows -> Semantic SSAO/ContactShadow/DepthRim ->
        // Linear HDR TAA/FSR2/XeSS/DLSS/RenderScale -> Linear HDR Diffusion/Bloom -> Exposure -> Color-Preserving ToneMapping -> sRGB.
        // Remaining LDR post-tonemap order: optional FSR1 -> optional LDR SMAA/FXAA -> AfterToneCurve hook -> RCAS -> FinalOutput -> Editor Overlay.
        // When FSR1 or LDR SMAA/FXAA run after ToneMap under StraightAlpha, PostToneMap keeps premultiplied sRGB
        // so edge AA blends cleanly without dark halo fringes, then alphaResolvePass performs a single straight unpremultiply.
        bool ranPreResolveLdr = false;
        if (state.Upscale)
        {
            var reconstructed = (fsr1Pass ??= new(runtime, cache)).Record(state.Context, state.Output, state.DisplayWidth, state.DisplayHeight, state.Upscaling);
            Recorded(state, "fsr1:easu", reconstructed.Easu, state.DefaultDepth);
            targetRecorder.Add(reconstructed.Easu);
            if (reconstructed.Rcas is { } rcas)
            {
                Recorded(state, "fsr1:rcas", rcas, state.DefaultDepth);
                targetRecorder.Add(rcas);
            }
            state.Output = reconstructed.Output; state.UpscalingDrawCalls = state.Upscaling.EnableRcas ? 2 : 1;
            ranPreResolveLdr = true;
        }
        if (state.Antialiasing == FrameAntialiasing.Smaa1X)
        {
            long antialiasingStart = System.Diagnostics.Stopwatch.GetTimestamp();
            var aa = (smaaPass ??= new(runtime, cache)).Record(state.Context, state.Output, state.SmaaQuality, alphaCoverage: state.StraightAlpha);
            Recorded(state, "smaa:edges", aa.Edges, state.DefaultDepth);
            Recorded(state, "smaa:weights", aa.Weights, state.DefaultDepth);
            Recorded(state, "smaa:neighborhood", aa.Output, state.DefaultDepth);
            targetRecorder.Add(aa.Edges);
            targetRecorder.Add(aa.Weights);
            targetRecorder.Add(aa.Output);
            state.Output = aa.Output; state.AntialiasingDrawCalls = 3;
            state.AntialiasingMilliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(antialiasingStart).TotalMilliseconds;
            ranPreResolveLdr = true;
        }
        else if (state.Antialiasing == FrameAntialiasing.Fxaa)
        {
            long antialiasingStart = System.Diagnostics.Stopwatch.GetTimestamp();
            var fxaaOut = (fxaaPass ??= new(runtime, cache)).Record(state.Context, state.Output, alphaCoverage: state.StraightAlpha);
            Recorded(state, "fxaa:apply", fxaaOut, state.DefaultDepth);
            targetRecorder.Add(fxaaOut);
            state.Output = fxaaOut; state.AntialiasingDrawCalls = 1;
            state.AntialiasingMilliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(antialiasingStart).TotalMilliseconds;
            ranPreResolveLdr = true;
        }
        if (state.StraightAlpha && ranPreResolveLdr)
        {
            state.Output = (alphaResolvePass ??= new(runtime, cache)).Record(state.Context, state.Output);
            LastPassDrawCalls++; Recorded(state, "alpha:straight", state.Output, state.DefaultDepth);
            targetRecorder.Add(state.Output);
        }
        state.Output = RunPostProcessHook(state, state.Output, null, D3D12PostProcessHookPoint.AfterToneCurve);
        if (state.Sharpening is { IsActive: true } sharpening)
        {
            state.Output = (rcasPass ??= new(runtime, cache)).Record(state.Context, state.Output, sharpening, alphaCoverage: state.StraightAlpha);
            state.SharpeningPassDrawCalls = 1; LastPassDrawCalls++;
            Recorded(state, "sharpening:rcas", state.Output, state.DefaultDepth);
            targetRecorder.Add(state.Output);
        }
        state.Output = RunPostProcessHook(state, state.Output, null, D3D12PostProcessHookPoint.FinalOutput);
        RecordEditorOverlayIfNeeded(state);
    }

    private void RecordEditorOverlayIfNeeded(FrameExecutionState state)
    {
        if (!state.Capture && state.Frame.EditorOverlay is { Lines.Count: > 0 } overlay)
        {
            D3D12GpuTarget? guideDepth = null;
            if (overlay.Lines.Any(line => line.DeviceDepth is not null))
            {
                long visibilityAllocatedStart = GC.GetAllocatedBytesForCurrentThread();
                long visibilityStart = System.Diagnostics.Stopwatch.GetTimestamp();
                // Scene depth can be render-sized or jittered by the final SSAA/temporal sample.
                // Reuse exact character alpha/culling coverage at output resolution, without jitter.
                if (state.ModernV2Active && state.PreparedFrame is null && !state.EmptyScene
                    && D3D12OriginalStyleRenderer.HasSubTexture(state.Frame)
                    && state.Frame.Options?.SelfShadow?.Generate == true)
                {
                    LastSceneDrawCalls += originalRecorder.PrepareGiFrame(
                        state.Context, state.Frame, state.DefaultDepth.Format,
                        state.Vb!, state.Ib!, cache, ref state.PreparedFrame);
                }
                var editorGeometry = state.EmptyScene ? null : originalRecorder.BorrowEditorGeometry(state.Context, state.Frame, state.Vb!, state.Ib!, cache);
                guideDepth = (temporalInputs ??= new(runtime)).RecordEditorVisibility(state.Context, state.Frame, state.Output.Width, state.Output.Height, state.PreparedFrame, editorGeometry);
                Recorded(state, "editor:world-guide-depth", state.Output, guideDepth);
                targetRecorder.Add(guideDepth);
                state.EditorVisibilityMilliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(visibilityStart).TotalMilliseconds;
                state.EditorVisibilityAllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - visibilityAllocatedStart;
            }
            long overlayStart = System.Diagnostics.Stopwatch.GetTimestamp();
            EditorOverlayDrawCalls = (lightGizmoPass ??= new(runtime, cache)).Record(state.Context, state.Output, overlay, guideDepth);
            if (guideDepth is not null) Recorded(state, "editor:world-guides", state.Output, guideDepth);
            if (overlay.Lines.Any(line => line.DeviceDepth is null)) Recorded(state, "editor:selection-overlay", state.Output, state.DefaultDepth);
            state.EditorOverlayMilliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(overlayStart).TotalMilliseconds;
        }
    }

    private RenderedFrame SubmitAndFinalizeFrame(FrameExecutionState state)
    {
        commands.UnsetRenderTargets(); Transition(state.Output, ResourceStates.CopySource);
        byte[] rgba = [];
        ID3D12Resource? readback = null; ulong bytes = 0; var footprints = new PlacedSubresourceFootPrint[1];
        if (state.Capture)
        {
            var rowCounts = new int[1]; var rowSizes = new ulong[1];
            device.GetCopyableFootprints(state.Output.Resource.Description, 0, 1, 0, footprints, rowCounts, rowSizes, out bytes);
            readback = runtime.Transients.Resource(state.Context, HeapType.Readback, ResourceDescription.Buffer(bytes), ResourceStates.CopyDest);
            commands.CopyTextureRegion(new TextureCopyLocation(readback, footprints[0]), 0, 0, 0, new TextureCopyLocation(state.Output.Resource, 0));
            LastReadbackCount++; runtime.Readbacks++;
            int diagnosticReadbacks = rayGiRenderer?.DiagnosticReadbackCount ?? 0; LastReadbackCount += diagnosticReadbacks; runtime.Readbacks += diagnosticReadbacks;
        }
        long appendPresentStart = System.Diagnostics.Stopwatch.GetTimestamp();
        state.AppendPresent?.Invoke(state.Context, state.Output);
        state.AppendPresentMilliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(appendPresentStart).TotalMilliseconds;
        if (D3D12RayGiRenderer.IsTemporalEnabled(state.RayGiOptions)) rayGiRenderer?.ValidatePendingFrame();
        double recordMilliseconds = state.RecordTimer.Elapsed.TotalMilliseconds - runtime.LastSlotWaitMilliseconds;
        long recordAllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - state.RecordAllocatedStart;
        var submitTimer = System.Diagnostics.Stopwatch.StartNew(); var completion = runtime.Submit(); LastSubmissionCount++; state.SubmitMilliseconds = submitTimer.Elapsed.TotalMilliseconds;
        lastSubmittedSurfaceStyles = state.SurfaceStyles;
        lastSubmittedModernV2PluginStyles = state.ModernV2Active ? ModernV2PluginStyles : null;
        if (D3D12RayGiRenderer.IsTemporalEnabled(state.RayGiOptions)) rayGiRenderer?.CommitFrame();
        else rayGiRenderer?.InvalidateTemporalHistory("ModeChanged");
        if (state.PathTracing) pathTracingRenderer?.CommitFrame();
        else pathTracingRenderer?.InvalidateHistory("ModeChanged");
        if (state.ModernV2Active) TryGetModernV2Renderer()?.CommitFrame();
        else
        {
            TryGetModernV2Renderer()?.InvalidateHistory();
            if (state.ModernV2Requested)
            {
                ModernV2Statistics = new ModernV2.ModernV2FrameStatistics(
                    Active: false, UsedV1Fallback: true, FallbackReason: state.ModernV2FallbackReason,
                    ToneMappingMode: (state.Frame.Options?.ModernV2 ?? ModernV2Options.Default).ToneMapping,
                    PcsmActive: false, CsmCascadeCount: 0, HairDepthPrePassActive: false,
                    EyeOverHairStencilActive: false, SmoothNormalOutlineActive: false, ContactShadowActive: false,
                    SemanticSsaoActive: false, SemanticDepthRimActive: false, HdrBloomActive: false,
                    SceneDrawCalls: LastSceneDrawCalls, PostPassDrawCalls: LastPassDrawCalls,
                    RenderGraph: null, PipelineLibraryHits: 0, PipelineLibraryStores: 0);
            }
            else
            {
                ModernV2Statistics = null;
            }
        }
        var temporalUpscaling = state.TemporalUpscaling!;
        if (state.NativeTaa)
        {
            nativeTaaHistory.Commit(state.Frame, temporalUpscaling, state.TaaPhase, FrameExecutionState.TaaPhaseCount, state.HistoryRayGiOptions);
            nativeTaaPass?.CommitHistory(completion);
            lastSubmittedNativeTaaSurfaceStyles = state.SurfaceStyles;
            lastSubmittedNativeTaaModernV2PluginStyles = state.ModernV2Active ? ModernV2PluginStyles : null;
            LastNativeTaaResetReason = state.TaaResetReason;
        }
        if (state.Temporal)
        {
            temporalHistory.Commit(state.Frame, temporalUpscaling, state.TemporalPhase, state.TemporalPhaseCount, state.HistoryRayGiOptions);
            bool xess = temporalUpscaling.Mode == D3D12TemporalUpscalingMode.XeSs;
            bool dlss = temporalUpscaling.Mode == D3D12TemporalUpscalingMode.Dlss;
            TemporalUpscalingStatistics = new(dlss ? "DLSS " + dlssTemporalPass!.DeviceQuery.ComponentFileVersion
                    : xess ? "XeSS " + xeSsTemporalPass!.DeviceQuery.RuntimeVersion : temporalPass!.ProviderName,
                xess || dlss ? 0 : temporalPass!.ProviderId, dlss ? dlssTemporalPass!.LastReset : xess ? xeSsTemporalPass!.LastReset : temporalPass!.LastReset,
                temporalHistory.SubmittedFrames, state.TemporalPhase, state.TemporalJitter, state.Width, state.Height, state.DisplayWidth, state.DisplayHeight)
                { ResetReason = state.TemporalResetReason, Mode = temporalUpscaling.Mode, XeSsDeviceQuery = xess ? xeSsTemporalPass!.DeviceQuery : null,
                    DlssDeviceQuery = dlss ? dlssTemporalPass!.DeviceQuery : null };
        }
        if (state.Capture)
        {
            runtime.Wait(completion); var pixels = state.Destination ?? (rgba = new byte[checked(state.DisplayWidth * state.DisplayHeight * 4)]); var data = readback!.Map<byte>(0, checked((int)bytes));
            try { for (int y = 0; y < state.DisplayHeight; y++) data.Slice(y * footprints[0].Footprint.RowPitch, state.DisplayWidth * 4).CopyTo(pixels.Span.Slice(y * state.DisplayWidth * 4, state.DisplayWidth * 4)); }
            finally { readback.Unmap(0); }
            rayGiRenderer?.CompleteDiagnosticCapture();
        }
        Statistics = runtime.Statistics(LastSceneDrawCalls, LastPassDrawCalls, LastReadbackCount, LastSubmissionCount) with
        {
            CachedResources = cache.LiveResourceCount,
            RecordCpuMilliseconds = recordMilliseconds,
            GeometryCacheMilliseconds = state.GeometryMilliseconds,
            TextureBindingMilliseconds = state.TextureMilliseconds,
            TextureDescriptorWrites = state.DescriptorWrites,
            TextureDescriptorSkips = state.DescriptorSkips,
            SceneRecordMilliseconds = state.SceneMilliseconds,
            SubmitCpuMilliseconds = state.SubmitMilliseconds,
            SceneRecordCpu = originalRecorder.SceneRecordCpuStatistics,
            BeginFrameCpuMilliseconds = state.BeginFrameMilliseconds,
            FrameTargetMilliseconds = state.FrameTargetMilliseconds,
            AntialiasingCpuMilliseconds = state.AntialiasingMilliseconds,
            EditorVisibilityCpuMilliseconds = state.EditorVisibilityMilliseconds,
            EditorOverlayCpuMilliseconds = state.EditorOverlayMilliseconds,
            AppendPresentCpuMilliseconds = state.AppendPresentMilliseconds,
            RecordAllocatedBytes = recordAllocatedBytes,
            SceneRecordAllocatedBytes = state.SceneAllocatedBytes,
            EditorVisibilityAllocatedBytes = state.EditorVisibilityAllocatedBytes,
            Antialiasing = state.Antialiasing,
            AntialiasingPassDrawCalls = state.AntialiasingDrawCalls,
            MsaaSampleCount = state.MsaaSamples,
            AnisotropicFiltering = state.Frame.Options?.AnisotropicFiltering ?? 1,
            ShadowFilter = state.EffectiveShadowFilter,
            ScreenSpaceAoPassDrawCalls = state.SsaoPassDrawCalls,
            DepthRimPassDrawCalls = state.DepthRimPassDrawCalls,
            BloomPassDrawCalls = state.BloomPassDrawCalls,
            ToneCurvePassDrawCalls = state.ToneCurvePassDrawCalls,
            SharpeningPassDrawCalls = state.SharpeningPassDrawCalls,
            PluginPostProcessDrawCalls = state.PluginPostProcessDrawCalls,
            SkyBackgroundDrawCalls = state.SkyBackgroundDrawCalls,
            SmaaQuality = state.SmaaQuality,
            SpatialSamples = state.SpatialSamples,
            SpatialAccumulationDispatches = state.SpatialSamples > 1 ? state.SpatialSamples : 0,
            SpatialResolveDrawCalls = state.SpatialResolveDrawCalls,
            SpatialUpscaling = state.Upscaling.Mode,
            UpscalingInputWidth = state.Width,
            UpscalingInputHeight = state.Height,
            UpscalingOutputWidth = state.DisplayWidth,
            UpscalingOutputHeight = state.DisplayHeight,
            UpscalingPassDrawCalls = state.UpscalingDrawCalls,
            TemporalGiInFlightFrames = state.TemporalGiAdmission?.Reservation.InFlightFrames ?? 0,
            TemporalGiHistoryGenerations = state.TemporalGiAdmission?.Reservation.HistoryGenerations ?? 0,
            TemporalGiReservationBytes = state.TemporalGiAdmission?.Reservation.InFlightBytes ?? 0,
            TemporalGiAvailableBytes = state.TemporalGiAdmission?.Budget.AvailableBytes ?? 0,
            TemporalGiRetirementMilliseconds = state.TemporalGiAdmission?.RetirementMilliseconds ?? 0,
            CaptureLowMemory = state.CaptureLowMemory,
            CaptureInFlightFrames = CaptureMemoryStatistics?.InFlightFrames ?? 0,
            CaptureRetirementMilliseconds = state.CaptureRetirementMilliseconds,
            TemporalUpscaling = TemporalUpscalingStatistics,
            PipelineMode = state.PipelineMode,
            ClusteredLights = ClusteredLightStatistics,
            PathTracing = PathTracingStatistics
        };
        LastTargets = targetRecorder.Commit();
        LastRecordings = state.RecordingRecords;
        // A pooled final image leaves the pool until the lease is disposed, so later frames cannot overwrite it.
        if (!state.Capture) LastGpuOutput = new(state.DisplayWidth, state.DisplayHeight, runtime.FrameId, Statistics, state.Output.Resource.QueryInterface<ID3D12Resource>(),
            runtime.Transients.Detach(state.Output.Resource));
        return new(state.DisplayWidth, state.DisplayHeight, rgba, "Direct3D12ModernFrame", $"{AdapterName} ({FeatureLevel})",
            LastSceneDrawCalls + LastPassDrawCalls + state.AntialiasingDrawCalls + state.SpatialResolveDrawCalls + state.UpscalingDrawCalls);
    }

    private void CleanupAfterFrame(FrameExecutionState state)
    {
        targetRecorder.ResetStaged();
        if (runtime.IsRecording)
        {
            rayGiRenderer?.AbortFrame();
            rayGiRenderer?.BeginFrame(state.RetainTriangleScratch);
            pathTracingRenderer?.AbortFrame();
            TryGetModernV2Renderer()?.AbortFrame();
            if (state.Temporal) temporalHistory.Invalidate("AbortedFrame");
            if (state.NativeTaa) { nativeTaaHistory.Invalidate("AbortedFrame"); nativeTaaPass?.AbortPending(); lastSubmittedNativeTaaSurfaceStyles = null; lastSubmittedNativeTaaModernV2PluginStyles = null; }
        }
        runtime.Abort();
        if (debugQueue is not null)
        {
            var messages = new List<string>();
            for (ulong i = 0; i < debugQueue.NumStoredMessages; i++) messages.Add(debugQueue.GetMessage(i).ToString());
            LastDebugMessages = messages;
        }
        rendering = false;
    }

    private void Recorded(FrameExecutionState state, string channel, D3D12GpuTarget color, D3D12GpuTarget depth)
        => state.RecordingRecords.Add(new(runtime.FrameId, channel, color.Name, color.Format.ToString(), depth.Format.ToString(), runtime.DeviceIdentity, runtime.CommandListIdentity));

    private void Transition(D3D12GpuTarget t, ResourceStates state)
    { if (t.State != state) { commands.ResourceBarrierTransition(t.Resource, t.State, state); t.State = state; } }

    private void BindTarget(FrameExecutionState state, bool depth)
    {
        commands.UnsetRenderTargets(); Transition(state.Current, ResourceStates.RenderTarget);
        if (depth) { Transition(state.CurrentDepth, ResourceStates.DepthWrite); commands.OMSetRenderTargets(state.Current.Handle, state.CurrentDepth.Handle); }
        else commands.OMSetRenderTargets(state.Current.Handle);
        commands.RSSetViewport(0, 0, state.Current.Width, state.Current.Height, 0, 1);
        commands.RSSetScissorRect(new RawRect(0, 0, state.Current.Width, state.Current.Height));
    }

    private void RecordSceneTimed(FrameExecutionState state, int sampleIndex = 0)
    {
        long allocatedStart = GC.GetAllocatedBytesForCurrentThread();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        originalRecorder.BeginSceneRecordCpu();
        try
        {
            RecordSceneCore(state, sampleIndex);
        }
        finally
        {
            originalRecorder.EndSceneRecordCpu();
            state.SceneMilliseconds += timer.Elapsed.TotalMilliseconds;
            state.SceneAllocatedBytes += GC.GetAllocatedBytesForCurrentThread() - allocatedStart;
        }
    }

    private void RecordSceneCore(FrameExecutionState state, int sampleIndex)
    {
        var frame = state.Frame;
        if (state.PathTracing)
        {
            originalRecorder.ResetNativeLightStatistics();
            (pathTracingRenderer ??= new(runtime, cache)).Record(state.Context, frame, state.Current, state.CurrentDepth, state.Vb, state.Ib, state.Capture, state.PreparedSky, skyEnvironmentPass);
            Recorded(state, "path-tracing", state.Current, state.CurrentDepth);
            var ptOptions = frame.Options?.PathTracing ?? PathTracingOptions.Default;
            if (!state.EmptyScene && ptOptions.ShadingMode == PathTracingShadingMode.PhysicalWithStyledCharacters
                && frame.Materials.Any(flags => !flags.PhysicalStage))
            {
                // The PT resolve supplies the stage color and camera depth. Keep original
                // material indices so native light masks and plugin bindings still match.
                LastSceneDrawCalls += originalRecorder.RecordBorrowed(state.Context, state.Current, state.CurrentDepth, frame, state.Vb!, state.Ib!, state.SrvHeap, state.SrvStride,
                    FrameExecutionState.TextureSlots, cache, ref state.PreparedFrame, surfaceStyles: state.SurfaceStyles, sky: state.PreparedSky, excludePhysicalStage: true);
                Recorded(state, "path-tracing:styled-surfaces", state.Current, state.CurrentDepth);
            }
            else if (!state.EmptyScene && ptOptions.ShadingMode == PathTracingShadingMode.ToonHybrid
                && frame.Outline is not null && frame.OutlineOptions is { Eligible: true, ModelWidth: > 0 })
            {
                LastSceneDrawCalls += originalRecorder.RecordOutlineOnly(state.Context, state.Current, state.CurrentDepth, frame, state.Vb!, state.Ib!, state.SrvHeap, state.SrvStride, FrameExecutionState.TextureSlots, cache, state.SurfaceStyles);
            }
            return;
        }
        // All actors may be hidden. Keep the real cleared GPU target and built-in passes,
        // without allocating empty geometry or tracing hidden surfaces.
        if (state.EmptyScene) { originalRecorder.ResetNativeLightStatistics(); return; }
        if (!state.Current.Initialized || !state.CurrentDepth.Initialized) throw new InvalidOperationException("Scene targets must be explicitly cleared before their first draw.");
        if (state.Current.Format != (state.StraightAlpha ? Format.R16G16B16A16_Float : Format.R8G8B8A8_UNorm)) throw new InvalidOperationException("Scene injection requires the selected scene color target format.");
        if (state.CurrentDepth.Width < state.Current.Width || state.CurrentDepth.Height < state.Current.Height) throw new InvalidOperationException("Scene depth target is smaller than scene color target.");
        // Ground stencil is initialized independently from depth before its first use.
        if (frame.Options?.GroundShadow is { UseStencil: true } && !state.CurrentDepth.StencilInitialized)
        {
            if (state.CurrentDepth.Format != Format.D24_UNorm_S8_UInt) throw new InvalidOperationException("Stencil ground requires D24S8 target.");
            Transition(state.CurrentDepth, ResourceStates.DepthWrite);
            commands.ClearDepthStencilView(state.CurrentDepth.Handle, ClearFlags.Stencil, 1, 0); state.CurrentDepth.StencilInitialized = true;
        }
        BindTarget(state, true);
        Recorded(state, "original-frame", state.Current, state.CurrentDepth);
        D3D12RayGiRenderer.Prepared? gi = null;
        if (state.RayGiOptions?.Enabled == true)
        {
            if (state.GiNextSlot > state.DescriptorCount - 2) throw new InvalidOperationException("The GI recording exceeds its frame descriptor reservation.");
            if (D3D12OriginalStyleRenderer.HasSubTexture(frame))
                LastSceneDrawCalls += originalRecorder.PrepareGiFrame(state.Context, frame, state.CurrentDepth.Format, state.Vb!, state.Ib!, state.SrvHeap, state.SrvStride, FrameExecutionState.TextureSlots, cache, ref state.PreparedFrame, state.SurfaceStyles);
            rayGiRenderer ??= new(runtime, cache);
            if (state.CaptureLowMemory) state.SharedGiWorkspace ??= new(state.Context, state.Current.Width, state.Current.Height);
            gi = rayGiRenderer.Record(state.Context, frame, state.Current, state.CurrentDepth, state.RayGiOptions, originalRecorder, state.Vb!, state.Ib!, state.SrvHeap, state.SrvStride, FrameExecutionState.TextureSlots, state.GiNextSlot, state.Capture, state.PreparedFrame, sampleIndex, state.SpatialSamples, state.SharedGiWorkspace, state.PreparedSky);
            state.GiNextSlot += 2;
        }
        LastSceneDrawCalls += originalRecorder.RecordBorrowed(state.Context, state.Current, state.CurrentDepth, frame, state.Vb!, state.Ib!, state.SrvHeap, state.SrvStride, FrameExecutionState.TextureSlots, cache, ref state.PreparedFrame, gi, state.SurfaceStyles, state.PreparedSky);
    }

    private D3D12GpuTarget RunSsao(FrameExecutionState state, D3D12GpuTarget sceneColor, D3D12GpuTarget sceneDepth1x, OriginalFrameScene activeFrame, bool reuseAcrossSamples = false)
    {
        var activeCamera = activeFrame.Options?.CameraOverride ?? activeFrame.Surface.Snapshot.Camera;
        var ssaoResult = (ssaoPass ??= new(runtime, cache)).Record(state.Context, sceneColor, sceneDepth1x, activeCamera, state.SsaoOptions!, reuseAcrossSamples ? state.SsaoReusable : null);
        if (reuseAcrossSamples && state.SsaoReusable is null) state.SsaoReusable = ssaoResult;
        Recorded(state, "ssao:raw", ssaoResult.RawAo, sceneDepth1x);
        Recorded(state, "ssao:composite", ssaoResult.Output, sceneDepth1x);
        targetRecorder.Add(ssaoResult.RawAo);
        targetRecorder.Add(ssaoResult.Output);
        state.SsaoPassDrawCalls += 2;
        LastPassDrawCalls += 2;
        return ssaoResult.Output;
    }

    private D3D12GpuTarget RunDepthRim(FrameExecutionState state, D3D12GpuTarget sceneColor, D3D12GpuTarget sceneDepth1x, OriginalFrameScene activeFrame, bool reuseAcrossSamples = false)
    {
        var activeCamera = activeFrame.Options?.CameraOverride ?? activeFrame.Surface.Snapshot.Camera;
        var lightDirection = activeFrame.Surface.Snapshot.LightDirection;
        var rimResult = (depthRimPass ??= new(runtime, cache)).Record(
            state.Context, sceneColor, sceneDepth1x, activeCamera, lightDirection, state.DepthRim!, reuseAcrossSamples ? state.DepthRimReusable : null);
        if (reuseAcrossSamples && state.DepthRimReusable is null) state.DepthRimReusable = rimResult;
        Recorded(state, "depth-rim:apply", rimResult, sceneDepth1x);
        targetRecorder.Add(rimResult);
        state.DepthRimPassDrawCalls++;
        LastPassDrawCalls++;
        return rimResult;
    }

    private void RecordSkyBackgroundIfNeeded(FrameExecutionState state, D3D12GpuTarget targetColor, D3D12GpuTarget targetDepth, OriginalFrameScene activeFrame)
    {
        if (!state.PathTracing && state.PreparedSky is { Descriptor.RenderBackground: true } && !(state.StraightAlpha && state.Background.W < 0.999f))
        {
            skyEnvironmentPass!.RecordBackground(state.Context, targetColor, activeFrame, state.PreparedSky);
            state.SkyBackgroundDrawCalls++;
            LastPassDrawCalls++;
            Recorded(state, "sky:background", targetColor, targetDepth);
            commands.SetDescriptorHeaps(state.SrvHeap);
        }
    }

    private D3D12GpuTarget RunPostProcessHook(FrameExecutionState state, D3D12GpuTarget currentColor, D3D12GpuTarget? hookDepth, D3D12PostProcessHookPoint hookPoint)
    {
        if (state.PostProcess is null || !state.PostProcess.HasActiveAt(hookPoint)) return currentColor;
        var next = (postProcessPass ??= new(runtime, cache)).RecordHook(state.Context, state.Frame, currentColor, hookDepth, hookPoint, state.PostProcess, state.StraightAlpha, out int ppDraws,
            (channel, color, depth) => Recorded(state, channel, color, depth), targetRecorder.Add);
        state.PluginPostProcessDrawCalls += ppDraws;
        LastPassDrawCalls += ppDraws;
        return next;
    }
}
