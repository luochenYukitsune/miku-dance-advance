// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.Numerics;
using Yukiori.Plugins.Contracts;
using static Mda.StylePlugin.Internal.BuiltInStylePluginHelpers;

namespace Mda.StylePlugin.StarRail;

/// <summary>Honkai: Star Rail rendering style definition matching baseline numerical parity.</summary>
public sealed class StarRailStyleDefinition : RenderingStyleDefinitionBase, IModernV2RenderingStyleDefinition
{
    public const string CanonicalStyleId = "star-rail";

    public const string ModeDefault = "default";
    public const string ModeFaceSdf = "face-sdf";
    public const string ModeHair = "hair";
    public const string ModeBody = "body";
    public const string ModeLightmapRamp = "lightmap-ramp";

    public static StarRailStyleDefinition Instance { get; } = new();

    private static readonly LocalizedText DisplayNameText = LocalizedText.From(
        "崩坏：星穹铁道",
        zhCn: "崩坏：星穹铁道",
        en: "Honkai: Star Rail",
        ja: "崩壊：スターレイル");

    private static readonly LocalizedText DescriptionText = LocalizedText.From(
        "《崩坏：星穹铁道》风格渲染：普通 PMX 材质采用弱化面部阴影、基于 Toon 色的冷暖明暗分离与受光球面高光；另支持 GrayRed/Alpha FaceSDF、Star 头发高光、基于 Mikk 切线的 Body MatCap/菲涅尔边缘光，以及分区 LightMap 冷暖色表。",
        zhCn: "《崩坏：星穹铁道》风格渲染：普通 PMX 材质采用弱化面部阴影、基于 Toon 色的冷暖明暗分离与受光球面高光；另支持 GrayRed/Alpha FaceSDF、Star 头发高光、基于 Mikk 切线的 Body MatCap/菲涅尔边缘光，以及分区 LightMap 冷暖色表。",
        en: "Honkai: Star Rail style rendering: ordinary PMX materials apply softened face shadows, Toon-driven warm/cool cel shading, and lit specular accents, plus optional GrayRed/Alpha FaceSDF, Star hair highlight, StarMcBody tangent MatCap/rim, and partitioned LightMap cool/warm ramp.",
        ja: "崩壊：スターレイルスタイル描画：通常PMXマテリアルに柔らかな顔陰影・Toonベースの冷暖陰影・受光スペキュラを適用し、GrayRed/Alpha FaceSDF、Star髪ハイライト、StarMcBody接線MatCap・リムライト、分区LightMap冷暖ランプに対応します。");

    private static readonly StyleOutlineDefaults DefaultOutlineValue = new() { RespectMaterialEdgeFlag = true };
    private static readonly StyleToonResponseDefaults DefaultToonValue = new();
    private static readonly StyleFaceEyeDefaults DefaultFaceEyeValue = new(
        FaceNormalShadeStrength: 0.14f,
        FaceGeometricShadowStrength: 0.08f,
        EyeGeometricShadowStrength: 0.05f);

    private static readonly StyleStylizedShadingParameters DefaultStylizedShadingValue = new(
        ShadowStrength: 1f,
        ShadowValue: 0.48f,
        ShadowHue: 0.96f,
        ShadowTint: new Vector3(0.80f, 0.85f, 1.00f),
        FaceFlatten: 0f,
        WarmColor: new Vector3(1.0f, 0.72f, 0.56f),
        WarmStrength: 0.40f,
        RimEdge: 0.60f,
        RimStrength: 0.28f,
        Saturation: 1.25f,
        Contrast: 0.24f,
        Brightness: 1.22f,
        OutlineValue: 0.36f,
        OutlineSaturation: 1.55f);

    private static readonly IReadOnlyDictionary<StyleMaterialRole, StyleMaterialTreatmentParameters> DefaultRoleTreatmentsValue =
        new Dictionary<StyleMaterialRole, StyleMaterialTreatmentParameters>
        {
            [StyleMaterialRole.Body] = new(
                Saturation: 1.02f,
                TransitionWidthScale: 0.50f,
                ValueContrast: 0.32f,
                ShadeGamma: 1.65f),
            [StyleMaterialRole.Hair] = new(
                Saturation: 1.04f,
                TransitionWidthScale: 0.50f,
                ValueContrast: 0.16f,
                ShadeGamma: 1.40f,
                HairHighlightStrength: 0.40f,
                HairHighlightWidth: 0.08f),
            [StyleMaterialRole.Face] = new(),
            [StyleMaterialRole.Eye] = new(),
        }.AsReadOnly();

    private static readonly IReadOnlyList<StyleMaterialModeDescriptor> ModeDescriptors = BuildModeDescriptors();
    private static readonly IReadOnlyList<StyleParameterDescriptor> StyleGlobalParameterDescriptors =
        BuildGlobalStyleParameters(DefaultStylizedShadingValue, defaultTextIsZhCn: true);
    private static readonly IReadOnlyList<StyleShaderModule> ShaderModules = StarRailShaders.CreateAllModules();
    private static readonly IReadOnlyList<StyleV2ShaderModule> V2ShaderModules = StarRailShaders.CreateV2Modules();

    private StarRailStyleDefinition()
    {
    }

    public override string StyleId => CanonicalStyleId;
    public override LocalizedText DisplayName => DisplayNameText;
    public override LocalizedText? Description => DescriptionText;
    public override string? Author => "MDA";
    public override Version Version { get; } = new(1, 0, 0);
    public override bool SupportsMaterialRoleGuessing => true;
    public override StyleOutlineDefaults DefaultOutline => DefaultOutlineValue;
    public override StyleToonResponseDefaults DefaultToonResponse => DefaultToonValue;
    public override StyleStylizedShadingParameters DefaultStylizedShading => DefaultStylizedShadingValue;
    public override StyleFaceEyeDefaults DefaultFaceEye => DefaultFaceEyeValue;
    public override IReadOnlyDictionary<StyleMaterialRole, StyleMaterialTreatmentParameters> DefaultRoleTreatments => DefaultRoleTreatmentsValue;
    public override IReadOnlyList<StyleMaterialModeDescriptor> MaterialModes => ModeDescriptors;
    public override IReadOnlyList<StyleParameterDescriptor> StyleParameters => StyleGlobalParameterDescriptors;

    public override IReadOnlyList<StyleShaderModule> GetShaderModules() => ShaderModules;

    public StyleShaderAbiVersion SupportedShaderAbi => StyleShaderAbiVersion.V2;

    public IReadOnlyList<StyleV2ShaderModule> GetV2ShaderModules() => V2ShaderModules;

    public StyleV2DrawData? BuildV2MaterialDrawData(StyleDrawContext context, StyleV2SemanticRole semanticRole)
    {
        ArgumentNullException.ThrowIfNull(context);
        var (face, hair, body, lightmapRamp) = ExtractBindings(context.Bindings);
        var effectiveRole = ResolveEffectiveV2Role(context, semanticRole, hasConservativeBodyBinding: body is not null || lightmapRamp is not null);

        if (face is not null
            && effectiveRole == StyleV2SemanticRole.Face
            && (context.FaceEyeDefaults?.FaceNormalShadeStrength ?? 1f) != 0f)
        {
            return BuildV2FaceSdfDrawData(context, face);
        }

        if (hair is not null && (context.ResolvedRole == StyleMaterialRole.Hair || semanticRole == StyleV2SemanticRole.Hair))
            return BuildV2HairDrawData(context, hair);

        if (body is not null && (context.ResolvedRole is StyleMaterialRole.Body or StyleMaterialRole.Hair || semanticRole is StyleV2SemanticRole.Body or StyleV2SemanticRole.Hair or StyleV2SemanticRole.Cloth or StyleV2SemanticRole.Metal or StyleV2SemanticRole.Skin))
            return BuildV2BodyDrawData(context, body, effectiveRole);

        if (lightmapRamp is not null && (context.ResolvedRole is StyleMaterialRole.Body or StyleMaterialRole.Hair || semanticRole is StyleV2SemanticRole.Body or StyleV2SemanticRole.Hair or StyleV2SemanticRole.Cloth or StyleV2SemanticRole.Metal or StyleV2SemanticRole.Skin))
            return BuildV2LightmapRampDrawData(context, lightmapRamp, effectiveRole);

        return BuildV2DefaultDrawData(context, effectiveRole);
    }

    private static (StyleMaterialBindingData? Face, StyleMaterialBindingData? Hair, StyleMaterialBindingData? Body, StyleMaterialBindingData? LightmapRamp)
        ExtractBindings(IReadOnlyList<StyleMaterialBindingData>? bindings)
    {
        StyleMaterialBindingData? face = null;
        StyleMaterialBindingData? hair = null;
        StyleMaterialBindingData? body = null;
        StyleMaterialBindingData? lightmapRamp = null;

        if (bindings is { Count: > 0 })
        {
            foreach (var binding in bindings)
            {
                if (!string.Equals(binding.StyleId, CanonicalStyleId, StringComparison.Ordinal))
                    continue;
                switch (binding.ModeId)
                {
                    case ModeFaceSdf: face = binding; break;
                    case ModeHair: hair = binding; break;
                    case ModeBody: body = binding; break;
                    case ModeLightmapRamp: lightmapRamp = binding; break;
                }
            }
        }

        return (face, hair, body, lightmapRamp);
    }

    private static StyleV2DrawData BuildV2DefaultDrawData(StyleDrawContext context, StyleV2SemanticRole role)
    {
        var inputs = ResolveV2DefaultInputs(
            context, DefaultStylizedShadingValue, DefaultRoleTreatmentsValue, DefaultToonValue, fallbackTransitionWidthScale: 1f);
        float faceNormalStrength = context.FaceEyeDefaults?.FaceNormalShadeStrength ?? DefaultFaceEyeValue.FaceNormalShadeStrength;
        float effectiveSaturation = MathF.Min(inputs.Shading.Saturation * (inputs.Treatment?.Saturation ?? 1f), 1.18f);
        float v2Contrast = inputs.Shading.Contrast * 0.58f;
        float v2ValueContrast = (inputs.Treatment?.ValueContrast ?? 0f) * 0.42f;

        var cb = PackV2DefaultConstantBuffer(
            inputs.Shading,
            inputs.Treatment,
            effectiveSaturation,
            v2Contrast,
            inputs.TransitionWidth,
            inputs.Threshold,
            slot3W: faceNormalStrength,
            valueContrast: v2ValueContrast,
            fallbackHairHighlightWidth: 0.12f);

        return new StyleV2DrawData(
            ShaderModuleId: StarRailShaders.DefaultModuleId,
            SurfaceContract: BuildStarRailV2SurfaceContract(role, isFaceSdf: false, customRimStrength: 0f),
            ConstantBufferData: cb) { StylizedShadingOverride = inputs.GlobalOverride };
    }

    private static StyleV2DrawData BuildV2FaceSdfDrawData(StyleDrawContext context, StyleMaterialBindingData face)
    {
        float faceNormalWeight = context.FaceEyeDefaults?.FaceNormalShadeStrength ?? 1f;
        var (cb, textures) = BuildFaceSdfPayload(context, face, faceNormalWeight > 0f ? 1f : 0f);
        return new StyleV2DrawData(
            ShaderModuleId: StarRailShaders.FaceSdfModuleId,
            SurfaceContract: BuildStarRailV2SurfaceContract(StyleV2SemanticRole.Face, isFaceSdf: true, customRimStrength: 0f),
            ConstantBufferData: cb,
            TextureBindings: textures);
    }

    private static StyleV2DrawData BuildV2HairDrawData(StyleDrawContext context, StyleMaterialBindingData hair)
    {
        var (cb, textures) = BuildHairDrawPayload(
            context, hair, allowAlphaChannel: false, strictRequiredSlots: false, filterNonFinite: true);
        return new StyleV2DrawData(
            ShaderModuleId: StarRailShaders.HairModuleId,
            SurfaceContract: BuildStarRailV2SurfaceContract(StyleV2SemanticRole.Hair, isFaceSdf: false, customRimStrength: 0f),
            ConstantBufferData: cb,
            TextureBindings: textures);
    }

    private static StyleV2DrawData BuildV2BodyDrawData(StyleDrawContext context, StyleMaterialBindingData body, StyleV2SemanticRole role)
    {
        var inputs = ReadBodyMatcapInputs(
            context, body, strictRequiredSlots: false, filterNonFinite: true, convertColorsToLinear: true, clampUvChannel: true);
        return new StyleV2DrawData(
            ShaderModuleId: StarRailShaders.BodyModuleId,
            SurfaceContract: BuildStarRailV2SurfaceContract(role, isFaceSdf: false, customRimStrength: inputs.RimStrength),
            ConstantBufferData: BuildStarRailBodyConstantBuffer(inputs),
            TextureBindings: inputs.Textures);
    }

    private static StyleV2DrawData BuildV2LightmapRampDrawData(StyleDrawContext context, StyleMaterialBindingData ramp, StyleV2SemanticRole role)
    {
        var (cb, textures) = BuildLightmapRampPayload(context, ramp);
        return new StyleV2DrawData(
            ShaderModuleId: StarRailShaders.LightmapRampModuleId,
            SurfaceContract: BuildStarRailV2SurfaceContract(role, isFaceSdf: false, customRimStrength: 0f),
            ConstantBufferData: cb,
            TextureBindings: textures);
    }

    private static StyleV2MaterialSurfaceContract BuildStarRailV2SurfaceContract(
        StyleV2SemanticRole role, bool isFaceSdf, float customRimStrength)
        => BuildV2SurfaceContract(role, isFaceSdf, customRimStrength, faceRimWeight: 0.35f, baseRimWeight: 0.85f, maxCustomRimDeduction: 0.85f);

    public override StyleMaterialClassification ClassifyMaterial(StyleMaterialInspectionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.ExplicitRole is { } explicitRole)
            return new StyleMaterialClassification(explicitRole);

        if (context.Bindings is { Count: > 0 })
        {
            foreach (var binding in context.Bindings)
            {
                if (!string.Equals(binding.StyleId, CanonicalStyleId, StringComparison.Ordinal))
                    continue;
                switch (binding.ModeId)
                {
                    case ModeFaceSdf:
                        return new StyleMaterialClassification(StyleMaterialRole.Face);
                    case ModeHair:
                        return new StyleMaterialClassification(StyleMaterialRole.Hair);
                    case ModeBody:
                    case ModeLightmapRamp:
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

        if (context.Bindings.Count > 1)
        {
            return ErrorText(
                "星穹铁道风格同一材质仅支持单一专用模式绑定。",
                "Star Rail style does not allow combining multiple material mode bindings on a single material.",
                "スターレイルスタイルでは同じマテリアルに複数の専用モードを設定できません。");
        }

        var binding = context.Bindings[0];
        if (binding is null)
            return ErrorText("材质绑定列表包含空条目。", "Material bindings cannot contain null.", "マテリアルバインディングに null が含まれています。");

        if (!string.Equals(binding.StyleId, CanonicalStyleId, StringComparison.Ordinal))
            return ErrorText($"绑定 StyleId '{binding.StyleId}' 不属于星穹铁道风格。", $"Binding StyleId '{binding.StyleId}' does not match '{CanonicalStyleId}'.", $"バインディングの StyleId '{binding.StyleId}' が '{CanonicalStyleId}' と一致しません。");

        return binding.ModeId switch
        {
            ModeDefault => StyleValidationResult.Ok,
            ModeFaceSdf => ValidateFaceSdf(context, binding),
            ModeHair => ValidateHair(context, binding),
            ModeBody => ValidateBody(context, binding),
            ModeLightmapRamp => ValidateLightmapRamp(context, binding),
            _ => ErrorText($"星穹铁道风格不支持材质模式 '{binding.ModeId}'。", $"Unknown Star Rail material mode '{binding.ModeId}'.", $"未対応のスターレイルマテリアルモード '{binding.ModeId}' です。"),
        };
    }

    public override IReadOnlyList<StyleSceneTextureRequest> GetSceneTextureRequests(StyleMaterialBindingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Bindings is null || context.Bindings.Count == 0)
            return Array.Empty<StyleSceneTextureRequest>();

        var seen = new HashSet<int>();
        var list = new List<StyleSceneTextureRequest>(4);

        void Add(int index, StyleTextureEncoding encoding, bool isOptional = false)
        {
            if (index >= 0 && seen.Add(index))
                list.Add(new StyleSceneTextureRequest(index, encoding, StyleTextureMipRule.PointNoMip, IsOptional: isOptional));
        }

        foreach (var binding in context.Bindings)
        {
            if (!string.Equals(binding.StyleId, CanonicalStyleId, StringComparison.Ordinal))
                continue;
            switch (binding.ModeId)
            {
                case ModeFaceSdf:
                    Add(GetSlotOrDefault(binding, "primary"), StyleTextureEncoding.Linear);
                    break;
                case ModeHair:
                    Add(GetSlotOrDefault(binding, "highlight"), StyleTextureEncoding.Linear);
                    Add(GetSlotOrDefault(binding, "shadow"), StyleTextureEncoding.Linear);
                    break;
                case ModeBody:
                    Add(GetSlotOrDefault(binding, "normal"), StyleTextureEncoding.Linear, isOptional: true);
                    Add(GetSlotOrDefault(binding, "detail"), StyleTextureEncoding.Linear, isOptional: true);
                    Add(GetSlotOrDefault(binding, "mask"), StyleTextureEncoding.Linear, isOptional: true);
                    var matcapEncoding = ParseColorEncoding(GetString(binding, "matcapEncoding", "LinearRgb"), out _);
                    Add(GetSlotOrDefault(binding, "matcap"), matcapEncoding, isOptional: true);
                    break;
                case ModeLightmapRamp:
                    Add(GetSlotOrDefault(binding, "lightmap"), StyleTextureEncoding.Linear);
                    Add(GetSlotOrDefault(binding, "warmRamp"), StyleTextureEncoding.Linear);
                    Add(GetSlotOrDefault(binding, "coolRamp"), StyleTextureEncoding.Linear, isOptional: true);
                    break;
            }
        }

        return list.Count == 0 ? Array.Empty<StyleSceneTextureRequest>() : Array.AsReadOnly(list.ToArray());
    }

    public override bool RequiresSourceGeometry(StyleMaterialBindingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Bindings is null)
            return false;

        foreach (var binding in context.Bindings)
        {
            if (binding is not null
                && string.Equals(binding.StyleId, CanonicalStyleId, StringComparison.Ordinal)
                && string.Equals(binding.ModeId, ModeBody, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public override StyleBoneTransformRequest? GetBoneTransformRequest(StyleMaterialBindingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.ResolvedRole != StyleMaterialRole.Face || context.Bindings is null)
            return null;

        foreach (var binding in context.Bindings)
        {
            if (!string.Equals(binding.StyleId, CanonicalStyleId, StringComparison.Ordinal)
                || !string.Equals(binding.ModeId, ModeFaceSdf, StringComparison.Ordinal))
                continue;

            if (TryCreateSelectedBoneRequest(binding.BoneBinding) is { } request)
                return request;
        }

        return null;
    }

    public override StyleDrawData? BuildMaterialDrawData(StyleDrawContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var (face, hair, body, lightmapRamp) = ExtractBindings(context.Bindings);

        if (face is not null
            && context.ResolvedRole == StyleMaterialRole.Face
            && (context.FaceEyeDefaults?.FaceNormalShadeStrength ?? 1f) != 0f)
        {
            return BuildFaceSdfDrawData(context, face);
        }

        if (hair is not null && context.ResolvedRole == StyleMaterialRole.Hair)
            return BuildHairDrawData(context, hair);

        if (body is not null && context.ResolvedRole is StyleMaterialRole.Body or StyleMaterialRole.Hair)
            return BuildBodyDrawData(context, body);

        if (lightmapRamp is not null && context.ResolvedRole is StyleMaterialRole.Body or StyleMaterialRole.Hair)
            return BuildLightmapRampDrawData(context, lightmapRamp);

        var stylizedOverride = ResolveGlobalStylizedOverride(context, DefaultStylizedShadingValue);
        bool hasDedicatedBinding = face is not null || hair is not null || body is not null || lightmapRamp is not null;
        if (stylizedOverride is null && !hasDedicatedBinding)
            return null;

        return new StyleDrawData(
            ShaderModuleId: StarRailShaders.DefaultModuleId,
            StylizedShadingOverride: stylizedOverride);
    }

    private static (byte[] ConstantBuffer, StyleTextureBinding[] Textures) BuildFaceSdfPayload(
        StyleDrawContext context, StyleMaterialBindingData face, float normalWeightFlag)
    {
        var (forward, right) = ResolveFaceBasisWithFallback(context, face.BoneBinding);
        float transition = GetFiniteFloat(face, "transition", 1f);
        float offset = GetFiniteFloat(face, "offset", 1f);
        float useAlpha = string.Equals(GetString(face, "encoding", "GrayRed"), "Alpha", StringComparison.Ordinal) ? 1f : 0f;

        var cb = new StyleConstantBufferBuilder()
            .Write(new Vector4(forward, 0f))
            .Write(new Vector4(right, 0f))
            .Write(new Vector4(transition, offset, useAlpha, normalWeightFlag))
            .ToArray();

        int primary = ResolveComposedTextureIndex(context, GetSlotOrDefault(face, "primary"));
        return (cb, [PointTexture(0, primary)]);
    }

    private static StyleDrawData BuildFaceSdfDrawData(StyleDrawContext context, StyleMaterialBindingData face)
    {
        var (cb, textures) = BuildFaceSdfPayload(context, face, normalWeightFlag: 0f);
        return new StyleDrawData(
            ShaderModuleId: StarRailShaders.FaceSdfModuleId,
            ConstantBufferData: cb,
            TextureBindings: textures);
    }

    private static StyleDrawData BuildHairDrawData(StyleDrawContext context, StyleMaterialBindingData hair)
    {
        var (cb, textures) = BuildHairDrawPayload(
            context, hair, allowAlphaChannel: false, strictRequiredSlots: false, filterNonFinite: true);
        return new StyleDrawData(
            ShaderModuleId: StarRailShaders.HairModuleId,
            ConstantBufferData: cb,
            TextureBindings: textures);
    }

    private static StyleDrawData BuildBodyDrawData(StyleDrawContext context, StyleMaterialBindingData body)
    {
        var inputs = ReadBodyMatcapInputs(
            context, body, strictRequiredSlots: false, filterNonFinite: true, convertColorsToLinear: false, clampUvChannel: true);
        return new StyleDrawData(
            ShaderModuleId: StarRailShaders.BodyModuleId,
            ConstantBufferData: BuildStarRailBodyConstantBuffer(inputs),
            TextureBindings: inputs.Textures,
            BufferBindings:
            [
                new StyleBufferBinding(0, StyleBufferKind.MikkTangentCorners, $"uv{inputs.UvChannel}"),
            ]);
    }

    private static (byte[] ConstantBuffer, IReadOnlyList<StyleTextureBinding> Textures) BuildLightmapRampPayload(
        StyleDrawContext context, StyleMaterialBindingData ramp)
    {
        int stripCount = Math.Clamp((int)Math.Round(GetFiniteDouble(ramp, "stripCount", 8.0)), 1, 16);
        float rampMix = GetFiniteFloat(ramp, "rampMix", 1f);
        float shadowSoftness = GetFiniteFloat(ramp, "shadowSoftness", 1f);
        float shadowStrength = GetFiniteFloat(ramp, "shadowStrength", 1f);
        float specularStrength = GetFiniteFloat(ramp, "specularStrength", 1f);
        float specularPower = GetFiniteFloat(ramp, "specularPower", 10f);
        float rampIsSrgb = string.Equals(GetString(ramp, "rampEncoding", "Srgb"), "Srgb", StringComparison.Ordinal) ? 1f : 0f;
        float shadowIsRed = string.Equals(GetString(ramp, "shadowChannel", "Green"), "Red", StringComparison.Ordinal) ? 1f : 0f;
        float specularIsAlpha = string.Equals(GetString(ramp, "specularChannel", "Blue"), "Alpha", StringComparison.Ordinal) ? 1f : 0f;

        int lightmapLocal = GetSlotOrDefault(ramp, "lightmap");
        int warmLocal = GetSlotOrDefault(ramp, "warmRamp");
        int coolLocal = GetSlotOrDefault(ramp, "coolRamp");
        bool hasCool = coolLocal >= 0;

        var cb = new StyleConstantBufferBuilder()
            .Write(new Vector4(stripCount, rampMix, shadowSoftness, shadowStrength))
            .Write(new Vector4(specularStrength, specularPower, hasCool ? 1f : 0f, rampIsSrgb))
            .Write(new Vector4(shadowIsRed, specularIsAlpha, 0f, 0f))
            .ToArray();

        var textures = new List<StyleTextureBinding>(3)
        {
            PointTexture(0, ResolveComposedTextureIndex(context, lightmapLocal)),
            PointTexture(1, ResolveComposedTextureIndex(context, warmLocal)),
        };
        if (hasCool)
            textures.Add(PointTexture(2, ResolveComposedTextureIndex(context, coolLocal)));

        return (cb, textures);
    }

    private static StyleDrawData BuildLightmapRampDrawData(StyleDrawContext context, StyleMaterialBindingData ramp)
    {
        var (cb, textures) = BuildLightmapRampPayload(context, ramp);
        return new StyleDrawData(
            ShaderModuleId: StarRailShaders.LightmapRampModuleId,
            ConstantBufferData: cb,
            TextureBindings: textures);
    }

    private static StyleValidationResult ValidateFaceSdf(StyleMaterialValidationContext context, StyleMaterialBindingData face)
    {
        if (context.ResolvedRole != StyleMaterialRole.Face)
            return ErrorText("星穹铁道 FaceSDF 必须用于 Face 角色材质。", "Star Rail FaceSDF requires an explicitly selected Face material.", "スターレイルの FaceSDF は Face ロールのマテリアルが必要です。");

        var slotResult = ValidateTextureSlot(context, face, "primary", required: true);
        if (!slotResult.IsValid) return slotResult;

        if (face.TextureSlots is not null && face.TextureSlots.TryGetValue("secondary", out int secIdx) && secIdx != -1)
            return ErrorText("星穹铁道 FaceSDF 不支持次级贴图槽位 'secondary'。", "Star Rail FaceSDF does not support a secondary texture slot.", "スターレイルの FaceSDF は secondary スロットに対応していません。");

        string encoding = GetString(face, "encoding", "GrayRed");
        if (encoding is not ("GrayRed" or "Alpha"))
            return ErrorText($"星穹铁道 FaceSDF 仅支持 'GrayRed' 或 'Alpha' 编码（收到 '{encoding}'）。", $"Star Rail FaceSDF encoding must be 'GrayRed' or 'Alpha' (got '{encoding}').", $"スターレイルの FaceSDF エンコーディングは 'GrayRed' または 'Alpha' のみ対応しています（'{encoding}'）。");

        var numResult = ValidateNumberRange(face, "transition", 0.001, 100.0);
        if (!numResult.IsValid) return numResult;
        numResult = ValidateNumberRange(face, "offset", -2.0, 2.0);
        if (!numResult.IsValid) return numResult;

        return ValidateOptionalFaceBoneBinding(face.BoneBinding);
    }

    private static StyleValidationResult ValidateHair(StyleMaterialValidationContext context, StyleMaterialBindingData hair)
    {
        if (context.ResolvedRole != StyleMaterialRole.Hair)
            return ErrorText("星穹铁道专用头发高光必须用于 Hair 角色材质。", "Dedicated Star Rail hair requires an explicitly selected Hair material.", "スターレイルの専用髪ハイライトは Hair ロールのマテリアルが必要です。");

        var slotResult = ValidateTextureSlot(context, hair, "highlight", required: true);
        if (!slotResult.IsValid) return slotResult;
        slotResult = ValidateTextureSlot(context, hair, "shadow", required: true);
        if (!slotResult.IsValid) return slotResult;

        string channel = GetString(hair, "highlightChannel", "Blue");
        if (!string.Equals(channel, "Blue", StringComparison.Ordinal))
            return ErrorText($"星穹铁道头发高光通道仅支持 'Blue'，不允许使用 '{channel}'。", $"Star Rail hair requires 'Blue' highlight channel ('{channel}' is not allowed).", $"スターレイルの髪ハイライトチャンネルは 'Blue' のみ対応しています（'{channel}' は不可）。");

        return ValidateHairNumericRanges(hair);
    }

    private static StyleValidationResult ValidateBody(StyleMaterialValidationContext context, StyleMaterialBindingData body)
    {
        if (context.ResolvedRole is not (StyleMaterialRole.Body or StyleMaterialRole.Hair))
            return ErrorText("星穹铁道 Body 材质仅允许用于 Body 或 Hair 角色（Face 与 Eye 受保护）。", "Star Rail Body mode requires Body or Hair role; Face and Eye are protected.", "スターレイルの Body モードは Body または Hair のみ使用できます（Face と Eye は保護されています）。");

        foreach (string slotKey in new[] { "normal", "detail", "mask", "matcap" })
        {
            var r = ValidateTextureSlot(context, body, slotKey, required: true);
            if (!r.IsValid) return r;
        }

        string encoding = GetString(body, "matcapEncoding", "LinearRgb");
        if (!IsSupportedMatcapEncoding(encoding))
            return ErrorText($"不支持的 MatCap 颜色编码 '{encoding}'。", $"Unsupported MatCap color encoding '{encoding}'.", $"未対応の MatCap カラーエンコーディング '{encoding}' です。");

        string genRev = GetString(body, "generatorRevision", "mikk-v1");
        if (!string.Equals(genRev, "mikk-v1", StringComparison.Ordinal))
            return ErrorText($"星穹铁道 Body 切线仅支持 'mikk-v1'（收到 '{genRev}'）。", $"Star Rail Body requires 'mikk-v1' tangent generator (got '{genRev}').", $"スターレイル Body の接線生成リビジョンは 'mikk-v1' のみ対応しています（'{genRev}'）。");

        if (body.NumberValues is not null && body.NumberValues.TryGetValue("uvChannel", out double uvChan))
        {
            if (!double.IsFinite(uvChan) || uvChan < 0.0 || uvChan > 4.0 || uvChan != Math.Truncate(uvChan))
                return ErrorText($"参数 'uvChannel' 必须为 [0, 4] 范围内的整数（收到 {uvChan}）。", $"Parameter 'uvChannel' must be an integer in [0, 4] (got {uvChan}).", $"パラメータ 'uvChannel' は [0, 4] の整数である必要があります（値: {uvChan}）。");
        }

        return ValidateBodyMatcapNumericAndColorRanges(body, requireExactColorLength3: false);
    }

    private static StyleValidationResult ValidateLightmapRamp(StyleMaterialValidationContext context, StyleMaterialBindingData ramp)
    {
        if (context.ResolvedRole is not (StyleMaterialRole.Body or StyleMaterialRole.Hair))
            return ErrorText("星穹铁道分区 LightMap 色表仅允许用于 Body 或 Hair 角色（Face 与 Eye 受保护）。", "Star Rail LightMap Ramp mode requires Body or Hair role; Face and Eye are protected.", "スターレイルの分区 LightMap ランプモードは Body または Hair のみ使用できます（Face と Eye は保護されています）。");

        var slotResult = ValidateTextureSlot(context, ramp, "lightmap", required: true);
        if (!slotResult.IsValid) return slotResult;
        slotResult = ValidateTextureSlot(context, ramp, "warmRamp", required: true);
        if (!slotResult.IsValid) return slotResult;
        slotResult = ValidateTextureSlot(context, ramp, "coolRamp", required: false);
        if (!slotResult.IsValid) return slotResult;

        string rampEncoding = GetString(ramp, "rampEncoding", "Srgb");
        if (rampEncoding is not ("Srgb" or "LinearRgb"))
            return ErrorText($"不支持的色表色彩空间 '{rampEncoding}'。", $"Unsupported ramp color encoding '{rampEncoding}'.", $"未対応のランプカラーエンコーディング '{rampEncoding}' です。");

        string shadowChannel = GetString(ramp, "shadowChannel", "Green");
        if (shadowChannel is not ("Green" or "Red"))
            return ErrorText($"分区色表阴影通道仅支持 'Green' 或 'Red'（收到 '{shadowChannel}'）。", $"LightMap Ramp shadow channel must be 'Green' or 'Red' (got '{shadowChannel}').", $"LightMap ランプのシャドウチャンネルは 'Green' または 'Red' のみ対応しています（'{shadowChannel}'）。");

        string specularChannel = GetString(ramp, "specularChannel", "Blue");
        if (specularChannel is not ("Blue" or "Alpha"))
            return ErrorText($"分区色表高光通道仅支持 'Blue' 或 'Alpha'（收到 '{specularChannel}'）。", $"LightMap Ramp specular channel must be 'Blue' or 'Alpha' (got '{specularChannel}').", $"LightMap ランプのスペキュラチャンネルは 'Blue' または 'Alpha' のみ対応しています（'{specularChannel}'）。");

        if (ramp.NumberValues is not null && ramp.NumberValues.TryGetValue("stripCount", out double stripCount))
        {
            if (!double.IsFinite(stripCount) || stripCount < 1.0 || stripCount > 16.0 || stripCount != Math.Truncate(stripCount))
                return ErrorText($"参数 'stripCount' 必须为 [1, 16] 范围内的整数（收到 {stripCount}）。", $"Parameter 'stripCount' must be an integer in [1, 16] (got {stripCount}).", $"パラメータ 'stripCount' は [1, 16] の整数である必要があります（値: {stripCount}）。");
        }

        var numResult = ValidateNumberRange(ramp, "rampMix", 0.0, 1.0);
        if (!numResult.IsValid) return numResult;
        numResult = ValidateNumberRange(ramp, "shadowSoftness", 0.0, 4.0);
        if (!numResult.IsValid) return numResult;
        numResult = ValidateNumberRange(ramp, "shadowStrength", 0.0, 4.0);
        if (!numResult.IsValid) return numResult;
        numResult = ValidateNumberRange(ramp, "specularStrength", 0.0, 4.0);
        if (!numResult.IsValid) return numResult;
        return ValidateNumberRange(ramp, "specularPower", 1.0, 128.0);
    }

    private static StyleValidationResult ErrorText(string zhCn, string en, string ja) => Error(en, zhCn, ja);

    private static byte[] BuildStarRailBodyConstantBuffer(in BodyMatcapInputs p) => new StyleConstantBufferBuilder()
        .Write(new Vector4(p.DetailStrength, p.MetallicSaturation, p.HighlightCoefficient, p.HighlightStrength))
        .Write(new Vector4(p.ShadowCoefficient, p.ShadowSoftness, p.ShadowColorStrength, p.WarmBandStrength))
        .Write(new Vector4(p.ShadowColor, p.IsBgr ? 1f : 0f))
        .Write(new Vector4(p.RimColor, p.RimStrength))
        .Write(new Vector4(p.RimSize, p.RimDirectionRadians, p.RotationRadians, 0f))
        .ToArray();

    private static (Vector3 Forward, Vector3 Right) ResolveFaceBasisWithFallback(
        StyleDrawContext context,
        StyleBoneAxisBinding? boneBinding)
    {
        Vector3 rawForward;
        Vector3 rawRight;
        if (context.EvaluatedBone is { } evaluated && boneBinding?.Mode == StyleBoneTrackingMode.SelectedBone)
        {
            rawForward = evaluated.WorldForward;
            rawRight = evaluated.WorldRight;
        }
        else
        {
            rawForward = boneBinding?.FixedWorldForward ?? DefaultHeadWorldForward;
            rawRight = boneBinding?.FixedWorldRight ?? DefaultHeadWorldRight;
        }

        if (!IsFinite(rawForward) || rawForward.LengthSquared() < 1e-12f) rawForward = DefaultHeadWorldForward;
        if (!IsFinite(rawRight) || rawRight.LengthSquared() < 1e-12f) rawRight = DefaultHeadWorldRight;
        var nf = Vector3.Normalize(rawForward);
        var nr = Vector3.Normalize(rawRight);
        nr -= nf * Vector3.Dot(nf, nr);
        if (nr.LengthSquared() < 1e-8f)
        {
            var fallback = MathF.Abs(nf.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
            nr = Vector3.Normalize(Vector3.Cross(nf, fallback));
        }
        else
        {
            nr = Vector3.Normalize(nr);
        }
        return (nf, nr);
    }

    private static StyleValidationResult ValidateOptionalFaceBoneBinding(StyleBoneAxisBinding? boneBinding)
    {
        if (boneBinding is null)
            return StyleValidationResult.Ok;

        if (!Enum.IsDefined(boneBinding.Mode))
            return ErrorText("未知的骨骼追踪模式。", "Unknown bone tracking mode.", "不明なボーン追従モードです。");

        if (boneBinding.Mode == StyleBoneTrackingMode.SelectedBone)
        {
            if (string.IsNullOrWhiteSpace(boneBinding.BoneName))
                return ErrorText("SelectedBone 模式需要有效的骨骼名称或索引。", "SelectedBone mode requires a non-empty bone name.", "SelectedBone モードには有効なボーン名が必要です。");

            return CheckFaceSdfBasisVectors(
                boneBinding.LocalForward ?? DefaultHeadLocalForward,
                boneBinding.LocalUp ?? DefaultHeadLocalUp);
        }

        return CheckFaceSdfBasisVectors(
            boneBinding.FixedWorldForward ?? DefaultHeadWorldForward,
            boneBinding.FixedWorldRight ?? DefaultHeadWorldRight);
    }

    private static StyleValidationResult CheckFaceSdfBasisVectors(Vector3 a, Vector3 b)
    {
        if (!IsFinite(a) || !IsFinite(b) || !float.IsFinite(a.LengthSquared()) || !float.IsFinite(b.LengthSquared())
            || a.LengthSquared() < 1e-12f || b.LengthSquared() < 1e-12f)
        {
            return ErrorText("面部 SDF 方向向量必须为有限且非零的向量。", "FaceSDF axis vectors must be finite and non-zero.", "FaceSDF の方向ベクトルは有限かつ非ゼロである必要があります。");
        }
        var na = Vector3.Normalize(a);
        var nb = Vector3.Normalize(b);
        nb -= na * Vector3.Dot(na, nb);
        if (nb.LengthSquared() < 1e-8f)
        {
            return ErrorText("面部 SDF 前向与右向向量不能平行。", "FaceSDF forward and right axis vectors cannot be parallel.", "FaceSDF の前方ベクトルと右方向ベクトルは平行にできません。");
        }
        return StyleValidationResult.Ok;
    }

    private static IReadOnlyList<StyleMaterialModeDescriptor> BuildModeDescriptors()
    {
        StyleMaterialRole[] bodyOrHair = [StyleMaterialRole.Body, StyleMaterialRole.Hair];
        StyleMaterialRole[] allRoles = [StyleMaterialRole.Body, StyleMaterialRole.Face, StyleMaterialRole.Eye, StyleMaterialRole.Hair];

        var defaultMode = new StyleMaterialModeDescriptor(
            ModeId: ModeDefault,
            DisplayName: LocalizedText.From("标准三渲二", zhCn: "标准三渲二", en: "Standard Cel", ja: "標準トゥーン"),
            AllowedRoles: allRoles,
            Parameters: Array.Empty<StyleParameterDescriptor>(),
            TextureInputs: Array.Empty<StyleTextureSlotDescriptor>(),
            Description: LocalizedText.From(
                "普通 PMX 材质的默认星穹铁道三渲二着色与处理。",
                zhCn: "普通 PMX 材质的默认星穹铁道三渲二着色与处理。",
                en: "Default Honkai: Star Rail cel shading and PMX material treatment for ordinary materials.",
                ja: "通常PMXマテリアル向けの標準スターレイルトゥーンシェーディングとマテリアル処理。"));

        var faceSdfMode = new StyleMaterialModeDescriptor(
            ModeId: ModeFaceSdf,
            DisplayName: LocalizedText.From("面部 SDF", zhCn: "面部 SDF", en: "Face SDF", ja: "顔 SDF"),
            AllowedRoles: [StyleMaterialRole.Face],
            Parameters:
            [
                new StyleParameterDescriptor("transition", LocalizedText.From("过渡阈值缩放", zhCn: "过渡阈值缩放", en: "Transition", ja: "遷移幅"), StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: 0.001, MaxNumber: 100.0, Step: 0.01),
                new StyleParameterDescriptor("offset", LocalizedText.From("阴影中心偏移", zhCn: "阴影中心偏移", en: "Offset", ja: "オフセット"), StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: -2.0, MaxNumber: 2.0, Step: 0.01),
                new StyleParameterDescriptor(
                    "encoding",
                    LocalizedText.From("数据编码", zhCn: "数据编码", en: "Encoding", ja: "エンコーディング"),
                    StyleParameterKind.Enum,
                    DefaultString: "GrayRed",
                    EnumOptions:
                    [
                        new("GrayRed", LocalizedText.From("GrayRed", en: "GrayRed")),
                        new("Alpha", LocalizedText.From("Alpha 通道 (FaceMap A)", zhCn: "Alpha 通道 (FaceMap A)", en: "FaceMap Alpha", ja: "FaceMap Alpha (A チャンネル)")),
                    ]),
            ],
            TextureInputs:
            [
                new StyleTextureSlotDescriptor("primary", LocalizedText.From("灰度/Alpha FaceSDF 贴图", zhCn: "灰度/Alpha FaceSDF 贴图", en: "GrayRed / Alpha Face SDF Map", ja: "GrayRed / Alpha 顔 SDF マップ"), Required: true, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip),
            ],
            Description: LocalizedText.From(
                "基于 R 通道或 Alpha 通道 SDF 贴图与头部方向轴的星穹铁道面部阴影。",
                zhCn: "基于 R 通道或 Alpha 通道 SDF 贴图与头部方向轴的星穹铁道面部阴影。",
                en: "Honkai: Star Rail FaceSDF lighting driven by single-map Red or Alpha channel and head axes.",
                ja: "RまたはAlphaチャンネル単体マップと頭部軸によるスターレイルの顔SDFシェーディング。"),
            SupportsBoneTracking: true,
            BoneAxisDefaults: DefaultFaceBoneAxes);

        var hairMode = new StyleMaterialModeDescriptor(
            ModeId: ModeHair,
            DisplayName: LocalizedText.From("头发专用高光", zhCn: "头发专用高光", en: "Star Hair Specular", ja: "髪専用スペキュラ"),
            AllowedRoles: [StyleMaterialRole.Hair],
            Parameters:
            [
                new StyleParameterDescriptor("highlightChannel", LocalizedText.From("高光通道", zhCn: "高光通道", en: "Highlight Channel", ja: "ハイライトチャンネル"), StyleParameterKind.Enum, DefaultString: "Blue", EnumOptions: [new("Blue", LocalizedText.From("B 通道 (Blue)", zhCn: "B 通道 (Blue)", en: "Blue", ja: "Blue"))]),
                new StyleParameterDescriptor("highlightCoefficient", LocalizedText.From("高光系数偏移", zhCn: "高光系数偏移", en: "Highlight Coefficient", ja: "ハイライト係数"), StyleParameterKind.Float, DefaultNumber: 0.0, MinNumber: 0.0, MaxNumber: 1.0, Step: 0.01),
                new StyleParameterDescriptor("highlightBrightness", LocalizedText.From("高光亮度", zhCn: "高光亮度", en: "Highlight Brightness", ja: "ハイライト輝度"), StyleParameterKind.Float, DefaultNumber: 2.0, MinNumber: -1.0, MaxNumber: 10.0, Step: 0.05),
                new StyleParameterDescriptor("shadowCoefficient", LocalizedText.From("阴影系数", zhCn: "阴影系数", en: "Shadow Coefficient", ja: "シャドウ係数"), StyleParameterKind.Float, DefaultNumber: 0.5, MinNumber: 0.0, MaxNumber: 1.0, Step: 0.01),
                new StyleParameterDescriptor("shadowSoftness", LocalizedText.From("阴影柔和度", zhCn: "阴影柔和度", en: "Shadow Softness", ja: "シャドウ柔軟度"), StyleParameterKind.Float, DefaultNumber: 0.5, MinNumber: 0.1, MaxNumber: 1.0, Step: 0.01),
                new StyleParameterDescriptor("intensity", LocalizedText.From("高光总强度", zhCn: "高光总强度", en: "Intensity", ja: "強度"), StyleParameterKind.Float, DefaultNumber: 0.1, MinNumber: 0.0, MaxNumber: 16.0, Step: 0.01),
            ],
            TextureInputs:
            [
                new StyleTextureSlotDescriptor("highlight", LocalizedText.From("高光遮罩 (B 通道)", zhCn: "高光遮罩 (B 通道)", en: "Highlight Map (Blue)", ja: "ハイライトマップ (Blue)"), Required: true, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip),
                new StyleTextureSlotDescriptor("shadow", LocalizedText.From("阴影遮罩 (R 通道)", zhCn: "阴影遮罩 (R 通道)", en: "Shadow Map (Red)", ja: "シャドウマップ (Red)"), Required: true, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip),
            ],
            Description: LocalizedText.From(
                "星穹铁道专用头发 B/R 双贴图控制高光。",
                zhCn: "星穹铁道专用头发 B/R 双贴图控制高光。",
                en: "Honkai: Star Rail hair highlight controlled by Blue highlight mask and Red shadow mask.",
                ja: "Blue ハイライトと Red シャドウの2マップによるスターレイル専用髪ハイライト。")) { ReplacesOrdinaryPmxTreatment = true };

        var bodyMode = new StyleMaterialModeDescriptor(
            ModeId: ModeBody,
            DisplayName: LocalizedText.From("专用 Body MatCap", zhCn: "专用 Body MatCap", en: "Star Body MatCap", ja: "専用 Body MatCap"),
            AllowedRoles: bodyOrHair,
            Parameters:
            [
                new StyleParameterDescriptor(
                    "matcapEncoding",
                    LocalizedText.From("MatCap 色彩编码", zhCn: "MatCap 色彩编码", en: "MatCap Encoding", ja: "MatCap エンコーディング"),
                    StyleParameterKind.Enum,
                    DefaultString: "LinearRgb",
                    EnumOptions:
                    [
                        new("LinearRgb", LocalizedText.From("线性 RGB", zhCn: "线性 RGB", en: "Linear RGB", ja: "リニア RGB")),
                        new("Srgb", LocalizedText.From("sRGB", zhCn: "sRGB", en: "sRGB", ja: "sRGB")),
                        new("LinearBgr", LocalizedText.From("线性 BGR", zhCn: "线性 BGR", en: "Linear BGR", ja: "リニア BGR")),
                        new("SrgbBgr", LocalizedText.From("sRGB BGR", zhCn: "sRGB BGR", en: "sRGB BGR", ja: "sRGB BGR")),
                    ]),
                new StyleParameterDescriptor("generatorRevision", LocalizedText.From("切线生成器", zhCn: "切线生成器", en: "Generator Revision", ja: "接線ジェネレータ"), StyleParameterKind.Enum, DefaultString: "mikk-v1", EnumOptions: [new("mikk-v1", LocalizedText.From("MikkTSpace v1", en: "mikk-v1"))]),
                new StyleParameterDescriptor("uvChannel", LocalizedText.From("UV 通道", zhCn: "UV 通道", en: "UV Channel", ja: "UV チャンネル"), StyleParameterKind.Int, DefaultNumber: 0, MinNumber: 0, MaxNumber: 4, Step: 1),
                new StyleParameterDescriptor("normalStrength", LocalizedText.From("法线强度", zhCn: "法线强度", en: "Normal Strength", ja: "法線強度"), StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: 0.0, MaxNumber: 8.0, Step: 0.01),
                new StyleParameterDescriptor("detailStrength", LocalizedText.From("细节强度", zhCn: "细节强度", en: "Detail Strength", ja: "ディテール強度"), StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: 0.0, MaxNumber: 1.0, Step: 0.01),
                new StyleParameterDescriptor("metallicSaturation", LocalizedText.From("金属饱和度", zhCn: "金属饱和度", en: "Metallic Saturation", ja: "金属彩度"), StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: 0.0, MaxNumber: 4.0, Step: 0.01),
                new StyleParameterDescriptor("highlightCoefficient", LocalizedText.From("高光系数偏移", zhCn: "高光系数偏移", en: "Highlight Coefficient", ja: "ハイライト係数"), StyleParameterKind.Float, DefaultNumber: 0.0, MinNumber: -1.0, MaxNumber: 1.0, Step: 0.01),
                new StyleParameterDescriptor("highlightStrength", LocalizedText.From("MatCap 叠加强度", zhCn: "MatCap 叠加强度", en: "Highlight Strength", ja: "MatCap 強度"), StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: 0.0, MaxNumber: 1.0, Step: 0.01),
                new StyleParameterDescriptor("rotationRadians", LocalizedText.From("MatCap 旋转角（弧度）", zhCn: "MatCap 旋转角（弧度）", en: "Rotation (Radians)", ja: "MatCap 回転角（ラジアン）"), StyleParameterKind.Float, DefaultNumber: 0.0, MinNumber: -65536.0, MaxNumber: 65536.0, Step: 0.05),
                new StyleParameterDescriptor("shadowCoefficient", LocalizedText.From("阴影偏移系数", zhCn: "阴影偏移系数", en: "Shadow Coefficient", ja: "シャドウ係数"), StyleParameterKind.Float, DefaultNumber: 0.5, MinNumber: 0.0, MaxNumber: 1.0, Step: 0.01),
                new StyleParameterDescriptor("shadowSoftness", LocalizedText.From("阴影柔和度", zhCn: "阴影柔和度", en: "Shadow Softness", ja: "シャドウ柔軟度"), StyleParameterKind.Float, DefaultNumber: 0.1, MinNumber: 0.00001, MaxNumber: 1.0, Step: 0.01),
                new StyleParameterDescriptor("shadowColorStrength", LocalizedText.From("阴影调色强度", zhCn: "阴影调色强度", en: "Shadow Color Strength", ja: "シャドウカラー強度"), StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: 0.0, MaxNumber: 1.0, Step: 0.01),
                new StyleParameterDescriptor("warmBandStrength", LocalizedText.From("暖色交界带强度", zhCn: "暖色交界带强度", en: "Warm Band Strength", ja: "暖色境界帯強度"), StyleParameterKind.Float, DefaultNumber: 0.25, MinNumber: 0.0, MaxNumber: 1.0, Step: 0.01),
                new StyleParameterDescriptor("shadowColor", LocalizedText.From("阴影颜色", zhCn: "阴影颜色", en: "Shadow Color", ja: "シャドウカラー"), StyleParameterKind.Color3, DefaultVector: [DefaultBodyShadowColor.X, DefaultBodyShadowColor.Y, DefaultBodyShadowColor.Z], MinNumber: 0.0, MaxNumber: 1.0),
                new StyleParameterDescriptor("rimColor", LocalizedText.From("边缘光颜色", zhCn: "边缘光颜色", en: "Rim Color", ja: "リムカラー"), StyleParameterKind.Color3, DefaultVector: [DefaultBodyRimColor.X, DefaultBodyRimColor.Y, DefaultBodyRimColor.Z], MinNumber: 0.0, MaxNumber: 1.0),
                new StyleParameterDescriptor("rimStrength", LocalizedText.From("边缘光强度", zhCn: "边缘光强度", en: "Rim Strength", ja: "リム強度"), StyleParameterKind.Float, DefaultNumber: 0.0, MinNumber: 0.0, MaxNumber: 1.0, Step: 0.01),
                new StyleParameterDescriptor("rimSize", LocalizedText.From("边缘光范围", zhCn: "边缘光范围", en: "Rim Size", ja: "リムサイズ"), StyleParameterKind.Float, DefaultNumber: 0.75, MinNumber: 0.0, MaxNumber: 4.0, Step: 0.01),
                new StyleParameterDescriptor("rimDirectionRadians", LocalizedText.From("边缘光方向角（弧度）", zhCn: "边缘光方向角（弧度）", en: "Rim Direction (Radians)", ja: "リム方向角（ラジアン）"), StyleParameterKind.Float, DefaultNumber: 0.0, MinNumber: -65536.0, MaxNumber: 65536.0, Step: 0.05),
            ],
            TextureInputs:
            [
                new StyleTextureSlotDescriptor("normal", LocalizedText.From("法线贴图", zhCn: "法线贴图", en: "Normal Map", ja: "法線マップ"), Required: true, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip),
                new StyleTextureSlotDescriptor("detail", LocalizedText.From("细节贴图", zhCn: "细节贴图", en: "Detail Map", ja: "ディテールマップ"), Required: true, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip),
                new StyleTextureSlotDescriptor("mask", LocalizedText.From("遮罩贴图 (R/B)", zhCn: "遮罩贴图 (R/B)", en: "Mask Map (R/B)", ja: "マスクマップ (R/B)"), Required: true, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip),
                new StyleTextureSlotDescriptor("matcap", LocalizedText.From("MatCap 贴图", zhCn: "MatCap 贴图", en: "MatCap Texture", ja: "MatCap テクスチャ"), Required: true, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip),
            ],
            Description: LocalizedText.From(
                "基于 MikkTSpace 切线的星穹铁道角色机身与服饰 MatCap/边缘光。",
                zhCn: "基于 MikkTSpace 切线的星穹铁道角色机身与服饰 MatCap/边缘光。",
                en: "Honkai: Star Rail character body MatCap, warm terminator bands, and dielectric Fresnel rim driven by MikkTSpace tangents.",
                ja: "MikkTSpace接線に基づくスターレイルのボディMatCap・暖色境界帯・フレネルリムライト。")) { ReplacesOrdinaryPmxTreatment = true };

        var lightmapRampMode = new StyleMaterialModeDescriptor(
            ModeId: ModeLightmapRamp,
            DisplayName: LocalizedText.From("分区 LightMap 色表", zhCn: "分区 LightMap 色表", en: "Partitioned LightMap Ramp", ja: "分区 LightMap ランプ"),
            AllowedRoles: bodyOrHair,
            Parameters:
            [
                new StyleParameterDescriptor("stripCount", LocalizedText.From("色表行数", zhCn: "色表行数", en: "Strip Count", ja: "ランプ行数"), StyleParameterKind.Int, DefaultNumber: 8, MinNumber: 1, MaxNumber: 16, Step: 1),
                new StyleParameterDescriptor("rampMix", LocalizedText.From("冷暖色表混合 (0冷-1暖)", zhCn: "冷暖色表混合 (0冷-1暖)", en: "Cool/Warm Ramp Mix", ja: "冷暖ランプ混合"), StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: 0.0, MaxNumber: 1.0, Step: 0.01),
                new StyleParameterDescriptor("shadowSoftness", LocalizedText.From("阴影柔和度", zhCn: "阴影柔和度", en: "Shadow Softness", ja: "シャドウ柔軟度"), StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: 0.0, MaxNumber: 4.0, Step: 0.01),
                new StyleParameterDescriptor("shadowStrength", LocalizedText.From("阴影色表强度", zhCn: "阴影色表强度", en: "Shadow Ramp Strength", ja: "シャドウランプ強度"), StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: 0.0, MaxNumber: 4.0, Step: 0.01),
                new StyleParameterDescriptor("specularStrength", LocalizedText.From("高光强度", zhCn: "高光强度", en: "Specular Strength", ja: "スペキュラ強度"), StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: 0.0, MaxNumber: 4.0, Step: 0.01),
                new StyleParameterDescriptor("specularPower", LocalizedText.From("高光锐度", zhCn: "高光锐度", en: "Specular Power", ja: "スペキュラ鋭度"), StyleParameterKind.Float, DefaultNumber: 10.0, MinNumber: 1.0, MaxNumber: 128.0, Step: 0.5),
                new StyleParameterDescriptor(
                    "rampEncoding",
                    LocalizedText.From("色表色彩空间", zhCn: "色表色彩空间", en: "Ramp Encoding", ja: "ランプエンコーディング"),
                    StyleParameterKind.Enum,
                    DefaultString: "Srgb",
                    EnumOptions:
                    [
                        new("Srgb", LocalizedText.From("sRGB", zhCn: "sRGB", en: "sRGB", ja: "sRGB")),
                        new("LinearRgb", LocalizedText.From("线性 RGB", zhCn: "线性 RGB", en: "Linear RGB", ja: "リニア RGB")),
                    ]),
                new StyleParameterDescriptor(
                    "shadowChannel",
                    LocalizedText.From("阴影遮罩通道", zhCn: "阴影遮罩通道", en: "Shadow Channel", ja: "シャドウチャンネル"),
                    StyleParameterKind.Enum,
                    DefaultString: "Green",
                    EnumOptions:
                    [
                        new("Green", LocalizedText.From("G 通道 (新版)", zhCn: "G 通道 (新版)", en: "Green", ja: "Green")),
                        new("Red", LocalizedText.From("R 通道 (兼容)", zhCn: "R 通道 (兼容)", en: "Red", ja: "Red")),
                    ]),
                new StyleParameterDescriptor(
                    "specularChannel",
                    LocalizedText.From("高光遮罩通道", zhCn: "高光遮罩通道", en: "Specular Channel", ja: "スペキュラチャンネル"),
                    StyleParameterKind.Enum,
                    DefaultString: "Blue",
                    EnumOptions:
                    [
                        new("Blue", LocalizedText.From("B 通道", zhCn: "B 通道", en: "Blue", ja: "Blue")),
                        new("Alpha", LocalizedText.From("Alpha 通道 (发片)", zhCn: "Alpha 通道 (发片)", en: "Alpha", ja: "Alpha")),
                    ]),
            ],
            TextureInputs:
            [
                new StyleTextureSlotDescriptor("lightmap", LocalizedText.From("LightMap 贴图 (G/R阴影, B/A高光, A分区)", zhCn: "LightMap 贴图 (G/R阴影, B/A高光, A分区)", en: "LightMap (G/R Shadow, B/A Specular, A Strip)", ja: "LightMap (G/R影, B/Aハイライト, A行)"), Required: true, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip),
                new StyleTextureSlotDescriptor("warmRamp", LocalizedText.From("暖色调色表 (Warm Ramp)", zhCn: "暖色调色表 (Warm Ramp)", en: "Warm Ramp", ja: "暖色ランプ"), Required: true, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip),
                new StyleTextureSlotDescriptor("coolRamp", LocalizedText.From("冷色调色表 (可选 Cool Ramp)", zhCn: "冷色调色表 (可选 Cool Ramp)", en: "Cool Ramp (Optional)", ja: "冷色ランプ（任意）"), Required: false, Encoding: StyleTextureEncoding.Linear, MipRule: StyleTextureMipRule.PointNoMip),
            ],
            Description: LocalizedText.From(
                "星穹铁道分区 LightMap 冷暖查色表与局部高光模式（Alpha 分区选行、G/R 控明暗、B/A 控高光，兼容可选冷暖双 Ramp）。",
                zhCn: "星穹铁道分区 LightMap 冷暖查色表与局部高光模式（Alpha 分区选行、G/R 控明暗、B/A 控高光，兼容可选冷暖双 Ramp）。",
                en: "Honkai: Star Rail partitioned LightMap cool/warm ramp lookup and specular mask mode.",
                ja: "LightMap の Alpha 行選択・G/R 陰影・B/A ハイライトによるスターレイル分区冷暖ランプモード。")) { ReplacesOrdinaryPmxTreatment = true };

        return [defaultMode, faceSdfMode, hairMode, bodyMode, lightmapRampMode];
    }
}
