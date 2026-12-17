// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Core;
using Yukiori.Rendering.D3D12;
using Yukiori.Rendering.D3D12.ModernV2;

namespace Yukiori.ViewOutput.D3D12;

internal static class D3D12ViewShaderPrewarm
{
    internal static D3D12ShaderWarmupSpec BuildFromViewRequest(
        ViewQualityOptions quality,
        D3D12ViewStyleCatalog? styleCatalog = null,
        IEnumerable<D3D12ViewCharacterMaterial>? characterMaterials = null,
        IEnumerable<D3D12ViewPluginMaterialBinding>? pluginBindings = null,
        D3D12StylePresetCatalog? stylePresets = null,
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
        IReadOnlyList<D3D12ShaderStyleWarmupVariant>? explicitStylizedVariants = null,
        OriginalFrameOptions? sceneOptions = null,
        bool enableStylizedPolish = false)
    {
        ArgumentNullException.ThrowIfNull(quality);
        bool pathTracing = quality.PipelineMode == RenderPipelineMode.PathTracing;
        var resolved = quality.ApplyTo(sceneOptions);
        var pt = resolved.PathTracing ?? quality.EffectivePathTracing;
        var gi = resolved.RayGi ?? quality.EffectiveGi;
        bool giEnabled = !pathTracing && gi.Enabled && gi.Strength > 0;
        bool temporal = quality.EffectiveTemporalUpscaling.Mode != ViewTemporalUpscalingMode.Off;
        bool effectiveStraightAlpha = straightAlpha || resolved.AlphaOutput == FrameAlphaOutput.Straight;
        var effectiveAntialiasing = resolved.Antialiasing;
        bool needV2Core = quality.PipelineMode == RenderPipelineMode.ModernV2
            || (pathTracing && pt.ShadingMode is PathTracingShadingMode.PhysicalWithStyledCharacters or PathTracingShadingMode.ToonHybrid)
            || quality.EffectiveDiffusion.Enabled
            || (enableStylizedPolish && styleCatalog is { HasV2Styles: true });

        IReadOnlyList<ModernV2PluginSurfaceShaderSpec> v2PluginVariants =
            quality.PipelineMode == RenderPipelineMode.ModernV2 || (pathTracing && pt.ShadingMode == PathTracingShadingMode.PhysicalWithStyledCharacters)
                ? CollectModernV2PluginVariants(styleCatalog)
                : [];

        return new D3D12ShaderWarmupSpec
        {
            Gi = giEnabled,
            GiMode = gi.Mode,
            GiComposition = gi.Composition,
            IncludeGiDenoiser = giEnabled && gi.Denoiser != RayGiDenoiser.Off,
            IncludeGiTemporal = giEnabled && gi.Denoiser == RayGiDenoiser.TemporalSpatial,
            IncludeGiHalfRes = giEnabled && gi.PreviewAcceleration,
            IncludePositionGather = (giEnabled && gi.Mode == LightingMode.HardwareRayTracing && hasDynamicVertices)
                || (pathTracing && pt.UseHardwareRayTracing && hasDynamicVertices),
            TextureMorph = hasTextureMorph,
            SubTexture = hasSubTexture,
            SmaaQuality = !pathTracing && effectiveAntialiasing == FrameAntialiasing.Smaa1X ? resolved.SmaaQuality : null,
            SmaaAlphaCoverage = effectiveStraightAlpha,
            IncludeFxaa = !pathTracing && effectiveAntialiasing == FrameAntialiasing.Fxaa,
            IncludeFxaaAlphaCoverage = effectiveStraightAlpha,
            IncludeNativeTaa = !pathTracing && effectiveAntialiasing == FrameAntialiasing.Taa,
            IncludeStandaloneRcas = quality.EffectiveSharpening.IsActive,
            IncludeFsr1 = !pathTracing && quality.EffectiveUpscaling.Mode != ViewUpscalingMode.Off,
            IncludeRenderScale = resolved.RenderScale != 1f,
            IncludeAlphaResolve = effectiveStraightAlpha,
            IncludeSpatialAccumulation = !pathTracing && resolved.SpatialSamples > 1,
            IncludeLightGizmos = hasLightGizmos,
            IncludeGpuSkinning = hasDynamicVertices,
            PipelineMode = quality.PipelineMode,
            IncludeModernV2Core = needV2Core,
            ModernV2PluginVariants = v2PluginVariants,
            PathTracingUseHardware = pt.UseHardwareRayTracing,
            PathTracingDenoiser = pt.Denoiser,
            PathTracingShadingMode = pt.ShadingMode,
        };
    }

    private static IReadOnlyList<ModernV2PluginSurfaceShaderSpec> CollectModernV2PluginVariants(D3D12ViewStyleCatalog? styleCatalog)
    {
        if (styleCatalog is null || !styleCatalog.HasV2Styles)
            return [];

        var result = new List<ModernV2PluginSurfaceShaderSpec>();
        var seenModuleIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var style in styleCatalog.Styles)
        {
            if (style is null || !styleCatalog.TryGetV2Entry(style.StyleId, out var entry) || entry is null)
                continue;
            foreach (var spec in entry.SurfaceSpecsById.Values)
            {
                if (seenModuleIds.Add(spec.ModuleId))
                    result.Add(spec);
            }
            foreach (var spec in entry.OutlineSpecsById.Values)
            {
                if (seenModuleIds.Add(spec.ModuleId))
                    result.Add(spec);
            }
        }
        return result.Count > 0 ? result.ToArray() : [];
    }
}
