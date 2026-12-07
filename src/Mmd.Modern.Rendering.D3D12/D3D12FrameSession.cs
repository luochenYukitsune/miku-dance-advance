using Mmd.Modern.Core;
using Vortice.Direct3D12;
namespace Mmd.Modern.Rendering.D3D12;

/// <summary>A retained GPU image. Native resources stay inside the rendering assembly; dispose the lease when consumed.
/// A pooled image is not reused by later frames before its lease is disposed.</summary>
public sealed class D3D12FrameOutput:IDisposable
{
    public int Width {get;}
    public int Height {get;}
    public long FrameId {get;}
    public D3D12FrameStatistics Statistics {get;}
    internal ID3D12Resource Resource {get;}
    private readonly Action? release;
    internal D3D12FrameOutput(int width,int height,long frameId,D3D12FrameStatistics statistics,ID3D12Resource resource,Action? release=null)
    {Width=width;Height=height;FrameId=frameId;Statistics=statistics;Resource=resource;this.release=release;}
    private int disposed;
    public void Dispose(){if(Interlocked.Exchange(ref disposed,1)!=0)return;Resource.Dispose();release?.Invoke();}
}

/// <summary>Persistent complete-frame recording session. Render retains GPU output; Capture alone requests CPU pixels.</summary>
public sealed class D3D12FrameSession:IDisposable
{
    internal D3D12GpuRuntime Runtime {get;}
    private readonly D3D12FrameRenderer renderer;
    private readonly object prewarmGate = new();
    private CancellationTokenSource? prewarmCts;
    private Task prewarmTask = Task.CompletedTask;
    private bool disposed;
    public string AdapterName=>Runtime.AdapterName;
    public long AdapterLuid=>Runtime.Device.AdapterLuid;
    public bool IsWarp=>Runtime.IsWarp;
    public bool DebugRequested=>Runtime.DebugRequested;
    public bool DebugLayerEnabled=>Runtime.DebugLayerEnabled;
    public bool DebugInfoQueueAvailable=>Runtime.DebugQueue is not null;
    public D3D12FrameStatistics? Statistics=>renderer.Statistics;
    public D3D12CaptureMemoryStatistics? CaptureMemoryStatistics=>renderer.CaptureMemoryStatistics;
    public D3D12VisibilityStatistics? VisibilityStatistics=>renderer.VisibilityStatistics;
    public D3D12RayGiStatistics? RayGiStatistics=>renderer.RayGiStatistics;
    public D3D12GpuSkinningStatistics? GpuSkinningStatistics=>renderer.GpuSkinningStatistics;
    public D3D12NativeLightStatistics? NativeLightStatistics=>renderer.NativeLightStatistics;
    public D3D12ClusteredLightStatistics? ClusteredLightStatistics=>renderer.ClusteredLightStatistics;
    public D3D12PathTracingStatistics? PathTracingStatistics=>renderer.PathTracingStatistics;
    public ModernV2.ModernV2FrameStatistics? ModernV2Statistics=>renderer.ModernV2Statistics;
    public ModernV2.IModernV2PluginStyleProvider? ModernV2PluginStyles
    {
        get => renderer.ModernV2PluginStyles;
        set => renderer.ModernV2PluginStyles = value;
    }
    public ModernV2.ModernV2CapabilityReport QueryModernV2Capabilities()=>renderer.QueryModernV2Capabilities();
    internal D3D12OriginalStyleRenderer OriginalRecorder=>renderer.OriginalRecorder;
    internal IReadOnlyList<string> LastDebugMessages=>renderer.LastDebugMessages;
    internal bool LastNativeTaaReset=>renderer.LastNativeTaaReset;
    internal int NativeTaaPhase=>renderer.NativeTaaPhase;
    public D3D12TemporalUpscalingStatistics? TemporalUpscalingStatistics=>renderer.TemporalUpscalingStatistics;
    public int EditorOverlayDrawCalls=>renderer.EditorOverlayDrawCalls;
    public string? RayGiBackendIdentity=>renderer.RayGiBackendIdentity;
    public D3D12RayGiCapabilities QueryRayGiCapabilities()=>renderer.QueryRayGiCapabilities();
    public D3D12XeSsDeviceQuery QueryXeSsCapabilities(int displayWidth,int displayHeight,D3D12TemporalUpscalingOptions? options=null)
        =>renderer.QueryXeSsCapabilities(displayWidth,displayHeight,options);
    public D3D12DlssDeviceQuery QueryDlssCapabilities(int displayWidth,int displayHeight,D3D12TemporalUpscalingOptions? options=null)
        =>renderer.QueryDlssCapabilities(displayWidth,displayHeight,options);
    public IReadOnlyList<PostEffectPassRecord> LastPasses=>renderer.LastPasses;
    public IReadOnlyList<PostEffectTargetRecord> LastTargets=>renderer.LastTargets;
    public IReadOnlyList<D3D12RecordingRecord> LastRecordings=>renderer.LastRecordings;
    internal bool IsPipelineLibraryLoadedFromDisk => Runtime.PipelineLibrary.LoadedFromDisk;
    internal int PipelineLibraryHits => Runtime.PipelineLibrary.LibraryHits;
    internal string? PipelineLibraryCachePath => Runtime.PipelineLibrary.CacheFilePath;
    public D3D12FrameSession() : this(null) { }
    internal D3D12FrameSession(string? pipelineCacheDirectory){Runtime=new(pipelineCacheDirectory);renderer=new(Runtime);}
    public D3D12FrameOutput Render(OriginalFrameScene frame,int width,int height,RayGiOptions? rayGiOptions=null,D3D12SpatialUpscalingOptions? upscaling=null,D3D12TemporalUpscalingOptions? temporalUpscaling=null,D3D12SurfaceStyleMap? surfaceStyles=null,D3D12DiffusionOptions? diffusion=null,D3D12SharpeningOptions? sharpening=null,D3D12DepthRimOptions? depthRim=null,D3D12BloomOptions? bloom=null,D3D12ToneCurveOptions? toneCurve=null,D3D12PostProcessStackDescriptor? postProcess=null,D3D12SkyEnvironmentDescriptor? skyEnvironment=null)
        =>renderer.RecordGpu(frame,width,height,CreateRenderOptions(rayGiOptions,upscaling,temporalUpscaling,surfaceStyles,diffusion,captureMemory:null,sharpening,depthRim,bloom,toneCurve,postProcess,skyEnvironment),null);
    public RenderedFrame Capture(OriginalFrameScene frame,int width,int height,RayGiOptions? rayGiOptions=null,D3D12SpatialUpscalingOptions? upscaling=null,D3D12TemporalUpscalingOptions? temporalUpscaling=null,D3D12SurfaceStyleMap? surfaceStyles=null,D3D12DiffusionOptions? diffusion=null,D3D12CaptureMemoryOptions? captureMemory=null,D3D12SharpeningOptions? sharpening=null,D3D12DepthRimOptions? depthRim=null,D3D12BloomOptions? bloom=null,D3D12ToneCurveOptions? toneCurve=null,D3D12PostProcessStackDescriptor? postProcess=null,D3D12SkyEnvironmentDescriptor? skyEnvironment=null)
        =>renderer.Render(frame,width,height,CreateRenderOptions(rayGiOptions,upscaling,temporalUpscaling,surfaceStyles,diffusion,captureMemory,sharpening,depthRim,bloom,toneCurve,postProcess,skyEnvironment));
    /// <summary>Capture into caller-owned storage of at least width*height*4 bytes (tightly packed RGBA8 rows),
    /// so repeated captures can reuse one CPU buffer. The returned frame's Rgba is empty.</summary>
    public RenderedFrame CaptureInto(Memory<byte> destination,OriginalFrameScene frame,int width,int height,RayGiOptions? rayGiOptions=null,D3D12SpatialUpscalingOptions? upscaling=null,D3D12TemporalUpscalingOptions? temporalUpscaling=null,D3D12SurfaceStyleMap? surfaceStyles=null,D3D12DiffusionOptions? diffusion=null,D3D12CaptureMemoryOptions? captureMemory=null,D3D12SharpeningOptions? sharpening=null,D3D12DepthRimOptions? depthRim=null,D3D12BloomOptions? bloom=null,D3D12ToneCurveOptions? toneCurve=null,D3D12PostProcessStackDescriptor? postProcess=null,D3D12SkyEnvironmentDescriptor? skyEnvironment=null)
        =>renderer.RenderInto(destination,frame,width,height,CreateRenderOptions(rayGiOptions,upscaling,temporalUpscaling,surfaceStyles,diffusion,captureMemory,sharpening,depthRim,bloom,toneCurve,postProcess,skyEnvironment));
    internal D3D12FrameOutput RenderForPresent(OriginalFrameScene frame,int width,int height,RayGiOptions? rayGiOptions,
        Action<D3D12RecordingContext,D3D12GpuTarget> appendPresent,D3D12SpatialUpscalingOptions? upscaling=null,D3D12TemporalUpscalingOptions? temporalUpscaling=null,D3D12SurfaceStyleMap? surfaceStyles=null,D3D12DiffusionOptions? diffusion=null,D3D12SharpeningOptions? sharpening=null,D3D12DepthRimOptions? depthRim=null,D3D12BloomOptions? bloom=null,D3D12ToneCurveOptions? toneCurve=null,D3D12PostProcessStackDescriptor? postProcess=null,D3D12SkyEnvironmentDescriptor? skyEnvironment=null)
        =>renderer.RecordGpu(frame,width,height,CreateRenderOptions(rayGiOptions,upscaling,temporalUpscaling,surfaceStyles,diffusion,captureMemory:null,sharpening,depthRim,bloom,toneCurve,postProcess,skyEnvironment),appendPresent);
    private static D3D12FrameRenderOptions CreateRenderOptions(RayGiOptions? rayGiOptions,D3D12SpatialUpscalingOptions? upscaling,D3D12TemporalUpscalingOptions? temporalUpscaling,D3D12SurfaceStyleMap? surfaceStyles,D3D12DiffusionOptions? diffusion,D3D12CaptureMemoryOptions? captureMemory,D3D12SharpeningOptions? sharpening,D3D12DepthRimOptions? depthRim,D3D12BloomOptions? bloom,D3D12ToneCurveOptions? toneCurve,D3D12PostProcessStackDescriptor? postProcess,D3D12SkyEnvironmentDescriptor? skyEnvironment)
        =>new()
        {
            RayGiOptions=rayGiOptions,
            SpatialUpscaling=upscaling,
            TemporalUpscaling=temporalUpscaling,
            SurfaceStyles=surfaceStyles,
            Diffusion=diffusion,
            CaptureMemory=captureMemory,
            Sharpening=sharpening,
            DepthRim=depthRim,
            Bloom=bloom,
            ToneCurve=toneCurve,
            PostProcess=postProcess,
            SkyEnvironment=skyEnvironment,
        };
    public Task PrewarmAsync(D3D12ShaderWarmupSpec spec, int maxParallelism = 0, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref disposed), this);
        return D3D12ShaderPrewarmer.PrewarmAsync(spec, maxParallelism, explicitDxcCompiler: null, cancellationToken);
    }
    internal void StartBackgroundPrewarm(D3D12ShaderWarmupSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        CancellationTokenSource? prior;
        CancellationTokenSource next;
        lock (prewarmGate)
        {
            if (disposed) return;
            prior = prewarmCts;
            next = new();
            prewarmCts = next;
            prewarmTask = PrewarmAsync(spec, 0, next.Token);
        }
        try { prior?.Cancel(); prior?.Dispose(); } catch { }
    }
    public void WaitForIdle()=>Runtime.WaitForIdle();
    public void Dispose()
    {
        CancellationTokenSource? cts;
        Task task;
        lock (prewarmGate)
        {
            if (disposed) return;
            if (Runtime.IsRecording) throw new InvalidOperationException("Submit or abort the open GPU frame before disposing the session.");
            disposed = true;
            cts = prewarmCts;
            prewarmCts = null;
            task = prewarmTask;
            prewarmTask = Task.CompletedTask;
        }
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            try { task.GetAwaiter().GetResult(); } catch { }
            cts.Dispose();
        }
        try { renderer.Dispose(); }
        finally { Runtime.Dispose(); }
    }
}
