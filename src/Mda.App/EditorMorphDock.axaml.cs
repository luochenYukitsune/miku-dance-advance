// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Mda.App.Controls;

namespace Mda.App;

public partial class EditorMorphDock : UserControl
{
    private IPointer? editingPointer;
    private EditorMorphDockViewModel? editingDock;
    private sealed record ButtonPress(Button Button, EditorMorphDockViewModel.DockCommand Command,
        EditorMorphDockViewModel.EditTarget Target, IPointer? Pointer);
    private ButtonPress? press;

    internal IReadOnlyList<EditorMorphCategoryGroupViewModel> Groups =>
        (DataContext as EditorMorphDockViewModel)?.Groups ?? [];

    public EditorMorphDock()
    {
        InitializeComponent();
        AddHandler(PointerPressedEvent, BeginGesture, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerReleasedEvent, (_, args) => EndGesture(args.Pointer), RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(PointerCaptureLostEvent, (_, args) => EndGesture(args.Pointer), RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(KeyDownEvent, (_, args) =>
        {
            if (args.Key == Key.Space && args.Source is Button { IsPressed: false } button)
                BeginButtonPress(button, null);
        }, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, (_, args) =>
        {
            if (args.Key == Key.Space && press is { Pointer: null }) press = null;
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(LostFocusEvent, (_, args) =>
        {
            if (press is { Pointer: null } key && args.Source == key.Button) press = null;
        });
        AddHandler(Button.ClickEvent, CheckButtonPress);
        SizeChanged += (_, _) => UpdateLayoutMode();
        DataContextChanged += (_, _) =>
        {
            CancelDrag();
            UpdateLayoutMode();
        };
    }

    private void UpdateLayoutMode()
    {
        // The dock shares its row with the curve and value panels. Use its actual available width.
        if (DataContext is EditorMorphDockViewModel dock) dock.IsNarrowFallback = Bounds.Width < 500;
    }

    private void BeginButtonPress(Button button, IPointer? pointer)
    {
        if (button.Command is EditorMorphDockViewModel.DockCommand command && DataContext is EditorMorphDockViewModel dock)
            press = new(button, command, dock.DisplayedTarget, pointer);
    }

    private void CheckButtonPress(object? sender, RoutedEventArgs args)
    {
        // A button can stay pressed while its command or the displayed actor/frame changes.
        if (press is not { } start || args.Source != start.Button) return;
        press = null;
        if (start.Button.Command != start.Command || DataContext is not EditorMorphDockViewModel dock
            || dock.DisplayedTarget != start.Target)
            args.Handled = true;
    }

    private void BeginGesture(object? sender, PointerPressedEventArgs args)
    {
        if (DataContext is not EditorMorphDockViewModel dock || args.Source is not Visual visual
            || !args.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (visual.FindAncestorOfType<Button>(includeSelf: true) is { } button)
            BeginButtonPress(button, args.Pointer);
        var slider = visual.FindAncestorOfType<EditorValueSlider>(includeSelf: true);
        var slot = slider?.DataContext switch
        {
            EditorMorphCategoryGroupViewModel group => group.SelectedSlot,
            EditorMorphSlotViewModel item => item,
            _ => null
        };
        if (slot is not { CanEdit: true }) return;
        CancelDrag();
        editingPointer = args.Pointer;
        editingDock = dock;
        dock.PropertyChanged += OnEditingChanged;
        dock.BeginEditing(slot.Index);
    }

    private void OnEditingChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(EditorMorphDockViewModel.EditingMorphIndex) && editingDock?.EditingMorphIndex is null)
            CancelDrag();
    }

    private void CancelDrag()
    {
        if (editingPointer is not { } pointer) return;
        EndGesture(pointer);
        if (pointer.Captured is Visual captured && captured.FindAncestorOfType<EditorMorphDock>() == this)
            pointer.Capture(null);
    }

    private void EndGesture(IPointer pointer)
    {
        if (press?.Pointer == pointer) press = null;
        if (pointer != editingPointer || editingDock is not { } dock) return;
        editingPointer = null;
        editingDock = null;
        dock.PropertyChanged -= OnEditingChanged;
        dock.EndEditing();
    }
}
