// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Application.AssetCatalog;

/// <summary>
/// Forward and reverse dependency graph, PMD common built-in toon and EMM reserved-keyword classifiers,
/// and hash-verified catalog-root directory prefix migration.
/// Single-project / missing-asset search and relocation planning is delegated to 4D+4E
/// <see cref="Assets.AssetRelocationPlanner"/> via <see cref="LocalAssetCatalogEngine.PlanAssetRelocation"/>.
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
            AssetCatalogFileSystem.EnsureNoReparsePoints(canonicalNew, fileAttributeReader: effective.FileAttributeReader);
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
                    AssetCatalogFileSystem.EnsureNoReparsePoints(rewrittenRoot, canonicalNew, effective.FileAttributeReader);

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
                    AssetCatalogFileSystem.EnsureNoReparsePoints(candidateNewPath, canonicalNew, effective.FileAttributeReader);

                if (!File.Exists(candidateNewPath))
                {
                    missingIds.Add(asset.AssetId);
                    diagnostics.Add($"Migration target missing for asset '{asset.AssetId}' at '{candidateNewPath}'.");
                    updatedAssets.Add(asset with { Availability = AssetAvailabilityStatus.Missing });
                    continue;
                }

                (AssetContentFingerprint observedDigest, DateTimeOffset writeUtc) =
                    AssetCatalogFileSystem.ComputeFileDigestVerified(
                        candidateNewPath,
                        effective,
                        cancellationToken,
                        stopAtRoot: canonicalNew);

                if (observedDigest != asset.Digest)
                {
                    mismatchedIds.Add(asset.AssetId);
                    diagnostics.Add(
                        $"Migration rejected silent rebind for asset '{asset.AssetId}': target SHA-256 '{observedDigest.Digest}' differs from expected '{asset.Digest.Digest}'.");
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
                                AssetCatalogFileSystem.EnsureNoReparsePoints(newDepPath, canonicalNew, effective.FileAttributeReader);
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

    private static string RewritePrefix(string fullPath, string oldPrefix, string newPrefix)
    {
        string normalizedPath = AssetCatalogFileSystem.NormalizeFullPath(fullPath);
        if (string.Equals(normalizedPath, oldPrefix, AssetCatalogFileSystem.PathComparison))
            return newPrefix;

        string relative = Path.GetRelativePath(oldPrefix, normalizedPath);
        return AssetCatalogFileSystem.NormalizeFullPath(Path.Combine(newPrefix, relative));
    }
}
