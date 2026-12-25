// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Reflection;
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
        string directory = Path.Combine(Path.GetTempPath(), "mda-startup-theme-preapply-" + Guid.NewGuid().ToString("N"));
        var preferences = new EditorPreferences
        {
            ThemeIndex = 1,
            Language = "en",
            RecoveryDirectory = Path.Combine(directory, "recovery")
        };
        var configuration = new EditorStartupConfiguration(preferences, Path.Combine(directory, "cache"));
        var lifetime = new FakeStartupLifetime();
        EditorStartupApplication.Start(lifetime, configuration);
        try
        {
            var startup = Assert.IsType<EditorStartupWindow>(lifetime.MainWindow);
            Assert.Equal(ThemeVariant.Light, startup.RequestedThemeVariant);
        }
        finally
        {
            lifetime.MainWindow?.Close();
            Dispatcher.UIThread.RunJobs();
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
        return true;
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
