// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Core;
using Yukiori.Rendering.D3D12;

namespace Yukiori.ViewOutput.D3D12;

internal static class D3D12ViewQuality
{
    internal static void ValidateDiffusion(OriginalFrameScene scene, ViewQualityOptions quality)
    {
        var options = quality.EffectiveDiffusion;
        options.Validate();
        if (!options.Enabled || options.Strength == 0) return;
        if (scene.Options?.AlphaOutput != FrameAlphaOutput.Straight
            && scene.Options?.BackgroundColor is { W: not 1f })
            throw new NotSupportedException("Native Diffusion requires opaque input or explicit straight-alpha coverage.");
    }

    internal static D3D12DiffusionOptions Diffusion(ViewQualityOptions quality)
    {
        quality.Validate();
        var options = quality.EffectiveDiffusion;
        return new(options.Enabled, options.Strength, options.Extent);
    }

    internal static D3D12SharpeningOptions Sharpening(ViewQualityOptions quality)
    {
        quality.Validate();
        var options = quality.EffectiveSharpening;
        return new(options.Enabled, options.Sharpness);
    }

    internal static (D3D12DepthRimOptions? DepthRim, D3D12BloomOptions? Bloom, D3D12ToneCurveOptions? ToneCurve) ResolveStylizedPolish(
        bool enabled,
        OriginalFrameScene scene,
        D3D12SurfaceStyleMap surfaceStyles,
        ViewQualityOptions quality)
    {
        bool alphaSupported = scene.Options?.AlphaOutput == FrameAlphaOutput.Straight
            || (scene.Options?.BackgroundColor?.W ?? 1f) == 1f;

        if (quality.Bloom is { } explicitBloom)
        {
            explicitBloom.Validate();
            if (!explicitBloom.Enabled || explicitBloom.Intensity <= 0f || !alphaSupported)
                return (null, null, null);
            return (null, new D3D12BloomOptions(
                Enabled: true,
                Threshold: explicitBloom.Threshold,
                SoftKnee: 0.25f,
                Intensity: explicitBloom.Intensity,
                Scatter: explicitBloom.Scatter), null);
        }

        if (!enabled || surfaceStyles.IsDefault || quality.PipelineMode == RenderPipelineMode.PathTracing)
            return (null, null, null);

        if (quality.PipelineMode == RenderPipelineMode.ModernV2)
        {
            // Modern V2 runs native semantic-masked depth rim and color-preserving HDR tone mapping.
            return (null, alphaSupported ? D3D12StylizedPolishDefaults.Bloom : null, null);
        }

        return (null, null, null);
    }

    internal static OriginalFrameScene ApplyFocusedCharacterShadow(
        bool enabled,
        OriginalFrameScene scene,
        D3D12SurfaceStyleMap surfaceStyles)
    {
        if (!enabled || surfaceStyles.IsDefault || scene.Options?.SelfShadow is not { Generate: true, PartialFar: false } shadow)
            return scene;

        var snapshot = scene.Surface.Snapshot;
        int totalMaterials = snapshot.Materials.Count;
        var focusIndices = new List<int>(totalMaterials);
        for (int i = 0; i < totalMaterials; i++)
        {
            if (i < surfaceStyles.Count && !surfaceStyles.IsDefaultStyle(i))
                focusIndices.Add(i);
            else if (i < scene.Materials.Count && scene.Materials[i].SurfaceEnabled && scene.Materials[i].ReceiveSelfShadow)
                // The primary shadow map is shared across the scene; keep full-scene bounds if non-focused materials receive shadows.
                return scene;
        }

        if (focusIndices.Count == 0 || focusIndices.Count >= totalMaterials)
            return scene;

        var focusedShadow = shadow with
        {
            LightViewProjection = ModernDirectionalShadowProjection.Fit(snapshot, focusIndices),
        };
        return new(
            scene.Surface,
            scene.Outline,
            scene.OutlineOptions,
            scene.Options with { SelfShadow = focusedShadow },
            scene.Materials,
            scene.Lighting,
            scene.EditorOverlay);
    }

    /// <summary>GI owns separate history resources, but follows the same host seek and camera-cut markers as AA.
    /// Preview acceleration is strictly isolated to realtime view rendering and always stripped on offline capture/export.</summary>
    internal static RayGiOptions Gi(ViewQualityOptions quality, ViewTemporalFrameState? state = null,
        bool allowPreviewAcceleration = false)
    {
        quality.Validate(); state ??= new(); state.Validate();
        if (quality.PipelineMode == RenderPipelineMode.PathTracing)
            return RayGiOptions.Off;
        var options = quality.EffectiveGi;
        bool previewAcceleration = allowPreviewAcceleration && options.PreviewAcceleration;
        if (options.Denoiser != RayGiDenoiser.TemporalSpatial)
            return previewAcceleration == options.PreviewAcceleration
                ? options
                : options with { PreviewAcceleration = previewAcceleration };
        return options with
        {
            TemporalHistoryGeneration = state.HistoryGeneration,
            TemporalCameraCutKey = state.CameraCutKey,
            ResetTemporalHistory = state.ResetHistory,
            PreviewAcceleration = previewAcceleration
        };
    }

    // The import purpose opts in only this view submission. Keep the saved preset and explicit pipelines intact.
    internal static ViewQualityOptions ResolvePhysicalStage(ViewQualityOptions quality, OriginalFrameScene scene,
        Func<D3D12RayGiCapabilities> queryCapabilities)
    {
        if (quality.PipelineMode != RenderPipelineMode.ModernV2) return quality;
        var aa = quality.Antialiasing ?? scene.Options?.Antialiasing ?? FrameAntialiasing.Off;
        if (aa == FrameAntialiasing.Taa || OriginalFrameMath.IsMsaa(aa)
            || (quality.SpatialSamples ?? scene.Options?.SpatialSamples ?? 1) > 1
            || quality.EffectiveUpscaling.Mode != ViewUpscalingMode.Off
            || quality.EffectiveTemporalUpscaling.Mode != ViewTemporalUpscalingMode.Off)
            return quality;
        for (int index = 0; index < scene.Materials.Count; index++)
        {
            if (!scene.Materials[index].PhysicalStage || !scene.Materials[index].SurfaceEnabled
                || scene.Surface.Snapshot.Materials[index].IndexCount == 0) continue;
            var caps = queryCapabilities();
            if (!caps.SoftwareAvailable) return quality;
            var options = quality.PathTracing ?? scene.Options?.PathTracing ?? PathTracingOptions.Default;
            return quality with
            {
                PipelineMode = RenderPipelineMode.PathTracing,
                PathTracing = options with { ShadingMode = PathTracingShadingMode.PhysicalWithStyledCharacters },
                Antialiasing = FrameAntialiasing.Off,
                SpatialSamples = 1,
            };
        }
        return quality;
    }

    internal static PathTracingOptions? PathTracing(ViewQualityOptions quality, ViewTemporalFrameState? state = null,
        bool interactive = false, PathTracingOptions? scenePathTracing = null)
    {
        quality.Validate(); state ??= new(); state.Validate();
        if (quality.PipelineMode != RenderPipelineMode.PathTracing) return null;
        var effective = quality.PathTracing ?? scenePathTracing ?? PathTracingOptions.Default;
        effective.Validate();
        return effective with
        {
            HistoryGeneration = state.HistoryGeneration,
            CameraCutKey = state.CameraCutKey,
            ResetHistory = state.ResetHistory,
            Interactive = interactive,
        };
    }

    internal static D3D12TemporalUpscalingOptions Temporal(ViewQualityOptions quality,
        ViewTemporalFrameState? state = null, string? loaderPath = null, string? xessLibraryPath = null,
        string? dlssBridgePath = null, string? dlssSdkDirectory = null)
    {
        quality.Validate(); state ??= new(); state.Validate();
        var options = quality.EffectiveTemporalUpscaling;
        return new()
        {
            Mode = options.Mode switch
            {
                ViewTemporalUpscalingMode.Off => D3D12TemporalUpscalingMode.Off,
                ViewTemporalUpscalingMode.Fsr => D3D12TemporalUpscalingMode.Fsr,
                ViewTemporalUpscalingMode.XeSs => D3D12TemporalUpscalingMode.XeSs,
                ViewTemporalUpscalingMode.Dlss => D3D12TemporalUpscalingMode.Dlss,
                _ => throw new ArgumentOutOfRangeException(nameof(options.Mode))
            },
            QualityPreset = options.QualityPreset switch
            {
                ViewTemporalQualityPreset.NativeAa => D3D12FsrQualityPreset.NativeAa,
                ViewTemporalQualityPreset.Quality => D3D12FsrQualityPreset.Quality,
                ViewTemporalQualityPreset.Balanced => D3D12FsrQualityPreset.Balanced,
                ViewTemporalQualityPreset.Performance => D3D12FsrQualityPreset.Performance,
                ViewTemporalQualityPreset.UltraPerformance => D3D12FsrQualityPreset.UltraPerformance,
                _ => throw new ArgumentOutOfRangeException(nameof(options.QualityPreset))
            },
            XeSsQuality = options.XeSsQuality switch
            {
                ViewXeSsQuality.UltraPerformance => D3D12XeSsQuality.UltraPerformance,
                ViewXeSsQuality.Performance => D3D12XeSsQuality.Performance,
                ViewXeSsQuality.Balanced => D3D12XeSsQuality.Balanced,
                ViewXeSsQuality.Quality => D3D12XeSsQuality.Quality,
                ViewXeSsQuality.UltraQuality => D3D12XeSsQuality.UltraQuality,
                ViewXeSsQuality.UltraQualityPlus => D3D12XeSsQuality.UltraQualityPlus,
                ViewXeSsQuality.NativeAa => D3D12XeSsQuality.AntiAliasing,
                _ => throw new ArgumentOutOfRangeException(nameof(options.XeSsQuality))
            },
            DlssQuality = options.DlssQuality switch
            {
                ViewDlssQuality.Performance => D3D12DlssQuality.Performance,
                ViewDlssQuality.Balanced => D3D12DlssQuality.Balanced,
                ViewDlssQuality.Quality => D3D12DlssQuality.Quality,
                ViewDlssQuality.UltraPerformance => D3D12DlssQuality.UltraPerformance,
                ViewDlssQuality.UltraQuality => D3D12DlssQuality.UltraQuality,
                ViewDlssQuality.NativeAa => D3D12DlssQuality.NativeAa,
                _ => throw new ArgumentOutOfRangeException(nameof(options.DlssQuality))
            },
            // Leave an unspecified provider path null so its own backend environment setting is used.
            // Each explicit component path belongs only to its selected provider.
            LoaderPath = options.Mode switch
            {
                ViewTemporalUpscalingMode.XeSs => xessLibraryPath,
                ViewTemporalUpscalingMode.Dlss => dlssBridgePath,
                _ => loaderPath
            },
            DlssSdkDirectory = options.Mode == ViewTemporalUpscalingMode.Dlss ? dlssSdkDirectory : null,
            FrameTimeMilliseconds = state.FrameTimeMilliseconds ?? options.FrameTimeMilliseconds,
            ResetHistory = state.ResetHistory,
            HistoryGeneration = state.HistoryGeneration,
            CameraCutKey = state.CameraCutKey
        };
    }

    internal static D3D12SpatialUpscalingOptions Upscaling(ViewQualityOptions quality)
    {
        quality.Validate();
        var options = quality.EffectiveUpscaling;
        return new()
        {
            Mode = options.Mode switch
            {
                ViewUpscalingMode.Off => D3D12SpatialUpscalingMode.Off,
                ViewUpscalingMode.Fsr1 => D3D12SpatialUpscalingMode.Fsr1,
                _ => throw new ArgumentOutOfRangeException(nameof(options.Mode))
            },
            QualityPreset = options.QualityPreset switch
            {
                ViewFsr1QualityPreset.UltraQuality => D3D12Fsr1QualityPreset.UltraQuality,
                ViewFsr1QualityPreset.Quality => D3D12Fsr1QualityPreset.Quality,
                ViewFsr1QualityPreset.Balanced => D3D12Fsr1QualityPreset.Balanced,
                ViewFsr1QualityPreset.Performance => D3D12Fsr1QualityPreset.Performance,
                _ => throw new ArgumentOutOfRangeException(nameof(options.QualityPreset))
            },
            EnableRcas = options.EnableRcas,
            RcasSharpness = options.RcasSharpness
        };
    }
}
