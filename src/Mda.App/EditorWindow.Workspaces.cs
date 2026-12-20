// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Mda.App;

/// <summary>Thin Avalonia UI forwarding layer connecting <see cref="EditorWindow"/> controls
/// to <see cref="EditorWorkspaceLayoutCoordinator"/>.</summary>
public partial class EditorWindow
{
    private EditorWorkspaceLayoutCoordinator? _workspaceCoordinator;

    private bool IsApplyingWorkspaceLayout => _workspaceCoordinator?.IsApplyingLayout == true;

    private void InitializeWorkspaces(string? workspaceLayoutPath)
    {
        // Focus leaves the input as soon as the View menu opens, before its workspace command runs.
        NativeLightInspector.KeepDraftOnFocusLoss = () => _shell?.IsModelEditingWorkspace == true
            || WorkspaceModeSwitcher.IsKeyboardFocusWithin || ViewMenuItem.IsKeyboardFocusWithin
            || WorkspaceMenuItem.IsKeyboardFocusWithin;
        bool shouldPersist = _persistPreferences || workspaceLayoutPath is not null;
        _workspaceCoordinator = new EditorWorkspaceLayoutCoordinator(
            new WorkspaceLayoutHostAdapter(this),
            shouldPersist,
            workspaceLayoutPath);

        AttachWorkspaceLayoutListeners();
        _workspaceCoordinator.Initialize();
    }

    private void AttachWorkspaceLayoutListeners()
    {
        if (this.FindControl<GridSplitter>("LeftRailSplitter") is { } leftSplitter)
            leftSplitter.AddHandler(Thumb.DragCompletedEvent, OnWorkspaceSplitterDragCompleted);
        if (this.FindControl<GridSplitter>("RightRailSplitter") is { } rightSplitter)
            rightSplitter.AddHandler(Thumb.DragCompletedEvent, OnWorkspaceSplitterDragCompleted);
        if (this.FindControl<GridSplitter>("OutlineSplitter") is { } outlineSplitter)
            outlineSplitter.AddHandler(Thumb.DragCompletedEvent, OnWorkspaceSplitterDragCompleted);
        if (this.FindControl<ToggleButton>("AnimationDockToggle") is { } dockToggle)
            dockToggle.Click += (_, _) => NotifyWorkspaceLayoutMutated();
        if (this.FindControl<ToggleButton>("OutlineToggle") is { } outlineToggle)
            outlineToggle.Click += (_, _) => NotifyWorkspaceLayoutMutated();
        SizeChanged += OnWorkspaceWindowSizeChanged;
    }

    private void AttachWorkspaceShell(EditorShellViewModel? shell)
        => _workspaceCoordinator?.AttachShell(shell);

    private void FlushWorkspaceLayoutSave(bool captureCurrent)
        => _workspaceCoordinator?.FlushPendingSave(captureCurrent);

    private void NotifyWorkspaceLayoutMutated()
        => _workspaceCoordinator?.NotifyLayoutMutated();

    private void SelectAnimationWorkspace(object? sender, RoutedEventArgs args)
        => _workspaceCoordinator?.SelectWorkspace(EditorWorkspaceMode.Animation);

    private void SelectModelEditingWorkspace(object? sender, RoutedEventArgs args)
        => _workspaceCoordinator?.SelectWorkspace(EditorWorkspaceMode.ModelEditing);

    private void SelectSceneAndRenderingWorkspace(object? sender, RoutedEventArgs args)
        => _workspaceCoordinator?.SelectWorkspace(EditorWorkspaceMode.SceneAndRendering);

    private void ResetCurrentWorkspaceLayout(object? sender, RoutedEventArgs args)
        => ResetCurrentWorkspaceLayoutCore();

    private void ResetCurrentWorkspaceLayoutCore()
        => _workspaceCoordinator?.ResetCurrentWorkspace();

    private void OnWorkspaceSplitterDragCompleted(object? sender, VectorEventArgs args)
        => NotifyWorkspaceLayoutMutated();

    private void OnWorkspaceWindowSizeChanged(object? sender, SizeChangedEventArgs args)
    {
        if (!dockReady || _workspaceCoordinator is null) return;
        var leftCol = GetColumn("UpperStageColumnsGrid", 0);
        var rightCol = GetColumn("WorkspaceColumnsGrid", 2);
        double currentLeft = _isLeftRailVisible && leftCol.Width.IsAbsolute ? leftCol.Width.Value : _savedLeftRailWidth;
        double currentRight = _isRightRailVisible && rightCol.Width.IsAbsolute ? rightCol.Width.Value : _savedRightRailWidth;

        _workspaceCoordinator.FitVisibleRailsForResize(
            currentLeft,
            _isLeftRailVisible,
            currentRight,
            _isRightRailVisible,
            args.NewSize.Width,
            (fittedLeft, fittedRight) =>
            {
                if (_isLeftRailVisible && Math.Abs(fittedLeft - currentLeft) > 0.5)
                    leftCol.Width = new GridLength(fittedLeft);
                if (_isRightRailVisible && Math.Abs(fittedRight - currentRight) > 0.5)
                    rightCol.Width = new GridLength(fittedRight);
            });
    }

    private sealed class WorkspaceLayoutHostAdapter(EditorWindow window) : IEditorWorkspaceLayoutHost
    {
        private DispatcherTimer? _saveTimer;
        private Action? _pendingElapsed;

        public double GetAvailableWindowWidth()
            => window.ClientSize.Width > 0 ? window.ClientSize.Width : window.Width;

        public EditorWorkspacePanelLayout CapturePanelLayout()
        {
            var leftColumn = window.GetColumn("UpperStageColumnsGrid", 0);
            var rightColumn = window.GetColumn("WorkspaceColumnsGrid", 2);
            double leftWidth = window._isLeftRailVisible && leftColumn.Width.IsAbsolute && leftColumn.Width.Value > 0
                ? leftColumn.Width.Value
                : window._savedLeftRailWidth;
            double rightWidth = window._isRightRailVisible && rightColumn.Width.IsAbsolute && rightColumn.Width.Value > 0
                ? rightColumn.Width.Value
                : window._savedRightRailWidth;

            double outlineHeight = window._outlineHeight;
            if (window.OutlineScroll.IsVisible)
            {
                var outlineRow = window.RightDockRows.RowDefinitions[0];
                if (outlineRow.Height.IsAbsolute && outlineRow.Height.Value > 0)
                    outlineHeight = outlineRow.Height.Value;
                else if (window.OutlineScroll.Bounds.Height > 0)
                    outlineHeight = window.OutlineScroll.Bounds.Height;
            }

            window._savedLeftRailWidth = leftWidth;
            window._savedRightRailWidth = rightWidth;
            window._outlineHeight = outlineHeight;

            return new EditorWorkspacePanelLayout(
                LeftRailWidth: leftWidth,
                RightRailWidth: rightWidth,
                OutlineHeight: outlineHeight,
                LeftRailVisible: window._isLeftRailVisible,
                RightRailVisible: window._isRightRailVisible,
                AnimationDockExpanded: window.animationDockExpanded,
                OutlineVisible: window.OutlineToggle.IsChecked == true);
        }

        public void ApplyPanelLayout(EditorWorkspacePanelLayout layout, double fittedLeftWidth, double fittedRightWidth)
        {
            window._savedLeftRailWidth = fittedLeftWidth;
            window._savedRightRailWidth = fittedRightWidth;
            window._outlineHeight = layout.OutlineHeight;

            window.SetLeftRailVisible(layout.LeftRailVisible);
            window.SetRightRailVisible(layout.RightRailVisible);
            window.SetAnimationDockVisible(layout.AnimationDockExpanded);
            window.SetOutlineVisible(layout.OutlineVisible);

            if (layout.LeftRailVisible)
                window.GetColumn("UpperStageColumnsGrid", 0).Width = new GridLength(fittedLeftWidth);
            if (layout.RightRailVisible)
                window.GetColumn("WorkspaceColumnsGrid", 2).Width = new GridLength(fittedRightWidth);
        }

        public void ApplyProgressiveDisclosure(EditorWorkspaceMode mode)
        {
            if (mode != EditorWorkspaceMode.Animation) return;
            if (window.FindControl<Expander>("StyleMaterialSettings") is { } materialSettings)
                materialSettings.IsExpanded = false;
            if (window.FindControl<Expander>("StyleMetadataExpander") is { } styleMetadata)
                styleMetadata.IsExpanded = false;
            if (window.FindControl<Expander>("PostProcessStackExpander") is { } postProcess)
                postProcess.IsExpanded = false;
            if (window.FindControl<Expander>("SkyEnvironmentExpander") is { } sky)
                sky.IsExpanded = false;
        }

        public void SyncModeControls(EditorWorkspaceMode mode)
        {
            if (window.FindControl<ToggleButton>("WorkspaceAnimationButton") is { } animButton)
                animButton.SetCurrentValue(ToggleButton.IsCheckedProperty, mode == EditorWorkspaceMode.Animation);
            if (window.FindControl<ToggleButton>("WorkspaceModelEditingButton") is { } modelButton)
                modelButton.SetCurrentValue(ToggleButton.IsCheckedProperty, mode == EditorWorkspaceMode.ModelEditing);
            if (window.FindControl<ToggleButton>("WorkspaceSceneRenderingButton") is { } sceneButton)
                sceneButton.SetCurrentValue(ToggleButton.IsCheckedProperty, mode == EditorWorkspaceMode.SceneAndRendering);
            if (window.FindControl<MenuItem>("WorkspaceAnimationMenuItem") is { } animMenu)
                animMenu.SetCurrentValue(MenuItem.IsCheckedProperty, mode == EditorWorkspaceMode.Animation);
            if (window.FindControl<MenuItem>("WorkspaceModelEditingMenuItem") is { } modelMenu)
                modelMenu.SetCurrentValue(MenuItem.IsCheckedProperty, mode == EditorWorkspaceMode.ModelEditing);
            if (window.FindControl<MenuItem>("WorkspaceSceneRenderingMenuItem") is { } sceneMenu)
                sceneMenu.SetCurrentValue(MenuItem.IsCheckedProperty, mode == EditorWorkspaceMode.SceneAndRendering);
        }

        public void ResetOutlineFilter(bool isLightingPage)
        {
            window._nonLightingOutlineFilter = 0;
            if (window.dockReady && window.OutlineFilter is not null)
                window.OutlineFilter.SelectedIndex = isLightingPage ? 2 : 0;
        }

        public bool TryValidateInlineLighting() => window.NativeLightInspector.TryPrepareWorkspaceSwitch();

        public bool CanRefreshMaterialSummary() => Avalonia.Application.Current is not null;

        public void RefreshPostSwitchPresentation(EditorShellViewModel shell)
        {
            window.RefreshLightingInspector();
            window.RefreshDockContext();
        }

        public void ScheduleDebouncedSave(TimeSpan delay, Action onElapsed)
        {
            _pendingElapsed = onElapsed;
            if (_saveTimer is null)
            {
                _saveTimer = new DispatcherTimer { Interval = delay };
                _saveTimer.Tick += (_, _) => _pendingElapsed?.Invoke();
            }
            else
            {
                _saveTimer.Interval = delay;
            }
            _saveTimer.Stop();
            _saveTimer.Start();
        }

        public void CancelDebouncedSave() => _saveTimer?.Stop();
    }
}
