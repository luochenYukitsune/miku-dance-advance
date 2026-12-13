using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mmd.Modern.App;
using Mmd.Modern.Application;
using Mmd.Modern.Formats;
using Xunit;

namespace Mmd.Modern.Tests;

public sealed partial class EditorProjectPersistenceRoutingTests
{
    private const string Note = "plugin.example.neutral.note";
    private const string Standard = "render-resources/plugins/example.neutral/blob.bin";
    private const string Alias = "legacy-private/example/copy.bin";
    private static readonly byte[] Payload = [0, 255, 5, 2];
    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    // Author the legacy wire contract independently of the current scene and package writers.
    private static string Legacy(Fixture files, bool classic, int version = 9, int backend = 0, bool required = false)
    {
        string path = files.Path(classic ? "source.pmc" : "source.pma");
        var actor = Guid.NewGuid();
        byte[] model = PmxWriter.ToBytes(EditorRecoveryPmaIntegrationTests.Model());
        byte[] motion = VmdWriter.ToBytes(new VmdMotion { ModelName = "recovery", BoneKeyframes = [new() { BoneName = "root" }] });
        string sha256 = Digest(motion), assetPath = $"assets/motions/{sha256}.vmd";
        var scene = JsonSerializer.SerializeToNode(new
        {
            format = "mmd-modern-scene", version, currentFrame = 3.5,
            layout = new
            {
                format = "mmd-modern-static-scene", version = 1, selectedObjectId = actor,
                objects = new[] { new { id = actor, name = "actor", sourcePath = "edited/model.pmx",
                    purpose = new { role = "Unspecified", environmentIndoor = (bool?)null },
                    position = new[] { 1, 2, 3 }, rotation = new[] { 0, 0, 0, 1 }, scale = 1 } },
                lights = Array.Empty<object>(), selectedLightId = (Guid?)null
            },
            motions = new[] { new { objectId = actor, assetPath, sha256, name = "clip.vmd",
                ikEnabled = true, morphsEnabled = false, physicsEnabled = true } }
        })!;
        if (version >= 7)
        {
            scene["settings"] = JsonSerializer.SerializeToNode(new { width = 1280, height = 720,
                physics = new { backend, gravityY = -72, groundEnabled = false } });
            scene["media"] = new JsonArray();
        }
        var data = new Dictionary<string, byte[]>
        {
            ["project.mmdscene"] = JsonSerializer.SerializeToUtf8Bytes(scene),
            ["original/base.pmx"] = model, ["sources/original.pmx"] = model, ["edited/model.pmx"] = model,
            [assetPath] = motion, [Standard] = Payload, [Alias] = Payload
        };
        var note = new JsonObject { ["i"] = 9007199254740993L, ["paths"] = new JsonArray(Standard, Alias),
            ["lookup"] = new JsonObject { ["edited/model.pmx"] = true } };
        var manifest = new
        {
            format = classic ? "mmd-classic-pmc" : "mmd-modern-pma", version = 1, minimumReaderVersion = 1,
            producer = "test", projectId = Guid.NewGuid(), projectPath = "project.mmdscene", projectSchema = version,
            files = data.Select(p => new { path = p.Key, length = p.Value.Length, sha256 = Digest(p.Value) }),
            models = new[] { new { objectId = actor, originalSourcePath = "sources/original.pmx",
                originalModelPath = "original/base.pmx", editedModelPath = "edited/model.pmx" } },
            requiredExtensions = required ? new[] { Note } : Array.Empty<string>(),
            optionalExtensions = new JsonObject { [Note] = note }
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
        Assert.Null(await store.ReadOptionalExtensionJsonAsync(Note, Token));
    }
}
