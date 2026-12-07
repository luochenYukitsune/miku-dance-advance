using Mmd.Modern.Core;

namespace Mmd.Modern.ViewOutput;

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
    bool AllowV1FallbackOnUnsupportedHardware = true)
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
            ChromaticAmbientTintStrength: Math.Clamp(fbDefaults.ChromaticAmbientTintStrength * LightingFeedbackStrength, 0f, 1f),
            RimStrength: Math.Clamp(fbDefaults.RimStrength * LightingFeedbackStrength, 0f, 2f),
            TerminatorWarmBandStrength: Math.Clamp(fbDefaults.TerminatorWarmBandStrength * LightingFeedbackStrength, 0f, 1f),
            HairAnisotropicSpecularStrength: Math.Clamp(fbDefaults.HairAnisotropicSpecularStrength * LightingFeedbackStrength, 0f, 2f));

        var features = new ModernV2FeatureOptions(
            EnableEyeOverHairStencil: EyeOverHairStencil,
            EyeOverHairOpacity: EyeOverHairOpacity,
            EnableCharacterMipmaps: CharacterMipmaps,
            EnableSmoothNormalOutline: SmoothNormalOutline,
            AllowV1FallbackOnUnsupportedHardware: AllowV1FallbackOnUnsupportedHardware);

        var core = new ModernV2Options(ToneMapping, ExposureEv, shadow, feedback, features);
        core.Validate();
        return core;
    }
}
