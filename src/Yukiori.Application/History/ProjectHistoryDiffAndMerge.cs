// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Application.History;

/// <summary>
/// Pure GUI- and GPU-independent diff and selective 3-way merge engine operating across
/// Character, Motion, Lighting, Material, and Extension domains.
/// Belongs to the MDA project history and asset safety subdomain (non-SDK contract; not part of the
/// single-character 1.0.0 SDK stability guarantee, scheduled for gradual extraction from Yukiori.Application under 3E).
/// </summary>
public static class ProjectHistoryDiffAndMerge
{
    /// <summary>
    /// Computes a deterministic domain-scoped diff between <paramref name="left"/> and <paramref name="right"/>.
    /// </summary>
    public static HistoryDiffReport Diff(
        CheckpointManifest left,
        CheckpointManifest right,
        MergeSelection? filter = null)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        var effectiveFilter = filter ?? MergeSelection.All;

        var keys = CollectSortedKeys(null, left, right);
        var changes = new List<HistoryDiffEntry>();

        foreach (var entryKey in keys)
        {
            if (!effectiveFilter.Matches(entryKey))
            {
                continue;
            }

            left.TryGetEntry(entryKey.Domain, entryKey.Key, out var leftEntry);
            right.TryGetEntry(entryKey.Domain, entryKey.Key, out var rightEntry);

            if (EntriesEqual(leftEntry, rightEntry))
            {
                continue;
            }

            changes.Add(BuildDiffEntry(entryKey, leftEntry, rightEntry));
        }

        return new HistoryDiffReport(left.Id, right.Id, changes);
    }

    /// <summary>
    /// Plans a selective 3-way merge of <paramref name="sourceManifest"/> onto <paramref name="targetManifest"/>
    /// relative to an optional common ancestor <paramref name="baseManifest"/>.
    /// </summary>
    public static HistoryMergePlan PlanSelectiveMerge(
        CheckpointManifest? baseManifest,
        CheckpointManifest targetManifest,
        CheckpointManifest sourceManifest,
        MergeSelection? selection = null,
        IEnumerable<MergeResolution>? resolutions = null)
    {
        ArgumentNullException.ThrowIfNull(targetManifest);
        ArgumentNullException.ThrowIfNull(sourceManifest);

        var effectiveSelection = selection ?? MergeSelection.All;
        var resolutionMap = BuildResolutionMap(resolutions);
        var keys = CollectSortedKeys(baseManifest, targetManifest, sourceManifest);

        var mergedEntries = new List<HistoryAssetEntry>(keys.Count);
        var appliedSourceChanges = new List<HistoryDiffEntry>();
        var unresolvedConflicts = new List<MergeConflict>();
        var resolvedConflicts = new List<MergeConflict>();

        foreach (var entryKey in keys)
        {
            HistoryAssetEntry? baseEntry = null;
            baseManifest?.TryGetEntry(entryKey.Domain, entryKey.Key, out baseEntry);
            targetManifest.TryGetEntry(entryKey.Domain, entryKey.Key, out var targetEntry);
            sourceManifest.TryGetEntry(entryKey.Domain, entryKey.Key, out var sourceEntry);

            if (!effectiveSelection.Matches(entryKey))
            {
                if (targetEntry is not null)
                {
                    mergedEntries.Add(targetEntry);
                }

                continue;
            }

            // Both sides converged or remained identical.
            if (EntriesEqual(targetEntry, sourceEntry))
            {
                if (targetEntry is not null)
                {
                    mergedEntries.Add(targetEntry);
                }

                continue;
            }

            // Source did not diverge from base; preserve target's state.
            if (EntriesEqual(baseEntry, sourceEntry))
            {
                if (targetEntry is not null)
                {
                    mergedEntries.Add(targetEntry);
                }

                continue;
            }

            // Target did not diverge from base; cleanly apply source change.
            if (EntriesEqual(baseEntry, targetEntry))
            {
                if (sourceEntry is not null)
                {
                    mergedEntries.Add(sourceEntry);
                }

                appliedSourceChanges.Add(BuildDiffEntry(entryKey, targetEntry, sourceEntry));
                continue;
            }

            // Both target and source diverged from base and disagree.
            var conflict = CreateConflict(entryKey, baseEntry, targetEntry, sourceEntry);
            if (!resolutionMap.TryGetValue(entryKey, out var resolution))
            {
                unresolvedConflicts.Add(conflict);
                if (targetEntry is not null)
                {
                    mergedEntries.Add(targetEntry);
                }

                continue;
            }

            resolvedConflicts.Add(conflict);
            var chosen = resolution.Choice switch
            {
                MergeResolutionChoice.KeepTarget => targetEntry,
                MergeResolutionChoice.TakeSource => sourceEntry,
                MergeResolutionChoice.KeepBase => baseEntry,
                MergeResolutionChoice.CustomEntry => resolution.CustomEntry,
                _ => throw new ArgumentOutOfRangeException(nameof(resolutions), $"Unsupported resolution choice: {resolution.Choice}."),
            };

            if (chosen is not null)
            {
                mergedEntries.Add(chosen);
            }

            if (!EntriesEqual(targetEntry, chosen))
            {
                appliedSourceChanges.Add(BuildDiffEntry(entryKey, targetEntry, chosen));
            }
        }

        return new HistoryMergePlan(
            baseManifest?.Id,
            targetManifest.Id,
            sourceManifest.Id,
            effectiveSelection,
            mergedEntries,
            appliedSourceChanges,
            unresolvedConflicts,
            resolvedConflicts);
    }

    private static SortedSet<HistoryEntryKey> CollectSortedKeys(
        CheckpointManifest? first,
        CheckpointManifest second,
        CheckpointManifest third)
    {
        var keys = new SortedSet<HistoryEntryKey>();
        if (first is not null)
        {
            foreach (var entry in first.Entries)
            {
                keys.Add(entry.EntryKey);
            }
        }

        foreach (var entry in second.Entries)
        {
            keys.Add(entry.EntryKey);
        }

        foreach (var entry in third.Entries)
        {
            keys.Add(entry.EntryKey);
        }

        return keys;
    }

    private static Dictionary<HistoryEntryKey, MergeResolution> BuildResolutionMap(
        IEnumerable<MergeResolution>? resolutions)
    {
        var map = new Dictionary<HistoryEntryKey, MergeResolution>();
        if (resolutions is null)
        {
            return map;
        }

        foreach (var resolution in resolutions)
        {
            ArgumentNullException.ThrowIfNull(resolution);
            if (!map.TryAdd(resolution.EntryKey, resolution))
            {
                throw new ArgumentException($"Duplicate merge resolution supplied for '{resolution.EntryKey}'.", nameof(resolutions));
            }
        }

        return map;
    }

    private static HistoryDiffEntry BuildDiffEntry(
        HistoryEntryKey entryKey,
        HistoryAssetEntry? left,
        HistoryAssetEntry? right)
    {
        if (left is null && right is not null)
        {
            return new HistoryDiffEntry(
                entryKey.Domain,
                entryKey.Key,
                HistoryChangeKind.Added,
                null,
                right,
                ContentChanged: true,
                MetadataChanged: true);
        }

        if (left is not null && right is null)
        {
            return new HistoryDiffEntry(
                entryKey.Domain,
                entryKey.Key,
                HistoryChangeKind.Removed,
                left,
                null,
                ContentChanged: true,
                MetadataChanged: true);
        }

        bool contentChanged = !StringComparer.Ordinal.Equals(left!.BlobSha256, right!.BlobSha256)
            || left.ByteLength != right.ByteLength;
        bool metadataChanged = !StringComparer.Ordinal.Equals(left.ContentType, right.ContentType)
            || !HistoryValidation.StringMapsEqual(left.Attributes, right.Attributes);

        return new HistoryDiffEntry(
            entryKey.Domain,
            entryKey.Key,
            HistoryChangeKind.Modified,
            left,
            right,
            contentChanged,
            metadataChanged);
    }

    private static MergeConflict CreateConflict(
        HistoryEntryKey entryKey,
        HistoryAssetEntry? baseEntry,
        HistoryAssetEntry? targetEntry,
        HistoryAssetEntry? sourceEntry)
    {
        MergeConflictKind kind;
        string description;

        if (baseEntry is null && targetEntry is not null && sourceEntry is not null)
        {
            kind = MergeConflictKind.AddAdd;
            description = $"Both target and source added '{entryKey}' with differing content or metadata.";
        }
        else if (baseEntry is not null && targetEntry is not null && sourceEntry is null)
        {
            kind = MergeConflictKind.ModifyDelete;
            description = $"Target modified '{entryKey}' while source removed it.";
        }
        else if (baseEntry is not null && targetEntry is null && sourceEntry is not null)
        {
            kind = MergeConflictKind.DeleteModify;
            description = $"Target removed '{entryKey}' while source modified it.";
        }
        else
        {
            kind = MergeConflictKind.ModifyModify;
            description = $"Both target and source modified '{entryKey}' differently from common ancestor.";
        }

        return new MergeConflict(entryKey.Domain, entryKey.Key, kind, baseEntry, targetEntry, sourceEntry, description);
    }

    private static bool EntriesEqual(HistoryAssetEntry? left, HistoryAssetEntry? right)
    {
        if (left is null && right is null)
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        return left.ContentEquals(right);
    }
}
