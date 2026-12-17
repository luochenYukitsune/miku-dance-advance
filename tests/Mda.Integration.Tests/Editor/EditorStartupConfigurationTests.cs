// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Reflection;
using Avalonia.Headless;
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
    public void OrdinaryAppStillHasItsOriginalParameterlessConstructor()
        => Assert.NotNull(typeof(global::Mda.App.App).GetConstructor(BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null));
    public async ValueTask DisposeAsync() => await Task.Run(session.Dispose).ConfigureAwait(false);
}
