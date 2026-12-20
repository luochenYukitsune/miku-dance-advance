// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Application.AssetCatalog;

/// <summary>
/// Content-addressed managed asset vault. Imports files into <c>blobs/&lt;prefix&gt;/&lt;sha256&gt;&lt;ext&gt;</c>
/// with SHA-256 deduplication, non-overwriting storage for same-name different-content assets,
/// explicit missing-dependency policy, and strict <c>../</c> path traversal rejection.
/// </summary>
public sealed class ManagedAssetVault
{
    public const string VaultRootId = "managed-vault";
    public const string BlobsDirectoryName = "blobs";

    public string VaultDirectory { get; }
    public string BlobsDirectory { get; }
    public AssetCatalogLimits Limits { get; }

    public ManagedAssetVault(string vaultDirectory, AssetCatalogLimits? limits = null)
    {
        Limits = limits ?? AssetCatalogLimits.Default;
        Limits.Validate();

        VaultDirectory = AssetCatalogFileSystem.NormalizeFullPath(vaultDirectory);
        BlobsDirectory = Path.Combine(VaultDirectory, BlobsDirectoryName);
    }

    public AssetCatalogRootRecord CreateRootRecord(DateTimeOffset? timestampUtc = null) => new()
    {
        RootId = VaultRootId,
        DisplayName = "Managed Vault",
        RootPath = VaultDirectory,
        SourceKind = AssetSourceKind.ManagedVault,
        IsOffline = false,
        AddedAtUtc = timestampUtc ?? DateTimeOffset.UtcNow,
        LastScannedAtUtc = timestampUtc ?? DateTimeOffset.UtcNow
    };

    public string GetBlobRelativePath(AssetContentFingerprint digest, string extension)
    {
        digest.Validate();
        if (!string.Equals(digest.Algorithm, AssetContentFingerprint.Sha256Algorithm, StringComparison.Ordinal)
            || !AssetContentFingerprint.IsValidSha256Hex(digest.Digest))
        {
            throw new ArgumentException("Managed vault blob digest must be a valid 64-character lowercase SHA-256 hex fingerprint.", nameof(digest));
        }

        string normalizedExt = NormalizeBlobExtension(extension);
        string prefix = digest.Digest[..2];
        return $"{BlobsDirectoryName}/{prefix}/{digest.Digest}{normalizedExt}";
    }

    public string GetBlobFullPath(AssetContentFingerprint digest, string extension)
    {
        string rel = GetBlobRelativePath(digest, extension);
        string fullPath = Path.Combine(VaultDirectory, rel.Replace('/', Path.DirectorySeparatorChar));
        if (!AssetCatalogFileSystem.IsPathWithinRoot(BlobsDirectory, fullPath))
            throw new AssetCatalogSecurityException("Resolved vault blob path escaped the managed blobs directory.", fullPath);
        return fullPath;
    }

    /// <summary>
    /// Imports a local source file (and its in-tree dependencies) into the content-addressed vault.
    /// Rejects any <c>../</c> root escape or reparse-point dependency regardless of <see cref="MissingDependencyPolicy"/>.
    /// </summary>
    public ManagedVaultImportResult ImportFile(
        string sourceFilePath,
        IReadOnlyList<AssetRecord>? existingVaultAssets = null,
        ManagedVaultImportOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new ManagedVaultImportOptions();
        string canonicalSource = AssetCatalogFileSystem.NormalizeFullPath(sourceFilePath);
        string sourceDirectory = Path.GetDirectoryName(canonicalSource) ?? canonicalSource;
        bool hasExplicitSourceRoot = !string.IsNullOrWhiteSpace(options.SourceRootDirectory);
        string sourceRoot = hasExplicitSourceRoot
            ? AssetCatalogFileSystem.NormalizeFullPath(options.SourceRootDirectory!)
            : sourceDirectory;
        string? sourceStopAtRoot = hasExplicitSourceRoot ? sourceRoot : null;

        if (!AssetCatalogFileSystem.IsPathWithinRoot(sourceRoot, canonicalSource))
            throw new AssetCatalogSecurityException("Source asset path lies outside the declared source root directory.", canonicalSource);

        if (Limits.RejectReparsePoints)
            AssetCatalogFileSystem.EnsureNoReparsePoints(canonicalSource, sourceStopAtRoot, Limits.FileAttributeReader);

        if (!File.Exists(canonicalSource))
            throw new FileNotFoundException($"Cannot import missing source asset '{canonicalSource}'.", canonicalSource);

        // 1. Verify & hash primary source file (64 KiB streaming + TOCTOU)
        (AssetContentFingerprint primaryDigest, DateTimeOffset sourceWriteUtc) =
            AssetCatalogFileSystem.ComputeFileDigestVerified(canonicalSource, Limits, cancellationToken, stopAtRoot: sourceStopAtRoot);

        // 2. Extract read-only metadata & classify every dependency BEFORE creating directories or committing any blob
        AssetExtractedMetadata metadata = AssetMetadataExtractor.ExtractFromFile(
            canonicalSource,
            sourceRoot,
            Limits,
            options.AnsiCodePage);

        var diagnostics = new List<string>(metadata.Diagnostics);
        var missingDeps = new List<AssetDependencyRecord>();

        // 3. Enforce strict security boundary (reject ../ escape & reparse points unconditionally),
        //    apply MissingDependencyPolicy, and pre-validate all blob extensions before touching blobs/.
        foreach (AssetDependencyRecord dep in metadata.Dependencies)
        {
            if (dep.Status is AssetDependencyStatus.OutOfRootRejected or AssetDependencyStatus.SecurityRejected)
            {
                throw new AssetCatalogSecurityException(
                    $"Import rejected: dependency '{dep.RawReference}' violates path containment or reparse-point policy ({dep.Diagnostic}).",
                    dep.RawReference);
            }

            if (dep.Status == AssetDependencyStatus.Missing)
            {
                missingDeps.Add(dep with { ResolvedFullPath = null });
                diagnostics.Add(dep.Diagnostic ?? $"Missing dependency '{dep.RawReference}'.");
            }
            else if (dep.Status == AssetDependencyStatus.Resolved && !string.IsNullOrWhiteSpace(dep.ResolvedFullPath))
            {
                _ = NormalizeBlobExtension(Path.GetExtension(dep.ResolvedFullPath).ToLowerInvariant());
            }
        }

        if (missingDeps.Count > 0 && options.MissingDependencyPolicy == MissingDependencyPolicy.FailClosed)
        {
            string missingList = string.Join(", ", missingDeps.Select(d => d.RawReference));
            throw new AssetCatalogException($"Import failed closed due to {missingDeps.Count} missing dependency file(s): {missingList}");
        }

        string fileName = Path.GetFileName(canonicalSource);
        string extension = Path.GetExtension(canonicalSource).ToLowerInvariant();
        string blobRelativePath = GetBlobRelativePath(primaryDigest, extension);
        string blobFullPath = GetBlobFullPath(primaryDigest, extension);

        // Ensure vault and blobs directory only AFTER all security, policy, and extension validations pass.
        if (Limits.RejectReparsePoints)
        {
            AssetCatalogFileSystem.EnsureNoReparsePoints(VaultDirectory, VaultDirectory, Limits.FileAttributeReader);
            AssetCatalogFileSystem.EnsureNoReparsePoints(BlobsDirectory, VaultDirectory, Limits.FileAttributeReader);
        }

        Directory.CreateDirectory(BlobsDirectory);
        if (Limits.RejectReparsePoints)
            AssetCatalogFileSystem.EnsureNoReparsePoints(BlobsDirectory, VaultDirectory, Limits.FileAttributeReader);

        // 4 & 5. Store primary blob and all resolved dependencies atomically; roll back any newly created blobs on failure.
        // A failed import may delete blobs it just published. Keep other importers from
        // adopting them until rollback is no longer possible, including across processes.
        using var vaultLock = AssetCatalogFileSystem.AcquireCatalogWriteLock(
            VaultDirectory, Limits.LockTimeout, Limits.RejectReparsePoints, cancellationToken,
            stopAtRoot: VaultDirectory, fileAttributeReader: Limits.FileAttributeReader);
        var newlyCreatedBlobs = new List<string>();
        var finalDependencies = new List<AssetDependencyRecord>(metadata.Dependencies.Count);
        var importedDeps = new List<AssetDependencyRecord>();

        try
        {
            bool primaryBlobExisted = StoreBlobIdempotent(
                canonicalSource,
                blobFullPath,
                primaryDigest,
                sourceStopAtRoot,
                cancellationToken);
            if (!primaryBlobExisted)
                newlyCreatedBlobs.Add(blobFullPath);

            foreach (AssetDependencyRecord dep in metadata.Dependencies)
            {
                if (dep.Status == AssetDependencyStatus.Resolved && !string.IsNullOrWhiteSpace(dep.ResolvedFullPath))
                {
                    (AssetContentFingerprint depDigest, _) = AssetCatalogFileSystem.ComputeFileDigestVerified(
                        dep.ResolvedFullPath,
                        Limits,
                        cancellationToken,
                        stopAtRoot: sourceStopAtRoot);

                    string depExt = Path.GetExtension(dep.ResolvedFullPath).ToLowerInvariant();
                    string depBlobFull = GetBlobFullPath(depDigest, depExt);
                    bool depBlobExisted = StoreBlobIdempotent(
                        dep.ResolvedFullPath,
                        depBlobFull,
                        depDigest,
                        sourceStopAtRoot,
                        cancellationToken);
                    if (!depBlobExisted)
                        newlyCreatedBlobs.Add(depBlobFull);

                    AssetDependencyRecord vaultDep = dep with
                    {
                        ResolvedFullPath = depBlobFull,
                        ExpectedDigest = depDigest
                    };
                    finalDependencies.Add(vaultDep);
                    importedDeps.Add(vaultDep);
                }
                else if (dep.Status == AssetDependencyStatus.Missing)
                {
                    finalDependencies.Add(dep with { ResolvedFullPath = null });
                }
                else
                {
                    finalDependencies.Add(dep);
                }
            }
        }
        catch
        {
            foreach (string createdPath in newlyCreatedBlobs)
                TryDeleteBlobSilently(createdPath);
            throw;
        }

        // 6. Deduplicate existing vault AssetRecord ONLY if content SHA-256 AND byte length match
        AssetRecord? existingMatch = existingVaultAssets?.FirstOrDefault(a =>
            a.StorageMode == AssetStorageMode.ManagedVault &&
            a.Digest == primaryDigest &&
            string.Equals(a.Extension, extension, StringComparison.OrdinalIgnoreCase));

        if (existingMatch is not null)
        {
            IReadOnlyList<string> mergedTags = options.InitialTags.Count == 0
                ? existingMatch.Tags
                : AssetCatalogQueryEngine.NormalizeTags(existingMatch.Tags.Concat(options.InitialTags));

            IReadOnlyList<AssetDependencyRecord> mergedDependencies = MergeVaultDependencies(existingMatch.Dependencies, finalDependencies);

            AssetRecord updatedExisting = existingMatch with
            {
                Tags = mergedTags,
                IsFavorite = existingMatch.IsFavorite || options.IsFavorite,
                Dependencies = mergedDependencies,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };

            return new ManagedVaultImportResult(
                updatedExisting,
                WasDeduplicated: true,
                StoredBlobPath: blobFullPath,
                ImportedDependencies: importedDeps,
                MissingDependencies: missingDeps,
                Diagnostics: diagnostics);
        }

        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        IReadOnlyList<string> normalizedTags = AssetCatalogQueryEngine.NormalizeTags(options.InitialTags);

        var assetRecord = new AssetRecord
        {
            AssetId = Guid.NewGuid().ToString("N"),
            RootId = VaultRootId,
            StorageMode = AssetStorageMode.ManagedVault,
            RelativePath = blobRelativePath,
            FullPath = blobFullPath,
            FileName = fileName,
            Extension = extension,
            Kind = metadata.Kind,
            Category = options.CategoryOverride ?? metadata.Category,
            DisplayName = string.IsNullOrWhiteSpace(options.DisplayNameOverride)
                ? metadata.DisplayName
                : options.DisplayNameOverride.Trim(),
            SecondaryName = metadata.SecondaryName,
            Digest = primaryDigest,
            LastWriteTimeUtc = sourceWriteUtc,
            Availability = metadata.ParseSucceeded ? AssetAvailabilityStatus.Available : AssetAvailabilityStatus.Corrupted,
            Tags = normalizedTags,
            IsFavorite = options.IsFavorite,
            AddedAtUtc = nowUtc,
            UpdatedAtUtc = nowUtc,
            Metadata = metadata,
            Dependencies = finalDependencies,
            Extensions = options.Extensions
        };

        return new ManagedVaultImportResult(
            assetRecord,
            WasDeduplicated: false,
            StoredBlobPath: blobFullPath,
            ImportedDependencies: importedDeps,
            MissingDependencies: missingDeps,
            Diagnostics: diagnostics);
    }

    private bool StoreBlobIdempotent(
        string sourceFullPath,
        string blobFullPath,
        AssetContentFingerprint expectedDigest,
        string? sourceStopAtRoot,
        CancellationToken cancellationToken)
    {
        if (File.Exists(blobFullPath))
        {
            VerifyExistingBlobDigest(blobFullPath, expectedDigest, cancellationToken);
            return true;
        }

        try
        {
            _ = AssetCatalogFileSystem.CopyFileAtomicallyWithDigest(
                sourceFullPath,
                blobFullPath,
                Limits,
                cancellationToken,
                sourceStopAtRoot: sourceStopAtRoot,
                destinationStopAtRoot: VaultDirectory,
                expectedDigest: expectedDigest,
                overwrite: false);
            return false;
        }
        catch (IOException) when (File.Exists(blobFullPath))
        {
            // Concurrent idempotent write published the same content-addressed blob first: verify its digest.
            VerifyExistingBlobDigest(blobFullPath, expectedDigest, cancellationToken);
            return true;
        }
    }

    private void VerifyExistingBlobDigest(
        string blobFullPath,
        AssetContentFingerprint expectedDigest,
        CancellationToken cancellationToken)
    {
        (AssetContentFingerprint existingDigest, _) = AssetCatalogFileSystem.ComputeFileDigestVerified(
            blobFullPath,
            Limits,
            cancellationToken,
            stopAtRoot: VaultDirectory);
        if (existingDigest != expectedDigest)
        {
            throw new AssetCatalogIntegrityException(
                $"Existing vault blob '{blobFullPath}' failed SHA-256 verification (expected {expectedDigest.Digest}, observed {existingDigest.Digest}).");
        }
    }

    private static IReadOnlyList<AssetDependencyRecord> MergeVaultDependencies(
        IReadOnlyList<AssetDependencyRecord> existingDeps,
        IReadOnlyList<AssetDependencyRecord> newDeps)
    {
        if (existingDeps.Count == 0)
            return newDeps;
        if (newDeps.Count == 0)
            return existingDeps;

        var newByKey = new Dictionary<string, AssetDependencyRecord>(AssetCatalogFileSystem.PathComparer);
        foreach (AssetDependencyRecord dep in newDeps)
        {
            string key = (dep.NormalizedRelativePath ?? dep.RawReference) + "|" + dep.Kind;
            newByKey[key] = dep;
        }

        var merged = new List<AssetDependencyRecord>(Math.Max(existingDeps.Count, newDeps.Count));
        var seen = new HashSet<string>(AssetCatalogFileSystem.PathComparer);
        foreach (AssetDependencyRecord oldDep in existingDeps)
        {
            string key = (oldDep.NormalizedRelativePath ?? oldDep.RawReference) + "|" + oldDep.Kind;
            seen.Add(key);
            if (oldDep.Status != AssetDependencyStatus.Resolved &&
                newByKey.TryGetValue(key, out AssetDependencyRecord? healed) &&
                healed.Status == AssetDependencyStatus.Resolved)
            {
                merged.Add(healed);
            }
            else
            {
                merged.Add(oldDep);
            }
        }

        foreach (AssetDependencyRecord dep in newDeps)
        {
            string key = (dep.NormalizedRelativePath ?? dep.RawReference) + "|" + dep.Kind;
            if (seen.Add(key))
                merged.Add(dep);
        }

        return merged;
    }

    private static void TryDeleteBlobSilently(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string NormalizeBlobExtension(string extension)
    {
        if (string.IsNullOrEmpty(extension))
            return ".bin";

        string lower = extension.ToLowerInvariant();
        if (lower.Length is < 2 or > 16 || lower[0] != '.')
            throw new AssetCatalogSecurityException($"Invalid blob extension '{extension}'.", extension);

        for (int i = 1; i < lower.Length; i++)
        {
            if (!char.IsAsciiLetterOrDigit(lower[i]))
                throw new AssetCatalogSecurityException($"Blob extension contains illegal character '{extension}'.", extension);
        }

        return lower;
    }
}
