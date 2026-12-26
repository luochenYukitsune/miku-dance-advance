// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Xunit;

namespace Mda.Integration.Tests;

public sealed partial class EditorProjectPersistenceRoutingTests
{
    private const string Note = "plugin.example.neutral.note";
    private const string Standard = "render-resources/plugins/example.neutral/blob.bin";
    private const string Alias = "legacy-private/example/copy.bin";
    private static readonly byte[] Payload = [0, 255, 5, 2];
    private static readonly byte[] SampleAudio = Convert.FromHexString(
        "524946462600000057415645666D74201000000001000100401F0000803E00000200100064617461020000003412");
    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    // Author the legacy wire contract independently of the current scene and package writers.
    private static string Legacy(Fixture files, bool classic, int version = 9, int backend = 0, bool required = false,
        bool mixed = false, bool collision = false, LegacyLayout? layout = null,
        IReadOnlyDictionary<string, byte[]>? editedModels = null)
    {
        string path = files.Path(classic ? "source.pmc" : "source.pma");
        byte[] model = PmxWriter.ToBytes(EditorRecoveryPmaIntegrationTests.Model());
        editedModels ??= new Dictionary<string, byte[]> { [layout is null ? EditedPath : layout.Directory + "model.pmx"] = model };
        var actors = editedModels.Keys.Select(path => new { Id = Guid.NewGuid(), Path = path }).ToArray();
        var actor = actors[0].Id;
        byte[] motion = VmdWriter.ToBytes(new VmdMotion { ModelName = "recovery", BoneKeyframes = [new() { BoneName = "root" }] });
        string sha256 = Digest(motion), assetPath = $"assets/motions/{sha256}.vmd";
        var scene = JsonSerializer.SerializeToNode(new
        {
            format = "mmd-modern-scene", version, currentFrame = 3.5,
            layout = new
            {
                format = "mmd-modern-static-scene", version = 1, selectedObjectId = actor,
                objects = actors.Select(item => new { id = item.Id, name = "actor", sourcePath = item.Path,
                    purpose = new { role = "Unspecified", environmentIndoor = (bool?)null },
                    position = new[] { 1, 2, 3 }, rotation = new[] { 0, 0, 0, 1 }, scale = 1 }),
                lights = Array.Empty<object>(), selectedLightId = (Guid?)null
            },
            motions = actors.Select(item => new { objectId = item.Id, assetPath, sha256, name = "clip.vmd",
                ikEnabled = true, morphsEnabled = false, physicsEnabled = true })
        })!;
        string audio = $"assets/media/{Digest(SampleAudio)}.media";
        if (version >= 7)
        {
            scene["settings"] = JsonSerializer.SerializeToNode(new { width = 1280, height = 720,
                physics = new { backend, gravityY = -72, groundEnabled = false } });
            scene["media"] = JsonSerializer.SerializeToNode(new[] { new { id = Guid.NewGuid(), kind = 0,
                assetPath = audio, sha256 = Digest(SampleAudio), name = "clip.wav", offsetTicks = -170, enabled = false } });
        }
        if (layout?.BundleHash is { } hash)
        {
            scene["layout"]!["version"] = 2;
            scene["layout"]!["portableModels"] = new JsonArray(hash);
        }
        var data = new Dictionary<string, byte[]>
        {
            ["project.mmdscene"] = JsonSerializer.SerializeToUtf8Bytes(scene),
            ["original/base.pmx"] = model, ["sources/original.pmx"] = model,
            [assetPath] = motion, [Standard] = Payload, [Alias] = Payload
        };
        foreach (var pair in editedModels) data.Add(pair.Key, pair.Value);
        if (version >= 7) data.Add(audio, SampleAudio);
        if (layout is not null)
            foreach (var pair in layout.Sidecars) data.Add(pair.Key, pair.Value);
        if (collision) data.Add("assets/models", Payload);
        var note = layout?.Note ?? new JsonObject { ["i"] = 9007199254740993L, ["paths"] = new JsonArray(Standard, Alias),
            ["lookup"] = new JsonObject { ["edited/model.pmx"] = true } };
        var extensions = new JsonObject { [Note] = note };
        if (mixed) extensions[PmaProjectStore.ModernPluginExtensionsName] = JsonSerializer.SerializeToNode(
            new { version = 1, extensionKeys = new[] { Note }, resourcePrefixes = new[] { "render-resources/plugins/example.neutral/" } });
        var manifest = new
        {
            format = classic ? "mmd-classic-pmc" : "mmd-modern-pma", version = 1, minimumReaderVersion = 1,
            producer = "test", projectId = Guid.NewGuid(), projectPath = "project.mmdscene", projectSchema = version,
            files = data.Select(p => new { path = p.Key, length = p.Value.Length, sha256 = Digest(p.Value) }),
            models = actors.Select(item => new { objectId = item.Id, originalSourcePath = "sources/original.pmx",
                originalModelPath = layout?.SharedOriginal == true ? item.Path : "original/base.pmx",
                editedModelPath = item.Path }),
            requiredExtensions = required ? new[] { Note } : Array.Empty<string>(),
            optionalExtensions = extensions
        };
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        void Add(string name, byte[] value)
        {
            using var output = zip.CreateEntry(name).Open();
            output.Write(value);
        }
        Add("manifest.json", JsonSerializer.SerializeToUtf8Bytes(manifest));
        foreach (var blob in data.Values.DistinctBy(Digest)) Add("blobs/" + Digest(blob), blob);
        return path;
    }

    private static void CheckUpgrade(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        byte[] Read(string name)
        {
            using var input = zip.GetEntry(name)!.Open();
            using var buffer = new MemoryStream();
            input.CopyTo(buffer);
            return buffer.ToArray();
        }
        var manifest = JsonNode.Parse(Read("manifest.json"))!;
        Assert.Equal(1, (int)manifest["version"]!);
        Assert.Equal(10, (int)manifest["projectSchema"]!);
        var map = manifest["files"]!.AsArray().ToDictionary(p => (string)p!["path"]!, p => (string)p!["sha256"]!);
        var note = manifest["optionalExtensions"]![Note]!;
        Assert.Equal(9007199254740993L, (long)note["i"]!);
        Assert.True((bool)note["lookup"]!["edited/model.pmx"]!);
        Assert.Equal(Digest(PmxWriter.ToBytes(EditorRecoveryPmaIntegrationTests.Model())), map["edited/model.pmx"]);
        Assert.Equal(new[] { Standard, Alias }, note["paths"]!.AsArray().Select(n => (string)n!));
        foreach (string alias in new[] { Standard, Alias })
            Assert.Equal(Payload, Read("blobs/" + map[alias]));
        Assert.Equal(10, (int)JsonNode.Parse(Read("blobs/" + map["project.mmdscene"]))!["version"]!);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void UpgradeCopyKeepsPublishedBaselineWhenAnotherWorkspaceSaves(bool classic, bool saveAgain)
    {
        using var files = new Fixture();
        EditorProjectWorkspace Create(string cache)
        {
            var workspace = classic ? files.Workspace() : new EditorProjectWorkspace();
            workspace.PackageCacheDirectory = files.Path(cache);
            return workspace;
        }

        string source = Legacy(files, classic);
        byte[] original = File.ReadAllBytes(source);
        string copy = files.Path("active" + Path.GetExtension(source));
        using var first = Create("first");
        first.Open(source, Token);
        first.Save(copy, Token);
        Assert.False(first.NeedsUpgradeCopy);
        Assert.False(first.IsDirty);
        if (saveAgain)
        {
            first.Edit(e => e.Settings = e.Settings with { Height = 800 });
            first.Save(copy, Token);
        }

        byte[] baseline = File.ReadAllBytes(copy);
        using var second = Create("second");
        second.Open(copy, Token);
        Assert.Equal(saveAgain ? 800 : 720, second.Session!.Settings.Height);
        second.Edit(e => e.Settings = e.Settings with { Height = 900 });
        second.Save(copy, Token);
        byte[] winner = File.ReadAllBytes(copy);

        first.Edit(e => e.Settings = e.Settings with { Height = 1080 });
        int notifications = 0;
        first.Changed += (_, _) => notifications++;
        var conflict = Assert.Throws<SaveConcurrencyException>(() => first.Save(copy, Token));
        Assert.Equal(SavePreflightOutcome.TargetModified, conflict.Outcome);
        Assert.Equal(Digest(baseline), conflict.PreflightResult.ExpectedToken!.ExpectedSha256, ignoreCase: true);
        Assert.Equal(Digest(winner), conflict.PreflightResult.ObservedToken!.ExpectedSha256, ignoreCase: true);
        Assert.Equal(copy, first.ProjectPath);
        Assert.True(first.IsDirty);
        Assert.Equal(1080, first.Session!.Settings.Height);
        Assert.Equal(0, notifications);
        Assert.Equal(original, File.ReadAllBytes(source));
        Assert.Equal(winner, File.ReadAllBytes(copy));
        using var reopened = Create("reopened");
        reopened.Open(copy, Token);
        Assert.Equal(900, reopened.Session!.Settings.Height);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UpgradeRetainsExactAliasesEvenAcrossDetachedCapture(bool classic)
    {
        using var files = new Fixture();
        using var workspace = classic ? files.Workspace() : new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        var source = Legacy(files, classic);
        var copy = files.Path("copy" + Path.GetExtension(source));
        workspace.Open(source, Token);
        using var snapshot = workspace.CaptureRecoverySnapshot(Token);
        workspace.New();
        snapshot.Save(copy, Token);
        CheckUpgrade(copy);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpgradeRejectsDanglingOrReplacedResourceBeforePublication(bool classic)
    {
        using var files = new Fixture();
        using var workspace = classic ? files.Workspace() : new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        var source = Legacy(files, classic);
        var copy = files.Path("copy" + Path.GetExtension(source));
        workspace.Open(source, Token);
        var store = workspace.PluginStorageBackend;
        Assert.True(await store.RemoveAdditionalResourceAsync(Standard, Token));
        Assert.Contains(Standard, Assert.Throws<InvalidDataException>(() => workspace.Save(copy, Token)).Message);
        Assert.False(File.Exists(copy));
        await store.WriteAdditionalResourceAsync(Standard, new byte[] { 0, 255, 5, 3 }, Token);
        Assert.Contains(Standard, Assert.Throws<InvalidDataException>(() => workspace.Save(copy, Token)).Message);
        Assert.False(File.Exists(copy));
        Assert.True(await store.RemoveOptionalExtensionAsync(Note, Token));
        workspace.Save(copy, Token);
        workspace.Open(copy, Token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ReadOptionalExtensionJsonAsync(Note, Token));
        Assert.Null(await workspace.PluginStorageBackend.ReadOptionalExtensionJsonAsync(Note, Token));
    }

    [Theory]
    [InlineData(false, 2, 0)]
    [InlineData(true, 2, 0)]
    [InlineData(false, 9, 0)]
    [InlineData(true, 9, 0)]
    [InlineData(false, 9, 3)]
    [InlineData(true, 9, 3)]
    public void UpgradeOpensUnsavedAndSurvivesMoveAndSecondSave(bool classic, int version, int backend)
    {
        using var files = new Fixture();
        using var workspace = classic ? files.Workspace() : new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        var source = Legacy(files, classic, version, backend);
        var bytes = File.ReadAllBytes(source);
        var copy = files.Path("copy" + Path.GetExtension(source));
        workspace.Open(source, Token);
        Assert.Equal(source, workspace.UpgradeSourcePath);
        Assert.True(workspace.NeedsUpgradeCopy);
        Assert.Null(workspace.ProjectPath);
        Assert.True(workspace.IsDirty);
        Assert.ThrowsAny<IOException>(() => workspace.Save(source, Token));
        Assert.ThrowsAny<IOException>(() => workspace.SaveSnapshot(source, Token));
        Assert.Equal(bytes, File.ReadAllBytes(source));
        workspace.Save(copy, Token);
        Assert.Equal(copy, workspace.ProjectPath);
        Assert.False(workspace.NeedsUpgradeCopy);
        Assert.False(workspace.IsDirty);
        workspace.Edit(e => e.Settings = e.Settings with { Height = 900 });
        workspace.Save(copy, Token);
        Assert.False(workspace.IsDirty);
        Assert.ThrowsAny<IOException>(() => workspace.Save(source, Token));
        Assert.Equal(bytes, File.ReadAllBytes(source));
        CheckUpgrade(copy);
        File.Move(source, files.Path("away"));
        workspace.New();
        workspace.Open(copy, Token);
        Assert.Equal(copy, workspace.ProjectPath);
        Assert.False(workspace.IsDirty);
        Assert.Equal(900, workspace.Session!.Settings.Height);
        var physics = workspace.Session.Settings.Physics;
        Assert.Equal((ProjectPhysicsBackend)backend, physics.Backend);
        Assert.Equal(backend == 0 ? ProjectPhysicsBackend.Bullet : ProjectPhysicsBackend.BepuMmd, physics.EffectiveBackend);
        workspace.Session.Edit(e => e.Settings = e.Settings with { Width = 1920 }, Token);
        workspace.MarkChanged();
        workspace.Save(copy, Token);
        CheckUpgrade(copy);
        workspace.Open(copy, Token);
        Assert.Equal(1920, workspace.Session!.Settings.Width);
        Assert.Equal(physics, workspace.Session.Settings.Physics);
        if (version >= 7)
        {
            var media = Assert.Single(workspace.Session.Media);
            Assert.Equal(SampleAudio, media.Asset.CopyBytes());
            Assert.Equal(-170, media.OffsetTicks);
            Assert.False(media.Enabled);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UpgradeNeverOverwritesAnotherWriter(bool classic)
    {
        using var files = new Fixture();
        using var workspace = classic ? files.Workspace() : new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        var source = Legacy(files, classic);
        var copy = files.Path("copy" + Path.GetExtension(source));
        workspace.Open(source, Token);
        using var snapshot = workspace.CaptureRecoverySnapshot(Token);
        File.Copy(source, copy);
        Assert.ThrowsAny<IOException>(() => workspace.SaveCaptured(copy, snapshot, Token));
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(copy));
        Assert.True(workspace.IsDirty);
        Assert.Null(workspace.ProjectPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UpgradeRejectsRequiredUnknownDataBeforeReplacingTheDocument(bool classic)
    {
        using var files = new Fixture();
        using var workspace = classic ? files.Workspace() : new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        files.AddModel(workspace);
        var before = workspace.DocumentId;
        var source = Legacy(files, classic, required: true);
        var bytes = File.ReadAllBytes(source);
        Assert.Contains(Note, Assert.Throws<NotSupportedException>(() => workspace.Open(source, Token)).Message);
        Assert.Equal(before, workspace.DocumentId);
        Assert.True(workspace.IsDirty);
        Assert.Equal(bytes, File.ReadAllBytes(source));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UpgradeRejectsLateFirstSaveAndPreservesFurtherEdits(bool classic)
    {
        using var files = new Fixture();
        using var workspace = classic ? files.Workspace() : new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        var source = Legacy(files, classic);
        var copy = files.Path("first" + Path.GetExtension(source));
        var other = files.Path("late" + Path.GetExtension(source));
        workspace.Open(source, Token);
        using var first = workspace.CaptureRecoverySnapshot(Token);
        using var late = workspace.CaptureRecoverySnapshot(Token);
        workspace.Edit(e => e.Settings = e.Settings with { Width = 1600 });
        workspace.SaveCaptured(copy, first, Token);
        var bytes = File.ReadAllBytes(copy);
        Assert.True(workspace.IsDirty);
        Assert.Throws<InvalidOperationException>(() => workspace.SaveCaptured(other, late, Token));
        Assert.False(File.Exists(other));
        Assert.Equal(copy, workspace.ProjectPath);
        Assert.Equal(bytes, File.ReadAllBytes(copy));
        Assert.ThrowsAny<IOException>(() => late.Save(copy, Token));
        Assert.Equal(bytes, File.ReadAllBytes(copy));
        workspace.Save(copy, Token);
        workspace.Open(copy, Token);
        Assert.Equal(1600, workspace.Session!.Settings.Width);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UpgradeRejectsAnAliasThatShadowsTheNewModelDirectory(bool classic)
    {
        using var files = new Fixture();
        using var workspace = classic ? files.Workspace() : new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        var source = Legacy(files, classic, collision: true);
        var copy = files.Path("copy" + Path.GetExtension(source));
        var bytes = File.ReadAllBytes(source);
        workspace.Open(source, Token);
        Assert.Contains("assets/models", Assert.Throws<InvalidDataException>(() => workspace.Save(copy, Token)).Message);
        Assert.False(File.Exists(copy));
        Assert.Equal(bytes, File.ReadAllBytes(source));
        Assert.True(workspace.NeedsUpgradeCopy);
        Assert.True(workspace.IsDirty);
    }

    [Fact]
    public void UpgradeMixedClassicRejectsModernIndexWithoutSilentlyDroppingIt()
    {
        using var files = new Fixture();
        string source = Legacy(files, true, mixed: true);
        byte[] bytes = File.ReadAllBytes(source);
        using var workspace = files.Workspace();
        Assert.Throws<InvalidDataException>(() => workspace.Open(source, Token));
        using var raw = PmcProjectStore.Load(source, files.Path("raw"), EditorProjectWorkspace.LoadModelAsset,
            EditorProjectWorkspace.CreatePhysicsProvider(), cancellationToken: Token);
        string copy = files.Path("copy.pmc");
        Assert.Contains(PmaProjectStore.ModernPluginExtensionsName, Assert.Throws<InvalidDataException>(() =>
            PmcProjectStore.Save(copy, raw.Session, cancellationToken: Token)).Message);
        Assert.False(File.Exists(copy));
        Assert.Equal(bytes, File.ReadAllBytes(source));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpgradeRecoveryStillRequiresANewFile(bool classic)
        => await dispatcher.Dispatch(() =>
        {
            using var files = new Fixture();
            using var workspace = classic ? files.Workspace() : new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
            var source = Legacy(files, classic);
            var checkpointPath = files.Path("recovered" + Path.GetExtension(source));
            workspace.Open(source, Token);
            var actor = Assert.Single(workspace.Motions);
            var animation = new EditorAnimationViewModel { CurrentFrame = 3 };
            animation.SetActor(actor.ObjectId, actor.Model, actor.Motion);
            var state = workspace.ProjectRecoveryState(EditorRecoverySessionState.Capture(
                animation, new EditorSceneInspectorViewModel { CurrentFrame = 3 }, workspace.Motions) with { ProjectFrame = 3.5 });
            using var json = JsonDocument.Parse(state.ToJsonBytes());
            using (var snapshot = workspace.CaptureRecoverySnapshot(Token)) snapshot.Save(checkpointPath, Token);
            byte[] bytes = File.ReadAllBytes(checkpointPath);
            var checkpoint = new EditorRecoveryCheckpoint(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow,
                checkpointPath, bytes.Length, Digest(bytes), source, "recovered", 1, json.RootElement, 1, workspace.ProjectFormat);
            workspace.New();
            Assert.True(workspace.OpenRecovery(checkpoint, Token).PendingUpgrade);
            Assert.True(workspace.NeedsUpgradeCopy);
            Assert.ThrowsAny<IOException>(() => workspace.Save(source, Token));
            Assert.ThrowsAny<IOException>(() => workspace.Save(checkpointPath, Token));
            File.Move(source, files.Path("original-moved"));
            var copy = files.Path("copy" + Path.GetExtension(source));
            workspace.Save(copy, Token);
            CheckUpgrade(copy);
            Assert.Equal(bytes, File.ReadAllBytes(checkpointPath));
            return Task.FromResult(true);
        }, Token);

    // Interleave a second writer or a close during the real store's reference validation.
    // The test engine changes only the validation predicate. No fault hooks in product code.
    private sealed class InterleavingEngine(bool classic, string writer) : IEditorRenderEngine, IEditorProjectPersistence
    {
        public string Id => "test.save";
        public IEditorProjectPersistence Persistence => this;
        public IEditorRenderEngine Engine => this;
        public EditorProjectFormat Format => classic ? EditorProjectFormat.Classic : EditorProjectFormat.Modern;
        public IEditorRenderBinding EmptyBinding => throw new NotSupportedException();
        public IEditorRenderBinding Bind(EditorProjectWorkspace workspace) => throw new NotSupportedException();
        public EditorRecoverySessionState ProjectRecoveryState(EditorRecoverySessionState state) => state;
        public void ValidateRenderContent(EditorProjectWorkspace workspace) => throw new NotSupportedException();
        public void Save(string path, EditorProjectWorkspace workspace, PmaSaveOptions options, CancellationToken token)
            => throw new NotSupportedException();
        public EditorProjectLoadedCandidate Load(string path, string cache, Func<string, CancellationToken, SceneAnimationModelAsset> loader,
            IProjectPhysicsBackendProvider provider, PmaLoadOptions options, CancellationToken token)
            => new(classic ? PmcProjectStore.Load(path, cache, loader, provider, options, token)
                : PmaProjectStore.Load(path, cache, loader, provider, options, token), []);
        public Action? AtValidation { get; set; }
        public int Validations { get; private set; }

        public PmaSaveSnapshot CaptureSnapshot(EditorProjectWorkspace workspace, PmaSaveOptions options, CancellationToken token)
        {
            bool Check(string key)
            {
                Assert.Equal(Note, key);
                Validations++;
                AtValidation?.Invoke();
                return true;
            }

            var selection = PmaContentSelection.CreateWhitelist([], ["render-resources/plugins/"],
                additionalAllowedExtensionPredicate: Check, retainNativeLighting: true,
                retainModelPurposes: true, retainRenderingStyles: true);
            options = options with { CacheDirectory = writer,
                ValidationOptions = options.ValidationOptions with { ContentSelection = selection } };
            return classic ? PmcProjectStore.CaptureSnapshot(workspace.Session!, options, token)
                : PmaProjectStore.CaptureSnapshot(workspace.Session!, options, token);
        }
    }

    [Theory]
    [InlineData(false, "taken")]
    [InlineData(true, "taken")]
    [InlineData(false, "cancel")]
    [InlineData(true, "cancel")]
    [InlineData(false, "close")]
    [InlineData(true, "close")]
    [InlineData(false, "changed")]
    [InlineData(true, "changed")]
    [InlineData(false, "cleanup")]
    [InlineData(true, "cleanup")]
    public void UpgradeDoesNotAdoptAnUnpublishedCopy(bool classic, string fault)
    {
        using var files = new Fixture();
        var writer = files.Path("writer");
        var engine = new InterleavingEngine(classic, writer);
        using var workspace = new EditorProjectWorkspace(engine) { PackageCacheDirectory = files.Path("cache") };
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var source = Legacy(files, classic);
        var bytes = File.ReadAllBytes(source);
        var copy = files.Path("copy" + Path.GetExtension(source));
        workspace.Open(source, Token);
        var before = workspace.DocumentId;
        FileStream? held = null;
        engine.AtValidation = () =>
        {
            switch (fault)
            {
                case "taken": File.Copy(source, copy); break;
                case "cancel": stop.Cancel(); break;
                case "close": workspace.New(); break;
                case "changed": File.WriteAllBytes(source, Payload); break;
                case "cleanup": held = File.OpenRead(Assert.Single(Directory.GetFiles(writer, "project.mmdscene", SearchOption.AllDirectories))); break;
            }
        };
        Exception? error;
        try { error = Record.Exception(() => workspace.Save(copy, stop.Token)); }
        finally { held?.Dispose(); }
        Assert.Equal(1, engine.Validations);
        if (fault == "close") Assert.IsType<InvalidOperationException>(error);
        else if (fault == "cancel") Assert.IsAssignableFrom<OperationCanceledException>(error);
        else if (fault == "cleanup") Assert.IsType<PmaSaveCommittedException>(Assert.IsType<IOException>(error).InnerException);
        else Assert.IsAssignableFrom<IOException>(error);
        Assert.Null(workspace.ProjectPath);
        Assert.Equal(fault != "close", workspace.IsDirty);
        Assert.Equal(fault != "close", workspace.NeedsUpgradeCopy);
        Assert.Equal(fault != "close", workspace.DocumentId == before);
        Assert.Equal(fault == "changed" ? Payload : bytes, File.ReadAllBytes(source));
        if (fault == "taken") Assert.Equal(bytes, File.ReadAllBytes(copy));
        else Assert.False(File.Exists(copy));
        Assert.Empty(Directory.GetFiles(files.DirectoryPath, ".*" + Path.GetExtension(source)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UpgradeCommittedCleanupErrorNeverRetriesOverLaterWriter(bool classic)
    {
        using var files = new Fixture();
        var writer = files.Path("writer");
        var engine = new InterleavingEngine(classic, writer);
        using var workspace = new EditorProjectWorkspace(engine) { PackageCacheDirectory = files.Path("cache") };
        var source = Legacy(files, classic);
        var copy = files.Path("copy" + Path.GetExtension(source));
        workspace.Open(source, Token);
        workspace.Save(copy, Token);
        workspace.MarkChanged();
        FileStream? held = null;
        engine.AtValidation = () => held = File.OpenRead(Assert.Single(Directory.GetFiles(writer, "project.mmdscene", SearchOption.AllDirectories)));
        int notifications = 0;
        workspace.Changed += (_, _) =>
        {
            notifications++;
            CheckUpgrade(copy);
            File.Copy(source, copy, overwrite: true);
        };
        try
        {
            var error = Assert.Throws<PmaSaveCommittedException>(() => workspace.Save(copy, Token));
            Assert.Equal(copy, error.DestinationPath);
        }
        finally { held?.Dispose(); }
        Assert.Equal(1, notifications);
        Assert.Equal(2, engine.Validations);
        Assert.Equal(copy, workspace.ProjectPath);
        Assert.False(workspace.IsDirty);
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(copy));
    }
}
