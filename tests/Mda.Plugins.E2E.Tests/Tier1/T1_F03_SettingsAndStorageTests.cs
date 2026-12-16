// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;
using Yukiori.Application;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier1;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F03")]
public sealed class T1_F03_SettingsAndStorageTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T1_F03_01_PluginSettingsPersistAcrossHostRestartsAsValidUtf8Json()
    {
        using var scope = new E2ETempScope();
        string pluginRoot = scope.Subdir("plugins");
        string settingsDir = scope.Subdir("Plugins/settings");
        string pluginDir = Path.Combine(pluginRoot, "e2e.settings-rt");

        const string source = """
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2E.SettingsRt;

            public sealed record PluginConfig(string Theme, int Quality, bool Enabled);

            public sealed class SettingsCommand : IPluginCommand
            {
                private readonly IPluginSettingsStorage _storage;
                public SettingsCommand(IPluginSettingsStorage storage) => _storage = storage;
                public LocalizedText Title => LocalizedText.From("ReadOrWrite");
                public LocalizedText? Description => null;

                public async ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
                {
                    var existing = await _storage.ReadAsync<PluginConfig>(cancellationToken);
                    if (existing is null)
                    {
                        await _storage.WriteAsync(new PluginConfig("cel-warm", 3, true), cancellationToken);
                        return new PluginCommandResult("written");
                    }
                    return new PluginCommandResult($"{existing.Theme}:{existing.Quality}:{existing.Enabled}");
                }
            }

            public sealed class SettingsPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    var storage = context.Services.GetService<IPluginSettingsStorage>();
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "settings-cmd", new SettingsCommand(storage));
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
                Id = "e2e.settings-rt",
                Name = "Settings RoundTrip",
                EntryAssembly = "E2E.SettingsRt.dll",
                EntryType = "E2E.SettingsRt.SettingsPlugin",
                Capabilities = [PluginCapabilities.EditorCommands, PluginCapabilities.StorageSettings]
            },
            source,
            cancellationToken: Token);

        var store = new PluginSettingsStore(settingsDir);
        PluginCapability[] caps = [new(PluginCapabilities.EditorCommands, typeof(IPluginCommand)), new(PluginCapabilities.StorageSettings)];
        PluginServiceRegistration[] regs =
        [
            new(typeof(IPluginSettingsStorage), [PluginCapabilities.StorageSettings], s => store.CreateScopedStorage(s.PluginId))
        ];

        await using (var manager1 = new PluginManager(new PluginHostInfo(new Version(0, 2, 0), 3, "en"), caps, regs))
        {
            Assert.True((await manager1.RefreshAsync([pluginRoot], Token)).Succeeded);
            Assert.True((await manager1.EnableAsync("e2e.settings-rt", Token)).Succeeded);
            var cmd1 = Assert.Single(manager1.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands)).Value;
            var res1 = await cmd1.ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null), Token);
            Assert.Equal("written", res1.Message);
        }

        string diskPath = Path.Combine(settingsDir, "e2e.settings-rt.json");
        Assert.True(File.Exists(diskPath));
        using (var doc = JsonDocument.Parse(File.ReadAllText(diskPath)))
        {
            Assert.Equal("cel-warm", doc.RootElement.GetProperty("theme").GetString());
            Assert.Equal(3, doc.RootElement.GetProperty("quality").GetInt32());
        }

        var store2 = new PluginSettingsStore(settingsDir);
        PluginServiceRegistration[] regs2 =
        [
            new(typeof(IPluginSettingsStorage), [PluginCapabilities.StorageSettings], s => store2.CreateScopedStorage(s.PluginId))
        ];
        await using (var manager2 = new PluginManager(new PluginHostInfo(new Version(0, 2, 0), 3, "en"), caps, regs2))
        {
            Assert.True((await manager2.RefreshAsync([pluginRoot], Token)).Succeeded);
            Assert.True((await manager2.EnableAsync("e2e.settings-rt", Token)).Succeeded);
            var cmd2 = Assert.Single(manager2.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands)).Value;
            var res2 = await cmd2.ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null), Token);
            Assert.Equal("cel-warm:3:True", res2.Message);
        }
    }

    [Fact]
    public async Task T1_F03_02_SequentialSettingsUpdatesLeaveLatestValidJsonAndZeroTempFiles()
    {
        using var scope = new E2ETempScope();
        string settingsDir = scope.Subdir("Plugins/settings");
        var store = new PluginSettingsStore(settingsDir);
        var scoped = store.CreateScopedStorage("e2e.seq-settings");

        for (int i = 1; i <= 20; i++)
            await scoped.WriteRawJsonAsync($"{{\"revision\":{i},\"label\":\"v{i}\"}}", Token);

        string diskPath = Path.Combine(settingsDir, "e2e.seq-settings.json");
        Assert.True(File.Exists(diskPath));
        using var doc = JsonDocument.Parse(File.ReadAllText(diskPath));
        Assert.Equal(20, doc.RootElement.GetProperty("revision").GetInt32());
        Assert.Equal("v20", doc.RootElement.GetProperty("label").GetString());
        Assert.Empty(Directory.GetFiles(settingsDir, "*.tmp"));
    }

    [Fact]
    public async Task T1_F03_03_PluginProjectStorageWritesOptionalExtensionWithoutRequiredExtensions()
    {
        using var scope = new E2ETempScope();
        var backend = new InMemoryPluginProjectStorageBackend();
        using var storage = new ScopedPluginProjectStorage(backend, "e2e.my-ext");

        await storage.WriteExtensionJsonAsync("config", "{\"mode\":\"stylized\",\"strength\":0.85}", isModernExclusive: false, Token);

        using var session = SyntheticAssetBuilders.CreateSceneProjectSession(scope.Subdir("scene"), out _, out _, cancellationToken: Token);
        var extDict = backend.ExtensionsSnapshot.ToDictionary(
            static p => p.Key,
            static p => JsonDocument.Parse(p.Value).RootElement.Clone(),
            StringComparer.Ordinal);

        string pmaPath = scope.FilePath("out/with-plugin-ext.pma");
        PmaProjectStore.Save(
            pmaPath,
            session,
            new PmaSaveOptions
            {
                CacheDirectory = scope.Subdir("save-cache"),
                OptionalExtensions = extDict
            },
            Token);

        Assert.Empty(SyntheticAssetBuilders.GetRequiredExtensions(pmaPath));
        Assert.Contains("plugin.e2e.my-ext.config", SyntheticAssetBuilders.GetOptionalExtensionKeys(pmaPath));

        using var loaded = PmaProjectStore.Load(
            pmaPath,
            scope.Subdir("load-cache"),
            SyntheticAssetBuilders.LoadModelAsset,
            new NoPhysicsProvider(),
            cancellationToken: Token);

        var loadedBackend = new InMemoryPluginProjectStorageBackend();
        foreach (var pair in loaded.OptionalExtensions)
            await loadedBackend.WriteOptionalExtensionJsonAsync(pair.Key, pair.Value.GetRawText(), Token);
        using var reloadedStorage = new ScopedPluginProjectStorage(loadedBackend, "e2e.my-ext");
        string? reloadedJson = await reloadedStorage.ReadExtensionJsonAsync("config", Token);
        Assert.NotNull(reloadedJson);
        using var parsed = JsonDocument.Parse(reloadedJson);
        Assert.Equal("stylized", parsed.RootElement.GetProperty("mode").GetString());
        Assert.Equal(0.85, parsed.RootElement.GetProperty("strength").GetDouble(), 4);
    }

    [Fact]
    public async Task T1_F03_04_IdenticalProjectStorageBlobsDeduplicateBySha256AndReadBackIdentically()
    {
        using var scope = new E2ETempScope();
        var backend = new InMemoryPluginProjectStorageBackend();
        using var storage = new ScopedPluginProjectStorage(backend, "e2e.blob-dedup");
        byte[] payload = [0x12, 0x34, 0x56, 0x78, 0x9A, 0xBC, 0xDE, 0xF0];

        await storage.WriteResourceAsync("lut/primary.bin", payload, isModernExclusive: false, Token);
        await storage.WriteResourceAsync("lut/mirror.bin", payload, isModernExclusive: false, Token);

        using var session = SyntheticAssetBuilders.CreateSceneProjectSession(scope.Subdir("scene"), out _, out _, cancellationToken: Token);
        var resources = backend.ResourcesSnapshot.ToDictionary(
            static p => p.Key,
            static p => (ReadOnlyMemory<byte>)p.Value,
            StringComparer.Ordinal);

        string pmaPath = scope.FilePath("out/blob-dedup.pma");
        PmaProjectStore.Save(
            pmaPath,
            session,
            new PmaSaveOptions
            {
                CacheDirectory = scope.Subdir("save-cache"),
                AdditionalResources = resources
            },
            Token);

        var files = SyntheticAssetBuilders.GetPackagedFiles(pmaPath)
            .Where(static f => f.Path.StartsWith("render-resources/plugins/e2e.blob-dedup/", StringComparison.Ordinal))
            .ToArray();
        Assert.Equal(2, files.Length);
        Assert.Equal(files[0].Sha256, files[1].Sha256);

        using var loaded = PmaProjectStore.Load(
            pmaPath,
            scope.Subdir("load-cache"),
            SyntheticAssetBuilders.LoadModelAsset,
            new NoPhysicsProvider(),
            cancellationToken: Token);

        Assert.Equal(payload, loaded.ReadResource("render-resources/plugins/e2e.blob-dedup/lut/primary.bin"));
        Assert.Equal(payload, loaded.ReadResource("render-resources/plugins/e2e.blob-dedup/lut/mirror.bin"));
    }

    [Fact]
    public async Task T1_F03_05_ModernExclusivePluginExtensionAndResourceArchiveAndRestoreAcrossPmaPmcConversion()
    {
        using var scope = new E2ETempScope();
        var backend = new InMemoryPluginProjectStorageBackend();
        using var storage = new ScopedPluginProjectStorage(backend, "e2e.conv");
        byte[] modernBlob = [7, 14, 21, 28, 35];

        await storage.WriteExtensionJsonAsync("modern", "{\"pipeline\":\"d3d12\",\"pass\":2}", isModernExclusive: true, Token);
        await storage.WriteResourceAsync("data/lut.bin", modernBlob, isModernExclusive: true, Token);

        using var session = SyntheticAssetBuilders.CreateSceneProjectSession(scope.Subdir("scene"), out _, out _, includeNativeLights: false, cancellationToken: Token);
        string pmaPath = scope.FilePath("conv/source.pma");
        PmaProjectStore.Save(
            pmaPath,
            session,
            new PmaSaveOptions
            {
                CacheDirectory = scope.Subdir("save-pma"),
                OptionalExtensions = backend.ExtensionsSnapshot.ToDictionary(p => p.Key, p => JsonDocument.Parse(p.Value).RootElement.Clone()),
                AdditionalResources = backend.ResourcesSnapshot.ToDictionary(p => p.Key, p => (ReadOnlyMemory<byte>)p.Value)
            },
            Token);

        string pmcPath = scope.FilePath("conv/intermediate.pmc");
        var toPmc = PmaProjectStore.ConvertPackage(pmaPath, pmcPath, scope.Subdir("conv-to-pmc"), Token);
        Assert.Contains("plugin.e2e.conv.modern", toPmc.OmittedExtensions);

        string[] pmcKeys = SyntheticAssetBuilders.GetOptionalExtensionKeys(pmcPath);
        Assert.DoesNotContain("plugin.e2e.conv.modern", pmcKeys);
        Assert.Contains(PmaProjectStore.ConversionExtensionName, pmcKeys);

        string restoredPmaPath = scope.FilePath("conv/restored.pma");
        var toPma = PmaProjectStore.ConvertPackage(pmcPath, restoredPmaPath, scope.Subdir("conv-to-pma"), Token);
        Assert.True(toPma.RestoredArchive);

        JsonElement? restoredExt = SyntheticAssetBuilders.TryGetOptionalExtension(restoredPmaPath, "plugin.e2e.conv.modern");
        Assert.NotNull(restoredExt);
        Assert.Equal("d3d12", restoredExt.Value.GetProperty("pipeline").GetString());
        Assert.Equal(modernBlob, SyntheticAssetBuilders.ReadPackagedBlob(restoredPmaPath, "render-resources/plugins/_modern/e2e.conv/data/lut.bin"));
    }
}
