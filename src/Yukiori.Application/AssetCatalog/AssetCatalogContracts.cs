// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;
using Yukiori.Application.Assets;

namespace Yukiori.Application.AssetCatalog;

/// <summary>Schema constants and default safety bounds for the local asset catalog.</summary>
public static class AssetCatalogSchema
{
    public const string Format = "yukiori-local-asset-catalog";
    public const int CurrentSchemaVersion = 1;
    public const int MaxSupportedReaderVersion = 1;
    public const int DefaultMaxSnapshotBytes = 16 * 1024 * 1024;
    public const long DefaultMaxAssetFileBytes = AssetHashOptions.DefaultMaxBytes;
    public const int DefaultHashBufferSize = AssetHashOptions.DefaultBufferSize;
    public const int MinHashBufferSize = AssetHashOptions.MinBufferSize;
    public const int MaxHashBufferSize = AssetHashOptions.MaxBufferSize;
    public const int DefaultMaxScannedFiles = 50_000;
    public const int DefaultMaxRetainedSnapshots = 16;
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 1_000;
}

public enum LocalAssetKind
{
    Unknown,
    ModelPmx,
    ModelPmd,
    MotionVmd,
    PoseVpd,
    AccessoryX,
    EffectEmm,
    ProjectPmm,
    ProjectPma,
    ProjectPmc,
    ProjectMmdScene,
    LightingPreset,
    Texture,
    EffectShader,
    Media,
    Other
}

public enum AssetCategory
{
    Character,
    Stage,
    Motion,
    Pose,
    Accessory,
    Effect,
    Project,
    Lighting,
    Texture,
    Other
}

public enum AssetStorageMode
{
    InPlace,
    ManagedVault
}

public enum AssetSourceKind
{
    LocalFileSystem,
    ManagedVault,
    Custom
}

public enum AssetAvailabilityStatus
{
    Available,
    OfflineRoot,
    Missing,
    Modified,
    SecurityRejected,
    Corrupted
}

public enum AssetDependencyKind
{
    Texture,
    SphereTexture,
    ToonTexture,
    SharedBuiltinToon,
    Model,
    Motion,
    Pose,
    Accessory,
    Effect,
    EffectShader,
    Media,
    Layout,
    Other
}

public enum AssetDependencyStatus
{
    Resolved,
    OptionalSharedBuiltin,
    ReservedKeyword,
    Missing,
    OutOfRootRejected,
    SecurityRejected,
    Ambiguous
}

public enum MissingDependencyPolicy
{
    FailClosed,
    ImportWithMissingDiagnostics
}

public enum AssetCatalogSortField
{
    DisplayName,
    UpdatedAtUtc,
    AddedAtUtc,
    ByteLength,
    AssetId
}

public enum AssetCatalogSortDirection
{
    Ascending,
    Descending
}

/// <summary>Bounded resource, concurrency, and security configuration derived portably from host capabilities.</summary>
public sealed record AssetCatalogLimits
{
    public static AssetCatalogLimits Default { get; } = new();

    public long MaxAssetFileBytes { get; init; } = AssetCatalogSchema.DefaultMaxAssetFileBytes;
    public int MaxSnapshotBytes { get; init; } = AssetCatalogSchema.DefaultMaxSnapshotBytes;
    public int MaxScannedFiles { get; init; } = AssetCatalogSchema.DefaultMaxScannedFiles;
    public int MaxRetainedSnapshots { get; init; } = AssetCatalogSchema.DefaultMaxRetainedSnapshots;
    public int HashBufferSize { get; init; } = AssetCatalogSchema.DefaultHashBufferSize;
    public int MaxConcurrency { get; init; } = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);
    public bool RejectReparsePoints { get; init; } = true;

    /// <summary>Optional custom file-attribute reader delegated to <see cref="AssetPathSafety"/> for reparse-point checks.
    /// Defaults to <see cref="File.GetAttributes(string)"/> when null.</summary>
    public Func<string, FileAttributes>? FileAttributeReader { get; init; }

    public TimeSpan LockTimeout { get; init; } = TimeSpan.FromSeconds(5);

    public void Validate()
    {
        if (MaxAssetFileBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxAssetFileBytes), MaxAssetFileBytes, "MaxAssetFileBytes must be positive.");
        if (MaxSnapshotBytes is < 64 or > 256 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(MaxSnapshotBytes), MaxSnapshotBytes, "MaxSnapshotBytes must be between 64 B and 256 MiB.");
        if (MaxScannedFiles <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxScannedFiles), MaxScannedFiles, "MaxScannedFiles must be positive.");
        if (MaxRetainedSnapshots < 2)
            throw new ArgumentOutOfRangeException(nameof(MaxRetainedSnapshots), MaxRetainedSnapshots, "MaxRetainedSnapshots must be at least 2 to preserve current and previous snapshots.");
        if (HashBufferSize is < AssetCatalogSchema.MinHashBufferSize or > AssetCatalogSchema.MaxHashBufferSize)
            throw new ArgumentOutOfRangeException(nameof(HashBufferSize), HashBufferSize, $"HashBufferSize must be between {AssetCatalogSchema.MinHashBufferSize} and {AssetCatalogSchema.MaxHashBufferSize}.");
        if (MaxConcurrency < 1)
            throw new ArgumentOutOfRangeException(nameof(MaxConcurrency), MaxConcurrency, "MaxConcurrency must be at least 1.");
        if (LockTimeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(LockTimeout), LockTimeout, "LockTimeout must be non-negative.");
    }
}

public sealed record AssetCatalogRootRecord
{
    public required string RootId { get; init; }
    public required string DisplayName { get; init; }
    public required string RootPath { get; init; }
    public required AssetSourceKind SourceKind { get; init; }
    public bool IsOffline { get; init; }
    public DateTimeOffset AddedAtUtc { get; init; }
    public DateTimeOffset? LastScannedAtUtc { get; init; }
    public IReadOnlyDictionary<string, JsonElement>? Extensions { get; init; }
}

public sealed record AssetDependencyRecord
{
    public required string RawReference { get; init; }
    public string? NormalizedRelativePath { get; init; }
    public string? ResolvedFullPath { get; init; }
    public string? TargetAssetId { get; init; }
    public required AssetDependencyKind Kind { get; init; }
    public required AssetDependencyStatus Status { get; init; }
    public AssetContentFingerprint? ExpectedDigest { get; init; }
    public string? Diagnostic { get; init; }
}

public sealed record AssetExtractedMetadata
{
    public required LocalAssetKind Kind { get; init; }
    public required AssetCategory Category { get; init; }
    public required string DisplayName { get; init; }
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
    public IReadOnlyList<string> ModelReferences { get; init; } = [];
    public IReadOnlyList<AssetDependencyRecord> Dependencies { get; init; } = [];
    public IReadOnlyList<string> Diagnostics { get; init; } = [];
    public IReadOnlyDictionary<string, string> ExtraFields { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
}

public sealed record AssetRecord
{
    public required string AssetId { get; init; }
    public required string RootId { get; init; }
    public required AssetStorageMode StorageMode { get; init; }
    public required string RelativePath { get; init; }
    public required string FullPath { get; init; }
    public required string FileName { get; init; }
    public required string Extension { get; init; }
    public required LocalAssetKind Kind { get; init; }
    public required AssetCategory Category { get; init; }
    public required string DisplayName { get; init; }
    public string? SecondaryName { get; init; }
    public required AssetContentFingerprint Digest { get; init; }
    public DateTimeOffset LastWriteTimeUtc { get; init; }
    public AssetAvailabilityStatus Availability { get; init; } = AssetAvailabilityStatus.Available;
    public IReadOnlyList<string> Tags { get; init; } = [];
    public bool IsFavorite { get; init; }
    public DateTimeOffset AddedAtUtc { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; }
    public required AssetExtractedMetadata Metadata { get; init; }
    public IReadOnlyList<AssetDependencyRecord> Dependencies { get; init; } = [];
    public IReadOnlyDictionary<string, JsonElement>? Extensions { get; init; }
}

public sealed record ProjectAssetReferenceRecord
{
    public required string ProjectId { get; init; }
    public required string ProjectName { get; init; }
    public string? ProjectPath { get; init; }
    public required string ActorSlotId { get; init; }
    public required string ActorDisplayName { get; init; }
    public required string AssetId { get; init; }
    public required AssetContentFingerprint ExpectedDigest { get; init; }
    public IReadOnlyDictionary<string, AssetContentFingerprint>? ExpectedDependencyDigests { get; init; }
    public DateTimeOffset RegisteredAtUtc { get; init; }
    public IReadOnlyDictionary<string, JsonElement>? Extensions { get; init; }
}

public sealed record AssetCatalogSnapshot
{
    // Preserved by record copies, never written into the content-addressed payload.
    internal string? BaseSnapshotSha256 { get; init; }

    public string Format { get; init; } = AssetCatalogSchema.Format;
    public int SchemaVersion { get; init; } = AssetCatalogSchema.CurrentSchemaVersion;
    public int MinimumReaderVersion { get; init; } = AssetCatalogSchema.CurrentSchemaVersion;
    public long Revision { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public IReadOnlyList<AssetCatalogRootRecord> Roots { get; init; } = [];
    public IReadOnlyList<AssetRecord> Assets { get; init; } = [];
    public IReadOnlyList<ProjectAssetReferenceRecord> ProjectReferences { get; init; } = [];
    public IReadOnlyDictionary<string, JsonElement>? Extensions { get; init; }

    public static AssetCatalogSnapshot CreateEmpty(DateTimeOffset? timestampUtc = null) =>
        new()
        {
            Format = AssetCatalogSchema.Format,
            SchemaVersion = AssetCatalogSchema.CurrentSchemaVersion,
            MinimumReaderVersion = AssetCatalogSchema.CurrentSchemaVersion,
            Revision = 0,
            UpdatedAtUtc = timestampUtc ?? DateTimeOffset.UtcNow,
            Roots = [],
            Assets = [],
            ProjectReferences = []
        };
}

public sealed record AssetCatalogHeadPointer
{
    public string Format { get; init; } = AssetCatalogSchema.Format;
    public int SchemaVersion { get; init; } = AssetCatalogSchema.CurrentSchemaVersion;
    public int MinimumReaderVersion { get; init; } = AssetCatalogSchema.CurrentSchemaVersion;
    public required long Revision { get; init; }
    public required string SnapshotSha256 { get; init; }
    public required long SnapshotByteLength { get; init; }
    public string? PreviousSnapshotSha256 { get; init; }
    public long? PreviousRevision { get; init; }
    public DateTimeOffset CommittedAtUtc { get; init; }
    public IReadOnlyDictionary<string, JsonElement>? Extensions { get; init; }
}

public sealed record AssetCatalogCommitResult(
    AssetCatalogHeadPointer Head,
    AssetCatalogSnapshot Snapshot,
    string SnapshotFilePath);

public sealed record AssetCatalogRecoveryResult(
    AssetCatalogHeadPointer RecoveredHead,
    AssetCatalogSnapshot RecoveredSnapshot,
    string? ReplacedSnapshotSha256,
    IReadOnlyList<string> Diagnostics);

public sealed record ManagedVaultImportOptions
{
    public MissingDependencyPolicy MissingDependencyPolicy { get; init; } = MissingDependencyPolicy.FailClosed;
    public AssetCategory? CategoryOverride { get; init; }
    public string? DisplayNameOverride { get; init; }
    public IReadOnlyList<string> InitialTags { get; init; } = [];
    public bool IsFavorite { get; init; }
    public int AnsiCodePage { get; init; } = 932;
    public string? SourceRootDirectory { get; init; }
    public IReadOnlyDictionary<string, JsonElement>? Extensions { get; init; }
}

public sealed record ManagedVaultImportResult(
    AssetRecord Asset,
    bool WasDeduplicated,
    string StoredBlobPath,
    IReadOnlyList<AssetDependencyRecord> ImportedDependencies,
    IReadOnlyList<AssetDependencyRecord> MissingDependencies,
    IReadOnlyList<string> Diagnostics);

public sealed record LocalRootIndexResult(
    AssetCatalogRootRecord Root,
    AssetCatalogSnapshot Snapshot,
    bool IsOffline,
    int AddedCount,
    int UpdatedCount,
    int UnchangedCount,
    int MissingCount,
    int CorruptedCount,
    IReadOnlyList<string> SkippedSecurityPaths,
    IReadOnlyList<string> Diagnostics);

public sealed record AssetCatalogQuery
{
    public string? SearchText { get; init; }
    public IReadOnlyList<AssetCategory>? Categories { get; init; }
    public IReadOnlyList<LocalAssetKind>? Kinds { get; init; }
    public IReadOnlyList<string>? RequiredTags { get; init; }
    public bool FavoritesOnly { get; init; }
    public IReadOnlyList<string>? RootIds { get; init; }
    public IReadOnlyList<AssetAvailabilityStatus>? AvailabilityFilter { get; init; }
    public AssetCatalogSortField SortField { get; init; } = AssetCatalogSortField.DisplayName;
    public AssetCatalogSortDirection SortDirection { get; init; } = AssetCatalogSortDirection.Ascending;
    public int PageIndex { get; init; }
    public int PageSize { get; init; } = AssetCatalogSchema.DefaultPageSize;
}

public sealed record AssetCatalogFacets(
    IReadOnlyDictionary<AssetCategory, int> CategoryCounts,
    IReadOnlyDictionary<LocalAssetKind, int> KindCounts,
    IReadOnlyDictionary<string, int> TagCounts,
    IReadOnlyDictionary<string, int> RootCounts,
    int FavoriteCount,
    int TotalMatchingCount);

public sealed record AssetCatalogQueryResult(
    IReadOnlyList<AssetRecord> Items,
    int TotalCount,
    int PageIndex,
    int PageSize,
    int TotalPages,
    AssetCatalogFacets Facets);

public sealed record AssetDependencyEdge(
    string SourceAssetId,
    string? TargetAssetId,
    string RawReference,
    string? NormalizedRelativePath,
    string? ResolvedFullPath,
    AssetDependencyKind Kind,
    AssetDependencyStatus Status,
    string? Diagnostic);

public sealed record DirectoryMigrationResult(
    string OldDirectoryPrefix,
    string NewDirectoryPrefix,
    AssetCatalogSnapshot UpdatedSnapshot,
    IReadOnlyList<string> RelocatedAssetIds,
    IReadOnlyList<string> MissingAssetIds,
    IReadOnlyList<string> MismatchedAssetIds,
    IReadOnlyList<string> Diagnostics);

/// <summary>Verification verdict for a single asset dependency delegated to 4D+4E <see cref="AssetChangeDetector"/>.</summary>
public sealed record CatalogDependencyVerification(
    string RelativePath,
    bool IsSecurityRejected,
    AssetChangeDetectionResult? Result,
    string? Diagnostic);

/// <summary>
/// Cross-project catalog reference verification pairing catalog root availability with 4D+4E
/// <see cref="AssetChangeDetectionResult"/> verdicts produced by <see cref="AssetChangeDetector"/>.
/// </summary>
public sealed record CatalogProjectReferenceVerification(
    string AssetId,
    string? ProjectId,
    string? ActorSlotId,
    bool IsRootOffline,
    bool IsSecurityRejected,
    AssetChangeDetectionResult? PrimaryResult,
    IReadOnlyList<CatalogDependencyVerification> DependencyResults,
    string? Diagnostic)
{
    public bool IsHealthy =>
        !IsRootOffline &&
        !IsSecurityRejected &&
        PrimaryResult?.State == AssetChangeState.Unchanged &&
        DependencyResults.All(d => !d.IsSecurityRejected && d.Result?.State == AssetChangeState.Unchanged);
}

/// <summary>
/// Two-phase catalog asset relocation plan produced by delegating to 4D+4E <see cref="AssetRelocationPlanner"/>,
/// mapping each planned <see cref="StableAssetId"/> back to its catalog <see cref="AssetRecord.AssetId"/>.
/// </summary>
public sealed record CatalogRelocationPlanResult(
    AssetRelocationPlan Plan,
    IReadOnlyDictionary<StableAssetId, string> AssetIdsByStableId,
    IReadOnlyDictionary<string, StableAssetId> StableIdsByAssetId,
    IReadOnlyList<string> SearchRoots)
{
    internal long CatalogRevision { get; init; } = -1;
    internal string? CatalogSnapshotSha256 { get; init; }
}

/// <summary>Result of committing an explicitly confirmed 4D+4E relocation plan into the local asset catalog snapshot.</summary>
public sealed record CatalogRelocationCommitResult(
    AssetRelocationCommitResult CommitResult,
    AssetCatalogSnapshot Snapshot,
    IReadOnlyList<string> RelocatedAssetIds)
{
    internal AssetCatalogSnapshot? UndoSnapshot { get; init; }
}

public sealed record ProjectAssetUsageReport(
    string AssetId,
    int DistinctProjectCount,
    int TotalActorSlotCount,
    IReadOnlyList<ProjectAssetReferenceRecord> References);

public class AssetCatalogException : IOException
{
    public AssetCatalogException(string message) : base(message) { }
    public AssetCatalogException(string message, Exception? innerException) : base(message, innerException) { }
}

public sealed class AssetCatalogSecurityException : AssetCatalogException
{
    public string? RejectedPath { get; }

    public AssetCatalogSecurityException(string message, string? rejectedPath = null, Exception? innerException = null)
        : base(message, innerException)
    {
        RejectedPath = rejectedPath;
    }
}

public sealed class AssetCatalogIntegrityException : AssetCatalogException
{
    public AssetCatalogIntegrityException(string message) : base(message) { }
    public AssetCatalogIntegrityException(string message, Exception innerException) : base(message, innerException) { }
}

public sealed class AssetCatalogVersionException : AssetCatalogException
{
    public int RequiredReaderVersion { get; }
    public int SupportedReaderVersion { get; }

    public AssetCatalogVersionException(int requiredReaderVersion, int supportedReaderVersion, string? message = null)
        : base(message ?? $"Catalog requires reader version {requiredReaderVersion}, but this reader supports up to version {supportedReaderVersion}.")
    {
        RequiredReaderVersion = requiredReaderVersion;
        SupportedReaderVersion = supportedReaderVersion;
    }
}

public sealed class AssetCatalogLockException : AssetCatalogException
{
    public AssetCatalogLockException(string message) : base(message) { }
    public AssetCatalogLockException(string message, Exception innerException) : base(message, innerException) { }
}
