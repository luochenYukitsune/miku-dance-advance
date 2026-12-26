// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mda.App;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Plugins;
using Xunit;

namespace Mda.Integration.Tests;

public sealed partial class EditorProjectPersistenceRoutingTests
{
    private const string EditedPath = "edited/model.pmx";

    private static JsonNode ReadPackageManifest(ZipArchive zip)
    {
        using var input = zip.GetEntry("manifest.json")!.Open();
        return JsonNode.Parse(input)!;
    }

    private static JsonNode CheckPackageFiles(string path, Dictionary<string, byte[]> expected, params string[] absent)
    {
        using var zip = ZipFile.OpenRead(path);
        var manifest = ReadPackageManifest(zip);
        var files = manifest["files"]!.AsArray().ToDictionary(row => (string)row!["path"]!);
        foreach (var (name, bytes) in expected)
        {
            var file = files[name]!;
            Assert.Equal(bytes.LongLength, (long)file["length"]!);
            Assert.Equal(Digest(bytes), (string)file["sha256"]!);
            using var blob = zip.GetEntry("blobs/" + Digest(bytes))!.Open();
            using var copy = new MemoryStream();
            blob.CopyTo(copy);
            Assert.Equal(bytes, copy.ToArray());
        }
        foreach (string name in absent) Assert.False(files.ContainsKey(name), name);
        return manifest["optionalExtensions"]![Note]!;
    }

    [Theory]
    [InlineData(false, 9, true)]
    [InlineData(true, 9, true)]
    [InlineData(false, 10, false)]
    [InlineData(true, 10, false)]
    public async Task UpgradeUsesFinalPluginReferencesAcrossSaves(bool classic, int version, bool key)
    {
        using var files = new Fixture();
        using var workspace = classic ? files.Workspace() : new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        string source = Legacy(files, classic, version, backend: 3);
        byte[] original = File.ReadAllBytes(source);
        string copy = files.Path("copy" + Path.GetExtension(source));
        workspace.Open(source, Token);
        using var storage = new ScopedPluginProjectStorage(workspace.PluginStorageBackend, "example.neutral");
        var note = JsonNode.Parse((await storage.ReadExtensionJsonAsync("note", Token))!)!;
        if (!key)
        {
            note["lookup"] = new JsonArray(EditedPath);
            note["counter"] = 1;
        }
        await storage.WriteExtensionJsonAsync("note", note.ToJsonString(new() { WriteIndented = true }), false, Token);
        void Check()
        {
            var saved = CheckPackageFiles(copy, new()
            {
                [EditedPath] = PmxWriter.ToBytes(EditorRecoveryPmaIntegrationTests.Model()),
                [Standard] = Payload, [Alias] = Payload
            });
            Assert.True(JsonNode.DeepEquals(note, saved));
            Assert.Equal(original, File.ReadAllBytes(source));
        }
        workspace.Save(copy, Token);
        Check();
        workspace.Edit(e => e.Settings = e.Settings with { Height = 777 });
        workspace.Save(copy, Token);
        Check();
        workspace.New();
        workspace.Open(copy, Token);
        Assert.Equal(777, workspace.Session!.Settings.Height);
        // This scope was built directly on the old document backend, outside the plugin host.
        await Assert.ThrowsAsync<InvalidOperationException>(() => storage.ReadExtensionJsonAsync("note", Token));
        using var reopened = new ScopedPluginProjectStorage(workspace.PluginStorageBackend, "example.neutral");
        Assert.True(JsonNode.DeepEquals(note, JsonNode.Parse((await reopened.ReadExtensionJsonAsync("note", Token))!)));
        Check();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UpgradeRejectsRewrittenDanglingReferencesUntilReleased(bool classic)
    {
        using var files = new Fixture();
        using var workspace = classic ? files.Workspace() : new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        string source = Legacy(files, classic);
        string copy = files.Path("copy" + Path.GetExtension(source));
        byte[] original = File.ReadAllBytes(source);
        workspace.Open(source, Token);
        using var storage = new ScopedPluginProjectStorage(workspace.PluginStorageBackend, "example.neutral");
        var note = JsonNode.Parse((await storage.ReadExtensionJsonAsync("note", Token))!)!;
        note["counter"] = 1;
        await storage.WriteExtensionJsonAsync("note", note.ToJsonString(), false, Token);
        Assert.True(await storage.RemoveResourceAsync("blob.bin", Token));
        void Reject()
        {
            Assert.Contains(Standard, Assert.Throws<InvalidDataException>(() => workspace.Save(copy, Token)).Message);
            Assert.True(workspace.NeedsUpgradeCopy);
            Assert.True(workspace.IsDirty);
            Assert.False(File.Exists(copy));
            Assert.Equal(original, File.ReadAllBytes(source));
        }
        Reject();
        await workspace.PluginStorageBackend.WriteAdditionalResourceAsync(Standard, new byte[] { 9 }, Token);
        Reject();
        Assert.True(await storage.RemoveResourceAsync("blob.bin", Token));
        note["paths"] = new JsonArray(Alias);
        note.AsObject().Remove("lookup");
        await storage.WriteExtensionJsonAsync("note", note.ToJsonString(), false, Token);
        workspace.Save(copy, Token);
        workspace.Open(copy, Token);
        Assert.True(JsonNode.DeepEquals(note, CheckPackageFiles(copy, new() { [Alias] = Payload }, EditedPath, Standard)));
        Assert.Equal(original, File.ReadAllBytes(source));
    }

    [Theory]
    [InlineData(false, false, false, null)]
    [InlineData(true, false, false, null)]
    [InlineData(false, true, true, null)]
    [InlineData(true, true, true, null)]
    [InlineData(false, true, false, "edited/maps/color.bmp")]
    [InlineData(true, true, false, "edited/maps/color.bmp")]
    [InlineData(false, true, false, EditedPath)]
    [InlineData(true, true, false, "edited/other.pmx")]
    public async Task UpgradeReloadsLooseTextureWithoutLosingIndependentFiles(
        bool classic, bool shared, bool sharedOriginal, string? pinned)
    {
        using var files = new Fixture();
        using var workspace = classic ? files.Workspace() : new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        const string texture = "edited/maps/color.bmp";
        byte[] initial = EditorMaterialReloadTests.Bmp24(1, 2, 30);
        byte[] replacement = EditorMaterialReloadTests.Bmp24(1, 2, 210);
        var siblings = new Dictionary<string, byte[]>
        {
            ["edited/maps/other.bmp"] = EditorMaterialReloadTests.Bmp24(1, 2, 77),
            ["edited/manifest.json"] = """{"independent":true}"""u8.ToArray()
        };
        var sidecars = new Dictionary<string, byte[]>(siblings) { [texture] = initial };
        var models = new Dictionary<string, byte[]>();
        foreach (string path in shared ? new[] { EditedPath, "edited/other.pmx" } : new[] { EditedPath })
            models.Add(path, PmxWriter.ToBytes(EditorMaterialReloadTests.ModelWithDiffuseAndToon(
                System.Numerics.Vector4.One, models.Count + 1, "maps/color.bmp")));
        var note = new JsonObject { ["keep"] = pinned };
        string source = Legacy(files, classic, backend: 3, layout: new("edited/", sidecars, note, SharedOriginal: sharedOriginal),
            editedModels: models);
        byte[] original = File.ReadAllBytes(source);
        string copy = files.Path("copy" + Path.GetExtension(source));
        workspace.Open(source, Token);
        if (pinned is not null)
        {
            string untouched = files.Path("pinned" + Path.GetExtension(source));
            workspace.Save(untouched, Token);
            var retained = new Dictionary<string, byte[]>(sidecars);
            if (pinned != texture) retained.Add(pinned, models[pinned]);
            Assert.True(JsonNode.DeepEquals(note, CheckPackageFiles(untouched, retained)));
            workspace.New();
            workspace.Open(source, Token);
        }

        void CheckPixels(byte red)
        {
            Assert.Equal(models.Count, workspace.Session!.Objects.Count);
            Assert.All(workspace.Session.Objects, item => Assert.Equal(red, EditorMaterialReloadTests.DiffuseRed(item.Source, 0)));
        }
        CheckPixels(30);
        string directory = Path.GetDirectoryName(workspace.Session!.Objects[0].SourcePath)!;
        File.WriteAllBytes(Path.Combine(directory, "maps", "color.bmp"), replacement);
        Assert.Equal(models.Count, (await workspace.ReloadAllMaterialsAsync(Token)).ReloadedModelCount);
        CheckPixels(210);
        if (pinned is not null)
        {
            Assert.Contains("SHA256", Assert.Throws<InvalidDataException>(() => workspace.Save(copy, Token)).Message);
            Assert.False(File.Exists(copy));
            Assert.True(workspace.NeedsUpgradeCopy);
            using var storage = new ScopedPluginProjectStorage(workspace.PluginStorageBackend, "example.neutral");
            await storage.WriteExtensionJsonAsync("note", "{}", false, Token);
        }
        string[] released = [texture, .. models.Keys];
        workspace.Save(copy, Token);
        CheckPackageFiles(copy, siblings, released);
        workspace.Edit(edit => edit.Settings = edit.Settings with { Height = 780 });
        workspace.Save(copy, Token);
        CheckPackageFiles(copy, siblings, released);
        workspace.New();
        workspace.Open(copy, Token);
        Assert.Equal(780, workspace.Session!.Settings.Height);
        CheckPixels(210);
        foreach (var item in workspace.Session.Objects)
        {
            using var stream = File.OpenRead(item.SourcePath);
            var model = PmxReader.Read(stream);
            string diffuse = model.Textures[model.Materials[0].TextureIndex];
            Assert.Equal(replacement, File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(item.SourcePath)!, diffuse)));
        }
        Assert.Equal(original, File.ReadAllBytes(source));
    }

    [Theory]
    [InlineData("toon01.bmp")]
    [InlineData("TOON01.BMP")]
    public async Task UpgradeReloadsLooseTextureWhenRawSourceSharesThePmdPath(string name)
    {
        using var files = new Fixture();
        using var workspace = new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        string source = files.Path("source.pma"), copy = files.Path("copy.pma");
        byte[] initial = EditorMaterialReloadTests.Bmp24(1, 2, 30);
        byte[] replacement = EditorMaterialReloadTests.Bmp24(1, 2, 210);
        bool local = WriteCanonicalPmdPackage(files, source, name, initial);
        workspace.Open(source, Token);
        var actor = Assert.Single(workspace.Session!.Objects);
        byte[] raw = File.ReadAllBytes(actor.SourcePath);
        if (local)
        {
            var initialToon = Assert.Single(actor.Source.Surface.Snapshot.Materials).ToonRamp?.Texture;
            Assert.NotNull(initialToon);
            Assert.Equal((byte)30, initialToon.Rgba[0]);
            File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(actor.SourcePath)!, name), replacement);
            Assert.Equal(1, (await workspace.ReloadAllMaterialsAsync(Token)).ReloadedModelCount);
        }
        workspace.Save(copy, Token);
        workspace.New();
        workspace.Open(copy, Token);
        var reopened = Assert.Single(workspace.Session.Objects);
        if (local)
        {
            var updatedToon = Assert.Single(reopened.Source.Surface.Snapshot.Materials).ToonRamp?.Texture;
            Assert.NotNull(updatedToon);
            Assert.Equal((byte)210, updatedToon.Rgba[0]);
            var model = Assert.Single(workspace.Motions).Model;
            string toon = model.Textures[Assert.Single(model.Materials).ToonTextureIndex];
            Assert.Equal(replacement, File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(reopened.SourcePath)!, toon)));
        }
        using var zip = ZipFile.OpenRead(copy);
        var manifest = ReadPackageManifest(zip);
        var version = Assert.Single(manifest["models"]!.AsArray())!;
        var hashes = manifest["files"]!.AsArray().ToDictionary(f => (string)f!["path"]!, f => (string)f!["sha256"]!);
        Assert.Equal(Digest(raw), hashes[(string)version["originalSourcePath"]!]);
        if (local) Assert.NotEqual("actor/model.pmd", (string)version["originalModelPath"]!);
        else Assert.Equal(Digest(initial), hashes["actor/" + name]);
    }

    private static byte[] PortableManifest(Dictionary<string, byte[]> members) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1, model = "model.pmx",
            files = members.Select(p => new { name = p.Key, length = p.Value.Length, sha256 = Digest(p.Value) })
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UpgradeRetainsOriginalTextureFromAnOtherwiseReleasedPortableBundle(bool classic)
        => CheckPortableOriginal(classic, hash => hash + "/diffuse.bmp");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UpgradeResolvesOriginalTextureInsidePortableBundle(bool classic)
        => CheckPortableOriginal(classic, hash => "./" + hash + "//./diffuse.bmp");

    private static void CheckPortableOriginal(bool classic, Func<string, string> reference)
    {
        using var files = new Fixture();
        using var workspace = classic ? files.Workspace() : new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        const string original = "assets/models/base.pmx";
        byte[] edited = PmxWriter.ToBytes(EditorMaterialReloadTests.ModelWithDiffuseAndToon(System.Numerics.Vector4.One, 1));
        byte[] pixels = EditorMaterialReloadTests.Bmp24(1, 2, 79);
        byte[] manifest = PortableManifest(new() { ["model.pmx"] = edited, ["diffuse.bmp"] = pixels, ["extra.bin"] = Payload });
        string hash = Digest(manifest), directory = $"assets/models/{hash}/";
        byte[] backup = PmxWriter.ToBytes(EditorMaterialReloadTests.ModelWithDiffuseAndToon(
            System.Numerics.Vector4.One, 2, reference(hash)));
        var sidecars = new Dictionary<string, byte[]>
        {
            [original] = backup, [directory + "diffuse.bmp"] = pixels,
            [directory + "manifest.json"] = manifest, [directory + "extra.bin"] = Payload
        };
        string source = Legacy(files, classic, layout: new(directory, sidecars, new(), hash),
            editedModels: new Dictionary<string, byte[]> { [directory + "model.pmx"] = edited });
        EditModelVersion(source, version => version["originalModelPath"] = original);
        string copy = files.Path("copy" + Path.GetExtension(source));
        workspace.Open(source, Token);
        workspace.Save(copy, Token);
        workspace.New();
        workspace.Open(copy, Token);
        Assert.Equal((byte)79, EditorMaterialReloadTests.DiffuseRed(Assert.Single(workspace.Session!.Objects).Source, 0));
        using var zip = ZipFile.OpenRead(copy);
        Assert.Equal("assets/models/" + reference(hash), OriginalTexture(zip, ReadPackageManifest(zip), original));
        CheckPackageFiles(copy, new() { [original] = backup, [directory + "diffuse.bmp"] = pixels },
            directory + "model.pmx", directory + "manifest.json", directory + "extra.bin");
    }

    private static string OriginalTexture(ZipArchive zip, JsonNode manifest, string original)
    {
        var file = Assert.Single(manifest["files"]!.AsArray(), row => (string)row!["path"]! == original)!;
        using var blob = zip.GetEntry("blobs/" + (string)file["sha256"]!)!.Open();
        string parent = original[..(original.LastIndexOf('/') + 1)];
        if (original.EndsWith(".pmd", StringComparison.Ordinal))
        {
            using var bytes = new MemoryStream();
            blob.CopyTo(bytes);
            bytes.Position = 0;
            var pmd = PmdReader.Read(bytes);
            return parent + pmd.ToonTextures[Assert.Single(pmd.Materials).ToonIndex];
        }
        var model = PmxReader.Read(blob);
        return parent + model.Textures[model.Materials[0].TextureIndex];
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    public void UpgradeRetainsOriginalTextureAcrossReopens(bool classic, bool sharedRaw, bool pmd)
    {
        using var files = new Fixture();
        using var workspace = classic ? files.Workspace() : new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        string name = pmd ? "toon01.bmp" : "maps/color.bmp";
        string original = pmd ? "edited/base.pmd" : "edited/base.pmx";
        byte[] backup = pmd ? CanonicalPmd() : PmxWriter.ToBytes(
            EditorMaterialReloadTests.ModelWithDiffuseAndToon(System.Numerics.Vector4.One, 2, name));
        byte[] edited = PmxWriter.ToBytes(EditorMaterialReloadTests.ModelWithDiffuseAndToon(System.Numerics.Vector4.One, 1, name));
        byte[] pixels = EditorMaterialReloadTests.Bmp24(1, 2, 57);
        var expected = new Dictionary<string, byte[]> { [original] = backup, ["edited/" + name] = pixels };
        string source = Legacy(files, classic, layout: new("edited/", expected, new()),
            editedModels: new Dictionary<string, byte[]> { [EditedPath] = edited });
        EditModelVersion(source, version =>
        {
            version["originalModelPath"] = sharedRaw ? original.ToUpperInvariant() : original;
            if (sharedRaw) version["originalSourcePath"] = original;
        });
        if (!sharedRaw) expected.Add("sources/original.pmx", PmxWriter.ToBytes(EditorRecoveryPmaIntegrationTests.Model()));
        byte[] before = File.ReadAllBytes(source);
        string copy = files.Path("copy" + Path.GetExtension(source));
        void SaveAndReopen()
        {
            workspace.Save(copy, Token);
            workspace.New();
            workspace.Open(copy, Token);
            Assert.Equal((byte)57, EditorMaterialReloadTests.DiffuseRed(Assert.Single(workspace.Session!.Objects).Source, 0));
            using var zip = ZipFile.OpenRead(copy);
            var manifest = ReadPackageManifest(zip);
            var version = Assert.Single(manifest["models"]!.AsArray())!;
            Assert.Equal(sharedRaw ? original : "sources/original.pmx", (string)version["originalSourcePath"]!);
            Assert.Equal(original, (string)version["originalModelPath"]!);
            Assert.Equal("edited/" + name, OriginalTexture(zip, manifest, original));
            CheckPackageFiles(copy, expected, EditedPath);
        }
        workspace.Open(source, Token);
        SaveAndReopen();
        workspace.Edit(edit => edit.Settings = edit.Settings with { Height = 786 });
        SaveAndReopen();
        Assert.Equal(786, workspace.Session!.Settings.Height);
        Assert.Equal(before, File.ReadAllBytes(source));
    }

    [Theory]
    [InlineData(false, "diffuse.bmp")]
    [InlineData(true, "diffuse.bmp")]
    [InlineData(false, "DIFFUSE.BMP")]
    [InlineData(true, "DIFFUSE.BMP")]
    [InlineData(false, "other.bmp")]
    [InlineData(true, "other.bmp")]
    [InlineData(false, "../diffuse.bmp")]
    [InlineData(true, null)]
    public async Task UpgradeRetainsOriginalOnlyForItsOwnTexturesOnReload(bool classic, string? reference)
    {
        using var files = new Fixture();
        using var workspace = classic ? files.Workspace() : new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        const string original = "edited/base.pmx", texture = "edited/diffuse.bmp";
        byte[] backup = reference is null ? Payload : PmxWriter.ToBytes(
            EditorMaterialReloadTests.ModelWithDiffuseAndToon(System.Numerics.Vector4.One, 2, reference));
        byte[] edited = PmxWriter.ToBytes(EditorMaterialReloadTests.ModelWithDiffuseAndToon(System.Numerics.Vector4.One, 1));
        byte[] initial = EditorMaterialReloadTests.Bmp24(1, 2, 41);
        var expected = new Dictionary<string, byte[]> { [original] = backup, ["edited/other.bmp"] = EditorMaterialReloadTests.Bmp24(1, 2, 91) };
        var actors = new Dictionary<string, byte[]> { [EditedPath] = edited, ["edited/peer.pmx"] = edited };
        string source = Legacy(files, classic, layout: new("edited/", new(expected) { [texture] = initial }, new()),
            editedModels: actors);
        EditModelVersion(source, version =>
        {
            version["originalModelPath"] = original;
            if (reference is null) version["originalSourcePath"] = original;
        }, actors.Count);
        byte[] before = File.ReadAllBytes(source);
        string copy = files.Path("copy" + Path.GetExtension(source));
        workspace.Open(source, Token);
        string directory = Path.GetDirectoryName(workspace.Session!.Objects[0].SourcePath)!;
        async Task Reload(byte[] bytes)
        {
            File.WriteAllBytes(Path.Combine(directory, "diffuse.bmp"), bytes);
            Assert.Equal(actors.Count, (await workspace.ReloadAllMaterialsAsync(Token)).ReloadedModelCount);
        }
        await Reload(EditorMaterialReloadTests.Bmp24(1, 2, 177));
        void CheckActors(byte red)
        {
            Assert.Equal(actors.Count, workspace.Session.Objects.Count);
            Assert.All(workspace.Session.Objects, actor => Assert.Equal(red, EditorMaterialReloadTests.DiffuseRed(actor.Source, 0)));
        }
        CheckActors(177);
        bool shared = reference is "diffuse.bmp" or "DIFFUSE.BMP";
        if (shared)
        {
            Assert.Contains("SHA256", Assert.Throws<InvalidDataException>(() => workspace.Save(copy, Token)).Message);
            Assert.False(File.Exists(copy));
            Assert.True(workspace.NeedsUpgradeCopy);
            await Reload(initial);
            expected.Add(texture, initial);
        }
        workspace.Save(copy, Token);
        workspace.New();
        workspace.Open(copy, Token);
        CheckActors(shared ? (byte)41 : (byte)177);
        CheckPackageFiles(copy, expected, shared ? [.. actors.Keys] : [.. actors.Keys, texture]);
        Assert.Equal(before, File.ReadAllBytes(source));
    }

    [Theory]
    [InlineData(false, false, "./img/C.bmp", false)]
    [InlineData(true, false, "./img/C.bmp", true)]
    [InlineData(false, true, "./img/C.bmp", true)]
    [InlineData(true, true, "./img/C.bmp", false)]
    [InlineData(false, true, @".\img\\.\C.bmp", false)]
    [InlineData(true, false, @"img//.\C.bmp", true)]
    [InlineData(false, false, "sub/../img/./C.bmp", false)]
    [InlineData(true, true, "../edited/img/C.bmp", false)]
    [InlineData(false, false, @"..\edited\img\C.bmp", true)]
    [InlineData(false, false, "img/a~1/../C.bmp", false)]
    [InlineData(true, true, "img/a/../C.bmp", true)]
    public Task UpgradeResolvesOriginalTextureAsLoaded(bool classic, bool pmd, string reference, bool reload)
        => CheckOriginalTextureLifecycle(classic, pmd, reference, reload);

    [Theory]
    [InlineData(true, false, "img/C.bmp/.", true, false)]
    [InlineData(false, true, "img/C.bmp.", true, false)]
    [InlineData(false, false, "img/C.bmp/.", true)]
    [InlineData(true, false, "img/C.bmp/.", true)]
    [InlineData(false, true, "img/C.bmp/.", true)]
    [InlineData(true, true, "img/C.bmp/.", true)]
    [InlineData(false, false, "img/C.bmp.", true)]
    [InlineData(true, true, "img/C.bmp.", true)]
    [InlineData(true, false, "img/C.bmp ", true)]
    [InlineData(false, true, "img./C.bmp", true)]
    [InlineData(true, false, @"img\C.bmp\x\..", true)]
    [InlineData(false, false, "img/C.bmp... ", true)]
    [InlineData(true, false, "img /C.bmp", false)]
    [InlineData(false, true, "img/C.bmp/", false)]
    public Task UpgradeResolvesOriginalTextureByFileIdentity(
        bool classic, bool pmd, string reference, bool readableOnWindows, bool reload = true)
        => CheckOriginalTextureLifecycle(classic, pmd, reference, reload, readableOnWindows);

    private static async Task CheckOriginalTextureLifecycle(
        bool classic, bool pmd, string reference, bool reload, bool? readableOnWindows = null)
    {
        using var files = new Fixture();
        using var workspace = classic ? files.Workspace() : new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        const string texture = "edited/img/C.bmp";
        string original = pmd ? "edited/base.pmd" : "edited/base.pmx";
        byte[] backup = pmd ? CanonicalPmd(reference) : PmxWriter.ToBytes(
            EditorMaterialReloadTests.ModelWithDiffuseAndToon(System.Numerics.Vector4.One, 2, reference));
        byte[] edited = PmxWriter.ToBytes(EditorMaterialReloadTests.ModelWithDiffuseAndToon(System.Numerics.Vector4.One, 1, "img/C.bmp"));
        byte[] initial = EditorMaterialReloadTests.Bmp24(1, 2, 41);
        var expected = new Dictionary<string, byte[]> { [original] = backup, [texture] = initial };
        string source = Legacy(files, classic, layout: new("edited/", expected, new()),
            editedModels: new Dictionary<string, byte[]> { [EditedPath] = edited });
        EditModelVersion(source, version => version["originalModelPath"] = original);
        byte[] before = File.ReadAllBytes(source);
        string copy = files.Path("copy" + Path.GetExtension(source));

        workspace.Open(source, Token);
        string directory = Path.GetDirectoryName(Assert.Single(workspace.Session!.Objects).SourcePath)!;
        // Only these self-authored local aliases use platform-dependent path syntax.
        bool readable = readableOnWindows is null || (OperatingSystem.IsWindows()
            ? readableOnWindows.Value
            : File.Exists(Path.GetFullPath(reference.Replace('\\', '/'), directory)));
        if (!readable) expected.Remove(texture);

        // Use the actual reader for both versions, including after the active model moves to a bundle.
        void CheckModels(string path)
        {
            var actor = Assert.Single(workspace.Session!.Objects);
            Assert.Equal((byte)41, EditorMaterialReloadTests.DiffuseRed(actor.Source, 0));
            using var zip = ZipFile.OpenRead(path);
            var version = Assert.Single(ReadPackageManifest(zip)["models"]!.AsArray())!;
            Assert.Equal(original, (string)version["originalModelPath"]!);
            string root = actor.SourcePath;
            foreach (var segment in ((string)version["editedModelPath"]!).Split('/'))
                root = Path.GetDirectoryName(root)!;
            var asset = EditorProjectWorkspace.LoadModelAsset(Path.Combine(root, original), Token);
            var snapshot = asset.Source.Surface.Snapshot;
            if (readable)
            {
                Assert.InRange(snapshot.Materials[0].DiffuseTexture, 0, snapshot.Textures.Count - 1);
                Assert.Equal((byte)41, EditorMaterialReloadTests.DiffuseRed(asset.Source, 0));
            }
            else Assert.Equal(-1, snapshot.Materials[0].DiffuseTexture);
        }

        async Task CheckConflict(byte[]? saved)
        {
            string file = Path.Combine(directory, "img", "C.bmp");
            File.WriteAllBytes(file, EditorMaterialReloadTests.Bmp24(1, 2, 177));
            Assert.Equal(1, (await workspace.ReloadAllMaterialsAsync(Token)).ReloadedModelCount);
            Assert.Equal((byte)177, EditorMaterialReloadTests.DiffuseRed(Assert.Single(workspace.Session.Objects).Source, 0));
            Assert.Contains("SHA256", Assert.Throws<InvalidDataException>(() => workspace.Save(copy, Token)).Message);
            if (saved is null) Assert.False(File.Exists(copy));
            else Assert.Equal(saved, File.ReadAllBytes(copy));
            Assert.Equal(saved is null, workspace.NeedsUpgradeCopy);
            Assert.Equal(before, File.ReadAllBytes(source));
            File.WriteAllBytes(file, initial);
            Assert.Equal(1, (await workspace.ReloadAllMaterialsAsync(Token)).ReloadedModelCount);
        }
        void Reopen()
        {
            workspace.New();
            workspace.Open(copy, Token);
            CheckModels(copy);
            CheckPackageFiles(copy, expected, readable ? [EditedPath] : [EditedPath, texture]);
            Assert.Equal(before, File.ReadAllBytes(source));
        }
        CheckModels(source);
        if (reload && readable) await CheckConflict(null);
        workspace.Save(copy, Token);
        if (reload && readable)
        {
            await CheckConflict(File.ReadAllBytes(copy));
            workspace.Save(copy, Token);
        }
        Reopen();
        workspace.Edit(edit => edit.Settings = edit.Settings with { Height = 791 });
        workspace.Save(copy, Token);
        Reopen();
        Assert.Equal(791, workspace.Session!.Settings.Height);
    }

    [Theory]
    [InlineData(false, "/img/C.bmp")]
    [InlineData(true, @"\\img\C.bmp")]
    [InlineData(false, "Z:img/C.bmp")]
    [InlineData(true, "a/../../img/C.bmp")]
    [InlineData(false, "../../edited/img/C.bmp")]
    [InlineData(true, "../edited2/img/C.bmp", "edited2/")]
    [InlineData(false, "img/C.bmp/")]
    public void UpgradeResolvesOriginalTextureWithoutGuessingUnsafeAliases(
        bool classic, string reference, string liveDirectory = "edited/")
    {
        using var files = new Fixture();
        using var workspace = classic ? files.Workspace() : new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        const string original = "edited/base.pmx";
        string texture = liveDirectory + "img/C.bmp", live = liveDirectory + "model.pmx";
        byte[] backup = PmxWriter.ToBytes(EditorMaterialReloadTests.ModelWithDiffuseAndToon(System.Numerics.Vector4.One, 2, reference));
        byte[] edited = PmxWriter.ToBytes(EditorMaterialReloadTests.ModelWithDiffuseAndToon(System.Numerics.Vector4.One, 1, "img/C.bmp"));
        var sidecars = new Dictionary<string, byte[]> { [original] = backup, [texture] = EditorMaterialReloadTests.Bmp24(1, 2, 41) };
        string source = Legacy(files, classic, layout: new(liveDirectory, sidecars, new()),
            editedModels: new Dictionary<string, byte[]> { [live] = edited });
        EditModelVersion(source, version => version["originalModelPath"] = original);
        string copy = files.Path("copy" + Path.GetExtension(source));
        workspace.Open(source, Token);
        workspace.Save(copy, Token);
        workspace.New();
        workspace.Open(copy, Token);
        CheckPackageFiles(copy, new() { [original] = backup }, live, texture);
        Assert.Equal((byte)41, EditorMaterialReloadTests.DiffuseRed(Assert.Single(workspace.Session!.Objects).Source, 0));
    }

    [Theory]
    [InlineData(false, "./img/C.bmp")]
    [InlineData(true, "img//C.bmp")]
    [InlineData(false, @"img\C.bmp")]
    [InlineData(true, "img/c.bmp")]
    public void UpgradeResolvesOriginalTextureWithoutRelaxingActivePaths(bool classic, string reference)
    {
        using var files = new Fixture();
        using var workspace = classic ? files.Workspace() : new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        byte[] edited = PmxWriter.ToBytes(EditorMaterialReloadTests.ModelWithDiffuseAndToon(System.Numerics.Vector4.One, 1, reference));
        var sidecars = new Dictionary<string, byte[]> { ["edited/img/C.bmp"] = EditorMaterialReloadTests.Bmp24(1, 2, 41) };
        string source = Legacy(files, classic, layout: new("edited/", sidecars, new()),
            editedModels: new Dictionary<string, byte[]> { [EditedPath] = edited });
        Assert.Throws<InvalidDataException>(() => workspace.Open(source, Token));
    }

    private static void EditModelVersion(string path, Action<JsonNode> edit, int count = 1)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Update);
        using var stream = zip.GetEntry("manifest.json")!.Open();
        var manifest = JsonNode.Parse(stream)!;
        var models = manifest["models"]!.AsArray();
        Assert.Equal(count, models.Count);
        foreach (var version in models) edit(version!);
        stream.SetLength(0);
        stream.Position = 0;
        JsonSerializer.Serialize(stream, manifest);
    }

    [Theory]
    [InlineData(false, "sources/original.pmx", "original/base.pmx", false)]
    [InlineData(true, "sources/original.pmx", "original/base.pmx", false)]
    [InlineData(false, "sources/ORIGINAL.pmx", "original/base.pmx", false)]
    [InlineData(true, "sources/ORIGINAL.pmx", "original/base.pmx", false)]
    [InlineData(false, "sources/original.pmx", "Original/BASE.pmx", false)]
    [InlineData(true, "sources/original.pmx", "Original/BASE.pmx", false)]
    [InlineData(false, "INITIAL/raw.pmx", "initial/RAW.PMX", true)]
    [InlineData(true, "INITIAL/raw.pmx", "initial/RAW.PMX", true)]
    public void UpgradeResolvesModelVersionToStoredSpelling(bool classic, string raw, string original, bool sameFile)
    {
        using var files = new Fixture();
        using var workspace = classic ? files.Workspace() : new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        const string shared = "Initial/Raw.pmx";
        byte[] model = PmxWriter.ToBytes(EditorRecoveryPmaIntegrationTests.Model());
        byte[] backup = PmxWriter.ToBytes(EditorMaterialReloadTests.ModelWithDiffuseAndToon(System.Numerics.Vector4.One, 2));
        var note = new JsonObject { ["unrelated"] = "EDITED/model.pmx" };
        var sidecars = new Dictionary<string, byte[]>
        {
            [shared] = backup, ["Initial/diffuse.bmp"] = EditorMaterialReloadTests.Bmp24(1, 2, 51)
        };
        string source = Legacy(files, classic, layout: new("edited/", sidecars, note));
        EditModelVersion(source, version =>
        {
            version["originalSourcePath"] = raw;
            version["originalModelPath"] = original;
        });
        byte[] before = File.ReadAllBytes(source);
        string copy = files.Path("copy" + Path.GetExtension(source));
        void CheckCopy()
        {
            var expected = new Dictionary<string, byte[]>(sidecars);
            if (!sameFile)
            {
                expected.Add("sources/original.pmx", model);
                expected.Add("original/base.pmx", model);
            }
            Assert.True(JsonNode.DeepEquals(note, CheckPackageFiles(copy, expected, EditedPath)));
            using var zip = ZipFile.OpenRead(copy);
            var version = Assert.Single(ReadPackageManifest(zip)["models"]!.AsArray())!;
            Assert.Equal(sameFile ? shared : "sources/original.pmx", (string)version["originalSourcePath"]!);
            Assert.Equal(sameFile ? shared : "original/base.pmx", (string)version["originalModelPath"]!);
        }
        workspace.Open(source, Token);
        workspace.Save(copy, Token);
        CheckCopy();
        workspace.New();
        workspace.Open(copy, Token);
        workspace.Edit(edit => edit.Settings = edit.Settings with { Height = 785 });
        workspace.Save(copy, Token);
        CheckCopy();
        workspace.New();
        workspace.Open(copy, Token);
        Assert.Equal(785, workspace.Session!.Settings.Height);
        Assert.Equal(before, File.ReadAllBytes(source));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task UpgradeResolvesModelVersionBeforeReloadingSharedTexture(bool classic, bool sharedSource)
    {
        using var files = new Fixture();
        using var workspace = classic ? files.Workspace() : new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        const string texture = "edited/diffuse.bmp";
        byte[] edited = PmxWriter.ToBytes(EditorMaterialReloadTests.ModelWithDiffuseAndToon(System.Numerics.Vector4.One, 1));
        var note = new JsonObject { ["unrelated"] = "edited/DIFFUSE.bmp" };
        string source = Legacy(files, classic, layout: new("edited/", new() { [texture] = EditorMaterialReloadTests.Bmp24(1, 2, 31) }, note),
            editedModels: new Dictionary<string, byte[]> { [EditedPath] = edited });
        EditModelVersion(source, version =>
        {
            version["originalSourcePath"] = sharedSource ? "edited/MODEL.pmx" : "sources/original.pmx";
            version["originalModelPath"] = "EDITED/model.pmx";
        });
        workspace.Open(source, Token);
        var actor = Assert.Single(workspace.Session!.Objects);
        Assert.Equal((byte)31, EditorMaterialReloadTests.DiffuseRed(actor.Source, 0));
        byte[] replacement = EditorMaterialReloadTests.Bmp24(1, 2, 211);
        File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(actor.SourcePath)!, "diffuse.bmp"), replacement);
        Assert.Equal(1, (await workspace.ReloadAllMaterialsAsync(Token)).ReloadedModelCount);
        string copy = files.Path("copy" + Path.GetExtension(source));
        workspace.Save(copy, Token);
        workspace.New();
        workspace.Open(copy, Token);
        Assert.Equal((byte)211, EditorMaterialReloadTests.DiffuseRed(Assert.Single(workspace.Session.Objects).Source, 0));

        // Reopening displays the edited model. Check the usable original independently.
        using var zip = ZipFile.OpenRead(copy);
        var manifest = ReadPackageManifest(zip);
        var version = Assert.Single(manifest["models"]!.AsArray())!;
        string original = (string)version["originalModelPath"]!;
        string raw = sharedSource ? EditedPath : "sources/original.pmx";
        Assert.Equal(raw, (string)version["originalSourcePath"]!);
        string diffuse = OriginalTexture(zip, manifest, original);
        var expected = new Dictionary<string, byte[]>
        {
            [raw] = sharedSource ? edited : PmxWriter.ToBytes(EditorRecoveryPmaIntegrationTests.Model()),
            [diffuse] = replacement
        };
        Assert.True(JsonNode.DeepEquals(note, CheckPackageFiles(copy, expected, texture)));
    }

    [Theory]
    [InlineData(false, "editedModelPath", "edited/MODEL.pmx")]
    [InlineData(true, "editedModelPath", "edited/MODEL.pmx")]
    [InlineData(false, "originalSourcePath", "sources/absent.pmx")]
    [InlineData(true, "originalModelPath", "../edited/model.pmx")]
    public void UpgradeResolvesModelVersionWithoutAcceptingInvalidPaths(bool classic, string field, string value)
    {
        using var files = new Fixture();
        using var workspace = classic ? files.Workspace() : new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        string source = Legacy(files, classic);
        EditModelVersion(source, version => version[field] = value);
        Assert.Throws<InvalidDataException>(() => workspace.Open(source, Token));
    }

    private sealed record LegacyLayout(string Directory, Dictionary<string, byte[]> Sidecars, JsonObject Note,
        string? BundleHash = null, bool SharedOriginal = false);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void UpgradeKeepsLooseManifestEvenInModelNamespace(bool classic, bool hashDirectory)
    {
        using var files = new Fixture();
        using var workspace = classic ? files.Workspace() : new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        string directory = "assets/models/" + (hashDirectory ? Digest(Payload) : "loose") + "/";
        var expected = new Dictionary<string, byte[]>
        {
            [directory + "manifest.json"] = """{"side":1}"""u8.ToArray(),
            [directory + "sibling.bin"] = Payload
        };
        var layout = new LegacyLayout(directory, expected, new() { ["value"] = 42 });
        string source = Legacy(files, classic, layout: layout);
        byte[] original = File.ReadAllBytes(source);
        string copy = files.Path("copy" + Path.GetExtension(source));
        workspace.Open(source, Token);
        workspace.Save(copy, Token);
        CheckPackageFiles(copy, expected, directory + "model.pmx");
        workspace.Edit(e => e.Settings = e.Settings with { Width = 1580 });
        workspace.Save(copy, Token);
        CheckPackageFiles(copy, expected, directory + "model.pmx");
        workspace.New();
        workspace.Open(copy, Token);
        Assert.Equal(1580, workspace.Session!.Settings.Width);
        Assert.True(JsonNode.DeepEquals(layout.Note, CheckPackageFiles(copy, expected, directory + "model.pmx")));
        Assert.Equal(original, File.ReadAllBytes(source));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public void UpgradeReleasesOnlyUnreferencedPortableBundleMembers(bool classic, bool pinned, bool sharedOriginal)
    {
        using var files = new Fixture();
        using var workspace = classic ? files.Workspace() : new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        byte[] model = PmxWriter.ToBytes(EditorRecoveryPmaIntegrationTests.Model());
        var members = new Dictionary<string, byte[]> { ["model.pmx"] = model, ["packed.bin"] = Payload };
        byte[] manifest = PortableManifest(members);
        string hash = Digest(manifest), directory = $"assets/models/{hash}/";
        var sidecars = new Dictionary<string, byte[]>
        {
            [directory + "packed.bin"] = Payload, [directory + "manifest.json"] = manifest,
            [directory + "independent.bin"] = Payload
        };
        var note = new JsonObject();
        if (pinned) note["model"] = directory + "model.pmx";
        string source = Legacy(files, classic, layout: new(directory, sidecars, note, hash, sharedOriginal));
        string copy = files.Path("copy" + Path.GetExtension(source));
        workspace.Open(source, Token);
        workspace.Save(copy, Token);
        workspace.Open(copy, Token);
        if (pinned || sharedOriginal)
        {
            sidecars.Add(directory + "model.pmx", model);
            CheckPackageFiles(copy, sidecars);
        }
        else
            CheckPackageFiles(copy, new() { [directory + "independent.bin"] = Payload },
                directory + "model.pmx", directory + "manifest.json", directory + "packed.bin");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void UpgradeRejectsLooseManifestConflictingWithGeneratedBundle(bool classic, bool sharedOriginal)
    {
        using var files = new Fixture();
        using var workspace = classic ? files.Workspace() : new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        files.AddModel(workspace);
        string seed = files.Path(classic ? "seed.pmc" : "seed.pma");
        workspace.Save(seed, Token);
        workspace.New();
        using var zip = ZipFile.OpenRead(seed);
        using var input = zip.GetEntry("manifest.json")!.Open();
        string path = (string)JsonNode.Parse(input)!["models"]![0]!["editedModelPath"]!;
        string directory = path[..(path.LastIndexOf('/') + 1)];
        string conflict = directory + "manifest.json";
        var layout = new LegacyLayout(directory, new() { [conflict] = Payload }, new(), SharedOriginal: sharedOriginal);
        string source = Legacy(files, classic, layout: layout);
        byte[] original = File.ReadAllBytes(source);
        string copy = files.Path("copy" + Path.GetExtension(source));
        workspace.Open(source, Token);
        Assert.Contains(conflict, Assert.Throws<InvalidDataException>(() => workspace.Save(copy, Token)).Message);
        Assert.True(workspace.NeedsUpgradeCopy);
        Assert.False(File.Exists(copy));
        Assert.Equal(original, File.ReadAllBytes(source));
    }
}
