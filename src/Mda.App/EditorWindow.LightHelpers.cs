// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;

namespace Mda.App;

public partial class EditorWindow
{
    private void InitializeLightHelperTools(EditorShellViewModel shell)
    {
        var toggle = this.FindControl<ToggleButton>("LightHelpersToggle")!;
        toggle.IsVisible = shell.SupportsModernLightingWorkspace;
        if (lightController is { } controller) controller.HelpersVisible = toggle.IsChecked == true;
    }

    private void ToggleLightHelpers(object? sender, RoutedEventArgs args)
    {
        if (lightController is { } controller && sender is ToggleButton toggle)
            controller.HelpersVisible = toggle.IsChecked == true;
    }
}
