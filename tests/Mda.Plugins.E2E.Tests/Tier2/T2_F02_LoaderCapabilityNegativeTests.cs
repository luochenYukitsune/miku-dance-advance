// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier2;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F02")]
public sealed class T2_F02_LoaderCapabilityNegativeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static PluginCapability[] StandardCaps() =>
    [
        new(PluginCapabilities.WorkspaceRead),
        new(PluginCapabilities.WorkspaceScene),
        new(PluginCapabilities.EditorCommands, typeof(IPluginCommand)),
        new(PluginCapabilities.RenderingStyles, typeof(IRenderingStyleProvider))
    ];

    [Fact]
    public async Task T2_F02_01_UndeclaredCapabilityDeniesServiceResolutionAndThrowsUnauthorizedAccess()
    {
        using var scope = new E2ETempScope();
        string root = scope.Subdir("plugins");
        string pluginDir = Path.Combine(root, "e2e.cap-denied");

        const string source = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2E.CapDenied;

            public sealed class CapDeniedPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    if (context.Services.IsCapabilityGranted(PluginCapabilities.WorkspaceScene))
                        throw new InvalidOperationException("Undeclared capability should return false.");
                    if (context.Services.TryGetService<IWorkspaceService>(out var ws) || ws is not null)
                        throw new InvalidOperationException("TryGetService<IWorkspaceService> must return false when undeclared.");

                    bool threw = false;
                    try { context.Services.GetService<IWorkspaceService>(); }
                    catch (UnauthorizedAccessException) { threw = true; }
                    if (!threw)
                        throw new InvalidOperationException("GetService<IWorkspaceService> did not throw UnauthorizedAccessException.");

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
                Id = "e2e.cap-denied",
                Name = "Cap Denied",
                EntryAssembly = "E2E.CapDenied.dll",
                EntryType = "E2E.CapDenied.CapDeniedPlugin",
                Capabilities = [PluginCapabilities.EditorCommands]
            },
            source,
            cancellationToken: Token);

        await using var manager = new PluginManager(new PluginHostInfo(new Version(0, 2, 0), 3, "en"), StandardCaps());
        Assert.True((await manager.RefreshAsync([root], Token)).Succeeded);
        var enable = await manager.EnableAsync("e2e.cap-denied", Token);
        Assert.True(enable.Succeeded, enable.Diagnostic);
    }

    [Fact]
    public async Task T2_F02_02_RegisteringExtensionForUndeclaredCapabilityFailsStartAndRegistersNothing()
    {
        using var scope = new E2ETempScope();
        string root = scope.Subdir("plugins");
        string pluginDir = Path.Combine(root, "e2e.rogue-ext");

        const string source = """
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2E.RogueExt;

            public sealed class RogueStyleProvider : IRenderingStyleProvider
            {
                public IReadOnlyList<IRenderingStyleDefinition> GetStyles() => [];
            }

            public sealed class RogueExtPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.RenderingStyles, "rogue", new RogueStyleProvider());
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
                Id = "e2e.rogue-ext",
                Name = "Rogue Ext",
                EntryAssembly = "E2E.RogueExt.dll",
                EntryType = "E2E.RogueExt.RogueExtPlugin",
                Capabilities = [PluginCapabilities.EditorCommands]
            },
            source,
            cancellationToken: Token);

        await using var manager = new PluginManager(new PluginHostInfo(new Version(0, 2, 0), 3, "en"), StandardCaps());
        Assert.True((await manager.RefreshAsync([root], Token)).Succeeded);
        var enable = await manager.EnableAsync("e2e.rogue-ext", Token);
        Assert.False(enable.Succeeded);
        Assert.Equal(PluginState.Failed, Assert.Single(manager.Plugins).State);
        Assert.Empty(manager.Extensions.GetExtensions<IRenderingStyleProvider>(PluginCapabilities.RenderingStyles));
    }

    [Fact]
    public async Task T2_F02_03_MalformedManifestsFailIndividuallyWithoutBlockingValidSiblings()
    {
        using var scope = new E2ETempScope();
        string root = scope.Subdir("plugins");

        // Create one valid sibling plugin.
        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            Path.Combine(root, "e2e.valid-sibling"),
            new PluginManifestSpec
            {
                Id = "e2e.valid-sibling",
                Name = "Valid Sibling",
                EntryAssembly = "E2E.ValidSibling.dll",
                EntryType = "E2E.ValidSibling.ValidPlugin"
            },
            """
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;
            namespace E2E.ValidSibling;
            public sealed class ValidPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext c, CancellationToken ct) => ValueTask.CompletedTask;
                public ValueTask StopAsync(CancellationToken ct) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
            """,
            cancellationToken: Token);

        async Task WriteBadDirAsync(string folderName, string manifestJson)
        {
            string dir = Path.Combine(root, folderName);
            Directory.CreateDirectory(dir);
            await PluginPackageBuilder.CompilePluginAssemblyAsync(dir, "Dummy", "namespace Dummy { public class D {} }", cancellationToken: Token);
            File.WriteAllText(Path.Combine(dir, "mda-plugin.json"), manifestJson);
        }

        // 1. >64 KiB
        await WriteBadDirAsync("bad-oversize", $$"""
            {"schemaVersion":1,"id":"e2e.bad1","name":"Bad","version":"1.0.0","entryAssembly":"Dummy.dll","entryType":"Dummy.D","apiVersion":3,"minimumHostVersion":"0.1.0","dependencies":[],"capabilities":[],"description":"{{new string('x', 66000)}}"}
            """);

        // 2. Depth 13 (>12)
        await WriteBadDirAsync("bad-depth", """
            {"schemaVersion":1,"id":"e2e.bad2","name":"Bad","version":"1.0.0","entryAssembly":"Dummy.dll","entryType":"Dummy.D","apiVersion":3,"minimumHostVersion":"0.1.0","dependencies":[],"capabilities":[],"localizedNames":{"en":"ok"},"description":[[[[[[[[[[[[]]]]]]]]]]]]}
            """);

        // 3. Unknown property
        await WriteBadDirAsync("bad-unknown-prop", """
            {"schemaVersion":1,"id":"e2e.bad3","name":"Bad","version":"1.0.0","entryAssembly":"Dummy.dll","entryType":"Dummy.D","apiVersion":3,"minimumHostVersion":"0.1.0","dependencies":[],"capabilities":[],"unexpectedField":123}
            """);

        // 4. Duplicate key
        await WriteBadDirAsync("bad-dup-key", """
            {"schemaVersion":1,"schemaVersion":1,"id":"e2e.bad4","name":"Bad","version":"1.0.0","entryAssembly":"Dummy.dll","entryType":"Dummy.D","apiVersion":3,"minimumHostVersion":"0.1.0","dependencies":[],"capabilities":[]}
            """);

        // 5. 65 capabilities (>64)
        string caps65 = string.Join(",", Enumerable.Range(0, 65).Select(i => $"\"editor.cap{i}\""));
        await WriteBadDirAsync("bad-65-caps", $$"""
            {"schemaVersion":1,"id":"e2e.bad5","name":"Bad","version":"1.0.0","entryAssembly":"Dummy.dll","entryType":"Dummy.D","apiVersion":3,"minimumHostVersion":"0.1.0","dependencies":[],"capabilities":[{{caps65}}]}
            """);

        // 6. Uppercase id
        await WriteBadDirAsync("bad-uppercase", """
            {"schemaVersion":1,"id":"BadId","name":"Bad","version":"1.0.0","entryAssembly":"Dummy.dll","entryType":"Dummy.D","apiVersion":3,"minimumHostVersion":"0.1.0","dependencies":[],"capabilities":[]}
            """);

        await using var manager = new PluginManager(new PluginHostInfo(new Version(0, 2, 0), 3, "en"), StandardCaps());
        var refresh = await manager.RefreshAsync([root], Token);
        Assert.True(refresh.Succeeded);

        var sibling = Assert.Single(manager.Plugins, p => p.Id == "e2e.valid-sibling");
        Assert.Equal(PluginState.Disabled, sibling.State);

        var invalid = manager.Plugins.Where(p => p.Id != "e2e.valid-sibling").ToArray();
        Assert.Equal(6, invalid.Length);
        Assert.All(invalid, p => Assert.Equal(PluginState.Incompatible, p.State));
    }

    [Fact]
    public async Task T2_F02_04_PathEscapeEntryAssemblyAndReparsePointAreRejected()
    {
        using var scope = new E2ETempScope();
        string root = scope.Subdir("plugins");

        // 1. ../outside.dll
        string dirEscape = Path.Combine(root, "e2e.escape-rel");
        Directory.CreateDirectory(dirEscape);
        PluginPackageBuilder.WriteManifest(dirEscape, new PluginManifestSpec
        {
            Id = "e2e.escape-rel",
            Name = "Escape Rel",
            EntryAssembly = "../outside.dll",
            EntryType = "E2E.Outside"
        });

        // 2. Absolute entryAssembly
        string dirAbs = Path.Combine(root, "e2e.escape-abs");
        Directory.CreateDirectory(dirAbs);
        PluginPackageBuilder.WriteManifest(dirAbs, new PluginManifestSpec
        {
            Id = "e2e.escape-abs",
            Name = "Escape Abs",
            EntryAssembly = @"C:\outside.dll",
            EntryType = "E2E.Outside"
        });

        // 3. Directory junction reparse point
        string outsideTarget = scope.Subdir("outside-target");
        string junctionDir = Path.Combine(root, "e2e.junction-plugin");
        if (OperatingSystem.IsWindows())
        {
            using var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionDir}\" \"{outsideTarget}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
            mklink?.WaitForExit();
            if (Directory.Exists(junctionDir))
            {
                PluginPackageBuilder.WriteManifest(outsideTarget, new PluginManifestSpec
                {
                    Id = "e2e.junction-plugin",
                    Name = "Junction",
                    EntryAssembly = "Dummy.dll",
                    EntryType = "E2E.Dummy"
                });
            }
        }

        try
        {
            await using var manager = new PluginManager(new PluginHostInfo(new Version(0, 2, 0), 3, "en"), StandardCaps());
            await manager.RefreshAsync([root], Token);
            Assert.All(manager.Plugins, p => Assert.Equal(PluginState.Incompatible, p.State));
        }
        finally
        {
            if (Directory.Exists(junctionDir))
                Directory.Delete(junctionDir, recursive: false);
        }
    }

    [Fact]
    public async Task T2_F02_05_MaliciousZipPackagesFailCleanlyWithoutLeavingStagingOrReplacingExisting()
    {
        using var scope = new E2ETempScope();
        string installRoot = scope.Subdir("installed");
        string srcDir = scope.Subdir("valid-src");

        const string source = """
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;
            namespace E2E.ValidZip;
            public sealed class ValidZipPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext c, CancellationToken ct) => ValueTask.CompletedTask;
                public ValueTask StopAsync(CancellationToken ct) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            srcDir,
            new PluginManifestSpec
            {
                Id = "e2e.zip.base",
                Name = "Valid Zip",
                EntryAssembly = "E2E.ValidZip.dll",
                EntryType = "E2E.ValidZip.ValidZipPlugin"
            },
            source,
            cancellationToken: Token);

        string baseZip = PluginPackageBuilder.CreateZipFromDirectory(srcDir, scope.FilePath("zips/base.zip"));
        Assert.True((await PluginPackageInstaller.InstallAsync(baseZip, installRoot, Token)).Succeeded);

        // 1. 2049 entries
        string tooManyZip = PluginPackageBuilder.CreateZipWithEntryCount(scope.FilePath("zips/2049.zip"), 2049);
        Assert.False((await PluginPackageInstaller.InstallAsync(tooManyZip, installRoot, Token)).Succeeded);

        // 2. > 64 MiB single entry
        string bigZip = PluginPackageBuilder.CreateZipWithOversizedEntry(srcDir, scope.FilePath("zips/oversize.zip"), "huge.bin", 64 * 1024 * 1024 + 1);
        Assert.False((await PluginPackageInstaller.InstallAsync(bigZip, installRoot, Token)).Succeeded);

        // 3. Symlink entry
        string symZip = PluginPackageBuilder.CreateZipWithSymlinkEntry(srcDir, scope.FilePath("zips/symlink.zip"));
        Assert.False((await PluginPackageInstaller.InstallAsync(symZip, installRoot, Token)).Succeeded);

        // 4. Reserved Windows name CON.dll
        string conZip = PluginPackageBuilder.CreateZipWithExtraEntry(srcDir, scope.FilePath("zips/con.zip"), "CON.dll", "reserved");
        Assert.False((await PluginPackageInstaller.InstallAsync(conZip, installRoot, Token)).Succeeded);

        // 5. Duplicate existing plugin ID
        string dupZip = PluginPackageBuilder.CreateZipFromDirectory(srcDir, scope.FilePath("zips/dup.zip"));
        Assert.False((await PluginPackageInstaller.InstallAsync(dupZip, installRoot, Token)).Succeeded);

        // 6. Declared-vs-actual zip-bomb mismatch (uncompressed size patched in ZIP headers)
        string bombZip = CreateDeclaredVsActualMismatchZip(srcDir, scope.FilePath("zips/bomb.zip"));
        Assert.False((await PluginPackageInstaller.InstallAsync(bombZip, installRoot, Token)).Succeeded);

        string parentDir = Path.GetDirectoryName(installRoot)!;
        Assert.Empty(Directory.GetDirectories(parentDir, ".mda-plugin-install-*"));
        Assert.True(File.Exists(Path.Combine(installRoot, "e2e.zip.base", "mda-plugin.json")));
    }

    [Fact]
    public async Task T2_F02_06_FailedConsumerRollsBackNewDependencyOnlyAndTamperedManifestFailsEnable()
    {
        using var scope = new E2ETempScope();
        string root = scope.Subdir("plugins");

        const string okPluginSrc = """
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;
            namespace E2E.OkDep;
            public sealed class OkPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext c, CancellationToken ct) => ValueTask.CompletedTask;
                public ValueTask StopAsync(CancellationToken ct) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
            """;

        const string failPluginSrc = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;
            namespace E2E.FailConsumer;
            public sealed class FailPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext c, CancellationToken ct) => throw new InvalidOperationException("Boom in B");
                public ValueTask StopAsync(CancellationToken ct) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            Path.Combine(root, "e2e.dep.a"),
            new PluginManifestSpec { Id = "e2e.dep.a", Name = "A", EntryAssembly = "E2E.DepA.dll", EntryType = "E2E.OkDep.OkPlugin" },
            okPluginSrc, cancellationToken: Token);

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            Path.Combine(root, "e2e.dep.c"),
            new PluginManifestSpec { Id = "e2e.dep.c", Name = "C", EntryAssembly = "E2E.DepC.dll", EntryType = "E2E.OkDep.OkPlugin" },
            okPluginSrc, cancellationToken: Token);

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            Path.Combine(root, "e2e.dep.b"),
            new PluginManifestSpec
            {
                Id = "e2e.dep.b",
                Name = "B",
                EntryAssembly = "E2E.DepB.dll",
                EntryType = "E2E.FailConsumer.FailPlugin",
                Dependencies = [new("e2e.dep.a", "1.0.0"), new("e2e.dep.c", "1.0.0")]
            },
            failPluginSrc, cancellationToken: Token);

        await using var manager = new PluginManager(new PluginHostInfo(new Version(0, 2, 0), 3, "en"), StandardCaps());
        Assert.True((await manager.RefreshAsync([root], Token)).Succeeded);
        Assert.True((await manager.EnableAsync("e2e.dep.a", Token)).Succeeded);

        var failB = await manager.EnableAsync("e2e.dep.b", Token);
        Assert.False(failB.Succeeded);
        Assert.Equal(PluginState.Active, manager.Plugins.Single(p => p.Id == "e2e.dep.a").State);
        Assert.Equal(PluginState.Disabled, manager.Plugins.Single(p => p.Id == "e2e.dep.c").State);

        // Tamper e2e.dep.c manifest on disk after RefreshAsync.
        string manifestC = Path.Combine(root, "e2e.dep.c", "mda-plugin.json");
        File.WriteAllText(manifestC, File.ReadAllText(manifestC).Replace("\"Name\": \"C\"", "\"Name\": \"C-Tampered\"") + "\n");
        var enableTampered = await manager.EnableAsync("e2e.dep.c", Token);
        Assert.False(enableTampered.Succeeded);
    }

    private static string CreateDeclaredVsActualMismatchZip(string baseDir, string destZip)
    {
        PluginPackageBuilder.CreateZipFromDirectory(baseDir, destZip);
        using (var zip = ZipFile.Open(destZip, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry("mda-plugin.json");
            entry?.Delete();
        }
        // Build a valid manifest with a different plugin ID and a payload entry, then corrupt uncompressed length in header.
        string tempDir = Path.Combine(Path.GetDirectoryName(destZip)!, "bomb-src-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            foreach (string f in Directory.EnumerateFiles(baseDir))
                File.Copy(f, Path.Combine(tempDir, Path.GetFileName(f)));
            string manifest = File.ReadAllText(Path.Combine(tempDir, "mda-plugin.json")).Replace("e2e.zip.base", "e2e.zip.bomb");
            File.WriteAllText(Path.Combine(tempDir, "mda-plugin.json"), manifest);
            File.WriteAllText(Path.Combine(tempDir, "payload.txt"), new string('A', 2048));
            PluginPackageBuilder.CreateZipFromDirectory(tempDir, destZip);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }

        byte[] zipBytes = File.ReadAllBytes(destZip);
        byte[] nameBytes = Encoding.ASCII.GetBytes("payload.txt");
        for (int i = 0; i <= zipBytes.Length - nameBytes.Length - 30; i++)
        {
            // Local file header PK\x03\x04 -> uncompressed size at offset +22
            if (zipBytes[i] == 0x50 && zipBytes[i + 1] == 0x4B && zipBytes[i + 2] == 0x03 && zipBytes[i + 3] == 0x04
                && i + 30 + nameBytes.Length <= zipBytes.Length
                && zipBytes.AsSpan(i + 30, nameBytes.Length).SequenceEqual(nameBytes))
            {
                BitConverter.GetBytes(4096u).CopyTo(zipBytes, i + 22);
            }
            // Central directory header PK\x01\x02 -> uncompressed size at offset +24
            if (zipBytes[i] == 0x50 && zipBytes[i + 1] == 0x4B && zipBytes[i + 2] == 0x01 && zipBytes[i + 3] == 0x02
                && i + 46 + nameBytes.Length <= zipBytes.Length
                && zipBytes.AsSpan(i + 46, nameBytes.Length).SequenceEqual(nameBytes))
            {
                BitConverter.GetBytes(4096u).CopyTo(zipBytes, i + 24);
            }
        }
        File.WriteAllBytes(destZip, zipBytes);
        return destZip;
    }
}
