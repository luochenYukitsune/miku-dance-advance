// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;
using Yukiori.Application.History;

namespace Mda.App;

/// <summary>Durable checkpoints are independent of both document undo and autosave recovery.</summary>
internal sealed class EditorProjectVersions
{
    private readonly EditorProjectWorkspace workspace;
    private readonly ProjectHistoryStore store;
    private readonly EditorVersionArchive archive;

    internal EditorProjectVersions(EditorProjectWorkspace workspace, string directory)
    {
        this.workspace = workspace;
        var format = workspace.ProjectFormat;
        store = ProjectHistoryStore.Open(Path.Combine(directory, ".mda-history" + format.Extension),
            new ProjectHistoryStoreOptions { RequireUnchangedHistory = true });
        archive = new(store, format);
        // Reject an unrelated or malformed history before enabling any dialog action.
        if (Head is { } head)
        {
            string project = Project(head);
            foreach (var version in Versions)
            {
                if (Project(version.Id) != project)
                    throw EditorLocalization.InvalidOperation("Mda.Text.Versions.Mismatch");
                foreach (var entry in version.Entries.Where(e => e.Domain == ProjectHistoryDomain.Motion))
                    EditorVersionArchive.ValidateMotion(entry);
            }
        }
    }

    internal string ActiveBranch => store.ActiveBranchName;
    internal bool UsedFallback => store.LastRecoveryReport.RecoveredFromFallback;
    internal bool Incomplete => store.LastRecoveryReport.HasIncompleteAncestry;
    internal bool CanWrite => !UsedFallback && !Incomplete;
    internal IReadOnlyList<CheckpointManifest> Versions => store.ListLoadedCheckpoints();
    internal IReadOnlyList<HistoryBranch> Branches => store.ListBranches();
    internal CheckpointId? Head => store.TryGetBranch(ActiveBranch, out var branch) ? branch!.Head : null;

    internal async Task<CheckpointManifest> RecordAsync(string message, CancellationToken token)
    {
        if (workspace.NeedsUpgradeCopy)
            throw EditorLocalization.InvalidOperation("Mda.Text.Project.UpgradeNewFile");
        string branch = ActiveBranch;
        using var snapshot = workspace.CaptureRecoverySnapshot(token);
        if (Head is { } head && Project(head) != snapshot.ProjectId.ToString("N"))
            throw EditorLocalization.InvalidOperation("Mda.Text.Versions.Mismatch");
        var motions = workspace.Motions;
        return await Task.Run(() => archive.RecordAsync(snapshot, message, branch, motions, token), token);
    }

    internal void Fork(string name, CheckpointId version, CancellationToken token)
        => store.CreateBranch(name, version, cancellationToken: token);

    internal void Switch(string name, CancellationToken token) => store.SwitchBranch(name, token);

    // An explicit choice repairs only the history index, never the open project or its recovery files.
    internal void RepairIndex(CancellationToken token) => store.RecoverAndPersist(token);

    internal EditorProjectWorkspace.PreparedOpen Prepare(CheckpointId version, CancellationToken token)
        => archive.Prepare(workspace, store.GetCheckpoint(version).Entries, token);

    // A historical motion may be older than the common ancestor. Restoring it must neither
    // rewrite a branch nor pretend that the rest of the source has been merged.
    internal EditorProjectWorkspace.PreparedOpen PrepareMotionCopy(CheckpointId target, CheckpointId source,
        HistoryEntryKey motion, CancellationToken token)
    {
        var selected = RequireMotionChange(target, source, motion);
        var entries = store.GetCheckpoint(target).Entries
            .Select(e => e.EntryKey == motion ? selected.Right! : e).ToArray();
        return archive.Prepare(workspace, entries, token);
    }

    internal IReadOnlyList<HistoryDiffEntry> MotionChanges(CheckpointId target, CheckpointId source)
    {
        if (Project(target) != Project(source))
            throw EditorLocalization.InvalidOperation("Mda.Text.Versions.Mismatch");
        return store.Diff(target, source, MergeSelection.ForDomains(ProjectHistoryDomain.Motion)).Changes
            .Where(change => change.ChangeKind == HistoryChangeKind.Modified).ToArray();
    }

    private HistoryDiffEntry RequireMotionChange(CheckpointId target, CheckpointId source, HistoryEntryKey motion)
        => MotionChanges(target, source).SingleOrDefault(change => change.EntryKey == motion)
            ?? throw EditorLocalization.InvalidOperation("Mda.Text.Versions.NoChanges");

    // Button state only. Planning and committing each verify the disk view off the UI thread.
    internal bool CanOfferMerge(CheckpointId target, CheckpointId source, HistoryEntryKey motion)
    {
        if (!CanWrite) return false;
        return store.FindLowestCommonAncestor(target, source) is not { } ancestor
            || store.Diff(ancestor, source, MergeSelection.ForKeys(motion)).Changes.Count != 0;
    }

    internal HistoryMergePlan Plan(CheckpointId target, CheckpointId source, HistoryEntryKey motion,
        MergeResolutionChoice? choice = null)
    {
        RequireMotionChange(target, source, motion);
        MergeResolution[] decisions = choice switch
        {
            null => [],
            MergeResolutionChoice.KeepTarget => [MergeResolution.KeepTarget(motion.Domain, motion.Key)],
            MergeResolutionChoice.TakeSource => [MergeResolution.TakeSource(motion.Domain, motion.Key)],
            _ => throw new ArgumentOutOfRangeException(nameof(choice))
        };
        return store.PlanSelectiveMerge(target, source, MergeSelection.ForKeys(motion), decisions);
    }

    internal CheckpointManifest Merge(string branch, CheckpointId target, CheckpointId source,
        HistoryEntryKey motion, MergeResolutionChoice? choice, string message, CancellationToken token)
    {
        var plan = Plan(target, source, motion, choice);
        if (plan.HasConflicts)
            throw new HistoryMergeConflictException(plan.UnresolvedConflicts);
        if (plan.AppliedSourceChanges.Count == 0 && plan.ResolvedConflicts.Count == 0)
            throw EditorLocalization.InvalidOperation("Mda.Text.Versions.NoChanges");

        // Validate with the current engine before advancing the branch. CommitMerge rechecks the expected head.
        using var candidate = archive.Prepare(workspace, plan.MergedEntries, token);
        return store.CommitMerge(plan, message, branch,
            metadata: new Dictionary<string, string> { ["project"] = Project(target) }, cancellationToken: token);
    }

    private string Project(CheckpointId id)
    {
        if (!store.GetCheckpoint(id).Metadata.TryGetValue("project", out var project)
            || !Guid.TryParseExact(project, "N", out _))
            throw EditorLocalization.InvalidOperation("Mda.Text.Versions.Mismatch");
        return project;
    }
}
