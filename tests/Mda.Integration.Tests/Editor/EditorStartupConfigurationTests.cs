// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Styling;
using Avalonia.Threading;
using Mda.App;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class EditorStartupConfigurationTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    [Fact]
    public async Task ControlledConfigurationDefaultsToNoPersistenceAndConstructionDoesNotCreateDirectories() => await session.Dispatch(() =>
    {
        string directory = Path.Combine(Path.GetTempPath(), "mda-startup-configuration-" + Guid.NewGuid().ToString("N"));
        var preferences = new EditorPreferences { RecoveryDirectory = Path.Combine(directory, "recovery") };
        var configuration = new EditorStartupConfiguration(preferences, Path.Combine(directory, "cache"));
        Assert.False(configuration.PersistPreferences);
        configuration.Validate();
        Assert.False(Directory.Exists(directory));
        return true;
    }, TestContext.Current.CancellationToken);

    [Fact]
    public async Task InvalidControlledConfigurationIsRejectedBeforeStartupOrDirectoryCreation() => await session.Dispatch(() =>
    {
        string cache = Path.Combine(Path.GetTempPath(), "mda-startup-configuration-" + Guid.NewGuid().ToString("N"));
        Assert.Throws<ArgumentNullException>(() => new EditorStartupConfiguration(null!, cache).Validate());
        Assert.ThrowsAny<ArgumentException>(() => new EditorStartupConfiguration(new(), "relative-cache").Validate());
        Assert.ThrowsAny<ArgumentException>(() => new EditorStartupConfiguration(new() { RecoveryDirectory = "relative-recovery" }, cache).Validate());
        Assert.False(Directory.Exists(cache));
        return true;
    }, TestContext.Current.CancellationToken);

    [Fact]
    public async Task LightThemePreferenceIsAppliedToStartupWindowBeforeFirstShow() => await session.Dispatch(() =>
    {
        string before = EditorLocalization.CurrentLanguage;
        string directory = Path.Combine(Path.GetTempPath(), "mda-startup-theme-preapply-" + Guid.NewGuid().ToString("N"));
        var preferences = new EditorPreferences
        {
            ThemeIndex = 1,
            Language = "en",
            RecoveryDirectory = Path.Combine(directory, "recovery")
        };
        var configuration = new EditorStartupConfiguration(preferences, Path.Combine(directory, "cache"));
        var lifetime = new FakeStartupLifetime();
        // Even an unusable installation must not be read by an explicitly configured host.
        EditorStartupApplication.Start(lifetime, configuration, new EditorUserDataPaths(directory, directory));
        try
        {
            var startup = Assert.IsType<EditorStartupWindow>(lifetime.MainWindow);
            Assert.Equal(ThemeVariant.Light, startup.RequestedThemeVariant);
            Assert.Equal("en", EditorLocalization.CurrentLanguage);
            Assert.False(Directory.Exists(directory));
        }
        finally
        {
            lifetime.MainWindow?.Close();
            Dispatcher.UIThread.RunJobs();
            EditorLocalization.SetLanguage(before);
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
        return true;
    }, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData("empty", "zh-CN", 0)]
    [InlineData("migrate-empty", "zh-CN", 0)]
    [InlineData("portable", "en", 1)]
    [InlineData("migrate-flat", "ja", 1)]
    [InlineData("migrate-config", "en", 0)]
    [InlineData("migrate-previous", "ja", 1)]
    [InlineData("same", "en", 1)]
    [InlineData("separate", "ja", 1)]
    [InlineData("separate", "en", 0)]
    [InlineData("missing", "zh-CN", 0)]
    [InlineData("corrupt", "zh-CN", 0)]
    public async Task StartupReadsTheEffectiveLanguageAndThemeBeforeShowWithoutPublishingOrMigrating(
        string layout, string language, int theme) => await session.Dispatch(() =>
    {
        string before = EditorLocalization.CurrentLanguage;
        var current = EditorUserDataPaths.Current;
        string root = Path.Combine(current.RootDirectory, Guid.NewGuid().ToString("N"));
        string legacy = Path.Combine(root, "legacy");
        string? selected = layout switch
        {
            "empty" or "portable" => null,
            "same" or "migrate-flat" => legacy,
            _ => Path.Combine(root, "personal")
        };
        string? previous = layout == "migrate-previous" ? Path.Combine(root, "previous") : null;
        var paths = new EditorUserDataPaths(legacy, selected, previous);
        var active = new EditorPreferences { ThemeIndex = theme, Language = language };
        var stale = active with { ThemeIndex = 1 - theme, Language = language == "en" ? "ja" : "en" };
        string flat = Path.Combine(legacy, "editor-preferences.json");
        string target = Path.Combine(paths.ConfigDirectory, "editor-preferences.json");
        var lifetime = new FakeStartupLifetime();
        try
        {
            Directory.CreateDirectory(root);
            if (layout is not ("empty" or "migrate-empty"))
                (layout is "portable" or "migrate-flat" ? active : stale).Save(flat);
            if (selected is not null) Mark(selected, initialized: !layout.StartsWith("migrate-", StringComparison.Ordinal));
            if (layout is "migrate-config" or "migrate-previous")
            {
                Mark(previous ?? legacy, initialized: true);
                active.Save(Path.Combine(previous ?? legacy, "Config", "editor-preferences.json"));
            }
            if (layout is "same" or "separate") active.Save(target);
            if (layout == "corrupt")
            {
                Directory.CreateDirectory(paths.ConfigDirectory);
                File.WriteAllText(target, "{");
            }
            var files = Directory.GetFiles(root, "*", SearchOption.AllDirectories).ToDictionary(path => path, File.ReadAllBytes);
            EditorStartupApplication.Start(lifetime, paths: paths);
            var startup = Assert.IsType<EditorStartupWindow>(lifetime.MainWindow);
            Assert.False(startup.IsVisible);
            Assert.Equal(theme == 1 ? ThemeVariant.Light : ThemeVariant.Dark, startup.RequestedThemeVariant);
            Assert.Equal(language, EditorLocalization.CurrentLanguage);
            Assert.Equal(EditorLocalization.Text("Mda.Text.380bd4398b9e"), startup.FindControl<TextBlock>("StartupStatus")!.Text);
            Assert.Same(current, EditorUserDataPaths.Current);
            Assert.False(Directory.Exists(paths.ProjectCacheDirectory));
            if (layout is "empty" or "migrate-empty") Assert.False(Directory.Exists(legacy));
            Assert.Equal(files.Count, Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length);
            foreach (var file in files) Assert.Equal(file.Value, File.ReadAllBytes(file.Key));

            paths.Initialize();
            var later = EditorPreferences.Load(out var diagnostic, target);
            Assert.Equal((theme, language), (later.ThemeIndex, later.Language));
            Assert.Equal(layout == "corrupt", diagnostic is not null);
            if (layout == "corrupt") Assert.Equal("{", File.ReadAllText(target));
        }
        finally
        {
            lifetime.MainWindow?.Close();
            Dispatcher.UIThread.RunJobs();
            EditorLocalization.SetLanguage(before);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
        return true;

        static void Mark(string directory, bool initialized)
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, EditorUserDataPaths.MarkerFileName),
                EditorUserDataPaths.InitialMarker + (initialized ? "Initialized=1\r\n" : ""));
        }
    }, TestContext.Current.CancellationToken);

    private sealed class FakeStartupLifetime : IEditorStartupLifetime
    {
        public string[]? Args => [];
        public ShutdownMode ShutdownMode { get; set; } = ShutdownMode.OnLastWindowClose;
        public Window? MainWindow { get; set; }
        public event EventHandler<ControlledApplicationLifetimeExitEventArgs>? Exit;
        public void Shutdown(int exitCode = 0) => Exit?.Invoke(this, new ControlledApplicationLifetimeExitEventArgs(exitCode));
    }

    [Fact]
    public void OrdinaryAppStillHasItsOriginalParameterlessConstructor()
        => Assert.NotNull(typeof(global::Mda.App.App).GetConstructor(BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null));
    public async ValueTask DisposeAsync() => await Task.Run(session.Dispose).ConfigureAwait(false);
}
