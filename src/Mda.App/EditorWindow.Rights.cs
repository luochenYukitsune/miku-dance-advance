// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Mda.App;

public partial class EditorWindow
{
    private async void OpenAssetRights(object? sender, RoutedEventArgs args)
    {
        if (_shell is not { HasProject: true, CanEditWorkspace: true } shell) return;
        try
        {
            shell.StopPlayback();
            var dialog = new EditorRightsWindow(shell.Workspace);
            if (SaveFilePickerOverride is { } picker) dialog.PickDestination = picker;
            await EditorDialogTheme.Apply(dialog, this).ShowDialog(this);
        }
        catch (Exception error) { await ShowErrorAsync(error); }
    }
}
