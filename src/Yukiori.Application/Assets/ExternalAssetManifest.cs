// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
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
    public const int MaxTextLength = AssetPathSafety.MaxPathTextLength;

    [JsonRequired]
    public required StableAssetId AssetId { get; init; }

    [JsonRequired]
    public required ExternalAssetKind Kind { get; init; }

    [JsonRequired]
    public required string SourcePath { get; init; }

    [JsonRequired]
    public required AssetContentFingerprint ExpectedFingerprint { get; init; }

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
        if (!AssetPathSafety.TryValidatePath(SourcePath, allowParentTraversal: false, out string? sourcePathError))
            throw new InvalidDataException($"External asset binding '{AssetId}' has an unsafe or invalid SourcePath: {sourcePathError}");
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
        if (ExpectedFileName is not null && !AssetPathSafety.IsValidSingleFileName(ExpectedFileName, out string? fileNameError))
            throw new InvalidDataException($"External asset binding '{AssetId}' ExpectedFileName is invalid: {fileNameError}");
    }

    public ExternalAssetBinding WithRelocatedSource(
        string newSourcePath,
        AssetContentFingerprint verifiedFingerprint,
        DateTimeOffset? observedWriteUtc = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newSourcePath);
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
        if (value.Length > MaxTextLength || AssetPathSafety.ContainsControlCharacter(value))
            throw new InvalidDataException($"External asset binding '{assetId}' field {fieldName} exceeds length limits or contains invalid characters.");
    }

    private static void ValidateOptionalText(string? value, string fieldName, StableAssetId assetId)
    {
        if (value is null)
            return;
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxTextLength || AssetPathSafety.ContainsControlCharacter(value))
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
