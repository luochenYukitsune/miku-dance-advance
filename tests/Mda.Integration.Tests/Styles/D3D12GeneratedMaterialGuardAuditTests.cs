// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yukiori.Core;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Yukiori.ViewOutput.D3D12;
using Xunit;

using SceneSnapshot = Yukiori.Core.SceneSnapshot;

namespace Mda.Integration.Tests;

public sealed class D3D12GeneratedMaterialGuardAuditTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EditingGeneratedPRefreshesLegalCoupledRadialHairAndPalette(bool legacy)
    {
        var source = Source();
        if (legacy)
        {
            var prepared = D3D12GeneratedEndfieldMaterialPreparation.Prepare(source,
                [new(0, new(D3D12GeneratedPmxSurfaceKind.Hair, 16))], "guard-audit", "Guard audit",
                TestContext.Current.CancellationToken);
            var profile = Profile(prepared.Profile, CoupleEndfield(prepared.Profile.Materials[0]));
            var restored = D3D12GeneratedMaterialRestore.Restore(prepared.SourceRest, profile, prepared.ManifestBytes);
            int pSlot = profile.Materials[0].PluginBindings[0].TextureSlots!["p"];
            var p = profile.Materials[0].TextureGuards.Single(g => g.SourceSceneTextureOrdinal == pSlot);
            var edited = restored.WithEditedMaps(0, p: Edited(restored.SourceRest, p));
            AssertCoupledEndfield(edited.SourceRest, edited.Profile, p);
            Assert.Equal(edited.ManifestBytes, D3D12GeneratedMaterialRestore.Restore(
                edited.SourceRest, edited.Profile, edited.ManifestBytes).ManifestBytes);
        }
        else
        {
            var prepared = Prepare(source, "endfield", D3D12GeneratedPmxSurfaceKind.Hair);
            var profile = Profile(prepared.Profile, CoupleEndfield(prepared.Profile.Materials[0]));
            var restored = D3D12GeneratedStyleMaterialPreparation.Restore(prepared.SourceRest, profile, prepared.ManifestBytes);
            int pSlot = profile.Materials[0].PluginBindings[0].TextureSlots!["p"];
            var p = profile.Materials[0].TextureGuards.Single(g => g.SourceSceneTextureOrdinal == pSlot);
            var edited = restored.WithEditedMap(0, "p", Edited(restored.SourceRest, p));
            AssertCoupledEndfield(edited.SourceRest, edited.Profile, p);
            Assert.Equal(edited.ManifestBytes, D3D12GeneratedStyleMaterialPreparation.Restore(
                edited.SourceRest, edited.Profile, edited.ManifestBytes).ManifestBytes);
        }
    }

    [Theory]
    [InlineData("lightmap")]
    [InlineData("atlas")]
    public void EditingGenshinAtlasRefreshesLegalHairMetallicAndSpecularAliases(string mapName)
    {
        var prepared = PrepareHistoricalGenshin(Source(), D3D12GeneratedPmxSurfaceKind.Hair);
        var row = prepared.Profile.Materials[0];
        var atlas = row.PluginBindings[0];
        int lightmapSlot = atlas.TextureSlots!["lightmap"];
        int atlasSlot = atlas.TextureSlots!["atlas"];
        var lightmapGuard = row.TextureGuards.Single(g => g.SourceSceneTextureOrdinal == lightmapSlot);
        var atlasGuard = row.TextureGuards.Single(g => g.SourceSceneTextureOrdinal == atlasSlot);
        var selected = mapName == "lightmap" ? lightmapGuard : atlasGuard;

        var profile = Profile(prepared.Profile, row with
        {
            PluginBindings =
            [
                atlas,
                HistoricalGenshinHair(lightmapSlot, multiplier: .17f),
                HistoricalGenshinMetallic(lightmapSlot, atlasSlot, "LinearRgb",
                    new(.4f), Vector3.One, new(.8f), hasSpecular: true,
                    specularColor: Vector3.One, specularSharpColor: new(.7f), specularRampSlot: atlasSlot),
            ]
        });
        var restored = D3D12GeneratedStyleMaterialPreparation.Restore(prepared.SourceRest, profile, prepared.ManifestBytes);
        var edited = restored.WithEditedMap(0, mapName, Edited(restored.SourceRest, selected));
        var actual = edited.Profile.Materials[0];
        var actualAtlas = actual.PluginBindings.Single(b => b.ModeId == "hair-atlas");
        var actualHair = actual.PluginBindings.Single(b => b.ModeId == "hair");
        var actualMetallic = actual.PluginBindings.Single(b => b.ModeId == "metallic");
        Assert.Equal(lightmapSlot, actualHair.TextureSlots!["texture"]);
        Assert.Equal(lightmapSlot, actualMetallic.TextureSlots!["lightmap"]);
        Assert.Equal(atlasSlot, actualMetallic.TextureSlots!["matcap"]);
        Assert.Equal(atlasSlot, actualMetallic.TextureSlots!["specularRamp"]);
        Assert.Equal(.17, actualHair.NumberValues!["multiplier"], 6);
        var updatedGuard = actual.TextureGuards.Single(g => g.SourceSceneTextureOrdinal == selected.SourceSceneTextureOrdinal);
        Assert.NotEqual(selected, updatedGuard);
        Assert.Equal(updatedGuard, D3D12MaterialBindingLayout.Capture(edited.SourceRest).CaptureTexture(selected.SourceSceneTextureOrdinal));
        ResolveHistoricalGenshin(edited.SourceRest, edited.Profile);
        Assert.Equal(edited.ManifestBytes, D3D12GeneratedStyleMaterialPreparation.Restore(
            edited.SourceRest, edited.Profile, edited.ManifestBytes).ManifestBytes);
        Assert.Equal(lightmapGuard, row.TextureGuards.Single(g => g.SourceSceneTextureOrdinal == lightmapSlot));
    }

    [Fact]
    public void EditingGenshinMetallicMatcapRefreshesOptionalSpecularRamp()
    {
        var prepared = PrepareHistoricalGenshin(Source(), D3D12GeneratedPmxSurfaceKind.Metal);
        var row = prepared.Profile.Materials[0];
        var metallic = row.PluginBindings[0];
        int lightmapSlot = metallic.TextureSlots!["lightmap"];
        int matcapSlot = metallic.TextureSlots!["matcap"];
        var matcapGuard = row.TextureGuards.Single(g => g.SourceSceneTextureOrdinal == matcapSlot);
        var withSpec = HistoricalGenshinMetallic(lightmapSlot, matcapSlot, "LinearRgb",
            new(.7f), Vector3.One, new(.85f), enableMetallics: .3f,
            hasSpecular: true, specularColor: Vector3.One, specularSharpColor: Vector3.One, specularRampSlot: matcapSlot);
        var profile = Profile(prepared.Profile, row with { PluginBindings = [withSpec] });
        var restored = D3D12GeneratedStyleMaterialPreparation.Restore(prepared.SourceRest, profile, prepared.ManifestBytes);
        var edited = restored.WithEditedMap(0, "matcap", Edited(restored.SourceRest, matcapGuard));
        var updatedGuard = edited.Profile.Materials[0].TextureGuards.Single(g => g.SourceSceneTextureOrdinal == matcapSlot);
        Assert.NotEqual(matcapGuard, updatedGuard);
        Assert.Equal(matcapSlot, edited.Profile.Materials[0].PluginBindings[0].TextureSlots!["specularRamp"]);
        ResolveHistoricalGenshin(edited.SourceRest, edited.Profile);
        _ = D3D12GeneratedStyleMaterialPreparation.Restore(edited.SourceRest, edited.Profile, edited.ManifestBytes);
    }

    [Theory]
    [InlineData("face", false)]
    [InlineData("face", true)]
    [InlineData("star-rail", false)]
    [InlineData("wuthering-waves", false)]
    public void SharedRefreshCoversStandaloneFaceAndStarMcHairSelectors(string family, bool secondary)
    {
        var source = Source();
        var old = D3D12MaterialBindingLayout.Capture(source).CaptureTexture(0);
        string pipeline = family == "face" ? secondary ? "genshin" : "star-rail" : family;
        var row = family == "face"
            ? new D3D12MaterialBindingProfileRow(0, D3D12CharacterMaterialRole.Face,
                pluginBindings: [TestStylePlugins.FaceSdf(pipeline, 0, secondary ? 0 : -1,
                    encoding: secondary ? "GenshinSoftFace" : "GrayRed",
                    worldForward: Vector3.UnitZ, worldRight: Vector3.UnitX)],
                textureGuards: [old])
            : new D3D12MaterialBindingProfileRow(0, D3D12CharacterMaterialRole.Hair,
                pluginBindings: [TestStylePlugins.StarMcHair(family, 0, 0, intensity: .23f)],
                textureGuards: [old]);
        row.Validate();
        var changed = D3D12GeneratedEndfieldMaterialPreparation.ReplaceTextures(source, [Edited(source, old)]);
        var layout = D3D12MaterialBindingLayout.Capture(changed);
        var refreshed = D3D12GeneratedStyleMaterialResult.RefreshGuards(row, layout);
        var expected = layout.CaptureTexture(0);
        Assert.NotEqual(old, expected);
        Assert.Equal(expected, Assert.Single(refreshed.TextureGuards));
        Assert.Equal(old, Assert.Single(row.TextureGuards));
        if (family == "face")
        {
            Assert.Equal(0, refreshed.PluginBindings[0].TextureSlots!["primary"]);
            Assert.Equal(secondary, refreshed.PluginBindings[0].TextureSlots!.ContainsKey("secondary"));
        }
        else
        {
            Assert.Equal(0, refreshed.PluginBindings[0].TextureSlots!["highlight"]);
            Assert.Equal(0, refreshed.PluginBindings[0].TextureSlots!["shadow"]);
            Assert.Equal(.23, refreshed.PluginBindings[0].NumberValues!["intensity"], 6);
        }
        var profile = new D3D12MaterialBindingProfile("standalone-guard-audit", "Guard audit", layout.Fingerprint, [refreshed]);
        if (pipeline == "genshin")
            ResolveHistoricalGenshin(changed, profile);
        else
            ResolveBoth(changed, profile, pipeline);
    }

    private static D3D12MaterialBindingProfileRow CoupleEndfield(D3D12MaterialBindingProfileRow row)
    {
        var maps = row.PluginBindings[0];
        int normalSlot = maps.TextureSlots!["normal"];
        int pSlot = maps.TextureSlots!["p"];
        int matcapSlot = maps.TextureSlots!["matcap"];
        var bc = maps.VectorValues!["baseColor"];
        var baseColor = new Vector3(bc[0], bc[1], bc[2]);
        var hc = maps.VectorValues!["highlightColor"];
        var highlightColor = new Vector3(hc[0], hc[1], hc[2]);
        var lcd = maps.VectorValues!["lightControlDirection"];
        var lightCtrl = new Vector3(lcd[0], lcd[1], lcd[2]);
        var spec = new EndfieldMatcapSpec(
            normalSlot, pSlot, matcapSlot,
            maps.StringValues!["matcapEncoding"],
            (int)maps.NumberValues!["uvChannel"],
            baseColor, highlightColor,
            (float)maps.NumberValues!["normalStrength"],
            (float)maps.NumberValues!["rotationRadians"],
            (float)maps.NumberValues!["highlightCoefficient"],
            (float)maps.NumberValues!["shadowHardness"],
            lightCtrl,
            (float)maps.NumberValues!["baselineStrength"],
            CoupleEndfieldPalette: true,
            GeneratorRevision: maps.StringValues!.GetValueOrDefault("generatorRevision"),
            Palette: new EndfieldPaletteSpec(Vector3.Zero,
                EmissionInputMode: T8dTestHelpers.ModeTexture, EmissionSlot: pSlot,
                ReceivedLightInputMode: T8dTestHelpers.ModeTexture, ReceivedLightSlot: pSlot,
                BaseImage: new EndfieldBaseImageSpec(Vector3.One, Vector3.One, new(.5f), Vector3.One,
                    BaseInputMode: T8dTestHelpers.ModeTexture, BaseSlot: pSlot,
                    DetailInputMode: T8dTestHelpers.ModeTexture, DetailSlot: pSlot,
                    ShadowInputMode: T8dTestHelpers.ModeTexture, ShadowSlot: pSlot)));
        return row with
        {
            PluginBindings =
            [
                spec.ToBinding(),
                T8dTestHelpers.EndfieldHair(pSlot, baseColor, brightness: .15f),
            ]
        };
    }

    private static void AssertCoupledEndfield(OriginalFrameScene frame, D3D12MaterialBindingProfile profile,
        D3D12MaterialBindingProfileTexture previous)
    {
        var row = profile.Materials[0];
        var matcap = row.PluginBindings.Single(b => b.ModeId == "matcap");
        var hair = row.PluginBindings.Single(b => b.ModeId == "hair");
        var current = D3D12MaterialBindingLayout.Capture(frame).CaptureTexture(previous.SourceSceneTextureOrdinal);
        Assert.NotEqual(previous, current);
        Assert.Equal(current, row.TextureGuards.Single(g => g.SourceSceneTextureOrdinal == previous.SourceSceneTextureOrdinal));
        int pSlot = previous.SourceSceneTextureOrdinal;
        Assert.Equal(pSlot, matcap.TextureSlots!["p"]);
        Assert.Equal(pSlot, hair.TextureSlots!["texture"]);
        Assert.Equal(pSlot, matcap.TextureSlots!["paletteEmission"]);
        Assert.Equal(pSlot, matcap.TextureSlots!["paletteReceivedLight"]);
        Assert.Equal(pSlot, matcap.TextureSlots!["baseImage"]);
        Assert.Equal(pSlot, matcap.TextureSlots!["baseImageDetail"]);
        Assert.Equal(pSlot, matcap.TextureSlots!["baseImageShadow"]);
        Assert.Equal(.15, hair.NumberValues!["brightness"], 6);
        ResolveBoth(frame, profile, "endfield");
    }

    private static void ResolveBoth(OriginalFrameScene frame, D3D12MaterialBindingProfile profile, string pipeline)
    {
        var active = D3D12MaterialBindingProfileResolver.Resolve(profile, frame, Guid.NewGuid(), pipeline, TestStylePlugins.AllViewCatalog);
        Assert.NotEmpty(active.PluginBindings);
        var dormant = D3D12MaterialBindingProfileResolver.Resolve(profile, frame, Guid.NewGuid(), "mmd", TestStylePlugins.AllViewCatalog);
        Assert.Empty(dormant.PluginBindings);
    }

    private static void ResolveHistoricalGenshin(OriginalFrameScene frame, D3D12MaterialBindingProfile profile)
    {
        var resolved = D3D12MaterialBindingProfileResolver.Resolve(profile, frame, Guid.NewGuid(), "genshin", TestStylePlugins.AllViewCatalog);
        Assert.NotEmpty(resolved.PluginBindings);
        var dormant = D3D12MaterialBindingProfileResolver.Resolve(profile, frame, Guid.NewGuid(), "mmd", TestStylePlugins.AllViewCatalog);
        Assert.Empty(dormant.PluginBindings);
    }

    private static D3D12GeneratedStyleMaterialResult PrepareHistoricalGenshin(OriginalFrameScene source, D3D12GeneratedPmxSurfaceKind kind)
    {
        var srcTex = source.Surface.Snapshot.Textures[0];
        bool isHairOrCloth = kind is D3D12GeneratedPmxSurfaceKind.Hair or D3D12GeneratedPmxSurfaceKind.Cloth;
        var map0 = new SceneTexture("GENERATED/mda-four-style-aux-v1/lightmap", 16, 16, new byte[16 * 16 * 4]);
        var map1 = new SceneTexture($"GENERATED/mda-four-style-aux-v1/{(isHairOrCloth ? "atlas" : "matcap")}", 16, 16, new byte[16 * 16 * 4]);
        var withGenerated = D3D12GeneratedEndfieldMaterialPreparation.ReplaceTextures(source, [srcTex, map0, map1]);
        var layout = D3D12MaterialBindingLayout.Capture(withGenerated);
        var guard0 = layout.CaptureTexture(1);
        var guard1 = layout.CaptureTexture(2);
        var role = kind == D3D12GeneratedPmxSurfaceKind.Hair ? D3D12CharacterMaterialRole.Hair : D3D12CharacterMaterialRole.Body;
        var binding = isHairOrCloth
            ? new StyleMaterialBindingData(
                "genshin",
                "hair-atlas",
                new Dictionary<string, int> { ["lightmap"] = 1, ["atlas"] = 2 },
                new Dictionary<string, double>
                {
                    ["explicitRowId"] = 1, ["dayNight"] = 0, ["shadowPosition"] = 0.7, ["shadowRampWidth"] = 0.18,
                    ["vertexWidth"] = 1, ["vertexAo"] = 1, ["useLightmapAo"] = 0, ["useVertexColorAo"] = 0
                },
                StringValues: new Dictionary<string, string> { ["atlasEncoding"] = "LinearRgb" })
            : HistoricalGenshinMetallic(1, 2, "LinearRgb", new(.7f), Vector3.One, new(.85f),
                enableMetallics: kind is D3D12GeneratedPmxSurfaceKind.Metal or D3D12GeneratedPmxSurfaceKind.Coated ? .3f : 0f);
        var profile = new D3D12MaterialBindingProfile(
            "guard-audit",
            "Guard audit",
            layout.Fingerprint,
            [new(0, role, pluginBindings: [binding], textureGuards: [guard0, guard1])],
            layout.Version,
            pipelineId: "genshin");
        string sourceHash = Convert.ToHexString(SHA256.HashData(srcTex.Rgba));
        var manifestObj = new JsonObject
        {
            ["schemaVersion"] = 2,
            ["generatorRevision"] = D3D12GeneratedStyleMaterialPreparation.GeneratorRevision,
            ["isGenerated"] = true,
            ["pipelineId"] = "genshin",
            ["profileStableId"] = "guard-audit",
            ["firstGeneratedOrdinal"] = 1,
            ["materials"] = new JsonArray(new JsonObject
            {
                ["localMaterialIndex"] = 0,
                ["sourceOrdinal"] = 0,
                ["sourceRgbaSha256"] = sourceHash,
                ["sourceWidth"] = 1,
                ["sourceHeight"] = 1,
                ["options"] = JsonNode.Parse(JsonSerializer.Serialize(new D3D12GeneratedPmxMapOptions(kind, 16), new JsonSerializerOptions(JsonSerializerDefaults.Web))),
                ["outputs"] = new JsonArray(
                    new JsonObject
                    {
                        ["name"] = "lightmap",
                        ["guard"] = JsonNode.Parse(JsonSerializer.Serialize(guard0, new JsonSerializerOptions(JsonSerializerDefaults.Web))),
                        ["userEdited"] = false
                    },
                    new JsonObject
                    {
                        ["name"] = isHairOrCloth ? "atlas" : "matcap",
                        ["guard"] = JsonNode.Parse(JsonSerializer.Serialize(guard1, new JsonSerializerOptions(JsonSerializerDefaults.Web))),
                        ["userEdited"] = false
                    })
            })
        };
        return D3D12GeneratedStyleMaterialPreparation.Restore(withGenerated, profile, Encoding.UTF8.GetBytes(manifestObj.ToJsonString()));
    }

    private static StyleMaterialBindingData HistoricalGenshinHair(int textureSlot, float multiplier = 0.1f)
        => new("genshin", "hair",
            new ReadOnlyDictionary<string, int>(new Dictionary<string, int> { ["texture"] = textureSlot }),
            new ReadOnlyDictionary<string, double>(new Dictionary<string, double>
            {
                ["globalSpecularScale"] = 1, ["shininess"] = 10, ["multiplier"] = multiplier, ["intensity"] = 1
            }));

    private static StyleMaterialBindingData HistoricalGenshinMetallic(
        int lightmapSlot,
        int matcapSlot,
        string matcapEncoding,
        Vector3 darkColor,
        Vector3 lightColor,
        Vector3 shadowMultiplyColor,
        float enableMetallics = 1f,
        bool hasSpecular = false,
        Vector3? specularColor = null,
        Vector3? specularSharpColor = null,
        int specularRampSlot = -1)
    {
        var slots = new Dictionary<string, int> { ["lightmap"] = lightmapSlot, ["matcap"] = matcapSlot };
        if (hasSpecular && specularRampSlot >= 0) slots["specularRamp"] = specularRampSlot;
        var numbers = new Dictionary<string, double>
        {
            ["enableMetallics"] = enableMetallics, ["tileScale"] = 1, ["brightness"] = 1, ["uniformLitFactor"] = 1
        };
        var vectors = new Dictionary<string, float[]>
        {
            ["darkColor"] = [darkColor.X, darkColor.Y, darkColor.Z],
            ["lightColor"] = [lightColor.X, lightColor.Y, lightColor.Z],
            ["shadowMultiplyColor"] = [shadowMultiplyColor.X, shadowMultiplyColor.Y, shadowMultiplyColor.Z],
        };
        Dictionary<string, bool>? bools = null;
        if (hasSpecular)
        {
            bools = new Dictionary<string, bool> { ["hasSpecular"] = true };
            var sc = specularColor ?? Vector3.One;
            var ssc = specularSharpColor ?? Vector3.One;
            vectors["specularColor"] = [sc.X, sc.Y, sc.Z];
            vectors["specularSharpColor"] = [ssc.X, ssc.Y, ssc.Z];
            numbers["specularShininess"] = 24;
            numbers["specularScale"] = 1;
            numbers["specularAttenuation"] = 1;
            numbers["specularSharpOffset"] = 0.8;
            numbers["specularRampMix"] = 0;
        }
        return new StyleMaterialBindingData(
            "genshin",
            "metallic",
            new ReadOnlyDictionary<string, int>(slots),
            new ReadOnlyDictionary<string, double>(numbers),
            bools is null ? null : new ReadOnlyDictionary<string, bool>(bools),
            new ReadOnlyDictionary<string, float[]>(vectors),
            new ReadOnlyDictionary<string, string>(new Dictionary<string, string>
            {
                ["matcapEncoding"] = matcapEncoding, ["litMode"] = "PrimaryResponse"
            }));
    }

    private static D3D12MaterialBindingProfile Profile(D3D12MaterialBindingProfile original, D3D12MaterialBindingProfileRow row)
        => new(original.StableId, original.Name, original.LayoutFingerprint, [row], original.LayoutVersion);

    private static D3D12GeneratedStyleMaterialResult Prepare(OriginalFrameScene source, string pipeline,
        D3D12GeneratedPmxSurfaceKind kind)
        => D3D12GeneratedStyleMaterialPreparation.Prepare(source, [new(0, new(kind, 16))], pipeline,
            "guard-audit", "Guard audit", TestContext.Current.CancellationToken);

    private static SceneTexture Edited(OriginalFrameScene frame, D3D12MaterialBindingProfileTexture selector)
    {
        var texture = frame.Surface.Snapshot.Textures[selector.SourceSceneTextureOrdinal];
        byte[] pixels = texture.Rgba.ToArray(); pixels[0] ^= 127;
        return new("edited generated map", texture.Width, texture.Height, pixels);
    }

    private static OriginalFrameScene Source()
    {
        SceneVertex[] vertices = [new(Vector3.Zero, Vector3.UnitZ, Vector2.Zero),
            new(Vector3.UnitX, Vector3.UnitZ, Vector2.UnitX), new(Vector3.UnitY, Vector3.UnitZ, Vector2.UnitY)];
        return new(new(new SceneSnapshot(vertices, [0, 1, 2],
            [new("explicit", 0, 3, Vector4.One, Vector3.Zero, Vector3.Zero, 1, 0)],
            [new SceneTexture("original", 1, 1, [80, 120, 160, 255])],
            rawRadialSeeds: new([Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ])), [new(Vector3.One)]));
    }
}
