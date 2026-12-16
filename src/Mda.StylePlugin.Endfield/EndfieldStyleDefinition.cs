// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.Numerics;
using Yukiori.Plugins.Contracts;

namespace Mda.StylePlugin.Endfield;

/// <summary>
/// Rendering style definition for Arknights: Endfield.
/// </summary>
public sealed partial class EndfieldStyleDefinition : RenderingStyleDefinitionBase, IModernV2RenderingStyleDefinition
{
    public const string CanonicalStyleId = "endfield";
    public const string FaceSdfModeId = "face-sdf";
    public const string HairModeId = "hair";
    public const string RimModeId = "rim";
    public const string MatcapModeId = "matcap";
    public const string PaletteModeId = "palette";
    public const string BaseImageModeId = "base-image";
    public const string HighlightRangeModeId = "highlight-range";

    private static readonly LocalizedText StyleDisplayName = LocalizedText.From(
        "Arknights: Endfield", zhCn: "明日方舟：终末地", en: "Arknights: Endfield", ja: "アークナイツ：エンドフィールド");

    private static readonly LocalizedText StyleDescription = LocalizedText.From(
        "Arknights: Endfield stylized rendering with ordinary PMX cel shading (softened face shadow, bright base tone, grazing edge weight, hair micro-striation, backface darkening), global sliders, three-knot diffuse response, EndfieldRgbCmM FaceSDF, radial hair, Fresnel rim, MikkTSpace MatCap, downstream palette, and base-image shadow LUT.",
        zhCn: "明日方舟：终末地风格化渲染：普通 PMX 材质采用弱化面部阴影、清透偏亮基调、视角厚重边缘、发丝波纹微质感、背面压暗与全局参数调节；另支持三段式漫反射、EndfieldRgbCmM 面部 SDF、径向发丝高光、物理菲涅尔边缘光、MikkTSpace MatCap、下游调色盘与基色阴影 LUT。",
        en: "Arknights: Endfield stylized rendering with ordinary PMX cel shading (softened face shadow, bright base tone, grazing edge weight, hair micro-striation, backface darkening), global sliders, three-knot diffuse response, EndfieldRgbCmM FaceSDF, radial hair, Fresnel rim, MikkTSpace MatCap, downstream palette, and base-image shadow LUT.",
        ja: "アークナイツ：エンドフィールドスタイル：通常 PMX マテリアルに柔らかな顔陰影・清涼で明るい基調・視角エッジウェイト・髪波紋微質感・裏面暗化とグローバルパラメータを備え、3ノット拡散応答、EndfieldRgbCmM FaceSDF、放射状ヘア、フレネルリム、MikkTSpace MatCap、パレット、ベース画像シャドウ LUT に対応。");

    private static readonly StyleOutlineDefaults OutlineDefaults = new() { RespectMaterialEdgeFlag = true };
    private static readonly StyleToonResponseDefaults ToonDefaults = new(Threshold: 0.5f, TransitionWidth: 0.1f);
    private static readonly StyleFaceEyeDefaults FaceEyeDefaults = new(
        FaceNormalShadeStrength: 0.18f,
        FaceGeometricShadowStrength: 0.12f,
        EyeGeometricShadowStrength: 0.08f);

    private static readonly StyleStylizedShadingParameters StylizedDefaults = new(
        ShadowStrength: 1f,
        ShadowValue: 0.80f,
        ShadowHue: 0.50f,
        ShadowTint: new Vector3(1f, 0.96f, 0.94f),
        FaceFlatten: 0f,
        WarmColor: new Vector3(1f, 0.88f, 0.74f),
        WarmStrength: 0.62f,
        RimEdge: 0.48f,
        RimStrength: 0.38f,
        Saturation: 1.02f,
        Contrast: 0f,
        Brightness: 1.28f,
        OutlineValue: 0.62f,
        OutlineSaturation: 1.10f);

    private static readonly IReadOnlyDictionary<StyleMaterialRole, StyleMaterialTreatmentParameters> RoleTreatments =
        new ReadOnlyDictionary<StyleMaterialRole, StyleMaterialTreatmentParameters>(
            new Dictionary<StyleMaterialRole, StyleMaterialTreatmentParameters>
            {
                [StyleMaterialRole.Body] = new(
                    Saturation: 1f,
                    TransitionWidthScale: 0.6f,
                    ValueContrast: -0.08f,
                    ShadeGamma: 1.25f,
                    HairHighlightStrength: 0f,
                    HairHighlightWidth: 0.12f),
                [StyleMaterialRole.Hair] = new(
                    Saturation: 1f,
                    TransitionWidthScale: 0.7f,
                    ValueContrast: -0.05f,
                    ShadeGamma: 1.20f,
                    HairHighlightStrength: 0.30f,
                    HairHighlightWidth: 0.12f),
                [StyleMaterialRole.Face] = new(),
                [StyleMaterialRole.Eye] = new(),
            });

    private static readonly Vector3 DefaultHeadLocalForward = new(0f, 0f, -1f);
    private static readonly Vector3 DefaultHeadLocalUp = new(0f, 1f, 0f);

    private static readonly IReadOnlyList<StyleMaterialModeDescriptor> Modes = CreateMaterialModes();
    private static readonly IReadOnlyList<StyleParameterDescriptor> StyleGlobalParameterDescriptors = BuildStyleParameters();
    private static readonly IReadOnlyList<StyleShaderModule> ShaderModules = EndfieldShaders.CreateModules();
    private static readonly IReadOnlyList<StyleV2ShaderModule> V2ShaderModules = EndfieldShaders.CreateV2Modules();

    public override string StyleId => CanonicalStyleId;
    public override LocalizedText DisplayName => StyleDisplayName;
    public override LocalizedText Description => StyleDescription;
    public override string Author => "MDA";
    public override Version Version { get; } = new(1, 0, 0);
    public override bool SupportsMaterialRoleGuessing => true;
    public override StyleOutlineDefaults DefaultOutline => OutlineDefaults;
    public override StyleToonResponseDefaults DefaultToonResponse => ToonDefaults;
    public override StyleStylizedShadingParameters DefaultStylizedShading => StylizedDefaults;
    public override StyleFaceEyeDefaults DefaultFaceEye => FaceEyeDefaults;
    public override IReadOnlyDictionary<StyleMaterialRole, StyleMaterialTreatmentParameters> DefaultRoleTreatments => RoleTreatments;
    public override IReadOnlyList<StyleMaterialModeDescriptor> MaterialModes => Modes;
    public override IReadOnlyList<StyleParameterDescriptor> StyleParameters => StyleGlobalParameterDescriptors;

    public override IReadOnlyList<StyleShaderModule> GetShaderModules() => ShaderModules;

    public StyleShaderAbiVersion SupportedShaderAbi => StyleShaderAbiVersion.V2;

    public IReadOnlyList<StyleV2ShaderModule> GetV2ShaderModules() => V2ShaderModules;

    public override StyleMaterialClassification ClassifyMaterial(StyleMaterialInspectionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.ExplicitRole is { } explicitRole)
            return new StyleMaterialClassification(explicitRole);

        if (context.Bindings is { Count: > 0 })
        {
            bool hasFaceSdf = false;
            bool hasHair = false;
            bool hasSurfaceMode = false;

            foreach (var binding in context.Bindings)
            {
                if (binding is null || !string.Equals(binding.StyleId, CanonicalStyleId, StringComparison.Ordinal))
                    continue;

                switch (binding.ModeId)
                {
                    case FaceSdfModeId:
                        hasFaceSdf = true;
                        break;
                    case HairModeId:
                        hasHair = true;
                        break;
                    case RimModeId:
                    case MatcapModeId:
                    case PaletteModeId:
                    case BaseImageModeId:
                    case HighlightRangeModeId:
                        hasSurfaceMode = true;
                        break;
                }
            }

            if (hasFaceSdf)
                return new StyleMaterialClassification(StyleMaterialRole.Face);
            if (hasHair)
                return new StyleMaterialClassification(StyleMaterialRole.Hair);
            if (hasSurfaceMode)
            {
                if (context.GuessMaterialRoles && !string.IsNullOrWhiteSpace(context.MaterialName))
                {
                    var guessed = GuessMaterialRole(context.MaterialName);
                    if (guessed is StyleMaterialRole.Body or StyleMaterialRole.Hair)
                        return new StyleMaterialClassification(guessed);
                }
                return new StyleMaterialClassification(StyleMaterialRole.Body);
            }
        }

        return new StyleMaterialClassification(ResolveMaterialRole(context));
    }

    public override StyleValidationResult ValidateMaterial(StyleMaterialValidationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Bindings is null || context.Bindings.Count == 0)
            return StyleValidationResult.Ok;

        foreach (var b in context.Bindings)
        {
            if (b is null)
                return Error("Material bindings cannot contain null.",
                    "材质绑定列表不能包含空条目。",
                    "マテリアルバインディングに null を含めることはできません。");
            if (!string.Equals(b.StyleId, CanonicalStyleId, StringComparison.Ordinal))
                return Error($"Binding StyleId '{b.StyleId}' does not match '{CanonicalStyleId}'.",
                    $"绑定 StyleId “{b.StyleId}”不属于终末地风格。",
                    $"バインディングの StyleId '{b.StyleId}' は '{CanonicalStyleId}' と一致しません。");
        }

        if (!TryParseBindings(context.Bindings, out var parsed, out var parseError))
            return parseError!;

        if (parsed.FaceSdf is { } faceSdf)
            return ValidateFaceSdf(context, faceSdf);

        if (parsed.Hair is { } hair)
        {
            var err = ValidateHair(context, hair);
            if (!err.IsValid) return err;
        }

        if (parsed.Rim is { } rim)
        {
            var err = ValidateRim(context, rim);
            if (!err.IsValid) return err;
        }

        if (parsed.Matcap is not null)
        {
            var err = ValidateMatcapChain(context, parsed);
            if (!err.IsValid) return err;
        }
        else
        {
            if (parsed.HighlightRange is not null)
                return Error("Endfield highlight range requires an Endfield MatCap binding on the same material.",
                    "终末地高光范围模式需要同一材质上绑定 Endfield MatCap。",
                    "エンドフィールドのハイライト範囲は同一マテリアル上の Endfield MatCap バインディングを必要とします。");
            if (parsed.Palette is not null)
                return Error("Endfield downstream palette requires an Endfield MatCap binding with CoupleEndfieldPalette enabled.",
                    "终末地下游调色盘需要同一材质上绑定且启用 CoupleEndfieldPalette 的 MatCap。",
                    "エンドフィールドのパレットには CoupleEndfieldPalette を有効にした MatCap が必要です。");
            if (parsed.BaseImage is not null)
                return Error("Endfield BaseImage requires both Endfield MatCap and Palette bindings on the same material.",
                    "终末地 BaseImage 需要同一材质上的 MatCap 与调色盘绑定。",
                    "エンドフィールドの BaseImage には MatCap とパレットの両方のバインディングが必要です。");
        }

        return StyleValidationResult.Ok;
    }

    public override IReadOnlyList<StyleSceneTextureRequest> GetSceneTextureRequests(StyleMaterialBindingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var active = FilterBindings(context.Bindings);
        if (active.Count == 0 || !TryParseBindings(active, out var parsed, out _))
            return Array.Empty<StyleSceneTextureRequest>();

        var requests = new List<StyleSceneTextureRequest>();
        if (parsed.FaceSdf is { } face)
        {
            if (face.PrimarySlot >= 0)
                requests.Add(new StyleSceneTextureRequest(face.PrimarySlot, StyleTextureEncoding.Linear, StyleTextureMipRule.PointNoMip));
            if (face.SecondarySlot >= 0)
                requests.Add(new StyleSceneTextureRequest(face.SecondarySlot, StyleTextureEncoding.Linear, StyleTextureMipRule.PointNoMip));
            return requests;
        }

        if (parsed.Hair is { } hair && hair.TextureSlot >= 0)
            requests.Add(new StyleSceneTextureRequest(hair.TextureSlot, StyleTextureEncoding.Linear, StyleTextureMipRule.PointNoMip, IsOptional: true));

        if (parsed.Matcap is { } matcap)
        {
            if (matcap.NormalSlot >= 0)
                requests.Add(new StyleSceneTextureRequest(matcap.NormalSlot, StyleTextureEncoding.Linear, StyleTextureMipRule.PointNoMip, IsOptional: true));
            if (matcap.PSlot >= 0)
                requests.Add(new StyleSceneTextureRequest(matcap.PSlot, StyleTextureEncoding.Linear, StyleTextureMipRule.PointNoMip, IsOptional: true));
            if (matcap.MatcapSlot >= 0)
            {
                var enc = ParseColorEncoding(matcap.MatcapEncoding, out _);
                requests.Add(new StyleSceneTextureRequest(matcap.MatcapSlot, enc, StyleTextureMipRule.PointNoMip, IsOptional: true));
            }
        }

        if (parsed.Palette is { } palette)
        {
            if (string.Equals(palette.EmissionInputMode, "Texture", StringComparison.Ordinal) && palette.EmissionSlot is >= 0)
                requests.Add(new StyleSceneTextureRequest(palette.EmissionSlot.Value, StyleTextureEncoding.Linear, StyleTextureMipRule.PointNoMip, IsOptional: true));
            if (string.Equals(palette.ReceivedLightInputMode, "Texture", StringComparison.Ordinal) && palette.ReceivedLightSlot is >= 0)
                requests.Add(new StyleSceneTextureRequest(palette.ReceivedLightSlot.Value, StyleTextureEncoding.Linear, StyleTextureMipRule.PointNoMip, IsOptional: true));
        }

        if (parsed.BaseImage is { } baseImg)
        {
            if (string.Equals(baseImg.BaseInputMode, "Texture", StringComparison.Ordinal) && baseImg.BaseSlot is >= 0)
            {
                var enc = ParseColorEncoding(baseImg.BaseEncoding, out _);
                requests.Add(new StyleSceneTextureRequest(baseImg.BaseSlot.Value, enc, StyleTextureMipRule.PointNoMip, IsOptional: true));
            }
            if (string.Equals(baseImg.DetailInputMode, "Texture", StringComparison.Ordinal) && baseImg.DetailSlot is >= 0)
                requests.Add(new StyleSceneTextureRequest(baseImg.DetailSlot.Value, StyleTextureEncoding.Linear, StyleTextureMipRule.PointNoMip, IsOptional: true));
            if (string.Equals(baseImg.ShadowInputMode, "Texture", StringComparison.Ordinal) && baseImg.ShadowSlot is >= 0)
                requests.Add(new StyleSceneTextureRequest(baseImg.ShadowSlot.Value, StyleTextureEncoding.Linear, StyleTextureMipRule.PointNoMip, IsOptional: true));
        }

        return requests;
    }

    public override bool RequiresSourceGeometry(StyleMaterialBindingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var active = FilterBindings(context.Bindings);
        return active.Count > 0 && TryParseBindings(active, out var parsed, out _) && parsed.Matcap is not null;
    }

    public override StyleBoneTransformRequest? GetBoneTransformRequest(StyleMaterialBindingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var active = FilterBindings(context.Bindings);
        if (active.Count == 0 || !TryParseBindings(active, out var parsed, out _) || parsed.FaceSdf is null)
            return null;

        var bone = parsed.FaceSdf.BoneBinding;
        if (bone is { Mode: StyleBoneTrackingMode.SelectedBone } && !string.IsNullOrWhiteSpace(bone.BoneName))
        {
            return new StyleBoneTransformRequest(
                bone.BoneName.Trim(),
                bone.LocalForward ?? DefaultHeadLocalForward,
                bone.LocalUp ?? DefaultHeadLocalUp);
        }

        return null;
    }

    private static List<StyleMaterialBindingData> FilterBindings(IReadOnlyList<StyleMaterialBindingData>? bindings)
    {
        var result = new List<StyleMaterialBindingData>();
        if (bindings is null) return result;
        foreach (var b in bindings)
        {
            if (b is not null && string.Equals(b.StyleId, CanonicalStyleId, StringComparison.Ordinal))
                result.Add(b);
        }
        return result;
    }

    private static StyleTextureEncoding ParseColorEncoding(string value, out bool isBgr)
    {
        isBgr = value is "LinearBgr" or "SrgbBgr";
        return value is "SrgbRgb" or "Srgb" or "SrgbBgr"
            ? StyleTextureEncoding.SrgbColor
            : StyleTextureEncoding.Linear;
    }

    private static bool TryOrthonormalize(Vector3 rawForward, Vector3 rawRight, out Vector3 forward, out Vector3 right)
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

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    private static StyleValidationResult Error(string en, string zhCn, string ja) =>
        StyleValidationResult.Error(LocalizedText.From(en, zhCn: zhCn, en: en, ja: ja));
}
