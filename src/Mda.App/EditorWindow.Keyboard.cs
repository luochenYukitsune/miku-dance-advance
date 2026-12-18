// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Mda.App.Controls;

namespace Mda.App;

public partial class EditorWindow
{
    private void OnEditorPreviewKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.Handled || args.Key != Key.Space || args.KeyModifiers != KeyModifiers.None || FocusManager?.GetFocusedElement() is EditorInterpolationCurve) return;
        if (!IsEditableTextFocused() && !IsButtonActionFocused() && ExecuteEditorKey(Key.Space, KeyModifiers.None, false))
            args.Handled = true;
    }
    private void OnEditorKeyDown(object? sender, KeyEventArgs args)
    {
        if (!args.Handled && ExecuteEditorKey(args.Key, args.KeyModifiers, args.Source is EditorViewportHost)) args.Handled = true;
    }
    private void OnViewportKeyPressed(object? sender, EditorViewportKeyEventArgs args)
    {
        if (ExecuteEditorKey(args.Key, args.Modifiers, true)) args.Handled = true;
    }
    private bool IsEditableTextFocused()
    {
        var focused = FocusManager?.GetFocusedElement();
        if (focused is TextBox or NumericUpDown) return true;
        if (focused is ComboBox combo && (combo.IsEditable || combo.IsDropDownOpen)) return true;
        return focused is Avalonia.Visual visual
            && (visual.FindAncestorOfType<TextBox>() is not null
                || visual.FindAncestorOfType<NumericUpDown>() is not null);
    }
    private bool IsButtonActionFocused() => FocusManager?.GetFocusedElement() is CheckBox or ToggleButton or Button;
    private bool IsSliderFocused() => FocusManager?.GetFocusedElement() is Slider;
    private bool TextInputHasFocus() => FocusManager?.GetFocusedElement() is TextBox or NumericUpDown or ComboBox or ListBox
        or ListBoxItem or TreeView or TreeViewItem or Button or ToggleButton or Slider
        || (FocusManager?.GetFocusedElement() as Avalonia.Visual)?.FindAncestorOfType<TextBox>() is not null;
    private bool TryExecuteGizmoModeShortcut(Key key, EditorShellViewModel shell)
    {
        if (key is not (Key.Q or Key.W or Key.E)) return false;
        if (shell.IsModernLightingPage || shell.IsLightingPage)
        {
            if (lightController is null) return false;
            switch (key)
            {
                case Key.W: SetLightTransformMode(false); return true;
                case Key.E: SetLightTransformMode(true); return true;
                default: return false;
            }
        }
        if (boneController is null) return false;
        shell.ViewportPickedLightId = null;
        switch (key)
        {
            case Key.Q:
                boneController.IsManipulationEnabled = false;
                SynchronizeBoneTools();
                return true;
            case Key.W:
                boneController.IsManipulationEnabled = true;
                boneController.RotateHandle = false;
                SynchronizeBoneTools();
                return true;
            case Key.E:
                boneController.IsManipulationEnabled = true;
                boneController.RotateHandle = true;
                SynchronizeBoneTools();
                return true;
            default:
                return false;
        }
    }
    private bool ExecuteEditorKey(Key key, KeyModifiers modifiers, bool fromViewport)
    {
        if (_shell is not { } shell || shell.IsBusy || modifiers.HasFlag(KeyModifiers.Alt)) return false;
        if (fromViewport && (boneController?.IsDragging == true || lightController?.IsDragging == true || _mainLightViewport?.IsDragging == true || _cameraController?.IsDragging == true)) return false;
        bool pilotingCamera = this.FindControl<EditorViewportHost>("SceneViewport")?.IsPilotingCamera == true;
        if (fromViewport && key == Key.Escape && modifiers == KeyModifiers.None && pilotingCamera)
        { ExitCameraPilotMode(); return true; }
        if (fromViewport && key == Key.Delete && modifiers == KeyModifiers.None && HasViewportLightTarget(shell))
        { DeleteViewportLight(this, new Avalonia.Interactivity.RoutedEventArgs()); return true; }
        bool control = modifiers.HasFlag(KeyModifiers.Control);
        bool shift = modifiers.HasFlag(KeyModifiers.Shift);
        if (key == Key.E && control && shift
            && shell.Workspace.RenderEngine is EditorClassicRenderEngine)
        { ToggleClassicEffects(this, new Avalonia.Interactivity.RoutedEventArgs()); return true; }
        // Saving needs a complete light draft. History navigation keeps unfinished modern
        // light input through the inspector's pending-input projection instead of first
        // committing a new transaction (or blocking Undo on a half-typed colour).
        bool commitLightInput = key == Key.S || (key is Key.Z or Key.Y && !shell.IsModernLightingPage);
        if (control && commitLightInput && !CommitPendingInlineLighting()) return true;
        if (modifiers == KeyModifiers.None && shell.HasProject && (fromViewport || !IsEditableTextFocused())
            && TryExecuteGizmoModeShortcut(key, shell))
            return true;
        // A key forwarded by the child HWND belongs to the viewport even when Avalonia
        // still remembers the last textbox or button used before native focus moved.
        bool allowFrameNavigation = (modifiers & ~KeyModifiers.Shift) == KeyModifiers.None
            && (fromViewport || !IsEditableTextFocused() && !IsSliderFocused()) && shell.HasProject;
        System.Windows.Input.ICommand? command = (key, control, shift) switch
        {
            (Key.O, true, _) => shell.OpenProjectCommand, (Key.N, true, _) => shell.NewProjectCommand,
            (Key.S, true, true) => shell.SaveAsCommand, (Key.S, true, false) => shell.SaveProjectCommand,
            (Key.Z, true, true) => shell.RedoCommand, (Key.Z, true, false) => shell.UndoCommand,
            (Key.Y, true, _) => shell.RedoCommand,
            (Key.Enter or Key.K, false, false) when fromViewport && pilotingCamera
                => shell.SceneInspector.RegisterCameraKeyframeCommand,
            (Key.Enter or Key.K, false, false) when shell.IsCameraInspector && (fromViewport || FocusManager?.GetFocusedElement() == SceneFrameTimeline)
                => shell.SceneInspector.RegisterCameraKeyframeCommand,
            (Key.Enter or Key.K, false, false) when shell.IsLightInspector && shell.SceneInspector.ShowsPrimaryLightTrack
                && (fromViewport || FocusManager?.GetFocusedElement() == SceneFrameTimeline) => shell.SceneInspector.RegisterLightKeyframeCommand,
            (Key.Enter or Key.K, false, false) when shell.IsAnimationInspector && (fromViewport || FocusManager?.GetFocusedElement() == FrameTimeline)
                => shell.Animation.IsMorphSelected ? shell.Animation.RegisterKeyframeCommand : shell.Animation.RegisterPoseCommand,
            (Key.Space, false, false) when modifiers == KeyModifiers.None && (fromViewport || !IsEditableTextFocused() && !IsButtonActionFocused()) => shell.PlayCommand,
            (Key.Left, false, false) when allowFrameNavigation => shell.PreviousFrameCommand,
            (Key.Right, false, false) when allowFrameNavigation => shell.NextFrameCommand,
            (Key.Left, false, true) when allowFrameNavigation => shell.StepBackCommand,
            (Key.Right, false, true) when allowFrameNavigation => shell.StepForwardCommand,
            (Key.Home, false, false) when allowFrameNavigation => shell.GoToStartCommand,
            (Key.End, false, false) when allowFrameNavigation => shell.GoToEndCommand,
            // Editing keys never act while a text field or list owns the keyboard (they keep their own copy/paste/space).
            (Key.C, true, false) when shell.IsAnimationInspector && (fromViewport || !TextInputHasFocus()) => shell.Animation.CopyKeyframesCommand,
            (Key.V, true, false) when shell.IsAnimationInspector && (fromViewport || !TextInputHasFocus()) => shell.Animation.PasteKeyframesCommand,
            (Key.Delete, false, false) when shell.IsAnimationInspector && (fromViewport || !TextInputHasFocus()) => shell.Animation.DeleteKeyframesCommand,
            (Key.C, true, false) when shell.IsCameraInspector && (fromViewport || !TextInputHasFocus()) => shell.SceneInspector.CopyCameraKeyframeCommand,
            (Key.V, true, false) when shell.IsCameraInspector && (fromViewport || !TextInputHasFocus()) => shell.SceneInspector.PasteCameraKeyframeCommand,
            (Key.Delete, false, false) when shell.IsCameraInspector && !fromViewport && !TextInputHasFocus() => shell.SceneInspector.DeleteCameraKeyframeCommand,
            (Key.C, true, false) when shell.IsLightInspector && shell.SceneInspector.ShowsPrimaryLightTrack && (fromViewport || !TextInputHasFocus()) => shell.SceneInspector.CopyLightKeyframeCommand,
            (Key.V, true, false) when shell.IsLightInspector && shell.SceneInspector.ShowsPrimaryLightTrack && (fromViewport || !TextInputHasFocus()) => shell.SceneInspector.PasteLightKeyframeCommand,
            (Key.Delete, false, false) when shell.IsLightInspector && shell.SceneInspector.ShowsPrimaryLightTrack && !fromViewport && !TextInputHasFocus() => shell.SceneInspector.DeleteLightKeyframeCommand,
            _ => null
        };
        if (command?.CanExecute(null) != true) return false;
        command.Execute(null); return true;
    }
}