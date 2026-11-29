using System.Text.Json.Nodes;
using Mmd.Modern.App;
using Mmd.Modern.PluginApi2.E2E.Tests.Harness;
using Mmd.Modern.PluginApi2.E2E.Tests.Tier1;
using Mmd.Modern.Plugins;
using Mmd.Modern.Plugins.Contracts;
using Xunit;

namespace Mmd.Modern.PluginApi2.E2E.Tests.Tier2;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F16")]
public sealed class T2_F16_BundledPluginsNegativeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void T2_F16_01_PublishedPluginsDirectoryContainsZeroPdbsAndZeroDuplicateContractsDlls()
    {
        string repoRoot = RepoGateRunner.FindRepoRoot();
        string pluginsDir = Path.Combine(AppContext.BaseDirectory, "plugins");
        if (!Directory.Exists(pluginsDir))
            pluginsDir = Path.Combine(T1_F16_BundledPluginsExamplesDocsTests.ResolveAppOutputDirectory(repoRoot), "plugins");

        Assert.True(Directory.Exists(pluginsDir), $"Expected plugins directory at '{pluginsDir}'.");
        Assert.Empty(Directory.EnumerateFiles(pluginsDir, "*.pdb", SearchOption.AllDirectories));
        Assert.Empty(Directory.EnumerateFiles(pluginsDir, "Mmd.Modern.Plugins.Contracts.dll", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task T2_F16_02_VerifyBundledPluginsRejectsDowngradedApiVersion1Manifest()
    {
        using var scope = new E2ETempScope();
        string stagedApp = scope.Subdir("staged-app");
        string repoRoot = RepoGateRunner.FindRepoRoot();
        string sourceApp = T1_F16_BundledPluginsExamplesDocsTests.ResolveAppOutputDirectory(repoRoot);

        foreach (string file in Directory.EnumerateFiles(sourceApp, "*", SearchOption.TopDirectoryOnly))
            File.Copy(file, Path.Combine(stagedApp, Path.GetFileName(file)));

        string srcPlugins = Path.Combine(sourceApp, "plugins");
        string dstPlugins = Path.Combine(stagedApp, "plugins");
        foreach (string dir in Directory.EnumerateDirectories(srcPlugins))
        {
            string targetDir = Path.Combine(dstPlugins, Path.GetFileName(dir));
            Directory.CreateDirectory(targetDir);
            foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(dir, file);
                string dst = Path.Combine(targetDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(file, dst);
            }
        }

        string endfieldManifest = Path.Combine(dstPlugins, "mda.style.endfield", "mda-plugin.json");
        Assert.True(File.Exists(endfieldManifest), $"Expected manifest at '{endfieldManifest}'.");
        var node = JsonNode.Parse(File.ReadAllText(endfieldManifest))!.AsObject();
        node["apiVersion"] = 1;
        File.WriteAllText(endfieldManifest, node.ToJsonString());

        var (exitCode, stdout, stderr) = await RepoGateRunner.RunVerifyBundledPluginsAsync(
            stagedApp, skipRuntimeLoad: true, workDirectory: scope.Subdir("work"), cancellationToken: Token);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("endfield", stdout + stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task T2_F16_03_DisablingOneBundledPluginPersistsAcrossHostRestartWhileOthersAutoEnable()
    {
        using var scope = new E2ETempScope();
        string userPlugins = scope.Subdir("user-plugins");
        string prefsPath = Path.Combine(userPlugins, "enabled.json");
        string bundledRoot = Path.Combine(AppContext.BaseDirectory, "plugins");

        await using (var svc1 = new EditorPluginService(
            userPlugins, prefsPath, new PluginHostInfo(new Version(0, 2, 0), 2, "en"),
            [bundledRoot], EditorPluginService.BundledDefaultPluginIds))
        {
            await svc1.InitializeAsync(Token);
            Assert.True((await svc1.DisablePluginAsync("mda.style.endfield", Token)).Succeeded);
        }

        await using (var svc2 = new EditorPluginService(
            userPlugins, prefsPath, new PluginHostInfo(new Version(0, 2, 0), 2, "en"),
            [bundledRoot], EditorPluginService.BundledDefaultPluginIds))
        {
            await svc2.InitializeAsync(Token);
            Assert.Equal(PluginState.Disabled, svc2.Manager.Plugins.Single(p => p.Id == "mda.style.endfield").State);
            Assert.Equal(PluginState.Active, svc2.Manager.Plugins.Single(p => p.Id == "mda.style.genshin").State);
            Assert.Equal(PluginState.Active, svc2.Manager.Plugins.Single(p => p.Id == "mda.style.star-rail").State);
            Assert.Equal(PluginState.Active, svc2.Manager.Plugins.Single(p => p.Id == "mda.style.wuthering-waves").State);
        }
    }

    [Fact]
    public async Task T2_F16_04_ReimportingAlreadyInstalledHelloPluginZipFailsWithDuplicateDiagnostic()
    {
        using var scope = new E2ETempScope();
        string installDir = scope.Subdir("plugins");
        string srcDir = scope.Subdir("hello-src");

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            srcDir,
            new PluginManifestSpec
            {
                Id = "mda.hello",
                Name = "Hello",
                EntryAssembly = "Mda.HelloPlugin.dll",
                EntryType = "Mda.HelloPlugin.HelloPlugin"
            },
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Mmd.Modern.Plugins.Contracts;
            namespace Mda.HelloPlugin;
            public sealed class HelloPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext c, CancellationToken ct) => ValueTask.CompletedTask;
                public ValueTask StopAsync(CancellationToken ct) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
            """,
            cancellationToken: Token);

        string zipPath = PluginPackageBuilder.CreateZipFromDirectory(srcDir, scope.FilePath("hello.zip"));
        Assert.True((await PluginPackageInstaller.InstallAsync(zipPath, installDir, Token)).Succeeded);

        var second = await PluginPackageInstaller.InstallAsync(zipPath, installDir, Token);
        Assert.False(second.Succeeded);
        Assert.Contains("mda.hello", second.Diagnostic ?? string.Empty);
    }

    [Fact]
    public async Task T2_F16_05_Api2ShowcasePluginWithOmittedOptionalCapabilityDegradesGracefully()
    {
        using var scope = new E2ETempScope();
        string stagedShowcase = Path.Combine(AppContext.BaseDirectory, "ExampleShowcasePlugins", "mda.examples.api2-showcase");
        Assert.True(Directory.Exists(stagedShowcase), $"Expected staged showcase plugin at '{stagedShowcase}'.");

        string pluginsRoot = scope.Subdir("plugins");
        string staged = scope.Subdir("plugins/mda.examples.api2-showcase");
        foreach (string file in Directory.EnumerateFiles(stagedShowcase, "*", SearchOption.TopDirectoryOnly))
            File.Copy(file, Path.Combine(staged, Path.GetFileName(file)), overwrite: true);

        string manifestPath = Path.Combine(staged, "mda-plugin.json");
        var node = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        var caps = node["capabilities"]!.AsArray();
        for (int i = caps.Count - 1; i >= 0; i--)
        {
            if (string.Equals(caps[i]?.GetValue<string>(), PluginCapabilities.EditorUi, StringComparison.Ordinal))
                caps.RemoveAt(i);
        }
        File.WriteAllText(manifestPath, node.ToJsonString());

        using var ws = new EditorProjectWorkspace();
        ws.PackageCacheDirectory = scope.Subdir("ws-cache");
        ws.PhysicsProviderFactory = () => new NoPhysicsProvider();

        await using var svc = new EditorPluginService(
            pluginsRoot,
            scope.FilePath("plugins/enabled.json"),
            new PluginHostInfo(new Version(0, 2, 0), 2, "en"),
            workspace: ws,
            settingsDirectory: scope.Subdir("settings"));
        await svc.InitializeAsync(Token);
        var plugin = Assert.Single(svc.Manager.Plugins);
        var enable = await svc.EnablePluginAsync(plugin.Id, Token);
        Assert.True(enable.Succeeded, enable.Diagnostic);
        Assert.Equal(PluginState.Active, svc.Manager.Plugins.Single().State);
    }
}
