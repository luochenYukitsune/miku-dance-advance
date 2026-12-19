// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Runtime.InteropServices;
using Yukiori.Core;
using Vortice;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace Yukiori.Rendering.D3D12;

/// <summary>Observed statistics for a recorded full multi-bounce path-tracing frame.</summary>
public sealed record D3D12PathTracingStatistics(
    bool Active,
    bool UsedHardwareRayTracing,
    string BackendIdentity,
    PathTracingShadingMode ShadingMode,
    int RequestedSamplesPerFrame,
    int EffectiveSamplesPerFrame,
    int MaxBounces,
    bool ProgressiveAccumulation,
    int AccumulatedFrames,
    int MaxAccumulatedFrames,
    bool HistoryReset,
    string HistoryResetReason,
    float FireflyClamp,
    RayGiDenoiser Denoiser,
    int Width,
    int Height,
    int DispatchCount)
{
    public bool CanContinueProgressiveAccumulation =>
        PathTracingHistoryKey.CanContinueProgressiveAccumulation(
            Active, ProgressiveAccumulation, AccumulatedFrames, MaxAccumulatedFrames, HistoryResetReason);
}

/// <summary>Full multi-bounce Monte Carlo path tracer supporting both DXR RayQuery 1.1 hardware
/// ray tracing and Software BVH Compute fallback, with progressive accumulation, firefly clamping,
/// geometry-guided denoising, and ToonHybrid / Physical shading modes.</summary>
internal sealed class D3D12PathTracingRenderer(D3D12GpuRuntime runtime, D3D12GpuCache cache) : IDisposable
{
    private static readonly RayGiBvhNodeGpu[] DummyBvhNodes = [new(new(float.PositiveInfinity), new(float.NegativeInfinity), new(0, 0, 1, 1))];
    private static readonly uint[] DummyTriangleOrder = [0u];
    private static readonly NativeRayGiLight[] DummyNativeLights = [default];
    private static readonly RayGiDiffuseTextureFactorGpu[] DummyDiffuseFactors = [RayGiDiffuseTextureFactorGpu.Identity];
    private static readonly RayGiSubTextureUvGpu[] DummySubTextureUvs = [new(Vector4.Zero, Vector4.Zero)];
    private static readonly object DummyIdentity = new();

    private sealed class PersistentHistoryBuffers : IDisposable
    {
        internal readonly int Width, Height;
        internal readonly ID3D12Resource Accumulation;
        internal readonly ID3D12Resource GuidePosDepth;
        internal readonly ID3D12Resource GuideNormalMat;
        internal readonly ID3D12Resource GuideAlbedo;
        internal readonly ID3D12Resource Denoised;
        internal readonly ID3D12Resource Diagnostics;
        internal ResourceStates AccumulationState = ResourceStates.UnorderedAccess;
        internal ResourceStates GuidePosDepthState = ResourceStates.UnorderedAccess;
        internal ResourceStates GuideNormalMatState = ResourceStates.UnorderedAccess;
        internal ResourceStates GuideAlbedoState = ResourceStates.UnorderedAccess;
        internal ResourceStates DenoisedState = ResourceStates.UnorderedAccess;

        internal PersistentHistoryBuffers(ID3D12Device device, int width, int height)
        {
            Width = width;
            Height = height;
            ulong pixelBytes = checked((ulong)width * (ulong)height * 16UL);
            var created = new List<ID3D12Resource>(6);
            ID3D12Resource CreateBuf(ulong bytes)
            {
                var r = device.CreateCommittedResource(HeapType.Default,
                    ResourceDescription.Buffer(bytes, ResourceFlags.AllowUnorderedAccess),
                    ResourceStates.UnorderedAccess);
                created.Add(r);
                return r;
            }
            try
            {
                Accumulation = CreateBuf(pixelBytes);
                GuidePosDepth = CreateBuf(pixelBytes);
                GuideNormalMat = CreateBuf(pixelBytes);
                GuideAlbedo = CreateBuf(pixelBytes);
                Denoised = CreateBuf(pixelBytes);
                Diagnostics = CreateBuf(16);
            }
            catch
            {
                foreach (var r in created) r.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            Accumulation.Dispose();
            GuidePosDepth.Dispose();
            GuideNormalMat.Dispose();
            GuideAlbedo.Dispose();
            Denoised.Dispose();
            Diagnostics.Dispose();
        }
    }

    private sealed record TracePipeline(ID3D12RootSignature Root, ID3D12PipelineState State, int SkyCbvRoot = -1, int SkySrvTableRoot = -1);
    private sealed record DenoisePipeline(ID3D12RootSignature Root, ID3D12PipelineState State);
    private sealed record ResolvePipeline(ID3D12RootSignature Root, ID3D12PipelineState State);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct PtSkyConstantsGpu(Vector4 TintAndIntensity, Vector4 Params);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct PtMaterialExtraGpu(
        Vector4 EgColor,
        Vector4 ToonShadowColor,
        Vector4 SpecularPower,
        Vector4 Flags,
        Vector4 RoughnessMetallic,
        Vector4 SphereMultiply,
        Vector4 SphereAdd);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct PtConstantsGpu(
        RayGiUInt4 Dispatch,
        RayGiUInt4 Counts,
        RayGiUInt4 Config,
        Vector4 LightDirDist,
        Vector4 LightColorEnv,
        Vector4 Tuning,
        Vector4 Background,
        Vector4 CameraEye,
        Matrix4x4 InvViewProj,
        Matrix4x4 ViewProj,
        Matrix4x4 SphereRotation);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct DenoiseConstantsGpu(RayGiUInt4 Dimensions, Vector4 Weights);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct ResolveConstantsGpu(RayGiUInt4 Dimensions);

    private readonly Dictionary<(bool Hardware, bool TextureMorph, bool SubTexture, bool SkyEnv), TracePipeline> tracePipelines = [];
    private DenoisePipeline? denoisePipeline;
    private readonly Dictionary<(Format ColorFormat, Format DepthFormat), ResolvePipeline> resolvePipelines = [];
    private (byte[] Vertex, byte[] Pixel)? resolveShaders;
    private DxcShaderCompiler? compiler;
    private D3D12RayGiCapabilities? capabilities;

    private readonly record struct HistoryBufferStateSnapshot(
        PersistentHistoryBuffers Target,
        ResourceStates Accumulation,
        ResourceStates GuidePosDepth,
        ResourceStates GuideNormalMat,
        ResourceStates GuideAlbedo,
        ResourceStates Denoised)
    {
        internal static HistoryBufferStateSnapshot Capture(PersistentHistoryBuffers target) => new(
            target,
            target.AccumulationState,
            target.GuidePosDepthState,
            target.GuideNormalMatState,
            target.GuideAlbedoState,
            target.DenoisedState);

        internal void Restore()
        {
            Target.AccumulationState = Accumulation;
            Target.GuidePosDepthState = GuidePosDepth;
            Target.GuideNormalMatState = GuideNormalMat;
            Target.GuideAlbedoState = GuideAlbedo;
            Target.DenoisedState = Denoised;
        }
    }

    private D3D12RetainedResource? historyOwner;
    private PersistentHistoryBuffers? historyBuffers;
    private D3D12RetainedResource? pendingHistoryOwner;
    private PersistentHistoryBuffers? pendingHistoryBuffers;
    private HistoryBufferStateSnapshot? pendingStateRestore;
    private PathTracingHistoryKey? committedKey;
    private string? committedSkyHash;
    private AutoEmissiveOptions? committedAutoEmissive;
    private int committedAccumulatedFrames;
    private PathTracingHistoryKey? pendingKey;
    private string? pendingSkyHash;
    private AutoEmissiveOptions? pendingAutoEmissive;
    private int pendingAccumulatedFrames;
    private D3D12PathTracingStatistics? pendingStatistics;
    private bool hasPendingCommit;
    private string invalidationReason = "FirstFrame";
    private bool disposed;

    internal D3D12PathTracingStatistics? LastStatistics { get; private set; }

    internal D3D12RayGiCapabilities QueryCapabilities()
    {
        if (capabilities is not null) return capabilities;
        bool available;
        try { _ = DxcShaderCompiler.ResolveCompilerPath(); available = true; }
        catch { available = false; }
        return capabilities = D3D12HardwareRayGi.Inspect(runtime, available);
    }

    internal void BeginFrame() => pendingStatistics = null;

    internal void CommitFrame()
    {
        if (!hasPendingCommit) return;
        if (pendingHistoryOwner is not null)
        {
            var retired = historyOwner;
            historyOwner = pendingHistoryOwner;
            historyBuffers = pendingHistoryBuffers;
            pendingHistoryOwner = null;
            pendingHistoryBuffers = null;
            // Earlier in-flight frames still hold fence-owned leases on retired, so dropping
            // the renderer's reference never frees GPU memory prematurely.
            retired?.Dispose();
        }
        pendingStateRestore = null;
        committedKey = pendingKey;
        committedSkyHash = pendingSkyHash;
        committedAutoEmissive = pendingAutoEmissive;
        committedAccumulatedFrames = pendingAccumulatedFrames;
        LastStatistics = pendingStatistics;
        pendingKey = null;
        pendingSkyHash = null;
        pendingAutoEmissive = null;
        pendingAccumulatedFrames = 0;
        pendingStatistics = null;
        hasPendingCommit = false;
        invalidationReason = "FirstFrame";
    }

    internal void AbortFrame()
    {
        if (pendingStateRestore is { } snapshot)
        {
            snapshot.Restore();
            pendingStateRestore = null;
        }
        if (pendingHistoryOwner is not null)
        {
            pendingHistoryOwner.Dispose();
            pendingHistoryOwner = null;
            pendingHistoryBuffers = null;
        }
        pendingKey = null;
        pendingSkyHash = null;
        pendingAutoEmissive = null;
        pendingAccumulatedFrames = 0;
        pendingStatistics = null;
        hasPendingCommit = false;
    }

    internal void InvalidateHistory(string reason = "ModeChanged")
    {
        AbortFrame();
        LastStatistics = null;
        committedKey = null;
        committedSkyHash = null;
        committedAutoEmissive = null;
        committedAccumulatedFrames = 0;
        invalidationReason = reason;
    }

    internal readonly record struct FrameHistoryDecision(
        PathTracingHistoryKey CurrentKey,
        PathTracingHistoryKey NextCommittedKey,
        string? ResetReason,
        bool ResetHistory,
        int EffectiveSamplesPerFrame,
        int PreviousAccumulatedFrames,
        int NextAccumulatedFrames,
        bool AlreadyConverged);

    internal static FrameHistoryDecision EvaluateFrameHistory(
        OriginalFrameScene frame,
        int width,
        int height,
        PathTracingOptions options,
        bool capture,
        PathTracingHistoryKey? committedKey,
        int committedAccumulatedFrames,
        string invalidationReason = "FirstFrame",
        string? committedSkyHash = null,
        string? currentSkyHash = null,
        AutoEmissiveOptions? committedAutoEmissive = null,
        AutoEmissiveOptions? currentAutoEmissive = null)
    {
        var currentKey = PathTracingHistoryKey.Create(frame, width, height, options);
        if (capture && currentKey.InteractiveDownsampled)
            currentKey = currentKey with { InteractiveDownsampled = false };

        string? resetReason = committedKey is null && !options.ResetHistory && options.ProgressiveAccumulation
            ? invalidationReason
            : PathTracingHistoryKey.EvaluateResetReason(committedKey, currentKey, options.ResetHistory);
        if (resetReason is null && options.ProgressiveAccumulation
            && !string.Equals(committedSkyHash, currentSkyHash, StringComparison.Ordinal))
            resetReason = "LightingChanged";
        if (resetReason is null && options.ProgressiveAccumulation && committedAutoEmissive != currentAutoEmissive)
            resetReason = "SceneMaterialChanged";
        bool resetHistory = resetReason is not null;

        bool interactiveMotion = !capture && (options.Interactive
            || (options.ProgressiveAccumulation && options.MaxAccumulatedFrames > 1
                && resetReason is "CameraChanged" or "SceneGeometryChanged" or "SceneMaterialChanged" or "LightingChanged"));
        int effectiveSpp = interactiveMotion
            ? Math.Min(options.SamplesPerFrame, options.InteractiveSamplesPerFrame)
            : (capture ? options.SamplesPerFrame : options.EffectiveSamplesPerFrame);

        int previousAccumulated = resetHistory ? 0 : committedAccumulatedFrames;
        bool alreadyConverged = !resetHistory && options.ProgressiveAccumulation && previousAccumulated >= options.MaxAccumulatedFrames;
        int nextAccumulated = alreadyConverged ? previousAccumulated : Math.Min(previousAccumulated + 1, options.MaxAccumulatedFrames);
        // Preserve committed history provenance when alreadyConverged skips tracing so a stationary
        // interactive click over already-converged full-sample history keeps clean history intact,
        // while capped interactive history remains marked downsampled until upgraded.
        var nextCommittedKey = alreadyConverged && committedKey is not null ? committedKey : currentKey;

        return new FrameHistoryDecision(
            CurrentKey: currentKey,
            NextCommittedKey: nextCommittedKey,
            ResetReason: resetReason,
            ResetHistory: resetHistory,
            EffectiveSamplesPerFrame: effectiveSpp,
            PreviousAccumulatedFrames: previousAccumulated,
            NextAccumulatedFrames: nextAccumulated,
            AlreadyConverged: alreadyConverged);
    }

    internal void Record(
        D3D12RecordingContext context,
        OriginalFrameScene frame,
        D3D12GpuTarget output,
        D3D12GpuTarget depth,
        ID3D12Resource? vertexBuffer,
        ID3D12Resource? indexBuffer,
        bool capture,
        D3D12SkyEnvironmentPass.PreparedSky? sky = null,
        D3D12SkyEnvironmentPass? skyPass = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(frame);
        var options = frame.Options?.PathTracing ?? PathTracingOptions.Default;
        options.Validate();

        if (output.Format != Format.R16G16B16A16_Float || depth.Format != Format.D32_Float_S8X24_UInt)
            throw new ArgumentException("Path tracing requires R16G16B16A16_Float linear HDR output and D32_Float_S8X24_UInt depth.", nameof(output));

        int width = output.Width, height = output.Height;
        var sceneSnapshot = frame.Surface.Snapshot;
        bool straightAlpha = frame.Options?.AlphaOutput == FrameAlphaOutput.Straight;
        var background = frame.Options?.BackgroundColor ?? new Vector4(20f / 255f, 24f / 255f, 32f / 255f, 1f);

        var caps = QueryCapabilities();
        bool useHardware = options.UseHardwareRayTracing && caps.HardwareAvailable;
        if (!useHardware && (!caps.Compute || caps.ShaderModel < 60 || !caps.CompilerAvailable))
            throw new NotSupportedException(caps.UnavailableReason ?? "Path tracing requires Shader Model 6.0 compute and DXC.");

        string currentSkyHash = sky?.Descriptor.ComputeFullIdentityHash() ?? "off";
        var autoEmissive = frame.Options?.AutoEmissive ?? frame.Options?.ModernV2?.AutoEmissive;
        var decision = EvaluateFrameHistory(
            frame,
            width,
            height,
            options,
            capture,
            committedKey,
            committedAccumulatedFrames,
            invalidationReason,
            committedSkyHash,
            currentSkyHash,
            committedAutoEmissive,
            autoEmissive);
        var currentKey = decision.CurrentKey;
        string? resetReason = decision.ResetReason;
        bool resetHistory = decision.ResetHistory;
        int effectiveSpp = decision.EffectiveSamplesPerFrame;

        if (sceneSnapshot.Indices.Length == 0)
        {
            var clearColor = ResolveEmptyBackground(background, options.ShadingMode, straightAlpha);
            context.Transition(output, ResourceStates.RenderTarget);
            context.Transition(depth, ResourceStates.DepthWrite);
            context.Commands.ClearRenderTargetView(output.Handle, clearColor);
            context.Commands.ClearDepthStencilView(depth.Handle, ClearFlags.Depth | ClearFlags.Stencil, 0f, 0);
            output.Initialized = true;
            depth.Initialized = true;
            if (sky is { Descriptor.RenderBackground: true } && !(straightAlpha && background.W < 0.999f))
                skyPass?.RecordBackground(context, output, frame, sky);
            pendingKey = currentKey;
            pendingSkyHash = currentSkyHash;
            pendingAutoEmissive = autoEmissive;
            pendingAccumulatedFrames = 1;
            hasPendingCommit = true;
            pendingStatistics = new D3D12PathTracingStatistics(
                Active: true,
                UsedHardwareRayTracing: useHardware,
                BackendIdentity: useHardware ? "PathTracing-DXR" : (runtime.IsWarp ? "PathTracing-SoftwareBVH-WARP" : "PathTracing-SoftwareBVH"),
                ShadingMode: options.ShadingMode,
                RequestedSamplesPerFrame: options.SamplesPerFrame,
                EffectiveSamplesPerFrame: effectiveSpp,
                MaxBounces: options.MaxBounces,
                ProgressiveAccumulation: options.ProgressiveAccumulation,
                AccumulatedFrames: 1,
                MaxAccumulatedFrames: options.MaxAccumulatedFrames,
                HistoryReset: true,
                HistoryResetReason: PathTracingHistoryKey.EmptySceneResetReason,
                FireflyClamp: options.FireflyClamp,
                Denoiser: options.Denoiser,
                Width: width,
                Height: height,
                DispatchCount: 0);
            return;
        }

        var buffers = AcquireHistoryBuffers(context, width, height);
        int previousAccumulated = decision.PreviousAccumulatedFrames;
        bool alreadyConverged = decision.AlreadyConverged;
        int nextAccumulated = decision.NextAccumulatedFrames;

        string backendIdentity = runtime.IsWarp ? "PathTracing-SoftwareBVH-WARP" : "PathTracing-SoftwareBVH";
        int dispatches = 0;

        if (!alreadyConverged)
        {
            bool dynamicGeometry = sceneSnapshot.HasDynamicVertices;
            bool gpuDeferredTriangles = useHardware && sceneSnapshot.HasDeferredDeformation && vertexBuffer is not null && indexBuffer is not null;
            var ptScene = gpuDeferredTriangles ? RayGiScene.FromOriginalForGpu(frame) : RayGiScene.FromOriginal(frame);
            RayGiBvh? bvh = useHardware ? null : ptScene.Bvh;

            ID3D12Resource Upload<T>(string name, ReadOnlySpan<T> data, object identity) where T : unmanaged
                => cache.BufferByIdentity("pt:" + name, MemoryMarshal.AsBytes(data), ResourceStates.NonPixelShaderResource, identity);

            ID3D12Resource triangles;
            ID3D12Resource? gpuBlasPositions = null;
            if (gpuDeferredTriangles)
            {
                var built = cache.GpuSkinning.BuildRayGiTriangles(frame, vertexBuffer!, indexBuffer!);
                triangles = built.Triangles;
                gpuBlasPositions = built.BlasPositions;
            }
            else
            {
                triangles = Upload("triangles", ptScene.Triangles, ptScene.GeometryIdentity);
            }

            ID3D12Resource materials;
            if (autoEmissive is { Enabled: true })
            {
                var ptMaterials = ptScene.Materials.ToArray();
                for (int m = 0; m < ptMaterials.Length && m < sceneSnapshot.Materials.Count; m++)
                {
                    var src = ptMaterials[m];
                    var effEmission = AutoEmissiveMath.ResolveEffectiveEmission(sceneSnapshot.Materials[m], autoEmissive);
                    ptMaterials[m] = new(src.DiffuseFactor, new Vector4(effEmission, 0f), src.DiffuseTexture, src.SphereTexture, src.Parameters, src.Flags);
                }
                materials = context.Own(UploadFrameBuffer<RayGiMaterialGpu>(ptMaterials));
            }
            else
            {
                materials = Upload("materials", ptScene.Materials, ptScene.MaterialIdentity);
            }
            var texels = Upload("texels", ptScene.Texels, ptScene.TexelIdentity);

            bool hasTextureMorph = !ptScene.DiffuseTextureFactors.IsEmpty;
            var diffuseFactors = hasTextureMorph
                ? Upload("diffuse-factors", ptScene.DiffuseTextureFactors, ptScene.MaterialIdentity)
                : Upload<RayGiDiffuseTextureFactorGpu>("diffuse-factors-dummy", DummyDiffuseFactors, DummyIdentity);

            bool hasSubTexture = !ptScene.SubTextureUvs.IsEmpty;
            var subTextureUvs = hasSubTexture
                ? Upload("subtexture-uv1", ptScene.SubTextureUvs, ptScene.SubTextureUvIdentity)
                : Upload<RayGiSubTextureUvGpu>("subtexture-uv1-dummy", DummySubTextureUvs, DummyIdentity);

            var extraMaterials = BuildMaterialExtras(frame, sky);
            var extraMatBuffer = context.Own(UploadFrameBuffer(extraMaterials));

            var nativeLights = NativeRayGiLights.From(frame);
            var nativeLightBuffer = nativeLights.UploadRows.Length > 0
                ? Upload<NativeRayGiLight>("native-lights", nativeLights.UploadRows, nativeLights)
                : Upload<NativeRayGiLight>("native-lights-dummy", DummyNativeLights, DummyIdentity);

            ReadOnlySpan<RayGiBvhNodeGpu> nodes = useHardware ? [] : bvh!.Nodes;
            var gpuNodes = useHardware
                ? Upload<RayGiBvhNodeGpu>("nodes-dummy", DummyBvhNodes, DummyIdentity)
                : Upload("nodes", nodes.Length == 0 ? DummyBvhNodes : nodes, ptScene.GeometryIdentity);
            var gpuOrder = useHardware
                ? Upload<uint>("order-dummy", DummyTriangleOrder, DummyIdentity)
                : Upload("order", bvh!.TriangleOrder.Length == 0 ? DummyTriangleOrder : bvh.TriangleOrder, ptScene.GeometryIdentity);

            compiler ??= runtime.GetOrCreateDxcCompiler();
            D3D12HardwareRayGi.AccelerationStructure? acceleration = null;
            if (useHardware)
            {
                acceleration = D3D12HardwareRayGi.GetAccelerationStructure(
                    context, cache, ptScene, dynamicGeometry,
                    triangleBuffer: triangles, compiler: compiler,
                    positionBuffer: gpuBlasPositions,
                    deferredSnapshot: gpuDeferredTriangles ? sceneSnapshot : null);
                backendIdentity = "PathTracing-" + acceleration.BackendIdentity;
            }

            var camera = frame.Options?.CameraOverride ?? sceneSnapshot.Camera;
            var viewProj = camera.ViewProjection(width, height);
            if (!Matrix4x4.Invert(viewProj, out var invViewProj))
                throw new InvalidOperationException("Camera view-projection matrix must be invertible for path tracing.");

            var lightDir = Vector3.Normalize(sceneSnapshot.LightDirection);
            var primaryColor = Vector3.Max(frame.Surface.Profile.LightAmbient, Vector3.Zero);
            bool hasPrimaryLight = OriginalStyleHelpers.HasPrimaryLight(frame.Surface.Profile);
            uint flags = (options.ProgressiveAccumulation ? 1u : 0u)
                | (resetHistory ? 2u : 0u)
                | (nativeLights.HasReceiverMasks ? 4u : 0u)
                | (straightAlpha ? 8u : 0u)
                | (camera.LeftHanded ? 16u : 0u)
                | (hasPrimaryLight ? 32u : 0u);

            uint frameSeed = unchecked((uint)previousAccumulated * 0x9e3779b9u ^ 0x517cc1b7u);
            float maxRayDistance = MathF.Max(1000f, camera.Far);
            var ptBackground = options.ShadingMode == PathTracingShadingMode.ToonHybrid
                ? background
                : new Vector4(D3D12ColorSpace.DecodeSrgb(background.X), D3D12ColorSpace.DecodeSrgb(background.Y), D3D12ColorSpace.DecodeSrgb(background.Z), background.W);
            var constants = new PtConstantsGpu(
                Dispatch: new((uint)width, (uint)height, (uint)effectiveSpp, frameSeed),
                Counts: new((uint)ptScene.TriangleCount, (uint)ptScene.Materials.Length, (uint)nodes.Length, (uint)nativeLights.Values.Length),
                Config: new((uint)options.MaxBounces, (uint)options.ShadingMode, (uint)previousAccumulated, flags),
                LightDirDist: new(lightDir, maxRayDistance),
                LightColorEnv: new(primaryColor, nativeLights.EnvironmentStrength),
                Tuning: new(0.002f, options.FireflyClamp, 0.026f, options.MaxAccumulatedFrames),
                Background: ptBackground,
                CameraEye: new(camera.Eye, camera.VerticalFovDegrees is null ? 1f : 0f),
                InvViewProj: invViewProj,
                ViewProj: viewProj,
                SphereRotation: ptScene.SphereRotation);

            bool hasSky = sky is not null;
            var tracePipe = GetTracePipeline(useHardware, hasTextureMorph, hasSubTexture, hasSky);
            var commands = context.Commands;
            TransitionBuffer(commands, buffers.Accumulation, ref buffers.AccumulationState, ResourceStates.UnorderedAccess);
            TransitionBuffer(commands, buffers.GuidePosDepth, ref buffers.GuidePosDepthState, ResourceStates.UnorderedAccess);
            TransitionBuffer(commands, buffers.GuideNormalMat, ref buffers.GuideNormalMatState, ResourceStates.UnorderedAccess);
            TransitionBuffer(commands, buffers.GuideAlbedo, ref buffers.GuideAlbedoState, ResourceStates.UnorderedAccess);

            ID3D12DescriptorHeap? skySrvHeap = null;
            if (hasSky)
            {
                skySrvHeap = context.Own(runtime.Device.CreateDescriptorHeap(new DescriptorHeapDescription(
                    DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView, 1, DescriptorHeapFlags.ShaderVisible)));
                runtime.Device.CreateShaderResourceView(sky!.RadianceCube, new ShaderResourceViewDescription
                {
                    Format = sky.RadianceCube.Description.Format,
                    ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.TextureCube,
                    Shader4ComponentMapping = ShaderComponentMapping.Default,
                    TextureCube = new TextureCubeShaderResourceView { MostDetailedMip = 0, MipLevels = sky.RadianceCube.Description.MipLevels, ResourceMinLODClamp = 0f },
                }, skySrvHeap.GetCPUDescriptorHandleForHeapStart());
                commands.SetDescriptorHeaps(skySrvHeap);
            }

            commands.SetComputeRootSignature(tracePipe.Root);
            commands.SetPipelineState(tracePipe.State);
            commands.SetComputeRootConstantBufferView(0, context.UploadConstants(constants));
            commands.SetComputeRootShaderResourceView(1, triangles.GPUVirtualAddress);
            commands.SetComputeRootShaderResourceView(2, materials.GPUVirtualAddress);
            commands.SetComputeRootShaderResourceView(3, texels.GPUVirtualAddress);
            commands.SetComputeRootShaderResourceView(4, gpuNodes.GPUVirtualAddress);
            commands.SetComputeRootShaderResourceView(5, gpuOrder.GPUVirtualAddress);
            commands.SetComputeRootShaderResourceView(6, extraMatBuffer.GPUVirtualAddress);
            commands.SetComputeRootShaderResourceView(7, nativeLightBuffer.GPUVirtualAddress);
            commands.SetComputeRootShaderResourceView(8, diffuseFactors.GPUVirtualAddress);
            commands.SetComputeRootShaderResourceView(9, subTextureUvs.GPUVirtualAddress);
            int uavBase = 10;
            if (useHardware)
            {
                commands.SetComputeRootShaderResourceView(10, acceleration!.TopLevel.GPUVirtualAddress);
                uavBase = 11;
            }
            commands.SetComputeRootUnorderedAccessView(uavBase, buffers.Accumulation.GPUVirtualAddress);
            commands.SetComputeRootUnorderedAccessView(uavBase + 1, buffers.GuidePosDepth.GPUVirtualAddress);
            commands.SetComputeRootUnorderedAccessView(uavBase + 2, buffers.GuideNormalMat.GPUVirtualAddress);
            commands.SetComputeRootUnorderedAccessView(uavBase + 3, buffers.GuideAlbedo.GPUVirtualAddress);
            commands.SetComputeRootUnorderedAccessView(uavBase + 4, buffers.Diagnostics.GPUVirtualAddress);
            if (hasSky)
            {
                var d = sky!.Descriptor;
                var skyConst = new PtSkyConstantsGpu(
                    new(d.LinearAmbientTint, d.Intensity),
                    new(d.RotationRadians, d.RenderBackground ? 1f : 0f, d.AllowCharacterDiffuseAmbient ? 1f : 0f, 0f));
                commands.SetComputeRootConstantBufferView(tracePipe.SkyCbvRoot, context.UploadConstants(skyConst));
                commands.SetComputeRootDescriptorTable(tracePipe.SkySrvTableRoot, skySrvHeap!.GetGPUDescriptorHandleForHeapStart());
            }

            commands.Dispatch((width + 7) / 8, (height + 7) / 8, 1);
            commands.ResourceBarrierUnorderedAccessView(buffers.Accumulation);
            commands.ResourceBarrierUnorderedAccessView(buffers.GuidePosDepth);
            commands.ResourceBarrierUnorderedAccessView(buffers.GuideNormalMat);
            commands.ResourceBarrierUnorderedAccessView(buffers.GuideAlbedo);
            dispatches++;
        }
        else if (useHardware)
        {
            backendIdentity = "PathTracing-DXR-Converged";
        }

        // Optional geometry-guided spatial / temporal-spatial denoiser pass.
        var cmds = context.Commands;
        ID3D12Resource resolvedRadiance = buffers.Accumulation;
        if (options.Denoiser is RayGiDenoiser.Spatial or RayGiDenoiser.TemporalSpatial)
        {
            compiler ??= runtime.GetOrCreateDxcCompiler();
            var denoisePipe = GetDenoisePipeline();
            TransitionBuffer(cmds, buffers.Accumulation, ref buffers.AccumulationState, ResourceStates.NonPixelShaderResource);
            TransitionBuffer(cmds, buffers.GuidePosDepth, ref buffers.GuidePosDepthState, ResourceStates.NonPixelShaderResource);
            TransitionBuffer(cmds, buffers.GuideNormalMat, ref buffers.GuideNormalMatState, ResourceStates.NonPixelShaderResource);
            TransitionBuffer(cmds, buffers.GuideAlbedo, ref buffers.GuideAlbedoState, ResourceStates.NonPixelShaderResource);
            TransitionBuffer(cmds, buffers.Denoised, ref buffers.DenoisedState, ResourceStates.UnorderedAccess);

            uint denoiseModeFlags = (options.Denoiser == RayGiDenoiser.TemporalSpatial ? 2u : 1u)
                | (straightAlpha ? 4u : 0u);
            var denoiseCb = new DenoiseConstantsGpu(
                new((uint)width, (uint)height, (uint)nextAccumulated, denoiseModeFlags),
                // Mixed frames composite the sharp raster characters after this filter.
                // Estimate stage radiance confidence from the available path samples.
                new(options.ShadingMode == PathTracingShadingMode.PhysicalWithStyledCharacters
                    ? (float)nextAccumulated * effectiveSpp : 0f, 32.0f, 0.25f, 0.08f));
            cmds.SetComputeRootSignature(denoisePipe.Root);
            cmds.SetPipelineState(denoisePipe.State);
            cmds.SetComputeRootConstantBufferView(0, context.UploadConstants(denoiseCb));
            cmds.SetComputeRootShaderResourceView(1, buffers.Accumulation.GPUVirtualAddress);
            cmds.SetComputeRootShaderResourceView(2, buffers.GuidePosDepth.GPUVirtualAddress);
            cmds.SetComputeRootShaderResourceView(3, buffers.GuideNormalMat.GPUVirtualAddress);
            cmds.SetComputeRootShaderResourceView(4, buffers.GuideAlbedo.GPUVirtualAddress);
            cmds.SetComputeRootUnorderedAccessView(5, buffers.Denoised.GPUVirtualAddress);
            cmds.Dispatch((width + 7) / 8, (height + 7) / 8, 1);
            cmds.ResourceBarrierUnorderedAccessView(buffers.Denoised);
            TransitionBuffer(cmds, buffers.Denoised, ref buffers.DenoisedState, ResourceStates.PixelShaderResource);
            resolvedRadiance = buffers.Denoised;
            dispatches++;
        }
        else
        {
            TransitionBuffer(cmds, buffers.Accumulation, ref buffers.AccumulationState, ResourceStates.PixelShaderResource);
        }

        TransitionBuffer(cmds, buffers.GuidePosDepth, ref buffers.GuidePosDepthState, ResourceStates.PixelShaderResource);

        // Fullscreen resolve to the frame's output RTV + primary DSV (enables ToonHybrid authored outlines).
        var resolvePipe = GetResolvePipeline(output.Format, depth.Format);
        cmds.UnsetRenderTargets();
        context.Transition(output, ResourceStates.RenderTarget);
        context.Transition(depth, ResourceStates.DepthWrite);
        cmds.OMSetRenderTargets(output.Handle, depth.Handle);
        cmds.RSSetViewport(0, 0, width, height, 0, 1);
        cmds.RSSetScissorRect(new RawRect(0, 0, width, height));
        cmds.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        cmds.SetGraphicsRootSignature(resolvePipe.Root);
        cmds.SetPipelineState(resolvePipe.State);
        cmds.SetGraphicsRootConstantBufferView(0, context.UploadConstants(new ResolveConstantsGpu(
            new((uint)width, (uint)height, (uint)options.ShadingMode, straightAlpha ? 1u : 0u))));
        cmds.SetGraphicsRootShaderResourceView(1, resolvedRadiance.GPUVirtualAddress);
        cmds.SetGraphicsRootShaderResourceView(2, buffers.GuidePosDepth.GPUVirtualAddress);
        cmds.DrawInstanced(3, 1, 0, 0);
        output.Initialized = true;
        depth.Initialized = true;

        pendingKey = decision.NextCommittedKey;
        pendingSkyHash = currentSkyHash;
        pendingAutoEmissive = autoEmissive;
        pendingAccumulatedFrames = nextAccumulated;
        hasPendingCommit = true;

        pendingStatistics = new D3D12PathTracingStatistics(
            Active: true,
            UsedHardwareRayTracing: useHardware,
            BackendIdentity: backendIdentity,
            ShadingMode: options.ShadingMode,
            RequestedSamplesPerFrame: options.SamplesPerFrame,
            EffectiveSamplesPerFrame: effectiveSpp,
            MaxBounces: options.MaxBounces,
            ProgressiveAccumulation: options.ProgressiveAccumulation,
            AccumulatedFrames: nextAccumulated,
            MaxAccumulatedFrames: options.MaxAccumulatedFrames,
            HistoryReset: resetHistory,
            HistoryResetReason: resetReason ?? "None",
            FireflyClamp: options.FireflyClamp,
            Denoiser: options.Denoiser,
            Width: width,
            Height: height,
            DispatchCount: dispatches);
    }

    internal static Color4 ResolveEmptyBackground(Vector4 background, PathTracingShadingMode shadingMode, bool straightAlpha)
    {
        if (!float.IsFinite(background.X) || !float.IsFinite(background.Y) || !float.IsFinite(background.Z) || !float.IsFinite(background.W))
            background = new Vector4(0f, 0f, 0f, 1f);
        float a = Math.Clamp(background.W, 0f, 1f);
        var rgb = D3D12ColorSpace.SrgbToLinear(new Vector3(background.X, background.Y, background.Z));
        if (straightAlpha && a <= 1e-4f)
            return new Color4(0f, 0f, 0f, a);
        if (straightAlpha) rgb *= a;
        return new Color4(rgb.X, rgb.Y, rgb.Z, a);
    }

    private PersistentHistoryBuffers AcquireHistoryBuffers(D3D12RecordingContext context, int width, int height)
    {
        if (historyBuffers is not null && historyBuffers.Width == width && historyBuffers.Height == height && historyOwner is not null)
        {
            context.Own(historyOwner.Lease());
            pendingStateRestore = HistoryBufferStateSnapshot.Capture(historyBuffers);
            runtime.OnAbort(AbortFrame);
            return historyBuffers;
        }
        pendingHistoryOwner?.Dispose();
        pendingHistoryOwner = null;
        pendingHistoryBuffers = null;
        var created = new PersistentHistoryBuffers(runtime.Device, width, height);
        var owner = new D3D12RetainedResource(new object(), created);
        pendingHistoryBuffers = created;
        pendingHistoryOwner = owner;
        pendingStateRestore = null;
        context.Own(owner.Lease());
        runtime.OnAbort(AbortFrame);
        return created;
    }

    private ID3D12Resource UploadFrameBuffer<T>(ReadOnlySpan<T> data) where T : unmanaged
    {
        var bytes = MemoryMarshal.AsBytes(data);
        int byteCount = Math.Max(bytes.Length, 16);
        var resource = runtime.Device.CreateCommittedResource(HeapType.Upload,
            ResourceDescription.Buffer((ulong)byteCount), ResourceStates.GenericRead);
        var mapped = resource.Map<byte>(0, byteCount);
        try { bytes.CopyTo(mapped); }
        finally { resource.Unmap(0); }
        runtime.BufferUploads++;
        return resource;
    }

    private static PtMaterialExtraGpu[] BuildMaterialExtras(OriginalFrameScene frame, D3D12SkyEnvironmentPass.PreparedSky? sky = null)
    {
        var scene = frame.Surface.Snapshot;
        var profile = frame.Surface.Profile;
        var extras = new PtMaterialExtraGpu[scene.Materials.Count];
        for (int i = 0; i < scene.Materials.Count; i++)
        {
            var mat = scene.Materials[i];
            var binding = frame.Surface.Materials[i];
            var flags = frame.Materials[i];
            var host = OriginalStyleMath.ResolveHostColors(mat, profile, flags.UseSceneLighting);
            var toon = flags.UseSceneLighting ? Vector3.Zero : OriginalStyleHelpers.ResolveTextureMorphToon(binding);
            float sphereMode = binding.SphereMode == OriginalSphereMode.SubTexture && binding.SubTextureAdditive
                ? 4f : (float)binding.SphereMode;
            float roughness = Math.Clamp(MathF.Sqrt(2f / (MathF.Max(mat.Shininess, 0f) + 2f)), 0.05f, 1f);
            float metallic = 0f;
            float isCharacter = (sky is not null && sky.Descriptor.IsCharacterMaterial(i, flags)) ? 1f : 0f;
            extras[i] = new PtMaterialExtraGpu(
                EgColor: host.EgColor,
                ToonShadowColor: new(toon, 1f),
                SpecularPower: host.SpecularPower,
                Flags: new(flags.UseSceneLighting ? 1f : 0f, sphereMode, flags.ReceiveSelfShadow ? 1f : 0f, mat.DiffuseTexture >= 0 ? 1f : 0f),
                RoughnessMetallic: new(roughness, metallic, isCharacter, flags.PhysicalStage ? 1f : 0f),
                SphereMultiply: binding.TextureFactors.Sphere.Multiply,
                SphereAdd: binding.TextureFactors.Sphere.Add);
        }
        return extras;
    }

    private static void TransitionBuffer(ID3D12GraphicsCommandList commands, ID3D12Resource resource, ref ResourceStates current, ResourceStates target)
    {
        if (current == target) return;
        commands.ResourceBarrierTransition(resource, current, target);
        current = target;
    }

    private TracePipeline GetTracePipeline(bool hardware, bool textureMorph, bool subTexture, bool skyEnv)
    {
        var key = (hardware, textureMorph, subTexture, skyEnv);
        if (tracePipelines.TryGetValue(key, out var found)) return found;
        compiler ??= runtime.GetOrCreateDxcCompiler();
        var defines = new Dictionary<string, string?>();
        if (hardware) defines.Add("PT_HARDWARE", "1");
        if (skyEnv) defines.Add("PT_SKY_ENV", "1");
        string source = D3D12PathTracingShaders.TraceShaderSource(hardware, textureMorph, subTexture, skyEnv);
        var shader = compiler.CompileCompute(source, "CSPathTrace", hardware ? "cs_6_5" : "cs_6_0", defines);

        var parameters = new List<RootParameter>
        {
            new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 0), ShaderVisibility.All),
        };
        for (int t = 0; t <= 8; t++)
            parameters.Add(new(RootParameterType.ShaderResourceView, new RootDescriptor(t, 0), ShaderVisibility.All));
        if (hardware)
            parameters.Add(new(RootParameterType.ShaderResourceView, new RootDescriptor(9, 0), ShaderVisibility.All));
        for (int u = 0; u <= 4; u++)
            parameters.Add(new(RootParameterType.UnorderedAccessView, new RootDescriptor(u, 0), ShaderVisibility.All));
        int skyCbvRoot = -1;
        int skySrvTableRoot = -1;
        StaticSamplerDescription[] staticSamplers = [];
        if (skyEnv)
        {
            skyCbvRoot = parameters.Count;
            parameters.Add(new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 2), ShaderVisibility.All));
            skySrvTableRoot = parameters.Count;
            parameters.Add(new(new RootDescriptorTable(new DescriptorRange(DescriptorRangeType.ShaderResourceView, 1, 0, 2)), ShaderVisibility.All));
            staticSamplers =
            [
                new StaticSamplerDescription(ShaderVisibility.All, 0, 2)
                {
                    Filter = Filter.MinMagMipLinear,
                    AddressU = TextureAddressMode.Clamp,
                    AddressV = TextureAddressMode.Clamp,
                    AddressW = TextureAddressMode.Clamp,
                    MinLOD = 0f,
                    MaxLOD = float.MaxValue,
                },
            ];
        }

        var root = runtime.CreateRootSignature(new RootSignatureDescription(RootSignatureFlags.None, parameters.ToArray(), staticSamplers), RootSignatureVersion.Version10);
        try
        {
            runtime.ShaderCompilations++;
            runtime.PipelineCreations++;
            var state = runtime.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = root,
                ComputeShader = shader.Dxil,
            });
            var created = new TracePipeline(root, state, skyCbvRoot, skySrvTableRoot);
            tracePipelines.Add(key, created);
            return created;
        }
        catch { root.Dispose(); throw; }
    }

    private DenoisePipeline GetDenoisePipeline()
    {
        if (denoisePipeline is not null) return denoisePipeline;
        compiler ??= runtime.GetOrCreateDxcCompiler();
        var shader = compiler.CompileCompute(D3D12PathTracingShaders.DenoiserSource, "CSDenoise", "cs_6_0");
        RootParameter[] parameters =
        [
            new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 0), ShaderVisibility.All),
            new(RootParameterType.ShaderResourceView, new RootDescriptor(0, 0), ShaderVisibility.All),
            new(RootParameterType.ShaderResourceView, new RootDescriptor(1, 0), ShaderVisibility.All),
            new(RootParameterType.ShaderResourceView, new RootDescriptor(2, 0), ShaderVisibility.All),
            new(RootParameterType.ShaderResourceView, new RootDescriptor(3, 0), ShaderVisibility.All),
            new(RootParameterType.UnorderedAccessView, new RootDescriptor(0, 0), ShaderVisibility.All),
        ];
        var root = runtime.CreateRootSignature(new RootSignatureDescription(RootSignatureFlags.None, parameters), RootSignatureVersion.Version10);
        try
        {
            runtime.ShaderCompilations++;
            runtime.PipelineCreations++;
            var state = runtime.CreateComputePipelineState(new ComputePipelineStateDescription
            {
                RootSignature = root,
                ComputeShader = shader.Dxil,
            });
            return denoisePipeline = new DenoisePipeline(root, state);
        }
        catch { root.Dispose(); throw; }
    }

    private ResolvePipeline GetResolvePipeline(Format colorFormat, Format depthFormat)
    {
        var key = (colorFormat, depthFormat);
        if (resolvePipelines.TryGetValue(key, out var found)) return found;
        if (resolveShaders is null)
        {
            const ShaderFlags flags = ShaderFlags.EnableStrictness | ShaderFlags.IeeeStrictness;
            resolveShaders = (
                D3D12FxcShaderCache.Compile(D3D12PathTracingShaders.ResolveSource, "VSResolve", "pathtrace-resolve.hlsl", "vs_5_1", flags),
                D3D12FxcShaderCache.Compile(D3D12PathTracingShaders.ResolveSource, "PSResolve", "pathtrace-resolve.hlsl", "ps_5_1", flags));
            runtime.ShaderCompilations += 2;
        }
        RootParameter[] parameters =
        [
            new(RootParameterType.ConstantBufferView, new RootDescriptor(0, 0), ShaderVisibility.Pixel),
            new(RootParameterType.ShaderResourceView, new RootDescriptor(0, 0), ShaderVisibility.Pixel),
            new(RootParameterType.ShaderResourceView, new RootDescriptor(1, 0), ShaderVisibility.Pixel),
        ];
        var root = runtime.CreateRootSignature(new RootSignatureDescription(RootSignatureFlags.None, parameters), RootSignatureVersion.Version10);
        try
        {
            runtime.PipelineCreations++;
            var depthState = DepthStencilDescription.Default;
            depthState.DepthEnable = true;
            depthState.DepthFunc = ComparisonFunction.Always;
            depthState.DepthWriteMask = DepthWriteMask.All;
            var state = runtime.CreateGraphicsPipelineState(new GraphicsPipelineStateDescription
            {
                RootSignature = root,
                VertexShader = resolveShaders.Value.Vertex,
                PixelShader = resolveShaders.Value.Pixel,
                BlendState = BlendDescription.Opaque,
                SampleMask = uint.MaxValue,
                RasterizerState = RasterizerDescription.CullNone,
                DepthStencilState = depthState,
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats = [colorFormat],
                DepthStencilFormat = depthFormat,
                SampleDescription = new(1, 0),
            });
            var created = new ResolvePipeline(root, state);
            resolvePipelines.Add(key, created);
            return created;
        }
        catch { root.Dispose(); throw; }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        AbortFrame();
        historyOwner?.Dispose();
        historyOwner = null;
        historyBuffers = null;
        foreach (var p in tracePipelines.Values) { p.State.Dispose(); p.Root.Dispose(); }
        tracePipelines.Clear();
        denoisePipeline?.State.Dispose();
        denoisePipeline?.Root.Dispose();
        denoisePipeline = null;
        foreach (var p in resolvePipelines.Values) { p.State.Dispose(); p.Root.Dispose(); }
        resolvePipelines.Clear();
    }
}
