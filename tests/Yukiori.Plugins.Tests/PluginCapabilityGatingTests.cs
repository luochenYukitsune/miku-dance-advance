// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Runtime.CompilerServices;
using System.Text.Json;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Yukiori.Plugins.Tests;

public sealed class PluginCapabilityGatingTests
{
    [Fact(Timeout = 15_000)]
    public async Task Scoped_services_enforce_declared_capabilities_and_dispose_after_disable()
    {
        var workspace = new GatingWorkspace();
        workspace.AddPlugin("probe", "Yukiori.PluginFixture.CapabilityProbePlugin",
            [PluginCapabilities.EditorCommands, PluginCapabilities.StorageSettings]);

        var logs = new List<PluginLogEntry>();
        var settingsStore = new PluginSettingsStore(Path.Combine(workspace.Root, "settings"));
        await using var eventBus = new PluginEventBus();

        await using var manager = new PluginManager(
            new PluginHostInfo(new Version(0, 1, 22), 3, "zh-CN"),
            [
                new PluginCapability(PluginCapabilities.EditorCommands, typeof(IPluginCommand)),
                new PluginCapability(PluginCapabilities.StorageSettings),
                new PluginCapability(PluginCapabilities.EditorEvents)
            ],
            [
                new PluginServiceRegistration(
                    typeof(IPluginSettingsStorage),
                    [PluginCapabilities.StorageSettings],
                    scope => settingsStore.CreateScopedStorage(scope.PluginId)),
                new PluginServiceRegistration(
                    typeof(IPluginEventBus),
                    [PluginCapabilities.EditorEvents],
                    scope => eventBus.CreateScope(scope.PluginId))
            ],
            entry => logs.Add(entry));

        Assert.True((await manager.RefreshAsync([workspace.Root], TestContext.Current.CancellationToken)).Succeeded);
        var enable = await manager.EnableAsync("probe", TestContext.Current.CancellationToken);
        Assert.True(enable.Succeeded, enable.Diagnostic);

        var cmd = Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands)).Value;

        // Capability check summary.
        var summary = await cmd.ExecuteAsync(Ctx("summary"), TestContext.Current.CancellationToken);
        Assert.Equal("cmd=True|settings=True|events=False", summary.Message);

        // Positive service access for declared storage.settings.
        Assert.Equal("settings-ok", (await cmd.ExecuteAsync(Ctx("get-settings"), TestContext.Current.CancellationToken)).Message);
        Assert.Equal("try-settings=True:True", (await cmd.ExecuteAsync(Ctx("try-settings"), TestContext.Current.CancellationToken)).Message);
        Assert.Equal("{\"ok\":true}", (await cmd.ExecuteAsync(Ctx("write-settings"), TestContext.Current.CancellationToken)).Message);
        Assert.True(File.Exists(Path.Combine(workspace.Root, "settings", "probe.json")));

        // Negative service access for undeclared editor.events.
        Assert.Equal("try-events=False:False", (await cmd.ExecuteAsync(Ctx("try-events"), TestContext.Current.CancellationToken)).Message);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await cmd.ExecuteAsync(Ctx("get-events"), TestContext.Current.CancellationToken));

        // Diagnostic log recorded text entry.
        Assert.Contains(logs, l => l.PluginId == "probe" && l.Level == PluginLogLevel.Info);

        // After DisableAsync, retained IPluginServiceRegistry must throw ObjectDisposedException.
        Assert.True((await manager.DisableAsync("probe", TestContext.Current.CancellationToken)).Succeeded);
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await cmd.ExecuteAsync(Ctx("summary"), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await cmd.ExecuteAsync(Ctx("get-settings"), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await cmd.ExecuteAsync(Ctx("try-settings"), TestContext.Current.CancellationToken));
    }

    [Fact(Timeout = 15_000)]
    public async Task RegisterExtension_on_service_only_capability_fails_activation()
    {
        var workspace = new GatingWorkspace();
        workspace.AddPlugin("bad-ext", "Yukiori.PluginFixture.InvalidServiceExtensionPlugin",
            [PluginCapabilities.EditorCommands, PluginCapabilities.StorageSettings]);

        await using var manager = new PluginManager(
            new PluginHostInfo(new Version(0, 1, 22), 3, "zh-CN"),
            [
                new PluginCapability(PluginCapabilities.EditorCommands, typeof(IPluginCommand)),
                new PluginCapability(PluginCapabilities.StorageSettings)
            ]);

        Assert.True((await manager.RefreshAsync([workspace.Root], TestContext.Current.CancellationToken)).Succeeded);
        var result = await manager.EnableAsync("bad-ext", TestContext.Current.CancellationToken);
        Assert.False(result.Succeeded);
        Assert.Contains("host service capability", result.Diagnostic, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(PluginState.Failed, Assert.Single(manager.Plugins).State);
    }

    [Fact(Timeout = 15_000)]
    public async Task GetService_for_unregistered_canonical_service_still_throws_UnauthorizedAccessException_when_capability_missing()
    {
        var workspace = new GatingWorkspace();
        workspace.AddPlugin("no-events", "Yukiori.PluginFixture.CapabilityProbePlugin",
            [PluginCapabilities.EditorCommands]);

        // Manager constructed with 2-arg ctor (no service factories registered).
        await using var manager = new PluginManager(
            new PluginHostInfo(new Version(0, 1, 22), 3, "zh-CN"),
            [new PluginCapability(PluginCapabilities.EditorCommands, typeof(IPluginCommand))]);

        Assert.True((await manager.RefreshAsync([workspace.Root], TestContext.Current.CancellationToken)).Succeeded);
        Assert.True((await manager.EnableAsync("no-events", TestContext.Current.CancellationToken)).Succeeded);

        var cmd = Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands)).Value;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await cmd.ExecuteAsync(Ctx("get-events"), TestContext.Current.CancellationToken));
    }

    [Fact(Timeout = 15_000)]
    public async Task TryGetService_and_GetService_enforce_CanonicalServiceRequirements_even_when_host_registers_with_weaker_capabilities()
    {
        var workspace = new GatingWorkspace();
        workspace.AddPlugin("weak-cap", "Yukiori.PluginFixture.CapabilityProbePlugin",
            [PluginCapabilities.EditorCommands]);

        var settingsStore = new PluginSettingsStore(Path.Combine(workspace.Root, "settings"));

        // Deliberately misconfigured host registration: requires only editor.commands for IPluginSettingsStorage.
        await using var manager = new PluginManager(
            new PluginHostInfo(new Version(0, 1, 22), 3, "zh-CN"),
            [
                new PluginCapability(PluginCapabilities.EditorCommands, typeof(IPluginCommand)),
                new PluginCapability(PluginCapabilities.StorageSettings)
            ],
            [
                new PluginServiceRegistration(
                    typeof(IPluginSettingsStorage),
                    [PluginCapabilities.EditorCommands],
                    scope => settingsStore.CreateScopedStorage(scope.PluginId))
            ]);

        Assert.True((await manager.RefreshAsync([workspace.Root], TestContext.Current.CancellationToken)).Succeeded);
        Assert.True((await manager.EnableAsync("weak-cap", TestContext.Current.CancellationToken)).Succeeded);

        var cmd = Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands)).Value;
        var tryResult = await cmd.ExecuteAsync(Ctx("try-settings"), TestContext.Current.CancellationToken);
        Assert.Equal("try-settings=False:False", tryResult.Message);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await cmd.ExecuteAsync(Ctx("get-settings"), TestContext.Current.CancellationToken));
    }

    private static PluginCommandContext Ctx(string action) => new(
        "en",
        WorkspaceSelectionSummary.Empty,
        null,
        new Dictionary<string, string> { ["action"] = action });

    private sealed class GatingWorkspace
    {
        public GatingWorkspace([CallerMemberName] string testName = "")
        {
            Root = Path.Combine(Path.GetTempPath(), "MDA", "Tests", "Plugins", $"{testName}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public string AddPlugin(string id, string entryType, string[] capabilities)
        {
            var source = Path.Combine(AppContext.BaseDirectory, "PluginFixtures");
            var dir = Path.Combine(Root, id);
            Directory.CreateDirectory(dir);
            foreach (var file in Directory.EnumerateFiles(source))
                File.Copy(file, Path.Combine(dir, Path.GetFileName(file)));
            File.WriteAllText(Path.Combine(dir, "mda-plugin.json"), JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                id,
                name = id,
                version = "1.0.0",
                entryAssembly = "Yukiori.PluginFixture.dll",
                entryType,
                apiVersion = 3,
                minimumHostVersion = "0.1.0",
                dependencies = Array.Empty<object>(),
                capabilities
            }));
            return dir;
        }
    }
}
