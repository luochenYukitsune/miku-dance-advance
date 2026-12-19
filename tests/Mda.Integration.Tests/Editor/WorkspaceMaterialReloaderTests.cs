// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class WorkspaceMaterialReloaderTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void ValidateModelTopologyCompatible_RejectsTopologyChanges_AndAllowsMaterialOrTextureOnlyChanges()
    {
        var baseModel = CreateModel(diffuse: Vector4.One, textures: ["a.bmp"]);

        // Material + texture only change passes.
        var materialOnlyChange = CreateModel(diffuse: new Vector4(0.5f, 0.25f, 0.75f, 1f), textures: ["b.bmp"]);
        WorkspaceMaterialReloader.ValidateModelTopologyCompatible("m", baseModel, materialOnlyChange);

        // Vertex count changed -> rejected.
        var extraVertex = CloneModel(baseModel, vertices: [.. baseModel.Vertices, baseModel.Vertices[0]]);
        Assert.Throws<InvalidOperationException>(() => WorkspaceMaterialReloader.ValidateModelTopologyCompatible("m", baseModel, extraVertex));

        // Face count changed -> rejected.
        var extraFace = CloneModel(baseModel, faces: [.. baseModel.Faces, new PmxTriangle(0, 1, 2)]);
        Assert.Throws<InvalidOperationException>(() => WorkspaceMaterialReloader.ValidateModelTopologyCompatible("m", baseModel, extraFace));

        // Material count changed -> rejected.
        var extraMaterial = CloneModel(baseModel, materials: [.. baseModel.Materials, baseModel.Materials[0]]);
        Assert.Throws<InvalidOperationException>(() => WorkspaceMaterialReloader.ValidateModelTopologyCompatible("m", baseModel, extraMaterial));

        // Face triangle vertex index changed -> rejected.
        var reorderedFace = CloneModel(baseModel, faces: [new PmxTriangle(0, 2, 1)]);
        Assert.Throws<InvalidOperationException>(() => WorkspaceMaterialReloader.ValidateModelTopologyCompatible("m", baseModel, reorderedFace));

        // Material FaceVertexCount changed -> rejected.
        var changedCountMat = CloneMaterial(baseModel.Materials[0], faceVertexCount: 6);
        var changedFaceCount = CloneModel(baseModel, materials: [changedCountMat]);
        Assert.Throws<InvalidOperationException>(() => WorkspaceMaterialReloader.ValidateModelTopologyCompatible("m", baseModel, changedFaceCount));

        // AdditionalUvCount changed -> rejected.
        var changedUvHeader = CloneModel(baseModel, header: CloneHeader(baseModel.Header, additionalUvCount: 1));
        Assert.Throws<InvalidOperationException>(() => WorkspaceMaterialReloader.ValidateModelTopologyCompatible("m", baseModel, changedUvHeader));
    }

    [Fact]
    public void MergeReloadedMaterials_ReusesReferenceWhenUnchanged_AndTakesMaxTextureIndexSize()
    {
        var current = CreateModel(diffuse: Vector4.One, textures: ["a.bmp"], textureIndexSize: 1);
        var identical = CreateModel(diffuse: Vector4.One, textures: ["a.bmp"], textureIndexSize: 1);

        var same = WorkspaceMaterialReloader.MergeReloadedMaterials(current, identical);
        Assert.Same(current, same);

        // TextureIndexSize grows -> new model with max(current, disk).
        var largerIndexSize = CreateModel(diffuse: Vector4.One, textures: ["a.bmp"], textureIndexSize: 2);
        var upgraded = WorkspaceMaterialReloader.MergeReloadedMaterials(current, largerIndexSize);
        Assert.NotSame(current, upgraded);
        Assert.Equal(2, upgraded.Header.TextureIndexSize);
        Assert.Same(current.Vertices, upgraded.Vertices);
        Assert.Same(current.Bones, upgraded.Bones);

        // Material changed with smaller disk TextureIndexSize -> preserves current max size.
        var currentSize2 = CreateModel(diffuse: Vector4.One, textures: ["a.bmp"], textureIndexSize: 2);
        var changedMatSize1 = CreateModel(diffuse: new Vector4(0.2f, 0.3f, 0.4f, 1f), textures: ["b.bmp"], textureIndexSize: 1);
        var merged = WorkspaceMaterialReloader.MergeReloadedMaterials(currentSize2, changedMatSize1);
        Assert.NotSame(currentSize2, merged);
        Assert.Equal(2, merged.Header.TextureIndexSize);
        Assert.Equal(["b.bmp"], merged.Textures);
        Assert.Equal(new Vector4(0.2f, 0.3f, 0.4f, 1f), merged.Materials[0].Diffuse);
    }

    [Fact]
    public void CombineAuthoredAndSuffixTextures_PreservesSuffixAndEnforcesBudgetLimit()
    {
        var tex0 = SolidTexture(10);
        var tex1 = SolidTexture(20);
        var suffix0 = SolidTexture(30);
        var suffix1 = SolidTexture(40);

        var combined = WorkspaceMaterialReloader.CombineAuthoredAndSuffixTextures(
            [tex0, tex1],
            [SolidTexture(1), suffix0, suffix1],
            oldSuffixStart: 1);
        Assert.Equal(4, combined.Length);
        Assert.Same(tex0, combined[0]);
        Assert.Same(tex1, combined[1]);
        Assert.Same(suffix0, combined[2]);
        Assert.Same(suffix1, combined[3]);

        // Zero suffix returns authored list.
        var noSuffix = WorkspaceMaterialReloader.CombineAuthoredAndSuffixTextures([tex0], [SolidTexture(1)], oldSuffixStart: 1);
        Assert.Single(noSuffix);
        Assert.Same(tex0, noSuffix[0]);

        // Budget exceeded by authored + suffix throws exact InvalidDataException.
        var maxMinusOne = new SceneTexture[D3D12MaterialBindingPma.MaxTexturesPerObject];
        Array.Fill(maxMinusOne, tex0);
        var overWithSuffix = Assert.Throws<InvalidDataException>(() =>
            WorkspaceMaterialReloader.CombineAuthoredAndSuffixTextures(maxMinusOne, [tex0, suffix0], oldSuffixStart: 1));
        Assert.Equal("Reloaded texture table exceeds the portable material texture budget.", overWithSuffix.Message);

        // Budget exceeded by authored alone throws exact InvalidDataException.
        var overAuthored = new SceneTexture[D3D12MaterialBindingPma.MaxTexturesPerObject + 1];
        Array.Fill(overAuthored, tex0);
        var overWithoutSuffix = Assert.Throws<InvalidDataException>(() =>
            WorkspaceMaterialReloader.CombineAuthoredAndSuffixTextures(overAuthored, [tex0], oldSuffixStart: 1));
        Assert.Equal("Reloaded texture table exceeds the portable material texture budget.", overWithoutSuffix.Message);
    }

    [Fact]
    public void BuildTextureOrdinalMapAndRefreshModernProfile_RemapsOrdinalsPreservesNegativeSlotsAndRejectsMissing()
    {
        string modelDir = Path.GetFullPath("virtual-model-dir");
        var texA = SolidTexture(11);
        var texB = SolidTexture(22);
        var texSuffix = SolidTexture(33);

        // Old model: mat0 -> a.bmp (ord 0), mat1 -> b.bmp (ord 1), plus 1 suffix texture at ord 2.
        var oldModel = CreateTwoMaterialModel(["a.bmp", "b.bmp"], mat0Tex: 0, mat1Tex: 1);
        var oldBase = CreateFrameScene(oldModel, name => name == "a.bmp" ? texA : texB);
        var oldWithSuffix = AppendSuffixTexture(oldBase, texSuffix);

        // New model: swap order (mat0 -> b.bmp ord 0, mat1 -> ./a.bmp ord 1) + preserve suffix at ord 2.
        var newTexA = SolidTexture(99);
        var newModel = CreateTwoMaterialModel(["b.bmp", "./a.bmp"], mat0Tex: 0, mat1Tex: 1);
        var newBase = CreateFrameScene(newModel, name => name.Contains("a.bmp") ? newTexA : texB);
        var newWithSuffix = AppendSuffixTexture(newBase, texSuffix);

        int oldSuffixStart = WorkspaceMaterialReloader.MaxAuthoredTextureOrdinal(oldBase) + 1;
        Assert.Equal(2, oldSuffixStart);

        var ordinalMap = WorkspaceMaterialReloader.BuildTextureOrdinalMap(
            modelDir,
            oldModel,
            oldWithSuffix,
            newModel,
            newWithSuffix,
            oldSuffixStart,
            newAuthoredCount: 2,
            oldTotalTextures: 3);

        Assert.Equal(1, ordinalMap[0]); // a.bmp moved from 0 -> 1
        Assert.Equal(0, ordinalMap[1]); // b.bmp moved from 1 -> 0
        Assert.Equal(2, ordinalMap[2]); // suffix stayed at 2

        var oldLayout = D3D12MaterialBindingLayout.Capture(oldWithSuffix);
        var oldGuardA = oldLayout.CaptureTexture(0);
        var oldGuardSuffix = oldLayout.CaptureTexture(2);
        var objectId = Guid.NewGuid();
        var profile = new D3D12MaterialBindingProfile(
            "unit-remap",
            "UnitRemap",
            oldLayout.Fingerprint,
            [
                new D3D12MaterialBindingProfileRow(
                    0,
                    D3D12CharacterMaterialRole.Body,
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
                    textureGuards: [oldGuardA, oldGuardSuffix])
            ],
            oldLayout.Version);

        var refreshed = WorkspaceMaterialReloader.RefreshModernProfile(
            profile,
            newWithSuffix,
            objectId,
            "model",
            ViewStyleConstants.DefaultStyleId,
            ordinalMap,
            D3D12ViewStyleCatalog.Empty);

        var row = Assert.Single(refreshed.Materials);
        var slots = Assert.Single(row.PluginBindings).TextureSlots!;
        Assert.Equal(1, slots["albedo"]);
        Assert.Equal(2, slots["aux"]);
        Assert.Equal(1, row.TextureGuards[0].SourceSceneTextureOrdinal);
        Assert.NotEqual(oldGuardA.RgbaSha256, row.TextureGuards[0].RgbaSha256);
        Assert.Equal(2, row.TextureGuards[1].SourceSceneTextureOrdinal);
        Assert.Equal(oldGuardSuffix.RgbaSha256, row.TextureGuards[1].RgbaSha256);

        // Negative slot skips ordinal map lookup and is caught by D3D12MaterialBindingProfileResolver.Resolve.
        var negativeSlotProfile = new D3D12MaterialBindingProfile(
            "unit-neg-slot",
            "UnitNegSlot",
            oldLayout.Fingerprint,
            [
                new D3D12MaterialBindingProfileRow(
                    0,
                    D3D12CharacterMaterialRole.Body,
                    pluginBindings:
                    [
                        new StyleMaterialBindingData(
                            "mmd",
                            "custom",
                            TextureSlots: new Dictionary<string, int>(StringComparer.Ordinal) { ["unset"] = -1 })
                    ])
            ],
            oldLayout.Version);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            WorkspaceMaterialReloader.RefreshModernProfile(
                negativeSlotProfile,
                newWithSuffix,
                objectId,
                "model",
                ViewStyleConstants.DefaultStyleId,
                ordinalMap,
                D3D12ViewStyleCatalog.Empty));

        // Missing ordinal mapping rejects profile refresh cleanly.
        var emptyMap = new Dictionary<int, int>();
        Assert.Throws<InvalidOperationException>(() =>
            WorkspaceMaterialReloader.RefreshModernProfile(
                profile,
                newWithSuffix,
                objectId,
                "model",
                ViewStyleConstants.DefaultStyleId,
                emptyMap,
                D3D12ViewStyleCatalog.Empty));
    }

    [Theory]
    [InlineData("disposed")]
    [InlineData("session-switched")]
    [InlineData("metadata-changed")]
    [InlineData("object-removed")]
    [InlineData("source-replaced")]
    [InlineData("binding-changed")]
    [InlineData("style-changed")]
    [InlineData("model-added-on-reload-all")]
    public async Task ReloadMaterials_StaleGuardMatrix_RejectsCommitWithoutSideEffectsAndReleasesGate(string staleKind)
    {
        using var fixture = new TempDirFixture();
        string pmxPath = fixture.Path("actor.pmx");
        var model = CreateModel(diffuse: Vector4.One, textures: []);
        File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(model));

        using var session = CreateSession(pmxPath, model, out var objectId);
        using var otherSession = CreateSession(pmxPath, model, out _);
        var host = new RecordingMaterialReloadHost(session);
        var reloader = new WorkspaceMaterialReloader(host);

        host.BeforeMaterialReloadCommitHook = () =>
        {
            switch (staleKind)
            {
                case "disposed":
                    host.IsDisposed = true;
                    break;
                case "session-switched":
                    host.Session = otherSession;
                    break;
                case "metadata-changed":
                    host.ProjectMetadata = new StubMetadata();
                    break;
                case "object-removed":
                    // Replace session with an empty-object session or remove if >1 object.
                    var extraAsset = EditorProjectWorkspace.CreateModelAsset(model, pmxPath, _ => null, Token);
                    session.Edit(edit =>
                    {
                        var second = edit.Composition.Add("second", pmxPath, ModelRole.Character, extraAsset.Source, nameFollowsSource: true);
                        edit.Motions.Add(new(second.Id, model, new VmdMotion { ModelName = model.Name }));
                        edit.RemoveObject(objectId);
                    }, Token);
                    break;
                case "source-replaced":
                    var replacement = CreateFrameScene(model, _ => null);
                    session.Edit(edit => edit.Composition.ReloadMaterialSource(objectId, replacement), Token);
                    break;
                case "binding-changed":
                    var layout = D3D12MaterialBindingLayout.Capture(session.Objects[0].Source);
                    host.MutableMaterialBindings[objectId] = new D3D12MaterialBindingProfile("changed", "Changed", layout.Fingerprint, [], layout.Version);
                    break;
                case "style-changed":
                    session.SetModelRenderingStyle(objectId, new RenderingPresetReference("endfield"), Token);
                    break;
                case "model-added-on-reload-all":
                    var addedAsset = EditorProjectWorkspace.CreateModelAsset(model, pmxPath, _ => null, Token);
                    session.Edit(edit =>
                    {
                        var second = edit.Composition.Add("added", pmxPath, ModelRole.Character, addedAsset.Source, nameFollowsSource: true);
                        edit.Motions.Add(new(second.Id, model, new VmdMotion { ModelName = model.Name }));
                    }, Token);
                    break;
            }
            return Task.CompletedTask;
        };

        Task action = staleKind == "model-added-on-reload-all"
            ? reloader.ReloadAllMaterialsAsync(Token)
            : reloader.ReloadModelMaterialsAsync(objectId, Token);

        var err = await Assert.ThrowsAsync<InvalidOperationException>(() => action);
        Assert.Equal(EditorLocalization.Text("Mda.Text.Materials.ReloadStale"), err.Message);
        Assert.Equal(0, host.CommitCount);
        Assert.Equal(1, host.GateWaitCount);
        Assert.Equal(1, host.GateReleaseCount);
    }

    [Fact]
    public async Task ReloadModelMaterials_CapturesCommitBeforeMappingsInsideEditGate_NotPhaseOne()
    {
        using var fixture = new TempDirFixture();
        string pmxA = fixture.Path("a.pmx");
        string pmxB = fixture.Path("b.pmx");
        var modelA = CreateModel(diffuse: Vector4.One, textures: []);
        var modelB = CreateModel(diffuse: Vector4.One, textures: []);
        File.WriteAllBytes(pmxA, PmxWriter.ToBytes(modelA));
        File.WriteAllBytes(pmxB, PmxWriter.ToBytes(modelB));

        using var session = CreateTwoObjectSession(pmxA, modelA, pmxB, modelB, out var idA, out var idB);
        var host = new RecordingMaterialReloadHost(session);
        var reloader = new WorkspaceMaterialReloader(host);

        var layoutB = D3D12MaterialBindingLayout.Capture(session.Objects[1].Source);
        var concurrentProfileB = new D3D12MaterialBindingProfile("concurrent-b", "ConcurrentB", layoutB.Fingerprint, [], layoutB.Version);

        var trace = new List<string>();
        host.Trace = trace;
        host.BeforeMaterialReloadCommitHook = () =>
        {
            trace.Add("Hook");
            // Simulate concurrent reload on unrelated model B finishing before model A enters editGate.
            host.MutableMaterialBindings[idB] = concurrentProfileB;
            return Task.CompletedTask;
        };

        var result = await reloader.ReloadModelMaterialsAsync(idA, Token);

        Assert.Equal(1, result.ReloadedModelCount);
        Assert.Equal(0, result.ReloadedAccessoryCount);
        Assert.Equal("actorA", result.SingleModelName);
        Assert.Equal(1, host.CommitCount);
        Assert.Equal(1, host.GateWaitCount);
        Assert.Equal(1, host.GateReleaseCount);
        Assert.NotNull(host.LastCommitBeforeMappings);
        Assert.True(host.LastCommitBeforeMappings!.TryGetValue(idB, out var capturedB));
        Assert.Same(concurrentProfileB, capturedB);

        // Verify strict ordering: Phase1 SnapshotMappings -> Hook -> WaitEditGate -> Phase2 SnapshotMappings -> CompleteReloadCommit -> ReleaseEditGate.
        Assert.Equal(
            ["SnapshotMappings", "Hook", "WaitEditGate", "SnapshotMappings", "CompleteReloadCommit", "ReleaseEditGate"],
            trace);
    }

    private sealed class RecordingMaterialReloadHost(SceneProjectSession session) : IWorkspaceMaterialReloadHost
    {
        public bool IsDisposed { get; set; }
        public SceneProjectSession? Session { get; set; } = session;
        public IEditorRenderEngine RenderEngine => EditorModernRenderEngine.Instance;
        public IEditorProjectMetadata? ProjectMetadata { get; set; }
        public Dictionary<Guid, D3D12MaterialBindingProfile> MutableMaterialBindings { get; } = [];
        public IReadOnlyDictionary<Guid, D3D12MaterialBindingProfile> MaterialBindings => MutableMaterialBindings;
        public D3D12ViewStyleCatalog StyleCatalog => D3D12ViewStyleCatalog.Empty;
        public long PmxMaxBytes => 64 * 1024 * 1024;
        public PmaLoadOptions PackageLimits => new();
        public Func<Task>? BeforeMaterialReloadCommitHook { get; set; }
        public List<string>? Trace { get; set; }
        public int GateWaitCount { get; private set; }
        public int GateReleaseCount { get; private set; }
        public int CommitCount { get; private set; }
        public Dictionary<Guid, D3D12MaterialBindingProfile>? LastCommitBeforeMappings { get; private set; }

        public void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(IsDisposed, this);
        public HashSet<Guid> SnapshotPortableUnbackedAccessories() => [];

        public Task WaitEditGateAsync(CancellationToken token)
        {
            GateWaitCount++;
            Trace?.Add("WaitEditGate");
            return Task.CompletedTask;
        }

        public void ReleaseEditGate()
        {
            GateReleaseCount++;
            Trace?.Add("ReleaseEditGate");
        }

        public Dictionary<Guid, D3D12MaterialBindingProfile> SnapshotMappings()
        {
            Trace?.Add("SnapshotMappings");
            return new(MutableMaterialBindings);
        }

        public PmxModel ReadModel(string path, long maxBytes, CancellationToken token)
            => EditorProjectWorkspace.ReadModel(path, maxBytes, token);

        public void CompleteReloadCommit(
            SceneProjectSession committedSession,
            IReadOnlyList<PreparedModelMaterialReload> preparedModels,
            HashSet<Guid>? reloadedAccessoryIds,
            Dictionary<Guid, D3D12MaterialBindingProfile> commitBeforeMappings,
            IEditorProjectMetadata? beforeMetadata,
            IEditorProjectMetadata? candidateMetadata,
            Guid? singleObjectId)
        {
            CommitCount++;
            LastCommitBeforeMappings = commitBeforeMappings;
            Trace?.Add("CompleteReloadCommit");
        }
    }

    private sealed class StubMetadata : IEditorProjectMetadata;

    private sealed class TempDirFixture : IDisposable
    {
        private readonly string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mda-e3-matreload-" + Guid.NewGuid().ToString("N"));
        public TempDirFixture() => Directory.CreateDirectory(root);
        public string Path(string name) => System.IO.Path.Combine(root, name);
        public void Dispose()
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch { }
        }
    }

    private static SceneProjectSession CreateSession(string pmxPath, PmxModel model, out Guid objectId)
    {
        var asset = EditorProjectWorkspace.CreateModelAsset(model, pmxPath, _ => null, Token);
        var comp = new SceneCompositionEditor();
        var obj = comp.Add("actor", pmxPath, ModelRole.Character, asset.Source, nameFollowsSource: true);
        objectId = obj.Id;
        var motion = new SceneActorMotion(obj.Id, model, new VmdMotion { ModelName = model.Name });
        return new SceneProjectSession(comp, new SceneLightingEditor(), [motion], new NoPhysics(), new ProjectSettings());
    }

    private static SceneProjectSession CreateTwoObjectSession(
        string pmxA, PmxModel modelA, string pmxB, PmxModel modelB, out Guid idA, out Guid idB)
    {
        var assetA = EditorProjectWorkspace.CreateModelAsset(modelA, pmxA, _ => null, Token);
        var assetB = EditorProjectWorkspace.CreateModelAsset(modelB, pmxB, _ => null, Token);
        var comp = new SceneCompositionEditor();
        var objA = comp.Add("actorA", pmxA, ModelRole.Character, assetA.Source, nameFollowsSource: true);
        var objB = comp.Add("actorB", pmxB, ModelRole.Character, assetB.Source, nameFollowsSource: true);
        idA = objA.Id;
        idB = objB.Id;
        var mA = new SceneActorMotion(idA, modelA, new VmdMotion { ModelName = modelA.Name });
        var mB = new SceneActorMotion(idB, modelB, new VmdMotion { ModelName = modelB.Name });
        return new SceneProjectSession(comp, new SceneLightingEditor(), [mA, mB], new NoPhysics(), new ProjectSettings());
    }

    private static OriginalFrameScene CreateFrameScene(PmxModel model, Func<string, SceneTexture?> loadTexture)
        => EditorProjectWorkspace.CreateModelAsset(model, "model.pmx", loadTexture, Token).Source;

    private static OriginalFrameScene AppendSuffixTexture(OriginalFrameScene source, SceneTexture extra)
    {
        var snap = source.Surface.Snapshot;
        var nextSnap = new Yukiori.Core.SceneSnapshot(
            snap.Vertices,
            snap.Indices,
            snap.Materials,
            [.. snap.Textures, extra],
            snap.World,
            snap.Camera,
            snap.LightDirection,
            snap.AdditionalUvs,
            snap.RawRadialSeeds);
        return new OriginalFrameScene(
            new OriginalStyleScene(nextSnap, source.Surface.Materials, source.Surface.Profile),
            source.Outline,
            source.OutlineOptions,
            source.Options,
            source.Materials,
            source.Lighting,
            source.EditorOverlay);
    }

    private static SceneTexture SolidTexture(byte red)
        => new($"solid-{red}.png", 1, 1, [red, 10, 20, 255]);

    private static PmxModel CreateModel(Vector4 diffuse, IReadOnlyList<string> textures, int textureIndexSize = 1)
    {
        var template = EditorRecoveryPmaIntegrationTests.Model();
        return new PmxModel
        {
            Header = CloneHeader(template.Header, textureIndexSize: textureIndexSize),
            Name = "test-model",
            EnglishName = "",
            Comment = "",
            EnglishComment = "",
            Vertices = template.Vertices,
            Faces = [new PmxTriangle(0, 1, 2)],
            Textures = textures,
            Materials =
            [
                new PmxMaterial
                {
                    Name = "mat0",
                    EnglishName = "",
                    Diffuse = diffuse,
                    Specular = Vector3.Zero,
                    SpecularPower = 1f,
                    Ambient = Vector3.Zero,
                    DrawMode = 0,
                    EdgeColor = Vector4.One,
                    EdgeSize = 1f,
                    TextureIndex = textures.Count > 0 ? 0 : -1,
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

    private static PmxModel CreateTwoMaterialModel(IReadOnlyList<string> textures, int mat0Tex, int mat1Tex)
    {
        var template = EditorRecoveryPmaIntegrationTests.Model();
        return new PmxModel
        {
            Header = template.Header,
            Name = "two-mat",
            EnglishName = "",
            Comment = "",
            EnglishComment = "",
            Vertices = template.Vertices,
            Faces = [new PmxTriangle(0, 1, 2), new PmxTriangle(0, 1, 2)],
            Textures = textures,
            Materials =
            [
                new PmxMaterial
                {
                    Name = "mat0", EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1f,
                    Ambient = Vector3.Zero, DrawMode = 0, EdgeColor = Vector4.One, EdgeSize = 1f,
                    TextureIndex = mat0Tex, SphereTextureIndex = -1, SphereMode = PmxSphereMode.None,
                    ToonMode = PmxToonMode.Common, ToonTextureIndex = 0, Memo = "", FaceVertexCount = 3
                },
                new PmxMaterial
                {
                    Name = "mat1", EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1f,
                    Ambient = Vector3.Zero, DrawMode = 0, EdgeColor = Vector4.One, EdgeSize = 1f,
                    TextureIndex = mat1Tex, SphereTextureIndex = -1, SphereMode = PmxSphereMode.None,
                    ToonMode = PmxToonMode.Common, ToonTextureIndex = 0, Memo = "", FaceVertexCount = 3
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

    private static PmxHeader CloneHeader(PmxHeader h, int? additionalUvCount = null, int? textureIndexSize = null) => new()
    {
        Version = h.Version,
        HeaderDataSize = h.HeaderDataSize,
        TextEncoding = h.TextEncoding,
        AdditionalUvCount = additionalUvCount ?? h.AdditionalUvCount,
        VertexIndexSize = h.VertexIndexSize,
        TextureIndexSize = textureIndexSize ?? h.TextureIndexSize,
        MaterialIndexSize = h.MaterialIndexSize,
        BoneIndexSize = h.BoneIndexSize,
        MorphIndexSize = h.MorphIndexSize,
        RigidBodyIndexSize = h.RigidBodyIndexSize
    };

    private static PmxMaterial CloneMaterial(PmxMaterial m, int? faceVertexCount = null) => new()
    {
        Name = m.Name,
        EnglishName = m.EnglishName,
        Diffuse = m.Diffuse,
        Specular = m.Specular,
        SpecularPower = m.SpecularPower,
        Ambient = m.Ambient,
        DrawMode = m.DrawMode,
        EdgeColor = m.EdgeColor,
        EdgeSize = m.EdgeSize,
        TextureIndex = m.TextureIndex,
        SphereTextureIndex = m.SphereTextureIndex,
        SphereMode = m.SphereMode,
        ToonMode = m.ToonMode,
        ToonTextureIndex = m.ToonTextureIndex,
        Memo = m.Memo,
        FaceVertexCount = faceVertexCount ?? m.FaceVertexCount
    };

    private static PmxModel CloneModel(
        PmxModel src,
        PmxHeader? header = null,
        IReadOnlyList<PmxVertex>? vertices = null,
        IReadOnlyList<PmxTriangle>? faces = null,
        IReadOnlyList<PmxMaterial>? materials = null) => new()
        {
            Header = header ?? src.Header,
            Name = src.Name,
            EnglishName = src.EnglishName,
            Comment = src.Comment,
            EnglishComment = src.EnglishComment,
            Vertices = vertices ?? src.Vertices,
            Faces = faces ?? src.Faces,
            Textures = src.Textures,
            Materials = materials ?? src.Materials,
            Bones = src.Bones,
            Morphs = src.Morphs,
            DisplayFrames = src.DisplayFrames,
            RigidBodies = src.RigidBodies,
            Joints = src.Joints,
            SoftBodies = src.SoftBodies
        };

    private sealed class NoPhysics : IProjectPhysicsBackendProvider
    {
        public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject item)
            => throw new InvalidOperationException("The fixture has no physics bodies.");
        public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings)
            => throw new InvalidOperationException("The fixture has no physics bodies.");
    }
}
