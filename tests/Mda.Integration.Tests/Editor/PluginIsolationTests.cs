// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using System.Text.Json;
using Mda.App;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Integration.Tests.Editor;

public sealed class PluginIsolationTests
{
    private const string Id = "lab.sample";
    private const string Official = "mda.style.star-rail";
    private const string Entry = "Yukiori.PluginFixture.dll";
    private readonly string root = Path.Combine(Path.GetTempPath(), "isolation-" + Guid.NewGuid().ToString("N"));
    private string Packages => Path.Combine(root, "packages");
    private string Preferences => Path.Combine(root, "grants.json");
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private EditorPluginService Service(string? bundled = null) => new(
        Packages, Preferences, new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
        bundled is null ? [] : [bundled], EditorPluginAuthorization.IsBundled,
        settingsDirectory: Path.Combine(root, "settings"));

    private static string Stage(string parent, string id = Id, int api = 3, string? dependency = null,
        string entryType = "Yukiori.PluginFixture.CommandPlugin")
    {
        var directory = Directory.CreateDirectory(Path.Combine(parent, id)).FullName;
        foreach (var file in Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "PluginFixtures")))
            File.Copy(file, Path.Combine(directory, Path.GetFileName(file)));
        File.WriteAllBytes(Path.Combine(directory, "mda-plugin.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1, id, name = "Fixture", version = "1.0.0", apiVersion = api,
            minimumHostVersion = "0.1.0", entryAssembly = Entry, entryType,
            dependencies = dependency == null ? [] : new[] { new { id = dependency, minimumVersion = "1.0.0" } },
            capabilities = new[] { "editor.commands" }
        }));
        return directory;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnablingConsumerOnlyReauthorizesBundledDependenciesOnSuccess(bool failStart)
    {
        const string unrelated = "mda.style.endfield";
        string package = Stage(Packages, dependency: Official, entryType: failStart
            ? "Yukiori.PluginFixture.FailingStartPlugin" : "Yukiori.PluginFixture.CommandPlugin");
        EditorPluginService Open() => EditorPluginService.CreateForDataDirectory(root, new(0, 2, 0), "en");
        void CheckStates(EditorPluginService service, PluginState consumer)
        {
            PluginState State(string id) => Assert.Single(service.Manager.Plugins, p => p.Id == id).State;
            Assert.Equal(consumer, State(Id));
            Assert.Equal(failStart ? PluginState.Disabled : PluginState.Active, State(Official));
            Assert.Equal(PluginState.Disabled, State(unrelated));
        }

        await using (var first = Open())
        {
            await first.InitializeAsync(Token);
            Assert.True((await first.DisablePluginAsync(Official, Token)).Succeeded);
            Assert.True((await first.DisablePluginAsync(unrelated, Token)).Succeeded);
            var result = await first.EnablePluginAsync(Id, Token);
            Assert.Equal(!failStart, result.Succeeded);
            if (failStart) Assert.Contains("intentional-start-failure", result.Diagnostic);
            Assert.True(File.Exists(package + ".constructed.txt"));
            CheckStates(first, failStart ? PluginState.Failed : PluginState.Active);
        }

        using var json = JsonDocument.Parse(File.ReadAllBytes(Preferences));
        var disabled = json.RootElement.GetProperty("disabledDefaults").EnumerateArray().Select(x => x.GetString()).ToArray();
        var enabled = json.RootElement.GetProperty("enabled").EnumerateArray().Select(x => x.GetProperty("id").GetString()).ToArray();
        Assert.Equal(failStart ? [unrelated, Official] : new[] { unrelated }, disabled);
        Assert.Equal(!failStart, enabled.Contains(Id));
        Assert.Equal(!failStart, enabled.Contains(Official));
        Assert.Empty(enabled.Intersect(disabled));
        File.Delete(package + ".constructed.txt");
        await using var next = Open();
        await next.InitializeAsync(Token);
        CheckStates(next, failStart ? PluginState.Disabled : PluginState.Active);
        Assert.Equal(!failStart, File.Exists(package + ".constructed.txt"));
        Assert.Null(next.Diagnostic);
    }

    private static string StageOfficial(string bundle, string id = Official)
    {
        string style = Directory.CreateDirectory(Path.Combine(bundle, id)).FullName;
        foreach (string file in Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "plugins", id)))
            File.Copy(file, Path.Combine(style, Path.GetFileName(file)));
        return style;
    }

    private EditorPluginService WithBundle(string bundle) => new(Packages, Preferences,
        new(new(0, 2, 0), 3, "en"), [bundle], PluginPackage.CreateBundlePolicy(typeof(EditorPluginService).Assembly, bundle));

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ReplacementNeedsItsOwnGrantAndLeavesTheOriginalDefaultDisabled(bool userRoot, bool viaDependency)
    {
        const string unrelated = "mda.style.endfield";
        string bundle = Path.Combine(root, "plugins");
        string original = StageOfficial(bundle);
        StageOfficial(bundle, unrelated);
        await using (var first = WithBundle(bundle))
        {
            await first.InitializeAsync(Token);
            Assert.True((await first.DisablePluginAsync(Official, Token)).Succeeded);
            Assert.True((await first.DisablePluginAsync(unrelated, Token)).Succeeded);
        }

        string parked = Path.Combine(root, "parked");
        if (userRoot) Directory.Move(original, parked);
        string replacement = userRoot ? Stage(Packages, Official) : original;
        string resource = Path.Combine(replacement, "extra.txt");
        File.WriteAllText(resource, "replacement");
        if (viaDependency) Stage(Packages, dependency: Official);

        void Check(EditorPluginService service, bool active, bool bundled = false)
        {
            Assert.Equal(bundled, service.IsBundledDefaultPlugin(Official));
            PluginState State(string id) => Assert.Single(service.Manager.Plugins, p => p.Id == id).State;
            Assert.Equal(PluginState.Disabled, State(unrelated));
            var expected = active ? PluginState.Active : PluginState.Disabled;
            Assert.Equal(expected, State(Official));
            if (viaDependency) Assert.Equal(expected, State(Id));
        }

        async Task Restart(bool active, bool bundled = false)
        {
            await using var service = WithBundle(bundle);
            await service.InitializeAsync(Token);
            Check(service, active, bundled);
            Assert.True((await service.RefreshAsync(Token)).Succeeded);
            Check(service, active, bundled);
        }

        await using (var approve = WithBundle(bundle))
        {
            await approve.InitializeAsync(Token);
            Check(approve, false);
            var result = await approve.EnablePluginAsync(viaDependency ? Id : Official, Token);
            Assert.True(result.Succeeded, result.Diagnostic);
            Check(approve, true);
        }
        await Restart(true);
        Directory.Move(replacement, replacement + "-moved");
        await Restart(false);
        Directory.Move(replacement + "-moved", replacement);
        File.WriteAllText(resource, "different bytes");
        await Restart(false);

        if (userRoot)
        {
            Directory.Move(replacement, Path.Combine(root, "removed"));
            Directory.Move(parked, original);
        }
        else File.Delete(resource);
        await Restart(false, bundled: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReplacementGrantDoesNotSurviveRevocationOrRollback(bool failStart)
    {
        string bundle = Path.Combine(root, "plugins");
        StageOfficial(bundle);
        await using (var first = WithBundle(bundle))
        {
            await first.InitializeAsync(Token);
            Assert.True((await first.DisablePluginAsync(Official, Token)).Succeeded);
        }

        string replacement = Stage(Packages, Official);
        Stage(Packages, dependency: Official, entryType: failStart
            ? "Yukiori.PluginFixture.FailingStartPlugin" : "Yukiori.PluginFixture.CommandPlugin");
        await using (var alternate = Service())
        {
            await alternate.InitializeAsync(Token);
            var result = await alternate.EnablePluginAsync(Id, Token);
            Assert.True(File.Exists(replacement + ".constructed.txt"));
            if (failStart)
            {
                Assert.False(result.Succeeded);
                Assert.Contains("intentional-start-failure", result.Diagnostic);
            }
            else
            {
                Assert.True(result.Succeeded, result.Diagnostic);
                Assert.True((await alternate.DisablePluginAsync(Id, Token)).Succeeded);
                Assert.True((await alternate.DisablePluginAsync(Official, Token)).Succeeded);
            }
        }
        File.Delete(replacement + ".constructed.txt");
        await using (var restart = Service())
        {
            await restart.InitializeAsync(Token);
            Assert.Equal(2, restart.Manager.Plugins.Count);
            Assert.All(restart.Manager.Plugins, p => Assert.Equal(PluginState.Disabled, p.State));
            Assert.False(File.Exists(replacement + ".constructed.txt"));
        }
        Directory.Move(replacement, Path.Combine(root, "removed"));
        await using var restored = WithBundle(bundle);
        await restored.InitializeAsync(Token);
        Assert.True(restored.IsBundledDefaultPlugin(Official));
        Assert.Equal(PluginState.Disabled, Assert.Single(restored.Manager.Plugins, p => p.Id == Official).State);
    }

    [Fact]
    public async Task DefaultStartupDoesNotGrantExplicitTrustWhenBundleRecognitionChanges()
    {
        string bundle = Path.Combine(root, "plugins");
        StageOfficial(bundle);
        Stage(Packages);
        await using (var first = WithBundle(bundle))
        {
            await first.InitializeAsync(Token);
            Assert.True(first.IsBundledDefaultPlugin(Official));
            Assert.True((await first.EnablePluginAsync(Id, Token)).Succeeded);
        }

        // Same bytes and directory, but this host does not recognize that directory as its bundle.
        await using var next = Service(bundle);
        await next.InitializeAsync(Token);
        Assert.False(next.IsBundledDefaultPlugin(Official));
        Assert.Equal(PluginState.Disabled, Assert.Single(next.Manager.Plugins, p => p.Id == Official).State);
        Assert.Equal(PluginState.Active, Assert.Single(next.Manager.Plugins, p => p.Id == Id).State);
    }

    [Fact]
    public async Task ExplicitGrantCannotOverrideAnOptOutWhenTheSameFilesBecomeBundledAgain()
    {
        string bundle = Path.Combine(root, "plugins");
        StageOfficial(bundle);
        await using (var first = WithBundle(bundle))
        {
            await first.InitializeAsync(Token);
            Assert.True((await first.DisablePluginAsync(Official, Token)).Succeeded);
        }
        await using (var alternate = Service(bundle))
        {
            await alternate.InitializeAsync(Token);
            Assert.False(alternate.IsBundledDefaultPlugin(Official));
            Assert.True((await alternate.EnablePluginAsync(Official, Token)).Succeeded);
        }
        await using var next = WithBundle(bundle);
        await next.InitializeAsync(Token);
        Assert.True(next.IsBundledDefaultPlugin(Official));
        Assert.Equal(PluginState.Disabled, Assert.Single(next.Manager.Plugins).State);
    }

    [Fact]
    public async Task FailedDirectReapprovalDoesNotEraseAnOptOut()
    {
        string bundle = Path.Combine(root, "plugins");
        string manifest = Path.Combine(StageOfficial(bundle), "mda-plugin.json");
        byte[] original = File.ReadAllBytes(manifest);
        await using (var first = WithBundle(bundle))
        {
            await first.InitializeAsync(Token);
            Assert.True((await first.DisablePluginAsync(Official, Token)).Succeeded);
            File.AppendAllText(manifest, " ");
            var result = await first.EnablePluginAsync(Official, Token);
            Assert.False(result.Succeeded);
            Assert.Contains("changed after discovery", result.Diagnostic);
        }
        File.WriteAllBytes(manifest, original);
        await using var next = WithBundle(bundle);
        await next.InitializeAsync(Token);
        Assert.True(next.IsBundledDefaultPlugin(Official));
        Assert.Equal(PluginState.Disabled, Assert.Single(next.Manager.Plugins).State);
    }

    [Fact]
    public async Task ReplacingAnExplicitlyReenabledDependencyInvalidatesTheConsumersAutomaticStart()
    {
        string bundle = Path.Combine(root, "plugins");
        string style = StageOfficial(bundle);
        string consumer = Stage(Packages, dependency: Official);
        await using (var first = WithBundle(bundle))
        {
            await first.InitializeAsync(Token);
            Assert.True(first.IsBundledDefaultPlugin(Official));
            Assert.True((await first.DisablePluginAsync(Official, Token)).Succeeded);
            Assert.True((await first.EnablePluginAsync(Id, Token)).Succeeded);
            Assert.All(first.Manager.Plugins, p => Assert.Equal(PluginState.Active, p.State));
        }
        File.Delete(consumer + ".constructed.txt");
        File.AppendAllText(Path.Combine(style, "mda-plugin.json"), " ");
        await using var next = WithBundle(bundle);
        await next.InitializeAsync(Token);
        Assert.False(next.IsBundledDefaultPlugin(Official));
        Assert.Equal(2, next.Manager.Plugins.Count);
        Assert.All(next.Manager.Plugins, p => Assert.Equal(PluginState.Disabled, p.State));
        Assert.Contains("needs explicit approval", next.Diagnostic);
        Assert.False(File.Exists(consumer + ".constructed.txt"));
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

    [Theory]
    [InlineData("AB-2026: legend")]
    [InlineData("MZ-2026: legend")]
    [InlineData("MZ 图例\r\n凡例\t文字と記号の一覧。This is a resource, even when longer than a DOS header.")]
    public async Task ImportAndScanTreatTextAsPartOfTheApprovedPackage(string text)
    {
        string source = Stage(Path.Combine(root, "source"));
        File.WriteAllText(Path.Combine(source, "notes.txt"), text);
        string zip = Path.Combine(root, "sample.zip");
        ZipFile.CreateFromDirectory(source, zip);
        string directory = Path.Combine(Packages, Id);
        string notes = Path.Combine(directory, "notes.txt");
        await using (var first = Service())
        {
            await first.InitializeAsync(Token);
            var result = await first.ImportAsync(zip, Token);
            Assert.True(result.Succeeded, result.Diagnostic);
            Assert.Equal(text, File.ReadAllText(notes));
            Assert.True((await first.RefreshAsync(Token)).Succeeded);
            Assert.Equal(PluginState.Disabled, Assert.Single(first.Manager.Plugins).State);
            Assert.False(File.Exists(directory + ".constructed.txt"));
            Assert.True((await first.EnablePluginAsync(Id, Token)).Succeeded);
        }
        await using (var next = Service())
        {
            await next.InitializeAsync(Token);
            Assert.Equal(PluginState.Active, Assert.Single(next.Manager.Plugins).State);
        }
        File.Delete(directory + ".constructed.txt");
        File.AppendAllText(notes, "!");
        await using var changed = Service();
        await changed.InitializeAsync(Token);
        Assert.Equal(PluginState.Disabled, Assert.Single(changed.Manager.Plugins).State);
        Assert.False(File.Exists(directory + ".constructed.txt"));
    }

    [Theory]
    [InlineData(Entry, "text")]
    [InlineData("broken.DLL", "text")]
    [InlineData("notes.txt", "contract")]
    [InlineData("notes.txt", "truncated")]
    [InlineData("notes.txt", "invalid-utf8")]
    public async Task TextDetectionDoesNotExemptCodeOrDamagedImages(string file, string content)
    {
        string source = Stage(Path.Combine(root, "source"));
        string contract = typeof(IMdaPlugin).Assembly.Location;
        byte[] bytes = content switch
        {
            "contract" => File.ReadAllBytes(contract),
            "truncated" => File.ReadAllBytes(contract)[..128],
            "invalid-utf8" => [.. "MZ"u8, 0xff],
            _ => "MZ-2026: legend"u8.ToArray()
        };
        File.WriteAllBytes(Path.Combine(source, file), bytes);
        string zip = Path.Combine(root, "sample.zip");
        ZipFile.CreateFromDirectory(source, zip);
        await using var service = Service(Path.GetDirectoryName(source));
        await service.InitializeAsync(Token);
        var scanned = Assert.Single(service.Manager.Plugins);
        Assert.Equal(PluginState.Incompatible, scanned.State);
        Assert.Contains("recompile", scanned.Diagnostic);
        Assert.False((await service.EnablePluginAsync(Id, Token)).Succeeded);
        var install = await service.ImportAsync(zip, Token);
        Assert.False(install.Succeeded);
        Assert.Contains("recompile", install.Diagnostic);
        Assert.False(Directory.Exists(Path.Combine(Packages, Id)));
        Assert.False(File.Exists(source + ".constructed.txt"));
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
            var name = change == "entry" ? Entry : "Yukiori.PluginFixture.PrivateDependency.dll";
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
        string copy = StageOfficial(Packages);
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
