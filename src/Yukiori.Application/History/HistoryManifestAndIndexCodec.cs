// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yukiori.Application.History;

/// <summary>
/// Single-owner serialization, self-hash verification, checkpoint scanning, and atomic primary/backup index
/// persistence collaborator for <see cref="ProjectHistoryStore"/>.
/// </summary>
internal sealed class HistoryManifestAndIndexCodec
{
    private const int CurrentIndexSchemaVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        WriteIndented = false,
    };

    private readonly HistoryStoreFileSystem fs;
    private readonly HistoryCasObjectStore cas;
    private readonly ProjectHistoryStoreOptions options;

    public HistoryManifestAndIndexCodec(
        HistoryStoreFileSystem fs,
        HistoryCasObjectStore cas,
        ProjectHistoryStoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(fs);
        ArgumentNullException.ThrowIfNull(cas);
        ArgumentNullException.ThrowIfNull(options);

        this.fs = fs;
        this.cas = cas;
        this.options = options;
    }

    public static CheckpointId ComputeCheckpointId(
        int schemaVersion,
        long sequence,
        string branchName,
        DateTimeOffset createdUtc,
        IReadOnlyList<CheckpointId> parentIds,
        string message,
        string? author,
        IReadOnlyList<HistoryAssetEntry> entries,
        IReadOnlyDictionary<string, string> metadata)
    {
        var canonical = new CanonicalCheckpointPayload(
            schemaVersion,
            sequence,
            branchName,
            createdUtc.ToUniversalTime().Ticks,
            parentIds.Select(static p => p.Value).ToArray(),
            message,
            author,
            entries.Select(ToEntryDocument).ToArray(),
            ToSortedMap(metadata));

        byte[] payloadBytes = JsonSerializer.SerializeToUtf8Bytes(canonical, JsonOptions);
        return CheckpointId.Parse(HistoryCasObjectStore.ComputeCanonicalBytesSha256(payloadBytes));
    }

    public string StageCheckpointManifest(CheckpointManifest manifest, CancellationToken cancellationToken)
    {
        var doc = ToCheckpointDocument(manifest);
        byte[] manifestBytes = JsonSerializer.SerializeToUtf8Bytes(doc, JsonOptions);
        if (manifestBytes.Length > options.MaxManifestBytes)
        {
            throw new InvalidDataException("Serialized checkpoint manifest exceeds configured MaxManifestBytes.");
        }

        string manifestPath = fs.GetCheckpointPath(manifest.Id);
        // The index publishes a checkpoint. A verified manifest alone is only salvageable data
        // until that point. Write the marker first so an interrupted write cannot advance a head.
        string pending = manifestPath + ".pending";
        fs.EnsureSafeStorePath(manifestPath);
        fs.EnsureSafeStorePath(pending);
        if (File.Exists(manifestPath))
        {
            // Retrying the exact same checkpoint (including sequence and clock) after an index failure.
            if (File.Exists(pending) && fs.ReadBoundedBytes(manifestPath, options.MaxManifestBytes).AsSpan().SequenceEqual(manifestBytes))
                return pending;
            throw new IOException("Checkpoint manifest already exists.");
        }

        fs.WriteFileAtomically(pending, [], overwrite: true, cancellationToken);
        fs.WriteFileAtomically(manifestPath, manifestBytes, overwrite: false, cancellationToken);
        return pending;
    }

    public bool TryLoadAndVerifyCheckpoint(
        CheckpointId id,
        HashSet<string>? verifiedBlobs,
        out CheckpointManifest? manifest)
    {
        if (!TryReadManifestWithoutBlobCheck(id, out manifest) || manifest is null)
        {
            manifest = null;
            return false;
        }

        foreach (var entry in manifest.Entries)
        {
            if (!cas.VerifyBlobIntegrity(entry.BlobSha256, entry.ByteLength, verifiedBlobs, CancellationToken.None))
            {
                manifest = null;
                return false;
            }
        }

        return true;
    }

    public bool TryReadManifestWithoutBlobCheck(CheckpointId id, out CheckpointManifest? manifest)
    {
        manifest = null;
        if (id.IsEmpty)
        {
            return false;
        }

        string path = fs.GetCheckpointPath(id);
        try
        {
            fs.EnsureSafeStorePath(path);
            if (!File.Exists(path))
            {
                return false;
            }

            byte[] bytes = fs.ReadBoundedBytes(path, options.MaxManifestBytes);
            var doc = JsonSerializer.Deserialize<CheckpointDocument>(bytes, JsonOptions);
            if (doc is null
                || doc.SchemaVersion != CheckpointManifest.CurrentSchemaVersion
                || doc.Id is null
                || doc.BranchName is null
                || doc.Message is null
                || doc.ParentIds is null
                || doc.Entries is null
                || doc.Metadata is null
                || HasNullDictionaryValue(doc.Metadata)
                || !IsValidUtcTicks(doc.CreatedUtcTicks))
            {
                return false;
            }

            if (!CheckpointId.TryParse(doc.Id, out var declaredId) || declaredId != id)
            {
                return false;
            }

            var parents = new CheckpointId[doc.ParentIds.Length];
            for (int i = 0; i < doc.ParentIds.Length; i++)
            {
                string? rawParentId = doc.ParentIds[i];
                if (rawParentId is null || !CheckpointId.TryParse(rawParentId, out parents[i]))
                {
                    return false;
                }
            }

            var entries = new HistoryAssetEntry[doc.Entries.Length];
            for (int i = 0; i < doc.Entries.Length; i++)
            {
                var item = doc.Entries[i];
                if (item is null
                    || item.Key is null
                    || item.BlobSha256 is null
                    || item.Attributes is null
                    || HasNullDictionaryValue(item.Attributes))
                {
                    return false;
                }

                entries[i] = new HistoryAssetEntry(
                    item.Domain,
                    item.Key,
                    item.BlobSha256,
                    item.ByteLength,
                    item.ContentType,
                    item.Attributes);
            }

            var createdUtc = new DateTimeOffset(doc.CreatedUtcTicks, TimeSpan.Zero);
            var candidate = new CheckpointManifest(
                doc.SchemaVersion,
                declaredId,
                parents,
                doc.BranchName,
                createdUtc,
                doc.Message,
                doc.Sequence,
                entries,
                doc.Author,
                doc.Metadata);

            var recomputed = ComputeCheckpointId(
                candidate.SchemaVersion,
                candidate.Sequence,
                candidate.BranchName,
                candidate.CreatedUtc,
                candidate.ParentIds,
                candidate.Message,
                candidate.Author,
                candidate.Entries,
                candidate.Metadata);

            if (recomputed != candidate.Id)
            {
                return false;
            }

            manifest = candidate;
            return true;
        }
        catch (Exception ex) when (HistoryStoreFileSystem.IsRecoverableCorruptionException(ex))
        {
            manifest = null;
            return false;
        }
    }

    public Dictionary<CheckpointId, CheckpointManifest> ScanAllValidCheckpoints(
        HashSet<string> verifiedBlobs,
        List<string>? warnings)
    {
        var found = new Dictionary<CheckpointId, CheckpointManifest>();
        string checkpointsDir = fs.CheckpointsDirectory;
        fs.EnsureSafeStorePath(checkpointsDir);
        if (!Directory.Exists(checkpointsDir))
        {
            return found;
        }

        foreach (string filePath in Directory.EnumerateFiles(checkpointsDir, "*.json"))
        {
            string fileName = Path.GetFileNameWithoutExtension(filePath);
            if (!CheckpointId.TryParse(fileName, out var id))
            {
                continue;
            }

            // A valid index can explicitly reference a checkpoint even if marker cleanup failed.
            // An index-free scan has no such proof. Keep its bytes accessible by ID for recovery.
            string pending = filePath + ".pending";
            fs.EnsureSafeStorePath(pending);
            if (File.Exists(pending))
            {
                warnings?.Add($"Skipped unpublished checkpoint '{id}' during automatic recovery.");
                continue;
            }

            if (TryLoadAndVerifyCheckpoint(id, verifiedBlobs, out var manifest))
            {
                found[id] = manifest!;
            }
            else
            {
                warnings?.Add($"Skipped corrupted or incomplete checkpoint '{id.ShortId}'.");
            }
        }

        return found;
    }

    public IndexFileStamp ReadPrimaryIndexStamp(out byte[]? primaryBytes)
    {
        primaryBytes = null;
        string primaryIndexPath = fs.PrimaryIndexPath;
        fs.EnsureSafeStorePath(primaryIndexPath);
        if (!File.Exists(primaryIndexPath))
        {
            return IndexFileStamp.Missing;
        }

        try
        {
            primaryBytes = fs.ReadBoundedBytes(primaryIndexPath, options.MaxIndexBytes);
            return ComputeIndexStamp(primaryBytes);
        }
        catch (Exception ex) when (HistoryStoreFileSystem.IsRecoverableCorruptionException(ex))
        {
            primaryBytes = null;
            return IndexFileStamp.Unreadable;
        }
    }

    public bool TryLoadIndexDocument(string path, out StoreIndexDocument? document, out string? error)
    {
        document = null;
        error = null;
        try
        {
            fs.EnsureSafeStorePath(path);
            byte[] bytes = fs.ReadBoundedBytes(path, options.MaxIndexBytes);
            return TryParseIndexDocument(bytes, out document, out error);
        }
        catch (Exception ex) when (HistoryStoreFileSystem.IsRecoverableCorruptionException(ex))
        {
            error = ex.Message;
            return false;
        }
    }

    public static bool TryParseIndexDocument(byte[] bytes, out StoreIndexDocument? document, out string? error)
    {
        document = null;
        error = null;
        try
        {
            var parsed = JsonSerializer.Deserialize<StoreIndexDocument>(bytes, JsonOptions);
            if (parsed is null
                || parsed.ActiveBranch is null
                || parsed.Branches is null
                || parsed.CheckpointParents is null)
            {
                error = "Index JSON is missing required fields.";
                return false;
            }

            if (parsed.SchemaVersion != CurrentIndexSchemaVersion)
            {
                error = $"Unsupported index schema version {parsed.SchemaVersion}.";
                return false;
            }

            HistoryValidation.ValidateBranchName(parsed.ActiveBranch);
            if (parsed.NextSequence <= 0)
            {
                error = "Index nextSequence must be positive.";
                return false;
            }

            var seenBranches = new HashSet<string>(StringComparer.Ordinal);
            foreach (var b in parsed.Branches)
            {
                if (b is null)
                {
                    error = "Index contains a null branch entry.";
                    return false;
                }

                HistoryValidation.ValidateBranchName(b.Name);
                if (!seenBranches.Add(b.Name))
                {
                    error = $"Duplicate branch '{b.Name}' in index.";
                    return false;
                }

                if (!CheckpointId.TryParse(b.Head, out _))
                {
                    error = $"Invalid head checkpoint ID on branch '{b.Name}'.";
                    return false;
                }

                if (!IsValidUtcTicks(b.CreatedUtcTicks) || !IsValidUtcTicks(b.UpdatedUtcTicks))
                {
                    error = $"Branch '{b.Name}' has out-of-range UTC ticks.";
                    return false;
                }

                HistoryValidation.ValidateOptionalText(b.Description, 1024, nameof(b.Description));
            }

            foreach (var (childHex, parentHexes) in parsed.CheckpointParents)
            {
                if (!CheckpointId.TryParse(childHex, out _))
                {
                    error = "Index checkpointParents contains an invalid child checkpoint ID.";
                    return false;
                }

                if (parentHexes is null)
                {
                    error = $"Index checkpointParents entry for '{childHex}' has a null parent list.";
                    return false;
                }

                for (int i = 0; i < parentHexes.Length; i++)
                {
                    string? parentHex = parentHexes[i];
                    if (parentHex is null || !CheckpointId.TryParse(parentHex, out _))
                    {
                        error = $"Index checkpointParents entry for '{childHex}' contains an invalid or null parent checkpoint ID.";
                        return false;
                    }
                }
            }

            document = parsed;
            return true;
        }
        catch (Exception ex) when (HistoryStoreFileSystem.IsRecoverableCorruptionException(ex))
        {
            error = ex.Message;
            return false;
        }
    }

    public void PersistIndex(
        string newActiveBranch,
        long newNextSequence,
        IReadOnlyDictionary<string, HistoryBranch> newBranches,
        IReadOnlyDictionary<CheckpointId, CheckpointId[]> newParents,
        ref IndexFileStamp lastSyncedIndexStamp,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var sortedBranches = newBranches.Values
            .OrderBy(static b => b.Name, StringComparer.Ordinal)
            .Select(static b => new BranchDocument(
                b.Name,
                b.Head.Value,
                b.CreatedUtc.ToUniversalTime().Ticks,
                b.UpdatedUtc.ToUniversalTime().Ticks,
                b.Description))
            .ToArray();

        var sortedParents = new SortedDictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (childId, parents) in newParents)
        {
            sortedParents[childId.Value] = parents.Select(static p => p.Value).ToArray();
        }

        var doc = new StoreIndexDocument(
            CurrentIndexSchemaVersion,
            newActiveBranch,
            newNextSequence,
            sortedBranches,
            sortedParents);

        byte[] indexBytes = JsonSerializer.SerializeToUtf8Bytes(doc, JsonOptions);
        if (indexBytes.Length > options.MaxIndexBytes)
        {
            throw new InvalidDataException("Serialized history index exceeds configured MaxIndexBytes.");
        }

        string primaryPath = fs.PrimaryIndexPath;
        string backupPath = fs.BackupIndexPath;

        var currentDiskStamp = ReadPrimaryIndexStamp(out byte[]? existingPrimary);
        if (currentDiskStamp != lastSyncedIndexStamp)
        {
            throw new IOException(
                "History store index changed on disk while preparing commit; refusing to overwrite concurrent update.");
        }

        // Preserve the last known valid primary index atomically as backup before replacing it.
        if (existingPrimary is not null && TryParseIndexDocument(existingPrimary, out _, out _))
        {
            fs.WriteFileAtomically(backupPath, existingPrimary, overwrite: true, cancellationToken);
        }

        fs.WriteFileAtomically(primaryPath, indexBytes, overwrite: true, cancellationToken);
        lastSyncedIndexStamp = ComputeIndexStamp(indexBytes);
    }

    private static IndexFileStamp ComputeIndexStamp(byte[] bytes)
        => new(true, true, bytes.Length, HistoryCasObjectStore.ComputeCanonicalBytesSha256(bytes));

    private static bool IsValidUtcTicks(long ticks)
        => ticks >= DateTimeOffset.MinValue.Ticks && ticks <= DateTimeOffset.MaxValue.Ticks;

    private static CheckpointDocument ToCheckpointDocument(CheckpointManifest manifest)
        => new(
            manifest.SchemaVersion,
            manifest.Id.Value,
            manifest.Sequence,
            manifest.BranchName,
            manifest.CreatedUtc.ToUniversalTime().Ticks,
            manifest.ParentIds.Select(static p => p.Value).ToArray(),
            manifest.Message,
            manifest.Author,
            manifest.Entries.Select(ToEntryDocument).ToArray(),
            ToSortedMap(manifest.Metadata));

    private static EntryDocument ToEntryDocument(HistoryAssetEntry entry)
        => new(
            entry.Domain,
            entry.Key,
            entry.BlobSha256,
            entry.ByteLength,
            entry.ContentType,
            ToSortedMap(entry.Attributes));

    private static bool HasNullDictionaryValue(IReadOnlyDictionary<string, string> map)
    {
        foreach (var (_, value) in map)
        {
            if (value is null)
            {
                return true;
            }
        }

        return false;
    }

    private static SortedDictionary<string, string> ToSortedMap(IReadOnlyDictionary<string, string> source)
    {
        var sorted = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in source)
        {
            sorted[key] = value;
        }

        return sorted;
    }

    internal sealed record StoreIndexDocument(
        int SchemaVersion,
        string ActiveBranch,
        long NextSequence,
        BranchDocument[] Branches,
        IReadOnlyDictionary<string, string[]> CheckpointParents);

    internal sealed record BranchDocument(
        string Name,
        string Head,
        long CreatedUtcTicks,
        long UpdatedUtcTicks,
        string? Description);

    internal readonly record struct IndexFileStamp(
        bool Exists,
        bool IsReadable,
        long ByteLength,
        string? ContentSha256)
    {
        public static readonly IndexFileStamp Missing = new(false, true, 0, null);
        public static readonly IndexFileStamp Unreadable = new(true, false, -1, null);
    }

    private sealed record CheckpointDocument(
        int SchemaVersion,
        string Id,
        long Sequence,
        string BranchName,
        long CreatedUtcTicks,
        string[] ParentIds,
        string Message,
        string? Author,
        EntryDocument[] Entries,
        IReadOnlyDictionary<string, string> Metadata);

    private sealed record CanonicalCheckpointPayload(
        int SchemaVersion,
        long Sequence,
        string BranchName,
        long CreatedUtcTicks,
        string[] ParentIds,
        string Message,
        string? Author,
        EntryDocument[] Entries,
        SortedDictionary<string, string> Metadata);

    private sealed record EntryDocument(
        ProjectHistoryDomain Domain,
        string Key,
        string BlobSha256,
        long ByteLength,
        string? ContentType,
        IReadOnlyDictionary<string, string> Attributes);
}
