// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Yukiori.Plugins.Tests;

public sealed class PluginPackageInstallTests
{
    [Theory(Timeout = 15_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Actual_example_zip_installs_from_root_or_wrapper_and_starts_disabled(bool wrapper)
    {
        var workspace = new InstallWorkspace();
        var source = Path.Combine(AppContext.BaseDirectory, "ExamplePlugin");
        var archive = workspace.CreateArchive(source, wrapper ? "Mda.HelloPlugin-1.0/" : "");

        var result = await PluginPackageInstaller.InstallAsync(archive, workspace.Installation,
            TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Diagnostic);
        Assert.Equal("mda.hello", result.PluginId);
        Assert.Equal(Path.Combine(workspace.Installation, "mda.hello"), result.Directory);
        Assert.Equal(File.ReadAllBytes(Path.Combine(source, "Mda.HelloPlugin.dll")),
            File.ReadAllBytes(Path.Combine(result.Directory!, "Mda.HelloPlugin.dll")));
        Assert.False(File.Exists(Path.Combine(result.Directory!, Path.GetFileName(archive))));
        Assert.Equal("mda.hello", Path.GetFileName(Assert.Single(Directory.EnumerateDirectories(workspace.Installation))));
        await using var manager = CreateManager();
        Assert.True((await manager.RefreshAsync([workspace.Installation], TestContext.Current.CancellationToken)).Succeeded);
        Assert.Equal(PluginState.Disabled, Assert.Single(manager.Plugins).State);
        Assert.Empty(manager.Extensions.GetExtensions<IPluginCommand>("editor.commands"));
        Assert.True((await manager.EnableAsync("mda.hello", TestContext.Current.CancellationToken)).Succeeded);
        Assert.Equal("hello", Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>("editor.commands")).RegistrationId);
        Assert.True((await manager.DisableAsync("mda.hello", TestContext.Current.CancellationToken)).Succeeded);
        workspace.AssertNoStagingDirectories();
    }

    [Fact(Timeout = 15_000)]
    public async Task Installation_and_discovery_do_not_construct_plugin_code()
    {
        var workspace = new InstallWorkspace();
        var archive = workspace.CreateFixtureArchive();

        var result = await PluginPackageInstaller.InstallAsync(archive, workspace.Installation,
            TestContext.Current.CancellationToken);

        Assert.True(result.Succeeded, result.Diagnostic);
        await using var manager = CreateManager();
        Assert.True((await manager.RefreshAsync([workspace.Installation], TestContext.Current.CancellationToken)).Succeeded);
        Assert.Equal(PluginState.Disabled, Assert.Single(manager.Plugins).State);
        Assert.False(File.Exists(Path.Combine(result.Directory!, "constructed.txt")));
        Assert.False(File.Exists(Path.Combine(result.Directory!, "started.txt")));
        Assert.Empty(manager.Extensions.GetExtensions<IPluginCommand>("editor.commands"));
        workspace.AssertNoStagingDirectories();
    }

    [Theory(Timeout = 15_000)]
    [InlineData("../outside.txt")]
    [InlineData("/absolute.txt")]
    [InlineData("C:/outside.txt")]
    [InlineData("file.txt:stream")]
    [InlineData("inner/../../outside.txt")]
    [InlineData("..\\outside.txt")]
    public async Task Unsafe_relative_paths_are_rejected_without_writing_outside_the_package(string entryName)
    {
        var workspace = new InstallWorkspace();
        var archive = workspace.CreateFixtureArchive(extraEntry: entryName);

        var result = await PluginPackageInstaller.InstallAsync(archive, workspace.Installation,
            TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.False(Directory.Exists(workspace.Installation));
        Assert.False(File.Exists(Path.Combine(workspace.Root, "outside.txt")));
        workspace.AssertNoStagingDirectories();
    }

    [Fact(Timeout = 15_000)]
    public async Task Duplicate_paths_and_symbolic_link_entries_are_rejected()
    {
        var workspace = new InstallWorkspace();
        var duplicate = workspace.CreateFixtureArchive(extraEntry: "asset.txt");
        using (var archive = ZipFile.Open(duplicate, ZipArchiveMode.Update))
            WriteEntry(archive, "ASSET.TXT", "duplicate");
        var linked = workspace.CreateFixtureArchive();
        using (var archive = ZipFile.Open(linked, ZipArchiveMode.Update))
        {
            var entry = archive.CreateEntry("linked.txt");
            entry.ExternalAttributes = unchecked((int)0xA1FF0000);
            using var writer = new StreamWriter(entry.Open());
            writer.Write("../outside.txt");
        }

        Assert.False((await PluginPackageInstaller.InstallAsync(duplicate, workspace.Installation,
            TestContext.Current.CancellationToken)).Succeeded);
        Assert.False((await PluginPackageInstaller.InstallAsync(linked, workspace.Installation,
            TestContext.Current.CancellationToken)).Succeeded);
        Assert.False(Directory.Exists(workspace.Installation));
        workspace.AssertNoStagingDirectories();
    }

    [Fact(Timeout = 15_000)]
    public async Task Existing_plugin_is_preserved_and_a_second_install_is_rejected()
    {
        var workspace = new InstallWorkspace();
        var archive = workspace.CreateFixtureArchive();
        var first = await PluginPackageInstaller.InstallAsync(archive, workspace.Installation,
            TestContext.Current.CancellationToken);
        Assert.True(first.Succeeded, first.Diagnostic);
        var manifestPath = Path.Combine(first.Directory!, "mda-plugin.json");
        var originalManifest = File.ReadAllBytes(manifestPath);
        var sentinel = Path.Combine(first.Directory!, "keep.txt");
        File.WriteAllText(sentinel, "existing-plugin-owned-content");

        var second = await PluginPackageInstaller.InstallAsync(archive, workspace.Installation,
            TestContext.Current.CancellationToken);

        Assert.False(second.Succeeded);
        Assert.Contains("already exists", second.Diagnostic, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(originalManifest, File.ReadAllBytes(manifestPath));
        Assert.Equal("existing-plugin-owned-content", File.ReadAllText(sentinel));
        Assert.Single(Directory.EnumerateDirectories(workspace.Installation));
        workspace.AssertNoStagingDirectories();
    }

    [Fact(Timeout = 15_000)]
    public async Task A_plugin_id_reserved_by_another_discovery_root_is_not_installed()
    {
        var workspace = new InstallWorkspace();
        var otherPlugin = Path.Combine(workspace.Root, "application-plugins", "install-probe");
        Directory.CreateDirectory(otherPlugin);
        var sentinel = Path.Combine(otherPlugin, "keep.txt");
        File.WriteAllText(sentinel, "separate-root-owned-content");
        var archive = workspace.CreateFixtureArchive();

        var result = await PluginPackageInstaller.InstallAsync(archive, workspace.Installation,
            ["invalid:unrelated", "install-probe"], TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Contains("already exists", result.Diagnostic, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(workspace.Installation));
        Assert.Equal("separate-root-owned-content", File.ReadAllText(sentinel));
        workspace.AssertNoStagingDirectories();
    }

    [Fact(Timeout = 15_000)]
    public async Task An_existing_manifest_id_is_preserved_even_when_its_folder_was_manually_renamed()
    {
        var workspace = new InstallWorkspace();
        var archive = workspace.CreateFixtureArchive();
        var first = await PluginPackageInstaller.InstallAsync(archive, workspace.Installation,
            TestContext.Current.CancellationToken);
        Assert.True(first.Succeeded, first.Diagnostic);
        var manualDirectory = Path.Combine(workspace.Installation, "manually-named-folder");
        Directory.Move(first.Directory!, manualDirectory);
        var manifestPath = Path.Combine(manualDirectory, "mda-plugin.json");
        var originalManifest = File.ReadAllBytes(manifestPath);
        var malformedDirectory = Path.Combine(workspace.Installation, "unrelated-invalid-folder");
        Directory.CreateDirectory(malformedDirectory);
        File.WriteAllText(Path.Combine(malformedDirectory, "mda-plugin.json"), "malformed manifest");

        var result = await PluginPackageInstaller.InstallAsync(archive, workspace.Installation,
            TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Contains("already exists", result.Diagnostic, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.Combine(workspace.Installation, "install-probe")));
        Assert.Equal(originalManifest, File.ReadAllBytes(manifestPath));
        Assert.Equal("malformed manifest", File.ReadAllText(Path.Combine(malformedDirectory, "mda-plugin.json")));
        workspace.AssertNoStagingDirectories();
    }

    [Fact(Timeout = 15_000)]
    public async Task Invalid_manifest_cleans_extracted_staging_and_preserves_other_plugins()
    {
        var workspace = new InstallWorkspace();
        var existing = Path.Combine(workspace.Installation, "existing");
        Directory.CreateDirectory(existing);
        File.WriteAllText(Path.Combine(existing, "keep.txt"), "unchanged");
        var archive = workspace.CreateFixtureArchive(schemaVersion: 2);

        var result = await PluginPackageInstaller.InstallAsync(archive, workspace.Installation,
            TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Contains("schemaVersion", result.Diagnostic, StringComparison.Ordinal);
        Assert.Equal("unchanged", File.ReadAllText(Path.Combine(existing, "keep.txt")));
        Assert.Equal(existing, Assert.Single(Directory.EnumerateDirectories(workspace.Installation)));
        workspace.AssertNoStagingDirectories();
    }

    [Theory(Timeout = 15_000)]
    [InlineData("readme.txt")]
    [InlineData("other/mda-plugin.json")]
    public async Task A_wrapper_cannot_hide_unrelated_siblings_or_a_second_manifest(string sibling)
    {
        var workspace = new InstallWorkspace();
        var archive = workspace.CreateArchive(Path.Combine(AppContext.BaseDirectory, "ExamplePlugin"), "wrapper/");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Update))
            WriteEntry(zip, sibling, "outside package");

        var result = await PluginPackageInstaller.InstallAsync(archive, workspace.Installation,
            TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.False(Directory.Exists(workspace.Installation));
        workspace.AssertNoStagingDirectories();
    }

    [Fact(Timeout = 15_000)]
    public async Task Entry_count_and_declared_expanded_entry_size_are_bounded_before_extraction()
    {
        var workspace = new InstallWorkspace();
        var manyEntries = Path.Combine(workspace.Root, "too-many.zip");
        using (var archive = ZipFile.Open(manyEntries, ZipArchiveMode.Create))
            for (var index = 0; index < 2049; index++)
                archive.CreateEntry($"entry-{index}.txt");
        var oversized = workspace.CreateFixtureArchive();
        using (var archive = ZipFile.Open(oversized, ZipArchiveMode.Update))
        {
            using var stream = archive.CreateEntry("oversized.bin", CompressionLevel.Fastest).Open();
            var buffer = new byte[1024 * 1024];
            for (var index = 0; index < 64; index++)
                stream.Write(buffer);
            stream.WriteByte(0);
        }

        var countResult = await PluginPackageInstaller.InstallAsync(manyEntries, workspace.Installation,
            TestContext.Current.CancellationToken);
        var sizeResult = await PluginPackageInstaller.InstallAsync(oversized, workspace.Installation,
            TestContext.Current.CancellationToken);

        Assert.False(countResult.Succeeded);
        Assert.Contains("2048", countResult.Diagnostic, StringComparison.Ordinal);
        Assert.False(sizeResult.Succeeded);
        Assert.Contains("64 MiB", sizeResult.Diagnostic, StringComparison.Ordinal);
        Assert.False(Directory.Exists(workspace.Installation));
        workspace.AssertNoStagingDirectories();
    }

    [Fact(Timeout = 15_000)]
    public async Task Requested_cancellation_does_not_install_or_leave_staging()
    {
        var workspace = new InstallWorkspace();
        var archive = workspace.CreateFixtureArchive();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PluginPackageInstaller.InstallAsync(archive, workspace.Installation, cancellation.Token));

        Assert.False(Directory.Exists(workspace.Installation));
        workspace.AssertNoStagingDirectories();
    }

    [Fact(Timeout = 15_000)]
    public async Task Reparse_point_installation_directory_and_target_plugin_directory_are_rejected_without_elevation()
    {
        var workspace = new InstallWorkspace();
        var archive = workspace.CreateFixtureArchive();
        var externalTarget = Path.Combine(workspace.Root, "external-target");
        Directory.CreateDirectory(externalTarget);
        var sentinel = Path.Combine(externalTarget, "sentinel.txt");
        File.WriteAllText(sentinel, "external-untouched");

        // 1. Installation root itself is a non-elevated directory junction / symlink.
        CreateNonElevatedDirectoryLink(workspace.Installation, externalTarget);
        try
        {
            var rootResult = await PluginPackageInstaller.InstallAsync(archive, workspace.Installation,
                TestContext.Current.CancellationToken);
            Assert.False(rootResult.Succeeded);
            Assert.Equal("external-untouched", File.ReadAllText(sentinel));
            Assert.Single(Directory.EnumerateFileSystemEntries(externalTarget));
            workspace.AssertNoStagingDirectories();
        }
        finally
        {
            RemoveDirectoryLink(workspace.Installation);
        }

        // 2. Target plugin folder inside installation root is a non-elevated directory junction / symlink.
        Directory.CreateDirectory(workspace.Installation);
        var targetLink = Path.Combine(workspace.Installation, "install-probe");
        CreateNonElevatedDirectoryLink(targetLink, externalTarget);
        try
        {
            var targetResult = await PluginPackageInstaller.InstallAsync(archive, workspace.Installation,
                TestContext.Current.CancellationToken);
            Assert.False(targetResult.Succeeded);
            Assert.Equal("external-untouched", File.ReadAllText(sentinel));
            Assert.Single(Directory.EnumerateFileSystemEntries(externalTarget));
            workspace.AssertNoStagingDirectories();
        }
        finally
        {
            RemoveDirectoryLink(targetLink);
        }
    }

    [Fact(Timeout = 15_000)]
    public async Task Plugin_deployment_lifecycle_verifies_disabled_discovery_enable_disable_repeat_disable_and_failed_upgrade_rollback()
    {
        var workspace = new InstallWorkspace();
        var source = Path.Combine(AppContext.BaseDirectory, "ExamplePlugin");
        var archive = workspace.CreateArchive(source);

        var installed = await PluginPackageInstaller.InstallAsync(archive, workspace.Installation,
            TestContext.Current.CancellationToken);
        Assert.True(installed.Succeeded, installed.Diagnostic);
        var deployedAssembly = Path.Combine(installed.Directory!, "Mda.HelloPlugin.dll");
        var originalBytes = File.ReadAllBytes(deployedAssembly);

        await using (var manager = CreateManager())
        {
            Assert.True((await manager.RefreshAsync([workspace.Installation], TestContext.Current.CancellationToken)).Succeeded);
            Assert.Equal(PluginState.Disabled, Assert.Single(manager.Plugins).State);
            Assert.Empty(manager.Extensions.GetExtensions<IPluginCommand>("editor.commands"));

            Assert.True((await manager.EnableAsync("mda.hello", TestContext.Current.CancellationToken)).Succeeded);
            var command = Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>("editor.commands"));
            var loadContext = AssemblyLoadContext.GetLoadContext(command.Value.GetType().Assembly);
            Assert.NotNull(loadContext);
            Assert.True(loadContext.IsCollectible);
            var unloading = false;
            loadContext.Unloading += _ => unloading = true;

            var execution = await command.Value.ExecuteAsync(
                new PluginCommandContext("zh-CN", WorkspaceSelectionSummary.Empty, null),
                TestContext.Current.CancellationToken);
            Assert.Equal("hello", command.RegistrationId);
            Assert.Contains("3", execution.Message, StringComparison.Ordinal);

            Assert.True((await manager.DisableAsync("mda.hello", TestContext.Current.CancellationToken)).Succeeded);
            Assert.True(unloading);
            Assert.Empty(manager.Extensions.GetExtensions<IPluginCommand>("editor.commands"));

            // Repeated disable stays safe and idempotent.
            Assert.True((await manager.DisableAsync("mda.hello", TestContext.Current.CancellationToken)).Succeeded);
            Assert.Equal(PluginState.Disabled, Assert.Single(manager.Plugins).State);
        }

        // Failed upgrade attempts (invalid schema or colliding plugin ID) must roll back staging and preserve deployed bytes.
        var badSchemaUpgrade = workspace.CreateFixtureArchive(schemaVersion: 99);
        Assert.False((await PluginPackageInstaller.InstallAsync(badSchemaUpgrade, workspace.Installation,
            TestContext.Current.CancellationToken)).Succeeded);
        Assert.False((await PluginPackageInstaller.InstallAsync(archive, workspace.Installation,
            TestContext.Current.CancellationToken)).Succeeded);
        Assert.Equal(originalBytes, File.ReadAllBytes(deployedAssembly));
        workspace.AssertNoStagingDirectories();
    }

    private static void CreateNonElevatedDirectoryLink(string linkPath, string targetDirectory)
    {
        if (OperatingSystem.IsWindows())
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetDirectory}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            Assert.NotNull(process);
            process.WaitForExit(15_000);
            Assert.Equal(0, process.ExitCode);
            Assert.True((File.GetAttributes(linkPath) & FileAttributes.ReparsePoint) != 0);
        }
        else
        {
            Directory.CreateSymbolicLink(linkPath, targetDirectory);
        }
    }

    private static void RemoveDirectoryLink(string linkPath)
    {
        if (!Directory.Exists(linkPath))
            return;
        if (OperatingSystem.IsWindows())
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c rmdir \"{linkPath}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            });
            process?.WaitForExit(15_000);
        }
        else
        {
            Directory.Delete(linkPath, recursive: false);
        }
    }

    private static PluginManager CreateManager() => new(new(new Version(0, 1, 22), 3, "zh-CN"),
        [new("editor.commands", typeof(IPluginCommand))]);

    private static void WriteEntry(ZipArchive archive, string name, string content)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name).Open());
        writer.Write(content);
    }

    private sealed class InstallWorkspace
    {
        internal InstallWorkspace([CallerMemberName] string testName = "")
        {
            Root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "MDA", "Tests", "Plugins", $"{testName}-{Guid.NewGuid():N}"));
            Directory.CreateDirectory(Root);
            Installation = Path.Combine(Root, "plugins");
        }

        internal string Root { get; }
        internal string Installation { get; }

        internal string CreateArchive(string source, string prefix = "")
        {
            Assert.True(Directory.Exists(source), "The actual compiled plugin package is missing.");
            var path = Path.Combine(Root, Guid.NewGuid().ToString("N") + ".zip");
            using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                archive.CreateEntryFromFile(file, prefix + Path.GetRelativePath(source, file).Replace('\\', '/'));
            return path;
        }

        internal string CreateFixtureArchive(int schemaVersion = 1, int apiVersion = 3, string? extraEntry = null)
        {
            var archivePath = CreateArchive(Path.Combine(AppContext.BaseDirectory, "PluginFixtures"));
            using var archive = ZipFile.Open(archivePath, ZipArchiveMode.Update);
            WriteEntry(archive, "mda-plugin.json", JsonSerializer.Serialize(new
            {
                schemaVersion,
                id = "install-probe",
                name = "Install fixture",
                version = "1.0.0",
                entryAssembly = "Yukiori.PluginFixture.dll",
                entryType = "Yukiori.PluginFixture.CommandPlugin",
                apiVersion,
                minimumHostVersion = "0.1.0",
                capabilities = new[] { "editor.commands" },
            }));
            if (extraEntry is not null)
                WriteEntry(archive, extraEntry, "archive content");
            return archivePath;
        }

        internal void AssertNoStagingDirectories() =>
            Assert.Empty(Directory.EnumerateDirectories(Root, ".mda-plugin-install-*"));
    }
}
