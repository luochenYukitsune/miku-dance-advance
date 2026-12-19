// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Reflection;
using System.Text;
using Yukiori.Plugins.Contracts;

namespace Mda.StylePlugin.Internal;

/// <summary>
/// Shared internal helpers compiled into each built-in style plugin assembly via linked source include.
/// Keeps zero public ABI and zero cross-plugin assembly references.
/// </summary>
internal static class BuiltInStylePluginHelpers
{
    public static readonly Vector3 DefaultHeadLocalForward = -Vector3.UnitZ;
    public static readonly Vector3 DefaultHeadLocalUp = Vector3.UnitY;
    public static readonly Vector3 DefaultHeadWorldForward = -Vector3.UnitZ;
    public static readonly Vector3 DefaultHeadWorldRight = Vector3.UnitX;

    public static readonly StyleBoneAxisDefaults DefaultFaceBoneAxes = new(
        LocalForward: DefaultHeadLocalForward,
        LocalUp: DefaultHeadLocalUp,
        WorldForward: DefaultHeadWorldForward,
        WorldRight: DefaultHeadWorldRight,
        DefaultUseSelectedBone: true);

    public static readonly Vector3 DefaultBodyShadowColor = new(0.62f, 0.66f, 0.72f);
    public static readonly Vector3 DefaultBodyRimColor = new(0.85f, 0.9f, 1f);

    public static readonly StyleStylizedShadingParameters InertV2StylizedShading = new(
        0f, 1f, 0f, Vector3.One, 0f, Vector3.One, 0f, 0f, 0f, 1f, 0f, 1f, 1f, 1f);

    public readonly record struct V2DefaultInputs(
        StyleStylizedShadingParameters? GlobalOverride,
        StyleStylizedShadingParameters Shading,
        StyleMaterialTreatmentParameters? Treatment,
        float TransitionWidth,
        float Threshold);

    public readonly record struct BodyMatcapInputs(
        float NormalStrength,
        float DetailStrength,
        float MetallicSaturation,
        float HighlightCoefficient,
        float HighlightStrength,
        float RotationRadians,
        float ShadowCoefficient,
        float ShadowSoftness,
        float ShadowColorStrength,
        float WarmBandStrength,
        Vector3 ShadowColor,
        Vector3 RimColor,
        float RimStrength,
        float RimSize,
        float RimDirectionRadians,
        bool IsBgr,
        int UvChannel,
        StyleTextureBinding[] Textures);

    // -------------------------------------------------------------------------
    // Embedded shader loaders & common V2 shader module factories
    // -------------------------------------------------------------------------

    public static string LoadWithLineDirective(Assembly assembly, string resourceName)
    {
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded shader resource '{resourceName}'.");
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return $"#line 1 \"Shaders/{resourceName}\"\n{reader.ReadToEnd().ReplaceLineEndings("\n")}";
    }

    public static string LoadV2Embedded(Assembly assembly, string fileName)
    {
        string resourceName = "V2." + fileName;
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded V2 shader resource '{resourceName}'.");
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd().ReplaceLineEndings("\n");
    }

    public static IReadOnlyDictionary<string, string> CreateV1DefaultDefines()
        => new Dictionary<string, string> { ["MDA_TOON_PRESERVE_CHROMA"] = "1" }.AsReadOnly();

    private const StyleV2SurfaceFeatures BaseV2SurfaceFeatures =
        StyleV2SurfaceFeatures.CustomSurfaceEval
        | StyleV2SurfaceFeatures.ExplicitReactiveMask
        | StyleV2SurfaceFeatures.PreserveV2AmbientFeedback;

    private const StyleV2GeometryInputs BaseV2GeometryInputs =
        StyleV2GeometryInputs.FrontFace | StyleV2GeometryInputs.VertexColor;

    public static StyleV2ShaderModule CreateV2SurfaceModule(
        string moduleId,
        string hlslSource,
        IReadOnlyList<StyleV2ShaderIncludeFile> includeFiles,
        StyleV2SurfaceFeatures extraFeatures = StyleV2SurfaceFeatures.None,
        StyleV2GeometryInputs extraGeometryInputs = StyleV2GeometryInputs.None,
        IReadOnlyDictionary<string, string>? defines = null) => new(
            ModuleId: moduleId,
            HlslSource: hlslSource,
            EntryPoint: StyleV2ShaderAbi.DefaultSurfaceEntryPoint,
            Features: BaseV2SurfaceFeatures | extraFeatures,
            GeometryInputs: BaseV2GeometryInputs | extraGeometryInputs,
            IncludeFiles: includeFiles,
            Defines: defines);

    public static StyleV2ShaderModule CreateV2DefaultModule(
        string moduleId,
        string hlslSource,
        IReadOnlyList<StyleV2ShaderIncludeFile> includeFiles) => CreateV2SurfaceModule(
            moduleId,
            hlslSource,
            includeFiles,
            StyleV2SurfaceFeatures.ReceivesHairOnFaceShadow | StyleV2SurfaceFeatures.EyeOverHairStencil,
            StyleV2GeometryInputs.SmoothNormal);

    public static StyleV2ShaderModule CreateV2FaceSdfModule(
        string moduleId,
        string hlslSource,
        IReadOnlyList<StyleV2ShaderIncludeFile> includeFiles) => CreateV2SurfaceModule(
            moduleId,
            hlslSource,
            includeFiles,
            StyleV2SurfaceFeatures.FaceSdf | StyleV2SurfaceFeatures.ReceivesHairOnFaceShadow);

    public static StyleV2ShaderModule CreateV2HairModule(
        string moduleId,
        string hlslSource,
        IReadOnlyList<StyleV2ShaderIncludeFile> includeFiles) => CreateV2SurfaceModule(
            moduleId,
            hlslSource,
            includeFiles,
            StyleV2SurfaceFeatures.CustomHairSpecular);

    public static StyleV2ShaderModule CreateV2BodyModule(
        string moduleId,
        string hlslSource,
        IReadOnlyList<StyleV2ShaderIncludeFile> includeFiles) => CreateV2SurfaceModule(
            moduleId,
            hlslSource,
            includeFiles,
            StyleV2SurfaceFeatures.CustomRimLight);

    public static StyleV2ShaderModule CreateV2OutlineModule(string moduleId, string hlslSource) => new(
        ModuleId: moduleId,
        HlslSource: hlslSource,
        EntryPoint: StyleV2ShaderAbi.DefaultOutlineColorEntryPoint,
        Features: StyleV2SurfaceFeatures.CustomOutlineColor,
        GeometryInputs: StyleV2GeometryInputs.SmoothNormal | StyleV2GeometryInputs.VertexColor);

    // -------------------------------------------------------------------------
    // Global style parameter descriptors & stylized override resolution
    // -------------------------------------------------------------------------

    private static LocalizedText GlobalParamName(string zhCn, string en, string ja, bool defaultTextIsZhCn)
        => LocalizedText.From(defaultTextIsZhCn ? zhCn : en, zhCn: zhCn, en: en, ja: ja);

    public static IReadOnlyList<StyleParameterDescriptor> BuildGlobalStyleParameters(
        StyleStylizedShadingParameters defaults,
        LocalizedText? description = null,
        bool defaultTextIsZhCn = false) =>
    [
        new StyleParameterDescriptor("shadowStrength", GlobalParamName("风格化阴影强度", "Shadow Strength", "シャドウ強度", defaultTextIsZhCn), StyleParameterKind.Float, Description: description, DefaultNumber: defaults.ShadowStrength, MinNumber: 0, MaxNumber: 1, Step: 0.01),
        new StyleParameterDescriptor("shadowValue", GlobalParamName("阴影明度", "Shadow Value", "シャドウ明度", defaultTextIsZhCn), StyleParameterKind.Float, Description: description, DefaultNumber: defaults.ShadowValue, MinNumber: 0, MaxNumber: 1, Step: 0.01),
        new StyleParameterDescriptor("shadowHue", GlobalParamName("阴影色相加深", "Shadow Hue", "シャドウ色相深化", defaultTextIsZhCn), StyleParameterKind.Float, Description: description, DefaultNumber: defaults.ShadowHue, MinNumber: 0, MaxNumber: 1, Step: 0.01),
        new StyleParameterDescriptor("shadowTint", GlobalParamName("阴影色调", "Shadow Tint", "シャドウティント", defaultTextIsZhCn), StyleParameterKind.Color3, Description: description, DefaultVector: [defaults.ShadowTint.X, defaults.ShadowTint.Y, defaults.ShadowTint.Z], MinNumber: 0, MaxNumber: 1),
        new StyleParameterDescriptor("warmColor", GlobalParamName("交界暖带色", "Warm Band Color", "境界暖色バンド", defaultTextIsZhCn), StyleParameterKind.Color3, Description: description, DefaultVector: [defaults.WarmColor.X, defaults.WarmColor.Y, defaults.WarmColor.Z], MinNumber: 0, MaxNumber: 1),
        new StyleParameterDescriptor("warmStrength", GlobalParamName("交界暖带强度", "Warm Band Strength", "境界暖色強度", defaultTextIsZhCn), StyleParameterKind.Float, Description: description, DefaultNumber: defaults.WarmStrength, MinNumber: 0, MaxNumber: 1, Step: 0.01),
        new StyleParameterDescriptor("rimEdge", GlobalParamName("边缘光阈值", "Rim Edge", "リム閾値", defaultTextIsZhCn), StyleParameterKind.Float, Description: description, DefaultNumber: defaults.RimEdge, MinNumber: 0, MaxNumber: 1, Step: 0.01),
        new StyleParameterDescriptor("rimStrength", GlobalParamName("边缘光强度", "Rim Strength", "リム強度", defaultTextIsZhCn), StyleParameterKind.Float, Description: description, DefaultNumber: defaults.RimStrength, MinNumber: 0, MaxNumber: 1, Step: 0.01),
        new StyleParameterDescriptor("saturation", GlobalParamName("饱和度", "Saturation", "彩度", defaultTextIsZhCn), StyleParameterKind.Float, Description: description, DefaultNumber: defaults.Saturation, MinNumber: 0, MaxNumber: 2, Step: 0.01),
        new StyleParameterDescriptor("contrast", GlobalParamName("对比度", "Contrast", "コントラスト", defaultTextIsZhCn), StyleParameterKind.Float, Description: description, DefaultNumber: defaults.Contrast, MinNumber: -0.5, MaxNumber: 0.5, Step: 0.01),
        new StyleParameterDescriptor("brightness", GlobalParamName("亮度", "Brightness", "明るさ", defaultTextIsZhCn), StyleParameterKind.Float, Description: description, DefaultNumber: defaults.Brightness, MinNumber: 0.5, MaxNumber: 2, Step: 0.01),
        new StyleParameterDescriptor("outlineValue", GlobalParamName("描边明度", "Outline Value", "輪郭線明度", defaultTextIsZhCn), StyleParameterKind.Float, Description: description, DefaultNumber: defaults.OutlineValue, MinNumber: 0.05, MaxNumber: 1, Step: 0.01),
        new StyleParameterDescriptor("outlineSaturation", GlobalParamName("描边饱和度", "Outline Saturation", "輪郭線彩度", defaultTextIsZhCn), StyleParameterKind.Float, Description: description, DefaultNumber: defaults.OutlineSaturation, MinNumber: 0, MaxNumber: 2, Step: 0.01),
    ];

    public static StyleStylizedShadingParameters ResolveDefaultShadingForRole(
        StyleMaterialRole role,
        StyleStylizedShadingParameters defaults) => role switch
    {
        StyleMaterialRole.Face => defaults with { FaceFlatten = 0.85f, RimStrength = 0f, WarmStrength = defaults.WarmStrength * 0.5f },
        StyleMaterialRole.Eye => defaults with { ShadowStrength = 0f, RimStrength = 0f, WarmStrength = 0f },
        _ => defaults,
    };

    public static StyleStylizedShadingParameters? ResolveGlobalStylizedOverride(
        StyleDrawContext context,
        StyleStylizedShadingParameters defaults)
    {
        var global = context.StyleGlobalParameters;
        if (global is null)
            return null;

        bool hasNums = global.NumberValues is { Count: > 0 };
        bool hasVecs = global.VectorValues is { Count: > 0 };
        if (!hasNums && !hasVecs)
            return null;

        var b = context.StylizedShading ?? ResolveDefaultShadingForRole(context.ResolvedRole, defaults);
        float shadowStrength = b.ShadowStrength;
        float shadowValue = b.ShadowValue;
        float shadowHue = b.ShadowHue;
        Vector3 shadowTint = b.ShadowTint;
        float faceFlatten = b.FaceFlatten;
        Vector3 warmColor = b.WarmColor;
        float warmStrength = b.WarmStrength;
        float rimEdge = b.RimEdge;
        float rimStrength = b.RimStrength;
        float saturation = b.Saturation;
        float contrast = b.Contrast;
        float brightness = b.Brightness;
        float outlineValue = b.OutlineValue;
        float outlineSaturation = b.OutlineSaturation;

        bool changed = false;
        changed |= TryApplyClamped(global, "shadowStrength", 0f, 1f, ref shadowStrength);
        changed |= TryApplyClamped(global, "shadowValue", 0f, 1f, ref shadowValue);
        changed |= TryApplyClamped(global, "shadowHue", 0f, 1f, ref shadowHue);
        changed |= TryApplyClamped(global, "faceFlatten", 0f, 1f, ref faceFlatten);
        changed |= TryApplyClamped(global, "warmStrength", 0f, 1f, ref warmStrength);
        changed |= TryApplyClamped(global, "rimEdge", 0f, 1f, ref rimEdge);
        changed |= TryApplyClamped(global, "rimStrength", 0f, 1f, ref rimStrength);
        changed |= TryApplyClamped(global, "saturation", 0f, 2f, ref saturation);
        changed |= TryApplyClamped(global, "contrast", -0.5f, 0.5f, ref contrast);
        changed |= TryApplyClamped(global, "brightness", 0.5f, 2f, ref brightness);
        changed |= TryApplyClamped(global, "outlineValue", 0.05f, 1f, ref outlineValue);
        changed |= TryApplyClamped(global, "outlineSaturation", 0f, 2f, ref outlineSaturation);
        changed |= TryApplyColor01(global, "shadowTint", ref shadowTint);
        changed |= TryApplyColor01(global, "warmColor", ref warmColor);

        if (!changed)
            return null;

        return new StyleStylizedShadingParameters(
            shadowStrength, shadowValue, shadowHue, shadowTint, faceFlatten,
            warmColor, warmStrength, rimEdge, rimStrength, saturation, contrast, brightness,
            outlineValue, outlineSaturation);
    }

    private static bool TryApplyClamped(StyleMaterialBindingData global, string key, float min, float max, ref float target)
    {
        if (global.NumberValues is null || !global.NumberValues.TryGetValue(key, out double val) || !double.IsFinite(val))
            return false;
        target = Math.Clamp((float)val, min, max);
        return true;
    }

    private static bool TryApplyColor01(StyleMaterialBindingData global, string key, ref Vector3 target)
    {
        if (global.VectorValues is null || !global.VectorValues.TryGetValue(key, out float[]? arr) || arr is not { Length: >= 3 })
            return false;
        if (!float.IsFinite(arr[0]) || !float.IsFinite(arr[1]) || !float.IsFinite(arr[2]))
            return false;
        target = Vector3.Clamp(new Vector3(arr[0], arr[1], arr[2]), Vector3.Zero, Vector3.One);
        return true;
    }

    // -------------------------------------------------------------------------
    // V2 surface contract, semantic role resolution & default CB packing
    // -------------------------------------------------------------------------

    public static StyleV2SemanticRole ResolveEffectiveV2Role(
        StyleDrawContext context,
        StyleV2SemanticRole analyzerRole,
        bool hasConservativeBodyBinding = false)
    {
        if (analyzerRole == StyleV2SemanticRole.Stage)
            return StyleV2SemanticRole.Stage;
        return context.ResolvedRole switch
        {
            StyleMaterialRole.Face => analyzerRole is StyleV2SemanticRole.Eyebrow or StyleV2SemanticRole.Eyelash ? analyzerRole : StyleV2SemanticRole.Face,
            StyleMaterialRole.Eye => analyzerRole is StyleV2SemanticRole.Eyebrow or StyleV2SemanticRole.Eyelash ? analyzerRole : StyleV2SemanticRole.Eye,
            StyleMaterialRole.Hair => StyleV2SemanticRole.Hair,
            _ => hasConservativeBodyBinding
                && analyzerRole is StyleV2SemanticRole.Face or StyleV2SemanticRole.Eye
                    or StyleV2SemanticRole.Eyebrow or StyleV2SemanticRole.Eyelash
                ? StyleV2SemanticRole.Body
                : analyzerRole,
        };
    }

    public static StyleV2MaterialSurfaceContract BuildV2SurfaceContract(
        StyleV2SemanticRole role,
        bool isFaceSdf,
        float customRimStrength,
        float faceRimWeight,
        float baseRimWeight,
        float maxCustomRimDeduction,
        bool allowDepthRim = true)
    {
        bool isFace = role == StyleV2SemanticRole.Face;
        bool isEye = role == StyleV2SemanticRole.Eye;
        bool isBrowOrLash = role is StyleV2SemanticRole.Eyebrow or StyleV2SemanticRole.Eyelash;
        bool isEyeDetail = isEye || isBrowOrLash;
        bool isHair = role == StyleV2SemanticRole.Hair;
        bool isStage = role == StyleV2SemanticRole.Stage;
        bool isTranslucent = role == StyleV2SemanticRole.Translucent;

        float hairReceive = isFace ? 1f : 0f;
        float sphereBlend = isFace && !isFaceSdf ? 0.94f : 0f;
        float rimWeight = (!allowDepthRim || isEyeDetail || isStage || isTranslucent)
            ? 0f
            : (isFace ? faceRimWeight : Math.Clamp(baseRimWeight - Math.Clamp(customRimStrength, 0f, maxCustomRimDeduction), 0f, 1f));
        float ssaoWeight = (isFace || isEyeDetail) ? 0f : (isHair || role == StyleV2SemanticRole.Skin ? 0.55f : (isStage ? 1f : 0.75f));
        float reactive = isTranslucent ? 0.80f : (isEyeDetail ? 0.65f : (isHair ? 0.35f : 0.20f));

        return new StyleV2MaterialSurfaceContract(
            SemanticRole: role,
            AmbientFeedbackStrength: 1f,
            HairOnFaceShadowReceiveStrength: hairReceive,
            SphereNormalBlendStrength: sphereBlend,
            RimMaskWeight: rimWeight,
            SsaoMaskWeight: ssaoWeight,
            ReactiveMaskWeight: reactive,
            EnableEyeOverHairStencil: isBrowOrLash,
            UseSmoothNormalOutline: true,
            EnableCharacterMipmaps: true,
            MipBias: -0.5f);
    }

    public static float SrgbToLinearScalarV2(float c)
    {
        float v = Math.Clamp(c, 0f, 1f);
        return v <= 0.04045f ? v / 12.92f : MathF.Pow((v + 0.055f) / 1.055f, 2.4f);
    }

    public static Vector3 SrgbToLinearV2(Vector3 srgb)
        => new(SrgbToLinearScalarV2(srgb.X), SrgbToLinearScalarV2(srgb.Y), SrgbToLinearScalarV2(srgb.Z));

    public static V2DefaultInputs ResolveV2DefaultInputs(
        StyleDrawContext context,
        StyleStylizedShadingParameters styleDefaults,
        IReadOnlyDictionary<StyleMaterialRole, StyleMaterialTreatmentParameters> roleTreatments,
        StyleToonResponseDefaults toonDefaults,
        float fallbackTransitionWidthScale)
    {
        var globalOverride = ResolveGlobalStylizedOverride(context, styleDefaults);
        var activeShading = globalOverride ?? context.StylizedShading;
        bool hasActiveStylized = activeShading is not null;
        var shading = activeShading ?? InertV2StylizedShading;
        var defaultRoleTreatment = roleTreatments.TryGetValue(context.ResolvedRole, out var defaultTreatment) ? defaultTreatment : null;
        var treatment = context.Treatment ?? (hasActiveStylized ? defaultRoleTreatment : null);
        float transitionWidth = context.CustomToonResponse?.TransitionWidth
            ?? (toonDefaults.TransitionWidth * ((context.Treatment ?? defaultRoleTreatment)?.TransitionWidthScale ?? fallbackTransitionWidthScale));
        float threshold = context.CustomToonResponse?.Threshold ?? toonDefaults.Threshold;
        return new V2DefaultInputs(globalOverride, shading, treatment, transitionWidth, threshold);
    }

    public static byte[] PackV2DefaultConstantBuffer(
        StyleStylizedShadingParameters shading,
        StyleMaterialTreatmentParameters? treatment,
        float effectiveSaturation,
        float contrast,
        float transitionWidth,
        float threshold,
        float slot3W,
        float valueContrast,
        float fallbackHairHighlightWidth) => new StyleConstantBufferBuilder()
            .Write(new Vector4(shading.ShadowStrength, SrgbToLinearScalarV2(shading.ShadowValue), shading.ShadowHue, shading.WarmStrength))
            .Write(new Vector4(effectiveSaturation, contrast, shading.Brightness, transitionWidth))
            .Write(new Vector4(SrgbToLinearV2(shading.ShadowTint), threshold))
            .Write(new Vector4(SrgbToLinearV2(shading.WarmColor), slot3W))
            .Write(new Vector4(
                valueContrast,
                treatment?.ShadeGamma ?? 1f,
                treatment?.HairHighlightStrength ?? 0f,
                treatment?.HairHighlightWidth ?? fallbackHairHighlightWidth))
            .ToArray();

    // -------------------------------------------------------------------------
    // Binding readers, texture slot resolution & encoding helpers
    // -------------------------------------------------------------------------

    public static List<StyleMaterialBindingData> FilterBindings(
        IReadOnlyList<StyleMaterialBindingData>? bindings,
        string styleId)
    {
        var result = new List<StyleMaterialBindingData>();
        if (bindings is null)
            return result;
        foreach (var b in bindings)
        {
            if (b is not null && string.Equals(b.StyleId, styleId, StringComparison.Ordinal))
                result.Add(b);
        }
        return result;
    }

    public static int ResolveComposedTextureIndex(StyleDrawContext context, int localTextureIndex)
    {
        if (localTextureIndex < 0)
            return -1;
        if (context.ResolvedTextures is { Count: > 0 } resolved)
        {
            for (int i = 0; i < resolved.Count; i++)
            {
                if (resolved[i].LocalTextureIndex == localTextureIndex)
                    return resolved[i].ComposedTextureIndex;
            }
        }
        return localTextureIndex;
    }

    public static StyleTextureEncoding ParseColorEncoding(string value, out bool isBgr)
    {
        isBgr = value is "LinearBgr" or "SrgbBgr";
        return value is "SrgbRgb" or "Srgb" or "SrgbBgr"
            ? StyleTextureEncoding.SrgbColor
            : StyleTextureEncoding.Linear;
    }

    public static bool IsSupportedMatcapEncoding(string value)
        => value is "LinearRgb" or "SrgbRgb" or "Srgb" or "LinearBgr" or "SrgbBgr";

    public static bool TryGetSlot(StyleMaterialBindingData binding, string key, out int slot)
    {
        if (binding.TextureSlots is not null && binding.TextureSlots.TryGetValue(key, out slot))
            return true;
        slot = -1;
        return false;
    }

    public static int GetSlotOrDefault(StyleMaterialBindingData binding, string key)
        => binding.TextureSlots is not null && binding.TextureSlots.TryGetValue(key, out int slot) ? slot : -1;

    public static int GetRequiredSlotOrThrow(StyleMaterialBindingData binding, string key)
    {
        if (TryGetSlot(binding, key, out int slot) && slot >= 0)
            return slot;
        throw new InvalidOperationException($"Missing required texture slot '{key}' for mode '{binding.ModeId}'.");
    }

    public static double GetDouble(StyleMaterialBindingData binding, string key, double fallback)
        => binding.NumberValues is not null && binding.NumberValues.TryGetValue(key, out double val) ? val : fallback;

    public static double GetFiniteDouble(StyleMaterialBindingData binding, string key, double fallback)
        => binding.NumberValues is not null && binding.NumberValues.TryGetValue(key, out double val) && double.IsFinite(val) ? val : fallback;

    public static float GetFiniteFloat(StyleMaterialBindingData binding, string key, float fallback)
        => binding.NumberValues is not null && binding.NumberValues.TryGetValue(key, out double val) && double.IsFinite(val) ? (float)val : fallback;

    public static bool GetBool(StyleMaterialBindingData binding, string key, bool fallback)
        => binding.BoolValues is not null && binding.BoolValues.TryGetValue(key, out bool val) ? val : fallback;

    public static string? GetStringOrNull(StyleMaterialBindingData binding, string key)
        => binding.StringValues is not null && binding.StringValues.TryGetValue(key, out string? val) ? val : null;

    public static string GetString(StyleMaterialBindingData binding, string key, string fallback)
        => binding.StringValues is not null && binding.StringValues.TryGetValue(key, out string? val) && val is not null ? val : fallback;

    public static Vector3 GetVector3(StyleMaterialBindingData binding, string key, Vector3 fallback)
        => binding.VectorValues is not null && binding.VectorValues.TryGetValue(key, out var arr) && arr is { Length: >= 3 }
            ? new Vector3(arr[0], arr[1], arr[2])
            : fallback;

    public static Vector3? TryGetVector3(StyleMaterialBindingData binding, string key)
        => binding.VectorValues is not null && binding.VectorValues.TryGetValue(key, out var arr) && arr is { Length: >= 3 }
            ? new Vector3(arr[0], arr[1], arr[2])
            : null;

    public static StyleTextureBinding PointTexture(int slotIndex, int sceneTextureIndex, StyleTextureEncoding encoding = StyleTextureEncoding.Linear)
        => new(slotIndex, sceneTextureIndex, Encoding: encoding, MipRule: StyleTextureMipRule.PointNoMip);

    // -------------------------------------------------------------------------
    // Face bone tracking, orthonormalization & validation helpers
    // -------------------------------------------------------------------------

    public static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    public static StyleBoneTransformRequest? TryCreateSelectedBoneRequest(StyleBoneAxisBinding? boneBinding)
    {
        if (boneBinding is { Mode: StyleBoneTrackingMode.SelectedBone } bone
            && !string.IsNullOrWhiteSpace(bone.BoneName))
        {
            return new StyleBoneTransformRequest(
                bone.BoneName.Trim(),
                bone.LocalForward ?? DefaultHeadLocalForward,
                bone.LocalUp ?? DefaultHeadLocalUp);
        }
        return null;
    }

    public static bool TryOrthonormalize(Vector3 rawForward, Vector3 rawRight, out Vector3 forward, out Vector3 right)
    {
        forward = default;
        right = default;
        if (!IsFinite(rawForward) || !IsFinite(rawRight))
            return false;
        float fLen2 = rawForward.LengthSquared(), rLen2 = rawRight.LengthSquared();
        if (!float.IsFinite(fLen2) || !float.IsFinite(rLen2) || fLen2 < 1e-12f || rLen2 < 1e-12f)
            return false;
        forward = Vector3.Normalize(rawForward);
        var projectedRight = Vector3.Normalize(rawRight);
        projectedRight -= forward * Vector3.Dot(forward, projectedRight);
        float pLen2 = projectedRight.LengthSquared();
        if (!float.IsFinite(pLen2) || pLen2 < 1e-8f)
            return false;
        right = Vector3.Normalize(projectedRight);
        return true;
    }

    public static bool IsValidDirectionPair(Vector3 a, Vector3 b)
    {
        if (!IsFinite(a) || !IsFinite(b))
            return false;
        float al2 = a.LengthSquared(), bl2 = b.LengthSquared();
        if (!float.IsFinite(al2) || !float.IsFinite(bl2) || al2 < 1e-12f || bl2 < 1e-12f)
            return false;
        var cross = Vector3.Cross(Vector3.Normalize(a), Vector3.Normalize(b));
        return float.IsFinite(cross.LengthSquared()) && cross.LengthSquared() >= 1e-8f;
    }

    public static (Vector3 Forward, Vector3 Right) ResolveFaceBasisOrDefault(
        StyleDrawContext context,
        StyleBoneAxisBinding? bone)
    {
        if (bone is { Mode: StyleBoneTrackingMode.SelectedBone })
        {
            if (context.EvaluatedBone is { } evaluated && TryOrthonormalize(evaluated.WorldForward, evaluated.WorldRight, out var ef, out var er))
                return (ef, er);
            if (bone.FixedWorldForward is { } fwf && bone.FixedWorldRight is { } fwr && TryOrthonormalize(fwf, fwr, out var ff, out var fr))
                return (ff, fr);
            return (DefaultHeadWorldForward, DefaultHeadWorldRight);
        }

        if (bone is { FixedWorldForward: { } wf, FixedWorldRight: { } wr } && TryOrthonormalize(wf, wr, out var outF, out var outR))
            return (outF, outR);

        return (DefaultHeadWorldForward, DefaultHeadWorldRight);
    }

    public static StyleValidationResult Error(string en, string zhCn, string ja)
        => StyleValidationResult.Error(LocalizedText.From(en, zhCn: zhCn, en: en, ja: ja));

    public static StyleValidationResult? ValidateBindingListStyleIds(
        IReadOnlyList<StyleMaterialBindingData> bindings,
        string expectedStyleId,
        string styleDisplayZhCn)
    {
        foreach (var b in bindings)
        {
            if (b is null)
            {
                return Error(
                    "Material bindings cannot contain null.",
                    "材质绑定列表不能包含空条目。",
                    "マテリアルバインディングに null を含めることはできません。");
            }
            if (!string.Equals(b.StyleId, expectedStyleId, StringComparison.Ordinal))
            {
                return Error(
                    $"Binding StyleId '{b.StyleId}' does not match '{expectedStyleId}'.",
                    $"绑定 StyleId “{b.StyleId}”不属于{styleDisplayZhCn}。",
                    $"バインディングの StyleId '{b.StyleId}' は '{expectedStyleId}' と一致しません。");
            }
        }
        return null;
    }

    public static StyleValidationResult ValidateExplicitFaceBoneBinding(StyleBoneAxisBinding? bone)
    {
        if (bone is null)
            return Error("FaceSDF requires an explicit FixedWorld or SelectedBone BoneBinding.",
                "FaceSDF 需要显式指定 FixedWorld 或 SelectedBone 骨骼轴向绑定。",
                "FaceSDF には FixedWorld または SelectedBone のボーン軸バインディングが必要です。");

        if (bone.Mode == StyleBoneTrackingMode.FixedWorld)
        {
            if (bone.FixedWorldForward is not { } fwd || bone.FixedWorldRight is not { } right)
                return Error("FixedWorld FaceSDF requires FixedWorldForward and FixedWorldRight vectors.",
                    "固定世界坐标模式的 FaceSDF 需要提供前向与右向向量。",
                    "FixedWorld モードの FaceSDF には前方および右方向ベクトルが必要です。");
            if (!TryOrthonormalize(fwd, right, out _, out _))
                return Error("FixedWorld FaceSDF head axes must be finite, nonzero, and non-parallel.",
                    "FaceSDF 固定世界头部轴向必须为有限、非零且不平行的向量。",
                    "FixedWorld FaceSDF の頭部軸は有限・非ゼロかつ非平行である必要があります。");
            return StyleValidationResult.Ok;
        }

        if (bone.Mode == StyleBoneTrackingMode.SelectedBone)
        {
            if (string.IsNullOrWhiteSpace(bone.BoneName))
                return Error("SelectedBone FaceSDF requires a non-empty BoneName.",
                    "骨骼追踪模式的 FaceSDF 需要提供非空骨骼名称。",
                    "SelectedBone モードの FaceSDF には空でないボーン名が必要です。");
            var localFwd = bone.LocalForward ?? DefaultHeadLocalForward;
            var localUp = bone.LocalUp ?? DefaultHeadLocalUp;
            if (!IsValidDirectionPair(localFwd, localUp))
                return Error("SelectedBone FaceSDF local forward and up axes must be finite, nonzero, and non-parallel.",
                    "FaceSDF 本地骨骼前向与上向轴必须为有限、非零且不平行的向量。",
                    "SelectedBone FaceSDF のローカル前方・上方向軸は有限・非ゼロかつ非平行である必要があります。");
            return StyleValidationResult.Ok;
        }

        return Error($"Unknown FaceSDF bone tracking mode '{bone.Mode}'.",
            $"未知的 FaceSDF 骨骼追踪模式“{bone.Mode}”。",
            $"不明な FaceSDF ボーントラッキングモード '{bone.Mode}' です。");
    }

    public static StyleValidationResult ValidateTextureSlot(
        StyleMaterialValidationContext context,
        StyleMaterialBindingData binding,
        string slotKey,
        bool required,
        bool checkDimensions = true)
    {
        if (binding.TextureSlots is null || !binding.TextureSlots.TryGetValue(slotKey, out int texIndex))
        {
            return required
                ? Error($"Mode '{binding.ModeId}' requires texture slot '{slotKey}'.", $"模式 '{binding.ModeId}' 缺少必需的贴图槽位 '{slotKey}'。", $"モード '{binding.ModeId}' にはテクスチャスロット '{slotKey}' が必要です。")
                : StyleValidationResult.Ok;
        }

        if (texIndex < 0)
        {
            return required
                ? Error($"Required texture slot '{slotKey}' must reference a valid texture (got {texIndex}).", $"贴图槽位 '{slotKey}' 未指定有效贴图（索引 {texIndex}）。", $"必須テクスチャスロット '{slotKey}' に有効なテクスチャが指定されていません（{texIndex}）。")
                : StyleValidationResult.Ok;
        }

        if (texIndex >= context.SourceTextureCount)
            return Error($"Texture slot '{slotKey}' index {texIndex} is outside the {context.SourceTextureCount}-texture source layout.", $"贴图槽位 '{slotKey}' 索引 {texIndex} 超出模型贴图数量范围（{context.SourceTextureCount}）。", $"テクスチャスロット '{slotKey}' のインデックス {texIndex} が範囲外です（最大 {context.SourceTextureCount}）。");

        if (checkDimensions && context.SourceTextureDimensions is { } dims && texIndex < dims.Count)
        {
            var (w, h) = dims[texIndex];
            if (w <= 0 || h <= 0)
                return Error($"Texture slot '{slotKey}' has invalid dimensions {w}x{h}.", $"贴图槽位 '{slotKey}' 引用了无效尺寸的贴图（{w}x{h}）。", $"テクスチャスロット '{slotKey}' のサイズ {w}x{h} が無効です。");
        }

        return StyleValidationResult.Ok;
    }

    public static StyleValidationResult ValidateNumberRange(StyleMaterialBindingData binding, string key, double min, double max)
    {
        if (binding.NumberValues is null || !binding.NumberValues.TryGetValue(key, out double val))
            return StyleValidationResult.Ok;
        if (!double.IsFinite(val) || val < min || val > max)
            return Error($"Parameter '{key}' must be finite and in [{min}, {max}] (got {val}).", $"参数 '{key}' 必须为 [{min}, {max}] 范围内的有限数值（收到 {val}）。", $"パラメータ '{key}' は [{min}, {max}] の有限値である必要があります（値: {val}）。");
        return StyleValidationResult.Ok;
    }

    public static StyleValidationResult ValidateVector3Range(
        StyleMaterialBindingData binding,
        string key,
        float min,
        float max,
        bool requireExactLength3 = false)
    {
        if (binding.VectorValues is null || !binding.VectorValues.TryGetValue(key, out float[]? vec))
            return StyleValidationResult.Ok;
        if (vec is null || (requireExactLength3 ? vec.Length != 3 : vec.Length < 3))
            return Error($"Vector parameter '{key}' must contain 3 components.", $"向量参数 '{key}' 必须包含 3 个分量。", $"ベクトルパラメータ '{key}' には 3 成分が必要です。");
        for (int i = 0; i < 3; i++)
        {
            if (!float.IsFinite(vec[i]) || vec[i] < min || vec[i] > max)
                return Error($"Vector parameter '{key}[{i}]' must be finite and in [{min}, {max}] (got {vec[i]}).", $"向量参数 '{key}[{i}]' 必须在 [{min}, {max}] 范围内（收到 {vec[i]}）。", $"ベクトルパラメータ '{key}[{i}]' は [{min}, {max}] の範囲内である必要があります（値: {vec[i]}）。");
        }
        return StyleValidationResult.Ok;
    }

    public static StyleValidationResult ValidateHairNumericRanges(StyleMaterialBindingData hair)
    {
        StyleValidationResult r;
        if (!(r = ValidateNumberRange(hair, "highlightCoefficient", 0.0, 1.0)).IsValid) return r;
        if (!(r = ValidateNumberRange(hair, "highlightBrightness", -1.0, 10.0)).IsValid) return r;
        if (!(r = ValidateNumberRange(hair, "shadowCoefficient", 0.0, 1.0)).IsValid) return r;
        if (!(r = ValidateNumberRange(hair, "shadowSoftness", 0.1, 1.0)).IsValid) return r;
        return ValidateNumberRange(hair, "intensity", 0.0, 16.0);
    }

    public static StyleValidationResult ValidateBodyMatcapNumericAndColorRanges(
        StyleMaterialBindingData body,
        bool requireExactColorLength3)
    {
        StyleValidationResult r;
        if (!(r = ValidateNumberRange(body, "normalStrength", 0.0, 8.0)).IsValid) return r;
        if (!(r = ValidateNumberRange(body, "detailStrength", 0.0, 1.0)).IsValid) return r;
        if (!(r = ValidateNumberRange(body, "metallicSaturation", 0.0, 4.0)).IsValid) return r;
        if (!(r = ValidateNumberRange(body, "highlightCoefficient", -1.0, 1.0)).IsValid) return r;
        if (!(r = ValidateNumberRange(body, "highlightStrength", 0.0, 1.0)).IsValid) return r;
        if (!(r = ValidateNumberRange(body, "rotationRadians", -65536.0, 65536.0)).IsValid) return r;
        if (!(r = ValidateNumberRange(body, "shadowCoefficient", 0.0, 1.0)).IsValid) return r;
        if (!(r = ValidateNumberRange(body, "shadowSoftness", 0.00001, 1.0)).IsValid) return r;
        if (!(r = ValidateNumberRange(body, "shadowColorStrength", 0.0, 1.0)).IsValid) return r;
        if (!(r = ValidateNumberRange(body, "warmBandStrength", 0.0, 1.0)).IsValid) return r;
        if (!(r = ValidateNumberRange(body, "rimStrength", 0.0, 1.0)).IsValid) return r;
        if (!(r = ValidateNumberRange(body, "rimSize", 0.0, 4.0)).IsValid) return r;
        if (!(r = ValidateNumberRange(body, "rimDirectionRadians", -65536.0, 65536.0)).IsValid) return r;
        if (!(r = ValidateVector3Range(body, "shadowColor", 0f, 1f, requireExactColorLength3)).IsValid) return r;
        return ValidateVector3Range(body, "rimColor", 0f, 1f, requireExactColorLength3);
    }

    // -------------------------------------------------------------------------
    // Shared StarRail / WutheringWaves hair & body MatCap payload builders
    // -------------------------------------------------------------------------

    public static (byte[] ConstantBuffer, StyleTextureBinding[] Textures) BuildHairDrawPayload(
        StyleDrawContext context,
        StyleMaterialBindingData binding,
        bool allowAlphaChannel,
        bool strictRequiredSlots,
        bool filterNonFinite)
    {
        float ReadFloat(string key, float fallback)
            => filterNonFinite ? GetFiniteFloat(binding, key, fallback) : (float)GetDouble(binding, key, fallback);
        int ReadSlot(string key)
            => ResolveComposedTextureIndex(context, strictRequiredSlots ? GetRequiredSlotOrThrow(binding, key) : GetSlotOrDefault(binding, key));

        float alphaFlag = allowAlphaChannel && string.Equals(GetStringOrNull(binding, "highlightChannel"), "Alpha", StringComparison.Ordinal)
            ? 1f : 0f;

        var cb = new StyleConstantBufferBuilder()
            .Write(new Vector4(
                ReadFloat("highlightCoefficient", 0f),
                ReadFloat("highlightBrightness", 2f),
                ReadFloat("shadowCoefficient", 0.5f),
                ReadFloat("shadowSoftness", 0.5f)))
            .Write(new Vector4(ReadFloat("intensity", 0.1f), alphaFlag, 0f, 0f))
            .ToArray();

        return (cb, [PointTexture(0, ReadSlot("highlight")), PointTexture(1, ReadSlot("shadow"))]);
    }

    public static BodyMatcapInputs ReadBodyMatcapInputs(
        StyleDrawContext context,
        StyleMaterialBindingData binding,
        bool strictRequiredSlots,
        bool filterNonFinite,
        bool convertColorsToLinear,
        bool clampUvChannel)
    {
        float ReadFloat(string key, float fallback)
            => filterNonFinite ? GetFiniteFloat(binding, key, fallback) : (float)GetDouble(binding, key, fallback);
        int ReadSlot(string key)
            => ResolveComposedTextureIndex(context, strictRequiredSlots ? GetRequiredSlotOrThrow(binding, key) : GetSlotOrDefault(binding, key));

        var matcapEncoding = ParseColorEncoding(GetString(binding, "matcapEncoding", "LinearRgb"), out bool isBgr);
        double rawUv = filterNonFinite ? GetFiniteDouble(binding, "uvChannel", 0.0) : GetDouble(binding, "uvChannel", 0.0);
        int uvChannel = (int)Math.Round(rawUv);
        if (clampUvChannel)
            uvChannel = Math.Clamp(uvChannel, 0, 4);

        var shadowColor = GetVector3(binding, "shadowColor", DefaultBodyShadowColor);
        var rimColor = GetVector3(binding, "rimColor", DefaultBodyRimColor);
        if (convertColorsToLinear)
        {
            shadowColor = SrgbToLinearV2(shadowColor);
            rimColor = SrgbToLinearV2(rimColor);
        }

        return new BodyMatcapInputs(
            NormalStrength: ReadFloat("normalStrength", 1f),
            DetailStrength: ReadFloat("detailStrength", 1f),
            MetallicSaturation: ReadFloat("metallicSaturation", 1f),
            HighlightCoefficient: ReadFloat("highlightCoefficient", 0f),
            HighlightStrength: ReadFloat("highlightStrength", 1f),
            RotationRadians: ReadFloat("rotationRadians", 0f),
            ShadowCoefficient: ReadFloat("shadowCoefficient", 0.5f),
            ShadowSoftness: ReadFloat("shadowSoftness", 0.1f),
            ShadowColorStrength: ReadFloat("shadowColorStrength", 1f),
            WarmBandStrength: ReadFloat("warmBandStrength", 0.25f),
            ShadowColor: shadowColor,
            RimColor: rimColor,
            RimStrength: ReadFloat("rimStrength", 0f),
            RimSize: ReadFloat("rimSize", 0.75f),
            RimDirectionRadians: ReadFloat("rimDirectionRadians", 0f),
            IsBgr: isBgr,
            UvChannel: uvChannel,
            Textures:
            [
                PointTexture(0, ReadSlot("normal")),
                PointTexture(1, ReadSlot("detail")),
                PointTexture(2, ReadSlot("mask")),
                PointTexture(3, ReadSlot("matcap"), matcapEncoding),
            ]);
    }
}
