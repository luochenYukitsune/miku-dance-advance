// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Application.AssetCatalog;

/// <summary>
/// Forward and reverse dependency graph, PMD common built-in toon and EMM reserved-keyword classifiers,
/// hash-verified directory migration, and bounded single-asset/batch relocation with strict ambiguity rejection.
/// </summary>
public sealed class AssetDependencyGraph
{
    private readonly Dictionary<string, IReadOnlyList<AssetDependencyEdge>> _forward;
    private readonly Dictionary<string, IReadOnlyList<string>> _reverse;

    private AssetDependencyGraph(
        Dictionary<string, IReadOnlyList<AssetDependencyEdge>> forward,
        Dictionary<string, IReadOnlyList<string>> reverse)
    {
        _forward = forward;
        _reverse = reverse;
    }

    /// <summary>Returns true if <paramref name="reference"/> matches a shared MMD built-in toon (<c>toon01.bmp</c>.. <c>toon10.bmp</c>).</summary>
    public static bool IsPmdCommonBuiltinToon(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
            return false;

        string trimmed = reference.Trim();
        if (trimmed.Contains('/') || trimmed.Contains('\\'))
            return false;

        for (int i = 1; i <= 10; i++)
        {
            if (string.Equals(trimmed, $"toon{i:00}.bmp", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Returns true if <paramref name="value"/> is an EMM reserved keyword rather than a shader file path:
    /// <c>none</c> in any section, and <c>hide</c>/<c>main_default</c> in named <c>[Effect@...]</c> sections.
    /// </summary>
    public static bool IsEmmReservedKeyword(string? value, bool isNamedSection)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        string trimmed = value.Trim();
        if (string.Equals(trimmed, "none", StringComparison.Ordinal))
            return true;

        if (isNamedSection &&
            (string.Equals(trimmed, "hide", StringComparison.Ordinal) ||
             string.Equals(trimmed, "main_default", StringComparison.Ordinal)))
        {
            return true;
        }

        return false;
    }

    private sealed class RootRelativePathComparer : IEqualityComparer<(string RootId, string Rel)>
    {
        public static readonly RootRelativePathComparer Instance = new();

        public bool Equals((string RootId, string Rel) x, (string RootId, string Rel) y) =>
            StringComparer.Ordinal.Equals(x.RootId, y.RootId) &&
            AssetCatalogFileSystem.PathComparer.Equals(x.Rel, y.Rel);

        public int GetHashCode((string RootId, string Rel) obj) =>
            HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(obj.RootId),
                AssetCatalogFileSystem.PathComparer.GetHashCode(obj.Rel));
    }

    public static AssetDependencyGraph Build(AssetCatalogSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var assetByFullPath = new Dictionary<string, AssetRecord>(AssetCatalogFileSystem.PathComparer);
        var assetByRootAndRel = new Dictionary<(string RootId, string Rel), AssetRecord>(RootRelativePathComparer.Instance);

        foreach (AssetRecord asset in snapshot.Assets)
        {
            assetByFullPath.TryAdd(asset.FullPath, asset);
            assetByRootAndRel.TryAdd((asset.RootId, asset.RelativePath), asset);
        }

        var forward = new Dictionary<string, IReadOnlyList<AssetDependencyEdge>>(StringComparer.Ordinal);
        var reverseSets = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);

        foreach (AssetRecord asset in snapshot.Assets)
        {
            var edges = new List<AssetDependencyEdge>(asset.Dependencies.Count);
            foreach (AssetDependencyRecord dep in asset.Dependencies)
            {
                string? targetId = dep.TargetAssetId;
                bool canResolveFallback = dep.Status == AssetDependencyStatus.Resolved;

                if (canResolveFallback && targetId is null && !string.IsNullOrWhiteSpace(dep.ResolvedFullPath) &&
                    assetByFullPath.TryGetValue(dep.ResolvedFullPath, out AssetRecord? byFull))
                {
                    targetId = byFull.AssetId;
                }

                if (canResolveFallback && targetId is null && !string.IsNullOrWhiteSpace(dep.NormalizedRelativePath) &&
                    assetByRootAndRel.TryGetValue((asset.RootId, dep.NormalizedRelativePath), out AssetRecord? byRel))
                {
                    targetId = byRel.AssetId;
                }

                var edge = new AssetDependencyEdge(
                    asset.AssetId,
                    targetId,
                    dep.RawReference,
                    dep.NormalizedRelativePath,
                    dep.ResolvedFullPath,
                    dep.Kind,
                    dep.Status,
                    dep.Diagnostic);
                edges.Add(edge);

                if (!string.IsNullOrEmpty(targetId))
                {
                    if (!reverseSets.TryGetValue(targetId, out SortedSet<string>? dependents))
                    {
                        dependents = new SortedSet<string>(StringComparer.Ordinal);
                        reverseSets[targetId] = dependents;
                    }

                    dependents.Add(asset.AssetId);
                }
            }

            forward[asset.AssetId] = edges;
        }

        var reverse = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, SortedSet<string>> kvp in reverseSets)
            reverse[kvp.Key] = kvp.Value.ToArray();

        return new AssetDependencyGraph(forward, reverse);
    }

    public IReadOnlyList<AssetDependencyEdge> GetForwardDependencies(string assetId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetId);
        return _forward.TryGetValue(assetId, out IReadOnlyList<AssetDependencyEdge>? edges) ? edges : [];
    }

    public IReadOnlyList<string> GetReverseDependents(string targetAssetId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetAssetId);
        return _reverse.TryGetValue(targetAssetId, out IReadOnlyList<string>? dependents) ? dependents : [];
    }

    /// <summary>
    /// Migrates catalog roots and assets from <paramref name="oldDirectoryPrefix"/> to <paramref name="newDirectoryPrefix"/>,
    /// requiring an exact byte-length + SHA-256 verification before updating any asset path (never silently binds wrong content).
    /// </summary>
    public static DirectoryMigrationResult MigrateDirectory(
        AssetCatalogSnapshot snapshot,
        string oldDirectoryPrefix,
        string newDirectoryPrefix,
        AssetCatalogLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        AssetCatalogLimits effective = limits ?? AssetCatalogLimits.Default;
        effective.Validate();

        string canonicalOld = AssetCatalogFileSystem.NormalizeFullPath(oldDirectoryPrefix);
        string canonicalNew = AssetCatalogFileSystem.NormalizeFullPath(newDirectoryPrefix);

        if (effective.RejectReparsePoints)
            AssetCatalogFileSystem.EnsureNoReparsePoints(canonicalNew);
        if (!Directory.Exists(canonicalNew))
            throw new DirectoryNotFoundException($"Migration target directory does not exist: '{canonicalNew}'.");

        var relocatedIds = new List<string>();
        var missingIds = new List<string>();
        var mismatchedIds = new List<string>();
        var diagnostics = new List<string>();

        var updatedRoots = new List<AssetCatalogRootRecord>(snapshot.Roots.Count);
        foreach (AssetCatalogRootRecord root in snapshot.Roots)
        {
            if (AssetCatalogFileSystem.IsPathWithinRoot(canonicalOld, root.RootPath))
            {
                string rewrittenRoot = RewritePrefix(root.RootPath, canonicalOld, canonicalNew);
                if (effective.RejectReparsePoints)
                    AssetCatalogFileSystem.EnsureNoReparsePoints(rewrittenRoot, canonicalNew);

                updatedRoots.Add(root with
                {
                    RootPath = rewrittenRoot,
                    IsOffline = !Directory.Exists(rewrittenRoot)
                });
            }
            else
            {
                updatedRoots.Add(root);
            }
        }

        var updatedAssets = new List<AssetRecord>(snapshot.Assets.Count);
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;

        foreach (AssetRecord asset in snapshot.Assets)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!AssetCatalogFileSystem.IsPathWithinRoot(canonicalOld, asset.FullPath))
            {
                updatedAssets.Add(asset);
                continue;
            }

            string candidateNewPath = RewritePrefix(asset.FullPath, canonicalOld, canonicalNew);
            try
            {
                // Enforce reparse-point check BEFORE File.Exists so dangling symlinks/junctions are rejected as SecurityRejected.
                if (effective.RejectReparsePoints)
                    AssetCatalogFileSystem.EnsureNoReparsePoints(candidateNewPath, canonicalNew);

                if (!File.Exists(candidateNewPath))
                {
                    missingIds.Add(asset.AssetId);
                    diagnostics.Add($"Migration target missing for asset '{asset.AssetId}' at '{candidateNewPath}'.");
                    updatedAssets.Add(asset with { Availability = AssetAvailabilityStatus.Missing });
                    continue;
                }

                (AssetContentDigest observedDigest, DateTimeOffset writeUtc) =
                    AssetCatalogFileSystem.ComputeFileDigestVerified(
                        candidateNewPath,
                        effective,
                        cancellationToken,
                        stopAtRoot: canonicalNew);

                if (observedDigest != asset.Digest)
                {
                    mismatchedIds.Add(asset.AssetId);
                    diagnostics.Add(
                        $"Migration rejected silent rebind for asset '{asset.AssetId}': target SHA-256 '{observedDigest.Sha256Hex}' differs from expected '{asset.Digest.Sha256Hex}'.");
                    updatedAssets.Add(asset with { Availability = AssetAvailabilityStatus.Modified });
                    continue;
                }

                var rewrittenDeps = new List<AssetDependencyRecord>(asset.Dependencies.Count);
                foreach (AssetDependencyRecord dep in asset.Dependencies)
                {
                    // Never clear pre-existing security/containment rejections during directory migration.
                    if (dep.Status is AssetDependencyStatus.OutOfRootRejected or AssetDependencyStatus.SecurityRejected)
                    {
                        rewrittenDeps.Add(dep);
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(dep.ResolvedFullPath) &&
                        AssetCatalogFileSystem.IsPathWithinRoot(canonicalOld, dep.ResolvedFullPath))
                    {
                        string newDepPath = RewritePrefix(dep.ResolvedFullPath, canonicalOld, canonicalNew);
                        if (dep.Status is AssetDependencyStatus.OptionalSharedBuiltin or AssetDependencyStatus.ReservedKeyword)
                        {
                            rewrittenDeps.Add(dep with { ResolvedFullPath = newDepPath });
                            continue;
                        }

                        if (effective.RejectReparsePoints)
                        {
                            try
                            {
                                AssetCatalogFileSystem.EnsureNoReparsePoints(newDepPath, canonicalNew);
                            }
                            catch (AssetCatalogSecurityException secEx)
                            {
                                diagnostics.Add($"Migration rejected reparse-point dependency '{dep.RawReference}' for asset '{asset.AssetId}': {secEx.Message}");
                                rewrittenDeps.Add(dep with
                                {
                                    ResolvedFullPath = null,
                                    Status = AssetDependencyStatus.SecurityRejected,
                                    Diagnostic = secEx.Message
                                });
                                continue;
                            }
                        }

                        bool depExists = File.Exists(newDepPath);
                        rewrittenDeps.Add(dep with
                        {
                            ResolvedFullPath = newDepPath,
                            Status = depExists ? AssetDependencyStatus.Resolved : AssetDependencyStatus.Missing,
                            Diagnostic = depExists ? null : $"Migrated dependency not found at '{dep.NormalizedRelativePath ?? dep.RawReference}'."
                        });
                    }
                    else
                    {
                        rewrittenDeps.Add(dep);
                    }
                }

                relocatedIds.Add(asset.AssetId);
                updatedAssets.Add(asset with
                {
                    FullPath = candidateNewPath,
                    LastWriteTimeUtc = writeUtc,
                    Availability = AssetAvailabilityStatus.Available,
                    UpdatedAtUtc = nowUtc,
                    Dependencies = rewrittenDeps
                });
            }
            catch (Exception ex) when (ex is AssetCatalogSecurityException or UnauthorizedAccessException)
            {
                mismatchedIds.Add(asset.AssetId);
                diagnostics.Add($"Migration security verification failed for asset '{asset.AssetId}': {ex.Message}");
                updatedAssets.Add(asset with { Availability = AssetAvailabilityStatus.SecurityRejected });
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                mismatchedIds.Add(asset.AssetId);
                diagnostics.Add($"Migration I/O verification failed for asset '{asset.AssetId}': {ex.Message}");
                updatedAssets.Add(asset with { Availability = AssetAvailabilityStatus.Corrupted });
            }
        }

        AssetCatalogSnapshot nextSnapshot = snapshot with
        {
            UpdatedAtUtc = nowUtc,
            Roots = updatedRoots,
            Assets = updatedAssets
        };

        return new DirectoryMigrationResult(
            canonicalOld,
            canonicalNew,
            nextSnapshot,
            relocatedIds,
            missingIds,
            mismatchedIds,
            diagnostics);
    }

    /// <summary>
    /// Relocates a single missing asset across explicit <paramref name="searchRoots"/> using two-stage filtering
    /// (extension + exact byte length pre-filter, then bounded streaming SHA-256 verification).
    /// Rejects ambiguity when 2 or more exact content matches exist and never silently guesses.
    /// </summary>
    public static AssetRelocationResult RelocateSingleAsset(
        AssetRecord asset,
        IReadOnlyList<string> searchRoots,
        AssetCatalogLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(asset);
        ArgumentNullException.ThrowIfNull(searchRoots);

        AssetCatalogLimits effective = limits ?? AssetCatalogLimits.Default;
        effective.Validate();

        if (searchRoots.Count == 0)
            return new AssetRelocationResult(asset.AssetId, AssetRelocationStatus.Missing, null, [], "No search roots supplied.");

        var normalizedRoots = new List<string>(searchRoots.Count);
        var seenRoots = new HashSet<string>(AssetCatalogFileSystem.PathComparer);
        foreach (string rawRoot in searchRoots)
        {
            if (string.IsNullOrWhiteSpace(rawRoot))
                continue;

            string canonical = AssetCatalogFileSystem.NormalizeFullPath(rawRoot);
            if (effective.RejectReparsePoints)
            {
                try
                {
                    AssetCatalogFileSystem.EnsureNoReparsePoints(canonical);
                }
                catch (AssetCatalogSecurityException secEx)
                {
                    return new AssetRelocationResult(
                        asset.AssetId,
                        AssetRelocationStatus.SecurityRejected,
                        null,
                        [],
                        $"Search root '{canonical}' failed reparse-point check: {secEx.Message}");
                }
            }

            if (!Directory.Exists(canonical))
                continue;

            if (seenRoots.Add(canonical))
                normalizedRoots.Add(canonical);
        }

        int scannedFiles = 0;
        int hashedCandidates = 0;
        long hashedBytes = 0;
        var exactMatches = new List<string>();
        var seenCandidatePaths = new HashSet<string>(AssetCatalogFileSystem.PathComparer);

        foreach (string rootDir in normalizedRoots)
        {
            var stack = new Stack<string>();
            stack.Push(rootDir);

            while (stack.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string dir = stack.Pop();

                string[] subDirs;
                try
                {
                    subDirs = Directory.GetDirectories(dir);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                Array.Sort(subDirs, AssetCatalogFileSystem.PathComparer);
                for (int i = subDirs.Length - 1; i >= 0; i--)
                {
                    if (effective.RejectReparsePoints && AssetCatalogFileSystem.IsReparsePoint(subDirs[i]))
                        continue;

                    stack.Push(subDirs[i]);
                }

                string[] files;
                try
                {
                    files = Directory.GetFiles(dir);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                Array.Sort(files, AssetCatalogFileSystem.PathComparer);
                foreach (string filePath in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    scannedFiles++;
                    if (scannedFiles > effective.MaxScannedFiles)
                    {
                        return new AssetRelocationResult(
                            asset.AssetId,
                            AssetRelocationStatus.BudgetExceeded,
                            null,
                            exactMatches,
                            $"Relocation exceeded MaxScannedFiles ({effective.MaxScannedFiles}).");
                    }

                    if (effective.RejectReparsePoints && AssetCatalogFileSystem.IsReparsePoint(filePath))
                        continue;

                    string canonicalFile = AssetCatalogFileSystem.NormalizeFullPath(filePath);
                    if (!seenCandidatePaths.Add(canonicalFile))
                        continue;

                    if (!string.IsNullOrEmpty(asset.Extension) &&
                        !string.Equals(Path.GetExtension(canonicalFile), asset.Extension, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    long length;
                    try
                    {
                        var info = new FileInfo(canonicalFile);
                        if (!info.Exists)
                            continue;
                        length = info.Length;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        continue;
                    }

                    // Stage 1: fast exact byte-length filter before any disk hashing
                    if (length != asset.Digest.ByteLength)
                        continue;

                    // Stage 2: bounded streaming SHA-256 verification
                    hashedCandidates++;
                    if (hashedCandidates > effective.MaxHashedCandidates)
                    {
                        return new AssetRelocationResult(
                            asset.AssetId,
                            AssetRelocationStatus.BudgetExceeded,
                            null,
                            exactMatches,
                            $"Relocation exceeded MaxHashedCandidates ({effective.MaxHashedCandidates}).");
                    }

                    if (length > effective.MaxHashedBytes - hashedBytes)
                    {
                        return new AssetRelocationResult(
                            asset.AssetId,
                            AssetRelocationStatus.BudgetExceeded,
                            null,
                            exactMatches,
                            $"Relocation exceeded MaxHashedBytes ({effective.MaxHashedBytes}).");
                    }

                    try
                    {
                        (AssetContentDigest digest, _) = AssetCatalogFileSystem.ComputeFileDigestVerified(
                            canonicalFile,
                            effective,
                            cancellationToken,
                            stopAtRoot: rootDir);
                        hashedBytes += digest.ByteLength;

                        if (digest == asset.Digest)
                        {
                            exactMatches.Add(canonicalFile);
                            if (exactMatches.Count >= 2)
                            {
                                exactMatches.Sort(AssetCatalogFileSystem.PathComparer);
                                return new AssetRelocationResult(
                                    asset.AssetId,
                                    AssetRelocationStatus.Ambiguous,
                                    null,
                                    exactMatches,
                                    $"Ambiguous relocation: found {exactMatches.Count} identical content candidates for asset '{asset.AssetId}'.");
                            }
                        }
                    }
                    catch (Exception ex) when (ex is AssetCatalogSecurityException or IOException or InvalidDataException)
                    {
                        continue;
                    }
                }
            }
        }

        if (exactMatches.Count == 1)
        {
            return new AssetRelocationResult(
                asset.AssetId,
                AssetRelocationStatus.Resolved,
                exactMatches[0],
                exactMatches,
                null);
        }

        return new AssetRelocationResult(
            asset.AssetId,
            AssetRelocationStatus.Missing,
            null,
            [],
            $"No matching content found for asset '{asset.AssetId}' across {normalizedRoots.Count} search root(s).");
    }

    /// <summary>
    /// Relocates multiple missing assets and flags <see cref="AssetRelocationStatus.Contested"/> when
    /// distinct assets compete for the same single physical file path.
    /// </summary>
    public static IReadOnlyList<AssetRelocationResult> RelocateAssetsBatch(
        IReadOnlyList<AssetRecord> assets,
        IReadOnlyList<string> searchRoots,
        AssetCatalogLimits? limits = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(assets);
        var individual = new List<AssetRelocationResult>(assets.Count);
        var targetClaimants = new Dictionary<string, HashSet<string>>(AssetCatalogFileSystem.PathComparer);

        foreach (AssetRecord asset in assets)
        {
            AssetRelocationResult result = RelocateSingleAsset(asset, searchRoots, limits, cancellationToken);
            individual.Add(result);
            if (result.Status == AssetRelocationStatus.Resolved && !string.IsNullOrEmpty(result.ResolvedPath))
            {
                if (!targetClaimants.TryGetValue(result.ResolvedPath, out HashSet<string>? claimants))
                {
                    claimants = new HashSet<string>(StringComparer.Ordinal);
                    targetClaimants[result.ResolvedPath] = claimants;
                }

                claimants.Add(result.AssetId);
            }
        }

        for (int i = 0; i < individual.Count; i++)
        {
            AssetRelocationResult r = individual[i];
            if (r.Status == AssetRelocationStatus.Resolved &&
                !string.IsNullOrEmpty(r.ResolvedPath) &&
                targetClaimants.TryGetValue(r.ResolvedPath, out HashSet<string>? claimants) &&
                claimants.Count > 1)
            {
                individual[i] = new AssetRelocationResult(
                    r.AssetId,
                    AssetRelocationStatus.Contested,
                    null,
                    r.Candidates,
                    $"Contested target '{r.ResolvedPath}' claimed by {claimants.Count} distinct missing assets.");
            }
        }

        return individual;
    }

    private static string RewritePrefix(string fullPath, string oldPrefix, string newPrefix)
    {
        string normalizedPath = AssetCatalogFileSystem.NormalizeFullPath(fullPath);
        if (string.Equals(normalizedPath, oldPrefix, AssetCatalogFileSystem.PathComparison))
            return newPrefix;

        string relative = Path.GetRelativePath(oldPrefix, normalizedPath);
        return AssetCatalogFileSystem.NormalizeFullPath(Path.Combine(newPrefix, relative));
    }
}
