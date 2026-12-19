// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Internal;

/// <summary>
/// Single source of truth for trilingual (EN/JP/CN) token- and compound-aware material semantic role
/// classification rules, compiled into both <c>Yukiori.Core</c> and <c>Yukiori.Plugins.Contracts</c>
/// without introducing cross-assembly references.
/// Returned byte values match <c>MaterialSemanticRole</c> and <c>StyleV2SemanticRole</c> (0..10) 1:1.
/// </summary>
internal static class MaterialSemanticRules
{
    internal const byte RoleBody = 0;
    internal const byte RoleFace = 1;
    internal const byte RoleEye = 2;
    internal const byte RoleEyebrow = 3;
    internal const byte RoleEyelash = 4;
    internal const byte RoleHair = 5;
    internal const byte RoleSkin = 6;
    internal const byte RoleCloth = 7;
    internal const byte RoleMetal = 8;
    internal const byte RoleStage = 9;
    internal const byte RoleTranslucent = 10;

    // Compound words containing "eye"/"目"/"眼" that are eyewear or fabric/mesh patterns, never anatomical eyes.
    private static readonly string[] EyewearCjk =
    [
        "眼鏡", "メガネ", "めがね", "眼镜", "护目镜", "護目鏡", "ゴーグル", "サングラス",
        "墨镜", "墨鏡", "太阳镜", "太陽鏡", "老花镜", "平光镜", "风镜", "单片眼镜", "單片眼鏡",
        "镜框", "鏡框", "镜架", "鏡架", "鼻托", "鼻パッド"
    ];
    private static readonly string[] EyewearTokens =
    [
        "eyeglass", "eyeglasses", "glasses", "sunglass", "sunglasses",
        "goggle", "goggles", "monocle", "spectacle", "spectacles", "megane", "eyewear"
    ];
    private static readonly string[] EyepatchCjk = ["眼帯", "眼帶", "眼罩", "目隠し", "アイパッチ", "アイマスク"];
    private static readonly string[] EyepatchTokens = ["eyepatch", "eyemask", "blindfold"];

    // Non-eye CJK compounds containing "目" or "眼".
    private static readonly string[] NonEyeCjkCompounds =
    [
        "網目", "网目", "編み目", "縫い目", "結び目", "木目", "格子目",
        "継ぎ目", "合わせ目", "割れ目", "織り目", "鳩目",
        "番目", "枚目", "つ目", "個目", "本目", "段目", "行目", "列目", "層目", "回目", "日目", "年目", "月目", "週目", "冊目", "点目",
        "節目", "切れ目", "境目", "折り目", "目印", "目盛", "項目", "项目", "品目", "条目", "條目",
        "目录", "目錄", "目録", "目标", "目標", "目的", "目前", "目安", "科目", "題目", "题目", "細目", "细目",
        "目地", "目板", "目詰", "蛇の目",
        "网眼", "網眼", "扣眼", "纽眼", "鈕眼", "针眼", "針眼", "孔眼", "鞋眼", "气眼", "氣眼", "锁眼", "鎖眼",
        "猫眼石", "貓眼石", "鸡眼", "雞眼", "龙眼", "龍眼", "眼扣",
        "眼泪", "眼淚", "双眼皮", "雙眼皮", "眼皮", "眼睑", "眼瞼"
    ];

    // Non-mouth CJK compounds containing "口".
    private static readonly string[] NonMouthCjkCompounds =
    [
        "袖口", "领口", "領口", "襟口", "衿口", "裾口", "ポケット口", "口袋",
        "衣口", "裤口", "褲口", "袜口", "襪口", "鞋口", "靴口", "袋口", "胸口", "扣口", "拉链口", "拉鍊口",
        "出入口", "入口", "出口", "開口", "开口", "口金", "口径", "口徑", "蛇口", "窓口", "窗口", "门口", "門口", "路口",
        "接口", "端口", "切口", "缺口", "裂口", "瓶口", "杯口", "碗口", "壶口", "罐口", "洞口",
        "枪口", "槍口", "炮口", "砲口", "刀口", "剑口", "刃口", "虎口", "伤口", "傷口",
        "口罩", "口哨", "口琴", "間口", "裏口", "非常口", "通気口", "排気口", "吸気口", "排水口", "給水口",
        "注ぎ口", "飲み口", "切り口", "口布", "口紐", "手口", "足口", "腰口", "首口"
    ];

    // Non-face CJK compounds containing "颜"/"顔"/"歯"/"齿"/"牙"/"舌"/"マウス".
    private static readonly string[] NonFaceCjkCompounds =
    [
        "颜色", "顏色", "颜料", "顏料", "顔料",
        "歯車", "齿轮", "齒輪", "锯齿", "鋸歯", "齿纹", "齒紋", "拉链牙", "拉链齿", "拉鍊齒", "拉链齒", "拉鍊齿",
        "鞋舌", "靴舌",
        "象牙", "月牙", "蓝牙", "藍牙", "牙刷", "牙签", "牙籤",
        "マウスパッド"
    ];

    // Non-hair CJK compounds containing "ヘア".
    private static readonly string[] NonHairCjkCompounds = ["モヘア", "内发光", "外发光"];

    // Non-skin CJK compounds containing "腕", "首", or "肌" (wristguards/jewelry/underwear/color-names are never bare skin).
    private static readonly string[] NonSkinCjkCompounds =
    [
        "護腕", "护腕", "腕带", "腕帶", "腕輪", "腕章", "腕時計",
        "首饰", "首飾", "首飾り", "首輪", "首領",
        "肌着", "肌著", "肌色"
    ];

    // Non-water CJK compounds containing "水" (sailor uniforms, swimsuits, light-blue color, concrete, drains, containers).
    private static readonly string[] NonWaterCjkCompounds =
    [
        "水手服", "水手", "水着", "水著", "水色", "水泥",
        "排水口", "給水口", "排水", "給水", "给水",
        "防水", "耐水", "撥水", "拨水", "水玉", "水洗", "水彩", "水墨",
        "水壶", "水壺", "水筒", "水瓶", "水杯", "水桶", "水管", "水槽", "水道",
        "水龙头", "水龍頭", "水栓", "水車", "水车", "水銀", "水银", "香水瓶"
    ];

    // Masks, headwear/ear gear, and non-anatomical facial wearables that must never map to Face or Eye.
    private static readonly string[] FaceMaskTokens = ["mask", "masks", "facemask", "mouthmask", "respirator", "visor"];
    private static readonly string[] FaceMaskCjk =
    [
        "面具", "仮面", "お面", "面罩", "脸罩", "臉罩", "口罩", "マスク",
        "フェイスマスク", "フェイスガード", "フェイスシールド"
    ];
    private static readonly string[] HeadEarGearTokens =
    [
        "headphone", "headphones", "headset", "earphone", "earphones", "earbud", "earbuds",
        "earmuff", "earmuffs", "earring", "earrings", "earcuff", "helmet", "headboard"
    ];
    private static readonly string[] HeadEarGearCjk =
    [
        "耳机", "耳機", "耳罩", "耳环", "耳環", "耳钉", "耳釘", "耳夹", "耳夾", "耳饰", "耳飾",
        "イヤリング", "ピアス", "ヘッドホン", "ヘッドフォン", "ヘッドセット", "イヤホン", "イヤーマフ",
        "ヘルメット", "头盔", "頭盔"
    ];
    private static readonly string[] FaceWearableModifierTokens =
    [
        "mask", "masks", "shield", "guard", "visor", "veil", "plate", "armor", "armour",
        "ring", "pad", "bridge", "strap", "piercing", "cover", "cloth"
    ];
    private static readonly string[] HeadGearModifierTokens =
    [
        "band", "dress", "gear", "piece", "phone", "phones", "set", "scarf", "veil",
        "crown", "tiara", "ornament", "acc", "accessory", "ribbon", "bow", "flower",
        "cloth", "hat", "cap", "helmet", "armor", "armour", "board", "rest", "light", "lamp",
        "cover", "wear", "wrap"
    ];
    private static readonly string[] EarGearModifierTokens =
    [
        "ring", "rings", "cuff", "clip", "stud", "piercing", "acc", "accessory", "ornament",
        "phone", "phones", "bud", "buds", "muff", "muffs", "piece", "cover", "guard",
        "warmer", "jewelry", "jewel", "gem", "pearl", "chain"
    ];

    // Strong furniture keywords that override anatomical tokens in compounds such as ArmChair, ChairLeg, TableLeg, BedHead.
    private static readonly string[] FurnitureTokens =
    [
        "chair", "armchair", "wheelchair", "highchair", "sofa", "couch", "table", "desk",
        "bed", "stool", "bench", "cabinet", "shelf", "bookshelf", "bookcase", "wardrobe",
        "furniture", "recliner", "ottoman", "headboard"
    ];
    private static readonly string[] FurnitureCjk =
    [
        "沙发", "沙發", "椅子", "座椅", "扶手椅", "靠背椅", "凳子", "长凳", "長凳",
        "桌子", "书桌", "書桌", "餐桌", "茶几", "柜子", "櫃子", "衣柜", "衣櫃", "书柜", "書櫃", "书架", "書架",
        "家具", "チェア", "チェアー", "ソファ", "ソファー", "テーブル", "デスク", "ベッド", "本棚"
    ];

    // Explicit hair-accessory compounds that must never be classified as Hair.
    private static readonly string[] HairAccessoryCjk =
    [
        "髪飾り", "髪飾", "髪留め", "髪留", "髪ゴム", "髪ピン", "髪バンド", "髪リボン", "髪紐", "髪ひも", "髪シュシュ",
        "ヘアピン", "ヘアクリップ", "ヘアバンド", "ヘアアクセ", "ヘアゴム", "ヘアリボン", "ヘア飾り", "ヘアコーム",
        "ヘアシュシュ", "ヘアネット", "ヘアリング", "ヘアチェーン", "ヘアフラワー", "ヘアオーナメント",
        "カチューシャ", "シュシュ", "バレッタ", "かんざし", "簪",
        "发饰", "发夹", "发卡", "发带", "发箍", "发圈", "发绳", "发簪", "发冠", "发钗", "发梳", "发扣", "发环", "发结", "发网", "发链", "发花", "发珠",
        "头饰", "头花", "头冠", "头带", "头巾", "头纱",
        "髮飾", "髮夾", "髮卡", "髮帶", "髮箍", "髮圈", "髮繩", "髮簪", "髮冠", "髮釵", "髮梳", "髮扣", "髮環", "髮結", "髮網", "髮鏈", "髮花", "髮珠",
        "頭飾", "頭花", "頭冠", "頭帶", "頭巾", "頭紗"
    ];
    private static readonly string[] HairAccessoryTokens =
    [
        "hairpin", "hairclip", "hairband", "hairtie", "hairring", "hairribbon",
        "hairornament", "hairacc", "hairaccessory", "hairbow", "hairgem", "hairbead",
        "haircomb", "hairhoop", "hairclasp", "hairnet", "haircharm", "hairflower",
        "hairdecor", "hairdeco", "hairtassel", "hairstick", "kanzashi",
        "headband", "headdress", "headgear", "headpiece", "headscarf", "headwear",
        "barrette", "scrunchie", "tiara", "crown", "diadem"
    ];
    private static readonly string[] HairAccessoryModifierTokens =
    [
        "ribbon", "bow", "band", "tie", "ornament", "acc", "accessory", "flower", "bead", "gem",
        "crystal", "lace", "hat", "cap", "comb", "hoop", "charm", "tassel", "decor", "deco",
        "net", "veil", "elastic", "loop", "pearl", "clip", "pin", "clasp", "ring", "chain", "bell", "stick"
    ];
    // Hardware/metal tokens for hair accessories (deliberately excludes hair-color adjectives gold/golden/silver/bronze/copper).
    private static readonly string[] HairAccessoryMetalTokens =
    [
        "metal", "metallic", "steel", "iron", "brass", "chrome", "titanium", "alloy",
        "armor", "armour", "chain", "chains", "buckle", "buckles", "zipper", "zippers",
        "button", "buttons", "bell", "ring", "rings", "sword", "blade", "weapon",
        "jewelry", "jewel", "frame", "pin", "pins", "clip", "clips", "clasp", "clasps",
        "stud", "studs", "rivet", "rivets", "brooch", "brooches", "earring", "earrings",
        "earcuff", "necklace", "necklaces", "bracelet", "bracelets", "helmet",
        "hairpin", "hairclip", "hairring", "hairclasp", "barrette", "tiara", "crown", "diadem"
    ];
    private static readonly string[] HairAccessoryModifierCjk =
    [
        "リボン", "ピン", "クリップ", "バンド", "飾", "饰", "宝石", "丝带", "絲帶",
        "蝴蝶结", "蝴蝶結", "头纱", "頭紗", "发纱", "髮紗", "铃铛", "鈴", "珍珠", "蕾丝", "蕾絲", "レース"
    ];

    private static readonly string[] EyebrowTokens = ["eyebrow", "eyebrows", "brow", "brows", "mayu"];
    private static readonly string[] EyebrowCjk = ["眉毛", "眉", "まゆ", "マユ"];

    private static readonly string[] EyelashTokens = ["eyelash", "eyelashes", "lash", "lashes", "eyeline", "eyeliner", "matsuge"];
    private static readonly string[] EyelashCjk = ["まつげ", "まつ毛", "マツゲ", "睫毛", "睫", "アイライン", "眼线", "眼線"];

    private static readonly string[] EyePartTokens = ["iris", "pupil", "sclera", "cornea", "eyeball", "eyewhite", "eyewhites", "whiteeye", "whiteeyes", "hitomi"];
    private static readonly string[] EyeCjk =
    [
        "瞳孔", "瞳", "虹彩", "瞳仁", "白目", "黒目", "黑目", "目玉", "眼球", "眼白", "白眼", "黑眼", "黒眼",
        "眼睛", "左目", "右目", "両目", "左眼", "右眼", "双眼",
        "眼高光", "瞳高光", "眼睛高光", "アイハイライト", "目ハイライト", "瞳ハイライト"
    ];
    private static readonly string[] EyeHighlightCjk = ["ハイライト"];

    private static readonly string[] HairTokens =
    [
        "hair", "ahoge", "ponytail", "ponytails", "twintail", "twintails", "bangs", "bang", "fringe", "braid", "braids",
        "sidetail", "sidetails", "longhair", "shorthair", "backhair", "fronthair", "sidehair", "kami"
    ];
    private static readonly string[] HairCjk =
    [
        "髪の毛", "かみのけ", "前髪", "後髪", "後ろ髪", "横髪", "頭髪", "髪型", "髪",
        "アホ毛", "あほ毛", "もみあげ", "ツインテール", "ツインテ", "ポニーテール", "ポニテ",
        "サイドテール", "おさげ", "三つ編み", "襟足", "ヘア",
        "头发", "頭髮", "前发", "前發", "后发", "后發", "後发", "後發", "侧发", "側发", "側髮",
        "发丝", "髮絲", "发梢", "髮梢", "发尾", "髮尾", "刘海", "劉海", "马尾", "馬尾",
        "呆毛", "辫子", "辮子", "辫", "辮", "编发", "編髮", "鬓角", "鬢角", "鬓发", "鬢髮",
        "长发", "長发", "長髮", "短发", "短髮", "碎发", "碎髮", "卷发", "捲髮", "直发", "直髮",
        "金发", "银发", "白发", "黑发", "红发", "蓝发", "粉发", "紫发", "绿发", "棕发", "褐发", "灰发", "青发", "橙发", "黄发",
        "盘发", "假发", "假髮", "发束", "发缕", "主发", "内发", "外发", "里发", "髮"
    ];

    private static readonly string[] CoreFaceTokens =
    [
        "face", "mouth", "lip", "lips", "cheek", "cheeks", "blush", "nose", "ear", "ears", "chin", "jaw", "biaoq", "kao"
    ];
    private static readonly string[] NonAnatomicalHeadPrefixTokens =
    [
        "spear", "arrow", "axe", "hammer", "bolt", "screw", "nail", "pin", "mace", "lance",
        "halberd", "staff", "wand", "club", "rake", "brush", "mop", "shower", "faucet", "tap", "sprinkler"
    ];
    private static readonly string[] NonAnatomicalTeethPrefixTokens =
    [
        "gear", "gears", "cog", "saw", "comb", "rake"
    ];
    private static readonly string[] EyeSocketCjk = ["眼窝", "眼窩", "眼眶"];
    private static readonly string[] EyelidCjk = ["眼皮", "眼睑", "眼瞼", "まぶた", "瞼"];
    private static readonly string[] FaceCjk =
    [
        "顔", "顏", "颜", "かお", "カオ", "フェイス", "脸部", "臉部", "面部", "脸", "臉",
        "口内", "口中", "口腔", "口元", "口角", "口唇", "口红", "口紅", "くち", "マウス",
        "唇", "舌", "歯", "齿", "齒", "牙", "嘴",
        "頬", "ほほ", "ほっぺ", "チーク", "照れ", "赤み", "腮", "鼻"
    ];

    private static readonly string[] TranslucentTokens =
    [
        "glass", "lens", "lenses", "crystal", "gem", "hairgem", "water", "ice", "veil", "sheer",
        "translucent", "transparent", "alpha", "lace", "organza", "tulle", "chiffon", "aura", "glow", "effect", "fx",
        "tear", "tears", "eyetear", "eyetears"
    ];
    private static readonly string[] TranslucentCjk =
    [
        "半透明", "透明", "ガラス", "レンズ", "水晶", "宝石", "薄纱", "薄紗", "纱", "紗",
        "蕾丝", "蕾絲", "レース", "オーガンジー", "玻璃", "镜片", "鏡片", "泪", "涙", "淚",
        "水面", "水波", "水滴", "水珠", "水花", "水流", "水しぶき", "水たまり", "水溜り"
    ];

    private static readonly string[] MetalTokens =
    [
        "metal", "metallic", "steel", "iron", "gold", "golden", "silver", "bronze", "brass",
        "chrome", "copper", "titanium", "alloy", "armor", "armour", "chain", "chains", "buckle", "buckles",
        "zipper", "zippers", "button", "buttons", "bell", "ring", "rings", "sword", "blade", "weapon",
        "spear", "lance", "axe", "halberd", "hammer", "gear", "gears", "cog",
        "jewelry", "jewel", "frame", "pin", "pins", "clip", "clips", "clasp", "clasps", "stud", "studs",
        "rivet", "rivets", "brooch", "brooches", "earring", "earrings", "earcuff", "necklace", "necklaces",
        "bracelet", "bracelets", "helmet", "hairpin", "hairclip", "hairring", "hairclasp",
        "barrette", "tiara", "crown", "diadem"
    ];
    private static readonly string[] MetalCjk =
    [
        "金属", "金屬", "金具", "メタル", "合金", "メッキ", "鉄", "铁", "鋼", "钢",
        "真鍮", "鎧", "铠甲", "甲冑", "盔甲", "鎖", "锁链", "チェーン", "バックル",
        "ジッパー", "ファスナー", "拉链", "拉鍊", "フレーム", "镜框", "鏡框", "镜架", "鏡架",
        "金属饰", "金属件", "纽扣", "鈕扣", "扣子", "ボタン", "铃铛", "鈴",
        "ヘアピン", "ヘアクリップ", "髪ピン", "かんざし", "簪",
        "发夹", "发卡", "发簪", "发钗", "发冠", "头冠",
        "髮夾", "髮卡", "髮簪", "髮釵", "髮冠", "頭冠",
        "耳环", "耳環", "耳钉", "耳釘", "イヤリング", "ピアス",
        "戒指", "指輪", "项链", "項鏈", "項鍊", "首饰", "首飾", "首飾り", "首輪", "腕輪", "腕時計", "手表", "手錶", "头盔", "頭盔", "ヘルメット",
        "齿轮", "歯車", "齒輪"
    ];

    private static readonly string[] SkinTokens = ["skin", "flesh", "hada"];
    private static readonly string[] SkinCjk = ["素肌", "肌", "皮膚", "皮肤", "肌肤", "肌膚", "肉体"];
    private static readonly string[] BodyPartTokens =
    [
        "neck", "arm", "arms", "hand", "hands", "finger", "fingers",
        "leg", "legs", "thigh", "thighs", "foot", "feet", "shoulder", "chest", "torso", "belly", "waist"
    ];
    private static readonly string[] BodyPartCjk = ["首", "腕", "太もも", "躯干"];

    private static readonly string[] ClothTokens =
    [
        "cloth", "clothes", "clothing", "fabric", "dress", "skirt", "shirt", "blouse",
        "coat", "jacket", "hoodie", "hood", "sweater", "cardigan", "vest", "apron",
        "pants", "trouser", "trousers", "shorts", "jeans", "legging", "leggings",
        "sock", "socks", "stocking", "stockings", "tights", "fishnet", "ribbon", "bow", "tie",
        "necktie", "scarf", "shawl", "cape", "cloak", "poncho", "robe", "tunic",
        "glove", "gloves", "mitten", "mittens", "sleeve", "sleeves", "cuff", "cuffs", "collar",
        "pocket", "pockets", "hat", "cap", "beret", "shoe", "shoes", "boot", "boots", "heel", "heels",
        "sneaker", "sneakers", "sandal", "sandals", "slipper", "slippers", "loafer", "loafers",
        "uniform", "sailor", "kimono", "frill", "belt", "strap", "leather", "fur", "band", "armband", "wristband",
        "ornament", "acc", "accessory", "bag", "handbag", "backpack", "pouch", "satchel", "purse", "wallet",
        "bikini", "swimsuit", "panties", "underwear", "bra", "lingerie", "corset", "bodysuit",
        "hairband", "hairtie", "hairribbon", "hairbow", "headband", "headdress", "headscarf", "scrunchie"
    ];
    private static readonly string[] ClothCjk =
    [
        "衣服", "服装", "服裝", "衣装", "服", "布料", "布", "生地", "モヘア",
        "ドレス", "スカート", "シャツ", "ブラウス", "コート", "ジャケット", "パンツ",
        "靴下", "ソックス", "タイツ", "ストッキング", "ニーソ", "リボン", "ネクタイ", "マフラー", "マント",
        "手袋", "袖口", "袖", "襟口", "衿口", "裾口", "襟", "ポケット口", "ポケット", "帽子", "靴", "ブーツ",
        "制服", "着物", "水着", "水著", "肌着", "肌著", "フリル", "ベルト", "革",
        "裙子", "裙", "衬衫", "上衣", "外套", "大衣", "风衣", "毛衣", "卫衣", "背心", "内衣", "內衣", "内着", "內著",
        "裤子", "裤", "袜子", "袜", "丝袜", "絲襪", "网眼", "網眼",
        "丝带", "絲帶", "飘带", "飄帶", "领带", "领结", "領結", "蝴蝶结", "蝴蝶結", "围巾", "披风", "披肩", "斗篷", "围裙", "圍裙",
        "领口", "領口", "领子", "領子", "衣领", "衣領", "口袋", "手套", "帽", "鞋", "皮带", "腰带", "腰帶", "皮革", "腿环", "腿環",
        "網目", "网目", "編み目", "縫い目",
        "髪バンド", "髪リボン", "髪ゴム", "髪紐", "髪ひも", "髪シュシュ",
        "ヘアバンド", "ヘアリボン", "ヘアゴム", "カチューシャ", "シュシュ",
        "发带", "发箍", "发圈", "发绳", "头带", "头巾", "髮帶", "髮箍", "髮圈", "髮繩", "頭帶", "頭巾",
        "背带", "背帶", "肩带", "肩帶", "腕章", "護腕", "护腕", "腕带", "腕帶", "口罩", "マスク", "フェイスマスク"
    ];

    private static readonly string[] StageTokens =
    [
        "stage", "floor", "ground", "wall", "walls", "ceiling", "roof", "building", "room",
        "sky", "skydome", "terrain", "grass", "tree", "trees", "road", "street", "bridge",
        "pillar", "column", "stair", "stairs", "table", "chair", "armchair", "wheelchair", "highchair",
        "bed", "sofa", "couch", "stool", "bench", "desk", "cabinet", "shelf", "bookshelf", "bookcase",
        "wardrobe", "furniture", "recliner", "ottoman", "headboard",
        "window", "door", "curtain", "carpet", "rug", "cushion", "pillow", "lamp",
        "fence", "gate", "balcony", "corridor", "hallway", "sidewalk", "pavement", "plaza", "garden",
        "rock", "stone", "brick", "concrete", "plaster", "tile", "tiles", "wood", "wooden", "plank", "planks", "beam", "beams", "railing",
        "prop", "background", "bg", "env", "environment", "scene"
    ];
    private static readonly string[] StageCjk =
    [
        "ステージ", "床", "地面", "壁", "天井", "建物", "部屋", "スカイドーム",
        "舞台", "地板", "墙壁", "墙", "墙面", "牆面", "水泥", "天花板", "建筑", "房间", "场景", "背景", "天空",
        "沙发", "沙發", "椅子", "座椅", "扶手椅", "靠背椅", "凳子", "长凳", "長凳",
        "桌子", "书桌", "書桌", "餐桌", "茶几", "柜子", "櫃子", "衣柜", "衣櫃", "书柜", "書櫃", "书架", "書架",
        "家具", "チェア", "チェアー", "ソファ", "ソファー", "テーブル", "デスク", "ベッド", "本棚",
        "窗帘", "窗簾", "窗户", "窗戶", "门框", "門框", "楼梯", "樓梯", "台阶", "台階", "柱子", "栏杆", "欄杆",
        "屋顶", "屋頂", "草地", "树木", "樹木", "道路", "街道", "桥梁", "橋樑", "地毯",
        "道具", "摆件", "擺件", "灯具", "燈具", "吊灯", "台灯", "路灯",
        "カーテン", "カーペット", "絨毯", "クッション", "ランプ", "階段", "屋根", "プロップ"
    ];

    internal static byte GuessRoleId(
        string? materialName,
        bool isStageOrEnvironment = false,
        float diffuseAlpha = 1f,
        bool isTransparent = false)
    {
        if (isStageOrEnvironment)
            return RoleStage;

        bool alphaTranslucent = isTransparent || (float.IsFinite(diffuseAlpha) && diffuseAlpha < 0.98f);
        if (string.IsNullOrWhiteSpace(materialName))
            return alphaTranslucent ? RoleTranslucent : RoleBody;

        materialName = NormalizeWidth(materialName);
        var tokens = TokenizeAsciiWords(materialName);
        string scrubbed = StripExcludedCompounds(materialName);

        // 1. Eyewear & eyepatches before Eye so "eyeglass", "eye_glass", "glasses", "眼鏡", "眼罩", "eyepatch" never map to Eye.
        if (IsEyewear(materialName, tokens))
        {
            if (alphaTranslucent || HasTranslucentCue(materialName, tokens))
                return RoleTranslucent;
            if (HasMetalCue(materialName, tokens))
                return RoleMetal;
            return RoleBody;
        }
        if (IsEyepatch(materialName, tokens))
            return HasMetalCue(materialName, tokens) ? RoleMetal : RoleCloth;

        // 2. Hair accessories before Hair so "hair_metal", "hair_ribbon", "hairpin", "髪飾り", "发箍" never map to Hair.
        if (IsHairAccessory(materialName, scrubbed, tokens))
        {
            if (HasMetalCue(materialName, tokens))
                return RoleMetal;
            if (alphaTranslucent || HasTranslucentCue(materialName, tokens))
                return RoleTranslucent;
            if (HasClothCue(materialName, tokens))
                return RoleCloth;
            return RoleBody;
        }

        // 3. Masks, headphones, earrings, and head/face wearables before Face/Eye so "面具", "FaceMask", "HeadPhones", "EarRing" never map to Face.
        if (IsFaceOrHeadWearable(materialName, tokens))
        {
            if (HasFurnitureCue(materialName, tokens))
                return RoleStage;
            if (alphaTranslucent || HasTranslucentCue(materialName, tokens))
                return RoleTranslucent;
            if (HasMetalCue(materialName, tokens))
                return RoleMetal;
            if (HasClothCue(materialName, tokens) || HasAnyToken(tokens, ["mask", "masks", "facemask", "mouthmask"]))
                return RoleCloth;
            return RoleBody;
        }

        // 4. Strong furniture keywords before anatomical parts so "Chair", "ArmChair", "ChairLeg", "BedHead", "沙发", "椅子", "チェア", "ソファ" never map to Hair/Face/Skin.
        if (HasFurnitureCue(materialName, tokens))
            return HasTranslucentCue(materialName, tokens) ? RoleTranslucent : RoleStage;

        // Short exporter labels are meaningful only as whole names, allowing a numeric suffix.
        // Never match 发 in 发射器 or 耳 in an accessory by substring.
        switch (TrimMaterialSuffix(materialName))
        {
            case "发": return RoleHair;
            case "耳": case "表情": return RoleFace;
            case "衣": return RoleCloth;
            case "腿": case "胴体": return RoleSkin;
        }

        // 5. Eyebrow before Eye/Face so "eyebrow" / "眉睫" maps to Eyebrow.
        if (HasAnyToken(tokens, EyebrowTokens) || ContainsAnyCjk(materialName, EyebrowCjk))
            return RoleEyebrow;

        // 6. Eyelash before Eye so "eyelash" / "EyeLine" / "EyeLiner" / "まつげ" maps to Eyelash.
        if (IsEyelash(materialName, tokens))
            return RoleEyelash;

        // 7. Hair before generic highlight check so "hair_highlight" / "TwinTail" / "髪ハイライト" stays Hair; scrubbed removes "モヘア".
        bool hasHair = HasHairCue(scrubbed, tokens);

        // 8. Eye (token-bounded ASCII + compound-scrubbed CJK; generic "ハイライト" yields to cloth/face/metal/skin/stage cues).
        // Socket skin follows the face plane. Eyewear, lashes and brows were resolved above.
        if (!hasHair && IsEyeSurround(scrubbed, tokens))
        {
            if (HasMetalCue(materialName, tokens)) return RoleMetal;
            if (alphaTranslucent || HasTranslucentCue(materialName, tokens)) return RoleTranslucent;
            return RoleFace;
        }
        if (!hasHair && IsEye(materialName, scrubbed, tokens))
            return RoleEye;

        // 9. Hair.
        if (hasHair)
            return RoleHair;

        // 10. Face (checked before Skin so "face_skin" -> Face; scrubbed removes "袖口"/"领口"/"口袋"/"颜色"/"齿轮" etc.).
        if (IsFace(materialName, scrubbed, tokens))
            return RoleFace;

        // 11. Explicit translucent keywords.
        if (HasTranslucentCue(materialName, tokens))
            return RoleTranslucent;

        // 12. Metal (including buttons, zippers, eyewear frames, jewelry, gears).
        if (HasMetalCue(materialName, tokens))
            return RoleMetal;

        // 13. Explicit Skin cues before Cloth so "body_skin" / "皮肤" / "肌" stay Skin.
        if (HasSkinCue(scrubbed, tokens))
            return RoleSkin;

        // 14. Cloth before generic anatomical body-part words so "neck_ribbon", "arm_sleeve", "waist_belt", "袖口", "口袋" map to Cloth.
        if (HasClothCue(materialName, tokens))
            return RoleCloth;

        // 15. Generic body-part cues (when no cloth/metal/furniture/accessory cue matched).
        if (HasAnyToken(tokens, BodyPartTokens) || ContainsAnyCjk(scrubbed, BodyPartCjk))
            return RoleSkin;

        // 16. Stage / environment prop keywords.
        if (HasStageCue(materialName, tokens))
            return RoleStage;

        // 17. Alpha-driven translucent fallback.
        if (alphaTranslucent)
            return RoleTranslucent;

        // 18. Conservative fallback: generic Body channel (never triggers Face/Eye/Hair special passes).
        return RoleBody;
    }

    internal static bool HasSkinCue(string name, List<string> tokens) =>
        HasAnyToken(tokens, SkinTokens) || ContainsAnyCjk(name, SkinCjk);

    internal static bool HasMetalCue(string raw, List<string> tokens) =>
        HasAnyToken(tokens, MetalTokens) || ContainsAnyCjk(raw, MetalCjk);

    internal static bool HasTranslucentCue(string raw, List<string> tokens)
    {
        if (HasAnyToken(tokens, TranslucentTokens) || ContainsAnyCjk(raw, TranslucentCjk))
            return true;
        // Bare '水' denotes water only after stripping non-water compounds ("水手服", "水着", "水色", "水泥", "排水口", etc.)
        // and when not paired with cloth/metal/stage cues.
        string waterScrubbed = StripNonWaterCompounds(raw);
        return waterScrubbed.Contains('水')
            && !HasClothCue(raw, tokens)
            && !HasMetalCue(raw, tokens)
            && !HasStageCue(raw, tokens);
    }

    internal static bool HasClothCue(string raw, List<string> tokens) =>
        HasAnyToken(tokens, ClothTokens) || ContainsAnyCjk(raw, ClothCjk);

    internal static bool IsEyewear(string raw, List<string> tokens)
    {
        if (HasAnyToken(tokens, EyewearTokens) || ContainsAnyCjk(raw, EyewearCjk))
            return true;
        // Compound tokens like "eye_glass", "eye_frame", "eye_lens", "eye_wear".
        return HasAnyToken(tokens, ["eye", "eyes"]) && HasAnyToken(tokens, ["glass", "glasses", "lens", "lenses", "frame", "wear"]);
    }

    private static bool HasStageCue(string raw, List<string> tokens) =>
        HasAnyToken(tokens, StageTokens) || ContainsAnyCjk(raw, StageCjk);

    private static bool HasFurnitureCue(string raw, List<string> tokens) =>
        HasAnyToken(tokens, FurnitureTokens)
        || ContainsAnyCjk(raw, FurnitureCjk)
        || (HasAnyToken(tokens, ["head"]) && HasAnyToken(tokens, ["board"]));

    private static bool IsEyepatch(string raw, List<string> tokens)
    {
        if (HasAnyToken(tokens, EyepatchTokens) || ContainsAnyCjk(raw, EyepatchCjk))
            return true;
        return HasAnyToken(tokens, ["eye", "eyes"]) && HasAnyToken(tokens, ["patch", "mask", "cover", "guard"]);
    }

    private static bool IsFaceOrHeadWearable(string raw, List<string> tokens)
    {
        if (HasAnyToken(tokens, FaceMaskTokens) || ContainsAnyCjk(raw, FaceMaskCjk)
            || HasAnyToken(tokens, HeadEarGearTokens) || ContainsAnyCjk(raw, HeadEarGearCjk))
            return true;
        if (HasAnyToken(tokens, ["face", "mouth", "chin", "cheek", "jaw", "nose"]) && HasAnyToken(tokens, FaceWearableModifierTokens))
            return true;
        if (HasAnyToken(tokens, ["head"]) && HasAnyToken(tokens, HeadGearModifierTokens))
            return true;
        return HasAnyToken(tokens, ["ear", "ears"]) && HasAnyToken(tokens, EarGearModifierTokens);
    }

    private static bool IsEyelash(string raw, List<string> tokens) =>
        HasAnyToken(tokens, EyelashTokens)
        || (HasAnyToken(tokens, ["eye", "eyes"]) && HasAnyToken(tokens, ["line", "liner"]))
        || ContainsAnyCjk(raw, EyelashCjk);

    private static bool HasHairCue(string scrubbed, List<string> tokens) =>
        HasAnyToken(tokens, HairTokens)
        || (HasAnyToken(tokens, ["pony", "twin", "side"]) && HasAnyToken(tokens, ["tail", "tails"]))
        || ContainsAnyCjk(scrubbed, HairCjk);

    private static bool IsHairAccessory(string raw, string scrubbed, List<string> tokens)
    {
        if (HasAnyToken(tokens, HairAccessoryTokens) || ContainsAnyCjk(raw, HairAccessoryCjk))
            return true;
        if (!HasHairCue(scrubbed, tokens))
            return false;
        // Hair combined with hardware/metal/cloth/accessory/gem tokens (e.g., "hair_metal", "HairRibbon", "HairStick", "髪リボン").
        // Uses HairAccessoryMetalTokens so hair-color adjectives ("GoldHair", "SilverHair", "BronzeHair", "CopperHair") stay Hair.
        return HasAnyToken(tokens, HairAccessoryMetalTokens)
            || ContainsAnyCjk(raw, MetalCjk)
            || HasAnyToken(tokens, HairAccessoryModifierTokens)
            || ContainsAnyCjk(raw, HairAccessoryModifierCjk);
    }

    private static bool IsEyeSurround(string scrubbed, List<string> tokens)
    {
        bool surround = HasAnyToken(tokens, ["eyesocket", "eyesockets", "eyelid", "eyelids"]);
        // Remove the complete term first. In 左眼眶 the prefix 左眼 alone is not an eyeball.
        foreach (string term in EyeSocketCjk)
        {
            if (!scrubbed.Contains(term, StringComparison.Ordinal)) continue;
            surround = true;
            scrubbed = scrubbed.Replace(term, " ", StringComparison.Ordinal);
        }
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i] is not ("eye" or "eyes"))
                continue;
            if ((i > 0 && tokens[i - 1] is "white" or "whites")
                || (i + 1 < tokens.Count && tokens[i + 1] is "white" or "whites"))
                return false;
            surround |= i + 1 < tokens.Count && tokens[i + 1] is "socket" or "sockets" or "lid" or "lids";
        }
        return surround && !HasAnyToken(tokens, EyePartTokens) && !ContainsAnyCjk(scrubbed, EyeCjk);
    }

    private static bool IsEye(string raw, string scrubbed, List<string> tokens)
    {
        // Explicit tear/teardrop overlays yield to Translucent instead of opaque Eye.
        if (HasAnyToken(tokens, ["tear", "tears", "eyetear", "eyetears"]) || ContainsAnyCjk(raw, ["泪", "涙", "淚"]))
            return false;
        if (HasAnyToken(tokens, ["eye", "eyes"]) || HasAnyToken(tokens, EyePartTokens) || ContainsAnyCjk(scrubbed, EyeCjk))
            return true;
        // Standalone single-character CJK "目" / "眼" after stripping non-eye compounds ("網目", "眼鏡", "眼泪", "眼皮", etc.).
        if (scrubbed.Contains('目') || scrubbed.Contains('眼'))
            return true;
        // Generic "ハイライト" denotes eye highlight only when not scoped to face/translucent/cloth/metal/skin/body-part/stage.
        return ContainsAnyCjk(raw, EyeHighlightCjk)
            && !IsFace(raw, scrubbed, tokens)
            && !HasTranslucentCue(raw, tokens)
            && !HasClothCue(raw, tokens)
            && !HasMetalCue(raw, tokens)
            && !HasSkinCue(scrubbed, tokens)
            && !HasAnyToken(tokens, BodyPartTokens)
            && !ContainsAnyCjk(scrubbed, BodyPartCjk)
            && !HasStageCue(raw, tokens);
    }

    private static bool IsFace(string raw, string scrubbed, List<string> tokens)
    {
        if (HasAnyToken(tokens, CoreFaceTokens) || ContainsAnyCjk(scrubbed, FaceCjk) || ContainsAnyCjk(raw, EyelidCjk))
            return true;
        if (HasAnyToken(tokens, ["head"])
            && !HasMetalCue(raw, tokens)
            && !HasClothCue(raw, tokens)
            && !HasStageCue(raw, tokens)
            && !HasAnyToken(tokens, NonAnatomicalHeadPrefixTokens))
            return true;
        if (HasAnyToken(tokens, ["tongue"])
            && !HasClothCue(raw, tokens)
            && !HasMetalCue(raw, tokens)
            && !HasStageCue(raw, tokens))
            return true;
        if (HasAnyToken(tokens, ["teeth", "tooth"])
            && !HasMetalCue(raw, tokens)
            && !HasClothCue(raw, tokens)
            && !HasStageCue(raw, tokens)
            && !HasAnyToken(tokens, NonAnatomicalTeethPrefixTokens))
            return true;
        // Bare '口' matches mouth only when not paired with metal/cloth/stage cues (guards unknown "X口" compounds).
        return scrubbed.Contains('口')
            && !HasMetalCue(raw, tokens)
            && !HasClothCue(raw, tokens)
            && !HasStageCue(raw, tokens);
    }

    private static string StripNonWaterCompounds(string text)
    {
        string result = text;
        foreach (string compound in NonWaterCjkCompounds)
            if (result.Contains(compound, StringComparison.Ordinal))
                result = result.Replace(compound, " ", StringComparison.Ordinal);
        return result;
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
        foreach (string compound in NonFaceCjkCompounds)
            if (result.Contains(compound, StringComparison.Ordinal))
                result = result.Replace(compound, " ", StringComparison.Ordinal);
        foreach (string compound in NonHairCjkCompounds)
            if (result.Contains(compound, StringComparison.Ordinal))
                result = result.Replace(compound, " ", StringComparison.Ordinal);
        foreach (string compound in NonSkinCjkCompounds)
            if (result.Contains(compound, StringComparison.Ordinal))
                result = result.Replace(compound, " ", StringComparison.Ordinal);
        return result;
    }

    internal static string NormalizeWidth(string name)
    {
        // PMX names may mix full-width Latin letters and half-width kana. Preserve the
        // authored name for bindings and avoid allocating for the common unmodified case.
        if (!name.AsSpan().ContainsAnyInRange('\uFF01', '\uFF9F')) return name;
        try { return name.Normalize(System.Text.NormalizationForm.FormKC); }
        catch (ArgumentException) { return name; } // Malformed UTF-16 supplied by a host.
    }

    private static ReadOnlySpan<char> TrimMaterialSuffix(string name)
    {
        var label = name.AsSpan().Trim();
        while (!label.IsEmpty && (char.IsAsciiDigit(label[^1]) || label[^1] is '.' or '_' or '-' or '+' or ' '))
            label = label[..^1];
        return label;
    }

    internal static List<string> TokenizeAsciiWords(string text)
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

    internal static bool HasAnyToken(List<string> tokens, string[] candidates)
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

    internal static bool ContainsAnyCjk(string text, string[] keywords)
    {
        for (int i = 0; i < keywords.Length; i++)
        {
            if (text.Contains(keywords[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}
