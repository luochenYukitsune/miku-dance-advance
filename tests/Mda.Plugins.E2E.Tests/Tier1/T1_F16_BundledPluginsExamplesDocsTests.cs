// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Mda.App;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier1;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F16")]
public sealed class T1_F16_BundledPluginsExamplesDocsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T1_F16_01_VerifyBundledPluginsScriptPassesAllThreeBundledStylePlugins()
    {
        using var scope = new E2ETempScope();
        string repoRoot = RepoGateRunner.FindRepoRoot();
        string appDir = ResolveAppOutputDirectory(repoRoot);
        bool isSelfContained = File.Exists(Path.Combine(appDir, "System.Private.CoreLib.dll"));

        var (exitCode, stdout, stderr) = await RepoGateRunner.RunVerifyBundledPluginsAsync(
            appDir, skipRuntimeLoad: !isSelfContained, workDirectory: scope.Subdir("verify-work"), cancellationToken: Token);

        Assert.True(exitCode == 0, $"verify-bundled-plugins.ps1 failed for '{appDir}':\n{stdout}\n{stderr}");

        string[] expectedIds = ["mda.style.star-rail", "mda.style.wuthering-waves", "mda.style.endfield"];
        if (isSelfContained)
        {
            foreach (string id in expectedIds)
                Assert.Contains(id, stdout);
        }
        else
        {
            await using var manager = new PluginManager(
                new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
                [new(PluginCapabilities.RenderingStyles, typeof(IRenderingStyleProvider))]);
            Assert.True((await manager.RefreshAsync([Path.Combine(appDir, "plugins")], Token)).Succeeded);
            foreach (string id in expectedIds)
                Assert.True((await manager.EnableAsync(id, Token)).Succeeded, $"Failed to enable bundled plugin '{id}'.");
            Assert.Equal(3, manager.Extensions.GetExtensions<IRenderingStyleProvider>(PluginCapabilities.RenderingStyles).Count);
        }
    }

    [Fact]
    public async Task T1_F16_02_HelloPluginPublishesCleanlyWithoutContractsDuplicationAndExecutesCommand()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("plugins-root");
        string publishDir = scope.Subdir("plugins-root/mda.hello");
        await PublishExampleAsync("examples/Mda.HelloPlugin/Mda.HelloPlugin.csproj", publishDir, Token);

        Assert.True(File.Exists(Path.Combine(publishDir, "mda-plugin.json")));
        Assert.True(File.Exists(Path.Combine(publishDir, "Mda.HelloPlugin.dll")));
        Assert.False(File.Exists(Path.Combine(publishDir, "Yukiori.Plugins.Contracts.dll")));

        using var manifestDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(publishDir, "mda-plugin.json")));
        Assert.Equal(3, manifestDoc.RootElement.GetProperty("apiVersion").GetInt32());

        await using var manager = new PluginManager(
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            [new(PluginCapabilities.EditorCommands, typeof(IPluginCommand))]);
        Assert.True((await manager.RefreshAsync([pluginsRoot], Token)).Succeeded);
        var plugin = Assert.Single(manager.Plugins);
        Assert.True((await manager.EnableAsync(plugin.Id, Token)).Succeeded, plugin.Diagnostic);

        var cmd = Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands)).Value;
        var result = await cmd.ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null), Token);
        Assert.False(string.IsNullOrWhiteSpace(result.Message));
    }

    [Fact]
    public async Task T1_F16_03_CustomStylePluginPublishesCleanlyAndExposesValidApi2RenderingStyle()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("plugins-root");
        string publishDir = scope.Subdir("plugins-root/mda.style.custom-ink-cel");
        await PublishExampleAsync("examples/Mda.CustomStylePlugin/Mda.CustomStylePlugin.csproj", publishDir, Token);

        Assert.True(File.Exists(Path.Combine(publishDir, "mda-plugin.json")));
        Assert.False(File.Exists(Path.Combine(publishDir, "Yukiori.Plugins.Contracts.dll")));

        await using var manager = new PluginManager(
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            [new(PluginCapabilities.RenderingStyles, typeof(IRenderingStyleProvider))]);
        Assert.True((await manager.RefreshAsync([pluginsRoot], Token)).Succeeded);
        var plugin = Assert.Single(manager.Plugins);
        Assert.True((await manager.EnableAsync(plugin.Id, Token)).Succeeded, plugin.Diagnostic);

        var provider = Assert.Single(manager.Extensions.GetExtensions<IRenderingStyleProvider>(PluginCapabilities.RenderingStyles)).Value;
        var styles = provider.GetStyles();
        Assert.NotEmpty(styles);
        var style = styles.First();
        Assert.NotEmpty(Assert.IsAssignableFrom<IModernV2RenderingStyleDefinition>(style).GetV2ShaderModules());
        Assert.NotEqual(style.DisplayName.Resolve("zh-CN"), style.DisplayName.Resolve("ja"));
    }

    [Fact]
    public async Task T1_F16_04_ShowcasePluginPublishesAndRegistersMultiDomainExtensions()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("plugins-root");
        string publishDir = scope.Subdir("plugins-root/mda.examples.api2-showcase");
        await PublishExampleAsync("examples/Mda.ShowcasePlugin/Mda.ShowcasePlugin.csproj", publishDir, Token);

        Assert.True(File.Exists(Path.Combine(publishDir, "mda-plugin.json")));
        Assert.False(File.Exists(Path.Combine(publishDir, "Yukiori.Plugins.Contracts.dll")));
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(publishDir, "mda-plugin.json")));
        Assert.Equal(3, doc.RootElement.GetProperty("apiVersion").GetInt32());
        Assert.True(doc.RootElement.GetProperty("capabilities").GetArrayLength() >= 4);

        using var ws = new EditorProjectWorkspace();
        ws.PackageCacheDirectory = scope.Subdir("ws-cache");
        ws.PhysicsProviderFactory = () => new NoPhysicsProvider();

        await using var svc = new EditorPluginService(
            pluginsRoot,
            scope.FilePath("plugins-root/enabled.json"),
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            workspace: ws,
            settingsDirectory: scope.Subdir("settings"));
        await svc.InitializeAsync(Token);
        var enable = await svc.EnablePluginAsync("mda.examples.api2-showcase", Token);
        Assert.True(enable.Succeeded, enable.Diagnostic);
        Assert.NotEmpty(svc.Commands);
        Assert.NotEmpty(svc.MenuContributors);
        Assert.NotEmpty(svc.PanelProviders);
        Assert.NotEmpty(svc.PostProcessEffects);
        Assert.NotEmpty(svc.SkyEnvironments);
        Assert.NotEmpty(svc.Importers);
        Assert.NotEmpty(svc.Exporters);
        Assert.NotEmpty(svc.ExportFrameProcessors);
        Assert.NotEmpty(svc.ExportSinkProviders);
    }

    [Fact]
    public void T1_F16_05_DocsAndSourceIndexDocumentApi2AndMatchSourceTree()
    {
        string repoRoot = RepoGateRunner.FindRepoRoot();
        string docsPath = Path.Combine(repoRoot, "docs", "development", "plugins.md");
        string docs = File.ReadAllText(docsPath);

        Assert.Contains("apiVersion", docs);
        Assert.Contains("plugins/rendering-d3d12.html", docs);
        Assert.Contains("workspace.", docs);
        Assert.Contains("rendering.postprocess", docs);
        Assert.Contains("rendering.environment", docs);
        Assert.Contains("export.frame_processors", docs);
        Assert.Contains("editor.events", docs);

        string renderingDocsPath = Path.Combine(repoRoot, "docs", "development", "plugins", "rendering-d3d12.md");
        Assert.True(File.Exists(renderingDocsPath), $"Expected rendering docs at '{renderingDocsPath}'.");
        string renderingDocs = File.ReadAllText(renderingDocsPath);
        Assert.Contains("space2", renderingDocs);

        string indexPath = Path.Combine(repoRoot, "src", "SOURCE_INDEX.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(indexPath));
        var root = doc.RootElement;

        var coverage = root.GetProperty("coverage");
        Assert.Equal(0, coverage.GetProperty("missing").GetArrayLength());
        Assert.Equal(0, coverage.GetProperty("extra").GetArrayLength());

        var indexedFiles = new Dictionary<string, (long Bytes, string Sha256)>(StringComparer.Ordinal);
        foreach (var entry in root.GetProperty("files").EnumerateArray())
        {
            string rel = entry.GetProperty("path").GetString()!;
            long bytes = entry.GetProperty("bytes").GetInt64();
            string sha = entry.GetProperty("sha256").GetString()!;
            indexedFiles[rel] = (bytes, sha);
        }

        var diskFiles = EnumerateTrackedSourceFiles(repoRoot).ToHashSet(StringComparer.Ordinal);
        foreach (string rel in diskFiles)
        {
            Assert.True(indexedFiles.TryGetValue(rel, out var expected), $"SOURCE_INDEX.json is missing '{rel}'.");
            string fullPath = Path.Combine(repoRoot, rel.Replace('/', Path.DirectorySeparatorChar));
            var info = new FileInfo(fullPath);
            Assert.Equal(expected.Bytes, info.Length);
            using var stream = File.OpenRead(fullPath);
            string actualHash = Convert.ToHexStringLower(SHA256.HashData(stream));
            Assert.Equal(expected.Sha256, actualHash);
        }

        foreach (string indexed in indexedFiles.Keys)
            Assert.Contains(indexed, diskFiles);
    }

    internal static string ResolveAppOutputDirectory(string repoRoot)
    {
        var candidates = new List<string>();
        if (Environment.GetEnvironmentVariable("ModernCacheRoot") is { Length: > 0 } cacheRoot)
        {
            candidates.Add(Path.Combine(cacheRoot, "bin", "Mda.App", "Release", "net10.0"));
            candidates.Add(Path.Combine(cacheRoot, "bin", "Mda.App", "Debug", "net10.0"));
        }
        candidates.Add(AppContext.BaseDirectory);
        candidates.Add(Path.Combine(repoRoot, "src", "Mda.App", "bin", "Release", "net10.0"));
        candidates.Add(Path.GetFullPath(Path.Combine(repoRoot, "..", ".dev-cache", "modern-dotnet", "bin", "Mda.App", "Release", "net10.0")));

        foreach (string dir in candidates)
        {
            if (Directory.Exists(dir)
                && File.Exists(Path.Combine(dir, "Mda.App.runtimeconfig.json"))
                && Directory.Exists(Path.Combine(dir, "plugins")))
            {
                return dir;
            }
        }
        return AppContext.BaseDirectory;
    }

    private static IEnumerable<string> EnumerateTrackedSourceFiles(string repoRoot)
    {
        foreach (string top in new[] { "src", "tests", "tools", "examples" })
        {
            string topDir = Path.Combine(repoRoot, top);
            if (!Directory.Exists(topDir))
                continue;
            foreach (string file in Directory.EnumerateFiles(topDir, "*.*", SearchOption.AllDirectories))
            {
                string ext = Path.GetExtension(file);
                if (!string.Equals(ext, ".cs", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(ext, ".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                string rel = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
                if (rel.StartsWith("tools/perf/", StringComparison.OrdinalIgnoreCase)
                    || rel.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
                    || rel.Contains("/bin/", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                yield return rel;
            }
        }
    }

    private static async Task PublishExampleAsync(string relativeCsproj, string outputDir, CancellationToken token)
    {
        string repoRoot = RepoGateRunner.FindRepoRoot();
        string fullProj = Path.Combine(repoRoot, relativeCsproj);
        string args = $"publish \"{fullProj}\" -c Release --no-restore -p:RestoreLockedMode=false -o \"{outputDir}\"";
        var psi = new ProcessStartInfo("dotnet", args)
        {
            WorkingDirectory = repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi)!;
        string stdout = await proc.StandardOutput.ReadToEndAsync(token);
        string stderr = await proc.StandardError.ReadToEndAsync(token);
        await proc.WaitForExitAsync(token);
        Assert.True(proc.ExitCode == 0, $"dotnet publish failed for '{relativeCsproj}':\n{stdout}\n{stderr}");
    }
}
