// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace Mda.App;

public partial class EditorWindow
{
    private bool processingFileDrop;
    internal bool IsFileDropInProgress => processingFileDrop;

    private void InitializeFileDrop()
    {
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragEnterEvent, OnEditorFilesDragged, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(DragDrop.DragOverEvent, OnEditorFilesDragged, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(DragDrop.DragLeaveEvent, OnEditorFilesDragLeft, RoutingStrategies.Bubble, handledEventsToo: true);
        AddHandler(DragDrop.DropEvent, OnEditorFilesDropped, RoutingStrategies.Bubble, handledEventsToo: true);
        Deactivated += (_, _) => HideFileDropHint();
    }

    private bool CanReceiveFileDrop => !processingFileDrop && !_closingConfirmed && !_closingPrompt
        && !_outputSettingsOpen && _shell is { IsBusy: false }
        && !OwnedWindows.Any(window => window.IsVisible && window is not EditorPluginToolWindow);

    private void OnEditorFilesDragged(object? sender, DragEventArgs args)
    {
        // Leave text and other native control transfers alone. File drops are routed
        // through the editor even when the pointer is over an editable text field.
        if (!args.DataTransfer.Contains(DataFormat.File)) return;
        var (inspection, _) = InspectDraggedFiles(args);
        bool accepted = inspection.CanAccept && args.DragEffects.HasFlag(DragDropEffects.Copy);
        args.DragEffects = accepted ? DragDropEffects.Copy : DragDropEffects.None;
        if (!inspection.CanAccept || accepted) ShowFileDropHint(inspection, accepted);
        else HideFileDropHint();
        args.Handled = true;
    }

    private void OnEditorFilesDragLeft(object? sender, DragEventArgs args) => HideFileDropHint();

    private async void OnEditorFilesDropped(object? sender, DragEventArgs args)
    {
        HideFileDropHint();
        if (!args.DataTransfer.Contains(DataFormat.File)) return;
        var (inspection, paths) = InspectDraggedFiles(args); // Platform transfer objects need not survive an await.
        args.Handled = true;
        if (!inspection.CanAccept || !args.DragEffects.HasFlag(DragDropEffects.Copy) || paths is null)
        {
            args.DragEffects = DragDropEffects.None;
            if (!inspection.CanAccept && _shell is { IsBusy: false } shell)
                shell.OperationStatus = inspection.FormatMessage();
            return;
        }
        args.DragEffects = DragDropEffects.Copy;
        await ImportDroppedFilesAsync(paths);
    }

    private (EditorFileDropInspection Inspection, string[]? Paths) InspectDraggedFiles(DragEventArgs args)
    {
        if (!CanReceiveFileDrop)
            return (EditorFileDropPlan.InspectSelection(null, blockedByDialogOrBusy: true), null);
        var items = args.DataTransfer.TryGetFiles()?.Take(EditorFileDropPlan.MaximumPaths + 1).ToArray();
        if (items is null || items.Length == 0)
            return (EditorFileDropPlan.InspectSelection([]), null);
        if (items.Any(item => item is IStorageFolder || item is not IStorageFile))
            return (EditorFileDropPlan.InspectSelection(null, containsFolder: true), null);
        if (items.Length > EditorFileDropPlan.MaximumPaths)
            return (EditorFileDropPlan.InspectSelection(null, exceedsLimit: true), null);
        var paths = new string[items.Length];
        for (int i = 0; i < items.Length; i++)
        {
            string? local = items[i].TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(local))
                return (EditorFileDropPlan.InspectSelection([" "]), null);
            paths[i] = local;
        }
        var inspection = EditorFileDropPlan.InspectSelection(paths);
        return (inspection, inspection.CanAccept ? paths : null);
    }

    private void ShowFileDropHint(EditorFileDropInspection inspection, bool accepted)
    {
        if (this.FindControl<Border>("FileDropHintBanner") is not { } banner) return;
        banner.Classes.Set("rejected", !accepted);
        if (this.FindControl<PathIcon>("FileDropHintAcceptIcon") is { } acceptIcon) acceptIcon.IsVisible = accepted;
        if (this.FindControl<PathIcon>("FileDropHintRejectIcon") is { } rejectIcon) rejectIcon.IsVisible = !accepted;
        if (this.FindControl<TextBlock>("FileDropHintText") is { } text) text.Text = inspection.FormatMessage();
        banner.IsVisible = true;
    }

    private void HideFileDropHint()
    {
        if (this.FindControl<Border>("FileDropHintBanner") is { } banner)
            banner.IsVisible = false;
    }

    internal async Task<bool> ImportDroppedFilesAsync(IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (!CanReceiveFileDrop || _shell is not { } shell) return false;
        // This latch covers preflight and dialogs, where the existing operation's
        // IsBusy is deliberately false. Do not queue a second drop behind this one.
        processingFileDrop = true;
        shell.StopPlayback();
        try
        {
            var frozenPaths = paths.ToArray();
            var document = shell.Workspace.DocumentId;
            var preferences = _preferences;
            var format = shell.Workspace.ProjectFormat;
            EditorFileDropPlan? plan = null;
            await ExecuteAsync(EditorLocalization.Text("Mda.Text.FileDrop.Preparing"), async token =>
                plan = await Task.Run(() => EditorFileDropPlan.Prepare(frozenPaths, preferences, format, token), token));
            if (plan is null) return false;
            Guid? target = shell.Browser.SelectedModel?.ObjectId;
            foreach (var request in plan.Requests)
            {
                if (!ReferenceEquals(shell, _shell) || shell.IsBusy || document != shell.Workspace.DocumentId
                    || (request.Kind is EditorFileOpenKind.Motion or EditorFileOpenKind.Pose
                        && target.HasValue && target != shell.Browser.SelectedModel?.ObjectId))
                { shell.MarkOperationCancelled(); return false; }
                if (!await OpenAssociatedFileAsync(request))
                {
                    if (shell.ActivityState != EditorActivityState.Failed) shell.MarkOperationCancelled();
                    return false;
                }
                if (request.Kind is EditorFileOpenKind.Model or EditorFileOpenKind.Motion or EditorFileOpenKind.Pose)
                    target = shell.Browser.SelectedModel?.ObjectId;
            }
            return true;
        }
        catch (Exception error) { await ShowErrorAsync(error); return false; }
        finally { processingFileDrop = false; }
    }
}
