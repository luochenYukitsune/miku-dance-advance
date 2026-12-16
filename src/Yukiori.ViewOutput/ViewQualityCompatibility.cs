// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Core;

namespace Yukiori.ViewOutput;

public sealed record ViewQualityCompatibilityIssue(
    string Code,
    string LocalizationKey,
    string DefaultMessage,
    string Category);

public sealed record ViewQualityCompatibilityReport(IReadOnlyList<ViewQualityCompatibilityIssue> Issues)
{
    public bool IsValid => Issues.Count == 0;
}

public enum PhysicalStageConflictReasonKind
{
    None = 0,
    Taa = 1,
    Msaa = 2,
    SpatialSupersampling = 3,
    SpatialUpscaling = 4,
    TemporalUpscaling = 5,
    PathTracingUnavailable = 6,
}

public sealed record PhysicalStageConflictEvaluation(
    bool HasConflict,
    bool PhysicalStageActive,
    PhysicalStageConflictReasonKind ConflictReasonKind,
    bool CanAutoResolveByDisablingIncompatibleFeatures,
    string? Code = null,
    string? LocalizationKey = null,
    string? DefaultMessage = null)
{
    internal bool EffectiveAntialiasingConflicts { get; init; }
    internal bool EffectiveSpatialSamplesConflict { get; init; }

    public ViewQualityOptions CreateResolvedQuality(ViewQualityOptions quality)
    {
        ArgumentNullException.ThrowIfNull(quality);
        if (!HasConflict || !CanAutoResolveByDisablingIncompatibleFeatures)
            return quality;

        bool aaConflicts = EffectiveAntialiasingConflicts
            || quality.Antialiasing == FrameAntialiasing.Taa
            || (quality.Antialiasing is { } msaa && OriginalFrameMath.IsMsaa(msaa));
        bool ssaaConflicts = EffectiveSpatialSamplesConflict || quality.SpatialSamples is > 1;

        return quality with
        {
            Antialiasing = aaConflicts ? FrameAntialiasing.Off : quality.Antialiasing,
            SpatialSamples = ssaaConflicts ? 1 : quality.SpatialSamples,
            Upscaling = quality.EffectiveUpscaling.Mode != ViewUpscalingMode.Off ? ViewUpscalingOptions.Off : quality.Upscaling,
            TemporalUpscaling = quality.EffectiveTemporalUpscaling.Mode != ViewTemporalUpscalingMode.Off
                ? ViewTemporalUpscalingOptions.Off
                : quality.TemporalUpscaling,
        };
    }
}

/// <summary>Evaluates ViewQualityOptions compatibility rules and produces clear localized issue descriptors.</summary>
public static class ViewQualityCompatibility
{
    public static PhysicalStageConflictEvaluation EvaluatePhysicalStageConflict(
        ViewQualityOptions quality,
        bool hasPhysicalStageMaterial,
        bool pathTracingSoftwareAvailable,
        FrameAntialiasing? inheritedAntialiasing = null,
        int? inheritedSpatialSamples = null)
    {
        ArgumentNullException.ThrowIfNull(quality);
        if (!hasPhysicalStageMaterial)
        {
            return new(
                HasConflict: false,
                PhysicalStageActive: false,
                ConflictReasonKind: PhysicalStageConflictReasonKind.None,
                CanAutoResolveByDisablingIncompatibleFeatures: false);
        }

        if (quality.PipelineMode is not (RenderPipelineMode.ModernV2 or RenderPipelineMode.PathTracing))
        {
            return new(
                HasConflict: false,
                PhysicalStageActive: false,
                ConflictReasonKind: PhysicalStageConflictReasonKind.None,
                CanAutoResolveByDisablingIncompatibleFeatures: false);
        }

        if (!pathTracingSoftwareAvailable)
        {
            return new(
                HasConflict: true,
                PhysicalStageActive: false,
                ConflictReasonKind: PhysicalStageConflictReasonKind.PathTracingUnavailable,
                CanAutoResolveByDisablingIncompatibleFeatures: false,
                Code: "PhysicalStagePathTracingUnavailable",
                LocalizationKey: "Mda.Text.Preview.PhysicalStageConflict.PathTracingUnavailable",
                DefaultMessage: "当前设备不支持路径追踪，无法为物理舞台启用路径追踪混合渲染。");
        }

        if (quality.PipelineMode == RenderPipelineMode.ModernV2)
        {
            var effectiveAa = quality.Antialiasing ?? inheritedAntialiasing ?? FrameAntialiasing.Off;
            int effectiveSpatialSamples = quality.SpatialSamples ?? inheritedSpatialSamples ?? 1;
            bool aaIsTaa = effectiveAa == FrameAntialiasing.Taa;
            bool aaIsMsaa = OriginalFrameMath.IsMsaa(effectiveAa);
            bool aaConflicts = aaIsTaa || aaIsMsaa;
            bool ssaaConflicts = effectiveSpatialSamples > 1;

            if (quality.EffectiveTemporalUpscaling.Mode != ViewTemporalUpscalingMode.Off)
            {
                return new(
                    HasConflict: true,
                    PhysicalStageActive: false,
                    ConflictReasonKind: PhysicalStageConflictReasonKind.TemporalUpscaling,
                    CanAutoResolveByDisablingIncompatibleFeatures: true,
                    Code: "PhysicalStageConflictTemporalUpscaling",
                    LocalizationKey: "Mda.Text.Preview.PhysicalStageConflict.TemporalUpscaling",
                    DefaultMessage: "启用「时域重建」时无法自动切换为物理舞台路径追踪。关闭时域重建即可恢复物理舞台。")
                {
                    EffectiveAntialiasingConflicts = aaConflicts,
                    EffectiveSpatialSamplesConflict = ssaaConflicts,
                };
            }
            if (quality.EffectiveUpscaling.Mode != ViewUpscalingMode.Off)
            {
                return new(
                    HasConflict: true,
                    PhysicalStageActive: false,
                    ConflictReasonKind: PhysicalStageConflictReasonKind.SpatialUpscaling,
                    CanAutoResolveByDisablingIncompatibleFeatures: true,
                    Code: "PhysicalStageConflictSpatialUpscaling",
                    LocalizationKey: "Mda.Text.Preview.PhysicalStageConflict.SpatialUpscaling",
                    DefaultMessage: "启用「FSR 1 空间超分」时无法自动切换为物理舞台路径追踪。关闭空间超分即可恢复物理舞台。")
                {
                    EffectiveAntialiasingConflicts = aaConflicts,
                    EffectiveSpatialSamplesConflict = ssaaConflicts,
                };
            }
            if (ssaaConflicts)
            {
                return new(
                    HasConflict: true,
                    PhysicalStageActive: false,
                    ConflictReasonKind: PhysicalStageConflictReasonKind.SpatialSupersampling,
                    CanAutoResolveByDisablingIncompatibleFeatures: true,
                    Code: "PhysicalStageConflictSpatialSupersampling",
                    LocalizationKey: "Mda.Text.Preview.PhysicalStageConflict.SpatialSupersampling",
                    DefaultMessage: "启用「精细采样 (SSAA > 1×)」时无法自动切换为物理舞台路径追踪。将精细采样设为 1× 即可恢复物理舞台。")
                {
                    EffectiveAntialiasingConflicts = aaConflicts,
                    EffectiveSpatialSamplesConflict = true,
                };
            }
            if (aaIsTaa)
            {
                return new(
                    HasConflict: true,
                    PhysicalStageActive: false,
                    ConflictReasonKind: PhysicalStageConflictReasonKind.Taa,
                    CanAutoResolveByDisablingIncompatibleFeatures: true,
                    Code: "PhysicalStageConflictTaa",
                    LocalizationKey: "Mda.Text.Preview.PhysicalStageConflict.Taa",
                    DefaultMessage: "启用「内置 TAA」时无法自动切换为物理舞台路径追踪。关闭 TAA 即可恢复物理舞台。")
                {
                    EffectiveAntialiasingConflicts = true,
                    EffectiveSpatialSamplesConflict = ssaaConflicts,
                };
            }
            if (aaIsMsaa)
            {
                return new(
                    HasConflict: true,
                    PhysicalStageActive: false,
                    ConflictReasonKind: PhysicalStageConflictReasonKind.Msaa,
                    CanAutoResolveByDisablingIncompatibleFeatures: true,
                    Code: "PhysicalStageConflictMsaa",
                    LocalizationKey: "Mda.Text.Preview.PhysicalStageConflict.Msaa",
                    DefaultMessage: "启用「硬件 MSAA」时无法自动切换为物理舞台路径追踪。关闭 MSAA 即可恢复物理舞台。")
                {
                    EffectiveAntialiasingConflicts = true,
                    EffectiveSpatialSamplesConflict = ssaaConflicts,
                };
            }
        }

        return new(
            HasConflict: false,
            PhysicalStageActive: true,
            ConflictReasonKind: PhysicalStageConflictReasonKind.None,
            CanAutoResolveByDisablingIncompatibleFeatures: false);
    }

    public static ViewQualityCompatibilityReport Evaluate(ViewQualityOptions quality)
    {
        ArgumentNullException.ThrowIfNull(quality);
        var issues = new List<ViewQualityCompatibilityIssue>();

        var shadow = quality.EffectiveShadow;
        if (!ViewShadowOptions.IsSupportedResolution(shadow.Resolution))
        {
            issues.Add(new(
                "ShadowResolution",
                "Mda.Text.Preview.Conflict.ShadowResolution",
                "自阴影分辨率必须为 0（关闭）、512、1024、2048 或 4096。",
                "Shadow"));
        }
        if (!ViewShadowOptions.IsSupportedSampling(shadow.Sampling))
        {
            issues.Add(new(
                "ShadowSampling",
                "Mda.Text.Preview.Conflict.ShadowSampling",
                "自阴影过滤方式必须为平滑过滤（LinearClamp）或像素硬边（PointClamp）。",
                "Shadow"));
        }
        if (quality.ShadowFilter is { } shadowFilter && !Enum.IsDefined(shadowFilter))
        {
            issues.Add(new(
                "ShadowFilter",
                "Mda.Text.Preview.Conflict.ShadowFilter",
                "自阴影过滤模式不受支持。",
                "Shadow"));
        }
        if (quality.ShadowSoftness is { } shadowSoftness && (!float.IsFinite(shadowSoftness) || shadowSoftness is < 0f or > 4f))
        {
            issues.Add(new(
                "ShadowSoftness",
                "Mda.Text.Preview.Conflict.ShadowSoftness",
                "PCF 阴影柔和度必须在 0 到 4 之间。",
                "Shadow"));
        }
        if (quality.AnisotropicFiltering is { } aniso && !OriginalFrameMath.IsValidAnisotropicFiltering(aniso))
        {
            issues.Add(new(
                "AnisotropicFiltering",
                "Mda.Text.Preview.Conflict.AnisotropicFiltering",
                "各向异性过滤倍率必须为 1×、2×、4×、8× 或 16×。",
                "Shadow"));
        }

        if (!float.IsFinite(quality.RenderScale) || quality.RenderScale is < 0.5f or > 1.5f)
        {
            issues.Add(new(
                "RenderScaleRange",
                "Mda.Text.Preview.Conflict.RenderScaleRange",
                "渲染比例必须在 50% 到 150%（0.5–1.5）之间。",
                "Antialiasing"));
        }

        var sharpening = quality.EffectiveSharpening;
        if (!float.IsFinite(sharpening.Sharpness) || sharpening.Sharpness is < 0f or > 2f)
        {
            issues.Add(new(
                "SharpeningRange",
                "Mda.Text.Preview.Conflict.SharpeningRange",
                "RCAS 锐化衰减必须在 0 到 2 之间。",
                "Antialiasing"));
        }

        if (!float.IsFinite(quality.PreviewOutlineWidthScale) || quality.PreviewOutlineWidthScale is < 0f or > 4f)
        {
            issues.Add(new(
                "OutlineScaleRange",
                "Mda.Text.Preview.Conflict.OutlineScaleRange",
                "预览描边倍率必须在 0 到 4 之间。",
                "Shadow"));
        }

        if (!Enum.IsDefined(quality.PipelineMode))
        {
            issues.Add(new(
                "PipelineMode",
                "Mda.Text.Preview.Conflict.PipelineMode",
                "渲染管线模式不受支持。",
                "Gi"));
        }

        var v2 = quality.EffectiveModernV2;
        if (!Enum.IsDefined(v2.ToneMapping)
            || !float.IsFinite(v2.ExposureEv) || v2.ExposureEv is < -8f or > 8f
            || !float.IsFinite(v2.LightingFeedbackStrength) || v2.LightingFeedbackStrength is < 0f or > 2f
            || !float.IsFinite(v2.HairOnFaceShadowStrength) || v2.HairOnFaceShadowStrength is < 0f or > 1f
            || !float.IsFinite(v2.EyeOverHairOpacity) || v2.EyeOverHairOpacity is < 0f or > 1f
            || !float.IsFinite(v2.ContactShadowStrength) || v2.ContactShadowStrength is < 0f or > 1f
            || !float.IsFinite(v2.ChromaticAmbientTintStrength) || v2.ChromaticAmbientTintStrength is < 0f or > 1f
            || !float.IsFinite(v2.AmbientFloorConvergence) || v2.AmbientFloorConvergence is < 0f or > 1f
            || !float.IsFinite(v2.DarkSceneAmbientFloor) || v2.DarkSceneAmbientFloor is < 0f or > 0.5f
            || !float.IsFinite(v2.RimStrength) || v2.RimStrength is < 0f or > 2f
            || !float.IsFinite(v2.TerminatorWarmBandStrength) || v2.TerminatorWarmBandStrength is < 0f or > 1f
            || !float.IsFinite(v2.ShadowHueShift) || v2.ShadowHueShift is < -0.5f or > 0.5f
            || !float.IsFinite(v2.HairAnisotropicSpecularStrength) || v2.HairAnisotropicSpecularStrength is < 0f or > 2f
            || !float.IsFinite(v2.MultiLightMaxContribution) || v2.MultiLightMaxContribution is < 0f or > 4f)
        {
            issues.Add(new(
                "ModernV2Range",
                "Mda.Text.Preview.Conflict.ModernV2Range",
                "Modern V2 画面与光照参数超出支持范围。",
                "Gi"));
        }

        if (quality.Bloom is { } bloom
            && (!float.IsFinite(bloom.Threshold) || bloom.Threshold is < 0.01f or > 20f
                || !float.IsFinite(bloom.Intensity) || bloom.Intensity is < 0f or > 4f
                || !float.IsFinite(bloom.Scatter) || bloom.Scatter is < 0f or > 1f))
        {
            issues.Add(new(
                "BloomRange",
                "Mda.Text.Preview.Conflict.BloomRange",
                "HDR 辉光阈值须在 0.01–20、强度在 0–4、扩散在 0–1。",
                "Gi"));
        }

        if (quality.AutoEmissive is { } autoEmissive
            && (!float.IsFinite(autoEmissive.Intensity) || autoEmissive.Intensity is < 0f or > 20f
                || !float.IsFinite(autoEmissive.Threshold) || autoEmissive.Threshold is < 0.05f or > 1f))
        {
            issues.Add(new(
                "AutoEmissiveRange",
                "Mda.Text.Preview.Conflict.AutoEmissiveRange",
                "自动自发光强度须在 0–20、阈值在 0.05–1。",
                "Gi"));
        }

        var pt = quality.EffectivePathTracing;
        if (!Enum.IsDefined(pt.ShadingMode)
            || pt.SamplesPerFrame is < 1 or > 64
            || pt.MaxBounces is < 1 or > 8
            || pt.MaxAccumulatedFrames is < 1 or > 4096
            || pt.InteractiveSamplesPerFrame is < 1 or > 16
            || !float.IsFinite(pt.FireflyClamp) || pt.FireflyClamp is < 1f or > 1000f
            || !Enum.IsDefined(pt.Denoiser))
        {
            issues.Add(new(
                "PathTracingRange",
                "Mda.Text.Preview.Conflict.PathTracingRange",
                "路径追踪参数超出支持范围。",
                "Gi"));
        }

        var ssao = quality.EffectiveScreenSpaceAo;
        if (!float.IsFinite(ssao.Strength) || ssao.Strength is < 0f or > 1f
            || !float.IsFinite(ssao.Radius) || ssao.Radius is < 0.1f or > 8f
            || ssao.SampleCount is not (4 or 8 or 16))
        {
            issues.Add(new(
                "SsaoRange",
                "Mda.Text.Preview.Conflict.SsaoRange",
                "屏幕空间 AO 强度须在 0–1、半径在 0.1–8、采样数为 4/8/16。",
                "Shadow"));
        }

        bool hasTemporal = quality.EffectiveTemporalUpscaling.Mode != ViewTemporalUpscalingMode.Off;
        bool hasSpatialUpscaling = quality.EffectiveUpscaling.Mode != ViewUpscalingMode.Off;
        bool hasAa = quality.Antialiasing is not (null or FrameAntialiasing.Off);
        bool hasSsaa = quality.SpatialSamples is > 1;
        bool isPathTracing = quality.PipelineMode == RenderPipelineMode.PathTracing;

        if (isPathTracing && (hasAa || hasSsaa || hasSpatialUpscaling || hasTemporal))
        {
            issues.Add(new(
                "PathTracingExcludesRasterAaAndUpscaling",
                "Mda.Text.Preview.Conflict.PathTracingExcludesRasterAaAndUpscaling",
                "完整路径追踪已自带子像素抗锯齿，启用时必须关闭传统抗锯齿、精细采样、FSR 1 与时域重建。",
                "Gi"));
        }

        if (hasTemporal && (hasSpatialUpscaling || hasAa || hasSsaa))
        {
            issues.Add(new(
                "TemporalWithSpatial",
                "Mda.Text.Preview.Conflict.TemporalWithSpatial",
                "时域重建启用时，空间超分、常规抗锯齿和精细采样（SSAA > 1×）必须关闭。",
                "Antialiasing"));
        }

        if (quality.Antialiasing == FrameAntialiasing.Taa && (hasSsaa || hasSpatialUpscaling))
        {
            issues.Add(new(
                "TaaConflict",
                "Mda.Text.Preview.Conflict.TaaConflict",
                "内置 TAA 不能与精细采样（SSAA > 1×）或 FSR 1 空间超分同时启用。",
                "Antialiasing"));
        }

        if (quality.Antialiasing is { } msaa && OriginalFrameMath.IsMsaa(msaa) && (hasSsaa || hasSpatialUpscaling))
        {
            issues.Add(new(
                "MsaaConflict",
                "Mda.Text.Preview.Conflict.MsaaConflict",
                "硬件 MSAA 不能与精细采样（SSAA > 1×）或 FSR 1 空间超分同时启用。",
                "Antialiasing"));
        }

        if (quality.RenderScale != 1f)
        {
            if (hasSpatialUpscaling || hasTemporal)
            {
                issues.Add(new(
                    "RenderScaleWithUpscaling",
                    "Mda.Text.Preview.Conflict.RenderScaleWithUpscaling",
                    "渲染比例不为 100% 时，不能与空间超分或时域重建同时启用。",
                    "Antialiasing"));
            }
            if (hasSsaa)
            {
                issues.Add(new(
                    "RenderScaleWithSsaa",
                    "Mda.Text.Preview.Conflict.RenderScaleWithSsaa",
                    "渲染比例不为 100% 时，不能与大于 1× 的精细采样（SSAA）同时启用。",
                    "Antialiasing"));
            }
        }

        if (!isPathTracing && !hasTemporal && quality.EffectiveUpscaling.Mode == ViewUpscalingMode.Fsr1
            && quality.EffectiveUpscaling.EnableRcas && sharpening.Enabled)
        {
            issues.Add(new(
                "Fsr1RcasWithSharpening",
                "Mda.Text.Preview.Conflict.Fsr1RcasWithSharpening",
                "FSR 1 内置锐化（RCAS）已启用时，请勿同时启用独立 RCAS 锐化。",
                "Antialiasing"));
        }

        var gi = quality.EffectiveGi;
        if (!isPathTracing && ssao.Enabled && gi.Enabled && gi.OcclusionStrength > 0f)
        {
            issues.Add(new(
                "SsaoWithRayGiOcclusion",
                "Mda.Text.Preview.Conflict.SsaoWithRayGiOcclusion",
                "屏幕空间 AO 与光追 GI 环境光遮蔽（强度 > 0）互斥，请只保留一项。",
                "Shadow"));
        }

        if (!isPathTracing && gi.ToonResponse != RayGiToonResponse.Continuous && gi.Composition != RayGiComposition.ToonPalette)
        {
            issues.Add(new(
                "GiToonResponseRequiresPalette",
                "Mda.Text.Preview.Conflict.GiToonResponseRequiresPalette",
                "卡通色阶响应仅在受光方式设为「卡通色阶」时可用。",
                "Gi"));
        }
        if (!isPathTracing && gi.Denoiser != RayGiDenoiser.Off && gi.Composition != RayGiComposition.ToonPalette)
        {
            issues.Add(new(
                "GiDenoiserRequiresPalette",
                "Mda.Text.Preview.Conflict.GiDenoiserRequiresPalette",
                "GI 降噪仅在受光方式设为「卡通色阶」时可用。",
                "Gi"));
        }
        if (!isPathTracing && (!float.IsFinite(gi.RayEpsilon) || !float.IsFinite(gi.MaxRayDistance)
            || gi.RayEpsilon <= 0f || gi.MaxRayDistance <= 0f || gi.RayEpsilon >= gi.MaxRayDistance))
        {
            issues.Add(new(
                "GiRayEpsilon",
                "Mda.Text.Preview.Conflict.GiRayEpsilon",
                "光线偏移（RayEpsilon）必须大于 0 且小于最大光线距离（MaxRayDistance）。",
                "Gi"));
        }
        if (!isPathTracing && (!float.IsFinite(gi.OcclusionRadius) || gi.OcclusionRadius <= 0f
            || (gi.OcclusionStrength > 0f && gi.OcclusionRadius <= gi.RayEpsilon)))
        {
            issues.Add(new(
                "GiOcclusionRadius",
                "Mda.Text.Preview.Conflict.GiOcclusionRadius",
                "启用环境光遮蔽时，遮蔽半径（OcclusionRadius）必须大于光线偏移（RayEpsilon）。",
                "Gi"));
        }

        return new(issues);
    }
}
