// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yukiori.Application;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier2;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F03")]
public sealed class T2_F03_SettingsAndStorageNegativeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T2_F03_01_OversizeSettingsWriteIsRejectedAndPreservesPriorValidFile()
    {
        using var scope = new E2ETempScope();
        string settingsDir = scope.Subdir("Plugins/settings");
        var store = new PluginSettingsStore(settingsDir, maxSettingsBytes: 4096);
        var scoped = store.CreateScopedStorage("e2e.cap-limit");

        string valid1Kb = $"{{\"data\":\"{new string('a', 1000)}\"}}";
        await scoped.WriteRawJsonAsync(valid1Kb, Token);

        string oversize = $"{{\"data\":\"{new string('b', 8192)}\"}}";
        await Assert.ThrowsAsync<InvalidDataException>(() => scoped.WriteRawJsonAsync(oversize, Token));

        Assert.Equal(valid1Kb, await scoped.ReadRawJsonAsync(Token));
        Assert.Empty(Directory.GetFiles(settingsDir, "*.tmp"));
    }

    [Fact]
    public async Task T2_F03_02_CorruptedSettingsJsonFailsGracefullyWithoutCrashingOtherPlugins()
    {
        using var scope = new E2ETempScope();
        string settingsDir = scope.Subdir("Plugins/settings");
        var store = new PluginSettingsStore(settingsDir);

        File.WriteAllText(Path.Combine(settingsDir, "e2e.corrupt.json"), "{\"broken\": [1, 2, ");
        var badScoped = store.CreateScopedStorage("e2e.corrupt");
        var goodScoped = store.CreateScopedStorage("e2e.healthy");

        await Assert.ThrowsAsync<InvalidDataException>(() => badScoped.ReadRawJsonAsync(Token));
        await goodScoped.WriteRawJsonAsync("{\"ok\":true}", Token);
        Assert.Equal("{\"ok\":true}", await goodScoped.ReadRawJsonAsync(Token));
    }

    [Fact]
    public async Task T2_F03_03_SettingsUnauthorizedWithoutCapabilityAndProjectStorageLocksPluginNamespace()
    {
        using var scope = new E2ETempScope();
        string root = scope.Subdir("plugins");
        string settingsDir = scope.Subdir("Plugins/settings");
        string pluginDir = Path.Combine(root, "e2e.ns-lock");

        const string source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2E.NsLock;
            public sealed class NsLockPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    bool settingsDenied = false;
                    try { context.Services.GetService<IPluginSettingsStorage>(); }
                    catch (UnauthorizedAccessException) { settingsDenied = true; }
                    if (!settingsDenied)
                        throw new InvalidOperationException("storage.settings access should throw UnauthorizedAccessException.");

                    _ = context.Services.GetService<IPluginProjectStorage>();
                    return ValueTask.CompletedTask;
                }
                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "e2e.ns-lock",
                Name = "Namespace Lock",
                EntryAssembly = "E2E.NsLock.dll",
                EntryType = "E2E.NsLock.NsLockPlugin",
                Capabilities = [PluginCapabilities.StorageProject]
            },
            source,
            cancellationToken: Token);

        var settingsStore = new PluginSettingsStore(settingsDir);
        var projectBackend = new InMemoryPluginProjectStorageBackend();

        await using var manager = new PluginManager(
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            [new(PluginCapabilities.StorageSettings), new(PluginCapabilities.StorageProject)],
            [
                new(typeof(IPluginSettingsStorage), [PluginCapabilities.StorageSettings], s => settingsStore.CreateScopedStorage(s.PluginId)),
                new(typeof(IPluginProjectStorage), [PluginCapabilities.StorageProject], s => new ScopedPluginProjectStorage(projectBackend, s.PluginId))
            ]);
        Assert.True((await manager.RefreshAsync([root], Token)).Succeeded);
        Assert.True((await manager.EnableAsync("e2e.ns-lock", Token)).Succeeded);

        using var scopedProj = new ScopedPluginProjectStorage(projectBackend, "e2e.ns-lock");
        // Attempt to escape into host namespace or another plugin's namespace via relative segment/traversal.
        await Assert.ThrowsAsync<InvalidDataException>(() => scopedProj.WriteExtensionJsonAsync("../org.mda.sky-environment", "{}", false, Token));
        await Assert.ThrowsAsync<InvalidDataException>(() => scopedProj.WriteResourceAsync("../other/secret.bin", new byte[] { 1 }, false, Token));

        // Even if key looks like "other.key", ScopedPluginProjectStorage locks it strictly under "plugin.e2e.ns-lock.*".
        await scopedProj.WriteExtensionJsonAsync("state", "{\"x\":1}", false, Token);
        Assert.Contains("plugin.e2e.ns-lock.state", projectBackend.ExtensionsSnapshot.Keys);
        Assert.DoesNotContain("org.mda.sky-environment", projectBackend.ExtensionsSnapshot.Keys);
        Assert.DoesNotContain("plugin.other.key", projectBackend.ExtensionsSnapshot.Keys);
    }

    [Fact]
    public void T2_F03_04_PmaSaveRejectsPathEscapeAndOversizeAdditionalResourcesWithoutLeavingOutput()
    {
        using var scope = new E2ETempScope();
        using var session = SyntheticAssetBuilders.CreateSceneProjectSession(scope.Subdir("scene"), out _, out _, cancellationToken: Token);

        string escapeOut = scope.FilePath("out/escape.pma");
        Assert.Throws<InvalidDataException>(() => PmaProjectStore.Save(
            escapeOut,
            session,
            new PmaSaveOptions
            {
                CacheDirectory = scope.Subdir("cache-1"),
                AdditionalResources = new Dictionary<string, ReadOnlyMemory<byte>>
                {
                    ["../escape.bin"] = new byte[] { 1, 2, 3 }
                }
            },
            Token));
        Assert.False(File.Exists(escapeOut));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(escapeOut)!, "*.tmp"));

        string budgetOut = scope.FilePath("out/budget.pma");
        Assert.Throws<InvalidDataException>(() => PmaProjectStore.Save(
            budgetOut,
            session,
            new PmaSaveOptions
            {
                CacheDirectory = scope.Subdir("cache-2"),
                ValidationOptions = new PmaLoadOptions { MaxEntryBytes = 64, MaxExpandedBytes = 1024 },
                AdditionalResources = new Dictionary<string, ReadOnlyMemory<byte>>
                {
                    ["render-resources/plugins/e2e/oversize.bin"] = new byte[256]
                }
            },
            Token));
        Assert.False(File.Exists(budgetOut));
    }

    [Fact]
    public void T2_F03_05_PmaLoadExplicitlyRejectsNonEmptyRequiredExtensions()
    {
        using var scope = new E2ETempScope();
        using var session = SyntheticAssetBuilders.CreateSceneProjectSession(scope.Subdir("scene"), out _, out _, cancellationToken: Token);

        string pmaPath = scope.FilePath("out/req.pma");
        PmaProjectStore.Save(pmaPath, session, new PmaSaveOptions { CacheDirectory = scope.Subdir("save-cache") }, Token);

        using (var zip = ZipFile.Open(pmaPath, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry("manifest.json")!;
            JsonNode node;
            using (var sr = new StreamReader(entry.Open()))
                node = JsonNode.Parse(sr.ReadToEnd())!;
            node["requiredExtensions"] = new JsonArray("plugin.unknown");
            entry.Delete();
            using var sw = new StreamWriter(zip.CreateEntry("manifest.json").Open());
            sw.Write(node.ToJsonString());
        }

        Assert.Throws<NotSupportedException>(() => PmaProjectStore.Load(
            pmaPath,
            scope.Subdir("load-cache"),
            SyntheticAssetBuilders.LoadModelAsset,
            new NoPhysicsProvider(),
            cancellationToken: Token));
    }
}
