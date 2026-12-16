// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia.Controls;
using Avalonia.Interactivity;
using Yukiori.Application;
using Yukiori.Physics.Runtime;

namespace Mda.App;

public partial class EditorWindow
{
    private void RefreshProjectPhysicsMenu(object? sender, RoutedEventArgs args)
    {
        if (sender is not MenuItem menu || _shell?.Workspace.Session is not { } session) return;
        var settings = session.Settings.Physics;
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            if (item.Tag is not string tag || !Enum.TryParse<ProjectPhysicsBackend>(tag, out var backend)) continue;
            item.IsChecked = settings.Backend == backend;
            if (backend == ProjectPhysicsBackend.HostDefault)
            {
                var inherited = settings.DefaultRigidBackend ?? ProjectPhysicsSettings.NewProjectDefault;
                item.Header = EditorLocalization.Format("Mda.Text.Physics.InheritedBackend", inherited);
            }
        }
    }

    private async void ChooseProjectPhysicsBackend(object? sender, RoutedEventArgs args)
    {
        if (sender is not MenuItem { Tag: string tag } || _shell is not { CanEditWorkspace: true } shell
            || !Enum.TryParse<ProjectPhysicsBackend>(tag, out var backend)) return;
        try
        {
            shell.StopPlayback();
            shell.Workspace.SetPhysicsBackend(backend);
        }
        catch (ProjectPhysicsCapabilityException error)
        {
            await ShowErrorAsync(new InvalidOperationException(EditorLocalization.Text("Mda.Text.d100dcbec02f"), error));
        }
        catch (Exception error) { await ShowErrorAsync(error); }
    }
}
