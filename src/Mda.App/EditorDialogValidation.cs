// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mda.App.Controls;

namespace Mda.App;

/// <summary>Finds invalid inputs across inactive tabs and collapsed expanders, then reveals and focuses them.</summary>
internal static class EditorDialogValidation
{
    internal static bool TryRevealInvalidInput(
        Control root,
        Action<object>? revealAncestor = null,
        Func<Control, bool>? canRevealHiddenAncestor = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (FindFirstInvalidInput(root, canRevealHiddenAncestor) is not { } firstInvalid)
            return false;

        Reveal(root, firstInvalid, revealAncestor);
        return true;
    }

    internal static Control? FindFirstInvalidInput(
        Control root,
        Func<Control, bool>? canRevealHiddenAncestor = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        var seen = new HashSet<Control>(ReferenceEqualityComparer.Instance);
        foreach (var control in root.GetLogicalDescendants().OfType<Control>()
            .Concat(root.GetVisualDescendants().OfType<Control>()))
        {
            if (!seen.Add(control)) continue;
            if (!IsInvalidActiveInput(root, control, canRevealHiddenAncestor)) continue;
            return control;
        }
        return null;
    }

    private static bool IsInvalidActiveInput(
        Control root,
        Control control,
        Func<Control, bool>? canRevealHiddenAncestor)
    {
        if (!control.IsEffectivelyEnabled || !control.IsVisible)
            return false;

        bool invalid = (control is EditorNumericUpDown numeric && !numeric.IsInputValid)
            || DataValidationErrors.GetHasErrors(control);
        if (!invalid)
            return false;

        object? current = control;
        while (current is not null && !ReferenceEquals(current, root))
        {
            if (current is Control currentControl)
            {
                if (!currentControl.IsEnabled)
                    return false;
                if (!currentControl.IsVisible
                    && currentControl is not ContentPresenter { TemplatedParent: Expander }
                    && canRevealHiddenAncestor?.Invoke(currentControl) != true)
                    return false;
            }
            current = (current as ILogical)?.GetLogicalParent()
                ?? (object?)(current as Visual)?.GetVisualParent();
        }
        return true;
    }

    private static void Reveal(Control root, Control control, Action<object>? revealAncestor)
    {
        for (ILogical? ancestor = control; ancestor is not null; ancestor = ancestor.GetLogicalParent())
        {
            ApplyRevealToAncestor(ancestor, revealAncestor);
            if (ReferenceEquals(ancestor, root)) break;
        }
        for (Visual? ancestor = control; ancestor is not null; ancestor = ancestor.GetVisualParent())
        {
            ApplyRevealToAncestor(ancestor, revealAncestor);
            if (ReferenceEquals(ancestor, root)) break;
        }

        root.UpdateLayout();
        control.BringIntoView();
        control.Focus();
        if (!control.IsKeyboardFocusWithin)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!control.IsEffectivelyVisible || !control.IsEffectivelyEnabled) return;
                control.BringIntoView();
                control.Focus();
            }, DispatcherPriority.Input);
        }
    }

    private static void ApplyRevealToAncestor(object ancestor, Action<object>? revealAncestor)
    {
        if (ancestor is Expander expander && !expander.IsExpanded)
            expander.IsExpanded = true;
        if (ancestor is TabItem tabItem)
        {
            if (tabItem.FindLogicalAncestorOfType<TabControl>() is { } tabControl)
                tabControl.SelectedItem = tabItem;
            else
                tabItem.IsSelected = true;
        }
        revealAncestor?.Invoke(ancestor);
    }
}
