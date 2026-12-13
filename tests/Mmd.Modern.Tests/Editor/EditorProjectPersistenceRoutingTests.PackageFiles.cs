using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mmd.Modern.App;
using Mmd.Modern.Formats;
using Mmd.Modern.Plugins;
using Xunit;

namespace Mmd.Modern.Tests;

public sealed partial class EditorProjectPersistenceRoutingTests
{
    private const string EditedPath = "edited/model.pmx";

    private static JsonNode CheckPackageFiles(string path, Dictionary<string, byte[]> expected, params string[] absent)
    {
        using var zip = ZipFile.OpenRead(path);
        using var input = zip.GetEntry("manifest.json")!.Open();
        var manifest = JsonNode.Parse(input)!;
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
        Assert.True(JsonNode.DeepEquals(note, JsonNode.Parse((await storage.ReadExtensionJsonAsync("note", Token))!)));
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
        byte[] manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1, model = "model.pmx",
            files = members.Select(p => new { name = p.Key, length = p.Value.Length, sha256 = Digest(p.Value) })
        });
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
