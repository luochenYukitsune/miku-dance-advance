// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.ComponentModel;

namespace Mda.App;

/// <summary>Minimal UI host contract consumed by <see cref="EditorWorkspaceLayoutCoordinator"/>
/// so workspace switching rules and debounced persistence remain decoupled from Avalonia controls.</summary>
internal interface IEditorWorkspaceLayoutHost
{
    double GetAvailableWindowWidth();
    EditorWorkspacePanelLayout CapturePanelLayout();
    void ApplyPanelLayout(EditorWorkspacePanelLayout layout, double fittedLeftWidth, double fittedRightWidth);
    void ApplyProgressiveDisclosure(EditorWorkspaceMode mode);
    void SyncModeControls(EditorWorkspaceMode mode);
    void ResetOutlineFilter(bool isLightingPage);
    bool TryCommitInlineLighting();
    bool CanRefreshMaterialSummary();
    void RefreshPostSwitchPresentation(EditorShellViewModel shell);
    void ScheduleDebouncedSave(TimeSpan delay, Action onElapsed);
    void CancelDebouncedSave();
}

/// <summary>Owns workspace mode switching rules, read-only recovery tracking, and debounced
/// <c>editor-layout.json</c> persistence outside <see cref="EditorWindow"/>.</summary>
internal sealed class EditorWorkspaceLayoutCoordinator
{
    internal static readonly TimeSpan DefaultSaveDebounce = TimeSpan.FromMilliseconds(250);

    private readonly IEditorWorkspaceLayoutHost _host;
    private readonly bool _shouldPersist;
    private readonly string? _layoutPath;
    private readonly TimeSpan _saveDebounce;

    private EditorShellViewModel? _shell;
    private EditorWorkspaceLayoutState _state = EditorWorkspaceLayoutState.Default;
    private string? _pendingDiagnostic;
    private bool _isApplyingLayout;
    private bool _isDirty;
    private bool _readOnlyRecovery;

    internal EditorWorkspaceLayoutCoordinator(
        IEditorWorkspaceLayoutHost host,
        bool shouldPersist,
        string? layoutPath = null,
        TimeSpan? saveDebounce = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        _host = host;
        _shouldPersist = shouldPersist;
        _layoutPath = layoutPath;
        _saveDebounce = saveDebounce ?? DefaultSaveDebounce;
    }

    internal EditorWorkspaceLayoutState State => _state;
    internal EditorWorkspaceMode ActiveWorkspace => _state.ActiveWorkspace;
    internal bool IsApplyingLayout => _isApplyingLayout;
    internal bool IsDirty => _isDirty;
    internal bool IsReadOnlyRecovery => _readOnlyRecovery;

    /// <summary>Loads persisted layout state (using read-only fallback on invalid files) and applies initial UI state.</summary>
    internal void Initialize()
    {
        _state = _shouldPersist
            ? EditorWorkspaceLayoutState.Load(out _pendingDiagnostic, _layoutPath)
            : EditorWorkspaceLayoutState.Default;
        _readOnlyRecovery = _pendingDiagnostic is not null;
        _isDirty = false;

        ApplyLayout(_state.ActiveWorkspace);
        _host.ApplyProgressiveDisclosure(_state.ActiveWorkspace);
        _host.SyncModeControls(_state.ActiveWorkspace);
    }

    /// <summary>Attaches or detaches an <see cref="EditorShellViewModel"/> and synchronizes workspace hooks and diagnostics.</summary>
    internal void AttachShell(EditorShellViewModel? shell)
    {
        if (_shell is not null)
        {
            _shell.SwitchWorkspaceRequested = null;
            _shell.CanRefreshWorkspaceMaterialSummary = null;
            _shell.Browser.PropertyChanged -= OnBrowserPropertyChanged;
            _shell.Workspace.Changed -= OnProjectChanged;
        }

        _shell = shell;
        if (shell is null) return;

        shell.SwitchWorkspaceRequested = TrySwitchWorkspace;
        shell.CanRefreshWorkspaceMaterialSummary = _host.CanRefreshMaterialSummary;
        shell.Browser.PropertyChanged += OnBrowserPropertyChanged;
        shell.Workspace.Changed += OnProjectChanged;

        var mode = _state.ActiveWorkspace;
        shell.SetWorkspaceMode(mode, refreshMaterialSummary: false);
        ApplyLayout(mode);
        _host.ApplyProgressiveDisclosure(mode);
        _host.SyncModeControls(mode);
        shell.RefreshWorkspaceModelSummary();
        shell.RefreshWorkspaceCommandStates();

        if (_pendingDiagnostic is { Length: > 0 } diagnostic)
        {
            shell.OperationStatus = diagnostic;
            _pendingDiagnostic = null;
        }
    }

    /// <summary>Switches the active workspace mode without reconstructing the session, losing selection/drafts,
    /// moving the playhead, or mutating undo history. Validates active inline lighting input before leaving.</summary>
    internal bool TrySwitchWorkspace(EditorWorkspaceMode targetMode)
    {
        if (_shell is null) return false;
        if (_shell.IsBusy)
        {
            _host.SyncModeControls(_shell.ActiveWorkspaceMode);
            return false;
        }
        var shell = _shell;
        targetMode = EditorWorkspacePresets.NormalizeMode(targetMode);
        if (shell.ActiveWorkspaceMode == targetMode)
        {
            _host.SyncModeControls(targetMode);
            return true;
        }

        // Guard inline lighting edits before leaving any mode where lighting input may be invalid.
        if (shell.InspectorPage == EditorInspectorPage.Lighting && !_host.TryCommitInlineLighting())
        {
            _host.SyncModeControls(shell.ActiveWorkspaceMode);
            return false;
        }

        CaptureLayoutIntoState(shell.ActiveWorkspaceMode);

        // Entering ModelEditing replaces the right inspector tabs with the model-editing dock host;
        // exit the lighting page cleanly after its inline input has already validated.
        if (targetMode == EditorWorkspaceMode.ModelEditing && shell.InspectorPage == EditorInspectorPage.Lighting)
            shell.ShowInspectorPage(EditorInspectorPage.Style);

        // Classic engines never expose Modern-only Material pages when switching to SceneAndRendering.
        if (targetMode == EditorWorkspaceMode.SceneAndRendering
            && !shell.SupportsModernLightingWorkspace
            && shell.InspectorPage == EditorInspectorPage.Material)
            shell.ShowInspectorPage(EditorInspectorPage.Style);

        shell.SetWorkspaceMode(targetMode, refreshMaterialSummary: false);
        _state = _state.WithActiveWorkspace(targetMode);

        ApplyLayout(targetMode);
        _host.ApplyProgressiveDisclosure(targetMode);
        _host.SyncModeControls(targetMode);
        shell.RefreshAfterWorkspaceSwitch();
        _host.RefreshPostSwitchPresentation(shell);

        ScheduleSave();
        return true;
    }

    /// <summary>Handles user-triggered workspace selection controls and re-syncs checked state if rejected.</summary>
    internal void SelectWorkspace(EditorWorkspaceMode targetMode)
    {
        _ = TrySwitchWorkspace(targetMode);
        _host.SyncModeControls(_shell?.ActiveWorkspaceMode ?? _state.ActiveWorkspace);
    }

    /// <summary>Restores the active workspace's layout to its default preset and schedules persistence.</summary>
    internal void ResetCurrentWorkspace()
    {
        var mode = _shell?.ActiveWorkspaceMode ?? _state.ActiveWorkspace;
        _state = _state.ResetWorkspace(mode);
        _host.ResetOutlineFilter(_shell?.IsLightingPage == true);
        ApplyLayout(mode);
        _host.ApplyProgressiveDisclosure(mode);
        ScheduleSave();
    }

    /// <summary>Captures user-driven panel resize or visibility mutations and schedules a debounced save.</summary>
    internal void NotifyLayoutMutated()
    {
        if (_isApplyingLayout) return;
        var mode = _shell?.ActiveWorkspaceMode ?? _state.ActiveWorkspace;
        CaptureLayoutIntoState(mode);
        ScheduleSave();
    }

    /// <summary>Fits visible rail widths to the current window width under the re-entrancy guard without marking dirty.</summary>
    internal void FitVisibleRailsForResize(
        double currentLeft,
        bool leftVisible,
        double currentRight,
        bool rightVisible,
        double availableWidth,
        Action<double, double> applyFittedWidths)
    {
        ArgumentNullException.ThrowIfNull(applyFittedWidths);
        if (_isApplyingLayout || (!leftVisible && !rightVisible) || availableWidth <= 0) return;

        var (fittedLeft, fittedRight) = EditorWorkspacePresets.FitRailWidthsToViewport(
            currentLeft, leftVisible, currentRight, rightVisible, availableWidth);

        _isApplyingLayout = true;
        try
        {
            applyFittedWidths(fittedLeft, fittedRight);
        }
        finally
        {
            _isApplyingLayout = false;
        }
    }

    /// <summary>Flushes any pending user layout change to disk. Untouched or read-only-recovered files are never overwritten.</summary>
    internal void FlushPendingSave(bool captureCurrent)
    {
        _host.CancelDebouncedSave();
        if (!_shouldPersist) return;
        // Preserve untouched or read-only-recovered editor-layout.json files until the user actively mutates the layout.
        if (!_isDirty || _readOnlyRecovery) return;
        if (captureCurrent)
        {
            var mode = _shell?.ActiveWorkspaceMode ?? _state.ActiveWorkspace;
            CaptureLayoutIntoState(mode);
        }
        _isDirty = false;
        try
        {
            _state.Save(_layoutPath);
        }
        catch (Exception error) when (EditorLocalJsonStorage.IsStorageFailure(error))
        {
            System.Diagnostics.Trace.WriteLine(error);
        }
    }

    private void ApplyLayout(EditorWorkspaceMode mode)
    {
        var layout = _state.GetLayout(mode);
        double availableWidth = _host.GetAvailableWindowWidth();
        var (leftWidth, rightWidth) = EditorWorkspacePresets.FitRailWidthsToViewport(
            layout.LeftRailWidth,
            layout.LeftRailVisible,
            layout.RightRailWidth,
            layout.RightRailVisible,
            availableWidth);

        _isApplyingLayout = true;
        try
        {
            _host.ApplyPanelLayout(layout, leftWidth, rightWidth);
        }
        finally
        {
            _isApplyingLayout = false;
        }
    }

    private void CaptureLayoutIntoState(EditorWorkspaceMode mode)
    {
        var captured = _host.CapturePanelLayout();
        _state = _state
            .WithActiveWorkspace(mode)
            .WithWorkspaceLayout(mode, captured);
    }

    private void ScheduleSave()
    {
        if (!_shouldPersist) return;
        _readOnlyRecovery = false;
        _isDirty = true;
        _host.ScheduleDebouncedSave(_saveDebounce, () => FlushPendingSave(captureCurrent: true));
    }

    private void OnBrowserPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is null or nameof(EditorModelBrowserViewModel.SelectedModel))
            _shell?.RefreshWorkspaceModelSummary();
    }

    private void OnProjectChanged(object? sender, EventArgs args)
        => _shell?.RefreshWorkspaceModelSummary();
}
