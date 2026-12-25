// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Yukiori.Application.History;

namespace Mda.App;

public partial class EditorWindow
{
    private async void ShowProjectHistory(object? sender, RoutedEventArgs args)
    {
        if (_shell is not { IsBusy: false } shell || !CommitPendingInlineLighting()) return;
        shell.StopPlayback();
        shell.SynchronizePendingScrub();
        try
        {
            using var start = await TryGetStartLocationAsync(CurrentProjectDirectory, _recentProjects.Current.LastProjectDirectory);
            var folders = await StorageProvider.OpenFolderPickerAsync(new()
            {
                Title = EditorLocalization.Text("Mda.Text.Versions.Directory"),
                SuggestedStartLocation = start, AllowMultiple = false
            });
            using var directory = folders.FirstOrDefault();
            if (directory?.TryGetLocalPath() is { } path)
                await ReviewProjectHistoryAsync(path);
        }
        catch (Exception error) { await ShowErrorAsync(error); }
    }

    internal async Task ReviewProjectHistoryAsync(string directory)
    {
        if (_shell is not { IsBusy: false } shell) return;
        var workspace = shell.Workspace;
        var document = workspace.DocumentId;
        string title = EditorLocalization.Text("Mda.Text.Versions.Title");
        EditorProjectVersions? current = null;
        async Task WithHistoryGuardAsync(Func<CancellationToken, Task> operation)
        {
            await ExecuteAsync(title, async token =>
            {
                try { await operation(token); }
                catch (HistoryViewChangedException)
                {
                    // Show the failure, then rebuild the picker. Never resubmit an old selection.
                    current = null;
                    throw EditorLocalization.InvalidOperation("Mda.Text.Versions.Changed");
                }
            });
        }

        while (ReferenceEquals(shell, _shell) && workspace.DocumentId == document && !shell.IsBusy)
        {
            if (current is null)
            {
                await ExecuteAsync(title, async token =>
                    current = await Task.Run(() => new EditorProjectVersions(workspace, directory), token));
                if (current is null || !ReferenceEquals(shell, _shell) || workspace.DocumentId != document) return;
            }
            var versions = current;
            var picker = new EditorProjectHistoryWindow(this, versions, shell.HasProject && !workspace.NeedsUpgradeCopy);
            var request = await picker.ShowDialog<VersionRequest?>(this);
            if (request is null || workspace.DocumentId != document || !ReferenceEquals(shell, _shell)) return;
            switch (request.Action)
            {
                case VersionAction.Open:
                    await OpenVersionAsync(token => versions.Prepare(request.Source!.Value, token));
                    return;
                case VersionAction.OpenMotion:
                    await OpenVersionAsync(token => versions.PrepareMotionCopy(
                        versions.Head!.Value, request.Source!.Value, request.Motion!.Value, token));
                    return;
                case VersionAction.Record:
                    if (await CheckPoseDraftsAsync(preserveModelDrafts: true, preserveLoneLightDraft: true, includeSelfShadowDraft: true)
                        && await EnsureMotionHeadersAsync()
                        && (!shell.SceneInspector.HasLightDraft || await shell.SceneInspector.TryRegisterLightKeyframeAsync())
                        && workspace.DocumentId == document)
                        await WithHistoryGuardAsync(token => versions.RecordAsync(request.Label, token));
                    break;
                case VersionAction.Fork:
                    await WithHistoryGuardAsync(token => Task.Run(() => versions.Fork(request.Label, request.Source!.Value, token), token));
                    break;
                case VersionAction.Switch:
                    await WithHistoryGuardAsync(token => Task.Run(() => versions.Switch(request.Branch, token), token));
                    break;
                case VersionAction.Repair:
                    await WithHistoryGuardAsync(token => Task.Run(() => versions.RepairIndex(token), token));
                    current = null;
                    break;
                case VersionAction.Merge:
                    var target = versions.Head!.Value;
                    var source = request.Source!.Value;
                    var motion = request.Motion!.Value;
                    HistoryMergePlan? plan = null;
                    await WithHistoryGuardAsync(async token =>
                        plan = await Task.Run(() => versions.Plan(target, source, motion), token));
                    if (plan is null || !ReferenceEquals(shell, _shell) || workspace.DocumentId != document) break;
                    var (confirmed, choice) = await ConfirmMotionMergeAsync(plan);
                    if (!confirmed) break;
                    var message = EditorLocalization.Format("Mda.Text.Versions.Merged", source.ShortId, motion.Key[..8]);
                    await WithHistoryGuardAsync(token => Task.Run(() =>
                        versions.Merge(request.Branch, target, source, motion, choice, message, token), token));
                    break;
            }
        }
    }

    private async Task<(bool Confirmed, MergeResolutionChoice? Choice)> ConfirmMotionMergeAsync(HistoryMergePlan plan)
    {
        var title = EditorLocalization.Text("Mda.Text.Versions.Merge");
        if (!plan.HasConflicts)
            return (await EditorDialogs.ConfirmAsync(this, title, EditorLocalization.Text("Mda.Text.Versions.Confirm")), null);

        int answer = await EditorDialogs.ChooseAsync(this, title,
            EditorLocalization.Format("Mda.Text.Versions.Conflict",
                plan.TargetCheckpointId.ShortId, plan.SourceCheckpointId.ShortId),
            [EditorLocalization.Text("取消"), EditorLocalization.Text("Mda.Text.Versions.Keep"),
             EditorLocalization.Text("Mda.Text.Versions.Take")]);
        return answer switch
        {
            1 => (true, MergeResolutionChoice.KeepTarget),
            2 => (true, MergeResolutionChoice.TakeSource),
            _ => (false, null)
        };
    }

    private async Task OpenVersionAsync(Func<CancellationToken, EditorProjectWorkspace.PreparedOpen> prepare)
    {
        if (_shell is not { IsBusy: false } shell) return;
        var document = shell.Workspace.DocumentId;
        string title = EditorLocalization.Text("Mda.Text.Versions.Open");
        EditorProjectWorkspace.PreparedOpen? candidate = null;
        try
        {
            await ExecuteAsync(title, async token => candidate = await Task.Run(() => prepare(token), token));
            if (candidate is null || !ReferenceEquals(shell, _shell) || shell.Workspace.DocumentId != document
                || !await CheckUnsavedAsync() || !ReferenceEquals(shell, _shell) || shell.Workspace.DocumentId != document) return;

            shell.CancelPendingScrub();
            await ExecuteAsync(title, async token =>
            {
                await Task.Run(() => candidate.Adopt(token, recovered: true), token);
                shell.RefreshWorkspace();
                shell.CurrentFrame = (int)shell.Workspace.Session!.CurrentFrame;
                shell.OperationStatus = EditorLocalization.Text("Mda.Text.Versions.Opened");
            });
        }
        finally { candidate?.Dispose(); }
    }
}
