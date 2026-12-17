// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Yukiori.Core;
using Yukiori.ViewOutput;
using static Mda.App.EditorLocalization;

namespace Mda.App;

/// <summary>A detached per-view edit. The caller persists the accepted options locally, outside the project.</summary>
public sealed partial class EditorPreviewSettingsViewModel : INotifyPropertyChanged
{
    private static readonly int[] SampleValues = [1, 2, 4, 8, 16, 32];
    private static readonly int[] ShadowResolutions = [0, 512, 1024, 2048, 4096];
    private static readonly ShadowFilterMode[] ShadowFilterValues = [ShadowFilterMode.Linear, ShadowFilterMode.Point, ShadowFilterMode.PcfSoft];
    private static readonly int[] AnisotropicValues = [1, 2, 4, 8, 16];
    private static readonly int[] SsaoSampleCounts = [4, 8, 16];
    private static readonly FrameAntialiasing?[] AntialiasingValues =
    [
        null,
        FrameAntialiasing.Off,
        FrameAntialiasing.Fxaa,
        FrameAntialiasing.Smaa1X,
        FrameAntialiasing.Taa,
        FrameAntialiasing.Msaa2X,
        FrameAntialiasing.Msaa4X,
        FrameAntialiasing.Msaa8X
    ];
    private static readonly RenderPipelineMode[] PipelineModeValues =
    [
        RenderPipelineMode.ModernV2,
        RenderPipelineMode.PathTracing
    ];
    private static readonly ModernV2ToneMappingMode[] ToneMappingValues =
    [
        ModernV2ToneMappingMode.GtUchimura,
        ModernV2ToneMappingMode.PbrNeutral,
        ModernV2ToneMappingMode.AgX,
        ModernV2ToneMappingMode.None
    ];
    private static readonly PathTracingShadingMode[] PtShadingModeValues =
    [
        PathTracingShadingMode.ToonHybrid,
        PathTracingShadingMode.Physical,
        PathTracingShadingMode.PhysicalWithStyledCharacters
    ];

    private readonly ViewQualityOptions appliedOptions;
    private ViewQualityOptions baseline;
    private readonly EditorPreviewRuntimeInfo? runtime;
    private readonly string? customPresetsPath;
    private readonly bool persistCustomPresets;
    private readonly bool hasPhysicalStageMaterial;
    private readonly Func<ViewQualityOptions?>? getExportQuality;
    private readonly Action<ViewQualityOptions>? copyToExportQuality;
    private readonly ObservableCollection<EditorPreviewCustomPreset> customPresets = [];
    private EditorPreviewCapabilities capabilities;
    private LightingMode[] giValues;
    private ViewTemporalUpscalingMode[] temporalValues;
    private int selectedCategoryIndex;
    private int customPresetIndex = -1;
    private string customPresetName = "";
    private int giIndex, antialiasingIndex, smaaIndex, spatialIndex, upscalingIndex, fsr1QualityIndex, surfaceOrderIndex;
    private int temporalIndex, temporalQualityIndex, giCompositionIndex, giDenoiserIndex, giToonResponseIndex;
    private int shadowResolutionIndex, shadowFilterIndex, anisotropicFilteringIndex, ssaoSampleCountIndex;
    private int pipelineModeIndex, ptShadingModeIndex, ptDenoiserIndex, v2ToneMappingIndex;
    private decimal? giStrength, giSamples, giOcclusionStrength, giOcclusionRadius, giMaxRayDistance, giDirectScale, giRayEpsilon, giSeed;
    private decimal? diffusionStrength, diffusionExtent, rcasSharpness, standaloneRcasSharpness, renderScale, previewOutlineWidthScale;
    private decimal? shadowSoftness, ssaoStrength, ssaoRadius;
    private decimal? ptSamplesPerFrame, ptMaxBounces, ptMaxAccumulatedFrames, ptInteractiveSamplesPerFrame, ptFireflyClamp;
    private decimal? v2ExposureEv, v2LightingFeedbackStrength, v2HairOnFaceShadowStrength, v2EyeOverHairOpacity, v2ContactShadowStrength;
    private decimal? v2ChromaticAmbientTintStrength, v2AmbientFloorConvergence, v2DarkSceneAmbientFloor, v2RimStrength, v2TerminatorWarmBandStrength, v2ShadowHueShift, v2HairAnisotropicSpecularStrength, v2MultiLightMaxContribution;
    private decimal? bloomThreshold, bloomIntensity, bloomScatter, autoEmissiveIntensity, autoEmissiveThreshold;
    private bool previewGiAcceleration, diffusionEnabled, rcasEnabled, standaloneRcasEnabled, useEnvironmentMipmaps, adaptiveVramSampling, previewOutlineEnabled;
    private bool ssaoEnabled, ptProgressiveAccumulation, ptUseHardwareRayTracing;
    private bool bloomEnabled, autoEmissiveEnabled;
    private bool v2HairOnFaceShadow, v2EyeOverHairStencil, v2ContactShadow, v2PerCharacterShadow, v2SceneCsm, v2SphereNormalFace, v2SmoothNormalOutline, v2CharacterMipmaps, v2EnableToonMultiLightBanding;
    private bool refreshingLocalization, suppressCustomPresetLoad, pendingUltraGiFallback;
    private bool hasExplicitShadow, hasExplicitShadowFilter, hasExplicitShadowSoftness, hasExplicitAnisotropicFiltering, hasExplicitSharpening, hasExplicitSsao, hasExplicitPathTracing, hasExplicitModernV2, hasExplicitBloom, hasExplicitAutoEmissive;
    private ViewTemporalUpscalingOptions loadedTemporalBaseline = ViewTemporalUpscalingOptions.Off;
    private ViewOutputPresetMigrationInfo? pendingDlssMigration;
    private bool isProbingCapabilities, canRefreshCapabilities;
    private Exception? validationError;
    private string validationMessage = "";
    private string statusMessage = "";
    private string statusTemplate = "";
    private object?[] statusArgs = [];
    private string activeHelpTopicId = CategoryHelpTopic(0);

    public EditorPreviewSettingsViewModel(
        ViewQualityOptions? current = null,
        EditorPreviewCapabilities? capabilities = null,
        EditorPreviewRuntimeInfo? runtime = null,
        bool capabilitiesPending = false,
        bool isClassicEngine = false,
        string? customPresetsPath = null,
        Func<ViewQualityOptions?>? getExportQuality = null,
        Action<ViewQualityOptions>? copyToExportQuality = null,
        bool persistCustomPresets = true,
        bool hasPhysicalStageMaterial = false,
        ViewOutputPresetMigrationInfo? previewMigration = null)
    {
        appliedOptions = current ?? new();
        appliedOptions.Validate();
        baseline = appliedOptions;
        this.capabilities = capabilities ?? new();
        this.runtime = runtime;
        IsClassicEngine = isClassicEngine;
        this.customPresetsPath = customPresetsPath;
        this.getExportQuality = getExportQuality;
        this.copyToExportQuality = copyToExportQuality;
        this.persistCustomPresets = persistCustomPresets;
        this.hasPhysicalStageMaterial = hasPhysicalStageMaterial;
        pendingDlssMigration = previewMigration is { RetiredDlssInPreview: true } ? previewMigration : null;
        isProbingCapabilities = capabilitiesPending;
        giValues = [];
        temporalValues = [];
        LoadFromOptions(appliedOptions, resetCustomSelection: true);
        if (pendingDlssMigration is not null && !capabilitiesPending)
            ApplyCapabilities(this.capabilities);
        if (persistCustomPresets)
        {
            foreach (var preset in EditorPreferences.LoadCustomPreviewPresets(out _, customPresetsPath))
                customPresets.Add(preset);
        }
        Observe(this, static model => model.RefreshLocalization());
    }

    private void LoadFromOptions(ViewQualityOptions options, bool resetCustomSelection)
    {
        bool previousSuppress = refreshingLocalization;
        refreshingLocalization = true;
        try
        {
            baseline = options;
            var effectiveGi = options.EffectiveGi;
            loadedTemporalBaseline = options.EffectiveTemporalUpscaling;
            hasExplicitShadow = options.Shadow is not null;
            hasExplicitShadowFilter = options.ShadowFilter is not null;
            hasExplicitShadowSoftness = options.ShadowSoftness is not null;
            hasExplicitAnisotropicFiltering = options.AnisotropicFiltering is not null;
            hasExplicitSharpening = options.Sharpening is not null;
            hasExplicitSsao = options.ScreenSpaceAo is not null;
            hasExplicitPathTracing = options.PathTracing is not null;
            hasExplicitModernV2 = options.ModernV2 is not null;
            hasExplicitBloom = options.Bloom is not null;
            hasExplicitAutoEmissive = options.AutoEmissive is not null;

            giValues = BuildGiValues(capabilities, appliedOptions.EffectiveGi.Mode, effectiveGi.Mode);
            giIndex = Array.IndexOf(giValues, effectiveGi.Mode);
            temporalValues = BuildTemporalValues(capabilities, appliedOptions.EffectiveTemporalUpscaling.Mode, loadedTemporalBaseline.Mode);
            temporalIndex = Array.IndexOf(temporalValues, loadedTemporalBaseline.Mode);
            temporalQualityIndex = InitialTemporalQualityIndexFrom(options);

            int aaIdx = Array.IndexOf(AntialiasingValues, options.Antialiasing);
            antialiasingIndex = aaIdx >= 0 ? aaIdx : 0;
            smaaIndex = options.SmaaQuality is { } smaa ? (int)smaa + 1 : 0;
            surfaceOrderIndex = options.SurfaceOrder == SurfaceDrawOrder.OpaqueFirst ? 0 : 1;
            spatialIndex = options.SpatialSamples is { } samples ? Array.IndexOf(SampleValues, samples) + 1 : 0;
            upscalingIndex = options.EffectiveUpscaling.Mode == ViewUpscalingMode.Fsr1 ? 1 : 0;
            fsr1QualityIndex = (int)options.EffectiveUpscaling.QualityPreset;
            rcasEnabled = options.EffectiveUpscaling.EnableRcas;
            rcasSharpness = (decimal)options.EffectiveUpscaling.RcasSharpness;
            standaloneRcasEnabled = options.EffectiveSharpening.Enabled;
            standaloneRcasSharpness = (decimal)options.EffectiveSharpening.Sharpness;
            renderScale = (decimal)options.RenderScale;

            var shadow = options.EffectiveShadow;
            shadowResolutionIndex = Math.Max(0, Array.IndexOf(ShadowResolutions, shadow.Resolution));
            var resolvedShadowFilter = options.ShadowFilter
                ?? (shadow.Sampling == OriginalTextureSampling.PointClamp ? ShadowFilterMode.Point : ShadowFilterMode.Linear);
            shadowFilterIndex = Math.Max(0, Array.IndexOf(ShadowFilterValues, resolvedShadowFilter));
            shadowSoftness = (decimal)options.EffectiveShadowSoftness;
            anisotropicFilteringIndex = Math.Max(0, Array.IndexOf(AnisotropicValues, options.EffectiveAnisotropicFiltering));

            var ssao = options.EffectiveScreenSpaceAo;
            ssaoEnabled = ssao.Enabled;
            ssaoStrength = (decimal)ssao.Strength;
            ssaoRadius = (decimal)ssao.Radius;
            ssaoSampleCountIndex = Math.Max(0, Array.IndexOf(SsaoSampleCounts, ssao.SampleCount));

            useEnvironmentMipmaps = options.UseEnvironmentMipmaps;
            adaptiveVramSampling = options.AdaptiveVramSampling;
            previewOutlineEnabled = options.PreviewOutlineEnabled;
            previewOutlineWidthScale = (decimal)options.PreviewOutlineWidthScale;

            pipelineModeIndex = Math.Max(0, Array.IndexOf(PipelineModeValues, options.PipelineMode));
            var pt = options.EffectivePathTracing;
            ptShadingModeIndex = Math.Max(0, Array.IndexOf(PtShadingModeValues, pt.ShadingMode));
            ptSamplesPerFrame = pt.SamplesPerFrame;
            ptMaxBounces = pt.MaxBounces;
            ptProgressiveAccumulation = pt.ProgressiveAccumulation;
            ptMaxAccumulatedFrames = pt.MaxAccumulatedFrames;
            ptInteractiveSamplesPerFrame = pt.InteractiveSamplesPerFrame;
            ptFireflyClamp = (decimal)pt.FireflyClamp;
            ptDenoiserIndex = (int)pt.Denoiser;
            ptUseHardwareRayTracing = pt.UseHardwareRayTracing;

            var v2 = options.EffectiveModernV2;
            v2ToneMappingIndex = Math.Max(0, Array.IndexOf(ToneMappingValues, v2.ToneMapping));
            v2ExposureEv = (decimal)v2.ExposureEv;
            v2LightingFeedbackStrength = (decimal)v2.LightingFeedbackStrength;
            v2HairOnFaceShadow = v2.HairOnFaceShadow;
            v2HairOnFaceShadowStrength = (decimal)v2.HairOnFaceShadowStrength;
            v2EyeOverHairStencil = v2.EyeOverHairStencil;
            v2EyeOverHairOpacity = (decimal)v2.EyeOverHairOpacity;
            v2ContactShadow = v2.ContactShadow;
            v2ContactShadowStrength = (decimal)v2.ContactShadowStrength;
            v2PerCharacterShadow = v2.PerCharacterShadow;
            v2SceneCsm = v2.SceneCsm;
            v2SphereNormalFace = v2.SphereNormalFace;
            v2SmoothNormalOutline = v2.SmoothNormalOutline;
            v2CharacterMipmaps = v2.CharacterMipmaps;
            v2ChromaticAmbientTintStrength = (decimal)v2.ChromaticAmbientTintStrength;
            v2AmbientFloorConvergence = (decimal)v2.AmbientFloorConvergence;
            v2DarkSceneAmbientFloor = (decimal)v2.DarkSceneAmbientFloor;
            v2RimStrength = (decimal)v2.RimStrength;
            v2TerminatorWarmBandStrength = (decimal)v2.TerminatorWarmBandStrength;
            v2ShadowHueShift = (decimal)v2.ShadowHueShift;
            v2HairAnisotropicSpecularStrength = (decimal)v2.HairAnisotropicSpecularStrength;
            v2EnableToonMultiLightBanding = v2.EnableToonMultiLightBanding;
            v2MultiLightMaxContribution = (decimal)v2.MultiLightMaxContribution;

            giStrength = (decimal)effectiveGi.Strength;
            giSamples = effectiveGi.SamplesPerPixel;
            giCompositionIndex = (int)effectiveGi.Composition;
            giDenoiserIndex = (int)effectiveGi.Denoiser;
            giToonResponseIndex = (int)effectiveGi.ToonResponse;
            giOcclusionStrength = (decimal)effectiveGi.OcclusionStrength;
            giOcclusionRadius = (decimal)effectiveGi.OcclusionRadius;
            giMaxRayDistance = (decimal)effectiveGi.MaxRayDistance;
            giDirectScale = (decimal)effectiveGi.DirectScale;
            giRayEpsilon = (decimal)effectiveGi.RayEpsilon;
            giSeed = effectiveGi.Seed;
            previewGiAcceleration = effectiveGi.PreviewAcceleration;

            diffusionEnabled = options.EffectiveDiffusion.Enabled;
            diffusionStrength = (decimal)options.EffectiveDiffusion.Strength;
            diffusionExtent = (decimal)options.EffectiveDiffusion.Extent;

            var bloom = options.EffectiveBloom;
            bloomEnabled = bloom.Enabled;
            bloomThreshold = (decimal)bloom.Threshold;
            bloomIntensity = (decimal)bloom.Intensity;
            bloomScatter = (decimal)bloom.Scatter;

            var autoEmissive = options.EffectiveAutoEmissive;
            autoEmissiveEnabled = autoEmissive.Enabled;
            autoEmissiveIntensity = (decimal)autoEmissive.Intensity;
            autoEmissiveThreshold = (decimal)autoEmissive.Threshold;

            if (resetCustomSelection)
            {
                suppressCustomPresetLoad = true;
                try { customPresetIndex = -1; }
                finally { suppressCustomPresetLoad = false; }
            }
        }
        finally { refreshingLocalization = previousSuppress; }
    }

    private void NotifyAllChanged()
    {
        bool prev = refreshingLocalization;
        refreshingLocalization = true;
        try { Changed(null); }
        finally { refreshingLocalization = prev; }
        foreach (string name in IndexProperties) Changed(name);
    }

    private static LightingMode[] BuildGiValues(EditorPreviewCapabilities caps, params LightingMode[] preserve)
    {
        var modes = new List<LightingMode> { LightingMode.Legacy };
        if (caps.Gi?.SoftwareAvailable == true) modes.Add(LightingMode.SoftwareRayTracing);
        if (caps.Gi?.HardwareAvailable == true) modes.Add(LightingMode.HardwareRayTracing);
        foreach (var extra in preserve)
            if (!modes.Contains(extra)) modes.Add(extra);
        return modes.ToArray();
    }

    private static ViewTemporalUpscalingMode[] BuildTemporalValues(EditorPreviewCapabilities caps, params ViewTemporalUpscalingMode[] preserve)
    {
        var temporal = new List<ViewTemporalUpscalingMode> { ViewTemporalUpscalingMode.Off };
        if (caps.FsrAvailable) temporal.Add(ViewTemporalUpscalingMode.Fsr);
        if (caps.XeSsAvailable) temporal.Add(ViewTemporalUpscalingMode.XeSs);
        foreach (var extra in preserve)
            if (!temporal.Contains(extra)) temporal.Add(extra);
        return temporal.ToArray();
    }

    public void SetValidationMessage(string message) { validationError = null; validationMessage = message; Changed(nameof(ValidationMessage)); Changed(nameof(HasValidationMessage)); }
    private void SetStatus(string template, params object?[] args)
    {
        statusTemplate = template;
        statusArgs = args;
        statusMessage = "";
        Changed(nameof(StatusMessage));
        Changed(nameof(HasStatusMessage));
    }
    private void ClearStatusAndValidation()
    {
        validationError = null;
        validationMessage = "";
        statusTemplate = "";
        statusArgs = [];
        statusMessage = "";
        Changed(nameof(ValidationMessage));
        Changed(nameof(HasValidationMessage));
        Changed(nameof(StatusMessage));
        Changed(nameof(HasStatusMessage));
    }

    public void BeginCapabilitiesProbe()
    {
        isProbingCapabilities = true;
        NotifyCapabilitiesUpdated();
    }

    public void ApplyCapabilities(EditorPreviewCapabilities updatedCapabilities)
    {
        ArgumentNullException.ThrowIfNull(updatedCapabilities);
        var selectedGi = CurrentGiMode;
        if (pendingUltraGiFallback && selectedGi == LightingMode.HardwareRayTracing && updatedCapabilities.Gi?.HardwareAvailable != true)
        {
            if (updatedCapabilities.Gi?.SoftwareAvailable == true)
            {
                selectedGi = LightingMode.SoftwareRayTracing;
                SetStatus("Mda.Text.Preview.Preset.UltraFallbackNotice");
            }
            else
            {
                selectedGi = LightingMode.Legacy;
                SetStatus("Mda.Text.Preview.Preset.UltraUnavailableNotice");
            }
        }
        pendingUltraGiFallback = false;

        var selectedTemporal = CurrentTemporalMode;
        int[] priorQualities = CurrentTemporalQualityValues;
        int selectedTemporalQuality = temporalQualityIndex >= 0 && temporalQualityIndex < priorQualities.Length
            ? priorQualities[temporalQualityIndex] : BaselineTemporalQuality;
        bool selectedFsr1 = !IsTemporal && upscalingIndex == 1;
        bool resetAa = false, resetSpatial = false, resetScale = false;

        if (pendingDlssMigration is { RetiredDlssInPreview: true } dlssMigration)
        {
            pendingDlssMigration = null;
            var fallback = EditorPreferences.ResolveRetiredDlssFallback(baseline, dlssMigration, updatedCapabilities, out var resolvedMode);
            if (resolvedMode != ViewTemporalUpscalingMode.Off)
            {
                loadedTemporalBaseline = fallback.EffectiveTemporalUpscaling;
                selectedTemporal = resolvedMode;
                selectedTemporalQuality = resolvedMode == ViewTemporalUpscalingMode.XeSs
                    ? (int)loadedTemporalBaseline.XeSsQuality
                    : (int)loadedTemporalBaseline.QualityPreset;
                selectedFsr1 = false;
                int offAaIdx = Array.IndexOf(AntialiasingValues, FrameAntialiasing.Off);
                if (offAaIdx >= 0 && antialiasingIndex != offAaIdx)
                {
                    antialiasingIndex = offAaIdx;
                    resetAa = true;
                }
                if (spatialIndex != 1)
                {
                    spatialIndex = 1;
                    resetSpatial = true;
                }
                if (renderScale != 1m)
                {
                    renderScale = 1m;
                    resetScale = true;
                }
                SetStatus("Mda.Text.Preview.Notice.DlssRetiredFallback",
                    resolvedMode == ViewTemporalUpscalingMode.Fsr ? "FSR" : "XeSS");
            }
            else if (CurrentPipelineMode == RenderPipelineMode.PathTracing)
            {
                SetStatus("Mda.Text.Preview.Notice.DlssRetiredPathTracing");
            }
            else
            {
                SetStatus("Mda.Text.Preview.Notice.DlssRetiredOff");
            }
        }

        capabilities = updatedCapabilities;
        isProbingCapabilities = false;
        giValues = BuildGiValues(updatedCapabilities, appliedOptions.EffectiveGi.Mode, selectedGi);
        giIndex = Array.IndexOf(giValues, selectedGi);
        temporalValues = BuildTemporalValues(updatedCapabilities, appliedOptions.EffectiveTemporalUpscaling.Mode, loadedTemporalBaseline.Mode, selectedTemporal);
        temporalIndex = Array.IndexOf(temporalValues, selectedTemporal);

        int[] updatedQualities = CurrentTemporalQualityValues;
        int qualityMatch = Array.IndexOf(updatedQualities, selectedTemporalQuality);
        temporalQualityIndex = qualityMatch >= 0
            ? qualityMatch
            : Math.Max(0, Array.IndexOf(updatedQualities, BaselineTemporalQuality));
        upscalingIndex = selectedFsr1 && (updatedCapabilities.SpatialUpscalingAvailable || appliedOptions.EffectiveUpscaling.Mode == ViewUpscalingMode.Fsr1 || baseline.EffectiveUpscaling.Mode == ViewUpscalingMode.Fsr1)
            ? 1 : 0;

        NotifyCapabilitiesUpdated();
        if (resetAa) Changed(nameof(AntialiasingIndex));
        if (resetSpatial) Changed(nameof(SpatialIndex));
        if (resetScale) Changed(nameof(RenderScale));
    }

    private void NotifyCapabilitiesUpdated()
    {
        refreshingLocalization = true;
        try
        {
            Changed(nameof(GiModes));
            Changed(nameof(TemporalModes));
            Changed(nameof(TemporalQualities));
            Changed(nameof(UpscalingModes));
        }
        finally { refreshingLocalization = false; }

        Changed(nameof(IsProbingCapabilities));
        Changed(nameof(CapabilitiesReady));
        Changed(nameof(CapabilityHint));
        Changed(nameof(GiIndex));
        Changed(nameof(TemporalIndex));
        Changed(nameof(TemporalQualityIndex));
        Changed(nameof(UpscalingIndex));
        RefreshDerived();
    }

    public bool TryCreate(out ViewQualityOptions? result) => TryBuildDraft(out result, validateCompatibility: true);

    private bool TryBuildDraft(out ViewQualityOptions? result, bool validateCompatibility)
    {
        result = null;
        try
        {
            bool pathTracing = CurrentPipelineMode == RenderPipelineMode.PathTracing;
            if (validateCompatibility)
            {
                if (!pathTracing && (giIndex < 0 || giIndex >= giValues.Length || (!isProbingCapabilities && !GiAvailable(giValues[giIndex]))))
                    throw Error("请选择当前设备可用的 GI 模式。");
                if (!pathTracing && (temporalIndex < 0 || temporalIndex >= temporalValues.Length || (!isProbingCapabilities && !TemporalAvailable(CurrentTemporalMode))))
                    throw Error("请选择当前设备可用的时域重建模式。");
                if (!pathTracing && !IsTemporal && (UpscalingIndex < 0 || UpscalingIndex > 1 || (!isProbingCapabilities && UpscalingIndex == 1 && !capabilities.SpatialUpscalingAvailable)))
                    throw Error("请选择当前设备可用的空间超分模式。");
            }

            var gi = pathTracing
                ? RayGiOptions.Off
                : baseline.EffectiveGi with { Mode = CurrentGiMode, PreviewAcceleration = PreviewGiAcceleration };
            if (!pathTracing && CurrentGiMode != LightingMode.Legacy)
            {
                if (validateCompatibility)
                {
                    decimal samples = Number(GiSamples, 1, 1024, "每像素采样");
                    if (decimal.Truncate(samples) != samples) throw Error("{0}需要整数。", Label("每像素采样"));
                    decimal seedDec = Number(GiSeed, 0, uint.MaxValue, "Mda.Text.Preview.GiSeedLabel");
                    if (decimal.Truncate(seedDec) != seedDec) throw Error("{0}需要整数。", Label("Mda.Text.Preview.GiSeedLabel"));
                    var composition = Choice<RayGiComposition>(GiCompositionIndex, "受光方式");
                    float maxRay = FloatNumber(GiMaxRayDistance, 0.001m, 1000000m, "Mda.Text.Preview.GiMaxRayDistanceLabel", gi.MaxRayDistance);
                    float rayEps = FloatNumber(GiRayEpsilon, 0.00001m, 1000m, "Mda.Text.Preview.GiRayEpsilonLabel", gi.RayEpsilon);
                    float occStrength = FloatNumber(GiOcclusionStrength, 0m, 1m, "Mda.Text.Preview.GiOcclusionStrengthLabel", gi.OcclusionStrength);
                    float occRadius = FloatNumber(GiOcclusionRadius, 0.0001m, 1000m, "Mda.Text.Preview.GiOcclusionRadiusLabel", gi.OcclusionRadius);
                    float directScale = FloatNumber(GiDirectScale, 0m, 4m, "Mda.Text.Preview.GiDirectScaleLabel", gi.DirectScale);
                    gi = gi with
                    {
                        Strength = FloatNumber(GiStrength, 0, 100, "GI 强度", gi.Strength),
                        SamplesPerPixel = (int)samples,
                        Seed = (uint)seedDec,
                        MaxRayDistance = maxRay,
                        RayEpsilon = rayEps,
                        DirectScale = directScale,
                        OcclusionStrength = occStrength,
                        OcclusionRadius = occRadius,
                        Composition = composition,
                        Denoiser = composition == RayGiComposition.ToonPalette ? Choice<RayGiDenoiser>(GiDenoiserIndex, "GI 降噪") : RayGiDenoiser.Off,
                        ToonResponse = composition == RayGiComposition.ToonPalette ? Choice<RayGiToonResponse>(GiToonResponseIndex, "Mda.Text.Preview.GiToonResponseLabel") : RayGiToonResponse.Continuous
                    };
                }
                else
                {
                    var composition = Enum.IsDefined(typeof(RayGiComposition), GiCompositionIndex) ? (RayGiComposition)GiCompositionIndex : gi.Composition;
                    gi = gi with
                    {
                        Strength = (float)(giStrength ?? (decimal)gi.Strength),
                        SamplesPerPixel = (int)(giSamples ?? gi.SamplesPerPixel),
                        Seed = (uint)Math.Clamp(giSeed ?? gi.Seed, 0m, uint.MaxValue),
                        MaxRayDistance = (float)(giMaxRayDistance ?? (decimal)gi.MaxRayDistance),
                        RayEpsilon = (float)(giRayEpsilon ?? (decimal)gi.RayEpsilon),
                        DirectScale = (float)(giDirectScale ?? (decimal)gi.DirectScale),
                        OcclusionStrength = (float)(giOcclusionStrength ?? (decimal)gi.OcclusionStrength),
                        OcclusionRadius = (float)(giOcclusionRadius ?? (decimal)gi.OcclusionRadius),
                        Composition = composition,
                        Denoiser = composition == RayGiComposition.ToonPalette && Enum.IsDefined(typeof(RayGiDenoiser), GiDenoiserIndex) ? (RayGiDenoiser)GiDenoiserIndex : RayGiDenoiser.Off,
                        ToonResponse = composition == RayGiComposition.ToonPalette && Enum.IsDefined(typeof(RayGiToonResponse), GiToonResponseIndex) ? (RayGiToonResponse)GiToonResponseIndex : RayGiToonResponse.Continuous
                    };
                }
            }

            var temporal = pathTracing
                ? ViewTemporalUpscalingOptions.Off
                : baseline.EffectiveTemporalUpscaling with { Mode = CurrentTemporalMode };
            if (!pathTracing && IsTemporal)
            {
                int[] values = CurrentTemporalQualityValues;
                if (validateCompatibility && (TemporalQualityIndex < 0 || TemporalQualityIndex >= values.Length || (!isProbingCapabilities && !TemporalQualityAvailable(values[TemporalQualityIndex]))))
                    throw Error("请选择当前设备可用的重建画质。");
                int value = TemporalQualityIndex >= 0 && TemporalQualityIndex < values.Length ? values[TemporalQualityIndex] : BaselineTemporalQuality;
                temporal = CurrentTemporalMode switch
                { ViewTemporalUpscalingMode.XeSs => temporal with { XeSsQuality = (ViewXeSsQuality)value },
                  _ => temporal with { QualityPreset = (ViewTemporalQualityPreset)value } };
            }

            var upscaling = pathTracing
                ? ViewUpscalingOptions.Off
                : baseline.EffectiveUpscaling with { Mode = IsFsr1 ? ViewUpscalingMode.Fsr1 : ViewUpscalingMode.Off };
            if (!pathTracing && IsFsr1)
            {
                upscaling = upscaling with
                {
                    QualityPreset = validateCompatibility ? Choice<ViewFsr1QualityPreset>(Fsr1QualityIndex, "画质") : (ViewFsr1QualityPreset)Math.Clamp(Fsr1QualityIndex, 0, 3),
                    EnableRcas = RcasEnabled,
                    RcasSharpness = RcasEnabled && validateCompatibility
                        ? FloatNumber(RcasSharpness, 0, 2, "锐化衰减", upscaling.RcasSharpness)
                        : RcasEnabled ? (float)(rcasSharpness ?? (decimal)upscaling.RcasSharpness) : upscaling.RcasSharpness
                };
            }

            var sharpening = baseline.EffectiveSharpening with
            {
                Enabled = StandaloneRcasEnabled,
                Sharpness = StandaloneRcasEnabled && validateCompatibility
                    ? FloatNumber(StandaloneRcasSharpness, 0, 2, "Mda.Text.Preview.StandaloneSharpeningAmount", baseline.EffectiveSharpening.Sharpness)
                    : (float)(standaloneRcasSharpness ?? (decimal)baseline.EffectiveSharpening.Sharpness)
            };

            var diffusion = baseline.EffectiveDiffusion with
            {
                Enabled = DiffusionEnabled,
                Strength = DiffusionEnabled && validateCompatibility
                    ? FloatNumber(DiffusionStrength, 0, 1, "柔光强度", baseline.EffectiveDiffusion.Strength)
                    : (float)(diffusionStrength ?? (decimal)baseline.EffectiveDiffusion.Strength),
                Extent = DiffusionEnabled && validateCompatibility
                    ? FloatNumber(DiffusionExtent, 0, .01m, "柔光范围", baseline.EffectiveDiffusion.Extent)
                    : (float)(diffusionExtent ?? (decimal)baseline.EffectiveDiffusion.Extent)
            };

            int shadowRes = shadowResolutionIndex >= 0 && shadowResolutionIndex < ShadowResolutions.Length ? ShadowResolutions[shadowResolutionIndex] : 2048;
            var shadowFilter = CurrentShadowFilter;
            var shadowSampling = shadowFilter == ShadowFilterMode.Point ? OriginalTextureSampling.PointClamp : OriginalTextureSampling.LinearClamp;
            var shadow = new ViewShadowOptions(shadowRes, shadowSampling);
            float resolvedShadowSoftness = ShadowFilterIndex == 2 && validateCompatibility && !pathTracing && shadowRes > 0
                ? FloatNumber(ShadowSoftness, 0m, 4m, "Mda.Text.Preview.ShadowSoftnessLabel", baseline.EffectiveShadowSoftness)
                : (float)(shadowSoftness ?? (decimal)baseline.EffectiveShadowSoftness);

            var ssao = baseline.EffectiveScreenSpaceAo with
            {
                Enabled = SsaoEnabled,
                Strength = SsaoEnabled && validateCompatibility && !pathTracing
                    ? FloatNumber(SsaoStrength, 0m, 1m, "Mda.Text.Preview.SsaoStrengthLabel", baseline.EffectiveScreenSpaceAo.Strength)
                    : (float)(ssaoStrength ?? (decimal)baseline.EffectiveScreenSpaceAo.Strength),
                Radius = SsaoEnabled && validateCompatibility && !pathTracing
                    ? FloatNumber(SsaoRadius, 0.1m, 8m, "Mda.Text.Preview.SsaoRadiusLabel", baseline.EffectiveScreenSpaceAo.Radius)
                    : (float)(ssaoRadius ?? (decimal)baseline.EffectiveScreenSpaceAo.Radius),
                SampleCount = CurrentSsaoSampleCount
            };

            var pathTracingOptions = baseline.EffectivePathTracing;
            if (pathTracing || hasExplicitPathTracing)
            {
                int spp = validateCompatibility && pathTracing
                    ? WholeNumber(PtSamplesPerFrame, 1, 64, "Mda.Text.Preview.PtSamplesPerFrameLabel")
                    : Math.Clamp((int)(ptSamplesPerFrame ?? pathTracingOptions.SamplesPerFrame), 1, 64);
                int bounces = validateCompatibility && pathTracing
                    ? WholeNumber(PtMaxBounces, 1, 8, "Mda.Text.Preview.PtMaxBouncesLabel")
                    : Math.Clamp((int)(ptMaxBounces ?? pathTracingOptions.MaxBounces), 1, 8);
                int maxAccum = validateCompatibility && pathTracing && PtProgressiveAccumulation
                    ? WholeNumber(PtMaxAccumulatedFrames, 1, 4096, "Mda.Text.Preview.PtMaxAccumulatedFramesLabel")
                    : Math.Clamp((int)(ptMaxAccumulatedFrames ?? pathTracingOptions.MaxAccumulatedFrames), 1, 4096);
                int interactiveSpp = validateCompatibility && pathTracing
                    ? WholeNumber(PtInteractiveSamplesPerFrame, 1, 16, "Mda.Text.Preview.PtInteractiveSamplesLabel")
                    : Math.Clamp((int)(ptInteractiveSamplesPerFrame ?? pathTracingOptions.InteractiveSamplesPerFrame), 1, 16);
                float firefly = validateCompatibility && pathTracing
                    ? FloatNumber(PtFireflyClamp, 1m, 1000m, "Mda.Text.Preview.PtFireflyClampLabel", pathTracingOptions.FireflyClamp)
                    : Math.Clamp((float)(ptFireflyClamp ?? (decimal)pathTracingOptions.FireflyClamp), 1f, 1000f);
                var denoiser = Enum.IsDefined(typeof(RayGiDenoiser), ptDenoiserIndex) ? (RayGiDenoiser)ptDenoiserIndex : pathTracingOptions.Denoiser;
                pathTracingOptions = pathTracingOptions with
                {
                    ShadingMode = CurrentPtShadingMode,
                    SamplesPerFrame = spp,
                    MaxBounces = bounces,
                    ProgressiveAccumulation = PtProgressiveAccumulation,
                    MaxAccumulatedFrames = maxAccum,
                    InteractiveSamplesPerFrame = interactiveSpp,
                    FireflyClamp = firefly,
                    Denoiser = denoiser,
                    UseHardwareRayTracing = PtUseHardwareRayTracing
                };
            }

            bool isModernV2 = CurrentPipelineMode == RenderPipelineMode.ModernV2;
            var modernV2Options = baseline.EffectiveModernV2;
            if (isModernV2 || hasExplicitModernV2)
            {
                float expEv = validateCompatibility && isModernV2
                    ? FloatNumber(V2ExposureEv, -8m, 8m, "Mda.Text.Preview.V2ExposureEvLabel", modernV2Options.ExposureEv)
                    : Math.Clamp((float)(v2ExposureEv ?? (decimal)modernV2Options.ExposureEv), -8f, 8f);
                float fbStrength = validateCompatibility && isModernV2
                    ? FloatNumber(V2LightingFeedbackStrength, 0m, 2m, "Mda.Text.Preview.V2LightingFeedbackLabel", modernV2Options.LightingFeedbackStrength)
                    : Math.Clamp((float)(v2LightingFeedbackStrength ?? (decimal)modernV2Options.LightingFeedbackStrength), 0f, 2f);
                float hairStrength = V2HairOnFaceShadow && validateCompatibility && isModernV2
                    ? FloatNumber(V2HairOnFaceShadowStrength, 0m, 1m, "Mda.Text.Preview.V2HairOnFaceStrengthLabel", modernV2Options.HairOnFaceShadowStrength)
                    : Math.Clamp((float)(v2HairOnFaceShadowStrength ?? (decimal)modernV2Options.HairOnFaceShadowStrength), 0f, 1f);
                float eyeOpacity = V2EyeOverHairStencil && validateCompatibility && isModernV2
                    ? FloatNumber(V2EyeOverHairOpacity, 0m, 1m, "Mda.Text.Preview.V2EyeOverHairOpacityLabel", modernV2Options.EyeOverHairOpacity)
                    : Math.Clamp((float)(v2EyeOverHairOpacity ?? (decimal)modernV2Options.EyeOverHairOpacity), 0f, 1f);
                float contactStrength = V2ContactShadow && validateCompatibility && isModernV2
                    ? FloatNumber(V2ContactShadowStrength, 0m, 1m, "Mda.Text.Preview.V2ContactShadowStrengthLabel", modernV2Options.ContactShadowStrength)
                    : Math.Clamp((float)(v2ContactShadowStrength ?? (decimal)modernV2Options.ContactShadowStrength), 0f, 1f);
                modernV2Options = modernV2Options with
                {
                    ToneMapping = CurrentV2ToneMapping,
                    ExposureEv = expEv,
                    LightingFeedbackStrength = fbStrength,
                    HairOnFaceShadow = V2HairOnFaceShadow,
                    HairOnFaceShadowStrength = hairStrength,
                    EyeOverHairStencil = V2EyeOverHairStencil,
                    EyeOverHairOpacity = eyeOpacity,
                    ContactShadow = V2ContactShadow,
                    ContactShadowStrength = contactStrength,
                    PerCharacterShadow = V2PerCharacterShadow,
                    SceneCsm = V2SceneCsm,
                    SphereNormalFace = V2SphereNormalFace,
                    SmoothNormalOutline = V2SmoothNormalOutline,
                    CharacterMipmaps = V2CharacterMipmaps,
                    ChromaticAmbientTintStrength = validateCompatibility && isModernV2
                        ? FloatNumber(V2ChromaticAmbientTintStrength, 0m, 1m, "Mda.Text.Preview.V2ChromaticAmbientTintLabel", modernV2Options.ChromaticAmbientTintStrength)
                        : Math.Clamp((float)(v2ChromaticAmbientTintStrength ?? (decimal)modernV2Options.ChromaticAmbientTintStrength), 0f, 1f),
                    AmbientFloorConvergence = validateCompatibility && isModernV2
                        ? FloatNumber(V2AmbientFloorConvergence, 0m, 1m, "Mda.Text.Preview.V2AmbientFloorConvergenceLabel", modernV2Options.AmbientFloorConvergence)
                        : Math.Clamp((float)(v2AmbientFloorConvergence ?? (decimal)modernV2Options.AmbientFloorConvergence), 0f, 1f),
                    DarkSceneAmbientFloor = validateCompatibility && isModernV2
                        ? FloatNumber(V2DarkSceneAmbientFloor, 0m, 0.5m, "Mda.Text.Preview.V2DarkSceneAmbientFloorLabel", modernV2Options.DarkSceneAmbientFloor)
                        : Math.Clamp((float)(v2DarkSceneAmbientFloor ?? (decimal)modernV2Options.DarkSceneAmbientFloor), 0f, 0.5f),
                    RimStrength = validateCompatibility && isModernV2
                        ? FloatNumber(V2RimStrength, 0m, 2m, "Mda.Text.Preview.V2RimStrengthLabel", modernV2Options.RimStrength)
                        : Math.Clamp((float)(v2RimStrength ?? (decimal)modernV2Options.RimStrength), 0f, 2f),
                    TerminatorWarmBandStrength = validateCompatibility && isModernV2
                        ? FloatNumber(V2TerminatorWarmBandStrength, 0m, 1m, "Mda.Text.Preview.V2TerminatorWarmBandLabel", modernV2Options.TerminatorWarmBandStrength)
                        : Math.Clamp((float)(v2TerminatorWarmBandStrength ?? (decimal)modernV2Options.TerminatorWarmBandStrength), 0f, 1f),
                    ShadowHueShift = validateCompatibility && isModernV2
                        ? FloatNumber(V2ShadowHueShift, -0.5m, 0.5m, "Mda.Text.Preview.V2ShadowHueShiftLabel", modernV2Options.ShadowHueShift)
                        : Math.Clamp((float)(v2ShadowHueShift ?? (decimal)modernV2Options.ShadowHueShift), -0.5f, 0.5f),
                    HairAnisotropicSpecularStrength = validateCompatibility && isModernV2
                        ? FloatNumber(V2HairAnisotropicSpecularStrength, 0m, 2m, "Mda.Text.Preview.V2HairAnisotropicSpecularLabel", modernV2Options.HairAnisotropicSpecularStrength)
                        : Math.Clamp((float)(v2HairAnisotropicSpecularStrength ?? (decimal)modernV2Options.HairAnisotropicSpecularStrength), 0f, 2f),
                    EnableToonMultiLightBanding = V2EnableToonMultiLightBanding,
                    MultiLightMaxContribution = validateCompatibility && isModernV2
                        ? FloatNumber(V2MultiLightMaxContribution, 0m, 4m, "Mda.Text.Preview.V2MultiLightMaxContributionLabel", modernV2Options.MultiLightMaxContribution)
                        : Math.Clamp((float)(v2MultiLightMaxContribution ?? (decimal)modernV2Options.MultiLightMaxContribution), 0f, 4f)
                };
            }

            var bloom = baseline.EffectiveBloom with
            {
                Enabled = BloomEnabled,
                Threshold = BloomEnabled && validateCompatibility
                    ? FloatNumber(BloomThreshold, 0.01m, 20m, "Mda.Text.Preview.BloomThresholdLabel", baseline.EffectiveBloom.Threshold)
                    : Math.Clamp((float)(bloomThreshold ?? (decimal)baseline.EffectiveBloom.Threshold), 0.01f, 20f),
                Intensity = BloomEnabled && validateCompatibility
                    ? FloatNumber(BloomIntensity, 0m, 4m, "Mda.Text.Preview.BloomIntensityLabel", baseline.EffectiveBloom.Intensity)
                    : Math.Clamp((float)(bloomIntensity ?? (decimal)baseline.EffectiveBloom.Intensity), 0f, 4f),
                Scatter = BloomEnabled && validateCompatibility
                    ? FloatNumber(BloomScatter, 0m, 1m, "Mda.Text.Preview.BloomScatterLabel", baseline.EffectiveBloom.Scatter)
                    : Math.Clamp((float)(bloomScatter ?? (decimal)baseline.EffectiveBloom.Scatter), 0f, 1f)
            };

            var autoEmissive = baseline.EffectiveAutoEmissive with
            {
                Enabled = AutoEmissiveEnabled,
                Intensity = AutoEmissiveEnabled && validateCompatibility
                    ? FloatNumber(AutoEmissiveIntensity, 0m, 20m, "Mda.Text.Preview.AutoEmissiveIntensityLabel", baseline.EffectiveAutoEmissive.Intensity)
                    : Math.Clamp((float)(autoEmissiveIntensity ?? (decimal)baseline.EffectiveAutoEmissive.Intensity), 0f, 20f),
                Threshold = AutoEmissiveEnabled && validateCompatibility
                    ? FloatNumber(AutoEmissiveThreshold, 0.05m, 1m, "Mda.Text.Preview.AutoEmissiveThresholdLabel", baseline.EffectiveAutoEmissive.Threshold)
                    : Math.Clamp((float)(autoEmissiveThreshold ?? (decimal)baseline.EffectiveAutoEmissive.Threshold), 0.05f, 1f)
            };

            float resolvedRenderScale = validateCompatibility && !pathTracing
                ? FloatNumber(RenderScale, 0.5m, 1.5m, "Mda.Text.Preview.RenderScaleLabel", baseline.RenderScale)
                : pathTracing ? 1f : (float)(renderScale ?? (decimal)baseline.RenderScale);
            float resolvedOutlineScale = PreviewOutlineEnabled && validateCompatibility
                ? FloatNumber(PreviewOutlineWidthScale, 0m, 4m, "Mda.Text.Preview.PreviewOutlineWidthScaleLabel", baseline.PreviewOutlineWidthScale)
                : (float)(previewOutlineWidthScale ?? (decimal)baseline.PreviewOutlineWidthScale);

            FrameAntialiasing? resolvedAa = pathTracing || IsTemporal
                ? FrameAntialiasing.Off
                : CurrentAntialiasing;
            int? resolvedSpatial = pathTracing || IsTemporal
                ? 1
                : SpatialIndex == 0
                    ? null
                    : SpatialIndex > 0 && SpatialIndex <= SampleValues.Length
                        ? SampleValues[SpatialIndex - 1]
                        : throw Error("请选择 SSAA 采样数。");

            var quality = baseline with
            {
                Gi = gi == baseline.EffectiveGi ? baseline.Gi : gi,
                TemporalUpscaling = temporal == baseline.EffectiveTemporalUpscaling ? baseline.TemporalUpscaling : temporal,
                Upscaling = upscaling == baseline.EffectiveUpscaling ? baseline.Upscaling : upscaling,
                Antialiasing = resolvedAa,
                SmaaQuality = SmaaIndex == 0 ? null : Choice<SmaaQuality>(SmaaIndex - 1, "SMAA 质量"),
                SpatialSamples = resolvedSpatial,
                SurfaceOrder = SurfaceOrderIndex switch { 0 => SurfaceDrawOrder.OpaqueFirst, 1 => SurfaceDrawOrder.Original, _ => throw Error("Mda.Text.SurfaceOrder.Invalid") },
                PipelineMode = CurrentPipelineMode,
                PathTracing = (hasExplicitPathTracing || pathTracing) && pathTracingOptions != baseline.EffectivePathTracing
                    ? pathTracingOptions
                    : (pathTracing && baseline.PathTracing is null ? pathTracingOptions : baseline.PathTracing),
                ModernV2 = (hasExplicitModernV2 || isModernV2) && modernV2Options != baseline.EffectiveModernV2
                    ? modernV2Options
                    : (isModernV2 && baseline.ModernV2 is null ? modernV2Options : baseline.ModernV2),
                Diffusion = diffusion == baseline.EffectiveDiffusion ? baseline.Diffusion : diffusion,
                Bloom = (hasExplicitBloom || bloom != baseline.EffectiveBloom) ? bloom : baseline.Bloom,
                AutoEmissive = (hasExplicitAutoEmissive || autoEmissive != baseline.EffectiveAutoEmissive) ? autoEmissive : baseline.AutoEmissive,
                Sharpening = (hasExplicitSharpening || sharpening != baseline.EffectiveSharpening) ? sharpening : baseline.Sharpening,
                AnisotropicFiltering = (hasExplicitAnisotropicFiltering || CurrentAnisotropicFiltering != baseline.EffectiveAnisotropicFiltering)
                    ? CurrentAnisotropicFiltering
                    : baseline.AnisotropicFiltering,
                Shadow = (hasExplicitShadow || shadowRes != baseline.EffectiveShadow.Resolution) ? shadow : baseline.Shadow,
                ShadowFilter = (hasExplicitShadowFilter || (baseline.ShadowFilter is { } bsf && bsf != shadowFilter) || shadowFilter == ShadowFilterMode.PcfSoft)
                    ? shadowFilter
                    : baseline.ShadowFilter,
                ShadowSoftness = (hasExplicitShadowSoftness || resolvedShadowSoftness != baseline.EffectiveShadowSoftness)
                    ? resolvedShadowSoftness
                    : baseline.ShadowSoftness,
                ScreenSpaceAo = (hasExplicitSsao || ssao != baseline.EffectiveScreenSpaceAo) ? ssao : baseline.ScreenSpaceAo,
                UseEnvironmentMipmaps = UseEnvironmentMipmaps,
                AdaptiveVramSampling = AdaptiveVramSampling,
                RenderScale = resolvedRenderScale,
                PreviewOutlineEnabled = PreviewOutlineEnabled,
                PreviewOutlineWidthScale = resolvedOutlineScale
            };

            if (validateCompatibility)
            {
                var report = ViewQualityCompatibility.Evaluate(quality);
                if (!report.IsValid)
                    throw Error(report.Issues[0].LocalizationKey);
                quality.Validate();
                SetValidationMessage("");
            }

            result = quality;
            return true;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or OverflowException)
        {
            if (validateCompatibility)
            {
                validationError = error is EditorLocalizedArgumentException ? error : Error("配置未通过检查，请调整画质选项。");
                Changed(nameof(ValidationMessage)); Changed(nameof(HasValidationMessage));
            }
            return false;
        }
    }

    private static int WholeNumber(decimal? value, int minimum, int maximum, string label)
    {
        decimal number = Number(value, minimum, maximum, label);
        if (decimal.Truncate(number) != number)
            throw Error("{0}需要整数。", Label(label));
        return (int)number;
    }

    private static decimal Number(decimal? value, decimal minimum, decimal maximum, string label) => value is { } number && number >= minimum && number <= maximum
        ? number : throw Error("{0}应为 {1}–{2}。", Label(label), minimum, maximum);
    private static float FloatNumber(decimal? value, decimal minimum, decimal maximum, string label, float original)
    {
        decimal number = Number(value, minimum, maximum, label);
        return number == (decimal)original ? original : (float)number;
    }
    private static T Choice<T>(int index, string label) where T : struct, Enum => Enum.IsDefined(typeof(T), index)
        ? (T)Enum.ToObject(typeof(T), index) : throw Error("请选择{0}。", Label(label));
    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (refreshingLocalization || EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value; Changed(name);
        RefreshDerived();
        return true;
    }
    private void RefreshDerived()
    {
        foreach (string property in DerivedProperties) Changed(property);
    }

    private void Changed(string? name) => PropertyChanged?.Invoke(this, new(name));
    private void RefreshLocalization()
    {
        foreach (var choice in SurfaceOrders) choice.RefreshLocalization();
        refreshingLocalization = true;
        try { Changed(null); }
        finally { refreshingLocalization = false; }
        foreach (string name in IndexProperties) Changed(name);
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}
