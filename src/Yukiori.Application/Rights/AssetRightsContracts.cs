// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json.Serialization;

namespace Yukiori.Application.Rights;

/// <summary>Logical category of an asset used for deterministic credit sheet grouping.</summary>
public enum AssetKind
{
    Model = 0,
    Stage = 1,
    Motion = 2,
    Pose = 3,
    Camera = 4,
    Accessory = 5,
    Media = 6,
    Effect = 7,
    Other = 8,
}

/// <summary>Neutral format identifier detached from format-layer parser types.</summary>
public enum AssetRightsFormat
{
    Unknown = 0,
    Pmx = 1,
    Pmd = 2,
    Vmd = 3,
    Vpd = 4,
    Vrm0x = 5,
    Vrm10 = 6,
    Gltf = 7,
    AccessoryX = 8,
    Media = 9,
    Other = 10,
}

/// <summary>Structured specification version for VRM / glTF metadata inputs.</summary>
public enum VrmSpecVersion
{
    GltfOnly = 0,
    Vrm0x = 1,
    Vrm10 = 2,
}

/// <summary>Four-state policy value for each usage dimension. Absence of prohibition stays Unknown.</summary>
public enum TermPolicyState
{
    Unknown = 0,
    Allowed = 1,
    Conditional = 2,
    Prohibited = 3,
}

/// <summary>Eight core usage restriction dimensions tracked for MMD and VRM assets.</summary>
public enum UsageTermDimension
{
    Redistribution = 0,
    Modification = 1,
    CommercialUse = 2,
    AdultOrSexualUse = 3,
    ViolentOrGoreUse = 4,
    PoliticalOrReligiousUse = 5,
    AiTrainingUse = 6,
    CreditRequired = 7,
}

/// <summary>Extraction provenance ordered from lowest to highest precedence.</summary>
public enum RightsExtractionOrigin
{
    Unknown = 0,
    CompanionReadme = 1,
    EmbeddedComment = 2,
    StructuredSpec = 3,
    ManualOverride = 4,
}

/// <summary>Advisory confidence level of extracted metadata. Never implies legal authority.</summary>
public enum RightsConfidence
{
    None = 0,
    Low = 1,
    Medium = 2,
    High = 3,
    UserConfirmed = 4,
}

/// <summary>Severity level for non-blocking rights advisory notices.</summary>
public enum RightsNoticeSeverity
{
    Info = 0,
    Reminder = 1,
    Warning = 2,
}

/// <summary>Distinguishes private complete archival saves from external share packages.</summary>
public enum SaveAudienceMode
{
    PrivateComplete = 0,
    PublicSharePackage = 1,
}

/// <summary>Advisory risk classification during public share package preflight.</summary>
public enum ShareRiskLevel
{
    ClearByRecord = 0,
    NeedsReview = 1,
    Restricted = 2,
}

/// <summary>Text rendering format for credit sheets.</summary>
public enum CreditTextFormat
{
    PlainText = 0,
    Markdown = 1,
}

/// <summary>Built-in language selector for offline credit sheet templates.</summary>
public enum CreditLanguage
{
    ZhCn = 0,
    En = 1,
    Ja = 2,
}

/// <summary>Well-known non-blocking notice codes emitted by analysis, planning, and export.</summary>
public static class RightsNoticeCodes
{
    public const string RedistributionProhibited = "RedistributionProhibited";
    public const string ModificationProhibited = "ModificationProhibited";
    public const string CommercialUseProhibited = "CommercialUseProhibited";
    public const string AdultOrSexualUseProhibited = "AdultOrSexualUseProhibited";
    public const string ViolentOrGoreUseProhibited = "ViolentOrGoreUseProhibited";
    public const string PoliticalOrReligiousUseProhibited = "PoliticalOrReligiousUseProhibited";
    public const string AiTrainingUseProhibited = "AiTrainingUseProhibited";
    public const string CreditRequired = "CreditRequired";
    public const string TermsUnknown = "TermsUnknown";
    public const string AmbiguousClause = "AmbiguousClause";
    public const string TextTruncatedForAnalysis = "TextTruncatedForAnalysis";
    public const string LocalPathRedacted = "LocalPathRedacted";
    public const string ExportSanitizationApplied = "ExportSanitizationApplied";
    public const string ManualOverrideApplied = "ManualOverrideApplied";
    public const string UpstreamParseWarning = "UpstreamParseWarning";
}

/// <summary>Immutable 8-dimension x 4-state usage terms snapshot.</summary>
public sealed record AssetUsageTerms(
    TermPolicyState Redistribution = TermPolicyState.Unknown,
    TermPolicyState Modification = TermPolicyState.Unknown,
    TermPolicyState CommercialUse = TermPolicyState.Unknown,
    TermPolicyState AdultOrSexualUse = TermPolicyState.Unknown,
    TermPolicyState ViolentOrGoreUse = TermPolicyState.Unknown,
    TermPolicyState PoliticalOrReligiousUse = TermPolicyState.Unknown,
    TermPolicyState AiTrainingUse = TermPolicyState.Unknown,
    TermPolicyState CreditRequired = TermPolicyState.Unknown)
{
    public static AssetUsageTerms AllUnknown { get; } = new();

    public static ReadOnlySpan<UsageTermDimension> AllDimensions =>
    [
        UsageTermDimension.Redistribution,
        UsageTermDimension.Modification,
        UsageTermDimension.CommercialUse,
        UsageTermDimension.AdultOrSexualUse,
        UsageTermDimension.ViolentOrGoreUse,
        UsageTermDimension.PoliticalOrReligiousUse,
        UsageTermDimension.AiTrainingUse,
        UsageTermDimension.CreditRequired,
    ];

    [JsonIgnore]
    public bool HasAnyProhibited =>
        Redistribution == TermPolicyState.Prohibited ||
        Modification == TermPolicyState.Prohibited ||
        CommercialUse == TermPolicyState.Prohibited ||
        AdultOrSexualUse == TermPolicyState.Prohibited ||
        ViolentOrGoreUse == TermPolicyState.Prohibited ||
        PoliticalOrReligiousUse == TermPolicyState.Prohibited ||
        AiTrainingUse == TermPolicyState.Prohibited ||
        CreditRequired == TermPolicyState.Prohibited;

    [JsonIgnore]
    public bool HasAnyRestrictionReminder =>
        HasAnyProhibited ||
        Redistribution == TermPolicyState.Conditional ||
        Modification == TermPolicyState.Conditional ||
        CommercialUse == TermPolicyState.Conditional ||
        AdultOrSexualUse == TermPolicyState.Conditional ||
        ViolentOrGoreUse == TermPolicyState.Conditional ||
        PoliticalOrReligiousUse == TermPolicyState.Conditional ||
        AiTrainingUse == TermPolicyState.Conditional ||
        CreditRequired == TermPolicyState.Conditional;

    [JsonIgnore]
    public bool AreAllUnknown =>
        Redistribution == TermPolicyState.Unknown &&
        Modification == TermPolicyState.Unknown &&
        CommercialUse == TermPolicyState.Unknown &&
        AdultOrSexualUse == TermPolicyState.Unknown &&
        ViolentOrGoreUse == TermPolicyState.Unknown &&
        PoliticalOrReligiousUse == TermPolicyState.Unknown &&
        AiTrainingUse == TermPolicyState.Unknown &&
        CreditRequired == TermPolicyState.Unknown;

    public TermPolicyState GetState(UsageTermDimension dimension) => dimension switch
    {
        UsageTermDimension.Redistribution => Redistribution,
        UsageTermDimension.Modification => Modification,
        UsageTermDimension.CommercialUse => CommercialUse,
        UsageTermDimension.AdultOrSexualUse => AdultOrSexualUse,
        UsageTermDimension.ViolentOrGoreUse => ViolentOrGoreUse,
        UsageTermDimension.PoliticalOrReligiousUse => PoliticalOrReligiousUse,
        UsageTermDimension.AiTrainingUse => AiTrainingUse,
        UsageTermDimension.CreditRequired => CreditRequired,
        _ => throw new ArgumentOutOfRangeException(nameof(dimension), dimension, "Unknown usage term dimension."),
    };

    public AssetUsageTerms WithState(UsageTermDimension dimension, TermPolicyState state) => dimension switch
    {
        UsageTermDimension.Redistribution => this with { Redistribution = state },
        UsageTermDimension.Modification => this with { Modification = state },
        UsageTermDimension.CommercialUse => this with { CommercialUse = state },
        UsageTermDimension.AdultOrSexualUse => this with { AdultOrSexualUse = state },
        UsageTermDimension.ViolentOrGoreUse => this with { ViolentOrGoreUse = state },
        UsageTermDimension.PoliticalOrReligiousUse => this with { PoliticalOrReligiousUse = state },
        UsageTermDimension.AiTrainingUse => this with { AiTrainingUse = state },
        UsageTermDimension.CreditRequired => this with { CreditRequired = state },
        _ => throw new ArgumentOutOfRangeException(nameof(dimension), dimension, "Unknown usage term dimension."),
    };
}

/// <summary>Structured non-blocking advisory notice.</summary>
public sealed record AssetRightsNotice(
    string Code,
    RightsNoticeSeverity Severity,
    string Message);

/// <summary>Neutral free-text fragment submitted for conservative rights analysis.</summary>
public sealed record RightsTextSource(
    RightsExtractionOrigin Origin,
    string? Label,
    string Text);

/// <summary>Neutral structured metadata DTO for VRM 0.x / 1.0 and glTF 2.0 inputs.</summary>
public sealed record VrmStructuredTermsInput(
    VrmSpecVersion SpecVersion,
    string? Title = null,
    string? Version = null,
    IReadOnlyList<string>? Authors = null,
    string? CopyrightInformation = null,
    string? ContactInformation = null,
    IReadOnlyList<string>? References = null,
    string? ThirdPartyLicenses = null,
    string? LicenseName = null,
    string? LicenseUrl = null,
    string? OtherPermissionUrl = null,
    string? OtherLicenseUrl = null,
    string? AllowedUser = null,
    bool? AllowRedistribution = null,
    string? Modification = null,
    string? CommercialUsage = null,
    bool? AllowExcessivelySexualUsage = null,
    string? SexualUsageName = null,
    bool? AllowExcessivelyViolentUsage = null,
    string? ViolentUsageName = null,
    bool? AllowPoliticalOrReligiousUsage = null,
    bool? AllowAntisocialOrHateUsage = null,
    string? CreditNotation = null);

/// <summary>Neutral, path-free analysis input decoupled from format-layer readers.</summary>
public sealed record RightsAnalysisInput(
    string AssetKey,
    AssetKind AssetKind,
    AssetRightsFormat Format = AssetRightsFormat.Unknown,
    string? DisplayName = null,
    IReadOnlyList<string>? Authors = null,
    IReadOnlyList<string>? SourceUrls = null,
    VrmStructuredTermsInput? StructuredVrm = null,
    IReadOnlyList<RightsTextSource>? TextSources = null,
    IReadOnlyList<string>? UpstreamWarnings = null);

/// <summary>Field-level user override matched strictly by stable AssetKey.</summary>
public sealed record AssetRightsOverride(
    string AssetKey,
    string? DisplayName = null,
    IReadOnlyList<string>? Authors = null,
    IReadOnlyList<string>? SourceUrls = null,
    string? LicenseSummary = null,
    AssetUsageTerms? Terms = null,
    IReadOnlyDictionary<UsageTermDimension, TermPolicyState>? TermOverrides = null,
    string? UserNote = null,
    bool ReviewedByUser = true);

/// <summary>Sanitized read-only snapshot of automatic extraction preserved alongside manual overrides.</summary>
public sealed record AssetRightsAutoSnapshot(
    RightsExtractionOrigin Origin,
    RightsConfidence Confidence,
    string DisplayName,
    IReadOnlyList<string> Authors,
    IReadOnlyList<string> SourceUrls,
    string? LicenseSummary,
    AssetUsageTerms Terms,
    IReadOnlyList<AssetRightsNotice> Notices);

/// <summary>Sanitized, immutable rights record for a single logical asset.</summary>
public sealed record AssetRightsRecord(
    string AssetKey,
    AssetKind AssetKind,
    AssetRightsFormat Format,
    string DisplayName,
    IReadOnlyList<string> Authors,
    IReadOnlyList<string> SourceUrls,
    string? LicenseSummary,
    RightsExtractionOrigin Origin,
    RightsConfidence Confidence,
    bool ReviewedByUser,
    AssetUsageTerms Terms,
    IReadOnlyList<AssetRightsNotice> Notices,
    IReadOnlyList<string> SanitizedExcerpts,
    string? UserNote = null,
    int RedactedPathCount = 0,
    AssetRightsAutoSnapshot? AutomaticSnapshot = null);

/// <summary>Advisory risk assessment for a single asset during save or share planning.</summary>
public sealed record ShareAssetAssessment(
    string AssetKey,
    AssetKind AssetKind,
    string DisplayName,
    ShareRiskLevel RiskLevel,
    string ReasonCode,
    string AdvisoryMessage);

/// <summary>Sanitized entry describing an excluded asset for recipients to obtain independently.</summary>
public sealed record MissingAssetManifestEntry(
    string AssetKey,
    AssetKind AssetKind,
    string DisplayName,
    IReadOnlyList<string> Authors,
    IReadOnlyList<string> SourceUrls,
    string ExclusionReason,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ReplacementHint = null);

/// <summary>Non-blocking preflight plan distinguishing private complete saves from public share packages.</summary>
public sealed record SharePackagePreflightPlan(
    SaveAudienceMode Mode,
    string Disclaimer,
    bool IsBlocking,
    IReadOnlyList<string> IncludedAssetKeys,
    IReadOnlyList<string> ExcludedAssetKeys,
    IReadOnlyList<ShareAssetAssessment> Assessments,
    IReadOnlyList<MissingAssetManifestEntry> MissingAssetManifest);

/// <summary>Options controlling offline credit sheet rendering.</summary>
public sealed record CreditExportOptions(
    CreditTextFormat Format = CreditTextFormat.PlainText,
    CreditLanguage Language = CreditLanguage.ZhCn,
    bool IncludeRestrictionReminders = true,
    bool IncludeMissingManifest = true);

/// <summary>Sanitized output payload and diagnostics from text, Markdown, or JSON export.</summary>
public sealed record RightsExportResult(
    string Content,
    int RedactedPathCount,
    bool FinalSanitizationApplied,
    IReadOnlyList<AssetRightsNotice> Diagnostics);

/// <summary>Sanitization invariant summary recorded inside exported JSON archives.</summary>
public sealed record RightsArchiveSanitizationMetadata(
    bool LocalPathsExcluded,
    int RedactedPathCount);

/// <summary>Aggregate counts recorded inside exported JSON archives.</summary>
public sealed record RightsArchiveSummary(
    int TotalAssets,
    int RestrictedReminderCount,
    int UnknownTermsCount,
    int ReviewedByUserCount);

/// <summary>Serialized share-package section inside exported JSON archives.</summary>
public sealed record RightsArchiveSharePlan(
    SaveAudienceMode Mode,
    IReadOnlyList<string> ExcludedAssetKeys,
    IReadOnlyList<MissingAssetManifestEntry> MissingAssetManifest);

/// <summary>Serialized per-asset entry inside yukiori-asset-rights-archive v1 JSON documents.</summary>
public sealed record RightsArchiveAssetEntry(
    string AssetKey,
    AssetKind AssetKind,
    AssetRightsFormat Format,
    string DisplayName,
    IReadOnlyList<string> Authors,
    IReadOnlyList<string> SourceUrls,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? LicenseSummary,
    RightsExtractionOrigin Origin,
    RightsConfidence Confidence,
    bool ReviewedByUser,
    AssetUsageTerms Terms,
    IReadOnlyList<AssetRightsNotice> Notices,
    IReadOnlyList<string> SanitizedExcerpts,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? UserNote = null);

/// <summary>Strict, path-free JSON archive contract (yukiori-asset-rights-archive v1).</summary>
public sealed record RightsArchiveDocument(
    string Schema,
    int SchemaVersion,
    string Disclaimer,
    bool NetworkAccessed,
    RightsArchiveSanitizationMetadata Sanitization,
    RightsArchiveSummary Summary,
    IReadOnlyList<RightsArchiveAssetEntry> Assets,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    RightsArchiveSharePlan? SharePackagePlan = null);
