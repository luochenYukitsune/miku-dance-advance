// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Core;
using Yukiori.ViewOutput;
using static Mda.App.EditorLocalization;

namespace Mda.App;

public sealed partial class EditorPreviewSettingsViewModel
{
    private static readonly string[] IndexProperties =
    [
        nameof(SelectedCategoryIndex), nameof(CustomPresetIndex),
        nameof(GiIndex), nameof(AntialiasingIndex), nameof(SmaaIndex), nameof(SpatialIndex),
        nameof(SurfaceOrderIndex), nameof(UpscalingIndex), nameof(Fsr1QualityIndex),
        nameof(TemporalIndex), nameof(TemporalQualityIndex),
        nameof(GiCompositionIndex), nameof(GiDenoiserIndex), nameof(GiToonResponseIndex),
        nameof(ShadowResolutionIndex), nameof(ShadowFilterIndex), nameof(ShadowSamplingIndex),
        nameof(AnisotropicFilteringIndex), nameof(SsaoSampleCountIndex),
        nameof(PipelineModeIndex), nameof(PtShadingModeIndex), nameof(PtDenoiserIndex), nameof(V2ToneMappingIndex)
    ];

    private static readonly string[] DerivedProperties =
    [
        nameof(IsPathTracing), nameof(IsPathTracingEditable), nameof(IsModernV2), nameof(IsModernV2Editable),
        nameof(IsV2HairOnFaceEditable), nameof(IsV2EyeOverHairEditable), nameof(IsV2ContactShadowEditable),
        nameof(ShowModernV2MsaaHint),
        nameof(IsRasterPipeline), nameof(IsGiSectionEnabled),
        nameof(IsGiEnabled), nameof(IsGiToonPaletteEnabled), nameof(IsGiDenoiserEnabled),
        nameof(IsGiOcclusionStrengthEditable), nameof(IsRayGiOcclusionActive),
        nameof(IsTemporal), nameof(IsTemporalModeEditable), nameof(IsTemporalEnabled),
        nameof(IsSpatialAaEnabled), nameof(IsTaa), nameof(IsMsaa), nameof(IsSmaa),
        nameof(IsSpatialSamplesEditable), nameof(IsFsr1ModeEditable), nameof(IsFsr1), nameof(IsRcas),
        nameof(IsStandaloneRcasSharpnessEditable), nameof(IsRenderScaleEditable),
        nameof(IsShadowResolutionEditable), nameof(IsShadowEnabled), nameof(IsShadowDisabled), nameof(IsShadowSoftnessEditable),
        nameof(ShowShadowSoftnessHint), nameof(ShadowDisabledHint),
        nameof(IsSsaoToggleEnabled), nameof(IsSsaoEditable), nameof(ShowSsaoNotice), nameof(SsaoNotice),
        nameof(IsPtProgressiveMaxFramesEditable), nameof(ShowPathTracingLocksGiNotice), nameof(ShowPtHardwareFallbackNotice),
        nameof(IsPreviewOutlineEditable), nameof(IsPreviewOutlineDisabled), nameof(IsDiffusionEditable),
        nameof(IsBloomEditable), nameof(IsAutoEmissiveEditable),
        nameof(HasPhysicalStageConflict), nameof(PhysicalStageConflictMessage), nameof(CanResolvePhysicalStageConflict),
        nameof(HasAntialiasingConflictHint), nameof(AntialiasingConflictHint),
        nameof(HasTemporalConflictHint), nameof(TemporalConflictHint),
        nameof(HasUpscalingOrSsaa), nameof(HasRenderScaleConflictHint), nameof(RenderScaleConflictHint),
        nameof(ShowStandaloneRcasFsrNotice), nameof(StandaloneRcasFsrNotice),
        nameof(ShowGiPaletteConflictHint), nameof(HasGiOcclusionConflict), nameof(ShowGiOcclusionLockedBySsaoHint), nameof(GiOcclusionLockedBySsaoHint),
        nameof(IsPerformancePresetActive), nameof(IsBalancedPresetActive), nameof(IsHighPresetActive), nameof(IsUltraRayTracedPresetActive),
        nameof(ActivePresetSummary), nameof(OverviewConfigurationSummary),
        nameof(ResourceEstimate), nameof(EstimateAdapterText), nameof(EstimateViewportText), nameof(EstimateInternalResolutionText),
        nameof(EstimateVramText), nameof(EstimateVramProgressPercent), nameof(IsOverVramBudget),
        nameof(HasEstimateBudgetUnavailableNote), nameof(EstimateBudgetSourceNote), nameof(PerformanceLoadTier), nameof(PerformanceLoadBadgeText),
        nameof(IsLoadLight), nameof(IsLoadModerate), nameof(IsLoadHigh), nameof(IsLoadHeavy),
        nameof(ActiveHelpTitle), nameof(ActiveHelpBody)
    ];

    private FrameAntialiasing? inheritedAntialiasing;
    private int? inheritedSpatialSamples;

    public FrameAntialiasing? InheritedAntialiasing
    {
        get => inheritedAntialiasing;
        init => inheritedAntialiasing = value;
    }

    public int? InheritedSpatialSamples
    {
        get => inheritedSpatialSamples;
        init => inheritedSpatialSamples = value;
    }

    public bool IsClassicEngine { get; }
    public bool IsModernEngine => !IsClassicEngine;
    public string ClassicEngineNotice => Text("Mda.Text.Preview.ClassicNotice");

    public bool IsProbingCapabilities => isProbingCapabilities;
    public bool CapabilitiesReady => !isProbingCapabilities;
    public bool CanRefreshCapabilities
    {
        get => canRefreshCapabilities;
        set
        {
            if (canRefreshCapabilities == value) return;
            canRefreshCapabilities = value;
            Changed(nameof(CanRefreshCapabilities));
        }
    }
    public string CapabilityProbingNotice => Text("Mda.Text.Ux.Preview.ProbingCapabilities");
    public string RefreshCapabilitiesLabel => Text("Mda.Text.Ux.Preview.RefreshCapabilities");
    public bool NeedsCapabilitiesForApply => isProbingCapabilities && !IsPathTracing && (
        (CurrentGiMode != LightingMode.Legacy && CurrentGiMode != appliedOptions.EffectiveGi.Mode)
        || (CurrentTemporalMode != ViewTemporalUpscalingMode.Off && CurrentTemporalMode != appliedOptions.EffectiveTemporalUpscaling.Mode)
        || (IsFsr1 && appliedOptions.EffectiveUpscaling.Mode != ViewUpscalingMode.Fsr1));

    // 6-category left navigation
    public IReadOnlyList<string> Categories =>
    [
        Text("Mda.Text.Preview.Cat.Overview"),
        Text("Mda.Text.Preview.Cat.Antialiasing"),
        Text("Mda.Text.Preview.Cat.Shadows"),
        Text("Mda.Text.Preview.Cat.Gi"),
        Text("Mda.Text.Preview.Cat.Post"),
        Text("Mda.Text.Preview.Cat.Diagnostics")
    ];
    public int SelectedCategoryIndex
    {
        get => selectedCategoryIndex;
        set
        {
            if (refreshingLocalization) return;
            int clamped = Math.Clamp(value, 0, 5);
            if (selectedCategoryIndex == clamped) return;
            selectedCategoryIndex = clamped;
            Changed(nameof(SelectedCategoryIndex));
            Changed(nameof(IsCategoryOverview));
            Changed(nameof(IsCategoryAntialiasing));
            Changed(nameof(IsCategoryShadowDetail));
            Changed(nameof(IsCategoryGlobalIllumination));
            Changed(nameof(IsCategoryPostDiffusion));
            Changed(nameof(IsCategoryDiagnostics));
            SetActiveHelpTopicInternal(CategoryHelpTopic(clamped));
        }
    }
    public bool IsCategoryOverview => selectedCategoryIndex == 0;
    public bool IsCategoryAntialiasing => selectedCategoryIndex == 1;
    public bool IsCategoryShadowDetail => selectedCategoryIndex == 2;
    public bool IsCategoryGlobalIllumination => selectedCategoryIndex == 3;
    public bool IsCategoryPostDiffusion => selectedCategoryIndex == 4;
    public bool IsCategoryDiagnostics => selectedCategoryIndex == 5;

    // Core UI labels
    public string Title => Text("预览画质");
    public string RuntimeLabel => Text("当前视口");
    public string PerformanceDetailsLabel => Text("性能记录");
    public string SupportLabel => Text("支持情况");
    internal EditorPreviewRuntimeInfo? RuntimeInfo => runtime;
    public bool HasRuntimeInfo => runtime is not null;
    public string DeviceSummary => runtime?.DeviceSummary ?? "";
    public string ResolutionSummary => runtime?.ResolutionSummary ?? "";
    public string SamplingSummary => runtime?.SamplingSummary ?? "";
    public string PerformanceSummary => runtime?.PerformanceSummary ?? "";
    public string PerformanceHint => runtime?.PerformanceHint ?? "";
    public string AntialiasingLabel => Text("抗锯齿");
    public string ModeLabel => Text("模式");
    public string SmaaLabel => Text("边缘平滑质量");
    public string SurfaceOrderLabel => Text("Mda.Text.SurfaceOrder.Label");
    public string SpatialLabel => Text("精细采样");
    public string SamplingHint => Text("Mda.Text.Preview.SamplingHint");
    public string RenderScaleLabel => Text("Mda.Text.Preview.RenderScaleLabel");
    public string RenderScaleHint => Text("Mda.Text.Preview.RenderScaleHint");
    public string StandaloneSharpeningSectionLabel => Text("Mda.Text.Preview.StandaloneSharpeningSection");
    public string StandaloneSharpeningEnabledLabel => Text("Mda.Text.Preview.StandaloneSharpeningEnabled");
    public string StandaloneSharpeningAmountLabel => Text("Mda.Text.Preview.StandaloneSharpeningAmount");
    public string StandaloneSharpeningHint => Text("Mda.Text.Preview.StandaloneSharpeningHint");
    public string AnisotropicFilteringLabel => Text("Mda.Text.Preview.AnisotropicFilteringLabel");
    public string AnisotropicFilteringHint => Text("Mda.Text.Preview.AnisotropicFilteringHint");
    public string PipelineSectionLabel => Text("Mda.Text.Preview.PipelineSection");
    public string PipelineModeLabel => Text("Mda.Text.Preview.PipelineModeLabel");
    public string PipelineModeHint => Text("Mda.Text.Preview.PipelineModeHint");
    public string V2ColorSectionLabel => Text("Mda.Text.Preview.V2ColorSection");
    public string V2ToneMappingLabel => Text("Mda.Text.Preview.V2ToneMappingLabel");
    public string V2ToneMappingHint => Text("Mda.Text.Preview.V2ToneMappingHint");
    public string V2ExposureEvLabel => Text("Mda.Text.Preview.V2ExposureEvLabel");
    public string V2ExposureEvHint => Text("Mda.Text.Preview.V2ExposureEvHint");
    public string V2LightingFeedbackLabel => Text("Mda.Text.Preview.V2LightingFeedbackLabel");
    public string V2LightingFeedbackHint => Text("Mda.Text.Preview.V2LightingFeedbackHint");
    public string V2LightingFeedbackAdvancedLabel => Text("Mda.Text.Preview.V2LightingFeedbackAdvanced");
    public string V2ChromaticAmbientTintLabel => Text("Mda.Text.Preview.V2ChromaticAmbientTintLabel");
    public string V2AmbientFloorConvergenceLabel => Text("Mda.Text.Preview.V2AmbientFloorConvergenceLabel");
    public string V2DarkSceneAmbientFloorLabel => Text("Mda.Text.Preview.V2DarkSceneAmbientFloorLabel");
    public string V2RimStrengthLabel => Text("Mda.Text.Preview.V2RimStrengthLabel");
    public string V2TerminatorWarmBandLabel => Text("Mda.Text.Preview.V2TerminatorWarmBandLabel");
    public string V2ShadowHueShiftLabel => Text("Mda.Text.Preview.V2ShadowHueShiftLabel");
    public string V2HairAnisotropicSpecularLabel => Text("Mda.Text.Preview.V2HairAnisotropicSpecularLabel");
    public string V2EnableToonMultiLightBandingLabel => Text("Mda.Text.Preview.V2EnableToonMultiLightBandingLabel");
    public string V2MultiLightMaxContributionLabel => Text("Mda.Text.Preview.V2MultiLightMaxContributionLabel");
    public string V2AnimeShadowsSectionLabel => Text("Mda.Text.Preview.V2AnimeShadowsSection");
    public string V2HairOnFaceLabel => Text("Mda.Text.Preview.V2HairOnFaceLabel");
    public string V2HairOnFaceStrengthLabel => Text("Mda.Text.Preview.V2HairOnFaceStrengthLabel");
    public string V2EyeOverHairLabel => Text("Mda.Text.Preview.V2EyeOverHairLabel");
    public string V2EyeOverHairOpacityLabel => Text("Mda.Text.Preview.V2EyeOverHairOpacityLabel");
    public string V2ContactShadowLabel => Text("Mda.Text.Preview.V2ContactShadowLabel");
    public string V2ContactShadowStrengthLabel => Text("Mda.Text.Preview.V2ContactShadowStrengthLabel");
    public string V2PcsmLabel => Text("Mda.Text.Preview.V2PcsmLabel");
    public string V2SceneCsmLabel => Text("Mda.Text.Preview.V2SceneCsmLabel");
    public string V2SphereNormalFaceLabel => Text("Mda.Text.Preview.V2SphereNormalFaceLabel");
    public string V2SmoothNormalOutlineLabel => Text("Mda.Text.Preview.V2SmoothNormalOutlineLabel");
    public string V2CharacterMipmapsLabel => Text("Mda.Text.Preview.V2CharacterMipmapsLabel");
    public string PathTracingSectionLabel => Text("Mda.Text.Preview.PathTracingSection");
    public string PtShadingModeLabel => Text("Mda.Text.Preview.PtShadingModeLabel");
    public string PtSamplesPerFrameLabel => Text("Mda.Text.Preview.PtSamplesPerFrameLabel");
    public string PtMaxBouncesLabel => Text("Mda.Text.Preview.PtMaxBouncesLabel");
    public string PtProgressiveLabel => Text("Mda.Text.Preview.PtProgressiveLabel");
    public string PtDenoiserLabel => Text("Mda.Text.Preview.PtDenoiserLabel");
    public string PtMaxAccumulatedFramesLabel => Text("Mda.Text.Preview.PtMaxAccumulatedFramesLabel");
    public string PtInteractiveSamplesLabel => Text("Mda.Text.Preview.PtInteractiveSamplesLabel");
    public string PtFireflyClampLabel => Text("Mda.Text.Preview.PtFireflyClampLabel");
    public string PtUseHardwareRtLabel => Text("Mda.Text.Preview.PtUseHardwareRtLabel");
    public string PtUseHardwareRtHint => Text("Mda.Text.Preview.PtUseHardwareRtHint");
    public string GiLabel => Text("一次间接光照（GI）");
    public string StrengthLabel => Text("强度");
    public string GiSamplesLabel => Text("每像素采样");
    public string CompositionLabel => Text("受光方式");
    public string DenoiserLabel => Text("GI 降噪");
    public string GiToonResponseLabel => Text("Mda.Text.Preview.GiToonResponseLabel");
    public string GiOcclusionStrengthLabel => Text("Mda.Text.Preview.GiOcclusionStrengthLabel");
    public string GiOcclusionRadiusLabel => Text("Mda.Text.Preview.GiOcclusionRadiusLabel");
    public string GiMaxRayDistanceLabel => Text("Mda.Text.Preview.GiMaxRayDistanceLabel");
    public string GiDirectScaleLabel => Text("Mda.Text.Preview.GiDirectScaleLabel");
    public string GiRayEpsilonLabel => Text("Mda.Text.Preview.GiRayEpsilonLabel");
    public string GiSeedLabel => Text("Mda.Text.Preview.GiSeedLabel");
    public string PreviewGiAccelerationLabel => Text("Mda.Text.Preview.GiAccelerationLabel");
    public string PreviewGiAccelerationHint => Text("Mda.Text.Preview.GiAccelerationHint");
    public string GiHint => Text("降噪用于卡通色阶受光；角色保持中性补光。");
    public string UpscalingLabel => Text("超分与时域重建");
    public string TemporalLabel => Text("性能与清晰度");
    public string ReconstructionLabel => Text("重建方式");
    public string ReconstructionHint => Text("画质模式用较低内部分辨率提升速度；原生抗锯齿保持分辨率并平滑边缘。可用方式取决于设备与已安装组件。");
    public string AdvancedSamplingLabel => Text("高级采样与空间超分");
    public string AdvancedLightingLabel => Text("高级光照设置");
    public string AdvancedDiffusionLabel => Text("柔光细节");
    public string AdvancedShadowDetailLabel => Text("Mda.Text.Preview.AdvancedShadowDetailLabel");
    public string LightingLabel => Text("光照");
    public string SceneAppearanceHint => Text("场景阴影与模型描边沿用工程数据；预览画质不会改写材质或画风。");
    public string QualityLabel => Text("画质");
    public string Fsr1Label => Text("空间超分");
    public string RcasLabel => Text("启用 RCAS 锐化");
    public string SharpnessLabel => Text("锐化衰减");
    public string RcasHint => Text("0 最锐利，2 最柔和。");
    public string TemporalHint => Text("Mda.Text.Preview.TemporalHint");
    public string CapabilityHint => isProbingCapabilities
        ? Text("Mda.Text.Ux.Preview.CheckingCapabilitiesHint")
        : string.Join(Environment.NewLine,
            new[] { Text("仅显示通过当前设备与已安装组件检查的选项。") }.Concat(capabilities.Reasons.Select(Text)));
    public string DiffusionLabel => Text("柔光");
    public string DiffusionEnabledLabel => Text("Mda.Text.1251a1baefb5");
    public string ExtentLabel => Text("范围");
    public string DiffusionHint => Text("最后处理场景画面，辅助标记保持清晰。");
    public string BloomSectionLabel => Text("Mda.Text.Preview.BloomSection");
    public string BloomEnabledLabel => Text("Mda.Text.Preview.BloomEnabledLabel");
    public string BloomThresholdLabel => Text("Mda.Text.Preview.BloomThresholdLabel");
    public string BloomIntensityLabel => Text("Mda.Text.Preview.BloomIntensityLabel");
    public string BloomScatterLabel => Text("Mda.Text.Preview.BloomScatterLabel");
    public string BloomHint => Text("Mda.Text.Preview.BloomHint");
    public string AutoEmissiveSectionLabel => Text("Mda.Text.Preview.AutoEmissiveSection");
    public string AutoEmissiveEnabledLabel => Text("Mda.Text.Preview.AutoEmissiveEnabledLabel");
    public string AutoEmissiveIntensityLabel => Text("Mda.Text.Preview.AutoEmissiveIntensityLabel");
    public string AutoEmissiveThresholdLabel => Text("Mda.Text.Preview.AutoEmissiveThresholdLabel");
    public string AutoEmissiveHint => Text("Mda.Text.Preview.AutoEmissiveHint");
    public string PhysicalStageConflictFixLabel => Text("Mda.Text.Preview.PhysicalStageConflict.FixAction");
    public string ShadowsSectionLabel => Text("Mda.Text.Preview.ShadowsSection");
    public string ShadowResolutionLabel => Text("Mda.Text.Preview.ShadowResolutionLabel");
    public string ShadowSamplingLabel => Text("Mda.Text.Preview.ShadowSamplingLabel");
    public string ShadowSoftnessLabel => Text("Mda.Text.Preview.ShadowSoftnessLabel");
    public string SsaoSectionLabel => Text("Mda.Text.Preview.SsaoSection");
    public string SsaoEnabledLabel => Text("Mda.Text.Preview.SsaoEnabledLabel");
    public string SsaoStrengthLabel => Text("Mda.Text.Preview.SsaoStrengthLabel");
    public string SsaoRadiusLabel => Text("Mda.Text.Preview.SsaoRadiusLabel");
    public string SsaoSampleCountLabel => Text("Mda.Text.Preview.SsaoSampleCountLabel");
    public string SsaoHint => Text("Mda.Text.Preview.SsaoHint");
    public string DetailSectionLabel => Text("Mda.Text.Preview.DetailSection");
    public string EnvironmentMipmapsLabel => Text("Mda.Text.Preview.EnvironmentMipmapsLabel");
    public string EnvironmentMipmapsHint => Text("Mda.Text.Preview.EnvironmentMipmapsHint");
    public string PreviewOutlineEnabledLabel => Text("Mda.Text.Preview.PreviewOutlineEnabledLabel");
    public string PreviewOutlineWidthScaleLabel => Text("Mda.Text.Preview.PreviewOutlineWidthScaleLabel");
    public string PreviewOutlineHint => Text("Mda.Text.Preview.PreviewOutlineHint");
    public string PreviewOutlineDisabledHint => Text("Mda.Text.Preview.PreviewOutlineDisabledHint");
    public string VramSectionLabel => Text("Mda.Text.Preview.VramSection");
    public string AdaptiveVramSamplingLabel => Text("Mda.Text.Preview.AdaptiveVramSamplingLabel");
    public string AdaptiveVramSamplingHint => Text("Mda.Text.Preview.AdaptiveVramSamplingHint");
    public string LocalHint => Text("仅保存在本机，不修改工程；输出画质在输出窗口单独设置。");
    public string ApplyLabel => Text("应用");
    public string CancelLabel => Text("取消");

    // Inline mutual-exclusion & reason notices
    public bool HasAntialiasingConflictHint => IsPathTracing || IsTemporal || IsTaa || IsMsaa;
    public string AntialiasingConflictHint => IsPathTracing
        ? Text("Mda.Text.Preview.Hint.PathTracingLocksAa")
        : IsTemporal
            ? Text("Mda.Text.Preview.Hint.TemporalLocksSpatial")
            : IsTaa
                ? Text("Mda.Text.Preview.Hint.TaaLocksSpatial")
                : IsMsaa
                    ? Text("Mda.Text.Preview.Hint.MsaaLocksSpatial")
                    : "";
    public bool HasTemporalConflictHint => IsPathTracing || IsTemporal || IsTaa || IsMsaa;
    public string TemporalConflictHint => IsPathTracing
        ? Text("Mda.Text.Preview.Hint.PathTracingLocksTemporal")
        : IsTemporal
            ? Text("Mda.Text.Preview.Hint.TemporalLocksSpatial")
            : Text("Mda.Text.Preview.Hint.AaLocksTemporal");
    public bool HasUpscalingOrSsaa => IsTemporal || IsFsr1 || CurrentSpatialSamples > 1;
    public bool HasRenderScaleConflictHint => IsPathTracing || HasUpscalingOrSsaa;
    public string RenderScaleConflictHint => IsPathTracing
        ? Text("Mda.Text.Preview.Hint.PathTracingLocksRenderScale")
        : renderScale is { } s && s != 1m && HasUpscalingOrSsaa
            ? Text(IsTemporal || IsFsr1 ? "Mda.Text.Preview.Conflict.RenderScaleWithUpscaling" : "Mda.Text.Preview.Conflict.RenderScaleWithSsaa")
            : Text("Mda.Text.Preview.Hint.UpscalingLocksRenderScale");
    public bool ShowStandaloneRcasFsrNotice => !IsPathTracing && IsFsr1 && RcasEnabled;
    public string StandaloneRcasFsrNotice => StandaloneRcasEnabled
        ? Text("Mda.Text.Preview.Hint.DoubleSharpeningWarning")
        : Text("Mda.Text.Preview.Hint.StandaloneRcasVsFsr");
    public bool IsShadowDisabled => IsPathTracing || shadowResolutionIndex == 0;
    public string ShadowDisabledHint => IsPathTracing
        ? Text("Mda.Text.Preview.Hint.PathTracingLocksShadow")
        : Text("Mda.Text.Preview.ShadowDisabledHint");
    public bool ShowShadowSoftnessHint => IsShadowEnabled && CurrentShadowFilter != ShadowFilterMode.PcfSoft;
    public string ShadowSoftnessHint => Text("Mda.Text.Preview.Hint.ShadowSoftnessRequiresPcf");
    public bool ShowSsaoNotice => IsPathTracing || IsRayGiOcclusionActive;
    public string SsaoNotice => IsPathTracing
        ? Text("Mda.Text.Preview.Hint.PathTracingLocksSsao")
        : IsRayGiOcclusionActive && SsaoEnabled
            ? Text("Mda.Text.Preview.Conflict.SsaoWithRayGiOcclusion")
            : IsRayGiOcclusionActive
                ? Text("Mda.Text.Preview.Hint.RayGiOcclusionLocksSsao")
                : "";
    public bool ShowPathTracingLocksGiNotice => IsPathTracing;
    public string PathTracingLocksGiNotice => Text("Mda.Text.Preview.Hint.PathTracingLocksGi");
    public bool ShowPtHardwareFallbackNotice => IsPathTracing && PtUseHardwareRayTracing && !isProbingCapabilities && capabilities.Gi is { HardwareAvailable: false };
    public string PtHardwareFallbackNotice => Text("Mda.Text.Preview.Hint.PtHardwareFallback");
    public bool ShowGiPaletteConflictHint => IsGiEnabled && GiCompositionIndex != (int)RayGiComposition.ToonPalette;
    public string GiPaletteConflictHint => Text("Mda.Text.Preview.Hint.GiRequiresToonPalette");
    public bool HasGiOcclusionConflict => IsGiEnabled && giOcclusionStrength is > 0m && giOcclusionRadius is { } r && giRayEpsilon is { } e && r <= e;
    public string GiOcclusionConflictHint => Text("Mda.Text.Preview.Conflict.GiOcclusionRadius");
    public bool ShowGiOcclusionLockedBySsaoHint => IsGiEnabled && SsaoEnabled;
    public string GiOcclusionLockedBySsaoHint => (giOcclusionStrength ?? 0m) > 0m
        ? Text("Mda.Text.Preview.Conflict.SsaoWithRayGiOcclusion")
        : Text("Mda.Text.Preview.Hint.SsaoLocksRayGiOcclusion");
    public bool ShowModernV2MsaaHint => IsModernV2 && IsMsaa;
    public string ModernV2MsaaHint => Text("Mda.Text.Preview.Hint.ModernV2MsaaNote");

    // Lists
    public IReadOnlyList<string> AntialiasingModes =>
    [
        Text("沿用场景"),
        Text("Mda.Text.Context.OptionOff"),
        Text("Mda.Text.Preview.AaFxaa"),
        Text("边缘平滑（SMAA）"),
        Text("Mda.Text.Preview.AaTaa"),
        Text("Mda.Text.Preview.AaMsaa2x"),
        Text("Mda.Text.Preview.AaMsaa4x"),
        Text("Mda.Text.Preview.AaMsaa8x")
    ];
    public IReadOnlyList<string> SmaaQualities => [Text("沿用场景"), Text("低"), Text("中"), Text("高"), Text("超高")];
    public IReadOnlyList<EditorSurfaceOrderChoice> SurfaceOrders { get; } = EditorSurfaceOrderChoice.Create();
    public IReadOnlyList<string> SpatialSamples => [Text("沿用场景"), Text("1× · 关闭"), "2×", "4×", "8×", "16×", "32×"];
    public IReadOnlyList<string> ShadowResolutionChoices => [Text("Mda.Text.Preview.ShadowResolutionOff"), "512 × 512", "1024 × 1024", "2048 × 2048", "4096 × 4096"];
    public IReadOnlyList<string> ShadowFilterChoices => [Text("Mda.Text.Preview.ShadowSamplingLinear"), Text("Mda.Text.Preview.ShadowSamplingPoint"), Text("Mda.Text.Preview.ShadowFilterPcfSoft")];
    public IReadOnlyList<string> ShadowSamplingChoices => ShadowFilterChoices;
    public IReadOnlyList<string> AnisotropicFilteringChoices => [Text("Mda.Text.Preview.AnisoOff"), "2×", "4×", "8×", "16×"];
    public IReadOnlyList<string> SsaoSampleCountChoices => ["4", "8", "16"];
    public IReadOnlyList<string> PipelineModeChoices =>
    [
        Text("Mda.Text.Preview.PipelineModernV2"),
        Text("Mda.Text.Preview.PipelinePathTracing")
    ];
    public IReadOnlyList<string> V2ToneMappingChoices =>
    [
        Text("Mda.Text.Preview.V2ToneMappingGt"),
        Text("Mda.Text.Preview.V2ToneMappingPbrNeutral"),
        Text("Mda.Text.Preview.V2ToneMappingAgX"),
        Text("Mda.Text.Preview.V2ToneMappingNone")
    ];
    public IReadOnlyList<string> PtShadingModeChoices =>
    [
        Text("Mda.Text.Preview.PtShadingToonHybrid"),
        Text("Mda.Text.Preview.PtShadingPhysical"),
        Text("Mda.Text.Preview.PtShadingPhysicalWithStyledCharacters")
    ];
    public IReadOnlyList<string> PtDenoiserChoices => [Text("Mda.Text.Context.OptionOff"), Text("空间降噪"), Text("时空降噪")];
    public IReadOnlyList<string> GiModes => giValues.Select(mode => WithAvailability(mode switch
    { LightingMode.Legacy => Text("Mda.Text.Context.OptionOff"), LightingMode.SoftwareRayTracing => Text("软件一次 GI"), _ => Text("硬件一次 GI") }, GiAvailable(mode))).ToArray();
    public IReadOnlyList<string> GiCompositions => [Text("原色叠加"), Text("卡通色阶")];
    public IReadOnlyList<string> GiDenoisers => [Text("Mda.Text.Context.OptionOff"), Text("空间降噪"), Text("时空降噪")];
    public IReadOnlyList<string> GiToonResponses => [Text("Mda.Text.Preview.GiToonResponseContinuous"), Text("Mda.Text.Preview.GiToonResponsePreserve")];
    public IReadOnlyList<string> UpscalingModes => capabilities.SpatialUpscalingAvailable || isProbingCapabilities || appliedOptions.EffectiveUpscaling.Mode == ViewUpscalingMode.Fsr1 || baseline.EffectiveUpscaling.Mode == ViewUpscalingMode.Fsr1
        ? [Text("Mda.Text.Context.OptionOff"), WithAvailability("FSR 1", isProbingCapabilities || capabilities.SpatialUpscalingAvailable)]
        : [Text("Mda.Text.Context.OptionOff")];
    public IReadOnlyList<string> Fsr1Qualities => [Text("超画质"), Text("画质"), Text("均衡"), Text("性能")];
    public IReadOnlyList<string> TemporalModes => temporalValues.Select(mode => WithAvailability(mode switch
    { ViewTemporalUpscalingMode.Off => Text("Mda.Text.Context.OptionOff"), ViewTemporalUpscalingMode.Fsr => "FSR", ViewTemporalUpscalingMode.XeSs => "XeSS", _ => "DLSS" }, TemporalAvailable(mode))).ToArray();
    public IReadOnlyList<string> TemporalQualities => CurrentTemporalQualityValues.Select(value => WithAvailability(TemporalQualityName(value), TemporalQualityAvailable(value))).ToArray();

    // Editable Properties
    public int GiIndex
    {
        get => giIndex;
        set
        {
            if (!Set(ref giIndex, value)) return;
            pendingUltraGiFallback = false;
            SetActiveHelpTopicInternal(ResolveDynamicHelpTopic("gi.mode"));
        }
    }
    public int AntialiasingIndex
    {
        get => antialiasingIndex;
        set
        {
            if (refreshingLocalization || antialiasingIndex == value) return;
            antialiasingIndex = value;
            bool clearedSpatial = false, clearedFsr1 = false;
            if (IsTaa || IsMsaa)
            {
                if (CurrentSpatialSamples > 1)
                {
                    spatialIndex = 1; // 1× Off
                    clearedSpatial = true;
                }
                if (upscalingIndex == 1)
                {
                    upscalingIndex = 0; // Off
                    clearedFsr1 = true;
                }
            }
            Changed(nameof(AntialiasingIndex));
            if (clearedSpatial) Changed(nameof(SpatialIndex));
            if (clearedFsr1) Changed(nameof(UpscalingIndex));
            RefreshDerived();
            SetActiveHelpTopicInternal(ResolveDynamicHelpTopic("aa.mode"));
        }
    }
    public int SmaaIndex
    {
        get => smaaIndex;
        set { if (Set(ref smaaIndex, value)) SelectHelpTopic("help.aa.smaaQuality"); }
    }
    public int SurfaceOrderIndex
    {
        get => surfaceOrderIndex;
        set { if (Set(ref surfaceOrderIndex, value)) SetActiveHelpTopicInternal(ResolveDynamicHelpTopic("surface.order")); }
    }
    public int SpatialIndex
    {
        get => spatialIndex;
        set
        {
            if (refreshingLocalization || spatialIndex == value) return;
            spatialIndex = value;
            bool resetScale = CurrentSpatialSamples > 1 && renderScale != 1m;
            if (resetScale)
                renderScale = 1m;
            Changed(nameof(SpatialIndex));
            if (resetScale) Changed(nameof(RenderScale));
            RefreshDerived();
            SelectHelpTopic("help.aa.ssaa");
        }
    }
    public int UpscalingIndex
    {
        get => upscalingIndex;
        set
        {
            if (refreshingLocalization || upscalingIndex == value) return;
            upscalingIndex = value;
            bool resetScale = upscalingIndex == 1 && renderScale != 1m;
            if (resetScale)
                renderScale = 1m;
            Changed(nameof(UpscalingIndex));
            if (resetScale) Changed(nameof(RenderScale));
            RefreshDerived();
            SetActiveHelpTopicInternal(ResolveDynamicHelpTopic("fsr1.mode"));
        }
    }
    public int Fsr1QualityIndex
    {
        get => fsr1QualityIndex;
        set { if (Set(ref fsr1QualityIndex, value)) SelectHelpTopic("help.fsr1.quality"); }
    }
    public int TemporalIndex
    {
        get => temporalIndex;
        set
        {
            if (refreshingLocalization || temporalIndex == value) return;
            temporalIndex = value;
            temporalQualityIndex = InitialTemporalQualityIndex;
            bool resetScale = IsTemporal && renderScale != 1m;
            if (resetScale)
                renderScale = 1m;
            Changed(nameof(TemporalIndex));
            Changed(nameof(TemporalQualities));
            Changed(nameof(TemporalQualityIndex));
            if (resetScale) Changed(nameof(RenderScale));
            RefreshDerived();
            SetActiveHelpTopicInternal(ResolveDynamicHelpTopic("temporal.mode"));
        }
    }
    public int TemporalQualityIndex
    {
        get => temporalQualityIndex;
        set { if (Set(ref temporalQualityIndex, value)) SelectHelpTopic("help.temporal.quality"); }
    }
    public int GiCompositionIndex
    {
        get => giCompositionIndex;
        set { if (Set(ref giCompositionIndex, value)) SetActiveHelpTopicInternal(ResolveDynamicHelpTopic("gi.comp")); }
    }
    public int GiDenoiserIndex
    {
        get => giDenoiserIndex;
        set { if (Set(ref giDenoiserIndex, value)) SelectHelpTopic("help.gi.denoiser"); }
    }
    public int GiToonResponseIndex
    {
        get => giToonResponseIndex;
        set { if (Set(ref giToonResponseIndex, value)) SelectHelpTopic("help.gi.toonResponse"); }
    }
    public int ShadowResolutionIndex
    {
        get => shadowResolutionIndex;
        set { if (Set(ref shadowResolutionIndex, value)) { hasExplicitShadow = true; SelectHelpTopic("help.shadow.res"); } }
    }
    public int ShadowFilterIndex
    {
        get => shadowFilterIndex;
        set
        {
            if (refreshingLocalization || shadowFilterIndex == value) return;
            shadowFilterIndex = value;
            hasExplicitShadowFilter = true;
            Changed(nameof(ShadowFilterIndex));
            Changed(nameof(ShadowSamplingIndex));
            RefreshDerived();
            SetActiveHelpTopicInternal(ResolveDynamicHelpTopic("shadow.filter"));
        }
    }
    public int ShadowSamplingIndex
    {
        get => shadowFilterIndex;
        set => ShadowFilterIndex = value;
    }
    public int AnisotropicFilteringIndex
    {
        get => anisotropicFilteringIndex;
        set
        {
            if (!Set(ref anisotropicFilteringIndex, value)) return;
            hasExplicitAnisotropicFiltering = true;
            SetActiveHelpTopicInternal(ResolveDynamicHelpTopic("aniso"));
        }
    }
    public int SsaoSampleCountIndex
    {
        get => ssaoSampleCountIndex;
        set
        {
            if (!Set(ref ssaoSampleCountIndex, value)) return;
            hasExplicitSsao = true;
            SelectHelpTopic("help.ssao.samples");
        }
    }
    public int PipelineModeIndex
    {
        get => pipelineModeIndex;
        set
        {
            if (refreshingLocalization || pipelineModeIndex == value) return;
            pipelineModeIndex = value;
            bool resetScale = false;
            if (IsPathTracing)
            {
                hasExplicitPathTracing = true;
                if (renderScale != 1m)
                {
                    renderScale = 1m;
                    resetScale = true;
                }
            }
            Changed(nameof(PipelineModeIndex));
            if (resetScale) Changed(nameof(RenderScale));
            RefreshDerived();
            SetActiveHelpTopicInternal(ResolveDynamicHelpTopic("pipeline.mode"));
        }
    }
    public int PtShadingModeIndex
    {
        get => ptShadingModeIndex;
        set { if (Set(ref ptShadingModeIndex, value)) { hasExplicitPathTracing = true; SetActiveHelpTopicInternal(ResolveDynamicHelpTopic("pt.shading")); } }
    }
    public int PtDenoiserIndex
    {
        get => ptDenoiserIndex;
        set { if (Set(ref ptDenoiserIndex, value)) { hasExplicitPathTracing = true; SetActiveHelpTopicInternal(ResolveDynamicHelpTopic("pt.denoiser")); } }
    }
    public int V2ToneMappingIndex
    {
        get => v2ToneMappingIndex;
        set { if (Set(ref v2ToneMappingIndex, value)) { hasExplicitModernV2 = true; SetActiveHelpTopicInternal(ResolveDynamicHelpTopic("v2.toneMapping")); } }
    }

    public decimal? GiStrength { get => giStrength; set => Set(ref giStrength, value); }
    public decimal? GiSamples { get => giSamples; set => Set(ref giSamples, value); }
    public decimal? GiOcclusionStrength { get => giOcclusionStrength; set => Set(ref giOcclusionStrength, value); }
    public decimal? GiOcclusionRadius { get => giOcclusionRadius; set => Set(ref giOcclusionRadius, value); }
    public decimal? GiMaxRayDistance { get => giMaxRayDistance; set => Set(ref giMaxRayDistance, value); }
    public decimal? GiDirectScale { get => giDirectScale; set => Set(ref giDirectScale, value); }
    public decimal? GiRayEpsilon { get => giRayEpsilon; set => Set(ref giRayEpsilon, value); }
    public decimal? GiSeed { get => giSeed; set => Set(ref giSeed, value); }
    public decimal? DiffusionStrength { get => diffusionStrength; set => Set(ref diffusionStrength, value); }
    public decimal? DiffusionExtent { get => diffusionExtent; set => Set(ref diffusionExtent, value); }
    public decimal? RcasSharpness { get => rcasSharpness; set => Set(ref rcasSharpness, value); }
    public decimal? StandaloneRcasSharpness
    {
        get => standaloneRcasSharpness;
        set { if (Set(ref standaloneRcasSharpness, value)) hasExplicitSharpening = true; }
    }
    public decimal? RenderScale { get => renderScale; set => Set(ref renderScale, value); }
    public decimal? PreviewOutlineWidthScale { get => previewOutlineWidthScale; set => Set(ref previewOutlineWidthScale, value); }
    public decimal? ShadowSoftness
    {
        get => shadowSoftness;
        set { if (Set(ref shadowSoftness, value)) hasExplicitShadowSoftness = true; }
    }
    public decimal? SsaoStrength
    {
        get => ssaoStrength;
        set { if (Set(ref ssaoStrength, value)) hasExplicitSsao = true; }
    }
    public decimal? SsaoRadius
    {
        get => ssaoRadius;
        set { if (Set(ref ssaoRadius, value)) hasExplicitSsao = true; }
    }
    public decimal? PtSamplesPerFrame
    {
        get => ptSamplesPerFrame;
        set { if (Set(ref ptSamplesPerFrame, value)) hasExplicitPathTracing = true; }
    }
    public decimal? PtMaxBounces
    {
        get => ptMaxBounces;
        set { if (Set(ref ptMaxBounces, value)) hasExplicitPathTracing = true; }
    }
    public decimal? PtMaxAccumulatedFrames
    {
        get => ptMaxAccumulatedFrames;
        set { if (Set(ref ptMaxAccumulatedFrames, value)) hasExplicitPathTracing = true; }
    }
    public decimal? PtInteractiveSamplesPerFrame
    {
        get => ptInteractiveSamplesPerFrame;
        set { if (Set(ref ptInteractiveSamplesPerFrame, value)) hasExplicitPathTracing = true; }
    }
    public decimal? PtFireflyClamp
    {
        get => ptFireflyClamp;
        set { if (Set(ref ptFireflyClamp, value)) hasExplicitPathTracing = true; }
    }

    public bool PreviewGiAcceleration { get => previewGiAcceleration; set => Set(ref previewGiAcceleration, value); }
    public bool DiffusionEnabled { get => diffusionEnabled; set => Set(ref diffusionEnabled, value); }
    public bool RcasEnabled { get => rcasEnabled; set => Set(ref rcasEnabled, value); }
    public bool StandaloneRcasEnabled
    {
        get => standaloneRcasEnabled;
        set { if (Set(ref standaloneRcasEnabled, value)) hasExplicitSharpening = true; }
    }
    public bool UseEnvironmentMipmaps { get => useEnvironmentMipmaps; set => Set(ref useEnvironmentMipmaps, value); }
    public bool AdaptiveVramSampling { get => adaptiveVramSampling; set => Set(ref adaptiveVramSampling, value); }
    public bool PreviewOutlineEnabled { get => previewOutlineEnabled; set => Set(ref previewOutlineEnabled, value); }
    public bool SsaoEnabled
    {
        get => ssaoEnabled;
        set { if (Set(ref ssaoEnabled, value)) hasExplicitSsao = true; }
    }
    public bool PtProgressiveAccumulation
    {
        get => ptProgressiveAccumulation;
        set { if (Set(ref ptProgressiveAccumulation, value)) hasExplicitPathTracing = true; }
    }
    public bool PtUseHardwareRayTracing
    {
        get => ptUseHardwareRayTracing;
        set { if (Set(ref ptUseHardwareRayTracing, value)) hasExplicitPathTracing = true; }
    }
    public decimal? V2ExposureEv
    {
        get => v2ExposureEv;
        set { if (Set(ref v2ExposureEv, value)) hasExplicitModernV2 = true; }
    }
    public decimal? V2LightingFeedbackStrength
    {
        get => v2LightingFeedbackStrength;
        set { if (Set(ref v2LightingFeedbackStrength, value)) hasExplicitModernV2 = true; }
    }
    public bool V2HairOnFaceShadow
    {
        get => v2HairOnFaceShadow;
        set { if (Set(ref v2HairOnFaceShadow, value)) hasExplicitModernV2 = true; }
    }
    public decimal? V2HairOnFaceShadowStrength
    {
        get => v2HairOnFaceShadowStrength;
        set { if (Set(ref v2HairOnFaceShadowStrength, value)) hasExplicitModernV2 = true; }
    }
    public bool V2EyeOverHairStencil
    {
        get => v2EyeOverHairStencil;
        set { if (Set(ref v2EyeOverHairStencil, value)) hasExplicitModernV2 = true; }
    }
    public decimal? V2EyeOverHairOpacity
    {
        get => v2EyeOverHairOpacity;
        set { if (Set(ref v2EyeOverHairOpacity, value)) hasExplicitModernV2 = true; }
    }
    public bool V2ContactShadow
    {
        get => v2ContactShadow;
        set { if (Set(ref v2ContactShadow, value)) hasExplicitModernV2 = true; }
    }
    public decimal? V2ContactShadowStrength
    {
        get => v2ContactShadowStrength;
        set { if (Set(ref v2ContactShadowStrength, value)) hasExplicitModernV2 = true; }
    }
    public bool V2PerCharacterShadow
    {
        get => v2PerCharacterShadow;
        set { if (Set(ref v2PerCharacterShadow, value)) hasExplicitModernV2 = true; }
    }
    public bool V2SceneCsm
    {
        get => v2SceneCsm;
        set { if (Set(ref v2SceneCsm, value)) hasExplicitModernV2 = true; }
    }
    public bool V2SphereNormalFace
    {
        get => v2SphereNormalFace;
        set { if (Set(ref v2SphereNormalFace, value)) hasExplicitModernV2 = true; }
    }
    public bool V2SmoothNormalOutline
    {
        get => v2SmoothNormalOutline;
        set { if (Set(ref v2SmoothNormalOutline, value)) hasExplicitModernV2 = true; }
    }
    public bool V2CharacterMipmaps
    {
        get => v2CharacterMipmaps;
        set { if (Set(ref v2CharacterMipmaps, value)) hasExplicitModernV2 = true; }
    }
    public decimal? V2ChromaticAmbientTintStrength
    {
        get => v2ChromaticAmbientTintStrength;
        set { if (Set(ref v2ChromaticAmbientTintStrength, value)) hasExplicitModernV2 = true; }
    }
    public decimal? V2AmbientFloorConvergence
    {
        get => v2AmbientFloorConvergence;
        set { if (Set(ref v2AmbientFloorConvergence, value)) hasExplicitModernV2 = true; }
    }
    public decimal? V2DarkSceneAmbientFloor
    {
        get => v2DarkSceneAmbientFloor;
        set { if (Set(ref v2DarkSceneAmbientFloor, value)) hasExplicitModernV2 = true; }
    }
    public decimal? V2RimStrength
    {
        get => v2RimStrength;
        set { if (Set(ref v2RimStrength, value)) hasExplicitModernV2 = true; }
    }
    public decimal? V2TerminatorWarmBandStrength
    {
        get => v2TerminatorWarmBandStrength;
        set { if (Set(ref v2TerminatorWarmBandStrength, value)) hasExplicitModernV2 = true; }
    }
    public decimal? V2ShadowHueShift
    {
        get => v2ShadowHueShift;
        set { if (Set(ref v2ShadowHueShift, value)) hasExplicitModernV2 = true; }
    }
    public decimal? V2HairAnisotropicSpecularStrength
    {
        get => v2HairAnisotropicSpecularStrength;
        set { if (Set(ref v2HairAnisotropicSpecularStrength, value)) hasExplicitModernV2 = true; }
    }
    public bool V2EnableToonMultiLightBanding
    {
        get => v2EnableToonMultiLightBanding;
        set { if (Set(ref v2EnableToonMultiLightBanding, value)) hasExplicitModernV2 = true; }
    }
    public decimal? V2MultiLightMaxContribution
    {
        get => v2MultiLightMaxContribution;
        set { if (Set(ref v2MultiLightMaxContribution, value)) hasExplicitModernV2 = true; }
    }
    public bool BloomEnabled
    {
        get => bloomEnabled;
        set { if (Set(ref bloomEnabled, value)) hasExplicitBloom = true; }
    }
    public decimal? BloomThreshold
    {
        get => bloomThreshold;
        set { if (Set(ref bloomThreshold, value)) hasExplicitBloom = true; }
    }
    public decimal? BloomIntensity
    {
        get => bloomIntensity;
        set { if (Set(ref bloomIntensity, value)) hasExplicitBloom = true; }
    }
    public decimal? BloomScatter
    {
        get => bloomScatter;
        set { if (Set(ref bloomScatter, value)) hasExplicitBloom = true; }
    }
    public bool AutoEmissiveEnabled
    {
        get => autoEmissiveEnabled;
        set { if (Set(ref autoEmissiveEnabled, value)) hasExplicitAutoEmissive = true; }
    }
    public decimal? AutoEmissiveIntensity
    {
        get => autoEmissiveIntensity;
        set { if (Set(ref autoEmissiveIntensity, value)) hasExplicitAutoEmissive = true; }
    }
    public decimal? AutoEmissiveThreshold
    {
        get => autoEmissiveThreshold;
        set { if (Set(ref autoEmissiveThreshold, value)) hasExplicitAutoEmissive = true; }
    }

    // Derived enabling states
    public bool IsPathTracing => CurrentPipelineMode == RenderPipelineMode.PathTracing;
    public bool IsPathTracingEditable => IsModernEngine && IsPathTracing;
    public bool IsModernV2 => CurrentPipelineMode == RenderPipelineMode.ModernV2;
    public bool IsModernV2Editable => IsModernEngine && IsModernV2;
    public bool IsV2HairOnFaceEditable => IsModernV2Editable && V2HairOnFaceShadow;
    public bool IsV2EyeOverHairEditable => IsModernV2Editable && V2EyeOverHairStencil;
    public bool IsV2ContactShadowEditable => IsModernV2Editable && V2ContactShadow;
    public bool IsRasterPipeline => !IsPathTracing;
    public bool IsGiSectionEnabled => IsModernEngine && !IsPathTracing;
    public bool IsGiEnabled => IsModernEngine && !IsPathTracing && giIndex >= 0 && giIndex < giValues.Length && giValues[giIndex] != LightingMode.Legacy;
    public bool IsGiToonPaletteEnabled => IsGiEnabled && GiCompositionIndex == (int)RayGiComposition.ToonPalette;
    public bool IsGiDenoiserEnabled => IsGiToonPaletteEnabled;
    public bool IsGiOcclusionStrengthEditable => IsGiEnabled && (!SsaoEnabled || (giOcclusionStrength ?? 0m) > 0m);
    public bool IsRayGiOcclusionActive => !IsPathTracing && CurrentGiMode != LightingMode.Legacy && (giOcclusionStrength ?? 0m) > 0m;
    public bool IsTemporal => !IsPathTracing && CurrentTemporalMode != ViewTemporalUpscalingMode.Off;
    public bool IsTemporalModeEditable => IsModernEngine && !IsPathTracing && !IsTaa && !IsMsaa;
    public bool IsTemporalEnabled => IsModernEngine && IsTemporal;
    public bool IsSpatialAaEnabled => IsModernEngine && !IsPathTracing && !IsTemporal;
    public bool IsTaa => !IsPathTracing && !IsTemporal && CurrentAntialiasing == FrameAntialiasing.Taa;
    public bool IsMsaa => !IsPathTracing && !IsTemporal && CurrentAntialiasing is { } aa && OriginalFrameMath.IsMsaa(aa);
    public bool IsSmaa => IsModernEngine && !IsPathTracing && !IsTemporal && CurrentAntialiasing == FrameAntialiasing.Smaa1X;
    public bool IsSpatialSamplesEditable => IsModernEngine && !IsPathTracing && !IsTemporal && ((!IsTaa && !IsMsaa) || CurrentSpatialSamples > 1);
    public bool IsFsr1ModeEditable => IsModernEngine && !IsPathTracing && !IsTemporal && ((!IsTaa && !IsMsaa) || upscalingIndex == 1);
    public bool IsFsr1 => IsModernEngine && !IsPathTracing && !IsTemporal && upscalingIndex == 1;
    public bool IsRcas => IsFsr1 && RcasEnabled;
    public bool IsStandaloneRcasSharpnessEditable => IsModernEngine && StandaloneRcasEnabled;
    public bool IsRenderScaleEditable => IsModernEngine && !IsPathTracing && (!HasUpscalingOrSsaa || (renderScale is { } s && s != 1m));
    public bool IsShadowResolutionEditable => IsModernEngine && !IsPathTracing;
    public bool IsShadowEnabled => IsModernEngine && !IsPathTracing && ShadowResolutionIndex > 0;
    public bool IsShadowSoftnessEditable => IsShadowEnabled && CurrentShadowFilter == ShadowFilterMode.PcfSoft;
    public bool IsSsaoToggleEnabled => IsModernEngine && !IsPathTracing && (!IsRayGiOcclusionActive || SsaoEnabled);
    public bool IsSsaoEditable => IsModernEngine && !IsPathTracing && SsaoEnabled && (!IsRayGiOcclusionActive || !SsaoEnabled);
    public bool IsPtProgressiveMaxFramesEditable => IsModernEngine && IsPathTracing && PtProgressiveAccumulation;
    public bool IsPreviewOutlineEditable => IsModernEngine && PreviewOutlineEnabled;
    public bool IsPreviewOutlineDisabled => !PreviewOutlineEnabled;
    public bool IsDiffusionEditable => IsModernEngine && DiffusionEnabled;
    public bool IsBloomEditable => IsModernEngine && BloomEnabled;
    public bool IsAutoEmissiveEditable => IsModernEngine && AutoEmissiveEnabled;
    public bool HasPhysicalStageConflict => EvaluateCurrentPhysicalStageConflict().HasConflict;
    public string PhysicalStageConflictMessage
    {
        get
        {
            var eval = EvaluateCurrentPhysicalStageConflict();
            return eval.HasConflict ? Text(eval.LocalizationKey ?? eval.DefaultMessage ?? "") : "";
        }
    }
    public bool CanResolvePhysicalStageConflict => EvaluateCurrentPhysicalStageConflict().CanAutoResolveByDisablingIncompatibleFeatures;

    public void ResolvePhysicalStageConflict()
    {
        if (IsClassicEngine || !TryBuildDraft(out var draft, validateCompatibility: false) || draft is null) return;
        var eval = EvaluateCurrentPhysicalStageConflict();
        if (!eval.HasConflict || !eval.CanAutoResolveByDisablingIncompatibleFeatures) return;
        var resolved = eval.CreateResolvedQuality(draft);
        LoadFromOptions(resolved, resetCustomSelection: false);
        ClearStatusAndValidation();
        NotifyAllChanged();
    }

    private PhysicalStageConflictEvaluation EvaluateCurrentPhysicalStageConflict()
    {
        if (IsClassicEngine || !hasPhysicalStageMaterial)
            return new(false, false, PhysicalStageConflictReasonKind.None, false);
        var current = TryBuildDraft(out var draft, validateCompatibility: false) && draft is not null ? draft : appliedOptions;
        bool ptSoftwareAvailable = capabilities.PathTracingSoftwareAvailability != EditorCapabilityAvailability.Unavailable;
        return ViewQualityCompatibility.EvaluatePhysicalStageConflict(
            current,
            hasPhysicalStageMaterial: true,
            ptSoftwareAvailable,
            inheritedAntialiasing,
            inheritedSpatialSamples);
    }
    public string ValidationMessage => validationError?.Message ?? Text(validationMessage);
    public bool HasValidationMessage => ValidationMessage.Length > 0;
    public string StatusMessage => string.IsNullOrEmpty(statusTemplate) ? statusMessage : Format(statusTemplate, statusArgs);
    public bool HasStatusMessage => StatusMessage.Length > 0;

    private FrameAntialiasing? CurrentAntialiasing => antialiasingIndex >= 0 && antialiasingIndex < AntialiasingValues.Length
        ? AntialiasingValues[antialiasingIndex] : null;
    private int CurrentSpatialSamples => spatialIndex > 0 && spatialIndex <= SampleValues.Length ? SampleValues[spatialIndex - 1] : 1;
    private ShadowFilterMode CurrentShadowFilter => shadowFilterIndex >= 0 && shadowFilterIndex < ShadowFilterValues.Length
        ? ShadowFilterValues[shadowFilterIndex] : ShadowFilterMode.Linear;
    private int CurrentAnisotropicFiltering => anisotropicFilteringIndex >= 0 && anisotropicFilteringIndex < AnisotropicValues.Length
        ? AnisotropicValues[anisotropicFilteringIndex] : 1;
    private int CurrentSsaoSampleCount => ssaoSampleCountIndex >= 0 && ssaoSampleCountIndex < SsaoSampleCounts.Length
        ? SsaoSampleCounts[ssaoSampleCountIndex] : 8;
    private RenderPipelineMode CurrentPipelineMode => pipelineModeIndex >= 0 && pipelineModeIndex < PipelineModeValues.Length
        ? PipelineModeValues[pipelineModeIndex] : RenderPipelineMode.ModernV2;
    private ModernV2ToneMappingMode CurrentV2ToneMapping => v2ToneMappingIndex >= 0 && v2ToneMappingIndex < ToneMappingValues.Length
        ? ToneMappingValues[v2ToneMappingIndex] : ModernV2ToneMappingMode.GtUchimura;
    private PathTracingShadingMode CurrentPtShadingMode => ptShadingModeIndex >= 0 && ptShadingModeIndex < PtShadingModeValues.Length
        ? PtShadingModeValues[ptShadingModeIndex] : PathTracingShadingMode.ToonHybrid;
    private LightingMode CurrentGiMode => giIndex >= 0 && giIndex < giValues.Length ? giValues[giIndex] : LightingMode.Legacy;
    private ViewTemporalUpscalingMode CurrentTemporalMode => temporalIndex >= 0 && temporalIndex < temporalValues.Length
        ? temporalValues[temporalIndex] : ViewTemporalUpscalingMode.Off;

    private int[] CurrentTemporalQualityValues
    {
        get
        {
            IEnumerable<int> values = CurrentTemporalMode switch
            {
                ViewTemporalUpscalingMode.XeSs => capabilities.XeSs is { Available: true } xess ? xess.SupportedQualities : [],
                ViewTemporalUpscalingMode.Dlss => capabilities.Dlss is { Available: true } dlss ? dlss.SupportedQualities : [],
                _ => Enum.GetValues<ViewTemporalQualityPreset>().Select(value => (int)value)
            };
            var result = values.Distinct().Order().ToList();
            int baselineValue = BaselineTemporalQuality;
            if (CurrentTemporalMode == loadedTemporalBaseline.Mode && !result.Contains(baselineValue)) result.Add(baselineValue);
            return result.ToArray();
        }
    }
    private int BaselineTemporalQuality => CurrentTemporalMode switch
    { ViewTemporalUpscalingMode.XeSs => (int)loadedTemporalBaseline.XeSsQuality,
      ViewTemporalUpscalingMode.Dlss => (int)loadedTemporalBaseline.DlssQuality,
      _ => (int)loadedTemporalBaseline.QualityPreset };
    private int InitialTemporalQualityIndex => Math.Max(0, Array.IndexOf(CurrentTemporalQualityValues, BaselineTemporalQuality));
    private int InitialTemporalQualityIndexFrom(ViewQualityOptions options)
    {
        int value = options.EffectiveTemporalUpscaling.Mode switch
        {
            ViewTemporalUpscalingMode.XeSs => (int)options.EffectiveTemporalUpscaling.XeSsQuality,
            ViewTemporalUpscalingMode.Dlss => (int)options.EffectiveTemporalUpscaling.DlssQuality,
            _ => (int)options.EffectiveTemporalUpscaling.QualityPreset
        };
        return Math.Max(0, Array.IndexOf(CurrentTemporalQualityValues, value));
    }
    private bool ActualGiAvailable(LightingMode mode) => mode switch
    { LightingMode.Legacy => true, LightingMode.SoftwareRayTracing => capabilities.Gi?.SoftwareAvailable == true, _ => capabilities.Gi?.HardwareAvailable == true };
    private bool GiAvailable(LightingMode mode) => ActualGiAvailable(mode) || (isProbingCapabilities && (mode == appliedOptions.EffectiveGi.Mode || mode == baseline.EffectiveGi.Mode)) || (isProbingCapabilities && pendingUltraGiFallback && mode == LightingMode.HardwareRayTracing);
    private bool ActualTemporalAvailable(ViewTemporalUpscalingMode mode) => mode switch
    { ViewTemporalUpscalingMode.Off => true, ViewTemporalUpscalingMode.Fsr => capabilities.FsrAvailable, ViewTemporalUpscalingMode.XeSs => capabilities.XeSsAvailable, _ => capabilities.DlssAvailable };
    private bool TemporalAvailable(ViewTemporalUpscalingMode mode) => ActualTemporalAvailable(mode) || (isProbingCapabilities && (mode == appliedOptions.EffectiveTemporalUpscaling.Mode || mode == baseline.EffectiveTemporalUpscaling.Mode || mode == loadedTemporalBaseline.Mode));
    private bool ActualTemporalQualityAvailable(int value) => CurrentTemporalMode switch
    {
        ViewTemporalUpscalingMode.XeSs => capabilities.XeSs is { Available: true } xess && xess.SupportedQualities.Contains(value),
        ViewTemporalUpscalingMode.Dlss => capabilities.Dlss is { Available: true } dlss && dlss.SupportedQualities.Contains(value),
        _ => true
    };
    private bool TemporalQualityAvailable(int value) => ActualTemporalQualityAvailable(value)
        || (isProbingCapabilities && CurrentTemporalMode == loadedTemporalBaseline.Mode && value == BaselineTemporalQuality);
    private string TemporalQualityName(int value) => CurrentTemporalMode switch
    {
        ViewTemporalUpscalingMode.XeSs => Text(((ViewXeSsQuality)value) switch
        { ViewXeSsQuality.UltraPerformance => "极限性能", ViewXeSsQuality.Performance => "性能", ViewXeSsQuality.Balanced => "均衡", ViewXeSsQuality.Quality => "画质", ViewXeSsQuality.UltraQuality => "超画质", ViewXeSsQuality.UltraQualityPlus => "超画质+", _ => "原生抗锯齿" }),
        ViewTemporalUpscalingMode.Dlss => Text(((ViewDlssQuality)value) switch
        { ViewDlssQuality.UltraPerformance => "极限性能", ViewDlssQuality.Performance => "性能", ViewDlssQuality.Balanced => "均衡", ViewDlssQuality.Quality => "画质", ViewDlssQuality.UltraQuality => "超画质", _ => "原生抗锯齿" }),
        _ => Text(((ViewTemporalQualityPreset)value) switch
        { ViewTemporalQualityPreset.UltraPerformance => "极限性能", ViewTemporalQualityPreset.Performance => "性能", ViewTemporalQualityPreset.Balanced => "均衡", ViewTemporalQualityPreset.Quality => "画质", _ => "原生抗锯齿" })
    };
    private static string WithAvailability(string name, bool available) => available ? name : Format("{0}（不可用）", name);
}
