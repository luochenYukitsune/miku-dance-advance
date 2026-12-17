// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using CameraSnapshot = Yukiori.Plugins.Contracts.CameraSnapshot;

namespace Yukiori.ViewOutput.D3D12;

/// <summary>
/// Immutable snapshot of active plugin-provided <see cref="IPostProcessEffectDefinition"/> instances.
/// </summary>
public sealed class D3D12ViewPostProcessCatalog
{
    private readonly IReadOnlyDictionary<string, IPostProcessEffectDefinition> effectsById;

    public static D3D12ViewPostProcessCatalog Empty { get; } = new(null);

    public IReadOnlyList<IPostProcessEffectDefinition> Effects { get; }

    public D3D12ViewPostProcessCatalog(IEnumerable<IPostProcessEffectDefinition>? effects = null, string? displayLanguage = null)
    {
        _ = displayLanguage;
        var list = new List<IPostProcessEffectDefinition>();
        var map = new Dictionary<string, IPostProcessEffectDefinition>(StringComparer.Ordinal);
        if (effects is not null)
        {
            foreach (var effect in effects)
            {
                if (effect is null)
                    throw new ArgumentException("Post-process catalog cannot contain null entries.", nameof(effects));
                D3D12StylePresetDefinition.ValidateIdentifier(effect.EffectId, nameof(effect.EffectId));
                if (!map.TryAdd(effect.EffectId, effect))
                    throw new ArgumentException($"Duplicate post-process effect '{effect.EffectId}'.", nameof(effects));
                list.Add(effect);
            }
        }
        Effects = Array.AsReadOnly(list.ToArray());
        effectsById = new ReadOnlyDictionary<string, IPostProcessEffectDefinition>(map);
    }

    public IPostProcessEffectDefinition? FindEffect(string effectId)
    {
        if (string.IsNullOrWhiteSpace(effectId))
            return null;
        return effectsById.TryGetValue(effectId, out var found) ? found : null;
    }
}

/// <summary>
/// Translates <see cref="IPostProcessEffectDefinition"/> instances and ordered runtime stack entries
/// into neutral <see cref="D3D12PostProcessStackDescriptor"/> objects for <see cref="D3D12FrameRenderer"/>.
/// </summary>
public static class D3D12PostProcessPluginAdapter
{
    public static D3D12PostProcessHookPoint ToD3D12HookPoint(PostProcessHookPoint hookPoint) => hookPoint switch
    {
        PostProcessHookPoint.BeforePostProcess => D3D12PostProcessHookPoint.BeforePostProcess,
        PostProcessHookPoint.BeforeBloom => D3D12PostProcessHookPoint.BeforeBloom,
        PostProcessHookPoint.AfterToneCurve => D3D12PostProcessHookPoint.AfterToneCurve,
        PostProcessHookPoint.FinalOutput => D3D12PostProcessHookPoint.FinalOutput,
        _ => throw new ArgumentOutOfRangeException(nameof(hookPoint), $"Unknown PostProcessHookPoint '{hookPoint}'."),
    };

    public static PostProcessHookPoint ToContractHookPoint(D3D12PostProcessHookPoint hookPoint) => hookPoint switch
    {
        D3D12PostProcessHookPoint.BeforePostProcess => PostProcessHookPoint.BeforePostProcess,
        D3D12PostProcessHookPoint.BeforeBloom => PostProcessHookPoint.BeforeBloom,
        D3D12PostProcessHookPoint.AfterToneCurve => PostProcessHookPoint.AfterToneCurve,
        D3D12PostProcessHookPoint.FinalOutput => PostProcessHookPoint.FinalOutput,
        _ => throw new ArgumentOutOfRangeException(nameof(hookPoint), $"Unknown D3D12PostProcessHookPoint '{hookPoint}'."),
    };

    private readonly record struct TemporalSdkDimensionKey(
        D3D12TemporalUpscalingMode Mode,
        int DisplayWidth,
        int DisplayHeight,
        int Quality,
        string PrimaryPath,
        string SecondaryPath);

    private static readonly ConcurrentDictionary<TemporalSdkDimensionKey, (int InputWidth, int InputHeight)> TemporalSdkDimensionCache = new();

    internal static (int RenderWidth, int RenderHeight) ResolveRenderDimensions(
        OriginalFrameScene scene,
        int displayWidth,
        int displayHeight,
        D3D12SpatialUpscalingOptions? spatial,
        D3D12TemporalUpscalingOptions? temporal,
        Func<int, int, D3D12TemporalUpscalingOptions, (int InputWidth, int InputHeight)?>? sdkInputDimensionsResolver = null)
    {
        spatial ??= D3D12SpatialUpscalingOptions.Off;
        temporal ??= D3D12TemporalUpscalingOptions.Off;
        if (temporal.Mode != D3D12TemporalUpscalingMode.Off)
        {
            if (temporal.Mode is D3D12TemporalUpscalingMode.XeSs or D3D12TemporalUpscalingMode.Dlss)
            {
                var queried = sdkInputDimensionsResolver is not null
                    ? sdkInputDimensionsResolver(displayWidth, displayHeight, temporal)
                    : QueryTemporalSdkInputDimensions(displayWidth, displayHeight, temporal);
                if (queried is { } q
                    && q.InputWidth >= 1 && q.InputWidth <= displayWidth
                    && q.InputHeight >= 1 && q.InputHeight <= displayHeight)
                {
                    return (q.InputWidth, q.InputHeight);
                }
                return (displayWidth, displayHeight);
            }
            var tDim = temporal.GetDimensions(displayWidth, displayHeight);
            return (tDim.RenderWidth, tDim.RenderHeight);
        }
        var sDim = spatial.GetDimensions(displayWidth, displayHeight);
        if (spatial.Mode == D3D12SpatialUpscalingMode.Off)
        {
            float renderScale = scene.Options?.RenderScale ?? 1f;
            if (renderScale != 1f)
            {
                float clampedScale = Math.Min(renderScale, 4096f / Math.Max(displayWidth, displayHeight));
                return (
                    Math.Clamp((int)MathF.Round(displayWidth * clampedScale), 1, 4096),
                    Math.Clamp((int)MathF.Round(displayHeight * clampedScale), 1, 4096));
            }
        }
        return (sDim.RenderWidth, sDim.RenderHeight);
    }

    private static (int InputWidth, int InputHeight)? QueryTemporalSdkInputDimensions(
        int displayWidth,
        int displayHeight,
        D3D12TemporalUpscalingOptions temporal)
    {
        if (displayWidth is < 1 or > 4096 || displayHeight is < 1 or > 4096)
            return null;

        if (temporal.Mode == D3D12TemporalUpscalingMode.XeSs)
        {
            string? loaderPath = temporal.LoaderPath ?? Environment.GetEnvironmentVariable("MMD_XESS_RUNTIME_PATH");
            if (string.IsNullOrWhiteSpace(loaderPath) || !Path.IsPathFullyQualified(loaderPath) || !File.Exists(loaderPath))
                return null;
            var key = new TemporalSdkDimensionKey(
                D3D12TemporalUpscalingMode.XeSs,
                displayWidth,
                displayHeight,
                (int)temporal.XeSsQuality,
                Path.GetFullPath(loaderPath),
                "");
            if (TemporalSdkDimensionCache.TryGetValue(key, out var cached))
                return cached;
            try
            {
                using var session = new D3D12FrameSession();
                var query = session.QueryXeSsCapabilities(displayWidth, displayHeight, temporal);
                if (query.Initialized && query.InputWidth >= 1 && query.InputHeight >= 1
                    && query.InputWidth <= displayWidth && query.InputHeight <= displayHeight)
                {
                    var result = (query.InputWidth, query.InputHeight);
                    if (TemporalSdkDimensionCache.Count >= 256)
                        TemporalSdkDimensionCache.Clear();
                    TemporalSdkDimensionCache[key] = result;
                    return result;
                }
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or FileNotFoundException or DllNotFoundException or PlatformNotSupportedException)
            {
                return null;
            }
            return null;
        }

        if (temporal.Mode == D3D12TemporalUpscalingMode.Dlss)
        {
            string? bridgePath = temporal.LoaderPath ?? Environment.GetEnvironmentVariable("MMD_DLSS_BRIDGE_PATH");
            string? sdkDir = temporal.DlssSdkDirectory ?? Environment.GetEnvironmentVariable("MMD_DLSS_SDK_DIRECTORY");
            if (string.IsNullOrWhiteSpace(bridgePath) || string.IsNullOrWhiteSpace(sdkDir)
                || !Path.IsPathFullyQualified(bridgePath) || !Path.IsPathFullyQualified(sdkDir)
                || !File.Exists(bridgePath) || !Directory.Exists(sdkDir)
                || !File.Exists(Path.Combine(sdkDir, "nvngx_dlss.dll")))
                return null;
            var key = new TemporalSdkDimensionKey(
                D3D12TemporalUpscalingMode.Dlss,
                displayWidth,
                displayHeight,
                (int)temporal.DlssQuality,
                Path.GetFullPath(bridgePath),
                Path.GetFullPath(sdkDir));
            if (TemporalSdkDimensionCache.TryGetValue(key, out var cached))
                return cached;
            try
            {
                using var session = new D3D12FrameSession();
                var query = session.QueryDlssCapabilities(displayWidth, displayHeight, temporal);
                if (query.Initialized && query.InputWidth >= 1 && query.InputHeight >= 1
                    && query.InputWidth <= displayWidth && query.InputHeight <= displayHeight)
                {
                    var result = (query.InputWidth, query.InputHeight);
                    if (TemporalSdkDimensionCache.Count >= 256)
                        TemporalSdkDimensionCache.Clear();
                    TemporalSdkDimensionCache[key] = result;
                    return result;
                }
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or FileNotFoundException or DllNotFoundException or PlatformNotSupportedException)
            {
                return null;
            }
            return null;
        }

        return null;
    }

    public static D3D12PostProcessStackDescriptor? BuildStack(
        OriginalFrameScene scene,
        int renderWidth,
        int renderHeight,
        int displayWidth,
        int displayHeight,
        float timeSeconds,
        uint frameIndex,
        D3D12ViewPostProcessCatalog? catalog,
        IReadOnlyList<PostProcessEntrySnapshot>? entries,
        CameraSnapshot? cameraSnapshot = null)
    {
        ArgumentNullException.ThrowIfNull(scene);
        if (catalog is null || catalog.Effects.Count == 0 || entries is null || entries.Count == 0)
            return null;

        List<D3D12PostProcessEffectDescriptor>? activeEffects = null;
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry is null || !entry.Enabled || entry.IsPluginMissing)
                continue;

            var def = catalog.FindEffect(entry.EffectId);
            if (def is null)
                continue; // Safe skip when provider/effect is missing.

            var hookPoint = ToD3D12HookPoint(def.HookPoint);
            int passW = hookPoint == D3D12PostProcessHookPoint.BeforePostProcess ? renderWidth : displayWidth;
            int passH = hookPoint == D3D12PostProcessHookPoint.BeforePostProcess ? renderHeight : displayHeight;

            var subPassDefs = def.GetSubPasses()
                ?? throw new InvalidOperationException($"Post-process effect '{def.EffectId}' returned null sub-pass definitions.");
            if (subPassDefs.Count is < 1 or > D3D12PostProcessEffectDescriptor.MaxSubPasses)
                throw new ArgumentOutOfRangeException(nameof(entries),
                    $"Post-process effect '{def.EffectId}' must define 1..{D3D12PostProcessEffectDescriptor.MaxSubPasses} sub-passes (got {subPassDefs.Count}).");

            var renderData = def.BuildRenderData(new PostProcessBuildContext(
                passW, passH, timeSeconds, frameIndex, cameraSnapshot, entry.Parameters))
                ?? throw new InvalidOperationException($"Post-process effect '{def.EffectId}' returned null render data.");
            var drawPasses = renderData.SubPasses
                ?? throw new InvalidOperationException($"Post-process effect '{def.EffectId}' returned null SubPasses.");

            var drawById = new Dictionary<string, PostProcessSubPassDrawData>(drawPasses.Count, StringComparer.Ordinal);
            for (int d = 0; d < drawPasses.Count; d++)
            {
                var draw = drawPasses[d] ?? throw new ArgumentException($"Null SubPassDrawData in '{def.EffectId}'.");
                if (!drawById.TryAdd(draw.SubPassId, draw))
                    throw new ArgumentException($"Duplicate SubPassDrawData '{draw.SubPassId}' in '{def.EffectId}'.");
            }

            var subPasses = new D3D12PostProcessSubPassDescriptor[subPassDefs.Count];
            for (int s = 0; s < subPassDefs.Count; s++)
            {
                var spDef = subPassDefs[s] ?? throw new ArgumentException($"Null sub-pass definition in '{def.EffectId}'.");
                drawById.TryGetValue(spDef.SubPassId, out var spDraw);

                ReadOnlyMemory<byte> cb = spDraw is not null && !spDraw.ConstantBufferData.IsEmpty
                    ? spDraw.ConstantBufferData.ToArray()
                    : ReadOnlyMemory<byte>.Empty;

                D3D12PluginTextureBinding[]? textures = null;
                if (spDraw?.TextureBindings is { Count: > 0 } srcTex)
                {
                    textures = new D3D12PluginTextureBinding[srcTex.Count];
                    for (int t = 0; t < srcTex.Count; t++)
                        textures[t] = D3D12StylePluginAdapter.ToD3D12TextureBinding(srcTex[t]);
                }

                D3D12PluginBufferBinding[]? buffers = null;
                if (spDraw?.BufferBindings is { Count: > 0 } srcBuf)
                {
                    buffers = new D3D12PluginBufferBinding[srcBuf.Count];
                    for (int b = 0; b < srcBuf.Count; b++)
                        buffers[b] = D3D12StylePluginAdapter.ToD3D12BufferBinding(srcBuf[b]);
                }

                IReadOnlyDictionary<string, string>? defines = null;
                if (spDef.Defines is { Count: > 0 } srcDef)
                {
                    var copy = new Dictionary<string, string>(srcDef.Count, StringComparer.Ordinal);
                    foreach (var (k, v) in srcDef)
                        copy.Add(k, v);
                    defines = new ReadOnlyDictionary<string, string>(copy);
                }

                subPasses[s] = new D3D12PostProcessSubPassDescriptor(
                    spDef.SubPassId,
                    spDef.HlslSource,
                    string.IsNullOrWhiteSpace(spDef.EntryPoint) ? "PSMain" : spDef.EntryPoint,
                    defines,
                    spDef.CacheKeySuffix,
                    cb,
                    textures,
                    buffers);
            }

            var effectDesc = new D3D12PostProcessEffectDescriptor(
                def.EffectId,
                hookPoint,
                Enabled: true,
                NeedsSceneDepth: def.NeedsSceneDepth,
                SubPasses: subPasses);
            effectDesc.Validate(scene.Surface.Snapshot.Textures.Count);

            activeEffects ??= [];
            activeEffects.Add(effectDesc);
        }

        if (activeEffects is null || activeEffects.Count == 0)
            return null;

        var stack = new D3D12PostProcessStackDescriptor(activeEffects, timeSeconds, frameIndex);
        stack.Validate(scene);
        return stack;
    }

    internal static D3D12ViewPostProcessEntry[] DetachEntries(IEnumerable<PostProcessEntrySnapshot>? entries)
    {
        if (entries is null)
            return [];
        var list = new List<D3D12ViewPostProcessEntry>();
        foreach (var entry in entries)
        {
            if (entry is null) continue;
            list.Add(new D3D12ViewPostProcessEntry(
                entry.EffectId,
                entry.Enabled,
                entry.Parameters is { } p ? D3D12StylePluginAdapter.DetachBindingData(p) : null,
                entry.IsPluginMissing));
        }
        return list.ToArray();
    }

    internal static IReadOnlyList<PostProcessEntrySnapshot> ToSnapshots(IReadOnlyList<D3D12ViewPostProcessEntry> entries)
    {
        if (entries.Count == 0) return [];
        var result = new PostProcessEntrySnapshot[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            result[i] = new PostProcessEntrySnapshot(e.EffectId, e.Enabled, e.Parameters, e.IsPluginMissing);
        }
        return result;
    }
}

internal sealed record D3D12ViewPostProcessEntry(
    string EffectId,
    bool Enabled,
    StyleMaterialBindingData? Parameters,
    bool IsPluginMissing);
