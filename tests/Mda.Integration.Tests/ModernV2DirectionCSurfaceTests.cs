// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class ModernV2DirectionCSurfaceTests
{
    private static SceneMaterial MakeMat(
        string name,
        float alpha = 1f,
        Vector3? specular = null,
        float shininess = 0f) =>
        new(name, 0, 3, new Vector4(1f, 1f, 1f, alpha), specular ?? Vector3.Zero, Vector3.Zero, shininess);

    [Fact]
    public void MaterialSurfaceClassEnumHasExpectedStableValues()
    {
        var values = Enum.GetValues<MaterialSurfaceClass>();
        Assert.Equal(12, values.Length);
        Assert.Equal(0, (byte)MaterialSurfaceClass.Default);
        Assert.Equal(1, (byte)MaterialSurfaceClass.Face);
        Assert.Equal(2, (byte)MaterialSurfaceClass.Eye);
        Assert.Equal(3, (byte)MaterialSurfaceClass.Hair);
        Assert.Equal(4, (byte)MaterialSurfaceClass.Skin);
        Assert.Equal(5, (byte)MaterialSurfaceClass.Cloth);
        Assert.Equal(6, (byte)MaterialSurfaceClass.Leather);
        Assert.Equal(7, (byte)MaterialSurfaceClass.SilkSatin);
        Assert.Equal(8, (byte)MaterialSurfaceClass.LaceSheer);
        Assert.Equal(9, (byte)MaterialSurfaceClass.Metal);
        Assert.Equal(10, (byte)MaterialSurfaceClass.GemGlass);
        Assert.Equal(11, (byte)MaterialSurfaceClass.Stage);
    }

    [Theory]
    [InlineData("stage_floor", MaterialSemanticRole.Stage, MaterialSurfaceClass.Stage)]
    [InlineData("face_skin", MaterialSemanticRole.Face, MaterialSurfaceClass.Face)]
    [InlineData("LeftEye", MaterialSemanticRole.Eye, MaterialSurfaceClass.Eye)]
    [InlineData("eyebrow", MaterialSemanticRole.Eyebrow, MaterialSurfaceClass.Eye)]
    [InlineData("まつげ", MaterialSemanticRole.Eyelash, MaterialSurfaceClass.Eye)]
    [InlineData("front_hair", MaterialSemanticRole.Hair, MaterialSurfaceClass.Hair)]
    [InlineData("body_skin", MaterialSemanticRole.Skin, MaterialSurfaceClass.Skin)]
    [InlineData("hair_metal", MaterialSemanticRole.Metal, MaterialSurfaceClass.Metal)]
    public void ClassifySurfaceClassMapsDirectRolesDeterministically(
        string name,
        MaterialSemanticRole role,
        MaterialSurfaceClass expected)
    {
        var mat = MakeMat(name);
        Assert.Equal(expected, MaterialSemanticClassifier.ClassifySurfaceClass(mat, role));
    }

    [Theory]
    // Leather
    [InlineData("leather_belt", MaterialSurfaceClass.Leather)]
    [InlineData("LongBoots", MaterialSurfaceClass.Leather)]
    [InlineData("shoes", MaterialSurfaceClass.Leather)]
    [InlineData("heels", MaterialSurfaceClass.Leather)]
    [InlineData("gloves", MaterialSurfaceClass.Leather)]
    [InlineData("harness_strap", MaterialSurfaceClass.Leather)]
    [InlineData("皮靴", MaterialSurfaceClass.Leather)]
    [InlineData("革靴", MaterialSurfaceClass.Leather)]
    [InlineData("靴", MaterialSurfaceClass.Leather)]
    [InlineData("ベルト", MaterialSurfaceClass.Leather)]
    [InlineData("ブーツ", MaterialSurfaceClass.Leather)]
    // SilkSatin
    [InlineData("silk_dress", MaterialSurfaceClass.SilkSatin)]
    [InlineData("SatinTrim", MaterialSurfaceClass.SilkSatin)]
    [InlineData("velvet_cape", MaterialSurfaceClass.SilkSatin)]
    [InlineData("stockings", MaterialSurfaceClass.SilkSatin)]
    [InlineData("tights", MaterialSurfaceClass.SilkSatin)]
    [InlineData("hair_ribbon", MaterialSurfaceClass.SilkSatin)]
    [InlineData("necktie", MaterialSurfaceClass.SilkSatin)]
    [InlineData("scarf", MaterialSurfaceClass.SilkSatin)]
    [InlineData("丝绸", MaterialSurfaceClass.SilkSatin)]
    [InlineData("丝袜", MaterialSurfaceClass.SilkSatin)]
    [InlineData("サテン", MaterialSurfaceClass.SilkSatin)]
    [InlineData("リボン", MaterialSurfaceClass.SilkSatin)]
    [InlineData("タイツ", MaterialSurfaceClass.SilkSatin)]
    [InlineData("ニーソ", MaterialSurfaceClass.SilkSatin)]
    // LaceSheer
    [InlineData("lace_frill", MaterialSurfaceClass.LaceSheer)]
    [InlineData("organza_skirt", MaterialSurfaceClass.LaceSheer)]
    [InlineData("tulle", MaterialSurfaceClass.LaceSheer)]
    [InlineData("chiffon", MaterialSurfaceClass.LaceSheer)]
    [InlineData("veil", MaterialSurfaceClass.LaceSheer)]
    [InlineData("fishnet_stockings", MaterialSurfaceClass.LaceSheer)]
    [InlineData("網目", MaterialSurfaceClass.LaceSheer)]
    [InlineData("蕾丝", MaterialSurfaceClass.LaceSheer)]
    [InlineData("薄纱", MaterialSurfaceClass.LaceSheer)]
    [InlineData("レース", MaterialSurfaceClass.LaceSheer)]
    [InlineData("レース靴下", MaterialSurfaceClass.LaceSheer)]
    // GemGlass
    [InlineData("crystal_pendant", MaterialSurfaceClass.GemGlass)]
    [InlineData("eyeglass_lens", MaterialSurfaceClass.GemGlass)]
    [InlineData("glass_window", MaterialSurfaceClass.GemGlass)]
    [InlineData("pearl_bead", MaterialSurfaceClass.GemGlass)]
    [InlineData("宝石", MaterialSurfaceClass.GemGlass)]
    [InlineData("水晶", MaterialSurfaceClass.GemGlass)]
    [InlineData("鏡片", MaterialSurfaceClass.GemGlass)]
    [InlineData("ガラス", MaterialSurfaceClass.GemGlass)]
    // Precedence and false-positive guards
    [InlineData("satin_gloves", MaterialSurfaceClass.SilkSatin)]
    [InlineData("leather_ribbon", MaterialSurfaceClass.Leather)]
    [InlineData("dress", MaterialSurfaceClass.Cloth)]
    [InlineData("袖口", MaterialSurfaceClass.Cloth)]
    [InlineData("靴下", MaterialSurfaceClass.Cloth)]
    [InlineData("白い靴下", MaterialSurfaceClass.Cloth)]
    [InlineData("surface", MaterialSurfaceClass.Default)]
    [InlineData("eyeglass", MaterialSurfaceClass.Default)]
    [InlineData("eyeglass_frame", MaterialSurfaceClass.Metal)]
    // Real PMX Traditional/Simplified Chinese material names
    [InlineData("飄帶", MaterialSurfaceClass.SilkSatin)]
    [InlineData("飘带", MaterialSurfaceClass.SilkSatin)]
    [InlineData("後擺", MaterialSurfaceClass.SilkSatin)]
    [InlineData("后摆", MaterialSurfaceClass.SilkSatin)]
    [InlineData("上衣", MaterialSurfaceClass.SilkSatin)]
    [InlineData("礼服", MaterialSurfaceClass.SilkSatin)]
    [InlineData("禮服", MaterialSurfaceClass.SilkSatin)]
    [InlineData("蝴蝶結", MaterialSurfaceClass.SilkSatin)]
    [InlineData("领结", MaterialSurfaceClass.SilkSatin)]
    [InlineData("披肩", MaterialSurfaceClass.SilkSatin)]
    [InlineData("腿環", MaterialSurfaceClass.Leather)]
    [InlineData("腿环", MaterialSurfaceClass.Leather)]
    [InlineData("內著", MaterialSurfaceClass.Leather)]
    [InlineData("内着", MaterialSurfaceClass.Leather)]
    [InlineData("鞋", MaterialSurfaceClass.Leather)]
    [InlineData("手套", MaterialSurfaceClass.Leather)]
    [InlineData("護腕", MaterialSurfaceClass.Leather)]
    [InlineData("护腕", MaterialSurfaceClass.Leather)]
    [InlineData("腕带", MaterialSurfaceClass.Leather)]
    [InlineData("腕帶", MaterialSurfaceClass.Leather)]
    [InlineData("紧身", MaterialSurfaceClass.Leather)]
    [InlineData("後結透", MaterialSurfaceClass.LaceSheer)]
    [InlineData("衣後紗", MaterialSurfaceClass.LaceSheer)]
    [InlineData("袖透", MaterialSurfaceClass.LaceSheer)]
    [InlineData("后纱带", MaterialSurfaceClass.LaceSheer)]
    [InlineData("发饰纱", MaterialSurfaceClass.LaceSheer)]
    [InlineData("發飾紗", MaterialSurfaceClass.LaceSheer)]
    [InlineData("頭紗", MaterialSurfaceClass.LaceSheer)]
    [InlineData("网袜", MaterialSurfaceClass.LaceSheer)]
    [InlineData("戒指", MaterialSurfaceClass.Metal)]
    [InlineData("裙链", MaterialSurfaceClass.Metal)]
    [InlineData("裙鏈", MaterialSurfaceClass.Metal)]
    [InlineData("耳环星环", MaterialSurfaceClass.Metal)]
    [InlineData("发饰", MaterialSurfaceClass.Metal)]
    [InlineData("髮飾", MaterialSurfaceClass.Metal)]
    [InlineData("头饰", MaterialSurfaceClass.Metal)]
    [InlineData("衣饰", MaterialSurfaceClass.Metal)]
    [InlineData("徽章", MaterialSurfaceClass.Metal)]
    [InlineData("胸針", MaterialSurfaceClass.Metal)]
    [InlineData("衣饰花", MaterialSurfaceClass.Cloth)]
    [InlineData("珍珠", MaterialSurfaceClass.GemGlass)]
    [InlineData("钻饰", MaterialSurfaceClass.GemGlass)]
    public void ClassifySurfaceClassRefinesClothAndBodyWithCompoundAwareness(
        string name,
        MaterialSurfaceClass expected)
    {
        var mat = MakeMat(name);
        var role = MaterialSemanticClassifier.Resolve(mat);
        Assert.Equal(expected, MaterialSemanticClassifier.ClassifySurfaceClass(mat, role));
    }

    [Theory]
    [InlineData("皮肤_alpha")]
    [InlineData("皮膚_alpha")]
    [InlineData("skin_alpha")]
    [InlineData("肌_半透明")]
    public void CoverageOnSkinRetainsTheSkinProfile(string name)
    {
        var material = MakeMat(name, alpha: 0.5f, specular: Vector3.One, shininess: 64f);
        var role = MaterialSemanticClassifier.Resolve(material);
        Assert.Equal(MaterialSemanticRole.Translucent, role);
        var surface = MaterialSemanticClassifier.InferSurfaceProperties(material, role);
        Assert.Equal(MaterialSurfaceClass.Skin, surface.SurfaceClass);
        Assert.Equal(0f, surface.ClearCoat);
        Assert.Equal(MaterialSemanticClassifier.InferSurfaceProperties(material, MaterialSemanticRole.Skin), surface);
    }

    [Fact]
    public void ClassifySurfaceClassRefinesTranslucentByEyewearVsFabric()
    {
        var sheerAlpha = MakeMat("skirt_alpha", alpha: 0.5f);
        Assert.Equal(
            MaterialSurfaceClass.LaceSheer,
            MaterialSemanticClassifier.ClassifySurfaceClass(sheerAlpha, MaterialSemanticClassifier.Resolve(sheerAlpha)));

        var eyewear = MakeMat("眼鏡");
        var eyewearAlpha = MakeMat("眼鏡", alpha: 0.4f);
        Assert.Equal(MaterialSurfaceClass.Default,
            MaterialSemanticClassifier.InferSurfaceProperties(eyewear, MaterialSemanticClassifier.Resolve(eyewear)).SurfaceClass);
        var eyewearRole = MaterialSemanticClassifier.Resolve(eyewearAlpha);
        Assert.Equal(MaterialSemanticRole.Translucent, eyewearRole);
        Assert.Equal(
            MaterialSurfaceClass.GemGlass,
            MaterialSemanticClassifier.ClassifySurfaceClass(eyewearAlpha, eyewearRole));
    }

    [Theory]
    [InlineData("透明眼镜", 1f)]
    [InlineData("透明眼鏡", 1f)]
    [InlineData("透明眼镜", 0.4f)]
    [InlineData("透明眼鏡", 0.4f)]
    public void TransparentEyewearTakesPrecedenceOverSheerFabric(string name, float alpha)
    {
        var material = MakeMat(name, alpha);
        var role = MaterialSemanticClassifier.Resolve(material);
        Assert.Equal(MaterialSemanticRole.Translucent, role);
        Assert.Equal(MaterialSurfaceClass.GemGlass, MaterialSemanticClassifier.InferSurfaceProperties(material, role).SurfaceClass);
    }

    [Theory]
    [InlineData("receiver", 1f, MaterialSurfaceClass.Default)]
    [InlineData("acrylic", 64f, MaterialSurfaceClass.Default)]
    [InlineData("plastic", 1f, MaterialSurfaceClass.Default)]
    [InlineData("metal_glasses", 1f, MaterialSurfaceClass.Metal)]
    [InlineData("", 64f, MaterialSurfaceClass.Default)]
    [InlineData("hair_band", 64f, MaterialSurfaceClass.Cloth)]
    public void CoverageAloneDoesNotChangePhysicalSurface(string name, float shininess, MaterialSurfaceClass expectedClass)
    {
        var textured = MakeMat(name, shininess: shininess) with { DiffuseTexture = 0 };
        var reference = MaterialSemanticClassifier.InferSurfaceProperties(textured, MaterialSemanticClassifier.Resolve(textured));
        Assert.Equal(expectedClass, reference.SurfaceClass);
        Assert.Equal(0f, reference.Translucency);

        foreach (float alpha in new[] { 0.98f, 128 / 255f, 0f })
        {
            var faded = MakeMat(name, alpha, shininess: shininess);
            var role = MaterialSemanticClassifier.Resolve(faded);
            Assert.Equal(MaterialSemanticRole.Translucent, role);
            Assert.Equal(expectedClass, MaterialSemanticClassifier.ClassifySurfaceClass(faded, role));
            Assert.Equal(reference, MaterialSemanticClassifier.InferSurfaceProperties(faded, role));
        }
    }

    [Theory]
    [InlineData(1f, MaterialSurfaceClass.LaceSheer)]
    [InlineData(64f, MaterialSurfaceClass.GemGlass)]
    public void ExplicitTranslucentRoleStillSelectsPhysicalSurface(float shininess, MaterialSurfaceClass expectedClass)
    {
        var flags = new OriginalFrameMaterialFlags(false, false, false) { SemanticRole = MaterialSemanticRole.Translucent };
        foreach (float alpha in new[] { 1f, 128 / 255f })
        {
            var material = MakeMat("receiver", alpha, shininess: shininess);
            var role = MaterialSemanticClassifier.Resolve(material, flags);
            var surface = MaterialSemanticClassifier.InferSurfaceProperties(material, role, hasExplicitRole: flags.SemanticRole.HasValue);
            Assert.Equal(expectedClass, surface.SurfaceClass);
            Assert.True(surface.Translucency > 0f);
        }
    }

    [Theory]
    [InlineData("顔", MaterialSemanticRole.Face, MaterialSurfaceClass.Face)]
    [InlineData("瞳", MaterialSemanticRole.Eye, MaterialSurfaceClass.Eye)]
    [InlineData("眉毛", MaterialSemanticRole.Eyebrow, MaterialSurfaceClass.Eye)]
    [InlineData("睫毛", MaterialSemanticRole.Eyelash, MaterialSurfaceClass.Eye)]
    [InlineData("前髪透", MaterialSemanticRole.Hair, MaterialSurfaceClass.Hair)]
    [InlineData("发丝", MaterialSemanticRole.Hair, MaterialSurfaceClass.Hair)]
    [InlineData("皮肤", MaterialSemanticRole.Skin, MaterialSurfaceClass.Skin)]
    [InlineData("舞台地板", MaterialSemanticRole.Stage, MaterialSurfaceClass.Stage)]
    public void FacialHairSkinAndStagePrioritiesStayAboveAccessoryKeywords(
        string name,
        MaterialSemanticRole expectedRole,
        MaterialSurfaceClass expectedSurfaceClass)
    {
        var mat = MakeMat(name);
        var role = MaterialSemanticClassifier.Resolve(mat);
        Assert.Equal(expectedRole, role);
        Assert.Equal(expectedSurfaceClass, MaterialSemanticClassifier.ClassifySurfaceClass(mat, role));
    }

    [Fact]
    public void FaceAndEyeRemainHardLineImmuneToPmxSpecularShininessAndSphereCues()
    {
        foreach (var (name, role) in new[]
        {
            ("顔", MaterialSemanticRole.Face),
            ("iris", MaterialSemanticRole.Eye),
            ("brow", MaterialSemanticRole.Eyebrow),
            ("lash", MaterialSemanticRole.Eyelash),
        })
        {
            var mat = MakeMat(name, specular: new Vector3(2f, 2f, 2f), shininess: 200f);
            var props = MaterialSemanticClassifier.InferSurfaceProperties(
                mat, role, hasAddSphereMap: true, hasMultiplySphereMap: true);

            Assert.Equal(role == MaterialSemanticRole.Face ? MaterialSurfaceClass.Face : MaterialSurfaceClass.Eye, props.SurfaceClass);
            Assert.Equal(0f, props.Metallic);
            Assert.Equal(0.94f, props.Roughness);
            Assert.Equal(0f, props.SpecularIblWeight);
            Assert.Equal(0f, props.Anisotropy);
            Assert.Equal(0f, props.Sheen);
            Assert.Equal(0f, props.ClearCoat);
            Assert.Equal(0f, props.Translucency);
            Assert.Equal(0f, props.SphereAddToIblBlend);
        }
    }

    [Fact]
    public void SkinRemainsCleanAndImmuneToOilyPmxCues()
    {
        var skin = MakeMat("body_skin", specular: new Vector3(1.5f, 1.5f, 1.5f), shininess: 150f);
        var props = MaterialSemanticClassifier.InferSurfaceProperties(
            skin, MaterialSemanticRole.Skin, hasAddSphereMap: true);

        Assert.Equal(MaterialSurfaceClass.Skin, props.SurfaceClass);
        Assert.Equal(0f, props.Metallic);
        Assert.Equal(0.82f, props.Roughness);
        Assert.Equal(0.03f, props.SpecularIblWeight);
        Assert.Equal(0f, props.Anisotropy);
        Assert.Equal(0.08f, props.Sheen);
        Assert.Equal(0f, props.ClearCoat);
        Assert.Equal(0.10f, props.Translucency);
        Assert.Equal(0f, props.SphereAddToIblBlend);
    }

    [Fact]
    public void BaseProfilesMatchDirectionCSpecWithoutPmxCues()
    {
        var hair = MaterialSemanticClassifier.InferSurfaceProperties(MakeMat("hair"), MaterialSemanticRole.Hair);
        Assert.Equal(MaterialSurfaceClass.Hair, hair.SurfaceClass);
        Assert.Equal(0f, hair.Metallic);
        Assert.Equal(0.42f, hair.Roughness);
        Assert.Equal(0.18f, hair.SpecularIblWeight);
        Assert.Equal(0.72f, hair.Anisotropy);
        Assert.Equal(0.10f, hair.Sheen);
        Assert.Equal(0.35f, hair.SphereAddToIblBlend);

        var cloth = MaterialSemanticClassifier.InferSurfaceProperties(MakeMat("dress"), MaterialSemanticRole.Cloth);
        Assert.Equal(MaterialSurfaceClass.Cloth, cloth.SurfaceClass);
        Assert.Equal(0.84f, cloth.Roughness);
        Assert.Equal(0.08f, cloth.SpecularIblWeight);
        Assert.Equal(0.35f, cloth.Sheen);
        Assert.Equal(0.25f, cloth.SphereAddToIblBlend);

        var leather = MaterialSemanticClassifier.InferSurfaceProperties(MakeMat("leather_belt"), MaterialSemanticRole.Cloth);
        Assert.Equal(MaterialSurfaceClass.Leather, leather.SurfaceClass);
        Assert.Equal(0.04f, leather.Metallic);
        Assert.Equal(0.38f, leather.Roughness);
        Assert.Equal(0.40f, leather.SpecularIblWeight);
        Assert.Equal(0.24f, leather.ClearCoat);
        Assert.Equal(0.60f, leather.SphereAddToIblBlend);

        var silk = MaterialSemanticClassifier.InferSurfaceProperties(MakeMat("silk_ribbon"), MaterialSemanticRole.Cloth);
        Assert.Equal(MaterialSurfaceClass.SilkSatin, silk.SurfaceClass);
        Assert.Equal(0.08f, silk.Metallic);
        Assert.Equal(0.34f, silk.Roughness);
        Assert.Equal(0.36f, silk.SpecularIblWeight);
        Assert.Equal(0.48f, silk.Anisotropy);
        Assert.Equal(0.36f, silk.Sheen);
        Assert.Equal(0.55f, silk.SphereAddToIblBlend);

        var lace = MaterialSemanticClassifier.InferSurfaceProperties(MakeMat("lace_trim"), MaterialSemanticRole.Translucent);
        Assert.Equal(MaterialSurfaceClass.LaceSheer, lace.SurfaceClass);
        Assert.Equal(0.52f, lace.Roughness);
        Assert.Equal(0.20f, lace.SpecularIblWeight);
        Assert.Equal(0.28f, lace.Sheen);
        Assert.Equal(0.55f, lace.Translucency);
        Assert.Equal(0.35f, lace.SphereAddToIblBlend);

        var metal = MaterialSemanticClassifier.InferSurfaceProperties(MakeMat("gold_buckle"), MaterialSemanticRole.Metal);
        Assert.Equal(MaterialSurfaceClass.Metal, metal.SurfaceClass);
        Assert.Equal(0.92f, metal.Metallic);
        Assert.Equal(0.24f, metal.Roughness);
        Assert.Equal(0.88f, metal.SpecularIblWeight);
        Assert.Equal(0.72f, metal.SphereAddToIblBlend);

        var gem = MaterialSemanticClassifier.InferSurfaceProperties(MakeMat("crystal_gem"), MaterialSemanticRole.Translucent);
        Assert.Equal(MaterialSurfaceClass.GemGlass, gem.SurfaceClass);
        Assert.Equal(0.06f, gem.Metallic);
        Assert.Equal(0.11f, gem.Roughness);
        Assert.Equal(0.90f, gem.SpecularIblWeight);
        Assert.Equal(0.50f, gem.ClearCoat);
        Assert.Equal(0.35f, gem.Translucency);
        Assert.Equal(0.75f, gem.SphereAddToIblBlend);

        var def = MaterialSemanticClassifier.InferSurfaceProperties(MakeMat("body_part"), MaterialSemanticRole.Body);
        Assert.Equal(MaterialSurfaceClass.Default, def.SurfaceClass);
        Assert.Equal(0.78f, def.Roughness);
        Assert.Equal(0.10f, def.SpecularIblWeight);
        Assert.Equal(0.18f, def.Sheen);
        Assert.Equal(0.35f, def.SphereAddToIblBlend);

        var stage = MaterialSemanticClassifier.InferSurfaceProperties(MakeMat("stage_floor"), MaterialSemanticRole.Stage);
        Assert.Equal(MaterialSurfaceClass.Stage, stage.SurfaceClass);
        Assert.Equal(0f, stage.Metallic);
        Assert.Equal(0.78f, stage.Roughness);
        Assert.Equal(0.08f, stage.SpecularIblWeight);
        Assert.Equal(0f, stage.SphereAddToIblBlend);
    }

    [Fact]
    public void PmxShininessSpecularAndAddSphereCuesModulateSafelyWithinBounds()
    {
        // High shininess lowers cloth roughness toward pmxRough but clamps to [0.74, 0.92].
        var shinyCloth = MakeMat("dress", shininess: 120f);
        var clothProps = MaterialSemanticClassifier.InferSurfaceProperties(shinyCloth, MaterialSemanticRole.Cloth, hasAddSphereMap: true);
        Assert.InRange(clothProps.Roughness, 0.74f, 0.92f);
        Assert.True(clothProps.Roughness < 0.84f);
        Assert.InRange(clothProps.SpecularIblWeight, 0.08f, 0.23f);
        Assert.True(clothProps.SpecularIblWeight > 0.08f);

        // Specular luminance/chroma on Metal raises Metallic toward 0.98 and lowers roughness within [0.14, 0.38].
        var goldMat = MakeMat("gold_armor", specular: new Vector3(1.0f, 0.78f, 0.25f), shininess: 80f);
        var metalProps = MaterialSemanticClassifier.InferSurfaceProperties(goldMat, MaterialSemanticRole.Metal, hasAddSphereMap: true);
        Assert.InRange(metalProps.Metallic, 0.92f, 0.98f);
        Assert.True(metalProps.Metallic > 0.92f);
        Assert.InRange(metalProps.Roughness, 0.14f, 0.24f);
        Assert.InRange(metalProps.SpecularIblWeight, 0.88f, 1.0f);

        // Default + hasAddSphereMap receives gentle satin sheen boost.
        var defaultWithSphere = MakeMat("ornament", specular: new Vector3(0.5f, 0.5f, 0.5f));
        var defaultProps = MaterialSemanticClassifier.InferSurfaceProperties(defaultWithSphere, MaterialSemanticRole.Body, hasAddSphereMap: true);
        Assert.True(defaultProps.Sheen > 0.18f);
        Assert.True(defaultProps.SpecularIblWeight > 0.10f);

        // Non-finite inputs never produce NaN or Infinity.
        var malformed = MakeMat("cloth_weird", alpha: float.NaN, specular: new Vector3(float.NaN, float.PositiveInfinity, -5f), shininess: float.NaN);
        var safeProps = MaterialSemanticClassifier.InferSurfaceProperties(malformed, MaterialSemanticRole.Cloth, hasAddSphereMap: true);
        Assert.True(float.IsFinite(safeProps.Metallic));
        Assert.True(float.IsFinite(safeProps.Roughness));
        Assert.True(float.IsFinite(safeProps.SpecularIblWeight));
        Assert.True(float.IsFinite(safeProps.Sheen));
    }

    [Fact]
    public void LightingFeedbackKeepsPositionalConstructorAndDeconstruction()
    {
        // Existing compiled callers bind to these exact 13 parameters.
        Type f = typeof(float);
        Assert.NotNull(typeof(ModernV2LightingFeedbackOptions).GetConstructor(
            [f, f, f, f, f, f, f, typeof(bool), typeof(int), f, f, f, f]));
        var options = new ModernV2LightingFeedbackOptions(HairAnisotropicSpecularStrength: 0.67f)
        {
            CharacterSpecularIblStrength = 1.3f,
        };
        var (_, _, _, _, _, _, _, _, _, _, _, _, hair) = options;
        Assert.Equal(0.67f, hair);
    }

    [Fact]
    public void SurfaceResponseRejectsInvalidBlendFactors()
    {
        foreach (float invalid in new[] { -0.01f, 1.01f, float.NaN, float.PositiveInfinity })
            Assert.Throws<ArgumentOutOfRangeException>(() => new ModernV2LightingFeedbackOptions { SurfaceResponse = invalid }.Validate());
    }

    [Fact]
    public void ModernV2LightingFeedbackOptionsValidatesCharacterSpecularIblStrength()
    {
        var defaults = ModernV2LightingFeedbackOptions.Default;
        Assert.Equal(1.0f, defaults.CharacterSpecularIblStrength);
        defaults.Validate();

        (defaults with { CharacterSpecularIblStrength = 0f }).Validate();
        (defaults with { CharacterSpecularIblStrength = 2f }).Validate();

        Assert.Throws<ArgumentOutOfRangeException>(() => (defaults with { CharacterSpecularIblStrength = -0.01f }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (defaults with { CharacterSpecularIblStrength = 2.01f }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (defaults with { CharacterSpecularIblStrength = float.NaN }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (defaults with { CharacterSpecularIblStrength = float.PositiveInfinity }).Validate());
    }

    [Fact]
    public void SurfaceClassificationMethodsRejectNullMaterial()
    {
        Assert.Throws<ArgumentNullException>(() => MaterialSemanticClassifier.ClassifySurfaceClass(null!, MaterialSemanticRole.Body));
        Assert.Throws<ArgumentNullException>(() => MaterialSemanticClassifier.InferSurfaceProperties(null!, MaterialSemanticRole.Body));
    }
}
