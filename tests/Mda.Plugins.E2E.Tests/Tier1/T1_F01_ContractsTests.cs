// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Reflection;
using System.Text.RegularExpressions;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier1;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F01")]
public sealed partial class T1_F01_ContractsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [GeneratedRegex("^[a-z][a-z0-9._-]*$")]
    private static partial Regex CapabilityFormatRegex();

    private static PluginCapability[] CreateStandardCapabilities() =>
    [
        new(PluginCapabilities.WorkspaceRead),
        new(PluginCapabilities.WorkspaceScene),
        new(PluginCapabilities.WorkspaceMaterials),
        new(PluginCapabilities.WorkspaceAnimation),
        new(PluginCapabilities.WorkspaceLighting),
        new(PluginCapabilities.WorkspaceSettings),
        new(PluginCapabilities.EditorCommands, typeof(IPluginCommand)),
        new(PluginCapabilities.EditorMenus, typeof(IPluginMenuContributor)),
        new(PluginCapabilities.EditorPanels, typeof(IPluginPanelProvider)),
        new(PluginCapabilities.EditorUi),
        new(PluginCapabilities.RenderingStyles, typeof(IRenderingStyleProvider)),
        new(PluginCapabilities.RenderingPostProcess, typeof(IPostProcessEffectProvider)),
        new(PluginCapabilities.RenderingEnvironment, typeof(ISkyEnvironmentProvider)),
        new(PluginCapabilities.IoImporters, typeof(IPluginAssetImporter)),
        new(PluginCapabilities.IoExporters, typeof(IPluginAssetExporter)),
        new(PluginCapabilities.ExportFrameProcessors, typeof(IPluginExportFrameProcessor)),
        new(PluginCapabilities.RequestPng),
        new(PluginCapabilities.ExportSinks, typeof(IPluginExportSinkProvider)),
        new(PluginCapabilities.EditorEvents),
        new(PluginCapabilities.StorageSettings),
        new(PluginCapabilities.StorageProject)
    ];

    [Fact]
    public void T1_F01_01_ContractsAssemblyVersionAndZeroUiGpuEngineDependencies()
    {
        var contractsAssembly = typeof(IMdaPlugin).Assembly;
        var asmName = contractsAssembly.GetName();
        Assert.Equal(new Version(3, 0, 0, 0), asmName.Version);

        foreach (var reference in contractsAssembly.GetReferencedAssemblies())
        {
            string refName = reference.Name ?? string.Empty;
            bool isAllowedBclOrNumerics =
                refName.Equals("System.Runtime", StringComparison.Ordinal)
                || refName.Equals("netstandard", StringComparison.Ordinal)
                || refName.Equals("System.Numerics.Vectors", StringComparison.Ordinal)
                || refName.StartsWith("System.", StringComparison.Ordinal);

            Assert.True(isAllowedBclOrNumerics, $"Contracts must only reference BCL and System.Numerics, found '{refName}'.");
            Assert.False(refName.Contains("Avalonia", StringComparison.OrdinalIgnoreCase), $"Forbidden UI reference '{refName}'.");
            Assert.False(refName.Contains("Vortice", StringComparison.OrdinalIgnoreCase), $"Forbidden GPU reference '{refName}'.");
            Assert.False(refName.Contains("Direct3D", StringComparison.OrdinalIgnoreCase), $"Forbidden Direct3D reference '{refName}'.");
            Assert.False(RepoGateRunner.IsProductAssembly(refName), $"Forbidden internal reference '{refName}'.");
        }

        foreach (var exportedType in contractsAssembly.GetExportedTypes())
        {
            string fullName = exportedType.FullName ?? exportedType.Name;
            Assert.DoesNotContain("Avalonia", fullName, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Vortice", fullName, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("D3D12", fullName, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("D3D9", fullName, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task T1_F01_02_MinimalApi3PluginDiscoversAndActivatesWithApiVersion3()
    {
        using var scope = new E2ETempScope();
        string root = scope.Subdir("plugins");
        string pluginDir = Path.Combine(root, "e2e.minimal");

        const string source = """
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2E.MinimalPlugin;

            public sealed class MinimalPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    if (context.Host.ApiVersion != 3)
                        throw new System.InvalidOperationException($"Expected ApiVersion 3, got {context.Host.ApiVersion}.");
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
                Id = "e2e.minimal",
                Name = "E2E Minimal",
                EntryAssembly = "E2E.MinimalPlugin.dll",
                EntryType = "E2E.MinimalPlugin.MinimalPlugin",
                ApiVersion = 3
            },
            source,
            cancellationToken: Token);

        await using var manager = new PluginManager(new PluginHostInfo(new Version(0, 2, 0), 3, "en"), CreateStandardCapabilities());
        var refresh = await manager.RefreshAsync([root], Token);
        Assert.True(refresh.Succeeded, refresh.Diagnostic);

        var enable = await manager.EnableAsync("e2e.minimal", Token);
        Assert.True(enable.Succeeded, enable.Diagnostic);

        var info = Assert.Single(manager.Plugins, p => p.Id == "e2e.minimal");
        Assert.Equal(PluginState.Active, info.State);
    }

    [Fact]
    public void T1_F01_03_PluginCapabilitiesConstantsAreDistinctNonEmptyAndValidIdentifiers()
    {
        var constFields = typeof(PluginCapabilities)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(static f => f.IsLiteral && !f.IsInitOnly && f.FieldType == typeof(string))
            .ToArray();

        Assert.True(constFields.Length >= 21, $"Expected at least 21 standard capability constants, found {constFields.Length}.");

        var values = constFields.Select(static f => (string)f.GetRawConstantValue()!).ToArray();
        Assert.Equal(values.Length, values.Distinct(StringComparer.Ordinal).Count());

        foreach (string cap in values)
        {
            Assert.False(string.IsNullOrWhiteSpace(cap));
            Assert.Matches(CapabilityFormatRegex(), cap);
            Assert.Contains(cap, PluginCapabilities.All);
        }

        Assert.Contains(values, c => c.StartsWith("workspace.", StringComparison.Ordinal));
        Assert.Contains(values, c => c.StartsWith("editor.", StringComparison.Ordinal));
        Assert.Contains(values, c => c.StartsWith("rendering.", StringComparison.Ordinal));
        Assert.Contains(values, c => c.StartsWith("io.", StringComparison.Ordinal));
        Assert.Contains(values, c => c.StartsWith("export.", StringComparison.Ordinal));
        Assert.Contains(values, c => c.StartsWith("storage.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task T1_F01_04_ContextServicesResolvesGrantedCapabilityServicesCleanly()
    {
        using var scope = new E2ETempScope();
        string root = scope.Subdir("plugins");
        string settingsDir = scope.Subdir("settings");
        string pluginDir = Path.Combine(root, "e2e.svc-check");

        const string source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2E.SvcCheck;

            public sealed class ServiceCheckPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    if (!context.Services.IsCapabilityGranted(PluginCapabilities.EditorCommands))
                        throw new InvalidOperationException("editor.commands not granted.");
                    if (!context.Services.IsCapabilityGranted(PluginCapabilities.StorageSettings))
                        throw new InvalidOperationException("storage.settings not granted.");

                    if (!context.Services.TryGetService<IPluginSettingsStorage>(out var trySvc) || trySvc is null)
                        throw new InvalidOperationException("TryGetService<IPluginSettingsStorage> returned false.");

                    var getSvc = context.Services.GetService<IPluginSettingsStorage>();
                    if (!ReferenceEquals(trySvc, getSvc))
                        throw new InvalidOperationException("TryGetService and GetService returned different instances.");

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
                Id = "e2e.svc-check",
                Name = "Service Check",
                EntryAssembly = "E2E.SvcCheck.dll",
                EntryType = "E2E.SvcCheck.ServiceCheckPlugin",
                Capabilities = [PluginCapabilities.EditorCommands, PluginCapabilities.StorageSettings]
            },
            source,
            cancellationToken: Token);

        var settingsStore = new PluginSettingsStore(settingsDir);
        var registrations = new[]
        {
            new PluginServiceRegistration(
                typeof(IPluginSettingsStorage),
                [PluginCapabilities.StorageSettings],
                s => settingsStore.CreateScopedStorage(s.PluginId))
        };

        await using var manager = new PluginManager(
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            CreateStandardCapabilities(),
            registrations);
        Assert.True((await manager.RefreshAsync([root], Token)).Succeeded);

        var enable = await manager.EnableAsync("e2e.svc-check", Token);
        Assert.True(enable.Succeeded, enable.Diagnostic);
    }

    [Fact]
    public async Task T1_F01_05_ExtensionSnapshotCapturesRegistrationAndRemainsImmutableAfterDisable()
    {
        using var scope = new E2ETempScope();
        string root = scope.Subdir("plugins");
        string pluginDir = Path.Combine(root, "e2e.ext-snap");

        const string source = """
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2E.ExtSnap;

            public sealed class SampleCommand : IPluginCommand
            {
                public LocalizedText Title => LocalizedText.From("Snap Command");
                public LocalizedText? Description => null;
                public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
                    => ValueTask.FromResult(new PluginCommandResult("ok"));
            }

            public sealed class ExtSnapPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "cmd-alpha", new SampleCommand());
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
                Id = "e2e.ext-snap",
                Name = "Ext Snapshot",
                EntryAssembly = "E2E.ExtSnap.dll",
                EntryType = "E2E.ExtSnap.ExtSnapPlugin",
                Capabilities = [PluginCapabilities.EditorCommands]
            },
            source,
            cancellationToken: Token);

        await using var manager = new PluginManager(new PluginHostInfo(new Version(0, 2, 0), 3, "en"), CreateStandardCapabilities());
        Assert.True((await manager.RefreshAsync([root], Token)).Succeeded);
        Assert.True((await manager.EnableAsync("e2e.ext-snap", Token)).Succeeded);

        var beforeSnapshot = manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands);
        var entry = Assert.Single(beforeSnapshot);
        Assert.Equal("e2e.ext-snap", entry.PluginId);
        Assert.Equal("cmd-alpha", entry.RegistrationId);
        Assert.NotNull(entry.Value);

        Assert.True((await manager.DisableAsync("e2e.ext-snap", Token)).Succeeded);
        var afterSnapshot = manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands);
        Assert.Empty(afterSnapshot);
        Assert.Single(beforeSnapshot);
    }
}
