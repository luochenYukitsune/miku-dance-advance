// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;

namespace Yukiori.Formats.Interchange;

/// <summary>Graded fidelity level reported before writing a converted neutral asset.</summary>
public enum ConversionFidelity
{
    /// <summary>Data and semantics are preserved in the target format without loss.</summary>
    Preserved = 0,

    /// <summary>Data is represented in the target format with bounded approximation or synthesis.</summary>
    Approximated = 1,

    /// <summary>Data is partially retained within target format limits (for example, weight or UV channel cap).</summary>
    Truncated = 2,

    /// <summary>Data or feature cannot be represented in the target format and is omitted from target output.</summary>
    Lost = 3
}

/// <summary>Domain category for a neutral asset conversion diagnostic entry.</summary>
public enum ConversionDiagnosticCategory
{
    Topology = 0,
    MaterialPartition = 1,
    SkinningWeights = 2,
    Morph = 3,
    SkeletonAndIk = 4,
    Physics = 5,
    AdditionalUv = 6,
    TextureAndMaterial = 7,
    ProprietaryExtension = 8,
    SourceMetadata = 9
}

/// <summary>Standardized diagnostic codes emitted by neutral asset converters.</summary>
public static class ConversionDiagnosticCodes
{
    public const string MaterialPartitionPreserved = "MESH_MATERIAL_PARTITION_PRESERVED";
    public const string MaterialPartitionReordered = "MESH_MATERIAL_PARTITION_REORDERED";
    public const string MaterialPartitionFallbackFirst = "MESH_MATERIAL_PARTITION_FALLBACK_FIRST";
    public const string DefaultMaterialSynthesized = "MESH_DEFAULT_MATERIAL_SYNTHESIZED";
    public const string DefaultRootBoneSynthesized = "MESH_DEFAULT_ROOT_BONE_SYNTHESIZED";
    public const string SkinningWeightsPreserved = "MESH_SKINNING_WEIGHTS_PRESERVED";
    public const string SkinningWeightsTruncated = "MESH_SKINNING_WEIGHTS_TRUNCATED";
    public const string SkinningWeightsZeroFallback = "MESH_SKINNING_WEIGHTS_ZERO_FALLBACK";
    public const string SkinningWeightHintDowngraded = "MESH_SKINNING_WEIGHT_HINT_DOWNGRADED";
    public const string MorphPreserved = "MESH_MORPH_PRESERVED";
    public const string MorphUnsupportedTypeLost = "MESH_MORPH_UNSUPPORTED_TYPE_LOST";
    public const string MorphVersionIncompatibleLost = "MESH_MORPH_VERSION_INCOMPATIBLE_LOST";
    public const string MorphPayloadMismatchLost = "MESH_MORPH_PAYLOAD_MISMATCH_LOST";
    public const string MorphTargetRemapTruncated = "MESH_MORPH_TARGET_REMAP_TRUNCATED";
    public const string MorphAdditionalUvChannelMissing = "MESH_MORPH_ADDITIONAL_UV_CHANNEL_MISSING";
    public const string SkeletonIkPreserved = "MESH_SKELETON_IK_PRESERVED";
    public const string SkeletonAppendPreserved = "MESH_SKELETON_APPEND_PRESERVED";
    public const string SkeletonFeatureLost = "MESH_SKELETON_FEATURE_LOST";
    public const string DisplayFramesPreserved = "MESH_DISPLAY_FRAMES_PRESERVED";
    public const string DisplayFrameTargetDropped = "MESH_DISPLAY_FRAME_TARGET_DROPPED";
    public const string PhysicsRigidBodiesPreserved = "MESH_PHYSICS_RIGID_BODIES_PRESERVED";
    public const string PhysicsJointsPreserved = "MESH_PHYSICS_JOINTS_PRESERVED";
    public const string PhysicsSoftBodiesPreserved = "MESH_PHYSICS_SOFT_BODIES_PRESERVED";
    public const string PhysicsJointVersionLost = "MESH_PHYSICS_JOINT_VERSION_LOST";
    public const string PhysicsSoftBodyVersionLost = "MESH_PHYSICS_SOFT_BODY_VERSION_LOST";
    public const string PhysicsExternalFeatureLost = "MESH_PHYSICS_EXTERNAL_FEATURE_LOST";
    public const string AdditionalUvPreserved = "MESH_ADDITIONAL_UV_PRESERVED";
    public const string AdditionalUvTruncated = "MESH_ADDITIONAL_UV_TRUNCATED";
    public const string MotionChannelLost = "MOTION_CHANNEL_LOST";
    public const string MotionTimeRounded = "MOTION_TIME_ROUNDED";
    public const string MaterialScalarAdjusted = "MESH_MATERIAL_SCALAR_ADJUSTED";
    public const string MaterialDrawFlagsVersionLost = "MESH_MATERIAL_DRAW_FLAGS_VERSION_LOST";
    public const string MaterialTexturesPreserved = "MESH_MATERIAL_TEXTURES_PRESERVED";
    public const string TexturePrecisionApproximated = "MESH_TEXTURE_PRECISION_APPROXIMATED";
    public const string ProprietaryExtensionRetained = "MESH_PROPRIETARY_EXTENSION_RETAINED";
    public const string UnmappedFeatureLost = "MESH_UNMAPPED_FEATURE_LOST";
    public const string SourceMetadataRetained = "MESH_SOURCE_METADATA_RETAINED";
}

/// <summary>Single structured diagnostic item describing how a feature was handled during conversion.</summary>
public sealed record ConversionDiagnosticEntry(
    ConversionFidelity Fidelity,
    ConversionDiagnosticCategory Category,
    string Code,
    string Target,
    string Message,
    int AffectedCount = 1,
    double? MaxDeviation = null,
    bool RecoverableFromSourceMetadata = false);

/// <summary>Immutable, defensively copied proprietary source extension payload retained for lossless recovery.</summary>
public sealed class ProprietaryExtensionPayload
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private readonly byte[] _rawBytes;

    public ProprietaryExtensionPayload(
        string extensionId,
        ReadOnlySpan<byte> rawPayload,
        string mediaType = "application/octet-stream",
        string? summary = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extensionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaType);
        ExtensionId = extensionId;
        MediaType = mediaType;
        Summary = string.IsNullOrWhiteSpace(summary) ? null : summary;
        _rawBytes = rawPayload.ToArray();
    }

    public string ExtensionId { get; }

    public string MediaType { get; }

    public string? Summary { get; }

    public int ByteLength => _rawBytes.Length;

    public ReadOnlyMemory<byte> RawPayload => _rawBytes;

    public byte[] ToByteArray() => _rawBytes.Length == 0 ? Array.Empty<byte>() : (byte[])_rawBytes.Clone();

    public string GetUtf8Text() => StrictUtf8.GetString(_rawBytes);

    public static ProprietaryExtensionPayload FromUtf8Json(string extensionId, string json, string? summary = null)
    {
        ArgumentNullException.ThrowIfNull(json);
        return new ProprietaryExtensionPayload(extensionId, StrictUtf8.GetBytes(json), "application/json", summary);
    }

    public static ProprietaryExtensionPayload FromBytes(
        string extensionId,
        ReadOnlySpan<byte> bytes,
        string mediaType = "application/octet-stream",
        string? summary = null)
        => new(extensionId, bytes, mediaType, summary);
}

/// <summary>Immutable recoverable metadata describing the original asset and retained proprietary extensions.</summary>
public sealed class ConversionSourceMetadata
{
    private readonly ReadOnlyDictionary<string, string> _attributes;
    private readonly ReadOnlyCollection<ProprietaryExtensionPayload> _extensions;
    private readonly Dictionary<string, ProprietaryExtensionPayload> _extensionsById;

    public ConversionSourceMetadata(
        string sourceFormat,
        string logicalAssetName,
        string? sourceFormatVersion = null,
        string? sourceContentSha256 = null,
        long? sourceByteLength = null,
        IReadOnlyDictionary<string, string>? attributes = null,
        IReadOnlyList<ProprietaryExtensionPayload>? proprietaryExtensions = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFormat);
        ValidateLogicalAssetName(logicalAssetName);
        if (sourceByteLength is < 0)
            throw new ArgumentOutOfRangeException(nameof(sourceByteLength), "SourceByteLength must be non-negative.");
        if (sourceContentSha256 is not null)
            ValidateSha256Hex(sourceContentSha256);

        SourceFormat = sourceFormat;
        LogicalAssetName = logicalAssetName;
        SourceFormatVersion = string.IsNullOrWhiteSpace(sourceFormatVersion) ? null : sourceFormatVersion;
        SourceContentSha256 = sourceContentSha256?.ToLowerInvariant();
        SourceByteLength = sourceByteLength;

        var attrCopy = new Dictionary<string, string>(StringComparer.Ordinal);
        if (attributes is not null)
        {
            foreach (var (key, value) in attributes)
            {
                if (string.IsNullOrWhiteSpace(key))
                    throw new ArgumentException("Metadata attribute keys must be non-empty.", nameof(attributes));
                attrCopy[key] = value ?? throw new ArgumentException($"Metadata attribute '{key}' cannot have a null value.", nameof(attributes));
            }
        }
        _attributes = new ReadOnlyDictionary<string, string>(attrCopy);

        var extList = new List<ProprietaryExtensionPayload>(proprietaryExtensions?.Count ?? 0);
        var extMap = new Dictionary<string, ProprietaryExtensionPayload>(StringComparer.Ordinal);
        if (proprietaryExtensions is not null)
        {
            for (int i = 0; i < proprietaryExtensions.Count; i++)
            {
                var ext = proprietaryExtensions[i]
                    ?? throw new ArgumentException($"Proprietary extension at index {i} is null.", nameof(proprietaryExtensions));
                var cloned = new ProprietaryExtensionPayload(ext.ExtensionId, ext.RawPayload.Span, ext.MediaType, ext.Summary);
                if (!extMap.TryAdd(cloned.ExtensionId, cloned))
                    throw new ArgumentException($"Duplicate proprietary extension id '{cloned.ExtensionId}'.", nameof(proprietaryExtensions));
                extList.Add(cloned);
            }
        }

        _extensions = new ReadOnlyCollection<ProprietaryExtensionPayload>(extList);
        _extensionsById = extMap;
    }

    public string SourceFormat { get; }

    public string LogicalAssetName { get; }

    public string? SourceFormatVersion { get; }

    public string? SourceContentSha256 { get; }

    public long? SourceByteLength { get; }

    public IReadOnlyDictionary<string, string> Attributes => _attributes;

    public IReadOnlyList<ProprietaryExtensionPayload> ProprietaryExtensions => _extensions;

    public bool TryGetExtension(string extensionId, out ProprietaryExtensionPayload? payload)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extensionId);
        return _extensionsById.TryGetValue(extensionId, out payload);
    }

    private static void ValidateLogicalAssetName(string logicalAssetName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logicalAssetName);
        if (logicalAssetName.Contains('\0'))
            throw new ArgumentException("LogicalAssetName cannot contain NUL characters.", nameof(logicalAssetName));

        ReadOnlySpan<char> trimmed = logicalAssetName.AsSpan().Trim();
        if (Path.IsPathRooted(logicalAssetName)
            || Path.IsPathRooted(trimmed)
            || trimmed[0] is '/' or '\\'
            || (trimmed.Length >= 2 && char.IsAsciiLetter(trimmed[0]) && trimmed[1] == ':')
            || logicalAssetName.Contains("//", StringComparison.Ordinal)
            || logicalAssetName.Contains("\\\\", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "LogicalAssetName must be a portable relative logical identifier, not a rooted, drive-qualified, or UNC OS path.",
                nameof(logicalAssetName));
        }

        int segmentStart = 0;
        for (int i = 0; i <= logicalAssetName.Length; i++)
        {
            if (i < logicalAssetName.Length && logicalAssetName[i] is not ('/' or '\\'))
                continue;

            ReadOnlySpan<char> segment = logicalAssetName.AsSpan(segmentStart, i - segmentStart).Trim();
            if (segment.Equals("..", StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    "LogicalAssetName cannot contain parent directory traversal ('..') segments.",
                    nameof(logicalAssetName));
            }

            segmentStart = i + 1;
        }
    }

    private static void ValidateSha256Hex(string value)
    {
        if (value.Length != 64)
            throw new ArgumentException("SourceContentSha256 must be a 64-character hexadecimal SHA-256 digest.", nameof(value));
        foreach (char c in value)
        {
            bool isHex = c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F');
            if (!isHex)
                throw new ArgumentException("SourceContentSha256 contains non-hexadecimal characters.", nameof(value));
        }
    }
}

/// <summary>Structured pre-write diagnostic report for a neutral asset conversion.</summary>
public sealed class ConversionDiagnosticReport
{
    private readonly ReadOnlyCollection<ConversionDiagnosticEntry> _entries;

    public ConversionDiagnosticReport(
        string assetName,
        string sourceFormat,
        string targetFormat,
        IReadOnlyList<ConversionDiagnosticEntry> entries,
        ConversionSourceMetadata? sourceMetadata = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assetName);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFormat);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetFormat);
        ArgumentNullException.ThrowIfNull(entries);

        AssetName = assetName;
        SourceFormat = sourceFormat;
        TargetFormat = targetFormat;
        SourceMetadata = sourceMetadata;

        var copy = new List<ConversionDiagnosticEntry>(entries.Count);
        int preserved = 0, approximated = 0, truncated = 0, lost = 0;
        var worst = ConversionFidelity.Preserved;
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i] ?? throw new ArgumentException($"Diagnostic entry at index {i} is null.", nameof(entries));
            copy.Add(entry);
            switch (entry.Fidelity)
            {
                case ConversionFidelity.Preserved: preserved++; break;
                case ConversionFidelity.Approximated: approximated++; break;
                case ConversionFidelity.Truncated: truncated++; break;
                case ConversionFidelity.Lost: lost++; break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(entries), $"Unknown fidelity value {entry.Fidelity}.");
            }
            if (entry.Fidelity > worst) worst = entry.Fidelity;
        }

        _entries = new ReadOnlyCollection<ConversionDiagnosticEntry>(copy);
        PreservedCount = preserved;
        ApproximatedCount = approximated;
        TruncatedCount = truncated;
        LostCount = lost;
        WorstFidelity = worst;
    }

    public string AssetName { get; }

    public string SourceFormat { get; }

    public string TargetFormat { get; }

    public IReadOnlyList<ConversionDiagnosticEntry> Entries => _entries;

    public ConversionSourceMetadata? SourceMetadata { get; }

    public int PreservedCount { get; }

    public int ApproximatedCount { get; }

    public int TruncatedCount { get; }

    public int LostCount { get; }

    public ConversionFidelity WorstFidelity { get; }

    public bool HasApproximation => ApproximatedCount > 0;

    public bool HasTruncation => TruncatedCount > 0;

    public bool HasLoss => LostCount > 0;

    public bool RequiresPreWriteNotice => ApproximatedCount > 0 || TruncatedCount > 0 || LostCount > 0;

    public IReadOnlyList<ConversionDiagnosticEntry> GetByFidelity(ConversionFidelity fidelity)
        => _entries.Where(e => e.Fidelity == fidelity).ToArray();

    public IReadOnlyList<ConversionDiagnosticEntry> GetByCategory(ConversionDiagnosticCategory category)
        => _entries.Where(e => e.Category == category).ToArray();

    public string FormatPreWriteSummary()
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture,
            $"Conversion '{AssetName}' ({SourceFormat} -> {TargetFormat}): Preserved={PreservedCount}, Approximated={ApproximatedCount}, Truncated={TruncatedCount}, Lost={LostCount}");
        foreach (var entry in _entries)
        {
            if (entry.Fidelity == ConversionFidelity.Preserved)
                continue;
            sb.Append('\n');
            sb.Append(CultureInfo.InvariantCulture,
                $"  [{entry.Fidelity}] {entry.Code} ({entry.Target}, affected={entry.AffectedCount}): {entry.Message}");
        }
        return sb.ToString();
    }
}

/// <summary>Mutable collector used while assembling a <see cref="ConversionDiagnosticReport"/>.</summary>
public sealed class ConversionDiagnosticCollector
{
    private readonly List<ConversionDiagnosticEntry> _entries = [];

    public int Count => _entries.Count;

    public void Add(
        ConversionFidelity fidelity,
        ConversionDiagnosticCategory category,
        string code,
        string target,
        string message,
        int affectedCount = 1,
        double? maxDeviation = null,
        bool recoverableFromSourceMetadata = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        if (affectedCount < 0)
            throw new ArgumentOutOfRangeException(nameof(affectedCount), "AffectedCount must be non-negative.");
        if (maxDeviation is { } dev && !double.IsFinite(dev))
            throw new ArgumentException("MaxDeviation must be finite when provided.", nameof(maxDeviation));

        _entries.Add(new ConversionDiagnosticEntry(
            fidelity,
            category,
            code,
            target,
            message,
            affectedCount,
            maxDeviation,
            recoverableFromSourceMetadata));
    }

    public ConversionDiagnosticReport Build(
        string assetName,
        string sourceFormat,
        string targetFormat,
        ConversionSourceMetadata? sourceMetadata = null)
        => new(assetName, sourceFormat, targetFormat, _entries, sourceMetadata);
}
