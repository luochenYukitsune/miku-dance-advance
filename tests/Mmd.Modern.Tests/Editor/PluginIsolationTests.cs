using System.IO.Compression;
using System.Text.Json;
using Mmd.Modern.App;
using Mmd.Modern.Plugins;
using Mmd.Modern.Plugins.Contracts;
using Xunit;

namespace Mmd.Modern.Tests.Editor;

public sealed class PluginIsolationTests
{
    private const string Id = "lab.sample";
    private const string Official = "mda.style.star-rail";
    private const string Entry = "Mmd.Modern.PluginFixture.dll";
    private readonly string root = Path.Combine(Path.GetTempPath(), "isolation-" + Guid.NewGuid().ToString("N"));
    private string Packages => Path.Combine(root, "packages");
    private string Preferences => Path.Combine(root, "grants.json");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private EditorPluginService Service(string? bundled = null) => new(
        Packages, Preferences, new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
        bundled is null ? [] : [bundled], EditorPluginAuthorization.IsBundled,
        settingsDirectory: Path.Combine(root, "settings"));

    private static string Stage(string parent, string id = Id, int api = 3, string? dependency = null)
    {
        var directory = Directory.CreateDirectory(Path.Combine(parent, id)).FullName;
        foreach (var file in Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "PluginFixtures")))
            File.Copy(file, Path.Combine(directory, Path.GetFileName(file)));
        File.WriteAllBytes(Path.Combine(directory, "mda-plugin.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1, id, name = "Fixture", version = "1.0.0", apiVersion = api,
            minimumHostVersion = "0.1.0", entryAssembly = Entry, entryType = "Mmd.Modern.PluginFixture.CommandPlugin",
            dependencies = dependency == null ? [] : new[] { new { id = dependency, minimumVersion = "1.0.0" } },
            capabilities = new[] { "editor.commands" }
        }));
        return directory;
    }

    [Fact]
    public async Task ReusedDataRootKeepsOldFilesOutsideCurrentDiscoveryAndGrantPaths()
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, EditorUserDataPaths.MarkerFileName), EditorUserDataPaths.InitialMarker + "Initialized=1\r\n");
        string legacy = Path.Combine(root, "Plugins");
        var old = Stage(legacy, Official, 2);
        File.WriteAllText(Path.Combine(legacy, "enabled.json"),
            """{"schemaVersion":1,"enabled":["lab.sample"],"disabledDefaults":[]}""");
        var saved = Directory.GetFiles(legacy, "*", SearchOption.AllDirectories).ToDictionary(file => file, File.ReadAllBytes);
        var paths = new EditorUserDataPaths(root, root);
        paths.Initialize();
        Assert.Equal(Path.Combine(root, "Plugins-v3"), paths.PluginDirectory);
        Stage(Path.Combine(paths.PluginDirectory, "packages"));
        await using var service = EditorPluginService.CreateForDataDirectory(paths.PluginDirectory, new(0, 2, 0), "en");
        await service.InitializeAsync(Token);
        Assert.Equal(PluginState.Disabled, Assert.Single(service.Manager.Plugins, p => p.Id == Id).State);
        Assert.Equal(3, service.Styles.Count);
        Assert.False(File.Exists(old + ".constructed.txt"));
        Assert.Equal(saved.Count, Directory.GetFiles(legacy, "*", SearchOption.AllDirectories).Length);
        foreach (var (file, bytes) in saved) Assert.Equal(bytes, File.ReadAllBytes(file));
    }

    [Theory]
    [InlineData("old-user")]
    [InlineData("old-install")]
    [InlineData("private-copy")]
    public async Task RetiredPackagesCannotStartOrBeImported(string scenario)
    {
        var install = Path.Combine(root, "app", "plugins");
        var directory = Stage(scenario == "old-install" ? install : Packages, Official, scenario == "private-copy" ? 3 : 2);
        if (scenario == "private-copy")
            File.Copy(typeof(IMdaPlugin).Assembly.Location, Path.Combine(directory, "renamed.bin"));
        var zip = Path.Combine(root, "sample.zip");
        ZipFile.CreateFromDirectory(directory, zip);
        var original = File.ReadAllBytes(Path.Combine(directory, Entry));
        await using var service = Service(install);
        await service.InitializeAsync(Token);
        Assert.True((await service.RefreshAsync(Token)).Succeeded);
        var rejected = Assert.Single(service.Manager.Plugins);
        Assert.Equal(PluginState.Incompatible, rejected.State);
        Assert.Contains("recompile", rejected.Diagnostic);
        Assert.False((await service.EnablePluginAsync(Official, Token)).Succeeded);
        Assert.False((await service.Manager.EnableAsync(Official, Token)).Succeeded);
        var result = await service.ImportAsync(zip, Token);
        Assert.False(result.Succeeded);
        Assert.Contains("recompile", result.Diagnostic);
        Assert.False(File.Exists(directory + ".constructed.txt"));
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(directory, Entry)));
    }

    [Fact]
    public async Task ImportAndRestartDoNotUseRetiredPreferencesEvenForTheSameId()
    {
        string old = Path.Combine(root, "enabled.json");
        var source = Stage(Path.Combine(root, "source"));
        const string preference = """{"schemaVersion":1,"enabled":["lab.sample"],"disabledDefaults":[]}""";
        File.WriteAllText(old, preference);
        string zip = Path.Combine(root, "new.zip");
        ZipFile.CreateFromDirectory(source, zip);
        await using (var first = new EditorPluginService(Packages, old, new(new(0, 2, 0), 3, "en")))
        {
            await first.InitializeAsync(Token);
            Assert.NotNull(first.Diagnostic);
            var result = await first.ImportAsync(zip, Token);
            Assert.True(result.Succeeded, result.Diagnostic);
            Assert.Equal(PluginState.Disabled, Assert.Single(first.Manager.Plugins).State);
        }
        await using var restarted = Service();
        await restarted.InitializeAsync(Token);
        Assert.Equal(PluginState.Disabled, Assert.Single(restarted.Manager.Plugins).State);
        string marker = Path.Combine(Packages, Id) + ".constructed.txt";
        Assert.False(File.Exists(marker));
        Assert.True((await restarted.EnablePluginAsync(Id, Token)).Succeeded);
        Assert.True(File.Exists(marker));
        Assert.Equal(preference, File.ReadAllText(old));
    }

    [Theory]
    [InlineData("same", true)]
    [InlineData("location", false)]
    [InlineData("entry", false)]
    [InlineData("private", false)]
    [InlineData("resource", false)]
    public async Task RestartRequiresTheSameApprovedPackage(string change, bool starts)
    {
        string path = Stage(Packages);
        await using (var service = Service())
        {
            await service.InitializeAsync(Token);
            Assert.True((await service.EnablePluginAsync(Id, Token)).Succeeded);
        }
        Assert.True(File.Exists(path + ".constructed.txt"));
        File.Delete(path + ".constructed.txt");
        if (change == "location")
        {
            Directory.Move(path, path + "-other");
            path += "-other";
        }
        if (change is "entry" or "private")
        {
            // Legal PE overlay. No changes to the manifest, identity or executable instructions.
            var name = change == "entry" ? Entry : "Mmd.Modern.PluginFixture.PrivateDependency.dll";
            // A disposed collectible context may still hold the previous DLL mapping.
            Directory.Move(path, Path.Combine(root, "previous"));
            path = Stage(Packages);
            using var overlay = new FileStream(Path.Combine(path, name), FileMode.Append, FileAccess.Write);
            overlay.WriteByte(1);
        }
        if (change == "resource") File.WriteAllText(Path.Combine(path, "extra.txt"), "new content");
        await using var next = Service();
        await next.InitializeAsync(Token);
        Assert.Equal(starts ? PluginState.Active : PluginState.Disabled, Assert.Single(next.Manager.Plugins).State);
        Assert.Equal(starts, File.Exists(path + ".constructed.txt"));
    }

    [Fact]
    public async Task NeitherIdentityNorAnExactCopyInTheUserRootConfersBundledTrust()
    {
        string original = Path.Combine(AppContext.BaseDirectory, "plugins", Official);
        string copy = Directory.CreateDirectory(Path.Combine(Packages, Official)).FullName;
        foreach (string file in Directory.EnumerateFiles(original))
            File.Copy(file, Path.Combine(copy, Path.GetFileName(file)));
        await using var service = Service();
        await service.InitializeAsync(Token);
        Assert.False(service.IsBundledDefaultPlugin(Official));
        Assert.Equal(PluginState.Disabled, Assert.Single(service.Manager.Plugins).State);
        Directory.Move(copy, Path.Combine(root, "parked"));
        string replacement = Stage(Packages, Official);
        Assert.True((await service.RefreshAsync(Token)).Succeeded);
        Assert.Equal(PluginState.Disabled, Assert.Single(service.Manager.Plugins).State);
        Assert.False(File.Exists(replacement + ".constructed.txt"));
    }

    [Theory]
    [InlineData("old")]
    [InlineData("changed")]
    [InlineData("after-scan")]
    public async Task WholeClosureIsCheckedBeforeStartingAnyDependency(string change)
    {
        string provider = Stage(Packages, "provider");
        string consumer = Stage(Packages, Id, dependency: "provider");
        await using (var first = Service())
        {
            await first.InitializeAsync(Token);
            Assert.True((await first.EnablePluginAsync(Id, Token)).Succeeded);
        }
        foreach (string directory in new[] { provider, consumer })
        {
            Assert.True(File.Exists(directory + ".constructed.txt"));
            File.Delete(directory + ".constructed.txt");
        }
        if (change == "old")
        {
            Directory.Move(provider, Path.Combine(root, "previous"));
            Stage(Packages, "provider", 2);
        }
        if (change == "changed") File.WriteAllText(Path.Combine(provider, "extra.txt"), "different package");
        if (change == "after-scan") File.Move(Preferences, Preferences + ".saved");
        await using var next = Service();
        await next.InitializeAsync(Token);
        if (change == "after-scan")
            File.WriteAllText(Path.Combine(consumer, "extra.txt"), "changed after discovery");
        if (change != "changed") Assert.False((await next.EnablePluginAsync(Id, Token)).Succeeded);
        Assert.False(File.Exists(provider + ".constructed.txt"));
        Assert.False(File.Exists(consumer + ".constructed.txt"));
        Assert.Empty(next.Commands);
    }
}
