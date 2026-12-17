// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Core;

namespace Yukiori.Rendering.D3D12;

public readonly record struct D3D12ShaderStyleWarmupVariant(
    string StyleId,
    D3D12PluginShaderModule Module,
    D3D12StyleShaderHookMask? EffectiveHooksOverride = null,
    D3D12StyleGeometryRequirements? EffectiveGeometryOverride = null,
    bool CharacterToon = true,
    bool PreserveDirectLightPalette = false);

public sealed record D3D12ShaderWarmupSpec
{
    public bool Gi { get; init; }
    public LightingMode GiMode { get; init; } = LightingMode.HardwareRayTracing;
    public RayGiComposition GiComposition { get; init; } = RayGiComposition.Additive;
    public bool IncludeGiDenoiser { get; init; }
    public bool IncludeGiTemporal { get; init; }
    public bool IncludeGiHalfRes { get; init; }
    public bool IncludePositionGather { get; init; }
    public bool NativeLights { get; init; }
    public bool TextureMorph { get; init; }
    public bool SubTexture { get; init; }
    public bool Outline { get; init; } = true;
    public bool CharacterOutline { get; init; }
    public SmaaQuality? SmaaQuality { get; init; }
    public bool SmaaAlphaCoverage { get; init; }
    public bool IncludeFxaa { get; init; }
    public bool IncludeFxaaAlphaCoverage { get; init; }
    public bool IncludeNativeTaa { get; init; }
    public bool IncludeStandaloneRcas { get; init; }
    public bool IncludeFsr1 { get; init; }
    public bool IncludeRenderScale { get; init; }
    public bool IncludeAlphaResolve { get; init; }
    public bool IncludeSpatialAccumulation { get; init; }
    public bool IncludeLightGizmos { get; init; }
    public bool IncludeGpuSkinning { get; init; }
    public RenderPipelineMode PipelineMode { get; init; } = RenderPipelineMode.ModernV2;
    public bool IncludeModernV2Core { get; init; }
    public IReadOnlyList<ModernV2.ModernV2PluginSurfaceShaderSpec> ModernV2PluginVariants { get; init; } = [];
    public bool PathTracingUseHardware { get; init; } = true;
    public RayGiDenoiser PathTracingDenoiser { get; init; } = RayGiDenoiser.TemporalSpatial;
    public PathTracingShadingMode PathTracingShadingMode { get; init; } = PathTracingShadingMode.ToonHybrid;
}

/// <summary>Asynchronous bounded-concurrency shader prewarmer for FXC and DXC variants.
/// Prewarming is strictly best-effort: compile failures are never cached and surface
/// only when a shader is actually requested during rendering.</summary>
public static class D3D12ShaderPrewarmer
{
    private static Exception? lastDxcInitializationError;

    public static int DefaultMaxParallelism => DxcShaderCompiler.DefaultPrewarmParallelism;
    public static Exception? LastDxcInitializationError => Volatile.Read(ref lastDxcInitializationError);

    public static Task PrewarmAsync(
        D3D12ShaderWarmupSpec spec,
        int maxParallelism = 0,
        CancellationToken cancellationToken = default)
        => PrewarmAsync(spec, maxParallelism, explicitDxcCompiler: null, cancellationToken);

    internal static Task PrewarmAsync(
        D3D12ShaderWarmupSpec spec,
        int maxParallelism,
        DxcShaderCompiler? explicitDxcCompiler,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentOutOfRangeException.ThrowIfNegative(maxParallelism);
        if (cancellationToken.IsCancellationRequested) return Task.CompletedTask;

        var fxcRequests = new List<D3D12FxcShaderRequest>();

        if (spec.PipelineMode == RenderPipelineMode.PathTracing)
            fxcRequests.AddRange(D3D12PathTracingShaders.GetResolvePrewarmRequests());

        if (spec.SmaaQuality is { } smaaQuality)
            fxcRequests.AddRange(D3D12SmaaPass.GetPrewarmRequests(smaaQuality, spec.SmaaAlphaCoverage));
        if (spec.IncludeFxaa)
            fxcRequests.AddRange(D3D12FxaaPass.GetPrewarmRequests(spec.IncludeFxaaAlphaCoverage));
        if (spec.IncludeNativeTaa)
            fxcRequests.AddRange(D3D12NativeTaaPass.GetPrewarmRequests());
        if (spec.IncludeStandaloneRcas)
            fxcRequests.AddRange(D3D12RcasPass.GetPrewarmRequests());
        if (spec.IncludeFsr1)
            fxcRequests.AddRange(D3D12Fsr1Pass.GetPrewarmRequests());
        if (spec.IncludeRenderScale)
            fxcRequests.AddRange(D3D12RenderScalePass.GetPrewarmRequests());
        if (spec.IncludeAlphaResolve)
            fxcRequests.AddRange(D3D12AlphaResolvePass.GetPrewarmRequests());
        if (spec.IncludeSpatialAccumulation)
            fxcRequests.AddRange(D3D12SpatialAccumulationPass.GetPrewarmRequests());
        if (spec.IncludeLightGizmos)
            fxcRequests.AddRange(D3D12LightGizmoPass.GetPrewarmRequests());

        var dxcRequests = CollectDxcRequests(spec);

        int totalItems = fxcRequests.Count + dxcRequests.Count;
        if (totalItems == 0) return Task.CompletedTask;

        int concurrency = Math.Min(totalItems, maxParallelism == 0 ? DefaultMaxParallelism : maxParallelism);
        return Task.Run(async () =>
        {
            DxcShaderCompiler? dxcCompiler = explicitDxcCompiler;
            if (dxcCompiler is not null)
            {
                Volatile.Write(ref lastDxcInitializationError, null);
            }
            else if (dxcRequests.Count > 0)
            {
                try
                {
                    dxcCompiler = DxcShaderCompiler.GetOrCreateShared();
                    Volatile.Write(ref lastDxcInitializationError, null);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Volatile.Write(ref lastDxcInitializationError, ex);
                    System.Diagnostics.Trace.TraceWarning($"D3D12ShaderPrewarmer failed to initialize DXC compiler: {ex}");
                }
            }

            using var semaphore = new SemaphoreSlim(concurrency, concurrency);
            var tasks = new List<Task>(totalItems);

            if (dxcCompiler is not null)
            {
                foreach (var req in dxcRequests)
                {
                    var captured = req;
                    tasks.Add(RunBounded(semaphore, () =>
                    {
                        dxcCompiler.TryPrewarmSingle(captured, cancellationToken);
                    }, cancellationToken));
                }
            }

            foreach (var req in fxcRequests)
            {
                var captured = req;
                tasks.Add(RunBounded(semaphore, () =>
                {
                    try
                    {
                        if (!cancellationToken.IsCancellationRequested)
                            D3D12FxcShaderCache.Compile(captured.Source, captured.EntryPoint, captured.SourceName, captured.Profile, captured.Flags, cancellationToken: cancellationToken);
                    }
                    catch (Exception) { }
                }, cancellationToken));
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
        }, CancellationToken.None);
    }

    internal static D3D12ShaderWarmupSpec SpecFromScene(
        OriginalFrameScene frame,
        D3D12SurfaceStyleMap? surfaceStyles = null,
        RayGiOptions? rayGi = null,
        D3D12SpatialUpscalingOptions? spatialUpscaling = null,
        D3D12TemporalUpscalingOptions? temporalUpscaling = null,
        D3D12DiffusionOptions? diffusion = null,
        bool includeLightGizmos = false,
        D3D12SharpeningOptions? sharpening = null,
        D3D12DepthRimOptions? depthRim = null,
        D3D12BloomOptions? bloom = null,
        D3D12ToneCurveOptions? toneCurve = null)
    {
        ArgumentNullException.ThrowIfNull(frame);
        var o = frame.Options;
        var pipelineMode = o?.PipelineMode ?? RenderPipelineMode.ModernV2;
        bool pathTracing = pipelineMode == RenderPipelineMode.PathTracing;
        var ptOptions = o?.PathTracing ?? PathTracingOptions.Default;
        bool gi = !pathTracing && rayGi is { Enabled: true, Strength: > 0 };
        bool subTexture = frame.Surface.Materials.Any(binding => binding.SphereMode == OriginalSphereMode.SubTexture && binding.SphereTexture >= 0);
        bool textureMorph = subTexture || frame.Surface.Materials.Any(binding => !binding.TextureFactors.IsIdentity);
        bool nativeLights = OriginalStyleHelpers.HasNativeLights(frame);
        bool outline = frame.Outline is not null && frame.OutlineOptions is { Eligible: true, ModelWidth: > 0 };
        bool characterOutline = outline && frame.Materials.Any(flags => flags.CharacterOutlineStyle is not null);
        bool straightAlpha = o?.AlphaOutput == FrameAlphaOutput.Straight;

        return new D3D12ShaderWarmupSpec
        {
            Gi = gi,
            GiMode = rayGi?.Mode ?? LightingMode.HardwareRayTracing,
            GiComposition = rayGi?.Composition ?? RayGiComposition.Additive,
            IncludeGiDenoiser = gi && D3D12RayGiDenoiser.IsEnabled(rayGi!),
            IncludeGiTemporal = gi && D3D12RayGiRenderer.IsTemporalEnabled(rayGi),
            IncludeGiHalfRes = gi && rayGi!.PreviewAcceleration,
            IncludePositionGather = (gi && (rayGi?.Mode ?? LightingMode.HardwareRayTracing) == LightingMode.HardwareRayTracing && frame.Surface.Snapshot.HasDynamicVertices)
                || (pathTracing && ptOptions.UseHardwareRayTracing && frame.Surface.Snapshot.HasDynamicVertices),
            NativeLights = nativeLights,
            TextureMorph = textureMorph,
            SubTexture = subTexture,
            Outline = outline,
            CharacterOutline = characterOutline,
            SmaaQuality = !pathTracing && o?.Antialiasing == FrameAntialiasing.Smaa1X ? o.SmaaQuality : null,
            SmaaAlphaCoverage = straightAlpha,
            IncludeFxaa = !pathTracing && o?.Antialiasing == FrameAntialiasing.Fxaa,
            IncludeFxaaAlphaCoverage = straightAlpha,
            IncludeNativeTaa = !pathTracing && o?.Antialiasing == FrameAntialiasing.Taa,
            IncludeStandaloneRcas = sharpening is { IsActive: true },
            IncludeFsr1 = !pathTracing && spatialUpscaling is { Mode: not D3D12SpatialUpscalingMode.Off },
            IncludeRenderScale = (o?.RenderScale ?? 1f) != 1f,
            IncludeAlphaResolve = straightAlpha,
            IncludeSpatialAccumulation = !pathTracing && (o?.SpatialSamples ?? 1) > 1,
            IncludeLightGizmos = includeLightGizmos || (frame.EditorOverlay?.Lines.Count ?? 0) > 0,
            IncludeGpuSkinning = frame.Surface.Snapshot.HasDeferredDeformation,
            PipelineMode = pipelineMode,
            IncludeModernV2Core = pipelineMode == RenderPipelineMode.ModernV2 || (pathTracing && ptOptions.ShadingMode != PathTracingShadingMode.Physical),
            PathTracingUseHardware = ptOptions.UseHardwareRayTracing,
            PathTracingDenoiser = ptOptions.Denoiser,
            PathTracingShadingMode = ptOptions.ShadingMode,
        };
    }

    private static Task RunBounded(SemaphoreSlim semaphore, Action work, CancellationToken cancellationToken)
        => Task.Run(async () =>
        {
            try { await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            try { work(); }
            finally { semaphore.Release(); }
        }, CancellationToken.None);

    private static List<DxcShaderWarmupRequest> CollectDxcRequests(D3D12ShaderWarmupSpec spec)
    {
        var requests = new List<DxcShaderWarmupRequest>();
        bool pathTracing = spec.PipelineMode == RenderPipelineMode.PathTracing;
        if (spec.IncludeModernV2Core || spec.PipelineMode == RenderPipelineMode.ModernV2)
            requests.AddRange(ModernV2.ModernV2ShaderLibrary.GetCorePrewarmRequests());
        if (spec.ModernV2PluginVariants is { Count: > 0 } pluginVariants)
        {
            string basePassSource = ModernV2.ModernV2ShaderLibrary.ReadEmbedded("BasePass.hlsl");
            string outlinePassSource = ModernV2.ModernV2ShaderLibrary.ReadEmbedded("OutlinePass.hlsl");
            foreach (var pluginSpec in pluginVariants)
            {
                if (pluginSpec is null || string.IsNullOrWhiteSpace(pluginSpec.ModuleId) || string.IsNullOrWhiteSpace(pluginSpec.SurfaceHlslSource))
                    continue;

                bool hasOutline = ContainsPluginHook(pluginSpec, ModernV2.ModernV2ShaderAbi.DefaultOutlineHookFunction);
                bool hasSurface = ContainsPluginHook(pluginSpec, ModernV2.ModernV2ShaderAbi.DefaultSurfaceHookFunction);
                if (hasOutline && !hasSurface)
                {
                    requests.Add(new DxcShaderWarmupRequest(
                        outlinePassSource,
                        ModernV2.ModernV2ShaderAbi.DefaultOutlinePixelEntry,
                        "ps_6_0",
                        ModernV2.ModernV2ShaderAbi.BuildPluginOutlineDefines(pluginSpec),
                        ModernV2.ModernV2ShaderAbi.CreatePluginIncludeSource(pluginSpec, ModernV2.ModernV2ShaderAbi.PluginOutlineVirtualPath),
                        "ModernV2/OutlinePass.hlsl"));
                }
                else
                {
                    var inc = ModernV2.ModernV2ShaderAbi.CreatePluginIncludeSource(pluginSpec);
                    var defStd = ModernV2.ModernV2ShaderAbi.BuildPluginPixelDefines(pluginSpec, hasVertexExtras: false);
                    var defExt = ModernV2.ModernV2ShaderAbi.BuildPluginPixelDefines(pluginSpec, hasVertexExtras: true);
                    requests.Add(new DxcShaderWarmupRequest(basePassSource, ModernV2.ModernV2ShaderAbi.DefaultPixelEntry, "ps_6_0", defStd, inc, "ModernV2/BasePass.hlsl"));
                    requests.Add(new DxcShaderWarmupRequest(basePassSource, ModernV2.ModernV2ShaderAbi.DefaultPixelEntry, "ps_6_0", defExt, inc, "ModernV2/BasePass.hlsl"));
                    requests.Add(new DxcShaderWarmupRequest(basePassSource, ModernV2.ModernV2ShaderAbi.DefaultEyeOverHairEntry, "ps_6_0", defStd, inc, "ModernV2/BasePass.hlsl"));
                    requests.Add(new DxcShaderWarmupRequest(basePassSource, ModernV2.ModernV2ShaderAbi.DefaultEyeOverHairEntry, "ps_6_0", defExt, inc, "ModernV2/BasePass.hlsl"));
                }
            }
        }
        if (spec.IncludeGpuSkinning)
        {
            bool hwRay = pathTracing ? spec.PathTracingUseHardware : (spec.Gi && spec.GiMode == LightingMode.HardwareRayTracing);
            bool outline = spec.Outline && (!pathTracing || spec.PathTracingShadingMode != PathTracingShadingMode.Physical);
            requests.AddRange(D3D12GpuSkinning.GetPrewarmRequests(outline, false, hwRay));
        }
        if (pathTracing)
        {
            requests.Add(D3D12PathTracingShaders.GetTracePrewarmRequest(spec.PathTracingUseHardware, spec.TextureMorph, spec.SubTexture));
            if (spec.PathTracingDenoiser is RayGiDenoiser.Spatial or RayGiDenoiser.TemporalSpatial)
                requests.Add(D3D12PathTracingShaders.GetDenoisePrewarmRequest());
            if (spec.IncludePositionGather)
                requests.Add(D3D12HardwareRayGi.GetPositionGatherPrewarmRequest());
            return requests;
        }
        if (!spec.Gi) return requests;
        bool hardware = spec.GiMode == LightingMode.HardwareRayTracing;
        requests.Add(D3D12RayGiShaders.GetPrewarmRequest(hardware, spec.GiComposition, spec.TextureMorph, spec.NativeLights, spec.SubTexture));
        if (spec.IncludeGiTemporal)
            requests.Add(D3D12RayGiTemporalPass.GetPrewarmRequest());
        if (spec.IncludeGiDenoiser)
            requests.Add(D3D12RayGiDenoiser.GetPrewarmRequest());
        if (spec.IncludeGiHalfRes)
            requests.AddRange(D3D12RayGiHalfResPass.GetPrewarmRequests());
        if (spec.IncludePositionGather)
            requests.Add(D3D12HardwareRayGi.GetPositionGatherPrewarmRequest());
        return requests;
    }

    private static bool ContainsPluginHook(ModernV2.ModernV2PluginSurfaceShaderSpec spec, string hookName)
    {
        if (spec.SurfaceHlslSource.Contains(hookName, StringComparison.Ordinal))
            return true;
        if (spec.VirtualIncludes is not null)
        {
            foreach (var value in spec.VirtualIncludes.Values)
            {
                if (!string.IsNullOrEmpty(value) && value.Contains(hookName, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }
}
