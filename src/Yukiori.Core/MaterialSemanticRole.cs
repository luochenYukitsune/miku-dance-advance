// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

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
    // Compound words containing "eye"/"目"/"眼" that are eyewear or fabric/mesh patterns, never anatomical eyes.
    private static readonly string[] EyewearCjk = ["眼鏡", "メガネ", "めがね", "眼镜", "护目镜", "ゴーグル", "サングラス", "墨镜"];
    private static readonly string[] EyewearTokens = ["eyeglass", "eyeglasses", "glasses", "sunglass", "sunglasses", "goggle", "goggles", "monocle", "spectacle", "spectacles", "megane"];
    private static readonly string[] EyepatchCjk = ["眼帯", "眼罩", "目隠し"];
    private static readonly string[] EyepatchTokens = ["eyepatch"];

    // Non-eye CJK compounds containing "目" or "眼".
    private static readonly string[] NonEyeCjkCompounds =
    [
        "網目", "編み目", "縫い目", "結び目", "木目", "格子目", "番目", "枚目",
        "節目", "切れ目", "境目", "折り目", "隙間", "目印", "目盛", "項目", "品目"
    ];

    // Non-mouth CJK compounds containing "口".
    private static readonly string[] NonMouthCjkCompounds =
    [
        "袖口", "襟口", "裾口", "ポケット口", "入口", "出口", "開口", "口金", "口径", "蛇口", "窓口"
    ];

    // Non-skin CJK compounds containing "腕" (wristguards/wristbands are clothing/leather gear, never bare skin).
    private static readonly string[] NonSkinCjkCompounds =
    [
        "護腕", "护腕", "腕带", "腕帶"
    ];

    // Explicit hair-accessory compounds that must never be classified as Hair.
    private static readonly string[] HairAccessoryCjk =
    [
        "髪飾り", "髪飾", "髪留め", "髪留", "髪ゴム", "ヘアピン", "ヘアクリップ", "ヘアバンド",
        "ヘアアクセ", "ヘアゴム", "ヘアリボン", "カチューシャ",
        "发饰", "发夹", "发卡", "发带", "发圈", "发绳", "发簪", "头饰",
        "髮飾", "髮夾", "髮帶", "髮圈", "髮簪"
    ];
    private static readonly string[] HairAccessoryTokens =
    [
        "hairpin", "hairclip", "hairband", "hairtie", "hairring", "hairribbon",
        "hairornament", "hairacc", "hairaccessory", "hairbow", "hairgem", "hairbead",
        "headband", "barrette", "scrunchie", "tiara", "crown"
    ];

    private static readonly string[] EyebrowTokens = ["eyebrow", "eyebrows", "brow", "brows", "mayu"];
    private static readonly string[] EyebrowCjk = ["眉毛", "眉", "まゆ", "マユ"];

    private static readonly string[] EyelashTokens = ["eyelash", "eyelashes", "lash", "lashes", "eyeline", "eyeliner", "matsuge"];
    private static readonly string[] EyelashCjk = ["まつげ", "まつ毛", "マツゲ", "睫毛", "睫", "アイライン", "眼线", "眼線"];

    private static readonly string[] EyeTokens = ["eye", "eyes", "iris", "pupil", "sclera", "cornea", "eyeball", "eyewhite", "hitomi"];
    private static readonly string[] EyeCjk = ["瞳孔", "瞳", "白目", "黒目", "黑目", "目玉", "眼球", "眼白", "白眼", "黑眼", "黒眼", "眼睛", "左目", "右目", "両目", "左眼", "右眼", "双眼"];
    private static readonly string[] EyeHighlightCjk = ["ハイライト"];

    private static readonly string[] HairTokens =
    [
        "hair", "ahoge", "ponytail", "twintail", "bangs", "bang", "fringe", "braid", "braids",
        "sidetail", "backhair", "fronthair", "sidehair", "kami"
    ];
    private static readonly string[] HairCjk =
    [
        "髪の毛", "かみのけ", "前髪", "後髪", "後ろ髪", "横髪", "頭髪", "髪型", "髪",
        "アホ毛", "あほ毛", "もみあげ", "ツインテ", "ポニテ", "ヘア",
        "头发", "頭髮", "前发", "后发", "发丝", "髮絲", "刘海", "劉海", "马尾", "馬尾", "鬓角", "長髪", "短髪", "髮"
    ];

    private static readonly string[] FaceTokens =
    [
        "face", "head", "mouth", "tongue", "teeth", "tooth", "lip", "lips",
        "cheek", "cheeks", "blush", "nose", "ear", "ears", "chin", "jaw", "biaoq", "kao"
    ];
    private static readonly string[] FaceCjk =
    [
        "顔", "顏", "颜", "かお", "カオ", "フェイス", "脸部", "臉部", "面部", "脸", "臉",
        "口内", "口中", "くち", "マウス", "唇", "舌", "歯", "齿", "齒", "牙", "嘴",
        "頬", "ほほ", "ほっぺ", "チーク", "照れ", "赤み", "腮", "鼻", "表情"
    ];

    private static readonly string[] TranslucentTokens =
    [
        "glass", "lens", "lenses", "crystal", "gem", "hairgem", "water", "ice", "veil", "sheer",
        "translucent", "transparent", "alpha", "lace", "organza", "tulle", "chiffon", "aura", "glow", "effect", "fx", "tear", "tears"
    ];
    private static readonly string[] TranslucentCjk =
    [
        "半透明", "透明", "ガラス", "レンズ", "水晶", "宝石", "薄纱", "薄紗", "纱", "紗",
        "レース", "オーガンジー", "玻璃", "镜片", "鏡片", "泪", "涙", "水"
    ];

    private static readonly string[] MetalTokens =
    [
        "metal", "metallic", "steel", "iron", "gold", "golden", "silver", "bronze", "brass",
        "chrome", "copper", "titanium", "alloy", "armor", "armour", "chain", "buckle",
        "zipper", "button", "bell", "ring", "sword", "blade", "weapon", "jewelry", "jewel",
        "frame", "pin", "clip", "clasp", "stud", "rivet", "brooch", "earring", "necklace", "bracelet",
        "hairpin", "hairclip", "hairring", "barrette", "tiara", "crown"
    ];
    private static readonly string[] MetalCjk =
    [
        "金属", "金屬", "金具", "メタル", "合金", "メッキ", "鉄", "铁", "鋼", "钢",
        "真鍮", "鎧", "铠甲", "甲冑", "盔甲", "鎖", "锁链", "チェーン", "バックル",
        "ジッパー", "ファスナー", "フレーム", "金属饰", "金属件", "纽扣", "扣子", "铃铛", "鈴",
        "ヘアピン", "ヘアクリップ", "发夹", "发卡", "发簪", "髮夾", "髮簪"
    ];

    private static readonly string[] SkinTokens = ["skin", "flesh", "hada"];
    private static readonly string[] SkinCjk = ["肌", "皮膚", "皮肤", "肉体"];
    private static readonly string[] BodyPartTokens =
    [
        "neck", "arm", "arms", "hand", "hands", "finger", "fingers",
        "leg", "legs", "thigh", "thighs", "foot", "feet", "shoulder", "chest", "torso", "belly", "waist"
    ];
    private static readonly string[] BodyPartCjk = ["首", "腕", "太もも", "躯干"];

    private static readonly string[] ClothTokens =
    [
        "cloth", "clothes", "clothing", "fabric", "dress", "skirt", "shirt", "blouse",
        "coat", "jacket", "hoodie", "sweater", "vest", "pants", "trousers", "shorts", "jeans",
        "sock", "socks", "stocking", "stockings", "tights", "fishnet", "ribbon", "bow", "tie",
        "necktie", "scarf", "cape", "cloak", "glove", "gloves", "sleeve", "sleeves", "collar",
        "hat", "cap", "beret", "shoe", "shoes", "boot", "boots", "heel", "heels", "uniform",
        "sailor", "kimono", "frill", "belt", "strap", "leather", "fur", "band", "ornament", "acc", "accessory",
        "hairband", "hairtie", "hairribbon", "hairbow", "headband", "scrunchie"
    ];
    private static readonly string[] ClothCjk =
    [
        "衣服", "服装", "服裝", "衣装", "服", "布料", "布", "生地", "ドレス", "スカート",
        "シャツ", "ブラウス", "コート", "ジャケット", "パンツ", "靴下", "ソックス", "タイツ",
        "ストッキング", "ニーソ", "リボン", "ネクタイ", "マフラー", "マント", "手袋", "袖",
        "襟", "帽子", "靴", "ブーツ", "制服", "着物", "フリル", "ベルト", "革",
        "裙子", "裙", "衬衫", "外套", "裤子", "裤", "袜子", "袜", "丝袜", "絲襪",
        "丝带", "絲帶", "领带", "围巾", "披风", "手套", "帽", "鞋", "皮带", "皮革", "網目", "編み目", "縫い目",
        "ヘアバンド", "ヘアリボン", "ヘアゴム", "カチューシャ", "发带", "发圈", "发绳", "髮帶", "髮圈",
        "護腕", "护腕", "腕带", "腕帶"
    ];

    private static readonly string[] StageTokens =
    [
        "stage", "floor", "ground", "wall", "walls", "ceiling", "roof", "building", "room",
        "sky", "skydome", "terrain", "grass", "tree", "trees", "road", "street", "bridge",
        "pillar", "column", "stair", "stairs", "table", "chair", "bed", "sofa", "window",
        "door", "curtain", "lamp", "prop", "background", "bg", "env", "environment", "scene"
    ];
    private static readonly string[] StageCjk =
    [
        "ステージ", "床", "地面", "壁", "天井", "建物", "部屋", "スカイドーム",
        "舞台", "地板", "墙壁", "墙", "天花板", "建筑", "房间", "场景", "背景", "天空"
    ];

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
        return Guess(material.Name, isStageOrEnvironment: isStage, diffuseAlpha: material.Diffuse.W, isTransparent: isTransparent);
    }

    /// <summary>Guesses a neutral semantic material role from a JP/CN/EN material name and optional context hints.</summary>
    public static MaterialSemanticRole Guess(
        string? materialName,
        bool isStageOrEnvironment = false,
        float diffuseAlpha = 1f,
        bool isTransparent = false)
    {
        if (isStageOrEnvironment)
            return MaterialSemanticRole.Stage;

        bool alphaTranslucent = isTransparent || (float.IsFinite(diffuseAlpha) && diffuseAlpha < 0.98f);
        if (string.IsNullOrWhiteSpace(materialName))
            return alphaTranslucent ? MaterialSemanticRole.Translucent : MaterialSemanticRole.Body;

        var tokens = TokenizeAsciiWords(materialName);
        string scrubbed = StripExcludedCompounds(materialName);

        // 1. Eyewear & eyepatches before Eye so "eyeglass", "eye_glass", "眼鏡", "eyepatch" never map to Eye.
        if (IsEyewear(materialName, tokens))
        {
            if (alphaTranslucent || HasTranslucentCue(materialName, tokens))
                return MaterialSemanticRole.Translucent;
            if (HasMetalCue(materialName, tokens))
                return MaterialSemanticRole.Metal;
            return MaterialSemanticRole.Body;
        }
        if (HasAnyToken(tokens, EyepatchTokens) || ContainsAnyCjk(materialName, EyepatchCjk)
            || (HasAnyToken(tokens, ["eye"]) && HasAnyToken(tokens, ["patch"])))
        {
            return MaterialSemanticRole.Cloth;
        }

        // 2. Hair accessories before Hair so "hair_metal", "hair_ribbon", "hairpin", "髪飾り" never map to Hair.
        if (IsHairAccessory(materialName, tokens))
        {
            if (HasMetalCue(materialName, tokens))
                return MaterialSemanticRole.Metal;
            if (alphaTranslucent || HasTranslucentCue(materialName, tokens))
                return MaterialSemanticRole.Translucent;
            if (HasClothCue(materialName, tokens))
                return MaterialSemanticRole.Cloth;
            return MaterialSemanticRole.Body;
        }

        // 3. Eyebrow before Eye/Face so "eyebrow" maps to Eyebrow.
        if (HasAnyToken(tokens, EyebrowTokens) || ContainsAnyCjk(materialName, EyebrowCjk))
            return MaterialSemanticRole.Eyebrow;

        // 4. Eyelash before Eye so "eyelash" / "まつげ" maps to Eyelash.
        if (HasAnyToken(tokens, EyelashTokens) || ContainsAnyCjk(materialName, EyelashCjk))
            return MaterialSemanticRole.Eyelash;

        // 5. Hair before generic highlight check so "hair_highlight" / "髪ハイライト" stays Hair.
        bool hasHair = HasAnyToken(tokens, HairTokens) || ContainsAnyCjk(materialName, HairCjk);

        // 6. Eye (token-bounded ASCII + compound-scrubbed CJK).
        if (!hasHair && IsEye(materialName, scrubbed, tokens))
            return MaterialSemanticRole.Eye;

        // 7. Hair.
        if (hasHair)
            return MaterialSemanticRole.Hair;

        // 8. Face (checked before Skin so "face_skin" -> Face; "surface" has token "surface" != "face").
        if (IsFace(scrubbed, tokens))
            return MaterialSemanticRole.Face;

        // 9. Explicit translucent keywords.
        if (HasTranslucentCue(materialName, tokens))
            return MaterialSemanticRole.Translucent;

        // 10. Metal.
        if (HasMetalCue(materialName, tokens))
            return MaterialSemanticRole.Metal;

        // 11. Skin (use scrubbed text so wristguards/wristbands like "護腕"/"腕带" do not false-positive on "腕").
        if (HasSkinCue(scrubbed, tokens) || HasAnyToken(tokens, BodyPartTokens) || ContainsAnyCjk(scrubbed, BodyPartCjk))
            return MaterialSemanticRole.Skin;

        // 12. Cloth (including "網目" / "縫い目" / "袖口").
        if (HasClothCue(materialName, tokens))
            return MaterialSemanticRole.Cloth;

        // 13. Stage / environment prop keywords.
        if (HasAnyToken(tokens, StageTokens) || ContainsAnyCjk(materialName, StageCjk))
            return MaterialSemanticRole.Stage;

        // 14. Alpha-driven translucent fallback.
        if (alphaTranslucent)
            return MaterialSemanticRole.Translucent;

        return MaterialSemanticRole.Body;
    }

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

        string name = material.Name ?? string.Empty;
        var tokens = string.IsNullOrWhiteSpace(name) ? [] : TokenizeAsciiWords(name);

        // Alpha can select the transparent pass without turning skin into leather or glass.
        if (role == MaterialSemanticRole.Translucent && !hasExplicitRole && HasSkinCue(name, tokens))
            return MaterialSurfaceClass.Skin;

        // Eyewear takes precedence over the generic sheer cue 透 in 透明眼鏡.
        if (role == MaterialSemanticRole.Translucent && IsEyewear(name, tokens))
        {
            // A metal frame keeps its finish when coverage comes from a material morph.
            if (!hasExplicitRole && !HasTranslucentCue(name, tokens) && HasMetalCue(name, tokens))
                return MaterialSurfaceClass.Metal;
            return MaterialSurfaceClass.GemGlass;
        }
        if (HasAnyToken(tokens, GemGlassTokens) || ContainsAnyCjk(name, GemGlassCjk))
            return MaterialSurfaceClass.GemGlass;
        if (HasAnyToken(tokens, LaceSheerTokens) || ContainsAnyCjk(name, LaceSheerCjk))
            return MaterialSurfaceClass.LaceSheer;
        if (ContainsAnyCjk(name, ClothOrnamentExceptionsCjk))
            return MaterialSurfaceClass.Cloth;

        bool hasExplicitSilkSatin = HasAnyToken(tokens, ExplicitSilkSatinTokens) || ContainsAnyCjk(name, ExplicitSilkSatinCjk);
        bool hasExplicitLeather = HasAnyToken(tokens, ExplicitLeatherTokens) || ContainsAnyCjk(name, ExplicitLeatherCjk);
        if (hasExplicitLeather && !hasExplicitSilkSatin)
            return MaterialSurfaceClass.Leather;
        if (ContainsAnyCjk(name, MetalRefinementCjk))
            return MaterialSurfaceClass.Metal;
        if (hasExplicitSilkSatin && !hasExplicitLeather)
            return MaterialSurfaceClass.SilkSatin;
        if (hasExplicitLeather)
            return MaterialSurfaceClass.Leather;

        // 靴下 (socks) must not contribute the weak 靴 (shoes) cue.
        if (HasAnyToken(tokens, LeatherTokens) || ContainsAnyCjk(name.Replace("靴下", " ", StringComparison.Ordinal), LeatherCjk))
            return MaterialSurfaceClass.Leather;
        if (HasAnyToken(tokens, SilkSatinTokens) || ContainsAnyCjk(name, SilkSatinCjk))
            return MaterialSurfaceClass.SilkSatin;

        if (role == MaterialSemanticRole.Cloth)
            return MaterialSurfaceClass.Cloth;

        if (role == MaterialSemanticRole.Translucent)
        {
            // Texture coverage and diffuse alpha morphs must keep the same underlying surface.
            bool isCloth = HasClothCue(name, tokens);
            if (!hasExplicitRole && !HasTranslucentCue(name, tokens))
                return isCloth ? MaterialSurfaceClass.Cloth : MaterialSurfaceClass.Default;

            if (HasAnyToken(tokens, ["tear", "tears", "acrylic", "plastic"]) || ContainsAnyCjk(name, ["泪", "涙"])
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

    private static bool HasSkinCue(string name, List<string> tokens) =>
        HasAnyToken(tokens, SkinTokens) || ContainsAnyCjk(name, SkinCjk);

    private static bool HasMetalCue(string raw, List<string> tokens) =>
        HasAnyToken(tokens, MetalTokens) || ContainsAnyCjk(raw, MetalCjk);

    private static bool HasTranslucentCue(string raw, List<string> tokens) =>
        HasAnyToken(tokens, TranslucentTokens) || ContainsAnyCjk(raw, TranslucentCjk);

    private static bool HasClothCue(string raw, List<string> tokens) =>
        HasAnyToken(tokens, ClothTokens) || ContainsAnyCjk(raw, ClothCjk);

    private static bool IsEyewear(string raw, List<string> tokens)
    {
        if (HasAnyToken(tokens, EyewearTokens) || ContainsAnyCjk(raw, EyewearCjk))
            return true;
        // Compound tokens like "eye_glass", "eye_frame", "eye_lens".
        return HasAnyToken(tokens, ["eye", "eyes"]) && HasAnyToken(tokens, ["glass", "glasses", "lens", "lenses", "frame"]);
    }

    private static bool IsHairAccessory(string raw, List<string> tokens)
    {
        if (HasAnyToken(tokens, HairAccessoryTokens) || ContainsAnyCjk(raw, HairAccessoryCjk))
            return true;
        bool hasHairToken = HasAnyToken(tokens, HairTokens) || ContainsAnyCjk(raw, HairCjk);
        if (!hasHairToken)
            return false;
        // Hair combined with metal/cloth/accessory/gem tokens (e.g., "hair_metal", "HairRibbon", "hair_ornament", "髪リボン").
        return HasAnyToken(tokens, MetalTokens)
            || ContainsAnyCjk(raw, MetalCjk)
            || HasAnyToken(tokens, ["ribbon", "bow", "band", "tie", "ornament", "acc", "accessory", "flower", "bead", "gem", "crystal", "lace", "hat", "cap"])
            || ContainsAnyCjk(raw, ["リボン", "飾", "饰", "花", "宝石", "丝带", "絲帶"]);
    }

    private static bool IsEye(string raw, string scrubbed, List<string> tokens)
    {
        if (HasAnyToken(tokens, EyeTokens) || ContainsAnyCjk(scrubbed, EyeCjk))
            return true;
        if (ContainsAnyCjk(raw, EyeHighlightCjk))
            return true;
        // Standalone single-character CJK "目" / "眼" after stripping non-eye compounds ("網目", "眼鏡", etc.).
        return scrubbed.Contains('目') || scrubbed.Contains('眼');
    }

    private static bool IsFace(string scrubbed, List<string> tokens)
    {
        if (HasAnyToken(tokens, FaceTokens) || ContainsAnyCjk(scrubbed, FaceCjk))
            return true;
        return scrubbed.Contains('口');
    }

    private static string StripExcludedCompounds(string text)
    {
        string result = text;
        foreach (string compound in NonEyeCjkCompounds)
            if (result.Contains(compound, StringComparison.Ordinal))
                result = result.Replace(compound, " ", StringComparison.Ordinal);
        foreach (string compound in NonMouthCjkCompounds)
            if (result.Contains(compound, StringComparison.Ordinal))
                result = result.Replace(compound, " ", StringComparison.Ordinal);
        foreach (string compound in NonSkinCjkCompounds)
            if (result.Contains(compound, StringComparison.Ordinal))
                result = result.Replace(compound, " ", StringComparison.Ordinal);
        return result;
    }

    private static List<string> TokenizeAsciiWords(string text)
    {
        var tokens = new List<string>();
        int start = -1;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            bool isAsciiLetter = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');
            if (!isAsciiLetter)
            {
                if (start >= 0)
                {
                    tokens.Add(text.Substring(start, i - start).ToLowerInvariant());
                    start = -1;
                }
                continue;
            }

            if (start < 0)
            {
                start = i;
            }
            else if (c >= 'A' && c <= 'Z')
            {
                char prev = text[i - 1];
                bool prevLower = prev >= 'a' && prev <= 'z';
                bool nextLower = i + 1 < text.Length && text[i + 1] >= 'a' && text[i + 1] <= 'z';
                if (prevLower || (prev >= 'A' && prev <= 'Z' && nextLower))
                {
                    tokens.Add(text.Substring(start, i - start).ToLowerInvariant());
                    start = i;
                }
            }
        }
        if (start >= 0)
            tokens.Add(text.Substring(start).ToLowerInvariant());
        return tokens;
    }

    private static bool HasAnyToken(List<string> tokens, string[] candidates)
    {
        for (int i = 0; i < tokens.Count; i++)
        {
            string token = tokens[i];
            for (int j = 0; j < candidates.Length; j++)
            {
                if (string.Equals(token, candidates[j], StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    private static bool ContainsAnyCjk(string text, string[] keywords)
    {
        for (int i = 0; i < keywords.Length; i++)
        {
            if (text.Contains(keywords[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
