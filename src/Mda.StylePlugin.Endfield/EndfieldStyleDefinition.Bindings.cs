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
    private sealed record ParsedFaceSdf(
        int PrimarySlot,
        int SecondarySlot,
        float Transition,
        float Offset,
        string Encoding,
        StyleBoneAxisBinding? BoneBinding);

    private sealed record ParsedHair(
        int TextureSlot,
        Vector3 PaletteColor,
        float Brightness);

    private sealed record ParsedRim(
        Vector3 BaseColor,
        Vector3 RimColor,
        float EdgeSize,
        float EdgeStrength,
        float DirectionRadians,
        float RangeStrength,
        float RadialStrength);

    private sealed record ParsedHighlightRange(
        float OverallBrightness,
        float HighlightBrightness,
        bool HasDirectionalShadow,
        Vector3 DirectionalShadowWorldDirection,
        float DirectionalShadowWidth,
        float DirectionalShadowNormalStrength);

    private sealed record ParsedPalette(
        Vector3 ReceivedLightLinearRgb,
        float EmissionStrength,
        float UniformEmissionBlue,
        float LightInfluence,
        float Density,
        string EmissionInputMode,
        int? EmissionSlot,
        string ReceivedLightInputMode,
        int? ReceivedLightSlot)
    {
        internal bool ConsumesEmissionTexture => string.Equals(EmissionInputMode, "Texture", StringComparison.Ordinal) && EmissionStrength != 0f;
        internal bool ConsumesReceivedLightTexture => string.Equals(ReceivedLightInputMode, "Texture", StringComparison.Ordinal) && Math.Clamp(LightInfluence, 0f, 1f) > 0f;
    }

    private sealed record ParsedBaseImage(
        Vector3 BaseImageLinearRgb,
        Vector3 ModelColor,
        Vector3 ShadowColor,
        Vector3 ColorMultiplier,
        float ShadowFactor,
        float WarmTint,
        float Contrast,
        float Saturation,
        float DetailBlue,
        float ShadowStrength,
        string BaseInputMode,
        int? BaseSlot,
        string BaseEncoding,
        string DetailInputMode,
        int? DetailSlot,
        string ShadowInputMode,
        int? ShadowSlot,
        bool HasFacingBase,
        float FacingBaseBlend,
        bool HasDirectionalShadow,
        Vector3? DirectionalShadowWorldDirection,
        float? DirectionalShadowWidth,
        float? DirectionalShadowNormalStrength)
    {
        internal bool ConsumesBaseTexture => string.Equals(BaseInputMode, "Texture", StringComparison.Ordinal);
        internal bool ConsumesDetailTexture => string.Equals(DetailInputMode, "Texture", StringComparison.Ordinal);
        internal bool ConsumesShadowTexture => string.Equals(ShadowInputMode, "Texture", StringComparison.Ordinal) && Math.Clamp(ShadowStrength, 0f, 1f) > 0f;
    }

    private sealed record ParsedMatcap(
        int NormalSlot,
        int PSlot,
        int MatcapSlot,
        string MatcapEncoding,
        int UvChannel,
        bool UvChannelValid,
        string? GeneratorRevision,
        Vector3 BaseColor,
        Vector3 HighlightColor,
        float NormalStrength,
        float RotationRadians,
        float HighlightCoefficient,
        float ShadowHardness,
        Vector3? LightControlDirection,
        float BaselineStrength,
        bool CoupleEndfieldPalette);

    private sealed class ParsedEndfieldBindings
    {
        public ParsedFaceSdf? FaceSdf { get; set; }
        public ParsedHair? Hair { get; set; }
        public ParsedRim? Rim { get; set; }
        public ParsedMatcap? Matcap { get; set; }
        public ParsedHighlightRange? HighlightRange { get; set; }
        public ParsedPalette? Palette { get; set; }
        public ParsedBaseImage? BaseImage { get; set; }
    }

    private static bool TryParseBindings(
        IReadOnlyList<StyleMaterialBindingData> active,
        out ParsedEndfieldBindings parsed,
        out StyleValidationResult? error)
    {
        parsed = new ParsedEndfieldBindings();
        error = null;
        var seenModes = new HashSet<string>(StringComparer.Ordinal);

        foreach (var binding in active)
        {
            if (binding.VectorValues is not null)
            {
                foreach (var kv in binding.VectorValues)
                {
                    if (kv.Value is null || kv.Value.Length != 3 || !float.IsFinite(kv.Value[0]) || !float.IsFinite(kv.Value[1]) || !float.IsFinite(kv.Value[2]))
                    {
                        error = Error(
                            $"Vector parameter '{kv.Key}' must be a finite 3-component vector.",
                            $"向量参数“{kv.Key}”必须是有限的 3 分量向量。",
                            $"ベクトルパラメータ '{kv.Key}' は有限な3要素ベクトルである必要があります。");
                        return false;
                    }
                }
            }

            if (!seenModes.Add(binding.ModeId))
            {
                error = Error($"Duplicate Endfield material mode '{binding.ModeId}'.",
                    $"重复的终末地材质模式“{binding.ModeId}”。",
                    $"エンドフィールドのマテリアルモード '{binding.ModeId}' が重複しています。");
                return false;
            }

            switch (binding.ModeId)
            {
                case EndfieldShaders.DefaultModuleId:
                    break;

                case FaceSdfModeId:
                    parsed.FaceSdf = new ParsedFaceSdf(
                        TryGetSlot(binding, "primary", out int pSlot) ? pSlot : -1,
                        TryGetSlot(binding, "secondary", out int sSlot) ? sSlot : -1,
                        (float)GetDouble(binding, "transition", 1.0),
                        (float)GetDouble(binding, "offset", 1.0),
                        GetString(binding, "encoding") ?? "EndfieldRgbCmM",
                        binding.BoneBinding);
                    break;

                case HairModeId:
                    parsed.Hair = new ParsedHair(
                        TryGetSlot(binding, "texture", out int hSlot) ? hSlot : -1,
                        GetVector3(binding, "paletteColor", new Vector3(0.2f)),
                        (float)GetDouble(binding, "brightness", 0.0));
                    break;

                case RimModeId:
                    parsed.Rim = new ParsedRim(
                        GetVector3(binding, "baseColor", new Vector3(0.5f)),
                        GetVector3(binding, "rimColor", Vector3.One),
                        (float)GetDouble(binding, "edgeSize", 0.2),
                        (float)GetDouble(binding, "edgeStrength", 0.0),
                        (float)GetDouble(binding, "directionRadians", 5.5),
                        (float)GetDouble(binding, "rangeStrength", 1.0),
                        (float)GetDouble(binding, "radialStrength", 0.0));
                    break;

                case MatcapModeId:
                    double rawUv = GetDouble(binding, "uvChannel", 0.0);
                    bool uvInt = double.IsFinite(rawUv) && rawUv >= 0 && rawUv <= 4 && Math.Abs(rawUv - Math.Round(rawUv)) <= 1e-6;
                    parsed.Matcap = new ParsedMatcap(
                        TryGetSlot(binding, "normal", out int nSlot) ? nSlot : -1,
                        TryGetSlot(binding, "p", out int pMapSlot) ? pMapSlot : -1,
                        TryGetSlot(binding, "matcap", out int mSlot) ? mSlot : -1,
                        GetString(binding, "matcapEncoding") ?? "LinearRgb",
                        uvInt ? (int)Math.Round(rawUv) : -1,
                        uvInt,
                        GetString(binding, "generatorRevision"),
                        GetVector3(binding, "baseColor", new Vector3(0.5f)),
                        GetVector3(binding, "highlightColor", Vector3.Zero),
                        (float)GetDouble(binding, "normalStrength", 2.0),
                        (float)GetDouble(binding, "rotationRadians", 0.0),
                        (float)GetDouble(binding, "highlightCoefficient", 0.0),
                        (float)GetDouble(binding, "shadowHardness", 0.5),
                        TryGetVector3(binding, "lightControlDirection"),
                        (float)GetDouble(binding, "baselineStrength", 1.0),
                        GetBool(binding, "coupleEndfieldPalette", false));

                    if (GetBool(binding, "hasHighlightRange", false))
                    {
                        if (parsed.HighlightRange is not null)
                        {
                            error = Error("Conflicting embedded and standalone Endfield highlightRange bindings.",
                                "同一材质不能同时包含内嵌与独立的 highlightRange 绑定。",
                                "埋め込みと独立した highlightRange バインディングを同時に指定できません。");
                            return false;
                        }
                        parsed.HighlightRange = ParseHighlightRange(binding);
                    }
                    if (GetBool(binding, "hasPalette", false))
                    {
                        if (parsed.Palette is not null)
                        {
                            error = Error("Conflicting embedded and standalone Endfield palette bindings.",
                                "同一材质不能同时包含内嵌与独立的 palette 绑定。",
                                "埋め込みと独立した palette バインディングを同時に指定できません。");
                            return false;
                        }
                        parsed.Palette = ParsePalette(binding);
                    }
                    if (GetBool(binding, "hasBaseImage", false))
                    {
                        if (parsed.BaseImage is not null)
                        {
                            error = Error("Conflicting embedded and standalone Endfield baseImage bindings.",
                                "同一材质不能同时包含内嵌与独立的 baseImage 绑定。",
                                "埋め込みと独立した baseImage バインディングを同時に指定できません。");
                            return false;
                        }
                        parsed.BaseImage = ParseBaseImage(binding);
                    }
                    break;

                case HighlightRangeModeId:
                    if (parsed.HighlightRange is not null)
                    {
                        error = Error("Conflicting embedded and standalone Endfield highlightRange bindings.",
                            "同一材质不能同时包含内嵌与独立的 highlightRange 绑定。",
                            "埋め込みと独立した highlightRange バインディングを同時に指定できません。");
                        return false;
                    }
                    parsed.HighlightRange = ParseHighlightRange(binding);
                    break;

                case PaletteModeId:
                    if (parsed.Palette is not null)
                    {
                        error = Error("Conflicting embedded and standalone Endfield palette bindings.",
                            "同一材质不能同时包含内嵌与独立的 palette 绑定。",
                            "埋め込みと独立した palette バインディングを同時に指定できません。");
                        return false;
                    }
                    parsed.Palette = ParsePalette(binding);
                    break;

                case BaseImageModeId:
                    if (parsed.BaseImage is not null)
                    {
                        error = Error("Conflicting embedded and standalone Endfield baseImage bindings.",
                            "同一材质不能同时包含内嵌与独立的 baseImage 绑定。",
                            "埋め込みと独立した baseImage バインディングを同時に指定できません。");
                        return false;
                    }
                    parsed.BaseImage = ParseBaseImage(binding);
                    break;

                default:
                    error = Error($"Unsupported Endfield material mode '{binding.ModeId}'.",
                        $"不支持的终末地材质模式“{binding.ModeId}”。",
                        $"未対応のエンドフィールドマテリアルモード '{binding.ModeId}' です。");
                    return false;
            }
        }

        if (parsed.FaceSdf is not null && active.Count > 1)
        {
            error = Error("Endfield FaceSDF cannot be combined with other material modes on the same material.",
                "终末地 FaceSDF 不能与其他材质模式同时应用于同一材质。",
                "エンドフィールドの FaceSDF は他のマテリアルモードと同一マテリアル上で併用できません。");
            return false;
        }

        return true;
    }

    private static ParsedHighlightRange ParseHighlightRange(StyleMaterialBindingData binding)
    {
        bool hasDir = GetBool(binding, "hasHighlightRangeDirectionalShadow",
            binding.VectorValues?.ContainsKey("highlightRangeDirectionalShadowWorldDirection") == true);
        return new ParsedHighlightRange(
            (float)GetDouble(binding, "highlightRangeOverallBrightness", 0.0),
            (float)GetDouble(binding, "highlightRangeHighlightBrightness", 0.0),
            hasDir,
            GetVector3(binding, "highlightRangeDirectionalShadowWorldDirection", Vector3.UnitZ),
            (float)GetDouble(binding, "highlightRangeDirectionalShadowWidth", 0.3),
            (float)GetDouble(binding, "highlightRangeDirectionalShadowNormalStrength", 2.0));
    }

    private static ParsedPalette ParsePalette(StyleMaterialBindingData binding)
    {
        int? emSlot = TryGetSlot(binding, "paletteEmission", out int e) ? e : null;
        int? rlSlot = TryGetSlot(binding, "paletteReceivedLight", out int l) ? l : null;
        return new ParsedPalette(
            GetVector3(binding, "paletteReceivedLightLinearRgb", Vector3.Zero),
            (float)GetDouble(binding, "paletteEmissionStrength", 0.0),
            (float)GetDouble(binding, "paletteUniformEmissionBlue", 0.0),
            (float)GetDouble(binding, "paletteLightInfluence", 0.0),
            (float)GetDouble(binding, "paletteDensity", 0.0),
            GetString(binding, "paletteEmissionInputMode") ?? "Uniform",
            emSlot,
            GetString(binding, "paletteReceivedLightInputMode") ?? "Uniform",
            rlSlot);
    }

    private static ParsedBaseImage ParseBaseImage(StyleMaterialBindingData binding)
    {
        int? baseSlot = TryGetSlot(binding, "baseImage", out int b) ? b : null;
        int? detailSlot = TryGetSlot(binding, "baseImageDetail", out int d) ? d : null;
        int? shadowSlot = TryGetSlot(binding, "baseImageShadow", out int s) ? s : null;
        bool hasFacing = GetBool(binding, "hasFacingBase", binding.NumberValues?.ContainsKey("facingBaseBlend") == true);
        bool hasDir = GetBool(binding, "hasBaseDirectionalShadow", binding.VectorValues?.ContainsKey("baseDirectionalShadowWorldDirection") == true);
        return new ParsedBaseImage(
            GetVector3(binding, "baseImageLinearRgb", Vector3.One),
            GetVector3(binding, "baseModelColor", Vector3.One),
            GetVector3(binding, "baseShadowColor", Vector3.One),
            GetVector3(binding, "baseColorMultiplier", Vector3.One),
            (float)GetDouble(binding, "baseShadowFactor", 1.0),
            (float)GetDouble(binding, "baseWarmTint", 0.0),
            (float)GetDouble(binding, "baseContrast", 0.0),
            (float)GetDouble(binding, "baseSaturation", 1.0),
            (float)GetDouble(binding, "baseDetailBlue", 1.0),
            (float)GetDouble(binding, "baseShadowStrength", 1.0),
            GetString(binding, "baseInputMode") ?? "Uniform",
            baseSlot,
            GetString(binding, "baseEncoding") ?? "LinearRgb",
            GetString(binding, "detailInputMode") ?? "Uniform",
            detailSlot,
            GetString(binding, "shadowInputMode") ?? "Uniform",
            shadowSlot,
            hasFacing,
            (float)GetDouble(binding, "facingBaseBlend", 0.0),
            hasDir,
            hasDir ? TryGetVector3(binding, "baseDirectionalShadowWorldDirection") ?? Vector3.UnitZ : null,
            hasDir ? (float)GetDouble(binding, "baseDirectionalShadowWidth", 0.3) : null,
            hasDir ? (float)GetDouble(binding, "baseDirectionalShadowNormalStrength", 2.0) : null);
    }

    private static bool TryGetSlot(StyleMaterialBindingData binding, string key, out int slot)
    {
        if (binding.TextureSlots is not null && binding.TextureSlots.TryGetValue(key, out slot))
            return true;
        slot = -1;
        return false;
    }

    private static double GetDouble(StyleMaterialBindingData binding, string key, double fallback)
        => binding.NumberValues is not null && binding.NumberValues.TryGetValue(key, out double val) ? val : fallback;

    private static bool GetBool(StyleMaterialBindingData binding, string key, bool fallback)
        => binding.BoolValues is not null && binding.BoolValues.TryGetValue(key, out bool val) ? val : fallback;

    private static string? GetString(StyleMaterialBindingData binding, string key)
        => binding.StringValues is not null && binding.StringValues.TryGetValue(key, out string? val) ? val : null;

    private static Vector3 GetVector3(StyleMaterialBindingData binding, string key, Vector3 fallback)
    {
        if (binding.VectorValues is not null && binding.VectorValues.TryGetValue(key, out var arr) && arr.Length >= 3)
            return new Vector3(arr[0], arr[1], arr[2]);
        return fallback;
    }

    private static Vector3? TryGetVector3(StyleMaterialBindingData binding, string key)
    {
        if (binding.VectorValues is not null && binding.VectorValues.TryGetValue(key, out var arr) && arr.Length >= 3)
            return new Vector3(arr[0], arr[1], arr[2]);
        return null;
    }
}
