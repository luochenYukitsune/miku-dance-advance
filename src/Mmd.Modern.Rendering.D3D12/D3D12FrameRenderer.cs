using System.Collections.ObjectModel;
using System.Numerics;
using System.Runtime.InteropServices;
using Mmd.Modern.Core;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.Direct3D12.Debug;
using Vortice.DXGI;

namespace Mmd.Modern.Rendering.D3D12;

public sealed record PostEffectTargetRecord(string Name, int Width, int Height, string Format)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public (int Width, int Height) Size => (Width, Height);
}
public sealed record PostEffectPassRecord(string Name, string VertexEntry, string PixelEntry,
    string VertexSha256, string PixelSha256, string Target, int Width, int Height, IReadOnlyList<string> SampledTextures);
public sealed record D3D12RecordingRecord(long FrameId,string Channel,string Target,string ColorFormat,string DepthFormat,string DeviceIdentity,string CommandListIdentity);

/// <summary>Typed modern frame recording with built-in GI, alpha, AA and upscaling passes.
/// MME parsing and graph execution are deliberately absent. CPU pixels are requested only by Capture.</summary>
public sealed partial class D3D12FrameRenderer : IDisposable
{
    private static readonly SceneTexture WhiteTexture = new("white", 1, 1, [255, 255, 255, 255]);
    private static readonly SceneTexture WhiteSphereTexture = new("white-sphere", 1, 1, [255, 255, 255, 255]);
    private readonly D3D12GpuRuntime runtime;
    private readonly bool ownsRuntime;
    private readonly D3D12GpuCache cache;
    private readonly D3D12FrameDescriptorHeaps frameDescriptors;
    private readonly D3D12OriginalStyleRenderer originalRecorder;
    private D3D12RayGiRenderer? rayGiRenderer;
    private D3D12PathTracingRenderer? pathTracingRenderer;
    private D3D12SmaaPass? smaaPass;
    private D3D12FxaaPass? fxaaPass;
    private D3D12NativeTaaPass? nativeTaaPass;
    private D3D12Fsr1Pass? fsr1Pass;
    private D3D12RcasPass? rcasPass;
    private D3D12ScreenSpaceAoPass? ssaoPass;
    private D3D12DepthRimPass? depthRimPass;
    private D3D12RenderScalePass? renderScalePass;
    private D3D12DiffusionPass? diffusionPass;
    private D3D12BloomPass? bloomPass;
    private D3D12ToneCurvePass? toneCurvePass;
    private D3D12ExposurePass? exposurePass;
    private D3D12PostProcessPass? postProcessPass;
    private D3D12SkyEnvironmentPass? skyEnvironmentPass;
    private D3D12SpatialAccumulationPass? spatialPass;
    private D3D12AlphaResolvePass? alphaResolvePass;
    private D3D12LightGizmoPass? lightGizmoPass;
    private D3D12FsrTemporalPass? temporalPass;
    private D3D12XeSsTemporalPass? xeSsTemporalPass;
    private D3D12DlssTemporalPass? dlssTemporalPass;
    private D3D12TemporalInputPass? temporalInputs;
    private D3D12TemporalColorTransfer? temporalColor;
    private readonly D3D12TemporalHistory temporalHistory = new();
    private readonly D3D12TemporalHistory nativeTaaHistory = new();
    private readonly MipmapTextureCache mipmapCache = new();
    private readonly PostEffectTargetRecorder targetRecorder = new();
    private D3D12SurfaceStyleMap? lastSubmittedSurfaceStyles;
    private D3D12SurfaceStyleMap? lastSubmittedNativeTaaSurfaceStyles;
    private ModernV2.IModernV2PluginStyleProvider? lastSubmittedModernV2PluginStyles;
    private ModernV2.IModernV2PluginStyleProvider? lastSubmittedNativeTaaModernV2PluginStyles;
    private (int DisplayWidth, int DisplayHeight, string Loader, D3D12TemporalUpscalingMode Mode, D3D12FsrQualityPreset Quality,
        D3D12XeSsQuality XeSsQuality, D3D12DlssQuality DlssQuality, string? DlssSdkDirectory, bool HdrInput)? temporalConfiguration;
    public D3D12TemporalUpscalingStatistics? TemporalUpscalingStatistics { get; private set; }
    public D3D12CaptureMemoryStatistics? CaptureMemoryStatistics { get; private set; }
    internal D3D12VisibilityStatistics? VisibilityStatistics=>originalRecorder.LastVisibilityStatistics;
    private readonly bool ownsOriginalRecorder;
    private ID3D12Device device=>runtime.Device;
    private ID3D12GraphicsCommandList commands=>runtime.Commands;
    private ID3D12InfoQueue? debugQueue=>runtime.DebugQueue;
    private bool disposed,rendering;
    internal D3D12FrameOutput? LastGpuOutput {get;private set;}
    internal D3D12FrameStatistics? Statistics {get;private set;}
    public string AdapterName { get; }
    public long AdapterLuid => runtime.Device.AdapterLuid;
    public bool IsWarp { get; }
    public FeatureLevel FeatureLevel { get; }
    public bool HasDebugQueue => debugQueue is not null;
    public int LastSceneDrawCalls { get; private set; }
    public int LastPassDrawCalls { get; private set; }
    public int LastReadbackCount { get; private set; }
    public int LastSubmissionCount { get; private set; }
    public int EditorOverlayDrawCalls { get; private set; }
    public IReadOnlyList<PostEffectTargetRecord> LastTargets { get; private set; } = [];
    public IReadOnlyList<PostEffectPassRecord> LastPasses { get; private set; } = [];
    public IReadOnlyList<string> LastDebugMessages { get; private set; } = [];
    public IReadOnlyList<D3D12RecordingRecord> LastRecordings {get;private set;}=[];
    public D3D12RayGiStatistics? RayGiStatistics => rayGiRenderer?.LastStatistics;
    public D3D12NativeLightStatistics? NativeLightStatistics => originalRecorder.LastNativeLightStatistics;
    public D3D12ClusteredLightStatistics? ClusteredLightStatistics => originalRecorder.LastClusteredLightStatistics;
    public D3D12PathTracingStatistics? PathTracingStatistics => pathTracingRenderer?.LastStatistics;
    internal D3D12OriginalStyleRenderer OriginalRecorder => originalRecorder;
    internal bool LastNativeTaaReset => nativeTaaPass?.LastReset ?? false;
    internal string LastNativeTaaResetReason { get; private set; } = "None";
    internal int NativeTaaPhase => nativeTaaHistory.Phase;
    public D3D12GpuSkinningStatistics? GpuSkinningStatistics => cache.ExistingGpuSkinning?.Statistics;
    public string? RayGiBackendIdentity => rayGiRenderer?.LastBackendIdentity;
    public D3D12RayGiCapabilities QueryRayGiCapabilities()
    {
        ObjectDisposedException.ThrowIf(disposed,this);
        return (rayGiRenderer ??= new(runtime, cache)).QueryCapabilities();
    }
    /// <summary>Initializes the selected XeSS quality at the requested output size on this device,
    /// then releases the probe. SDK input dimensions and failure codes are returned unchanged.</summary>
    public D3D12XeSsDeviceQuery QueryXeSsCapabilities(int displayWidth, int displayHeight, D3D12TemporalUpscalingOptions? options = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        options ??= new() { Mode = D3D12TemporalUpscalingMode.XeSs };
        options.Validate(displayWidth, displayHeight);
        if (options.Mode != D3D12TemporalUpscalingMode.XeSs) throw new ArgumentException("Select XeSS for its device query.", nameof(options));
        string loader = options.LoaderPath ?? Environment.GetEnvironmentVariable("MMD_XESS_RUNTIME_PATH")
            ?? throw new InvalidOperationException("Set LoaderPath to the installed official libxess.dll before querying XeSS.");
        return D3D12XeSsTemporalPass.Query(runtime, loader, displayWidth, displayHeight, options.XeSsQuality, responsivePixelMask: true);
    }
    /// <summary>Queries and initializes the explicitly selected NGX quality on this device, then releases the probe.
    /// This may submit feature initialization work; it does not submit an application frame or claim evaluation.</summary>
    public D3D12DlssDeviceQuery QueryDlssCapabilities(int displayWidth, int displayHeight, D3D12TemporalUpscalingOptions? options = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        options ??= new() { Mode = D3D12TemporalUpscalingMode.Dlss };
        options.Validate(displayWidth, displayHeight);
        if (options.Mode != D3D12TemporalUpscalingMode.Dlss) throw new ArgumentException("Select DLSS for its device query.", nameof(options));
        var paths = options.ResolveDlssPaths();
        return D3D12DlssTemporalPass.Query(runtime, paths.Bridge, paths.SdkDirectory, displayWidth, displayHeight, options.DlssQuality);
    }

    public D3D12FrameRenderer():this(new D3D12GpuRuntime(),true) {}
    internal D3D12FrameRenderer(D3D12GpuRuntime runtime,bool ownsRuntime=false,D3D12OriginalStyleRenderer? originalRecorder=null)
    {
        this.runtime=runtime;this.ownsRuntime=ownsRuntime;cache=new(runtime);frameDescriptors=new(runtime);
        this.originalRecorder=originalRecorder??new D3D12OriginalStyleRenderer(runtime);ownsOriginalRecorder=originalRecorder is null;
        AdapterName=runtime.AdapterName;IsWarp=runtime.IsWarp;FeatureLevel=runtime.FeatureLevel;
    }

    public RenderedFrame Render(OriginalFrameScene frame, int width, int height, D3D12FrameRenderOptions? options = null)
        => RenderCore(frame, width, height, true, null, options ?? D3D12FrameRenderOptions.Default);

    internal RenderedFrame RenderInto(Memory<byte> destination, OriginalFrameScene frame, int width, int height, D3D12FrameRenderOptions? options = null)
    {
        if (width is < 1 or > 4096 || height is < 1 or > 4096) throw new ArgumentOutOfRangeException(nameof(width));
        if (destination.Length < checked(width * height * 4)) throw new ArgumentException("Destination must hold width*height*4 RGBA bytes.", nameof(destination));
        return RenderCore(frame, width, height, true, null, options ?? D3D12FrameRenderOptions.Default, destination);
    }

    internal D3D12FrameOutput RecordGpu(OriginalFrameScene frame, int width, int height, D3D12FrameRenderOptions? options = null,
        Action<D3D12RecordingContext, D3D12GpuTarget>? appendPresent = null)
    {
        LastGpuOutput = null;
        RenderCore(frame, width, height, false, appendPresent, options ?? D3D12FrameRenderOptions.Default);
        return LastGpuOutput!;
    }

    private RenderedFrame RenderCore(OriginalFrameScene frame, int width, int height, bool capture,
        Action<D3D12RecordingContext, D3D12GpuTarget>? appendPresent, D3D12FrameRenderOptions options, Memory<byte>? destination = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(frame);
        if (rendering) throw new InvalidOperationException("Reentrant/concurrent rendering is unsupported.");
        options ??= D3D12FrameRenderOptions.Default;

        var state = new FrameExecutionState
        {
            Frame = frame,
            Width = width,
            Height = height,
            Capture = capture,
            AppendPresent = appendPresent,
            Destination = destination,
            RayGiOptions = options.RayGiOptions,
            Upscaling = options.SpatialUpscaling ?? D3D12SpatialUpscalingOptions.Off,
            TemporalUpscaling = options.TemporalUpscaling,
            SurfaceStyles = options.SurfaceStyles,
            Diffusion = options.Diffusion,
            CaptureMemory = options.CaptureMemory ?? D3D12CaptureMemoryOptions.Default,
            Sharpening = options.Sharpening,
            DepthRim = options.DepthRim,
            Bloom = options.Bloom,
            ToneCurve = options.ToneCurve,
            PostProcess = options.PostProcess,
            SkyEnvironment = options.SkyEnvironment,
        };

        ValidateAndResolveRequest(state);
        PrepareMemoryAndTemporalState(state);
        BeginFrameRecording(state);
        try
        {
            AllocateFrameResourcesAndBindInputs(state);
            RecordSceneAndSamplingPasses(state);
            RecordPostProcessAndOverlayPasses(state);
            return SubmitAndFinalizeFrame(state);
        }
        finally
        {
            CleanupAfterFrame(state);
        }
    }

    private static int ResolveSupportedMsaaSamples(ID3D12Device device, Format colorFormat, Format depthFormat, int requested)
    {
        if (requested <= 1) return 1;
        for (int count = requested; count >= 2; count /= 2)
        {
            var colorLevels = new FeatureDataMultisampleQualityLevels { Format = colorFormat, SampleCount = count };
            var depthLevels = new FeatureDataMultisampleQualityLevels { Format = depthFormat, SampleCount = count };
            if (device.CheckFeatureSupport(Vortice.Direct3D12.Feature.MultisampleQualityLevels, ref colorLevels)
                && colorLevels.NumQualityLevels > 0
                && device.CheckFeatureSupport(Vortice.Direct3D12.Feature.MultisampleQualityLevels, ref depthLevels)
                && depthLevels.NumQualityLevels > 0)
                return count;
        }
        return 1;
    }

    internal static void ValidateOutputModes(OriginalFrameScene frame, bool capture,
        D3D12SpatialUpscalingMode spatialMode, D3D12TemporalUpscalingMode temporalMode,
        RayGiOptions? rayGiOptions = null, float renderScale = 1f, D3D12DepthRimOptions? depthRim = null,
        D3D12PostProcessStackDescriptor? postProcess = null,
        bool spatialEnableRcas = false, D3D12SharpeningOptions? sharpening = null)
    {
        var antialiasing = frame.Options?.Antialiasing ?? FrameAntialiasing.Off;
        bool pathTracing = frame.Options?.PipelineMode == RenderPipelineMode.PathTracing;
        if (pathTracing)
        {
            if (spatialMode != D3D12SpatialUpscalingMode.Off || temporalMode != D3D12TemporalUpscalingMode.Off
                || (frame.Options?.SpatialSamples ?? 1) != 1 || antialiasing != FrameAntialiasing.Off)
                throw new NotSupportedException("Path tracing provides stochastic subpixel antialiasing and progressive accumulation, and requires raster antialiasing, spatial supersampling, spatial upscaling and temporal upscaling to be disabled.");
        }
        if (!float.IsFinite(renderScale) || renderScale is < 0.5f or > 1.5f)
            throw new ArgumentOutOfRangeException(nameof(renderScale), "Render scale must be finite and between 0.5 and 1.5.");
        if (renderScale != 1f && (spatialMode != D3D12SpatialUpscalingMode.Off || temporalMode != D3D12TemporalUpscalingMode.Off || (frame.Options?.SpatialSamples ?? 1) > 1))
            throw new NotSupportedException("Render scale requires spatial upscaling, temporal reconstruction and spatial supersampling (>1x) to be disabled.");
        if (!pathTracing && frame.Options?.ScreenSpaceAo is { Enabled: true } && !(frame.Options?.WriteDepth ?? true))
            throw new NotSupportedException("Screen-space ambient occlusion requires surface depth writes (WriteDepth = true).");
        if (!pathTracing && depthRim is { Enabled: true } && !(frame.Options?.WriteDepth ?? true))
            throw new NotSupportedException("Screen-space depth rim requires surface depth writes (WriteDepth = true).");
        if (!pathTracing && postProcess is { NeedsSceneDepthAtBeforePostProcess: true } && !(frame.Options?.WriteDepth ?? true))
            throw new NotSupportedException("Post-process effects with NeedsSceneDepth require surface depth writes (WriteDepth = true).");
        if (!pathTracing && frame.Options?.ScreenSpaceAo is { Enabled: true } && rayGiOptions is { Enabled: true, OcclusionStrength: > 0f })
            throw new NotSupportedException("Screen-space ambient occlusion cannot be enabled together with Ray GI occlusion (OcclusionStrength > 0).");
        if (frame.Options?.AlphaOutput == FrameAlphaOutput.Straight)
        {
            D3D12AlphaResolvePass.ValidateCoverage(frame);
            if (temporalMode != D3D12TemporalUpscalingMode.Off || spatialMode != D3D12SpatialUpscalingMode.Off)
                throw new NotSupportedException("Straight-alpha output with spatial/temporal upscaling requires an explicit coverage contract and is not supported.");
            if (antialiasing == FrameAntialiasing.Taa)
                throw new NotSupportedException("Native TAA currently requires an opaque composited background; straight-alpha output is unsupported.");
            if (!capture && frame.EditorOverlay is { Lines.Count: > 0 })
                throw new NotSupportedException("Straight-alpha GPU output requires editor overlays to be disabled; their compositor uses the opaque viewport contract.");
        }
        if (temporalMode != D3D12TemporalUpscalingMode.Off)
        {
            if (spatialMode != D3D12SpatialUpscalingMode.Off || (frame.Options?.SpatialSamples ?? 1) != 1 || antialiasing != FrameAntialiasing.Off)
                throw new NotSupportedException("Temporal reconstruction requires spatial upscaling, frame antialiasing and spatial supersampling to be explicitly disabled.");
            if (frame.Options?.BackgroundColor is { W: not 1f })
                throw new NotSupportedException("Temporal reconstruction currently requires an opaque composited background.");
            var camera = frame.Options?.CameraOverride ?? frame.Surface.Snapshot.Camera;
            // The locked FSR provider reconstructs perspective view Z from near/far/FOV.
            // XeSS consumes device depth for motion dilation and receives no projection parameters.
            if (temporalMode == D3D12TemporalUpscalingMode.Fsr && camera.VerticalFovDegrees is null)
                throw new NotSupportedException("Temporal FSR currently requires a perspective camera; its installed provider has no orthographic projection contract.");
            if (temporalMode == D3D12TemporalUpscalingMode.Dlss && camera.VerticalFovDegrees is null)
                throw new NotSupportedException("Temporal DLSS currently requires a perspective camera; orthographic reconstruction has not been validated.");
            if (camera.ProjectionJitterPixels != Vector2.Zero)
                throw new NotSupportedException("Temporal reconstruction owns the camera jitter sequence; supply an unjittered effective camera.");
        }
        if (antialiasing == FrameAntialiasing.Taa)
        {
            if (spatialMode != D3D12SpatialUpscalingMode.Off || (frame.Options?.SpatialSamples ?? 1) != 1)
                throw new NotSupportedException("TAA cannot be combined with spatial supersampling, FSR1, or temporal upscaling.");
            if (frame.Options?.BackgroundColor is { W: not 1f })
                throw new NotSupportedException("Native TAA currently requires an opaque composited background.");
            var camera = frame.Options?.CameraOverride ?? frame.Surface.Snapshot.Camera;
            if (camera.ProjectionJitterPixels != Vector2.Zero)
                throw new NotSupportedException("Native TAA owns the camera jitter sequence; supply an unjittered effective camera.");
        }
        if (OriginalFrameMath.IsMsaa(antialiasing) && (spatialMode != D3D12SpatialUpscalingMode.Off || (frame.Options?.SpatialSamples ?? 1) != 1))
            throw new NotSupportedException("MSAA cannot be combined with spatial supersampling, FSR1, or temporal upscaling.");
        if (spatialMode == D3D12SpatialUpscalingMode.Fsr1 && frame.Options?.BackgroundColor is { W: not 1f })
            throw new NotSupportedException("FSR1 currently requires an opaque background; transparent coverage reconstruction is not implemented.");
        if (spatialMode == D3D12SpatialUpscalingMode.Fsr1 && spatialEnableRcas && sharpening is { IsActive: true })
            throw new NotSupportedException("FSR1 RCAS (EnableRcas = true) cannot be combined with standalone RCAS sharpening (Sharpening.Enabled = true); disable one to avoid double RCAS sharpening.");
    }

    internal bool[] GetMipmapTextures(OriginalFrameScene frame, D3D12SurfaceStyleMap? surfaceStyles = null)
        => mipmapCache.Get(frame, surfaceStyles);

    internal static bool[] ComputeMipmapTextures(OriginalFrameScene frame, D3D12SurfaceStyleMap? surfaceStyles = null)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var scene = frame.Surface.Snapshot;
        int textureCount = scene.Textures.Count;
        if (textureCount == 0) return [];
        var allow = new bool[textureCount];
        var disallow = new bool[textureCount];
        for (int i = 0; i < scene.Materials.Count; i++)
        {
            var material = scene.Materials[i];
            var binding = frame.Surface.Materials[i];
            bool useMipmaps = frame.Materials[i].UseMipmaps;
            if (material.DiffuseTexture >= 0)
            {
                int t = material.DiffuseTexture;
                if (useMipmaps && scene.Textures[t].Kind == SceneTextureKind.Image) allow[t] = true;
                else disallow[t] = true;
            }
            if (material.ToonTexture >= 0) disallow[material.ToonTexture] = true;
            if (binding.SphereTexture >= 0) disallow[binding.SphereTexture] = true;
        }
        if (surfaceStyles is not null)
        {
            void Disallow(int index)
            {
                if (index >= 0 && index < textureCount) disallow[index] = true;
            }
            int styleCount = Math.Min(surfaceStyles.Count, scene.Materials.Count);
            for (int i = 0; i < styleCount; i++)
            {
                if (!surfaceStyles.IsDefaultStyle(i))
                    Disallow(scene.Materials[i].DiffuseTexture);
                if (surfaceStyles.GetPluginDraw(i)?.TextureBindings is { } bindings)
                {
                    foreach (var binding in bindings)
                    {
                        int idx = binding.SceneTextureIndex;
                        if (idx < 0 || idx >= textureCount) continue;
                        if (binding.MipRule == D3D12PluginTextureMipRule.GenerateMips)
                        {
                            if (scene.Textures[idx].Kind == SceneTextureKind.Image)
                                allow[idx] = true;
                        }
                        else
                        {
                            Disallow(idx);
                        }
                    }
                }
            }
        }
        for (int t = 0; t < textureCount; t++)
            allow[t] &= !disallow[t];
        return allow;
    }

    private sealed record GeometryIdentity(ID3D12Resource Vertex,ID3D12Resource Index);
    private static ulong MeasurePluginStyleMemory(D3D12GpuRuntime runtime,SceneSnapshot scene,D3D12SurfaceStyleMap? surfaceStyles)
    {
        if(surfaceStyles is null || surfaceStyles.IsDefault)return 0;
        ulong Allocation(ResourceDescription description)
        {
            ulong bytes=runtime.Device.GetResourceAllocationInfo(0,[description]).SizeInBytes;
            if(bytes is 0 or ulong.MaxValue)throw new NotSupportedException("Device cannot estimate plugin style resources.");
            return bytes;
        }
        ulong reservation=0;
        var srgbSceneTextures=new HashSet<SceneTexture>(ReferenceEqualityComparer.Instance);
        var inlineAssets=new HashSet<string>(StringComparer.Ordinal);
        var structuredKeys=new HashSet<string>(StringComparer.Ordinal);
        int count=Math.Min(surfaceStyles.Count,scene.Materials.Count);
        for(int i=0;i<count;i++)
        {
            if(surfaceStyles.GetPluginDraw(i) is not {} draw)continue;
            if(draw.BufferBindings is not null)
            {
                foreach(var buf in draw.BufferBindings)
                {
                    if(buf.Kind==D3D12PluginBufferKind.MikkTangentCorners)
                    {
                        ulong cornerBytes=buf.Data.IsEmpty
                            ?checked((ulong)scene.Materials[i].IndexCount*64)
                            :(ulong)buf.Data.Length;
                        if(cornerBytes>0)
                        {
                            ulong cornerAllocation=Allocation(ResourceDescription.Buffer(cornerBytes));
                            reservation=checked(reservation+cornerAllocation*(D3D12SsaaGiMemoryBudget.MaximumInFlightFrames*2UL+1));
                        }
                    }
                    else if(buf.Kind==D3D12PluginBufferKind.CustomStructured)
                    {
                        string key=$"{buf.DataKey}:{buf.ElementStrideBytes}:{buf.ElementCount}";
                        if(!structuredKeys.Add(key))continue;
                        ulong byteCount=(ulong)(buf.Data.IsEmpty?checked(buf.ElementStrideBytes*buf.ElementCount):buf.Data.Length);
                        if(byteCount>0)
                        {
                            ulong bufAllocation=Allocation(ResourceDescription.Buffer(byteCount));
                            reservation=checked(reservation+bufAllocation*(D3D12SsaaGiMemoryBudget.MaximumInFlightFrames+1UL));
                        }
                    }
                }
            }
            if(draw.TextureBindings is not null)
            {
                foreach(var tex in draw.TextureBindings)
                {
                    if(tex.InlineTexture is {} inlineTex)
                    {
                        string assetKey=$"{inlineTex.AssetKey}:{inlineTex.Format}:{inlineTex.Width}:{inlineTex.Height}:{tex.Encoding}";
                        if(!inlineAssets.Add(assetKey))continue;
                        Format fmt=inlineTex.Format switch
                        {
                            D3D12PluginTexturePixelFormat.Rgba8Unorm=>tex.Encoding==D3D12PluginTextureEncoding.SrgbColor?Format.R8G8B8A8_UNorm_SRgb:Format.R8G8B8A8_UNorm,
                            D3D12PluginTexturePixelFormat.Rgba8UnormSrgb=>Format.R8G8B8A8_UNorm_SRgb,
                            D3D12PluginTexturePixelFormat.Rgba16Float=>Format.R16G16B16A16_Float,
                            D3D12PluginTexturePixelFormat.Rgba32Float=>Format.R32G32B32A32_Float,
                            D3D12PluginTexturePixelFormat.R8Unorm=>Format.R8_UNorm,
                            _=>Format.R8G8B8A8_UNorm,
                        };
                        var desc=ResourceDescription.Texture2D(fmt,(uint)inlineTex.Width,(uint)inlineTex.Height,mipLevels:1);
                        runtime.Device.GetCopyableFootprints(desc,0,1,0,new PlacedSubresourceFootPrint[1],new int[1],new ulong[1],out ulong stagingBytes);
                        reservation=checked(reservation+Allocation(desc)
                            +Allocation(ResourceDescription.Buffer(stagingBytes))*D3D12SsaaGiMemoryBudget.MaximumInFlightFrames);
                    }
                    else if(tex.SceneTextureIndex>=0&&tex.SceneTextureIndex<scene.Textures.Count&&tex.Encoding==D3D12PluginTextureEncoding.SrgbColor)
                    {
                        var sceneTex=scene.Textures[tex.SceneTextureIndex];
                        if(!srgbSceneTextures.Add(sceneTex))continue;
                        var desc=ResourceDescription.Texture2D(Format.R8G8B8A8_UNorm_SRgb,(uint)sceneTex.Width,(uint)sceneTex.Height,mipLevels:1);
                        runtime.Device.GetCopyableFootprints(desc,0,1,0,new PlacedSubresourceFootPrint[1],new int[1],new ulong[1],out ulong stagingBytes);
                        reservation=checked(reservation+Allocation(desc)
                            +Allocation(ResourceDescription.Buffer(stagingBytes))*D3D12SsaaGiMemoryBudget.MaximumInFlightFrames);
                    }
                }
            }
        }
        return reservation;
    }
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<SceneSnapshot,GeometryIdentity> geometryIdentities=new();
    private GeometryIdentity GetGeometry(SceneSnapshot scene)
    {
        if(scene.HasDeferredDeformation)
        {
            var vb=cache.SkinnedVertexBuffer("frame-deformed-vertices",scene.StaticVertexView,out bool wrote);
            cache.GpuSkinning.Skin(vb,scene,wrote);
            return new(vb,cache.IndexBuffer(scene));
        }
        // Proven composition revisions use slot-owned partial updates. Arbitrary dynamic
        // poses preserve immutable reuse; neither path enters the permanent content cache/CWT.
        if(scene.HasDynamicVertices||scene.VertexRevision.SupportsIncrementalUpdates)
            return new(cache.SceneVertexBuffer("frame-deformed-vertices",scene),
                cache.IndexBuffer(scene));
        if(geometryIdentities.TryGetValue(scene,out var identity))return identity;
        var vertex=cache.Buffer(MemoryMarshal.AsBytes(scene.Vertices),ResourceStates.VertexAndConstantBuffer);
        var index=cache.Buffer(MemoryMarshal.AsBytes(scene.Indices),ResourceStates.IndexBuffer);
        identity=new(vertex,index);geometryIdentities.Add(scene,identity);runtime.OnAbort(()=>geometryIdentities.Remove(scene));return identity;
    }
    private void DisposeTemporalPasses()
    {
        temporalPass?.Dispose();temporalPass=null;xeSsTemporalPass?.Dispose();xeSsTemporalPass=null;
        dlssTemporalPass?.Dispose();dlssTemporalPass=null;
    }
    public void Dispose()
    {
        if (disposed) return;
        runtime.WaitForIdleForDisposal();
        disposed = true;
        mipmapCache.Clear();
        targetRecorder.Clear();
        depthRimPass = null;
        bloomPass = null;
        toneCurvePass = null;
        // Native upscalers may report a teardown error after device loss. Release
        // independent pools and the owning device before reporting those failures.
        IDisposable?[] resources = [temporalPass, xeSsTemporalPass, dlssTemporalPass, nativeTaaPass, temporalInputs,
            rayGiRenderer, pathTracingRenderer, frameDescriptors, cache, ownsOriginalRecorder ? originalRecorder : null,
            ownsRuntime ? runtime : null];
        List<Exception>? failures = null;
        foreach (var resource in resources)
        {
            try { resource?.Dispose(); }
            catch (Exception error) { (failures ??= []).Add(error); }
        }
        if (failures is not null) throw new AggregateException("D3D12 frame renderer disposal failed.", failures);
    }

    internal sealed class MipmapTextureCache
    {
        private ReadOnlyCollection<SceneTexture>? cachedTextures;
        private ReadOnlyCollection<SceneMaterial>? cachedMaterials;
        private ReadOnlyCollection<OriginalStyleMaterialBinding>? cachedBindings;
        private ReadOnlyCollection<OriginalFrameMaterialFlags>? cachedFlags;
        private D3D12SurfaceStyleMap? cachedSurfaceStyles;
        private bool[] cachedResult = [];

        internal bool[] Get(OriginalFrameScene frame, D3D12SurfaceStyleMap? surfaceStyles = null)
        {
            ArgumentNullException.ThrowIfNull(frame);
            var scene = frame.Surface.Snapshot;
            if (scene.Textures.Count == 0)
            {
                Clear();
                return [];
            }

            if (cachedTextures is not null
                && SameTextures(cachedTextures, scene.Textures)
                && SameMaterialTextureSlots(cachedMaterials!, scene.Materials)
                && SameSphereTextureSlots(cachedBindings!, frame.Surface.Materials)
                && SameUseMipmapFlags(cachedFlags!, frame.Materials)
                && SameMipmapStyleInputs(cachedSurfaceStyles, surfaceStyles, scene.Materials.Count))
            {
                return cachedResult;
            }

            bool[] computed = ComputeMipmapTextures(frame, surfaceStyles);
            cachedTextures = scene.Textures;
            cachedMaterials = scene.Materials;
            cachedBindings = frame.Surface.Materials;
            cachedFlags = frame.Materials;
            cachedSurfaceStyles = surfaceStyles;
            cachedResult = computed;
            return computed;
        }

        internal void Clear()
        {
            cachedTextures = null;
            cachedMaterials = null;
            cachedBindings = null;
            cachedFlags = null;
            cachedSurfaceStyles = null;
            cachedResult = [];
        }

        private static bool SameTextures(ReadOnlyCollection<SceneTexture> cached, ReadOnlyCollection<SceneTexture> current)
        {
            if (ReferenceEquals(cached, current)) return true;
            if (cached.Count != current.Count) return false;
            for (int i = 0; i < cached.Count; i++)
                if (!ReferenceEquals(cached[i], current[i]))
                    return false;
            return true;
        }

        private static bool SameMaterialTextureSlots(ReadOnlyCollection<SceneMaterial> cached, ReadOnlyCollection<SceneMaterial> current)
        {
            if (ReferenceEquals(cached, current)) return true;
            if (cached.Count != current.Count) return false;
            for (int i = 0; i < cached.Count; i++)
            {
                var a = cached[i];
                var b = current[i];
                if (!ReferenceEquals(a, b) && (a.DiffuseTexture != b.DiffuseTexture || a.ToonTexture != b.ToonTexture))
                    return false;
            }
            return true;
        }

        private static bool SameSphereTextureSlots(ReadOnlyCollection<OriginalStyleMaterialBinding> cached, ReadOnlyCollection<OriginalStyleMaterialBinding> current)
        {
            if (ReferenceEquals(cached, current)) return true;
            if (cached.Count != current.Count) return false;
            for (int i = 0; i < cached.Count; i++)
            {
                var a = cached[i];
                var b = current[i];
                if (!ReferenceEquals(a, b) && a.SphereTexture != b.SphereTexture)
                    return false;
            }
            return true;
        }

        private static bool SameUseMipmapFlags(ReadOnlyCollection<OriginalFrameMaterialFlags> cached, ReadOnlyCollection<OriginalFrameMaterialFlags> current)
        {
            if (ReferenceEquals(cached, current)) return true;
            if (cached.Count != current.Count) return false;
            for (int i = 0; i < cached.Count; i++)
            {
                var a = cached[i];
                var b = current[i];
                if (!ReferenceEquals(a, b) && a.UseMipmaps != b.UseMipmaps)
                    return false;
            }
            return true;
        }

        private static bool SameMipmapStyleInputs(D3D12SurfaceStyleMap? a, D3D12SurfaceStyleMap? b, int materialCount)
        {
            if (ReferenceEquals(a, b)) return true;
            bool aDefault = a is null || a.IsDefault;
            bool bDefault = b is null || b.IsDefault;
            if (aDefault || bDefault) return aDefault && bDefault;
            int styleCountA = Math.Min(a!.Count, materialCount);
            int styleCountB = Math.Min(b!.Count, materialCount);
            if (styleCountA != styleCountB) return false;
            for (int i = 0; i < styleCountA; i++)
            {
                if (a.IsDefaultStyle(i) != b.IsDefaultStyle(i)) return false;
                var texA = a.GetPluginDraw(i)?.TextureBindings;
                var texB = b.GetPluginDraw(i)?.TextureBindings;
                if (ReferenceEquals(texA, texB)) continue;
                int countA = texA?.Count ?? 0;
                int countB = texB?.Count ?? 0;
                if (countA != countB) return false;
                for (int j = 0; j < countA; j++)
                {
                    var ba = texA![j];
                    var bb = texB![j];
                    if (ba.SceneTextureIndex != bb.SceneTextureIndex || ba.MipRule != bb.MipRule)
                        return false;
                }
            }
            return true;
        }
    }

    internal sealed class PostEffectTargetRecorder
    {
        private readonly record struct TargetEntry(string Name, int Width, int Height, Format Format);

        private readonly List<TargetEntry> staged = new(16);
        private TargetEntry[] lastEntries = [];
        private IReadOnlyList<PostEffectTargetRecord> lastRecords = [];

        internal void Begin() => staged.Clear();

        internal void Add(D3D12GpuTarget target)
            => staged.Add(new TargetEntry(target.Name, target.Width, target.Height, target.Format));

        internal void Add(string name, int width, int height, Format format)
            => staged.Add(new TargetEntry(name, width, height, format));

        internal void ResetStaged() => staged.Clear();

        internal void Clear()
        {
            staged.Clear();
            lastEntries = [];
            lastRecords = [];
        }

        internal IReadOnlyList<PostEffectTargetRecord> Commit()
        {
            int count = staged.Count;
            if (count == 0)
            {
                if (lastEntries.Length != 0)
                {
                    lastEntries = [];
                    lastRecords = [];
                }
                return lastRecords;
            }

            if (count == lastEntries.Length)
            {
                bool same = true;
                for (int i = 0; i < count; i++)
                {
                    var a = staged[i];
                    var b = lastEntries[i];
                    if (a.Width != b.Width || a.Height != b.Height || a.Format != b.Format
                        || !string.Equals(a.Name, b.Name, StringComparison.Ordinal))
                    {
                        same = false;
                        break;
                    }
                }
                if (same)
                {
                    staged.Clear();
                    return lastRecords;
                }
            }

            var entries = new TargetEntry[count];
            var records = new PostEffectTargetRecord[count];
            for (int i = 0; i < count; i++)
            {
                var entry = staged[i];
                entries[i] = entry;
                records[i] = new PostEffectTargetRecord(entry.Name, entry.Width, entry.Height, FormatName(entry.Format));
            }

            lastEntries = entries;
            var published = Array.AsReadOnly(records);
            lastRecords = published;
            staged.Clear();
            return published;
        }

        internal static string FormatName(Format format) => format switch
        {
            Format.R8G8B8A8_UNorm => nameof(Format.R8G8B8A8_UNorm),
            Format.R8G8B8A8_UNorm_SRgb => nameof(Format.R8G8B8A8_UNorm_SRgb),
            Format.R16G16B16A16_Float => nameof(Format.R16G16B16A16_Float),
            Format.R16G16B16A16_UNorm => nameof(Format.R16G16B16A16_UNorm),
            Format.R32G32B32A32_Float => nameof(Format.R32G32B32A32_Float),
            Format.R11G11B10_Float => nameof(Format.R11G11B10_Float),
            Format.R10G10B10A2_UNorm => nameof(Format.R10G10B10A2_UNorm),
            Format.R16G16_Float => nameof(Format.R16G16_Float),
            Format.R8G8_UNorm => nameof(Format.R8G8_UNorm),
            Format.R8_UNorm => nameof(Format.R8_UNorm),
            Format.D32_Float => nameof(Format.D32_Float),
            Format.D24_UNorm_S8_UInt => nameof(Format.D24_UNorm_S8_UInt),
            Format.D16_UNorm => nameof(Format.D16_UNorm),
            _ => format.ToString(),
        };
    }
}
