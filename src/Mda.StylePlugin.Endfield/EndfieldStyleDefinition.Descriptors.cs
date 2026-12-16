// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Plugins.Contracts;

namespace Mda.StylePlugin.Endfield;

public sealed partial class EndfieldStyleDefinition
{
    private static IReadOnlyList<StyleParameterDescriptor> BuildStyleParameters()
    {
        var scopeDesc = LocalizedText.From(
            "Applies to ordinary PMX materials only (dedicated FaceSDF, Radial Hair, Rim, and MatCap bindings use their own mode parameters).",
            zhCn: "仅作用于普通 PMX 材质（专用面部 SDF、径向头发、边缘光与 MatCap 绑定由其各自模式参数控制）。",
            en: "Applies to ordinary PMX materials only (dedicated FaceSDF, Radial Hair, Rim, and MatCap bindings use their own mode parameters).",
            ja: "通常の PMX マテリアルのみに適用されます（専用の顔 SDF・放射状ヘア・リム・MatCap バインディングは各モードのパラメータを使用します）。");
        return
        [
            new StyleParameterDescriptor("shadowStrength", LocalizedText.From("Shadow Strength", zhCn: "风格化阴影强度", en: "Shadow Strength", ja: "シャドウ強度"), StyleParameterKind.Float, Description: scopeDesc, DefaultNumber: StylizedDefaults.ShadowStrength, MinNumber: 0, MaxNumber: 1, Step: 0.01),
            new StyleParameterDescriptor("shadowValue", LocalizedText.From("Shadow Value", zhCn: "阴影明度", en: "Shadow Value", ja: "シャドウ明度"), StyleParameterKind.Float, Description: scopeDesc, DefaultNumber: StylizedDefaults.ShadowValue, MinNumber: 0, MaxNumber: 1, Step: 0.01),
            new StyleParameterDescriptor("shadowHue", LocalizedText.From("Shadow Hue", zhCn: "阴影色相加深", en: "Shadow Hue", ja: "シャドウ色相深化"), StyleParameterKind.Float, Description: scopeDesc, DefaultNumber: StylizedDefaults.ShadowHue, MinNumber: 0, MaxNumber: 1, Step: 0.01),
            new StyleParameterDescriptor("shadowTint", LocalizedText.From("Shadow Tint", zhCn: "阴影色调", en: "Shadow Tint", ja: "シャドウティント"), StyleParameterKind.Color3, Description: scopeDesc, DefaultVector: [StylizedDefaults.ShadowTint.X, StylizedDefaults.ShadowTint.Y, StylizedDefaults.ShadowTint.Z], MinNumber: 0, MaxNumber: 1),
            new StyleParameterDescriptor("warmColor", LocalizedText.From("Warm Band Color", zhCn: "交界暖带色", en: "Warm Band Color", ja: "境界暖色バンド"), StyleParameterKind.Color3, Description: scopeDesc, DefaultVector: [StylizedDefaults.WarmColor.X, StylizedDefaults.WarmColor.Y, StylizedDefaults.WarmColor.Z], MinNumber: 0, MaxNumber: 1),
            new StyleParameterDescriptor("warmStrength", LocalizedText.From("Warm Band Strength", zhCn: "交界暖带强度", en: "Warm Band Strength", ja: "境界暖色強度"), StyleParameterKind.Float, Description: scopeDesc, DefaultNumber: StylizedDefaults.WarmStrength, MinNumber: 0, MaxNumber: 1, Step: 0.01),
            new StyleParameterDescriptor("rimEdge", LocalizedText.From("Rim Edge", zhCn: "边缘光阈值", en: "Rim Edge", ja: "リム閾値"), StyleParameterKind.Float, Description: scopeDesc, DefaultNumber: StylizedDefaults.RimEdge, MinNumber: 0, MaxNumber: 1, Step: 0.01),
            new StyleParameterDescriptor("rimStrength", LocalizedText.From("Rim Strength", zhCn: "边缘光强度", en: "Rim Strength", ja: "リム強度"), StyleParameterKind.Float, Description: scopeDesc, DefaultNumber: StylizedDefaults.RimStrength, MinNumber: 0, MaxNumber: 1, Step: 0.01),
            new StyleParameterDescriptor("saturation", LocalizedText.From("Saturation", zhCn: "饱和度", en: "Saturation", ja: "彩度"), StyleParameterKind.Float, Description: scopeDesc, DefaultNumber: StylizedDefaults.Saturation, MinNumber: 0, MaxNumber: 2, Step: 0.01),
            new StyleParameterDescriptor("contrast", LocalizedText.From("Contrast", zhCn: "对比度", en: "Contrast", ja: "コントラスト"), StyleParameterKind.Float, Description: scopeDesc, DefaultNumber: StylizedDefaults.Contrast, MinNumber: -0.5, MaxNumber: 0.5, Step: 0.01),
            new StyleParameterDescriptor("brightness", LocalizedText.From("Brightness", zhCn: "亮度", en: "Brightness", ja: "明るさ"), StyleParameterKind.Float, Description: scopeDesc, DefaultNumber: StylizedDefaults.Brightness, MinNumber: 0.5, MaxNumber: 2, Step: 0.01),
            new StyleParameterDescriptor("outlineValue", LocalizedText.From("Outline Value", zhCn: "描边明度", en: "Outline Value", ja: "輪郭線明度"), StyleParameterKind.Float, Description: scopeDesc, DefaultNumber: StylizedDefaults.OutlineValue, MinNumber: 0.05, MaxNumber: 1, Step: 0.01),
            new StyleParameterDescriptor("outlineSaturation", LocalizedText.From("Outline Saturation", zhCn: "描边饱和度", en: "Outline Saturation", ja: "輪郭線彩度"), StyleParameterKind.Float, Description: scopeDesc, DefaultNumber: StylizedDefaults.OutlineSaturation, MinNumber: 0, MaxNumber: 2, Step: 0.01),
        ];
    }

    private static IReadOnlyList<StyleMaterialModeDescriptor> CreateMaterialModes() =>
    [
        new StyleMaterialModeDescriptor(
            ModeId: FaceSdfModeId,
            DisplayName: LocalizedText.From("Face SDF (EndfieldRgbCmM)", zhCn: "面部 SDF（EndfieldRgbCmM）", en: "Face SDF (EndfieldRgbCmM)", ja: "顔 SDF（EndfieldRgbCmM）"),
            AllowedRoles: [StyleMaterialRole.Face],
            Parameters:
            [
                new("transition", LocalizedText.From("Transition", zhCn: "过渡宽度", en: "Transition", ja: "遷移幅"), StyleParameterKind.Float,
                    DefaultNumber: 1.0, MinNumber: 0.001, MaxNumber: 100.0, Step: 0.01),
                new("offset", LocalizedText.From("Offset", zhCn: "阴影偏移", en: "Offset", ja: "オフセット"), StyleParameterKind.Float,
                    DefaultNumber: 1.0, MinNumber: -2.0, MaxNumber: 2.0, Step: 0.01),
                new("encoding", LocalizedText.From("Encoding", zhCn: "编码格式", en: "Encoding", ja: "エンコーディング"), StyleParameterKind.Enum,
                    DefaultString: "EndfieldRgbCmM", EnumOptions: [new("EndfieldRgbCmM", LocalizedText.From("EndfieldRgbCmM"))])
            ],
            TextureInputs:
            [
                new("primary", LocalizedText.From("Face SDF RGB Map", zhCn: "面部 SDF RGB 贴图", en: "Face SDF RGB Map", ja: "顔 SDF RGB マップ"),
                    Required: true, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip),
                new("secondary", LocalizedText.From("Combined cm_M Map", zhCn: "组合 cm_M 贴图", en: "Combined cm_M Map", ja: "複合 cm_M マップ"),
                    Required: true, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip)
            ],
            SupportsBoneTracking: true,
            BoneAxisDefaults: new StyleBoneAxisDefaults(
                LocalForward: DefaultHeadLocalForward,
                LocalUp: DefaultHeadLocalUp,
                WorldForward: new Vector3(0f, 0f, -1f),
                WorldRight: new Vector3(1f, 0f, 0f),
                DefaultUseSelectedBone: true)),
        new StyleMaterialModeDescriptor(
            ModeId: HairModeId,
            DisplayName: LocalizedText.From("Radial Hair", zhCn: "径向发丝高光", en: "Radial Hair", ja: "放射状ヘア"),
            AllowedRoles: [StyleMaterialRole.Hair],
            Parameters:
            [
                new("paletteColor", LocalizedText.From("Palette Color", zhCn: "调色盘基色", en: "Palette Color", ja: "パレットカラー"),
                    StyleParameterKind.Color3, DefaultVector: [0.2f, 0.2f, 0.2f]),
                new("brightness", LocalizedText.From("Brightness", zhCn: "亮度增量", en: "Brightness", ja: "明度"),
                    StyleParameterKind.Float, DefaultNumber: 0.0, MinNumber: -10.0, MaxNumber: 10.0, Step: 0.05)
            ],
            TextureInputs:
            [
                new("texture", LocalizedText.From("Green Radial Mask", zhCn: "Green 径向高光遮罩", en: "Green Radial Mask", ja: "Green 放射マスク"),
                    Required: true, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip)
            ]) { ReplacesOrdinaryPmxTreatment = true },
        new StyleMaterialModeDescriptor(
            ModeId: RimModeId,
            DisplayName: LocalizedText.From("Fresnel Rim", zhCn: "物理菲涅尔边缘光", en: "Fresnel Rim", ja: "フレネルリム"),
            AllowedRoles: [StyleMaterialRole.Body, StyleMaterialRole.Hair],
            Parameters:
            [
                new("baseColor", LocalizedText.From("Base Color", zhCn: "基准底色", en: "Base Color", ja: "ベースカラー"),
                    StyleParameterKind.Color3, DefaultVector: [0.5f, 0.5f, 0.5f]),
                new("rimColor", LocalizedText.From("Rim Color", zhCn: "边缘光颜色", en: "Rim Color", ja: "リムカラー"),
                    StyleParameterKind.Color3, DefaultVector: [1f, 1f, 1f]),
                new("edgeSize", LocalizedText.From("Edge Size", zhCn: "边缘宽度", en: "Edge Size", ja: "エッジサイズ"),
                    StyleParameterKind.Float, DefaultNumber: 0.2, MinNumber: -16.0, MaxNumber: 16.0, Step: 0.02),
                new("edgeStrength", LocalizedText.From("Edge Strength", zhCn: "边缘光强度", en: "Edge Strength", ja: "エッジ強度"),
                    StyleParameterKind.Float, DefaultNumber: 0.0, MinNumber: -32.0, MaxNumber: 32.0, Step: 0.02),
                new("directionRadians", LocalizedText.From("Direction (rad)", zhCn: "方向（弧度）", en: "Direction (rad)", ja: "方向（ラジアン）"),
                    StyleParameterKind.Float, DefaultNumber: 5.5, MinNumber: -6.283185, MaxNumber: 6.283185, Step: 0.05),
                new("rangeStrength", LocalizedText.From("Range Strength", zhCn: "范围基准强度", en: "Range Strength", ja: "レンジ強度"),
                    StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: -32.0, MaxNumber: 32.0, Step: 0.05),
                new("radialStrength", LocalizedText.From("Radial Strength", zhCn: "径向基准强度", en: "Radial Strength", ja: "ラジアル強度"),
                    StyleParameterKind.Float, DefaultNumber: 0.0, MinNumber: -32.0, MaxNumber: 32.0, Step: 0.05)
            ],
            TextureInputs: Array.Empty<StyleTextureSlotDescriptor>()),
        new StyleMaterialModeDescriptor(
            ModeId: MatcapModeId,
            DisplayName: LocalizedText.From("MatCap", zhCn: "MikkTSpace MatCap", en: "MatCap", ja: "MikkTSpace MatCap"),
            AllowedRoles: [StyleMaterialRole.Body, StyleMaterialRole.Hair],
            Parameters:
            [
                new("matcapEncoding", LocalizedText.From("MatCap Encoding", zhCn: "MatCap 色彩编码", en: "MatCap Encoding", ja: "MatCap エンコーディング"),
                    StyleParameterKind.Enum, DefaultString: "LinearRgb",
                    EnumOptions: [new("LinearRgb", LocalizedText.From("Linear RGB")), new("SrgbRgb", LocalizedText.From("sRGB")), new("Srgb", LocalizedText.From("sRGB (Legacy)"))]),
                new("uvChannel", LocalizedText.From("UV Channel", zhCn: "UV 通道", en: "UV Channel", ja: "UV チャンネル"),
                    StyleParameterKind.Int, DefaultNumber: 0, MinNumber: 0, MaxNumber: 4, Step: 1),
                new("baseColor", LocalizedText.From("Base Color", zhCn: "基准底色", en: "Base Color", ja: "ベースカラー"),
                    StyleParameterKind.Color3, DefaultVector: [0.5f, 0.5f, 0.5f]),
                new("highlightColor", LocalizedText.From("Highlight Color", zhCn: "高光叠加色", en: "Highlight Color", ja: "ハイライトカラー"),
                    StyleParameterKind.Color3, DefaultVector: [0f, 0f, 0f]),
                new("normalStrength", LocalizedText.From("Normal Strength", zhCn: "法线强度", en: "Normal Strength", ja: "法線強度"),
                    StyleParameterKind.Float, DefaultNumber: 2.0, MinNumber: -32.0, MaxNumber: 32.0, Step: 0.05),
                new("rotationRadians", LocalizedText.From("Rotation (rad)", zhCn: "旋转（弧度）", en: "Rotation (rad)", ja: "回転（ラジアン）"),
                    StyleParameterKind.Float, DefaultNumber: 0.0, MinNumber: -6.283185, MaxNumber: 6.283185, Step: 0.05),
                new("highlightCoefficient", LocalizedText.From("Highlight Coefficient", zhCn: "高光门控系数", en: "Highlight Coefficient", ja: "ハイライト係数"),
                    StyleParameterKind.Float, DefaultNumber: 0.0, MinNumber: -32.0, MaxNumber: 32.0, Step: 0.01),
                new("shadowHardness", LocalizedText.From("Shadow Hardness", zhCn: "阴影硬度", en: "Shadow Hardness", ja: "シャドウ硬さ"),
                    StyleParameterKind.Float, DefaultNumber: 0.5, MinNumber: -16.0, MaxNumber: 16.0, Step: 0.01),
                new("lightControlDirection", LocalizedText.From("Light Control Direction", zhCn: "光控方向", en: "Light Control Direction", ja: "ライト制御方向"),
                    StyleParameterKind.Vector3, DefaultVector: [0f, 0f, 1f]),
                new("baselineStrength", LocalizedText.From("Baseline Strength", zhCn: "基准总强度", en: "Baseline Strength", ja: "ベースライン強度"),
                    StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: -32.0, MaxNumber: 32.0, Step: 0.05),
                new("coupleEndfieldPalette", LocalizedText.From("Couple Endfield Palette", zhCn: "耦合终末地调色盘", en: "Couple Endfield Palette", ja: "Endfield パレット連携"),
                    StyleParameterKind.Bool, DefaultBool: false)
            ],
            TextureInputs:
            [
                new("normal", LocalizedText.From("Packed Normal Map", zhCn: "切线空间法线贴图", en: "Packed Normal Map", ja: "法線マップ"),
                    Required: true, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip),
                new("p", LocalizedText.From("P Gate Map", zhCn: "P 门控贴图", en: "P Gate Map", ja: "P ゲートマップ"),
                    Required: true, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip),
                new("matcap", LocalizedText.From("MatCap Color Map", zhCn: "MatCap 颜色贴图", en: "MatCap Color Map", ja: "MatCap カラーマップ"),
                    Required: true, Encoding: StyleTextureEncoding.SrgbColor, MipRule: StyleTextureMipRule.PointNoMip)
            ]) { ReplacesOrdinaryPmxTreatment = true },
        new StyleMaterialModeDescriptor(
            ModeId: PaletteModeId,
            DisplayName: LocalizedText.From("Downstream Palette", zhCn: "下游调色盘", en: "Downstream Palette", ja: "パレット"),
            AllowedRoles: [StyleMaterialRole.Body, StyleMaterialRole.Hair],
            Parameters:
            [
                new("paletteReceivedLightLinearRgb", LocalizedText.From("Received Light (Linear RGB)", zhCn: "受光色（线性 RGB）", en: "Received Light (Linear RGB)", ja: "受光色（リニア RGB）"),
                    StyleParameterKind.Color3, DefaultVector: [0f, 0f, 0f]),
                new("paletteEmissionStrength", LocalizedText.From("Emission Strength", zhCn: "自发光强度", en: "Emission Strength", ja: "エミッション強度"),
                    StyleParameterKind.Float, DefaultNumber: 0.0, MinNumber: -32.0, MaxNumber: 32.0, Step: 0.05),
                new("paletteUniformEmissionBlue", LocalizedText.From("Uniform Emission Blue", zhCn: "统一自发光 Blue", en: "Uniform Emission Blue", ja: "均一エミッション Blue"),
                    StyleParameterKind.Float, DefaultNumber: 0.0, MinNumber: -16.0, MaxNumber: 16.0, Step: 0.01),
                new("paletteLightInfluence", LocalizedText.From("Light Influence", zhCn: "受光影响度", en: "Light Influence", ja: "ライト影響度"),
                    StyleParameterKind.Float, DefaultNumber: 0.0, MinNumber: -32.0, MaxNumber: 32.0, Step: 0.01),
                new("paletteDensity", LocalizedText.From("Wave Density", zhCn: "波纹密度", en: "Wave Density", ja: "波紋密度"),
                    StyleParameterKind.Float, DefaultNumber: 0.0, MinNumber: -32.0, MaxNumber: 32.0, Step: 0.05),
                new("paletteEmissionInputMode", LocalizedText.From("Emission Input Mode", zhCn: "自发光输入模式", en: "Emission Input Mode", ja: "エミッション入力モード"),
                    StyleParameterKind.Enum, DefaultString: "Uniform",
                    EnumOptions: [new("Uniform", LocalizedText.From("Uniform")), new("Texture", LocalizedText.From("Texture"))]),
                new("paletteReceivedLightInputMode", LocalizedText.From("Received Light Input Mode", zhCn: "受光输入模式", en: "Received Light Input Mode", ja: "受光入力モード"),
                    StyleParameterKind.Enum, DefaultString: "Uniform",
                    EnumOptions: [new("Uniform", LocalizedText.From("Uniform")), new("Texture", LocalizedText.From("Texture")), new("RendererDiffuse", LocalizedText.From("RendererDiffuse"))])
            ],
            TextureInputs:
            [
                new("paletteEmission", LocalizedText.From("Emission Blue Map", zhCn: "自发光 Blue 贴图", en: "Emission Blue Map", ja: "エミッション Blue マップ"),
                    Required: false, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip),
                new("paletteReceivedLight", LocalizedText.From("Received Light Map", zhCn: "受光贴图", en: "Received Light Map", ja: "受光マップ"),
                    Required: false, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip)
            ]),
        new StyleMaterialModeDescriptor(
            ModeId: BaseImageModeId,
            DisplayName: LocalizedText.From("Base Image & Shadow LUT", zhCn: "基色贴图与阴影 LUT", en: "Base Image & Shadow LUT", ja: "ベース画像とシャドウ LUT"),
            AllowedRoles: [StyleMaterialRole.Body, StyleMaterialRole.Hair],
            Parameters:
            [
                new("baseImageLinearRgb", LocalizedText.From("Base Color (Linear RGB)", zhCn: "基色（线性 RGB）", en: "Base Color (Linear RGB)", ja: "ベースカラー（リニア RGB）"),
                    StyleParameterKind.Color3, DefaultVector: [1f, 1f, 1f]),
                new("baseModelColor", LocalizedText.From("Model Color", zhCn: "模型色", en: "Model Color", ja: "モデルカラー"),
                    StyleParameterKind.Color3, DefaultVector: [1f, 1f, 1f]),
                new("baseShadowColor", LocalizedText.From("Shadow Color", zhCn: "阴影色", en: "Shadow Color", ja: "シャドウカラー"),
                    StyleParameterKind.Color3, DefaultVector: [1f, 1f, 1f]),
                new("baseColorMultiplier", LocalizedText.From("Color Multiplier", zhCn: "颜色乘数", en: "Color Multiplier", ja: "カラー乗数"),
                    StyleParameterKind.Color3, DefaultVector: [1f, 1f, 1f]),
                new("baseShadowFactor", LocalizedText.From("Shadow Factor", zhCn: "阴影因子", en: "Shadow Factor", ja: "シャドウ係数"),
                    StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: -32.0, MaxNumber: 32.0, Step: 0.05),
                new("baseWarmTint", LocalizedText.From("Warm Tint", zhCn: "暖色调混合", en: "Warm Tint", ja: "ウォームティント"),
                    StyleParameterKind.Float, DefaultNumber: 0.0, MinNumber: -32.0, MaxNumber: 32.0, Step: 0.01),
                new("baseContrast", LocalizedText.From("Contrast", zhCn: "对比度", en: "Contrast", ja: "コントラスト"),
                    StyleParameterKind.Float, DefaultNumber: 0.0, MinNumber: -4.0, MaxNumber: 4.0, Step: 0.05),
                new("baseSaturation", LocalizedText.From("Saturation", zhCn: "饱和度", en: "Saturation", ja: "彩度"),
                    StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: -16.0, MaxNumber: 16.0, Step: 0.05),
                new("baseDetailBlue", LocalizedText.From("Detail Blue", zhCn: "细节 Blue", en: "Detail Blue", ja: "ディテール Blue"),
                    StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: -16.0, MaxNumber: 16.0, Step: 0.05),
                new("baseShadowStrength", LocalizedText.From("Shadow Strength", zhCn: "阴影强度", en: "Shadow Strength", ja: "シャドウ強度"),
                    StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: -32.0, MaxNumber: 32.0, Step: 0.05),
                new("baseInputMode", LocalizedText.From("Base Input Mode", zhCn: "基色输入模式", en: "Base Input Mode", ja: "ベース入力モード"),
                    StyleParameterKind.Enum, DefaultString: "Uniform", EnumOptions: [new("Uniform", LocalizedText.From("Uniform")), new("Texture", LocalizedText.From("Texture"))]),
                new("baseEncoding", LocalizedText.From("Base Encoding", zhCn: "基色编码", en: "Base Encoding", ja: "ベースエンコーディング"),
                    StyleParameterKind.Enum, DefaultString: "LinearRgb", EnumOptions: [new("LinearRgb", LocalizedText.From("Linear RGB")), new("SrgbRgb", LocalizedText.From("sRGB")), new("Srgb", LocalizedText.From("sRGB (Legacy)"))]),
                new("detailInputMode", LocalizedText.From("Detail Input Mode", zhCn: "细节输入模式", en: "Detail Input Mode", ja: "ディテール入力モード"),
                    StyleParameterKind.Enum, DefaultString: "Uniform", EnumOptions: [new("Uniform", LocalizedText.From("Uniform")), new("Texture", LocalizedText.From("Texture"))]),
                new("shadowInputMode", LocalizedText.From("Shadow Input Mode", zhCn: "阴影输入模式", en: "Shadow Input Mode", ja: "シャドウ入力モード"),
                    StyleParameterKind.Enum, DefaultString: "Uniform", EnumOptions: [new("Uniform", LocalizedText.From("Uniform")), new("Texture", LocalizedText.From("Texture"))]),
                new("hasFacingBase", LocalizedText.From("Enable Facing Base", zhCn: "启用视角基色乘法", en: "Enable Facing Base", ja: "Facing Base 有効化"),
                    StyleParameterKind.Bool, DefaultBool: false),
                new("facingBaseBlend", LocalizedText.From("Facing Base Blend", zhCn: "视角基色混合", en: "Facing Base Blend", ja: "Facing Base ブレンド"),
                    StyleParameterKind.Float, DefaultNumber: 0.0, MinNumber: 0.0, MaxNumber: 1.0, Step: 0.01),
                new("hasBaseDirectionalShadow", LocalizedText.From("Enable Directional Shadow", zhCn: "启用方向阴影", en: "Enable Directional Shadow", ja: "ディレクショナルシャドウ有効化"),
                    StyleParameterKind.Bool, DefaultBool: false),
                new("baseDirectionalShadowWorldDirection", LocalizedText.From("Directional Shadow Direction", zhCn: "方向阴影方向", en: "Directional Shadow Direction", ja: "ディレクショナルシャドウ方向"),
                    StyleParameterKind.Vector3, DefaultVector: [0f, 0f, 1f]),
                new("baseDirectionalShadowWidth", LocalizedText.From("Directional Shadow Width", zhCn: "方向阴影宽度", en: "Directional Shadow Width", ja: "ディレクショナルシャドウ幅"),
                    StyleParameterKind.Float, DefaultNumber: 0.3, MinNumber: -4.0, MaxNumber: 4.0, Step: 0.02),
                new("baseDirectionalShadowNormalStrength", LocalizedText.From("Directional Shadow Normal Strength", zhCn: "方向阴影法线强度", en: "Directional Shadow Normal Strength", ja: "ディレクショナルシャドウ法線強度"),
                    StyleParameterKind.Float, DefaultNumber: 2.0, MinNumber: 0.0, MaxNumber: 16.0, Step: 0.05)
            ],
            TextureInputs:
            [
                new("baseImage", LocalizedText.From("Base Color Map", zhCn: "基色贴图", en: "Base Color Map", ja: "ベースカラーマップ"),
                    Required: false, Encoding: StyleTextureEncoding.SrgbColor, MipRule: StyleTextureMipRule.PointNoMip),
                new("baseImageDetail", LocalizedText.From("Detail Blue Map", zhCn: "细节贴图", en: "Detail Blue Map", ja: "ディテールマップ"),
                    Required: false, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip),
                new("baseImageShadow", LocalizedText.From("Shadow Red Map", zhCn: "阴影贴图", en: "Shadow Red Map", ja: "シャドウマップ"),
                    Required: false, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip)
            ]),
        new StyleMaterialModeDescriptor(
            ModeId: HighlightRangeModeId,
            DisplayName: LocalizedText.From("Highlight Range", zhCn: "高光范围", en: "Highlight Range", ja: "ハイライト範囲"),
            AllowedRoles: [StyleMaterialRole.Body, StyleMaterialRole.Hair],
            Parameters:
            [
                new("highlightRangeOverallBrightness", LocalizedText.From("Overall Brightness", zhCn: "整体基准亮度", en: "Overall Brightness", ja: "全体明度"),
                    StyleParameterKind.Float, DefaultNumber: 0.22, MinNumber: 0.0, MaxNumber: 4.0, Step: 0.02),
                new("highlightRangeHighlightBrightness", LocalizedText.From("Highlight Brightness", zhCn: "高光区亮度", en: "Highlight Brightness", ja: "ハイライト明度"),
                    StyleParameterKind.Float, DefaultNumber: 0.12, MinNumber: 0.0, MaxNumber: 4.0, Step: 0.02),
                new("highlightRangeDirectionalShadowWorldDirection", LocalizedText.From("Directional Shadow Direction", zhCn: "方向阴影方向", en: "Directional Shadow Direction", ja: "ディレクショナルシャドウ方向"),
                    StyleParameterKind.Vector3, DefaultVector: [0f, 0f, 1f]),
                new("highlightRangeDirectionalShadowWidth", LocalizedText.From("Directional Shadow Width", zhCn: "方向阴影宽度", en: "Directional Shadow Width", ja: "ディレクショナルシャドウ幅"),
                    StyleParameterKind.Float, DefaultNumber: 0.3, MinNumber: -4.0, MaxNumber: 4.0, Step: 0.02),
                new("highlightRangeDirectionalShadowNormalStrength", LocalizedText.From("Directional Shadow Normal Strength", zhCn: "方向阴影法线强度", en: "Directional Shadow Normal Strength", ja: "ディレクショナルシャドウ法線強度"),
                    StyleParameterKind.Float, DefaultNumber: 2.0, MinNumber: 0.0, MaxNumber: 16.0, Step: 0.05)
            ],
            TextureInputs: Array.Empty<StyleTextureSlotDescriptor>())
    ];
}
