// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Core;

/// <summary>Color-preserving tone mapping operator for the Modern V2 linear HDR pipeline.
/// Defaults to <see cref="GtUchimura"/> to preserve saturated anime/cel-shaded colors without ACES hue skew.</summary>
public enum ModernV2ToneMappingMode
{
    None = 0,
    GtUchimura = 1,
    PbrNeutral = 2,
    AgX = 3,
}

/// <summary>Modern V2 four-layer anime shadow configuration: Per-Character Shadow Map (PCSM),
/// decoupled scene CSM, screen-space hair-on-face shadow, sphere-normal face blend, and contact shadow.</summary>
public sealed record ModernV2ShadowOptions(
    bool EnablePerCharacterShadow = true,
    int PerCharacterShadowResolution = 2048,
    int MaxFocusedCharacters = 4,
    float NormalOffsetBias = 0.015f,
    float ShadowSoftness = 1.0f,
    bool EnableSceneCsm = true,
    int SceneCsmCascadeCount = 3,
    int SceneCsmResolution = 2048,
    float SceneCsmMaxDistance = 120f,
    float SceneCsmSplitLambda = 0.65f,
    bool EnableHairOnFaceShadow = true,
    float HairOnFaceShadowStrength = 0.85f,
    float HairOnFaceShadowOffset = 0.24f,
    float HairOnFaceDepthThickness = 0.95f,
    bool EnableSphereNormalFace = true,
    float SphereNormalFaceStrength = 0.94f,
    bool EnableContactShadow = true,
    float ContactShadowStrength = 0.62f,
    float ContactShadowLength = 0.55f)
{
    public static ModernV2ShadowOptions Default { get; } = new();

    public void Validate()
    {
        if (!IsValidShadowResolution(PerCharacterShadowResolution))
            throw new ArgumentOutOfRangeException(nameof(PerCharacterShadowResolution), "PCSM resolution must be 256, 512, 1024, 2048, or 4096.");
        if (MaxFocusedCharacters is < 1 or > 8)
            throw new ArgumentOutOfRangeException(nameof(MaxFocusedCharacters), "MaxFocusedCharacters must be between 1 and 8.");
        if (!float.IsFinite(NormalOffsetBias) || NormalOffsetBias is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(NormalOffsetBias), "NormalOffsetBias must be finite and between 0 and 1.");
        if (!float.IsFinite(ShadowSoftness) || ShadowSoftness is < 0f or > 4f)
            throw new ArgumentOutOfRangeException(nameof(ShadowSoftness), "ShadowSoftness must be finite and between 0 and 4.");
        if (SceneCsmCascadeCount is < 2 or > 3)
            throw new ArgumentOutOfRangeException(nameof(SceneCsmCascadeCount), "SceneCsmCascadeCount must be 2 or 3.");
        if (!IsValidShadowResolution(SceneCsmResolution))
            throw new ArgumentOutOfRangeException(nameof(SceneCsmResolution), "Scene CSM resolution must be 256, 512, 1024, 2048, or 4096.");
        if (!float.IsFinite(SceneCsmMaxDistance) || SceneCsmMaxDistance is < 1f or > 10000f)
            throw new ArgumentOutOfRangeException(nameof(SceneCsmMaxDistance), "SceneCsmMaxDistance must be finite and between 1 and 10000.");
        if (!float.IsFinite(SceneCsmSplitLambda) || SceneCsmSplitLambda is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(SceneCsmSplitLambda), "SceneCsmSplitLambda must be finite and between 0 and 1.");
        if (!float.IsFinite(HairOnFaceShadowStrength) || HairOnFaceShadowStrength is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(HairOnFaceShadowStrength), "HairOnFaceShadowStrength must be finite and between 0 and 1.");
        if (!float.IsFinite(HairOnFaceShadowOffset) || HairOnFaceShadowOffset is < 0f or > 0.5f)
            throw new ArgumentOutOfRangeException(nameof(HairOnFaceShadowOffset), "HairOnFaceShadowOffset must be finite and between 0 and 0.5.");
        if (!float.IsFinite(HairOnFaceDepthThickness) || HairOnFaceDepthThickness is < 0.01f or > 5f)
            throw new ArgumentOutOfRangeException(nameof(HairOnFaceDepthThickness), "HairOnFaceDepthThickness must be finite and between 0.01 and 5.");
        if (!float.IsFinite(SphereNormalFaceStrength) || SphereNormalFaceStrength is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(SphereNormalFaceStrength), "SphereNormalFaceStrength must be finite and between 0 and 1.");
        if (!float.IsFinite(ContactShadowStrength) || ContactShadowStrength is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(ContactShadowStrength), "ContactShadowStrength must be finite and between 0 and 1.");
        if (!float.IsFinite(ContactShadowLength) || ContactShadowLength is < 0.01f or > 5f)
            throw new ArgumentOutOfRangeException(nameof(ContactShadowLength), "ContactShadowLength must be finite and between 0.01 and 5.");
    }

    public static bool IsValidShadowResolution(int resolution) => resolution is 256 or 512 or 1024 or 2048 or 4096;
}

/// <summary>Modern V2 scene lighting feedback controls for anime characters: low-frequency chromatic ambient tint,
/// semantic-partitioned specular IBL reflections (suppressed on Face/Eye and restrained on Skin),
/// semantic-masked scene-aware rim light, controllable PMX ambient floor convergence, and toon-banded multi-light response.</summary>
public sealed record ModernV2LightingFeedbackOptions(
    float ChromaticAmbientTintStrength = 0.45f,
    float AmbientClampMaxBrightness = 1.25f,
    float AmbientMaxSaturation = 0.75f,
    float RimStrength = 0.35f,
    float RimEdge = 0.55f,
    float AmbientFloorConvergence = 0.65f,
    float DarkSceneAmbientFloor = 0.06f,
    bool EnableToonMultiLightBanding = true,
    int MultiLightBands = 3,
    float MultiLightMaxContribution = 0.85f,
    float TerminatorWarmBandStrength = 0.18f,
    float ShadowHueShift = 0.08f,
    float HairAnisotropicSpecularStrength = 0.35f)
{
    // Keep additions outside the positional record to preserve its constructor and Deconstruct ABI.
    /// <summary>Gain for character specular environment lighting, from 0 to 2.</summary>
    public float CharacterSpecularIblStrength { get; init; } = 1f;

    /// <summary>Blend from the authored palette to Direction C surface and room lighting.
    /// Independent of the diffuse sky tint and the character reflection gain.</summary>
    public float SurfaceResponse { get; init; } = 1f;

    public static ModernV2LightingFeedbackOptions Default { get; } = new();

    public void Validate()
    {
        if (!float.IsFinite(SurfaceResponse) || SurfaceResponse is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(SurfaceResponse), "SurfaceResponse must be finite and between 0 and 1.");
        if (!float.IsFinite(ChromaticAmbientTintStrength) || ChromaticAmbientTintStrength is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(ChromaticAmbientTintStrength), "ChromaticAmbientTintStrength must be finite and between 0 and 1.");
        if (!float.IsFinite(AmbientClampMaxBrightness) || AmbientClampMaxBrightness is < 0.1f or > 4f)
            throw new ArgumentOutOfRangeException(nameof(AmbientClampMaxBrightness), "AmbientClampMaxBrightness must be finite and between 0.1 and 4.");
        if (!float.IsFinite(AmbientMaxSaturation) || AmbientMaxSaturation is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(AmbientMaxSaturation), "AmbientMaxSaturation must be finite and between 0 and 1.");
        if (!float.IsFinite(RimStrength) || RimStrength is < 0f or > 2f)
            throw new ArgumentOutOfRangeException(nameof(RimStrength), "RimStrength must be finite and between 0 and 2.");
        if (!float.IsFinite(RimEdge) || RimEdge is < 0.05f or > 0.99f)
            throw new ArgumentOutOfRangeException(nameof(RimEdge), "RimEdge must be finite and between 0.05 and 0.99.");
        if (!float.IsFinite(AmbientFloorConvergence) || AmbientFloorConvergence is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(AmbientFloorConvergence), "AmbientFloorConvergence must be finite and between 0 and 1.");
        if (!float.IsFinite(DarkSceneAmbientFloor) || DarkSceneAmbientFloor is < 0f or > 0.5f)
            throw new ArgumentOutOfRangeException(nameof(DarkSceneAmbientFloor), "DarkSceneAmbientFloor must be finite and between 0 and 0.5.");
        if (MultiLightBands is < 2 or > 8)
            throw new ArgumentOutOfRangeException(nameof(MultiLightBands), "MultiLightBands must be between 2 and 8.");
        if (!float.IsFinite(MultiLightMaxContribution) || MultiLightMaxContribution is < 0f or > 4f)
            throw new ArgumentOutOfRangeException(nameof(MultiLightMaxContribution), "MultiLightMaxContribution must be finite and between 0 and 4.");
        if (!float.IsFinite(TerminatorWarmBandStrength) || TerminatorWarmBandStrength is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(TerminatorWarmBandStrength), "TerminatorWarmBandStrength must be finite and between 0 and 1.");
        if (!float.IsFinite(ShadowHueShift) || ShadowHueShift is < -0.5f or > 0.5f)
            throw new ArgumentOutOfRangeException(nameof(ShadowHueShift), "ShadowHueShift must be finite and between -0.5 and 0.5.");
        if (!float.IsFinite(HairAnisotropicSpecularStrength) || HairAnisotropicSpecularStrength is < 0f or > 2f)
            throw new ArgumentOutOfRangeException(nameof(HairAnisotropicSpecularStrength), "HairAnisotropicSpecularStrength must be finite and between 0 and 2.");
        if (!float.IsFinite(CharacterSpecularIblStrength) || CharacterSpecularIblStrength is < 0f or > 2f)
            throw new ArgumentOutOfRangeException(nameof(CharacterSpecularIblStrength), "CharacterSpecularIblStrength must be finite and between 0 and 2.");
    }
}

/// <summary>Modern V2 anime rendering feature toggles: eye/eyebrow-over-hair stencil pass, character mipmaps
/// with negative mip bias, smooth-normal clip.w-clamped pre-outline, and semantic-masked post-processing.</summary>
public sealed record ModernV2FeatureOptions(
    bool EnableEyeOverHairStencil = true,
    float EyeOverHairOpacity = 0.45f,
    bool EnableCharacterMipmaps = true,
    float CharacterMipBias = -0.5f,
    bool EnableSmoothNormalOutline = true,
    float OutlineClipWClampMin = 0.5f,
    float OutlineClipWClampMax = 12.0f,
    bool EnableSemanticMaskedSsao = true,
    bool EnableSemanticMaskedDepthRim = true,
    bool EnableExplicitReactiveMask = true,
    bool UseWorldSpaceSphereMap = true)
{
    public static ModernV2FeatureOptions Default { get; } = new();

    public void Validate()
    {
        if (!float.IsFinite(EyeOverHairOpacity) || EyeOverHairOpacity is < 0f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(EyeOverHairOpacity), "EyeOverHairOpacity must be finite and between 0 and 1.");
        if (!float.IsFinite(CharacterMipBias) || CharacterMipBias is < -2f or > 2f)
            throw new ArgumentOutOfRangeException(nameof(CharacterMipBias), "CharacterMipBias must be finite and between -2 and 2.");
        if (!float.IsFinite(OutlineClipWClampMin) || OutlineClipWClampMin <= 0f || OutlineClipWClampMin > 1000f)
            throw new ArgumentOutOfRangeException(nameof(OutlineClipWClampMin), "OutlineClipWClampMin must be finite and between (0, 1000].");
        if (!float.IsFinite(OutlineClipWClampMax) || OutlineClipWClampMax < OutlineClipWClampMin || OutlineClipWClampMax > 1000f)
            throw new ArgumentOutOfRangeException(nameof(OutlineClipWClampMax), "OutlineClipWClampMax must be finite and >= OutlineClipWClampMin (max 1000).");
    }
}

/// <summary>Top-level GPU-neutral configuration for <see cref="RenderPipelineMode.ModernV2"/>.
/// All fields have safe defaults so legacy scenes and presets deserialize cleanly.</summary>
public sealed record ModernV2Options(
    ModernV2ToneMappingMode ToneMapping = ModernV2ToneMappingMode.GtUchimura,
    float ExposureEv = 0f,
    ModernV2ShadowOptions? Shadow = null,
    ModernV2LightingFeedbackOptions? LightingFeedback = null,
    ModernV2FeatureOptions? Features = null)
{
    public static ModernV2Options Default { get; } = new();
    public BloomOptions? Bloom { get; init; }
    public AutoEmissiveOptions? AutoEmissive { get; init; }

    public ModernV2ShadowOptions EffectiveShadow => Shadow ?? ModernV2ShadowOptions.Default;
    public ModernV2LightingFeedbackOptions EffectiveLightingFeedback => LightingFeedback ?? ModernV2LightingFeedbackOptions.Default;
    public ModernV2FeatureOptions EffectiveFeatures => Features ?? ModernV2FeatureOptions.Default;
    public BloomOptions EffectiveBloom => Bloom ?? BloomOptions.Default;
    public AutoEmissiveOptions EffectiveAutoEmissive => AutoEmissive ?? AutoEmissiveOptions.Default;

    public void Validate()
    {
        if (!Enum.IsDefined(ToneMapping))
            throw new ArgumentOutOfRangeException(nameof(ToneMapping), "Unknown Modern V2 tone mapping mode.");
        if (!float.IsFinite(ExposureEv) || ExposureEv is < -8f or > 8f)
            throw new ArgumentOutOfRangeException(nameof(ExposureEv), "ExposureEv must be finite and between -8 and 8.");
        Shadow?.Validate();
        LightingFeedback?.Validate();
        Features?.Validate();
        Bloom?.Validate();
        AutoEmissive?.Validate();
    }
}
