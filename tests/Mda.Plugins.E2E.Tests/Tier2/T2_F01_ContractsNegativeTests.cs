// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier2;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F01")]
public sealed class T2_F01_ContractsNegativeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static PluginCapability[] StandardCaps() =>
    [
        new(PluginCapabilities.EditorCommands, typeof(IPluginCommand)),
        new(PluginCapabilities.RenderingStyles, typeof(IRenderingStyleProvider))
    ];

    [Fact]
    public async Task T2_F01_01_ApiVersion1ManifestIsRejectedWithoutExecutingPluginCode()
    {
        using var scope = new E2ETempScope();
        string root = scope.Subdir("plugins");
        string pluginDir = Path.Combine(root, "e2e.legacy-v1");
        string markerPath = scope.FilePath("markers/v1-ran.txt");

        string source = $$"""
            using System.IO;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2E.LegacyV1;
            public sealed class LegacyPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    File.WriteAllText(@"{{markerPath.Replace("\\", "\\\\")}}", "ran");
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
                Id = "e2e.legacy-v1",
                Name = "Legacy V1",
                EntryAssembly = "E2E.LegacyV1.dll",
                EntryType = "E2E.LegacyV1.LegacyPlugin",
                ApiVersion = 1
            },
            source,
            cancellationToken: Token);

        await using var manager = new PluginManager(new PluginHostInfo(new Version(0, 2, 0), 3, "en"), StandardCaps());
        await manager.RefreshAsync([root], Token);

        var info = Assert.Single(manager.Plugins);
        Assert.Equal(PluginState.Incompatible, info.State);
        Assert.Contains("API 3", info.Diagnostic);
        Assert.Contains("recompile", info.Diagnostic);

        var enable = await manager.EnableAsync("e2e.legacy-v1", Token);
        Assert.False(enable.Succeeded);
        Assert.False(File.Exists(markerPath));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("2")]
    [InlineData("4")]
    [InlineData("\"2\"")]
    public async Task T2_F01_02_UnsupportedOrNonNumericApiVersionsFailDiscoveryGracefully(string apiVersionLiteral)
    {
        using var scope = new E2ETempScope();
        string root = scope.Subdir("plugins");
        string pluginDir = Path.Combine(root, "e2e.bad-apiver");
        Directory.CreateDirectory(pluginDir);

        await PluginPackageBuilder.CompilePluginAssemblyAsync(
            pluginDir,
            "E2E.Dummy",
            "namespace E2E.Dummy { public sealed class Dummy { } }",
            cancellationToken: Token);

        string json = $$"""
            {
              "schemaVersion": 1,
              "id": "e2e.bad-apiver",
              "name": "Bad ApiVer",
              "version": "1.0.0",
              "entryAssembly": "E2E.Dummy.dll",
              "entryType": "E2E.Dummy.Dummy",
              "apiVersion": {{apiVersionLiteral}},
              "minimumHostVersion": "0.1.0",
              "dependencies": [],
              "capabilities": []
            }
            """;
        File.WriteAllText(Path.Combine(pluginDir, "mda-plugin.json"), json);

        await using var manager = new PluginManager(new PluginHostInfo(new Version(0, 2, 0), 3, "en"), StandardCaps());
        var refresh = await manager.RefreshAsync([root], Token);
        Assert.True(refresh.Succeeded);

        var info = Assert.Single(manager.Plugins);
        Assert.Equal(PluginState.Incompatible, info.State);
        Assert.False(string.IsNullOrWhiteSpace(info.Diagnostic));
    }

    [Theory]
    [InlineData(1, false, true)]
    [InlineData(2, false, true)]
    [InlineData(2, true, true)]
    [InlineData(3, false, true)]
    [InlineData(3, true, true)]
    [InlineData(1, false, false)]
    [InlineData(2, false, false)]
    [InlineData(2, true, false)]
    public async Task T2_F01_03_RetiredContractIsRejectedBeforeAssemblyLoad(int major, bool privateDependency, bool retiredName)
    {
        using var scope = new E2ETempScope();
        string fakeContractsDir = scope.Subdir("fake-contracts");
        string root = scope.Subdir("plugins");
        string pluginDir = Path.Combine(root, "e2e.v1-contracts");

        string contractName = retiredName ? "Mmd.Modern.Plugins.Contracts" : "Yukiori.Plugins.Contracts";
        string v1ContractsSource = $$"""
            using System;
            using System.Reflection;
            using System.Threading;
            using System.Threading.Tasks;

            [assembly: AssemblyVersion("1.0.0.0")]

            namespace {{contractName}}
            {
                public interface IPluginContext { }
                public interface IMdaPlugin : IAsyncDisposable
                {
                    ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken);
                    ValueTask StopAsync(CancellationToken cancellationToken);
                }
            }
            """;

        // Only the synthetic assembly reference varies. The manifest claims the current API.
        string fakeDll = Path.Combine(fakeContractsDir, contractName + ".dll");
        string fakeCs = Path.Combine(fakeContractsDir, "ContractsV1.cs");
        File.WriteAllText(fakeCs, v1ContractsSource.Replace("1.0.0.0", $"{major}.0.0.0", StringComparison.Ordinal));

        string? dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (string.IsNullOrWhiteSpace(dotnetRoot))
        {
            string runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
            dotnetRoot = Directory.GetParent(runtimeDir)?.Parent?.Parent?.FullName
                ?? Path.GetDirectoryName(Environment.ProcessPath!)!;
        }
        string cscDll = Directory.EnumerateFiles(Path.Combine(dotnetRoot, "sdk"), "csc.dll", SearchOption.AllDirectories)
            .OrderByDescending(static p => p, StringComparer.OrdinalIgnoreCase).First();
        string refDir = Directory.EnumerateDirectories(Path.Combine(dotnetRoot, "packs", "Microsoft.NETCore.App.Ref"), "net10.0", SearchOption.AllDirectories)
            .OrderByDescending(static p => p, StringComparer.OrdinalIgnoreCase).First();

        var refs = Directory.EnumerateFiles(refDir, "*.dll").Select(static p => $"-r:\"{p}\"");
        string rsp1 = Path.Combine(fakeContractsDir, "v1c.rsp");
        File.WriteAllLines(rsp1, ["-nologo", "-target:library", $"-out:\"{fakeDll}\"", $"\"{fakeCs}\"", .. refs]);
        using (var p1 = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(dotnetRoot, "dotnet.exe"), $"exec \"{cscDll}\" @\"{rsp1}\"") { UseShellExecute = false, CreateNoWindow = true })!)
        {
            await p1.WaitForExitAsync(Token);
            Assert.Equal(0, p1.ExitCode);
        }

        Directory.CreateDirectory(pluginDir);
        string pluginCs = Path.Combine(fakeContractsDir, "V1Plugin.cs");
        File.WriteAllText(pluginCs, $$"""
            using System.Threading;
            using System.Threading.Tasks;
            using {{contractName}};

            namespace E2E.V1Compiled;
            public sealed class V1Plugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
            """);
        string pluginDll = Path.Combine(pluginDir, "E2E.V1Compiled.dll");
        string rsp2 = Path.Combine(fakeContractsDir, "v1p.rsp");
        File.WriteAllLines(rsp2, ["-nologo", "-target:library", $"-out:\"{pluginDll}\"", $"\"{pluginCs}\"", $"-r:\"{fakeDll}\"", .. refs]);
        using (var p2 = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(dotnetRoot, "dotnet.exe"), $"exec \"{cscDll}\" @\"{rsp2}\"") { UseShellExecute = false, CreateNoWindow = true })!)
        {
            await p2.WaitForExitAsync(Token);
            Assert.Equal(0, p2.ExitCode);
        }

        string entry = "Relabelled.dll";
        File.Move(pluginDll, Path.Combine(pluginDir, privateDependency ? "private.dll" : entry));
        if (privateDependency)
            File.Copy(Path.Combine(AppContext.BaseDirectory, "plugins", "mda.style.star-rail", "Mda.StylePlugin.StarRail.dll"),
                Path.Combine(pluginDir, entry));
        PluginPackageBuilder.WriteManifest(pluginDir, new PluginManifestSpec
        {
            Id = "e2e.v1-contracts",
            Name = "V1 Compiled",
            EntryAssembly = entry,
            EntryType = "E2E.V1Compiled.V1Plugin",
            ApiVersion = 3
        });

        await using var manager = new PluginManager(new PluginHostInfo(new Version(0, 2, 0), 3, "en"), StandardCaps());
        Assert.True((await manager.RefreshAsync([root], Token)).Succeeded);
        var plugin = Assert.Single(manager.Plugins);
        Assert.Equal(PluginState.Incompatible, plugin.State);
        Assert.Contains("recompile", plugin.Diagnostic);
        Assert.False((await manager.EnableAsync("e2e.v1-contracts", Token)).Succeeded);
        var zip = scope.FilePath("retired.zip");
        System.IO.Compression.ZipFile.CreateFromDirectory(pluginDir, zip);
        string install = scope.FilePath("installed");
        var result = await PluginPackageInstaller.InstallAsync(zip, install, Token);
        Assert.False(result.Succeeded);
        Assert.Contains("recompile", result.Diagnostic);
        Assert.False(Directory.Exists(install));
        Assert.DoesNotContain(AppDomain.CurrentDomain.GetAssemblies(),
            a => !a.IsDynamic && a.Location.StartsWith(pluginDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task T2_F01_04_InvalidRegisterExtensionArgumentsThrowAndRollBackPriorRegistrations()
    {
        using var scope = new E2ETempScope();
        string root = scope.Subdir("plugins");
        string pluginDir = Path.Combine(root, "e2e.bad-reg");

        const string source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2E.BadReg;

            public sealed class OkCmd : IPluginCommand
            {
                public LocalizedText Title => LocalizedText.From("Ok");
                public LocalizedText? Description => null;
                public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
                    => ValueTask.FromResult(new PluginCommandResult("ok"));
            }

            public sealed class BadRegPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "valid-first", new OkCmd());

                    bool threwEmptyCap = false;
                    try { context.RegisterExtension("", "id1", new OkCmd()); }
                    catch (Exception) { threwEmptyCap = true; }
                    if (!threwEmptyCap) throw new InvalidOperationException("Empty capability did not throw.");

                    bool threwNullExt = false;
                    try { context.RegisterExtension(PluginCapabilities.EditorCommands, "id2", null!); }
                    catch (ArgumentNullException) { threwNullExt = true; }
                    if (!threwNullExt) throw new InvalidOperationException("Null extension did not throw ArgumentNullException.");

                    // Wrong contract type should throw and fail StartAsync, rolling back valid-first.
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "wrong-type", new object());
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
                Id = "e2e.bad-reg",
                Name = "Bad Reg",
                EntryAssembly = "E2E.BadReg.dll",
                EntryType = "E2E.BadReg.BadRegPlugin",
                Capabilities = [PluginCapabilities.EditorCommands]
            },
            source,
            cancellationToken: Token);

        await using var manager = new PluginManager(new PluginHostInfo(new Version(0, 2, 0), 3, "en"), StandardCaps());
        Assert.True((await manager.RefreshAsync([root], Token)).Succeeded);
        var enable = await manager.EnableAsync("e2e.bad-reg", Token);
        Assert.False(enable.Succeeded);
        Assert.Empty(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
    }

    [Fact]
    public void T2_F01_05_LocalizedTextResolveHandlesNullWhitespaceAndSubtagFallbacks()
    {
        var text = new LocalizedText(
            "Default Label",
            new Dictionary<string, string>
            {
                ["en"] = "English Label",
                ["zh-CN"] = "简体标签",
                ["ja"] = "   "
            });

        Assert.Equal("Default Label", text.Resolve(null));
        Assert.Equal("Default Label", text.Resolve("   "));
        Assert.Equal("Default Label", text.Resolve("fr-FR"));
        Assert.Equal("English Label", text.Resolve("en-US"));
        Assert.Equal("简体标签", text.Resolve("zh"));
        Assert.Equal("Default Label", text.Resolve("ja"));
    }
}
