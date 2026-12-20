// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Security.Cryptography;
using System.Text;
using Yukiori.Application.History;
using Xunit;

namespace Yukiori.Application.Tests;

public sealed class ProjectHistoryDiffAndMergeTests : IDisposable
{
    private readonly string workRoot = Path.Combine(
        Path.GetTempPath(),
        "yukiori-history-merge-tests-" + Guid.NewGuid().ToString("N"));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public ProjectHistoryDiffAndMergeTests() => Directory.CreateDirectory(workRoot);

    public void Dispose()
    {
        if (Directory.Exists(workRoot))
        {
            try
            {
                Directory.Delete(workRoot, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public void Diff_AcrossAllFiveDomains_DetectsAddedRemovedContentAndMetadataChanges()
    {
        var left = BuildManifest(
            sequence: 1,
            "left",
            [
                MakeEntry(ProjectHistoryDomain.Character, "char/miku", "miku-v1", "application/x-pmx"),
                MakeEntry(ProjectHistoryDomain.Motion, "motion/miku", "walk-v1", "application/x-vmd"),
                MakeEntry(ProjectHistoryDomain.Lighting, "stage/sun", "sun-v1", "application/json", ("preset", "day")),
                MakeEntry(ProjectHistoryDomain.Material, "char/miku/hair", "hair-v1", "application/json"),
                MakeEntry(ProjectHistoryDomain.Extension, "plugin/legacy.tool/cfg", "legacy-bytes", "application/octet-stream"),
            ]);

        var right = BuildManifest(
            sequence: 2,
            "right",
            [
                // Unchanged Character
                MakeEntry(ProjectHistoryDomain.Character, "char/miku", "miku-v1", "application/x-pmx"),
                // Content-modified Motion
                MakeEntry(ProjectHistoryDomain.Motion, "motion/miku", "dance-v2", "application/x-vmd"),
                // Metadata-only modified Lighting (same payload bytes, updated attribute)
                MakeEntry(ProjectHistoryDomain.Lighting, "stage/sun", "sun-v1", "application/json", ("preset", "sunset")),
                // Removed Material (char/miku/hair absent), Added Material (char/miku/dress)
                MakeEntry(ProjectHistoryDomain.Material, "char/miku/dress", "dress-v1", "application/json"),
                // Unchanged Extension + Added Extension
                MakeEntry(ProjectHistoryDomain.Extension, "plugin/legacy.tool/cfg", "legacy-bytes", "application/octet-stream"),
                MakeEntry(ProjectHistoryDomain.Extension, "plugin/new.fx/state", "fx-v1", "application/octet-stream"),
            ]);

        var report = ProjectHistoryDiffAndMerge.Diff(left, right);
        Assert.True(report.HasChanges);
        Assert.Equal(left.Id, report.LeftCheckpointId);
        Assert.Equal(right.Id, report.RightCheckpointId);

        Assert.Equal(0, report.ChangeCountsByDomain[ProjectHistoryDomain.Character]);
        Assert.Equal(1, report.ChangeCountsByDomain[ProjectHistoryDomain.Motion]);
        Assert.Equal(1, report.ChangeCountsByDomain[ProjectHistoryDomain.Lighting]);
        Assert.Equal(2, report.ChangeCountsByDomain[ProjectHistoryDomain.Material]);
        Assert.Equal(1, report.ChangeCountsByDomain[ProjectHistoryDomain.Extension]);

        var motionDiff = Assert.Single(report.GetChanges(ProjectHistoryDomain.Motion));
        Assert.Equal(HistoryChangeKind.Modified, motionDiff.ChangeKind);
        Assert.True(motionDiff.ContentChanged);
        Assert.False(motionDiff.MetadataChanged);

        var lightingDiff = Assert.Single(report.GetChanges(ProjectHistoryDomain.Lighting));
        Assert.Equal(HistoryChangeKind.Modified, lightingDiff.ChangeKind);
        Assert.False(lightingDiff.ContentChanged);
        Assert.True(lightingDiff.MetadataChanged);

        var materialDiffs = report.GetChanges(ProjectHistoryDomain.Material);
        Assert.Contains(materialDiffs, d => d.Key == "char/miku/hair" && d.ChangeKind == HistoryChangeKind.Removed);
        Assert.Contains(materialDiffs, d => d.Key == "char/miku/dress" && d.ChangeKind == HistoryChangeKind.Added);

        var extDiff = Assert.Single(report.GetChanges(ProjectHistoryDomain.Extension));
        Assert.Equal(HistoryChangeKind.Added, extDiff.ChangeKind);

        // Domain-filtered diff returns only selected domains.
        var lightingOnly = ProjectHistoryDiffAndMerge.Diff(left, right, MergeSelection.ForDomains(ProjectHistoryDomain.Lighting));
        Assert.Single(lightingOnly.Changes);
        Assert.Equal(ProjectHistoryDomain.Lighting, lightingOnly.Changes[0].Domain);
    }

    [Fact]
    public void ThreeWayMerge_DisjointDomainsAndConvergentChanges_AutoMergesCleanlyWithoutConflicts()
    {
        var baseCp = BuildManifest(
            sequence: 1,
            "base",
            [
                MakeEntry(ProjectHistoryDomain.Character, "char/miku", "miku-v1"),
                MakeEntry(ProjectHistoryDomain.Motion, "motion/miku", "motion-v1"),
                MakeEntry(ProjectHistoryDomain.Lighting, "stage/light", "light-v1"),
                MakeEntry(ProjectHistoryDomain.Material, "mat/skin", "skin-v1"),
                MakeEntry(ProjectHistoryDomain.Extension, "plugin/ext.a/data", "ext-a-v1"),
            ]);

        // Target changes Lighting, Material, and converges on Extension ext.a -> v2.
        var targetCp = BuildManifest(
            sequence: 2,
            "target",
            [
                MakeEntry(ProjectHistoryDomain.Character, "char/miku", "miku-v1"),
                MakeEntry(ProjectHistoryDomain.Motion, "motion/miku", "motion-v1"),
                MakeEntry(ProjectHistoryDomain.Lighting, "stage/light", "light-target-v2"),
                MakeEntry(ProjectHistoryDomain.Material, "mat/skin", "skin-target-v2"),
                MakeEntry(ProjectHistoryDomain.Extension, "plugin/ext.a/data", "ext-a-converged-v2"),
            ]);

        // Source changes Character, Motion, adds unknown plugin Extension ext.b, and converges identically on ext.a -> v2.
        var sourceCp = BuildManifest(
            sequence: 3,
            "source",
            [
                MakeEntry(ProjectHistoryDomain.Character, "char/miku", "miku-source-v2"),
                MakeEntry(ProjectHistoryDomain.Motion, "motion/miku", "motion-source-v2"),
                MakeEntry(ProjectHistoryDomain.Lighting, "stage/light", "light-v1"),
                MakeEntry(ProjectHistoryDomain.Material, "mat/skin", "skin-v1"),
                MakeEntry(ProjectHistoryDomain.Extension, "plugin/ext.a/data", "ext-a-converged-v2"),
                MakeEntry(ProjectHistoryDomain.Extension, "plugin/missing.vendor/blob", "opaque-vendor-payload"),
            ]);

        var plan = ProjectHistoryDiffAndMerge.PlanSelectiveMerge(baseCp, targetCp, sourceCp);

        Assert.False(plan.HasConflicts);
        Assert.True(plan.CanCommit);
        Assert.Empty(plan.UnresolvedConflicts);
        Assert.Equal(3, plan.AppliedSourceChanges.Count);

        var mergedMap = plan.MergedEntries.ToDictionary(static e => e.EntryKey);
        Assert.Equal(HashOf("miku-source-v2"), mergedMap[new(ProjectHistoryDomain.Character, "char/miku")].BlobSha256);
        Assert.Equal(HashOf("motion-source-v2"), mergedMap[new(ProjectHistoryDomain.Motion, "motion/miku")].BlobSha256);
        Assert.Equal(HashOf("light-target-v2"), mergedMap[new(ProjectHistoryDomain.Lighting, "stage/light")].BlobSha256);
        Assert.Equal(HashOf("skin-target-v2"), mergedMap[new(ProjectHistoryDomain.Material, "mat/skin")].BlobSha256);
        Assert.Equal(HashOf("ext-a-converged-v2"), mergedMap[new(ProjectHistoryDomain.Extension, "plugin/ext.a/data")].BlobSha256);
        Assert.Equal(HashOf("opaque-vendor-payload"), mergedMap[new(ProjectHistoryDomain.Extension, "plugin/missing.vendor/blob")].BlobSha256);
    }

    [Fact]
    public void SelectiveMerge_ByDomainAndByKeyWithExclusions_AvoidsConflictsOutsideSelectedScope()
    {
        var baseCp = BuildManifest(
            sequence: 1,
            "base",
            [
                MakeEntry(ProjectHistoryDomain.Character, "char/miku", "miku-base"),
                MakeEntry(ProjectHistoryDomain.Character, "char/rin", "rin-base"),
                MakeEntry(ProjectHistoryDomain.Lighting, "stage/main", "light-base"),
                MakeEntry(ProjectHistoryDomain.Motion, "motion/rin", "rin-motion-base"),
            ]);

        var targetCp = BuildManifest(
            sequence: 2,
            "target",
            [
                MakeEntry(ProjectHistoryDomain.Character, "char/miku", "miku-target-edit"),
                MakeEntry(ProjectHistoryDomain.Character, "char/rin", "rin-base"),
                MakeEntry(ProjectHistoryDomain.Lighting, "stage/main", "light-target-cool"),
                MakeEntry(ProjectHistoryDomain.Motion, "motion/rin", "rin-motion-base"),
            ]);

        var sourceCp = BuildManifest(
            sequence: 3,
            "source",
            [
                MakeEntry(ProjectHistoryDomain.Character, "char/miku", "miku-source-conflicting"),
                MakeEntry(ProjectHistoryDomain.Character, "char/rin", "rin-source-upgraded"),
                MakeEntry(ProjectHistoryDomain.Lighting, "stage/main", "light-source-warm"),
                MakeEntry(ProjectHistoryDomain.Motion, "motion/rin", "rin-motion-source"),
            ]);

        // Merging All reports conflicts on char/miku and stage/main.
        var fullPlan = ProjectHistoryDiffAndMerge.PlanSelectiveMerge(baseCp, targetCp, sourceCp);
        Assert.True(fullPlan.HasConflicts);
        Assert.Equal(2, fullPlan.UnresolvedConflicts.Count);

        // Selective merge of Character (excluding char/miku) + Motion produces zero conflicts.
        var selection = new MergeSelection(
            includedDomains: [ProjectHistoryDomain.Character, ProjectHistoryDomain.Motion],
            excludedKeys: [new HistoryEntryKey(ProjectHistoryDomain.Character, "char/miku")]);

        var selectivePlan = ProjectHistoryDiffAndMerge.PlanSelectiveMerge(baseCp, targetCp, sourceCp, selection);
        Assert.False(selectivePlan.HasConflicts);
        Assert.True(selectivePlan.CanCommit);
        Assert.Equal(2, selectivePlan.AppliedSourceChanges.Count);

        var merged = selectivePlan.MergedEntries.ToDictionary(static e => e.EntryKey);
        // Excluded char/miku and unselected Lighting keep target values untouched.
        Assert.Equal(HashOf("miku-target-edit"), merged[new(ProjectHistoryDomain.Character, "char/miku")].BlobSha256);
        Assert.Equal(HashOf("light-target-cool"), merged[new(ProjectHistoryDomain.Lighting, "stage/main")].BlobSha256);
        // Selected char/rin and motion/rin take source upgrades.
        Assert.Equal(HashOf("rin-source-upgraded"), merged[new(ProjectHistoryDomain.Character, "char/rin")].BlobSha256);
        Assert.Equal(HashOf("rin-motion-source"), merged[new(ProjectHistoryDomain.Motion, "motion/rin")].BlobSha256);

        // Key-only selective merge picks just one key cleanly.
        var singleKeyPlan = ProjectHistoryDiffAndMerge.PlanSelectiveMerge(
            baseCp,
            targetCp,
            sourceCp,
            MergeSelection.ForKeys(new HistoryEntryKey(ProjectHistoryDomain.Character, "char/rin")));
        Assert.False(singleKeyPlan.HasConflicts);
        var singleChange = Assert.Single(singleKeyPlan.AppliedSourceChanges);
        Assert.Equal("char/rin", singleChange.Key);
    }

    [Fact]
    public void Conflicts_AllFourKindsAnnotatedExplicitlyAndResolvedByCallerChoices()
    {
        var baseCp = BuildManifest(
            sequence: 1,
            "base",
            [
                MakeEntry(ProjectHistoryDomain.Lighting, "stage/sun", "sun-base"),
                MakeEntry(ProjectHistoryDomain.Motion, "motion/camera", "cam-base"),
                MakeEntry(ProjectHistoryDomain.Extension, "plugin/ext/config", "ext-base"),
            ]);

        var targetCp = BuildManifest(
            sequence: 2,
            "target",
            [
                // ModifyModify
                MakeEntry(ProjectHistoryDomain.Lighting, "stage/sun", "sun-target"),
                // ModifyDelete (target modified, source deleted)
                MakeEntry(ProjectHistoryDomain.Motion, "motion/camera", "cam-target"),
                // DeleteModify (target deleted plugin/ext/config, source modified it)
                // AddAdd (both added mat/shared differently)
                MakeEntry(ProjectHistoryDomain.Material, "mat/shared", "mat-target"),
            ]);

        var sourceCp = BuildManifest(
            sequence: 3,
            "source",
            [
                MakeEntry(ProjectHistoryDomain.Lighting, "stage/sun", "sun-source"),
                MakeEntry(ProjectHistoryDomain.Material, "mat/shared", "mat-source"),
                MakeEntry(ProjectHistoryDomain.Extension, "plugin/ext/config", "ext-source"),
            ]);

        var unresolved = ProjectHistoryDiffAndMerge.PlanSelectiveMerge(baseCp, targetCp, sourceCp);
        Assert.True(unresolved.HasConflicts);
        Assert.False(unresolved.CanCommit);
        Assert.Equal(4, unresolved.UnresolvedConflicts.Count);

        var byKey = unresolved.UnresolvedConflicts.ToDictionary(static c => c.EntryKey);
        Assert.Equal(MergeConflictKind.ModifyModify, byKey[new(ProjectHistoryDomain.Lighting, "stage/sun")].Kind);
        Assert.Equal(MergeConflictKind.AddAdd, byKey[new(ProjectHistoryDomain.Material, "mat/shared")].Kind);
        Assert.Equal(MergeConflictKind.ModifyDelete, byKey[new(ProjectHistoryDomain.Motion, "motion/camera")].Kind);
        Assert.Equal(MergeConflictKind.DeleteModify, byKey[new(ProjectHistoryDomain.Extension, "plugin/ext/config")].Kind);

        var customLighting = MakeEntry(ProjectHistoryDomain.Lighting, "stage/sun", "sun-manual-blend");

        var resolved = ProjectHistoryDiffAndMerge.PlanSelectiveMerge(
            baseCp,
            targetCp,
            sourceCp,
            MergeSelection.All,
            [
                MergeResolution.UseCustom(customLighting),
                MergeResolution.KeepTarget(ProjectHistoryDomain.Material, "mat/shared"),
                MergeResolution.KeepBase(ProjectHistoryDomain.Motion, "motion/camera"),
                MergeResolution.TakeSource(ProjectHistoryDomain.Extension, "plugin/ext/config"),
            ]);

        Assert.False(resolved.HasConflicts);
        Assert.True(resolved.CanCommit);
        Assert.Empty(resolved.UnresolvedConflicts);
        Assert.Equal(4, resolved.ResolvedConflicts.Count);

        var merged = resolved.MergedEntries.ToDictionary(static e => e.EntryKey);
        Assert.Equal(HashOf("sun-manual-blend"), merged[new(ProjectHistoryDomain.Lighting, "stage/sun")].BlobSha256);
        Assert.Equal(HashOf("mat-target"), merged[new(ProjectHistoryDomain.Material, "mat/shared")].BlobSha256);
        Assert.Equal(HashOf("cam-base"), merged[new(ProjectHistoryDomain.Motion, "motion/camera")].BlobSha256);
        Assert.Equal(HashOf("ext-source"), merged[new(ProjectHistoryDomain.Extension, "plugin/ext/config")].BlobSha256);
    }

    [Fact]
    public void StoreCommitMerge_RejectsUnresolvedConflictsPreservingHeadAndCommitsAfterResolution()
    {
        string storeDir = Path.Combine(workRoot, "repo-conflict-commit");
        var store = ProjectHistoryStore.Open(storeDir);

        var cBase = store.CreateCheckpoint(
            "base",
            [
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", Encoding.UTF8.GetBytes("light-base")),
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Extension, "plugin/vendor.a/state", Encoding.UTF8.GetBytes("ext-base")),
            ],
            cancellationToken: Token);

        store.CreateBranch("alt", cancellationToken: Token);

        var cMain = store.CreateCheckpoint(
            "main-edit",
            [
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", Encoding.UTF8.GetBytes("light-main")),
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Extension, "plugin/vendor.a/state", Encoding.UTF8.GetBytes("ext-main")),
            ],
            branchName: "main",
            cancellationToken: Token);

        var cAlt = store.CreateCheckpoint(
            "alt-edit",
            [
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", Encoding.UTF8.GetBytes("light-alt")),
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Extension, "plugin/vendor.a/state", Encoding.UTF8.GetBytes("ext-alt")),
            ],
            branchName: "alt",
            cancellationToken: Token);

        var conflictPlan = store.PlanSelectiveMerge(cMain.Id, cAlt.Id);
        Assert.Equal(cBase.Id, conflictPlan.BaseCheckpointId);
        Assert.Equal(2, conflictPlan.UnresolvedConflicts.Count);

        var ex = Assert.Throws<HistoryMergeConflictException>(() =>
            store.CommitMerge(conflictPlan, "must fail", cancellationToken: Token));
        Assert.Equal(2, ex.Conflicts.Count);
        // Main head must remain unchanged after rejected merge.
        Assert.Equal(cMain.Id, store.GetBranch("main").Head);

        // Resolve Lighting -> TakeSource, Extension -> KeepTarget, then commit cleanly.
        var resolvedPlan = store.PlanSelectiveMerge(
            cMain.Id,
            cAlt.Id,
            MergeSelection.All,
            [
                MergeResolution.TakeSource(ProjectHistoryDomain.Lighting, "stage/light"),
                MergeResolution.KeepTarget(ProjectHistoryDomain.Extension, "plugin/vendor.a/state"),
            ]);

        var committed = store.CommitMerge(resolvedPlan, "resolved merge", cancellationToken: Token);
        Assert.Equal(new[] { cMain.Id, cAlt.Id }, committed.ParentIds);
        Assert.Equal("light-alt", Encoding.UTF8.GetString(store.ReadBlobBytes(
            committed.Entries.Single(e => e.Domain == ProjectHistoryDomain.Lighting).BlobSha256, Token)));
        Assert.Equal("ext-main", Encoding.UTF8.GetString(store.ReadBlobBytes(
            committed.Entries.Single(e => e.Domain == ProjectHistoryDomain.Extension).BlobSha256, Token)));
    }

    [Fact]
    public void RepeatedMergeDag_UpdatesLowestCommonAncestorSoPreviouslyMergedChangesDoNotReConflict()
    {
        string storeDir = Path.Combine(workRoot, "repo-repeated-merge-lca");
        var store = ProjectHistoryStore.Open(storeDir);

        var c0 = store.CreateCheckpoint(
            "c0",
            [
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", Encoding.UTF8.GetBytes("light-0")),
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Motion, "motion/a", Encoding.UTF8.GetBytes("motion-0")),
            ],
            cancellationToken: Token);

        store.CreateBranch("feature", cancellationToken: Token);

        // Feature edits lighting to light-1.
        var f1 = store.CreateCheckpoint(
            "f1",
            [
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", Encoding.UTF8.GetBytes("light-1")),
                HistoryEntryInput.FromEntry(c0.Entries.Single(e => e.Domain == ProjectHistoryDomain.Motion)),
            ],
            branchName: "feature",
            cancellationToken: Token);

        // Main merges f1 cleanly -> m1 has parents [c0, f1] and lighting = light-1.
        var plan1 = store.PlanSelectiveMerge(c0.Id, f1.Id);
        Assert.True(plan1.CanCommit);
        var m1 = store.CommitMerge(plan1, "merge f1 into main", cancellationToken: Token);

        // Main advances lighting to light-2 while feature advances motion to motion-2 (keeping light-1).
        var m2 = store.CreateCheckpoint(
            "m2",
            [
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Lighting, "stage/light", Encoding.UTF8.GetBytes("light-2")),
                HistoryEntryInput.FromEntry(m1.Entries.Single(e => e.Domain == ProjectHistoryDomain.Motion)),
            ],
            branchName: "main",
            cancellationToken: Token);

        var f2 = store.CreateCheckpoint(
            "f2",
            [
                HistoryEntryInput.FromEntry(f1.Entries.Single(e => e.Domain == ProjectHistoryDomain.Lighting)),
                HistoryEntryInput.FromBytes(ProjectHistoryDomain.Motion, "motion/a", Encoding.UTF8.GetBytes("motion-2")),
            ],
            branchName: "feature",
            cancellationToken: Token);

        // LCA of m2 and f2 must be f1 (NOT c0), so merging f2 into m2 sees no conflict on lighting!
        var lca = store.FindLowestCommonAncestor(m2.Id, f2.Id);
        Assert.Equal(f1.Id, lca);

        var plan2 = store.PlanSelectiveMerge(m2.Id, f2.Id);
        Assert.Equal(f1.Id, plan2.BaseCheckpointId);
        Assert.False(plan2.HasConflicts);
        Assert.Single(plan2.AppliedSourceChanges);
        Assert.Equal(ProjectHistoryDomain.Motion, plan2.AppliedSourceChanges[0].Domain);

        var m3 = store.CommitMerge(plan2, "merge f2 into main cleanly", cancellationToken: Token);
        Assert.Equal("light-2", Encoding.UTF8.GetString(store.ReadBlobBytes(
            m3.Entries.Single(e => e.Domain == ProjectHistoryDomain.Lighting).BlobSha256, Token)));
        Assert.Equal("motion-2", Encoding.UTF8.GetString(store.ReadBlobBytes(
            m3.Entries.Single(e => e.Domain == ProjectHistoryDomain.Motion).BlobSha256, Token)));
    }

    [Fact]
    public void UnrelatedRootMerge_HandlesDisjointConvergentAndAddAddEntriesWithoutCommonBase()
    {
        var target = BuildManifest(
            sequence: 1,
            "target-root",
            [
                MakeEntry(ProjectHistoryDomain.Character, "char/a", "a-only"),
                MakeEntry(ProjectHistoryDomain.Lighting, "stage/shared", "same-light"),
                MakeEntry(ProjectHistoryDomain.Material, "mat/overlap", "mat-target"),
            ]);

        var source = BuildManifest(
            sequence: 2,
            "source-root",
            [
                MakeEntry(ProjectHistoryDomain.Motion, "motion/b", "b-only"),
                MakeEntry(ProjectHistoryDomain.Lighting, "stage/shared", "same-light"),
                MakeEntry(ProjectHistoryDomain.Material, "mat/overlap", "mat-source"),
            ]);

        var plan = ProjectHistoryDiffAndMerge.PlanSelectiveMerge(baseManifest: null, target, source);
        Assert.Null(plan.BaseCheckpointId);
        var conflict = Assert.Single(plan.UnresolvedConflicts);
        Assert.Equal(MergeConflictKind.AddAdd, conflict.Kind);
        Assert.Equal(ProjectHistoryDomain.Material, conflict.Domain);
        Assert.Equal("mat/overlap", conflict.Key);

        // Motion/b was cleanly merged from source and Lighting converged without conflict.
        Assert.Contains(plan.MergedEntries, e => e.Key == "motion/b");
        Assert.Contains(plan.MergedEntries, e => e.Key == "char/a");
        Assert.Contains(plan.MergedEntries, e => e.Key == "stage/shared");
    }

    [Fact]
    public void ResolutionValidation_RejectsDuplicateOrMismatchedCustomResolutions()
    {
        var baseCp = BuildManifest(1, "base", [MakeEntry(ProjectHistoryDomain.Lighting, "stage/sun", "v0")]);
        var targetCp = BuildManifest(2, "target", [MakeEntry(ProjectHistoryDomain.Lighting, "stage/sun", "v1")]);
        var sourceCp = BuildManifest(3, "source", [MakeEntry(ProjectHistoryDomain.Lighting, "stage/sun", "v2")]);

        Assert.Throws<ArgumentException>(() => ProjectHistoryDiffAndMerge.PlanSelectiveMerge(
            baseCp,
            targetCp,
            sourceCp,
            MergeSelection.All,
            [
                MergeResolution.KeepTarget(ProjectHistoryDomain.Lighting, "stage/sun"),
                MergeResolution.TakeSource(ProjectHistoryDomain.Lighting, "stage/sun"),
            ]));

        var wrongEntry = MakeEntry(ProjectHistoryDomain.Material, "stage/sun", "v3");
        Assert.Throws<ArgumentException>(() => new MergeResolution(
            ProjectHistoryDomain.Lighting,
            "stage/sun",
            MergeResolutionChoice.CustomEntry,
            wrongEntry));

        Assert.Throws<ArgumentException>(() => new MergeResolution(
            ProjectHistoryDomain.Lighting,
            "stage/sun",
            MergeResolutionChoice.CustomEntry,
            customEntry: null));
    }

    private static CheckpointManifest BuildManifest(long sequence, string message, IReadOnlyList<HistoryAssetEntry> entries)
    {
        string seed = $"{sequence}:{message}:{string.Join("|", entries.Select(static e => $"{e.Domain}:{e.Key}:{e.BlobSha256}"))}";
        var id = CheckpointId.Parse(HashOf(seed));
        return new CheckpointManifest(
            CheckpointManifest.CurrentSchemaVersion,
            id,
            Array.Empty<CheckpointId>(),
            "main",
            new DateTimeOffset(2026, 12, 17, 0, 0, (int)sequence, TimeSpan.Zero),
            message,
            sequence,
            entries);
    }

    private static HistoryAssetEntry MakeEntry(
        ProjectHistoryDomain domain,
        string key,
        string content,
        string? contentType = null,
        params (string Key, string Value)[] attributes)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        var map = attributes.Length == 0
            ? null
            : attributes.ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal);
        return new HistoryAssetEntry(
            domain,
            key,
            Convert.ToHexStringLower(SHA256.HashData(bytes)),
            bytes.LongLength,
            contentType,
            map);
    }

    private static string HashOf(string content)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
}
