// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Windows.Input;
using static Mda.App.EditorLocalization;

namespace Mda.App;

/// <summary>Progressive workspace mode state, switch commands and read-only model-editing dock projection.
/// Switching workspaces never reconstructs the project session, clears drafts, moves the playhead, or mutates undo history.</summary>
public sealed partial class EditorShellViewModel
{
    private EditorWorkspaceMode _activeWorkspaceMode = EditorWorkspaceMode.Animation;
    private WorkspaceCommand? _switchToAnimationWorkspaceCommand;
    private WorkspaceCommand? _switchToModelEditingWorkspaceCommand;
    private WorkspaceCommand? _switchToSceneAndRenderingWorkspaceCommand;

    internal Func<EditorWorkspaceMode, bool>? SwitchWorkspaceRequested { get; set; }

    /// <summary>Optional host-injected readiness predicate indicating when material summary drafts
    /// may be materialized (decouples this view model from static Avalonia application state).</summary>
    internal Func<bool>? CanRefreshWorkspaceMaterialSummary { get; set; }

    public EditorWorkspaceMode ActiveWorkspaceMode => _activeWorkspaceMode;
    public bool IsAnimationWorkspace => _activeWorkspaceMode == EditorWorkspaceMode.Animation;
    public bool IsModelEditingWorkspace => _activeWorkspaceMode == EditorWorkspaceMode.ModelEditing;
    public bool IsSceneAndRenderingWorkspace => _activeWorkspaceMode == EditorWorkspaceMode.SceneAndRendering;

    /// <summary>The right-rail inspector tabs stay hidden while the dedicated ModelEditing dock host is active.</summary>
    public bool ShowsInspectorPagesInWorkspace => !IsModelEditingWorkspace;

    /// <summary>Model selector stays visible on non-lighting inspector pages and always in ModelEditing.</summary>
    public bool ShowsModelSelectionHeader => IsModelEditingWorkspace || !IsLightingPage;

    /// <summary>Modern-only material summary list in ModelEditing; always hidden under Classic engine.</summary>
    public bool ShowsModelEditingMaterialSummary => SupportsModernLightingWorkspace && MaterialInspector.HasMaterials;

    public string ActiveWorkspaceLabel => Text(_activeWorkspaceMode switch
    {
        EditorWorkspaceMode.ModelEditing => "Mda.Text.Workspace.ModelEditing",
        EditorWorkspaceMode.SceneAndRendering => "Mda.Text.Workspace.SceneAndRendering",
        _ => "Mda.Text.Workspace.Animation"
    });

    public bool HasModelEditingSelection => Browser.SelectedModel is not null;
    public string ModelEditingSelectedName => Browser.SelectedModel?.Name ?? "";
    public string ModelEditingSelectedRole => Browser.SelectedModel?.RoleLabel ?? "";
    public string ModelEditingStructureSummary => Browser.SelectedModel is { } model
        ? Format("Mda.Text.Workspace.ModelEditing.SummaryFormat",
            model.PmxModel.Bones.Count,
            model.PmxModel.Morphs.Count,
            model.PmxModel.Materials.Count)
        : "";

    public ICommand SwitchToAnimationWorkspaceCommand => _switchToAnimationWorkspaceCommand ??=
        new WorkspaceCommand(() => RequestWorkspaceMode(EditorWorkspaceMode.Animation), () => !IsBusy);

    public ICommand SwitchToModelEditingWorkspaceCommand => _switchToModelEditingWorkspaceCommand ??=
        new WorkspaceCommand(() => RequestWorkspaceMode(EditorWorkspaceMode.ModelEditing), () => !IsBusy);

    public ICommand SwitchToSceneAndRenderingWorkspaceCommand => _switchToSceneAndRenderingWorkspaceCommand ??=
        new WorkspaceCommand(() => RequestWorkspaceMode(EditorWorkspaceMode.SceneAndRendering), () => !IsBusy);

    public bool RequestWorkspaceMode(EditorWorkspaceMode mode)
    {
        if (IsBusy) return false;
        mode = EditorWorkspacePresets.NormalizeMode(mode);
        if (SwitchWorkspaceRequested is { } handler)
            return handler(mode);
        SetWorkspaceMode(mode);
        return true;
    }

    internal void SetWorkspaceMode(EditorWorkspaceMode mode, bool refreshMaterialSummary = true)
    {
        mode = EditorWorkspacePresets.NormalizeMode(mode);
        if (_activeWorkspaceMode == mode) return;
        bool restoreLighting = IsModelEditingWorkspace && IsLightInspector && IsStylePage;
        _activeWorkspaceMode = mode;
        // The model dock replaces the inspector. Keep the light context until selection actually changes.
        if (IsModelEditingWorkspace && IsLightingPage)
            ShowInspectorPage(EditorInspectorPage.Style);
        else if (restoreLighting)
            ShowInspectorPage(EditorInspectorPage.Lighting);
        NotifyWorkspaceModeChanged(refreshMaterialSummary);
    }

    internal void RefreshWorkspaceModelSummary(bool refreshMaterials = true)
    {
        NotifyWorkspaceModelSummaryProperties();
        if (refreshMaterials)
            RefreshWorkspaceMaterialSummary();
    }

    internal void RefreshAfterWorkspaceSwitch()
    {
        if (!TryRefreshInspectorPages())
            RefreshWorkspaceMaterialSummary();
    }

    internal void RefreshWorkspaceCommandStates()
    {
        _switchToAnimationWorkspaceCommand?.RaiseCanExecuteChanged();
        _switchToModelEditingWorkspaceCommand?.RaiseCanExecuteChanged();
        _switchToSceneAndRenderingWorkspaceCommand?.RaiseCanExecuteChanged();
    }

    private void NotifyWorkspaceModeChanged(bool refreshMaterialSummary)
    {
        OnPropertyChanged(nameof(ActiveWorkspaceMode));
        OnPropertyChanged(nameof(IsAnimationWorkspace));
        OnPropertyChanged(nameof(IsModelEditingWorkspace));
        OnPropertyChanged(nameof(IsSceneAndRenderingWorkspace));
        OnPropertyChanged(nameof(ShowsInspectorPagesInWorkspace));
        OnPropertyChanged(nameof(ShowsModelSelectionHeader));
        OnPropertyChanged(nameof(ActiveWorkspaceLabel));
        NotifyWorkspaceModelSummaryProperties();
        if (refreshMaterialSummary)
            RefreshWorkspaceMaterialSummary();
    }

    private void NotifyWorkspaceModelSummaryProperties()
    {
        OnPropertyChanged(nameof(HasModelEditingSelection));
        OnPropertyChanged(nameof(ModelEditingSelectedName));
        OnPropertyChanged(nameof(ModelEditingSelectedRole));
        OnPropertyChanged(nameof(ModelEditingStructureSummary));
        OnPropertyChanged(nameof(ShowsModelSelectionHeader));
    }

    private void RefreshWorkspaceMaterialSummary()
    {
        if (CanRefreshWorkspaceMaterialSummary?.Invoke() == true
            && IsModelEditingWorkspace
            && SupportsModernLightingWorkspace)
        {
            MaterialInspector.Refresh(Workspace, Browser.SelectedModel?.ObjectId, !IsBusy, true);
        }
        OnPropertyChanged(nameof(ShowsModelEditingMaterialSummary));
    }
}
