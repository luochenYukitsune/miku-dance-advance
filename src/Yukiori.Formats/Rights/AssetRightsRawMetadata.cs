// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Formats.Gltf;
using Yukiori.Formats.Vrm;

namespace Yukiori.Formats.Rights;

/// <summary>Unified source asset format identifier shared across rights metadata extraction, analysis, and archive export.</summary>
public enum AssetSourceFormat
{
    Unknown = 0,
    Pmx20 = 1,
    Pmx21 = 2,
    Pmd10 = 3,
    Vmd0001 = 4,
    Vmd0002 = 5,
    Vpd = 6,
    Vrm0x = 7,
    Vrm10 = 8,
    Gltf20 = 9,
    CompanionReadme = 10,
    AccessoryX = 11,
    Media = 12,
    Other = 13,
}

/// <summary>Standard structured warning codes emitted during non-blocking rights metadata extraction.</summary>
public static class AssetRightsWarningCodes
{
    public const string InvalidSignature = "InvalidSignature";
    public const string UnsupportedVersion = "UnsupportedVersion";
    public const string InvalidHeaderDataSize = "InvalidHeaderDataSize";
    public const string TruncatedData = "TruncatedData";
    public const string HeaderBudgetExceeded = "HeaderBudgetExceeded";
    public const string TextBudgetExceeded = "TextBudgetExceeded";
    public const string ExtractedTextTruncated = "ExtractedTextTruncated";
    public const string InvalidEncoding = "InvalidEncoding";
    public const string EncodingFallbackUsed = "EncodingFallbackUsed";
    public const string EncodingAmbiguous = "EncodingAmbiguous";
    public const string BinaryFileSkipped = "BinaryFileSkipped";
    public const string MalformedJson = "MalformedJson";
    public const string NoVrmExtension = "NoVrmExtension";
    public const string ConflictingVrmExtensions = "ConflictingVrmExtensions";
    public const string UnknownVrmExtensionFields = "UnknownVrmExtensionFields";
    public const string EnglishExtensionNotScanned = "EnglishExtensionNotScanned";
    public const string MaterialMemosTruncated = "MaterialMemosTruncated";
}

/// <summary>A non-blocking structured diagnostic produced during metadata extraction.</summary>
public sealed record AssetRightsParseWarning(string Code, string Message);

/// <summary>Bounded resource limits and decoding preferences for offline rights metadata extraction.</summary>
public sealed class AssetRightsReadOptions
{
    public const int DefaultMaxHeaderBytes = 16 * 1024 * 1024;
    public const int DefaultMaxTextBytes = 1 * 1024 * 1024;
    public const int DefaultMaxExtractedChars = 256 * 1024;
    public const int DefaultMaxMaterialMemos = 256;

    /// <summary>Maximum bytes read for PMX headers, PMD scans, VMD skips, and VRM/glTF JSON chunks.</summary>
    public int MaxHeaderBytes { get; init; } = DefaultMaxHeaderBytes;

    /// <summary>Maximum bytes read for text streams (VPD and companion Readme files).</summary>
    public int MaxTextBytes { get; init; } = DefaultMaxTextBytes;

    /// <summary>Maximum characters retained per extracted free-text fragment.</summary>
    public int MaxExtractedChars { get; init; } = DefaultMaxExtractedChars;

    /// <summary>Maximum non-empty <see cref="PmxMaterial.Memo"/> entries collected when enabled.</summary>
    public int MaxMaterialMemos { get; init; } = DefaultMaxMaterialMemos;

    /// <summary>Whether to extract non-empty <see cref="PmxMaterial.Memo"/> entries from an in-memory <see cref="PmxModel"/>.</summary>
    public bool IncludeMaterialMemos { get; init; }

    /// <summary>Preferred legacy ANSI code page (932 or 936) for VMD headers and ambiguous Readme tie-breaking.</summary>
    public int DefaultAnsiCodePage { get; init; } = 932;

    /// <summary>Text decoding mode for VPD comment extraction.</summary>
    public VpdTextEncoding VpdEncoding { get; init; } = VpdTextEncoding.Auto;

    /// <summary>Whether seekable PMD streams within <see cref="MaxHeaderBytes"/> also scan for the English extension.</summary>
    public bool ScanPmdEnglishExtension { get; init; } = true;

    internal void Validate()
    {
        if (MaxHeaderBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxHeaderBytes), MaxHeaderBytes, "MaxHeaderBytes must be positive.");
        if (MaxTextBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxTextBytes), MaxTextBytes, "MaxTextBytes must be positive.");
        if (MaxExtractedChars <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxExtractedChars), MaxExtractedChars, "MaxExtractedChars must be positive.");
        if (MaxMaterialMemos < 0)
            throw new ArgumentOutOfRangeException(nameof(MaxMaterialMemos), MaxMaterialMemos, "MaxMaterialMemos must be nonnegative.");
        if (DefaultAnsiCodePage is not (932 or 936))
            throw new ArgumentOutOfRangeException(nameof(DefaultAnsiCodePage), DefaultAnsiCodePage, "DefaultAnsiCodePage must be 932 (CP932) or 936 (CP936).");
        if (!Enum.IsDefined(VpdEncoding))
            throw new ArgumentOutOfRangeException(nameof(VpdEncoding), VpdEncoding, "Unknown VPD text encoding.");
    }
}

/// <summary>A single immutable text snippet extracted from an asset field or companion text stream.</summary>
public sealed record RawRightsTextFragment(
    string SourceField,
    string Text,
    string? DetectedEncoding = null,
    bool IsTruncated = false);

/// <summary>Track counts and role profile extracted from a VMD motion.</summary>
public sealed record VmdTrackProfile(
    int BoneKeyframeCount,
    int MorphKeyframeCount,
    int CameraKeyframeCount,
    int LightKeyframeCount,
    int SelfShadowKeyframeCount,
    int IkKeyframeCount)
{
    public bool HasCharacterTracks => BoneKeyframeCount > 0 || MorphKeyframeCount > 0 || IkKeyframeCount > 0;
    public bool HasCameraTracks => CameraKeyframeCount > 0;
    public bool HasLightTracks => LightKeyframeCount > 0 || SelfShadowKeyframeCount > 0;
}

/// <summary>
/// Unified structured metadata extracted from VRM 1.0 (<c>VRMC_vrm.meta</c>), VRM 0.x (<c>VRM.meta</c>),
/// and glTF 2.0 <c>asset</c>, shared directly between <see cref="AssetRightsMetadataReader"/> and <see cref="RightsRuleAnalyzer"/>.
/// </summary>
public sealed class VrmRawMetadata
{
    private IReadOnlyList<string> _authors = Array.Empty<string>();
    private IReadOnlyList<string> _references = Array.Empty<string>();

    public VrmSpecVersion SpecVersion { get; init; } = VrmSpecVersion.Unknown;
    public string? RawSpecVersion { get; init; }
    public string? Name { get; init; }
    public string? Title { get; init; }
    public string? Version { get; init; }

    public IReadOnlyList<string> Authors
    {
        get => _authors;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            _authors = Array.AsReadOnly(value.ToArray());
        }
    }

    public string? CopyrightInformation { get; init; }
    public string? ContactInformation { get; init; }

    public IReadOnlyList<string> References
    {
        get => _references;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            _references = Array.AsReadOnly(value.ToArray());
        }
    }

    public string? ThirdPartyLicenses { get; init; }
    public string? LicenseUrl { get; init; }
    public string? AvatarPermission { get; init; }
    public bool? AllowExcessivelyViolentUsage { get; init; }
    public bool? AllowExcessivelySexualUsage { get; init; }
    public string? CommercialUsage { get; init; }
    public bool? AllowPoliticalOrReligiousUsage { get; init; }
    public bool? AllowAntisocialOrHateUsage { get; init; }
    public string? CreditNotation { get; init; }
    public bool? AllowRedistribution { get; init; }
    public string? Modification { get; init; }
    public string? OtherLicenseUrl { get; init; }

    // VRM 0.x specific license/permission properties preserved alongside normalized fields.
    public string? ViolentUsageName { get; init; }
    public string? SexualUsageName { get; init; }
    public string? OtherPermissionUrl { get; init; }
    public string? LicenseName { get; init; }

    // glTF 2.0 top-level asset fallback properties.
    public string? GltfAssetCopyright { get; init; }
    public string? GltfAssetGenerator { get; init; }
    public string? GltfAssetVersion { get; init; }

    /// <summary>Count of unrecognized properties encountered inside the VRM meta object.</summary>
    public int UnknownMetaFieldCount { get; init; }

    /// <summary>Creates a <see cref="VrmRawMetadata"/> directly from the shared <see cref="VrmMetadataReader.TryReadHeaderMetadata"/> result.</summary>
    public static VrmRawMetadata FromHeaderMetadata(VrmHeaderMetadataResult header)
    {
        ArgumentNullException.ThrowIfNull(header);
        return FromVrmMetaInfo(header.SpecVersion, header.RawSpecVersion, header.Meta, header.GltfAsset);
    }

    /// <summary>Creates a <see cref="VrmRawMetadata"/> directly from a full <see cref="VrmDocumentMetadata"/> snapshot.</summary>
    public static VrmRawMetadata FromDocumentMetadata(VrmDocumentMetadata document, GltfHeaderAsset? gltfAsset = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        return FromVrmMetaInfo(document.SpecVersion, document.RawSpecVersion, document.Meta, gltfAsset);
    }

    private static VrmRawMetadata FromVrmMetaInfo(
        VrmSpecVersion specVersion,
        string? rawSpecVersion,
        VrmMetaInfo? meta,
        GltfHeaderAsset? gltfAsset)
    {
        string? effectiveRawSpec = !string.IsNullOrWhiteSpace(rawSpecVersion)
            ? rawSpecVersion
            : specVersion switch
            {
                VrmSpecVersion.Vrm1 => "1.0",
                VrmSpecVersion.Vrm0 => "0.x",
                _ => null,
            };

        return new VrmRawMetadata
        {
            SpecVersion = specVersion,
            RawSpecVersion = effectiveRawSpec,
            Name = meta?.Title,
            Title = meta?.Title,
            Version = meta?.Version,
            Authors = meta?.Authors ?? Array.Empty<string>(),
            CopyrightInformation = meta?.CopyrightInformation,
            ContactInformation = meta?.ContactInformation,
            References = meta?.References ?? Array.Empty<string>(),
            ThirdPartyLicenses = meta?.ThirdPartyLicenses,
            LicenseUrl = meta?.LicenseUrl,
            AvatarPermission = meta?.AvatarPermission,
            AllowExcessivelyViolentUsage = meta?.AllowExcessivelyViolentUsage,
            AllowExcessivelySexualUsage = meta?.AllowExcessivelySexualUsage,
            CommercialUsage = meta?.CommercialUsage,
            AllowPoliticalOrReligiousUsage = meta?.AllowPoliticalOrReligiousUsage,
            AllowAntisocialOrHateUsage = meta?.AllowAntisocialOrHateUsage,
            CreditNotation = meta?.CreditNotation,
            AllowRedistribution = meta?.AllowRedistribution,
            Modification = meta?.Modification,
            OtherLicenseUrl = meta?.OtherLicenseUrl,
            ViolentUsageName = meta?.RawViolentUsageName,
            SexualUsageName = meta?.RawSexualUsageName,
            OtherPermissionUrl = meta?.OtherPermissionUrl,
            LicenseName = meta?.LicenseName,
            GltfAssetCopyright = gltfAsset?.Copyright,
            GltfAssetGenerator = gltfAsset?.Generator,
            GltfAssetVersion = gltfAsset?.Version,
            UnknownMetaFieldCount = meta?.UnknownMetaFieldCount ?? 0,
        };
    }
}

/// <summary>
/// Immutable read-only snapshot of raw metadata and embedded comment text extracted from an asset stream or model.
/// Intentionally omits all local filesystem path fields.
/// </summary>
public sealed class AssetRightsRawMetadata
{
    private IReadOnlyList<RawRightsTextFragment> _textFragments = Array.Empty<RawRightsTextFragment>();
    private IReadOnlyList<AssetRightsParseWarning> _parseWarnings = Array.Empty<AssetRightsParseWarning>();

    public AssetSourceFormat Format { get; init; } = AssetSourceFormat.Unknown;
    public string? FormatVersion { get; init; }
    public string PrimaryName { get; init; } = string.Empty;
    public string SecondaryName { get; init; } = string.Empty;
    public string PrimaryComment { get; init; } = string.Empty;
    public string SecondaryComment { get; init; } = string.Empty;
    public string? DetectedEncoding { get; init; }
    public int? AnsiCodePage { get; init; }
    public bool HasEmbeddedRightsText { get; init; }

    public IReadOnlyList<RawRightsTextFragment> TextFragments
    {
        get => _textFragments;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            _textFragments = Array.AsReadOnly(value.ToArray());
        }
    }

    public VrmRawMetadata? VrmMetadata { get; init; }
    public VmdTrackProfile? VmdTracks { get; init; }

    public IReadOnlyList<AssetRightsParseWarning> ParseWarnings
    {
        get => _parseWarnings;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            _parseWarnings = Array.AsReadOnly(value.ToArray());
        }
    }

    public bool HasWarning(string code)
    {
        ArgumentException.ThrowIfNullOrEmpty(code);
        for (int i = 0; i < _parseWarnings.Count; i++)
        {
            if (string.Equals(_parseWarnings[i].Code, code, StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}
