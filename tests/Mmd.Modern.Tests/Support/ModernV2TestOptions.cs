using Mmd.Modern.Core;
using Mmd.Modern.ViewOutput;

namespace Mmd.Modern.Tests;

/// <summary>Isolate authored colors and lighting in tests that compare exact raster output.</summary>
internal static class ModernV2TestOptions
{
    public static readonly ModernV2LightingFeedbackOptions NeutralFeedback = new(
        ChromaticAmbientTintStrength: 0f,
        AmbientFloorConvergence: 0f,
        DarkSceneAmbientFloor: 0f,
        RimStrength: 0f,
        TerminatorWarmBandStrength: 0f,
        ShadowHueShift: 0f,
        HairAnisotropicSpecularStrength: 0f,
        EnableToonMultiLightBanding: false)
    {
        CharacterSpecularIblStrength = 0f,
        SurfaceResponse = 0f,
    };

    public static readonly ViewModernV2Options NeutralView = new(
        ToneMapping: ModernV2ToneMappingMode.None,
        LightingFeedbackStrength: 0f,
        PerCharacterShadow: false,
        SceneCsm: false,
        ContactShadow: false,
        ChromaticAmbientTintStrength: NeutralFeedback.ChromaticAmbientTintStrength,
        AmbientFloorConvergence: NeutralFeedback.AmbientFloorConvergence,
        DarkSceneAmbientFloor: NeutralFeedback.DarkSceneAmbientFloor,
        RimStrength: NeutralFeedback.RimStrength,
        TerminatorWarmBandStrength: NeutralFeedback.TerminatorWarmBandStrength,
        ShadowHueShift: NeutralFeedback.ShadowHueShift,
        HairAnisotropicSpecularStrength: NeutralFeedback.HairAnisotropicSpecularStrength,
        EnableToonMultiLightBanding: NeutralFeedback.EnableToonMultiLightBanding);
}
