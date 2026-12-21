// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Concurrent;

namespace Yukiori.Application.AssetCatalog;

/// <summary>Optional delegate for reading a verified file fingerprint and timestamp during local root indexing.</summary>
public delegate (AssetContentFingerprint Fingerprint, DateTimeOffset LastWriteTimeUtc) CatalogFileFingerprintReader(
    string fullPath,
    AssetCatalogLimits limits,
    CancellationToken cancellationToken,
    string? stopAtRoot);

/// <summary>
/// Local filesystem <see cref="IAssetCatalogSource"/> supporting bounded in-place incremental indexing
/// and offline-root metadata preservation (never wipes metadata when a removable or network root is absent).
/// </summary>
public sealed class LocalFileSystemCatalogSource : IAssetCatalogSource
{
    private const int MaxDirectoryDepth = 128;

    private readonly CatalogFileFingerprintReader? _fileFingerprintReader;

    public LocalFileSystemCatalogSource()
        : this(fileFingerprintReader: null)
    {
    }

    public LocalFileSystemCatalogSource(CatalogFileFingerprintReader? fileFingerprintReader)
    {
        _fileFingerprintReader = fileFingerprintReader;
    }

    public string SourceId => "local-filesystem";
    public AssetSourceKind Kind => AssetSourceKind.LocalFileSystem;

    public bool IsAvailable(AssetCatalogRootRecord root)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (string.IsNullOrWhiteSpace(root.RootPath))
            return false;

        string canonical;
        try
        {
            canonical = AssetCatalogFileSystem.NormalizeFullPath(root.RootPath);
        }
        catch (Exception ex) when (ex is ArgumentException or AssetCatalogSecurityException)
        {
            return false;
        }

        if (!Directory.Exists(canonical))
            return false;

        return !AssetCatalogFileSystem.IsReparsePoint(canonical);
    }

    public AssetSourceScanResult Scan(
        AssetCatalogRootRecord root,
        AssetSourceScanOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(root);
        options ??= new AssetSourceScanOptions();
        AssetCatalogLimits limits = options.Limits ?? AssetCatalogLimits.Default;
        limits.Validate();

        string canonicalRoot = AssetCatalogFileSystem.NormalizeFullPath(root.RootPath);
        if (!Directory.Exists(canonicalRoot))
        {
            return new AssetSourceScanResult(
                root.RootId,
                IsRootAvailable: false,
                Files: [],
                SkippedSecurityPaths: [],
                Diagnostics: [$"Catalog root '{root.DisplayName}' is currently offline or unavailable."],
                TruncatedByBudget: false);
        }

        if (limits.RejectReparsePoints && AssetCatalogFileSystem.IsReparsePoint(canonicalRoot, limits.FileAttributeReader))
        {
            return new AssetSourceScanResult(
                root.RootId,
                IsRootAvailable: false,
                Files: [],
                SkippedSecurityPaths: [canonicalRoot],
                Diagnostics: ["Catalog root is a reparse point / symbolic link and was rejected."],
                TruncatedByBudget: false);
        }

        var files = new List<AssetSourceFileEntry>();
        var skippedSecurity = new List<string>();
        var diagnostics = new List<string>();
        bool truncated = false;

        var pendingDirs = new Stack<(string Path, int Depth)>();
        var visitedDirs = new HashSet<string>(AssetCatalogFileSystem.PathComparer) { canonicalRoot };
        pendingDirs.Push((canonicalRoot, 0));

        while (pendingDirs.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (string currentDir, int depth) = pendingDirs.Pop();

            string[] childDirs;
            try
            {
                childDirs = Directory.GetDirectories(currentDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                diagnostics.Add($"Cannot enumerate directory '{Path.GetRelativePath(canonicalRoot, currentDir)}': {ex.Message}");
                continue;
            }

            Array.Sort(childDirs, AssetCatalogFileSystem.PathComparer);
            for (int i = childDirs.Length - 1; i >= 0; i--)
            {
                string subDir = childDirs[i];
                if (limits.RejectReparsePoints && AssetCatalogFileSystem.IsReparsePoint(subDir, limits.FileAttributeReader))
                {
                    skippedSecurity.Add(subDir);
                    diagnostics.Add($"Skipped reparse-point directory '{Path.GetRelativePath(canonicalRoot, subDir)}'.");
                    continue;
                }

                if (depth + 1 > MaxDirectoryDepth)
                {
                    diagnostics.Add($"Skipped directory exceeding MaxDirectoryDepth ({MaxDirectoryDepth}): '{Path.GetRelativePath(canonicalRoot, subDir)}'.");
                    continue;
                }

                if (visitedDirs.Add(subDir))
                    pendingDirs.Push((subDir, depth + 1));
            }

            string[] childFiles;
            try
            {
                childFiles = Directory.GetFiles(currentDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                diagnostics.Add($"Cannot enumerate files in '{Path.GetRelativePath(canonicalRoot, currentDir)}': {ex.Message}");
                continue;
            }

            Array.Sort(childFiles, AssetCatalogFileSystem.PathComparer);
            foreach (string filePath in childFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (limits.RejectReparsePoints && AssetCatalogFileSystem.IsReparsePoint(filePath, limits.FileAttributeReader))
                {
                    skippedSecurity.Add(filePath);
                    diagnostics.Add($"Skipped reparse-point file '{Path.GetRelativePath(canonicalRoot, filePath)}'.");
                    continue;
                }

                if (options.IncludeExtensions is { Count: > 0 } extFilter)
                {
                    string ext = Path.GetExtension(filePath);
                    if (!extFilter.Contains(ext))
                        continue;
                }

                if (files.Count >= limits.MaxScannedFiles)
                {
                    truncated = true;
                    diagnostics.Add($"Scan stopped after reaching MaxScannedFiles limit ({limits.MaxScannedFiles}).");
                    break;
                }

                string rawRel = Path.GetRelativePath(canonicalRoot, filePath);
                if (!AssetCatalogFileSystem.TryNormalizeRelativePath(rawRel, out string? normRel, out string? relErr))
                {
                    skippedSecurity.Add(filePath);
                    diagnostics.Add($"Skipped unsafe path '{rawRel}': {relErr}");
                    continue;
                }

                try
                {
                    var info = new FileInfo(filePath);
                    if (!info.Exists)
                        continue;

                    DateTimeOffset writeUtc = new(DateTime.SpecifyKind(info.LastWriteTimeUtc, DateTimeKind.Utc));
                    files.Add(new AssetSourceFileEntry(normRel!, AssetCatalogFileSystem.NormalizeFullPath(filePath), info.Length, writeUtc));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    diagnostics.Add($"Cannot stat file '{normRel}': {ex.Message}");
                }
            }

            if (truncated)
                break;
        }

        files.Sort((a, b) => StringComparer.Ordinal.Compare(a.RelativePath, b.RelativePath));

        return new AssetSourceScanResult(
            root.RootId,
            IsRootAvailable: true,
            Files: files,
            SkippedSecurityPaths: skippedSecurity,
            Diagnostics: diagnostics,
            TruncatedByBudget: truncated);
    }

    public bool TryStatFile(
        AssetCatalogRootRecord root,
        string relativePath,
        out AssetSourceFileEntry? entry,
        out string? diagnostic)
    {
        ArgumentNullException.ThrowIfNull(root);
        entry = null;
        diagnostic = null;

        if (!AssetCatalogFileSystem.TryResolveContainedPath(
            root.RootPath,
            root.RootPath,
            relativePath,
            rejectReparsePoints: true,
            out string? fullPath,
            out string? normRel,
            out string? reason))
        {
            diagnostic = reason;
            return false;
        }

        try
        {
            var info = new FileInfo(fullPath!);
            if (!info.Exists)
            {
                diagnostic = $"File not found at '{normRel}'.";
                return false;
            }

            DateTimeOffset writeUtc = new(DateTime.SpecifyKind(info.LastWriteTimeUtc, DateTimeKind.Utc));
            entry = new AssetSourceFileEntry(normRel!, fullPath!, info.Length, writeUtc);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            diagnostic = $"Cannot stat file '{normRel}': {ex.Message}";
            return false;
        }
    }

    public Stream OpenReadVerified(
        AssetCatalogRootRecord root,
        string relativePath,
        AssetCatalogLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(root);
        AssetCatalogLimits effective = limits ?? AssetCatalogLimits.Default;
        effective.Validate();

        string canonicalRoot = AssetCatalogFileSystem.NormalizeFullPath(root.RootPath);
        if (!AssetCatalogFileSystem.TryResolveContainedPath(
            canonicalRoot,
            canonicalRoot,
            relativePath,
            effective.RejectReparsePoints,
            out string? fullPath,
            out _,
            out string? reason,
            effective.FileAttributeReader))
        {
            throw new AssetCatalogSecurityException(reason ?? "Invalid relative path.", relativePath);
        }

        return AssetCatalogFileSystem.OpenReadVerified(fullPath!, effective, stopAtRoot: canonicalRoot);
    }

    /// <summary>
    /// Incrementally reconciles an existing <see cref="AssetCatalogSnapshot"/> against <paramref name="root"/>.
    /// When the root is offline, preserves all asset metadata, digests, tags, favorites, and unknown extensions
    /// while marking assets <see cref="AssetAvailabilityStatus.OfflineRoot"/>.
    /// </summary>
    public LocalRootIndexResult IndexRootIncrementally(
        AssetCatalogSnapshot snapshot,
        AssetCatalogRootRecord root,
        bool forceRehash = false,
        AssetSourceScanOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(root);

        options ??= new AssetSourceScanOptions();
        AssetCatalogLimits limits = options.Limits ?? AssetCatalogLimits.Default;
        limits.Validate();

        AssetSourceScanResult scan = Scan(root, options, cancellationToken);
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;

        if (!scan.IsRootAvailable)
        {
            AssetCatalogRootRecord offlineRoot = root with { IsOffline = true };
            var updatedRoots = ReplaceOrAppendRoot(snapshot.Roots, offlineRoot);
            var preservedAssets = new List<AssetRecord>(snapshot.Assets.Count);
            foreach (AssetRecord asset in snapshot.Assets)
            {
                if (string.Equals(asset.RootId, root.RootId, StringComparison.Ordinal))
                {
                    // Preserve pre-existing Corrupted / SecurityRejected / Missing / Modified states across offline cycles;
                    // only healthy Available assets transition to OfflineRoot.
                    preservedAssets.Add(asset.Availability == AssetAvailabilityStatus.Available
                        ? asset with { Availability = AssetAvailabilityStatus.OfflineRoot }
                        : asset);
                }
                else
                {
                    preservedAssets.Add(asset);
                }
            }

            AssetCatalogSnapshot offlineSnapshot = snapshot with
            {
                UpdatedAtUtc = nowUtc,
                Roots = updatedRoots,
                Assets = preservedAssets
            };

            return new LocalRootIndexResult(
                offlineRoot,
                offlineSnapshot,
                IsOffline: true,
                AddedCount: 0,
                UpdatedCount: 0,
                UnchangedCount: snapshot.Assets.Count(a => string.Equals(a.RootId, root.RootId, StringComparison.Ordinal)),
                MissingCount: 0,
                CorruptedCount: 0,
                SkippedSecurityPaths: scan.SkippedSecurityPaths,
                Diagnostics: scan.Diagnostics);
        }

        AssetCatalogRootRecord onlineRoot = root with
        {
            IsOffline = false,
            LastScannedAtUtc = nowUtc
        };

        var existingForRoot = new Dictionary<string, AssetRecord>(AssetCatalogFileSystem.PathComparer);
        var otherRootAssets = new List<AssetRecord>();
        foreach (AssetRecord asset in snapshot.Assets)
        {
            if (string.Equals(asset.RootId, root.RootId, StringComparison.Ordinal))
            {
                if (!existingForRoot.TryAdd(asset.RelativePath, asset))
                    throw new AssetCatalogIntegrityException($"Multiple catalog assets occupy '{asset.RelativePath}' in root '{root.RootId}'.");
            }
            else
                otherRootAssets.Add(asset);
        }

        var workItems = new List<(AssetSourceFileEntry File, AssetRecord? Existing)>(scan.Files.Count);
        var seenRelPaths = new HashSet<string>(AssetCatalogFileSystem.PathComparer);

        foreach (AssetSourceFileEntry file in scan.Files)
        {
            seenRelPaths.Add(file.RelativePath);
            existingForRoot.TryGetValue(file.RelativePath, out AssetRecord? existing);
            workItems.Add((file, existing));
        }

        var indexedResults = new (AssetRecord Record, IndexDisposition Disposition)[workItems.Count];
        var concurrentDiagnostics = new ConcurrentBag<string>();

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = limits.MaxConcurrency,
            CancellationToken = cancellationToken
        };

        Parallel.For(0, workItems.Count, parallelOptions, i =>
        {
            (AssetSourceFileEntry file, AssetRecord? existing) = workItems[i];

            bool canReuseUnchanged =
                !forceRehash &&
                existing is not null &&
                existing.Metadata.ParseSucceeded &&
                string.Equals(existing.FullPath, file.FullPath, StringComparison.Ordinal) &&
                existing.Digest.Length == file.ByteLength &&
                existing.LastWriteTimeUtc == file.LastWriteTimeUtc &&
                existing.Availability is AssetAvailabilityStatus.Available or AssetAvailabilityStatus.OfflineRoot;

            if (canReuseUnchanged)
            {
                AssetRecord restored = existing!.Availability == AssetAvailabilityStatus.Available
                    ? existing
                    : existing with { Availability = AssetAvailabilityStatus.Available };
                // A texture may have appeared or disappeared without changing the model.
                var refreshed = AssetMetadataExtractor.RefreshDependencies(restored, onlineRoot.RootPath, limits);
                indexedResults[i] = ReferenceEquals(restored, refreshed)
                    ? (restored, IndexDisposition.Unchanged)
                    : (refreshed with { UpdatedAtUtc = nowUtc }, IndexDisposition.Updated);
                return;
            }

            try
            {
                (AssetContentFingerprint digest, DateTimeOffset verifiedWriteUtc) = _fileFingerprintReader is not null
                    ? _fileFingerprintReader(file.FullPath, limits, cancellationToken, onlineRoot.RootPath)
                    : AssetCatalogFileSystem.ComputeFileDigestVerified(
                        file.FullPath,
                        limits,
                        cancellationToken,
                        stopAtRoot: onlineRoot.RootPath);

                AssetExtractedMetadata metadata = AssetMetadataExtractor.ExtractFromFile(
                    file.FullPath,
                    onlineRoot.RootPath,
                    limits,
                    options.AnsiCodePage);

                // A full re-index of the same model must not replace relocation evidence with
                // whatever bytes now happen to occupy a dependency path.
                if (existing is not null && existing.Digest.Matches(digest) &&
                    existing.Dependencies.Any(d => d.ExpectedDigest.HasValue))
                {
                    var expected = existing.Dependencies.Where(d => d.ExpectedDigest.HasValue)
                        .ToLookup(d => d.RawReference, StringComparer.Ordinal);
                    metadata = metadata with
                    {
                        Dependencies = metadata.Dependencies.Select(d =>
                            expected[d.RawReference].FirstOrDefault() is { } previous
                                ? d with { ExpectedDigest = previous.ExpectedDigest } : d).ToArray()
                    };
                }

                AssetAvailabilityStatus status = metadata.ParseSucceeded
                    ? AssetAvailabilityStatus.Available
                    : AssetAvailabilityStatus.Corrupted;

                string fileName = Path.GetFileName(file.FullPath);
                string extension = Path.GetExtension(file.FullPath).ToLowerInvariant();

                AssetRecord record = existing is not null
                    ? existing with
                    {
                        FullPath = file.FullPath,
                        FileName = fileName,
                        Extension = extension,
                        Kind = metadata.Kind,
                        DisplayName = string.IsNullOrWhiteSpace(existing.DisplayName) ? metadata.DisplayName : existing.DisplayName,
                        SecondaryName = metadata.SecondaryName,
                        Digest = digest,
                        LastWriteTimeUtc = verifiedWriteUtc,
                        Availability = status,
                        UpdatedAtUtc = nowUtc,
                        Metadata = metadata,
                        Dependencies = metadata.Dependencies
                    }
                    : new AssetRecord
                    {
                        AssetId = Guid.NewGuid().ToString("N"),
                        RootId = onlineRoot.RootId,
                        StorageMode = AssetStorageMode.InPlace,
                        RelativePath = file.RelativePath,
                        FullPath = file.FullPath,
                        FileName = fileName,
                        Extension = extension,
                        Kind = metadata.Kind,
                        Category = metadata.Category,
                        DisplayName = metadata.DisplayName,
                        SecondaryName = metadata.SecondaryName,
                        Digest = digest,
                        LastWriteTimeUtc = verifiedWriteUtc,
                        Availability = status,
                        Tags = [],
                        IsFavorite = false,
                        AddedAtUtc = nowUtc,
                        UpdatedAtUtc = nowUtc,
                        Metadata = metadata,
                        Dependencies = metadata.Dependencies
                    };

                IndexDisposition disp = !metadata.ParseSucceeded
                    ? IndexDisposition.Corrupted
                    : existing is null
                        ? IndexDisposition.Added
                        : IndexDisposition.Updated;

                indexedResults[i] = (record, disp);
            }
            catch (Exception ex) when (ex is AssetCatalogSecurityException or IOException or UnauthorizedAccessException or InvalidDataException)
            {
                concurrentDiagnostics.Add($"Failed to index '{file.RelativePath}': {ex.Message}");
                AssetAvailabilityStatus failStatus = ex is AssetCatalogSecurityException or UnauthorizedAccessException
                    ? AssetAvailabilityStatus.SecurityRejected
                    : AssetAvailabilityStatus.Corrupted;

                AssetRecord fallbackRecord = existing is not null
                    ? existing with { Availability = failStatus, UpdatedAtUtc = nowUtc }
                    : new AssetRecord
                    {
                        AssetId = Guid.NewGuid().ToString("N"),
                        RootId = onlineRoot.RootId,
                        StorageMode = AssetStorageMode.InPlace,
                        RelativePath = file.RelativePath,
                        FullPath = file.FullPath,
                        FileName = Path.GetFileName(file.FullPath),
                        Extension = Path.GetExtension(file.FullPath).ToLowerInvariant(),
                        Kind = AssetMetadataExtractor.ClassifyByExtension(file.FullPath),
                        Category = AssetMetadataExtractor.DefaultCategoryForKind(AssetMetadataExtractor.ClassifyByExtension(file.FullPath)),
                        DisplayName = Path.GetFileNameWithoutExtension(file.FullPath),
                        Digest = AssetContentFingerprint.CreateSha256(0, AssetCatalogFileSystem.ComputeBytesSha256Hex(ReadOnlySpan<byte>.Empty)),
                        LastWriteTimeUtc = file.LastWriteTimeUtc,
                        Availability = failStatus,
                        AddedAtUtc = nowUtc,
                        UpdatedAtUtc = nowUtc,
                        Metadata = new AssetExtractedMetadata
                        {
                            Kind = AssetMetadataExtractor.ClassifyByExtension(file.FullPath),
                            Category = AssetMetadataExtractor.DefaultCategoryForKind(AssetMetadataExtractor.ClassifyByExtension(file.FullPath)),
                            DisplayName = Path.GetFileNameWithoutExtension(file.FullPath),
                            ParseSucceeded = false,
                            Diagnostics = [ex.Message]
                        }
                    };

                indexedResults[i] = (fallbackRecord, IndexDisposition.Corrupted);
            }
        });

        int added = 0, updated = 0, unchanged = 0, missing = 0, corrupted = 0;
        var mergedAssets = new List<AssetRecord>(otherRootAssets.Count + indexedResults.Length + existingForRoot.Count);
        mergedAssets.AddRange(otherRootAssets);

        foreach ((AssetRecord record, IndexDisposition disp) in indexedResults)
        {
            mergedAssets.Add(record);
            switch (disp)
            {
                case IndexDisposition.Added: added++; break;
                case IndexDisposition.Updated: updated++; break;
                case IndexDisposition.Unchanged: unchanged++; break;
                case IndexDisposition.Corrupted: corrupted++; break;
            }
        }

        // Preserve previously indexed assets that disappeared from disk as Missing (never drop user curation/IDs)
        foreach (KeyValuePair<string, AssetRecord> kvp in existingForRoot.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            if (seenRelPaths.Contains(kvp.Key))
                continue;

            if (scan.TruncatedByBudget)
            {
                mergedAssets.Add(kvp.Value);
                unchanged++;
            }
            else
            {
                mergedAssets.Add(kvp.Value with { Availability = AssetAvailabilityStatus.Missing });
                missing++;
            }
        }

        mergedAssets.Sort((a, b) =>
        {
            int rootCmp = StringComparer.Ordinal.Compare(a.RootId, b.RootId);
            if (rootCmp != 0) return rootCmp;
            int relCmp = StringComparer.Ordinal.Compare(a.RelativePath, b.RelativePath);
            if (relCmp != 0) return relCmp;
            return StringComparer.Ordinal.Compare(a.AssetId, b.AssetId);
        });

        var allDiagnostics = new List<string>(scan.Diagnostics);
        allDiagnostics.AddRange(concurrentDiagnostics.OrderBy(d => d, StringComparer.Ordinal));

        AssetCatalogSnapshot nextSnapshot = snapshot with
        {
            UpdatedAtUtc = nowUtc,
            Roots = ReplaceOrAppendRoot(snapshot.Roots, onlineRoot),
            Assets = mergedAssets
        };

        return new LocalRootIndexResult(
            onlineRoot,
            nextSnapshot,
            IsOffline: false,
            AddedCount: added,
            UpdatedCount: updated,
            UnchangedCount: unchanged,
            MissingCount: missing,
            CorruptedCount: corrupted,
            SkippedSecurityPaths: scan.SkippedSecurityPaths,
            Diagnostics: allDiagnostics);
    }

    private static IReadOnlyList<AssetCatalogRootRecord> ReplaceOrAppendRoot(
        IReadOnlyList<AssetCatalogRootRecord> roots,
        AssetCatalogRootRecord updated)
    {
        var list = new List<AssetCatalogRootRecord>(roots.Count + 1);
        bool replaced = false;
        foreach (AssetCatalogRootRecord r in roots)
        {
            if (string.Equals(r.RootId, updated.RootId, StringComparison.Ordinal))
            {
                list.Add(updated);
                replaced = true;
            }
            else
            {
                list.Add(r);
            }
        }

        if (!replaced)
            list.Add(updated);

        list.Sort((a, b) => StringComparer.Ordinal.Compare(a.RootId, b.RootId));
        return list;
    }

    private enum IndexDisposition
    {
        Added,
        Updated,
        Unchanged,
        Corrupted
    }
}
