// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Application.History;

/// <summary>
/// Git-independent local content-addressed project history graph store.
/// Stores immutable deduplicated payloads under <c>objects/sha256/</c>, immutable self-hashed
/// checkpoint manifests under <c>checkpoints/</c>, and atomically committed branch indices with
/// reparse-point defense and automatic fallback to the last valid checkpoint on partial write or corruption.
/// Belongs to the MDA project history and asset safety subdomain (non-SDK contract; not part of the
/// single-character 1.0.0 SDK stability guarantee, scheduled for gradual extraction from Yukiori.Application under 3E).
/// </summary>
public sealed class ProjectHistoryStore
{
    private readonly object gate = new();
    private readonly ProjectHistoryStoreOptions options;
    private readonly HistoryStoreFileSystem fs;
    private readonly HistoryCasObjectStore cas;
    private readonly HistoryManifestAndIndexCodec codec;
    private Dictionary<string, HistoryBranch> branches = new(StringComparer.Ordinal);
    private Dictionary<CheckpointId, CheckpointManifest> checkpoints = [];
    private Dictionary<CheckpointId, CheckpointId[]> checkpointParents = [];
    private string activeBranchName;
    private long nextSequence = 1;
    private HistoryManifestAndIndexCodec.IndexFileStamp? lastSyncedIndexStamp;

    private ProjectHistoryStore(string rootDirectory, ProjectHistoryStoreOptions options)
    {
        this.options = options;
        fs = new HistoryStoreFileSystem(rootDirectory, options);
        cas = new HistoryCasObjectStore(fs, options);
        codec = new HistoryManifestAndIndexCodec(fs, cas, options);
        activeBranchName = options.DefaultBranchName;
        LastRecoveryReport = new HistoryRecoveryReport(false, activeBranchName, null, Array.Empty<string>());
    }

    public string RootDirectory => fs.RootDirectory;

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

            if (codec.TryLoadAndVerifyCheckpoint(id, verifiedBlobs: null, out manifest))
            {
                checkpoints[id] = manifest!;
                return true;
            }

            manifest = null;
            return false;
        }
    }

    /// <summary>Snapshots verified at load or added since, even if an ancestor was unavailable.
    /// This view does not imply a complete chain. See <see cref="LastRecoveryReport"/>.</summary>
    public IReadOnlyList<CheckpointManifest> ListLoadedCheckpoints()
    {
        lock (gate)
        {
            return checkpoints.Values.OrderByDescending(static c => c.Sequence).ThenBy(static c => c.Id).ToArray();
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
            using var storeLock = fs.AcquireStoreLock(cancellationToken);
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

            var resolvedEntries = cas.IngestEntries(inputList, cancellationToken);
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
            using var storeLock = fs.AcquireStoreLock(cancellationToken);
            SynchronizeWithDiskLocked(startFrom);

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

                if (!codec.TryLoadAndVerifyCheckpoint(startFrom.Value, verifiedBlobs: null, out var startManifest))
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

            codec.PersistIndex(activeBranchName, nextSequence, nextBranches, checkpointParents, ref lastSyncedIndexStamp, cancellationToken);
            branches[branchName] = created;
            return created;
        }
    }

    public HistoryBranch SwitchBranch(string branchName, CancellationToken cancellationToken = default)
    {
        HistoryValidation.ValidateBranchName(branchName);

        lock (gate)
        {
            using var storeLock = fs.AcquireStoreLock(cancellationToken);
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

            codec.PersistIndex(branchName, nextSequence, branches, checkpointParents, ref lastSyncedIndexStamp, cancellationToken);
            activeBranchName = branchName;
            return branch;
        }
    }

    public void DeleteBranch(string branchName, CancellationToken cancellationToken = default)
    {
        HistoryValidation.ValidateBranchName(branchName);

        lock (gate)
        {
            using var storeLock = fs.AcquireStoreLock(cancellationToken);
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

            codec.PersistIndex(activeBranchName, nextSequence, nextBranches, checkpointParents, ref lastSyncedIndexStamp, cancellationToken);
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
            using var storeLock = fs.AcquireStoreLock(cancellationToken);
            SynchronizeWithDiskLocked();

            string targetBranch = branchName ?? activeBranchName;
            HistoryValidation.ValidateBranchName(targetBranch);

            if (!branches.TryGetValue(targetBranch, out var existingBranch))
            {
                throw new KeyNotFoundException($"History branch '{targetBranch}' does not exist.");
            }

            if (!codec.TryLoadAndVerifyCheckpoint(targetCheckpointId, verifiedBlobs: null, out var targetManifest))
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
            using var storeLock = fs.AcquireStoreLock(cancellationToken);
            SynchronizeWithDiskLocked();

            string targetBranch = branchName ?? activeBranchName;
            HistoryValidation.ValidateBranchName(targetBranch);

            if (!branches.TryGetValue(targetBranch, out var existingBranch))
            {
                throw new KeyNotFoundException($"History branch '{targetBranch}' does not exist.");
            }

            if (!codec.TryLoadAndVerifyCheckpoint(existingBranch.Head, verifiedBlobs: null, out var currentHead))
            {
                throw new InvalidDataException($"Current head checkpoint '{existingBranch.Head}' failed integrity verification.");
            }

            if (!codec.TryLoadAndVerifyCheckpoint(sourceCheckpointId, verifiedBlobs: null, out var sourceManifest))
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
            var view = this;
            if (options.RequireUnchangedHistory)
            {
                using var storeLock = fs.AcquireStoreLock(CancellationToken.None);
                view = VerifyObservedHistoryLocked(repair: false, sourceId);
                if (!view.checkpoints.ContainsKey(targetId))
                    throw new HistoryViewChangedException();
            }

            var target = view.EnsureCheckpointLoadedCore(targetId);
            var source = view.EnsureCheckpointLoadedCore(sourceId);
            CheckpointId? baseId = view.FindLowestCommonAncestor(targetId, sourceId);
            CheckpointManifest? baseManifest = baseId.HasValue ? view.EnsureCheckpointLoadedCore(baseId.Value) : null;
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
            using var storeLock = fs.AcquireStoreLock(cancellationToken);
            SynchronizeWithDiskLocked(plan.SourceCheckpointId);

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
                if (!cas.VerifyBlobIntegrity(entry.BlobSha256, entry.ByteLength, verifiedBlobs, cancellationToken))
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
        => cas.ReadBlobBytes(blobSha256, cancellationToken);

    public void CopyBlobTo(string blobSha256, Stream destination, CancellationToken cancellationToken = default)
        => cas.CopyBlobTo(blobSha256, destination, cancellationToken);

    public bool VerifyBlobIntegrity(
        string blobSha256,
        long? expectedLength = null,
        CancellationToken cancellationToken = default)
        => cas.VerifyBlobIntegrity(blobSha256, expectedLength, verifiedBlobs: null, cancellationToken);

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
            fs.EnsureStoreDirectoriesSafe();

            var allCheckpoints = ListCheckpoints();
            long logicalReferencedBytes = 0;
            foreach (var checkpoint in allCheckpoints)
            {
                logicalReferencedBytes += checkpoint.LogicalTotalBytes;
            }

            (int uniqueBlobCount, long physicalBlobBytes) = cas.CollectPhysicalStats();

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
            using var storeLock = fs.AcquireStoreLock(cancellationToken);
            HistoryRecoveryReport report;
            if (options.RequireUnchangedHistory)
                report = VerifyObservedHistoryLocked(repair: true).LastRecoveryReport;
            else
                InitializeAndLoadLocked(out report);
            codec.PersistIndex(activeBranchName, nextSequence, branches, checkpointParents, ref lastSyncedIndexStamp, cancellationToken);
            LastRecoveryReport = report;
            return report;
        }
    }

    private void InitializeAndLoadWithLock(out HistoryRecoveryReport report)
    {
        using var storeLock = fs.AcquireStoreLock(CancellationToken.None);
        InitializeAndLoadLocked(out report);
    }

    // The caller holds both gate and the exclusive store lock through PersistIndex. Reuse the loader
    // on a separate view so a rejected write cannot silently rebase this instance on the next attempt.
    // Check the full index stamp as well as the recovered heads: a missing index can mean either
    // a new store or recovery from manifests, and a damaged blob need not change the index bytes.
    private ProjectHistoryStore VerifyObservedHistoryLocked(bool repair, CheckpointId? requiredParent = null)
    {
        var disk = new ProjectHistoryStore(RootDirectory, options);
        disk.InitializeAndLoadLocked(out var report);
        disk.LastRecoveryReport = report;
        if (LastRecoveryReport.HasIncompleteAncestry || report.HasIncompleteAncestry
            || (requiredParent is { } parent && !disk.checkpoints.ContainsKey(parent))
            || LastRecoveryReport.RecoveredFromFallback != repair || report.RecoveredFromFallback != repair
            || lastSyncedIndexStamp != disk.lastSyncedIndexStamp || nextSequence != disk.nextSequence
            || activeBranchName != disk.activeBranchName || branches.Count != disk.branches.Count
            || branches.Any(pair => !disk.branches.TryGetValue(pair.Key, out var actual) || actual != pair.Value))
            throw new HistoryViewChangedException();
        return disk;
    }

    private void SynchronizeWithDiskLocked(CheckpointId? requiredParent = null)
    {
        if (options.RequireUnchangedHistory)
        {
            VerifyObservedHistoryLocked(repair: false, requiredParent);
            return;
        }

        fs.EnsureStoreDirectoriesSafe();
        var currentStamp = codec.ReadPrimaryIndexStamp(out _);
        if (currentStamp != lastSyncedIndexStamp)
        {
            InitializeAndLoadLocked(out var syncReport);
            LastRecoveryReport = syncReport;
        }
    }

    private void InitializeAndLoadLocked(out HistoryRecoveryReport report)
    {
        // Mark sync stamp unreadable before loading so any mid-load failure (such as an unrecoverable
        // reparse-point IOException) forces the next write to reload from disk instead of trusting stale state.
        lastSyncedIndexStamp = null;

        fs.EnsureStoreDirectoriesSafe();

        var loadedBranches = new Dictionary<string, HistoryBranch>(StringComparer.Ordinal);
        var loadedCheckpoints = new Dictionary<CheckpointId, CheckpointManifest>();
        var loadedCheckpointParents = new Dictionary<CheckpointId, CheckpointId[]>();
        string loadedActiveBranchName = options.DefaultBranchName;
        long loadedNextSequence = 1;

        var warnings = new List<string>();
        bool recoveredFromFallback = false;

        fs.EnsureSafeStorePath(fs.BackupIndexPath);

        var primaryStamp = codec.ReadPrimaryIndexStamp(out byte[]? primaryBytes);
        HistoryManifestAndIndexCodec.StoreIndexDocument? primaryIndex = null;
        if (primaryBytes is not null &&
            !HistoryManifestAndIndexCodec.TryParseIndexDocument(primaryBytes, out primaryIndex, out string? primaryError))
        {
            recoveredFromFallback = true;
            warnings.Add($"Primary index '{HistoryStoreFileSystem.PrimaryIndexFileName}' is corrupted: {primaryError}");
        }

        // An intact primary must not require opening the backup. Consult it only if recovery needs it.
        var backup = new Lazy<(bool Exists, HistoryManifestAndIndexCodec.StoreIndexDocument? Index)>(
            () => codec.LoadBackupIfPresent(warnings));
        if (primaryBytes is null)
        {
            if (!backup.Value.Exists && !Directory.EnumerateFiles(fs.CheckpointsDirectory, "*.json").Any())
            {
                CommitLoadedStateLocked(loadedBranches, loadedCheckpoints, loadedCheckpointParents,
                    loadedActiveBranchName, loadedNextSequence, primaryStamp);
                report = new HistoryRecoveryReport(false, activeBranchName, null, Array.Empty<string>());
                return;
            }

            recoveredFromFallback = true;
            warnings.Add($"Primary index '{HistoryStoreFileSystem.PrimaryIndexFileName}' is missing; attempting fallback recovery.");
        }

        var verifiedBlobs = new HashSet<string>(StringComparer.Ordinal);
        HistoryManifestAndIndexCodec.StoreIndexDocument? chosenIndex = primaryIndex ?? backup.Value.Index;
        if (primaryIndex is null && chosenIndex is not null)
        {
            recoveredFromFallback = true;
            warnings.Add($"Fell back to backup index '{HistoryStoreFileSystem.BackupIndexFileName}'.");
        }

        Dictionary<CheckpointId, CheckpointManifest>? scannedCheckpoints = null;

        if (chosenIndex is not null)
        {
            loadedNextSequence = Math.Max(1, chosenIndex.NextSequence);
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

                    loadedCheckpointParents[childId] = parsedParents.ToArray();
                }
            }

            foreach (var branchDoc in chosenIndex.Branches)
            {
                var headId = CheckpointId.Parse(branchDoc.Head);
                if (codec.TryLoadForRecovery(headId, verifiedBlobs, out var headManifest))
                {
                    loadedCheckpoints[headId] = headManifest!;
                    loadedCheckpointParents[headId] = headManifest!.ParentIds.ToArray();
                    loadedBranches[branchDoc.Name] = new HistoryBranch(
                        branchDoc.Name,
                        headId,
                        new DateTimeOffset(branchDoc.CreatedUtcTicks, TimeSpan.Zero),
                        new DateTimeOffset(branchDoc.UpdatedUtcTicks, TimeSpan.Zero),
                        branchDoc.Description);
                    loadedNextSequence = Math.Max(loadedNextSequence, headManifest.Sequence + 1);
                    continue;
                }

                recoveredFromFallback = true;
                warnings.Add(
                    $"Branch '{branchDoc.Name}' head checkpoint '{headId.ShortId}' is damaged or missing intact blobs; searching for last valid checkpoint.");

                CheckpointManifest? fallbackManifest = FindFallbackCheckpointForBranch(
                    branchDoc.Name,
                    headId,
                    backup,
                    loadedCheckpointParents,
                    verifiedBlobs,
                    ref scannedCheckpoints);

                if (fallbackManifest is not null)
                {
                    loadedCheckpoints[fallbackManifest.Id] = fallbackManifest;
                    loadedCheckpointParents[fallbackManifest.Id] = fallbackManifest.ParentIds.ToArray();
                    loadedBranches[branchDoc.Name] = new HistoryBranch(
                        branchDoc.Name,
                        fallbackManifest.Id,
                        new DateTimeOffset(branchDoc.CreatedUtcTicks, TimeSpan.Zero),
                        fallbackManifest.CreatedUtc,
                        branchDoc.Description);
                    loadedNextSequence = Math.Max(loadedNextSequence, fallbackManifest.Sequence + 1);
                    warnings.Add(
                        $"Branch '{branchDoc.Name}' fell back to last valid checkpoint '{fallbackManifest.Id.ShortId}'.");
                }
                else
                {
                    warnings.Add($"Branch '{branchDoc.Name}' has no valid recoverable checkpoint and was omitted.");
                }
            }

            loadedActiveBranchName = SelectActiveBranch(chosenIndex.ActiveBranch, loadedBranches, loadedCheckpoints);
        }
        else
        {
            recoveredFromFallback = true;
            warnings.Add("Both primary and backup indices are unavailable; reconstructing branches from verified checkpoints.");
            scannedCheckpoints ??= codec.ScanAllValidCheckpoints(verifiedBlobs, warnings);

            foreach (var manifest in scannedCheckpoints.Values)
            {
                loadedCheckpoints[manifest.Id] = manifest;
                loadedCheckpointParents[manifest.Id] = manifest.ParentIds.ToArray();
                loadedNextSequence = Math.Max(loadedNextSequence, manifest.Sequence + 1);
            }

            foreach (var group in scannedCheckpoints.Values.GroupBy(static m => m.BranchName, StringComparer.Ordinal))
            {
                var ordered = group.OrderBy(static m => m.Sequence).ThenBy(static m => m.Id).ToArray();
                var earliest = ordered[0];
                var latest = ordered[^1];
                loadedBranches[group.Key] = new HistoryBranch(
                    group.Key,
                    latest.Id,
                    earliest.CreatedUtc,
                    latest.CreatedUtc);
            }

            loadedActiveBranchName = SelectActiveBranch(preferredBranchName: null, loadedBranches, loadedCheckpoints);
        }

        // Preload reachable valid ancestors into staging memory for fast DAG queries.
        bool complete = LoadAncestorsBestEffort(loadedCheckpoints, loadedCheckpointParents, verifiedBlobs, warnings);

        // Atomically commit the fully validated DAG and index stamp only after all reads/verifications succeed.
        CommitLoadedStateLocked(
            loadedBranches,
            loadedCheckpoints,
            loadedCheckpointParents,
            loadedActiveBranchName,
            loadedNextSequence,
            primaryStamp);

        CheckpointId? activeHead = branches.TryGetValue(activeBranchName, out var active)
            ? active.Head
            : null;

        report = new HistoryRecoveryReport(recoveredFromFallback, activeBranchName, activeHead, warnings)
        {
            HasIncompleteAncestry = !complete
        };
    }

    private void CommitLoadedStateLocked(
        Dictionary<string, HistoryBranch> loadedBranches,
        Dictionary<CheckpointId, CheckpointManifest> loadedCheckpoints,
        Dictionary<CheckpointId, CheckpointId[]> loadedCheckpointParents,
        string loadedActiveBranchName,
        long loadedNextSequence,
        HistoryManifestAndIndexCodec.IndexFileStamp committedStamp)
    {
        branches = loadedBranches;
        checkpoints = loadedCheckpoints;
        checkpointParents = loadedCheckpointParents;
        activeBranchName = loadedActiveBranchName;
        nextSequence = loadedNextSequence;
        lastSyncedIndexStamp = committedStamp;
    }

    private string SelectActiveBranch(
        string? preferredBranchName,
        Dictionary<string, HistoryBranch> candidateBranches,
        Dictionary<CheckpointId, CheckpointManifest> candidateCheckpoints)
    {
        if (preferredBranchName is not null && candidateBranches.ContainsKey(preferredBranchName))
        {
            return preferredBranchName;
        }

        if (candidateBranches.ContainsKey(options.DefaultBranchName))
        {
            return options.DefaultBranchName;
        }

        if (candidateBranches.Count > 0)
        {
            return candidateBranches.Values
                .OrderByDescending(b => candidateCheckpoints[b.Head].Sequence)
                .ThenBy(static b => b.Name, StringComparer.Ordinal)
                .First().Name;
        }

        return options.DefaultBranchName;
    }

    private CheckpointManifest? FindFallbackCheckpointForBranch(
        string branchName,
        CheckpointId damagedHead,
        Lazy<(bool Exists, HistoryManifestAndIndexCodec.StoreIndexDocument? Index)> backup,
        Dictionary<CheckpointId, CheckpointId[]> candidateCheckpointParents,
        HashSet<string> verifiedBlobs,
        ref Dictionary<CheckpointId, CheckpointManifest>? scannedCheckpoints)
    {
        // 1. Walk parent links recorded either in a syntactically readable manifest or in index.CheckpointParents.
        var visited = new HashSet<CheckpointId> { damagedHead };
        var queue = new Queue<CheckpointId>();

        foreach (var parentId in GetCandidateParentsForDamagedCheckpoint(damagedHead, candidateCheckpointParents))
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
            if (codec.TryLoadForRecovery(candidateId, verifiedBlobs, out var validManifest))
            {
                validAncestors.Add(validManifest!);
                continue;
            }

            foreach (var parentId in GetCandidateParentsForDamagedCheckpoint(candidateId, candidateCheckpointParents))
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
        if (backup.Value.Index is { } backupIndex)
        {
            var backupBranch = backupIndex.Branches.FirstOrDefault(
                b => StringComparer.Ordinal.Equals(b.Name, branchName));
            if (backupBranch is not null && CheckpointId.TryParse(backupBranch.Head, out var backupHead))
            {
                if (codec.TryLoadForRecovery(backupHead, verifiedBlobs, out var backupManifest))
                {
                    return backupManifest;
                }
            }
        }

        // 3. Last resort: scan all valid checkpoints on disk matching this branch name.
        scannedCheckpoints ??= codec.ScanAllValidCheckpoints(verifiedBlobs, warnings: null);
        return scannedCheckpoints.Values
            .Where(m => StringComparer.Ordinal.Equals(m.BranchName, branchName))
            .OrderByDescending(static m => m.Sequence)
            .ThenBy(static m => m.Id)
            .FirstOrDefault();
    }

    private IEnumerable<CheckpointId> GetCandidateParentsForDamagedCheckpoint(
        CheckpointId checkpointId,
        Dictionary<CheckpointId, CheckpointId[]> candidateCheckpointParents)
    {
        var results = new List<CheckpointId>();
        if (codec.TryReadManifestWithoutBlobCheck(checkpointId, out var manifest) && manifest is not null)
        {
            results.AddRange(manifest.ParentIds);
        }

        if (candidateCheckpointParents.TryGetValue(checkpointId, out var indexedParents))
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

    private bool LoadAncestorsBestEffort(
        Dictionary<CheckpointId, CheckpointManifest> targetCheckpoints,
        Dictionary<CheckpointId, CheckpointId[]> targetCheckpointParents,
        HashSet<string> verifiedBlobs,
        List<string> warnings)
    {
        bool complete = true;
        var visited = new HashSet<CheckpointId>();
        var queue = new Queue<CheckpointId>(targetCheckpoints.Keys);
        while (queue.TryDequeue(out var id))
        {
            if (!visited.Add(id)) continue;

            if (!targetCheckpoints.TryGetValue(id, out var manifest))
            {
                if (!codec.TryLoadAndVerifyCheckpoint(id, verifiedBlobs, out manifest))
                {
                    complete = false;
                    warnings.Add($"Ancestor '{id.ShortId}' is missing or damaged.");
                    // Index links can identify older candidates, never establish merge ancestry.
                    if (targetCheckpointParents.TryGetValue(id, out var candidates))
                        foreach (var candidate in candidates) queue.Enqueue(candidate);
                    continue;
                }

                targetCheckpoints[id] = manifest!;
            }

            targetCheckpointParents[id] = manifest!.ParentIds.ToArray();
            foreach (var parentId in manifest.ParentIds) queue.Enqueue(parentId);
        }
        return complete;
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

        var checkpointId = HistoryManifestAndIndexCodec.ComputeCheckpointId(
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

        string pending = codec.StageCheckpointManifest(manifest, cancellationToken);

        var updatedBranch = new HistoryBranch(branchName, checkpointId, branchCreatedUtc, utc, branchDescription);
        var nextBranches = new Dictionary<string, HistoryBranch>(branches, StringComparer.Ordinal)
        {
            [branchName] = updatedBranch,
        };
        var nextParents = new Dictionary<CheckpointId, CheckpointId[]>(checkpointParents)
        {
            [checkpointId] = parentIds,
        };

        codec.PersistIndex(activeBranchName, sequence + 1, nextBranches, nextParents, ref lastSyncedIndexStamp, cancellationToken);
        fs.TryDeleteStoreTempFile(pending);

        checkpoints[checkpointId] = manifest;
        checkpointParents[checkpointId] = parentIds;
        branches[branchName] = updatedBranch;
        nextSequence = sequence + 1;
        return manifest;
    }

    private bool VerifyCheckpointIntegrityCore(
        CheckpointId id,
        HashSet<string>? verifiedBlobs,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return codec.TryLoadAndVerifyCheckpoint(id, verifiedBlobs, out _);
    }

    private CheckpointManifest EnsureCheckpointLoadedCore(CheckpointId id)
    {
        if (checkpoints.TryGetValue(id, out var existing))
        {
            return existing;
        }

        if (!codec.TryLoadAndVerifyCheckpoint(id, verifiedBlobs: null, out var loaded))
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

        if (codec.TryLoadAndVerifyCheckpoint(id, verifiedBlobs: null, out manifest))
        {
            checkpoints[id] = manifest!;
            checkpointParents[id] = manifest!.ParentIds.ToArray();
            return true;
        }

        manifest = null;
        return false;
    }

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
}
