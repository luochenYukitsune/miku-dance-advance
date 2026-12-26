// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Mda.App;
using Xunit;

namespace Mda.Testing;

public sealed class EditorTestHostTests
{
    [Fact]
    public void WorkerBindsAllEditorDefaultsBeforeServicesRun()
    {
        var paths = EditorUserDataPaths.Current;
        string cache = Path.GetFullPath(Environment.GetEnvironmentVariable("ModernCacheRoot")!);
        string root = paths.RootDirectory;
        Assert.Equal(Path.Combine(cache, "editor-tests"), Path.GetDirectoryName(root));
        Assert.StartsWith($"{Environment.ProcessId}-", Path.GetFileName(root), StringComparison.Ordinal);
        Assert.True(Directory.Exists(root));
        Assert.False(paths.IsConfigured);
        Assert.Equal(Path.Combine(root, "editor-preferences.json"), EditorPreferences.DefaultPath);
        Assert.Equal(Path.Combine(root, "editor-output.json"), EditorPreferences.DefaultOutputPath);
        Assert.Equal(Path.Combine(root, "editor-preview-presets.json"), EditorPreferences.DefaultPreviewPresetsPath);
        Assert.Equal(Path.Combine(root, "Recovery"), EditorPreferences.DefaultRecoveryDirectory);
        Assert.Equal(Path.Combine(root, "ProjectCache"), EditorProjectWorkspace.CacheDirectory);
        Assert.Equal(Path.Combine(root, "Plugins-v3"), paths.PluginDirectory);
        Assert.Equal(Path.Combine(root, "Updates"), paths.UpdateDirectory);
        Assert.Equal(Path.Combine(root, "Logs", "Export"), paths.ExportLogDirectory);
        Assert.Equal(Path.Combine(root, ".mda-user-data.ini"), paths.MarkerPath);
        Assert.False(File.Exists(paths.MarkerPath));

        string replacement = Path.Combine(root, "second-host");
        Assert.Throws<InvalidOperationException>(() => EditorUserDataPaths.InitializeTestHost(replacement));
        Assert.False(Directory.Exists(replacement));
        Assert.Same(paths, EditorUserDataPaths.ResolveProduction());
        Assert.Throws<InvalidOperationException>(paths.InitializeProduction);
        Assert.Same(paths, EditorUserDataPaths.Current);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("relative")]
    [InlineData(@"\\server\share")]
    public void MissingOrUntrustedCacheCannotSelectUserDefaults(string? cache)
    {
        var assembly = typeof(EditorTestHostTests).Assembly;
        Assert.Throws<InvalidOperationException>(() => EditorTestHost.ValidateCache(cache, null,
            assembly.Location, assembly.GetName().Name!));
    }

    [Fact]
    public void WorkerDirectoryRequiresANormalizedChildOfTheTestCache()
    {
        string mixed = EditorUserDataPaths.Current.RootDirectory + "/.modern";
        string parent = Path.Combine(Path.GetFullPath(mixed), "editor-tests");
        EditorTestHost.RequireWorkerDirectory(mixed, Path.Combine(parent, "worker"));
        Assert.Throws<InvalidOperationException>(() => EditorTestHost.RequireWorkerDirectory(mixed, parent));
        Assert.Throws<InvalidOperationException>(() => EditorTestHost.RequireWorkerDirectory(mixed,
            Path.Combine(parent + "-other", "worker")));
        Assert.Throws<InvalidOperationException>(() => EditorTestHost.RequireWorkerDirectory(mixed,
            Path.Combine(parent, "worker", "..")));
        Assert.Throws<InvalidOperationException>(() => EditorTestHost.RequireWorkerDirectory(mixed,
            Path.Combine(parent, "..", "outside")));
        Assert.Throws<InvalidOperationException>(() => EditorTestHost.RequireWorkerDirectory(mixed, "relative"));
    }

    [Fact]
    public void OutputAndWorkspaceMustAgreeOnTheCacheBoundary()
    {
        string workspace = EditorUserDataPaths.Current.RootDirectory;
        string cache = Path.Combine(workspace, ".dev-cache", "task");
        const string name = "Example.Tests";
        string location = Path.Combine(cache, "bin", name, "Debug", name + ".dll");
        Assert.Equal(cache, EditorTestHost.ValidateCache(cache, workspace, location, name));
        Assert.Throws<InvalidOperationException>(() => EditorTestHost.ValidateCache(cache, workspace,
            Path.Combine(cache, "bin", name + ".other", "foreign.dll"), name));
        Assert.Throws<InvalidOperationException>(() => EditorTestHost.ValidateCache(cache, workspace,
            Path.Combine(cache, "bin", name, "..", "foreign.dll"), name));
        Assert.Throws<InvalidOperationException>(() => EditorTestHost.ValidateCache(cache, workspace + "-other", location, name));
        Assert.Throws<InvalidOperationException>(() => EditorTestHost.ValidateCache(cache, workspace, "", name));
    }
}
