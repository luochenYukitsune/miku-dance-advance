// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier2;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F12")]
public sealed class T2_F12_PersistenceNegativeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void T2_F12_01_PmaWithNonEmptyRequiredExtensionsFailsLoadExplicitly()
    {
        using var scope = new E2ETempScope();
        using var session = SyntheticAssetBuilders.CreateSceneProjectSession(scope.Subdir("scene"), out _, out _, cancellationToken: Token);

        string pmaPath = scope.FilePath("out/required.pma");
        PmaProjectStore.Save(pmaPath, session, new PmaSaveOptions { CacheDirectory = scope.Subdir("save-cache") }, Token);

        using (var zip = ZipFile.Open(pmaPath, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry("manifest.json")!;
            JsonNode manifest;
            using (var reader = new StreamReader(entry.Open()))
                manifest = JsonNode.Parse(reader.ReadToEnd())!;
            manifest["requiredExtensions"] = new JsonArray("org.foo.bar");
            entry.Delete();
            using var writer = new StreamWriter(zip.CreateEntry("manifest.json").Open());
            writer.Write(manifest.ToJsonString());
        }

        Assert.Throws<NotSupportedException>(() => PmaProjectStore.Load(
            pmaPath,
            scope.Subdir("load-cache"),
            SyntheticAssetBuilders.LoadModelAsset,
            new NoPhysicsProvider(),
            cancellationToken: Token));
    }

    [Fact]
    public void T2_F12_02_TamperedAdditionalResourceSha256FailsArchiveIntegrityValidation()
    {
        using var scope = new E2ETempScope();
        using var session = SyntheticAssetBuilders.CreateSceneProjectSession(scope.Subdir("scene"), out _, out _, cancellationToken: Token);

        byte[] payload = [1, 2, 3, 4, 5, 6, 7, 8];
        string sha = Convert.ToHexStringLower(SHA256.HashData(payload));

        string pmaPath = scope.FilePath("out/tampered-blob.pma");
        PmaProjectStore.Save(
            pmaPath,
            session,
            new PmaSaveOptions
            {
                CacheDirectory = scope.Subdir("save-cache"),
                AdditionalResources = new Dictionary<string, ReadOnlyMemory<byte>>
                {
                    ["render-resources/plugins/e2e.bad/blob.bin"] = payload
                }
            },
            Token);

        using (var zip = ZipFile.Open(pmaPath, ZipArchiveMode.Update))
        {
            var blobEntry = zip.GetEntry("blobs/" + sha)!;
            blobEntry.Delete();
            using var stream = zip.CreateEntry("blobs/" + sha).Open();
            stream.Write([99, 98, 97, 96, 95, 94, 93, 92]);
        }

        Assert.Throws<InvalidDataException>(() => PmaProjectStore.Load(
            pmaPath,
            scope.Subdir("load-cache"),
            SyntheticAssetBuilders.LoadModelAsset,
            new NoPhysicsProvider(),
            cancellationToken: Token));
    }

    [Fact]
    public void T2_F12_04_PmaWithPmmAccessoryTracksWithoutTraditionalAssetsRejectsPmcConversionCleanly()
    {
        using var scope = new E2ETempScope();
        var pmxModel = SyntheticAssetBuilders.CreateMinimalPmxModel();
        string modelDir = scope.Subdir("scene-acc");
        string pmxPath = Path.Combine(modelDir, "actor.pmx");
        File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(pmxModel));
        File.WriteAllBytes(Path.Combine(modelDir, "texture.png"), SyntheticAssetBuilders.CreateSolidPng2x2(180, 180, 220));
        var asset = EditorProjectWorkspace.CreateModelAsset(pmxModel, pmxPath, Token);
        var composition = new SceneCompositionEditor();
        var obj = composition.Add("actor", pmxPath, ModelRole.Character, asset.Source);
        var motionAsset = SceneMotionAsset.FromMotion(SyntheticAssetBuilders.CreateMinimalVmdMotion(), "actor.vmd");
        var actorMotion = new SceneActorMotion(obj.Id, pmxModel, motionAsset.Motion, PhysicsEnabled: false, Asset: motionAsset);
        var sceneMotion = SceneMotionAsset.FromMotion(new VmdMotion
        {
            CameraKeyframes = [new() { Frame = 0, Interest = new(0, 10, 0), Distance = -45, ViewAngle = 30 }]
        }, "scene.vmd");
        byte[] boneCurve = Enumerable.Repeat(new byte[] { 20, 20, 107, 107 }, 4).SelectMany(b => b).ToArray();
        byte[] camCurve = Enumerable.Repeat(new byte[] { 20, 20, 107, 107 }, 6).SelectMany(b => b).ToArray();
        var pmmModel = new PmmModel
        {
            Index = 0,
            DrawOrderIndex = 0,
            TransformOrderIndex = 0,
            Visible = true,
            Name = new(0, pmxModel.Name, []),
            Path = new(0, pmxPath, []),
            BoneNames = pmxModel.Bones.Select(static b => new PmmString(0, b.Name, [])).ToArray(),
            SelectedMorphIndices = [-1, -1, -1, -1],
            InitialBoneKeyframes = pmxModel.Bones.Select((_, i) => new PmmBoneKeyframe
            {
                RecordIndex = i,
                ObjectIndex = i,
                NextIndex = 0,
                Rotation = Quaternion.Identity,
                Interpolation = boneCurve
            }).ToArray(),
            BoneKeyframes = [],
            BoneStates = pmxModel.Bones.Select((_, i) => new PmmBoneState(i, Vector3.Zero, Quaternion.Identity, false, false, 0)).ToArray(),
            OutsideParentSubjectBoneIndices = [],
            InitialModelKeyframe = new() { Visible = true, OutsideParents = [], NextIndex = 0 },
            ModelKeyframes = [],
            OutsideParentStates = [],
        };
        var pmmDoc = new PmmDocument
        {
            Version = 2,
            AnsiCodePage = 932,
            PanelStates = new byte[7],
            Models = [pmmModel],
            Accessories = [new PmmAccessory { Index = 0, Path = new(0, "props/tree.x", []) }],
            AccessoryNames = [new(0, "tree.x", [])],
            OutputWidth = 96,
            OutputHeight = 72,
            CameraFov = 45,
            CurrentFrame = 0,
            Light = new() { Color = Vector3.One, Direction = -Vector3.UnitY, InitialKeyframe = new() { Color = Vector3.One, Direction = -Vector3.UnitY } },
            Settings = new() { CameraLookAtModelIndex = -1, CameraLookAtBoneIndex = -1, EdgeColorRgb = new int[3], UnknownMatrix = new byte[64], PreferredFps = 30 },
            Camera = new()
            {
                Position = new(0, 0, -4),
                Perspective = true,
                InitialKeyframe = new() { Distance = -4, Fov = 45, Perspective = true, ParentModelIndex = -1, ParentBoneIndex = -1, Interpolation = camCurve }
            }
        };
        var pmmControls = ScenePmmControlState.Create(pmmDoc, [new(obj.Id, 0, pmxModel)]);
        using var session = new SceneProjectSession(
            composition,
            new SceneLightingEditor(),
            [actorMotion],
            new NoPhysicsProvider(),
            new ProjectSettings(),
            [],
            sceneMotion,
            [],
            0,
            Token,
            pmmControls);

        string pmaPath = scope.FilePath("conv/with-acc.pma");
        PmaProjectStore.Save(pmaPath, session, new PmaSaveOptions { CacheDirectory = scope.Subdir("save-cache") }, Token);

        string pmcOut = scope.FilePath("conv/failed.pmc");
        Assert.Throws<NotSupportedException>(() => PmaProjectStore.ConvertPackage(pmaPath, pmcOut, scope.Subdir("conv-cache"), Token));
        Assert.False(File.Exists(pmcOut));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(pmcOut)!, "*.tmp"));
    }

    [Fact]
    public async Task T2_F12_03_UnknownPluginExtensionAndResourcePreservedBitForBitAcrossWorkspaceEdit()
    {
        using var scope = new E2ETempScope();
        using var session = SyntheticAssetBuilders.CreateSceneProjectSession(scope.Subdir("scene"), out _, out _, cancellationToken: Token);

        using var extDoc = JsonDocument.Parse("{\"nested\":{\"flag\":true,\"weight\":0.333}}");
        byte[] blobBytes = [11, 22, 33, 44, 55, 66, 77];

        string pma1 = scope.FilePath("proj/unknown.pma");
        PmaProjectStore.Save(
            pma1,
            session,
            new PmaSaveOptions
            {
                CacheDirectory = scope.Subdir("save-1"),
                OptionalExtensions = new Dictionary<string, JsonElement> { ["plugin.thirdparty.blob"] = extDoc.RootElement.Clone() },
                AdditionalResources = new Dictionary<string, ReadOnlyMemory<byte>> { ["render-resources/plugins/thirdparty/data.bin"] = blobBytes }
            },
            Token);

        string pma2 = scope.FilePath("proj/resaved.pma");
        using (var ws = new EditorProjectWorkspace
        {
            PackageCacheDirectory = scope.Subdir("open-1"),
            PhysicsProviderFactory = static () => new NoPhysicsProvider()
        })
        {
            ws.Open(pma1, Token);
            var wsSvc = HeadlessUiHarness.CreateScopedWorkspaceService(ws, PluginCapabilities.All);
            var edit = await wsSvc.EditAsync("MoveModel", tx =>
            {
                var id = tx.Snapshot.Scene.Models[0].ObjectId;
                tx.SetModelTransform(id, new Vector3(2, 0, 0), Quaternion.Identity, 1f);
                return ValueTask.CompletedTask;
            }, Token);
            Assert.True(edit.Succeeded, edit.ErrorMessage);
            ws.Save(pma2, Token);
        }

        JsonElement? preservedExt = SyntheticAssetBuilders.TryGetOptionalExtension(pma2, "plugin.thirdparty.blob");
        Assert.NotNull(preservedExt);
        Assert.True(JsonElement.DeepEquals(extDoc.RootElement, preservedExt.Value));
        Assert.Equal(blobBytes, SyntheticAssetBuilders.ReadPackagedBlob(pma2, "render-resources/plugins/thirdparty/data.bin"));
    }

    [Fact]
    public void T2_F12_05_EmptyPostProcessStackOpensWithDefaultsAndMalformedSkyRejectsCleanly()
    {
        using var scope = new E2ETempScope();
        using var session = SyntheticAssetBuilders.CreateSceneProjectSession(scope.Subdir("scene"), out _, out _, cancellationToken: Token);

        string validEmptyPath = scope.FilePath("proj/empty-pp.pma");
        using var emptyStack = JsonDocument.Parse("{\"version\":1,\"entries\":[]}");
        using var defaultSky = JsonDocument.Parse("{\"version\":1,\"enabled\":false}");

        PmaProjectStore.Save(
            validEmptyPath,
            session,
            new PmaSaveOptions
            {
                CacheDirectory = scope.Subdir("save-valid"),
                OptionalExtensions = new Dictionary<string, JsonElement>
                {
                    [PmaProjectStore.PostProcessStackExtensionName] = emptyStack.RootElement.Clone(),
                    [PmaProjectStore.SkyEnvironmentExtensionName] = defaultSky.RootElement.Clone()
                }
            },
            Token);

        using (var ws = new EditorProjectWorkspace
        {
            PackageCacheDirectory = scope.Subdir("open-valid"),
            PhysicsProviderFactory = static () => new NoPhysicsProvider()
        })
        {
            ws.Open(validEmptyPath, Token);
            Assert.Single(ws.Session!.Objects);
            Assert.False(ws.SkyEnvironment.Enabled);
            Assert.Empty(ws.PostProcessStack);
        }

        string malformedPath = scope.FilePath("proj/malformed-opt.pma");
        using var badArrayStack = JsonDocument.Parse("[]");
        using var malformedSky = JsonDocument.Parse("{\"version\":1,\"enabled\":\"not-a-bool\"}");

        PmaProjectStore.Save(
            malformedPath,
            session,
            new PmaSaveOptions
            {
                CacheDirectory = scope.Subdir("save-bad"),
                OptionalExtensions = new Dictionary<string, JsonElement>
                {
                    [PmaProjectStore.PostProcessStackExtensionName] = badArrayStack.RootElement.Clone(),
                    [PmaProjectStore.SkyEnvironmentExtensionName] = malformedSky.RootElement.Clone()
                }
            },
            Token);

        using var badWs = new EditorProjectWorkspace
        {
            PackageCacheDirectory = scope.Subdir("open-bad"),
            PhysicsProviderFactory = static () => new NoPhysicsProvider()
        };
        Assert.Throws<InvalidDataException>(() => badWs.Open(malformedPath, Token));
        Assert.Null(badWs.Session);
    }
}
