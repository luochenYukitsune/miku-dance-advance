// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;
using System.Text.Json;
using Yukiori.Application.Assets;

namespace Yukiori.Application.AssetCatalog;

/// <summary>
/// High-level local asset catalog engine orchestrating cross-project catalog roots, atomic snapshots,
/// content-addressed managed vault imports, incremental local-root indexing, querying, dependency graphing,
/// root-prefix migration, and cross-project multi-actor usage tracking.
/// Single-project / file-level drift detection and two-phase asset relocation are delegated to the 4D+4E
/// single sources of truth (<see cref="AssetChangeDetector"/> and <see cref="AssetRelocationPlanner"/>).
/// Belongs to the MDA project management and asset catalog subdomain (non-SDK contract; not part of the
/// single-character 1.0.0 SDK stability guarantee, scheduled for gradual extraction under 3E).
/// </summary>
public sealed class LocalAssetCatalogEngine
{
    public const string VaultDirectoryName = "vault";

    private readonly LocalFileSystemCatalogSource _localSource;

    public string CatalogDirectory { get; }
    public AssetCatalogLimits Limits { get; }
    public AssetCatalogSnapshotStore SnapshotStore { get; }
    public ManagedAssetVault Vault { get; }

    public LocalAssetCatalogEngine(
        string catalogDirectory,
        AssetCatalogLimits? limits = null,
        LocalFileSystemCatalogSource? localSource = null)
    {
        Limits = limits ?? AssetCatalogLimits.Default;
        Limits.Validate();

        CatalogDirectory = AssetCatalogFileSystem.NormalizeFullPath(catalogDirectory);
        SnapshotStore = new AssetCatalogSnapshotStore(CatalogDirectory, Limits);
        Vault = new ManagedAssetVault(Path.Combine(CatalogDirectory, VaultDirectoryName), Limits);
        _localSource = localSource ?? new LocalFileSystemCatalogSource();
    }

    /// <summary>Returns the current committed snapshot, or an empty snapshot if none has been committed yet.</summary>
    public AssetCatalogSnapshot LoadSnapshot() =>
        SnapshotStore.TryLoadCurrent() ?? AssetCatalogSnapshot.CreateEmpty();

    public AssetCatalogRecoveryResult RecoverPreviousSnapshot(CancellationToken cancellationToken = default) =>
        SnapshotStore.RecoverPreviousSnapshot(cancellationToken);

    public AssetCatalogRootRecord AddLocalRoot(
        string rootPath,
        string? displayName = null,
        string? rootId = null,
        IReadOnlyDictionary<string, JsonElement>? extensions = null,
        CancellationToken cancellationToken = default)
    {
        string canonical = AssetCatalogFileSystem.NormalizeFullPath(rootPath);
        if (Limits.RejectReparsePoints)
            AssetCatalogFileSystem.EnsureNoReparsePoints(canonical, fileAttributeReader: Limits.FileAttributeReader);

        string? explicitId = string.IsNullOrWhiteSpace(rootId) ? null : rootId.Trim();
        if (explicitId is not null && string.Equals(explicitId, ManagedAssetVault.VaultRootId, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"RootId '{explicitId}' is reserved for the managed asset vault.",
                nameof(rootId));
        }

        AssetCatalogSnapshot current = LoadSnapshot();
        AssetCatalogRootRecord? existing = current.Roots.FirstOrDefault(r =>
            string.Equals(r.RootPath, canonical, AssetCatalogFileSystem.PathComparison));
        if (existing is not null)
        {
            if (explicitId is not null && !string.Equals(existing.RootId, explicitId, StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    $"Root path '{canonical}' is already registered with rootId '{existing.RootId}' and cannot be re-registered with '{explicitId}'.",
                    nameof(rootId));
            }

            return existing;
        }

        string id = explicitId ?? Guid.NewGuid().ToString("N");
        if (current.Roots.Any(r => string.Equals(r.RootId, id, StringComparison.Ordinal)))
        {
            throw new ArgumentException(
                $"RootId '{id}' is already registered for another catalog root.",
                nameof(rootId));
        }

        string name = string.IsNullOrWhiteSpace(displayName)
            ? (Path.GetFileName(canonical) is { Length: > 0 } leaf ? leaf : canonical)
            : displayName.Trim();

        var newRoot = new AssetCatalogRootRecord
        {
            RootId = id,
            DisplayName = name,
            RootPath = canonical,
            SourceKind = AssetSourceKind.LocalFileSystem,
            IsOffline = !Directory.Exists(canonical),
            AddedAtUtc = DateTimeOffset.UtcNow,
            Extensions = extensions
        };

        var roots = current.Roots.Append(newRoot).OrderBy(r => r.RootId, StringComparer.Ordinal).ToArray();
        SnapshotStore.Commit(current with { Roots = roots, UpdatedAtUtc = DateTimeOffset.UtcNow },
            expectedRevision: current.Revision,
            cancellationToken: cancellationToken);

        return newRoot;
    }

    public LocalRootIndexResult ScanLocalRoot(
        string rootId,
        bool forceRehash = false,
        int ansiCodePage = 932,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootId);
        AssetCatalogSnapshot current = LoadSnapshot();
        AssetCatalogRootRecord root = current.Roots.FirstOrDefault(r => string.Equals(r.RootId, rootId, StringComparison.Ordinal))
            ?? throw new KeyNotFoundException($"Catalog root '{rootId}' is not registered.");

        LocalRootIndexResult result = _localSource.IndexRootIncrementally(
            current,
            root,
            forceRehash,
            new AssetSourceScanOptions { Limits = Limits, AnsiCodePage = ansiCodePage },
            cancellationToken);

        AssetCatalogCommitResult committed = SnapshotStore.Commit(
            result.Snapshot,
            expectedRevision: current.Revision,
            cancellationToken: cancellationToken);

        return result with { Snapshot = committed.Snapshot };
    }

    public ManagedVaultImportResult ImportToManagedVault(
        string sourceFilePath,
        ManagedVaultImportOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        AssetCatalogSnapshot current = LoadSnapshot();
        ManagedVaultImportResult imported = Vault.ImportFile(sourceFilePath, current.Assets, options, cancellationToken);

        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        var roots = current.Roots.Any(r => string.Equals(r.RootId, ManagedAssetVault.VaultRootId, StringComparison.Ordinal))
            ? current.Roots
            : current.Roots.Append(Vault.CreateRootRecord(nowUtc)).OrderBy(r => r.RootId, StringComparer.Ordinal).ToArray();

        var assets = new List<AssetRecord>(current.Assets.Count + 1);
        bool replaced = false;
        foreach (AssetRecord existing in current.Assets)
        {
            if (string.Equals(existing.AssetId, imported.Asset.AssetId, StringComparison.Ordinal))
            {
                assets.Add(imported.Asset);
                replaced = true;
            }
            else
            {
                assets.Add(existing);
            }
        }

        if (!replaced)
            assets.Add(imported.Asset);

        assets.Sort((a, b) =>
        {
            int rootCmp = StringComparer.Ordinal.Compare(a.RootId, b.RootId);
            if (rootCmp != 0) return rootCmp;
            int relCmp = StringComparer.Ordinal.Compare(a.RelativePath, b.RelativePath);
            if (relCmp != 0) return relCmp;
            return StringComparer.Ordinal.Compare(a.AssetId, b.AssetId);
        });

        SnapshotStore.Commit(
            current with { Roots = roots, Assets = assets, UpdatedAtUtc = nowUtc },
            expectedRevision: current.Revision,
            cancellationToken: cancellationToken);

        return imported;
    }

    public AssetRecord UpdateAssetTags(string assetId, IEnumerable<string> tags, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string> normalized = AssetCatalogQueryEngine.NormalizeTags(tags);
        return MutateAsset(assetId, a => a with { Tags = normalized, UpdatedAtUtc = DateTimeOffset.UtcNow }, cancellationToken);
    }

    public AssetRecord SetFavorite(string assetId, bool isFavorite, CancellationToken cancellationToken = default) =>
        MutateAsset(assetId, a => a with { IsFavorite = isFavorite, UpdatedAtUtc = DateTimeOffset.UtcNow }, cancellationToken);

    public AssetRecord SetCategory(string assetId, AssetCategory category, CancellationToken cancellationToken = default) =>
        MutateAsset(assetId, a => a with { Category = category, UpdatedAtUtc = DateTimeOffset.UtcNow }, cancellationToken);

    public AssetRecord SetDisplayName(string assetId, string displayName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(displayName))
            throw new ArgumentException("DisplayName must not be empty.", nameof(displayName));

        string trimmed = displayName.Trim();
        return MutateAsset(assetId, a => a with { DisplayName = trimmed, UpdatedAtUtc = DateTimeOffset.UtcNow }, cancellationToken);
    }

    public AssetCatalogQueryResult Query(AssetCatalogQuery? query = null) =>
        AssetCatalogQueryEngine.Execute(LoadSnapshot().Assets, query);

    public AssetDependencyGraph BuildDependencyGraph() =>
        AssetDependencyGraph.Build(LoadSnapshot());

    public DirectoryMigrationResult MigrateDirectory(
        string oldDirectoryPrefix,
        string newDirectoryPrefix,
        CancellationToken cancellationToken = default)
    {
        AssetCatalogSnapshot current = LoadSnapshot();
        DirectoryMigrationResult migrated = AssetDependencyGraph.MigrateDirectory(
            current,
            oldDirectoryPrefix,
            newDirectoryPrefix,
            Limits,
            cancellationToken);

        AssetCatalogCommitResult committed = SnapshotStore.Commit(
            migrated.UpdatedSnapshot,
            expectedRevision: current.Revision,
            cancellationToken: cancellationToken);

        return migrated with { UpdatedSnapshot = committed.Snapshot };
    }

    /// <summary>
    /// Projects the specified catalog assets into a canonical 4D+4E <see cref="ExternalAssetManifest"/>
    /// for interoperability with <see cref="AssetChangeDetector"/> and <see cref="AssetRelocationPlanner"/>.
    /// </summary>
    public (ExternalAssetManifest Manifest, IReadOnlyDictionary<StableAssetId, string> AssetIdsByStableId, IReadOnlyDictionary<string, StableAssetId> StableIdsByAssetId)
        BuildExternalAssetManifest(IEnumerable<string> assetIds)
        => BuildExternalAssetManifest(assetIds, LoadSnapshot());

    private static (ExternalAssetManifest Manifest, IReadOnlyDictionary<StableAssetId, string> AssetIdsByStableId, IReadOnlyDictionary<string, StableAssetId> StableIdsByAssetId)
        BuildExternalAssetManifest(IEnumerable<string> assetIds, AssetCatalogSnapshot current)
    {
        ArgumentNullException.ThrowIfNull(assetIds);
        var assetsById = current.Assets.ToDictionary(a => a.AssetId, StringComparer.Ordinal);

        var bindings = new List<ExternalAssetBinding>();
        var assetIdsByStable = new Dictionary<StableAssetId, string>();
        var stableIdsByAsset = new Dictionary<string, StableAssetId>(StringComparer.Ordinal);
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (string rawId in assetIds)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(rawId);
            if (!seenIds.Add(rawId))
                continue;

            if (!assetsById.TryGetValue(rawId, out AssetRecord? asset))
                throw new KeyNotFoundException($"Asset '{rawId}' does not exist in catalog.");

            StableAssetId stableId = ToStableAssetId(asset.AssetId);
            bindings.Add(new ExternalAssetBinding
            {
                AssetId = stableId,
                Kind = ToExternalAssetKind(asset.Kind),
                SourcePath = asset.FullPath,
                ExpectedFingerprint = asset.Digest,
                LogicalName = asset.DisplayName,
                ExpectedFileName = string.IsNullOrWhiteSpace(asset.FileName) ? Path.GetFileName(asset.FullPath) : asset.FileName,
                RecordedWriteUtc = asset.LastWriteTimeUtc,
                AllowLocalModification = false
            });
            assetIdsByStable[stableId] = asset.AssetId;
            stableIdsByAsset[asset.AssetId] = stableId;
        }

        ExternalAssetManifest manifest = ExternalAssetManifest.Create(bindings);
        return (manifest, assetIdsByStable, stableIdsByAsset);
    }

    /// <summary>
    /// Creates a two-phase relocation plan for one or more catalog assets by delegating directly to the
    /// 4D+4E <see cref="AssetRelocationPlanner"/> (read-only; never mutates the catalog snapshot).
    /// </summary>
    public CatalogRelocationPlanResult PlanAssetRelocation(
        IReadOnlyList<string> assetIds,
        AssetRelocationScanOptions scanOptions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(assetIds);
        ArgumentNullException.ThrowIfNull(scanOptions);

        AssetCatalogSnapshot snapshot = LoadSnapshot();
        (ExternalAssetManifest manifest, IReadOnlyDictionary<StableAssetId, string> assetIdsByStable, IReadOnlyDictionary<string, StableAssetId> stableIdsByAsset) =
            BuildExternalAssetManifest(assetIds, snapshot);

        AssetRelocationPlanner planner = CreateRelocationPlanner();
        AssetRelocationPlan plan = planner.CreatePlan(manifest, scanOptions, baseDirectory: null, cancellationToken);

        // The planner sees only selected bindings. Other catalog IDs still own their paths.
        var owners = snapshot.Assets.Where(a => !stableIdsByAsset.ContainsKey(a.AssetId))
            .ToLookup(a => a.FullPath, AssetCatalogFileSystem.PathComparer);
        plan = plan with
        {
            Entries = plan.Entries.Select(entry =>
                entry.ProposedPath is { } path && owners.Contains(path)
                    ? entry with
                    {
                        Status = AssetRelocationEntryStatus.Contested,
                        ProposedPath = null,
                        ProposedFingerprint = null,
                        ContendingAssetIds = owners[path].Select(a => ToStableAssetId(a.AssetId)).ToArray(),
                        DiagnosticMessage = "Target path belongs to an unselected catalog asset."
                    }
                    : entry).ToArray()
        };

        var normalizedRoots = new List<string>(scanOptions.SearchRoots.Count);
        foreach (string rawRoot in scanOptions.SearchRoots)
        {
            if (string.IsNullOrWhiteSpace(rawRoot))
                continue;
            try
            {
                normalizedRoots.Add(AssetCatalogFileSystem.NormalizeFullPath(rawRoot));
            }
            catch (Exception ex) when (ex is ArgumentException or AssetCatalogSecurityException)
            {
            }
        }

        return new CatalogRelocationPlanResult(plan, assetIdsByStable, stableIdsByAsset, normalizedRoots)
        {
            CatalogRevision = snapshot.Revision,
            CatalogSnapshotSha256 = snapshot.BaseSnapshotSha256
        };
    }

    /// <summary>
    /// Commits explicitly confirmed relocation decisions via the 4D+4E <see cref="AssetRelocationPlanner.Commit"/>
    /// (with commit-time anti-TOCTOU re-verification) and atomically updates the catalog snapshot's roots and
    /// asset paths when the 4D+4E commit succeeds. Preserves the catalog snapshot untouched on any failure.
    /// </summary>
    public CatalogRelocationCommitResult CommitAssetRelocation(
        CatalogRelocationPlanResult planResult,
        AssetRelocationConfirmation confirmation,
        AssetRelocationCommitOptions? commitOptions = null,
        CancellationToken cancellationToken = default) =>
        CommitRelocation(planResult, confirmation, commitOptions, verifySelection: false, cancellationToken);

    /// <summary>
    /// Relocate one library selection for immediate use. Unlike general path repair, this also
    /// requires known dependencies to match the original index before publishing the new path.
    /// </summary>
    public CatalogRelocationCommitResult CommitSelectionRelocation(
        CatalogRelocationPlanResult planResult,
        AssetRelocationConfirmation confirmation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(planResult);
        if (planResult.Plan.OriginalManifest.Bindings.Count != 1)
            throw new ArgumentException("Expected one selected library asset.", nameof(planResult));
        return CommitRelocation(planResult, confirmation, null, verifySelection: true, cancellationToken);
    }

    private CatalogRelocationCommitResult CommitRelocation(
        CatalogRelocationPlanResult planResult,
        AssetRelocationConfirmation confirmation,
        AssetRelocationCommitOptions? commitOptions,
        bool verifySelection,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(planResult);
        ArgumentNullException.ThrowIfNull(confirmation);

        AssetCatalogSnapshot current = LoadSnapshot();
        ExternalAssetManifest original = planResult.Plan.OriginalManifest;
        var byId = current.Assets.ToDictionary(asset => asset.AssetId, StringComparer.Ordinal);
        if (current.Revision != planResult.CatalogRevision || current.BaseSnapshotSha256 != planResult.CatalogSnapshotSha256 ||
            original.Bindings.Any(binding =>
            !planResult.AssetIdsByStableId.TryGetValue(binding.AssetId, out string? id) ||
            !byId.TryGetValue(id, out AssetRecord? asset) ||
            ToStableAssetId(id) != binding.AssetId ||
            !string.Equals(asset.FullPath, binding.SourcePath, AssetCatalogFileSystem.PathComparison) ||
            !asset.Digest.Matches(binding.ExpectedFingerprint)))
        {
            var rejected = new AssetRelocationCommitResult(false, AssetRelocationCommitFailureReason.PlanMismatch,
                original, [], [], "Catalog revision or asset binding changed. Plan and confirm relocation again.");
            return new CatalogRelocationCommitResult(rejected, current, []);
        }

        AssetRelocationPlanner planner = CreateRelocationPlanner();
        AssetRelocationCommitOptions effectiveCommitOptions = commitOptions ?? new AssetRelocationCommitOptions
        {
            StoreRelativePathsWhenUnderBaseDirectory = false
        };

        AssetRelocationCommitResult commitResult = planner.Commit(
            planResult.Plan,
            confirmation,
            effectiveCommitOptions,
            cancellationToken);

        if (!commitResult.Committed)
            return new CatalogRelocationCommitResult(commitResult, current, []);

        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        var updatedRootsList = new List<AssetCatalogRootRecord>(current.Roots);
        var updatedByAssetId = new Dictionary<string, AssetRecord>(StringComparer.Ordinal);
        var relocatedAssetIds = new List<string>(commitResult.AppliedAssetIds.Count);

        foreach (StableAssetId appliedStableId in commitResult.AppliedAssetIds)
        {
            if (!planResult.AssetIdsByStableId.TryGetValue(appliedStableId, out string? catalogAssetId))
                continue;

            ExternalAssetBinding updatedBinding = commitResult.ResultingManifest.FindById(appliedStableId)
                ?? throw new AssetCatalogIntegrityException($"Committed relocation manifest is missing binding for '{appliedStableId}'.");

            string resolvedFullPath = AssetCatalogFileSystem.NormalizeFullPath(updatedBinding.SourcePath);
            AssetCatalogRootRecord? matchingRoot = updatedRootsList
                .Where(r => r.SourceKind != AssetSourceKind.ManagedVault &&
                            AssetCatalogFileSystem.IsPathWithinRoot(r.RootPath, resolvedFullPath))
                .OrderByDescending(r => r.RootPath.Length)
                .FirstOrDefault();

            AssetCatalogRootRecord targetRoot;
            if (matchingRoot is not null)
            {
                targetRoot = matchingRoot;
            }
            else
            {
                string? containingSearchRoot = planResult.SearchRoots
                    .Where(rootDir => AssetCatalogFileSystem.IsPathWithinRoot(rootDir, resolvedFullPath))
                    .OrderByDescending(rootDir => rootDir.Length)
                    .FirstOrDefault();

                string newRootPath = containingSearchRoot
                    ?? Path.GetDirectoryName(resolvedFullPath)
                    ?? throw new AssetCatalogSecurityException("Cannot determine root directory for relocated asset.", resolvedFullPath);

                string leafName = Path.GetFileName(newRootPath);
                targetRoot = new AssetCatalogRootRecord
                {
                    RootId = Guid.NewGuid().ToString("N"),
                    DisplayName = string.IsNullOrEmpty(leafName) ? newRootPath : leafName,
                    RootPath = newRootPath,
                    SourceKind = AssetSourceKind.LocalFileSystem,
                    IsOffline = false,
                    AddedAtUtc = nowUtc
                };
                updatedRootsList.Add(targetRoot);
            }

            var source = byId[catalogAssetId];
            if (verifySelection)
                source = BindIndexedDependencies(current, source);
            var moved = AssetDependencyGraph.RelocateAsset(source, targetRoot, resolvedFullPath,
                updatedBinding.RecordedWriteUtc ?? nowUtc, nowUtc, Limits);
            if (verifySelection && moved.Dependencies.Any(d => d.ExpectedDigest.HasValue))
            {
                var check = VerifyBoundSelection(current with { Roots = updatedRootsList }, moved, cancellationToken);
                if (!check.IsHealthy)
                {
                    var rejected = new AssetRelocationCommitResult(false,
                        AssetRelocationCommitFailureReason.ToctouFingerprintMismatch,
                        original, [], [], "The relocated asset or its indexed dependencies could not be verified.");
                    return new CatalogRelocationCommitResult(rejected, current, []);
                }
            }
            updatedByAssetId[catalogAssetId] = moved;
            relocatedAssetIds.Add(catalogAssetId);
        }

        // Check final ownership, including manual decisions. A batch may swap paths, but
        // even a shared-target manifest cannot give two catalog records the same scan key.
        if (AssetDependencyGraph.HasOccupiedTarget(current, updatedByAssetId))
        {
            var rejected = new AssetRelocationCommitResult(false, AssetRelocationCommitFailureReason.TargetContested,
                original, [], [], "A relocation target already belongs to another catalog asset.");
            return new CatalogRelocationCommitResult(rejected, current, []);
        }

        updatedRootsList.Sort((a, b) => StringComparer.Ordinal.Compare(a.RootId, b.RootId));

        // An unmoved model can still reference a texture that is leaving its root.
        // Freeze that expectation before the old index entry disappears.
        var departing = relocatedAssetIds.Select(id => byId[id]).GroupBy(a => a.RootId)
            .ToDictionary(group => group.Key, group => IndexByPath(group));
        var updatedAssets = current.Assets.Select(a =>
        {
            if (updatedByAssetId.TryGetValue(a.AssetId, out var moved)) return moved;
            return departing.TryGetValue(a.RootId, out var index) ? BindIndexedDependencies(index, a) : a;
        }).ToList();
        updatedAssets.Sort((a, b) =>
        {
            int rootCmp = StringComparer.Ordinal.Compare(a.RootId, b.RootId);
            if (rootCmp != 0) return rootCmp;
            int relCmp = StringComparer.Ordinal.Compare(a.RelativePath, b.RelativePath);
            if (relCmp != 0) return relCmp;
            return StringComparer.Ordinal.Compare(a.AssetId, b.AssetId);
        });

        AssetCatalogCommitResult committedSnapshot = SnapshotStore.Commit(
            current with
            {
                Roots = updatedRootsList,
                Assets = updatedAssets,
                ProjectReferences = AssetDependencyGraph.RebindReferences(current, updatedByAssetId),
                UpdatedAtUtc = nowUtc
            },
            expectedRevision: current.Revision,
            cancellationToken: cancellationToken);

        return new CatalogRelocationCommitResult(commitResult, committedSnapshot.Snapshot, relocatedAssetIds)
        {
            // Restore the preceding contents only against this exact post-commit revision and hash.
            UndoSnapshot = committedSnapshot.Snapshot with
            {
                Roots = current.Roots,
                Assets = current.Assets,
                ProjectReferences = current.ProjectReferences
            }
        };
    }

    /// <summary>Undo the last confirmed catalog relocation without moving files or reverting later edits.</summary>
    public AssetCatalogSnapshot UndoAssetRelocation(
        CatalogRelocationCommitResult relocation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relocation);
        var snapshot = relocation.UndoSnapshot
            ?? throw new ArgumentException("A committed catalog relocation is required.", nameof(relocation));
        return SnapshotStore.Commit(snapshot with { UpdatedAtUtc = DateTimeOffset.UtcNow },
            expectedRevision: snapshot.Revision, cancellationToken: cancellationToken).Snapshot;
    }

    /// <summary>
    /// Registers a project actor slot's usage of a cataloged asset, capturing its current expected primary digest
    /// and (optionally) verified resolved dependency digests for cross-project multi-actor reuse and drift diagnosis.
    /// </summary>
    public ProjectAssetReferenceRecord RegisterProjectActorUsage(
        string projectId,
        string projectName,
        string actorSlotId,
        string actorDisplayName,
        string assetId,
        string? projectPath = null,
        bool captureDependencyDigests = true,
        IReadOnlyDictionary<string, JsonElement>? extensions = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectName);
        ArgumentException.ThrowIfNullOrWhiteSpace(actorSlotId);
        ArgumentException.ThrowIfNullOrWhiteSpace(actorDisplayName);
        ArgumentException.ThrowIfNullOrWhiteSpace(assetId);

        AssetCatalogSnapshot current = LoadSnapshot();
        AssetRecord asset = current.Assets.FirstOrDefault(a => string.Equals(a.AssetId, assetId, StringComparison.Ordinal))
            ?? throw new KeyNotFoundException($"Asset '{assetId}' does not exist in catalog.");

        Dictionary<string, AssetContentFingerprint>? depDigests = null;
        if (captureDependencyDigests)
        {
            string? assetRootPath = current.Roots
                .FirstOrDefault(r => string.Equals(r.RootId, asset.RootId, StringComparison.Ordinal))
                ?.RootPath;

            foreach (AssetDependencyRecord dep in asset.Dependencies)
            {
                if (dep.Status != AssetDependencyStatus.Resolved || string.IsNullOrWhiteSpace(dep.NormalizedRelativePath))
                    continue;

                AssetContentFingerprint? digest = dep.ExpectedDigest;
                if (!digest.HasValue && !string.IsNullOrWhiteSpace(dep.ResolvedFullPath) && File.Exists(dep.ResolvedFullPath))
                {
                    string? depStopAtRoot = assetRootPath is not null &&
                        AssetCatalogFileSystem.IsPathWithinRoot(assetRootPath, dep.ResolvedFullPath)
                        ? assetRootPath
                        : null;
                    (AssetContentFingerprint computed, _) = AssetCatalogFileSystem.ComputeFileDigestVerified(
                        dep.ResolvedFullPath,
                        Limits,
                        cancellationToken,
                        stopAtRoot: depStopAtRoot);
                    digest = computed;
                }

                if (digest.HasValue)
                {
                    depDigests ??= new Dictionary<string, AssetContentFingerprint>(StringComparer.Ordinal);
                    depDigests[dep.NormalizedRelativePath] = digest.Value;
                }
            }
        }

        var reference = new ProjectAssetReferenceRecord
        {
            ProjectId = projectId.Trim(),
            ProjectName = projectName.Trim(),
            ProjectPath = string.IsNullOrWhiteSpace(projectPath) ? null : AssetCatalogFileSystem.NormalizeFullPath(projectPath),
            ActorSlotId = actorSlotId.Trim(),
            ActorDisplayName = actorDisplayName.Trim(),
            AssetId = asset.AssetId,
            ExpectedDigest = asset.Digest,
            ExpectedDependencyDigests = depDigests,
            RegisteredAtUtc = DateTimeOffset.UtcNow,
            Extensions = extensions
        };

        var updatedRefs = new List<ProjectAssetReferenceRecord>(current.ProjectReferences.Count + 1);
        bool replaced = false;
        foreach (ProjectAssetReferenceRecord existing in current.ProjectReferences)
        {
            if (string.Equals(existing.ProjectId, reference.ProjectId, StringComparison.Ordinal) &&
                string.Equals(existing.ActorSlotId, reference.ActorSlotId, StringComparison.Ordinal))
            {
                updatedRefs.Add(reference);
                replaced = true;
            }
            else
            {
                updatedRefs.Add(existing);
            }
        }

        if (!replaced)
            updatedRefs.Add(reference);

        updatedRefs.Sort((a, b) =>
        {
            int projCmp = StringComparer.Ordinal.Compare(a.ProjectId, b.ProjectId);
            return projCmp != 0 ? projCmp : StringComparer.Ordinal.Compare(a.ActorSlotId, b.ActorSlotId);
        });

        SnapshotStore.Commit(
            current with { ProjectReferences = updatedRefs, UpdatedAtUtc = DateTimeOffset.UtcNow },
            expectedRevision: current.Revision,
            cancellationToken: cancellationToken);

        return reference;
    }

    public ProjectAssetUsageReport GetAssetUsageAcrossProjects(string assetId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetId);
        AssetCatalogSnapshot current = LoadSnapshot();

        ProjectAssetReferenceRecord[] refs = current.ProjectReferences
            .Where(r => string.Equals(r.AssetId, assetId, StringComparison.Ordinal))
            .OrderBy(r => r.ProjectId, StringComparer.Ordinal)
            .ThenBy(r => r.ActorSlotId, StringComparer.Ordinal)
            .ToArray();

        int distinctProjects = refs
            .Select(r => r.ProjectId)
            .Distinct(StringComparer.Ordinal)
            .Count();

        return new ProjectAssetUsageReport(assetId, distinctProjects, refs.Length, refs);
    }

    /// <summary>
    /// Verifies all registered actor-slot asset references for <paramref name="projectId"/> by delegating
    /// file-level drift detection to the 4D+4E <see cref="AssetChangeDetector"/> (deduplicating detection
    /// when multiple actor slots in the same project share the same physical file and expected fingerprint).
    /// </summary>
    public IReadOnlyList<CatalogProjectReferenceVerification> VerifyProjectReferences(
        string projectId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        AssetCatalogSnapshot current = LoadSnapshot();

        var rootsById = current.Roots.ToDictionary(r => r.RootId, StringComparer.Ordinal);
        var assetsById = current.Assets.ToDictionary(a => a.AssetId, StringComparer.Ordinal);
        AssetChangeDetector detector = CreateChangeDetector();
        var detectionCache = new Dictionary<(string Path, AssetContentFingerprint Expected), (AssetChangeDetectionResult? Result, bool SecurityRejected, string? Error)>(PathFingerprintKeyComparer.Instance);

        ProjectAssetReferenceRecord[] projectRefs = current.ProjectReferences
            .Where(r => string.Equals(r.ProjectId, projectId, StringComparison.Ordinal))
            .OrderBy(r => r.ActorSlotId, StringComparer.Ordinal)
            .ToArray();

        var results = new List<CatalogProjectReferenceVerification>(projectRefs.Length);
        foreach (ProjectAssetReferenceRecord reference in projectRefs)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!assetsById.TryGetValue(reference.AssetId, out AssetRecord? asset))
            {
                var missingResult = new AssetChangeDetectionResult(
                    ToStableAssetId(reference.AssetId),
                    ResolvedPath: string.Empty,
                    AssetChangeState.Missing,
                    reference.ExpectedDigest,
                    ObservedFingerprint: null,
                    IsSemanticallyEquivalent: false,
                    IsSameLengthHashMismatch: false,
                    DiagnosticMessage: $"Referenced catalog asset '{reference.AssetId}' is no longer present in the catalog.");
                results.Add(new CatalogProjectReferenceVerification(
                    reference.AssetId,
                    reference.ProjectId,
                    reference.ActorSlotId,
                    IsRootOffline: false,
                    IsSecurityRejected: false,
                    PrimaryResult: missingResult,
                    DependencyResults: [],
                    Diagnostic: missingResult.DiagnosticMessage));
                continue;
            }

            results.Add(VerifySingleReference(
                detector,
                asset,
                rootsById,
                reference.ProjectId,
                reference.ActorSlotId,
                reference.ExpectedDigest,
                reference.ExpectedDependencyDigests,
                detectionCache,
                cancellationToken));
        }

        return results;
    }

    /// <summary>
    /// Verifies a single catalog asset and its expected dependencies by delegating to the 4D+4E
    /// <see cref="AssetChangeDetector"/>.
    /// </summary>
    public CatalogProjectReferenceVerification VerifyAsset(string assetId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetId);
        AssetCatalogSnapshot current = LoadSnapshot();
        return VerifyAsset(current, FindAsset(current, assetId), cancellationToken);
    }

    /// <summary>Check a selection against one snapshot, including independently indexed dependency bytes.</summary>
    public (AssetRecord Asset, CatalogProjectReferenceVerification Verification) VerifySelection(
        string assetId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetId);
        var snapshot = LoadSnapshot();
        var asset = BindIndexedDependencies(snapshot, FindAsset(snapshot, assetId));
        return (asset, VerifyBoundSelection(snapshot, asset, cancellationToken));
    }

    private CatalogProjectReferenceVerification VerifyBoundSelection(
        AssetCatalogSnapshot snapshot, AssetRecord asset, CancellationToken cancellationToken)
    {
        var check = VerifyAsset(snapshot, asset, cancellationToken);
        if (!check.IsHealthy) return check;
        // A missing file can be reclassified as an optional built-in after a move.
        // Such a fallback cannot satisfy an already bound local file.
        var lost = asset.Dependencies.FirstOrDefault(d => d.ExpectedDigest.HasValue &&
            (d.Status != AssetDependencyStatus.Resolved || string.IsNullOrWhiteSpace(d.NormalizedRelativePath)));
        if (lost is null) return check;
        return check with
        {
            DependencyResults = [.. check.DependencyResults,
                new CatalogDependencyVerification(lost.RawReference, false, null, "Indexed dependency lost its file binding.")]
        };
    }

    private static bool NeedsDigest(AssetDependencyRecord d) =>
        d.Status is AssetDependencyStatus.Resolved or AssetDependencyStatus.Missing &&
        !d.ExpectedDigest.HasValue && d.ResolvedFullPath is not null;

    private static Dictionary<string, AssetContentFingerprint> IndexByPath(IEnumerable<AssetRecord> records) =>
        records.ToDictionary(a => a.FullPath, a => a.Digest, AssetCatalogFileSystem.PathComparer);

    private static AssetRecord BindIndexedDependencies(AssetCatalogSnapshot snapshot, AssetRecord asset) =>
        asset.Dependencies.Any(NeedsDigest)
            ? BindIndexedDependencies(IndexByPath(snapshot.Assets.Where(a => a.RootId == asset.RootId)), asset)
            : asset;

    private static AssetRecord BindIndexedDependencies(Dictionary<string, AssetContentFingerprint> indexed, AssetRecord asset)
    {
        AssetDependencyRecord[]? bound = null;
        for (int i = 0; i < asset.Dependencies.Count; i++)
        {
            var dependency = asset.Dependencies[i];
            if (!NeedsDigest(dependency) || !indexed.TryGetValue(dependency.ResolvedFullPath!, out var digest)) continue;
            bound ??= asset.Dependencies.ToArray();
            bound[i] = dependency with { ExpectedDigest = digest };
        }
        if (bound is null) return asset;
        return asset with { Dependencies = bound, Metadata = asset.Metadata with { Dependencies = bound } };
    }

    private static AssetRecord FindAsset(AssetCatalogSnapshot snapshot, string assetId) =>
        snapshot.Assets.FirstOrDefault(a => a.AssetId == assetId)
            ?? throw new KeyNotFoundException($"Asset '{assetId}' does not exist in catalog.");

    private CatalogProjectReferenceVerification VerifyAsset(
        AssetCatalogSnapshot current, AssetRecord asset, CancellationToken cancellationToken)
    {
        var rootsById = current.Roots.ToDictionary(r => r.RootId, StringComparer.Ordinal);
        Dictionary<string, AssetContentFingerprint>? depDigests = null;
        foreach (AssetDependencyRecord dep in asset.Dependencies)
        {
            if (dep.Status == AssetDependencyStatus.Resolved &&
                !string.IsNullOrWhiteSpace(dep.NormalizedRelativePath) &&
                dep.ExpectedDigest.HasValue)
            {
                depDigests ??= new Dictionary<string, AssetContentFingerprint>(StringComparer.Ordinal);
                depDigests[dep.NormalizedRelativePath] = dep.ExpectedDigest.Value;
            }
        }

        AssetChangeDetector detector = CreateChangeDetector();
        var detectionCache = new Dictionary<(string Path, AssetContentFingerprint Expected), (AssetChangeDetectionResult? Result, bool SecurityRejected, string? Error)>(PathFingerprintKeyComparer.Instance);
        CatalogProjectReferenceVerification verification = VerifySingleReference(detector, asset, rootsById, null, null, asset.Digest, depDigests, detectionCache, cancellationToken);
        if (!verification.IsHealthy)
            return verification;

        // Also verify existence & reparse-point safety of resolved dependencies lacking a captured ExpectedDigest.
        rootsById.TryGetValue(asset.RootId, out AssetCatalogRootRecord? assetRoot);
        var extraDepChecks = new List<CatalogDependencyVerification>(verification.DependencyResults);
        foreach (AssetDependencyRecord dep in asset.Dependencies)
        {
            if (dep.Status != AssetDependencyStatus.Resolved ||
                dep.ExpectedDigest.HasValue ||
                string.IsNullOrWhiteSpace(dep.ResolvedFullPath))
            {
                continue;
            }

            string relKey = dep.NormalizedRelativePath ?? dep.RawReference;
            string? depStopAtRoot = assetRoot is not null &&
                AssetCatalogFileSystem.IsPathWithinRoot(assetRoot.RootPath, dep.ResolvedFullPath)
                ? assetRoot.RootPath
                : null;
            try
            {
                if (Limits.RejectReparsePoints)
                    AssetCatalogFileSystem.EnsureNoReparsePoints(dep.ResolvedFullPath, depStopAtRoot, Limits.FileAttributeReader);

                if (!File.Exists(dep.ResolvedFullPath))
                {
                    var missingResult = new AssetChangeDetectionResult(
                        ToStableAssetId($"{asset.AssetId}|dep|{relKey}"),
                        dep.ResolvedFullPath,
                        AssetChangeState.Missing,
                        AssetContentFingerprint.CreateSha256(0, AssetCatalogFileSystem.ComputeBytesSha256Hex(ReadOnlySpan<byte>.Empty)),
                        ObservedFingerprint: null,
                        IsSemanticallyEquivalent: false,
                        IsSameLengthHashMismatch: false,
                        DiagnosticMessage: $"Resolved dependency '{relKey}' is missing on disk.");
                    extraDepChecks.Add(new CatalogDependencyVerification(relKey, IsSecurityRejected: false, missingResult, missingResult.DiagnosticMessage));
                    return verification with
                    {
                        DependencyResults = extraDepChecks,
                        Diagnostic = missingResult.DiagnosticMessage
                    };
                }
            }
            catch (AssetCatalogSecurityException secEx)
            {
                extraDepChecks.Add(new CatalogDependencyVerification(relKey, IsSecurityRejected: true, Result: null, secEx.Message));
                return verification with
                {
                    IsSecurityRejected = true,
                    DependencyResults = extraDepChecks,
                    Diagnostic = secEx.Message
                };
            }
        }

        return verification;
    }

    private CatalogProjectReferenceVerification VerifySingleReference(
        AssetChangeDetector detector,
        AssetRecord asset,
        Dictionary<string, AssetCatalogRootRecord> rootsById,
        string? projectId,
        string? actorSlotId,
        AssetContentFingerprint expectedPrimary,
        IReadOnlyDictionary<string, AssetContentFingerprint>? expectedDeps,
        Dictionary<(string Path, AssetContentFingerprint Expected), (AssetChangeDetectionResult? Result, bool SecurityRejected, string? Error)> detectionCache,
        CancellationToken cancellationToken)
    {
        if (rootsById.TryGetValue(asset.RootId, out AssetCatalogRootRecord? root) && !Directory.Exists(root.RootPath))
        {
            string msg = $"Asset root '{root.DisplayName}' is currently offline.";
            return new CatalogProjectReferenceVerification(
                asset.AssetId,
                projectId,
                actorSlotId,
                IsRootOffline: true,
                IsSecurityRejected: false,
                PrimaryResult: null,
                DependencyResults: [],
                Diagnostic: msg);
        }

        string? primaryBaseDir = root is not null &&
            AssetCatalogFileSystem.IsPathWithinRoot(root.RootPath, asset.FullPath)
            ? root.RootPath
            : null;

        StableAssetId stablePrimaryId = ToStableAssetId(asset.AssetId);
        (AssetChangeDetectionResult? primaryResult, bool primarySecurityRejected, string? primaryError) =
            DetectCached(detector, stablePrimaryId, ToExternalAssetKind(asset.Kind), asset.FullPath, asset.FileName, expectedPrimary, primaryBaseDir, detectionCache, cancellationToken);

        if (primarySecurityRejected || primaryResult is null || primaryResult.State != AssetChangeState.Unchanged)
        {
            return new CatalogProjectReferenceVerification(
                asset.AssetId,
                projectId,
                actorSlotId,
                IsRootOffline: false,
                IsSecurityRejected: primarySecurityRejected,
                PrimaryResult: primaryResult,
                DependencyResults: [],
                Diagnostic: primaryError ?? primaryResult?.DiagnosticMessage);
        }

        var depVerifications = new List<CatalogDependencyVerification>();
        foreach (var dependency in asset.Dependencies)
        {
            bool rejected = dependency.Status is AssetDependencyStatus.SecurityRejected or AssetDependencyStatus.OutOfRootRejected;
            if (rejected || (dependency.Status == AssetDependencyStatus.Missing &&
                (dependency.NormalizedRelativePath is null || expectedDeps?.ContainsKey(dependency.NormalizedRelativePath) != true)))
            {
                depVerifications.Add(new CatalogDependencyVerification(
                    dependency.NormalizedRelativePath ?? dependency.RawReference, rejected, null, dependency.Diagnostic));
            }
        }
        if (expectedDeps is { Count: > 0 })
        {
            var depLookup = asset.Dependencies
                .Where(d => !string.IsNullOrWhiteSpace(d.NormalizedRelativePath) && !string.IsNullOrWhiteSpace(d.ResolvedFullPath))
                .GroupBy(d => d.NormalizedRelativePath!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().ResolvedFullPath!, StringComparer.Ordinal);

            foreach (KeyValuePair<string, AssetContentFingerprint> expectedDep in expectedDeps.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                string depPath;
                string? depBaseDir = null;
                if (depLookup.TryGetValue(expectedDep.Key, out string? mapped))
                {
                    depPath = mapped;
                    if (root is not null && AssetCatalogFileSystem.IsPathWithinRoot(root.RootPath, depPath))
                        depBaseDir = root.RootPath;
                }
                else if (asset.StorageMode == AssetStorageMode.InPlace &&
                         rootsById.TryGetValue(asset.RootId, out AssetCatalogRootRecord? depRoot))
                {
                    if (!AssetCatalogFileSystem.TryResolveContainedPath(
                        depRoot.RootPath,
                        depRoot.RootPath,
                        expectedDep.Key,
                        Limits.RejectReparsePoints,
                        out string? resolvedFallback,
                        out _,
                        out string? rejectReason,
                        Limits.FileAttributeReader))
                    {
                        depVerifications.Add(new CatalogDependencyVerification(
                            expectedDep.Key,
                            IsSecurityRejected: true,
                            Result: null,
                            Diagnostic: rejectReason ?? $"Dependency '{expectedDep.Key}' failed root containment validation."));
                        continue;
                    }

                    depPath = resolvedFallback!;
                    depBaseDir = depRoot.RootPath;
                }
                else
                {
                    depPath = string.Empty;
                }

                if (string.IsNullOrEmpty(depPath))
                {
                    var missingDep = new AssetChangeDetectionResult(
                        ToStableAssetId($"{asset.AssetId}|dep|{expectedDep.Key}"),
                        ResolvedPath: string.Empty,
                        AssetChangeState.Missing,
                        expectedDep.Value,
                        ObservedFingerprint: null,
                        IsSemanticallyEquivalent: false,
                        IsSameLengthHashMismatch: false,
                        DiagnosticMessage: $"Dependency '{expectedDep.Key}' path could not be resolved.");
                    depVerifications.Add(new CatalogDependencyVerification(
                        expectedDep.Key,
                        IsSecurityRejected: false,
                        Result: missingDep,
                        Diagnostic: missingDep.DiagnosticMessage));
                    continue;
                }

                StableAssetId depStableId = ToStableAssetId($"{asset.AssetId}|dep|{expectedDep.Key}");
                (AssetChangeDetectionResult? depResult, bool depSecurityRejected, string? depError) =
                    DetectCached(detector, depStableId, ExternalAssetKind.Other, depPath, Path.GetFileName(depPath), expectedDep.Value, depBaseDir, detectionCache, cancellationToken);

                depVerifications.Add(new CatalogDependencyVerification(
                    expectedDep.Key,
                    IsSecurityRejected: depSecurityRejected,
                    Result: depResult,
                    Diagnostic: depError ?? depResult?.DiagnosticMessage));
            }
        }

        bool anyDepSecurity = depVerifications.Any(d => d.IsSecurityRejected);
        string? summaryDiag = depVerifications
            .FirstOrDefault(d => d.IsSecurityRejected || d.Result?.State != AssetChangeState.Unchanged)
            ?.Diagnostic;

        return new CatalogProjectReferenceVerification(
            asset.AssetId,
            projectId,
            actorSlotId,
            IsRootOffline: false,
            IsSecurityRejected: anyDepSecurity,
            PrimaryResult: primaryResult,
            DependencyResults: depVerifications,
            Diagnostic: summaryDiag);
    }

    private static (AssetChangeDetectionResult? Result, bool SecurityRejected, string? Error) DetectCached(
        AssetChangeDetector detector,
        StableAssetId stableId,
        ExternalAssetKind kind,
        string fullPath,
        string? fileName,
        AssetContentFingerprint expected,
        string? baseDirectory,
        Dictionary<(string Path, AssetContentFingerprint Expected), (AssetChangeDetectionResult? Result, bool SecurityRejected, string? Error)> cache,
        CancellationToken cancellationToken)
    {
        string canonicalPath;
        try
        {
            canonicalPath = AssetCatalogFileSystem.NormalizeFullPath(fullPath);
        }
        catch (Exception ex) when (ex is ArgumentException or AssetCatalogSecurityException)
        {
            return (null, true, ex.Message);
        }

        var key = (canonicalPath, expected);
        if (cache.TryGetValue(key, out var cached))
            return cached;

        (AssetChangeDetectionResult?, bool, string?) outcome;
        try
        {
            var binding = new ExternalAssetBinding
            {
                AssetId = stableId,
                Kind = kind,
                SourcePath = canonicalPath,
                ExpectedFingerprint = expected,
                ExpectedFileName = string.IsNullOrWhiteSpace(fileName) ? Path.GetFileName(canonicalPath) : fileName,
                AllowLocalModification = false
            };

            AssetChangeDetectionResult detected = detector.Detect(binding, baseDirectory, cancellationToken);
            outcome = (detected, false, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            outcome = (null, true, ex.Message);
        }

        cache[key] = outcome;
        return outcome;
    }

    private sealed class PathFingerprintKeyComparer : IEqualityComparer<(string Path, AssetContentFingerprint Expected)>
    {
        public static readonly PathFingerprintKeyComparer Instance = new();

        public bool Equals((string Path, AssetContentFingerprint Expected) x, (string Path, AssetContentFingerprint Expected) y) =>
            AssetCatalogFileSystem.PathComparer.Equals(x.Path, y.Path) && x.Expected == y.Expected;

        public int GetHashCode((string Path, AssetContentFingerprint Expected) obj) =>
            HashCode.Combine(AssetCatalogFileSystem.PathComparer.GetHashCode(obj.Path), obj.Expected.GetHashCode());
    }

    private AssetChangeDetector CreateChangeDetector() =>
        new(options: new AssetChangeDetectionOptions
        {
            MaxFileBytes = Limits.MaxAssetFileBytes,
            RejectReparsePoints = Limits.RejectReparsePoints,
            FileAttributeReader = Limits.FileAttributeReader
        });

    private AssetRelocationPlanner CreateRelocationPlanner() =>
        new(CreateChangeDetector());

    private static ExternalAssetKind ToExternalAssetKind(LocalAssetKind kind) => kind switch
    {
        LocalAssetKind.ModelPmx or LocalAssetKind.ModelPmd => ExternalAssetKind.Model,
        LocalAssetKind.MotionVmd => ExternalAssetKind.Motion,
        LocalAssetKind.PoseVpd => ExternalAssetKind.Pose,
        LocalAssetKind.Texture => ExternalAssetKind.Texture,
        LocalAssetKind.AccessoryX => ExternalAssetKind.Accessory,
        LocalAssetKind.Media => ExternalAssetKind.Audio,
        LocalAssetKind.EffectEmm or LocalAssetKind.EffectShader => ExternalAssetKind.Effect,
        _ => ExternalAssetKind.Other
    };

    private static StableAssetId ToStableAssetId(string catalogAssetId)
    {
        if (StableAssetId.TryParse(catalogAssetId, out StableAssetId parsed))
            return parsed;

        byte[] utf8 = Encoding.UTF8.GetBytes("yukiori-catalog-asset:" + catalogAssetId);
        string hex = AssetContentHasher.Compute(utf8).Digest;
        return new StableAssetId("cat:" + hex[..32]);
    }

    private AssetRecord MutateAsset(
        string assetId,
        Func<AssetRecord, AssetRecord> transform,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetId);
        AssetCatalogSnapshot current = LoadSnapshot();

        var updatedAssets = new List<AssetRecord>(current.Assets.Count);
        AssetRecord? updatedTarget = null;

        foreach (AssetRecord asset in current.Assets)
        {
            if (string.Equals(asset.AssetId, assetId, StringComparison.Ordinal))
            {
                updatedTarget = transform(asset);
                updatedAssets.Add(updatedTarget);
            }
            else
            {
                updatedAssets.Add(asset);
            }
        }

        if (updatedTarget is null)
            throw new KeyNotFoundException($"Asset '{assetId}' does not exist in catalog.");

        SnapshotStore.Commit(
            current with { Assets = updatedAssets, UpdatedAtUtc = DateTimeOffset.UtcNow },
            expectedRevision: current.Revision,
            cancellationToken: cancellationToken);

        return updatedTarget;
    }
}
