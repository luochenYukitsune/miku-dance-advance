// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.Numerics;
using Yukiori.Plugins.Contracts;
using static Mda.StylePlugin.Internal.BuiltInStylePluginHelpers;

namespace Mda.StylePlugin.WutheringWaves;

/// <summary>
/// Rendering style definition for Wuthering Waves, matching the 9d58eae numerical and shader contract 1:1.
/// </summary>
public sealed class WutheringWavesStyleDefinition : RenderingStyleDefinitionBase, IModernV2RenderingStyleDefinition
{
    public const string CanonicalStyleId = "wuthering-waves";

    private static readonly LocalizedText StyleDisplayName = LocalizedText.From(
        "Wuthering Waves", zhCn: "鸣潮", en: "Wuthering Waves", ja: "鳴潮");

    private static readonly LocalizedText StyleDescription = LocalizedText.From(
        "Wuthering Waves stylized cel shading with raw-NdotL banding, dual warm terminator, bounded specular, GrayRed/Alpha FaceSDF, Hair masks, and MikkTSpace Body MatCap.",
        zhCn: "鸣潮风格化渲染：原始法线亮暗带、双层暖色交界带、受限高光、灰度/Alpha FaceSDF、头发高光遮罩与 MikkTSpace 身体 MatCap。",
        en: "Wuthering Waves stylized cel shading with raw-NdotL banding, dual warm terminator, bounded specular, GrayRed/Alpha FaceSDF, Hair masks, and MikkTSpace Body MatCap.",
        ja: "鳴潮トゥーンシェーディング：生 NdotL バンド、二層暖色境界帯、制限付きスペキュラ、GrayRed/Alpha FaceSDF、ヘアマスク、MikkTSpace ボディ MatCap。");

    private static readonly StyleOutlineDefaults OutlineDefaults = new() { RespectMaterialEdgeFlag = true };
    private static readonly StyleToonResponseDefaults ToonDefaults = new(Threshold: 0.5f, TransitionWidth: 0.1f);
    private static readonly StyleFaceEyeDefaults FaceEyeDefaults = new(
        FaceNormalShadeStrength: 0.18f,
        FaceGeometricShadowStrength: 0.12f,
        EyeGeometricShadowStrength: 0.08f);

    private static readonly StyleStylizedShadingParameters StylizedDefaults = new(
        ShadowStrength: 1f,
        ShadowValue: 0.56f,
        ShadowHue: 0.90f,
        ShadowTint: new Vector3(0.92f, 0.86f, 0.98f),
        FaceFlatten: 0f,
        WarmColor: new Vector3(1.0f, 0.85f, 0.68f),
        WarmStrength: 0.72f,
        RimEdge: 0.66f,
        RimStrength: 0.16f,
        Saturation: 1.10f,
        Contrast: 0.10f,
        Brightness: 1.10f,
        OutlineValue: 0.42f,
        OutlineSaturation: 1.25f);

    private static readonly IReadOnlyDictionary<StyleMaterialRole, StyleMaterialTreatmentParameters> RoleTreatments =
        new ReadOnlyDictionary<StyleMaterialRole, StyleMaterialTreatmentParameters>(
            new Dictionary<StyleMaterialRole, StyleMaterialTreatmentParameters>
            {
                [StyleMaterialRole.Body] = new(
                    Saturation: 1f,
                    TransitionWidthScale: 1.50f,
                    ValueContrast: 0.28f,
                    ShadeGamma: 1.35f,
                    HairHighlightStrength: 0f,
                    HairHighlightWidth: 0.12f),
                [StyleMaterialRole.Hair] = new(
                    Saturation: 1f,
                    TransitionWidthScale: 1.45f,
                    ValueContrast: 0.22f,
                    ShadeGamma: 1.25f,
                    HairHighlightStrength: 0.12f,
                    HairHighlightWidth: 0.3f),
                [StyleMaterialRole.Face] = new(),
                [StyleMaterialRole.Eye] = new(),
            });

    private static readonly IReadOnlyList<StyleMaterialModeDescriptor> Modes = CreateMaterialModes();
    private static readonly IReadOnlyList<StyleParameterDescriptor> StyleGlobalParameterDescriptors = BuildStyleParameters();
    private static readonly IReadOnlyList<StyleShaderModule> ShaderModules = WutheringWavesShaders.CreateModules();
    private static readonly IReadOnlyList<StyleV2ShaderModule> V2ShaderModules = WutheringWavesShaders.CreateV2Modules();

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

    public StyleV2DrawData? BuildV2MaterialDrawData(StyleDrawContext context, StyleV2SemanticRole semanticRole)
    {
        ArgumentNullException.ThrowIfNull(context);
        var active = FilterBindings(context.Bindings, CanonicalStyleId);
        var effectiveRole = ResolveEffectiveV2Role(context, semanticRole);
        if (active.Count == 0)
            return BuildV2DefaultDrawData(context, effectiveRole);

        var binding = active[0];
        return binding.ModeId switch
        {
            WutheringWavesShaders.FaceSdfModuleId => BuildV2FaceSdfDrawData(context, binding, effectiveRole),
            WutheringWavesShaders.HairModuleId => BuildV2HairDrawData(context, binding),
            WutheringWavesShaders.BodyModuleId => BuildV2BodyDrawData(context, binding, effectiveRole),
            _ => BuildV2DefaultDrawData(context, effectiveRole),
        };
    }

    private static StyleV2DrawData BuildV2DefaultDrawData(StyleDrawContext context, StyleV2SemanticRole role)
    {
        var inputs = ResolveV2DefaultInputs(
            context, StylizedDefaults, RoleTreatments, ToonDefaults, fallbackTransitionWidthScale: 1.5f);
        float faceNormalStrength = context.FaceEyeDefaults?.FaceNormalShadeStrength ?? FaceEyeDefaults.FaceNormalShadeStrength;
        float effectiveSaturation = inputs.Shading.Saturation * (inputs.Treatment?.Saturation ?? 1f);
        float v2ValueContrast = (inputs.Treatment?.ValueContrast ?? 0f) * 0.40f;

        var cb = PackV2DefaultConstantBuffer(
            inputs.Shading,
            inputs.Treatment,
            effectiveSaturation,
            inputs.Shading.Contrast,
            inputs.TransitionWidth * 2.0f,
            inputs.Threshold,
            slot3W: faceNormalStrength,
            valueContrast: v2ValueContrast,
            fallbackHairHighlightWidth: 0.30f);

        return new StyleV2DrawData(
            ShaderModuleId: WutheringWavesShaders.DefaultModuleId,
            SurfaceContract: BuildWutheringV2SurfaceContract(role, isFaceSdf: false, customRimStrength: 0f),
            ConstantBufferData: cb) { StylizedShadingOverride = inputs.GlobalOverride };
    }

    private static StyleV2DrawData BuildV2FaceSdfDrawData(StyleDrawContext context, StyleMaterialBindingData binding, StyleV2SemanticRole fallbackRole)
    {
        if (context.FaceEyeDefaults is { FaceNormalShadeStrength: 0f })
            return BuildV2DefaultDrawData(context, fallbackRole);

        var primaryComposed = ResolveComposedTextureIndex(context, GetRequiredSlotOrThrow(binding, "primary"));
        var (forward, right) = ResolveFaceBasisOrDefault(context, binding.BoneBinding);
        var transition = (float)GetDouble(binding, "transition", 1.0);
        var offset = (float)GetDouble(binding, "offset", 1.0);
        var useAlpha = string.Equals(GetStringOrNull(binding, "encoding"), "Alpha", StringComparison.Ordinal) ? 1f : 0f;

        var cbBuilder = new StyleConstantBufferBuilder()
            .Write(new Vector4(forward, 0f))
            .Write(new Vector4(right, 0f))
            .Write(new Vector4(transition, offset, useAlpha, 1f));
        if (ResolveGlobalStylizedOverride(context, StylizedDefaults) is { } globalOverride)
            cbBuilder.Write(new Vector4(globalOverride.Saturation, globalOverride.Contrast, globalOverride.Brightness, globalOverride.WarmStrength));

        return new StyleV2DrawData(
            ShaderModuleId: WutheringWavesShaders.FaceSdfModuleId,
            SurfaceContract: BuildWutheringV2SurfaceContract(StyleV2SemanticRole.Face, isFaceSdf: true, customRimStrength: 0f),
            ConstantBufferData: cbBuilder.ToArray(),
            TextureBindings: [PointTexture(0, primaryComposed)]);
    }

    private static StyleV2DrawData BuildV2HairDrawData(StyleDrawContext context, StyleMaterialBindingData binding)
    {
        var (cb, textures) = BuildHairDrawPayload(
            context, binding, allowAlphaChannel: true, strictRequiredSlots: true, filterNonFinite: false);
        return new StyleV2DrawData(
            ShaderModuleId: WutheringWavesShaders.HairModuleId,
            SurfaceContract: BuildWutheringV2SurfaceContract(StyleV2SemanticRole.Hair, isFaceSdf: false, customRimStrength: 0f),
            ConstantBufferData: cb,
            TextureBindings: textures);
    }

    private static StyleV2DrawData BuildV2BodyDrawData(StyleDrawContext context, StyleMaterialBindingData binding, StyleV2SemanticRole role)
    {
        var inputs = ReadBodyMatcapInputs(
            context, binding, strictRequiredSlots: true, filterNonFinite: false, convertColorsToLinear: true, clampUvChannel: false);
        return new StyleV2DrawData(
            ShaderModuleId: WutheringWavesShaders.BodyModuleId,
            SurfaceContract: BuildWutheringV2SurfaceContract(role, isFaceSdf: false, customRimStrength: inputs.RimStrength),
            ConstantBufferData: BuildWutheringBodyConstantBuffer(inputs),
            TextureBindings: inputs.Textures);
    }

    private static StyleV2MaterialSurfaceContract BuildWutheringV2SurfaceContract(
        StyleV2SemanticRole role, bool isFaceSdf, float customRimStrength)
        => BuildV2SurfaceContract(role, isFaceSdf, customRimStrength, faceRimWeight: 0.25f, baseRimWeight: 0.65f, maxCustomRimDeduction: 0.65f);

    private static byte[] BuildWutheringBodyConstantBuffer(in BodyMatcapInputs p) => new StyleConstantBufferBuilder()
        .Write(new Vector4(p.DetailStrength, p.MetallicSaturation, p.HighlightCoefficient, p.HighlightStrength))
        .Write(new Vector4(p.ShadowCoefficient, p.ShadowSoftness, p.ShadowColorStrength, p.WarmBandStrength))
        .Write(new Vector4(p.ShadowColor, 0f))
        .Write(new Vector4(p.RimColor, p.RimStrength))
        .Write(new Vector4(p.RimSize, p.RimDirectionRadians, p.NormalStrength, p.RotationRadians))
        .Write(new Vector4(p.IsBgr ? 1f : 0f, 0f, 0f, 0f))
        .ToArray();

    public override StyleMaterialClassification ClassifyMaterial(StyleMaterialInspectionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.ExplicitRole is { } explicitRole)
            return new StyleMaterialClassification(explicitRole);

        if (context.Bindings is { Count: > 0 })
        {
            foreach (var binding in context.Bindings)
            {
                if (binding is null || !string.Equals(binding.StyleId, CanonicalStyleId, StringComparison.Ordinal))
                    continue;
                switch (binding.ModeId)
                {
                    case WutheringWavesShaders.FaceSdfModuleId:
                        return new StyleMaterialClassification(StyleMaterialRole.Face);
                    case WutheringWavesShaders.HairModuleId:
                        return new StyleMaterialClassification(StyleMaterialRole.Hair);
                    case WutheringWavesShaders.BodyModuleId:
                        if (context.GuessMaterialRoles && !string.IsNullOrWhiteSpace(context.MaterialName))
                        {
                            var guessed = GuessMaterialRole(context.MaterialName);
                            if (guessed is StyleMaterialRole.Body or StyleMaterialRole.Hair)
                                return new StyleMaterialClassification(guessed);
                        }
                        return new StyleMaterialClassification(StyleMaterialRole.Body);
                }
            }
        }

        return new StyleMaterialClassification(ResolveMaterialRole(context));
    }

    public override StyleValidationResult ValidateMaterial(StyleMaterialValidationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Bindings is null || context.Bindings.Count == 0)
            return StyleValidationResult.Ok;

        if (ValidateBindingListStyleIds(context.Bindings, CanonicalStyleId, "鸣潮风格") is { } listError)
            return listError;

        if (context.Bindings.Count > 1)
            return Error("A material cannot combine multiple dedicated Wuthering Waves modes.",
                "材质不能同时组合多个鸣潮专用绑定模式。",
                "1つのマテリアルに複数の鳴潮専用バインディングを組み合わせることはできません。");

        var binding = context.Bindings[0];
        return binding.ModeId switch
        {
            WutheringWavesShaders.DefaultModuleId => StyleValidationResult.Ok,
            WutheringWavesShaders.FaceSdfModuleId => ValidateFaceSdf(context, binding),
            WutheringWavesShaders.HairModuleId => ValidateHair(context, binding),
            WutheringWavesShaders.BodyModuleId => ValidateBody(context, binding),
            _ => Error($"Unsupported Wuthering Waves material mode '{binding.ModeId}'.",
                $"不支持的鸣潮材质模式“{binding.ModeId}”。",
                $"未対応の鳴潮マテリアルモード '{binding.ModeId}' です。")
        };
    }

    public override IReadOnlyList<StyleSceneTextureRequest> GetSceneTextureRequests(StyleMaterialBindingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var active = FilterBindings(context.Bindings, CanonicalStyleId);
        if (active.Count == 0)
            return Array.Empty<StyleSceneTextureRequest>();

        var binding = active[0];
        var requests = new List<StyleSceneTextureRequest>();
        switch (binding.ModeId)
        {
            case WutheringWavesShaders.FaceSdfModuleId:
                if (TryGetSlot(binding, "primary", out int primary) && primary >= 0)
                    requests.Add(new StyleSceneTextureRequest(primary, StyleTextureEncoding.Linear, StyleTextureMipRule.PointNoMip));
                break;

            case WutheringWavesShaders.HairModuleId:
                if (TryGetSlot(binding, "highlight", out int highlight) && highlight >= 0)
                    requests.Add(new StyleSceneTextureRequest(highlight, StyleTextureEncoding.Linear, StyleTextureMipRule.PointNoMip));
                if (TryGetSlot(binding, "shadow", out int shadow) && shadow >= 0)
                    requests.Add(new StyleSceneTextureRequest(shadow, StyleTextureEncoding.Linear, StyleTextureMipRule.PointNoMip));
                break;

            case WutheringWavesShaders.BodyModuleId:
                if (TryGetSlot(binding, "normal", out int normal) && normal >= 0)
                    requests.Add(new StyleSceneTextureRequest(normal, StyleTextureEncoding.Linear, StyleTextureMipRule.PointNoMip, IsOptional: true));
                if (TryGetSlot(binding, "detail", out int detail) && detail >= 0)
                    requests.Add(new StyleSceneTextureRequest(detail, StyleTextureEncoding.Linear, StyleTextureMipRule.PointNoMip, IsOptional: true));
                if (TryGetSlot(binding, "mask", out int mask) && mask >= 0)
                    requests.Add(new StyleSceneTextureRequest(mask, StyleTextureEncoding.Linear, StyleTextureMipRule.PointNoMip, IsOptional: true));
                if (TryGetSlot(binding, "matcap", out int matcap) && matcap >= 0)
                {
                    var encoding = ParseColorEncoding(GetString(binding, "matcapEncoding", "LinearRgb"), out _);
                    requests.Add(new StyleSceneTextureRequest(matcap, encoding, StyleTextureMipRule.PointNoMip, IsOptional: true));
                }
                break;
        }
        return requests;
    }

    public override bool RequiresSourceGeometry(StyleMaterialBindingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var active = FilterBindings(context.Bindings, CanonicalStyleId);
        return active.Count == 1 && string.Equals(active[0].ModeId, WutheringWavesShaders.BodyModuleId, StringComparison.Ordinal);
    }

    public override StyleBoneTransformRequest? GetBoneTransformRequest(StyleMaterialBindingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var active = FilterBindings(context.Bindings, CanonicalStyleId);
        if (active.Count != 1)
            return null;

        var binding = active[0];
        if (!string.Equals(binding.ModeId, WutheringWavesShaders.FaceSdfModuleId, StringComparison.Ordinal))
            return null;

        return TryCreateSelectedBoneRequest(binding.BoneBinding);
    }

    public override StyleDrawData? BuildMaterialDrawData(StyleDrawContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var active = FilterBindings(context.Bindings, CanonicalStyleId);
        if (active.Count == 0)
        {
            var stylizedOverride = ResolveGlobalStylizedOverride(context, StylizedDefaults);
            return stylizedOverride is null
                ? null
                : new StyleDrawData(WutheringWavesShaders.DefaultModuleId, StylizedShadingOverride: stylizedOverride);
        }

        var binding = active[0];
        return binding.ModeId switch
        {
            WutheringWavesShaders.FaceSdfModuleId => BuildFaceSdfDrawData(context, binding),
            WutheringWavesShaders.HairModuleId => BuildHairDrawData(context, binding),
            WutheringWavesShaders.BodyModuleId => BuildBodyDrawData(context, binding),
            _ => new StyleDrawData(WutheringWavesShaders.DefaultModuleId, StylizedShadingOverride: ResolveGlobalStylizedOverride(context, StylizedDefaults))
        };
    }

    private static StyleDrawData BuildFaceSdfDrawData(StyleDrawContext context, StyleMaterialBindingData binding)
    {
        if (context.FaceEyeDefaults is { FaceNormalShadeStrength: 0f })
            return new StyleDrawData(WutheringWavesShaders.DefaultModuleId, StylizedShadingOverride: ResolveGlobalStylizedOverride(context, StylizedDefaults));

        var primaryComposed = ResolveComposedTextureIndex(context, GetRequiredSlotOrThrow(binding, "primary"));
        var (forward, right) = ResolveFaceBasisOrDefault(context, binding.BoneBinding);
        var transition = (float)GetDouble(binding, "transition", 1.0);
        var offset = (float)GetDouble(binding, "offset", 1.0);
        var useAlpha = string.Equals(GetStringOrNull(binding, "encoding"), "Alpha", StringComparison.Ordinal) ? 1f : 0f;

        var shading = ResolveGlobalStylizedOverride(context, StylizedDefaults)
            ?? context.StylizedShading
            ?? ResolveDefaultShadingForRole(context.ResolvedRole, StylizedDefaults);

        var cb = new StyleConstantBufferBuilder()
            .Write(new Vector4(forward, 0f))
            .Write(new Vector4(right, 0f))
            .Write(new Vector4(transition, offset, useAlpha, 0f))
            .Write(new Vector4(shading.Saturation, shading.Contrast, shading.Brightness, 0f))
            .ToArray();

        return new StyleDrawData(
            ShaderModuleId: WutheringWavesShaders.FaceSdfModuleId,
            ConstantBufferData: cb,
            TextureBindings: [PointTexture(0, primaryComposed)]);
    }

    private static StyleDrawData BuildHairDrawData(StyleDrawContext context, StyleMaterialBindingData binding)
    {
        var (cb, textures) = BuildHairDrawPayload(
            context, binding, allowAlphaChannel: true, strictRequiredSlots: true, filterNonFinite: false);
        return new StyleDrawData(
            ShaderModuleId: WutheringWavesShaders.HairModuleId,
            ConstantBufferData: cb,
            TextureBindings: textures);
    }

    private static StyleDrawData BuildBodyDrawData(StyleDrawContext context, StyleMaterialBindingData binding)
    {
        var inputs = ReadBodyMatcapInputs(
            context, binding, strictRequiredSlots: true, filterNonFinite: false, convertColorsToLinear: false, clampUvChannel: false);
        return new StyleDrawData(
            ShaderModuleId: WutheringWavesShaders.BodyModuleId,
            ConstantBufferData: BuildWutheringBodyConstantBuffer(inputs),
            TextureBindings: inputs.Textures,
            BufferBindings:
            [
                new StyleBufferBinding(0, StyleBufferKind.MikkTangentCorners, $"uv{inputs.UvChannel}")
            ]);
    }

    private static StyleValidationResult ValidateFaceSdf(StyleMaterialValidationContext context, StyleMaterialBindingData binding)
    {
        if (context.ResolvedRole != StyleMaterialRole.Face)
            return Error("Dedicated FaceSDF requires an explicitly selected Face material role.",
                "专用 FaceSDF 需要材质角色显式指定为 Face。",
                "専用 FaceSDF には Face マテリアルロールの明示的な指定が必要です。");

        var slotResult = ValidateTextureSlot(context, binding, "primary", required: true, checkDimensions: false);
        if (!slotResult.IsValid) return slotResult;
        if (TryGetSlot(binding, "secondary", out int secondary) && secondary != -1)
            return Error("Wuthering Waves FaceSDF does not support a secondary texture slot.",
                "鸣潮 FaceSDF 不接受次要数值贴图。",
                "鳴潮 FaceSDF にセカンダリ数値テクスチャは指定できません。");

        var encoding = GetString(binding, "encoding", "GrayRed");
        if (encoding is not ("GrayRed" or "Alpha"))
            return Error($"Wuthering Waves FaceSDF encoding must be 'GrayRed' or 'Alpha', got '{encoding}'.",
                $"鸣潮 FaceSDF 仅支持 'GrayRed' 或 'Alpha' 编码，当前为“{encoding}”。",
                $"鳴潮 FaceSDF は 'GrayRed' または 'Alpha' エンコーディングのみサポートします（指定値: '{encoding}'）。");

        var transition = GetDouble(binding, "transition", 1.0);
        if (!double.IsFinite(transition) || transition is < 0.001 or > 100.0)
            return Error("FaceSDF transition must be finite and in [0.001, 100].",
                "FaceSDF 过渡宽度必须为有限值且位于 [0.001, 100]。",
                "FaceSDF の遷移幅は [0.001, 100] の範囲の有限値である必要があります。");

        var offset = GetDouble(binding, "offset", 1.0);
        if (!double.IsFinite(offset) || offset is < -2.0 or > 2.0)
            return Error("FaceSDF offset must be finite and in [-2, 2].",
                "FaceSDF 偏移量必须为有限值且位于 [-2, 2]。",
                "FaceSDF オフセットは [-2, 2] の範囲の有限値である必要があります。");

        return ValidateExplicitFaceBoneBinding(binding.BoneBinding);
    }

    private static StyleValidationResult ValidateHair(StyleMaterialValidationContext context, StyleMaterialBindingData binding)
    {
        if (context.ResolvedRole != StyleMaterialRole.Hair)
            return Error("Dedicated Wuthering Waves hair requires an explicitly selected Hair material role.",
                "鸣潮专用头发模式需要材质角色显式指定为 Hair。",
                "鳴潮専用ヘアモードには Hair マテリアルロールの明示的な指定が必要です。");

        var slotResult = ValidateTextureSlot(context, binding, "highlight", required: true, checkDimensions: false);
        if (!slotResult.IsValid) return slotResult;
        slotResult = ValidateTextureSlot(context, binding, "shadow", required: true, checkDimensions: false);
        if (!slotResult.IsValid) return slotResult;

        var channel = GetString(binding, "highlightChannel", "Blue");
        if (channel is not ("Blue" or "Alpha"))
            return Error($"Unknown hair highlight channel '{channel}'. Expected 'Blue' or 'Alpha'.",
                $"未知的头发高光通道“{channel}”，应为 'Blue' 或 'Alpha'。",
                $"不明なヘアハイライトチャンネル '{channel}' です。'Blue' または 'Alpha' を指定してください。");

        return ValidateHairNumericRanges(binding);
    }

    private static StyleValidationResult ValidateBody(StyleMaterialValidationContext context, StyleMaterialBindingData binding)
    {
        if (context.ResolvedRole is not (StyleMaterialRole.Body or StyleMaterialRole.Hair))
            return Error("Wuthering Waves Body MatCap requires an explicitly selected Body or Hair role.",
                "鸣潮身体 MatCap 模式需要材质角色为 Body 或 Hair。",
                "鳴潮ボディ MatCap モードには Body または Hair ロールが必要です。");

        foreach (string slotKey in new[] { "normal", "detail", "mask", "matcap" })
        {
            var r = ValidateTextureSlot(context, binding, slotKey, required: true, checkDimensions: false);
            if (!r.IsValid) return r;
        }

        var matcapEncoding = GetString(binding, "matcapEncoding", "LinearRgb");
        if (!IsSupportedMatcapEncoding(matcapEncoding))
            return Error($"Unsupported MatCap encoding '{matcapEncoding}'.",
                $"不支持的 MatCap 编码“{matcapEncoding}”。",
                $"未対応の MatCap エンコーディング '{matcapEncoding}' です。");

        if (GetStringOrNull(binding, "generatorRevision") is { } rev && !string.Equals(rev, "mikk-v1", StringComparison.Ordinal))
            return Error($"Unsupported tangent generator revision '{rev}'. Expected 'mikk-v1'.",
                $"不支持的切线生成器版本“{rev}”，应为 'mikk-v1'。",
                $"未対応のタンジェント生成リビジョン '{rev}' です。'mikk-v1' を指定してください。");

        var uvChannel = GetDouble(binding, "uvChannel", 0.0);
        if (!double.IsFinite(uvChannel) || uvChannel < 0 || uvChannel > 4 || Math.Abs(uvChannel - Math.Round(uvChannel)) > 1e-6)
            return Error("Body UV channel must be an integer in [0, 4].",
                "身体 UV 通道必须为 [0, 4] 之间的整数。",
                "ボディ UV チャンネルは [0, 4] の整数である必要があります。");

        return ValidateBodyMatcapNumericAndColorRanges(binding, requireExactColorLength3: true);
    }

    private static IReadOnlyList<StyleParameterDescriptor> BuildStyleParameters()
    {
        var scopeDesc = LocalizedText.From(
            "Applies to ordinary PMX materials only (dedicated FaceSDF, Hair, and Body MatCap bindings use their own mode parameters).",
            zhCn: "仅作用于普通 PMX 材质（专用面部 SDF、头发与身体 MatCap 绑定由其各自模式参数控制）。",
            en: "Applies to ordinary PMX materials only (dedicated FaceSDF, Hair, and Body MatCap bindings use their own mode parameters).",
            ja: "通常の PMX マテリアルのみに適用されます（専用の顔 SDF・ヘア・ボディ MatCap バインディングは各モードのパラメータを使用します）。");
        return BuildGlobalStyleParameters(StylizedDefaults, description: scopeDesc);
    }

    private static IReadOnlyList<StyleMaterialModeDescriptor> CreateMaterialModes() =>
    [
        new StyleMaterialModeDescriptor(
            ModeId: WutheringWavesShaders.FaceSdfModuleId,
            DisplayName: LocalizedText.From("Face SDF", zhCn: "面部 SDF", en: "Face SDF", ja: "顔 SDF"),
            AllowedRoles: [StyleMaterialRole.Face],
            Parameters:
            [
                new("transition", LocalizedText.From("Transition", zhCn: "过渡宽度", en: "Transition", ja: "遷移幅"), StyleParameterKind.Float,
                    DefaultNumber: 1.0, MinNumber: 0.001, MaxNumber: 100.0, Step: 0.01),
                new("offset", LocalizedText.From("Offset", zhCn: "阴影偏移", en: "Offset", ja: "オフセット"), StyleParameterKind.Float,
                    DefaultNumber: 1.0, MinNumber: -2.0, MaxNumber: 2.0, Step: 0.01),
                new("encoding", LocalizedText.From("Encoding", zhCn: "编码格式", en: "Encoding", ja: "エンコーディング"), StyleParameterKind.Enum,
                    DefaultString: "GrayRed",
                    EnumOptions:
                    [
                        new("GrayRed", LocalizedText.From("GrayRed")),
                        new("Alpha", LocalizedText.From("Alpha 通道 (FaceMap A)", zhCn: "Alpha 通道 (FaceMap A)", en: "FaceMap Alpha", ja: "FaceMap Alpha (A チャンネル)"))
                    ])
            ],
            TextureInputs:
            [
                new("primary", LocalizedText.From("GrayRed / Alpha Face SDF Map", zhCn: "灰度/Alpha FaceSDF 贴图", en: "GrayRed / Alpha Face SDF Map", ja: "GrayRed / Alpha 顔 SDF マップ"),
                    Required: true, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip)
            ],
            SupportsBoneTracking: true,
            BoneAxisDefaults: DefaultFaceBoneAxes),
        new StyleMaterialModeDescriptor(
            ModeId: WutheringWavesShaders.HairModuleId,
            DisplayName: LocalizedText.From("Hair Specular Mask", zhCn: "头发高光遮罩", en: "Hair Specular Mask", ja: "ヘアスペキュラマスク"),
            AllowedRoles: [StyleMaterialRole.Hair],
            Parameters:
            [
                new("highlightChannel", LocalizedText.From("Highlight Channel", zhCn: "高光通道", en: "Highlight Channel", ja: "ハイライトチャンネル"),
                    StyleParameterKind.Enum, DefaultString: "Blue",
                    EnumOptions: [new("Blue", LocalizedText.From("Blue")), new("Alpha", LocalizedText.From("Alpha"))]),
                new("highlightCoefficient", LocalizedText.From("Highlight Coefficient", zhCn: "高光系数", en: "Highlight Coefficient", ja: "ハイライト係数"),
                    StyleParameterKind.Float, DefaultNumber: 0.0, MinNumber: 0.0, MaxNumber: 1.0, Step: 0.01),
                new("highlightBrightness", LocalizedText.From("Highlight Brightness", zhCn: "高光亮度", en: "Highlight Brightness", ja: "ハイライト明度"),
                    StyleParameterKind.Float, DefaultNumber: 2.0, MinNumber: -1.0, MaxNumber: 10.0, Step: 0.05),
                new("shadowCoefficient", LocalizedText.From("Shadow Coefficient", zhCn: "阴影系数", en: "Shadow Coefficient", ja: "シャドウ係数"),
                    StyleParameterKind.Float, DefaultNumber: 0.5, MinNumber: 0.0, MaxNumber: 1.0, Step: 0.01),
                new("shadowSoftness", LocalizedText.From("Shadow Softness", zhCn: "阴影柔和度", en: "Shadow Softness", ja: "シャドウソフトネス"),
                    StyleParameterKind.Float, DefaultNumber: 0.5, MinNumber: 0.1, MaxNumber: 1.0, Step: 0.01),
                new("intensity", LocalizedText.From("Intensity", zhCn: "强度", en: "Intensity", ja: "強度"),
                    StyleParameterKind.Float, DefaultNumber: 0.1, MinNumber: 0.0, MaxNumber: 16.0, Step: 0.05)
            ],
            TextureInputs:
            [
                new("highlight", LocalizedText.From("Highlight Mask", zhCn: "高光遮罩贴图", en: "Highlight Mask", ja: "ハイライトマスク"),
                    Required: true, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip),
                new("shadow", LocalizedText.From("Shadow Mask", zhCn: "阴影遮罩贴图", en: "Shadow Mask", ja: "シャドウマスク"),
                    Required: true, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip)
            ]) { ReplacesOrdinaryPmxTreatment = true },
        new StyleMaterialModeDescriptor(
            ModeId: WutheringWavesShaders.BodyModuleId,
            DisplayName: LocalizedText.From("Body MatCap", zhCn: "身体 MatCap", en: "Body MatCap", ja: "ボディ MatCap"),
            AllowedRoles: [StyleMaterialRole.Body, StyleMaterialRole.Hair],
            Parameters:
            [
                new("matcapEncoding", LocalizedText.From("MatCap Encoding", zhCn: "MatCap 色彩编码", en: "MatCap Encoding", ja: "MatCap エンコーディング"),
                    StyleParameterKind.Enum, DefaultString: "LinearRgb",
                    EnumOptions: [new("LinearRgb", LocalizedText.From("Linear RGB")), new("SrgbRgb", LocalizedText.From("sRGB")), new("Srgb", LocalizedText.From("sRGB (Legacy)"))]),
                new("uvChannel", LocalizedText.From("UV Channel", zhCn: "UV 通道", en: "UV Channel", ja: "UV チャンネル"),
                    StyleParameterKind.Int, DefaultNumber: 0, MinNumber: 0, MaxNumber: 4, Step: 1),
                new("normalStrength", LocalizedText.From("Normal Strength", zhCn: "法线强度", en: "Normal Strength", ja: "法線強度"),
                    StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: 0.0, MaxNumber: 8.0, Step: 0.05),
                new("detailStrength", LocalizedText.From("Detail Strength", zhCn: "细节强度", en: "Detail Strength", ja: "ディテール強度"),
                    StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: 0.0, MaxNumber: 1.0, Step: 0.01),
                new("metallicSaturation", LocalizedText.From("Metallic Saturation", zhCn: "金属饱和度", en: "Metallic Saturation", ja: "メタリック彩度"),
                    StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: 0.0, MaxNumber: 4.0, Step: 0.05),
                new("highlightCoefficient", LocalizedText.From("Highlight Coefficient", zhCn: "高光系数", en: "Highlight Coefficient", ja: "ハイライト係数"),
                    StyleParameterKind.Float, DefaultNumber: 0.0, MinNumber: -1.0, MaxNumber: 1.0, Step: 0.01),
                new("highlightStrength", LocalizedText.From("Highlight Strength", zhCn: "高光强度", en: "Highlight Strength", ja: "ハイライト強度"),
                    StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: 0.0, MaxNumber: 1.0, Step: 0.01),
                new("rotationRadians", LocalizedText.From("MatCap Rotation (rad)", zhCn: "MatCap 旋转（弧度）", en: "MatCap Rotation (rad)", ja: "MatCap 回転（ラジアン）"),
                    StyleParameterKind.Float, DefaultNumber: 0.0, MinNumber: -6.283185, MaxNumber: 6.283185, Step: 0.05),
                new("shadowCoefficient", LocalizedText.From("Shadow Coefficient", zhCn: "阴影系数", en: "Shadow Coefficient", ja: "シャドウ係数"),
                    StyleParameterKind.Float, DefaultNumber: 0.5, MinNumber: 0.0, MaxNumber: 1.0, Step: 0.01),
                new("shadowSoftness", LocalizedText.From("Shadow Softness", zhCn: "阴影柔和度", en: "Shadow Softness", ja: "シャドウソフトネス"),
                    StyleParameterKind.Float, DefaultNumber: 0.1, MinNumber: 0.00001, MaxNumber: 1.0, Step: 0.01),
                new("shadowColorStrength", LocalizedText.From("Shadow Color Strength", zhCn: "阴影色强度", en: "Shadow Color Strength", ja: "シャドウカラー強度"),
                    StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: 0.0, MaxNumber: 1.0, Step: 0.01),
                new("warmBandStrength", LocalizedText.From("Warm Band Strength", zhCn: "暖边强度", en: "Warm Band Strength", ja: "ウォームバンド強度"),
                    StyleParameterKind.Float, DefaultNumber: 0.25, MinNumber: 0.0, MaxNumber: 1.0, Step: 0.01),
                new("shadowColor", LocalizedText.From("Shadow Color", zhCn: "阴影颜色", en: "Shadow Color", ja: "シャドウカラー"),
                    StyleParameterKind.Color3, DefaultVector: [DefaultBodyShadowColor.X, DefaultBodyShadowColor.Y, DefaultBodyShadowColor.Z]),
                new("rimColor", LocalizedText.From("Rim Color", zhCn: "边缘光颜色", en: "Rim Color", ja: "リムカラー"),
                    StyleParameterKind.Color3, DefaultVector: [DefaultBodyRimColor.X, DefaultBodyRimColor.Y, DefaultBodyRimColor.Z]),
                new("rimStrength", LocalizedText.From("Rim Strength", zhCn: "边缘光强度", en: "Rim Strength", ja: "リム強度"),
                    StyleParameterKind.Float, DefaultNumber: 0.0, MinNumber: 0.0, MaxNumber: 1.0, Step: 0.01),
                new("rimSize", LocalizedText.From("Rim Size", zhCn: "边缘光范围", en: "Rim Size", ja: "リムサイズ"),
                    StyleParameterKind.Float, DefaultNumber: 0.75, MinNumber: 0.0, MaxNumber: 4.0, Step: 0.05),
                new("rimDirectionRadians", LocalizedText.From("Rim Direction (rad)", zhCn: "边缘光方向（弧度）", en: "Rim Direction (rad)", ja: "リム方向（ラジアン）"),
                    StyleParameterKind.Float, DefaultNumber: 0.0, MinNumber: -6.283185, MaxNumber: 6.283185, Step: 0.05)
            ],
            TextureInputs:
            [
                new("normal", LocalizedText.From("Normal Map", zhCn: "法线贴图", en: "Normal Map", ja: "法線マップ"),
                    Required: true, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip),
                new("detail", LocalizedText.From("Detail Map", zhCn: "细节贴图", en: "Detail Map", ja: "ディテールマップ"),
                    Required: true, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip),
                new("mask", LocalizedText.From("Mask Map", zhCn: "遮罩贴图", en: "Mask Map", ja: "マスクマップ"),
                    Required: true, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip),
                new("matcap", LocalizedText.From("MatCap Map", zhCn: "MatCap 贴图", en: "MatCap Map", ja: "MatCap マップ"),
                    Required: true, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip)
            ]) { ReplacesOrdinaryPmxTreatment = true }
    ];
}
