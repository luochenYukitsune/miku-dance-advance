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
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Mda.App;
using Yukiori.Application;
using Yukiori.Application.MotionEditing;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Mda.Rendering.D3D9.Compatibility;
using Yukiori.ViewOutput.D3D12;
using Mda.ViewOutput.D3D9.Compatibility;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class EditorMaterialReloadTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ModernReloadRefreshesDiskTexturesAndPmxMaterialsWithUndoRedo()
    {
        string directory = CreateTempDirectory("modern-reload");
        try
        {
            string texPath = Path.Combine(directory, "diffuse.bmp");
            File.WriteAllBytes(texPath, Bmp24(10, 20, 30));

            string pmxPath = Path.Combine(directory, "actor.pmx");
            var model = ModelWithDiffuseAndToon(diffuseColor: new Vector4(1, 0.5f, 0.25f, 1), edgeSize: 1.0f);
            File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(model));

            using var workspace = new EditorProjectWorkspace();
            bool? observedPreservePose = null;
            bool? observedPreserveBinding = null;
            workspace.Changed += (_, args) =>
            {
                if (args is EditorWorkspaceChangedEventArgs changed)
                {
                    observedPreservePose = changed.PreservePoseDrafts;
                    observedPreserveBinding = changed.PreserveRenderBinding;
                }
            };

            var initialAsset = EditorProjectWorkspace.LoadModelAsset(pmxPath, Token);
            Guid id = workspace.AddModel(pmxPath, initialAsset, ModelRole.Character);
            var beforeSource = workspace.Session!.Objects[0].Source;
            Assert.Equal((byte)30, DiffuseRed(beforeSource, 0));

            // Edit texture pixels AND PMX material properties on disk
            File.WriteAllBytes(texPath, Bmp24(110, 120, 210));
            var updatedModel = ModelWithDiffuseAndToon(diffuseColor: new Vector4(0.2f, 0.4f, 0.8f, 1), edgeSize: 2.5f);
            File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(updatedModel));

            observedPreservePose = null;
            observedPreserveBinding = null;
            var result = await workspace.ReloadModelMaterialsAsync(id, Token);

            Assert.Equal(1, result.ReloadedModelCount);
            Assert.Equal(0, result.ReloadedAccessoryCount);
            Assert.Equal(true, observedPreservePose);
            Assert.Equal(false, observedPreserveBinding);

            var afterSource = workspace.Session.Objects[0].Source;
            Assert.NotSame(beforeSource, afterSource);
            Assert.Equal((byte)210, DiffuseRed(afterSource, 0));
            Assert.Equal(new Vector4(0.2f, 0.4f, 0.8f, 1), afterSource.Surface.Snapshot.Materials[0].Diffuse);
            Assert.Equal(2.5f, afterSource.Outline!.Materials[0].Width);

            // Modern Bind succeeds cleanly
            _ = workspace.CaptureRenderBinding();

            // Undo restores previous source & Redo re-applies reloaded materials
            Assert.True(workspace.Undo());
            Assert.Same(beforeSource, workspace.Session.Objects[0].Source);
            Assert.Equal((byte)30, DiffuseRed(workspace.Session.Objects[0].Source, 0));
            _ = workspace.CaptureRenderBinding();

            Assert.True(workspace.Redo());
            Assert.Equal((byte)210, DiffuseRed(workspace.Session.Objects[0].Source, 0));
            Assert.Equal(2.5f, workspace.Session.Objects[0].Source.Outline!.Materials[0].Width);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ModernReloadPreservesSuffixTexturesAndRemapsSwappedOrExpandedTextureSlots()
    {
        string directory = CreateTempDirectory("modern-remap");
        try
        {
            string texAPath = Path.Combine(directory, "a.bmp");
            string texBPath = Path.Combine(directory, "b.bmp");
            string spherePath = Path.Combine(directory, "sphere.bmp");
            File.WriteAllBytes(texAPath, Bmp24(1, 2, 10));
            File.WriteAllBytes(texBPath, Bmp24(1, 2, 20));
            File.WriteAllBytes(spherePath, Bmp24(1, 2, 30));

            string pmxPath = Path.Combine(directory, "actor.pmx");
            // Initially material 0 uses a.bmp (ordinal 0), material 1 uses b.bmp (ordinal 1)
            var initialModel = TwoMaterialModel(["a.bmp", "b.bmp"], mat0Tex: 0, mat1Tex: 1, mat0Sphere: -1);
            File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(initialModel));

            using var workspace = new EditorProjectWorkspace();
            var asset = EditorProjectWorkspace.LoadModelAsset(pmxPath, Token);
            Guid id = workspace.AddModel(pmxPath, asset, ModelRole.Character);

            // Append a generated suffix texture at ordinal 2 beyond authored ordinals (0 and 1)
            var original = workspace.Session!.Objects[0].Source;
            var snap = original.Surface.Snapshot;
            var suffixTexture = new SceneTexture("generated-suffix", 1, 1, [99, 88, 77, 255]);
            var withSuffixSnap = new Yukiori.Core.SceneSnapshot(
                snap.Vertices, snap.Indices, snap.Materials, [.. snap.Textures, suffixTexture],
                snap.World, snap.Camera, snap.LightDirection, snap.AdditionalUvs, snap.RawRadialSeeds);
            var withSuffix = new OriginalFrameScene(
                new OriginalStyleScene(withSuffixSnap, original.Surface.Materials, original.Surface.Profile),
                original.Outline, original.OutlineOptions, original.Options, original.Materials, original.Lighting, original.EditorOverlay);
            workspace.Session.Edit(e => e.Composition.ReplaceMaterialSource(id, withSuffix), Token);

            var layout = D3D12MaterialBindingLayout.Capture(withSuffix);
            var guardA = layout.CaptureTexture(0);
            var guardB = layout.CaptureTexture(1);
            var guardSuffix = layout.CaptureTexture(2);
            var profile = new D3D12MaterialBindingProfile(
                "custom-remap-test",
                "Remap Test",
                layout.Fingerprint,
                [
                    new D3D12MaterialBindingProfileRow(
                        0,
                        D3D12CharacterMaterialRole.Hair,
                        pmxMaterialTreatment: new D3D12PmxMaterialTreatment(1.0f, 1.0f, 0.25f, 1.0f),
                        pluginBindings:
                        [
                            new StyleMaterialBindingData(
                                "mmd",
                                "custom",
                                TextureSlots: new Dictionary<string, int>(StringComparer.Ordinal)
                                {
                                    ["albedo"] = 0,
                                    ["aux"] = 2
                                })
                        ],
                        textureGuards: [guardA, guardSuffix]),
                    new D3D12MaterialBindingProfileRow(
                        1,
                        D3D12CharacterMaterialRole.Body,
                        pluginBindings:
                        [
                            new StyleMaterialBindingData(
                                "mmd",
                                "custom",
                                TextureSlots: new Dictionary<string, int>(StringComparer.Ordinal) { ["albedo"] = 1 })
                        ],
                        textureGuards: [guardB])
                ],
                layout.Version);
            workspace.MaterialBindings[id] = profile;
            _ = workspace.CaptureRenderBinding();

            // On disk: swap a.bmp/b.bmp usage order AND add sphere.bmp on material 0, AND update a.bmp pixels
            File.WriteAllBytes(texAPath, Bmp24(1, 2, 222));
            var diskModel = TwoMaterialModel(
                ["a.bmp", "b.bmp", "sphere.bmp"],
                mat0Tex: 1, // bound first -> ordinal 0 is b.bmp
                mat1Tex: 0, // bound after sphere -> ordinal 2 is a.bmp
                mat0Sphere: 2); // ordinal 1 is sphere.bmp
            File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(diskModel));

            await workspace.ReloadModelMaterialsAsync(id, Token);

            var reloaded = workspace.Session.Objects[0].Source;
            // New authored count is 3 (b.bmp=0, sphere.bmp=1, a.bmp=2), plus preserved suffix at ordinal 3
            Assert.Equal(4, reloaded.Surface.Snapshot.Textures.Count);
            Assert.Same(suffixTexture, reloaded.Surface.Snapshot.Textures[3]);
            Assert.Equal((byte)222, DiffuseRed(reloaded, 1));

            var refreshed = workspace.MaterialBindings[id];
            Assert.Equal(2, refreshed.Materials[0].PluginBindings[0].TextureSlots!["albedo"]);
            Assert.Equal(3, refreshed.Materials[0].PluginBindings[0].TextureSlots!["aux"]);
            Assert.Equal(0, refreshed.Materials[1].PluginBindings[0].TextureSlots!["albedo"]);
            Assert.Equal(2, refreshed.Materials[0].TextureGuards[0].SourceSceneTextureOrdinal);
            Assert.Equal(3, refreshed.Materials[0].TextureGuards[1].SourceSceneTextureOrdinal);
            Assert.Equal(0, refreshed.Materials[1].TextureGuards[0].SourceSceneTextureOrdinal);
            Assert.Equal(guardSuffix.RgbaSha256, refreshed.Materials[0].TextureGuards[1].RgbaSha256);
            _ = workspace.CaptureRenderBinding();

            // Undo restores original ordinals & source cleanly
            Assert.True(workspace.Undo());
            Assert.Same(profile, workspace.MaterialBindings[id]);
            Assert.Equal((byte)10, DiffuseRed(workspace.Session.Objects[0].Source, 0));
            _ = workspace.CaptureRenderBinding();

            // Redo back, then verify removing a.bmp from disk material references triggers conflict before commit
            Assert.True(workspace.Redo());
            var conflictModel = TwoMaterialModel(["a.bmp", "b.bmp"], mat0Tex: 1, mat1Tex: 1, mat0Sphere: -1);
            File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(conflictModel));
            var beforeConflictSource = workspace.Session.Objects[0].Source;
            await Assert.ThrowsAsync<InvalidOperationException>(() => workspace.ReloadModelMaterialsAsync(id, Token));
            Assert.Same(beforeConflictSource, workspace.Session.Objects[0].Source);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ConcurrentSingleModelReloadsKeepIndependentUndoMappings()
    {
        string directory = CreateTempDirectory("concurrent-undo");
        try
        {
            string texA = Path.Combine(directory, "a.bmp");
            string texB = Path.Combine(directory, "b.bmp");
            File.WriteAllBytes(texA, Bmp24(1, 2, 11));
            File.WriteAllBytes(texB, Bmp24(1, 2, 22));

            string pmxA = Path.Combine(directory, "a.pmx");
            string pmxB = Path.Combine(directory, "b.pmx");
            File.WriteAllBytes(pmxA, PmxWriter.ToBytes(ModelWithDiffuseAndToon(Vector4.One, 1.0f, "a.bmp")));
            File.WriteAllBytes(pmxB, PmxWriter.ToBytes(ModelWithDiffuseAndToon(Vector4.One, 1.0f, "b.bmp")));

            using var workspace = new EditorProjectWorkspace();
            Guid idA = workspace.AddModel(pmxA, EditorProjectWorkspace.LoadModelAsset(pmxA, Token), ModelRole.Character);
            Guid idB = workspace.AddModel(pmxB, EditorProjectWorkspace.LoadModelAsset(pmxB, Token), ModelRole.Character);

            static D3D12MaterialBindingProfile CreateProfile(OriginalFrameScene src, string idStr)
            {
                var layout = D3D12MaterialBindingLayout.Capture(src);
                return new D3D12MaterialBindingProfile(idStr, idStr, layout.Fingerprint,
                    [new D3D12MaterialBindingProfileRow(0, D3D12CharacterMaterialRole.Body, textureGuards: [layout.CaptureTexture(0)])],
                    layout.Version);
            }

            var initProfileA = CreateProfile(workspace.Session!.Objects[0].Source, "p-a");
            var initProfileB = CreateProfile(workspace.Session.Objects[1].Source, "p-b");
            workspace.MaterialBindings[idA] = initProfileA;
            workspace.MaterialBindings[idB] = initProfileB;

            File.WriteAllBytes(texA, Bmp24(1, 2, 111));
            File.WriteAllBytes(texB, Bmp24(1, 2, 222));

            var taskA = workspace.ReloadModelMaterialsAsync(idA, Token);
            var taskB = workspace.ReloadModelMaterialsAsync(idB, Token);
            await Task.WhenAll(taskA, taskB);

            var refreshedA = workspace.MaterialBindings[idA];
            var refreshedB = workspace.MaterialBindings[idB];
            Assert.NotSame(initProfileA, refreshedA);
            Assert.NotSame(initProfileB, refreshedB);
            Assert.NotEqual(initProfileA.Materials[0].TextureGuards[0].RgbaSha256, refreshedA.Materials[0].TextureGuards[0].RgbaSha256);
            Assert.NotEqual(initProfileB.Materials[0].TextureGuards[0].RgbaSha256, refreshedB.Materials[0].TextureGuards[0].RgbaSha256);

            // Undoing the second reload must preserve the other model's refreshed profile and updated pixels regardless of commit order
            Assert.True(workspace.Undo());
            bool aKept = ReferenceEquals(workspace.MaterialBindings[idA], refreshedA)
                && ReferenceEquals(workspace.MaterialBindings[idB], initProfileB)
                && DiffuseRed(workspace.Session.Objects[0].Source, 0) == 111
                && DiffuseRed(workspace.Session.Objects[1].Source, 0) == 22;
            bool bKept = ReferenceEquals(workspace.MaterialBindings[idB], refreshedB)
                && ReferenceEquals(workspace.MaterialBindings[idA], initProfileA)
                && DiffuseRed(workspace.Session.Objects[1].Source, 0) == 222
                && DiffuseRed(workspace.Session.Objects[0].Source, 0) == 11;
            Assert.True(aKept ^ bKept, "Undoing the latest concurrent reload should revert exactly one model while preserving the other.");
            _ = workspace.CaptureRenderBinding();

            Assert.True(workspace.Undo());
            Assert.Same(initProfileA, workspace.MaterialBindings[idA]);
            Assert.Same(initProfileB, workspace.MaterialBindings[idB]);
            Assert.Equal(11, DiffuseRed(workspace.Session.Objects[0].Source, 0));
            Assert.Equal(22, DiffuseRed(workspace.Session.Objects[1].Source, 0));
            _ = workspace.CaptureRenderBinding();
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ClassicReloadUpdatesDiskTexturesAndPreservesUserOverridesWhenCommonToonSlotChanges()
    {
        string directory = CreateTempDirectory("classic-reload");
        try
        {
            string sourcePath = Path.Combine(directory, "actor.pmx");
            var baseModel = ClassicModel();
            File.WriteAllBytes(sourcePath, PmxWriter.ToBytes(baseModel));

            string diffusePath = Path.Combine(directory, "diffuse.bmp");
            File.WriteAllBytes(diffusePath, Bmp24(11, 22, 33));
            string authoredToonPath = Path.Combine(directory, "authored.bmp");
            File.WriteAllBytes(authoredToonPath, Bmp24(17, 34, 51));

            var composition = new SceneCompositionEditor();
            var asset = LoadClassicAsset(sourcePath, Token);
            Guid id = composition.Add("actor", sourcePath, ModelRole.Character, asset.Source).Id;
            var seed = EditorClassicToonPackage.ReadPackage(new ClassicSeedResources(id, Bmp24(17, 34, 51)), Token)!;
            asset = seed.Apply(id, asset, sourcePath, Token);
            composition.ReplaceMaterialSource(id, asset.Source);

            var motion = SceneMotionAsset.FromMotion(new VmdMotion { ModelName = asset.Model.Name }, "motion.vmd");
            using var project = new SceneProjectSession(composition, new(),
                [new(id, asset.Model, motion.Motion, PhysicsEnabled: false, Asset: motion)], new NoPhysics());

            string fxPath = Path.Combine(directory, "frozen.fx");
            File.WriteAllBytes(fxPath, Encoding.ASCII.GetBytes("fixture frozen FX bytes"));
            var emm = EmmReader.Read(Encoding.ASCII.GetBytes("[Info]\nVersion=3\n[Object]\nPmd0=actor.pmx\n[Effect]\nDefault=none\n"));
            var plan = EmmImportPlan.Create(emm, Path.Combine(directory, "project.emm"),
                [new EmmObjectBinding(id, true, sourcePath, 0)], directory);
            var inspector = new FixtureInspector();
            var effects = D3D9ClassicEffectsPreparation.Capture(plan, _ => fxPath, inspector, cancellationToken: Token).Preparation!;

            string[] runtimePaths = ["Mda.D3D9.Compatibility.dll", "d3dx9_43.dll", "d3dcompiler_43.dll"];
            foreach (string name in runtimePaths)
                File.WriteAllBytes(Path.Combine(directory, name), [1]);
            var resources = Enumerable.Range(0, 11).Select(slot =>
            {
                string name = slot == 0 ? "toon0.bmp" : $"toon{slot:00}.bmp";
                byte[] bytes = Bmp24(10, 20, (byte)(50 + slot));
                return new EditorClassicToonResources.Resource(slot, name, name, bytes,
                    EditorTextureLoader.Decode(bytes, name, Token));
            }).ToArray();
            var toonCtor = typeof(EditorClassicToonResources).GetConstructors(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Single();
            var toonResources = (EditorClassicToonResources)toonCtor.Invoke([directory, Path.Combine(directory, "MikuMikuDance.exe"), new string('a', 64), resources, Array.Empty<string>()]);
            var engine = new EditorClassicRenderEngine(
                new(Path.Combine(directory, runtimePaths[0]), Path.Combine(directory, runtimePaths[1]), Path.Combine(directory, runtimePaths[2])),
                directory,
                toonResources);
            foreach (string name in runtimePaths)
                File.Delete(Path.Combine(directory, name));
            File.Delete(fxPath);

            using var workspace = new EditorProjectWorkspace(engine) { PackageCacheDirectory = Path.Combine(directory, "cache") };
            string initialPmc = Path.Combine(directory, "initial.pmc");
            var options = effects.CreateSaveOptions(project, cancellationToken: Token);
            options = seed.CreateSaveOptions(project, options with { CacheDirectory = Path.Combine(directory, "init-save") }, Token);
            D3D9ClassicProjectStore.Save(initialPmc, project, options, Token);

            workspace.Open(initialPmc, Token);
            var openedSession = workspace.Session!;
            string activePmxPath = openedSession.Objects[0].SourcePath;
            string activeDir = Path.GetDirectoryName(activePmxPath)!;
            var activeModel = openedSession.CaptureAuthoredContent().Motions[0].Model;
            File.WriteAllBytes(Path.Combine(activeDir, activeModel.Textures[0]), Bmp24(44, 55, 199));
            File.WriteAllBytes(Path.Combine(activeDir, activeModel.Textures[1]), Bmp24(66, 77, 188));

            // User overrides material 1 (Common slot 5)
            string overridePath = Path.Combine(directory, "override.bmp");
            File.WriteAllBytes(overridePath, Bmp24(10, 10, 230));
            await workspace.ApplyClassicToonAsync(id, [1], overridePath, Token);
            var beforeReloadState = Assert.IsType<EditorClassicDocumentState>(workspace.ProjectMetadata);
            int callsBefore = inspector.Calls;

            var reloadResult = await workspace.ReloadAllMaterialsAsync(Token);
            Assert.Equal(1, reloadResult.ReloadedModelCount);
            Assert.Equal(callsBefore, inspector.Calls);

            var afterReloadState = Assert.IsType<EditorClassicDocumentState>(workspace.ProjectMetadata);
            Assert.Same(beforeReloadState.Effects, afterReloadState.Effects);
            Assert.Equal(beforeReloadState.HasFrozenEffects, afterReloadState.HasFrozenEffects);
            Assert.Equal(beforeReloadState.HasTree, afterReloadState.HasTree);
            Assert.Same(beforeReloadState.EmmDocument, afterReloadState.EmmDocument);
            Assert.Same(beforeReloadState.EmmImportPlan, afterReloadState.EmmImportPlan);
            afterReloadState.ValidateSession(openedSession);
            afterReloadState.Toons!.Validate(openedSession);

            var reloadedSource = openedSession.Objects[0].Source;
            Assert.Equal((byte)199, DiffuseRed(reloadedSource, 0));
            Assert.Equal((byte)230, ToonRed(reloadedSource, 1));
            Assert.Equal((byte)188, ToonRed(reloadedSource, 2));

            // Change material 0 ToonMode on disk (Default -> Common slot 2) while keeping material 1 at Common slot 5:
            // fallback reload must update material 0 to slot 2 AND preserve material 1's user override image (230)!
            var currentAuthored = openedSession.CaptureAuthoredContent().Motions[0].Model;
            var updatedMaterials = currentAuthored.Materials.ToArray();
            updatedMaterials[0] = new()
            {
                Name = updatedMaterials[0].Name,
                EnglishName = updatedMaterials[0].EnglishName,
                Diffuse = updatedMaterials[0].Diffuse,
                Specular = updatedMaterials[0].Specular,
                SpecularPower = updatedMaterials[0].SpecularPower,
                Ambient = updatedMaterials[0].Ambient,
                DrawMode = updatedMaterials[0].DrawMode,
                EdgeColor = updatedMaterials[0].EdgeColor,
                EdgeSize = updatedMaterials[0].EdgeSize,
                TextureIndex = updatedMaterials[0].TextureIndex,
                SphereTextureIndex = updatedMaterials[0].SphereTextureIndex,
                SphereMode = updatedMaterials[0].SphereMode,
                ToonMode = PmxToonMode.Common,
                ToonTextureIndex = 1, // slot 2 -> toon02.bmp (red = 52)
                Memo = updatedMaterials[0].Memo,
                FaceVertexCount = updatedMaterials[0].FaceVertexCount
            };
            var slotChangedPmx = new PmxModel
            {
                Header = currentAuthored.Header,
                Name = currentAuthored.Name,
                EnglishName = currentAuthored.EnglishName,
                Comment = currentAuthored.Comment,
                EnglishComment = currentAuthored.EnglishComment,
                Vertices = currentAuthored.Vertices,
                Faces = currentAuthored.Faces,
                Textures = currentAuthored.Textures,
                Materials = updatedMaterials,
                Bones = currentAuthored.Bones,
                Morphs = currentAuthored.Morphs,
                DisplayFrames = currentAuthored.DisplayFrames,
                RigidBodies = currentAuthored.RigidBodies,
                Joints = currentAuthored.Joints,
                SoftBodies = currentAuthored.SoftBodies
            };
            File.WriteAllBytes(activePmxPath, PmxWriter.ToBytes(slotChangedPmx));

            await workspace.ReloadAllMaterialsAsync(Token);
            var afterSlotChange = Assert.IsType<EditorClassicDocumentState>(workspace.ProjectMetadata);
            afterSlotChange.ValidateSession(openedSession);
            afterSlotChange.Toons!.Validate(openedSession);
            Assert.Equal((byte)52, ToonRed(openedSession.Objects[0].Source, 0));
            Assert.Equal((byte)230, ToonRed(openedSession.Objects[0].Source, 1));
            Assert.True(afterSlotChange.Toons.DescribeCommonSlots(id, openedSession.CaptureAuthoredContent().Motions[0].Model)[4].Replaced);

            Assert.True(workspace.Undo());
            Assert.Equal((byte)199, DiffuseRed(openedSession.Objects[0].Source, 0));
            Assert.Equal((byte)230, ToonRed(openedSession.Objects[0].Source, 1));
            Assert.True(workspace.Redo());
            Assert.Equal((byte)52, ToonRed(openedSession.Objects[0].Source, 0));
            Assert.Equal((byte)230, ToonRed(openedSession.Objects[0].Source, 1));

            string savedPmc = Path.Combine(directory, "saved.pmc");
            workspace.Save(savedPmc, Token);
            using var reopened = new EditorProjectWorkspace(engine) { PackageCacheDirectory = Path.Combine(directory, "reopen-cache") };
            reopened.Open(savedPmc, Token);
            Assert.Equal((byte)199, DiffuseRed(reopened.Session!.Objects[0].Source, 0));
            Assert.Equal((byte)52, ToonRed(reopened.Session.Objects[0].Source, 0));
            Assert.Equal((byte)230, ToonRed(reopened.Session.Objects[0].Source, 1));
            Assert.Equal((byte)188, ToonRed(reopened.Session.Objects[0].Source, 2));

            // The raw source stays immutable. The refreshed portable model must describe
            // the same file digests as the outer package, including both edited textures.
            using var zip = ZipFile.OpenRead(savedPmc);
            using var headerStream = zip.GetEntry("manifest.json")!.Open();
            using var header = JsonDocument.Parse(headerStream);
            var version = header.RootElement.GetProperty("models")[0];
            var rows = header.RootElement.GetProperty("files").EnumerateArray()
                .ToDictionary(r => r.GetProperty("path").GetString()!, r => r.GetProperty("sha256").GetString()!);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(PmxWriter.ToBytes(baseModel))),
                rows[version.GetProperty("originalSourcePath").GetString()!]);
            string original = version.GetProperty("originalModelPath").GetString()!;
            string folder = original[..(original.LastIndexOf('/') + 1)];
            using var manifestStream = zip.GetEntry("blobs/" + rows[folder + "manifest.json"])!.Open();
            using var manifest = JsonDocument.Parse(manifestStream);
            foreach (var file in manifest.RootElement.GetProperty("files").EnumerateArray())
                Assert.Equal(file.GetProperty("sha256").GetString(), rows[folder + file.GetProperty("name").GetString()]);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ClassicAccessoryReloadPreservesUnitScaleRejectsGeometryChangesAndMissingFiles()
    {
        string directory = CreateTempDirectory("classic-accessory");
        try
        {
            string pmxPath = Path.Combine(directory, "actor.pmx");
            var model = ClassicModel();
            File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(model));
            File.WriteAllBytes(Path.Combine(directory, "diffuse.bmp"), Bmp24(1, 2, 10));
            File.WriteAllBytes(Path.Combine(directory, "authored.bmp"), Bmp24(1, 2, 20));

            string acc1Dir = Path.Combine(directory, "acc1");
            string acc2Dir = Path.Combine(directory, "acc2");
            Directory.CreateDirectory(acc1Dir);
            Directory.CreateDirectory(acc2Dir);
            string acc1Tex = Path.Combine(acc1Dir, "tex.bmp");
            string acc2Tex = Path.Combine(acc2Dir, "tex.bmp");
            File.WriteAllBytes(acc1Tex, Bmp24(1, 2, 41));
            File.WriteAllBytes(acc2Tex, Bmp24(1, 2, 42));

            static byte[] XBytes(float xOffset) => Encoding.ASCII.GetBytes(
                $"xof 0303txt 0032\nMesh {{ 3; {xOffset};0;0;, 1;0;0;, 0;1;0;; 1; 3;0,1,2;; MeshMaterialList {{ 1; 1; 0;; Material {{ 1;1;1;1;; 1; 0;0;0;; 0;0;0;; TextureFilename {{ \"tex.bmp\"; }} }} }} }}");

            string acc1Path = Path.Combine(acc1Dir, "part1.x");
            string acc2Path = Path.Combine(acc2Dir, "part2.x");
            File.WriteAllBytes(acc1Path, XBytes(0));
            File.WriteAllBytes(acc2Path, XBytes(0));

            var composition = new SceneCompositionEditor();
            var asset = LoadClassicAsset(pmxPath, Token);
            Guid actorId = composition.Add("actor", pmxPath, ModelRole.Character, asset.Source).Id;
            var seed = EditorClassicToonPackage.ReadPackage(new ClassicSeedResources(actorId, Bmp24(1, 2, 20)), Token)!;
            asset = seed.Apply(actorId, asset, pmxPath, Token);
            composition.ReplaceMaterialSource(actorId, asset.Source);
            var motion = SceneMotionAsset.FromMotion(new VmdMotion { ModelName = asset.Model.Name }, "motion.vmd");

            var acc1 = new SceneProjectAccessory(Guid.NewGuid(), PreparedPmmAccessory.FromOriginalBytes(1, acc1Path, File.ReadAllBytes(acc1Path), unitScale: 2f, cancellationToken: Token));
            var acc2 = new SceneProjectAccessory(Guid.NewGuid(), PreparedPmmAccessory.FromOriginalBytes(2, acc2Path, File.ReadAllBytes(acc2Path), unitScale: 1f, cancellationToken: Token));
            var pmmDoc = AccessoryPmmDocument(model, acc1Path, acc2Path);
            var controls = ScenePmmControlState.Create(pmmDoc, [new(actorId, 0, asset.Model)]);

            using var sessionObj = new SceneProjectSession(composition, new(),
                [new(actorId, asset.Model, motion.Motion, PhysicsEnabled: false, Asset: motion)],
                new NoPhysics(), pmmControls: controls, accessories: [acc1, acc2], cancellationToken: Token);

            var accState = D3D9ClassicAccessoryAssets.Capture([acc1, acc2],
                (bytes, tok) => EditorTextureLoader.Decode(bytes, tok, Token), cancellationToken: Token);

            string[] runtimePaths = ["Mda.D3D9.Compatibility.dll", "d3dx9_43.dll", "d3dcompiler_43.dll"];
            foreach (string name in runtimePaths)
                File.WriteAllBytes(Path.Combine(directory, name), [1]);
            var engine = new EditorClassicRenderEngine(
                new(Path.Combine(directory, runtimePaths[0]), Path.Combine(directory, runtimePaths[1]), Path.Combine(directory, runtimePaths[2])),
                directory,
                CreateTestToonResources(directory, Bmp24(1, 2, 20)));
            var emm = EmmReader.Read(Encoding.ASCII.GetBytes("[Info]\nVersion=3\n[Object]\n[Effect]\nDefault=none\n"));
            var plan = EmmImportPlan.Create(emm, Path.Combine(directory, "project.emm"),
                [
                    new EmmObjectBinding(actorId, true, pmxPath, 0),
                    new EmmObjectBinding(acc1.ObjectId, false, acc1Path, 1),
                    new EmmObjectBinding(acc2.ObjectId, false, acc2Path, 2)
                ], directory);
            var effects = D3D9ClassicEffectsPreparation.Capture(plan, _ => null, new FixtureInspector(), cancellationToken: Token).Preparation!;
            var metadata = engine.CaptureDocument(
                sessionObj,
                D3D9ClassicCompatRuntimeFactory.WrapEffects(effects),
                D3D9ClassicCompatRuntimeFactory.WrapAccessoryAssets(accState),
                Token).WithToons(sessionObj, seed);

            using var workspace = new EditorProjectWorkspace(engine);
            typeof(EditorProjectWorkspace).GetProperty("Session")!.SetValue(workspace, sessionObj);
            typeof(EditorProjectWorkspace).GetProperty("ProjectMetadata", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(workspace, metadata);

            // 1. Update accessory texture on disk -> reloads both accessories and preserves UnitScale = 2f
            File.WriteAllBytes(acc1Tex, Bmp24(1, 2, 141));
            var reloadRes = await workspace.ReloadAllMaterialsAsync(Token);
            Assert.Equal(2, reloadRes.ReloadedAccessoryCount);
            var updatedState = Assert.IsType<EditorClassicDocumentState>(workspace.ProjectMetadata);
            Assert.Equal((byte)141, updatedState.AccessoryAssets!.AccessoryTextures[acc1.ObjectId]["tex.bmp"].Rgba[0]);
            Assert.Equal(2f, sessionObj.Accessories[0].Asset.SourceSnapshot!.UnitScale);
            Assert.Equal(acc1.Asset.Source.Surface.Snapshot.Vertices[1].Position, sessionObj.Accessories[0].Asset.Source.Surface.Snapshot.Vertices[1].Position);

            // 2. Modified .x vertex geometry -> rejected atomically
            File.WriteAllBytes(acc1Path, XBytes(5));
            await Assert.ThrowsAsync<InvalidOperationException>(() => workspace.ReloadAllMaterialsAsync(Token));
            Assert.Equal(acc1.Asset.Source.Surface.Snapshot.Vertices[0].Position, sessionObj.Accessories[0].Asset.Source.Surface.Snapshot.Vertices[0].Position);
            File.WriteAllBytes(acc1Path, XBytes(0));

            // 3. One of two rooted .x paths missing -> fails atomically instead of silently skipping
            File.Delete(acc2Path);
            await Assert.ThrowsAsync<FileNotFoundException>(() => workspace.ReloadAllMaterialsAsync(Token));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task MissingSourceFaceOrderChangeAndWideTextureIndexHeaderAreHandledCorrectly()
    {
        string directory = CreateTempDirectory("reload-errors");
        try
        {
            string texPath = Path.Combine(directory, "diffuse.bmp");
            File.WriteAllBytes(texPath, Bmp24(1, 2, 3));
            string pmxPath = Path.Combine(directory, "actor.pmx");
            var baseModel = ModelWithDiffuseAndToon(Vector4.One, 1.0f);
            File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(baseModel));

            using var workspace = new EditorProjectWorkspace();
            Guid id = workspace.AddModel(pmxPath, EditorProjectWorkspace.LoadModelAsset(pmxPath, Token), ModelRole.Character);
            var originalSource = workspace.Session!.Objects[0].Source;

            // 1. Topology change on disk (extra material) -> throws InvalidOperationException
            File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(ModelWithTwoMaterials()));
            await Assert.ThrowsAsync<InvalidOperationException>(() => workspace.ReloadModelMaterialsAsync(id, Token));
            Assert.Same(originalSource, workspace.Session.Objects[0].Source);

            // 2. Face index connectivity change with identical counts -> throws InvalidOperationException
            var reindexed = new PmxModel
            {
                Header = baseModel.Header,
                Name = baseModel.Name,
                EnglishName = "",
                Comment = "",
                EnglishComment = "",
                Vertices = baseModel.Vertices,
                Faces = [new(0, 2, 1)],
                Textures = baseModel.Textures,
                Materials = baseModel.Materials,
                Bones = baseModel.Bones,
                Morphs = [],
                DisplayFrames = [],
                RigidBodies = [],
                Joints = [],
                SoftBodies = []
            };
            File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(reindexed));
            await Assert.ThrowsAsync<InvalidOperationException>(() => workspace.ReloadModelMaterialsAsync(id, Token));
            Assert.Same(originalSource, workspace.Session.Objects[0].Source);

            // 3. Widened TextureIndexSize (>= 128 textures) merges header size so PmxWriter & Save succeed
            var manyTextures = Enumerable.Range(0, 130).Select(_ => "diffuse.bmp").ToArray();
            var wideHeader = new PmxHeader
            {
                Version = baseModel.Header.Version,
                HeaderDataSize = baseModel.Header.HeaderDataSize,
                TextEncoding = baseModel.Header.TextEncoding,
                AdditionalUvCount = baseModel.Header.AdditionalUvCount,
                VertexIndexSize = baseModel.Header.VertexIndexSize,
                TextureIndexSize = 2,
                MaterialIndexSize = baseModel.Header.MaterialIndexSize,
                BoneIndexSize = baseModel.Header.BoneIndexSize,
                MorphIndexSize = baseModel.Header.MorphIndexSize,
                RigidBodyIndexSize = baseModel.Header.RigidBodyIndexSize
            };
            var wideMat = new PmxMaterial
            {
                Name = baseModel.Materials[0].Name,
                EnglishName = "",
                Diffuse = Vector4.One,
                Specular = Vector3.Zero,
                SpecularPower = 1,
                Ambient = Vector3.Zero,
                DrawMode = PmxDrawModeFlags.DrawEdge,
                EdgeColor = Vector4.One,
                EdgeSize = 1.0f,
                TextureIndex = 128,
                SphereTextureIndex = -1,
                SphereMode = PmxSphereMode.None,
                ToonMode = PmxToonMode.Common,
                ToonTextureIndex = 0,
                Memo = "",
                FaceVertexCount = 3
            };
            var wideModel = new PmxModel
            {
                Header = wideHeader,
                Name = baseModel.Name,
                EnglishName = "",
                Comment = "",
                EnglishComment = "",
                Vertices = baseModel.Vertices,
                Faces = baseModel.Faces,
                Textures = manyTextures,
                Materials = [wideMat],
                Bones = baseModel.Bones,
                Morphs = [],
                DisplayFrames = [],
                RigidBodies = [],
                Joints = [],
                SoftBodies = []
            };
            File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(wideModel));
            await workspace.ReloadModelMaterialsAsync(id, Token);
            Assert.Equal(2, workspace.Session.CaptureAuthoredContent().Motions[0].Model.Header.TextureIndexSize);
            string savedPma = Path.Combine(directory, "wide.pma");
            workspace.Save(savedPma, Token);
            Assert.True(File.Exists(savedPma));

            // 4. Missing PMX file -> throws FileNotFoundException, leaves session intact
            var beforeDeleteSource = workspace.Session.Objects[0].Source;
            File.Delete(pmxPath);
            await Assert.ThrowsAsync<FileNotFoundException>(() => workspace.ReloadModelMaterialsAsync(id, Token));
            Assert.Same(beforeDeleteSource, workspace.Session.Objects[0].Source);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en")]
    [InlineData("ja")]
    public async Task TopMenuExposesMaterialReloadInBothEnginesAndReloadsOnClick(string language)
        => await session.Dispatch(async () =>
        {
            string previousLanguage = EditorLocalization.CurrentLanguage;
            string directory = CreateTempDirectory("menu-reload-" + language);
            EditorLocalization.SetLanguage(language);
            try
            {
                string texPath = Path.Combine(directory, "diffuse.bmp");
                File.WriteAllBytes(texPath, Bmp24(10, 20, 50));
                string pmxPath = Path.Combine(directory, "actor.pmx");
                File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(ModelWithDiffuseAndToon(Vector4.One, 1.0f)));

                string[] runtimeNames = ["Mda.D3D9.Compatibility.dll", "d3dx9_43.dll", "d3dcompiler_43.dll"];
                foreach (string name in runtimeNames)
                    File.WriteAllBytes(Path.Combine(directory, name), [1]);
                var classicEngine = new EditorClassicRenderEngine(
                    new(Path.Combine(directory, runtimeNames[0]), Path.Combine(directory, runtimeNames[1]), Path.Combine(directory, runtimeNames[2])),
                    directory,
                    CreateTestToonResources(directory, Bmp24(1, 2, 3)));

                using var modernShell = new EditorShellViewModel();
                using var classicShell = new EditorShellViewModel(new PmmCameraPose(new(0, 10, 0), default, -45, 30, true), classicEngine);
                var window = new EditorWindow(false, new EditorPreferences { Language = language });
                try
                {
                    window.DataContext = modernShell;
                    var reloadSelected = window.FindControl<MenuItem>("ReloadModelMaterialsMenuItem")!;
                    var reloadAll = window.FindControl<MenuItem>("ReloadAllMaterialsMenuItem")!;

                    Assert.True(reloadSelected.IsVisible);
                    Assert.True(reloadAll.IsVisible);
                    Assert.Equal(EditorLocalization.Text("Mda.Text.Materials.ReloadSelected"), reloadSelected.Header as string);
                    Assert.Equal(EditorLocalization.Text("Mda.Text.Materials.ReloadAll"), reloadAll.Header as string);
                    Assert.DoesNotContain("Mda.Text.", reloadSelected.Header as string);
                    Assert.DoesNotContain("Mda.Text.", reloadAll.Header as string);
                    Assert.False(reloadSelected.IsEnabled);
                    Assert.False(reloadAll.IsEnabled);

                    // Modern engine with loaded model
                    var modernAsset = EditorProjectWorkspace.LoadModelAsset(pmxPath, Token);
                    modernShell.Workspace.AddModel(pmxPath, modernAsset, ModelRole.Character);
                    Dispatcher.UIThread.RunJobs();
                    Assert.True(reloadSelected.IsEnabled);
                    Assert.True(reloadAll.IsEnabled);

                    File.WriteAllBytes(texPath, Bmp24(10, 20, 240));
                    reloadSelected.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    await WaitUntilIdleAsync(modernShell);
                    Assert.Equal((byte)240, DiffuseRed(modernShell.Workspace.Session!.Objects[0].Source, 0));
                    Assert.Equal(EditorLocalization.Format("Mda.Text.Materials.ReloadCompleteSingle", modernShell.Browser.SelectedModel!.Name),
                        modernShell.OperationStatus);

                    // Classic engine with loaded model: both items remain visible and clickable
                    window.DataContext = classicShell;
                    Assert.True(reloadSelected.IsVisible);
                    Assert.True(reloadAll.IsVisible);
                    Assert.False(reloadSelected.IsEnabled);
                    Assert.False(reloadAll.IsEnabled);

                    var classicModel = ClassicModel();
                    string classicPmxPath = Path.Combine(directory, "classic.pmx");
                    File.WriteAllBytes(classicPmxPath, PmxWriter.ToBytes(classicModel));
                    File.WriteAllBytes(Path.Combine(directory, "authored.bmp"), Bmp24(1, 2, 3));
                    var classicComposition = new SceneCompositionEditor();
                    var classicAsset = LoadClassicAsset(classicPmxPath, Token);
                    Guid classicId = classicComposition.Add("classic", classicPmxPath, ModelRole.Character, classicAsset.Source).Id;
                    var seed = EditorClassicToonPackage.ReadPackage(new ClassicSeedResources(classicId, Bmp24(1, 2, 3)), Token)!;
                    classicAsset = seed.Apply(classicId, classicAsset, classicPmxPath, Token);
                    classicComposition.ReplaceMaterialSource(classicId, classicAsset.Source);
                    var classicMotion = SceneMotionAsset.FromMotion(new VmdMotion { ModelName = classicModel.Name }, "motion.vmd");
                    var classicSession = new SceneProjectSession(classicComposition, new(),
                        [new(classicId, classicAsset.Model, classicMotion.Motion, PhysicsEnabled: false, Asset: classicMotion)], new NoPhysics());
                    var classicEmm = EmmReader.Read(Encoding.ASCII.GetBytes("[Info]\nVersion=3\n[Object]\n[Effect]\nDefault=none\n"));
                    var classicPlan = EmmImportPlan.Create(classicEmm, Path.Combine(directory, "classic.emm"),
                        [new EmmObjectBinding(classicId, true, classicPmxPath, 0)], directory);
                    var classicEffects = D3D9ClassicEffectsPreparation.Capture(classicPlan, _ => null, new FixtureInspector(), cancellationToken: Token).Preparation!;
                    var classicMeta = classicEngine.CaptureDocument(
                        classicSession,
                        D3D9ClassicCompatRuntimeFactory.WrapEffects(classicEffects),
                        token: Token).WithToons(classicSession, seed);
                    typeof(EditorProjectWorkspace).GetProperty("Session")!.SetValue(classicShell.Workspace, classicSession);
                    typeof(EditorProjectWorkspace).GetProperty("ProjectMetadata", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .SetValue(classicShell.Workspace, classicMeta);
                    classicShell.RefreshWorkspace(classicId);
                    Dispatcher.UIThread.RunJobs();

                    Assert.True(reloadSelected.IsVisible);
                    Assert.True(reloadAll.IsVisible);
                    Assert.True(reloadSelected.IsEnabled);
                    Assert.True(reloadAll.IsEnabled);

                    File.WriteAllBytes(texPath, Bmp24(10, 20, 175));
                    reloadAll.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                    await WaitUntilIdleAsync(classicShell);
                    Assert.Equal((byte)175, DiffuseRed(classicShell.Workspace.Session!.Objects[0].Source, 0));
                    Assert.Equal(EditorLocalization.Format("Mda.Text.Materials.ReloadCompleteAll", 1),
                        classicShell.OperationStatus);
                }
                finally
                {
                    window.DataContext = null;
                    window.Close();
                }
                return true;
            }
            finally
            {
                EditorLocalization.SetLanguage(previousLanguage);
                Directory.Delete(directory, true);
            }
        }, Token);

    [Fact]
    public async Task ClassicReloadPreservesCommonSlotSwapMultipleDefaultSlotsAndReusedOverrideWithoutLocalToons()
    {
        string directory = CreateTempDirectory("classic-toon-edge");
        try
        {
            string sourcePath = Path.Combine(directory, "actor.pmx");
            string diffusePath = Path.Combine(directory, "diffuse.bmp");
            File.WriteAllBytes(diffusePath, Bmp24(10, 20, 30));

            var template = EditorRecoveryPmaIntegrationTests.Model();
            var materials = new PmxMaterial[]
            {
                new() { Name = "d0", EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1, Ambient = Vector3.Zero, DrawMode = 0, EdgeColor = Vector4.One, EdgeSize = 0, TextureIndex = 0, SphereTextureIndex = -1, SphereMode = PmxSphereMode.None, ToonMode = PmxToonMode.Separate, ToonTextureIndex = -1, Memo = "", FaceVertexCount = 3 },
                new() { Name = "d1", EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1, Ambient = Vector3.Zero, DrawMode = 0, EdgeColor = Vector4.One, EdgeSize = 0, TextureIndex = 0, SphereTextureIndex = -1, SphereMode = PmxSphereMode.None, ToonMode = PmxToonMode.Separate, ToonTextureIndex = -1, Memo = "", FaceVertexCount = 3 },
                new() { Name = "c5", EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1, Ambient = Vector3.Zero, DrawMode = 0, EdgeColor = Vector4.One, EdgeSize = 0, TextureIndex = 0, SphereTextureIndex = -1, SphereMode = PmxSphereMode.None, ToonMode = PmxToonMode.Common, ToonTextureIndex = 4, Memo = "", FaceVertexCount = 3 },
                new() { Name = "c6", EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1, Ambient = Vector3.Zero, DrawMode = 0, EdgeColor = Vector4.One, EdgeSize = 0, TextureIndex = 0, SphereTextureIndex = -1, SphereMode = PmxSphereMode.None, ToonMode = PmxToonMode.Common, ToonTextureIndex = 5, Memo = "", FaceVertexCount = 3 },
                new() { Name = "c4", EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1, Ambient = Vector3.Zero, DrawMode = 0, EdgeColor = Vector4.One, EdgeSize = 0, TextureIndex = 0, SphereTextureIndex = -1, SphereMode = PmxSphereMode.None, ToonMode = PmxToonMode.Common, ToonTextureIndex = 3, Memo = "", FaceVertexCount = 3 }
            };
            var baseModel = new PmxModel
            {
                Header = template.Header, Name = "classic-edge", EnglishName = "", Comment = "", EnglishComment = "",
                Vertices = template.Vertices,
                Faces = [new(0, 1, 2), new(0, 1, 2), new(0, 1, 2), new(0, 1, 2), new(0, 1, 2)],
                Textures = ["diffuse.bmp"],
                Materials = materials,
                Bones = template.Bones, Morphs = [], DisplayFrames = [], RigidBodies = [], Joints = [], SoftBodies = []
            };
            File.WriteAllBytes(sourcePath, PmxWriter.ToBytes(baseModel));

            var composition = new SceneCompositionEditor();
            var asset = LoadClassicAsset(sourcePath, Token);
            Guid id = composition.Add("actor", sourcePath, ModelRole.Character, asset.Source).Id;

            byte[] bytesD0 = Bmp24(1, 2, 111);
            byte[] bytesD1 = Bmp24(1, 2, 122);
            byte[] bytesS4 = Bmp24(1, 2, 144);
            byte[] bytesS5 = Bmp24(1, 2, 155);
            byte[] bytesS6 = Bmp24(1, 2, 166);
            var seed = EditorClassicToonPackage.ReadPackage(
                new MultiMaterialSeedResources(id,
                [
                    (0, 0, "toon0.bmp", bytesD0),
                    (1, 0, "toon0.bmp", bytesD1),
                    (2, 5, "toon05.bmp", bytesS5),
                    (3, 6, "toon06.bmp", bytesS6),
                    (4, 4, "toon04.bmp", bytesS4)
                ]), Token)!;
            asset = seed.Apply(id, asset, sourcePath, Token);
            composition.ReplaceMaterialSource(id, asset.Source);

            var motion = SceneMotionAsset.FromMotion(new VmdMotion { ModelName = asset.Model.Name }, "motion.vmd");
            using var project = new SceneProjectSession(composition, new(),
                [new(id, asset.Model, motion.Motion, PhysicsEnabled: false, Asset: motion)], new NoPhysics());

            var emm = EmmReader.Read(Encoding.ASCII.GetBytes("[Info]\nVersion=3\n[Object]\n[Effect]\nDefault=none\n"));
            var plan = EmmImportPlan.Create(emm, Path.Combine(directory, "project.emm"),
                [new EmmObjectBinding(id, true, sourcePath, 0)], directory);
            var effects = D3D9ClassicEffectsPreparation.Capture(plan, _ => null, new FixtureInspector(), cancellationToken: Token).Preparation!;

            string[] runtimePaths = ["Mda.D3D9.Compatibility.dll", "d3dx9_43.dll", "d3dcompiler_43.dll"];
            foreach (string name in runtimePaths)
                File.WriteAllBytes(Path.Combine(directory, name), [1]);
            // Engine WITHOUT local ToonResources (simulating another machine opening portable .pmc)
            var engine = new EditorClassicRenderEngine(
                new(Path.Combine(directory, runtimePaths[0]), Path.Combine(directory, runtimePaths[1]), Path.Combine(directory, runtimePaths[2])),
                directory,
                (EditorClassicToonResources?)null);

            using var workspace = new EditorProjectWorkspace(engine) { PackageCacheDirectory = Path.Combine(directory, "cache") };
            string initialPmc = Path.Combine(directory, "initial.pmc");
            var options = effects.CreateSaveOptions(project, cancellationToken: Token);
            options = seed.CreateSaveOptions(project, options with { CacheDirectory = Path.Combine(directory, "init-save") }, Token);
            D3D9ClassicProjectStore.Save(initialPmc, project, options, Token);

            workspace.Open(initialPmc, Token);
            var openedSession = workspace.Session!;
            string activePmxPath = openedSession.Objects[0].SourcePath;

            // User overrides Common slot 5 (material 2) with Red=230
            string overridePath = Path.Combine(directory, "override.bmp");
            File.WriteAllBytes(overridePath, Bmp24(1, 2, 230));
            await workspace.ApplyClassicToonAsync(id, [2], overridePath, Token);

            // On disk: swap m2/m3 between slot 5 and slot 6, AND switch m4 to slot 5 (reusing slot 5 override)
            var currentModel = openedSession.CaptureAuthoredContent().Motions[0].Model;
            var swappedMaterials = currentModel.Materials.ToArray();
            swappedMaterials[2] = new() { Name = swappedMaterials[2].Name, EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1, Ambient = Vector3.Zero, DrawMode = 0, EdgeColor = Vector4.One, EdgeSize = 0, TextureIndex = 0, SphereTextureIndex = -1, SphereMode = PmxSphereMode.None, ToonMode = PmxToonMode.Common, ToonTextureIndex = 5, Memo = "", FaceVertexCount = 3 };
            swappedMaterials[3] = new() { Name = swappedMaterials[3].Name, EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1, Ambient = Vector3.Zero, DrawMode = 0, EdgeColor = Vector4.One, EdgeSize = 0, TextureIndex = 0, SphereTextureIndex = -1, SphereMode = PmxSphereMode.None, ToonMode = PmxToonMode.Common, ToonTextureIndex = 4, Memo = "", FaceVertexCount = 3 };
            swappedMaterials[4] = new() { Name = swappedMaterials[4].Name, EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1, Ambient = Vector3.Zero, DrawMode = 0, EdgeColor = Vector4.One, EdgeSize = 0, TextureIndex = 0, SphereTextureIndex = -1, SphereMode = PmxSphereMode.None, ToonMode = PmxToonMode.Common, ToonTextureIndex = 4, Memo = "", FaceVertexCount = 3 };
            File.WriteAllBytes(activePmxPath, PmxWriter.ToBytes(new PmxModel
            {
                Header = currentModel.Header, Name = currentModel.Name, EnglishName = "", Comment = "", EnglishComment = "",
                Vertices = currentModel.Vertices, Faces = currentModel.Faces, Textures = currentModel.Textures, Materials = swappedMaterials,
                Bones = currentModel.Bones, Morphs = [], DisplayFrames = [], RigidBodies = [], Joints = [], SoftBodies = []
            }));

            await workspace.ReloadAllMaterialsAsync(Token);

            var state = Assert.IsType<EditorClassicDocumentState>(workspace.ProjectMetadata);
            state.ValidateSession(openedSession);
            state.Toons!.Validate(openedSession);
            var src = openedSession.Objects[0].Source;
            Assert.Equal((byte)111, ToonRed(src, 0));
            Assert.Equal((byte)122, ToonRed(src, 1));
            Assert.Equal(Vector3.One, src.Surface.Materials[0].ToonShadowColor);
            Assert.Equal(Vector3.One, src.Surface.Materials[1].ToonShadowColor);
            Assert.Equal((byte)166, ToonRed(src, 2)); // moved to slot 6
            Assert.Equal((byte)230, ToonRed(src, 3)); // moved to slot 5 (kept slot 5 override)
            Assert.Equal((byte)230, ToonRed(src, 4)); // switched to slot 5 (reused slot 5 override)
            var slot5State = state.Toons.DescribeCommonSlots(id, openedSession.CaptureAuthoredContent().Motions[0].Model)[4];
            Assert.True(slot5State.Replaced);
            Assert.Equal([3, 4], slot5State.MaterialIndices);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ClassicPortableAccessoryFailsWhenOpenedLocallyThenDeletedAndSkipsWhenAbsentAtOpen()
    {
        string directory = CreateTempDirectory("classic-pmc-acc");
        try
        {
            string pmxPath = Path.Combine(directory, "actor.pmx");
            var model = ClassicModel();
            File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(model));
            File.WriteAllBytes(Path.Combine(directory, "diffuse.bmp"), Bmp24(1, 2, 10));
            File.WriteAllBytes(Path.Combine(directory, "authored.bmp"), Bmp24(1, 2, 20));

            string accDir = Path.Combine(directory, "acc");
            Directory.CreateDirectory(accDir);
            string accTex = Path.Combine(accDir, "tex.bmp");
            File.WriteAllBytes(accTex, Bmp24(1, 2, 41));
            string accPath = Path.Combine(accDir, "part1.x");
            File.WriteAllBytes(accPath, Encoding.ASCII.GetBytes(
                "xof 0303txt 0032\nMesh { 3; 0;0;0;, 1;0;0;, 0;1;0;; 1; 3;0,1,2;; MeshMaterialList { 1; 1; 0;; Material { 1;1;1;1;; 1; 0;0;0;; 0;0;0;; TextureFilename { \"tex.bmp\"; } } } }"));

            var composition = new SceneCompositionEditor();
            var asset = LoadClassicAsset(pmxPath, Token);
            Guid actorId = composition.Add("actor", pmxPath, ModelRole.Character, asset.Source).Id;
            var seed = EditorClassicToonPackage.ReadPackage(new ClassicSeedResources(actorId, Bmp24(1, 2, 20)), Token)!;
            asset = seed.Apply(actorId, asset, pmxPath, Token);
            composition.ReplaceMaterialSource(actorId, asset.Source);
            var motion = SceneMotionAsset.FromMotion(new VmdMotion { ModelName = asset.Model.Name }, "motion.vmd");
            var acc = new SceneProjectAccessory(Guid.NewGuid(), PreparedPmmAccessory.FromOriginalBytes(1, accPath, File.ReadAllBytes(accPath), unitScale: 1f, cancellationToken: Token));
            var pmmDoc = AccessoryPmmDocument(model, accPath, accPath);
            pmmDoc = new()
            {
                AnsiCodePage = pmmDoc.AnsiCodePage, PanelStates = pmmDoc.PanelStates, OutputWidth = pmmDoc.OutputWidth, OutputHeight = pmmDoc.OutputHeight,
                CameraFov = pmmDoc.CameraFov, Camera = pmmDoc.Camera, Settings = pmmDoc.Settings, Models = pmmDoc.Models,
                AccessoryNames = [pmmDoc.AccessoryNames[0]], Accessories = [pmmDoc.Accessories[0]]
            };
            var controls = ScenePmmControlState.Create(pmmDoc, [new(actorId, 0, asset.Model)]);

            using var sessionObj = new SceneProjectSession(composition, new(),
                [new(actorId, asset.Model, motion.Motion, PhysicsEnabled: false, Asset: motion)],
                new NoPhysics(), pmmControls: controls, accessories: [acc], cancellationToken: Token);
            var accState = D3D9ClassicAccessoryAssets.Capture([acc], (bytes, tok) => EditorTextureLoader.Decode(bytes, tok, Token), cancellationToken: Token);

            string[] runtimePaths = ["Mda.D3D9.Compatibility.dll", "d3dx9_43.dll", "d3dcompiler_43.dll"];
            foreach (string name in runtimePaths)
                File.WriteAllBytes(Path.Combine(directory, name), [1]);
            var engine = new EditorClassicRenderEngine(
                new(Path.Combine(directory, runtimePaths[0]), Path.Combine(directory, runtimePaths[1]), Path.Combine(directory, runtimePaths[2])),
                directory,
                CreateTestToonResources(directory, Bmp24(1, 2, 20)));
            var emm = EmmReader.Read(Encoding.ASCII.GetBytes("[Info]\nVersion=3\n[Object]\n[Effect]\nDefault=none\n"));
            var plan = EmmImportPlan.Create(emm, Path.Combine(directory, "project.emm"),
                [new EmmObjectBinding(actorId, true, pmxPath, 0), new EmmObjectBinding(acc.ObjectId, false, accPath, 1)], directory);
            var effects = D3D9ClassicEffectsPreparation.Capture(plan, _ => null, new FixtureInspector(), cancellationToken: Token).Preparation!;

            string pmcPath = Path.Combine(directory, "with-acc.pmc");
            var options = effects.CreateSaveOptions(sessionObj, cancellationToken: Token);
            options = D3D9ClassicAccessoryAssets.CreateSaveOptions(sessionObj, accState, options);
            options = seed.CreateSaveOptions(sessionObj, options with { CacheDirectory = Path.Combine(directory, "save-cache") }, Token);
            D3D9ClassicProjectStore.Save(pmcPath, sessionObj, options, Token);

            // Case 1: .x existed at Open time, then deleted -> ReloadAllMaterialsAsync fails atomically
            using (var wsLocal = new EditorProjectWorkspace(engine) { PackageCacheDirectory = Path.Combine(directory, "cache1") })
            {
                wsLocal.Open(pmcPath, Token);
                var activeModel = wsLocal.Session!.CaptureAuthoredContent().Motions[0].Model;
                string activeDir = Path.GetDirectoryName(wsLocal.Session.Objects[0].SourcePath)!;
                File.WriteAllBytes(Path.Combine(activeDir, activeModel.Textures[0]), Bmp24(1, 2, 180));
                var sourceBefore = wsLocal.Session.Objects[0].Source;
                File.Delete(accPath);
                await Assert.ThrowsAsync<FileNotFoundException>(() => wsLocal.ReloadAllMaterialsAsync(Token));
                Assert.Same(sourceBefore, wsLocal.Session.Objects[0].Source);
            }

            // Case 2: .x was absent at Open time (transferred portable .pmc) -> accessory skipped cleanly, model reloads
            using (var wsPortable = new EditorProjectWorkspace(engine) { PackageCacheDirectory = Path.Combine(directory, "cache2") })
            {
                wsPortable.Open(pmcPath, Token);
                var activeModel = wsPortable.Session!.CaptureAuthoredContent().Motions[0].Model;
                string activeDir = Path.GetDirectoryName(wsPortable.Session.Objects[0].SourcePath)!;
                File.WriteAllBytes(Path.Combine(activeDir, activeModel.Textures[0]), Bmp24(1, 2, 185));
                var res = await wsPortable.ReloadAllMaterialsAsync(Token);
                Assert.Equal(1, res.ReloadedModelCount);
                Assert.Equal(0, res.ReloadedAccessoryCount);
                Assert.Equal((byte)185, DiffuseRed(wsPortable.Session.Objects[0].Source, 0));
            }
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public Task ClassicMixedLocalAndSkippedPortableAccessoryPreservesFrozenPortableTexturesAndReSaves()
        => VerifyMixedAccessoryResaveAsync(rewriteVersion: false);

    [Fact]
    public Task ClassicAccessoryPublishesReadableMetadataAfterNumericRewrite()
        => VerifyMixedAccessoryResaveAsync(rewriteVersion: true);

    private async Task VerifyMixedAccessoryResaveAsync(bool rewriteVersion)
    {
        string directory = CreateTempDirectory("classic-pmc-mixed-acc");
        try
        {
            string pmxPath = Path.Combine(directory, "actor.pmx");
            var model = ClassicModel();
            File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(model));
            File.WriteAllBytes(Path.Combine(directory, "diffuse.bmp"), Bmp24(1, 2, 10));
            File.WriteAllBytes(Path.Combine(directory, "authored.bmp"), Bmp24(1, 2, 20));

            string acc1Dir = Path.Combine(directory, "acc1");
            string acc2Dir = Path.Combine(directory, "acc2");
            Directory.CreateDirectory(acc1Dir);
            Directory.CreateDirectory(acc2Dir);
            string acc1Tex = Path.Combine(acc1Dir, "tex1.bmp");
            string acc2Tex = Path.Combine(acc2Dir, "tex2.bmp");
            File.WriteAllBytes(acc1Tex, Bmp24(1, 2, 41));
            File.WriteAllBytes(acc2Tex, Bmp24(1, 2, 82));

            string acc1Path = Path.Combine(acc1Dir, "part1.x");
            string acc2Path = Path.Combine(acc2Dir, "part2.x");
            File.WriteAllBytes(acc1Path, Encoding.ASCII.GetBytes(
                "xof 0303txt 0032\nMesh { 3; 0;0;0;, 1;0;0;, 0;1;0;; 1; 3;0,1,2;; MeshMaterialList { 1; 1; 0;; Material { 1;1;1;1;; 1; 0;0;0;; 0;0;0;; TextureFilename { \"tex1.bmp\"; } } } }"));
            File.WriteAllBytes(acc2Path, Encoding.ASCII.GetBytes(
                "xof 0303txt 0032\nMesh { 3; 0;0;0;, 1;0;0;, 0;1;0;; 1; 3;0,1,2;; MeshMaterialList { 1; 1; 0;; Material { 1;1;1;1;; 1; 0;0;0;; 0;0;0;; TextureFilename { \"tex2.bmp\"; } } } }"));

            var composition = new SceneCompositionEditor();
            var asset = LoadClassicAsset(pmxPath, Token);
            Guid actorId = composition.Add("actor", pmxPath, ModelRole.Character, asset.Source).Id;
            var seed = EditorClassicToonPackage.ReadPackage(new ClassicSeedResources(actorId, Bmp24(1, 2, 20)), Token)!;
            asset = seed.Apply(actorId, asset, pmxPath, Token);
            composition.ReplaceMaterialSource(actorId, asset.Source);
            var motion = SceneMotionAsset.FromMotion(new VmdMotion { ModelName = asset.Model.Name }, "motion.vmd");
            var acc1 = new SceneProjectAccessory(Guid.NewGuid(), PreparedPmmAccessory.FromOriginalBytes(1, acc1Path, File.ReadAllBytes(acc1Path), unitScale: 1f, cancellationToken: Token));
            var acc2 = new SceneProjectAccessory(Guid.NewGuid(), PreparedPmmAccessory.FromOriginalBytes(2, acc2Path, File.ReadAllBytes(acc2Path), unitScale: 1f, cancellationToken: Token));
            var pmmDoc = AccessoryPmmDocument(model, acc1Path, acc2Path);
            var controls = ScenePmmControlState.Create(pmmDoc, [new(actorId, 0, asset.Model)]);

            using var sessionObj = new SceneProjectSession(composition, new(),
                [new(actorId, asset.Model, motion.Motion, PhysicsEnabled: false, Asset: motion)],
                new NoPhysics(), pmmControls: controls, accessories: [acc1, acc2], cancellationToken: Token);
            var accState = D3D9ClassicAccessoryAssets.Capture([acc1, acc2], (bytes, tok) => EditorTextureLoader.Decode(bytes, tok, Token), cancellationToken: Token);

            string[] runtimePaths = ["Mda.D3D9.Compatibility.dll", "d3dx9_43.dll", "d3dcompiler_43.dll"];
            foreach (string name in runtimePaths)
                File.WriteAllBytes(Path.Combine(directory, name), [1]);
            var engine = new EditorClassicRenderEngine(
                new(Path.Combine(directory, runtimePaths[0]), Path.Combine(directory, runtimePaths[1]), Path.Combine(directory, runtimePaths[2])),
                directory,
                CreateTestToonResources(directory, Bmp24(1, 2, 20)));
            var emm = EmmReader.Read(Encoding.ASCII.GetBytes("[Info]\nVersion=3\n[Object]\n[Effect]\nDefault=none\n"));
            var plan = EmmImportPlan.Create(emm, Path.Combine(directory, "project.emm"),
                [new EmmObjectBinding(actorId, true, pmxPath, 0), new EmmObjectBinding(acc1.ObjectId, false, acc1Path, 1), new EmmObjectBinding(acc2.ObjectId, false, acc2Path, 2)], directory);
            var effects = D3D9ClassicEffectsPreparation.Capture(plan, _ => null, new FixtureInspector(), cancellationToken: Token).Preparation!;

            string pmcPath = Path.Combine(directory, "mixed.pmc");
            var options = effects.CreateSaveOptions(sessionObj, cancellationToken: Token);
            options = D3D9ClassicAccessoryAssets.CreateSaveOptions(sessionObj, accState, options);
            options = seed.CreateSaveOptions(sessionObj, options with { CacheDirectory = Path.Combine(directory, "save-cache") }, Token);
            if (rewriteVersion)
            {
                var extensions = new Dictionary<string, JsonElement>(options.OptionalExtensions);
                const string key = D3D9ClassicAccessoryAssets.ExtensionName;
                var metadata = JsonNode.Parse(extensions[key].GetRawText())!.AsObject();
                metadata["schemaVersion"] = JsonNode.Parse("1.0");
                extensions[key] = JsonSerializer.SerializeToElement(metadata);
                Assert.Equal("1.0", extensions[key].GetProperty("schemaVersion").GetRawText());
                options = options with { OptionalExtensions = extensions };
            }
            D3D9ClassicProjectStore.Save(pmcPath, sessionObj, options, Token);

            // Remove acc2's entire original directory BEFORE opening .pmc (portable missing acc2, local acc1)
            Directory.Delete(acc2Dir, true);

            using var workspace = new EditorProjectWorkspace(engine) { PackageCacheDirectory = Path.Combine(directory, "open-cache") };
            workspace.Open(pmcPath, Token);
            File.WriteAllBytes(acc1Tex, Bmp24(1, 2, 211));

            var reload = await workspace.ReloadAllMaterialsAsync(Token);
            Assert.Equal(1, reload.ReloadedAccessoryCount);
            var state = Assert.IsType<EditorClassicDocumentState>(workspace.ProjectMetadata);
            Assert.Equal((byte)211, state.AccessoryAssets!.AccessoryTextures[acc1.ObjectId]["tex1.bmp"].Rgba[0]);
            Assert.Equal((byte)82, state.AccessoryAssets.AccessoryTextures[acc2.ObjectId]["tex2.bmp"].Rgba[0]);

            string resavePmc = Path.Combine(directory, "mixed-resaved.pmc");
            workspace.Save(resavePmc, Token);
            using var reopened = new EditorProjectWorkspace(engine) { PackageCacheDirectory = Path.Combine(directory, "reopen-cache") };
            reopened.Open(resavePmc, Token);
            var reopenedState = Assert.IsType<EditorClassicDocumentState>(reopened.ProjectMetadata);
            Assert.Equal((byte)211, reopenedState.AccessoryAssets!.AccessoryTextures[acc1.ObjectId]["tex1.bmp"].Rgba[0]);
            Assert.Equal((byte)82, reopenedState.AccessoryAssets.AccessoryTextures[acc2.ObjectId]["tex2.bmp"].Rgba[0]);

            // A second, opaque consumer of the same input still requires the old bytes.
            string shared = Assert.Single(accState.ResourcePaths,
                path => accState.CopyResourceBytes(path).SequenceEqual(Bmp24(1, 2, 41)));
            using var storage = new Yukiori.Plugins.ScopedPluginProjectStorage(workspace.PluginStorageBackend, "example.neutral");
            await storage.WriteExtensionJsonAsync("note", JsonSerializer.Serialize(new { path = shared }), false, Token);
            string conflict = Path.Combine(directory, "conflict.pmc");
            Assert.Contains(shared, Assert.Throws<InvalidDataException>(() => workspace.Save(conflict, Token)).Message);
            Assert.False(File.Exists(conflict));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ModernReloadResolvesNormalizedRelativeTokensEnforces4096BudgetAndStaleGuards()
    {
        string directory = CreateTempDirectory("modern-guards");
        try
        {
            string texPath = Path.Combine(directory, "a.bmp");
            File.WriteAllBytes(texPath, Bmp24(1, 2, 33));
            string pmxA = Path.Combine(directory, "a.pmx");
            string pmxB = Path.Combine(directory, "b.pmx");
            var modelA = ModelWithDiffuseAndToon(Vector4.One, 1.0f, "a.bmp");
            File.WriteAllBytes(pmxA, PmxWriter.ToBytes(modelA));
            File.WriteAllBytes(pmxB, PmxWriter.ToBytes(ModelWithDiffuseAndToon(Vector4.One, 1.0f, "a.bmp")));

            using var workspace = new EditorProjectWorkspace();
            Guid idA = workspace.AddModel(pmxA, EditorProjectWorkspace.LoadModelAsset(pmxA, Token), ModelRole.Character);

            // 1. ./a.bmp matches a.bmp via loader path resolution when profile is present
            var layout = D3D12MaterialBindingLayout.Capture(workspace.Session!.Objects[0].Source);
            var initGuard = layout.CaptureTexture(0);
            workspace.MaterialBindings[idA] = new D3D12MaterialBindingProfile(
                "dot-slash-test",
                "DotSlash",
                layout.Fingerprint,
                [new D3D12MaterialBindingProfileRow(0, D3D12CharacterMaterialRole.Body, textureGuards: [initGuard])],
                layout.Version);

            File.WriteAllBytes(texPath, Bmp24(1, 2, 144));
            File.WriteAllBytes(pmxA, PmxWriter.ToBytes(ModelWithDiffuseAndToon(Vector4.One, 1.0f, "./a.bmp")));
            await workspace.ReloadModelMaterialsAsync(idA, Token);
            Assert.NotEqual(initGuard.RgbaSha256, workspace.MaterialBindings[idA].Materials[0].TextureGuards[0].RgbaSha256);
            Assert.Equal((byte)144, DiffuseRed(workspace.Session.Objects[0].Source, 0));
            _ = workspace.CaptureRenderBinding();

            // 2. Style change on unrelated model does NOT abort single-model reload; style change on target DOES abort with ReloadStale
            Guid idB = workspace.AddModel(pmxB, EditorProjectWorkspace.LoadModelAsset(pmxB, Token), ModelRole.Character);
            var altStyle = new RenderingPresetReference("endfield");
            bool flipUnrelated = true;
            workspace.BeforeMaterialReloadCommitHook = () =>
            {
                if (flipUnrelated)
                    workspace.Session.SetModelRenderingStyle(idB, altStyle, Token);
                else
                    workspace.Session.SetModelRenderingStyle(idA, altStyle, Token);
                return Task.CompletedTask;
            };
            File.WriteAllBytes(texPath, Bmp24(1, 2, 155));
            await workspace.ReloadModelMaterialsAsync(idA, Token);
            Assert.Equal((byte)155, DiffuseRed(workspace.Session.Objects[0].Source, 0));

            flipUnrelated = false;
            await Assert.ThrowsAsync<InvalidOperationException>(() => workspace.ReloadModelMaterialsAsync(idA, Token));
            Assert.Equal((byte)155, DiffuseRed(workspace.Session.Objects[0].Source, 0));

            // 3. Adding a model concurrently during ReloadAllMaterialsAsync triggers ReloadStale
            workspace.Session.SetModelRenderingStyle(idA, new RenderingPresetReference("mmd"), Token);
            string pmxC = Path.Combine(directory, "c.pmx");
            File.WriteAllBytes(pmxC, PmxWriter.ToBytes(ModelWithDiffuseAndToon(Vector4.One, 1.0f, "a.bmp")));
            workspace.BeforeMaterialReloadCommitHook = () =>
            {
                workspace.BeforeMaterialReloadCommitHook = null;
                workspace.AddModel(pmxC, EditorProjectWorkspace.LoadModelAsset(pmxC, Token), ModelRole.Character);
                return Task.CompletedTask;
            };
            await Assert.ThrowsAsync<InvalidOperationException>(() => workspace.ReloadAllMaterialsAsync(Token));
            workspace.BeforeMaterialReloadCommitHook = null;

            // 4. Reloaded texture table > 4096 even with no suffix textures fails budget check in preparation
            var template = EditorRecoveryPmaIntegrationTests.Model();
            int overLimit = D3D12MaterialBindingPma.MaxTexturesPerObject + 1;
            string[] manyTextures = new string[overLimit];
            Array.Fill(manyTextures, "a.bmp");
            var bigMats = new PmxMaterial[overLimit];
            var bigFaces = new PmxTriangle[overLimit];
            for (int i = 0; i < overLimit; i++)
            {
                bigFaces[i] = new PmxTriangle(0, 1, 2);
                bigMats[i] = new()
                {
                    Name = $"m{i}", EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1,
                    Ambient = Vector3.Zero, DrawMode = 0, EdgeColor = Vector4.One, EdgeSize = 1,
                    TextureIndex = i, SphereTextureIndex = -1, SphereMode = PmxSphereMode.None,
                    ToonMode = PmxToonMode.Common, ToonTextureIndex = 0, Memo = "", FaceVertexCount = 3
                };
            }
            var bigModel = new PmxModel
            {
                Header = new()
                {
                    Version = template.Header.Version, HeaderDataSize = template.Header.HeaderDataSize,
                    TextEncoding = template.Header.TextEncoding, AdditionalUvCount = template.Header.AdditionalUvCount,
                    VertexIndexSize = template.Header.VertexIndexSize, TextureIndexSize = 2,
                    MaterialIndexSize = template.Header.MaterialIndexSize, BoneIndexSize = template.Header.BoneIndexSize,
                    MorphIndexSize = template.Header.MorphIndexSize, RigidBodyIndexSize = template.Header.RigidBodyIndexSize
                },
                Name = "big", EnglishName = "", Comment = "", EnglishComment = "",
                Vertices = template.Vertices, Faces = bigFaces, Textures = manyTextures, Materials = bigMats,
                Bones = template.Bones, Morphs = [], DisplayFrames = [], RigidBodies = [], Joints = [], SoftBodies = []
            };
            string bigPmx = Path.Combine(directory, "big.pmx");
            File.WriteAllBytes(bigPmx, PmxWriter.ToBytes(bigModel));
            // Create a dummy disk swap: start at 4095 authored + 2 more? Wait: bigModel already has 4097 authored mats -> write 4096 distinct on initial load?
            // Use PmxModel with 4097 materials all using ordinal 0? No, unique TextureIndex values produce authored ordinals 0..N.
            // Wait: ValidateModelTopologyCompatible checks Faces/Materials count, so create initial model with 4097 materials sharing 1 texture ("a.bmp") -> 1 authored texture!
            // Then on disk change materials so they reference 4097 distinct texture tokens (still same 4097 materials/faces!) -> 4097 authored textures > 4096!
            var initialBigMats = bigMats.Select((m, idx) => new PmxMaterial
            {
                Name = m.Name, EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1,
                Ambient = Vector3.Zero, DrawMode = 0, EdgeColor = Vector4.One, EdgeSize = 1,
                TextureIndex = 0, SphereTextureIndex = -1, SphereMode = PmxSphereMode.None,
                ToonMode = PmxToonMode.Common, ToonTextureIndex = 0, Memo = "", FaceVertexCount = 3
            }).ToArray();
            var initialBigModel = new PmxModel
            {
                Header = bigModel.Header, Name = bigModel.Name, EnglishName = "", Comment = "", EnglishComment = "",
                Vertices = bigModel.Vertices, Faces = bigModel.Faces, Textures = ["a.bmp"], Materials = initialBigMats,
                Bones = bigModel.Bones, Morphs = [], DisplayFrames = [], RigidBodies = [], Joints = [], SoftBodies = []
            };
            File.WriteAllBytes(bigPmx, PmxWriter.ToBytes(initialBigModel));
            Guid bigId = workspace.AddModel(bigPmx, EditorProjectWorkspace.LoadModelAsset(bigPmx, Token), ModelRole.Character);
            File.WriteAllBytes(bigPmx, PmxWriter.ToBytes(bigModel));
            await Assert.ThrowsAsync<InvalidDataException>(() => workspace.ReloadModelMaterialsAsync(bigId, Token));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    public async ValueTask DisposeAsync() => await Task.Run(session.Dispose).ConfigureAwait(false);

    private static async Task WaitUntilIdleAsync(EditorShellViewModel shell)
    {
        for (int i = 0; i < 200; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (!shell.IsBusy)
                return;
            await Task.Delay(15, Token);
        }
        throw new TimeoutException("Timed out waiting for EditorShellViewModel operation to finish.");
    }

    private static EditorClassicToonResources CreateTestToonResources(string directory, byte[] imageBytes)
    {
        var resources = Enumerable.Range(0, 11).Select(slot =>
        {
            string name = slot == 0 ? "toon0.bmp" : $"toon{slot:00}.bmp";
            return new EditorClassicToonResources.Resource(slot, name, name, imageBytes,
                EditorTextureLoader.Decode(imageBytes, name, Token));
        }).ToArray();
        var toonCtor = typeof(EditorClassicToonResources).GetConstructors(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Single();
        return (EditorClassicToonResources)toonCtor.Invoke([directory, Path.Combine(directory, "MikuMikuDance.exe"), new string('a', 64), resources, Array.Empty<string>()]);
    }

    private static string CreateTempDirectory(string suffix)
    {
        string path = Path.Combine(Path.GetTempPath(), "mda-material-reload", suffix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    internal static byte DiffuseRed(OriginalFrameScene source, int materialIndex)
        => source.Surface.Snapshot.Textures[source.Surface.Snapshot.Materials[materialIndex].DiffuseTexture].Rgba[0];

    private static byte ToonRed(OriginalFrameScene source, int materialIndex)
        => source.Surface.Snapshot.Textures[source.Surface.Snapshot.Materials[materialIndex].ToonTexture].Rgba[0];

    internal static byte[] Bmp24(byte b, byte g, byte r)
    {
        byte[] bytes = new byte[58];
        using var stream = new MemoryStream(bytes, writable: true);
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)'B'); writer.Write((byte)'M'); writer.Write(58); writer.Write(0); writer.Write(54);
        writer.Write(40); writer.Write(1); writer.Write(1); writer.Write((short)1); writer.Write((short)24);
        writer.Write(0); writer.Write(4); writer.Write(0); writer.Write(0); writer.Write(0); writer.Write(0);
        writer.Write(new byte[] { b, g, r, 0 });
        return bytes;
    }

    private static SceneAnimationModelAsset LoadClassicAsset(string path, CancellationToken token)
    {
        using var stream = File.OpenRead(path);
        return EditorProjectWorkspace.CreateModelAsset(PmxReader.Read(stream), path, token);
    }

    internal static PmxModel ModelWithDiffuseAndToon(Vector4 diffuseColor, float edgeSize, string textureName = "diffuse.bmp")
    {
        var template = EditorRecoveryPmaIntegrationTests.Model();
        return new()
        {
            Header = template.Header,
            Name = "reload actor",
            EnglishName = "",
            Comment = "",
            EnglishComment = "",
            Vertices = template.Vertices,
            Faces = [new(0, 1, 2)],
            Textures = [textureName],
            Materials =
            [
                new()
                {
                    Name = "mat0",
                    EnglishName = "",
                    Diffuse = diffuseColor,
                    Specular = Vector3.Zero,
                    SpecularPower = 1,
                    Ambient = Vector3.Zero,
                    DrawMode = PmxDrawModeFlags.DrawEdge,
                    EdgeColor = Vector4.One,
                    EdgeSize = edgeSize,
                    TextureIndex = 0,
                    SphereTextureIndex = -1,
                    SphereMode = PmxSphereMode.None,
                    ToonMode = PmxToonMode.Common,
                    ToonTextureIndex = 0,
                    Memo = "",
                    FaceVertexCount = 3
                }
            ],
            Bones = template.Bones,
            Morphs = [],
            DisplayFrames = [],
            RigidBodies = [],
            Joints = [],
            SoftBodies = []
        };
    }

    internal static PmxModel TwoMaterialModel(IReadOnlyList<string> textures, int mat0Tex, int mat1Tex, int mat0Sphere)
    {
        var single = ModelWithDiffuseAndToon(Vector4.One, 1.0f);
        return new()
        {
            Header = single.Header,
            Name = single.Name,
            EnglishName = "",
            Comment = "",
            EnglishComment = "",
            Vertices = single.Vertices,
            Faces = [new(0, 1, 2), new(0, 1, 2)],
            Textures = textures,
            Materials =
            [
                new()
                {
                    Name = "mat0",
                    EnglishName = "",
                    Diffuse = Vector4.One,
                    Specular = Vector3.Zero,
                    SpecularPower = 1,
                    Ambient = Vector3.Zero,
                    DrawMode = PmxDrawModeFlags.DrawEdge,
                    EdgeColor = Vector4.One,
                    EdgeSize = 1,
                    TextureIndex = mat0Tex,
                    SphereTextureIndex = mat0Sphere,
                    SphereMode = mat0Sphere >= 0 ? PmxSphereMode.Add : PmxSphereMode.None,
                    ToonMode = PmxToonMode.Common,
                    ToonTextureIndex = 0,
                    Memo = "",
                    FaceVertexCount = 3
                },
                new()
                {
                    Name = "mat1",
                    EnglishName = "",
                    Diffuse = Vector4.One,
                    Specular = Vector3.Zero,
                    SpecularPower = 1,
                    Ambient = Vector3.Zero,
                    DrawMode = 0,
                    EdgeColor = Vector4.One,
                    EdgeSize = 1,
                    TextureIndex = mat1Tex,
                    SphereTextureIndex = -1,
                    SphereMode = PmxSphereMode.None,
                    ToonMode = PmxToonMode.Common,
                    ToonTextureIndex = 0,
                    Memo = "",
                    FaceVertexCount = 3
                }
            ],
            Bones = single.Bones,
            Morphs = [],
            DisplayFrames = [],
            RigidBodies = [],
            Joints = [],
            SoftBodies = []
        };
    }

    private static PmxModel ModelWithTwoMaterials()
        => TwoMaterialModel(["diffuse.bmp"], mat0Tex: 0, mat1Tex: 0, mat0Sphere: -1);

    private static PmxModel ClassicModel()
    {
        var template = EditorRecoveryPmaIntegrationTests.Model();
        return new()
        {
            Header = template.Header,
            Name = "classic reload",
            EnglishName = "",
            Comment = "",
            EnglishComment = "",
            Vertices = template.Vertices,
            Faces = [new(0, 1, 2), new(0, 1, 2), new(0, 1, 2)],
            Textures = ["diffuse.bmp", "authored.bmp"],
            Materials =
            [
                new()
                {
                    Name = "m0", EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1,
                    Ambient = Vector3.Zero, DrawMode = 0, EdgeColor = Vector4.One, EdgeSize = 0,
                    TextureIndex = 0, SphereTextureIndex = -1, SphereMode = PmxSphereMode.None,
                    ToonMode = PmxToonMode.Separate, ToonTextureIndex = -1, Memo = "", FaceVertexCount = 3
                },
                new()
                {
                    Name = "m1", EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1,
                    Ambient = Vector3.Zero, DrawMode = 0, EdgeColor = Vector4.One, EdgeSize = 0,
                    TextureIndex = 0, SphereTextureIndex = -1, SphereMode = PmxSphereMode.None,
                    ToonMode = PmxToonMode.Common, ToonTextureIndex = 4, Memo = "", FaceVertexCount = 3
                },
                new()
                {
                    Name = "m2", EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1,
                    Ambient = Vector3.Zero, DrawMode = 0, EdgeColor = Vector4.One, EdgeSize = 0,
                    TextureIndex = 0, SphereTextureIndex = -1, SphereMode = PmxSphereMode.None,
                    ToonMode = PmxToonMode.Separate, ToonTextureIndex = 1, Memo = "", FaceVertexCount = 3
                }
            ],
            Bones = template.Bones,
            Morphs = [],
            DisplayFrames = [],
            RigidBodies = [],
            Joints = [],
            SoftBodies = []
        };
    }

    private static PmmDocument AccessoryPmmDocument(PmxModel model, string acc1Path, string acc2Path)
    {
        byte[] linear = Enumerable.Repeat(new byte[] { 20, 20, 107, 107 }, 4).SelectMany(v => v).ToArray();
        PmmString S(string text) => new(0, text, []);
        var boneNames = model.Bones.Select(b => S(b.Name)).ToArray();
        var boneKeyframes = Enumerable.Range(0, model.Bones.Count).Select(i => new PmmBoneKeyframe
            { ObjectIndex = i, Rotation = Quaternion.Identity, Interpolation = linear }).ToArray();
        var boneStates = Enumerable.Range(0, model.Bones.Count).Select(_ => new PmmBoneState(0, Vector3.Zero, Quaternion.Identity, false, false, 0)).ToArray();

        return new()
        {
            AnsiCodePage = 932,
            PanelStates = new byte[7],
            OutputWidth = 640,
            OutputHeight = 480,
            CameraFov = 30,
            Camera = new() { InitialKeyframe = new() { Interpolation = new byte[24], Fov = 30, ParentModelIndex = -1, ParentBoneIndex = -1 } },
            Settings = new()
            {
                PhysicsSimulationMode = 1, EdgeColorRgb = [0, 0, 0], UnknownMatrix = new byte[64], SelectionTrailerFlag = 0,
                CameraLookAtModelIndex = -1, CameraLookAtBoneIndex = -1, AccessoryIndexAfterModels = 0
            },
            Models =
            [
                new()
                {
                    Index = 0, Name = S(model.Name), Path = S("actor.pmx"), BoneNames = boneNames,
                    SelectedMorphIndices = [-1, -1, -1, -1], Visible = true,
                    InitialBoneKeyframes = boneKeyframes,
                    InitialModelKeyframe = new() { Visible = true },
                    BoneStates = boneStates
                }
            ],
            AccessoryNames = [S("part1"), S("part2")],
            Accessories =
            [
                new()
                {
                    Index = 1, Name = S("part1"), Path = S(acc1Path), DrawOrderIndex = 0,
                    Scale = 2, OpacityAndVisibility = PmmTrackSampling.PackOpacity(1, true),
                    ParentModelIndex = -1, ParentBoneIndex = -1,
                    InitialKeyframe = new() { Scale = 2, OpacityAndVisibility = PmmTrackSampling.PackOpacity(1, true), ParentModelIndex = -1, ParentBoneIndex = -1 }
                },
                new()
                {
                    Index = 2, Name = S("part2"), Path = S(acc2Path), DrawOrderIndex = 1,
                    Scale = 1, OpacityAndVisibility = PmmTrackSampling.PackOpacity(1, true),
                    ParentModelIndex = -1, ParentBoneIndex = -1,
                    InitialKeyframe = new() { Scale = 1, OpacityAndVisibility = PmmTrackSampling.PackOpacity(1, true), ParentModelIndex = -1, ParentBoneIndex = -1 }
                }
            ]
        };
    }

    private sealed class ClassicSeedResources : IPmaPackageResources
    {
        private readonly byte[] bytes;
        public ClassicSeedResources(Guid id, byte[] bytes)
        {
            this.bytes = bytes;
            string sha = Convert.ToHexString(SHA256.HashData(bytes));
            string path = EditorClassicToonPackage.ResourcePrefix + sha.ToLowerInvariant() + ".bin";
            ResourcePaths = [path];
            OptionalExtensions = new Dictionary<string, JsonElement>
            {
                [EditorClassicToonPackage.ExtensionName] = JsonSerializer.SerializeToElement(new
                {
                    schemaVersion = 2,
                    models = new[]
                    {
                        new
                        {
                            objectId = id,
                            materials = new[]
                            {
                                new { materialIndex = 0, slot = 0, imageSha256 = sha },
                                new { materialIndex = 1, slot = 5, imageSha256 = sha }
                            }
                        }
                    },
                    images = new[] { new { sha256 = sha, authoredToken = "toon00.bmp", resourcePath = path } }
                })
            };
        }
        public string Format => PmcProjectStore.Format;
        public Guid ProjectId => Guid.Empty;
        public IReadOnlyDictionary<string, JsonElement> OptionalExtensions { get; }
        public IReadOnlyList<string> ResourcePaths { get; }
        public byte[] ReadResource(string path, long maxBytes = long.MaxValue) => bytes.ToArray();
    }

    private sealed class MultiMaterialSeedResources : IPmaPackageResources
    {
        private readonly Dictionary<string, byte[]> byPath = new(StringComparer.Ordinal);
        public MultiMaterialSeedResources(Guid id, IReadOnlyList<(int MaterialIndex, int Slot, string AuthoredToken, byte[] Bytes)> entries)
        {
            var materials = new List<object>(entries.Count);
            var images = new List<object>();
            var seenSha = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in entries)
            {
                string sha = Convert.ToHexString(SHA256.HashData(entry.Bytes));
                string path = EditorClassicToonPackage.ResourcePrefix + sha.ToLowerInvariant() + ".bin";
                byPath[path] = entry.Bytes;
                materials.Add(new { materialIndex = entry.MaterialIndex, slot = entry.Slot, imageSha256 = sha });
                if (seenSha.Add(sha))
                    images.Add(new { sha256 = sha, authoredToken = entry.AuthoredToken, resourcePath = path });
            }
            ResourcePaths = byPath.Keys.ToArray();
            OptionalExtensions = new Dictionary<string, JsonElement>
            {
                [EditorClassicToonPackage.ExtensionName] = JsonSerializer.SerializeToElement(new
                {
                    schemaVersion = 2,
                    models = new[] { new { objectId = id, materials = materials.ToArray() } },
                    images = images.ToArray()
                })
            };
        }
        public string Format => PmcProjectStore.Format;
        public Guid ProjectId => Guid.Empty;
        public IReadOnlyDictionary<string, JsonElement> OptionalExtensions { get; }
        public IReadOnlyList<string> ResourcePaths { get; }
        public byte[] ReadResource(string path, long maxBytes = long.MaxValue) => byPath[path].ToArray();
    }

    private sealed class FixtureInspector : ID3D9EffectDependencyInspector
    {
        internal int Calls { get; private set; }
        public D3D9EffectDependencyInspection Inspect(D3D9EffectDependencySnapshot topFx,
            Func<D3D9EffectDependencyIncludeRequest, D3D9EffectDependencySnapshot> captureInclude, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            var identity = new D3D9EffectDependencyCompilerIdentity("fixture", new string('a', 64), 64, 936, new string('b', 64));
            D3D9EffectDependencyProfile[] profiles =
            [
                new("effect-mip-off", 0x1000, [new("_INDEX", "PSIZE15")]),
                new("effect-mip-on", 0x1000, [new("_INDEX", "PSIZE15"), new("MME_MIPMAP", "")])
            ];
            return new(D3D9EffectDependencyStatus.Complete, identity, profiles, []);
        }
    }

    private sealed class NoPhysics : IProjectPhysicsBackendProvider
    {
        public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject actor)
            => throw new InvalidOperationException();
        public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings)
            => throw new InvalidOperationException();
    }
}
