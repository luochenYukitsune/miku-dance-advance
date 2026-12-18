// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

// Expose the additive AsyncLocal reparse-point test seam to Yukiori.Application.Tests without altering project files.
[assembly: InternalsVisibleTo("Yukiori.Application.Tests")]

namespace Yukiori.Application.History;

/// <summary>
/// Git-independent local content-addressed project history graph store.
/// Stores immutable deduplicated payloads under <c>objects/sha256/</c>, immutable self-hashed
/// checkpoint manifests under <c>checkpoints/</c>, and atomically committed branch indices with
/// reparse-point defense and automatic fallback to the last valid checkpoint on partial write or corruption.
/// </summary>
public sealed class ProjectHistoryStore
{
    private const int CurrentIndexSchemaVersion = 1;
    private const int StreamBufferSize = 64 * 1024;
    private const string ObjectsDirName = "objects";
    private const string Sha256DirName = "sha256";
    private const string StagingDirName = ".staging";
    private const string CheckpointsDirName = "checkpoints";
    private const string PrimaryIndexFileName = "index.json";
    private const string BackupIndexFileName = "index.prev.json";
    private const string StoreLockFileName = "store.lock";
    private const string ReparsePointMarkerKey = "Yukiori.History.ReparsePoint";

    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private static readonly AsyncLocal<Func<string, bool>?> AdditionalReparsePointDetector = new();

    internal static StringComparer PathComparer { get; } = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    /// <summary>
    /// Additive-only test seam that marks additional existing paths as reparse points within the current
    /// async flow without ever suppressing real OS <see cref="FileAttributes.ReparsePoint"/> detection.
    /// </summary>
    internal static IDisposable PushAdditionalReparsePointDetectorForTests(Func<string, bool> detector)
    {
        ArgumentNullException.ThrowIfNull(detector);
        Func<string, bool>? previous = AdditionalReparsePointDetector.Value;
        AdditionalReparsePointDetector.Value = previous is null
            ? detector
            : path => previous(path) || detector(path);
        return new ReparsePointDetectorScope(previous);
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        WriteIndented = false,
    };

    private readonly object gate = new();
    private readonly ProjectHistoryStoreOptions options;
    private readonly Dictionary<string, HistoryBranch> branches = new(StringComparer.Ordinal);
    private readonly Dictionary<CheckpointId, CheckpointManifest> checkpoints = [];
    private readonly Dictionary<CheckpointId, CheckpointId[]> checkpointParents = [];
    private string activeBranchName;
    private long nextSequence = 1;
    private IndexFileStamp lastSyncedIndexStamp = IndexFileStamp.Missing;

    private ProjectHistoryStore(string rootDirectory, ProjectHistoryStoreOptions options)
    {
        RootDirectory = rootDirectory;
        this.options = options;
        activeBranchName = options.DefaultBranchName;
        LastRecoveryReport = new HistoryRecoveryReport(false, activeBranchName, null, Array.Empty<string>());
    }

    public string RootDirectory { get; }

    public string ActiveBranchName
    {
        get
        {
            lock (gate)
            {
                return activeBranchName;
            }
        }
    }

    public HistoryRecoveryReport LastRecoveryReport { get; private set; }

    public static ProjectHistoryStore Open(string rootDirectory, ProjectHistoryStoreOptions? options = null)
        => Open(rootDirectory, out _, options);

    public static ProjectHistoryStore Open(
        string rootDirectory,
        out HistoryRecoveryReport recoveryReport,
        ProjectHistoryStoreOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        var effectiveOptions = ValidateOptions(options ?? new ProjectHistoryStoreOptions());
        string fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));

        var store = new ProjectHistoryStore(fullRoot, effectiveOptions);
        store.InitializeAndLoadWithLock(out recoveryReport);
        store.LastRecoveryReport = recoveryReport;
        return store;
    }

    public IReadOnlyList<HistoryBranch> ListBranches()
    {
        lock (gate)
        {
            return branches.Values
                .OrderBy(static b => b.Name, StringComparer.Ordinal)
                .ToArray();
        }
    }

    public HistoryBranch GetBranch(string branchName)
    {
        HistoryValidation.ValidateBranchName(branchName);
        lock (gate)
        {
            if (!branches.TryGetValue(branchName, out var branch))
            {
                throw new KeyNotFoundException($"History branch '{branchName}' does not exist.");
            }

            return branch;
        }
    }

    public bool TryGetBranch(string branchName, out HistoryBranch? branch)
    {
        HistoryValidation.ValidateBranchName(branchName);
        lock (gate)
        {
            return branches.TryGetValue(branchName, out branch);
        }
    }

    public CheckpointManifest GetCheckpoint(CheckpointId id)
    {
        if (!TryGetCheckpoint(id, out var manifest))
        {
            throw new KeyNotFoundException($"Checkpoint '{id}' does not exist or failed integrity verification.");
        }

        return manifest!;
    }

    public bool TryGetCheckpoint(CheckpointId id, out CheckpointManifest? manifest)
    {
        if (id.IsEmpty)
        {
            manifest = null;
            return false;
        }

        lock (gate)
        {
            if (checkpoints.TryGetValue(id, out manifest))
            {
                return true;
            }

            if (TryLoadAndVerifyCheckpoint(id, verifiedBlobs: null, out manifest))
            {
                checkpoints[id] = manifest!;
                return true;
            }

            manifest = null;
            return false;
        }
    }

    public IReadOnlyList<CheckpointManifest> ListCheckpoints(string? branchName = null)
    {
        lock (gate)
        {
            if (branchName is not null)
            {
                HistoryValidation.ValidateBranchName(branchName);
                if (!branches.TryGetValue(branchName, out var branch))
                {
                    throw new KeyNotFoundException($"History branch '{branchName}' does not exist.");
                }

                return GetHistoryChainCore(branch.Head);
            }

            var all = new Dictionary<CheckpointId, CheckpointManifest>(checkpoints);
            foreach (var branch in branches.Values)
            {
                foreach (var item in GetHistoryChainCore(branch.Head))
                {
                    all[item.Id] = item;
                }
            }

            return all.Values
                .OrderByDescending(static c => c.Sequence)
                .ThenBy(static c => c.Id)
                .ToArray();
        }
    }

    public IReadOnlyList<CheckpointManifest> GetHistoryChain(CheckpointId fromCheckpointId)
    {
        if (fromCheckpointId.IsEmpty)
        {
            throw new ArgumentException("Checkpoint ID cannot be empty.", nameof(fromCheckpointId));
        }

        lock (gate)
        {
            return GetHistoryChainCore(fromCheckpointId);
        }
    }

    public CheckpointId? FindLowestCommonAncestor(CheckpointId leftId, CheckpointId rightId)
    {
        if (leftId.IsEmpty)
        {
            throw new ArgumentException("Left checkpoint ID cannot be empty.", nameof(leftId));
        }

        if (rightId.IsEmpty)
        {
            throw new ArgumentException("Right checkpoint ID cannot be empty.", nameof(rightId));
        }

        lock (gate)
        {
            if (leftId == rightId)
            {
                EnsureCheckpointLoadedCore(leftId);
                return leftId;
            }

            var leftDistances = CollectAncestorDistancesCore(leftId);
            var rightDistances = CollectAncestorDistancesCore(rightId);

            var common = new HashSet<CheckpointId>(leftDistances.Keys);
            common.IntersectWith(rightDistances.Keys);
            if (common.Count == 0)
            {
                return null;
            }

            // Exclude any common ancestor that is strictly an ancestor of another common ancestor.
            var strictAncestorsOfCommon = new HashSet<CheckpointId>();
            foreach (var candidate in common)
            {
                var candidateAncestors = CollectAncestorDistancesCore(candidate);
                foreach (var anc in candidateAncestors.Keys)
                {
                    if (anc != candidate)
                    {
                        strictAncestorsOfCommon.Add(anc);
                    }
                }
            }

            var maximalCommon = common.Where(c => !strictAncestorsOfCommon.Contains(c)).ToArray();
            var pool = maximalCommon.Length > 0 ? maximalCommon : common.ToArray();

            return pool
                .OrderByDescending(c => checkpoints[c].Sequence)
                .ThenBy(c => leftDistances[c] + rightDistances[c])
                .ThenBy(static c => c)
                .First();
        }
    }

    public CheckpointManifest CreateCheckpoint(
        string message,
        IEnumerable<HistoryEntryInput> entries,
        string? branchName = null,
        string? author = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        ArgumentNullException.ThrowIfNull(entries);
        HistoryValidation.ValidateOptionalText(author, 256, nameof(author));
        if (branchName is not null)
        {
            HistoryValidation.ValidateBranchName(branchName);
        }

        var inputList = entries.ToList();
        lock (gate)
        {
            using var storeLock = AcquireStoreLock(cancellationToken);
            SynchronizeWithDiskLocked();

            string targetBranch = branchName ?? activeBranchName;
            HistoryValidation.ValidateBranchName(targetBranch);

            CheckpointId[] parentIds;
            DateTimeOffset branchCreatedUtc;
            string? branchDescription = null;
            DateTimeOffset now = GetUtcNow();

            if (branches.TryGetValue(targetBranch, out var existingBranch))
            {
                parentIds = [existingBranch.Head];
                branchCreatedUtc = existingBranch.CreatedUtc;
                branchDescription = existingBranch.Description;
            }
            else if (branches.Count == 0 && StringComparer.Ordinal.Equals(targetBranch, activeBranchName))
            {
                parentIds = Array.Empty<CheckpointId>();
                branchCreatedUtc = now;
            }
            else
            {
                throw new KeyNotFoundException(
                    $"History branch '{targetBranch}' does not exist. Create it first with CreateBranch.");
            }

            var resolvedEntries = IngestEntries(inputList, cancellationToken);
            return CommitCheckpointLocked(
                targetBranch,
                parentIds,
                message,
                resolvedEntries,
                author,
                metadata,
                branchCreatedUtc,
                now,
                branchDescription,
                cancellationToken);
        }
    }

    public HistoryBranch CreateBranch(
        string branchName,
        CheckpointId? startFrom = null,
        string? description = null,
        CancellationToken cancellationToken = default)
    {
        HistoryValidation.ValidateBranchName(branchName);
        HistoryValidation.ValidateOptionalText(description, 1024, nameof(description));

        lock (gate)
        {
            using var storeLock = AcquireStoreLock(cancellationToken);
            SynchronizeWithDiskLocked();

            if (branches.ContainsKey(branchName))
            {
                throw new InvalidOperationException($"History branch '{branchName}' already exists.");
            }

            CheckpointId headId;
            if (startFrom.HasValue)
            {
                if (startFrom.Value.IsEmpty)
                {
                    throw new ArgumentException("Start checkpoint ID cannot be empty.", nameof(startFrom));
                }

                if (!TryLoadAndVerifyCheckpoint(startFrom.Value, verifiedBlobs: null, out var startManifest))
                {
                    throw new KeyNotFoundException($"Checkpoint '{startFrom.Value}' does not exist or is damaged.");
                }

                checkpoints[startFrom.Value] = startManifest!;
                checkpointParents[startFrom.Value] = startManifest!.ParentIds.ToArray();
                headId = startFrom.Value;
            }
            else if (branches.TryGetValue(activeBranchName, out var activeBranch))
            {
                headId = activeBranch.Head;
            }
            else
            {
                throw new InvalidOperationException(
                    "Cannot create a branch before an initial checkpoint exists.");
            }

            DateTimeOffset now = GetUtcNow();
            var created = new HistoryBranch(branchName, headId, now, now, description);

            var nextBranches = new Dictionary<string, HistoryBranch>(branches, StringComparer.Ordinal)
            {
                [branchName] = created,
            };

            PersistIndexLocked(activeBranchName, nextSequence, nextBranches, checkpointParents, cancellationToken);
            branches[branchName] = created;
            return created;
        }
    }

    public HistoryBranch SwitchBranch(string branchName, CancellationToken cancellationToken = default)
    {
        HistoryValidation.ValidateBranchName(branchName);

        lock (gate)
        {
            using var storeLock = AcquireStoreLock(cancellationToken);
            SynchronizeWithDiskLocked();

            if (!branches.TryGetValue(branchName, out var branch))
            {
                throw new KeyNotFoundException($"History branch '{branchName}' does not exist.");
            }

            if (!VerifyCheckpointIntegrityCore(branch.Head, verifiedBlobs: null, cancellationToken))
            {
                throw new InvalidDataException(
                    $"Cannot switch to branch '{branchName}' because its head checkpoint '{branch.Head}' failed integrity verification.");
            }

            PersistIndexLocked(branchName, nextSequence, branches, checkpointParents, cancellationToken);
            activeBranchName = branchName;
            return branch;
        }
    }

    public void DeleteBranch(string branchName, CancellationToken cancellationToken = default)
    {
        HistoryValidation.ValidateBranchName(branchName);

        lock (gate)
        {
            using var storeLock = AcquireStoreLock(cancellationToken);
            SynchronizeWithDiskLocked();

            if (StringComparer.Ordinal.Equals(branchName, activeBranchName))
            {
                throw new InvalidOperationException($"Cannot delete the currently active branch '{branchName}'.");
            }

            if (!branches.ContainsKey(branchName))
            {
                throw new KeyNotFoundException($"History branch '{branchName}' does not exist.");
            }

            var nextBranches = new Dictionary<string, HistoryBranch>(branches, StringComparer.Ordinal);
            nextBranches.Remove(branchName);

            PersistIndexLocked(activeBranchName, nextSequence, nextBranches, checkpointParents, cancellationToken);
            branches.Remove(branchName);
        }
    }

    public CheckpointManifest RollbackTo(
        CheckpointId targetCheckpointId,
        string? message = null,
        string? branchName = null,
        string? author = null,
        CancellationToken cancellationToken = default)
    {
        if (targetCheckpointId.IsEmpty)
        {
            throw new ArgumentException("Target checkpoint ID cannot be empty.", nameof(targetCheckpointId));
        }

        if (branchName is not null)
        {
            HistoryValidation.ValidateBranchName(branchName);
        }

        lock (gate)
        {
            using var storeLock = AcquireStoreLock(cancellationToken);
            SynchronizeWithDiskLocked();

            string targetBranch = branchName ?? activeBranchName;
            HistoryValidation.ValidateBranchName(targetBranch);

            if (!branches.TryGetValue(targetBranch, out var existingBranch))
            {
                throw new KeyNotFoundException($"History branch '{targetBranch}' does not exist.");
            }

            if (!TryLoadAndVerifyCheckpoint(targetCheckpointId, verifiedBlobs: null, out var targetManifest))
            {
                throw new InvalidDataException(
                    $"Cannot roll back to checkpoint '{targetCheckpointId}' because it does not exist or failed integrity verification.");
            }

            var rollbackMetadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["history.operation"] = "rollback",
                ["history.rollbackTarget"] = targetCheckpointId.Value,
            };

            string commitMessage = string.IsNullOrWhiteSpace(message)
                ? $"Rollback to checkpoint {targetCheckpointId.ShortId}"
                : message;

            return CommitCheckpointLocked(
                targetBranch,
                [existingBranch.Head],
                commitMessage,
                targetManifest!.Entries,
                author,
                rollbackMetadata,
                existingBranch.CreatedUtc,
                GetUtcNow(),
                existingBranch.Description,
                cancellationToken);
        }
    }

    public CheckpointManifest RestoreEntryFromCheckpoint(
        CheckpointId sourceCheckpointId,
        ProjectHistoryDomain domain,
        string key,
        string? message = null,
        string? branchName = null,
        string? author = null,
        CancellationToken cancellationToken = default)
    {
        if (sourceCheckpointId.IsEmpty)
        {
            throw new ArgumentException("Source checkpoint ID cannot be empty.", nameof(sourceCheckpointId));
        }

        HistoryValidation.ValidateDomain(domain);
        HistoryValidation.ValidateEntryKey(key);
        if (branchName is not null)
        {
            HistoryValidation.ValidateBranchName(branchName);
        }

        lock (gate)
        {
            using var storeLock = AcquireStoreLock(cancellationToken);
            SynchronizeWithDiskLocked();

            string targetBranch = branchName ?? activeBranchName;
            HistoryValidation.ValidateBranchName(targetBranch);

            if (!branches.TryGetValue(targetBranch, out var existingBranch))
            {
                throw new KeyNotFoundException($"History branch '{targetBranch}' does not exist.");
            }

            if (!TryLoadAndVerifyCheckpoint(existingBranch.Head, verifiedBlobs: null, out var currentHead))
            {
                throw new InvalidDataException($"Current head checkpoint '{existingBranch.Head}' failed integrity verification.");
            }

            if (!TryLoadAndVerifyCheckpoint(sourceCheckpointId, verifiedBlobs: null, out var sourceManifest))
            {
                throw new InvalidDataException($"Source checkpoint '{sourceCheckpointId}' does not exist or failed integrity verification.");
            }

            if (!sourceManifest!.TryGetEntry(domain, key, out var restoredEntry) || restoredEntry is null)
            {
                throw new KeyNotFoundException($"Entry '{domain}:{key}' does not exist in checkpoint '{sourceCheckpointId}'.");
            }

            var merged = currentHead!.Entries
                .Where(e => !(e.Domain == domain && StringComparer.Ordinal.Equals(e.Key, key)))
                .Append(restoredEntry)
                .OrderBy(static e => e.EntryKey)
                .ToArray();

            var restoreMetadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["history.operation"] = "restore-entry",
                ["history.sourceCheckpoint"] = sourceCheckpointId.Value,
                ["history.restoredDomain"] = domain.ToString(),
                ["history.restoredKey"] = key,
            };

            string commitMessage = string.IsNullOrWhiteSpace(message)
                ? $"Restore {domain}:{key} from checkpoint {sourceCheckpointId.ShortId}"
                : message;

            return CommitCheckpointLocked(
                targetBranch,
                [existingBranch.Head],
                commitMessage,
                merged,
                author,
                restoreMetadata,
                existingBranch.CreatedUtc,
                GetUtcNow(),
                existingBranch.Description,
                cancellationToken);
        }
    }

    public HistoryDiffReport Diff(
        CheckpointId leftId,
        CheckpointId rightId,
        MergeSelection? filter = null)
    {
        var left = GetCheckpoint(leftId);
        var right = GetCheckpoint(rightId);
        return ProjectHistoryDiffAndMerge.Diff(left, right, filter);
    }

    public HistoryMergePlan PlanSelectiveMerge(
        CheckpointId targetId,
        CheckpointId sourceId,
        MergeSelection? selection = null,
        IEnumerable<MergeResolution>? resolutions = null)
    {
        lock (gate)
        {
            var target = EnsureCheckpointLoadedCore(targetId);
            var source = EnsureCheckpointLoadedCore(sourceId);
            CheckpointId? baseId = FindLowestCommonAncestor(targetId, sourceId);
            CheckpointManifest? baseManifest = baseId.HasValue ? EnsureCheckpointLoadedCore(baseId.Value) : null;
            return ProjectHistoryDiffAndMerge.PlanSelectiveMerge(baseManifest, target, source, selection, resolutions);
        }
    }

    public CheckpointManifest CommitMerge(
        HistoryMergePlan plan,
        string message,
        string? targetBranchName = null,
        string? author = null,
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);

        if (plan.HasConflicts)
        {
            throw new HistoryMergeConflictException(plan.UnresolvedConflicts);
        }

        if (targetBranchName is not null)
        {
            HistoryValidation.ValidateBranchName(targetBranchName);
        }

        lock (gate)
        {
            using var storeLock = AcquireStoreLock(cancellationToken);
            SynchronizeWithDiskLocked();

            string branchName = targetBranchName ?? activeBranchName;
            HistoryValidation.ValidateBranchName(branchName);

            if (!branches.TryGetValue(branchName, out var targetBranch))
            {
                throw new KeyNotFoundException($"History branch '{branchName}' does not exist.");
            }

            if (targetBranch.Head != plan.TargetCheckpointId)
            {
                throw new InvalidOperationException(
                    $"Target branch '{branchName}' head '{targetBranch.Head.ShortId}' no longer matches merge plan target '{plan.TargetCheckpointId.ShortId}'.");
            }

            if (!VerifyCheckpointIntegrityCore(plan.SourceCheckpointId, verifiedBlobs: null, cancellationToken))
            {
                throw new InvalidDataException($"Merge source checkpoint '{plan.SourceCheckpointId}' failed integrity verification.");
            }

            // Ensure every merged entry references an existing, verified CAS blob.
            var verifiedBlobs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in plan.MergedEntries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!VerifyBlobIntegrityCore(entry.BlobSha256, entry.ByteLength, verifiedBlobs, cancellationToken))
                {
                    throw new InvalidDataException(
                        $"Merged entry '{entry.EntryKey}' references missing or corrupted blob '{entry.BlobSha256}'.");
                }
            }

            CheckpointId[] parentIds = plan.TargetCheckpointId == plan.SourceCheckpointId
                ? [plan.TargetCheckpointId]
                : [plan.TargetCheckpointId, plan.SourceCheckpointId];

            var mergeMetadata = new Dictionary<string, string>(StringComparer.Ordinal);
            if (metadata is not null)
            {
                foreach (var (k, v) in metadata)
                {
                    mergeMetadata[k] = v;
                }
            }

            mergeMetadata["history.operation"] = "merge";
            mergeMetadata["history.mergeSource"] = plan.SourceCheckpointId.Value;
            if (plan.BaseCheckpointId.HasValue)
            {
                mergeMetadata["history.mergeBase"] = plan.BaseCheckpointId.Value.Value;
            }

            return CommitCheckpointLocked(
                branchName,
                parentIds,
                message,
                plan.MergedEntries,
                author,
                mergeMetadata,
                targetBranch.CreatedUtc,
                GetUtcNow(),
                targetBranch.Description,
                cancellationToken);
        }
    }

    public byte[] ReadBlobBytes(string blobSha256, CancellationToken cancellationToken = default)
    {
        HistoryValidation.ValidateSha256(blobSha256, nameof(blobSha256));
        cancellationToken.ThrowIfCancellationRequested();

        string path = GetBlobPath(blobSha256);
        EnsureSafeStorePath(path);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Content-addressed object '{blobSha256}' was not found.", path);
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > options.MaxBlobBytes || stream.Length > int.MaxValue)
        {
            throw new InvalidDataException($"Blob '{blobSha256}' exceeds the in-memory read size limit.");
        }

        using var output = new MemoryStream((int)stream.Length);
        string actualHash = HashAndCopyStream(stream, output, options.MaxBlobBytes, cancellationToken);
        EnsureSafeStorePath(path);

        if (!StringComparer.Ordinal.Equals(actualHash, blobSha256))
        {
            throw new InvalidDataException(
                $"Integrity check failed for blob '{blobSha256}': actual SHA-256 was '{actualHash}'.");
        }

        return output.ToArray();
    }

    public void CopyBlobTo(string blobSha256, Stream destination, CancellationToken cancellationToken = default)
    {
        HistoryValidation.ValidateSha256(blobSha256, nameof(blobSha256));
        ArgumentNullException.ThrowIfNull(destination);
        cancellationToken.ThrowIfCancellationRequested();

        string path = GetBlobPath(blobSha256);
        EnsureSafeStorePath(path);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Content-addressed object '{blobSha256}' was not found.", path);
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > options.MaxBlobBytes)
        {
            throw new InvalidDataException($"Blob '{blobSha256}' exceeds configured MaxBlobBytes.");
        }

        string actualHash = HashAndCopyStream(stream, destination, options.MaxBlobBytes, cancellationToken);
        EnsureSafeStorePath(path);

        if (!StringComparer.Ordinal.Equals(actualHash, blobSha256))
        {
            throw new InvalidDataException(
                $"Integrity check failed for blob '{blobSha256}': actual SHA-256 was '{actualHash}'.");
        }
    }

    public bool VerifyBlobIntegrity(
        string blobSha256,
        long? expectedLength = null,
        CancellationToken cancellationToken = default)
    {
        if (!HistoryValidation.IsCanonicalSha256(blobSha256))
        {
            return false;
        }

        return VerifyBlobIntegrityCore(blobSha256, expectedLength, verifiedBlobs: null, cancellationToken);
    }

    public bool VerifyCheckpointIntegrity(CheckpointId id, CancellationToken cancellationToken = default)
    {
        if (id.IsEmpty)
        {
            return false;
        }

        lock (gate)
        {
            return VerifyCheckpointIntegrityCore(id, verifiedBlobs: null, cancellationToken);
        }
    }

    public HistoryStorageStats GetStorageStats()
    {
        lock (gate)
        {
            EnsureStoreDirectoriesSafe();

            var allCheckpoints = ListCheckpoints();
            long logicalReferencedBytes = 0;
            foreach (var checkpoint in allCheckpoints)
            {
                logicalReferencedBytes += checkpoint.LogicalTotalBytes;
            }

            string shaRoot = GetSha256ObjectsDirectory();
            int uniqueBlobCount = 0;
            long physicalBlobBytes = 0;

            if (Directory.Exists(shaRoot))
            {
                EnsureSafeStorePath(shaRoot);
                foreach (string shardDir in Directory.EnumerateDirectories(shaRoot))
                {
                    string shardName = Path.GetFileName(shardDir);
                    if (StringComparer.Ordinal.Equals(shardName, StagingDirName) || shardName.Length != 2)
                    {
                        continue;
                    }

                    EnsureSafeStorePath(shardDir);
                    foreach (string filePath in Directory.EnumerateFiles(shardDir))
                    {
                        string fileName = Path.GetFileName(filePath);
                        if (!HistoryValidation.IsCanonicalSha256(fileName))
                        {
                            continue;
                        }

                        EnsureSafeStorePath(filePath);
                        uniqueBlobCount++;
                        physicalBlobBytes += new FileInfo(filePath).Length;
                    }
                }
            }

            return new HistoryStorageStats(
                allCheckpoints.Count,
                branches.Count,
                uniqueBlobCount,
                physicalBlobBytes,
                logicalReferencedBytes);
        }
    }

    public HistoryRecoveryReport RecoverAndPersist(CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            using var storeLock = AcquireStoreLock(cancellationToken);
            InitializeAndLoadLocked(out var report);
            PersistIndexLocked(activeBranchName, nextSequence, branches, checkpointParents, cancellationToken);
            LastRecoveryReport = report;
            return report;
        }
    }

    private void InitializeAndLoadWithLock(out HistoryRecoveryReport report)
    {
        using var storeLock = AcquireStoreLock(CancellationToken.None);
        InitializeAndLoadLocked(out report);
    }

    private void SynchronizeWithDiskLocked()
    {
        EnsureStoreDirectoriesSafe();
        var currentStamp = ReadPrimaryIndexStamp(out _);
        if (!currentStamp.IsReadable || !lastSyncedIndexStamp.IsReadable || currentStamp != lastSyncedIndexStamp)
        {
            InitializeAndLoadLocked(out var syncReport);
            LastRecoveryReport = syncReport;
        }
    }

    private void InitializeAndLoadLocked(out HistoryRecoveryReport report)
    {
        EnsureStoreDirectoriesSafe();

        branches.Clear();
        checkpoints.Clear();
        checkpointParents.Clear();
        activeBranchName = options.DefaultBranchName;
        nextSequence = 1;

        var warnings = new List<string>();
        bool recoveredFromFallback = false;

        string primaryIndexPath = Path.Combine(RootDirectory, PrimaryIndexFileName);
        string backupIndexPath = Path.Combine(RootDirectory, BackupIndexFileName);
        string checkpointsDir = GetCheckpointsDirectory();

        EnsureSafeStorePath(primaryIndexPath);
        EnsureSafeStorePath(backupIndexPath);

        var primaryStamp = ReadPrimaryIndexStamp(out byte[]? primaryBytes);
        lastSyncedIndexStamp = primaryStamp;
        bool hasPrimary = primaryStamp.Exists;
        bool hasBackup = File.Exists(backupIndexPath);
        bool hasCheckpointFiles = Directory.Exists(checkpointsDir)
            && Directory.EnumerateFiles(checkpointsDir, "*.json").Any();

        if (!hasPrimary && !hasBackup && !hasCheckpointFiles)
        {
            report = new HistoryRecoveryReport(false, activeBranchName, null, Array.Empty<string>());
            return;
        }

        StoreIndexDocument? primaryIndex = null;
        if (hasPrimary)
        {
            if (primaryBytes is null)
            {
                recoveredFromFallback = true;
                warnings.Add($"Primary index '{PrimaryIndexFileName}' is corrupted or unreadable.");
            }
            else if (!TryParseIndexDocument(primaryBytes, out primaryIndex, out string? primaryError))
            {
                recoveredFromFallback = true;
                warnings.Add($"Primary index '{PrimaryIndexFileName}' is corrupted or unreadable: {primaryError}");
            }
        }
        else if (hasBackup || hasCheckpointFiles)
        {
            recoveredFromFallback = true;
            warnings.Add($"Primary index '{PrimaryIndexFileName}' is missing; attempting fallback recovery.");
        }

        StoreIndexDocument? backupIndex = null;
        if (hasBackup)
        {
            if (!TryLoadIndexDocument(backupIndexPath, out backupIndex, out string? backupError))
            {
                if (primaryIndex is null)
                {
                    warnings.Add($"Backup index '{BackupIndexFileName}' is also corrupted or unreadable: {backupError}");
                }
            }
        }

        var verifiedBlobs = new HashSet<string>(StringComparer.Ordinal);
        StoreIndexDocument? chosenIndex = primaryIndex ?? backupIndex;
        if (primaryIndex is null && backupIndex is not null)
        {
            recoveredFromFallback = true;
            warnings.Add($"Fell back to backup index '{BackupIndexFileName}'.");
        }

        Dictionary<CheckpointId, CheckpointManifest>? scannedCheckpoints = null;

        if (chosenIndex is not null)
        {
            nextSequence = Math.Max(1, chosenIndex.NextSequence);
            foreach (var (childHex, parentHexes) in chosenIndex.CheckpointParents)
            {
                if (CheckpointId.TryParse(childHex, out var childId))
                {
                    var parsedParents = new List<CheckpointId>(parentHexes.Length);
                    foreach (string parentHex in parentHexes)
                    {
                        if (CheckpointId.TryParse(parentHex, out var parentId))
                        {
                            parsedParents.Add(parentId);
                        }
                    }

                    checkpointParents[childId] = parsedParents.ToArray();
                }
            }

            foreach (var branchDoc in chosenIndex.Branches)
            {
                var headId = CheckpointId.Parse(branchDoc.Head);
                if (TryLoadAndVerifyCheckpoint(headId, verifiedBlobs, out var headManifest))
                {
                    checkpoints[headId] = headManifest!;
                    checkpointParents[headId] = headManifest!.ParentIds.ToArray();
                    branches[branchDoc.Name] = new HistoryBranch(
                        branchDoc.Name,
                        headId,
                        new DateTimeOffset(branchDoc.CreatedUtcTicks, TimeSpan.Zero),
                        new DateTimeOffset(branchDoc.UpdatedUtcTicks, TimeSpan.Zero),
                        branchDoc.Description);
                    nextSequence = Math.Max(nextSequence, headManifest.Sequence + 1);
                    continue;
                }

                recoveredFromFallback = true;
                warnings.Add(
                    $"Branch '{branchDoc.Name}' head checkpoint '{headId.ShortId}' is damaged or missing intact blobs; searching for last valid checkpoint.");

                CheckpointManifest? fallbackManifest = FindFallbackCheckpointForBranch(
                    branchDoc.Name,
                    headId,
                    backupIndex,
                    verifiedBlobs,
                    ref scannedCheckpoints);

                if (fallbackManifest is not null)
                {
                    checkpoints[fallbackManifest.Id] = fallbackManifest;
                    checkpointParents[fallbackManifest.Id] = fallbackManifest.ParentIds.ToArray();
                    branches[branchDoc.Name] = new HistoryBranch(
                        branchDoc.Name,
                        fallbackManifest.Id,
                        new DateTimeOffset(branchDoc.CreatedUtcTicks, TimeSpan.Zero),
                        fallbackManifest.CreatedUtc,
                        branchDoc.Description);
                    nextSequence = Math.Max(nextSequence, fallbackManifest.Sequence + 1);
                    warnings.Add(
                        $"Branch '{branchDoc.Name}' fell back to last valid checkpoint '{fallbackManifest.Id.ShortId}'.");
                }
                else
                {
                    warnings.Add($"Branch '{branchDoc.Name}' has no valid recoverable checkpoint and was omitted.");
                }
            }

            if (branches.ContainsKey(chosenIndex.ActiveBranch))
            {
                activeBranchName = chosenIndex.ActiveBranch;
            }
            else if (branches.ContainsKey(options.DefaultBranchName))
            {
                activeBranchName = options.DefaultBranchName;
            }
            else if (branches.Count > 0)
            {
                activeBranchName = branches.Values
                    .OrderByDescending(b => checkpoints[b.Head].Sequence)
                    .ThenBy(static b => b.Name, StringComparer.Ordinal)
                    .First().Name;
            }
            else
            {
                activeBranchName = options.DefaultBranchName;
            }
        }
        else
        {
            recoveredFromFallback = true;
            warnings.Add("Both primary and backup indices are unavailable; reconstructing branches from verified checkpoints.");
            scannedCheckpoints ??= ScanAllValidCheckpoints(verifiedBlobs, warnings);

            foreach (var manifest in scannedCheckpoints.Values)
            {
                checkpoints[manifest.Id] = manifest;
                checkpointParents[manifest.Id] = manifest.ParentIds.ToArray();
                nextSequence = Math.Max(nextSequence, manifest.Sequence + 1);
            }

            foreach (var group in scannedCheckpoints.Values.GroupBy(static m => m.BranchName, StringComparer.Ordinal))
            {
                var ordered = group.OrderBy(static m => m.Sequence).ThenBy(static m => m.Id).ToArray();
                var earliest = ordered[0];
                var latest = ordered[^1];
                branches[group.Key] = new HistoryBranch(
                    group.Key,
                    latest.Id,
                    earliest.CreatedUtc,
                    latest.CreatedUtc);
            }

            if (branches.ContainsKey(options.DefaultBranchName))
            {
                activeBranchName = options.DefaultBranchName;
            }
            else if (branches.Count > 0)
            {
                activeBranchName = branches.Values
                    .OrderByDescending(b => checkpoints[b.Head].Sequence)
                    .ThenBy(static b => b.Name, StringComparer.Ordinal)
                    .First().Name;
            }
            else
            {
                activeBranchName = options.DefaultBranchName;
            }
        }

        // Preload reachable valid ancestors into memory for fast DAG queries.
        foreach (var branch in branches.Values)
        {
            LoadAncestorsBestEffort(branch.Head, verifiedBlobs);
        }

        CheckpointId? activeHead = branches.TryGetValue(activeBranchName, out var active)
            ? active.Head
            : null;

        report = new HistoryRecoveryReport(recoveredFromFallback, activeBranchName, activeHead, warnings);
    }

    private CheckpointManifest? FindFallbackCheckpointForBranch(
        string branchName,
        CheckpointId damagedHead,
        StoreIndexDocument? backupIndex,
        HashSet<string> verifiedBlobs,
        ref Dictionary<CheckpointId, CheckpointManifest>? scannedCheckpoints)
    {
        // 1. Walk parent links recorded either in a syntactically readable manifest or in index.CheckpointParents.
        var visited = new HashSet<CheckpointId> { damagedHead };
        var queue = new Queue<CheckpointId>();

        foreach (var parentId in GetCandidateParentsForDamagedCheckpoint(damagedHead))
        {
            if (visited.Add(parentId))
            {
                queue.Enqueue(parentId);
            }
        }

        var validAncestors = new List<CheckpointManifest>();
        while (queue.Count > 0)
        {
            var candidateId = queue.Dequeue();
            if (TryLoadAndVerifyCheckpoint(candidateId, verifiedBlobs, out var validManifest))
            {
                validAncestors.Add(validManifest!);
                continue;
            }

            foreach (var parentId in GetCandidateParentsForDamagedCheckpoint(candidateId))
            {
                if (visited.Add(parentId))
                {
                    queue.Enqueue(parentId);
                }
            }
        }

        if (validAncestors.Count > 0)
        {
            return validAncestors
                .OrderByDescending(static m => m.Sequence)
                .ThenBy(static m => m.Id)
                .First();
        }

        // 2. Consult backup index head for this branch.
        if (backupIndex is not null)
        {
            var backupBranch = backupIndex.Branches.FirstOrDefault(
                b => StringComparer.Ordinal.Equals(b.Name, branchName));
            if (backupBranch is not null && CheckpointId.TryParse(backupBranch.Head, out var backupHead))
            {
                if (TryLoadAndVerifyCheckpoint(backupHead, verifiedBlobs, out var backupManifest))
                {
                    return backupManifest;
                }
            }
        }

        // 3. Last resort: scan all valid checkpoints on disk matching this branch name.
        scannedCheckpoints ??= ScanAllValidCheckpoints(verifiedBlobs, warnings: null);
        return scannedCheckpoints.Values
            .Where(m => StringComparer.Ordinal.Equals(m.BranchName, branchName))
            .OrderByDescending(static m => m.Sequence)
            .ThenBy(static m => m.Id)
            .FirstOrDefault();
    }

    private IEnumerable<CheckpointId> GetCandidateParentsForDamagedCheckpoint(CheckpointId checkpointId)
    {
        var results = new List<CheckpointId>();
        if (TryReadManifestWithoutBlobCheck(checkpointId, out var manifest) && manifest is not null)
        {
            results.AddRange(manifest.ParentIds);
        }

        if (checkpointParents.TryGetValue(checkpointId, out var indexedParents))
        {
            foreach (var parent in indexedParents)
            {
                if (!results.Contains(parent))
                {
                    results.Add(parent);
                }
            }
        }

        return results;
    }

    private Dictionary<CheckpointId, CheckpointManifest> ScanAllValidCheckpoints(
        HashSet<string> verifiedBlobs,
        List<string>? warnings)
    {
        var found = new Dictionary<CheckpointId, CheckpointManifest>();
        string checkpointsDir = GetCheckpointsDirectory();
        if (!Directory.Exists(checkpointsDir))
        {
            return found;
        }

        EnsureSafeStorePath(checkpointsDir);
        foreach (string filePath in Directory.EnumerateFiles(checkpointsDir, "*.json"))
        {
            string fileName = Path.GetFileNameWithoutExtension(filePath);
            if (!CheckpointId.TryParse(fileName, out var id))
            {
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

    private void LoadAncestorsBestEffort(CheckpointId startId, HashSet<string> verifiedBlobs)
    {
        var visited = new HashSet<CheckpointId>();
        var queue = new Queue<CheckpointId>();
        queue.Enqueue(startId);

        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            if (!visited.Add(id))
            {
                continue;
            }

            if (!checkpoints.TryGetValue(id, out var manifest))
            {
                if (!TryLoadAndVerifyCheckpoint(id, verifiedBlobs, out manifest))
                {
                    continue;
                }

                checkpoints[id] = manifest!;
            }

            checkpointParents[id] = manifest!.ParentIds.ToArray();
            foreach (var parentId in manifest.ParentIds)
            {
                if (!visited.Contains(parentId))
                {
                    queue.Enqueue(parentId);
                }
            }
        }
    }

    private CheckpointManifest CommitCheckpointLocked(
        string branchName,
        CheckpointId[] parentIds,
        string message,
        IReadOnlyList<HistoryAssetEntry> entries,
        string? author,
        IReadOnlyDictionary<string, string>? metadata,
        DateTimeOffset branchCreatedUtc,
        DateTimeOffset nowUtc,
        string? branchDescription,
        CancellationToken cancellationToken)
    {
        long sequence = nextSequence;
        var sortedEntries = entries.OrderBy(static e => e.EntryKey).ToArray();
        var normalizedMetadata = HistoryValidation.NormalizeStringMap(metadata, nameof(metadata));
        var utc = nowUtc.ToUniversalTime();

        var checkpointId = ComputeCheckpointId(
            CheckpointManifest.CurrentSchemaVersion,
            sequence,
            branchName,
            utc,
            parentIds,
            message,
            author,
            sortedEntries,
            normalizedMetadata);

        var manifest = new CheckpointManifest(
            CheckpointManifest.CurrentSchemaVersion,
            checkpointId,
            parentIds,
            branchName,
            utc,
            message,
            sequence,
            sortedEntries,
            author,
            normalizedMetadata);

        var doc = ToCheckpointDocument(manifest);
        byte[] manifestBytes = JsonSerializer.SerializeToUtf8Bytes(doc, JsonOptions);
        if (manifestBytes.Length > options.MaxManifestBytes)
        {
            throw new InvalidDataException("Serialized checkpoint manifest exceeds configured MaxManifestBytes.");
        }

        string manifestPath = GetCheckpointPath(checkpointId);
        WriteFileAtomically(manifestPath, manifestBytes, overwrite: false, cancellationToken);

        var updatedBranch = new HistoryBranch(branchName, checkpointId, branchCreatedUtc, utc, branchDescription);
        var nextBranches = new Dictionary<string, HistoryBranch>(branches, StringComparer.Ordinal)
        {
            [branchName] = updatedBranch,
        };
        var nextParents = new Dictionary<CheckpointId, CheckpointId[]>(checkpointParents)
        {
            [checkpointId] = parentIds,
        };

        PersistIndexLocked(activeBranchName, sequence + 1, nextBranches, nextParents, cancellationToken);

        checkpoints[checkpointId] = manifest;
        checkpointParents[checkpointId] = parentIds;
        branches[branchName] = updatedBranch;
        nextSequence = sequence + 1;
        return manifest;
    }

    private IReadOnlyList<HistoryAssetEntry> IngestEntries(
        List<HistoryEntryInput> inputs,
        CancellationToken cancellationToken)
    {
        var seenKeys = new HashSet<HistoryEntryKey>();
        var result = new List<HistoryAssetEntry>(inputs.Count);

        foreach (var input in inputs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(input);

            var entryKey = new HistoryEntryKey(input.Domain, input.Key);
            if (!seenKeys.Add(entryKey))
            {
                throw new ArgumentException($"Duplicate entry key '{entryKey}' in checkpoint.", nameof(inputs));
            }

            (string sha256, long byteLength) = input.Kind switch
            {
                HistoryEntryInput.InputKind.Bytes => StoreBlobFromBytes(input.InlineBytes, cancellationToken),
                HistoryEntryInput.InputKind.File => StoreBlobFromFile(input.SourceFilePath!, cancellationToken),
                HistoryEntryInput.InputKind.ExistingBlob => VerifyExistingBlobReference(
                    input.ExistingBlobSha256!,
                    input.ExistingByteLength,
                    cancellationToken),
                _ => throw new ArgumentOutOfRangeException(nameof(inputs)),
            };

            result.Add(new HistoryAssetEntry(
                input.Domain,
                input.Key,
                sha256,
                byteLength,
                input.ContentType,
                input.Attributes));
        }

        return result.OrderBy(static e => e.EntryKey).ToArray();
    }

    private (string Sha256, long ByteLength) StoreBlobFromBytes(
        ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (data.Length > options.MaxBlobBytes)
        {
            throw new InvalidDataException($"Payload exceeds configured MaxBlobBytes ({options.MaxBlobBytes}).");
        }

        string sha256 = ComputeStreamOrBufferSha256(data, cancellationToken);
        string destination = GetBlobPath(sha256);
        EnsureSafeStorePath(destination);

        if (File.Exists(destination))
        {
            AssertExistingBlobMatches(destination, sha256, data.Length, cancellationToken);
            return (sha256, data.Length);
        }

        string shardDir = Path.GetDirectoryName(destination)!;
        EnsureSafeStorePath(shardDir);
        Directory.CreateDirectory(shardDir);
        EnsureSafeStorePath(shardDir);

        string tempPath = destination + ".tmp." + Guid.NewGuid().ToString("N");
        try
        {
            EnsureSafeStorePath(tempPath);
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.Delete))
            {
                stream.Write(data.Span);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            EnsureSafeStorePath(destination);
            try
            {
                File.Move(tempPath, destination, overwrite: false);
            }
            catch (IOException) when (File.Exists(destination))
            {
                AssertExistingBlobMatches(destination, sha256, data.Length, cancellationToken);
            }
        }
        finally
        {
            TryDeleteStoreTempFile(tempPath);
        }

        return (sha256, data.Length);
    }

    private (string Sha256, long ByteLength) StoreBlobFromFile(
        string sourceFilePath,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string fullSource = Path.GetFullPath(sourceFilePath);
        RejectReparseAncestors(fullSource);

        string stagingDir = GetStagingDirectory();
        EnsureSafeStorePath(stagingDir);
        Directory.CreateDirectory(stagingDir);
        EnsureSafeStorePath(stagingDir);

        string stagedPath = Path.Combine(stagingDir, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            string sha256;
            long byteLength;

            using (var input = new FileStream(fullSource, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                if (input.Length > options.MaxBlobBytes)
                {
                    throw new InvalidDataException($"Input file exceeds configured MaxBlobBytes ({options.MaxBlobBytes}).");
                }

                if (options.ComputeSha256 is not null)
                {
                    sha256 = InvokeCustomHasher(input, cancellationToken);
                    byteLength = input.Length;
                    string fastDest = GetBlobPath(sha256);
                    EnsureSafeStorePath(fastDest);
                    if (File.Exists(fastDest))
                    {
                        RejectReparseAncestors(fullSource);
                        AssertExistingBlobMatches(fastDest, sha256, byteLength, cancellationToken);
                        return (sha256, byteLength);
                    }

                    input.Position = 0;
                    EnsureSafeStorePath(stagedPath);
                    using var output = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.Delete);
                    string verifiedCopyHash = HashAndCopyStream(input, output, options.MaxBlobBytes, cancellationToken);
                    if (!StringComparer.Ordinal.Equals(verifiedCopyHash, sha256) || output.Length != byteLength)
                    {
                        throw new InvalidDataException("Input file changed while staging into content-addressed storage.");
                    }

                    output.Flush(flushToDisk: true);
                }
                else
                {
                    EnsureSafeStorePath(stagedPath);
                    using var output = new FileStream(stagedPath, FileMode.CreateNew, FileAccess.Write, FileShare.Delete);
                    sha256 = HashAndCopyStream(input, output, options.MaxBlobBytes, cancellationToken);
                    byteLength = output.Length;
                    output.Flush(flushToDisk: true);
                }
            }

            RejectReparseAncestors(fullSource);
            cancellationToken.ThrowIfCancellationRequested();

            string destination = GetBlobPath(sha256);
            EnsureSafeStorePath(destination);
            if (File.Exists(destination))
            {
                AssertExistingBlobMatches(destination, sha256, byteLength, cancellationToken);
                return (sha256, byteLength);
            }

            string shardDir = Path.GetDirectoryName(destination)!;
            EnsureSafeStorePath(shardDir);
            Directory.CreateDirectory(shardDir);
            EnsureSafeStorePath(shardDir);

            try
            {
                File.Move(stagedPath, destination, overwrite: false);
            }
            catch (IOException) when (File.Exists(destination))
            {
                AssertExistingBlobMatches(destination, sha256, byteLength, cancellationToken);
            }

            return (sha256, byteLength);
        }
        finally
        {
            TryDeleteStoreTempFile(stagedPath);
        }
    }

    private (string Sha256, long ByteLength) VerifyExistingBlobReference(
        string blobSha256,
        long expectedLength,
        CancellationToken cancellationToken)
    {
        if (!VerifyBlobIntegrityCore(blobSha256, expectedLength, verifiedBlobs: null, cancellationToken))
        {
            throw new InvalidDataException(
                $"Referenced existing blob '{blobSha256}' is missing or failed integrity verification.");
        }

        return (blobSha256, expectedLength);
    }

    private void AssertExistingBlobMatches(
        string path,
        string expectedSha256,
        long expectedLength,
        CancellationToken cancellationToken)
    {
        if (!VerifyBlobIntegrityCore(expectedSha256, expectedLength, verifiedBlobs: null, cancellationToken))
        {
            throw new InvalidDataException(
                $"Existing content-addressed object '{expectedSha256}' at '{Path.GetFileName(path)}' failed integrity verification and will not be silently overwritten.");
        }
    }

    private bool VerifyBlobIntegrityCore(
        string blobSha256,
        long? expectedLength,
        HashSet<string>? verifiedBlobs,
        CancellationToken cancellationToken)
    {
        if (!HistoryValidation.IsCanonicalSha256(blobSha256))
        {
            return false;
        }

        string path = GetBlobPath(blobSha256);
        try
        {
            EnsureSafeStorePath(path);
            if (!File.Exists(path))
            {
                return false;
            }

            if (verifiedBlobs is not null && verifiedBlobs.Contains(blobSha256))
            {
                if (!expectedLength.HasValue)
                {
                    return true;
                }

                return new FileInfo(path).Length == expectedLength.Value;
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length > options.MaxBlobBytes)
            {
                return false;
            }

            if (expectedLength.HasValue && stream.Length != expectedLength.Value)
            {
                return false;
            }

            string actualHash = options.ComputeSha256 is not null
                ? InvokeCustomHasher(stream, cancellationToken)
                : HashAndCopyStream(stream, destination: null, options.MaxBlobBytes, cancellationToken);

            EnsureSafeStorePath(path);
            bool matches = StringComparer.Ordinal.Equals(actualHash, blobSha256);
            if (matches)
            {
                verifiedBlobs?.Add(blobSha256);
            }

            return matches;
        }
        catch (Exception ex) when (IsRecoverableCorruptionException(ex))
        {
            return false;
        }
    }

    private bool VerifyCheckpointIntegrityCore(
        CheckpointId id,
        HashSet<string>? verifiedBlobs,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return TryLoadAndVerifyCheckpoint(id, verifiedBlobs, out _);
    }

    private bool TryLoadAndVerifyCheckpoint(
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
            if (!VerifyBlobIntegrityCore(entry.BlobSha256, entry.ByteLength, verifiedBlobs, CancellationToken.None))
            {
                manifest = null;
                return false;
            }
        }

        return true;
    }

    private bool TryReadManifestWithoutBlobCheck(CheckpointId id, out CheckpointManifest? manifest)
    {
        manifest = null;
        if (id.IsEmpty)
        {
            return false;
        }

        string path = GetCheckpointPath(id);
        try
        {
            EnsureSafeStorePath(path);
            if (!File.Exists(path))
            {
                return false;
            }

            byte[] bytes = ReadBoundedBytes(path, options.MaxManifestBytes);
            var doc = JsonSerializer.Deserialize<CheckpointDocument>(bytes, JsonOptions);
            if (doc is null
                || doc.SchemaVersion != CheckpointManifest.CurrentSchemaVersion
                || doc.Id is null
                || doc.BranchName is null
                || doc.Message is null
                || doc.ParentIds is null
                || doc.Entries is null
                || doc.Metadata is null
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
                if (item is null || item.Key is null || item.BlobSha256 is null || item.Attributes is null)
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
        catch (Exception ex) when (IsRecoverableCorruptionException(ex))
        {
            manifest = null;
            return false;
        }
    }

    private bool TryLoadIndexDocument(string path, out StoreIndexDocument? document, out string? error)
    {
        document = null;
        error = null;
        try
        {
            EnsureSafeStorePath(path);
            byte[] bytes = ReadBoundedBytes(path, options.MaxIndexBytes);
            return TryParseIndexDocument(bytes, out document, out error);
        }
        catch (Exception ex) when (IsRecoverableCorruptionException(ex))
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool TryParseIndexDocument(byte[] bytes, out StoreIndexDocument? document, out string? error)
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
        catch (Exception ex) when (IsRecoverableCorruptionException(ex))
        {
            error = ex.Message;
            return false;
        }
    }

    private IndexFileStamp ReadPrimaryIndexStamp(out byte[]? primaryBytes)
    {
        primaryBytes = null;
        string primaryIndexPath = Path.Combine(RootDirectory, PrimaryIndexFileName);
        EnsureSafeStorePath(primaryIndexPath);
        if (!File.Exists(primaryIndexPath))
        {
            return IndexFileStamp.Missing;
        }

        try
        {
            primaryBytes = ReadBoundedBytes(primaryIndexPath, options.MaxIndexBytes);
            return ComputeIndexStamp(primaryBytes);
        }
        catch (Exception ex) when (IsRecoverableCorruptionException(ex))
        {
            primaryBytes = null;
            return IndexFileStamp.Unreadable;
        }
    }

    private static IndexFileStamp ComputeIndexStamp(byte[] bytes)
        => new(true, true, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)));

    private static bool IsValidUtcTicks(long ticks)
        => ticks >= DateTimeOffset.MinValue.Ticks && ticks <= DateTimeOffset.MaxValue.Ticks;

    private void PersistIndexLocked(
        string newActiveBranch,
        long newNextSequence,
        IReadOnlyDictionary<string, HistoryBranch> newBranches,
        IReadOnlyDictionary<CheckpointId, CheckpointId[]> newParents,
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

        string primaryPath = Path.Combine(RootDirectory, PrimaryIndexFileName);
        string backupPath = Path.Combine(RootDirectory, BackupIndexFileName);

        var currentDiskStamp = ReadPrimaryIndexStamp(out byte[]? existingPrimary);
        if (currentDiskStamp != lastSyncedIndexStamp)
        {
            throw new IOException(
                "History store index changed on disk while preparing commit; refusing to overwrite concurrent update.");
        }

        // Preserve the last known valid primary index atomically as backup before replacing it.
        if (existingPrimary is not null && TryParseIndexDocument(existingPrimary, out _, out _))
        {
            WriteFileAtomically(backupPath, existingPrimary, overwrite: true, cancellationToken);
        }

        WriteFileAtomically(primaryPath, indexBytes, overwrite: true, cancellationToken);
        lastSyncedIndexStamp = ComputeIndexStamp(indexBytes);
    }

    private CheckpointManifest EnsureCheckpointLoadedCore(CheckpointId id)
    {
        if (checkpoints.TryGetValue(id, out var existing))
        {
            return existing;
        }

        if (!TryLoadAndVerifyCheckpoint(id, verifiedBlobs: null, out var loaded))
        {
            throw new KeyNotFoundException($"Checkpoint '{id}' does not exist or failed integrity verification.");
        }

        checkpoints[id] = loaded!;
        checkpointParents[id] = loaded!.ParentIds.ToArray();
        return loaded;
    }

    private IReadOnlyList<CheckpointManifest> GetHistoryChainCore(CheckpointId fromCheckpointId)
    {
        var visited = new Dictionary<CheckpointId, CheckpointManifest>();
        var queue = new Queue<CheckpointId>();
        queue.Enqueue(fromCheckpointId);

        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            if (visited.ContainsKey(id))
            {
                continue;
            }

            var manifest = EnsureCheckpointLoadedCore(id);
            visited[id] = manifest;
            foreach (var parentId in manifest.ParentIds)
            {
                if (!visited.ContainsKey(parentId))
                {
                    queue.Enqueue(parentId);
                }
            }
        }

        return visited.Values
            .OrderByDescending(static m => m.Sequence)
            .ThenBy(static m => m.Id)
            .ToArray();
    }

    private Dictionary<CheckpointId, int> CollectAncestorDistancesCore(CheckpointId startId)
    {
        var distances = new Dictionary<CheckpointId, int>();
        var queue = new Queue<(CheckpointId Id, int Distance)>();
        EnsureCheckpointLoadedCore(startId);
        distances[startId] = 0;
        queue.Enqueue((startId, 0));

        while (queue.Count > 0)
        {
            var (id, distance) = queue.Dequeue();
            var manifest = EnsureCheckpointLoadedCore(id);
            foreach (var parentId in manifest.ParentIds)
            {
                if (distances.ContainsKey(parentId))
                {
                    continue;
                }

                if (TryGetCheckpointLoadedOrDiskCore(parentId, out _))
                {
                    distances[parentId] = distance + 1;
                    queue.Enqueue((parentId, distance + 1));
                }
            }
        }

        return distances;
    }

    private bool TryGetCheckpointLoadedOrDiskCore(CheckpointId id, out CheckpointManifest? manifest)
    {
        if (checkpoints.TryGetValue(id, out manifest))
        {
            return true;
        }

        if (TryLoadAndVerifyCheckpoint(id, verifiedBlobs: null, out manifest))
        {
            checkpoints[id] = manifest!;
            checkpointParents[id] = manifest!.ParentIds.ToArray();
            return true;
        }

        manifest = null;
        return false;
    }

    private string ComputeStreamOrBufferSha256(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (options.ComputeSha256 is not null)
        {
            using var ms = new MemoryStream(data.ToArray(), writable: false);
            return InvokeCustomHasher(ms, cancellationToken);
        }

        return Convert.ToHexStringLower(SHA256.HashData(data.Span));
    }

    private string InvokeCustomHasher(Stream stream, CancellationToken cancellationToken)
    {
        string digest = options.ComputeSha256!(stream, cancellationToken);
        if (!HistoryValidation.IsCanonicalSha256(digest))
        {
            throw new InvalidDataException("Configured ComputeSha256 delegate returned a non-canonical SHA-256 digest.");
        }

        return digest;
    }

    private static string HashAndCopyStream(
        Stream source,
        Stream? destination,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[StreamBufferSize];
        long total = 0;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int read = source.Read(buffer, 0, buffer.Length);
            if (read == 0)
            {
                break;
            }

            if (total > maxBytes - read)
            {
                throw new InvalidDataException($"Stream payload exceeded configured limit of {maxBytes} bytes.");
            }

            total += read;
            hasher.AppendData(buffer, 0, read);
            destination?.Write(buffer, 0, read);
        }

        return Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    private void WriteFileAtomically(
        string destinationPath,
        byte[] content,
        bool overwrite,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureSafeStorePath(destinationPath);

        string parent = Path.GetDirectoryName(destinationPath)!;
        EnsureSafeStorePath(parent);
        Directory.CreateDirectory(parent);
        EnsureSafeStorePath(parent);

        string tempPath = destinationPath + ".tmp." + Guid.NewGuid().ToString("N");
        try
        {
            EnsureSafeStorePath(tempPath);
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.Delete))
            {
                stream.Write(content, 0, content.Length);
                stream.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            EnsureSafeStorePath(destinationPath);
            File.Move(tempPath, destinationPath, overwrite);
        }
        finally
        {
            TryDeleteStoreTempFile(tempPath);
        }
    }

    private byte[] ReadBoundedBytes(string path, int maxBytes)
    {
        EnsureSafeStorePath(path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > maxBytes)
        {
            throw new InvalidDataException($"File exceeds maximum allowed size of {maxBytes} bytes.");
        }

        using var output = new MemoryStream((int)stream.Length);
        byte[] buffer = new byte[Math.Min(StreamBufferSize, Math.Max(4096, maxBytes))];
        while (true)
        {
            int remaining = maxBytes - (int)output.Length + 1;
            int toRead = Math.Min(buffer.Length, remaining);
            int read = stream.Read(buffer, 0, toRead);
            if (read == 0)
            {
                break;
            }

            if (output.Length + read > maxBytes)
            {
                throw new InvalidDataException($"File grew beyond maximum allowed size of {maxBytes} bytes.");
            }

            output.Write(buffer, 0, read);
        }

        EnsureSafeStorePath(path);
        return output.ToArray();
    }

    private FileStream AcquireStoreLock(CancellationToken cancellationToken)
    {
        EnsureStoreDirectoriesSafe();
        string lockPath = Path.Combine(RootDirectory, StoreLockFileName);
        long startTimestamp = Stopwatch.GetTimestamp();

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureSafeStorePath(lockPath);
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when (IsLockContentionException(ex))
            {
                TimeSpan elapsed = Stopwatch.GetElapsedTime(startTimestamp);
                if (elapsed >= options.LockTimeout)
                {
                    throw new TimeoutException(
                        $"Timed out after {options.LockTimeout} waiting to acquire history store lock.");
                }

                TimeSpan remaining = options.LockTimeout - elapsed;
                int delayMs = (int)Math.Min(15, Math.Max(1, remaining.TotalMilliseconds));
                if (cancellationToken.CanBeCanceled)
                {
                    if (cancellationToken.WaitHandle.WaitOne(delayMs))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }
                }
                else
                {
                    Thread.Sleep(delayMs);
                }
            }
        }
    }

    private static bool IsLockContentionException(IOException ex)
        => !ex.Data.Contains(ReparsePointMarkerKey)
            && (ex.HResult & 0xffff) is 11 or 32 or 33 or 35;

    private void EnsureStoreDirectoriesSafe()
    {
        EnsureSafeStorePath(RootDirectory);
        Directory.CreateDirectory(RootDirectory);
        EnsureSafeStorePath(RootDirectory);

        string objectsDir = Path.Combine(RootDirectory, ObjectsDirName);
        EnsureSafeStorePath(objectsDir);
        Directory.CreateDirectory(objectsDir);
        EnsureSafeStorePath(objectsDir);

        string sha256Dir = GetSha256ObjectsDirectory();
        EnsureSafeStorePath(sha256Dir);
        Directory.CreateDirectory(sha256Dir);
        EnsureSafeStorePath(sha256Dir);

        string checkpointsDir = GetCheckpointsDirectory();
        EnsureSafeStorePath(checkpointsDir);
        Directory.CreateDirectory(checkpointsDir);
        EnsureSafeStorePath(checkpointsDir);
    }

    private void EnsureSafeStorePath(string path)
    {
        string full = Path.GetFullPath(path);
        string prefix = Path.EndsInDirectorySeparator(RootDirectory)
            ? RootDirectory
            : RootDirectory + Path.DirectorySeparatorChar;

        if (!full.Equals(RootDirectory, PathComparison) && !full.StartsWith(prefix, PathComparison))
        {
            throw new IOException("History store path escapes its configured root directory.");
        }

        RejectReparseAncestors(full);
    }

    private static void RejectReparseAncestors(string fullPath)
    {
        for (string? current = fullPath; current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0
                    || AdditionalReparsePointDetector.Value?.Invoke(current) == true)
                {
                    var exception = new IOException("History store refuses to follow symbolic links, junctions, or reparse points.");
                    exception.Data[ReparsePointMarkerKey] = true;
                    throw exception;
                }
            }
            catch (FileNotFoundException)
            {
            }
            catch (DirectoryNotFoundException)
            {
            }
        }
    }

    private void TryDeleteStoreTempFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                EnsureSafeStorePath(path);
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private string GetSha256ObjectsDirectory() => Path.Combine(RootDirectory, ObjectsDirName, Sha256DirName);

    private string GetStagingDirectory() => Path.Combine(RootDirectory, ObjectsDirName, Sha256DirName, StagingDirName);

    private string GetCheckpointsDirectory() => Path.Combine(RootDirectory, CheckpointsDirName);

    private string GetBlobPath(string sha256)
        => Path.Combine(RootDirectory, ObjectsDirName, Sha256DirName, sha256[..2], sha256);

    private string GetCheckpointPath(CheckpointId id)
        => Path.Combine(RootDirectory, CheckpointsDirName, id.Value + ".json");

    private DateTimeOffset GetUtcNow() => (options.UtcNow?.Invoke() ?? DateTimeOffset.UtcNow).ToUniversalTime();

    private static ProjectHistoryStoreOptions ValidateOptions(ProjectHistoryStoreOptions options)
    {
        if (options.MaxBlobBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxBlobBytes must be positive.");
        }

        if (options.MaxManifestBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxManifestBytes must be positive.");
        }

        if (options.MaxIndexBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MaxIndexBytes must be positive.");
        }

        if (options.LockTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "LockTimeout must be positive.");
        }

        HistoryValidation.ValidateBranchName(options.DefaultBranchName);
        return options;
    }

    private static CheckpointId ComputeCheckpointId(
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
        return CheckpointId.Parse(Convert.ToHexStringLower(SHA256.HashData(payloadBytes)));
    }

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

    private static SortedDictionary<string, string> ToSortedMap(IReadOnlyDictionary<string, string> source)
    {
        var sorted = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in source)
        {
            sorted[key] = value;
        }

        return sorted;
    }

    private static bool IsRecoverableCorruptionException(Exception ex)
        => !ex.Data.Contains(ReparsePointMarkerKey)
            && ex is IOException
                or InvalidDataException
                or JsonException
                or FormatException
                or ArgumentException
                or UnauthorizedAccessException
                or NotSupportedException
                or OverflowException;

    private sealed class ReparsePointDetectorScope(Func<string, bool>? previous) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                AdditionalReparsePointDetector.Value = previous;
            }
        }
    }

    private sealed record StoreIndexDocument(
        int SchemaVersion,
        string ActiveBranch,
        long NextSequence,
        BranchDocument[] Branches,
        SortedDictionary<string, string[]> CheckpointParents);

    private sealed record BranchDocument(
        string Name,
        string Head,
        long CreatedUtcTicks,
        long UpdatedUtcTicks,
        string? Description);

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
        SortedDictionary<string, string> Metadata);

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
        SortedDictionary<string, string> Attributes);

    private readonly record struct IndexFileStamp(
        bool Exists,
        bool IsReadable,
        long ByteLength,
        string? ContentSha256)
    {
        public static readonly IndexFileStamp Missing = new(false, true, 0, null);
        public static readonly IndexFileStamp Unreadable = new(true, false, -1, null);
    }
}
