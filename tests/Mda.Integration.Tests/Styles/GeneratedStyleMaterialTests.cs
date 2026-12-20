// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Physics;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Yukiori.ViewOutput.D3D12;
using Xunit;

using SceneSnapshot = Yukiori.Core.SceneSnapshot;

namespace Mda.Integration.Tests;

public sealed class GeneratedStyleMaterialTests
{
    [Theory]
    [InlineData("star-rail")]
    [InlineData("wuthering-waves")]
    [InlineData("endfield")]
    public void AllExplicitSurfaceKindsGeneratePortableEditableFamilyInputs(string pipeline)
    {
        foreach (var kind in Enum.GetValues<D3D12GeneratedPmxSurfaceKind>())
        {
            var source = Source();
            var first = Prepare(source, pipeline, kind);
            Assert.Single(source.Surface.Snapshot.Textures);
            Assert.Equal(source.Surface.Snapshot.Materials, first.SourceRest.Surface.Snapshot.Materials);
            Assert.Equal(source.Surface.Snapshot.Vertices.ToArray(), first.SourceRest.Surface.Snapshot.Vertices.ToArray());
            Assert.Equal(first.ManifestBytes, Prepare(source, pipeline, kind).ManifestBytes);
            var decoded = D3D12MaterialBindingProfileJson.Decode(D3D12MaterialBindingProfileJson.Encode(first.Profile));
            var restored = D3D12GeneratedStyleMaterialPreparation.Restore(first.SourceRest, decoded, first.ManifestBytes);
            Assert.Equal(first.ManifestBytes, restored.ManifestBytes);
            using var manifest = JsonDocument.Parse(first.ManifestBytes);
            var map = manifest.RootElement.GetProperty("materials")[0].GetProperty("outputs")[0];
            string name = map.GetProperty("name").GetString()!;
            int ordinal = map.GetProperty("guard").GetProperty("sourceSceneTextureOrdinal").GetInt32();
            var original = first.SourceRest.Surface.Snapshot.Textures[ordinal];
            byte[] bytes = original.Rgba.ToArray(); bytes[0] ^= 127;
            var edited = restored.WithEditedMap(0, name, new("explicit edited generated input", original.Width, original.Height, bytes));
            Assert.NotEqual(first.ManifestBytes, edited.ManifestBytes);
            Assert.Equal(first.ManifestBytes, restored.ManifestBytes);
            Assert.Equal(edited.ManifestBytes, D3D12GeneratedStyleMaterialPreparation.Restore(edited.SourceRest, edited.Profile, edited.ManifestBytes).ManifestBytes);
            var mmd = D3D12MaterialBindingProfileResolver.Resolve(edited.Profile, edited.SourceRest, Guid.NewGuid(), "mmd", TestStylePlugins.AllViewCatalog);
            Assert.Empty(mmd.PluginBindings);
            var active = D3D12MaterialBindingProfileResolver.Resolve(edited.Profile, edited.SourceRest, Guid.NewGuid(), pipeline, TestStylePlugins.AllViewCatalog);
            Assert.Single(active.PluginBindings);
            Assert.Equal(new byte[] { 80, 120, 160, 255 }, source.Surface.Snapshot.Textures[0].Rgba.ToArray());
        }
    }

    [Theory]
    [InlineData("source")]
    [InlineData("slot")]
    [InlineData("outputHash")]
    [InlineData("duplicate")]
    [InlineData("profile")]
    [InlineData("unknown")]
    [InlineData("boundary")]
    [InlineData("sourceDimensions")]
    public void RestoreRejectsMismatchedProvenance(string corruption)
    {
        var prepared = Prepare(Source(), "wuthering-waves", D3D12GeneratedPmxSurfaceKind.Cloth);
        var root = JsonNode.Parse(prepared.ManifestBytes)!;
        var entry = root["materials"]![0]!;
        switch (corruption)
        {
            case "source": entry["sourceRgbaSha256"] = new string('0', 64); break;
            case "slot": entry["outputs"]![0]!["guard"]!["sourceSceneTextureOrdinal"] = 0; break;
            case "outputHash": entry["outputs"]![0]!["guard"]!["rgbaSha256"] = new string('0', 64); break;
            case "duplicate": entry["outputs"]![1] = entry["outputs"]![0]!.DeepClone(); break;
            case "profile": root["profileStableId"] = "wrong-profile"; break;
            case "unknown": root["unknown"] = true; break;
            case "boundary": root["firstGeneratedOrdinal"] = 0; break;
            case "sourceDimensions": entry["sourceWidth"] = 2; break;
        }
        Assert.Throws<InvalidDataException>(() => D3D12GeneratedStyleMaterialPreparation.Restore(
            prepared.SourceRest, prepared.Profile, System.Text.Encoding.UTF8.GetBytes(root.ToJsonString())));
    }

    [Fact]
    public void SameOriginalBytesWithDifferentImageDimensionsAreNotTheSameSource()
    {
        var original = Source(); var snapshot = original.Surface.Snapshot;
        byte[] rgba = [80,120,160,255, 40,90,130,255];
        OriginalFrameScene Frame(int width, int height) => new(new(new SceneSnapshot(snapshot.Vertices, snapshot.Indices,
            snapshot.Materials, [new SceneTexture("original", width, height, rgba)]), original.Surface.Materials));
        var prepared = Prepare(Frame(2,1), "star-rail", D3D12GeneratedPmxSurfaceKind.Cloth);
        var derived = prepared.SourceRest.Surface.Snapshot;
        var reshaped = new OriginalFrameScene(new(new SceneSnapshot(derived.Vertices, derived.Indices, derived.Materials,
            [new SceneTexture("reshaped original",1,2,rgba), ..derived.Textures.Skip(1)]), prepared.SourceRest.Surface.Materials));
        Assert.Throws<InvalidDataException>(() => D3D12GeneratedStyleMaterialPreparation.Restore(reshaped, prepared.Profile, prepared.ManifestBytes));
    }

    [Fact]
    public void SelectionBudgetsCancellationAndEditedImageDimensionsAreValidated()
    {
        var source = Source();
        Assert.Throws<ArgumentException>(() => D3D12GeneratedStyleMaterialPreparation.Prepare(source, [], "mmd", "generated", "Generated", TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentException>(() => D3D12GeneratedStyleMaterialPreparation.Prepare(source, [new(0, new())], "genshin", "generated", "Generated", TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentException>(() => D3D12GeneratedStyleMaterialPreparation.Prepare(source,
            [new(0, new()), new(0, new())], "star-rail", "generated", "Generated", TestContext.Current.CancellationToken));
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        Assert.Throws<OperationCanceledException>(() => D3D12GeneratedStyleMaterialPreparation.Prepare(source,
            [new(0, new())], "star-rail", "generated", "Generated", canceled.Token));
        var prepared = Prepare(source, "endfield", D3D12GeneratedPmxSurfaceKind.Cloth);
        Assert.Throws<ArgumentException>(() => prepared.WithEditedMap(0, "normal", new("wrong size", 1, 1, [128,128,255,255])));
        Assert.Throws<ArgumentException>(() => prepared.WithEditedMap(0, "original", source.Surface.Snapshot.Textures[0]));
    }

    [Fact]
    public void RemovedGenshinPipelineRejectsPrepareWhileHistoricalRestoreRemainsCompatible()
    {
        var source = Source();
        Assert.Throws<ArgumentException>(() => Prepare(source, "genshin", D3D12GeneratedPmxSurfaceKind.Hair));

        var srcTex = source.Surface.Snapshot.Textures[0];
        var lightmap = new SceneTexture("GENERATED/mda-four-style-aux-v1/lightmap", 16, 16, new byte[16 * 16 * 4]);
        var atlas = new SceneTexture("GENERATED/mda-four-style-aux-v1/atlas", 16, 16, new byte[16 * 16 * 4]);
        var withGenerated = D3D12GeneratedEndfieldMaterialPreparation.ReplaceTextures(source, [srcTex, lightmap, atlas]);
        var layout = D3D12MaterialBindingLayout.Capture(withGenerated);
        var lightmapGuard = layout.CaptureTexture(1);
        var atlasGuard = layout.CaptureTexture(2);
        var binding = new StyleMaterialBindingData(
            "genshin",
            "hair-atlas",
            new Dictionary<string, int> { ["lightmap"] = 1, ["atlas"] = 2 },
            new Dictionary<string, double>
            {
                ["explicitRowId"] = 1, ["dayNight"] = 0, ["shadowPosition"] = 0.7, ["shadowRampWidth"] = 0.18,
                ["vertexWidth"] = 1, ["vertexAo"] = 1, ["useLightmapAo"] = 0, ["useVertexColorAo"] = 0
            },
            StringValues: new Dictionary<string, string> { ["atlasEncoding"] = "LinearRgb" });
        var profile = new D3D12MaterialBindingProfile(
            "generated-genshin",
            "Generated genshin",
            layout.Fingerprint,
            [new(0, D3D12CharacterMaterialRole.Hair, pluginBindings: [binding], textureGuards: [lightmapGuard, atlasGuard])],
            layout.Version,
            pipelineId: "genshin");
        string sourceHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(srcTex.Rgba));
        var manifestObj = new JsonObject
        {
            ["schemaVersion"] = 2,
            ["generatorRevision"] = D3D12GeneratedStyleMaterialPreparation.GeneratorRevision,
            ["isGenerated"] = true,
            ["pipelineId"] = "genshin",
            ["profileStableId"] = "generated-genshin",
            ["firstGeneratedOrdinal"] = 1,
            ["materials"] = new JsonArray(new JsonObject
            {
                ["localMaterialIndex"] = 0,
                ["sourceOrdinal"] = 0,
                ["sourceRgbaSha256"] = sourceHash,
                ["sourceWidth"] = 1,
                ["sourceHeight"] = 1,
                ["options"] = JsonNode.Parse(JsonSerializer.Serialize(new D3D12GeneratedPmxMapOptions(D3D12GeneratedPmxSurfaceKind.Hair, 16), new JsonSerializerOptions(JsonSerializerDefaults.Web))),
                ["outputs"] = new JsonArray(
                    new JsonObject
                    {
                        ["name"] = "lightmap",
                        ["guard"] = JsonNode.Parse(JsonSerializer.Serialize(lightmapGuard, new JsonSerializerOptions(JsonSerializerDefaults.Web))),
                        ["userEdited"] = false
                    },
                    new JsonObject
                    {
                        ["name"] = "atlas",
                        ["guard"] = JsonNode.Parse(JsonSerializer.Serialize(atlasGuard, new JsonSerializerOptions(JsonSerializerDefaults.Web))),
                        ["userEdited"] = false
                    })
            })
        };
        byte[] manifestBytes = System.Text.Encoding.UTF8.GetBytes(manifestObj.ToJsonString());
        var restored = D3D12GeneratedStyleMaterialPreparation.Restore(withGenerated, profile, manifestBytes);
        Assert.Equal("genshin", restored.PipelineId);
        byte[] editedBytes = lightmap.Rgba.ToArray();
        editedBytes[0] ^= 127;
        var edited = restored.WithEditedMap(0, "lightmap", new("edited", 16, 16, editedBytes));
        var reRestored = D3D12GeneratedStyleMaterialPreparation.Restore(edited.SourceRest, edited.Profile, edited.ManifestBytes);
        Assert.Equal(edited.ManifestBytes, reRestored.ManifestBytes);
    }

    [Fact]
    public void HistoricalGenshinMetallicRestoreRemainsCompatibleAndRejectsModeMismatch()
    {
        var source = Source();
        var srcTex = source.Surface.Snapshot.Textures[0];
        var lightmap = new SceneTexture("GENERATED/mda-four-style-aux-v1/lightmap", 16, 16, new byte[16 * 16 * 4]);
        var matcap = new SceneTexture("GENERATED/mda-four-style-aux-v1/matcap", 16, 16, new byte[16 * 16 * 4]);
        var withGenerated = D3D12GeneratedEndfieldMaterialPreparation.ReplaceTextures(source, [srcTex, lightmap, matcap]);
        var layout = D3D12MaterialBindingLayout.Capture(withGenerated);
        var lightmapGuard = layout.CaptureTexture(1);
        var matcapGuard = layout.CaptureTexture(2);
        var metallicBinding = new StyleMaterialBindingData(
            "genshin",
            "metallic",
            new Dictionary<string, int> { ["lightmap"] = 1, ["matcap"] = 2 });
        var profile = new D3D12MaterialBindingProfile(
            "generated-genshin-metal",
            "Generated genshin metal",
            layout.Fingerprint,
            [new(0, D3D12CharacterMaterialRole.Body, pluginBindings: [metallicBinding], textureGuards: [lightmapGuard, matcapGuard])],
            layout.Version,
            pipelineId: "genshin");
        string sourceHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(srcTex.Rgba));
        var manifestObj = new JsonObject
        {
            ["schemaVersion"] = 2,
            ["generatorRevision"] = D3D12GeneratedStyleMaterialPreparation.GeneratorRevision,
            ["isGenerated"] = true,
            ["pipelineId"] = "genshin",
            ["profileStableId"] = "generated-genshin-metal",
            ["firstGeneratedOrdinal"] = 1,
            ["materials"] = new JsonArray(new JsonObject
            {
                ["localMaterialIndex"] = 0,
                ["sourceOrdinal"] = 0,
                ["sourceRgbaSha256"] = sourceHash,
                ["sourceWidth"] = 1,
                ["sourceHeight"] = 1,
                ["options"] = JsonNode.Parse(JsonSerializer.Serialize(new D3D12GeneratedPmxMapOptions(D3D12GeneratedPmxSurfaceKind.Metal, 16), new JsonSerializerOptions(JsonSerializerDefaults.Web))),
                ["outputs"] = new JsonArray(
                    new JsonObject
                    {
                        ["name"] = "lightmap",
                        ["guard"] = JsonNode.Parse(JsonSerializer.Serialize(lightmapGuard, new JsonSerializerOptions(JsonSerializerDefaults.Web))),
                        ["userEdited"] = false
                    },
                    new JsonObject
                    {
                        ["name"] = "matcap",
                        ["guard"] = JsonNode.Parse(JsonSerializer.Serialize(matcapGuard, new JsonSerializerOptions(JsonSerializerDefaults.Web))),
                        ["userEdited"] = false
                    })
            })
        };
        byte[] manifestBytes = System.Text.Encoding.UTF8.GetBytes(manifestObj.ToJsonString());
        var restored = D3D12GeneratedStyleMaterialPreparation.Restore(withGenerated, profile, manifestBytes);
        Assert.Equal("genshin", restored.PipelineId);
        byte[] editedBytes = matcap.Rgba.ToArray();
        editedBytes[0] ^= 127;
        var edited = restored.WithEditedMap(0, "matcap", new("edited-matcap", 16, 16, editedBytes));
        Assert.Equal(edited.ManifestBytes,
            D3D12GeneratedStyleMaterialPreparation.Restore(edited.SourceRest, edited.Profile, edited.ManifestBytes).ManifestBytes);

        var wrongModeProfile = new D3D12MaterialBindingProfile(
            profile.StableId,
            profile.Name,
            layout.Fingerprint,
            [new(0, D3D12CharacterMaterialRole.Body,
                pluginBindings: [new StyleMaterialBindingData("genshin", "hair-atlas", new Dictionary<string, int> { ["lightmap"] = 1, ["matcap"] = 2 })],
                textureGuards: [lightmapGuard, matcapGuard])],
            layout.Version,
            pipelineId: "genshin");
        Assert.Throws<InvalidDataException>(() => D3D12GeneratedStyleMaterialPreparation.Restore(withGenerated, wrongModeProfile, manifestBytes));
    }

    [Fact]
    public void GeneratedPmaSaveOptionsPreserveDistinctManifestPathsAndRejectDuplicates()
    {
        var source = SourceWithOutline();
        var endfield = D3D12GeneratedEndfieldMaterialPreparation.Prepare(
            source, [new(0, new(D3D12GeneratedPmxSurfaceKind.Cloth, 16))], "pma-ef", "PMA Endfield",
            TestContext.Current.CancellationToken);
        var style = Prepare(source, "star-rail", D3D12GeneratedPmxSurfaceKind.Cloth);

        Assert.Throws<ArgumentException>(() => D3D12GeneratedMaterialPma.ManifestPath(Guid.Empty));
        Assert.Throws<ArgumentException>(() => D3D12GeneratedStyleMaterialPma.ManifestPath(Guid.Empty));

        var composition = new SceneCompositionEditor();
        Guid endfieldId = composition.Add("endfield-actor", "endfield.pmx", ModelRole.Character, endfield.SourceRest).Id;
        Guid styleId = composition.Add("style-actor", "style.pmx", ModelRole.Character, style.SourceRest).Id;
        using var project = new SceneProjectSession(composition, new(), [], new NoPhysics(), cancellationToken: TestContext.Current.CancellationToken);

        string expectedEndfieldPath = "render-resources/generated-materials/" + endfieldId.ToString("N") + ".json";
        string expectedStylePath = "render-resources/generated-styles/" + styleId.ToString("N") + ".json";
        Assert.Equal(expectedEndfieldPath, D3D12GeneratedMaterialPma.ManifestPath(endfieldId));
        Assert.Equal(expectedStylePath, D3D12GeneratedStyleMaterialPma.ManifestPath(styleId));

        var extra = new PmaSaveOptions
        {
            AdditionalResources = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
            {
                ["render-resources/custom/note.txt"] = new byte[] { 1, 2, 3 }
            }
        };

        var endfieldSave = D3D12GeneratedMaterialPma.CreateSaveOptions(project, [new(endfieldId, endfield)], extra);
        Assert.Equal(endfield.ManifestBytes, endfieldSave.AdditionalResources[expectedEndfieldPath].ToArray());
        Assert.Equal(new byte[] { 1, 2, 3 }, endfieldSave.AdditionalResources["render-resources/custom/note.txt"].ToArray());

        var styleSave = D3D12GeneratedStyleMaterialPma.CreateSaveOptions(project, [new(styleId, style)], extra);
        Assert.Equal(style.ManifestBytes, styleSave.AdditionalResources[expectedStylePath].ToArray());
        Assert.Equal(new byte[] { 1, 2, 3 }, styleSave.AdditionalResources["render-resources/custom/note.txt"].ToArray());

        Assert.Throws<ArgumentException>(() => D3D12GeneratedMaterialPma.CreateSaveOptions(
            project, [new(endfieldId, endfield), new(endfieldId, endfield)]));
        Assert.Throws<ArgumentException>(() => D3D12GeneratedStyleMaterialPma.CreateSaveOptions(
            project, [new(styleId, style), new(styleId, style)]));

        var collidingEndfield = new PmaSaveOptions
        {
            AdditionalResources = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
            {
                [expectedEndfieldPath.ToUpperInvariant()] = new byte[] { 9 }
            }
        };
        var collidingStyle = new PmaSaveOptions
        {
            AdditionalResources = new Dictionary<string, ReadOnlyMemory<byte>>(StringComparer.Ordinal)
            {
                [expectedStylePath.ToUpperInvariant()] = new byte[] { 9 }
            }
        };
        Assert.Throws<ArgumentException>(() => D3D12GeneratedMaterialPma.CreateSaveOptions(
            project, [new(endfieldId, endfield)], collidingEndfield));
        Assert.Throws<ArgumentException>(() => D3D12GeneratedStyleMaterialPma.CreateSaveOptions(
            project, [new(styleId, style)], collidingStyle));

        Assert.Throws<ArgumentNullException>(() => D3D12GeneratedMaterialPma.CreateSaveOptions(project, [null!]));
        Assert.Throws<ArgumentNullException>(() => D3D12GeneratedMaterialPma.CreateSaveOptions(project, [new(endfieldId, null!)]));
        Assert.Throws<ArgumentNullException>(() => D3D12GeneratedStyleMaterialPma.CreateSaveOptions(project, [null!]));
        Assert.Throws<ArgumentNullException>(() => D3D12GeneratedStyleMaterialPma.CreateSaveOptions(project, [new(styleId, null!)]));
    }

    private static OriginalFrameScene SourceWithOutline()
    {
        var baseFrame = Source();
        var snapshot = baseFrame.Surface.Snapshot;
        var outline = new OriginalOutlineData(
            snapshot.Vertices.ToArray().Select(v => new OriginalOutlineVertex(v.Position, v.Normal, OriginalOutlineVertexMode.Expand, 1, 0)),
            [new(.18f, Vector4.One)]);
        return new(baseFrame.Surface, outline, new(Vector4.One, Matrix4x4.Identity, Vector3.Zero, 30, 1));
    }

    private sealed class NoPhysics : IProjectPhysicsBackendProvider
    {
        public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject obj) => throw new InvalidOperationException();
        public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings) => throw new InvalidOperationException();
    }

    internal static D3D12GeneratedStyleMaterialResult Prepare(OriginalFrameScene source, string pipeline, D3D12GeneratedPmxSurfaceKind kind)
        => D3D12GeneratedStyleMaterialPreparation.Prepare(source, [new(0, new(kind, 16))], pipeline,
            "generated-" + pipeline, "Generated " + pipeline, TestContext.Current.CancellationToken);

    internal static OriginalFrameScene Source()
    {
        SceneVertex[] vertices = [new(new(-.8f,-.8f,0),-Vector3.UnitZ,Vector2.Zero),
            new(new(.8f,-.8f,0),-Vector3.UnitZ,Vector2.UnitX), new(new(.8f,.8f,0),-Vector3.UnitZ,Vector2.One),
            new(new(-.8f,.8f,0),-Vector3.UnitZ,Vector2.UnitY)];
        return new(new(new SceneSnapshot(vertices, [0,2,1,0,3,2],
            [new("explicit",0,6,new(.5f,.4f,.3f,1),Vector3.Zero,new(.1f),10,0)],
            [new("original",1,1,[80,120,160,255])], lightDirection: -Vector3.UnitZ), [new(new(.6f,.65f,.75f))]));
    }
}
