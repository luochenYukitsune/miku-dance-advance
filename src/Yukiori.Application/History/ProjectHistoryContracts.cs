// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yukiori.Application.History;

/// <summary>
/// Content-addressed domain category for a project history entry.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ProjectHistoryDomain>))]
public enum ProjectHistoryDomain
{
    Character = 0,
    Motion = 1,
    Lighting = 2,
    Material = 3,
    Extension = 4,
}

/// <summary>
/// Canonical 64-character lowercase hexadecimal SHA-256 identifier of a checkpoint.
/// </summary>
[JsonConverter(typeof(CheckpointIdJsonConverter))]
public readonly record struct CheckpointId : IComparable<CheckpointId>
{
    private readonly string? value;

    private CheckpointId(string canonicalHex) => value = canonicalHex;

    public string Value => value ?? string.Empty;

    public bool IsEmpty => string.IsNullOrEmpty(value);

    public string ShortId => value is { Length: >= 12 } ? value[..12] : Value;

    public static CheckpointId Parse(string value)
    {
        if (!TryParse(value, out var id))
        {
            throw new FormatException("CheckpointId must be a 64-character lowercase hexadecimal SHA-256 digest.");
        }

        return id;
    }

    public static bool TryParse(string? value, out CheckpointId id)
    {
        if (AssetContentFingerprint.IsValidSha256Hex(value))
        {
            id = new CheckpointId(value!);
            return true;
        }

        id = default;
        return false;
    }

    public int CompareTo(CheckpointId other) => StringComparer.Ordinal.Compare(Value, other.Value);

    public override string ToString() => Value;
}

internal sealed class CheckpointIdJsonConverter : JsonConverter<CheckpointId>
{
    public override CheckpointId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException("CheckpointId must be encoded as a JSON string.");
        }

        string? raw = reader.GetString();
        if (!CheckpointId.TryParse(raw, out var id))
        {
            throw new JsonException("CheckpointId must be a 64-character lowercase hexadecimal SHA-256 digest.");
        }

        return id;
    }

    public override void Write(Utf8JsonWriter writer, CheckpointId value, JsonSerializerOptions options)
    {
        if (value.IsEmpty)
        {
            throw new JsonException("Cannot serialize an empty CheckpointId.");
        }

        writer.WriteStringValue(value.Value);
    }
}

/// <summary>
/// Stable domain-scoped logical identifier for an entry inside a checkpoint.
/// </summary>
public readonly record struct HistoryEntryKey : IComparable<HistoryEntryKey>
{
    public HistoryEntryKey(ProjectHistoryDomain domain, string key)
    {
        HistoryValidation.ValidateDomain(domain);
        HistoryValidation.ValidateEntryKey(key);
        Domain = domain;
        Key = key;
    }

    public ProjectHistoryDomain Domain { get; }

    public string Key { get; }

    public int CompareTo(HistoryEntryKey other)
    {
        int domainOrder = Domain.CompareTo(other.Domain);
        return domainOrder != 0 ? domainOrder : StringComparer.Ordinal.Compare(Key, other.Key);
    }

    public override string ToString() => $"{Domain}:{Key}";
}

/// <summary>
/// Immutable pointer to a content-addressed asset or state payload stored in a checkpoint.
/// </summary>
public sealed record HistoryAssetEntry
{
    public HistoryAssetEntry(
        ProjectHistoryDomain domain,
        string key,
        string blobSha256,
        long byteLength,
        string? contentType = null,
        IReadOnlyDictionary<string, string>? attributes = null)
    {
        HistoryValidation.ValidateDomain(domain);
        HistoryValidation.ValidateEntryKey(key);
        HistoryValidation.ValidateSha256(blobSha256, nameof(blobSha256));
        if (byteLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteLength), "Byte length cannot be negative.");
        }

        HistoryValidation.ValidateOptionalText(contentType, 256, nameof(contentType));
        Domain = domain;
        Key = key;
        BlobSha256 = blobSha256;
        ByteLength = byteLength;
        ContentType = contentType;
        Attributes = HistoryValidation.NormalizeStringMap(attributes, nameof(attributes));
    }

    public ProjectHistoryDomain Domain { get; }

    public string Key { get; }

    public string BlobSha256 { get; }

    public long ByteLength { get; }

    public string? ContentType { get; }

    public IReadOnlyDictionary<string, string> Attributes { get; }

    public HistoryEntryKey EntryKey => new(Domain, Key);

    public bool ContentEquals(HistoryAssetEntry? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null)
        {
            return false;
        }

        return Domain == other.Domain
            && StringComparer.Ordinal.Equals(Key, other.Key)
            && StringComparer.Ordinal.Equals(BlobSha256, other.BlobSha256)
            && ByteLength == other.ByteLength
            && StringComparer.Ordinal.Equals(ContentType, other.ContentType)
            && HistoryValidation.StringMapsEqual(Attributes, other.Attributes);
    }
}

/// <summary>
/// Input descriptor supplied when recording a checkpoint entry into <see cref="ProjectHistoryStore"/>.
/// </summary>
public sealed record HistoryEntryInput
{
    internal enum InputKind
    {
        Bytes,
        File,
        ExistingBlob,
    }

    private HistoryEntryInput(
        ProjectHistoryDomain domain,
        string key,
        InputKind kind,
        ReadOnlyMemory<byte> inlineBytes,
        string? sourceFilePath,
        string? existingBlobSha256,
        long existingByteLength,
        string? contentType,
        IReadOnlyDictionary<string, string>? attributes)
    {
        HistoryValidation.ValidateDomain(domain);
        HistoryValidation.ValidateEntryKey(key);
        HistoryValidation.ValidateOptionalText(contentType, 256, nameof(contentType));
        Domain = domain;
        Key = key;
        Kind = kind;
        InlineBytes = inlineBytes;
        SourceFilePath = sourceFilePath;
        ExistingBlobSha256 = existingBlobSha256;
        ExistingByteLength = existingByteLength;
        ContentType = contentType;
        Attributes = HistoryValidation.NormalizeStringMap(attributes, nameof(attributes));
    }

    public ProjectHistoryDomain Domain { get; }

    public string Key { get; }

    public string? ContentType { get; }

    public IReadOnlyDictionary<string, string> Attributes { get; }

    internal InputKind Kind { get; }

    internal ReadOnlyMemory<byte> InlineBytes { get; }

    internal string? SourceFilePath { get; }

    internal string? ExistingBlobSha256 { get; }

    internal long ExistingByteLength { get; }

    public static HistoryEntryInput FromBytes(
        ProjectHistoryDomain domain,
        string key,
        ReadOnlyMemory<byte> data,
        string? contentType = null,
        IReadOnlyDictionary<string, string>? attributes = null)
        => new(domain, key, InputKind.Bytes, data.ToArray(), null, null, data.Length, contentType, attributes);

    public static HistoryEntryInput FromFile(
        ProjectHistoryDomain domain,
        string key,
        string sourceFilePath,
        string? contentType = null,
        IReadOnlyDictionary<string, string>? attributes = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFilePath);
        return new(domain, key, InputKind.File, ReadOnlyMemory<byte>.Empty, sourceFilePath, null, -1, contentType, attributes);
    }

    public static HistoryEntryInput FromExistingBlob(
        ProjectHistoryDomain domain,
        string key,
        string blobSha256,
        long byteLength,
        string? contentType = null,
        IReadOnlyDictionary<string, string>? attributes = null)
    {
        HistoryValidation.ValidateSha256(blobSha256, nameof(blobSha256));
        if (byteLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteLength), "Byte length cannot be negative.");
        }

        return new(domain, key, InputKind.ExistingBlob, ReadOnlyMemory<byte>.Empty, null, blobSha256, byteLength, contentType, attributes);
    }

    public static HistoryEntryInput FromEntry(HistoryAssetEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return FromExistingBlob(entry.Domain, entry.Key, entry.BlobSha256, entry.ByteLength, entry.ContentType, entry.Attributes);
    }
}

/// <summary>
/// Named movable pointer to a checkpoint head in the project history graph.
/// </summary>
public sealed record HistoryBranch
{
    public HistoryBranch(
        string name,
        CheckpointId head,
        DateTimeOffset createdUtc,
        DateTimeOffset updatedUtc,
        string? description = null)
    {
        HistoryValidation.ValidateBranchName(name);
        if (head.IsEmpty)
        {
            throw new ArgumentException("Branch head cannot be empty.", nameof(head));
        }

        HistoryValidation.ValidateOptionalText(description, 1024, nameof(description));
        Name = name;
        Head = head;
        CreatedUtc = createdUtc.ToUniversalTime();
        UpdatedUtc = updatedUtc.ToUniversalTime();
        Description = description;
    }

    public string Name { get; }

    public CheckpointId Head { get; }

    public DateTimeOffset CreatedUtc { get; }

    public DateTimeOffset UpdatedUtc { get; }

    public string? Description { get; }
}

/// <summary>
/// Immutable snapshot manifest describing a checkpoint node in the content-addressed history graph.
/// </summary>
public sealed record CheckpointManifest
{
    public const int CurrentSchemaVersion = 1;

    private readonly Dictionary<HistoryEntryKey, HistoryAssetEntry> entryLookup;

    public CheckpointManifest(
        int schemaVersion,
        CheckpointId id,
        IReadOnlyList<CheckpointId> parentIds,
        string branchName,
        DateTimeOffset createdUtc,
        string message,
        long sequence,
        IReadOnlyList<HistoryAssetEntry> entries,
        string? author = null,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        if (schemaVersion != CurrentSchemaVersion)
        {
            throw new InvalidDataException($"Unsupported checkpoint schema version: {schemaVersion}.");
        }

        if (id.IsEmpty)
        {
            throw new ArgumentException("Checkpoint ID cannot be empty.", nameof(id));
        }

        ArgumentNullException.ThrowIfNull(parentIds);
        HistoryValidation.ValidateBranchName(branchName);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        if (message.Length > 4096)
        {
            throw new ArgumentException("Checkpoint message exceeds 4096 characters.", nameof(message));
        }

        if (sequence <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sequence), "Checkpoint sequence must be positive.");
        }

        ArgumentNullException.ThrowIfNull(entries);
        HistoryValidation.ValidateOptionalText(author, 256, nameof(author));

        var validatedParents = new CheckpointId[parentIds.Count];
        var seenParents = new HashSet<CheckpointId>();
        for (int i = 0; i < parentIds.Count; i++)
        {
            if (parentIds[i].IsEmpty)
            {
                throw new ArgumentException("Parent CheckpointId cannot be empty.", nameof(parentIds));
            }

            if (!seenParents.Add(parentIds[i]))
            {
                throw new ArgumentException($"Duplicate parent CheckpointId '{parentIds[i]}'.", nameof(parentIds));
            }

            validatedParents[i] = parentIds[i];
        }

        var sortedEntries = entries.OrderBy(static e => e.EntryKey).ToArray();
        entryLookup = new Dictionary<HistoryEntryKey, HistoryAssetEntry>(sortedEntries.Length);
        foreach (var entry in sortedEntries)
        {
            ArgumentNullException.ThrowIfNull(entry);
            if (!entryLookup.TryAdd(entry.EntryKey, entry))
            {
                throw new ArgumentException($"Duplicate checkpoint entry '{entry.EntryKey}'.", nameof(entries));
            }
        }

        SchemaVersion = schemaVersion;
        Id = id;
        ParentIds = validatedParents;
        BranchName = branchName;
        CreatedUtc = createdUtc.ToUniversalTime();
        Message = message;
        Sequence = sequence;
        Entries = sortedEntries;
        Author = author;
        Metadata = HistoryValidation.NormalizeStringMap(metadata, nameof(metadata));
    }

    public int SchemaVersion { get; }

    public CheckpointId Id { get; }

    public IReadOnlyList<CheckpointId> ParentIds { get; }

    public string BranchName { get; }

    public DateTimeOffset CreatedUtc { get; }

    public string Message { get; }

    public long Sequence { get; }

    public IReadOnlyList<HistoryAssetEntry> Entries { get; }

    public string? Author { get; }

    public IReadOnlyDictionary<string, string> Metadata { get; }

    public long LogicalTotalBytes => Entries.Sum(static e => e.ByteLength);

    public bool TryGetEntry(ProjectHistoryDomain domain, string key, out HistoryAssetEntry? entry)
        => entryLookup.TryGetValue(new HistoryEntryKey(domain, key), out entry);

    public IReadOnlyList<HistoryAssetEntry> GetDomainEntries(ProjectHistoryDomain domain)
    {
        HistoryValidation.ValidateDomain(domain);
        return Entries.Where(e => e.Domain == domain).ToArray();
    }
}

public enum HistoryChangeKind
{
    Added = 0,
    Removed = 1,
    Modified = 2,
}

/// <summary>
/// Difference record for a single domain-scoped entry between two checkpoints.
/// </summary>
public sealed record HistoryDiffEntry(
    ProjectHistoryDomain Domain,
    string Key,
    HistoryChangeKind ChangeKind,
    HistoryAssetEntry? Left,
    HistoryAssetEntry? Right,
    bool ContentChanged,
    bool MetadataChanged)
{
    public HistoryEntryKey EntryKey => new(Domain, Key);
}

/// <summary>
/// Structured difference report between two checkpoints grouped by history domain.
/// </summary>
public sealed record HistoryDiffReport
{
    public HistoryDiffReport(
        CheckpointId leftCheckpointId,
        CheckpointId rightCheckpointId,
        IReadOnlyList<HistoryDiffEntry> changes)
    {
        if (leftCheckpointId.IsEmpty)
        {
            throw new ArgumentException("Left checkpoint ID cannot be empty.", nameof(leftCheckpointId));
        }

        if (rightCheckpointId.IsEmpty)
        {
            throw new ArgumentException("Right checkpoint ID cannot be empty.", nameof(rightCheckpointId));
        }

        ArgumentNullException.ThrowIfNull(changes);
        LeftCheckpointId = leftCheckpointId;
        RightCheckpointId = rightCheckpointId;
        Changes = changes.OrderBy(static c => c.EntryKey).ToArray();

        var counts = new Dictionary<ProjectHistoryDomain, int>(5);
        foreach (var domain in Enum.GetValues<ProjectHistoryDomain>())
        {
            counts[domain] = 0;
        }

        foreach (var change in Changes)
        {
            counts[change.Domain]++;
        }

        ChangeCountsByDomain = counts;
    }

    public CheckpointId LeftCheckpointId { get; }

    public CheckpointId RightCheckpointId { get; }

    public IReadOnlyList<HistoryDiffEntry> Changes { get; }

    public IReadOnlyDictionary<ProjectHistoryDomain, int> ChangeCountsByDomain { get; }

    public bool HasChanges => Changes.Count > 0;

    public IReadOnlyList<HistoryDiffEntry> GetChanges(ProjectHistoryDomain domain)
    {
        HistoryValidation.ValidateDomain(domain);
        return Changes.Where(c => c.Domain == domain).ToArray();
    }
}

/// <summary>
/// Domain- and entry-level filter for diff inspection and selective merge.
/// </summary>
public sealed record MergeSelection
{
    public static MergeSelection All { get; } = new();

    public MergeSelection(
        IEnumerable<ProjectHistoryDomain>? includedDomains = null,
        IEnumerable<HistoryEntryKey>? includedKeys = null,
        IEnumerable<HistoryEntryKey>? excludedKeys = null)
    {
        if (includedDomains is not null)
        {
            var domains = new HashSet<ProjectHistoryDomain>();
            foreach (var domain in includedDomains)
            {
                HistoryValidation.ValidateDomain(domain);
                domains.Add(domain);
            }

            IncludedDomains = domains;
        }

        if (includedKeys is not null)
        {
            IncludedKeys = new HashSet<HistoryEntryKey>(includedKeys);
        }

        if (excludedKeys is not null)
        {
            ExcludedKeys = new HashSet<HistoryEntryKey>(excludedKeys);
        }
    }

    public IReadOnlySet<ProjectHistoryDomain>? IncludedDomains { get; }

    public IReadOnlySet<HistoryEntryKey>? IncludedKeys { get; }

    public IReadOnlySet<HistoryEntryKey>? ExcludedKeys { get; }

    public static MergeSelection ForDomains(params ProjectHistoryDomain[] domains)
    {
        ArgumentNullException.ThrowIfNull(domains);
        return new MergeSelection(includedDomains: domains);
    }

    public static MergeSelection ForKeys(params HistoryEntryKey[] keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        return new MergeSelection(includedKeys: keys);
    }

    public bool Matches(ProjectHistoryDomain domain, string key)
        => Matches(new HistoryEntryKey(domain, key));

    public bool Matches(HistoryEntryKey entryKey)
    {
        if (ExcludedKeys is not null && ExcludedKeys.Contains(entryKey))
        {
            return false;
        }

        if (IncludedDomains is null && IncludedKeys is null)
        {
            return true;
        }

        if (IncludedDomains is not null && IncludedDomains.Contains(entryKey.Domain))
        {
            return true;
        }

        return IncludedKeys is not null && IncludedKeys.Contains(entryKey);
    }
}

public enum MergeConflictKind
{
    ModifyModify = 0,
    AddAdd = 1,
    ModifyDelete = 2,
    DeleteModify = 3,
}

/// <summary>
/// Explicit conflict annotation produced when target and source diverge within a selected scope.
/// </summary>
public sealed record MergeConflict(
    ProjectHistoryDomain Domain,
    string Key,
    MergeConflictKind Kind,
    HistoryAssetEntry? Base,
    HistoryAssetEntry? Target,
    HistoryAssetEntry? Source,
    string Description)
{
    public HistoryEntryKey EntryKey => new(Domain, Key);
}

public enum MergeResolutionChoice
{
    KeepTarget = 0,
    TakeSource = 1,
    KeepBase = 2,
    CustomEntry = 3,
}

/// <summary>
/// Explicit caller decision selecting which side or custom entry resolves a <see cref="MergeConflict"/>.
/// </summary>
public sealed record MergeResolution
{
    public MergeResolution(
        ProjectHistoryDomain domain,
        string key,
        MergeResolutionChoice choice,
        HistoryAssetEntry? customEntry = null)
    {
        HistoryValidation.ValidateDomain(domain);
        HistoryValidation.ValidateEntryKey(key);
        if (!Enum.IsDefined(choice))
        {
            throw new ArgumentOutOfRangeException(nameof(choice));
        }

        if (choice == MergeResolutionChoice.CustomEntry)
        {
            if (customEntry is null)
            {
                throw new ArgumentException("CustomEntry resolution requires a non-null HistoryAssetEntry.", nameof(customEntry));
            }

            if (customEntry.Domain != domain || !StringComparer.Ordinal.Equals(customEntry.Key, key))
            {
                throw new ArgumentException("CustomEntry domain and key must match the conflict target.", nameof(customEntry));
            }
        }
        else if (customEntry is not null)
        {
            throw new ArgumentException("CustomEntry may only be supplied when Choice is CustomEntry.", nameof(customEntry));
        }

        Domain = domain;
        Key = key;
        Choice = choice;
        CustomEntry = customEntry;
    }

    public ProjectHistoryDomain Domain { get; }

    public string Key { get; }

    public MergeResolutionChoice Choice { get; }

    public HistoryAssetEntry? CustomEntry { get; }

    public HistoryEntryKey EntryKey => new(Domain, Key);

    public static MergeResolution KeepTarget(ProjectHistoryDomain domain, string key)
        => new(domain, key, MergeResolutionChoice.KeepTarget);

    public static MergeResolution TakeSource(ProjectHistoryDomain domain, string key)
        => new(domain, key, MergeResolutionChoice.TakeSource);

    public static MergeResolution KeepBase(ProjectHistoryDomain domain, string key)
        => new(domain, key, MergeResolutionChoice.KeepBase);

    public static MergeResolution UseCustom(HistoryAssetEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return new(entry.Domain, entry.Key, MergeResolutionChoice.CustomEntry, entry);
    }
}

/// <summary>
/// Result of planning a selective 3-way merge between a target checkpoint and a source checkpoint.
/// </summary>
public sealed record HistoryMergePlan(
    CheckpointId? BaseCheckpointId,
    CheckpointId TargetCheckpointId,
    CheckpointId SourceCheckpointId,
    MergeSelection Selection,
    IReadOnlyList<HistoryAssetEntry> MergedEntries,
    IReadOnlyList<HistoryDiffEntry> AppliedSourceChanges,
    IReadOnlyList<MergeConflict> UnresolvedConflicts,
    IReadOnlyList<MergeConflict> ResolvedConflicts)
{
    public bool HasConflicts => UnresolvedConflicts.Count > 0;

    public bool CanCommit => UnresolvedConflicts.Count == 0;
}

/// <summary>
/// Exception raised when attempting to commit a merge plan that still has unresolved conflicts.
/// </summary>
public sealed class HistoryMergeConflictException : InvalidOperationException
{
    public HistoryMergeConflictException(IReadOnlyList<MergeConflict> conflicts)
        : base($"Cannot commit merge with {conflicts.Count} unresolved conflict(s).")
    {
        ArgumentNullException.ThrowIfNull(conflicts);
        Conflicts = conflicts;
    }

    public IReadOnlyList<MergeConflict> Conflicts { get; }
}

/// <summary>
/// Diagnostic summary produced when opening or recovering a <see cref="ProjectHistoryStore"/>.
/// </summary>
public sealed record HistoryRecoveryReport(
    bool RecoveredFromFallback,
    string? ActiveBranch,
    CheckpointId? ActiveHead,
    IReadOnlyList<string> Warnings)
{
    /// <summary>At least one parent could not be verified. Intact snapshots remain independently readable.</summary>
    public bool HasIncompleteAncestry { get; init; }
}

/// <summary>
/// Storage and content-addressed deduplication statistics for a <see cref="ProjectHistoryStore"/>.
/// </summary>
public sealed record HistoryStorageStats(
    int CheckpointCount,
    int BranchCount,
    int UniqueBlobCount,
    long PhysicalBlobBytes,
    long LogicalReferencedBytes)
{
    public long SavedBytes => Math.Max(0L, LogicalReferencedBytes - PhysicalBlobBytes);

    public double ByteReuseRate => LogicalReferencedBytes <= 0
        ? 0.0
        : (double)SavedBytes / LogicalReferencedBytes;
}

/// <summary>
/// Configuration limits and optional collaborators for <see cref="ProjectHistoryStore"/>.
/// </summary>
public sealed record ProjectHistoryStoreOptions
{
    public const long DefaultMaxBlobBytes = 10L * 1024 * 1024 * 1024;
    public const int DefaultMaxManifestBytes = 16 * 1024 * 1024;
    public const int DefaultMaxIndexBytes = 16 * 1024 * 1024;
    public static readonly TimeSpan DefaultLockTimeout = TimeSpan.FromSeconds(30);

    public long MaxBlobBytes { get; init; } = DefaultMaxBlobBytes;

    public int MaxManifestBytes { get; init; } = DefaultMaxManifestBytes;

    public int MaxIndexBytes { get; init; } = DefaultMaxIndexBytes;

    public TimeSpan LockTimeout { get; init; } = DefaultLockTimeout;

    public string DefaultBranchName { get; init; } = "main";

    /// <summary>
    /// Tie writes to this instance's last observed index and branch heads. Reopen on a conflict.
    /// Incomplete ancestry blocks writes and merge planning. A complete fallback permits only explicit repair.
    /// Default callers still append to the latest disk state.
    /// </summary>
    public bool RequireUnchangedHistory { get; init; }

    /// <summary>
    /// Optional streaming SHA-256 hash delegate (returning lowercase 64-char hex) for integrating shared hashers.
    /// </summary>
    public Func<Stream, CancellationToken, string>? ComputeSha256 { get; init; }

    /// <summary>
    /// Optional custom file-attribute reader used when inspecting paths for reparse points.
    /// Combined additively with real OS file attributes so OS-reported reparse points can never be suppressed.
    /// Defaults to <see cref="File.GetAttributes(string)"/> when null.
    /// </summary>
    public Func<string, FileAttributes>? FileAttributeReader { get; init; }

    /// <summary>
    /// Optional UTC clock provider for deterministic timestamps in tests.
    /// </summary>
    public Func<DateTimeOffset>? UtcNow { get; init; }
}

/// <summary>The displayed history no longer authorizes the requested write. No new entry was ingested.</summary>
public sealed class HistoryViewChangedException : InvalidOperationException
{
    internal HistoryViewChangedException()
        : base("Project history changed or requires recovery. Reopen it and review the current branches before writing.") { }
}

internal static class HistoryValidation
{
    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    public static void ValidateSha256(string? value, string paramName)
    {
        if (!AssetContentFingerprint.IsValidSha256Hex(value))
        {
            throw new ArgumentException("SHA-256 digest must be 64 lowercase hexadecimal characters.", paramName);
        }
    }

    public static void ValidateDomain(ProjectHistoryDomain domain)
    {
        if (!Enum.IsDefined(domain))
        {
            throw new ArgumentOutOfRangeException(nameof(domain), $"Unsupported history domain: {domain}.");
        }
    }

    public static void ValidateEntryKey(string? key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (key.Length > 512)
        {
            throw new ArgumentException("Entry key exceeds 512 characters.", nameof(key));
        }

        for (int i = 0; i < key.Length; i++)
        {
            if (char.IsControl(key[i]))
            {
                throw new ArgumentException("Entry key cannot contain control characters.", nameof(key));
            }
        }
    }

    public static void ValidateBranchName(string? name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > 128)
        {
            throw new ArgumentException("Branch name exceeds 128 characters.", nameof(name));
        }

        if (name[0] == '/' || name[^1] == '/' || name.Contains("//", StringComparison.Ordinal))
        {
            throw new ArgumentException("Branch name cannot start or end with '/' or contain empty segments.", nameof(name));
        }

        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (char.IsWhiteSpace(c) || char.IsControl(c) || c is '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
            {
                throw new ArgumentException("Branch name contains invalid whitespace or path characters.", nameof(name));
            }
        }

        foreach (string segment in name.Split('/'))
        {
            if (segment is "." or ".." || WindowsReservedNames.Contains(segment))
            {
                throw new ArgumentException("Branch name contains a reserved or relative path segment.", nameof(name));
            }
        }
    }

    public static void ValidateOptionalText(string? value, int maxLength, string paramName)
    {
        if (value is null)
        {
            return;
        }

        if (value.Length > maxLength)
        {
            throw new ArgumentException($"Value exceeds maximum length of {maxLength} characters.", paramName);
        }

        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] == '\0')
            {
                throw new ArgumentException("Value cannot contain NUL characters.", paramName);
            }
        }
    }

    public static IReadOnlyDictionary<string, string> NormalizeStringMap(
        IReadOnlyDictionary<string, string>? input,
        string paramName)
    {
        if (input is null || input.Count == 0)
        {
            return EmptyStringMap;
        }

        var sorted = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in input)
        {
            if (string.IsNullOrWhiteSpace(key) || key.Length > 256)
            {
                throw new ArgumentException("Map keys must be non-empty strings up to 256 characters.", paramName);
            }

            if (value is null || value.Length > 4096)
            {
                throw new ArgumentException("Map values must be non-null strings up to 4096 characters.", paramName);
            }

            if (key.Contains('\0', StringComparison.Ordinal) || value.Contains('\0', StringComparison.Ordinal))
            {
                throw new ArgumentException("Map keys and values cannot contain NUL characters.", paramName);
            }

            sorted[key] = value;
        }

        return sorted;
    }

    public static bool StringMapsEqual(
        IReadOnlyDictionary<string, string> left,
        IReadOnlyDictionary<string, string> right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left.Count != right.Count)
        {
            return false;
        }

        foreach (var (key, value) in left)
        {
            if (!right.TryGetValue(key, out string? otherValue) || !StringComparer.Ordinal.Equals(value, otherValue))
            {
                return false;
            }
        }

        return true;
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyStringMap =
        new SortedDictionary<string, string>(StringComparer.Ordinal);
}
