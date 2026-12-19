// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Yukiori.Rendering.D3D12.ModernV2;
using Yukiori.ViewOutput.D3D12;
using Xunit;
using SceneSnapshot = Yukiori.Core.SceneSnapshot;

namespace Mda.Integration.Tests.Rendering;

/// <summary>
/// Comprehensive trilingual (EN/JP/CN) classification, parity, precedence, conservative fallback,
/// and Modern V2 Direction C routing tests for unified material semantic role identification.
/// </summary>
public sealed class MaterialSemanticRoleClassificationTests
{
    private static SceneMaterial MakeMaterial(string name, float alpha = 1f, float shininess = 8f)
        => new(name, 0, 6, new Vector4(1f, 1f, 1f, alpha), Vector3.Zero, new Vector3(0.4f), shininess);

    private static OriginalFrameScene MakeMultiMaterialFrame(
        IReadOnlyList<SceneMaterial> materials,
        IReadOnlyList<OriginalFrameMaterialFlags>? materialFlags = null,
        bool includeOutline = false)
    {
        SceneVertex[] verts =
        [
            new(new(-1, -1, 0), -Vector3.UnitZ, Vector2.Zero),
            new(new( 1, -1, 0), -Vector3.UnitZ, Vector2.UnitX),
            new(new( 1,  1, 0), -Vector3.UnitZ, Vector2.One),
            new(new(-1,  1, 0), -Vector3.UnitZ, Vector2.UnitY),
        ];
        var indices = new uint[materials.Count * 6];
        var positionedMats = new SceneMaterial[materials.Count];
        for (int i = 0; i < materials.Count; i++)
        {
            int start = i * 6;
            indices[start + 0] = 0;
            indices[start + 1] = 2;
            indices[start + 2] = 1;
            indices[start + 3] = 0;
            indices[start + 4] = 3;
            indices[start + 5] = 2;
            positionedMats[i] = materials[i] with { StartIndex = start, IndexCount = 6 };
        }
        var snap = new SceneSnapshot(verts, indices, positionedMats);
        var bindings = Enumerable.Repeat(new OriginalStyleMaterialBinding(new Vector3(0.2f)), materials.Count).ToArray();
        var flags = materialFlags?.ToArray()
            ?? Enumerable.Repeat(new OriginalFrameMaterialFlags(true, true, false), materials.Count).ToArray();
        OriginalOutlineData? outline = null;
        OriginalOutlineOptions? outlineOpts = null;
        if (includeOutline)
        {
            var outlineVerts = verts.Select(v => new OriginalOutlineVertex(
                v.Position, v.Normal, OriginalOutlineVertexMode.Expand, 1f, 0)).ToArray();
            var outlineMats = Enumerable.Repeat(
                new OriginalOutlineMaterial(0.01f, new Vector4(0f, 0f, 0f, 1f), DrawEnabled: true),
                materials.Count).ToArray();
            outline = new OriginalOutlineData(outlineVerts, outlineMats);
            outlineOpts = new OriginalOutlineOptions(
                new Vector4(0f, 0f, 0f, 1f), Matrix4x4.Identity, new Vector3(0f, 0f, -5f), 30f, 1f, Eligible: true);
        }
        return new OriginalFrameScene(
            new OriginalStyleScene(snap, bindings, new OriginalStyleProfile(Vector3.One, Vector3.One, Matrix4x4.Identity, OriginalTextureSampling.LinearClamp)),
            outline, outlineOpts, D3D12OriginalFrameTests.Options(), flags);
    }

    private sealed class StubSemanticRoleOverridePluginProvider(
        IReadOnlyDictionary<int, MaterialSemanticRole> roleOverrides) : IModernV2PluginStyleProvider
    {
        public ModernV2PluginMaterialDrawData? ResolveMaterial(int materialIndex, MaterialSemanticRole defaultRole)
            => roleOverrides.TryGetValue(materialIndex, out var role)
                ? new ModernV2PluginMaterialDrawData(Overrides: new ModernV2PluginMaterialOverride(SemanticRole: role))
                : null;
    }

    private static D3D12CharacterMaterialRole ToCoarseRole(MaterialSemanticRole role) => role switch
    {
        MaterialSemanticRole.Face or MaterialSemanticRole.Eyebrow => D3D12CharacterMaterialRole.Face,
        MaterialSemanticRole.Eye or MaterialSemanticRole.Eyelash => D3D12CharacterMaterialRole.Eye,
        MaterialSemanticRole.Hair => D3D12CharacterMaterialRole.Hair,
        _ => D3D12CharacterMaterialRole.Body,
    };

    [Theory]
    // English word-boundary & CamelCase false positives (furniture, eyewear, accessories, wearables, props)
    [InlineData("Chair", MaterialSemanticRole.Stage)]
    [InlineData("chair_wood", MaterialSemanticRole.Stage)]
    [InlineData("armchair", MaterialSemanticRole.Stage)]
    [InlineData("ArmChair", MaterialSemanticRole.Stage)]
    [InlineData("wheelchair", MaterialSemanticRole.Stage)]
    [InlineData("ChairLeg", MaterialSemanticRole.Stage)]
    [InlineData("TableLeg", MaterialSemanticRole.Stage)]
    [InlineData("BedHead", MaterialSemanticRole.Stage)]
    [InlineData("HeadBoard", MaterialSemanticRole.Stage)]
    [InlineData("glasses", MaterialSemanticRole.Body)]
    [InlineData("Sunglasses", MaterialSemanticRole.Body)]
    [InlineData("SunGlasses", MaterialSemanticRole.Body)]
    [InlineData("eyeglass", MaterialSemanticRole.Body)]
    [InlineData("eyeglasses", MaterialSemanticRole.Body)]
    [InlineData("eyeglass_lens", MaterialSemanticRole.Translucent)]
    [InlineData("eyeglass_frame", MaterialSemanticRole.Metal)]
    [InlineData("eyepatch", MaterialSemanticRole.Cloth)]
    [InlineData("EyeMask", MaterialSemanticRole.Cloth)]
    [InlineData("hairpin", MaterialSemanticRole.Metal)]
    [InlineData("HairPin", MaterialSemanticRole.Metal)]
    [InlineData("HairClip", MaterialSemanticRole.Metal)]
    [InlineData("GoldHairPin", MaterialSemanticRole.Metal)]
    [InlineData("Gold_Hair_Clip", MaterialSemanticRole.Metal)]
    [InlineData("SilverHairRing", MaterialSemanticRole.Metal)]
    [InlineData("Hair_Metal", MaterialSemanticRole.Metal)]
    [InlineData("HairStick", MaterialSemanticRole.Body)]
    [InlineData("Hair_Stick", MaterialSemanticRole.Body)]
    [InlineData("hairstick", MaterialSemanticRole.Body)]
    [InlineData("TwinTailRibbon", MaterialSemanticRole.Cloth)]
    [InlineData("PonyTailPin", MaterialSemanticRole.Metal)]
    [InlineData("HairHoop", MaterialSemanticRole.Body)]
    [InlineData("HairComb", MaterialSemanticRole.Body)]
    [InlineData("HairDecor", MaterialSemanticRole.Body)]
    [InlineData("HairCharm", MaterialSemanticRole.Body)]
    [InlineData("HairBand", MaterialSemanticRole.Cloth)]
    [InlineData("HeadBand", MaterialSemanticRole.Cloth)]
    [InlineData("HeadPhones", MaterialSemanticRole.Body)]
    [InlineData("HeadSet", MaterialSemanticRole.Body)]
    [InlineData("EarRing", MaterialSemanticRole.Metal)]
    [InlineData("ear_ring", MaterialSemanticRole.Metal)]
    [InlineData("EarPhone", MaterialSemanticRole.Body)]
    [InlineData("FaceMask", MaterialSemanticRole.Cloth)]
    [InlineData("mouth_mask", MaterialSemanticRole.Cloth)]
    [InlineData("Shoe_Tongue", MaterialSemanticRole.Cloth)]
    [InlineData("Boot_Tongue", MaterialSemanticRole.Cloth)]
    [InlineData("Zipper_Teeth", MaterialSemanticRole.Metal)]
    [InlineData("Gear_Teeth", MaterialSemanticRole.Metal)]
    [InlineData("Weapon_Head", MaterialSemanticRole.Metal)]
    [InlineData("SpearHead", MaterialSemanticRole.Metal)]
    [InlineData("Spear_Head", MaterialSemanticRole.Metal)]
    [InlineData("EyeTear", MaterialSemanticRole.Translucent)]
    [InlineData("Eye_Tear", MaterialSemanticRole.Translucent)]
    [InlineData("EyeTears", MaterialSemanticRole.Translucent)]
    [InlineData("eyetear", MaterialSemanticRole.Translucent)]
    [InlineData("surface", MaterialSemanticRole.Body)]
    [InlineData("interface", MaterialSemanticRole.Body)]
    [InlineData("flash", MaterialSemanticRole.Body)]
    [InlineData("flashlight", MaterialSemanticRole.Body)]
    [InlineData("brown", MaterialSemanticRole.Body)]
    [InlineData("NeckTie", MaterialSemanticRole.Cloth)]
    [InlineData("neck_ribbon", MaterialSemanticRole.Cloth)]
    [InlineData("arm_sleeve", MaterialSemanticRole.Cloth)]
    [InlineData("waist_belt", MaterialSemanticRole.Cloth)]
    [InlineData("thigh_stocking", MaterialSemanticRole.Cloth)]
    [InlineData("button", MaterialSemanticRole.Metal)]
    [InlineData("pocket", MaterialSemanticRole.Cloth)]
    [InlineData("cuff", MaterialSemanticRole.Cloth)]
    [InlineData("lace", MaterialSemanticRole.Translucent)]
    // Chinese single-character & compound false positives (furniture, accessories, clothing parts, masks, homographs)
    [InlineData("沙发", MaterialSemanticRole.Stage)]
    [InlineData("沙發", MaterialSemanticRole.Stage)]
    [InlineData("椅子", MaterialSemanticRole.Stage)]
    [InlineData("扶手椅", MaterialSemanticRole.Stage)]
    [InlineData("发光", MaterialSemanticRole.Body)]
    [InlineData("发饰", MaterialSemanticRole.Body)]
    [InlineData("髮飾", MaterialSemanticRole.Body)]
    [InlineData("髮飾环", MaterialSemanticRole.Body)]
    [InlineData("发卡", MaterialSemanticRole.Metal)]
    [InlineData("发夹", MaterialSemanticRole.Metal)]
    [InlineData("发簪", MaterialSemanticRole.Metal)]
    [InlineData("发带", MaterialSemanticRole.Cloth)]
    [InlineData("发箍", MaterialSemanticRole.Cloth)]
    [InlineData("头饰", MaterialSemanticRole.Body)]
    [InlineData("頭飾", MaterialSemanticRole.Body)]
    [InlineData("头纱", MaterialSemanticRole.Translucent)]
    [InlineData("髮紗", MaterialSemanticRole.Translucent)]
    [InlineData("眼镜", MaterialSemanticRole.Body)]
    [InlineData("眼镜框", MaterialSemanticRole.Metal)]
    [InlineData("眼镜片", MaterialSemanticRole.Translucent)]
    [InlineData("眼罩", MaterialSemanticRole.Cloth)]
    [InlineData("袖口", MaterialSemanticRole.Cloth)]
    [InlineData("领口", MaterialSemanticRole.Cloth)]
    [InlineData("領口", MaterialSemanticRole.Cloth)]
    [InlineData("口袋", MaterialSemanticRole.Cloth)]
    [InlineData("纽扣", MaterialSemanticRole.Metal)]
    [InlineData("鈕扣", MaterialSemanticRole.Metal)]
    [InlineData("扣子", MaterialSemanticRole.Metal)]
    [InlineData("面具", MaterialSemanticRole.Body)]
    [InlineData("口罩", MaterialSemanticRole.Cloth)]
    [InlineData("金属面具", MaterialSemanticRole.Metal)]
    [InlineData("颜色1", MaterialSemanticRole.Body)]
    [InlineData("主颜色", MaterialSemanticRole.Body)]
    [InlineData("颜料", MaterialSemanticRole.Body)]
    [InlineData("齿轮", MaterialSemanticRole.Metal)]
    [InlineData("象牙", MaterialSemanticRole.Body)]
    [InlineData("月牙", MaterialSemanticRole.Body)]
    [InlineData("护腕", MaterialSemanticRole.Cloth)]
    [InlineData("首饰", MaterialSemanticRole.Metal)]
    [InlineData("耳环", MaterialSemanticRole.Metal)]
    [InlineData("耳机", MaterialSemanticRole.Body)]
    [InlineData("网眼", MaterialSemanticRole.Cloth)]
    [InlineData("扣眼", MaterialSemanticRole.Body)]
    [InlineData("猫眼石", MaterialSemanticRole.Body)]
    [InlineData("拉链口", MaterialSemanticRole.Metal)]
    [InlineData("拉链齿", MaterialSemanticRole.Metal)]
    [InlineData("拉鍊齒", MaterialSemanticRole.Metal)]
    [InlineData("鞋舌", MaterialSemanticRole.Cloth)]
    [InlineData("靴舌", MaterialSemanticRole.Cloth)]
    [InlineData("水手服", MaterialSemanticRole.Cloth)]
    [InlineData("水色", MaterialSemanticRole.Body)]
    [InlineData("水泥墙", MaterialSemanticRole.Stage)]
    [InlineData("水泥", MaterialSemanticRole.Stage)]
    [InlineData("排水口", MaterialSemanticRole.Body)]
    [InlineData("給水口", MaterialSemanticRole.Body)]
    [InlineData("出入口", MaterialSemanticRole.Body)]
    [InlineData("水", MaterialSemanticRole.Translucent)]
    [InlineData("水面", MaterialSemanticRole.Translucent)]
    [InlineData("水滴", MaterialSemanticRole.Translucent)]
    [InlineData("水晶", MaterialSemanticRole.Translucent)]
    [InlineData("眼泪", MaterialSemanticRole.Translucent)]
    [InlineData("眼淚", MaterialSemanticRole.Translucent)]
    [InlineData("蕾丝", MaterialSemanticRole.Translucent)]
    [InlineData("蕾絲", MaterialSemanticRole.Translucent)]
    [InlineData("白蕾丝", MaterialSemanticRole.Translucent)]
    [InlineData("手表", MaterialSemanticRole.Metal)]
    [InlineData("手錶", MaterialSemanticRole.Metal)]
    // Japanese Kanji & Katakana false positives (furniture, eyewear, accessories, clothing parts, highlights, fabrics)
    [InlineData("眼鏡", MaterialSemanticRole.Body)]
    [InlineData("メガネ", MaterialSemanticRole.Body)]
    [InlineData("めがね", MaterialSemanticRole.Body)]
    [InlineData("サングラス", MaterialSemanticRole.Body)]
    [InlineData("ゴーグル", MaterialSemanticRole.Body)]
    [InlineData("眼帯", MaterialSemanticRole.Cloth)]
    [InlineData("髪飾り", MaterialSemanticRole.Body)]
    [InlineData("髪留め", MaterialSemanticRole.Body)]
    [InlineData("髪ピン", MaterialSemanticRole.Metal)]
    [InlineData("ヘアピン", MaterialSemanticRole.Metal)]
    [InlineData("ヘアバンド", MaterialSemanticRole.Cloth)]
    [InlineData("カチューシャ", MaterialSemanticRole.Cloth)]
    [InlineData("衿口", MaterialSemanticRole.Cloth)]
    [InlineData("襟口", MaterialSemanticRole.Cloth)]
    [InlineData("裾口", MaterialSemanticRole.Cloth)]
    [InlineData("ポケット", MaterialSemanticRole.Cloth)]
    [InlineData("ポケット口", MaterialSemanticRole.Cloth)]
    [InlineData("ボタン", MaterialSemanticRole.Metal)]
    [InlineData("仮面", MaterialSemanticRole.Body)]
    [InlineData("お面", MaterialSemanticRole.Body)]
    [InlineData("マスク", MaterialSemanticRole.Cloth)]
    [InlineData("フェイスマスク", MaterialSemanticRole.Cloth)]
    [InlineData("チェア", MaterialSemanticRole.Stage)]
    [InlineData("ソファ", MaterialSemanticRole.Stage)]
    [InlineData("テーブル", MaterialSemanticRole.Stage)]
    [InlineData("ベッド", MaterialSemanticRole.Stage)]
    [InlineData("歯車", MaterialSemanticRole.Metal)]
    [InlineData("モヘア", MaterialSemanticRole.Cloth)]
    [InlineData("網目", MaterialSemanticRole.Cloth)]
    [InlineData("縫い目", MaterialSemanticRole.Cloth)]
    [InlineData("継ぎ目", MaterialSemanticRole.Body)]
    [InlineData("合わせ目", MaterialSemanticRole.Body)]
    [InlineData("割れ目", MaterialSemanticRole.Body)]
    [InlineData("織り目", MaterialSemanticRole.Body)]
    [InlineData("鳩目", MaterialSemanticRole.Body)]
    [InlineData("1枚目", MaterialSemanticRole.Body)]
    [InlineData("2つ目", MaterialSemanticRole.Body)]
    [InlineData("服ハイライト", MaterialSemanticRole.Cloth)]
    [InlineData("金属ハイライト", MaterialSemanticRole.Metal)]
    [InlineData("肌ハイライト", MaterialSemanticRole.Skin)]
    [InlineData("ガラスハイライト", MaterialSemanticRole.Translucent)]
    [InlineData("宝石ハイライト", MaterialSemanticRole.Translucent)]
    [InlineData("太ももハイライト", MaterialSemanticRole.Skin)]
    [InlineData("腕ハイライト", MaterialSemanticRole.Skin)]
    [InlineData("水着", MaterialSemanticRole.Cloth)]
    [InlineData("水色スカート", MaterialSemanticRole.Cloth)]
    [InlineData("水色リボン", MaterialSemanticRole.Cloth)]
    [InlineData("水玉スカート", MaterialSemanticRole.Cloth)]
    [InlineData("防水コート", MaterialSemanticRole.Cloth)]
    [InlineData("肌着", MaterialSemanticRole.Cloth)]
    [InlineData("肌色タイツ", MaterialSemanticRole.Cloth)]
    [InlineData("肌色ストッキング", MaterialSemanticRole.Cloth)]
    [InlineData("涙", MaterialSemanticRole.Translucent)]
    [InlineData("涙目", MaterialSemanticRole.Translucent)]
    [InlineData("首リボン", MaterialSemanticRole.Cloth)]
    [InlineData("首飾り", MaterialSemanticRole.Metal)]
    [InlineData("腕時計", MaterialSemanticRole.Metal)]
    [InlineData("イヤリング", MaterialSemanticRole.Metal)]
    [InlineData("ヘッドホン", MaterialSemanticRole.Body)]
    [InlineData("レース", MaterialSemanticRole.Translucent)]
    [InlineData("髪レース", MaterialSemanticRole.Translucent)]
    [InlineData("小物", MaterialSemanticRole.Body)]
    public void FalsePositiveRegressionMatrix_NeverMisclassifiesIntoFaceEyeOrHair(
        string materialName,
        MaterialSemanticRole expectedRole)
    {
        var coreRole = MaterialSemanticClassifier.Guess(materialName);
        var contractV2Role = RenderingStyleDefinitionBase.GuessV2SemanticRole(materialName);
        var d3dRole = D3D12CharacterMaterialRoleGuess.Guess(materialName);
        var contractV1Role = RenderingStyleDefinitionBase.GuessMaterialRole(materialName);

        Assert.Equal(expectedRole, coreRole);
        Assert.Equal((byte)expectedRole, (byte)contractV2Role);
        Assert.Equal(D3D12CharacterMaterialRole.Body, d3dRole);
        Assert.Equal(StyleMaterialRole.Body, contractV1Role);
        Assert.False(MaterialSemanticClassifier.IsFacialDetailRole(coreRole));
        Assert.False(MaterialSemanticClassifier.CastsHairOnFaceShadow(coreRole));
        Assert.False(MaterialSemanticClassifier.ReceivesHairOnFaceShadow(coreRole));
        Assert.False(MaterialSemanticClassifier.ParticipatesInEyeOverHairStencil(coreRole));
    }

    [Theory]
    // True Hair across EN / JP / CN
    [InlineData("hair", MaterialSemanticRole.Hair)]
    [InlineData("FrontHair", MaterialSemanticRole.Hair)]
    [InlineData("back_hair", MaterialSemanticRole.Hair)]
    [InlineData("hair_highlight", MaterialSemanticRole.Hair)]
    [InlineData("hair_alpha", MaterialSemanticRole.Hair)]
    [InlineData("ahoge", MaterialSemanticRole.Hair)]
    [InlineData("ponytail", MaterialSemanticRole.Hair)]
    [InlineData("PonyTail", MaterialSemanticRole.Hair)]
    [InlineData("Pony_Tail", MaterialSemanticRole.Hair)]
    [InlineData("twintail", MaterialSemanticRole.Hair)]
    [InlineData("TwinTail", MaterialSemanticRole.Hair)]
    [InlineData("Twin_Tail", MaterialSemanticRole.Hair)]
    [InlineData("TwinTails", MaterialSemanticRole.Hair)]
    [InlineData("SideTail", MaterialSemanticRole.Hair)]
    [InlineData("Side_Tail", MaterialSemanticRole.Hair)]
    [InlineData("GoldHair", MaterialSemanticRole.Hair)]
    [InlineData("GoldenHair", MaterialSemanticRole.Hair)]
    [InlineData("SilverHair", MaterialSemanticRole.Hair)]
    [InlineData("BronzeHair", MaterialSemanticRole.Hair)]
    [InlineData("CopperHair", MaterialSemanticRole.Hair)]
    [InlineData("Hair_Gold", MaterialSemanticRole.Hair)]
    [InlineData("Silver_Bangs", MaterialSemanticRole.Hair)]
    [InlineData("GoldenTwinTail", MaterialSemanticRole.Hair)]
    [InlineData("金髪", MaterialSemanticRole.Hair)]
    [InlineData("銀髪", MaterialSemanticRole.Hair)]
    [InlineData("金发", MaterialSemanticRole.Hair)]
    [InlineData("银发", MaterialSemanticRole.Hair)]
    [InlineData("bangs", MaterialSemanticRole.Hair)]
    [InlineData("髪", MaterialSemanticRole.Hair)]
    [InlineData("髪の毛", MaterialSemanticRole.Hair)]
    [InlineData("前髪", MaterialSemanticRole.Hair)]
    [InlineData("後髪", MaterialSemanticRole.Hair)]
    [InlineData("横髪", MaterialSemanticRole.Hair)]
    [InlineData("前髪透", MaterialSemanticRole.Hair)]
    [InlineData("髪ハイライト", MaterialSemanticRole.Hair)]
    [InlineData("アホ毛", MaterialSemanticRole.Hair)]
    [InlineData("ツインテール", MaterialSemanticRole.Hair)]
    [InlineData("ポニーテール", MaterialSemanticRole.Hair)]
    [InlineData("ヘア", MaterialSemanticRole.Hair)]
    [InlineData("头发", MaterialSemanticRole.Hair)]
    [InlineData("頭髮", MaterialSemanticRole.Hair)]
    [InlineData("前发", MaterialSemanticRole.Hair)]
    [InlineData("后发", MaterialSemanticRole.Hair)]
    [InlineData("侧发", MaterialSemanticRole.Hair)]
    [InlineData("发丝", MaterialSemanticRole.Hair)]
    [InlineData("发梢", MaterialSemanticRole.Hair)]
    [InlineData("刘海", MaterialSemanticRole.Hair)]
    [InlineData("马尾", MaterialSemanticRole.Hair)]
    [InlineData("双马尾", MaterialSemanticRole.Hair)]
    [InlineData("呆毛", MaterialSemanticRole.Hair)]
    [InlineData("碎发", MaterialSemanticRole.Hair)]
    [InlineData("长发", MaterialSemanticRole.Hair)]
    [InlineData("麻花辫", MaterialSemanticRole.Hair)]
    [InlineData("longhair", MaterialSemanticRole.Hair)]
    [InlineData("SHORTHAIR", MaterialSemanticRole.Hair)]
    [InlineData("longhair_clip", MaterialSemanticRole.Metal)]
    [InlineData("eyesocket_metal", MaterialSemanticRole.Metal)]
    [InlineData("longhair_ribbon", MaterialSemanticRole.Cloth)]
    [InlineData("longhairpin", MaterialSemanticRole.Body)]
    [InlineData("eyesocket", MaterialSemanticRole.Face)]
    [InlineData("EyeSocket_L", MaterialSemanticRole.Face)]
    [InlineData("eye_socket.003", MaterialSemanticRole.Face)]
    [InlineData("眼窩", MaterialSemanticRole.Face)]
    [InlineData("眼窝", MaterialSemanticRole.Face)]
    [InlineData("眼眶", MaterialSemanticRole.Face)]
    [InlineData("eyesocket_iris", MaterialSemanticRole.Eye)]
    [InlineData("EyeSocket_EyeWhites", MaterialSemanticRole.Eye)]
    [InlineData("眼窩_白目", MaterialSemanticRole.Eye)]
    [InlineData("whiteeyes", MaterialSemanticRole.Eye)]
    [InlineData("EYEWHITES", MaterialSemanticRole.Eye)]
    // True Eye across EN / JP / CN
    [InlineData("eye", MaterialSemanticRole.Eye)]
    [InlineData("LeftEye", MaterialSemanticRole.Eye)]
    [InlineData("Eye_R", MaterialSemanticRole.Eye)]
    [InlineData("EyeShade", MaterialSemanticRole.Eye)]
    [InlineData("Eye_Shade", MaterialSemanticRole.Eye)]
    [InlineData("iris", MaterialSemanticRole.Eye)]
    [InlineData("pupil", MaterialSemanticRole.Eye)]
    [InlineData("sclera", MaterialSemanticRole.Eye)]
    [InlineData("hitomi", MaterialSemanticRole.Eye)]
    [InlineData("目", MaterialSemanticRole.Eye)]
    [InlineData("左目", MaterialSemanticRole.Eye)]
    [InlineData("右目", MaterialSemanticRole.Eye)]
    [InlineData("白目", MaterialSemanticRole.Eye)]
    [InlineData("黒目", MaterialSemanticRole.Eye)]
    [InlineData("瞳", MaterialSemanticRole.Eye)]
    [InlineData("瞳孔", MaterialSemanticRole.Eye)]
    [InlineData("ハイライト", MaterialSemanticRole.Eye)]
    [InlineData("ハイライト1", MaterialSemanticRole.Eye)]
    [InlineData("目ハイライト", MaterialSemanticRole.Eye)]
    [InlineData("アイハイライト", MaterialSemanticRole.Eye)]
    [InlineData("眼睛", MaterialSemanticRole.Eye)]
    [InlineData("眼白", MaterialSemanticRole.Eye)]
    [InlineData("眼球", MaterialSemanticRole.Eye)]
    [InlineData("眼高光", MaterialSemanticRole.Eye)]
    [InlineData("瞳高光", MaterialSemanticRole.Eye)]
    // True Eyebrow & Eyelash across EN / JP / CN
    [InlineData("eyebrow", MaterialSemanticRole.Eyebrow)]
    [InlineData("LeftBrow", MaterialSemanticRole.Eyebrow)]
    [InlineData("mayu", MaterialSemanticRole.Eyebrow)]
    [InlineData("眉", MaterialSemanticRole.Eyebrow)]
    [InlineData("眉毛", MaterialSemanticRole.Eyebrow)]
    [InlineData("眉睫", MaterialSemanticRole.Eyebrow)]
    [InlineData("まゆ", MaterialSemanticRole.Eyebrow)]
    [InlineData("マユ", MaterialSemanticRole.Eyebrow)]
    [InlineData("eyelash", MaterialSemanticRole.Eyelash)]
    [InlineData("Lash_Upper", MaterialSemanticRole.Eyelash)]
    [InlineData("eyeliner", MaterialSemanticRole.Eyelash)]
    [InlineData("EyeLine", MaterialSemanticRole.Eyelash)]
    [InlineData("Eye_Line", MaterialSemanticRole.Eyelash)]
    [InlineData("EyeLiner", MaterialSemanticRole.Eyelash)]
    [InlineData("Eye_Liner", MaterialSemanticRole.Eyelash)]
    [InlineData("matsuge", MaterialSemanticRole.Eyelash)]
    [InlineData("まつげ", MaterialSemanticRole.Eyelash)]
    [InlineData("まつ毛", MaterialSemanticRole.Eyelash)]
    [InlineData("マツゲ", MaterialSemanticRole.Eyelash)]
    [InlineData("睫毛", MaterialSemanticRole.Eyelash)]
    [InlineData("眼线", MaterialSemanticRole.Eyelash)]
    [InlineData("アイライン", MaterialSemanticRole.Eyelash)]
    // True Face / Skin / Lips / Blush / Mouth across EN / JP / CN
    [InlineData("face", MaterialSemanticRole.Face)]
    [InlineData("face_skin", MaterialSemanticRole.Face)]
    [InlineData("FaceSkin", MaterialSemanticRole.Face)]
    [InlineData("head", MaterialSemanticRole.Face)]
    [InlineData("mouth", MaterialSemanticRole.Face)]
    [InlineData("tongue", MaterialSemanticRole.Face)]
    [InlineData("teeth", MaterialSemanticRole.Face)]
    [InlineData("lips", MaterialSemanticRole.Face)]
    [InlineData("cheek", MaterialSemanticRole.Face)]
    [InlineData("blush", MaterialSemanticRole.Face)]
    [InlineData("biaoq1", MaterialSemanticRole.Face)]
    [InlineData("顔", MaterialSemanticRole.Face)]
    [InlineData("かお", MaterialSemanticRole.Face)]
    [InlineData("フェイス", MaterialSemanticRole.Face)]
    [InlineData("口", MaterialSemanticRole.Face)]
    [InlineData("口内", MaterialSemanticRole.Face)]
    [InlineData("唇", MaterialSemanticRole.Face)]
    [InlineData("唇ハイライト", MaterialSemanticRole.Face)]
    [InlineData("舌", MaterialSemanticRole.Face)]
    [InlineData("歯", MaterialSemanticRole.Face)]
    [InlineData("頬", MaterialSemanticRole.Face)]
    [InlineData("チーク", MaterialSemanticRole.Face)]
    [InlineData("照れ", MaterialSemanticRole.Face)]
    [InlineData("颜2", MaterialSemanticRole.Face)]
    [InlineData("脸", MaterialSemanticRole.Face)]
    [InlineData("脸部", MaterialSemanticRole.Face)]
    [InlineData("面部", MaterialSemanticRole.Face)]
    [InlineData("嘴唇", MaterialSemanticRole.Face)]
    [InlineData("腮红", MaterialSemanticRole.Face)]
    [InlineData("牙齿", MaterialSemanticRole.Face)]
    [InlineData("表情", MaterialSemanticRole.Face)]
    [InlineData("眼皮", MaterialSemanticRole.Face)]
    [InlineData("眼睑", MaterialSemanticRole.Face)]
    [InlineData("眼瞼", MaterialSemanticRole.Face)]
    [InlineData("双眼皮", MaterialSemanticRole.Face)]
    [InlineData("雙眼皮", MaterialSemanticRole.Face)]
    [InlineData("まぶた", MaterialSemanticRole.Face)]
    [InlineData("瞼", MaterialSemanticRole.Face)]
    // True Body Skin (non-face)
    [InlineData("body_skin", MaterialSemanticRole.Skin)]
    [InlineData("肌", MaterialSemanticRole.Skin)]
    [InlineData("素肌", MaterialSemanticRole.Skin)]
    [InlineData("皮肤", MaterialSemanticRole.Skin)]
    [InlineData("皮膚", MaterialSemanticRole.Skin)]
    [InlineData("arm", MaterialSemanticRole.Skin)]
    [InlineData("leg", MaterialSemanticRole.Skin)]
    [InlineData("左眼眶", MaterialSemanticRole.Face)]
    [InlineData("右眼窩", MaterialSemanticRole.Face)]
    [InlineData("左眼皮", MaterialSemanticRole.Face)]
    [InlineData("ＥｙｅＬｉｄ０１", MaterialSemanticRole.Face)]
    [InlineData("eyelids", MaterialSemanticRole.Face)]
    [InlineData("eye_lid.R", MaterialSemanticRole.Face)]
    [InlineData("eye_socket_iris", MaterialSemanticRole.Eye)]
    [InlineData("右眼眶-眼白", MaterialSemanticRole.Eye)]
    [InlineData("眼窩_泪", MaterialSemanticRole.Translucent)]
    [InlineData("ＥＹＥＳＯＣＫＥＴ_L", MaterialSemanticRole.Face)]
    [InlineData("ＷｈｉｔｅＥｙｅｓ", MaterialSemanticRole.Eye)]
    [InlineData("ｱｲﾗｲﾝ", MaterialSemanticRole.Eyelash)]
    [InlineData("ﾂｲﾝﾃｰﾙ", MaterialSemanticRole.Hair)]
    [InlineData("ﾒｶﾞﾈ", MaterialSemanticRole.Body)]
    [InlineData("眼镜腿", MaterialSemanticRole.Body)]
    [InlineData("发０１+", MaterialSemanticRole.Hair)]
    [InlineData("衣2+", MaterialSemanticRole.Cloth)]
    [InlineData("衣++", MaterialSemanticRole.Cloth)]
    [InlineData("耳", MaterialSemanticRole.Face)]
    [InlineData("胴体", MaterialSemanticRole.Skin)]
    [InlineData("腿.002", MaterialSemanticRole.Skin)]
    [InlineData("腿环", MaterialSemanticRole.Cloth)]
    [InlineData("肩带内侧", MaterialSemanticRole.Cloth)]
    [InlineData("戒指", MaterialSemanticRole.Metal)]
    [InlineData("項鍊", MaterialSemanticRole.Metal)]
    [InlineData("项链", MaterialSemanticRole.Metal)]
    [InlineData("戒指宝石", MaterialSemanticRole.Translucent)]
    [InlineData("头发饰品", MaterialSemanticRole.Body)]
    [InlineData("开发", MaterialSemanticRole.Body)]
    [InlineData("耳机", MaterialSemanticRole.Body)]
    [InlineData("外发光", MaterialSemanticRole.Body)]
    [InlineData("发光体", MaterialSemanticRole.Body)]
    [InlineData("沙发01", MaterialSemanticRole.Stage)]
    [InlineData("车身", MaterialSemanticRole.Body)]
    [InlineData("全面", MaterialSemanticRole.Body)]
    [InlineData("左眼镜框", MaterialSemanticRole.Metal)]
    [InlineData("衣柜", MaterialSemanticRole.Stage)]
    [InlineData("表情2+", MaterialSemanticRole.Face)]
    [InlineData("道具表情1", MaterialSemanticRole.Stage)]
    [InlineData("饰品表情1", MaterialSemanticRole.Body)]
    [InlineData("表情面具", MaterialSemanticRole.Body)]
    [InlineData("眼鏡ふち", MaterialSemanticRole.Body)]
    [InlineData("眼窩_瞳孔", MaterialSemanticRole.Eye)]
    [InlineData("EYE_LID_WhiteEye", MaterialSemanticRole.Eye)]
    [InlineData("ＥｙｅＧｌａｓｓｅｓ", MaterialSemanticRole.Body)]
    [InlineData("ﾍｱﾋﾟﾝ", MaterialSemanticRole.Metal)]
    [InlineData("発光", MaterialSemanticRole.Body)]
    public void TruePositiveProtectionMatrix_PreservesAllCoreFacialHairEyeAndSkinMaterials(
        string materialName,
        MaterialSemanticRole expectedRole)
    {
        var coreRole = MaterialSemanticClassifier.Guess(materialName);
        var contractV2Role = RenderingStyleDefinitionBase.GuessV2SemanticRole(materialName);
        var d3dRole = D3D12CharacterMaterialRoleGuess.Guess(materialName);
        var contractV1Role = RenderingStyleDefinitionBase.GuessMaterialRole(materialName);

        Assert.Equal(expectedRole, coreRole);
        Assert.Equal((byte)expectedRole, (byte)contractV2Role);
        Assert.Equal(ToCoarseRole(expectedRole), d3dRole);
        Assert.Equal((int)d3dRole, (int)contractV1Role);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("mat_01")]
    [InlineData("Material.001")]
    [InlineData("材质01")]
    [InlineData("マテリアル1")]
    [InlineData("part_unknown")]
    [InlineData("12345")]
    [InlineData("发射器")]
    [InlineData("开发板")]
    public void AmbiguousOrUnknownNames_FallBackConservativelyToSafeBodyChannel(string materialName)
    {
        Assert.Equal(MaterialSemanticRole.Body, MaterialSemanticClassifier.Guess(materialName));
        Assert.Equal(StyleV2SemanticRole.Body, RenderingStyleDefinitionBase.GuessV2SemanticRole(materialName));
        Assert.Equal(D3D12CharacterMaterialRole.Body, D3D12CharacterMaterialRoleGuess.Guess(materialName));
        Assert.Equal(StyleMaterialRole.Body, RenderingStyleDefinitionBase.GuessMaterialRole(materialName));
    }

    [Fact]
    public void PmxRoleHints_RequireLocalEvidenceAndRemainBelowManualAndStageRoles()
    {
        static PmxMaterial Part(string name, int sphere = 1, int toon = 2, string alias = "",
            PmxSphereMode mode = PmxSphereMode.Multiply, PmxToonMode ramp = PmxToonMode.Common, float alpha = 1f) => new()
        {
            Name = name, EnglishName = alias, Diffuse = new Vector4(Vector3.One, alpha), Specular = Vector3.Zero, SpecularPower = 1,
            Ambient = Vector3.Zero, DrawMode = PmxDrawModeFlags.None, EdgeColor = Vector4.Zero, EdgeSize = 0,
            TextureIndex = 0, SphereTextureIndex = sphere, SphereMode = mode, ToonMode = ramp, ToonTextureIndex = toon,
            Memo = "", FaceVertexCount = 3
        };
        static PmxModel Model(params PmxMaterial[] parts) => new()
        {
            Header = new() { Version = 2, HeaderDataSize = 8, TextEncoding = PmxTextEncoding.Utf8, AdditionalUvCount = 0,
                VertexIndexSize = 1, TextureIndexSize = 1, MaterialIndexSize = 1, BoneIndexSize = 1, MorphIndexSize = 1, RigidBodyIndexSize = 1 },
            Name = "sample", EnglishName = "", Comment = "", EnglishComment = "", Textures = ["atlas.png", "shade.png", "other.png"],
            Faces = Enumerable.Repeat(new PmxTriangle(0, 1, 2), parts.Length).ToArray(), Materials = parts,
            Morphs = [], DisplayFrames = [], RigidBodies = [], Joints = [], SoftBodies = [], Bones = [],
            Vertices = new[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitY }.Select(position => new PmxVertex
            {
                Position = position, Normal = Vector3.UnitZ, Uv = Vector2.Zero, AdditionalUvs = [], WeightType = PmxVertexWeightType.Bdef1,
                BoneIndices = [0, -1, -1, -1], BoneWeights = [1, 0, 0, 0], EdgeScale = 1
            }).ToArray()
        };
        var model = Model(Part("Body.001"), Part("head"), Part("Body", sphere: 2), Part("body", toon: 0),
            Part("body", mode: PmxSphereMode.Add), Part("body", ramp: PmxToonMode.Separate), Part("pants", toon: 0),
            Part("panel"), Part("面", alias: "Face_Mat1"), Part("面"), Part("白目", alias: "Face_Mat1"),
            Part("眼鏡", alias: "Eye"), Part("发", alias: "Hair_Mat1"), Part("body", alias: "armor"));
        MaterialSemanticRole[] expected = [
            MaterialSemanticRole.Skin, MaterialSemanticRole.Face, MaterialSemanticRole.Body, MaterialSemanticRole.Body,
            MaterialSemanticRole.Body, MaterialSemanticRole.Body, MaterialSemanticRole.Cloth, MaterialSemanticRole.Body,
            MaterialSemanticRole.Face, MaterialSemanticRole.Body, MaterialSemanticRole.Eye, MaterialSemanticRole.Body,
            MaterialSemanticRole.Hair, MaterialSemanticRole.Body
        ];
        var surface = PmxOriginalStyleAdapter.FromRestPose(model).Scene;
        foreach (var scene in new[] { PmxSceneAdapter.FromRestPose(model).Snapshot, surface.Snapshot })
        {
            var materials = scene.Materials;
            Assert.Equal(expected, materials.Select(m => MaterialSemanticClassifier.Resolve(m)));
            var flags = new OriginalFrameMaterialFlags(true, true, false);
            Assert.Equal(MaterialSemanticRole.Stage, MaterialSemanticClassifier.Resolve(materials[0], flags with { PhysicalStage = true }));
            Assert.Equal(MaterialSemanticRole.Body, MaterialSemanticClassifier.Resolve(materials[0], flags with { SemanticRole = MaterialSemanticRole.Body }));
            Assert.Equal(MaterialSemanticRole.Skin, MaterialSemanticClassifier.Resolve(materials[0] with { Diffuse = Vector4.One }, flags));
        }
        var frame = new OriginalFrameScene(surface, null, null, D3D12OriginalFrameTests.Options(), PmxOriginalFrameAdapter.FromMaterials(model));
        Assert.Equal(expected, ModernV2SceneAnalyzer.Analyze(frame).Select(m => m.CoreRole));
        // An authored clothing treatment can span several numbered parts. A leg label
        // alone does not imply bare skin, even when one variant has no sphere map.
        SceneSnapshot Imported(params PmxMaterial[] parts) => PmxSceneAdapter.FromRestPose(Model(parts)).Snapshot;
        var dressed = Imported(Part("肌", sphere: -1, ramp: PmxToonMode.Separate),
            Part("腿1", mode: PmxSphereMode.Add, ramp: PmxToonMode.Separate),
            Part("腿2", sphere: -1, ramp: PmxToonMode.Separate),
            Part("上衣", mode: PmxSphereMode.Add, ramp: PmxToonMode.Separate));
        Assert.Equal(MaterialSemanticRole.Skin, MaterialSemanticClassifier.Resolve(dressed.Materials[0]));
        Assert.Equal(MaterialSemanticRole.Body, MaterialSemanticClassifier.Resolve(dressed.Materials[1]));
        Assert.Equal(MaterialSemanticRole.Body, MaterialSemanticClassifier.Resolve(dressed.Materials[2]));
        Assert.Equal(MaterialSemanticRole.Skin, MaterialSemanticClassifier.Resolve(dressed.Materials[1],
            new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Skin }));
        // A translucent overlay can reuse the character's shared sphere and toon.
        // Neither side of that pair can establish bare skin by itself.
        var overlay = Imported(Part("face"), Part("body", alpha: 0.4f));
        Assert.Equal(MaterialSemanticRole.Translucent, MaterialSemanticClassifier.Resolve(overlay.Materials[1]));
        var opaque = overlay.Materials[1] with { Diffuse = Vector4.One };
        Assert.Equal(MaterialSemanticRole.Body, MaterialSemanticClassifier.Resolve(opaque));
        var layered = Imported(Part("face", alpha: 0.4f), Part("body"));
        Assert.Equal(MaterialSemanticRole.Body, MaterialSemanticClassifier.Resolve(layered.Materials[1]));
        var shared = Imported(Part("face"), Part("body"), Part("pants"));
        Assert.Equal(MaterialSemanticRole.Body, MaterialSemanticClassifier.Resolve(shared.Materials[1]));
        var unrelated = PmxSceneAdapter.FromRestPose(Model(Part("body"))).Snapshot;
        Assert.Equal(MaterialSemanticRole.Body, MaterialSemanticClassifier.Resolve(unrelated.Materials[0]));
    }

    [Fact]
    public void CoreAndContractsClassifiers_StayStrictlyInOneToOneParityAcrossAllEdgeCases()
    {
        string?[] corpus =
        [
            null, "", "   ", "mat_01", "Chair", "ArmChair", "BedHead", "HeadBoard", "沙发", "チェア",
            "glasses", "eyeglass_lens", "eyeglass_frame", "eyepatch", "EyeShade", "Eye_Shade",
            "GoldHair", "GoldenHair", "SilverHair", "BronzeHair", "CopperHair", "Hair_Gold", "Silver_Bangs",
            "GoldHairPin", "Gold_Hair_Clip", "SilverHairRing", "Hair_Metal", "HairStick", "Hair_Stick", "hairstick",
            "TwinTail", "Twin_Tail", "TwinTails", "PonyTail", "Pony_Tail", "SideTail", "Side_Tail",
            "TwinTailRibbon", "PonyTailPin", "金髪", "銀髪", "金发", "银发", "前髪", "前髪透", "髪飾り", "髮飾环",
            "EyeLine", "Eye_Line", "EyeLiner", "Eye_Liner", "eyelash", "まつげ", "眉毛", "眉睫",
            "EyeTear", "Eye_Tear", "EyeTears", "eyetear", "眼泪", "眼淚", "涙", "涙目",
            "水", "水面", "水滴", "水晶", "水手服", "水着", "水色スカート", "水色リボン", "水色",
            "水泥墙", "水泥", "排水口", "給水口", "水玉スカート", "防水コート", "出入口",
            "鞋舌", "靴舌", "Shoe_Tongue", "Boot_Tongue", "拉链齿", "拉鍊齒", "Zipper_Teeth", "Weapon_Head", "SpearHead",
            "肌着", "肌色タイツ", "肌色ストッキング", "肌", "素肌", "body_skin",
            "ハイライト", "ガラスハイライト", "宝石ハイライト", "太ももハイライト", "腕ハイライト", "服ハイライト",
            "継ぎ目", "合わせ目", "割れ目", "織り目", "鳩目", "網目", "网眼",
            "眼皮", "眼睑", "眼瞼", "双眼皮", "雙眼皮", "まぶた", "瞼", "顔", "口", "袖口", "领口", "口袋",
            "蕾丝", "蕾絲", "レース", "髪レース", "髮紗", "小物", "lace", "手表", "手錶", "腕時計", "面具", "口罩", "耳机", "耳环"
        ];
        (bool IsStage, float Alpha, bool IsTransparent)[] contexts =
        [
            (false, 1f, false),
            (false, 0.5f, false),
            (false, 1f, true),
            (true, 1f, false),
            (true, 0.5f, true),
        ];

        foreach (string? name in corpus)
        {
            var d3dRole = D3D12CharacterMaterialRoleGuess.Guess(name);
            var contractV1Role = RenderingStyleDefinitionBase.GuessMaterialRole(name);
            Assert.Equal((int)d3dRole, (int)contractV1Role);

            foreach (var (isStage, alpha, isTransparent) in contexts)
            {
                var coreV2 = MaterialSemanticClassifier.Guess(name, isStage, alpha, isTransparent);
                var contractV2 = RenderingStyleDefinitionBase.GuessV2SemanticRole(name, isStage, alpha, isTransparent);
                Assert.True((byte)coreV2 == (byte)contractV2,
                    $"Core/Contracts parity mismatch for '{name}' (stage={isStage}, alpha={alpha}, trans={isTransparent}): Core={coreV2}, Contracts={contractV2}");
            }
        }
    }

    [Fact]
    public void ManualOverrides_AlwaysTakeHighestPriorityAcrossCoreV2DefaultMmdAndAllThreePlugins()
    {
        var objId = Guid.NewGuid();
        var defaultFlags = new OriginalFrameMaterialFlags(true, true, false);
        var presets = TestStylePlugins.AllPresetCatalog;
        var views = TestStylePlugins.AllViewCatalog;

        // 1. OriginalFrameMaterialFlags.SemanticRole overrides any material name (including enum value 0 Body and stage flags).
        var chairMat = MakeMaterial("Chair");
        var hairMat = MakeMaterial("前髪");
        var faceMat = MakeMaterial("顔");
        var explicitHairFlags = defaultFlags with { SemanticRole = MaterialSemanticRole.Hair, PhysicalStage = true };
        Assert.Equal(MaterialSemanticRole.Hair, MaterialSemanticClassifier.Resolve(chairMat, explicitHairFlags));
        Assert.Equal(MaterialSemanticRole.Hair, ModernV2SceneAnalyzer.ResolveSemanticRole(chairMat, explicitHairFlags, null, 0));

        var explicitBodyFlags = defaultFlags with { SemanticRole = MaterialSemanticRole.Body };
        var explicitHairOnlyFlags = defaultFlags with { SemanticRole = MaterialSemanticRole.Hair };
        Assert.Equal(MaterialSemanticRole.Body, MaterialSemanticClassifier.Resolve(hairMat, explicitBodyFlags));
        Assert.Equal(MaterialSemanticRole.Body, ModernV2SceneAnalyzer.ResolveSemanticRole(hairMat, explicitBodyFlags, null, 0));
        Assert.Equal(MaterialSemanticRole.Body, MaterialSemanticClassifier.Resolve(faceMat, explicitBodyFlags));
        Assert.Equal(MaterialSemanticRole.Body, ModernV2SceneAnalyzer.ResolveSemanticRole(faceMat, explicitBodyFlags, null, 0));

        // 2. Production entry D3D12ViewRenderingStyles.Resolve propagates HasExplicitRole=true on BOTH default "mmd" AND all three official style plugins.
        var overrideFrame = MakeMultiMaterialFrame([hairMat, chairMat, faceMat]);
        var conflictingPluginProvider = new StubSemanticRoleOverridePluginProvider(new Dictionary<int, MaterialSemanticRole>
        {
            [0] = MaterialSemanticRole.Hair,
            [1] = MaterialSemanticRole.Stage,
            [2] = MaterialSemanticRole.Metal,
        });
        string[] allStyleIds = ["mmd", "star-rail", "endfield", "wuthering-waves"];
        foreach (string styleId in allStyleIds)
        {
            var binding = new SceneRenderingStyleBinding(objId, new(styleId), ModelRole.Character, 0, 3, true);
            var resolved = D3D12ViewRenderingStyles.Resolve(
                overrideFrame,
                presets,
                [binding],
                [
                    new D3D12ViewCharacterMaterial(objId, 0, D3D12CharacterMaterialRole.Body, ExplicitRole: true),
                    new D3D12ViewCharacterMaterial(objId, 1, D3D12CharacterMaterialRole.Face, ExplicitRole: true),
                ],
                styleCatalog: views);

            Assert.True(resolved.SurfaceStyles.CharacterMaterials[0].HasExplicitRole);
            Assert.Equal(D3D12CharacterMaterialRole.Body, resolved.SurfaceStyles.CharacterMaterials[0].Role);
            Assert.True(resolved.SurfaceStyles.CharacterMaterials[1].HasExplicitRole);
            Assert.Equal(D3D12CharacterMaterialRole.Face, resolved.SurfaceStyles.CharacterMaterials[1].Role);
            Assert.False(resolved.SurfaceStyles.CharacterMaterials[2].HasExplicitRole);

            Assert.Equal(MaterialSemanticRole.Body,
                ModernV2SceneAnalyzer.ResolveSemanticRole(overrideFrame.Surface.Snapshot.Materials[0], defaultFlags, resolved.SurfaceStyles, 0));
            Assert.Equal(MaterialSemanticRole.Face,
                ModernV2SceneAnalyzer.ResolveSemanticRole(overrideFrame.Surface.Snapshot.Materials[1], defaultFlags, resolved.SurfaceStyles, 1));
            Assert.Equal(MaterialSemanticRole.Face,
                ModernV2SceneAnalyzer.ResolveSemanticRole(overrideFrame.Surface.Snapshot.Materials[2], defaultFlags, resolved.SurfaceStyles, 2));

            // 2b. Plugin pd?.Overrides?.SemanticRole NEVER overwrites HasExplicitRole=true or flags.SemanticRole,
            // while still taking effect on non-explicit, non-stage materials.
            Assert.Equal(MaterialSemanticRole.Body,
                ModernV2SceneAnalyzer.ResolveEffectiveSemanticRole(
                    overrideFrame.Surface.Snapshot.Materials[0], defaultFlags, resolved.SurfaceStyles, 0, conflictingPluginProvider, out _));
            Assert.Equal(MaterialSemanticRole.Face,
                ModernV2SceneAnalyzer.ResolveEffectiveSemanticRole(
                    overrideFrame.Surface.Snapshot.Materials[1], defaultFlags, resolved.SurfaceStyles, 1, conflictingPluginProvider, out _));
            Assert.Equal(MaterialSemanticRole.Metal,
                ModernV2SceneAnalyzer.ResolveEffectiveSemanticRole(
                    overrideFrame.Surface.Snapshot.Materials[2], defaultFlags, resolved.SurfaceStyles, 2, conflictingPluginProvider, out _));
            // Independently assert flags.SemanticRole (Body & Hair) blocks plugin overrides on index 2 (HasExplicitRole=false,
            // proven above to be overridden to Metal without flags) as well as with surfaceStyles=null.
            Assert.Equal(MaterialSemanticRole.Body,
                ModernV2SceneAnalyzer.ResolveEffectiveSemanticRole(
                    overrideFrame.Surface.Snapshot.Materials[2], explicitBodyFlags, resolved.SurfaceStyles, 2, conflictingPluginProvider, out _));
            Assert.Equal(MaterialSemanticRole.Hair,
                ModernV2SceneAnalyzer.ResolveEffectiveSemanticRole(
                    overrideFrame.Surface.Snapshot.Materials[2], explicitHairOnlyFlags, resolved.SurfaceStyles, 2, conflictingPluginProvider, out _));
            Assert.Equal(MaterialSemanticRole.Metal,
                ModernV2SceneAnalyzer.ResolveEffectiveSemanticRole(
                    overrideFrame.Surface.Snapshot.Materials[2], defaultFlags, surfaceStyles: null, 2, conflictingPluginProvider, out _));
            Assert.Equal(MaterialSemanticRole.Body,
                ModernV2SceneAnalyzer.ResolveEffectiveSemanticRole(
                    overrideFrame.Surface.Snapshot.Materials[2], explicitBodyFlags, surfaceStyles: null, 2, conflictingPluginProvider, out _));
            Assert.Equal(MaterialSemanticRole.Hair,
                ModernV2SceneAnalyzer.ResolveEffectiveSemanticRole(
                    overrideFrame.Surface.Snapshot.Materials[2], explicitHairOnlyFlags, surfaceStyles: null, 2, conflictingPluginProvider, out _));

            // Also verify real ModernV2PluginStyles returned by Resolve never breaks explicit roles.
            Assert.Equal(MaterialSemanticRole.Body,
                ModernV2SceneAnalyzer.ResolveEffectiveSemanticRole(
                    overrideFrame.Surface.Snapshot.Materials[0], defaultFlags, resolved.SurfaceStyles, 0, resolved.ModernV2PluginStyles, out _));
            Assert.Equal(MaterialSemanticRole.Face,
                ModernV2SceneAnalyzer.ResolveEffectiveSemanticRole(
                    overrideFrame.Surface.Snapshot.Materials[1], defaultFlags, resolved.SurfaceStyles, 1, resolved.ModernV2PluginStyles, out _));
        }

        // Untouched default "mmd" (via Resolve fast path, HasExplicitRole = false) still uses unified MaterialSemanticClassifier.
        var mmdUntouched = D3D12ViewRenderingStyles.Resolve(
            overrideFrame,
            presets,
            [new SceneRenderingStyleBinding(objId, new("mmd"), ModelRole.Character, 0, 3, true)],
            styleCatalog: views);
        Assert.Equal(MaterialSemanticRole.Hair,
            ModernV2SceneAnalyzer.ResolveSemanticRole(overrideFrame.Surface.Snapshot.Materials[0], defaultFlags, mmdUntouched.SurfaceStyles, 0));
        Assert.Equal(MaterialSemanticRole.Stage,
            ModernV2SceneAnalyzer.ResolveSemanticRole(overrideFrame.Surface.Snapshot.Materials[1], defaultFlags, mmdUntouched.SurfaceStyles, 1));

        // 3. BuildFallbackMaterialStyle full truth table (ExplicitRole=true/false x guessMaterialRoles=true/false).
        var fallbackExplicitBody = D3D12ViewRenderingStyles.BuildFallbackMaterialStyle(
            "前髪",
            new D3D12ViewCharacterMaterial(objId, 0, D3D12CharacterMaterialRole.Body, ExplicitRole: true),
            guessMaterialRoles: true);
        Assert.True(fallbackExplicitBody.HasExplicitRole);
        Assert.Equal(D3D12CharacterMaterialRole.Body, fallbackExplicitBody.Role);
        var fallbackExplicitMap = new D3D12SurfaceStyleMap(["custom-fallback"], [fallbackExplicitBody]);
        Assert.Equal(MaterialSemanticRole.Body, ModernV2SceneAnalyzer.ResolveSemanticRole(hairMat, defaultFlags, fallbackExplicitMap, 0));

        var fallbackExplicitFaceGuessingOff = D3D12ViewRenderingStyles.BuildFallbackMaterialStyle(
            "前髪",
            new D3D12ViewCharacterMaterial(objId, 0, D3D12CharacterMaterialRole.Face, ExplicitRole: true),
            guessMaterialRoles: false);
        Assert.True(fallbackExplicitFaceGuessingOff.HasExplicitRole);
        Assert.Equal(D3D12CharacterMaterialRole.Face, fallbackExplicitFaceGuessingOff.Role);
        var fallbackExplicitFaceGuessingOffMap = new D3D12SurfaceStyleMap(["custom-fallback"], [fallbackExplicitFaceGuessingOff]);
        Assert.Equal(MaterialSemanticRole.Face, ModernV2SceneAnalyzer.ResolveSemanticRole(hairMat, defaultFlags, fallbackExplicitFaceGuessingOffMap, 0));

        var fallbackAutoHair = D3D12ViewRenderingStyles.BuildFallbackMaterialStyle(
            "前髪",
            new D3D12ViewCharacterMaterial(objId, 0, D3D12CharacterMaterialRole.Body, ExplicitRole: false),
            guessMaterialRoles: true);
        Assert.False(fallbackAutoHair.HasExplicitRole);
        Assert.Equal(D3D12CharacterMaterialRole.Hair, fallbackAutoHair.Role);

        var fallbackGuessingOff = D3D12ViewRenderingStyles.BuildFallbackMaterialStyle(
            "前髪",
            new D3D12ViewCharacterMaterial(objId, 0, D3D12CharacterMaterialRole.Body, ExplicitRole: false),
            guessMaterialRoles: false);
        Assert.False(fallbackGuessingOff.HasExplicitRole);
        Assert.Equal(D3D12CharacterMaterialRole.Body, fallbackGuessingOff.Role);
        var fallbackGuessingOffMap = new D3D12SurfaceStyleMap(["custom-fallback"], [fallbackGuessingOff]);
        Assert.Equal(MaterialSemanticRole.Body, ModernV2SceneAnalyzer.ResolveSemanticRole(hairMat, defaultFlags, fallbackGuessingOffMap, 0));

        // 4. All three stage flags (PhysicalStage / UseSceneLighting / Continuous GI) are protected from non-explicit StylizedRoles AND plugin Overrides.SemanticRole.
        OriginalFrameMaterialFlags[] stageFlagVariants =
        [
            defaultFlags with { PhysicalStage = true },
            defaultFlags with { UseSceneLighting = true },
            defaultFlags with { GiToonResponseOverride = RayGiToonResponse.Continuous },
        ];
        var coarseHairMap = new D3D12SurfaceStyleMap(["star-rail"]) { StylizedRoles = [D3D12CharacterMaterialRole.Hair] };
        var stageOverridePlugin = new StubSemanticRoleOverridePluginProvider(new Dictionary<int, MaterialSemanticRole> { [0] = MaterialSemanticRole.Face });
        foreach (var stageFlag in stageFlagVariants)
        {
            Assert.Equal(MaterialSemanticRole.Stage, ModernV2SceneAnalyzer.ResolveSemanticRole(hairMat, stageFlag, coarseHairMap, 0));
            Assert.Equal(MaterialSemanticRole.Stage,
                ModernV2SceneAnalyzer.ResolveEffectiveSemanticRole(hairMat, stageFlag, coarseHairMap, 0, stageOverridePlugin, out _));
        }

        // 5. All three official style plugins honor ExplicitRole over name guesses AND propagate GuessMaterialRoles=false into ModernV2.
        IRenderingStyleDefinition[] plugins =
        [
            TestStylePlugins.GetStyle("endfield"),
            TestStylePlugins.GetStyle("star-rail"),
            TestStylePlugins.GetStyle("wuthering-waves"),
        ];
        foreach (var plugin in plugins)
        {
            var explicitOverride = plugin.ClassifyMaterial(new StyleMaterialInspectionContext(
                objId, 0, "前髪", ExplicitRole: StyleMaterialRole.Body, GuessMaterialRoles: true));
            Assert.Equal(StyleMaterialRole.Body, explicitOverride.ResolvedRole);

            var explicitChairAsFace = plugin.ClassifyMaterial(new StyleMaterialInspectionContext(
                objId, 0, "Chair", ExplicitRole: StyleMaterialRole.Face, GuessMaterialRoles: true));
            Assert.Equal(StyleMaterialRole.Face, explicitChairAsFace.ResolvedRole);

            var guessingOff = plugin.ClassifyMaterial(new StyleMaterialInspectionContext(
                objId, 0, "前髪", ExplicitRole: null, GuessMaterialRoles: false));
            Assert.Equal(StyleMaterialRole.Body, guessingOff.ResolvedRole);

            // End-to-end guessMaterialRoles=false via D3D12ViewRenderingStyles.Resolve -> ModernV2SceneAnalyzer.ResolveSemanticRole.
            var resolvedGuessingOff = D3D12ViewRenderingStyles.Resolve(
                overrideFrame,
                presets,
                [new SceneRenderingStyleBinding(objId, new(plugin.StyleId), ModelRole.Character, 0, 3, true)],
                styleCatalog: views,
                guessMaterialRoles: false);
            Assert.Equal(MaterialSemanticRole.Body,
                ModernV2SceneAnalyzer.ResolveSemanticRole(overrideFrame.Surface.Snapshot.Materials[0], defaultFlags, resolvedGuessingOff.SurfaceStyles, 0));
            Assert.Equal(MaterialSemanticRole.Body,
                ModernV2SceneAnalyzer.ResolveSemanticRole(overrideFrame.Surface.Snapshot.Materials[2], defaultFlags, resolvedGuessingOff.SurfaceStyles, 2));

            foreach (string falsePositive in new[] { "Chair", "armchair", "glasses", "hairpin", "HairStick", "沙发", "发饰", "发箍", "眼镜", "眼罩", "袖口", "领口", "口袋", "面具", "水手服", "水着", "眼泪", "EyeTear", "眼鏡", "髪飾り", "チェア", "ソファ" })
            {
                var classified = plugin.ClassifyMaterial(new StyleMaterialInspectionContext(
                    objId, 0, falsePositive, ExplicitRole: null, GuessMaterialRoles: true));
                Assert.Equal(StyleMaterialRole.Body, classified.ResolvedRole);
            }
        }

        // 6. StarRail ModeBody / ModeLightmapRamp conservative fallback & explicit override precedence (including Modern V2 surface contract).
        var starRail = (IModernV2RenderingStyleDefinition)TestStylePlugins.GetStyle("star-rail");
        var srBodyBinding = new StyleMaterialBindingData(starRail.StyleId, "body");
        var srRampBinding = new StyleMaterialBindingData(starRail.StyleId, "lightmap-ramp");
        Assert.Equal(StyleMaterialRole.Body, starRail.ClassifyMaterial(new StyleMaterialInspectionContext(
            objId, 0, "顔", ExplicitRole: null, GuessMaterialRoles: true, Bindings: [srBodyBinding])).ResolvedRole);
        Assert.Equal(StyleMaterialRole.Body, starRail.ClassifyMaterial(new StyleMaterialInspectionContext(
            objId, 0, "顔", ExplicitRole: null, GuessMaterialRoles: true, Bindings: [srRampBinding])).ResolvedRole);
        Assert.Equal(StyleMaterialRole.Hair, starRail.ClassifyMaterial(new StyleMaterialInspectionContext(
            objId, 0, "前髪", ExplicitRole: null, GuessMaterialRoles: true, Bindings: [srBodyBinding])).ResolvedRole);
        // ExplicitRole=Face still wins over ModeBody / ModeLightmapRamp bindings!
        Assert.Equal(StyleMaterialRole.Face, starRail.ClassifyMaterial(new StyleMaterialInspectionContext(
            objId, 0, "顔", ExplicitRole: StyleMaterialRole.Face, GuessMaterialRoles: true, Bindings: [srBodyBinding])).ResolvedRole);
        Assert.Equal(StyleMaterialRole.Face, starRail.ClassifyMaterial(new StyleMaterialInspectionContext(
            objId, 0, "顔", ExplicitRole: StyleMaterialRole.Face, GuessMaterialRoles: true, Bindings: [srRampBinding])).ResolvedRole);

        // StarRail Modern V2 BuildV2MaterialDrawData clamps Face/Eye back to Body when ModeBody / ModeLightmapRamp is active and ResolvedRole is conservatively Body, while preserving Body sub-roles (e.g. Cloth).
        var srBodyTexBinding = new StyleMaterialBindingData(
            starRail.StyleId,
            "body",
            TextureSlots: new Dictionary<string, int> { ["normal"] = 0, ["detail"] = 1, ["mask"] = 2, ["matcap"] = 3 });
        var srConservativeBodyCtx = new StyleDrawContext(
            objId, 0, "顔", StyleMaterialRole.Body, [srBodyTexBinding],
            Vector4.One, Vector3.Zero, 8f, new Vector3(0.4f),
            -1, -1, 0, -1, -1, false,
            -Vector3.UnitZ, Vector3.One, new Vector3(0f, 0f, -3f),
            null, null, null,
            ResolvedTextures:
            [
                new StyleSceneTextureInfo(0, 0, 4, 4),
                new StyleSceneTextureInfo(1, 1, 4, 4),
                new StyleSceneTextureInfo(2, 2, 4, 4),
                new StyleSceneTextureInfo(3, 3, 4, 4),
            ]);
        var clampedContract = starRail.BuildV2MaterialDrawData(srConservativeBodyCtx, StyleV2SemanticRole.Face)!.SurfaceContract;
        Assert.Equal(StyleV2SemanticRole.Body, clampedContract.SemanticRole);
        Assert.Equal(0f, clampedContract.HairOnFaceShadowReceiveStrength);
        Assert.Equal(0f, clampedContract.SphereNormalBlendStrength);
        var preservedClothContract = starRail.BuildV2MaterialDrawData(srConservativeBodyCtx, StyleV2SemanticRole.Cloth)!.SurfaceContract;
        Assert.Equal(StyleV2SemanticRole.Cloth, preservedClothContract.SemanticRole);
    }

    [Fact]
    public void ModernV2RoutingAndDirectionCSurfaceParameters_IsolatePropsAndProtectFacialHairEyePaths()
    {
        // 1. Misclassified-before props/accessories must NOT receive face sphere-normal, hair-on-face, eye-over-hair, or unexpected SSAO shielding.
        var safeNonFacialCases = new (string Name, MaterialSemanticRole ExpectedRole, MaterialSurfaceClass ExpectedSurface)[]
        {
            ("Chair", MaterialSemanticRole.Stage, MaterialSurfaceClass.Stage),
            ("armchair", MaterialSemanticRole.Stage, MaterialSurfaceClass.Stage),
            ("沙发", MaterialSemanticRole.Stage, MaterialSurfaceClass.Stage),
            ("椅子", MaterialSemanticRole.Stage, MaterialSurfaceClass.Stage),
            ("チェア", MaterialSemanticRole.Stage, MaterialSurfaceClass.Stage),
            ("ソファ", MaterialSemanticRole.Stage, MaterialSurfaceClass.Stage),
            ("glasses", MaterialSemanticRole.Body, MaterialSurfaceClass.Default),
            ("眼鏡", MaterialSemanticRole.Body, MaterialSurfaceClass.Default),
            ("眼镜片", MaterialSemanticRole.Translucent, MaterialSurfaceClass.GemGlass),
            ("眼泪", MaterialSemanticRole.Translucent, MaterialSurfaceClass.GemGlass),
            ("EyeTear", MaterialSemanticRole.Translucent, MaterialSurfaceClass.GemGlass),
            ("蕾丝", MaterialSemanticRole.Translucent, MaterialSurfaceClass.LaceSheer),
            ("hairpin", MaterialSemanticRole.Metal, MaterialSurfaceClass.Metal),
            ("HairStick", MaterialSemanticRole.Body, MaterialSurfaceClass.Default),
            ("发饰", MaterialSemanticRole.Body, MaterialSurfaceClass.Metal),
            ("发箍", MaterialSemanticRole.Cloth, MaterialSurfaceClass.Cloth),
            ("发带", MaterialSemanticRole.Cloth, MaterialSurfaceClass.Cloth),
            ("水手服", MaterialSemanticRole.Cloth, MaterialSurfaceClass.Cloth),
            ("水着", MaterialSemanticRole.Cloth, MaterialSurfaceClass.Cloth),
            ("肌着", MaterialSemanticRole.Cloth, MaterialSurfaceClass.Cloth),
            ("袖口", MaterialSemanticRole.Cloth, MaterialSurfaceClass.Cloth),
            ("领口", MaterialSemanticRole.Cloth, MaterialSurfaceClass.Cloth),
            ("口袋", MaterialSemanticRole.Cloth, MaterialSurfaceClass.Cloth),
            ("ポケット", MaterialSemanticRole.Cloth, MaterialSurfaceClass.Cloth),
            ("纽扣", MaterialSemanticRole.Metal, MaterialSurfaceClass.Metal),
            ("手表", MaterialSemanticRole.Metal, MaterialSurfaceClass.Metal),
            ("面具", MaterialSemanticRole.Body, MaterialSurfaceClass.Default),
            ("眼罩", MaterialSemanticRole.Cloth, MaterialSurfaceClass.Cloth),
        };

        var untagged = D3D12CharacterMaterialStyle.Untagged;
        foreach (var (name, expectedRole, expectedSurface) in safeNonFacialCases)
        {
            var mat = MakeMaterial(name);
            var role = MaterialSemanticClassifier.Resolve(mat);
            Assert.Equal(expectedRole, role);

            var surface = MaterialSemanticClassifier.InferSurfaceProperties(mat, role);
            Assert.Equal(expectedSurface, surface.SurfaceClass);

            var semFlags = ModernV2SceneAnalyzer.BuildSemanticFlags(role, isTranslucent: role == MaterialSemanticRole.Translucent);
            Assert.Equal(ModernV2SemanticFlags.None, semFlags & ModernV2SemanticFlags.IsFaceOrEye);
            Assert.Equal(ModernV2SemanticFlags.None, semFlags & ModernV2SemanticFlags.IsHair);
            Assert.NotEqual(ModernV2SemanticFlags.None, semFlags & ModernV2SemanticFlags.AllowContactShadow);
            if (role == MaterialSemanticRole.Translucent)
            {
                Assert.NotEqual(ModernV2SemanticFlags.None, semFlags & ModernV2SemanticFlags.ShieldSsao);
                Assert.Equal(ModernV2SemanticFlags.None, semFlags & ModernV2SemanticFlags.AllowRimLight);
            }
            else
            {
                Assert.Equal(ModernV2SemanticFlags.None, semFlags & ModernV2SemanticFlags.ShieldSsao);
            }

            // Stage light response in V1/D3D12CharacterMaterialStyle must remain body/prop response (0.22), never face (0.04) or eye (0).
            Assert.Equal(0.22f, untagged.StageLightResponse(name));
        }

        // 2. Core facial/eye/hair materials retain their exact Direction C & V2 shader routing flags and PBR parameters.
        var faceProps = MaterialSemanticClassifier.InferSurfaceProperties(MakeMaterial("顔", shininess: 120f), MaterialSemanticRole.Face, hasAddSphereMap: true);
        Assert.Equal(MaterialSurfaceClass.Face, faceProps.SurfaceClass);
        Assert.Equal(0.94f, faceProps.Roughness);
        Assert.Equal(0f, faceProps.SpecularIblWeight);
        Assert.Equal(0.04f, untagged.StageLightResponse("顔"));
        Assert.True(MaterialSemanticClassifier.ReceivesHairOnFaceShadow(MaterialSemanticRole.Face));
        Assert.False(MaterialSemanticClassifier.ReceivesHairOnFaceShadow(MaterialSemanticRole.Body));

        var eyeProps = MaterialSemanticClassifier.InferSurfaceProperties(MakeMaterial("白目", shininess: 120f), MaterialSemanticRole.Eye, hasAddSphereMap: true);
        Assert.Equal(MaterialSurfaceClass.Eye, eyeProps.SurfaceClass);
        Assert.Equal(0.94f, eyeProps.Roughness);
        Assert.Equal(0f, eyeProps.SpecularIblWeight);
        Assert.Equal(0f, untagged.StageLightResponse("白目"));

        var hairProps = MaterialSemanticClassifier.InferSurfaceProperties(MakeMaterial("前髪", shininess: 0f), MaterialSemanticRole.Hair);
        Assert.Equal(MaterialSurfaceClass.Hair, hairProps.SurfaceClass);
        Assert.Equal(0.42f, hairProps.Roughness);
        Assert.Equal(0.72f, hairProps.Anisotropy);
        Assert.True(MaterialSemanticClassifier.CastsHairOnFaceShadow(MaterialSemanticRole.Hair));
        Assert.True(MaterialSemanticClassifier.CastsHairOnFaceShadow(MaterialSemanticClassifier.Guess("GoldHair")));
        Assert.True(MaterialSemanticClassifier.CastsHairOnFaceShadow(MaterialSemanticClassifier.Guess("TwinTail")));

        var faceFlags = ModernV2SceneAnalyzer.BuildSemanticFlags(MaterialSemanticRole.Face, isTranslucent: false);
        Assert.NotEqual(ModernV2SemanticFlags.None, faceFlags & ModernV2SemanticFlags.IsFaceOrEye);
        Assert.NotEqual(ModernV2SemanticFlags.None, faceFlags & ModernV2SemanticFlags.ShieldSsao);
        Assert.Equal(ModernV2SemanticFlags.None, faceFlags & ModernV2SemanticFlags.AllowContactShadow);

        var browFlags = ModernV2SceneAnalyzer.BuildSemanticFlags(MaterialSemanticRole.Eyebrow, isTranslucent: false);
        Assert.NotEqual(ModernV2SemanticFlags.None, browFlags & ModernV2SemanticFlags.IsFaceOrEye);
        Assert.NotEqual(ModernV2SemanticFlags.None, browFlags & ModernV2SemanticFlags.ShieldSsao);
        Assert.Equal(ModernV2SemanticFlags.None, browFlags & ModernV2SemanticFlags.AllowRimLight);
        Assert.True(MaterialSemanticClassifier.ParticipatesInEyeOverHairStencil(MaterialSemanticRole.Eyebrow));
        Assert.True(MaterialSemanticClassifier.ParticipatesInEyeOverHairStencil(MaterialSemanticRole.Eyelash));
        Assert.True(MaterialSemanticClassifier.ParticipatesInEyeOverHairStencil(MaterialSemanticClassifier.Guess("EyeLine")));
        Assert.False(MaterialSemanticClassifier.ParticipatesInEyeOverHairStencil(MaterialSemanticRole.Eye));

        // 3. Verify V2 surface contracts from all 3 official style plugins on a full role set (Chair / 袖口 / 顔 / 白目 / 眉毛 / 睫毛 / EyeLine / 前髪).
        (IModernV2RenderingStyleDefinition Plugin, float FaceRim, float BodyRim)[] v2Plugins =
        [
            ((IModernV2RenderingStyleDefinition)TestStylePlugins.GetStyle("endfield"), 0.40f, 1.00f),
            ((IModernV2RenderingStyleDefinition)TestStylePlugins.GetStyle("star-rail"), 0.35f, 0.85f),
            ((IModernV2RenderingStyleDefinition)TestStylePlugins.GetStyle("wuthering-waves"), 0.25f, 0.65f),
        ];
        var objId = Guid.NewGuid();
        foreach (var (plugin, expectedFaceRim, expectedBodyRim) in v2Plugins)
        {
            StyleDrawContext MakeCtx(string matName)
            {
                var role = plugin.ClassifyMaterial(new StyleMaterialInspectionContext(objId, 0, matName, null, true)).ResolvedRole;
                return new StyleDrawContext(
                    objId, 0, matName, role, [],
                    Vector4.One, Vector3.Zero, 8f, new Vector3(0.4f),
                    -1, -1, 0, -1, -1, false,
                    -Vector3.UnitZ, Vector3.One, new Vector3(0f, 0f, -3f),
                    null, null, null);
            }

            var chairRole = MaterialSemanticClassifier.Guess("Chair");
            var chairContract = plugin.BuildV2MaterialDrawData(MakeCtx("Chair"), (StyleV2SemanticRole)(byte)chairRole)!.SurfaceContract;
            Assert.Equal(StyleV2SemanticRole.Stage, chairContract.SemanticRole);
            Assert.Equal(0f, chairContract.HairOnFaceShadowReceiveStrength);
            Assert.Equal(0f, chairContract.SphereNormalBlendStrength);
            Assert.Equal(0f, chairContract.RimMaskWeight);
            Assert.Equal(1f, chairContract.SsaoMaskWeight);
            Assert.False(chairContract.EnableEyeOverHairStencil);

            var cuffRole = MaterialSemanticClassifier.Guess("袖口");
            var cuffContract = plugin.BuildV2MaterialDrawData(MakeCtx("袖口"), (StyleV2SemanticRole)(byte)cuffRole)!.SurfaceContract;
            Assert.Equal(StyleV2SemanticRole.Cloth, cuffContract.SemanticRole);
            Assert.Equal(0f, cuffContract.HairOnFaceShadowReceiveStrength);
            Assert.Equal(0f, cuffContract.SphereNormalBlendStrength);
            Assert.Equal(expectedBodyRim, cuffContract.RimMaskWeight);
            Assert.Equal(0.75f, cuffContract.SsaoMaskWeight);
            Assert.False(cuffContract.EnableEyeOverHairStencil);

            var faceRole = MaterialSemanticClassifier.Guess("顔");
            var faceContract = plugin.BuildV2MaterialDrawData(MakeCtx("顔"), (StyleV2SemanticRole)(byte)faceRole)!.SurfaceContract;
            Assert.Equal(StyleV2SemanticRole.Face, faceContract.SemanticRole);
            Assert.Equal(1f, faceContract.HairOnFaceShadowReceiveStrength);
            Assert.Equal(0.94f, faceContract.SphereNormalBlendStrength);
            Assert.Equal(expectedFaceRim, faceContract.RimMaskWeight);
            Assert.Equal(0f, faceContract.SsaoMaskWeight);
            Assert.False(faceContract.EnableEyeOverHairStencil);

            var eyeRole = MaterialSemanticClassifier.Guess("白目");
            var eyeContract = plugin.BuildV2MaterialDrawData(MakeCtx("白目"), (StyleV2SemanticRole)(byte)eyeRole)!.SurfaceContract;
            Assert.Equal(StyleV2SemanticRole.Eye, eyeContract.SemanticRole);
            Assert.Equal(0f, eyeContract.HairOnFaceShadowReceiveStrength);
            Assert.Equal(0f, eyeContract.SphereNormalBlendStrength);
            Assert.Equal(0f, eyeContract.RimMaskWeight);
            Assert.Equal(0f, eyeContract.SsaoMaskWeight);
            Assert.False(eyeContract.EnableEyeOverHairStencil);

            var browRole = MaterialSemanticClassifier.Guess("眉毛");
            var browContract = plugin.BuildV2MaterialDrawData(MakeCtx("眉毛"), (StyleV2SemanticRole)(byte)browRole)!.SurfaceContract;
            Assert.Equal(StyleV2SemanticRole.Eyebrow, browContract.SemanticRole);
            Assert.Equal(0f, browContract.HairOnFaceShadowReceiveStrength);
            Assert.Equal(0f, browContract.SphereNormalBlendStrength);
            Assert.Equal(0f, browContract.RimMaskWeight);
            Assert.Equal(0f, browContract.SsaoMaskWeight);
            Assert.True(browContract.EnableEyeOverHairStencil);

            foreach (string lashName in new[] { "睫毛", "EyeLine" })
            {
                var lashRole = MaterialSemanticClassifier.Guess(lashName);
                var lashContract = plugin.BuildV2MaterialDrawData(MakeCtx(lashName), (StyleV2SemanticRole)(byte)lashRole)!.SurfaceContract;
                Assert.Equal(StyleV2SemanticRole.Eyelash, lashContract.SemanticRole);
                Assert.Equal(0f, lashContract.HairOnFaceShadowReceiveStrength);
                Assert.Equal(0f, lashContract.SphereNormalBlendStrength);
                Assert.Equal(0f, lashContract.RimMaskWeight);
                Assert.Equal(0f, lashContract.SsaoMaskWeight);
                Assert.True(lashContract.EnableEyeOverHairStencil);
            }

            var hairRole = MaterialSemanticClassifier.Guess("前髪");
            var hairContract = plugin.BuildV2MaterialDrawData(MakeCtx("前髪"), (StyleV2SemanticRole)(byte)hairRole)!.SurfaceContract;
            Assert.Equal(StyleV2SemanticRole.Hair, hairContract.SemanticRole);
            Assert.Equal(0f, hairContract.HairOnFaceShadowReceiveStrength);
            Assert.Equal(0f, hairContract.SphereNormalBlendStrength);
            Assert.Equal(expectedBodyRim, hairContract.RimMaskWeight);
            Assert.Equal(0.55f, hairContract.SsaoMaskWeight);
            Assert.False(hairContract.EnableEyeOverHairStencil);
        }
    }

    [Fact]
    public void ModernV2SceneAnalyzerAnalyze_EndToEndNonGpuSceneRoutesRolesOutlineAoRimAndExplicitOverrides()
    {
        var objId = Guid.NewGuid();
        var defaultFlag = new OriginalFrameMaterialFlags(true, true, false);
        SceneMaterial[] mats =
        [
            MakeMaterial("Chair"),
            MakeMaterial("袖口"),
            MakeMaterial("水手服"),
            MakeMaterial("眼镜片"),
            MakeMaterial("眼泪"),
            MakeMaterial("顔"),
            MakeMaterial("白目"),
            MakeMaterial("眉毛"),
            MakeMaterial("EyeLine"),
            MakeMaterial("GoldHair"),
            MakeMaterial("前髪"), // explicit Body override
            MakeMaterial("前髪"), // physical stage flag
        ];
        OriginalFrameMaterialFlags[] flags =
        [
            defaultFlag, defaultFlag, defaultFlag, defaultFlag, defaultFlag, defaultFlag,
            defaultFlag, defaultFlag, defaultFlag, defaultFlag, defaultFlag,
            defaultFlag with { PhysicalStage = true },
        ];
        var frame = MakeMultiMaterialFrame(mats, flags, includeOutline: true);
        var resolved = D3D12ViewRenderingStyles.Resolve(
            frame,
            TestStylePlugins.AllPresetCatalog,
            [new SceneRenderingStyleBinding(objId, new("star-rail"), ModelRole.Character, 0, mats.Length, true)],
            [new D3D12ViewCharacterMaterial(objId, 10, D3D12CharacterMaterialRole.Body, ExplicitRole: true)],
            styleCatalog: TestStylePlugins.AllViewCatalog);

        var analyzed = ModernV2SceneAnalyzer.Analyze(resolved.Scene, resolved.SurfaceStyles, resolved.ModernV2PluginStyles);
        Assert.Equal(mats.Length, analyzed.Count);

        // 0: Chair -> Stage, no rim, AO=1, eligible for outline
        Assert.Equal(MaterialSemanticRole.Stage, analyzed[0].CoreRole);
        Assert.True(analyzed[0].IsStage);
        Assert.False(analyzed[0].IsTranslucent);
        Assert.Equal(ModernV2SemanticFlags.None, analyzed[0].SemanticFlags & ModernV2SemanticFlags.AllowRimLight);
        Assert.Equal(1f, analyzed[0].AoWeight);
        Assert.True(analyzed[0].EligibleForOutline);

        // 1 & 2: 袖口 / 水手服 -> Cloth, rim allowed, AO=0.75, opaque & outline eligible
        foreach (int idx in new[] { 1, 2 })
        {
            Assert.Equal(MaterialSemanticRole.Cloth, analyzed[idx].CoreRole);
            Assert.False(analyzed[idx].IsTranslucent);
            Assert.NotEqual(ModernV2SemanticFlags.None, analyzed[idx].SemanticFlags & ModernV2SemanticFlags.AllowRimLight);
            Assert.Equal(ModernV2SemanticFlags.None, analyzed[idx].SemanticFlags & ModernV2SemanticFlags.ShieldSsao);
            Assert.Equal(0.75f, analyzed[idx].AoWeight);
            Assert.True(analyzed[idx].EligibleForOutline);
        }

        // 3 & 4: 眼镜片 / 眼泪 -> Translucent, GemGlass, ShieldSsao, no rim, no outline
        foreach (int idx in new[] { 3, 4 })
        {
            Assert.Equal(MaterialSemanticRole.Translucent, analyzed[idx].CoreRole);
            Assert.Equal(MaterialSurfaceClass.GemGlass, analyzed[idx].SurfacePbr.SurfaceClass);
            Assert.True(analyzed[idx].IsTranslucent);
            Assert.False(analyzed[idx].EligibleForOutline);
            Assert.Equal(ModernV2SemanticFlags.None, analyzed[idx].SemanticFlags & ModernV2SemanticFlags.AllowRimLight);
            Assert.NotEqual(ModernV2SemanticFlags.None, analyzed[idx].SemanticFlags & ModernV2SemanticFlags.ShieldSsao);
        }

        // 5: 顔 -> Face, AO=0 + ShieldSsao, no outline, rim allowed (star-rail face rim=0.35)
        Assert.Equal(MaterialSemanticRole.Face, analyzed[5].CoreRole);
        Assert.True(analyzed[5].IsFace);
        Assert.False(analyzed[5].EligibleForOutline);
        Assert.Equal(0f, analyzed[5].AoWeight);
        Assert.NotEqual(ModernV2SemanticFlags.None, analyzed[5].SemanticFlags & ModernV2SemanticFlags.ShieldSsao);
        Assert.NotEqual(ModernV2SemanticFlags.None, analyzed[5].SemanticFlags & ModernV2SemanticFlags.AllowRimLight);

        // 6: 白目 -> Eye, not eye-over-hair, AO=0, no rim, no outline
        Assert.Equal(MaterialSemanticRole.Eye, analyzed[6].CoreRole);
        Assert.False(analyzed[6].IsEyeOverHair);
        Assert.False(analyzed[6].EligibleForOutline);
        Assert.Equal(0f, analyzed[6].AoWeight);
        Assert.Equal(ModernV2SemanticFlags.None, analyzed[6].SemanticFlags & ModernV2SemanticFlags.AllowRimLight);

        // 7 & 8: 眉毛 / EyeLine -> Eyebrow/Eyelash, eye-over-hair stencil enabled, AO=0, no rim, no outline
        Assert.Equal(MaterialSemanticRole.Eyebrow, analyzed[7].CoreRole);
        Assert.Equal(MaterialSemanticRole.Eyelash, analyzed[8].CoreRole);
        foreach (int idx in new[] { 7, 8 })
        {
            Assert.True(analyzed[idx].IsEyeOverHair);
            Assert.False(analyzed[idx].EligibleForOutline);
            Assert.Equal(0f, analyzed[idx].AoWeight);
            Assert.Equal(ModernV2SemanticFlags.None, analyzed[idx].SemanticFlags & ModernV2SemanticFlags.AllowRimLight);
        }

        // 9: GoldHair -> Hair, casts hair-on-face shadow, AO=0.55, rim allowed, outline eligible
        Assert.Equal(MaterialSemanticRole.Hair, analyzed[9].CoreRole);
        Assert.True(analyzed[9].IsHair);
        Assert.Equal(0.55f, analyzed[9].AoWeight);
        Assert.NotEqual(ModernV2SemanticFlags.None, analyzed[9].SemanticFlags & ModernV2SemanticFlags.AllowRimLight);
        Assert.True(analyzed[9].EligibleForOutline);

        // 10: 前髪 with explicit Body -> stays Body (not Hair), outline eligible, AO=0.75
        Assert.Equal(MaterialSemanticRole.Body, analyzed[10].CoreRole);
        Assert.False(analyzed[10].IsHair);
        Assert.Equal(0.75f, analyzed[10].AoWeight);
        Assert.True(analyzed[10].EligibleForOutline);

        // 11: 前髪 with PhysicalStage=true -> stays Stage, no rim, AO=1
        Assert.Equal(MaterialSemanticRole.Stage, analyzed[11].CoreRole);
        Assert.True(analyzed[11].IsStage);
        Assert.Equal(1f, analyzed[11].AoWeight);
        Assert.Equal(ModernV2SemanticFlags.None, analyzed[11].SemanticFlags & ModernV2SemanticFlags.AllowRimLight);
    }

    [Fact]
    public void TransparencyRouting_RespectsTranslucentEyewearAndPreservesOpaqueProps()
    {
        SceneVertex[] verts =
        [
            new(new(-1, -1, 0), -Vector3.UnitZ, Vector2.Zero),
            new(new( 1, -1, 0), -Vector3.UnitZ, Vector2.UnitX),
            new(new( 1,  1, 0), -Vector3.UnitZ, Vector2.One),
            new(new(-1,  1, 0), -Vector3.UnitZ, Vector2.UnitY),
        ];
        uint[] indices =
        [
            0, 2, 1, 0, 3, 2,
            0, 2, 1, 0, 3, 2,
            0, 2, 1, 0, 3, 2,
            0, 2, 1, 0, 3, 2,
        ];
        var mats = new[]
        {
            MakeMaterial("Chair", alpha: 1f) with { StartIndex = 0, IndexCount = 6 },
            MakeMaterial("眼镜片", alpha: 1f) with { StartIndex = 6, IndexCount = 6 },
            MakeMaterial("袖口", alpha: 1f) with { StartIndex = 12, IndexCount = 6 },
            MakeMaterial("发饰", alpha: 0.5f) with { StartIndex = 18, IndexCount = 6 },
        };
        var snap = new SceneSnapshot(verts, indices, mats);
        var bindings = Enumerable.Repeat(new OriginalStyleMaterialBinding(new Vector3(0.2f)), mats.Length).ToArray();
        var flags = Enumerable.Repeat(new OriginalFrameMaterialFlags(true, true, false), mats.Length).ToArray();
        var frame = new OriginalFrameScene(
            new OriginalStyleScene(snap, bindings, new OriginalStyleProfile(Vector3.One, Vector3.One, Matrix4x4.Identity, OriginalTextureSampling.LinearClamp)),
            null, null, null, flags);

        Assert.False(OriginalStyleHelpers.ClassifyMaterialSurface(frame, 0, MaterialSemanticClassifier.Resolve(mats[0])).IsTranslucent);
        Assert.True(OriginalStyleHelpers.ClassifyMaterialSurface(frame, 1, MaterialSemanticClassifier.Resolve(mats[1])).IsTranslucent);
        Assert.False(OriginalStyleHelpers.ClassifyMaterialSurface(frame, 2, MaterialSemanticClassifier.Resolve(mats[2])).IsTranslucent);
        Assert.True(OriginalStyleHelpers.ClassifyMaterialSurface(frame, 3, MaterialSemanticClassifier.Resolve(mats[3])).IsTranslucent);
    }
}
