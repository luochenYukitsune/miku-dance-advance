// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class EditorPhysicsBackendMenuTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en")]
    [InlineData("ja")]
    public async Task SelectingACompatibilityBackendAndUndoingItKeepsTheDisplayedPin(string language)
        => await session.Dispatch(() =>
        {
            string previous = EditorLocalization.CurrentLanguage;
            using var shell = new EditorShellViewModel();
            var window = new EditorWindow(false, new EditorPreferences { Language = language });
            try
            {
                window.DataContext = shell;
                var model = BepuWorkflowFixture.Model();
                string path = Path.GetFullPath("physics-menu.pmx");
                shell.Workspace.AddModel(path, EditorProjectWorkspace.CreateModelAsset(model, path), ModelRole.Character);
                var menu = window.FindControl<MenuItem>("ProjectPhysicsBackendMenu")!;
                MenuItem Item(ProjectPhysicsBackend backend) => menu.Items.OfType<MenuItem>()
                    .Single(i => Equals(i.Tag, backend.ToString()));
                void Open() => menu.RaiseEvent(new RoutedEventArgs(MenuItem.SubmenuOpenedEvent));
                Open();
                Assert.Equal(EditorLocalization.Text("Mda.Text.Physics.ProjectBackend"), menu.Header);
                Assert.True(Item(ProjectPhysicsBackend.HostDefault).IsChecked);
                Assert.Contains("BepuMmd", Item(ProjectPhysicsBackend.HostDefault).Header!.ToString());
                Item(ProjectPhysicsBackend.Bullet).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Open();
                Assert.True(Item(ProjectPhysicsBackend.Bullet).IsChecked);
                Assert.Equal(ProjectPhysicsBackend.Bullet, shell.Workspace.Session!.Settings.Physics.EffectiveBackend);
                Assert.True(shell.Workspace.Undo());
                Open();
                Assert.True(Item(ProjectPhysicsBackend.HostDefault).IsChecked);
                Assert.Equal(ProjectPhysicsBackend.BepuMmd, shell.Workspace.Session.Settings.Physics.DefaultRigidBackend);
            }
            finally
            {
                window.DataContext = null;
                window.Close();
                EditorLocalization.SetLanguage(previous);
            }
        }, TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync() => await Task.Run(session.Dispose).ConfigureAwait(false);
}
