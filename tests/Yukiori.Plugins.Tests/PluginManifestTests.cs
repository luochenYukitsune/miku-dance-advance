// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Yukiori.Plugins.Tests;

public sealed class PluginManifestTests
{
    [Fact]
    public void PluginManager_rejects_api_version_other_than_3()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new PluginManager(new PluginHostInfo(new Version(0, 1, 22), 1, "zh-CN"), []));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new PluginManager(new PluginHostInfo(new Version(0, 1, 22), 2, "zh-CN"), []));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new PluginManager(new PluginHostInfo(new Version(0, 1, 22), 4, "zh-CN"), []));
    }

    [Theory(Timeout = 15_000)]
    [InlineData(1)]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(4)]
    public async Task Manifest_rejects_non_v3_apiVersion_in_discovery_and_installer(int apiVersion)
    {
        var workspace = new ManifestWorkspace();
        var dir = workspace.WriteRawPlugin("bad-api", new
        {
            schemaVersion = 1,
            id = "bad-api",
            name = "Bad API",
            version = "1.0.0",
            entryAssembly = "Yukiori.PluginFixture.dll",
            entryType = "Yukiori.PluginFixture.CommandPlugin",
            apiVersion,
            minimumHostVersion = "0.1.0",
            dependencies = Array.Empty<object>(),
            capabilities = new[] { PluginCapabilities.EditorCommands }
        });

        await using var manager = CreateAllCapabilitiesManager();
        var refresh = await manager.RefreshAsync([workspace.Root], TestContext.Current.CancellationToken);
        Assert.True(refresh.Succeeded, refresh.Diagnostic);
        var plugin = Assert.Single(manager.Plugins);
        Assert.Equal(PluginState.Incompatible, plugin.State);
        Assert.Contains("apiVersion", plugin.Diagnostic, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(dir + ".constructed.txt"));

        // Installer must also reject API 1 / 0 / 2 / 4 packages before installing.
        var zipPath = workspace.CreateZipFromDirectory(dir);
        var installRoot = Path.Combine(workspace.Root, "installed");
        var installResult = await PluginPackageInstaller.InstallAsync(zipPath, installRoot, TestContext.Current.CancellationToken);
        Assert.False(installResult.Succeeded);
        Assert.Contains("apiVersion", installResult.Diagnostic, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(installRoot));
    }

    [Theory(Timeout = 15_000)]
    [InlineData("unknown-capability")]
    [InlineData("missing-capabilities")]
    [InlineData("provides-styles-without-cap")]
    [InlineData("entry-type-whitespace")]
    public async Task Strict_v3_manifest_validation_rejects_invalid_declarations(string reason)
    {
        var workspace = new ManifestWorkspace();
        object payload = reason switch
        {
            "unknown-capability" => new
            {
                schemaVersion = 1,
                id = "invalid-cap",
                name = "Invalid Cap",
                version = "1.0.0",
                entryAssembly = "Yukiori.PluginFixture.dll",
                entryType = "Yukiori.PluginFixture.CommandPlugin",
                apiVersion = 3,
                minimumHostVersion = "0.1.0",
                dependencies = Array.Empty<object>(),
                capabilities = new[] { "not.a.real.capability" }
            },
            "missing-capabilities" => new
            {
                schemaVersion = 1,
                id = "missing-caps",
                name = "Missing Caps",
                version = "1.0.0",
                entryAssembly = "Yukiori.PluginFixture.dll",
                entryType = "Yukiori.PluginFixture.CommandPlugin",
                apiVersion = 3,
                minimumHostVersion = "0.1.0",
                dependencies = Array.Empty<object>()
            },
            "provides-styles-without-cap" => new
            {
                schemaVersion = 1,
                id = "style-no-cap",
                name = "Style No Cap",
                version = "1.0.0",
                entryAssembly = "Yukiori.PluginFixture.dll",
                entryType = "Yukiori.PluginFixture.CommandPlugin",
                apiVersion = 3,
                minimumHostVersion = "0.1.0",
                dependencies = Array.Empty<object>(),
                capabilities = new[] { PluginCapabilities.EditorCommands },
                providesStyles = new[] { "my-style" }
            },
            "entry-type-whitespace" => new
            {
                schemaVersion = 1,
                id = "ws-entry",
                name = "WS Entry",
                version = "1.0.0",
                entryAssembly = "Yukiori.PluginFixture.dll",
                entryType = "Yukiori.PluginFixture.CommandPlugin ",
                apiVersion = 3,
                minimumHostVersion = "0.1.0",
                dependencies = Array.Empty<object>(),
                capabilities = new[] { PluginCapabilities.EditorCommands }
            },
            _ => throw new ArgumentOutOfRangeException(nameof(reason))
        };

        workspace.WriteRawPlugin("case-" + reason, payload);
        await using var manager = CreateAllCapabilitiesManager();
        var refresh = await manager.RefreshAsync([workspace.Root], TestContext.Current.CancellationToken);
        Assert.True(refresh.Succeeded, refresh.Diagnostic);
        var plugin = Assert.Single(manager.Plugins);
        Assert.Equal(PluginState.Incompatible, plugin.State);
    }

    [Fact(Timeout = 15_000)]
    public async Task Manifest_accepts_all_21_whitelisted_capabilities()
    {
        var workspace = new ManifestWorkspace();
        workspace.WriteRawPlugin("all-caps", new
        {
            schemaVersion = 1,
            id = "all-caps",
            name = "All Capabilities",
            version = "1.0.0",
            entryAssembly = "Yukiori.PluginFixture.dll",
            entryType = "Yukiori.PluginFixture.CommandPlugin",
            apiVersion = 3,
            minimumHostVersion = "0.1.0",
            dependencies = Array.Empty<object>(),
            capabilities = PluginCapabilities.All.ToArray(),
            providesStyles = new[] { "sample" }
        });

        await using var manager = CreateAllCapabilitiesManager();
        var refresh = await manager.RefreshAsync([workspace.Root], TestContext.Current.CancellationToken);
        Assert.True(refresh.Succeeded, refresh.Diagnostic);
        var plugin = Assert.Single(manager.Plugins);
        Assert.Equal(PluginState.Disabled, plugin.State);
        Assert.Equal(21, plugin.Capabilities!.Count);
    }

    [Theory]
    [InlineData(3, "IMdaPlugin", false, true)]
    [InlineData(3, "IMdaPlugin", true, false)]
    [InlineData(3, "IRenderingStyleProvider", false, false)]
    [InlineData(3, "ISkyEnvironmentProvider", false, true)]
    [InlineData(4, "StyleShaderModule", false, false)]
    [InlineData(4, "IModernV2RenderingStyleDefinition", true, true)]
    public async Task DiscoveryChecksStyleAbiBeforeActivationEvenWithoutProvidedStyleIds(
        int contractMajor, string referencedType, bool declaresStyles, bool compatible)
    {
        var workspace = new ManifestWorkspace();
        var dir = workspace.WriteRawPlugin("probe", new
        {
            schemaVersion = 1, id = "probe", name = "Probe", version = "1.0.0",
            entryAssembly = "Yukiori.PluginFixture.dll", entryType = "Yukiori.PluginFixture.CommandPlugin",
            apiVersion = 3, minimumHostVersion = "0.1.0", dependencies = Array.Empty<string>(),
            capabilities = new[] { declaresStyles ? PluginCapabilities.RenderingStyles : PluginCapabilities.EditorCommands }
        });

        // Discovery inspects metadata only. Include a renamed private image behind
        // a current entry to test both the capability and the type-reference gate.
        string path = Path.Combine(dir, declaresStyles ? "Yukiori.PluginFixture.dll" : "private.bin");
        var md = new MetadataBuilder();
        md.AddModule(0, md.GetOrAddString("Probe.dll"), md.GetOrAddGuid(Guid.NewGuid()), default, default);
        md.AddAssembly(md.GetOrAddString("Probe"), new Version(1, 0, 0, 0), default, default, 0, default);
        var reference = md.AddAssemblyReference(md.GetOrAddString("Yukiori.Plugins.Contracts"),
            new Version(contractMajor, 0, 0, 0), default, default, 0, default);
        md.AddTypeReference(reference, md.GetOrAddString("Yukiori.Plugins.Contracts"), md.GetOrAddString(referencedType));
        var image = new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(md), new BlobBuilder());
        var bytes = new BlobBuilder();
        image.Serialize(bytes);
        File.WriteAllBytes(path, bytes.ToArray());

        await using var manager = CreateAllCapabilitiesManager();
        var token = TestContext.Current.CancellationToken;
        Assert.True((await manager.RefreshAsync([workspace.Root], token)).Succeeded);
        var plugin = Assert.Single(manager.Plugins);
        Assert.Equal(compatible ? PluginState.Disabled : PluginState.Incompatible, plugin.State);
        Assert.Equal(!compatible, plugin.RequiresStyleMigration);
        if (!compatible)
        {
            Assert.Contains("IModernV2RenderingStyleDefinition", plugin.Diagnostic);
            Assert.False((await manager.EnableAsync(plugin.Id, token)).Succeeded);
        }
    }

    private static PluginManager CreateAllCapabilitiesManager() => new(
        new PluginHostInfo(new Version(0, 1, 22), 3, "zh-CN"),
        PluginCapabilities.All.Select(id => id == PluginCapabilities.EditorCommands
            ? new PluginCapability(id, typeof(IPluginCommand))
            : new PluginCapability(id)));

    private sealed class ManifestWorkspace
    {
        public ManifestWorkspace([CallerMemberName] string testName = "")
        {
            Root = Path.Combine(Path.GetTempPath(), "MDA", "Tests", "Plugins", $"{testName}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Root);
        }

        public string Root { get; }

        public string WriteRawPlugin(string folderName, object manifestPayload)
        {
            var source = Path.Combine(AppContext.BaseDirectory, "PluginFixtures");
            var dir = Path.Combine(Root, folderName);
            Directory.CreateDirectory(dir);
            foreach (var file in Directory.EnumerateFiles(source))
                File.Copy(file, Path.Combine(dir, Path.GetFileName(file)));
            File.WriteAllText(Path.Combine(dir, "mda-plugin.json"), JsonSerializer.Serialize(manifestPayload));
            return dir;
        }

        public string CreateZipFromDirectory(string dir)
        {
            var zipPath = Path.Combine(Root, Guid.NewGuid().ToString("N") + ".zip");
            using var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                archive.CreateEntryFromFile(file, Path.GetRelativePath(dir, file).Replace('\\', '/'));
            return zipPath;
        }
    }
}
