// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier1;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F02")]
public sealed class T1_F02_LoaderCapabilityTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static PluginCapability[] CreateStandardCapabilities() =>
    [
        new(PluginCapabilities.WorkspaceRead),
        new(PluginCapabilities.WorkspaceScene),
        new(PluginCapabilities.EditorCommands, typeof(IPluginCommand)),
        new(PluginCapabilities.EditorEvents),
        new(PluginCapabilities.RenderingStyles, typeof(IRenderingStyleProvider)),
        new(PluginCapabilities.StorageSettings)
    ];

    [Fact]
    public async Task T1_F02_01_DiscoveryExecutesZeroPluginCodeAndLeavesStateDisabled()
    {
        using var scope = new E2ETempScope();
        string root = scope.Subdir("plugins");
        string pluginDir = Path.Combine(root, "e2e.no-exec");
        string markerPath = scope.FilePath("markers/executed.txt");

        string source = $$"""
            using System.IO;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2E.NoExec;

            public sealed class MarkerPlugin : IMdaPlugin
            {
                static MarkerPlugin() => File.WriteAllText(@"{{markerPath.Replace("\\", "\\\\")}}", "cctor");
                public MarkerPlugin() => File.WriteAllText(@"{{markerPath.Replace("\\", "\\\\")}}", "ctor");
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    File.WriteAllText(@"{{markerPath.Replace("\\", "\\\\")}}", "start");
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
                Id = "e2e.no-exec",
                Name = "No Exec On Discovery",
                EntryAssembly = "E2E.NoExec.dll",
                EntryType = "E2E.NoExec.MarkerPlugin"
            },
            source,
            cancellationToken: Token);

        await using var manager = new PluginManager(new PluginHostInfo(new Version(0, 2, 0), 3, "en"), CreateStandardCapabilities());
        var refresh = await manager.RefreshAsync([root], Token);
        Assert.True(refresh.Succeeded, refresh.Diagnostic);

        var info = Assert.Single(manager.Plugins);
        Assert.Equal(PluginState.Disabled, info.State);
        Assert.False(File.Exists(markerPath), "Plugin code must not execute during discovery.");
    }

    [Fact]
    public async Task T1_F02_02_DeclaredCapabilitySubsetResolvesServicesAndExtensionsAndSnapshotsCapabilities()
    {
        using var scope = new E2ETempScope();
        string root = scope.Subdir("plugins");
        string pluginDir = Path.Combine(root, "e2e.cap-subset");

        const string source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2E.CapSubset;

            public sealed class PingCommand : IPluginCommand
            {
                public LocalizedText Title => LocalizedText.From("Ping");
                public LocalizedText? Description => null;
                public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
                    => ValueTask.FromResult(new PluginCommandResult("pong"));
            }

            public sealed class CapSubsetPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    if (!context.Services.IsCapabilityGranted(PluginCapabilities.WorkspaceRead)
                        || !context.Services.IsCapabilityGranted(PluginCapabilities.EditorCommands))
                        throw new InvalidOperationException("Declared capabilities missing.");
                    if (context.Services.TryGetService<IPluginEventBus>(out _))
                        throw new InvalidOperationException("Undeclared editor.events must not resolve.");
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "ping", new PingCommand());
                    return ValueTask.CompletedTask;
                }
                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
            """;

        string[] declared = [PluginCapabilities.EditorCommands, PluginCapabilities.WorkspaceRead];
        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "e2e.cap-subset",
                Name = "Cap Subset",
                EntryAssembly = "E2E.CapSubset.dll",
                EntryType = "E2E.CapSubset.CapSubsetPlugin",
                Capabilities = declared
            },
            source,
            cancellationToken: Token);

        await using var bus = new PluginEventBus();
        await using var manager = new PluginManager(
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            CreateStandardCapabilities(),
            [new PluginServiceRegistration(typeof(IPluginEventBus), [PluginCapabilities.EditorEvents], s => bus.CreateScope(s.PluginId))]);
        Assert.True((await manager.RefreshAsync([root], Token)).Succeeded);

        var enable = await manager.EnableAsync("e2e.cap-subset", Token);
        Assert.True(enable.Succeeded, enable.Diagnostic);

        var info = Assert.Single(manager.Plugins);
        Assert.NotNull(info.Capabilities);
        Assert.Equal(declared.OrderBy(static c => c), info.Capabilities.OrderBy(static c => c));
        Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
    }

    [Fact]
    public async Task T1_F02_03_CollectibleLoadContextIsolatesPrivateDependencyAndDisableUnregisters()
    {
        using var scope = new E2ETempScope();
        string root = scope.Subdir("plugins");
        string pluginDir = Path.Combine(root, "e2e.isolated-dep");
        string stopMarker = scope.FilePath("markers/stopped.txt");

        const string depSource = """
            namespace E2E.PrivateDep;
            public static class Helper
            {
                public static string Greeting() => "private-dep-ok";
            }
            """;

        string depDll = await PluginPackageBuilder.CompilePluginAssemblyAsync(
            pluginDir, "E2E.PrivateDep", depSource, cancellationToken: Token);

        string pluginSource = $$"""
            using System;
            using System.IO;
            using System.Runtime.Loader;
            using System.Threading;
            using System.Threading.Tasks;
            using E2E.PrivateDep;
            using Yukiori.Plugins.Contracts;

            namespace E2E.IsolatedDep;

            public sealed class CheckContextCommand : IPluginCommand
            {
                public LocalizedText Title => LocalizedText.From("Check ALC");
                public LocalizedText? Description => null;
                public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
                {
                    var selfAlc = AssemblyLoadContext.GetLoadContext(typeof(CheckContextCommand).Assembly)!;
                    var depAlc = AssemblyLoadContext.GetLoadContext(typeof(Helper).Assembly)!;
                    if (!selfAlc.IsCollectible)
                        throw new InvalidOperationException("Plugin ALC must be collectible.");
                    if (!ReferenceEquals(selfAlc, depAlc) || ReferenceEquals(selfAlc, AssemblyLoadContext.Default))
                        throw new InvalidOperationException("Private dependency must share plugin's isolated ALC.");
                    return ValueTask.FromResult(new PluginCommandResult(Helper.Greeting()));
                }
            }

            public sealed class IsolatedDepPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "alc-check", new CheckContextCommand());
                    return ValueTask.CompletedTask;
                }
                public ValueTask StopAsync(CancellationToken cancellationToken)
                {
                    File.WriteAllText(@"{{stopMarker.Replace("\\", "\\\\")}}", "stopped");
                    return ValueTask.CompletedTask;
                }
                public ValueTask DisposeAsync()
                {
                    File.AppendAllText(@"{{stopMarker.Replace("\\", "\\\\")}}", "|disposed");
                    return ValueTask.CompletedTask;
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "e2e.isolated-dep",
                Name = "Isolated Dependency",
                EntryAssembly = "E2E.IsolatedDep.dll",
                EntryType = "E2E.IsolatedDep.IsolatedDepPlugin",
                Capabilities = [PluginCapabilities.EditorCommands]
            },
            pluginSource,
            extraReferencePaths: [depDll],
            cancellationToken: Token);

        await using var manager = new PluginManager(new PluginHostInfo(new Version(0, 2, 0), 3, "en"), CreateStandardCapabilities());
        Assert.True((await manager.RefreshAsync([root], Token)).Succeeded);
        Assert.True((await manager.EnableAsync("e2e.isolated-dep", Token)).Succeeded);

        var cmd = Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands)).Value;
        var res = await cmd.ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null), Token);
        Assert.Equal("private-dep-ok", res.Message);

        Assert.True((await manager.DisableAsync("e2e.isolated-dep", Token)).Succeeded);
        Assert.Equal("stopped|disposed", File.ReadAllText(stopMarker));
        Assert.Empty(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
    }

    [Fact]
    public async Task T1_F02_04_DependencyActivationAndReverseDeactivationOrderingEnforced()
    {
        using var scope = new E2ETempScope();
        string root = scope.Subdir("plugins");
        string logPath = scope.FilePath("markers/order.log");

        string baseSource = $$"""
            using System.IO;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2E.BasePlugin;
            public sealed class BasePlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    File.AppendAllText(@"{{logPath.Replace("\\", "\\\\")}}", "start:A\n");
                    return ValueTask.CompletedTask;
                }
                public ValueTask StopAsync(CancellationToken cancellationToken)
                {
                    File.AppendAllText(@"{{logPath.Replace("\\", "\\\\")}}", "stop:A\n");
                    return ValueTask.CompletedTask;
                }
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
            """;

        string consumerSource = $$"""
            using System.IO;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2E.ConsumerPlugin;
            public sealed class ConsumerPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    File.AppendAllText(@"{{logPath.Replace("\\", "\\\\")}}", "start:B\n");
                    return ValueTask.CompletedTask;
                }
                public ValueTask StopAsync(CancellationToken cancellationToken)
                {
                    File.AppendAllText(@"{{logPath.Replace("\\", "\\\\")}}", "stop:B\n");
                    return ValueTask.CompletedTask;
                }
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            Path.Combine(root, "e2e.dep.a"),
            new PluginManifestSpec
            {
                Id = "e2e.dep.a",
                Name = "Base A",
                Version = "1.2.0",
                EntryAssembly = "E2E.DepA.dll",
                EntryType = "E2E.BasePlugin.BasePlugin"
            },
            baseSource,
            cancellationToken: Token);

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            Path.Combine(root, "e2e.dep.b"),
            new PluginManifestSpec
            {
                Id = "e2e.dep.b",
                Name = "Consumer B",
                Version = "1.0.0",
                EntryAssembly = "E2E.DepB.dll",
                EntryType = "E2E.ConsumerPlugin.ConsumerPlugin",
                Dependencies = [new PluginManifestDependencySpec("e2e.dep.a", "1.0.0", "2.0.0")]
            },
            consumerSource,
            cancellationToken: Token);

        await using var manager = new PluginManager(new PluginHostInfo(new Version(0, 2, 0), 3, "en"), CreateStandardCapabilities());
        Assert.True((await manager.RefreshAsync([root], Token)).Succeeded);

        var enableB = await manager.EnableAsync("e2e.dep.b", Token);
        Assert.True(enableB.Succeeded, enableB.Diagnostic);
        Assert.All(manager.Plugins, p => Assert.Equal(PluginState.Active, p.State));

        var disableAWhileBActive = await manager.DisableAsync("e2e.dep.a", Token);
        Assert.False(disableAWhileBActive.Succeeded);

        Assert.True((await manager.DisableAsync("e2e.dep.b", Token)).Succeeded);
        Assert.True((await manager.DisableAsync("e2e.dep.a", Token)).Succeeded);

        string[] lines = File.ReadAllLines(logPath);
        Assert.Equal(["start:A", "start:B", "stop:B", "stop:A"], lines);
    }

    [Fact]
    public async Task T1_F02_05_ZipInstallerHandlesFlatAndWrappedPackagesWithoutExecutingCodeOrLeavingStaging()
    {
        using var scope = new E2ETempScope();
        string stageSrc = scope.Subdir("src");
        string installRoot = scope.Subdir("installed");

        const string source = """
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2E.ZipPkg;
            public sealed class ZipPkgPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
            """;

        string dirFlat = Path.Combine(stageSrc, "flat");
        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            dirFlat,
            new PluginManifestSpec
            {
                Id = "e2e.zip.flat",
                Name = "Zip Flat",
                EntryAssembly = "E2E.ZipFlat.dll",
                EntryType = "E2E.ZipPkg.ZipPkgPlugin"
            },
            source,
            cancellationToken: Token);

        string dirWrapped = Path.Combine(stageSrc, "wrapped");
        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            dirWrapped,
            new PluginManifestSpec
            {
                Id = "e2e.zip.wrapped",
                Name = "Zip Wrapped",
                EntryAssembly = "E2E.ZipWrapped.dll",
                EntryType = "E2E.ZipPkg.ZipPkgPlugin"
            },
            source,
            cancellationToken: Token);

        string flatZip = PluginPackageBuilder.CreateZipFromDirectory(dirFlat, scope.FilePath("zips/flat.zip"));
        string wrappedZip = PluginPackageBuilder.CreateZipFromDirectory(dirWrapped, scope.FilePath("zips/wrapped.zip"), "bundle-folder/");

        var res1 = await PluginPackageInstaller.InstallAsync(flatZip, installRoot, Token);
        Assert.True(res1.Succeeded, res1.Diagnostic);
        Assert.Equal("e2e.zip.flat", res1.PluginId);

        var res2 = await PluginPackageInstaller.InstallAsync(wrappedZip, installRoot, Token);
        Assert.True(res2.Succeeded, res2.Diagnostic);
        Assert.Equal("e2e.zip.wrapped", res2.PluginId);

        string parentDir = Path.GetDirectoryName(installRoot)!;
        Assert.Empty(Directory.GetDirectories(parentDir, ".mda-plugin-install-*"));

        await using var manager = new PluginManager(new PluginHostInfo(new Version(0, 2, 0), 3, "en"), CreateStandardCapabilities());
        Assert.True((await manager.RefreshAsync([installRoot], Token)).Succeeded);
        Assert.Equal(2, manager.Plugins.Count);
        Assert.All(manager.Plugins, p => Assert.Equal(PluginState.Disabled, p.State));
    }

    [Fact]
    public async Task T1_F02_06_ManifestParsesOptionalV2MetadataAuthorLocalizedMapsAndProvidesStyles()
    {
        using var scope = new E2ETempScope();
        string root = scope.Subdir("plugins");
        string pluginDir = Path.Combine(root, "e2e.meta-v2");

        const string source = """
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2E.MetaV2;
            public sealed class MetaV2Plugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "e2e.meta-v2",
                Name = "Meta V2",
                Version = "1.4.2",
                EntryAssembly = "E2E.MetaV2.dll",
                EntryType = "E2E.MetaV2.MetaV2Plugin",
                ApiVersion = 3,
                MinimumHostVersion = "0.1.0",
                Capabilities = [PluginCapabilities.RenderingStyles],
                Author = "MDA E2E Suite",
                Description = "Default description",
                ProvidesStyles = ["e2e-cel-style"],
                LocalizedNames = new Dictionary<string, string>
                {
                    ["zh-CN"] = "测试画风",
                    ["en"] = "Test Style",
                    ["ja"] = "テストスタイル"
                },
                LocalizedDescriptions = new Dictionary<string, string>
                {
                    ["zh-CN"] = "中文描述",
                    ["en"] = "English description",
                    ["ja"] = "日本語説明"
                }
            },
            source,
            cancellationToken: Token);

        await using var manager = new PluginManager(new PluginHostInfo(new Version(0, 2, 0), 3, "en"), CreateStandardCapabilities());
        Assert.True((await manager.RefreshAsync([root], Token)).Succeeded);
        Assert.True((await manager.EnableAsync("e2e.meta-v2", Token)).Succeeded);

        var info = Assert.Single(manager.Plugins);
        Assert.Equal(PluginState.Active, info.State);
        Assert.Equal("MDA E2E Suite", info.Author);
        Assert.Equal(["e2e-cel-style"], info.ProvidedStyles);
        Assert.Equal("测试画风", info.GetDisplayName("zh-CN"));
        Assert.Equal("Test Style", info.GetDisplayName("en"));
        Assert.Equal("テストスタイル", info.GetDisplayName("ja"));
        Assert.Equal("日本語説明", info.GetDescription("ja"));
    }
}
