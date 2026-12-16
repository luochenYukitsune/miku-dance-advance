// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Yukiori.Application.MotionEditing;

namespace Mda.App;

/// <summary>Only returns a detached draft; the workspace owner supplies the single Undo boundary.</summary>
public partial class EditorRigSettingsWindow : Window
{
    public EditorRigSettingsWindow() => InitializeComponent();
    public EditorRigSettingsWindow(EditorProjectWorkspace workspace, Guid objectId, int? selectedBoneIndex = null) : this()
    {
        DataContext = new EditorRigSettingsViewModel(workspace, objectId, selectedBoneIndex);
        Opened += (_, _) =>
        {
            RequestedThemeVariant = Owner?.ActualThemeVariant ?? ThemeVariant.Dark;
            if (Owner is { } owner) { FontFamily = owner.FontFamily; Resources["OutputFont"] = owner.FontFamily; }
        };
        KeyDown += (_, args) => { if (args.Key == Key.Escape && !ViewModel.IsBusy) { Close(null); args.Handled = true; } };
    }
    public EditorRigSettingsViewModel ViewModel => (EditorRigSettingsViewModel)DataContext!;
    public Func<MotionEditPlan, Task<bool>>? ConfirmOverwriteAsync
    { get => ViewModel.ConfirmOverwriteAsync; set => ViewModel.ConfirmOverwriteAsync = value; }
    private void RemoveOutsideParent(object? sender, RoutedEventArgs args) => ViewModel.RemoveSelectedOutsideParent();
    private void EnableAllIk(object? sender, RoutedEventArgs args) => ViewModel.SetAllIkEnabled(true);
    private void DisableAllIk(object? sender, RoutedEventArgs args) => ViewModel.SetAllIkEnabled(false);
    private void CancelRigSettings(object? sender, RoutedEventArgs args) { if (!ViewModel.IsBusy) Close(null); }
    private async void ApplyRigSettings(object? sender, RoutedEventArgs args)
    {
        if (await ViewModel.CreateDraftAsync() is { } draft) Close(draft);
    }
}
