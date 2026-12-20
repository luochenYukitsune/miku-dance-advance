// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yukiori.Application.AssetCatalog;

/// <summary>
/// Content-addressed atomic snapshot store persisting <c>head.json</c> and <c>snapshots/&lt;sha256&gt;.json</c>.
/// Enforces fail-closed tamper rejection, explicit previous-snapshot recovery, lossless unknown
/// <c>extensions</c> round-trip, <c>minimumReaderVersion</c> gating, and <c>catalog.lock</c> process locking.
/// </summary>
public sealed class AssetCatalogSnapshotStore
{
    public const string HeadFileName = "head.json";
    public const string SnapshotsDirectoryName = "snapshots";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly JsonSerializerOptions SerializerOptions = CreateSerializerOptions();

    public string CatalogDirectory { get; }
    public string HeadFilePath { get; }
    public string SnapshotsDirectoryPath { get; }
    public AssetCatalogLimits Limits { get; }

    public AssetCatalogSnapshotStore(string catalogDirectory, AssetCatalogLimits? limits = null)
    {
        Limits = limits ?? AssetCatalogLimits.Default;
        Limits.Validate();

        CatalogDirectory = AssetCatalogFileSystem.NormalizeFullPath(catalogDirectory);
        HeadFilePath = Path.Combine(CatalogDirectory, HeadFileName);
        SnapshotsDirectoryPath = Path.Combine(CatalogDirectory, SnapshotsDirectoryName);
    }

    public bool HasCommittedHead => File.Exists(HeadFilePath);

    /// <summary>
    /// Loads and verifies the current snapshot pointed to by <c>head.json</c>.
    /// Fails closed on any tamper, truncation, version mismatch, or malformed JSON; never falls back silently.
    /// </summary>
    public AssetCatalogSnapshot LoadCurrent()
    {
        AssetCatalogSnapshot? loaded = TryLoadCurrent();
        if (loaded is null)
            throw new AssetCatalogIntegrityException($"No committed catalog head found at '{HeadFilePath}'.");

        return loaded;
    }

    /// <summary>
    /// Returns null only when <c>head.json</c> does not exist yet. If <c>head.json</c> exists and is tampered,
    /// corrupted, or requires a newer reader version, throws fail-closed.
    /// </summary>
    public AssetCatalogSnapshot? TryLoadCurrent()
    {
        if (!File.Exists(HeadFilePath))
            return null;

        (AssetCatalogHeadPointer head, AssetCatalogSnapshot snapshot) = LoadAndVerifyHeadAndSnapshot();
        _ = head;
        return snapshot;
    }

    public AssetCatalogHeadPointer? TryLoadHeadPointer()
    {
        if (!File.Exists(HeadFilePath))
            return null;

        return ReadAndValidateHeadPointer();
    }

    /// <summary>
    /// Atomically commits a new content-addressed snapshot and updates <c>head.json</c> under <c>catalog.lock</c>.
    /// </summary>
    public AssetCatalogCommitResult Commit(
        AssetCatalogSnapshot snapshot,
        long? expectedRevision = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ValidateMinimumReaderVersion(snapshot.MinimumReaderVersion);

        using CatalogWriteLock writeLock = AssetCatalogFileSystem.AcquireCatalogWriteLock(
            CatalogDirectory,
            Limits.LockTimeout,
            Limits.RejectReparsePoints,
            cancellationToken,
            stopAtRoot: CatalogDirectory,
            fileAttributeReader: Limits.FileAttributeReader);

        if (Limits.RejectReparsePoints)
            AssetCatalogFileSystem.EnsureNoReparsePoints(SnapshotsDirectoryPath, CatalogDirectory, Limits.FileAttributeReader);
        Directory.CreateDirectory(SnapshotsDirectoryPath);
        if (Limits.RejectReparsePoints)
            AssetCatalogFileSystem.EnsureNoReparsePoints(SnapshotsDirectoryPath, CatalogDirectory, Limits.FileAttributeReader);

        AssetCatalogHeadPointer? currentHead = null;
        if (File.Exists(HeadFilePath))
            currentHead = ReadAndValidateHeadPointer();

        long actualRevision = currentHead?.Revision ?? 0;
        if (expectedRevision.HasValue && expectedRevision.Value != actualRevision)
        {
            throw new AssetCatalogIntegrityException(
                $"Optimistic concurrency conflict: expected catalog revision {expectedRevision.Value}, but disk head is at revision {actualRevision}.");
        }

        // Explicit recovery restores historical revision numbers. A later, different head
        // can therefore have the same revision as the snapshot that the caller edited.
        if (expectedRevision.HasValue && snapshot.BaseSnapshotSha256 is { } expectedHash &&
            !string.Equals(expectedHash, currentHead?.SnapshotSha256, StringComparison.Ordinal))
            throw new AssetCatalogIntegrityException("Catalog content changed since the snapshot was loaded.");

        long nextRevision = checked(actualRevision + 1);
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;

        AssetCatalogSnapshot normalizedSnapshot = snapshot with
        {
            Format = AssetCatalogSchema.Format,
            SchemaVersion = AssetCatalogSchema.CurrentSchemaVersion,
            MinimumReaderVersion = Math.Max(1, snapshot.MinimumReaderVersion),
            Revision = nextRevision,
            UpdatedAtUtc = snapshot.UpdatedAtUtc == default ? nowUtc : snapshot.UpdatedAtUtc,
            Extensions = CloneExtensionMap(snapshot.Extensions)
        };

        byte[] snapshotBytes = SerializeSnapshot(normalizedSnapshot);
        if (snapshotBytes.Length > Limits.MaxSnapshotBytes)
            throw new InvalidDataException($"Serialized snapshot ({snapshotBytes.Length} bytes) exceeds MaxSnapshotBytes ({Limits.MaxSnapshotBytes} bytes).");

        string snapshotSha256 = AssetCatalogFileSystem.ComputeBytesSha256Hex(snapshotBytes);
        string snapshotFilePath = GetSnapshotFilePath(snapshotSha256);

        if (File.Exists(snapshotFilePath))
        {
            byte[] existingBytes = AssetCatalogFileSystem.ReadBoundedBytes(snapshotFilePath, Limits.MaxSnapshotBytes, Limits.RejectReparsePoints, stopAtRoot: CatalogDirectory, fileAttributeReader: Limits.FileAttributeReader);
            string existingHash = AssetCatalogFileSystem.ComputeBytesSha256Hex(existingBytes);
            if (!string.Equals(existingHash, snapshotSha256, StringComparison.Ordinal))
                throw new AssetCatalogIntegrityException($"Existing content-addressed snapshot file '{snapshotFilePath}' failed SHA-256 verification.");
        }
        else
        {
            AssetCatalogFileSystem.WriteBytesAtomically(snapshotFilePath, snapshotBytes, Limits.RejectReparsePoints, stopAtRoot: CatalogDirectory, fileAttributeReader: Limits.FileAttributeReader);
        }

        var nextHead = new AssetCatalogHeadPointer
        {
            Format = AssetCatalogSchema.Format,
            SchemaVersion = AssetCatalogSchema.CurrentSchemaVersion,
            MinimumReaderVersion = normalizedSnapshot.MinimumReaderVersion,
            Revision = nextRevision,
            SnapshotSha256 = snapshotSha256,
            SnapshotByteLength = snapshotBytes.Length,
            PreviousSnapshotSha256 = currentHead?.SnapshotSha256,
            PreviousRevision = currentHead?.Revision,
            CommittedAtUtc = nowUtc,
            Extensions = CloneExtensionMap(currentHead?.Extensions)
        };

        byte[] headBytes = SerializeHead(nextHead);
        AssetCatalogFileSystem.WriteBytesAtomically(HeadFilePath, headBytes, Limits.RejectReparsePoints, stopAtRoot: CatalogDirectory, fileAttributeReader: Limits.FileAttributeReader);

        PruneOldSnapshotsUnlocked(nextHead);
        return new AssetCatalogCommitResult(nextHead, normalizedSnapshot with { BaseSnapshotSha256 = snapshotSha256 }, snapshotFilePath);
    }

    /// <summary>
    /// Explicitly recovers the catalog head to the previous verified snapshot recorded in <c>head.json</c>.
    /// Throws fail-closed if no previous snapshot exists or if the previous snapshot fails integrity or version checks.
    /// </summary>
    public AssetCatalogRecoveryResult RecoverPreviousSnapshot(CancellationToken cancellationToken = default)
    {
        using CatalogWriteLock writeLock = AssetCatalogFileSystem.AcquireCatalogWriteLock(
            CatalogDirectory,
            Limits.LockTimeout,
            Limits.RejectReparsePoints,
            cancellationToken,
            stopAtRoot: CatalogDirectory,
            fileAttributeReader: Limits.FileAttributeReader);

        if (!File.Exists(HeadFilePath))
            throw new AssetCatalogIntegrityException($"Cannot recover previous snapshot: '{HeadFilePath}' does not exist.");

        AssetCatalogHeadPointer currentHead = ReadAndValidateHeadPointer();
        if (string.IsNullOrWhiteSpace(currentHead.PreviousSnapshotSha256))
            throw new AssetCatalogIntegrityException("Current catalog head has no recorded previousSnapshotSha256 to recover.");

        return RecoverToHashUnlocked(
            currentHead.PreviousSnapshotSha256,
            replacedSha256: currentHead.SnapshotSha256,
            currentHeadExtensions: currentHead.Extensions);
    }

    /// <summary>
    /// Explicitly recovers the catalog head to a specific content-addressed snapshot hash after full verification.
    /// </summary>
    public AssetCatalogRecoveryResult RecoverFromSnapshotHash(
        string targetSnapshotSha256,
        CancellationToken cancellationToken = default)
    {
        if (!AssetContentFingerprint.IsValidSha256Hex(targetSnapshotSha256))
            throw new ArgumentException("Target snapshot hash must be a 64-character lowercase SHA-256 hex string.", nameof(targetSnapshotSha256));

        using CatalogWriteLock writeLock = AssetCatalogFileSystem.AcquireCatalogWriteLock(
            CatalogDirectory,
            Limits.LockTimeout,
            Limits.RejectReparsePoints,
            cancellationToken,
            stopAtRoot: CatalogDirectory,
            fileAttributeReader: Limits.FileAttributeReader);

        string? replaced = null;
        IReadOnlyDictionary<string, JsonElement>? headExtensions = null;
        if (File.Exists(HeadFilePath))
        {
            try
            {
                AssetCatalogHeadPointer existing = ReadAndValidateHeadPointer();
                replaced = existing.SnapshotSha256;
                headExtensions = existing.Extensions;
            }
            catch (AssetCatalogIntegrityException)
            {
                // Head may be corrupted when operator explicitly supplies a verified target hash.
            }
        }

        return RecoverToHashUnlocked(targetSnapshotSha256, replaced, headExtensions);
    }

    public string GetSnapshotFilePath(string sha256Hex)
    {
        if (!AssetContentFingerprint.IsValidSha256Hex(sha256Hex))
            throw new ArgumentException("Snapshot hash must be a 64-character lowercase SHA-256 hex string.", nameof(sha256Hex));

        return Path.Combine(SnapshotsDirectoryPath, sha256Hex + ".json");
    }

    private AssetCatalogRecoveryResult RecoverToHashUnlocked(
        string targetSha256,
        string? replacedSha256,
        IReadOnlyDictionary<string, JsonElement>? currentHeadExtensions)
    {
        string targetPath = GetSnapshotFilePath(targetSha256);
        if (!File.Exists(targetPath))
            throw new AssetCatalogIntegrityException($"Recovery target snapshot file does not exist: '{targetPath}'.");

        byte[] rawBytes = AssetCatalogFileSystem.ReadBoundedBytes(targetPath, Limits.MaxSnapshotBytes, Limits.RejectReparsePoints, stopAtRoot: CatalogDirectory, fileAttributeReader: Limits.FileAttributeReader);
        string actualSha = AssetCatalogFileSystem.ComputeBytesSha256Hex(rawBytes);
        if (!string.Equals(actualSha, targetSha256, StringComparison.Ordinal))
            throw new AssetCatalogIntegrityException($"Recovery target snapshot '{targetPath}' failed SHA-256 verification (expected {targetSha256}, observed {actualSha}).");

        AssetCatalogSnapshot recoveredSnapshot = DeserializeAndValidateSnapshot(rawBytes) with { BaseSnapshotSha256 = actualSha };
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;

        var recoveredHead = new AssetCatalogHeadPointer
        {
            Format = AssetCatalogSchema.Format,
            SchemaVersion = recoveredSnapshot.SchemaVersion,
            MinimumReaderVersion = recoveredSnapshot.MinimumReaderVersion,
            Revision = recoveredSnapshot.Revision,
            SnapshotSha256 = targetSha256,
            SnapshotByteLength = rawBytes.Length,
            PreviousSnapshotSha256 = null,
            PreviousRevision = null,
            CommittedAtUtc = nowUtc,
            Extensions = CloneExtensionMap(currentHeadExtensions)
        };

        byte[] headBytes = SerializeHead(recoveredHead);
        AssetCatalogFileSystem.WriteBytesAtomically(HeadFilePath, headBytes, Limits.RejectReparsePoints, stopAtRoot: CatalogDirectory, fileAttributeReader: Limits.FileAttributeReader);

        var diagnostics = new List<string>
        {
            $"Explicitly recovered catalog head to verified snapshot '{targetSha256}' (revision {recoveredSnapshot.Revision})."
        };
        if (!string.IsNullOrWhiteSpace(replacedSha256))
            diagnostics.Add($"Replaced previous head pointer '{replacedSha256}'.");

        return new AssetCatalogRecoveryResult(recoveredHead, recoveredSnapshot, replacedSha256, diagnostics);
    }

    private (AssetCatalogHeadPointer Head, AssetCatalogSnapshot Snapshot) LoadAndVerifyHeadAndSnapshot()
    {
        AssetCatalogHeadPointer head = ReadAndValidateHeadPointer();
        string snapshotPath = GetSnapshotFilePath(head.SnapshotSha256);
        if (!File.Exists(snapshotPath))
            throw new AssetCatalogIntegrityException($"Head references missing snapshot file '{snapshotPath}'.");

        byte[] snapshotBytes = AssetCatalogFileSystem.ReadBoundedBytes(snapshotPath, Limits.MaxSnapshotBytes, Limits.RejectReparsePoints, stopAtRoot: CatalogDirectory, fileAttributeReader: Limits.FileAttributeReader);
        if (snapshotBytes.LongLength != head.SnapshotByteLength)
        {
            throw new AssetCatalogIntegrityException(
                $"Snapshot byte length mismatch for '{head.SnapshotSha256}': head declares {head.SnapshotByteLength} bytes, disk has {snapshotBytes.LongLength} bytes.");
        }

        string computedSha = AssetCatalogFileSystem.ComputeBytesSha256Hex(snapshotBytes);
        if (!string.Equals(computedSha, head.SnapshotSha256, StringComparison.Ordinal))
        {
            throw new AssetCatalogIntegrityException(
                $"Snapshot SHA-256 tamper detected: head expects '{head.SnapshotSha256}', computed '{computedSha}'.");
        }

        AssetCatalogSnapshot snapshot = DeserializeAndValidateSnapshot(snapshotBytes);
        if (snapshot.Revision != head.Revision)
        {
            throw new AssetCatalogIntegrityException(
                $"Snapshot revision mismatch: head declares revision {head.Revision}, snapshot contains revision {snapshot.Revision}.");
        }

        return (head, snapshot with { BaseSnapshotSha256 = computedSha });
    }

    private AssetCatalogHeadPointer ReadAndValidateHeadPointer()
    {
        byte[] headBytes;
        try
        {
            headBytes = AssetCatalogFileSystem.ReadBoundedBytes(HeadFilePath, Limits.MaxSnapshotBytes, Limits.RejectReparsePoints, stopAtRoot: CatalogDirectory, fileAttributeReader: Limits.FileAttributeReader);
        }
        catch (AssetCatalogSecurityException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            throw new AssetCatalogIntegrityException($"Failed to read catalog head '{HeadFilePath}': {ex.Message}", ex);
        }

        try
        {
            // Validate UTF-8, strict JSON syntax, duplicate keys, format, and minimumReaderVersion
            // BEFORE strongly-typed deserialization so newer schema/enum versions throw AssetCatalogVersionException.
            ValidateStrictJsonAndHeader(headBytes, "catalog head");
            HeadDto? dto = JsonSerializer.Deserialize<HeadDto>(headBytes, SerializerOptions);
            if (dto is null)
                throw new AssetCatalogIntegrityException("Catalog head JSON deserialized to null.");

            if (!string.Equals(dto.Format, AssetCatalogSchema.Format, StringComparison.Ordinal))
                throw new AssetCatalogIntegrityException($"Unsupported catalog head format '{dto.Format}'.");

            ValidateMinimumReaderVersion(dto.MinimumReaderVersion);

            if (dto.Revision < 1)
                throw new AssetCatalogIntegrityException($"Catalog head revision must be positive (observed {dto.Revision}).");
            if (!AssetContentFingerprint.IsValidSha256Hex(dto.SnapshotSha256))
                throw new AssetCatalogIntegrityException($"Catalog head snapshotSha256 is invalid: '{dto.SnapshotSha256}'.");
            if (dto.SnapshotByteLength <= 0 || dto.SnapshotByteLength > Limits.MaxSnapshotBytes)
                throw new AssetCatalogIntegrityException($"Catalog head snapshotByteLength ({dto.SnapshotByteLength}) is out of bounds.");
            if (dto.PreviousSnapshotSha256 is not null && !AssetContentFingerprint.IsValidSha256Hex(dto.PreviousSnapshotSha256))
                throw new AssetCatalogIntegrityException($"Catalog head previousSnapshotSha256 is invalid: '{dto.PreviousSnapshotSha256}'.");

            return new AssetCatalogHeadPointer
            {
                Format = dto.Format,
                SchemaVersion = dto.SchemaVersion,
                MinimumReaderVersion = dto.MinimumReaderVersion,
                Revision = dto.Revision,
                SnapshotSha256 = dto.SnapshotSha256,
                SnapshotByteLength = dto.SnapshotByteLength,
                PreviousSnapshotSha256 = dto.PreviousSnapshotSha256,
                PreviousRevision = dto.PreviousRevision,
                CommittedAtUtc = dto.CommittedAtUtc,
                Extensions = MergeExtensions(dto.Extensions, dto.OverflowExtensions)
            };
        }
        catch (AssetCatalogVersionException)
        {
            throw;
        }
        catch (AssetCatalogIntegrityException)
        {
            throw;
        }
        catch (JsonException ex)
        {
            throw new AssetCatalogIntegrityException($"Catalog head JSON is malformed: {ex.Message}", ex);
        }
    }

    private AssetCatalogSnapshot DeserializeAndValidateSnapshot(byte[] rawBytes)
    {
        try
        {
            // Validate UTF-8, strict JSON syntax, duplicate keys, format, and minimumReaderVersion
            // BEFORE strongly-typed deserialization so future enum values throw AssetCatalogVersionException.
            ValidateStrictJsonAndHeader(rawBytes, "catalog snapshot");
            SnapshotDto? dto = JsonSerializer.Deserialize<SnapshotDto>(rawBytes, SerializerOptions);
            if (dto is null)
                throw new AssetCatalogIntegrityException("Catalog snapshot JSON deserialized to null.");

            if (!string.Equals(dto.Format, AssetCatalogSchema.Format, StringComparison.Ordinal))
                throw new AssetCatalogIntegrityException($"Unsupported catalog snapshot format '{dto.Format}'.");

            ValidateMinimumReaderVersion(dto.MinimumReaderVersion);

            if (dto.Revision < 1)
                throw new AssetCatalogIntegrityException($"Catalog snapshot revision must be positive (observed {dto.Revision}).");

            var roots = (dto.Roots ?? []).Select(r =>
            {
                if (r is null)
                    throw new AssetCatalogIntegrityException("Catalog snapshot contains a null root entry.");
                return new AssetCatalogRootRecord
                {
                    RootId = r.RootId ?? throw new AssetCatalogIntegrityException("Root missing rootId."),
                    DisplayName = r.DisplayName ?? string.Empty,
                    RootPath = r.RootPath ?? throw new AssetCatalogIntegrityException("Root missing rootPath."),
                    SourceKind = r.SourceKind,
                    IsOffline = r.IsOffline,
                    AddedAtUtc = r.AddedAtUtc,
                    LastScannedAtUtc = r.LastScannedAtUtc,
                    Extensions = MergeExtensions(r.Extensions, r.OverflowExtensions)
                };
            }).ToArray();

            var assets = (dto.Assets ?? []).Select(a =>
            {
                if (a is null)
                    throw new AssetCatalogIntegrityException("Catalog snapshot contains a null asset entry.");
                return new AssetRecord
                {
                    AssetId = a.AssetId ?? throw new AssetCatalogIntegrityException("Asset missing assetId."),
                    RootId = a.RootId ?? throw new AssetCatalogIntegrityException("Asset missing rootId."),
                    StorageMode = a.StorageMode,
                    RelativePath = a.RelativePath ?? throw new AssetCatalogIntegrityException("Asset missing relativePath."),
                    FullPath = a.FullPath ?? throw new AssetCatalogIntegrityException("Asset missing fullPath."),
                    FileName = a.FileName ?? string.Empty,
                    Extension = a.Extension ?? string.Empty,
                    Kind = a.Kind,
                    Category = a.Category,
                    DisplayName = a.DisplayName ?? string.Empty,
                    SecondaryName = a.SecondaryName,
                    Digest = ValidateFingerprint(a.Digest, "Asset missing digest."),
                    LastWriteTimeUtc = a.LastWriteTimeUtc,
                    Availability = a.Availability,
                    Tags = a.Tags?.Where(t => t is not null).ToArray() ?? [],
                    IsFavorite = a.IsFavorite,
                    AddedAtUtc = a.AddedAtUtc,
                    UpdatedAtUtc = a.UpdatedAtUtc,
                    Metadata = a.Metadata?.ToMetadata() ?? throw new AssetCatalogIntegrityException("Asset missing metadata."),
                    Dependencies = (a.Dependencies ?? []).Select(d =>
                        d is null
                            ? throw new AssetCatalogIntegrityException("Asset contains a null dependency entry.")
                            : d.ToRecord()).ToArray(),
                    Extensions = MergeExtensions(a.Extensions, a.OverflowExtensions)
                };
            }).ToArray();

            var refs = (dto.ProjectReferences ?? []).Select(p =>
            {
                if (p is null)
                    throw new AssetCatalogIntegrityException("Catalog snapshot contains a null projectReference entry.");
                return new ProjectAssetReferenceRecord
                {
                    ProjectId = p.ProjectId ?? throw new AssetCatalogIntegrityException("ProjectReference missing projectId."),
                    ProjectName = p.ProjectName ?? string.Empty,
                    ProjectPath = p.ProjectPath,
                    ActorSlotId = p.ActorSlotId ?? throw new AssetCatalogIntegrityException("ProjectReference missing actorSlotId."),
                    ActorDisplayName = p.ActorDisplayName ?? string.Empty,
                    AssetId = p.AssetId ?? throw new AssetCatalogIntegrityException("ProjectReference missing assetId."),
                    ExpectedDigest = ValidateFingerprint(p.ExpectedDigest, "ProjectReference missing expectedDigest."),
                    ExpectedDependencyDigests = p.ExpectedDependencyDigests?.ToDictionary(
                        kvp => kvp.Key,
                        kvp => ValidateFingerprint(kvp.Value, $"ProjectReference expectedDependencyDigests contains null value for '{kvp.Key}'."),
                        StringComparer.Ordinal),
                    RegisteredAtUtc = p.RegisteredAtUtc,
                    Extensions = MergeExtensions(p.Extensions, p.OverflowExtensions)
                };
            }).ToArray();

            return new AssetCatalogSnapshot
            {
                Format = dto.Format,
                SchemaVersion = dto.SchemaVersion,
                MinimumReaderVersion = dto.MinimumReaderVersion,
                Revision = dto.Revision,
                UpdatedAtUtc = dto.UpdatedAtUtc,
                Roots = roots,
                Assets = assets,
                ProjectReferences = refs,
                Extensions = MergeExtensions(dto.Extensions, dto.OverflowExtensions)
            };
        }
        catch (AssetCatalogVersionException)
        {
            throw;
        }
        catch (AssetCatalogIntegrityException)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new AssetCatalogIntegrityException($"Catalog snapshot JSON is malformed or invalid: {ex.Message}", ex);
        }
    }

    private void PruneOldSnapshotsUnlocked(AssetCatalogHeadPointer head)
    {
        if (!Directory.Exists(SnapshotsDirectoryPath))
            return;

        var protectedNames = new HashSet<string>(AssetCatalogFileSystem.PathComparer)
        {
            head.SnapshotSha256 + ".json"
        };
        if (!string.IsNullOrWhiteSpace(head.PreviousSnapshotSha256))
            protectedNames.Add(head.PreviousSnapshotSha256 + ".json");

        FileInfo[] snapshotFiles = new DirectoryInfo(SnapshotsDirectoryPath)
            .GetFiles("*.json", SearchOption.TopDirectoryOnly)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .ThenBy(f => f.Name, StringComparer.Ordinal)
            .ToArray();

        if (snapshotFiles.Length <= Limits.MaxRetainedSnapshots)
            return;

        int remaining = snapshotFiles.Length;
        for (int i = snapshotFiles.Length - 1; i >= 0 && remaining > Limits.MaxRetainedSnapshots; i--)
        {
            FileInfo candidate = snapshotFiles[i];
            if (protectedNames.Contains(candidate.Name))
                continue;

            try
            {
                candidate.Delete();
                remaining--;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static void ValidateMinimumReaderVersion(int minimumReaderVersion)
    {
        if (minimumReaderVersion < 1)
            throw new AssetCatalogIntegrityException($"Invalid minimumReaderVersion {minimumReaderVersion}.");
        if (minimumReaderVersion > AssetCatalogSchema.MaxSupportedReaderVersion)
            throw new AssetCatalogVersionException(minimumReaderVersion, AssetCatalogSchema.MaxSupportedReaderVersion);
    }

    private static void ValidateStrictJsonAndHeader(ReadOnlySpan<byte> utf8Json, string documentKind)
    {
        try
        {
            _ = StrictUtf8.GetCharCount(utf8Json);
        }
        catch (DecoderFallbackException ex)
        {
            throw new AssetCatalogIntegrityException($"Invalid UTF-8 byte sequence in {documentKind}: {ex.Message}", ex);
        }

        var reader = new Utf8JsonReader(utf8Json, new JsonReaderOptions
        {
            AllowTrailingCommas = false,
            CommentHandling = JsonCommentHandling.Disallow,
            MaxDepth = 64
        });

        var objectKeyStacks = new Stack<HashSet<string>>();
        bool sawRoot = false;
        string? pendingTopLevelKey = null;
        string? observedFormat = null;
        int? observedMinReaderVersion = null;
        bool minReaderVersionMalformed = false;

        while (reader.Read())
        {
            if (!sawRoot)
            {
                sawRoot = true;
                if (reader.TokenType != JsonTokenType.StartObject)
                    throw new AssetCatalogIntegrityException($"Expected JSON object root for {documentKind}.");
            }

            if (pendingTopLevelKey is not null)
            {
                string key = pendingTopLevelKey;
                pendingTopLevelKey = null;
                if (string.Equals(key, "format", StringComparison.Ordinal))
                {
                    observedFormat = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                }
                else if (string.Equals(key, "minimumReaderVersion", StringComparison.Ordinal))
                {
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int ver))
                        observedMinReaderVersion = ver;
                    else
                        minReaderVersionMalformed = true;
                }
            }

            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                    objectKeyStacks.Push(new HashSet<string>(StringComparer.Ordinal));
                    break;
                case JsonTokenType.EndObject:
                    if (objectKeyStacks.Count > 0)
                        objectKeyStacks.Pop();
                    break;
                case JsonTokenType.PropertyName:
                    string key = reader.GetString()!;
                    if (objectKeyStacks.Count > 0 && !objectKeyStacks.Peek().Add(key))
                        throw new AssetCatalogIntegrityException($"Duplicate JSON property '{key}' rejected.");
                    if (reader.CurrentDepth == 1)
                        pendingTopLevelKey = key;
                    break;
            }
        }

        if (!sawRoot)
            throw new AssetCatalogIntegrityException($"Empty JSON payload for {documentKind}.");
        if (!string.Equals(observedFormat, AssetCatalogSchema.Format, StringComparison.Ordinal))
            throw new AssetCatalogIntegrityException($"Unsupported {documentKind} format '{observedFormat}'.");
        if (minReaderVersionMalformed || !observedMinReaderVersion.HasValue)
            throw new AssetCatalogIntegrityException($"Missing or invalid minimumReaderVersion in {documentKind}.");

        ValidateMinimumReaderVersion(observedMinReaderVersion.Value);
    }

    private static byte[] SerializeSnapshot(AssetCatalogSnapshot snapshot)
    {
        var dto = new SnapshotDto
        {
            Format = snapshot.Format,
            SchemaVersion = snapshot.SchemaVersion,
            MinimumReaderVersion = snapshot.MinimumReaderVersion,
            Revision = snapshot.Revision,
            UpdatedAtUtc = snapshot.UpdatedAtUtc,
            Roots = snapshot.Roots.Select(RootDto.From).ToArray(),
            Assets = snapshot.Assets.Select(AssetDto.From).ToArray(),
            ProjectReferences = snapshot.ProjectReferences.Select(ProjectRefDto.From).ToArray(),
            Extensions = CloneExtensionDictionary(snapshot.Extensions)
        };
        return JsonSerializer.SerializeToUtf8Bytes(dto, SerializerOptions);
    }

    private static byte[] SerializeHead(AssetCatalogHeadPointer head)
    {
        var dto = new HeadDto
        {
            Format = head.Format,
            SchemaVersion = head.SchemaVersion,
            MinimumReaderVersion = head.MinimumReaderVersion,
            Revision = head.Revision,
            SnapshotSha256 = head.SnapshotSha256,
            SnapshotByteLength = head.SnapshotByteLength,
            PreviousSnapshotSha256 = head.PreviousSnapshotSha256,
            PreviousRevision = head.PreviousRevision,
            CommittedAtUtc = head.CommittedAtUtc,
            Extensions = CloneExtensionDictionary(head.Extensions)
        };
        return JsonSerializer.SerializeToUtf8Bytes(dto, SerializerOptions);
    }

    private static IReadOnlyDictionary<string, JsonElement>? CloneExtensionMap(IReadOnlyDictionary<string, JsonElement>? source)
    {
        Dictionary<string, JsonElement>? cloned = CloneExtensionDictionary(source);
        return cloned is null ? null : cloned;
    }

    private static Dictionary<string, JsonElement>? CloneExtensionDictionary(IReadOnlyDictionary<string, JsonElement>? source)
    {
        if (source is null || source.Count == 0)
            return null;

        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, JsonElement> kvp in source.OrderBy(k => k.Key, StringComparer.Ordinal))
            result[kvp.Key] = kvp.Value.Clone();

        return result;
    }

    private static IReadOnlyDictionary<string, JsonElement>? MergeExtensions(
        Dictionary<string, JsonElement>? explicitExtensions,
        Dictionary<string, JsonElement>? overflow)
    {
        if ((explicitExtensions is null || explicitExtensions.Count == 0) &&
            (overflow is null || overflow.Count == 0))
        {
            return null;
        }

        var merged = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (explicitExtensions is not null)
        {
            foreach (KeyValuePair<string, JsonElement> kvp in explicitExtensions)
                merged[kvp.Key] = kvp.Value.Clone();
        }

        if (overflow is not null)
        {
            foreach (KeyValuePair<string, JsonElement> kvp in overflow)
                merged[kvp.Key] = kvp.Value.Clone();
        }

        return merged;
    }

    private static JsonSerializerOptions CreateSerializerOptions() => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 64,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    private sealed class HeadDto
    {
        public string Format { get; init; } = string.Empty;
        public int SchemaVersion { get; init; }
        public int MinimumReaderVersion { get; init; }
        public long Revision { get; init; }
        public string SnapshotSha256 { get; init; } = string.Empty;
        public long SnapshotByteLength { get; init; }
        public string? PreviousSnapshotSha256 { get; init; }
        public long? PreviousRevision { get; init; }
        public DateTimeOffset CommittedAtUtc { get; init; }
        public Dictionary<string, JsonElement>? Extensions { get; init; }
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? OverflowExtensions { get; set; }
    }

    private sealed class SnapshotDto
    {
        public string Format { get; init; } = string.Empty;
        public int SchemaVersion { get; init; }
        public int MinimumReaderVersion { get; init; }
        public long Revision { get; init; }
        public DateTimeOffset UpdatedAtUtc { get; init; }
        public RootDto[]? Roots { get; init; }
        public AssetDto[]? Assets { get; init; }
        public ProjectRefDto[]? ProjectReferences { get; init; }
        public Dictionary<string, JsonElement>? Extensions { get; init; }
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? OverflowExtensions { get; set; }
    }

    private sealed class RootDto
    {
        public string? RootId { get; init; }
        public string? DisplayName { get; init; }
        public string? RootPath { get; init; }
        public AssetSourceKind SourceKind { get; init; }
        public bool IsOffline { get; init; }
        public DateTimeOffset AddedAtUtc { get; init; }
        public DateTimeOffset? LastScannedAtUtc { get; init; }
        public Dictionary<string, JsonElement>? Extensions { get; init; }
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? OverflowExtensions { get; set; }

        public static RootDto From(AssetCatalogRootRecord r) => new()
        {
            RootId = r.RootId,
            DisplayName = r.DisplayName,
            RootPath = r.RootPath,
            SourceKind = r.SourceKind,
            IsOffline = r.IsOffline,
            AddedAtUtc = r.AddedAtUtc,
            LastScannedAtUtc = r.LastScannedAtUtc,
            Extensions = CloneExtensionDictionary(r.Extensions)
        };
    }

    private static AssetContentFingerprint ValidateFingerprint(AssetContentFingerprint? fingerprint, string missingMessage)
    {
        if (!fingerprint.HasValue)
            throw new AssetCatalogIntegrityException(missingMessage);

        fingerprint.Value.Validate();
        return fingerprint.Value;
    }

    private sealed class DependencyDto
    {
        public string RawReference { get; init; } = string.Empty;
        public string? NormalizedRelativePath { get; init; }
        public string? ResolvedFullPath { get; init; }
        public string? TargetAssetId { get; init; }
        public AssetDependencyKind Kind { get; init; }
        public AssetDependencyStatus Status { get; init; }
        public AssetContentFingerprint? ExpectedDigest { get; init; }
        public string? Diagnostic { get; init; }

        public AssetDependencyRecord ToRecord()
        {
            if (ExpectedDigest.HasValue)
                ExpectedDigest.Value.Validate();
            return new()
            {
                RawReference = RawReference,
                NormalizedRelativePath = NormalizedRelativePath,
                ResolvedFullPath = ResolvedFullPath,
                TargetAssetId = TargetAssetId,
                Kind = Kind,
                Status = Status,
                ExpectedDigest = ExpectedDigest,
                Diagnostic = Diagnostic
            };
        }

        public static DependencyDto From(AssetDependencyRecord d) => new()
        {
            RawReference = d.RawReference,
            NormalizedRelativePath = d.NormalizedRelativePath,
            ResolvedFullPath = d.ResolvedFullPath,
            TargetAssetId = d.TargetAssetId,
            Kind = d.Kind,
            Status = d.Status,
            ExpectedDigest = d.ExpectedDigest,
            Diagnostic = d.Diagnostic
        };
    }

    private sealed class MetadataDto
    {
        public LocalAssetKind Kind { get; init; }
        public AssetCategory Category { get; init; }
        public string DisplayName { get; init; } = string.Empty;
        public string? SecondaryName { get; init; }
        public string? FormatVersion { get; init; }
        public string? Comment { get; init; }
        public int? VertexCount { get; init; }
        public int? MaterialCount { get; init; }
        public int? BoneCount { get; init; }
        public int? MorphCount { get; init; }
        public int? KeyframeCount { get; init; }
        public uint? DurationFrames { get; init; }
        public int? ObjectCount { get; init; }
        public int? LightCount { get; init; }
        public bool ParseSucceeded { get; init; } = true;
        public string[]? ModelReferences { get; init; }
        public DependencyDto[]? Dependencies { get; init; }
        public string[]? Diagnostics { get; init; }
        public Dictionary<string, string>? ExtraFields { get; init; }

        public AssetExtractedMetadata ToMetadata() => new()
        {
            Kind = Kind,
            Category = Category,
            DisplayName = DisplayName,
            SecondaryName = SecondaryName,
            FormatVersion = FormatVersion,
            Comment = Comment,
            VertexCount = VertexCount,
            MaterialCount = MaterialCount,
            BoneCount = BoneCount,
            MorphCount = MorphCount,
            KeyframeCount = KeyframeCount,
            DurationFrames = DurationFrames,
            ObjectCount = ObjectCount,
            LightCount = LightCount,
            ParseSucceeded = ParseSucceeded,
            ModelReferences = ModelReferences?.Where(x => x is not null).ToArray() ?? [],
            Dependencies = (Dependencies ?? []).Select(d =>
                d is null
                    ? throw new AssetCatalogIntegrityException("Metadata contains a null dependency entry.")
                    : d.ToRecord()).ToArray(),
            Diagnostics = Diagnostics?.Where(x => x is not null).ToArray() ?? [],
            ExtraFields = ExtraFields is null
                ? new Dictionary<string, string>(StringComparer.Ordinal)
                : new Dictionary<string, string>(ExtraFields, StringComparer.Ordinal)
        };

        public static MetadataDto From(AssetExtractedMetadata m) => new()
        {
            Kind = m.Kind,
            Category = m.Category,
            DisplayName = m.DisplayName,
            SecondaryName = m.SecondaryName,
            FormatVersion = m.FormatVersion,
            Comment = m.Comment,
            VertexCount = m.VertexCount,
            MaterialCount = m.MaterialCount,
            BoneCount = m.BoneCount,
            MorphCount = m.MorphCount,
            KeyframeCount = m.KeyframeCount,
            DurationFrames = m.DurationFrames,
            ObjectCount = m.ObjectCount,
            LightCount = m.LightCount,
            ParseSucceeded = m.ParseSucceeded,
            ModelReferences = m.ModelReferences.ToArray(),
            Dependencies = m.Dependencies.Select(DependencyDto.From).ToArray(),
            Diagnostics = m.Diagnostics.ToArray(),
            ExtraFields = m.ExtraFields.Count == 0
                ? null
                : new Dictionary<string, string>(m.ExtraFields, StringComparer.Ordinal)
        };
    }

    private sealed class AssetDto
    {
        public string? AssetId { get; init; }
        public string? RootId { get; init; }
        public AssetStorageMode StorageMode { get; init; }
        public string? RelativePath { get; init; }
        public string? FullPath { get; init; }
        public string? FileName { get; init; }
        public string? Extension { get; init; }
        public LocalAssetKind Kind { get; init; }
        public AssetCategory Category { get; init; }
        public string? DisplayName { get; init; }
        public string? SecondaryName { get; init; }
        public AssetContentFingerprint? Digest { get; init; }
        public DateTimeOffset LastWriteTimeUtc { get; init; }
        public AssetAvailabilityStatus Availability { get; init; }
        public string[]? Tags { get; init; }
        public bool IsFavorite { get; init; }
        public DateTimeOffset AddedAtUtc { get; init; }
        public DateTimeOffset UpdatedAtUtc { get; init; }
        public MetadataDto? Metadata { get; init; }
        public DependencyDto[]? Dependencies { get; init; }
        public Dictionary<string, JsonElement>? Extensions { get; init; }
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? OverflowExtensions { get; set; }

        public static AssetDto From(AssetRecord a) => new()
        {
            AssetId = a.AssetId,
            RootId = a.RootId,
            StorageMode = a.StorageMode,
            RelativePath = a.RelativePath,
            FullPath = a.FullPath,
            FileName = a.FileName,
            Extension = a.Extension,
            Kind = a.Kind,
            Category = a.Category,
            DisplayName = a.DisplayName,
            SecondaryName = a.SecondaryName,
            Digest = a.Digest,
            LastWriteTimeUtc = a.LastWriteTimeUtc,
            Availability = a.Availability,
            Tags = a.Tags.ToArray(),
            IsFavorite = a.IsFavorite,
            AddedAtUtc = a.AddedAtUtc,
            UpdatedAtUtc = a.UpdatedAtUtc,
            Metadata = MetadataDto.From(a.Metadata),
            Dependencies = a.Dependencies.Select(DependencyDto.From).ToArray(),
            Extensions = CloneExtensionDictionary(a.Extensions)
        };
    }

    private sealed class ProjectRefDto
    {
        public string? ProjectId { get; init; }
        public string? ProjectName { get; init; }
        public string? ProjectPath { get; init; }
        public string? ActorSlotId { get; init; }
        public string? ActorDisplayName { get; init; }
        public string? AssetId { get; init; }
        public AssetContentFingerprint? ExpectedDigest { get; init; }
        public Dictionary<string, AssetContentFingerprint?>? ExpectedDependencyDigests { get; init; }
        public DateTimeOffset RegisteredAtUtc { get; init; }
        public Dictionary<string, JsonElement>? Extensions { get; init; }
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? OverflowExtensions { get; set; }

        public static ProjectRefDto From(ProjectAssetReferenceRecord r) => new()
        {
            ProjectId = r.ProjectId,
            ProjectName = r.ProjectName,
            ProjectPath = r.ProjectPath,
            ActorSlotId = r.ActorSlotId,
            ActorDisplayName = r.ActorDisplayName,
            AssetId = r.AssetId,
            ExpectedDigest = r.ExpectedDigest,
            ExpectedDependencyDigests = r.ExpectedDependencyDigests is null || r.ExpectedDependencyDigests.Count == 0
                ? null
                : r.ExpectedDependencyDigests.ToDictionary(kvp => kvp.Key, kvp => (AssetContentFingerprint?)kvp.Value, StringComparer.Ordinal),
            RegisteredAtUtc = r.RegisteredAtUtc,
            Extensions = CloneExtensionDictionary(r.Extensions)
        };
    }
}
