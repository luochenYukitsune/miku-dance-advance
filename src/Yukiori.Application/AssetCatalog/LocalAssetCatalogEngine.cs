// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;

namespace Yukiori.Application.AssetCatalog;

/// <summary>
/// High-level local asset catalog engine orchestrating atomic snapshots, managed vault imports,
/// incremental local-root indexing, querying, dependency graphing, migration/relocation, and
/// cross-project multi-actor reuse with missing/drift diagnostics.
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
        if (Limits.RejectReparsePoints && Directory.Exists(canonical))
            AssetCatalogFileSystem.EnsureNoReparsePoints(canonical);

        AssetCatalogSnapshot current = LoadSnapshot();
        AssetCatalogRootRecord? existing = current.Roots.FirstOrDefault(r =>
            string.Equals(r.RootPath, canonical, AssetCatalogFileSystem.PathComparison));
        if (existing is not null)
            return existing;

        string id = string.IsNullOrWhiteSpace(rootId) ? Guid.NewGuid().ToString("N") : rootId.Trim();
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

    public AssetRelocationResult RelocateAsset(
        string assetId,
        IReadOnlyList<string> searchRoots,
        bool applyIfUnique = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetId);
        AssetCatalogSnapshot current = LoadSnapshot();
        AssetRecord asset = current.Assets.FirstOrDefault(a => string.Equals(a.AssetId, assetId, StringComparison.Ordinal))
            ?? throw new KeyNotFoundException($"Asset '{assetId}' does not exist in catalog.");

        AssetRelocationResult result = AssetDependencyGraph.RelocateSingleAsset(asset, searchRoots, Limits, cancellationToken);
        if (applyIfUnique && result.Status == AssetRelocationStatus.Resolved && !string.IsNullOrEmpty(result.ResolvedPath))
        {
            (_, DateTimeOffset writeUtc) = AssetCatalogFileSystem.ComputeFileDigestVerified(result.ResolvedPath, Limits, cancellationToken);
            AssetCatalogRootRecord? matchingRoot = current.Roots.FirstOrDefault(r =>
                AssetCatalogFileSystem.IsPathWithinRoot(r.RootPath, result.ResolvedPath));

            string newRootId = matchingRoot?.RootId ?? asset.RootId;
            string newRelPath = matchingRoot is not null
                ? AssetCatalogFileSystem.NormalizeRelativePath(Path.GetRelativePath(matchingRoot.RootPath, result.ResolvedPath))
                : Path.GetFileName(result.ResolvedPath);

            MutateAsset(assetId, existing => existing with
            {
                RootId = newRootId,
                RelativePath = newRelPath,
                FullPath = result.ResolvedPath,
                FileName = Path.GetFileName(result.ResolvedPath),
                LastWriteTimeUtc = writeUtc,
                Availability = AssetAvailabilityStatus.Available,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            }, cancellationToken);
        }

        return result;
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

        Dictionary<string, AssetContentDigest>? depDigests = null;
        if (captureDependencyDigests)
        {
            foreach (AssetDependencyRecord dep in asset.Dependencies)
            {
                if (dep.Status != AssetDependencyStatus.Resolved || string.IsNullOrWhiteSpace(dep.NormalizedRelativePath))
                    continue;

                AssetContentDigest? digest = dep.ExpectedDigest;
                if (!digest.HasValue && !string.IsNullOrWhiteSpace(dep.ResolvedFullPath) && File.Exists(dep.ResolvedFullPath))
                {
                    (AssetContentDigest computed, _) = AssetCatalogFileSystem.ComputeFileDigestVerified(
                        dep.ResolvedFullPath,
                        Limits,
                        cancellationToken);
                    digest = computed;
                }

                if (digest.HasValue)
                {
                    depDigests ??= new Dictionary<string, AssetContentDigest>(StringComparer.Ordinal);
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
    /// Diagnoses missing files, offline roots, primary content drift, and dependency drift across all actor slots
    /// in <paramref name="projectId"/>, deduplicating physical file hashing when multiple actors share the same file.
    /// </summary>
    public IReadOnlyList<AssetDriftDiagnosis> DiagnoseProjectReferences(
        string projectId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectId);
        AssetCatalogSnapshot current = LoadSnapshot();

        var rootsById = current.Roots.ToDictionary(r => r.RootId, StringComparer.Ordinal);
        var assetsById = current.Assets.ToDictionary(a => a.AssetId, StringComparer.Ordinal);
        var hashCache = new Dictionary<string, (AssetContentDigest? Digest, AssetDriftStatus? Failure, string? Error)>(AssetCatalogFileSystem.PathComparer);

        ProjectAssetReferenceRecord[] projectRefs = current.ProjectReferences
            .Where(r => string.Equals(r.ProjectId, projectId, StringComparison.Ordinal))
            .OrderBy(r => r.ActorSlotId, StringComparer.Ordinal)
            .ToArray();

        var results = new List<AssetDriftDiagnosis>(projectRefs.Length);
        foreach (ProjectAssetReferenceRecord reference in projectRefs)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!assetsById.TryGetValue(reference.AssetId, out AssetRecord? asset))
            {
                results.Add(new AssetDriftDiagnosis(
                    reference.AssetId,
                    reference.ProjectId,
                    reference.ActorSlotId,
                    AssetDriftStatus.Missing,
                    ExpectedPath: string.Empty,
                    reference.ExpectedDigest,
                    ObservedDigest: null,
                    AffectedDependencyRelativePath: null,
                    Diagnostic: $"Referenced catalog asset '{reference.AssetId}' is no longer present in the catalog."));
                continue;
            }

            results.Add(DiagnoseSingleReference(
                asset,
                rootsById,
                reference.ProjectId,
                reference.ActorSlotId,
                reference.ExpectedDigest,
                reference.ExpectedDependencyDigests,
                hashCache,
                cancellationToken));
        }

        return results;
    }

    public AssetDriftDiagnosis DiagnoseAssetDrift(string assetId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetId);
        AssetCatalogSnapshot current = LoadSnapshot();
        var rootsById = current.Roots.ToDictionary(r => r.RootId, StringComparer.Ordinal);
        AssetRecord asset = current.Assets.FirstOrDefault(a => string.Equals(a.AssetId, assetId, StringComparison.Ordinal))
            ?? throw new KeyNotFoundException($"Asset '{assetId}' does not exist in catalog.");

        Dictionary<string, AssetContentDigest>? depDigests = null;
        foreach (AssetDependencyRecord dep in asset.Dependencies)
        {
            if (dep.Status == AssetDependencyStatus.Resolved &&
                !string.IsNullOrWhiteSpace(dep.NormalizedRelativePath) &&
                dep.ExpectedDigest.HasValue)
            {
                depDigests ??= new Dictionary<string, AssetContentDigest>(StringComparer.Ordinal);
                depDigests[dep.NormalizedRelativePath] = dep.ExpectedDigest.Value;
            }
        }

        var hashCache = new Dictionary<string, (AssetContentDigest? Digest, AssetDriftStatus? Failure, string? Error)>(AssetCatalogFileSystem.PathComparer);
        return DiagnoseSingleReference(asset, rootsById, null, null, asset.Digest, depDigests, hashCache, cancellationToken);
    }

    private AssetDriftDiagnosis DiagnoseSingleReference(
        AssetRecord asset,
        Dictionary<string, AssetCatalogRootRecord> rootsById,
        string? projectId,
        string? actorSlotId,
        AssetContentDigest expectedPrimary,
        IReadOnlyDictionary<string, AssetContentDigest>? expectedDeps,
        Dictionary<string, (AssetContentDigest? Digest, AssetDriftStatus? Failure, string? Error)> hashCache,
        CancellationToken cancellationToken)
    {
        if (rootsById.TryGetValue(asset.RootId, out AssetCatalogRootRecord? root) && !Directory.Exists(root.RootPath))
        {
            return new AssetDriftDiagnosis(
                asset.AssetId,
                projectId,
                actorSlotId,
                AssetDriftStatus.OfflineRoot,
                asset.FullPath,
                expectedPrimary,
                ObservedDigest: null,
                AffectedDependencyRelativePath: null,
                Diagnostic: $"Asset root '{root.DisplayName}' is currently offline.");
        }

        (AssetContentDigest? observedPrimary, AssetDriftStatus? primaryFailure, string? primaryError) =
            ReadDigestCached(asset.FullPath, hashCache, cancellationToken);

        if (primaryFailure.HasValue)
        {
            return new AssetDriftDiagnosis(
                asset.AssetId,
                projectId,
                actorSlotId,
                primaryFailure.Value,
                asset.FullPath,
                expectedPrimary,
                ObservedDigest: null,
                AffectedDependencyRelativePath: null,
                Diagnostic: primaryError);
        }

        if (observedPrimary!.Value != expectedPrimary)
        {
            return new AssetDriftDiagnosis(
                asset.AssetId,
                projectId,
                actorSlotId,
                AssetDriftStatus.ContentDrifted,
                asset.FullPath,
                expectedPrimary,
                observedPrimary.Value,
                AffectedDependencyRelativePath: null,
                Diagnostic: $"Primary asset content drifted: expected SHA-256 '{expectedPrimary.Sha256Hex}', observed '{observedPrimary.Value.Sha256Hex}'.");
        }

        if (expectedDeps is { Count: > 0 })
        {
            var depLookup = asset.Dependencies
                .Where(d => !string.IsNullOrWhiteSpace(d.NormalizedRelativePath) && !string.IsNullOrWhiteSpace(d.ResolvedFullPath))
                .GroupBy(d => d.NormalizedRelativePath!, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().ResolvedFullPath!, StringComparer.Ordinal);

            foreach (KeyValuePair<string, AssetContentDigest> expectedDep in expectedDeps.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                string depPath = depLookup.TryGetValue(expectedDep.Key, out string? mapped)
                    ? mapped
                    : (rootsById.TryGetValue(asset.RootId, out AssetCatalogRootRecord? depRoot)
                        ? Path.Combine(depRoot.RootPath, expectedDep.Key.Replace('/', Path.DirectorySeparatorChar))
                        : string.Empty);

                if (string.IsNullOrEmpty(depPath))
                {
                    return new AssetDriftDiagnosis(
                        asset.AssetId,
                        projectId,
                        actorSlotId,
                        AssetDriftStatus.DependencyDrifted,
                        asset.FullPath,
                        expectedPrimary,
                        observedPrimary.Value,
                        AffectedDependencyRelativePath: expectedDep.Key,
                        Diagnostic: $"Dependency '{expectedDep.Key}' path could not be resolved.");
                }

                (AssetContentDigest? observedDep, AssetDriftStatus? depFailure, string? depError) =
                    ReadDigestCached(depPath, hashCache, cancellationToken);

                if (depFailure == AssetDriftStatus.SecurityRejected)
                {
                    return new AssetDriftDiagnosis(
                        asset.AssetId,
                        projectId,
                        actorSlotId,
                        AssetDriftStatus.SecurityRejected,
                        asset.FullPath,
                        expectedPrimary,
                        observedPrimary.Value,
                        AffectedDependencyRelativePath: expectedDep.Key,
                        Diagnostic: depError);
                }

                if (depFailure.HasValue || !observedDep.HasValue || observedDep.Value != expectedDep.Value)
                {
                    return new AssetDriftDiagnosis(
                        asset.AssetId,
                        projectId,
                        actorSlotId,
                        AssetDriftStatus.DependencyDrifted,
                        asset.FullPath,
                        expectedPrimary,
                        observedPrimary.Value,
                        AffectedDependencyRelativePath: expectedDep.Key,
                        Diagnostic: depError ?? $"Dependency '{expectedDep.Key}' drifted: expected '{expectedDep.Value.Sha256Hex}', observed '{observedDep?.Sha256Hex}'.");
                }
            }
        }

        return new AssetDriftDiagnosis(
            asset.AssetId,
            projectId,
            actorSlotId,
            AssetDriftStatus.Healthy,
            asset.FullPath,
            expectedPrimary,
            observedPrimary.Value,
            AffectedDependencyRelativePath: null,
            Diagnostic: null);
    }

    private (AssetContentDigest? Digest, AssetDriftStatus? Failure, string? Error) ReadDigestCached(
        string fullPath,
        Dictionary<string, (AssetContentDigest? Digest, AssetDriftStatus? Failure, string? Error)> cache,
        CancellationToken cancellationToken)
    {
        if (cache.TryGetValue(fullPath, out var cached))
            return cached;

        (AssetContentDigest?, AssetDriftStatus?, string?) result;
        try
        {
            if (Limits.RejectReparsePoints)
                AssetCatalogFileSystem.EnsureNoReparsePoints(fullPath);

            if (!File.Exists(fullPath))
            {
                result = (null, AssetDriftStatus.Missing, $"File not found at '{fullPath}'.");
            }
            else
            {
                (AssetContentDigest digest, _) = AssetCatalogFileSystem.ComputeFileDigestVerified(fullPath, Limits, cancellationToken);
                result = (digest, null, null);
            }
        }
        catch (AssetCatalogSecurityException secEx)
        {
            result = (null, AssetDriftStatus.SecurityRejected, secEx.Message);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            result = (null, AssetDriftStatus.Missing, ex.Message);
        }

        cache[fullPath] = result;
        return result;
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
