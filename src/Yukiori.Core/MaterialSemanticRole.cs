// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Internal;

namespace Yukiori.Core;

/// <summary>
/// Format-neutral semantic material role for Modern V2 rendering, GPU semantic mask encoding,
/// eye/eyebrow-over-hair stencil passes, and post-process isolation.
/// Explicit byte values are stable ABI IDs (0..10).
/// </summary>
public enum MaterialSemanticRole : byte
{
    Body = 0,
    Face = 1,
    Eye = 2,
    Eyebrow = 3,
    Eyelash = 4,
    Hair = 5,
    Skin = 6,
    Cloth = 7,
    Metal = 8,
    Stage = 9,
    Translucent = 10,
}

/// <summary>Refined Direction C surface material sub-class derived from <see cref="MaterialSemanticRole"/>
/// and compound-aware EN/JP/CN material name cues.</summary>
public enum MaterialSurfaceClass : byte
{
    Default = 0,
    Face = 1,
    Eye = 2,
    Hair = 3,
    Skin = 4,
    Cloth = 5,
    Leather = 6,
    SilkSatin = 7,
    LaceSheer = 8,
    Metal = 9,
    GemGlass = 10,
    Stage = 11,
}

/// <summary>Resolved GPU-neutral Direction C surface response properties inferred from semantic class
/// and sanitized PMX material cues.</summary>
public readonly record struct ResolvedMaterialSurfaceProperties(
    MaterialSurfaceClass SurfaceClass,
    float Metallic,
    float Roughness,
    float SpecularIblWeight,
    float Anisotropy,
    float Sheen,
    float ClearCoat,
    float Translucency,
    float SphereAddToIblBlend);

/// <summary>
/// Unified token- and compound-aware semantic material classifier across EN/JP/CN PMX material names.
/// Avoids naive substring false positives such as "eyeglass"/"網目" -> Eye, "hair_metal"/"髪飾り" -> Hair,
/// "surface" -> Face, "袖口" -> Face, or "发光" -> Hair.
/// </summary>
public static class MaterialSemanticClassifier
{
    private static readonly string[] LeatherTokens =
    [
        "leather", "belt", "boot", "boots", "shoe", "shoes", "heel", "heels",
        "glove", "gloves", "strap", "harness", "holster", "saddle"
    ];
    private static readonly string[] LeatherCjk =
    [
        "革", "皮革", "皮带", "皮帶", "皮靴", "ブーツ", "ベルト", "革靴", "皮",
        "鞋", "靴", "手套", "腿环", "腿環", "腰带", "腰帶", "護腕", "护腕", "腕带", "腕帶",
        "內著", "内着", "紧身", "緊身"
    ];
    private static readonly string[] ExplicitLeatherTokens = ["leather"];
    private static readonly string[] ExplicitLeatherCjk =
    [
        "革", "皮革", "皮", "腿环", "腿環", "護腕", "护腕", "腕带", "腕帶", "內著", "内着", "紧身", "緊身"
    ];

    private static readonly string[] SilkSatinTokens =
    [
        "silk", "satin", "velvet", "stocking", "stockings", "tights", "pantyhose",
        "ribbon", "bow", "tie", "necktie", "scarf", "brocade"
    ];
    private static readonly string[] SilkSatinCjk =
    [
        "丝绸", "絲綢", "缎", "緞", "丝袜", "絲襪", "丝带", "絲帶",
        "飘带", "飄帶", "後擺", "后摆", "礼服", "禮服", "裙", "上衣",
        "丝", "絲", "绸", "綢", "领结", "領結", "蝴蝶结", "蝴蝶結", "披肩",
        "サテン", "シルク", "ベルベット", "ストッキング", "タイツ", "ニーソ", "リボン"
    ];
    private static readonly string[] ExplicitSilkSatinTokens = ["silk", "satin", "velvet", "brocade"];
    private static readonly string[] ExplicitSilkSatinCjk = ["丝绸", "絲綢", "缎", "緞", "丝", "絲", "绸", "綢", "サテン", "シルク", "ベルベット"];

    private static readonly string[] LaceSheerTokens =
    [
        "lace", "organza", "tulle", "chiffon", "veil", "sheer", "mesh", "fishnet", "gossamer"
    ];
    private static readonly string[] LaceSheerCjk =
    [
        "蕾丝", "蕾絲", "薄纱", "薄紗", "纱", "紗", "透", "网", "網",
        "レース", "オーガンジー", "チュール", "シフォン", "網目", "网纱"
    ];

    private static readonly string[] GemGlassTokens =
    [
        "gem", "crystal", "jewel", "jewelry", "diamond", "pearl", "glass", "lens", "lenses", "ice", "water", "amber", "jade"
    ];
    private static readonly string[] GemGlassCjk =
    [
        "宝石", "寶石", "水晶", "玻璃", "镜片", "鏡片", "珠", "珍珠", "钻", "鑽",
        "ガラス", "レンズ", "ジュエル"
    ];

    private static readonly string[] MetalRefinementCjk =
    [
        "金属", "金屬", "戒指", "耳环", "耳環", "星环", "星環", "裙链", "裙鏈", "链", "鏈",
        "发饰", "髮飾", "头饰", "頭飾", "衣饰", "衣飾", "徽章", "胸针", "胸針", "扣"
    ];
    private static readonly string[] ClothOrnamentExceptionsCjk = ["衣饰花", "衣飾花"];

    private readonly record struct SurfaceClassProfile(
        float Metallic,
        float Roughness,
        float MinRoughness,
        float MaxRoughness,
        float SpecularIblWeight,
        float MaxSpecularIblWeight,
        float Anisotropy,
        float Sheen,
        float ClearCoat,
        float Translucency,
        float SphereAddToIblBlend,
        bool AllowPmxCueModulation);

    /// <summary>Resolves the effective semantic role from explicit material flags when present,
    /// falling back to <see cref="Guess(string?, bool, float, bool)"/>.</summary>
    public static MaterialSemanticRole Resolve(SceneMaterial material, OriginalFrameMaterialFlags? flags = null)
    {
        ArgumentNullException.ThrowIfNull(material);
        if (flags?.SemanticRole is { } explicitRole)
            return explicitRole;
        bool isStage = flags is { UseSceneLighting: true } or { PhysicalStage: true } or { GiToonResponseOverride: RayGiToonResponse.Continuous };
        bool isTransparent = material.Diffuse.W < 0.99f;
        var role = Guess(material.Name, isStageOrEnvironment: isStage, diffuseAlpha: material.Diffuse.W, isTransparent: isTransparent);
        // An import hint may disambiguate a generic name or veto a weak limb match.
        if (role == MaterialSemanticRole.Skin && material.InferredRole == MaterialSemanticRole.Body)
            return MaterialSemanticRole.Body;
        return role == MaterialSemanticRole.Body ? material.InferredRole ?? role : role;
    }

    /// <summary>Guesses a neutral semantic material role from a JP/CN/EN material name and optional context hints.</summary>
    public static MaterialSemanticRole Guess(
        string? materialName,
        bool isStageOrEnvironment = false,
        float diffuseAlpha = 1f,
        bool isTransparent = false)
        => (MaterialSemanticRole)MaterialSemanticRules.GuessRoleId(
            materialName, isStageOrEnvironment, diffuseAlpha, isTransparent);

    public static bool IsCharacterRole(MaterialSemanticRole role) => role != MaterialSemanticRole.Stage;
    public static bool IsFacialDetailRole(MaterialSemanticRole role) => role is MaterialSemanticRole.Face or MaterialSemanticRole.Eye or MaterialSemanticRole.Eyebrow or MaterialSemanticRole.Eyelash;
    public static bool ParticipatesInEyeOverHairStencil(MaterialSemanticRole role) => role is MaterialSemanticRole.Eyebrow or MaterialSemanticRole.Eyelash;
    public static bool SuppressesSsao(MaterialSemanticRole role) => role is MaterialSemanticRole.Face or MaterialSemanticRole.Eye or MaterialSemanticRole.Eyebrow or MaterialSemanticRole.Eyelash or MaterialSemanticRole.Translucent;
    public static bool CastsHairOnFaceShadow(MaterialSemanticRole role) => role == MaterialSemanticRole.Hair;
    public static bool ReceivesHairOnFaceShadow(MaterialSemanticRole role) => role == MaterialSemanticRole.Face;
    public static bool ReceivesDepthRim(MaterialSemanticRole role) => role is not (MaterialSemanticRole.Stage or MaterialSemanticRole.Eye or MaterialSemanticRole.Eyebrow or MaterialSemanticRole.Eyelash or MaterialSemanticRole.Translucent);

    /// <summary>Refines a resolved <see cref="MaterialSemanticRole"/> into a Direction C
    /// <see cref="MaterialSurfaceClass"/> using compound-aware EN/JP/CN token and CJK cues.
    /// Set <paramref name="hasExplicitRole"/> for authored roles to distinguish an explicit
    /// Translucent material from an alpha-only coverage hint.</summary>
    public static MaterialSurfaceClass ClassifySurfaceClass(
        SceneMaterial material,
        MaterialSemanticRole role,
        bool hasExplicitRole = false)
    {
        ArgumentNullException.ThrowIfNull(material);

        switch (role)
        {
            case MaterialSemanticRole.Stage:
                return MaterialSurfaceClass.Stage;
            case MaterialSemanticRole.Face:
                return MaterialSurfaceClass.Face;
            case MaterialSemanticRole.Eye:
            case MaterialSemanticRole.Eyebrow:
            case MaterialSemanticRole.Eyelash:
                return MaterialSurfaceClass.Eye;
            case MaterialSemanticRole.Hair:
                return MaterialSurfaceClass.Hair;
            case MaterialSemanticRole.Skin:
                return MaterialSurfaceClass.Skin;
            case MaterialSemanticRole.Metal:
                return MaterialSurfaceClass.Metal;
            case MaterialSemanticRole.Cloth:
            case MaterialSemanticRole.Body:
            case MaterialSemanticRole.Translucent:
                break;
            default:
                return MaterialSurfaceClass.Default;
        }

        string name = MaterialSemanticRules.NormalizeWidth(material.Name ?? string.Empty);
        var tokens = string.IsNullOrWhiteSpace(name) ? [] : MaterialSemanticRules.TokenizeAsciiWords(name);

        // Alpha can select the transparent pass without turning skin into leather or glass.
        if (role == MaterialSemanticRole.Translucent && !hasExplicitRole && MaterialSemanticRules.HasSkinCue(name, tokens))
            return MaterialSurfaceClass.Skin;

        // Eyewear takes precedence over the generic sheer cue 透 in 透明眼鏡.
        if (role == MaterialSemanticRole.Translucent && MaterialSemanticRules.IsEyewear(name, tokens))
        {
            // A metal frame keeps its finish when coverage comes from a material morph.
            if (!hasExplicitRole && !MaterialSemanticRules.HasTranslucentCue(name, tokens) && MaterialSemanticRules.HasMetalCue(name, tokens))
                return MaterialSurfaceClass.Metal;
            return MaterialSurfaceClass.GemGlass;
        }
        if (MaterialSemanticRules.HasAnyToken(tokens, GemGlassTokens) || MaterialSemanticRules.ContainsAnyCjk(name, GemGlassCjk))
            return MaterialSurfaceClass.GemGlass;
        if (MaterialSemanticRules.HasAnyToken(tokens, LaceSheerTokens) || MaterialSemanticRules.ContainsAnyCjk(name, LaceSheerCjk))
            return MaterialSurfaceClass.LaceSheer;
        if (MaterialSemanticRules.ContainsAnyCjk(name, ClothOrnamentExceptionsCjk))
            return MaterialSurfaceClass.Cloth;

        bool hasExplicitSilkSatin = MaterialSemanticRules.HasAnyToken(tokens, ExplicitSilkSatinTokens) || MaterialSemanticRules.ContainsAnyCjk(name, ExplicitSilkSatinCjk);
        bool hasExplicitLeather = MaterialSemanticRules.HasAnyToken(tokens, ExplicitLeatherTokens) || MaterialSemanticRules.ContainsAnyCjk(name, ExplicitLeatherCjk);
        if (hasExplicitLeather && !hasExplicitSilkSatin)
            return MaterialSurfaceClass.Leather;
        if (MaterialSemanticRules.ContainsAnyCjk(name, MetalRefinementCjk))
            return MaterialSurfaceClass.Metal;
        if (hasExplicitSilkSatin && !hasExplicitLeather)
            return MaterialSurfaceClass.SilkSatin;
        if (hasExplicitLeather)
            return MaterialSurfaceClass.Leather;

        // 靴下 (socks) must not contribute the weak 靴 (shoes) cue.
        if (MaterialSemanticRules.HasAnyToken(tokens, LeatherTokens) || MaterialSemanticRules.ContainsAnyCjk(name.Replace("靴下", " ", StringComparison.Ordinal), LeatherCjk))
            return MaterialSurfaceClass.Leather;
        if (MaterialSemanticRules.HasAnyToken(tokens, SilkSatinTokens) || MaterialSemanticRules.ContainsAnyCjk(name, SilkSatinCjk))
            return MaterialSurfaceClass.SilkSatin;

        if (role == MaterialSemanticRole.Cloth)
            return MaterialSurfaceClass.Cloth;

        if (role == MaterialSemanticRole.Translucent)
        {
            // Texture coverage and diffuse alpha morphs must keep the same underlying surface.
            bool isCloth = MaterialSemanticRules.HasClothCue(name, tokens);
            if (!hasExplicitRole && !MaterialSemanticRules.HasTranslucentCue(name, tokens))
                return isCloth ? MaterialSurfaceClass.Cloth : MaterialSurfaceClass.Default;

            if (MaterialSemanticRules.HasAnyToken(tokens, ["tear", "tears", "eyetear", "eyetears", "acrylic", "plastic"]) || MaterialSemanticRules.ContainsAnyCjk(name, ["泪", "涙", "淚"])
                || (!isCloth && float.IsFinite(material.Shininess) && material.Shininess >= 32f))
                return MaterialSurfaceClass.GemGlass;
            return MaterialSurfaceClass.LaceSheer;
        }

        return MaterialSurfaceClass.Default;
    }

    /// <summary>Infers clamped Direction C surface properties from semantic role, material name,
    /// and sanitized PMX Shininess/Specular/Sphere cues while keeping Face/Eye/Skin safe.</summary>
    public static ResolvedMaterialSurfaceProperties InferSurfaceProperties(
        SceneMaterial material,
        MaterialSemanticRole role,
        bool hasAddSphereMap = false,
        bool hasMultiplySphereMap = false,
        bool hasExplicitRole = false)
    {
        var surfaceClass = ClassifySurfaceClass(material, role, hasExplicitRole);
        var profile = GetSurfaceProfile(surfaceClass);

        float metallic = profile.Metallic;
        float roughness = profile.Roughness;
        float specularIblWeight = profile.SpecularIblWeight;
        float sheen = profile.Sheen;

        if (profile.AllowPmxCueModulation)
        {
            if (float.IsFinite(material.Shininess) && material.Shininess > 1.5f)
            {
                float pmxRough = MathF.Sqrt(2f / (material.Shininess + 2f));
                float blended = roughness + 0.45f * (pmxRough - roughness);
                roughness = Math.Clamp(blended, profile.MinRoughness, profile.MaxRoughness);
            }

            float specR = float.IsFinite(material.Specular.X) ? MathF.Max(0f, material.Specular.X) : 0f;
            float specG = float.IsFinite(material.Specular.Y) ? MathF.Max(0f, material.Specular.Y) : 0f;
            float specB = float.IsFinite(material.Specular.Z) ? MathF.Max(0f, material.Specular.Z) : 0f;
            float specLuma = 0.2126f * specR + 0.7152f * specG + 0.0722f * specB;
            float specMax = MathF.Max(specR, MathF.Max(specG, specB));
            float specMin = MathF.Min(specR, MathF.Min(specG, specB));
            float specChroma = specMax > 1e-4f ? (specMax - specMin) / specMax : 0f;

            if (surfaceClass == MaterialSurfaceClass.Metal)
            {
                float metalCue = Math.Clamp(0.75f * specLuma + 0.25f * specChroma, 0f, 1f);
                metallic = Math.Clamp(profile.Metallic + 0.06f * metalCue, 0.82f, 0.98f);
                roughness = Math.Clamp(roughness - 0.06f * Math.Clamp(specLuma, 0f, 1f), profile.MinRoughness, profile.MaxRoughness);
            }
            else if (surfaceClass == MaterialSurfaceClass.Default && hasAddSphereMap)
            {
                float satinCue = Math.Clamp(0.60f + 0.40f * Math.Clamp(specLuma, 0f, 1f), 0f, 1f);
                sheen = Math.Clamp(sheen + 0.18f * satinCue, 0f, 0.40f);
            }

            if (hasAddSphereMap)
            {
                specularIblWeight = Math.Clamp(specularIblWeight + 0.15f, 0f, profile.MaxSpecularIblWeight);
            }
            else if (hasMultiplySphereMap && surfaceClass is not (MaterialSurfaceClass.Metal or MaterialSurfaceClass.GemGlass))
            {
                specularIblWeight = Math.Clamp(specularIblWeight * 0.90f, 0f, profile.MaxSpecularIblWeight);
            }
        }

        return new ResolvedMaterialSurfaceProperties(
            surfaceClass,
            metallic,
            roughness,
            specularIblWeight,
            profile.Anisotropy,
            sheen,
            profile.ClearCoat,
            profile.Translucency,
            profile.SphereAddToIblBlend);
    }

    private static SurfaceClassProfile GetSurfaceProfile(MaterialSurfaceClass surfaceClass) => surfaceClass switch
    {
        MaterialSurfaceClass.Face or MaterialSurfaceClass.Eye =>
            new(0f, 0.94f, 0.94f, 0.94f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, false),
        MaterialSurfaceClass.Skin =>
            new(0f, 0.82f, 0.76f, 0.88f, 0.03f, 0.03f, 0f, 0.08f, 0f, 0.10f, 0f, false),
        MaterialSurfaceClass.Hair =>
            new(0f, 0.42f, 0.34f, 0.50f, 0.18f, 0.33f, 0.72f, 0.10f, 0f, 0f, 0.35f, true),
        MaterialSurfaceClass.Cloth =>
            new(0f, 0.84f, 0.74f, 0.92f, 0.08f, 0.23f, 0f, 0.35f, 0f, 0f, 0.25f, true),
        MaterialSurfaceClass.Leather =>
            new(0.04f, 0.38f, 0.26f, 0.52f, 0.40f, 0.55f, 0f, 0f, 0.24f, 0f, 0.60f, true),
        MaterialSurfaceClass.SilkSatin =>
            new(0.08f, 0.34f, 0.24f, 0.46f, 0.36f, 0.51f, 0.48f, 0.36f, 0f, 0f, 0.55f, true),
        MaterialSurfaceClass.LaceSheer =>
            new(0f, 0.52f, 0.40f, 0.64f, 0.20f, 0.35f, 0f, 0.28f, 0f, 0.55f, 0.35f, true),
        MaterialSurfaceClass.Metal =>
            new(0.92f, 0.24f, 0.14f, 0.38f, 0.88f, 1.00f, 0f, 0f, 0f, 0f, 0.72f, true),
        MaterialSurfaceClass.GemGlass =>
            new(0.06f, 0.11f, 0.06f, 0.22f, 0.90f, 1.00f, 0f, 0f, 0.50f, 0.35f, 0.75f, true),
        MaterialSurfaceClass.Stage =>
            new(0f, 0.78f, 0.50f, 0.90f, 0.08f, 0.23f, 0f, 0f, 0f, 0f, 0f, true),
        _ =>
            new(0f, 0.78f, 0.58f, 0.88f, 0.10f, 0.25f, 0f, 0.18f, 0f, 0f, 0.35f, true),
    };
}
