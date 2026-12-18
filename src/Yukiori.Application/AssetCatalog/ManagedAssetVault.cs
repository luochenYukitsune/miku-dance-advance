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

    public string GetBlobRelativePath(AssetContentDigest digest, string extension)
    {
        string normalizedExt = NormalizeBlobExtension(extension);
        string prefix = digest.Sha256Hex[..2];
        return $"{BlobsDirectoryName}/{prefix}/{digest.Sha256Hex}{normalizedExt}";
    }

    public string GetBlobFullPath(AssetContentDigest digest, string extension)
    {
        string rel = GetBlobRelativePath(digest, extension);
        return Path.Combine(VaultDirectory, rel.Replace('/', Path.DirectorySeparatorChar));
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
        if (Limits.RejectReparsePoints)
            AssetCatalogFileSystem.EnsureNoReparsePoints(canonicalSource);

        if (!File.Exists(canonicalSource))
            throw new FileNotFoundException($"Cannot import missing source asset '{canonicalSource}'.", canonicalSource);

        string sourceDirectory = Path.GetDirectoryName(canonicalSource) ?? canonicalSource;
        string sourceRoot = string.IsNullOrWhiteSpace(options.SourceRootDirectory)
            ? sourceDirectory
            : AssetCatalogFileSystem.NormalizeFullPath(options.SourceRootDirectory);

        if (!AssetCatalogFileSystem.IsPathWithinRoot(sourceRoot, canonicalSource))
            throw new AssetCatalogSecurityException("Source asset path lies outside the declared source root directory.", canonicalSource);

        Directory.CreateDirectory(BlobsDirectory);
        if (Limits.RejectReparsePoints)
            AssetCatalogFileSystem.EnsureNoReparsePoints(BlobsDirectory, VaultDirectory);

        // 1. Verify & hash primary source file (64 KiB streaming + TOCTOU)
        (AssetContentDigest primaryDigest, DateTimeOffset sourceWriteUtc) =
            AssetCatalogFileSystem.ComputeFileDigestVerified(canonicalSource, Limits, cancellationToken);

        // 2. Extract read-only metadata & classify every dependency BEFORE committing any blob
        AssetExtractedMetadata metadata = AssetMetadataExtractor.ExtractFromFile(
            canonicalSource,
            sourceRoot,
            Limits,
            options.AnsiCodePage);

        var diagnostics = new List<string>(metadata.Diagnostics);
        var missingDeps = new List<AssetDependencyRecord>();

        // 3. Enforce strict security boundary (reject ../ escape & reparse points unconditionally)
        //    and apply MissingDependencyPolicy before writing blobs.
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
                missingDeps.Add(dep);
                diagnostics.Add(dep.Diagnostic ?? $"Missing dependency '{dep.RawReference}'.");
            }
        }

        if (missingDeps.Count > 0 && options.MissingDependencyPolicy == MissingDependencyPolicy.FailClosed)
        {
            string missingList = string.Join(", ", missingDeps.Select(d => d.RawReference));
            throw new AssetCatalogException($"Import failed closed due to {missingDeps.Count} missing dependency file(s): {missingList}");
        }

        // 4. Store primary blob content-addressed (deduplicates identical content; never overwrites different content)
        string fileName = Path.GetFileName(canonicalSource);
        string extension = Path.GetExtension(canonicalSource).ToLowerInvariant();
        string blobRelativePath = GetBlobRelativePath(primaryDigest, extension);
        string blobFullPath = GetBlobFullPath(primaryDigest, extension);

        bool primaryBlobExisted = StoreBlobIdempotent(canonicalSource, blobFullPath, primaryDigest, cancellationToken);

        // 5. Store all resolved dependencies content-addressed
        var finalDependencies = new List<AssetDependencyRecord>(metadata.Dependencies.Count);
        var importedDeps = new List<AssetDependencyRecord>();

        foreach (AssetDependencyRecord dep in metadata.Dependencies)
        {
            if (dep.Status == AssetDependencyStatus.Resolved && !string.IsNullOrWhiteSpace(dep.ResolvedFullPath))
            {
                (AssetContentDigest depDigest, _) = AssetCatalogFileSystem.ComputeFileDigestVerified(
                    dep.ResolvedFullPath,
                    Limits,
                    cancellationToken);

                string depExt = Path.GetExtension(dep.ResolvedFullPath).ToLowerInvariant();
                string depBlobFull = GetBlobFullPath(depDigest, depExt);
                StoreBlobIdempotent(dep.ResolvedFullPath, depBlobFull, depDigest, cancellationToken);

                AssetDependencyRecord vaultDep = dep with
                {
                    ResolvedFullPath = depBlobFull,
                    ExpectedDigest = depDigest
                };
                finalDependencies.Add(vaultDep);
                importedDeps.Add(vaultDep);
            }
            else
            {
                finalDependencies.Add(dep);
            }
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

            AssetRecord updatedExisting = existingMatch with
            {
                Tags = mergedTags,
                IsFavorite = existingMatch.IsFavorite || options.IsFavorite,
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
            WasDeduplicated: primaryBlobExisted,
            StoredBlobPath: blobFullPath,
            ImportedDependencies: importedDeps,
            MissingDependencies: missingDeps,
            Diagnostics: diagnostics);
    }

    private bool StoreBlobIdempotent(
        string sourceFullPath,
        string blobFullPath,
        AssetContentDigest expectedDigest,
        CancellationToken cancellationToken)
    {
        if (File.Exists(blobFullPath))
        {
            (AssetContentDigest existingDigest, _) = AssetCatalogFileSystem.ComputeFileDigestVerified(
                blobFullPath,
                Limits,
                cancellationToken);
            if (existingDigest != expectedDigest)
            {
                throw new AssetCatalogIntegrityException(
                    $"Existing vault blob '{blobFullPath}' failed SHA-256 verification (expected {expectedDigest.Sha256Hex}, observed {existingDigest.Sha256Hex}).");
            }

            return true;
        }

        AssetContentDigest copiedDigest = AssetCatalogFileSystem.CopyFileAtomicallyWithDigest(
            sourceFullPath,
            blobFullPath,
            Limits,
            cancellationToken);

        if (copiedDigest != expectedDigest)
        {
            throw new AssetCatalogSecurityException(
                $"TOCTOU violation: source content changed between initial verification and vault write for '{sourceFullPath}'.",
                sourceFullPath);
        }

        return false;
    }

    private static string NormalizeBlobExtension(string extension)
    {
        if (string.IsNullOrEmpty(extension))
            return ".bin";

        string lower = extension.ToLowerInvariant();
        if (lower.Length > 16 || lower[0] != '.')
            throw new AssetCatalogSecurityException($"Invalid blob extension '{extension}'.", extension);

        for (int i = 1; i < lower.Length; i++)
        {
            if (!char.IsAsciiLetterOrDigit(lower[i]))
                throw new AssetCatalogSecurityException($"Blob extension contains illegal character '{extension}'.", extension);
        }

        return lower;
    }
}
