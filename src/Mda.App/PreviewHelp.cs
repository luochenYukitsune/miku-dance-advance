// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia;
using Avalonia.Controls;

namespace Mda.App;

/// <summary>Attached help topic identifier used by <see cref="EditorPreviewSettingsWindow"/> to update the right-hand explanation card.</summary>
public static class PreviewHelp
{
    public static readonly AttachedProperty<string?> TopicProperty =
        AvaloniaProperty.RegisterAttached<Control, string?>("Topic", typeof(PreviewHelp));

    public static string? GetTopic(Control control)
    {
        ArgumentNullException.ThrowIfNull(control);
        return control.GetValue(TopicProperty);
    }

    public static void SetTopic(Control control, string? value)
    {
        ArgumentNullException.ThrowIfNull(control);
        control.SetValue(TopicProperty, value);
    }
}
