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
    private StyleValidationResult ValidateFaceSdf(StyleMaterialValidationContext context, ParsedFaceSdf face)
    {
        if (context.ResolvedRole != StyleMaterialRole.Face)
            return Error("Dedicated FaceSDF requires an explicitly selected Face material role.",
                "专用 FaceSDF 需要材质角色显式指定为 Face。",
                "専用 FaceSDF には Face マテリアルロールの明示的な指定が必要です。");

        if (face.PrimarySlot < 0 || face.PrimarySlot >= context.SourceTextureCount)
            return Error("FaceSDF primary texture slot is out of range.",
                "FaceSDF 主贴图槽位超出有效范围。",
                "FaceSDF プライマリテクスチャスロットが範囲外です。");

        if (face.SecondarySlot < 0 || face.SecondarySlot >= context.SourceTextureCount)
            return Error("EndfieldRgbCmM FaceSDF requires an in-range secondary texture slot.",
                "EndfieldRgbCmM FaceSDF 需要有效的次要（cm_M）贴图槽位。",
                "EndfieldRgbCmM FaceSDF には有効なセカンダリ（cm_M）テクスチャスロットが必要です。");

        if (!string.Equals(face.Encoding, "EndfieldRgbCmM", StringComparison.Ordinal))
            return Error($"Endfield FaceSDF requires 'EndfieldRgbCmM' encoding, got '{face.Encoding}'.",
                $"终末地 FaceSDF 仅支持 'EndfieldRgbCmM' 编码，当前为“{face.Encoding}”。",
                $"エンドフィールド FaceSDF は 'EndfieldRgbCmM' エンコーディングのみサポートします（指定値: '{face.Encoding}'）。");

        if (!float.IsFinite(face.Transition) || face.Transition is < 0.001f or > 100f)
            return Error("FaceSDF transition must be finite and in [0.001, 100].",
                "FaceSDF 过渡宽度必须为有限值且位于 [0.001, 100]。",
                "FaceSDF の遷移幅は [0.001, 100] の範囲の有限値である必要があります。");

        if (!float.IsFinite(face.Offset) || face.Offset is < -2f or > 2f)
            return Error("FaceSDF offset must be finite and in [-2, 2].",
                "FaceSDF 偏移量必须为有限值且位于 [-2, 2]。",
                "FaceSDF オフセットは [-2, 2] の範囲の有限値である必要があります。");

        return ValidateBoneBinding(face.BoneBinding);
    }

    private static StyleValidationResult ValidateHair(StyleMaterialValidationContext context, ParsedHair hair)
    {
        if (context.ResolvedRole != StyleMaterialRole.Hair)
            return Error("Dedicated Endfield radial hair requires an explicitly selected Hair material role.",
                "终末地径向头发模式需要材质角色显式指定为 Hair。",
                "エンドフィールド放射状ヘアには Hair マテリアルロールの明示的な指定が必要です。");

        if (hair.TextureSlot < 0 || hair.TextureSlot >= context.SourceTextureCount)
            return Error("Endfield radial hair texture slot is out of range.",
                "终末地径向头发贴图槽位超出有效范围。",
                "エンドフィールド放射状ヘアのテクスチャスロットが範囲外です。");

        if (!InRange(hair.PaletteColor, 0f, 16f))
            return Error("Endfield radial hair PaletteColor channels must be finite and in [0, 16].",
                "终末地径向头发调色盘颜色分量必须为有限值且位于 [0, 16]。",
                "エンドフィールド放射状ヘアの PaletteColor 各成分は [0, 16] の有限値である必要があります。");

        if (!float.IsFinite(hair.Brightness) || hair.Brightness is < -10f or > 10f)
            return Error("Endfield radial hair Brightness must be finite and in [-10, 10].",
                "终末地径向头发亮度必须为有限值且位于 [-10, 10]。",
                "エンドフィールド放射状ヘアの Brightness は [-10, 10] の有限値である必要があります。");

        return StyleValidationResult.Ok;
    }

    private static StyleValidationResult ValidateRim(StyleMaterialValidationContext context, ParsedRim rim)
    {
        if (context.ResolvedRole is not (StyleMaterialRole.Body or StyleMaterialRole.Hair))
            return Error("Explicit Endfield rim requires Body or Hair role.",
                "终末地边缘光模式需要材质角色为 Body 或 Hair。",
                "エンドフィールドのリムモードには Body または Hair ロールが必要です。");

        if (!InRange(rim.BaseColor, 0f, 16f) || !InRange(rim.RimColor, 0f, 16f))
            return Error("Explicit rim palette channels must be finite and in [0, 16].",
                "边缘光颜色与底色分量必须为有限值且位于 [0, 16]。",
                "リムパレットの各成分は [0, 16] の有限値である必要があります。");

        if (!InScalarBound(rim.EdgeSize, 16f) || !InScalarBound(rim.EdgeStrength, 32f)
            || !InScalarBound(rim.DirectionRadians, 65536f)
            || !InScalarBound(rim.RangeStrength, 32f) || !InScalarBound(rim.RadialStrength, 32f))
            return Error("Explicit rim scalar parameter is outside its finite bounds.",
                "边缘光标量参数超出允许的有限范围。",
                "リムのスカラーパラメータが許容範囲外です。");

        return StyleValidationResult.Ok;
    }

    private StyleValidationResult ValidateMatcapChain(StyleMaterialValidationContext context, ParsedEndfieldBindings parsed)
    {
        if (context.ResolvedRole is not (StyleMaterialRole.Body or StyleMaterialRole.Hair))
            return Error("Explicit Endfield MatCap requires Body or Hair role.",
                "终末地 MatCap 模式需要材质角色为 Body 或 Hair。",
                "エンドフィールド MatCap には Body または Hair ロールが必要です。");

        var m = parsed.Matcap!;
        if (m.NormalSlot < 0 || m.NormalSlot >= context.SourceTextureCount
            || m.PSlot < 0 || m.PSlot >= context.SourceTextureCount
            || m.MatcapSlot < 0 || m.MatcapSlot >= context.SourceTextureCount)
            return Error("Endfield MatCap normal, P, or matcap texture slot is out of range.",
                "终末地 MatCap 的法线、P 或 MatCap 贴图槽位超出范围。",
                "エンドフィールド MatCap の法線・P・MatCap テクスチャスロットが範囲外です。");

        if (m.MatcapEncoding is not ("LinearRgb" or "SrgbRgb" or "Srgb" or "LinearBgr" or "SrgbBgr"))
            return Error($"Unsupported MatCap encoding '{m.MatcapEncoding}'.",
                $"不支持的 MatCap 编码“{m.MatcapEncoding}”。",
                $"未対応の MatCap エンコーディング '{m.MatcapEncoding}' です。");

        if (!m.UvChannelValid)
            return Error("Endfield MatCap UV channel must be an integer in [0, 4].",
                "终末地 MatCap UV 通道必须为 [0, 4] 之间的整数。",
                "エンドフィールド MatCap の UV チャンネルは [0, 4] の整数である必要があります。");

        if (m.GeneratorRevision is not null && !string.Equals(m.GeneratorRevision, "mikk-v1", StringComparison.Ordinal))
            return Error($"MatCap requires the supported 'mikk-v1' tangent generator revision, got '{m.GeneratorRevision}'.",
                $"MatCap 需要受支持的 'mikk-v1' 切线生成器版本，当前为“{m.GeneratorRevision}”。",
                $"MatCap には 'mikk-v1' タンジェント生成リビジョンが必要です（指定値: '{m.GeneratorRevision}'）。");

        if (!InRange(m.BaseColor, 0f, 16f) || !InRange(m.HighlightColor, 0f, 16f))
            return Error("Explicit MatCap palette channels must be finite and in [0, 16].",
                "MatCap 调色盘颜色分量必须为有限值且位于 [0, 16]。",
                "MatCap パレットの各成分は [0, 16] の有限値である必要があります。");

        if (!InScalarBound(m.NormalStrength, 32f) || !InScalarBound(m.RotationRadians, 65536f)
            || !InScalarBound(m.HighlightCoefficient, 32f) || !InScalarBound(m.ShadowHardness, 16f)
            || !InScalarBound(m.BaselineStrength, 32f))
            return Error("Explicit MatCap scalar parameter is outside its finite bounds.",
                "MatCap 标量参数超出允许的有限范围。",
                "MatCap スカラーパラメータが許容範囲外です。");

        if (m.LightControlDirection is { } ldir && (!IsFinite(ldir) || ldir.LengthSquared() is <= 0f or > 1e20f))
            return Error("Explicit world light-control direction must be finite, nonzero, and normalizable.",
                "世界空间光控方向必须为有限、非零且可归一化的向量。",
                "ワールドライト制御方向は有限・非ゼロかつ正規化可能である必要があります。");

        // Coupling validation verbatim from D3D12CharacterMaterialStyle & D3D12ViewEndfieldMatcapBindings
        if (parsed.Rim is not null || parsed.Hair is not null)
        {
            if (!m.CoupleEndfieldPalette)
                return Error("Same-material MatCap plus rim/radial hair requires CoupleEndfieldPalette=true.",
                    "同一材质上组合 MatCap 与边缘光或径向头发时，必须启用 CoupleEndfieldPalette。",
                    "同一マテリアル上で MatCap とリムまたは放射状ヘアを併用する場合、CoupleEndfieldPalette を有効にする必要があります。");
            if (parsed.Rim is { } r && r.BaseColor != m.BaseColor)
                return Error("Coupled Endfield MatCap and rim require the exact same BaseColor.",
                    "耦合的终末地 MatCap 与边缘光必须使用完全相同的 BaseColor。",
                    "連携する Endfield MatCap とリムには完全に同一の BaseColor が必要です。");
            if (parsed.Hair is { } h && h.PaletteColor != m.BaseColor)
                return Error("Coupled Endfield MatCap and radial hair require the exact same BaseColor / PaletteColor.",
                    "耦合的终末地 MatCap 与径向头发必须使用完全相同的 BaseColor / PaletteColor。",
                    "連携する Endfield MatCap と放射状ヘアには同一の BaseColor / PaletteColor が必要です。");
            if (parsed.Rim is { } r2 && m.BaselineStrength != r2.RangeStrength + r2.RadialStrength)
                return Error("Coupled MatCap BaselineStrength must equal rim RangeStrength + RadialStrength.",
                    "耦合的 MatCap BaselineStrength 必须等于边缘光 RangeStrength + RadialStrength。",
                    "連携 MatCap の BaselineStrength はリムの RangeStrength + RadialStrength と等しい必要があります。");
            if (parsed.Hair is not null && parsed.Rim is { RadialStrength: not 0f })
                return Error("Coupled MatCap with radial hair requires rim RadialStrength = 0 to avoid double-counting P.",
                    "耦合 MatCap 与径向头发同时启用时，边缘光的 RadialStrength 必须为 0，以避免重复计算 P。",
                    "放射状ヘアと連携する MatCap では二重加算を防ぐためリムの RadialStrength を 0 にする必要があります。");
        }

        if (parsed.HighlightRange is { } hr)
        {
            if (!float.IsFinite(hr.OverallBrightness) || hr.OverallBrightness is < 0f or > 4f
                || !float.IsFinite(hr.HighlightBrightness) || hr.HighlightBrightness is < 0f or > 4f)
                return Error("HighlightRange OverallBrightness and HighlightBrightness must be finite in [0, 4].",
                    "高光范围亮度参数必须为有限值且位于 [0, 4]。",
                    "HighlightRange の明度パラメータは [0, 4] の有限値である必要があります。");
            if (!hr.HasDirectionalShadow)
                return Error("Endfield HighlightRange requires an explicit directional shadow.",
                    "终末地 HighlightRange 需要显式方向阴影配置。",
                    "エンドフィールド HighlightRange には明示的なディレクショナルシャドウが必要です。");
            var dirErr = ValidateDirectionalShadow(hr.DirectionalShadowWorldDirection, hr.DirectionalShadowWidth, hr.DirectionalShadowNormalStrength);
            if (!dirErr.IsValid) return dirErr;
        }

        if (parsed.Palette is { } palette)
        {
            if (!m.CoupleEndfieldPalette)
                return Error("Downstream palette requires CoupleEndfieldPalette=true on the MatCap binding.",
                    "下游调色盘需要 MatCap 绑定启用 CoupleEndfieldPalette。",
                    "下流パレットには MatCap バインディングで CoupleEndfieldPalette=true が必要です。");

            var paletteErr = ValidatePalette(context, palette);
            if (!paletteErr.IsValid) return paletteErr;

            if (parsed.BaseImage is { } baseImg)
            {
                var baseErr = ValidateBaseImage(context, baseImg);
                if (!baseErr.IsValid) return baseErr;
            }

            var domainErr = ValidatePaletteAdapterDomain(parsed);
            if (!domainErr.IsValid) return domainErr;
        }
        else if (parsed.BaseImage is not null)
        {
            return Error("Endfield BaseImage requires a downstream Palette binding on the same material.",
                "终末地 BaseImage 需要同一材质上的下游调色盘绑定。",
                "エンドフィールド BaseImage には同一マテリアル上の下流パレットバインディングが必要です。");
        }

        return StyleValidationResult.Ok;
    }

    private static StyleValidationResult ValidatePalette(StyleMaterialValidationContext context, ParsedPalette p)
    {
        if (!InRange(p.ReceivedLightLinearRgb, -16f, 16f)
            || !InScalarBound(p.UniformEmissionBlue, 16f)
            || !InScalarBound(p.EmissionStrength, 32f)
            || !InScalarBound(p.LightInfluence, 32f)
            || !InScalarBound(p.Density, 32f))
            return Error("Endfield palette parameter is outside its finite bounds.",
                "终末地调色盘参数超出允许的有限范围。",
                "エンドフィールドパレットパラメータが許容範囲外です。");

        if (p.EmissionInputMode is not ("Uniform" or "Texture"))
            return Error($"Invalid palette EmissionInputMode '{p.EmissionInputMode}'. Expected 'Uniform' or 'Texture'.",
                $"无效的自发光输入模式“{p.EmissionInputMode}”，应为 'Uniform' 或 'Texture'。",
                $"無効な EmissionInputMode '{p.EmissionInputMode}' です。'Uniform' または 'Texture' を指定してください。");

        if (p.ReceivedLightInputMode is not ("Uniform" or "Texture" or "RendererDiffuse"))
            return Error($"Invalid palette ReceivedLightInputMode '{p.ReceivedLightInputMode}'.",
                $"无效的受光输入模式“{p.ReceivedLightInputMode}”。",
                $"無効な ReceivedLightInputMode '{p.ReceivedLightInputMode}' です。");

        if (string.Equals(p.EmissionInputMode, "Texture", StringComparison.Ordinal))
        {
            if (p.EmissionSlot is null || p.EmissionSlot < 0 || p.EmissionSlot >= context.SourceTextureCount)
                return Error("Palette texture emission mode requires an in-range 'paletteEmission' texture slot.",
                    "调色盘贴图自发光模式需要有效的 'paletteEmission' 贴图槽位。",
                    "テクスチャエミッションモードには有効な 'paletteEmission' スロットが必要です。");
        }
        else if (p.EmissionSlot is >= 0)
        {
            return Error("Non-texture emission input cannot carry a 'paletteEmission' texture slot.",
                "非贴图自发光模式不能携带 'paletteEmission' 贴图槽位。",
                "非テクスチャエミッション入力に 'paletteEmission' スロットは指定できません。");
        }

        if (string.Equals(p.ReceivedLightInputMode, "Texture", StringComparison.Ordinal))
        {
            if (p.ReceivedLightSlot is null || p.ReceivedLightSlot < 0 || p.ReceivedLightSlot >= context.SourceTextureCount)
                return Error("Palette texture received-light mode requires an in-range 'paletteReceivedLight' texture slot.",
                    "调色盘贴图受光模式需要有效的 'paletteReceivedLight' 贴图槽位。",
                    "テクスチャ受光モードには有効な 'paletteReceivedLight' スロットが必要です。");
        }
        else if (p.ReceivedLightSlot is >= 0)
        {
            return Error("Non-texture received-light input cannot carry a 'paletteReceivedLight' texture slot.",
                "非贴图受光模式不能携带 'paletteReceivedLight' 贴图槽位。",
                "非テクスチャ受光入力に 'paletteReceivedLight' スロットは指定できません。");
        }

        return StyleValidationResult.Ok;
    }

    private static StyleValidationResult ValidateBaseImage(StyleMaterialValidationContext context, ParsedBaseImage b)
    {
        if (b.HasDirectionalShadow && string.Equals(b.ShadowInputMode, "Texture", StringComparison.Ordinal))
            return Error("Directional shadow and explicit shadow texture are mutually exclusive.",
                "方向阴影与显式阴影贴图不能同时启用。",
                "ディレクショナルシャドウと明示的なシャドウテクスチャは同時に使用できません。");

        if (!InRange(b.BaseImageLinearRgb, -16f, 16f)
            || !InRange(b.ModelColor, -16f, 16f)
            || !InRange(b.ShadowColor, -16f, 16f)
            || !InRange(b.ColorMultiplier, -16f, 16f)
            || !InScalarBound(b.ShadowFactor, 32f)
            || !InScalarBound(b.WarmTint, 32f)
            || !InScalarBound(b.Contrast, 4f)
            || !InScalarBound(b.Saturation, 16f)
            || !InScalarBound(b.DetailBlue, 16f)
            || !InScalarBound(b.ShadowStrength, 32f))
            return Error("Endfield BaseImage parameter is outside its finite bounds.",
                "终末地 BaseImage 参数超出允许的有限范围。",
                "エンドフィールド BaseImage パラメータが許容範囲外です。");

        if (b.BaseInputMode is not ("Uniform" or "Texture")
            || b.DetailInputMode is not ("Uniform" or "Texture")
            || b.ShadowInputMode is not ("Uniform" or "Texture"))
            return Error("BaseImage inputs support only 'Uniform' or 'Texture' mode.",
                "BaseImage 输入仅支持 'Uniform' 或 'Texture' 模式。",
                "BaseImage 入力は 'Uniform' または 'Texture' モードのみサポートします。");

        if (b.BaseEncoding is not ("LinearRgb" or "SrgbRgb" or "Srgb" or "LinearBgr" or "SrgbBgr"))
            return Error($"Unsupported BaseImage encoding '{b.BaseEncoding}'.",
                $"不支持的 BaseImage 编码“{b.BaseEncoding}”。",
                $"未対応の BaseImage エンコーディング '{b.BaseEncoding}' です。");

        if (string.Equals(b.BaseInputMode, "Uniform", StringComparison.Ordinal)
            && !string.Equals(b.BaseEncoding, "LinearRgb", StringComparison.Ordinal))
            return Error("Uniform base RGB must be explicitly 'LinearRgb'.",
                "统一基色数值模式下编码必须显式为 'LinearRgb'。",
                "均一ベース RGB モードではエンコーディングが 'LinearRgb' である必要があります。");

        var slotErr = ValidateInputSlot(b.BaseInputMode, b.BaseSlot, "baseImage", context.SourceTextureCount)
            ?? ValidateInputSlot(b.DetailInputMode, b.DetailSlot, "baseImageDetail", context.SourceTextureCount)
            ?? ValidateInputSlot(b.ShadowInputMode, b.ShadowSlot, "baseImageShadow", context.SourceTextureCount);
        if (slotErr is not null)
            return slotErr;

        if (b.HasFacingBase && (!float.IsFinite(b.FacingBaseBlend) || b.FacingBaseBlend is < 0f or > 1f))
            return Error("FacingBase blend must be finite and in [0, 1].",
                "FacingBase 混合系数必须为有限值且位于 [0, 1]。",
                "FacingBase ブレンドは [0, 1] の範囲の有限値である必要があります。");

        if (b.HasDirectionalShadow)
        {
            var dirErr = ValidateDirectionalShadow(
                b.DirectionalShadowWorldDirection ?? Vector3.UnitZ,
                b.DirectionalShadowWidth ?? 0.3f,
                b.DirectionalShadowNormalStrength ?? 2f);
            if (!dirErr.IsValid) return dirErr;
        }

        return StyleValidationResult.Ok;
    }

    private static StyleValidationResult? ValidateInputSlot(string mode, int? slot, string name, int textureCount)
    {
        if (string.Equals(mode, "Texture", StringComparison.Ordinal))
        {
            if (slot is null || slot < 0 || slot >= textureCount)
                return Error($"Texture mode for '{name}' requires an in-range texture index.",
                    $"贴图模式下的“{name}”需要有效的源贴图索引。",
                    $"テクスチャモードの '{name}' には有効なテクスチャインデックスが必要です。");
        }
        else if (slot is >= 0)
        {
            return Error($"Uniform mode for '{name}' cannot carry a texture index.",
                $"统一数值模式下的“{name}”不能指定贴图索引。",
                $"均一モードの '{name}' にテクスチャインデックスは指定できません。");
        }
        return null;
    }

    private static StyleValidationResult ValidateDirectionalShadow(Vector3 direction, float width, float normalStrength)
    {
        float length = direction.Length();
        if (!IsFinite(direction) || !float.IsFinite(length) || MathF.Abs(length - 1f) > 1e-4f)
            return Error("Directional shadow WorldDirection must be finite and normalized within 0.0001.",
                "方向阴影的世界方向必须为有限单位向量（误差不超过 0.0001）。",
                "ディレクショナルシャドウの WorldDirection は 0.0001 以内で正規化された有限ベクトルである必要があります。");
        if (!float.IsFinite(width) || width is < -4f or > 4f)
            return Error("Directional shadow Width must be finite and in [-4, 4].",
                "方向阴影宽度必须为有限值且位于 [-4, 4]。",
                "ディレクショナルシャドウの幅は [-4, 4] の有限値である必要があります。");
        if (!float.IsFinite(normalStrength) || normalStrength is < 0f or > 16f)
            return Error("Directional shadow NormalStrength must be finite and in [0, 16].",
                "方向阴影法线强度必须为有限值且位于 [0, 16]。",
                "ディレクショナルシャドウの法線強度は [0, 16] の有限値である必要があります。");
        return StyleValidationResult.Ok;
    }

    private static StyleValidationResult ValidatePaletteAdapterDomain(ParsedEndfieldBindings parsed)
    {
        var parent = parsed.Matcap!;
        var palette = parsed.Palette!;
        var rim = parsed.Rim;
        var hair = parsed.Hair;

        double r = Math.Abs((double)(rim?.EdgeStrength ?? 0f));
        double p = hair is not null ? 0.75 * Math.Abs((double)hair.Brightness + 1.5001001358032227) : 0.0;
        double baseline = Math.Abs((double)parent.BaselineStrength);
        double emissionStrength = parsed.HighlightRange is { } hr
            ? Math.Abs((double)hr.OverallBrightness) + Math.Abs((double)hr.HighlightBrightness)
            : baseline;
        double blue = string.Equals(palette.EmissionInputMode, "Texture", StringComparison.Ordinal)
            ? 1.0 : Math.Abs((double)palette.UniformEmissionBlue);
        double influence = Math.Clamp((double)palette.LightInfluence, 0.0, 1.0);
        var initial = parent.BaseColor;
        double? provided = parsed.BaseImage is { } baseImg ? ComputeBaseImageMagnitude(baseImg) : null;
        var highlight = parent.HighlightColor;
        var light = palette.ReceivedLightLinearRgb;
        var tint = rim?.RimColor ?? Vector3.Zero;
        double litBound = 0, oldHairBound = 0, oldRimBound = 0, baselineBound = 0;

        for (int channel = 0; channel < 3; channel++)
        {
            double oldInitial = initial[channel];
            double cpre = provided ?? oldInitial;
            double cmat = cpre * Math.Max(1.0, highlight[channel]);
            double partial = cmat + cpre * 2.0 * blue * Math.Abs((double)palette.EmissionStrength)
                + influence * (string.Equals(palette.ReceivedLightInputMode, "Texture", StringComparison.Ordinal)
                    ? 1.0 : Math.Abs((double)light[channel]));
            double f = Math.Clamp((double)(rim?.EdgeStrength ?? 0f), 0.0, 1.0);
            double coefficient = f * (2.0 * tint[channel] - 1.0);
            double OverlayBound(double a) => a * Math.Max(1.0, Math.Max(Math.Abs(1.0 + coefficient), Math.Abs(1.0 - coefficient)))
                + Math.Abs(coefficient);
            litBound = Math.Max(litBound, OverlayBound(partial));
            oldHairBound = Math.Max(oldHairBound, oldInitial * p);
            oldRimBound = Math.Max(oldRimBound, r == 0 ? 0.0 : OverlayBound(oldInitial) * (baseline + r) + oldInitial * baseline);
            baselineBound = Math.Max(baselineBound, cpre * baseline);
        }

        double final = litBound * (emissionStrength + r + p);
        double delta = final + baselineBound + oldHairBound + oldRimBound;
        if (!double.IsFinite(delta) || delta > 60_000.0)
            return Error("Endfield downstream palette exceeds the MDA FP16 adapter safety domain; reduce combined colors or strengths.",
                "终末地下游调色盘组合亮度超出 FP16 安全域（60000），请调低颜色或强度参数。",
                "エンドフィールドの下流パレットの合成値が FP16 安全領域を超えています。色または強度を下げてください。");

        return StyleValidationResult.Ok;
    }

    private static double ComputeBaseImageMagnitude(ParsedBaseImage b)
    {
        static double Magnitude(Vector3 v) => Math.Max(Math.Abs((double)v.X), Math.Max(Math.Abs((double)v.Y), Math.Abs((double)v.Z)));
        double x = string.Equals(b.BaseInputMode, "Texture", StringComparison.Ordinal) ? 1.0 : Magnitude(b.BaseImageLinearRgb);
        if (b.HasFacingBase && b.FacingBaseBlend > 0f)
            x = Math.Max(x, x * x);
        double back = Math.Max(x, x * x);
        double contrast = Math.Abs((double)b.Contrast);
        double contrasted = back * (1.0 + contrast) + back * back * contrast;
        double detail = string.Equals(b.DetailInputMode, "Texture", StringComparison.Ordinal) ? 1.0 : Math.Abs(0.5 + 0.5 * b.DetailBlue);
        double shadow = Math.Max(1.0, Math.Max(Magnitude(b.ModelColor), Magnitude(b.ShadowColor)));
        double shadowFactor = Math.Clamp((double)b.ShadowStrength, 0.0, 1.0);
        return contrasted * Magnitude(b.ColorMultiplier) * detail * ((1.0 - shadowFactor) + shadowFactor * shadow);
    }

    private static StyleValidationResult ValidateBoneBinding(StyleBoneAxisBinding? bone)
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

    private static bool IsValidDirectionPair(Vector3 a, Vector3 b)
    {
        if (!IsFinite(a) || !IsFinite(b))
            return false;
        float al2 = a.LengthSquared(), bl2 = b.LengthSquared();
        if (!float.IsFinite(al2) || !float.IsFinite(bl2) || al2 < 1e-12f || bl2 < 1e-12f)
            return false;
        var cross = Vector3.Cross(Vector3.Normalize(a), Vector3.Normalize(b));
        return float.IsFinite(cross.LengthSquared()) && cross.LengthSquared() >= 1e-8f;
    }

    private static bool InRange(Vector3 v, float min, float max)
        => IsFinite(v) && v.X >= min && v.X <= max && v.Y >= min && v.Y <= max && v.Z >= min && v.Z <= max;

    private static bool InScalarBound(float value, float bound)
        => float.IsFinite(value) && value >= -bound && value <= bound;
}
