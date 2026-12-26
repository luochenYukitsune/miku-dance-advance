// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using System.Numerics;
using System.Text.Json;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Formats.Interchange;
using Yukiori.Physics;
using Xunit;

namespace Yukiori.Application.Tests;

public sealed class PluginInterchangeAndExtensionCodecTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mda-m3-app-tests-" + Guid.NewGuid().ToString("N"));
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public PluginInterchangeAndExtensionCodecTests() => Directory.CreateDirectory(_directory);

    [Fact]
    public void NeutralMeshConverterProducesValidPmxAndTexturesForPmaRoundTripWithoutPlugins()
    {
        byte[] rgbaTex =
        [
            255, 0, 0, 255,   0, 255, 0, 255,
            0, 0, 255, 255,   255, 255, 255, 128
        ];
        var mesh = new NeutralImportedMesh(
            "ImportedCube",
            [
                new NeutralImportedVertex(new Vector3(0, 0, 0), Vector3.UnitZ, new Vector2(0, 0), [0], [1f]),
                new NeutralImportedVertex(new Vector3(1, 0, 0), Vector3.UnitZ, new Vector2(1, 0), [0, 1], [0.25f, 0.75f]),
                new NeutralImportedVertex(new Vector3(0, 1, 0), Vector3.UnitZ, new Vector2(0, 1), [0, 1, 2], [0.2f, 0.3f, 0.5f]),
                new NeutralImportedVertex(new Vector3(1, 1, 0), Vector3.UnitZ, new Vector2(1, 1))
            ],
            [0, 1, 2, 1, 3, 2],
            [
                new NeutralImportedMaterial("BodyMat", Vector4.One, new Vector3(0.5f), 10f, new Vector3(0.3f), DiffuseTextureIndex: 0, BothFaces: true)
            ],
            [
                new NeutralImportedTexture("albedo", 2, 2, NeutralImportedPixelFormat.Rgba8Unorm, rgbaTex)
            ],
            [
                new NeutralImportedBone("Root", -1, Vector3.Zero, true, true),
                new NeutralImportedBone("ChildA", 0, new Vector3(0, 1, 0)),
                new NeutralImportedBone("ChildB", 0, new Vector3(1, 0, 0))
            ],
            [
                new NeutralImportedMorph("Lift", 1, 1, new Dictionary<int, Vector3> { [2] = new Vector3(0, 0.2f, 0) })
            ]);

        string stageDir = Path.Combine(_directory, "staged-mesh");
        string pmxPath = PluginAssetInterchangeConverters.StageImportedMeshToDirectory(mesh, stageDir);
        Assert.True(File.Exists(pmxPath));
        Assert.True(File.Exists(Path.Combine(stageDir, "tex_0000.png")));

        // Verify PmxReader parses it cleanly and saves into a .pma with empty RequiredExtensions
        PmxModel pmx;
        using (var fs = File.OpenRead(pmxPath))
            pmx = PmxReader.Read(fs);
        Assert.Equal("ImportedCube", pmx.Name);
        Assert.Equal(4, pmx.Vertices.Count);
        Assert.Equal(2, pmx.Faces.Count);
        Assert.Equal(3, pmx.Bones.Count);
        Assert.Single(pmx.Morphs);

        var rest = Rest(pmx);
        var composition = new SceneCompositionEditor();
        composition.Add("ImportedCube", pmxPath, ModelRole.Character, rest);
        using var session = new SceneProjectSession(composition, new(), [], new NoPhysics(), cancellationToken: Token);

        string pmaPath = Path.Combine(_directory, "imported.pma");
        PmaProjectStore.Save(pmaPath, session, new PmaSaveOptions { CacheDirectory = Path.Combine(_directory, "save-cache") }, Token);

        // Delete staged disk files to confirm .pma is 100% self-contained
        Directory.Delete(stageDir, recursive: true);

        using var loaded = PmaProjectStore.Load(pmaPath, Path.Combine(_directory, "load-cache"), LoadPmxAsset, new NoPhysics(), cancellationToken: Token);
        Assert.Single(loaded.Session.Objects);
        Assert.Equal("ImportedCube", loaded.Session.Objects[0].Name);
    }

    [Fact]
    public void NeutralMotionPoseAndLightPackConvertersProduceValidTargets()
    {
        var motion = new NeutralImportedMotion(
            "Dance",
            [new NeutralImportedBoneKeyframe("Root", 10, new Vector3(1, 2, 3), Quaternion.Identity)],
            [new NeutralImportedMorphKeyframe("Smile", 12, 0.6f)],
            [new NeutralImportedIkKeyframe(0, true, new Dictionary<string, bool> { ["IK"] = true })],
            [new NeutralImportedCameraKeyframe(5, new Vector3(0, 10, 0), Vector3.Zero, -30f, 40f, true)],
            [new NeutralImportedLightKeyframe(5, Vector3.One, new Vector3(0, -1, 0))],
            [new NeutralImportedSelfShadowKeyframe(5, 1, 100f)]);

        var (actorMotion, sceneMotion) = PluginAssetInterchangeConverters.ConvertMotionToVmd(motion, "Miku");
        Assert.NotNull(actorMotion);
        Assert.NotNull(sceneMotion);
        Assert.Single(actorMotion!.BoneKeyframes);
        Assert.Single(actorMotion.MorphKeyframes);
        Assert.Single(actorMotion.IkKeyframes);
        Assert.Single(sceneMotion!.CameraKeyframes);
        Assert.Single(sceneMotion.LightKeyframes);
        Assert.Single(sceneMotion.SelfShadowKeyframes);

        var pose = new NeutralImportedPose(
            "Wave",
            [new NeutralImportedBonePose("Root", new Vector3(0, 1, 0), Quaternion.Identity)],
            [new NeutralImportedMorphPose("Smile", 0.5f)]);
        var vpd = PluginAssetInterchangeConverters.ConvertPoseToVpd(pose);
        Assert.Equal("Wave", vpd.ParentFileName);
        Assert.Single(vpd.Bones);
        Assert.Single(vpd.Morphs);

        var lightId = Guid.NewGuid();
        var groupId = Guid.NewGuid();
        var stageId = Guid.NewGuid();
        var pack = new NeutralImportedLightPack(
            "StudioPack",
            [new NeutralImportedNativeLight(lightId, "Key", SceneLightKind.Area, new Vector3(2, 3, 4), Quaternion.Identity, Vector3.One, Intensity: 3f,
                GroupId: groupId, ParentObjectId: stageId, ReceiverMode: SceneLightReceiverMode.StageAndCharacters, ReceiverObjectIds: [stageId], AreaSize: new Vector2(2f, 2f))],
            [new NeutralImportedLightGroup(groupId, "MainGroup", Enabled: true, Intensity: 1.5f)],
            new SceneLightingSettings(0.25f, 0.5f));
        var snapshot = PluginAssetInterchangeConverters.ConvertLightPackToSnapshot(pack);
        var light = Assert.Single(snapshot.Lights);
        Assert.Equal(new SceneLightParent(stageId), light.Parent);
        Assert.Equal(new SceneLightReceivers(SceneLightReceiverMode.StageAndCharacters, [stageId]), light.Receivers);
        Assert.Single(snapshot.Groups);
        Assert.Equal(0.25f, snapshot.Settings.EnvironmentStrength);
        Assert.Equal(0.5f, snapshot.Settings.ExposureEv);
    }

    [Fact]
    public void RemovedAdditionalResourcesAndRemovedOptionalExtensionsOmitRetainedEntriesOnSave()
    {
        using var project = CreateSimpleProject();
        string pma1 = Path.Combine(_directory, "step1.pma");
        string pma2 = Path.Combine(_directory, "step2.pma");

        PmaProjectStore.Save(pma1, project, new PmaSaveOptions
        {
            CacheDirectory = Path.Combine(_directory, "c1"),
            OptionalExtensions = new Dictionary<string, JsonElement>
            {
                ["plugin.demo.keep"] = JsonSerializer.SerializeToElement(new { a = 1 }),
                ["plugin.demo.drop"] = JsonSerializer.SerializeToElement(new { b = 2 })
            },
            AdditionalResources = new Dictionary<string, ReadOnlyMemory<byte>>
            {
                ["render-resources/plugins/demo/keep.bin"] = new byte[] { 1, 2, 3 },
                ["render-resources/plugins/demo/drop.bin"] = new byte[] { 4, 5, 6 }
            }
        }, Token);

        using (var loaded1 = PmaProjectStore.Load(pma1, Path.Combine(_directory, "l1"), LoadPmxAsset, new NoPhysics(), cancellationToken: Token))
        {
            PmaProjectStore.Save(pma2, loaded1.Session, new PmaSaveOptions
            {
                CacheDirectory = Path.Combine(_directory, "c2"),
                RemovedOptionalExtensions = new HashSet<string>(StringComparer.Ordinal) { "plugin.demo.drop" },
                RemovedAdditionalResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "render-resources/plugins/demo/drop.bin" }
            }, Token);
        }

        using var loaded2 = PmaProjectStore.Load(pma2, Path.Combine(_directory, "l2"), LoadPmxAsset, new NoPhysics(), cancellationToken: Token);
        Assert.True(loaded2.OptionalExtensions.ContainsKey("plugin.demo.keep"));
        Assert.False(loaded2.OptionalExtensions.ContainsKey("plugin.demo.drop"));
        Assert.Contains("render-resources/plugins/demo/keep.bin", loaded2.ResourcePaths);
        Assert.DoesNotContain("render-resources/plugins/demo/drop.bin", loaded2.ResourcePaths);
    }

    [Fact]
    public void PmaExtensionCodecsRoundTripAndArchiveCleanlyThroughPmc()
    {
        var styleGlobals = new PmaStyleGlobalParametersDocument(new Dictionary<string, PmaPluginParameterBag>
        {
            ["star-rail"] = new PmaPluginParameterBag(
                "star-rail",
                "global",
                NumberValues: new Dictionary<string, double> { ["rimScale"] = 1.25 },
                BoolValues: new Dictionary<string, bool> { ["useHairHighlight"] = true },
                VectorValues: new Dictionary<string, float[]> { ["shadowTint"] = [0.9f, 0.8f, 0.85f] })
        });
        var postStack = new PmaPostProcessStackDocument(
        [
            new PmaPostProcessStackEntry("demo.vignette", true, new PmaPluginParameterBag("demo.vignette", "pp", NumberValues: new Dictionary<string, double> { ["intensity"] = 0.4 })),
            new PmaPostProcessStackEntry("demo.grain", false)
        ]);
        var skyEnv = new PmaSkyEnvironmentDocument(true, "demo.studio-sky", new PmaPluginParameterBag("demo.studio-sky", "sky", NumberValues: new Dictionary<string, double> { ["exposure"] = 0.7 }));

        var styleJson = PmaPluginExtensionCodecs.EncodeStyleGlobalParameters(styleGlobals)!.Value;
        var postJson = PmaPluginExtensionCodecs.EncodePostProcessStack(postStack)!.Value;
        var skyJson = PmaPluginExtensionCodecs.EncodeSkyEnvironment(skyEnv)!.Value;

        var decodedGlobals = PmaPluginExtensionCodecs.DecodeStyleGlobalParameters(styleJson);
        var decodedPost = PmaPluginExtensionCodecs.DecodePostProcessStack(postJson);
        var decodedSky = PmaPluginExtensionCodecs.DecodeSkyEnvironment(skyJson);

        Assert.Equal(1.25, decodedGlobals.Styles["star-rail"].NumberValues!["rimScale"]);
        Assert.Equal(2, decodedPost.Entries.Count);
        Assert.Equal("demo.vignette", decodedPost.Entries[0].EffectId);
        Assert.True(decodedSky.Enabled);
        Assert.Equal("demo.studio-sky", decodedSky.EnvironmentId);

        using var project = CreateSimpleProject();
        string pmaPath = Path.Combine(_directory, "codecs.pma");
        string pmcPath = Path.Combine(_directory, "codecs.pmc");
        string restoredPath = Path.Combine(_directory, "codecs-restored.pma");

        PmaProjectStore.Save(pmaPath, project, new PmaSaveOptions
        {
            CacheDirectory = Path.Combine(_directory, "sc"),
            OptionalExtensions = new Dictionary<string, JsonElement>
            {
                [PmaProjectStore.StyleGlobalParametersExtensionName] = styleJson,
                [PmaProjectStore.PostProcessStackExtensionName] = postJson,
                [PmaProjectStore.SkyEnvironmentExtensionName] = skyJson
            }
        }, Token);

        var toClassic = PmaProjectStore.ConvertPackage(pmaPath, pmcPath, _directory, Token,
            prepareMissingClassicToons: _ => DefaultToon(project.Objects[0].Id));
        Assert.Contains(PmaProjectStore.StyleGlobalParametersExtensionName, toClassic.OmittedExtensions);
        Assert.Contains(PmaProjectStore.PostProcessStackExtensionName, toClassic.OmittedExtensions);
        Assert.Contains(PmaProjectStore.SkyEnvironmentExtensionName, toClassic.OmittedExtensions);

        var backToModern = PmaProjectStore.ConvertPackage(pmcPath, restoredPath, _directory, Token);
        Assert.True(backToModern.RestoredArchive);

        using var restored = PmaProjectStore.Load(restoredPath, Path.Combine(_directory, "lr"), LoadPmxAsset, new NoPhysics(), cancellationToken: Token);
        var rGlobals = PmaPluginExtensionCodecs.DecodeStyleGlobalParameters(restored.OptionalExtensions[PmaProjectStore.StyleGlobalParametersExtensionName]);
        var rPost = PmaPluginExtensionCodecs.DecodePostProcessStack(restored.OptionalExtensions[PmaProjectStore.PostProcessStackExtensionName]);
        var rSky = PmaPluginExtensionCodecs.DecodeSkyEnvironment(restored.OptionalExtensions[PmaProjectStore.SkyEnvironmentExtensionName]);
        Assert.Equal(1.25, rGlobals.Styles["star-rail"].NumberValues!["rimScale"]);
        Assert.Equal("demo.grain", rPost.Entries[1].EffectId);
        Assert.False(rPost.Entries[1].Enabled);
        Assert.Equal("demo.studio-sky", rSky.EnvironmentId);
    }

    [Fact]
    public void SceneProjectEditSetDefaultRenderingStyleCombinesAtomicallyAndUndoRestores()
    {
        using var project = CreateSimpleProject();
        var modelId = project.Objects[0].Id;

        project.Edit(edit =>
        {
            edit.SetDefaultRenderingStyle(new RenderingPresetReference("star-rail"));
            edit.Composition.SetObjectMetadata(modelId, "RenamedActor", ModelRole.Character);
        }, Token);

        Assert.Equal("star-rail", project.RenderingStyles.DefaultStyle.StableId);
        Assert.Equal("RenamedActor", project.Objects[0].Name);

        Assert.True(project.Undo(Token));
        Assert.Equal("mmd", project.RenderingStyles.DefaultStyle.StableId);
        Assert.Equal("actor", project.Objects[0].Name);
    }

    [Fact]
    public void NeutralMeshConverter_RetainsTop4DominantWeights_CoalescesDuplicates_AndValidatesOutOfRangeSlotsPast4()
    {
        var mesh = new NeutralImportedMesh(
            "SkinnedMesh",
            [
                // 5 weights where slot 4 (bone 4) is dominant (0.80)
                new NeutralImportedVertex(
                    Vector3.Zero, Vector3.UnitZ, Vector2.Zero,
                    BoneIndices: [0, 1, 2, 3, 4],
                    BoneWeights: [0.05f, 0.05f, 0.05f, 0.05f, 0.80f]),
                // Duplicate bone indices coalesced across >4 slots -> only 2 unique bones -> Bdef2
                new NeutralImportedVertex(
                    Vector3.UnitX, Vector3.UnitZ, Vector2.UnitX,
                    BoneIndices: [1, 0, 1, -1, 1],
                    BoneWeights: [0.2f, 0.2f, 0.3f, 0.9f, 0.3f]),
                new NeutralImportedVertex(Vector3.UnitY, Vector3.UnitZ, Vector2.UnitY)
            ],
            [0, 1, 2],
            [new NeutralImportedMaterial("Mat", Vector4.One, Vector3.Zero, 5f, Vector3.One)],
            [],
            [
                new NeutralImportedBone("B0", -1, Vector3.Zero),
                new NeutralImportedBone("B1", 0, Vector3.UnitY),
                new NeutralImportedBone("B2", 0, Vector3.UnitX),
                new NeutralImportedBone("B3", 0, Vector3.UnitZ),
                new NeutralImportedBone("B4", 0, -Vector3.UnitX)
            ]);

        string stageDir = Path.Combine(_directory, "top4-mesh");
        string pmxPath = PluginAssetInterchangeConverters.StageImportedMeshToDirectory(mesh, stageDir);
        using var fs = File.OpenRead(pmxPath);
        var pmx = PmxReader.Read(fs);

        var v0 = pmx.Vertices[0];
        Assert.Equal(PmxVertexWeightType.Bdef4, v0.WeightType);
        Assert.Contains(4, v0.BoneIndices);
        Assert.Equal(4, v0.BoneIndices[0]);
        Assert.Equal(0.80f / 0.95f, v0.BoneWeights[0], 3);
        Assert.Equal(1.0f, v0.BoneWeights.Sum(), 4);

        var v1 = pmx.Vertices[1];
        Assert.Equal(PmxVertexWeightType.Bdef2, v1.WeightType);
        Assert.Equal(1, v1.BoneIndices[0]);
        Assert.Equal(0, v1.BoneIndices[1]);
        Assert.Equal(0.8f, v1.BoneWeights[0], 4);
        Assert.Equal(0.2f, v1.BoneWeights[1], 4);
        Assert.Equal(1.0f, v1.BoneWeights[0] + v1.BoneWeights[1], 5);

        // Out-of-range bone index at slot >= 4 must still throw ArgumentOutOfRangeException
        var badMesh = new NeutralImportedMesh(
            "BadSkinnedMesh",
            [
                new NeutralImportedVertex(
                    Vector3.Zero, Vector3.UnitZ, Vector2.Zero,
                    BoneIndices: [0, 1, 2, 3, 99],
                    BoneWeights: [0.2f, 0.2f, 0.2f, 0.2f, 0.2f]),
                new NeutralImportedVertex(Vector3.UnitX, Vector3.UnitZ, Vector2.Zero),
                new NeutralImportedVertex(Vector3.UnitY, Vector3.UnitZ, Vector2.Zero)
            ],
            [0, 1, 2],
            [new NeutralImportedMaterial("Mat", Vector4.One, Vector3.Zero, 5f, Vector3.One)],
            [],
            [
                new NeutralImportedBone("B0", -1, Vector3.Zero),
                new NeutralImportedBone("B1", 0, Vector3.UnitY),
                new NeutralImportedBone("B2", 0, Vector3.UnitX),
                new NeutralImportedBone("B3", 0, Vector3.UnitZ)
            ]);
        Assert.Throws<ArgumentOutOfRangeException>(() => PluginAssetInterchangeConverters.ConvertMeshToPmx(badMesh));
    }

    private static NeutralMeshConversionInput MeshWithUnmappedPhysics(ConversionFidelity fidelity, bool retained)
    {
        const string id = "test.spring";
        return new("Triangle",
            [new(Vector3.Zero, Vector3.UnitZ, default, [0], [1]),
             new(Vector3.UnitX, Vector3.UnitZ, default, [0], [1]),
             new(Vector3.UnitY, Vector3.UnitZ, default, [0], [1])],
            [0, 1, 2], [new("Red", Vector4.One, default, 5, default)], [],
            Bones: [new("Root", -1, Vector3.Zero)],
            UnmappedFeatures: [new(ConversionDiagnosticCategory.Physics, id, "Custom spring", fidelity, retained)],
            SourceMetadata: retained ? new("test", "triangle", proprietaryExtensions:
                [ProprietaryExtensionPayload.FromBytes(id, new byte[] { 13, 42, 75 })]) : null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnmappedPhysicsCannotClaimPreservedBeforeStaging(bool retained)
    {
        var input = MeshWithUnmappedPhysics(ConversionFidelity.Preserved, retained);
        string stage = Path.Combine(_directory, "rejected");
        int reviews = 0;
        var error = await Assert.ThrowsAsync<ArgumentException>(async () =>
        {
            var conversion = NeutralMeshConversionCore.ConvertToPmx(input);
            await PluginAssetInterchangeConverters.StageReviewedMeshAsync(
                conversion, stage, _ => { reviews++; return Task.FromResult(false); }, Token);
        });

        Assert.Equal("unmappedFeatures", error.ParamName);
        Assert.Equal(0, reviews);
        Assert.False(Directory.Exists(stage));
        Assert.Throws<ArgumentException>("unmappedFeatures", () => NeutralMeshConversionCore.InspectForPmx(input));
    }

    [Theory]
    [InlineData(ConversionFidelity.Lost)]
    [InlineData(ConversionFidelity.Truncated)]
    [InlineData(ConversionFidelity.Approximated)]
    public async Task UnmappedPhysicsStillRequiresReviewWithRecoveryData(ConversionFidelity fidelity)
    {
        var input = MeshWithUnmappedPhysics(fidelity, retained: true);
        var conversion = NeutralMeshConversionCore.ConvertToPmx(input);
        var report = conversion.Diagnostics;
        Assert.Equal(NeutralMeshConversionCore.InspectForPmx(input).Entries, report.Entries);
        var change = Assert.Single(report.Entries, e => e.Fidelity != ConversionFidelity.Preserved);
        Assert.Equal(ConversionDiagnosticCodes.PhysicsExternalFeatureLost, change.Code);
        Assert.Equal(fidelity, change.Fidelity);
        Assert.True(change.RecoverableFromSourceMetadata);
        Assert.True(report.RequiresPreWriteNotice);

        string stage = Path.Combine(_directory, "declined");
        int reviews = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PluginAssetInterchangeConverters.StageReviewedMeshAsync(conversion, stage, seen =>
            {
                reviews++;
                Assert.Same(report, seen);
                Assert.False(Directory.Exists(stage));
                return Task.FromResult(false);
            }, Token));
        Assert.Equal(1, reviews);
        Assert.False(Directory.Exists(stage));
        Assert.True(report.SourceMetadata!.TryGetExtension("test.spring", out var payload));
        Assert.Equal(new byte[] { 13, 42, 75 }, payload!.ToByteArray());
    }

    [Fact]
    public void LegacyNeutralImportedMeshAdapter_DelegatesToNeutralMeshConversionCoreForMorphDiagnosticsAndSubmeshes()
    {
        var legacyMesh = new NeutralImportedMesh(
            "LegacyAvatar",
            [
                new NeutralImportedVertex(new Vector3(0, 0, 0), Vector3.UnitZ, Vector2.Zero, [0], [1f]),
                new NeutralImportedVertex(new Vector3(1, 0, 0), Vector3.UnitZ, Vector2.UnitX, [0], [1f]),
                new NeutralImportedVertex(new Vector3(0, 1, 0), Vector3.UnitZ, Vector2.UnitY, [0], [1f]),
                new NeutralImportedVertex(new Vector3(1, 1, 0), Vector3.UnitZ, Vector2.One, [0], [1f])
            ],
            [0, 1, 2, 2, 1, 3],
            [
                new NeutralImportedMaterial("Upper", Vector4.One, Vector3.Zero, 5f, new Vector3(0.5f)),
                new NeutralImportedMaterial("Lower", new Vector4(0.8f, 0.8f, 0.9f, 1f), Vector3.Zero, 5f, new Vector3(0.5f))
            ],
            [],
            [new NeutralImportedBone("Root", -1, Vector3.Zero, true, true)],
            [
                new NeutralImportedMorph("HeadBoneMorph", 3, (byte)PmxMorphType.Bone, new Dictionary<int, Vector3> { [1] = new Vector3(0, 0.2f, 0) }),
                new NeutralImportedMorph("BlinkPos", 2, (byte)PmxMorphType.Position, new Dictionary<int, Vector3> { [0] = new Vector3(0, -0.1f, 0) })
            ]);

        var result = PluginAssetInterchangeConverters.ConvertMeshToPmxWithDiagnostics(
            legacyMesh,
            submeshes:
            [
                new SubmeshMaterialRange(0, 0, 3),
                new SubmeshMaterialRange(1, 3, 3)
            ]);

        byte[] pmxBytes = PmxWriter.ToBytes(result.Package.Model);
        using var ms = new MemoryStream(pmxBytes, writable: false);
        PmxModel pmx = PmxReader.Read(ms);

        Assert.Equal(3, pmx.Materials[0].FaceVertexCount);
        Assert.Equal(3, pmx.Materials[1].FaceVertexCount);
        var keptMorph = Assert.Single(pmx.Morphs);
        Assert.Equal("BlinkPos", keptMorph.Name);
        Assert.Equal(PmxMorphType.Position, keptMorph.Type);

        var lost = Assert.Single(result.Diagnostics.GetByFidelity(ConversionFidelity.Lost));
        Assert.Equal(ConversionDiagnosticCodes.MorphPayloadMismatchLost, lost.Code);
        Assert.Equal("Morph[HeadBoneMorph]", lost.Target);

        // Verify legacy ConvertMeshToPmx also routes through the same core (no silent coercion of non-Position morph)
        ConvertedPmxModelPackage legacyPkg = PluginAssetInterchangeConverters.ConvertMeshToPmx(legacyMesh);
        var legacyKeptMorph = Assert.Single(legacyPkg.Model.Morphs);
        Assert.Equal("BlinkPos", legacyKeptMorph.Name);
    }

    [Fact]
    public void ToConversionInput_MapsAllPixelFormatsExplicitlyAndRejectsUnknownEnumValue()
    {
        var vertices = new NeutralImportedVertex[]
        {
            new(Vector3.Zero, Vector3.UnitZ, Vector2.Zero),
            new(Vector3.UnitX, Vector3.UnitZ, Vector2.UnitX),
            new(Vector3.UnitY, Vector3.UnitZ, Vector2.UnitY)
        };
        var materials = new NeutralImportedMaterial[]
        {
            new("Mat", Vector4.One, Vector3.Zero, 4f, Vector3.One)
        };

        var allFormatsMesh = new NeutralImportedMesh(
            "PixelFormatMatrix",
            vertices,
            [0, 1, 2],
            materials,
            [
                new("t0", 1, 1, NeutralImportedPixelFormat.Rgba8Unorm, new byte[4]),
                new("t1", 1, 1, NeutralImportedPixelFormat.Rgba8UnormSrgb, new byte[4]),
                new("t2", 1, 1, NeutralImportedPixelFormat.Rgba16Float, new byte[8]),
                new("t3", 1, 1, NeutralImportedPixelFormat.Rgba32Float, new byte[16]),
                new("t4", 1, 1, NeutralImportedPixelFormat.R8Unorm, new byte[1])
            ]);

        NeutralMeshConversionInput mapped = PluginAssetInterchangeConverters.ToConversionInput(allFormatsMesh);
        Assert.Equal(NeutralPixelFormat.Rgba8Unorm, mapped.Textures[0].Format);
        Assert.Equal(NeutralPixelFormat.Rgba8UnormSrgb, mapped.Textures[1].Format);
        Assert.Equal(NeutralPixelFormat.Rgba16Float, mapped.Textures[2].Format);
        Assert.Equal(NeutralPixelFormat.Rgba32Float, mapped.Textures[3].Format);
        Assert.Equal(NeutralPixelFormat.R8Unorm, mapped.Textures[4].Format);

        var badFormatMesh = allFormatsMesh with
        {
            Textures = [new("bad", 1, 1, (NeutralImportedPixelFormat)99, new byte[4])]
        };
        Assert.Throws<ArgumentOutOfRangeException>(() => PluginAssetInterchangeConverters.ToConversionInput(badFormatMesh));
    }

    private SceneProjectSession CreateSimpleProject()
    {
        var model = new PmxModel
        {
            Header = new() { Version = 2, HeaderDataSize = 8, TextEncoding = PmxTextEncoding.Utf8, AdditionalUvCount = 0,
                VertexIndexSize = 1, TextureIndexSize = 1, MaterialIndexSize = 1, BoneIndexSize = 1, MorphIndexSize = 1, RigidBodyIndexSize = 1 },
            Name = "actor", EnglishName = "", Comment = "", EnglishComment = "", Textures = [], Faces = [new(0, 1, 2)],
            Materials = [new() { Name = "mat", EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1,
                Ambient = Vector3.Zero, DrawMode = PmxDrawModeFlags.None, EdgeColor = Vector4.Zero, EdgeSize = 1,
                TextureIndex = -1, SphereTextureIndex = -1, SphereMode = PmxSphereMode.None, ToonMode = PmxToonMode.Separate, ToonTextureIndex = -1, Memo = "", FaceVertexCount = 3 }],
            Bones = [new() { Name = "root", EnglishName = "", Position = Vector3.Zero, ParentIndex = -1, DeformDepth = 0, Flags = PmxBoneFlags.None }],
            Morphs = [], DisplayFrames = [], RigidBodies = [], Joints = [], SoftBodies = [],
            Vertices = new[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitY }.Select(position => new PmxVertex
            { Position = position, Normal = Vector3.UnitZ, Uv = Vector2.Zero, AdditionalUvs = [], WeightType = PmxVertexWeightType.Bdef1,
                BoneIndices = [0, -1, -1, -1], BoneWeights = [1, 0, 0, 0], EdgeScale = 1 }).ToArray()
        };
        string pmxPath = Path.Combine(_directory, "base-" + Guid.NewGuid().ToString("N") + ".pmx");
        File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(model));
        var composition = new SceneCompositionEditor();
        composition.Add("actor", pmxPath, ModelRole.Character, Rest(model));
        return new SceneProjectSession(composition, new(), [], new NoPhysics(), cancellationToken: Token);
    }

    private static PmaSaveOptions DefaultToon(Guid objectId)
    {
        byte[] image = Convert.FromBase64String("Qk06AAAAAAAAADYAAAAoAAAAAQAAAAEAAAABABgAAAAAAAQAAAATCwAAEwsAAAAAAAAAAAAAf6D/AA==");
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(image));
        string path = "render-resources/classic-toons/" + hash.ToLowerInvariant() + ".bin";
        var manifest = JsonSerializer.SerializeToElement(new
        {
            schemaVersion = 2,
            models = new[] { new { objectId, materials = new[] { new { materialIndex = 0, slot = 0, imageSha256 = hash } } } },
            images = new[] { new { sha256 = hash, authoredToken = "toon0.bmp", resourcePath = path } }
        });
        return new()
        {
            OptionalExtensions = new Dictionary<string, JsonElement> { ["org.mda.classic-toons"] = manifest },
            AdditionalResources = new Dictionary<string, ReadOnlyMemory<byte>> { [path] = image }
        };
    }

    private static OriginalFrameScene Rest(PmxModel model) => new(
        PmxOriginalStyleAdapter.FromRestPose(model).Scene,
        PmxOriginalOutlineAdapter.FromRestPose(model),
        new(Vector4.One, Matrix4x4.Identity, new(0, 0, -10), 30, 1),
        materials: PmxOriginalFrameAdapter.FromMaterials(model));

    private static SceneAnimationModelAsset LoadPmxAsset(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var input = File.OpenRead(path);
        var model = PmxReader.Read(input);
        return new(model, Rest(model));
    }

    private sealed class NoPhysics : IProjectPhysicsBackendProvider
    {
        public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject actor) => throw new InvalidOperationException("No physics.");
        public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings) => throw new InvalidOperationException("No physics.");
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }
}
