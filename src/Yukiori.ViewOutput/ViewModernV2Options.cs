// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Core;

namespace Yukiori.ViewOutput;

/// <summary>GPU-neutral per-view configuration for <see cref="RenderPipelineMode.ModernV2"/>:
/// color-preserving tone mapping, exposure, scene lighting feedback, and four-layer anime shadow/detail toggles.</summary>
public sealed record ViewModernV2Options(
    ModernV2ToneMappingMode ToneMapping = ModernV2ToneMappingMode.GtUchimura,
    float ExposureEv = 0f,
    float LightingFeedbackStrength = 1.0f,
    bool HairOnFaceShadow = true,
    float HairOnFaceShadowStrength = 0.85f,
    bool EyeOverHairStencil = true,
    float EyeOverHairOpacity = 0.45f,
    bool ContactShadow = true,
    float ContactShadowStrength = 0.48f,
    bool PerCharacterShadow = true,
    bool SceneCsm = true,
    bool SphereNormalFace = true,
    bool SmoothNormalOutline = true,
    bool CharacterMipmaps = true,
    float ChromaticAmbientTintStrength = 0.45f,
    float AmbientFloorConvergence = 0.65f,
    float DarkSceneAmbientFloor = 0.06f,
    float RimStrength = 0.35f,
    float TerminatorWarmBandStrength = 0.18f,
    float ShadowHueShift = 0.08f,
    float HairAnisotropicSpecularStrength = 0.35f,
    bool EnableToonMultiLightBanding = true,
    float MultiLightMaxContribution = 0.85f)
{
    public static ViewModernV2Options Default { get; } = new();

    public void Validate()
    {
        if (!Enum.IsDefined(ToneMapping))
            throw new ArgumentOutOfRangeException(nameof(ToneMapping), "Unknown Modern V2 tone mapping mode.");
        if (!float.IsFinite(ExposureEv) || ExposureEv is < -8f or > 8f)
            throw new ArgumentOutOfRangeException(nameof(ExposureEv), "ExposureEv must be finite and between -8 and 8.");
        if (!float.IsFinite(LightingFeedbackStrength) || LightingFeedbackStrength is < 0f or > 2f)
            throw new ArgumentOutOfRangeException(nameof(LightingFeedbackStrength), "LightingFeedbackStrength must be finite and between 0 and 2.");
        if (!float.IsFinite(HairOnFaceShadowStrength) || HairOnFaceShadowStrength is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(HairOnFaceShadowStrength), "HairOnFaceShadowStrength must be finite and between 0 and 1.");
        if (!float.IsFinite(EyeOverHairOpacity) || EyeOverHairOpacity is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(EyeOverHairOpacity), "EyeOverHairOpacity must be finite and between 0 and 1.");
        if (!float.IsFinite(ContactShadowStrength) || ContactShadowStrength is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(ContactShadowStrength), "ContactShadowStrength must be finite and between 0 and 1.");
        if (!float.IsFinite(ChromaticAmbientTintStrength) || ChromaticAmbientTintStrength is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(ChromaticAmbientTintStrength), "ChromaticAmbientTintStrength must be finite and between 0 and 1.");
        if (!float.IsFinite(AmbientFloorConvergence) || AmbientFloorConvergence is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(AmbientFloorConvergence), "AmbientFloorConvergence must be finite and between 0 and 1.");
        if (!float.IsFinite(DarkSceneAmbientFloor) || DarkSceneAmbientFloor is < 0f or > 0.5f)
            throw new ArgumentOutOfRangeException(nameof(DarkSceneAmbientFloor), "DarkSceneAmbientFloor must be finite and between 0 and 0.5.");
        if (!float.IsFinite(RimStrength) || RimStrength is < 0f or > 2f)
            throw new ArgumentOutOfRangeException(nameof(RimStrength), "RimStrength must be finite and between 0 and 2.");
        if (!float.IsFinite(TerminatorWarmBandStrength) || TerminatorWarmBandStrength is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(TerminatorWarmBandStrength), "TerminatorWarmBandStrength must be finite and between 0 and 1.");
        if (!float.IsFinite(ShadowHueShift) || ShadowHueShift is < -0.5f or > 0.5f)
            throw new ArgumentOutOfRangeException(nameof(ShadowHueShift), "ShadowHueShift must be finite and between -0.5 and 0.5.");
        if (!float.IsFinite(HairAnisotropicSpecularStrength) || HairAnisotropicSpecularStrength is < 0f or > 2f)
            throw new ArgumentOutOfRangeException(nameof(HairAnisotropicSpecularStrength), "HairAnisotropicSpecularStrength must be finite and between 0 and 2.");
        if (!float.IsFinite(MultiLightMaxContribution) || MultiLightMaxContribution is < 0f or > 4f)
            throw new ArgumentOutOfRangeException(nameof(MultiLightMaxContribution), "MultiLightMaxContribution must be finite and between 0 and 4.");
    }

    /// <summary>Projects these neutral view options onto <see cref="ModernV2Options"/> for frame execution.</summary>
    public ModernV2Options ToCoreOptions(ViewShadowOptions? shadowOverride = null, float? shadowSoftnessOverride = null)
    {
        Validate();
        bool shadowsDisabled = shadowOverride is { Resolution: 0 };
        int shadowRes = shadowOverride is { Resolution: > 0 } s
            ? Math.Clamp(s.Resolution, 256, 4096)
            : ModernV2ShadowOptions.Default.PerCharacterShadowResolution;
        float softness = shadowSoftnessOverride is { } ss && float.IsFinite(ss)
            ? Math.Clamp(ss, 0f, 4f)
            : ModernV2ShadowOptions.Default.ShadowSoftness;

        var shadow = new ModernV2ShadowOptions(
            EnablePerCharacterShadow: PerCharacterShadow && !shadowsDisabled,
            PerCharacterShadowResolution: shadowRes,
            ShadowSoftness: softness,
            EnableSceneCsm: SceneCsm && !shadowsDisabled,
            SceneCsmResolution: shadowRes,
            EnableHairOnFaceShadow: HairOnFaceShadow,
            HairOnFaceShadowStrength: HairOnFaceShadowStrength,
            EnableSphereNormalFace: SphereNormalFace,
            EnableContactShadow: ContactShadow,
            ContactShadowStrength: ContactShadowStrength);

        var fbDefaults = ModernV2LightingFeedbackOptions.Default;
        var feedback = new ModernV2LightingFeedbackOptions(
            ChromaticAmbientTintStrength: Math.Clamp(ChromaticAmbientTintStrength * LightingFeedbackStrength, 0f, 1f),
            AmbientClampMaxBrightness: fbDefaults.AmbientClampMaxBrightness,
            AmbientMaxSaturation: fbDefaults.AmbientMaxSaturation,
            RimStrength: Math.Clamp(RimStrength * LightingFeedbackStrength, 0f, 2f),
            RimEdge: fbDefaults.RimEdge,
            AmbientFloorConvergence: AmbientFloorConvergence,
            DarkSceneAmbientFloor: DarkSceneAmbientFloor,
            EnableToonMultiLightBanding: EnableToonMultiLightBanding,
            MultiLightBands: fbDefaults.MultiLightBands,
            MultiLightMaxContribution: MultiLightMaxContribution,
            TerminatorWarmBandStrength: Math.Clamp(TerminatorWarmBandStrength * LightingFeedbackStrength, 0f, 1f),
            ShadowHueShift: ShadowHueShift,
            HairAnisotropicSpecularStrength: Math.Clamp(HairAnisotropicSpecularStrength * LightingFeedbackStrength, 0f, 2f))
        {
            // SurfaceResponse already fades the whole surface below 1. Only boost the
            // reflection gain above 1 so that the view slider never attenuates it twice.
            CharacterSpecularIblStrength = LightingFeedbackStrength == 0f
                ? 0f : Math.Max(fbDefaults.CharacterSpecularIblStrength, LightingFeedbackStrength),
            SurfaceResponse = Math.Min(LightingFeedbackStrength, 1f),
        };

        var features = new ModernV2FeatureOptions(
            EnableEyeOverHairStencil: EyeOverHairStencil,
            EyeOverHairOpacity: EyeOverHairOpacity,
            EnableCharacterMipmaps: CharacterMipmaps,
            EnableSmoothNormalOutline: SmoothNormalOutline);

        var core = new ModernV2Options(ToneMapping, ExposureEv, shadow, feedback, features);
        core.Validate();
        return core;
    }
}
