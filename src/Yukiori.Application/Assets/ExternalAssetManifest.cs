// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yukiori.Application.Assets;

/// <summary>Stable cross-project identifier for an externally referenced asset.</summary>
[JsonConverter(typeof(StableAssetIdJsonConverter))]
public readonly record struct StableAssetId : IComparable<StableAssetId>
{
    public const int MaxLength = 128;

    private readonly string? value;

    public string Value => value ?? string.Empty;

    public bool IsEmpty => string.IsNullOrEmpty(value);

    public StableAssetId(string value)
    {
        if (!IsValid(value))
            throw new ArgumentException("StableAssetId must be 1..128 ASCII identifier characters ([A-Za-z0-9._:-]) without whitespace or path separators.", nameof(value));
        this.value = value;
    }

    public static StableAssetId NewId() => new(Guid.NewGuid().ToString("N"));

    public static StableAssetId FromGuid(Guid id)
    {
        if (id == Guid.Empty)
            throw new ArgumentException("StableAssetId cannot be created from Guid.Empty.", nameof(id));
        return new(id.ToString("N"));
    }

    public static StableAssetId Parse(string value) => new(value);

    public static bool TryParse(string? value, out StableAssetId id)
    {
        if (value is not null && IsValid(value))
        {
            id = new StableAssetId(value);
            return true;
        }
        id = default;
        return false;
    }

    public static bool IsValid(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxLength || value is "." or "..")
            return false;
        foreach (char c in value)
        {
            bool allowed = c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_' or '.' or ':';
            if (!allowed)
                return false;
        }
        return true;
    }

    public bool Equals(StableAssetId other) => string.Equals(Value, other.Value, StringComparison.Ordinal);

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Value);

    public int CompareTo(StableAssetId other) => StringComparer.Ordinal.Compare(Value, other.Value);

    public override string ToString() => Value;
}

internal sealed class StableAssetIdJsonConverter : JsonConverter<StableAssetId>
{
    public override StableAssetId Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
            throw new JsonException("StableAssetId must be serialized as a JSON string.");
        string? text = reader.GetString();
        if (!StableAssetId.TryParse(text, out var id))
            throw new JsonException("StableAssetId value is missing or contains invalid characters.");
        return id;
    }

    public override void Write(Utf8JsonWriter writer, StableAssetId value, JsonSerializerOptions options)
    {
        if (value.IsEmpty)
            throw new JsonException("Cannot serialize an empty StableAssetId.");
        writer.WriteStringValue(value.Value);
    }
}

/// <summary>Cryptographic content fingerprint for an external asset.</summary>
public sealed record AssetFingerprintRecord
{
    public const string Sha256Algorithm = "SHA-256";
    public const int Sha256HexLength = 64;

    private readonly string algorithm = Sha256Algorithm;
    private readonly long length;
    private readonly string sha256 = string.Empty;

    [JsonRequired]
    public string Algorithm
    {
        get => algorithm;
        init
        {
            if (!string.Equals(value, Sha256Algorithm, StringComparison.Ordinal))
                throw new ArgumentException($"Unsupported fingerprint algorithm '{value}'. Expected '{Sha256Algorithm}'.", nameof(value));
            algorithm = value;
        }
    }

    [JsonRequired]
    public long Length
    {
        get => length;
        init
        {
            if (value < 0)
                throw new ArgumentOutOfRangeException(nameof(value), value, "Asset fingerprint byte length must be non-negative.");
            length = value;
        }
    }

    [JsonRequired]
    public string Sha256
    {
        get => sha256;
        init
        {
            if (!IsValidSha256Hex(value))
                throw new ArgumentException("Asset fingerprint SHA-256 must be 64 lowercase hexadecimal characters.", nameof(value));
            sha256 = value;
        }
    }

    [JsonConstructor]
    public AssetFingerprintRecord(string algorithm, long length, string sha256)
    {
        Algorithm = algorithm;
        Length = length;
        Sha256 = sha256;
    }

    public static AssetFingerprintRecord FromSha256(long length, string sha256)
        => new(Sha256Algorithm, length, sha256);

    public static bool IsValidSha256Hex(string? value)
    {
        if (value is not { Length: Sha256HexLength })
            return false;
        foreach (char c in value)
        {
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
                return false;
        }
        return true;
    }

    public void Validate()
    {
        if (!string.Equals(Algorithm, Sha256Algorithm, StringComparison.Ordinal))
            throw new ArgumentException($"Unsupported fingerprint algorithm '{Algorithm}'. Expected '{Sha256Algorithm}'.", nameof(Algorithm));
        if (Length < 0)
            throw new ArgumentOutOfRangeException(nameof(Length), Length, "Asset fingerprint byte length must be non-negative.");
        if (!IsValidSha256Hex(Sha256))
            throw new ArgumentException("Asset fingerprint SHA-256 must be 64 lowercase hexadecimal characters.", nameof(Sha256));
    }

    public bool Matches(AssetFingerprintRecord? other)
        => other is not null
        && Length == other.Length
        && string.Equals(Algorithm, other.Algorithm, StringComparison.Ordinal)
        && string.Equals(Sha256, other.Sha256, StringComparison.Ordinal);

    public bool Equals(AssetFingerprintRecord? other) => Matches(other);

    public override int GetHashCode()
        => HashCode.Combine(
            StringComparer.Ordinal.GetHashCode(Algorithm),
            Length,
            StringComparer.Ordinal.GetHashCode(Sha256));
}

public enum ExternalAssetKind
{
    Model,
    Motion,
    Pose,
    Texture,
    Accessory,
    Audio,
    Effect,
    Other
}

/// <summary>Binding between a stable asset identity, its referenced source path, and expected content fingerprint.</summary>
public sealed record ExternalAssetBinding
{
    public const int MaxTextLength = 4096;

    [JsonRequired]
    public required StableAssetId AssetId { get; init; }

    [JsonRequired]
    public required ExternalAssetKind Kind { get; init; }

    [JsonRequired]
    public required string SourcePath { get; init; }

    [JsonRequired]
    public required AssetFingerprintRecord ExpectedFingerprint { get; init; }

    public string? LogicalName { get; init; }

    public string? ExpectedFileName { get; init; }

    public DateTimeOffset? RecordedWriteUtc { get; init; }

    public bool AllowLocalModification { get; init; }

    [JsonIgnore]
    public string EffectiveFileName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(ExpectedFileName))
                return ExpectedFileName;
            string normalized = (SourcePath ?? string.Empty).Replace('\\', '/');
            return Path.GetFileName(normalized);
        }
    }

    public void Validate()
    {
        if (AssetId.IsEmpty)
            throw new InvalidDataException("External asset binding requires a non-empty StableAssetId.");
        if (!Enum.IsDefined(Kind))
            throw new InvalidDataException($"External asset binding '{AssetId}' uses an unknown asset kind '{Kind}'.");
        ValidateRequiredText(SourcePath, nameof(SourcePath), AssetId);
        if (!ExternalAssetPathSafety.TryValidatePath(SourcePath, allowParentTraversal: false, out string? sourcePathError))
            throw new InvalidDataException($"External asset binding '{AssetId}' has an unsafe or invalid SourcePath: {sourcePathError}");
        if (ExpectedFingerprint is null)
            throw new InvalidDataException($"External asset binding '{AssetId}' is missing ExpectedFingerprint.");
        try
        {
            ExpectedFingerprint.Validate();
        }
        catch (ArgumentException error)
        {
            throw new InvalidDataException($"External asset binding '{AssetId}' has an invalid fingerprint: {error.Message}", error);
        }
        ValidateOptionalText(LogicalName, nameof(LogicalName), AssetId);
        ValidateOptionalText(ExpectedFileName, nameof(ExpectedFileName), AssetId);
        if (ExpectedFileName is not null && !ExternalAssetPathSafety.IsValidSingleFileName(ExpectedFileName, out string? fileNameError))
            throw new InvalidDataException($"External asset binding '{AssetId}' ExpectedFileName is invalid: {fileNameError}");
    }

    public ExternalAssetBinding WithRelocatedSource(
        string newSourcePath,
        AssetFingerprintRecord verifiedFingerprint,
        DateTimeOffset? observedWriteUtc = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newSourcePath);
        ArgumentNullException.ThrowIfNull(verifiedFingerprint);
        verifiedFingerprint.Validate();
        if (!ExpectedFingerprint.Matches(verifiedFingerprint))
            throw new InvalidDataException($"Cannot relocate asset '{AssetId}' to a file whose fingerprint does not match ExpectedFingerprint.");
        var updated = this with
        {
            SourcePath = newSourcePath,
            ExpectedFileName = string.IsNullOrWhiteSpace(ExpectedFileName) ? EffectiveFileName : ExpectedFileName,
            RecordedWriteUtc = observedWriteUtc ?? RecordedWriteUtc,
        };
        updated.Validate();
        return updated;
    }

    private static void ValidateRequiredText(string? value, string fieldName, StableAssetId assetId)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidDataException($"External asset binding '{assetId}' requires a non-empty {fieldName}.");
        if (value.Length > MaxTextLength || ExternalAssetPathSafety.ContainsControlCharacter(value))
            throw new InvalidDataException($"External asset binding '{assetId}' field {fieldName} exceeds length limits or contains invalid characters.");
    }

    private static void ValidateOptionalText(string? value, string fieldName, StableAssetId assetId)
    {
        if (value is null)
            return;
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxTextLength || ExternalAssetPathSafety.ContainsControlCharacter(value))
            throw new InvalidDataException($"External asset binding '{assetId}' field {fieldName} is invalid.");
    }
}

/// <summary>Strictly validated manifest of externally referenced assets and their expected content fingerprints.
/// Belongs to the MDA project management and asset safety subdomain (non-SDK contract; not part of the single-character 1.0.0 SDK stability guarantee, scheduled for gradual extraction from Yukiori.Application under 3E).</summary>
public sealed record ExternalAssetManifest
{
    public const string FormatId = "yukiori-external-asset-manifest";
    public const int CurrentSchemaVersion = 1;
    public const int MaxJsonBytes = 16 * 1024 * 1024;
    public const int MaxBindings = 65_536;
    public const int MaxJsonDepth = 32;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = MaxJsonDepth,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
        Converters =
        {
            new JsonStringEnumConverter(allowIntegerValues: false),
            new StableAssetIdJsonConverter(),
        },
    };

    [JsonRequired]
    public string Format { get; init; } = FormatId;

    [JsonRequired]
    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    [JsonRequired]
    public IReadOnlyList<ExternalAssetBinding> Bindings { get; init; } = Array.Empty<ExternalAssetBinding>();

    public static ExternalAssetManifest Create(IEnumerable<ExternalAssetBinding> bindings)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        var copy = bindings.ToArray();
        var manifest = new ExternalAssetManifest
        {
            Format = FormatId,
            SchemaVersion = CurrentSchemaVersion,
            Bindings = Array.AsReadOnly(copy),
        };
        manifest.Validate();
        return manifest;
    }

    public void Validate()
    {
        if (!string.Equals(Format, FormatId, StringComparison.Ordinal))
            throw new InvalidDataException($"Unsupported external asset manifest format '{Format}'. Expected '{FormatId}'.");
        if (SchemaVersion != CurrentSchemaVersion)
            throw new InvalidDataException($"Unsupported external asset manifest schema version '{SchemaVersion}'. Expected '{CurrentSchemaVersion}'.");
        if (Bindings is null)
            throw new InvalidDataException("External asset manifest bindings list is missing.");
        if (Bindings.Count > MaxBindings)
            throw new InvalidDataException($"External asset manifest exceeds maximum binding count ({MaxBindings}).");

        var seenIds = new HashSet<StableAssetId>();
        for (int i = 0; i < Bindings.Count; i++)
        {
            ExternalAssetBinding? binding = Bindings[i];
            if (binding is null)
                throw new InvalidDataException($"External asset manifest binding at index {i} is null.");
            binding.Validate();
            if (!seenIds.Add(binding.AssetId))
                throw new InvalidDataException($"External asset manifest contains duplicate StableAssetId '{binding.AssetId}'.");
        }
    }

    public ExternalAssetBinding? FindById(StableAssetId assetId)
    {
        if (assetId.IsEmpty)
            return null;
        foreach (var binding in Bindings)
        {
            if (binding.AssetId == assetId)
                return binding;
        }
        return null;
    }

    public bool TryGetBinding(StableAssetId assetId, [NotNullWhen(true)] out ExternalAssetBinding? binding)
    {
        binding = FindById(assetId);
        return binding is not null;
    }

    public ExternalAssetManifest WithUpdatedBindings(IReadOnlyDictionary<StableAssetId, ExternalAssetBinding> updates)
    {
        ArgumentNullException.ThrowIfNull(updates);
        Validate();
        if (updates.Count == 0)
            return this;

        var knownIds = new HashSet<StableAssetId>(Bindings.Select(b => b.AssetId));
        foreach (var (id, replacement) in updates)
        {
            if (!knownIds.Contains(id))
                throw new KeyNotFoundException($"External asset manifest does not contain StableAssetId '{id}'.");
            ArgumentNullException.ThrowIfNull(replacement);
            if (replacement.AssetId != id)
                throw new InvalidDataException($"Replacement binding AssetId '{replacement.AssetId}' does not match target '{id}'.");
            replacement.Validate();
        }

        var updated = new ExternalAssetBinding[Bindings.Count];
        for (int i = 0; i < Bindings.Count; i++)
        {
            var current = Bindings[i];
            updated[i] = updates.TryGetValue(current.AssetId, out var replacement) ? replacement : current;
        }

        return Create(updated);
    }

    public byte[] ToJsonUtf8Bytes()
    {
        Validate();
        try
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(this, JsonOptions);
            if (bytes.Length > MaxJsonBytes)
                throw new InvalidDataException($"Serialized external asset manifest exceeds maximum size ({MaxJsonBytes} bytes).");
            return bytes;
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or ArgumentException)
        {
            throw new InvalidDataException($"External asset manifest could not be serialized: {error.Message}", error);
        }
    }

    public string ToJson() => StrictUtf8.GetString(ToJsonUtf8Bytes());

    public static ExternalAssetManifest FromJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        byte[] bytes = StrictUtf8.GetBytes(json);
        return FromJsonUtf8Bytes(bytes);
    }

    public static ExternalAssetManifest FromJsonUtf8Bytes(ReadOnlySpan<byte> utf8Json)
    {
        if (utf8Json.Length == 0 || utf8Json.Length > MaxJsonBytes)
            throw new InvalidDataException($"External asset manifest JSON payload must be between 1 and {MaxJsonBytes} bytes.");
        try
        {
            var manifest = JsonSerializer.Deserialize<ExternalAssetManifest>(utf8Json, JsonOptions)
                ?? throw new InvalidDataException("External asset manifest JSON deserialized to null.");
            if (manifest.Bindings is null)
                throw new InvalidDataException("External asset manifest bindings list cannot be null.");
            var normalized = manifest with
            {
                Bindings = new ReadOnlyCollection<ExternalAssetBinding>(manifest.Bindings.ToArray()),
            };
            normalized.Validate();
            return normalized;
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or ArgumentException)
        {
            throw new InvalidDataException($"External asset manifest JSON is invalid or unsupported: {error.Message}", error);
        }
    }
}

internal enum ReparsePointCheckStatus
{
    Safe,
    ReparsePointDetected,
    InvalidPath,
    AccessOrIoError
}

internal readonly record struct ReparsePointCheckResult(
    ReparsePointCheckStatus Status,
    string? OffendingPath,
    Exception? Error);

internal static class ExternalAssetPathSafety
{
    internal static StringComparer PathComparer { get; } = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private static StringComparison PathComparison { get; } = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    internal static bool ContainsControlCharacter(string value)
    {
        foreach (char c in value)
        {
            if (c < 0x20 || c == 0x7F)
                return true;
        }
        return false;
    }

    internal static bool IsValidSingleFileName(string fileName, [NotNullWhen(false)] out string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > ExternalAssetBinding.MaxTextLength)
        {
            errorMessage = "File name must be non-empty and within length limits.";
            return false;
        }
        if (ContainsControlCharacter(fileName))
        {
            errorMessage = "File name must not contain ASCII control characters.";
            return false;
        }
        if (fileName is "." or "..")
        {
            errorMessage = "File name must not be '.' or '..'.";
            return false;
        }
        if (fileName.Contains('/') || fileName.Contains('\\') || fileName.Contains(':'))
        {
            errorMessage = "File name must not contain path separators or ':'.";
            return false;
        }
        if (IsDosReservedDeviceNameSegment(fileName.AsSpan()))
        {
            errorMessage = $"File name '{fileName}' uses a reserved DOS device name.";
            return false;
        }
        errorMessage = null;
        return true;
    }

    internal static bool TryValidatePath(string? rawPath, bool allowParentTraversal, [NotNullWhen(false)] out string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            errorMessage = "Path cannot be null or whitespace.";
            return false;
        }
        if (rawPath.Length > ExternalAssetBinding.MaxTextLength)
        {
            errorMessage = $"Path exceeds maximum length ({ExternalAssetBinding.MaxTextLength}).";
            return false;
        }
        if (ContainsControlCharacter(rawPath))
        {
            errorMessage = "Path must not contain NUL or ASCII control characters.";
            return false;
        }

        // Reject UNC (\\host\share, //host/share), mixed double-slashes, and Win32 device/extended prefixes (\\?\, \\.\, //?/, //./).
        if (rawPath.Length >= 2 && rawPath[0] is '\\' or '/' && rawPath[1] is '\\' or '/')
        {
            errorMessage = "UNC, double-slash, and Win32 device/extended path prefixes are not allowed.";
            return false;
        }

        // Reject leading backslash on all platforms (drive-less root \foo and NT namespace \??\...).
        if (rawPath[0] == '\\')
        {
            errorMessage = "Drive-less rooted paths starting with '\\' are not allowed.";
            return false;
        }

        // On Windows, a leading '/' is a drive-less rooted path (Path.IsPathRooted=true, IsPathFullyQualified=false)
        // that silently discards baseDirectory in Path.Combine.
        if (OperatingSystem.IsWindows() && rawPath[0] == '/')
        {
            errorMessage = "Drive-less rooted paths starting with '/' are not allowed on Windows.";
            return false;
        }

        // Reject drive-relative paths (e.g. "X:foo", "X:"), NTFS ADS colons ("C:\dir\a.pmx:ads"),
        // and any colon outside a legal Windows absolute drive root ("X:\" or "X:/").
        int firstColon = rawPath.IndexOf(':');
        bool hasWindowsDrivePrefix = false;
        if (firstColon >= 0)
        {
            bool validWindowsDrive = OperatingSystem.IsWindows()
                && firstColon == 1
                && IsAsciiLetter(rawPath[0])
                && rawPath.Length >= 3
                && rawPath[2] is '\\' or '/'
                && rawPath.IndexOf(':', 2) < 0;
            if (!validWindowsDrive)
            {
                errorMessage = "Drive-relative paths, NTFS alternate data streams, and unexpected ':' characters are not allowed.";
                return false;
            }
            hasWindowsDrivePrefix = true;
        }

        ReadOnlySpan<char> remainder = hasWindowsDrivePrefix ? rawPath.AsSpan(2) : rawPath.AsSpan();
        int segStart = 0;
        for (int i = 0; i <= remainder.Length; i++)
        {
            if (i < remainder.Length && remainder[i] is not ('/' or '\\'))
                continue;

            ReadOnlySpan<char> segment = remainder.Slice(segStart, i - segStart);
            segStart = i + 1;
            if (segment.IsEmpty)
                continue;

            if (segment.SequenceEqual(".."))
            {
                if (!allowParentTraversal)
                {
                    errorMessage = "Path must not contain '..' parent directory traversal segments.";
                    return false;
                }
                continue;
            }

            if (segment.SequenceEqual("."))
                continue;

            if (IsDosReservedDeviceNameSegment(segment))
            {
                errorMessage = $"Path contains a reserved DOS device name segment ('{segment.ToString()}').";
                return false;
            }
        }

        errorMessage = null;
        return true;
    }

    internal static string NormalizeBaseDirectory(string baseDirectory)
    {
        if (!TryValidatePath(baseDirectory, allowParentTraversal: true, out string? baseError))
            throw new ArgumentException($"Invalid base directory: {baseError}", nameof(baseDirectory));
        string normalizedBase = NormalizeSeparators(baseDirectory);
        if (!Path.IsPathFullyQualified(normalizedBase) && Path.IsPathRooted(normalizedBase))
            throw new ArgumentException("Base directory must not be a drive-less rooted path.", nameof(baseDirectory));
        return Path.GetFullPath(normalizedBase);
    }

    internal static string? ResolveTrustedStopDirectory(string fullPath, string? baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory))
            return null;
        string normalizedBase = NormalizeBaseDirectory(baseDirectory);
        return IsPathWithinDirectory(fullPath, normalizedBase) ? normalizedBase : null;
    }

    internal static bool IsPathWithinDirectory(string fullPath, string fullBaseDirectory)
    {
        string normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath));
        string normalizedBase = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullBaseDirectory));
        if (PathComparer.Equals(normalizedPath, normalizedBase))
            return true;

        string baseWithSeparator = normalizedBase.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedBase
            : normalizedBase + Path.DirectorySeparatorChar;
        return normalizedPath.StartsWith(baseWithSeparator, PathComparison);
    }

    internal static string ResolveBindingPath(string sourcePath, string? baseDirectory)
    {
        if (!TryValidatePath(sourcePath, allowParentTraversal: false, out string? sourceError))
            throw new ArgumentException(sourceError, nameof(sourcePath));

        string normalized = NormalizeSeparators(sourcePath);
        if (Path.IsPathFullyQualified(normalized))
            return Path.GetFullPath(normalized);

        if (Path.IsPathRooted(normalized))
            throw new ArgumentException("Rooted path without full qualification cannot be combined with a base directory.", nameof(sourcePath));

        if (string.IsNullOrWhiteSpace(baseDirectory))
            return Path.GetFullPath(normalized);

        string fullBase = NormalizeBaseDirectory(baseDirectory);
        string combined = Path.GetFullPath(Path.Combine(fullBase, normalized));
        if (!IsPathWithinDirectory(combined, fullBase))
            throw new ArgumentException("Relative external asset path escapes the configured base directory.", nameof(sourcePath));
        return combined;
    }

    internal static void RejectReparsePoints(string path, string? stopAtDirectory = null)
    {
        ReparsePointCheckResult check = CheckReparsePoints(path, stopAtDirectory);
        switch (check.Status)
        {
            case ReparsePointCheckStatus.Safe:
                return;
            case ReparsePointCheckStatus.ReparsePointDetected:
                throw new IOException($"External asset path must not traverse a reparse point: {check.OffendingPath}");
            case ReparsePointCheckStatus.InvalidPath:
                throw new ArgumentException($"External asset path could not be inspected: {check.Error?.Message}", nameof(path), check.Error);
            case ReparsePointCheckStatus.AccessOrIoError:
                if (check.Error is not null)
                    ExceptionDispatchInfo.Capture(check.Error).Throw();
                throw new IOException($"External asset path attributes could not be inspected: {check.OffendingPath}");
            default:
                throw new IOException($"Unexpected reparse point check status '{check.Status}' for path: {path}");
        }
    }

    internal static bool HasReparsePoint(string path, string? stopAtDirectory = null)
        => CheckReparsePoints(path, stopAtDirectory).Status == ReparsePointCheckStatus.ReparsePointDetected;

    internal static ReparsePointCheckResult CheckReparsePoints(string path, string? stopAtDirectory = null)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new ReparsePointCheckResult(ReparsePointCheckStatus.InvalidPath, path, error);
        }

        string? normalizedStop = null;
        if (!string.IsNullOrWhiteSpace(stopAtDirectory))
        {
            try
            {
                string candidateStop = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stopAtDirectory));
                if (IsPathWithinDirectory(full, candidateStop))
                    normalizedStop = candidateStop;
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                normalizedStop = null;
            }
        }

        string trimmedFull = Path.TrimEndingDirectorySeparator(full);
        for (string? current = full; current is not null; current = Path.GetDirectoryName(current))
        {
            string trimmedCurrent = Path.TrimEndingDirectorySeparator(current);
            bool isLeaf = PathComparer.Equals(trimmedCurrent, trimmedFull);

            // On non-Windows hosts (e.g. macOS /var -> /private/var, /tmp -> /private/tmp, /etc -> /private/etc),
            // avoid falsely rejecting valid paths solely because a standard POSIX OS root ancestor is a symlink.
            if (!OperatingSystem.IsWindows() && !isLeaf && IsKnownPosixSystemSymlinkRoot(trimmedCurrent))
                continue;

            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(current);
            }
            catch (FileNotFoundException)
            {
                if (normalizedStop is not null && PathComparer.Equals(trimmedCurrent, normalizedStop))
                    break;
                continue;
            }
            catch (DirectoryNotFoundException)
            {
                if (normalizedStop is not null && PathComparer.Equals(trimmedCurrent, normalizedStop))
                    break;
                continue;
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return new ReparsePointCheckResult(ReparsePointCheckStatus.InvalidPath, current, error);
            }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException)
            {
                return new ReparsePointCheckResult(ReparsePointCheckStatus.AccessOrIoError, current, error);
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
                return new ReparsePointCheckResult(ReparsePointCheckStatus.ReparsePointDetected, current, null);

            if (normalizedStop is not null && PathComparer.Equals(trimmedCurrent, normalizedStop))
                break;
        }

        return new ReparsePointCheckResult(ReparsePointCheckStatus.Safe, null, null);
    }

    internal static string FormatStoredPath(string fullTargetPath, string? baseDirectory, bool preferRelative)
    {
        string normalizedTarget = Path.GetFullPath(fullTargetPath);
        if (!preferRelative || string.IsNullOrWhiteSpace(baseDirectory))
            return normalizedTarget;

        string normalizedBase = NormalizeBaseDirectory(baseDirectory);
        string? baseRoot = Path.GetPathRoot(normalizedBase);
        string? targetRoot = Path.GetPathRoot(normalizedTarget);
        if (!PathComparer.Equals(baseRoot, targetRoot))
            return normalizedTarget;

        string relative = Path.GetRelativePath(normalizedBase, normalizedTarget);
        if (relative.Equals(".", StringComparison.Ordinal)
            || relative.Equals("..", StringComparison.Ordinal)
            || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
            return normalizedTarget;
        return relative.Replace('\\', '/');
    }

    private static string NormalizeSeparators(string path)
        => path
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);

    private static bool IsAsciiLetter(char c)
        => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z');

    private static bool IsKnownPosixSystemSymlinkRoot(string trimmedPath)
        => trimmedPath is "/var" or "/tmp" or "/etc";

    private static bool IsDosReservedDeviceNameSegment(ReadOnlySpan<char> segment)
    {
        int dotIndex = segment.IndexOf('.');
        ReadOnlySpan<char> stem = (dotIndex >= 0 ? segment[..dotIndex] : segment).TrimEnd(' ');
        if (stem.IsEmpty)
            return false;

        if (stem.Length == 3)
        {
            return stem.Equals("CON", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("AUX", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase);
        }

        if (stem.Length == 4)
        {
            char suffix = stem[3];
            bool isReservedDigit = suffix is (>= '1' and <= '9') or '\u00B9' or '\u00B2' or '\u00B3';
            if (!isReservedDigit)
                return false;
            ReadOnlySpan<char> prefix = stem[..3];
            return prefix.Equals("COM", StringComparison.OrdinalIgnoreCase)
                || prefix.Equals("LPT", StringComparison.OrdinalIgnoreCase);
        }

        return stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase);
    }
}
