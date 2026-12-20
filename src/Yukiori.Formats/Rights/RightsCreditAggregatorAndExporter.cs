// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yukiori.Formats.Rights;

/// <summary>Aggregates multi-asset rights records strictly by stable AssetKey, applies manual overrides with
/// highest precedence, and produces deterministic sorting independent of filesystem layout.</summary>
public static class RightsCreditAggregator
{
    private static readonly Comparison<AssetRightsRecord> DeterministicRecordComparison = CompareRecords;

    /// <summary>Analyzes inputs, deduplicates by AssetKey (never by DisplayName or path), applies optional
    /// manual overrides, and sorts deterministically.</summary>
    public static IReadOnlyList<AssetRightsRecord> Aggregate(
        IEnumerable<RightsAnalysisInput> inputs,
        IEnumerable<AssetRightsOverride>? overrides = null)
    {
        ArgumentNullException.ThrowIfNull(inputs);

        var analyzed = new List<AssetRightsRecord>();
        int index = 0;
        foreach (RightsAnalysisInput input in inputs)
        {
            if (input is null) continue;
            index++;
            analyzed.Add(RightsRuleAnalyzer.Analyze(input, $"asset-{index:D3}"));
        }

        return AggregateRecords(analyzed, overrides);
    }

    /// <summary>Deduplicates already-analyzed records by AssetKey, applies optional manual overrides, and sorts
    /// deterministically.</summary>
    public static IReadOnlyList<AssetRightsRecord> AggregateRecords(
        IEnumerable<AssetRightsRecord> records,
        IEnumerable<AssetRightsOverride>? overrides = null)
    {
        ArgumentNullException.ThrowIfNull(records);

        var byKey = new Dictionary<string, AssetRightsRecord>(StringComparer.Ordinal);
        int index = 0;
        foreach (AssetRightsRecord record in records)
        {
            if (record is null) continue;
            index++;
            string key = RightsTextSanitizer.SanitizeAssetKey(record.AssetKey, $"asset-{index:D3}");
            AssetRightsRecord normalized = key == record.AssetKey ? record : record with { AssetKey = key };
            byKey[key] = byKey.TryGetValue(key, out AssetRightsRecord? existing)
                ? MergeSameKeyRecords(existing, normalized)
                : normalized;
        }

        if (overrides is not null)
        {
            foreach (AssetRightsOverride ov in overrides)
            {
                if (ov is null || string.IsNullOrWhiteSpace(ov.AssetKey)) continue;
                string key = RightsTextSanitizer.SanitizeAssetKey(ov.AssetKey, string.Empty);
                if (key.Length == 0 || !byKey.TryGetValue(key, out AssetRightsRecord? current)) continue;
                byKey[key] = ApplyOverride(current, ov);
            }
        }

        var sorted = new List<AssetRightsRecord>(byKey.Values);
        sorted.Sort(DeterministicRecordComparison);
        return sorted;
    }

    internal static int CompareRecords(AssetRightsRecord left, AssetRightsRecord right)
    {
        int kindCompare = left.AssetKind.CompareTo(right.AssetKind);
        if (kindCompare != 0) return kindCompare;

        int nameCompare = StringComparer.Ordinal.Compare(left.DisplayName, right.DisplayName);
        if (nameCompare != 0) return nameCompare;

        return StringComparer.Ordinal.Compare(left.AssetKey, right.AssetKey);
    }

    private static AssetRightsRecord MergeSameKeyRecords(AssetRightsRecord first, AssetRightsRecord second)
    {
        bool preferSecond = second.Origin > first.Origin;
        AssetRightsRecord primary = preferSecond ? second : first;
        AssetRightsRecord secondary = preferSecond ? first : second;

        var authors = MergeStrings(primary.Authors, secondary.Authors, StringComparer.OrdinalIgnoreCase);
        var urls = MergeStrings(primary.SourceUrls, secondary.SourceUrls, StringComparer.OrdinalIgnoreCase);
        var excerpts = MergeStrings(primary.SanitizedExcerpts, secondary.SanitizedExcerpts, StringComparer.Ordinal);

        AssetUsageTerms mergedTerms = primary.Terms;
        foreach (UsageTermDimension dim in AssetUsageTerms.AllDimensions)
        {
            TermPolicyState pState = primary.Terms.GetState(dim);
            TermPolicyState sState = secondary.Terms.GetState(dim);
            if (pState == TermPolicyState.Unknown && sState != TermPolicyState.Unknown)
            {
                mergedTerms = mergedTerms.WithState(dim, sState);
            }
            else if (pState != TermPolicyState.Unknown &&
                     sState != TermPolicyState.Unknown &&
                     pState != sState &&
                     primary.Origin == secondary.Origin)
            {
                mergedTerms = mergedTerms.WithState(dim, TermPolicyState.Conditional);
            }
        }

        var notices = MergeNotices(primary.Notices, secondary.Notices, mergedTerms);

        return primary with
        {
            Authors = authors,
            SourceUrls = urls,
            LicenseSummary = primary.LicenseSummary ?? secondary.LicenseSummary,
            Terms = mergedTerms,
            Notices = notices,
            SanitizedExcerpts = excerpts,
            UserNote = primary.UserNote ?? secondary.UserNote,
            RedactedPathCount = primary.RedactedPathCount + secondary.RedactedPathCount,
            ReviewedByUser = primary.ReviewedByUser || secondary.ReviewedByUser,
            AutomaticSnapshot = primary.AutomaticSnapshot ?? secondary.AutomaticSnapshot,
        };
    }

    private static AssetRightsRecord ApplyOverride(AssetRightsRecord record, AssetRightsOverride ov)
    {
        AssetRightsAutoSnapshot snapshot = record.AutomaticSnapshot ?? new AssetRightsAutoSnapshot(
            record.Origin,
            record.Confidence,
            record.DisplayName,
            record.Authors,
            record.SourceUrls,
            record.LicenseSummary,
            record.Terms,
            record.Notices);

        int redactedCount = record.RedactedPathCount;

        string displayName = ov.DisplayName is not null
            ? RightsTextSanitizer.SanitizeDisplayName(ov.DisplayName, record.DisplayName)
            : record.DisplayName;

        IReadOnlyList<string> authors = ov.Authors is not null
            ? SanitizeOverrideAuthors(ov.Authors, ref redactedCount)
            : record.Authors;

        IReadOnlyList<string> urls = ov.SourceUrls is not null
            ? SanitizeOverrideUrls(ov.SourceUrls)
            : record.SourceUrls;

        string? licenseSummary = record.LicenseSummary;
        if (ov.LicenseSummary is not null)
        {
            string cleanSummary = RightsTextSanitizer.SanitizeSingleLine(
                ov.LicenseSummary,
                RightsTextSanitizer.DefaultMaxLicenseSummaryChars,
                out int summaryRedacted);
            redactedCount += summaryRedacted;
            licenseSummary = cleanSummary.Length > 0 ? cleanSummary : null;
        }

        AssetUsageTerms effectiveTerms = ov.Terms ?? record.Terms;
        if (ov.TermOverrides is not null)
        {
            foreach ((UsageTermDimension dimension, TermPolicyState state) in ov.TermOverrides)
            {
                effectiveTerms = effectiveTerms.WithState(dimension, state);
            }
        }

        string? userNote = record.UserNote;
        if (ov.UserNote is not null)
        {
            string cleanNote = RightsTextSanitizer.SanitizeFreeText(
                ov.UserNote,
                RightsTextSanitizer.DefaultMaxUserNoteChars,
                out int noteRedacted);
            redactedCount += noteRedacted;
            userNote = cleanNote.Length > 0 ? cleanNote : null;
        }

        // A private annotation makes no assertion about the extracted credit or terms.
        if (ov.UserNote is not null && ov.DisplayName is null && ov.Authors is null && ov.SourceUrls is null
            && ov.LicenseSummary is null && ov.Terms is null && ov.TermOverrides is not { Count: > 0 })
            return record with { UserNote = userNote, RedactedPathCount = redactedCount };

        var notices = RightsRuleAnalyzer.BuildTermNotices(effectiveTerms);
        notices.Add(new AssetRightsNotice(
            RightsNoticeCodes.ManualOverrideApplied,
            RightsNoticeSeverity.Info,
            "User manual override applied; original automatic extraction snapshot retained for review."));

        if (redactedCount > 0)
        {
            notices.Add(new AssetRightsNotice(
                RightsNoticeCodes.LocalPathRedacted,
                RightsNoticeSeverity.Info,
                $"Redacted {redactedCount} local path or credential pattern(s) during sanitization."));
        }

        return record with
        {
            DisplayName = displayName,
            Authors = authors,
            SourceUrls = urls,
            LicenseSummary = licenseSummary,
            // Restriction reminders use the archived origin. Editing an author, URL or
            // summary must not assert that the user confirmed inherited usage terms.
            Origin = ov.Terms is not null || ov.TermOverrides is { Count: > 0 }
                ? RightsExtractionOrigin.ManualOverride : record.Origin,
            Confidence = ov.ReviewedByUser ? RightsConfidence.UserConfirmed : RightsConfidence.High,
            ReviewedByUser = ov.ReviewedByUser,
            Terms = effectiveTerms,
            Notices = notices,
            UserNote = userNote,
            RedactedPathCount = redactedCount,
            AutomaticSnapshot = snapshot,
        };
    }

    private static List<string> SanitizeOverrideAuthors(IReadOnlyList<string> rawAuthors, ref int redactedCount)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in rawAuthors)
        {
            if (result.Count >= RightsRuleAnalyzer.MaxAuthorsPerAsset) break;
            string clean = RightsTextSanitizer.SanitizeSingleLine(raw, 96, out int redacted);
            redactedCount += redacted;
            if (clean.Length > 0 &&
                !string.Equals(clean, RightsTextSanitizer.RedactedPathToken, StringComparison.Ordinal) &&
                seen.Add(clean))
            {
                result.Add(clean);
            }
        }

        return result;
    }

    private static List<string> SanitizeOverrideUrls(IReadOnlyList<string> rawUrls)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in rawUrls)
        {
            if (result.Count >= RightsRuleAnalyzer.MaxUrlsPerAsset) break;
            string? clean = RightsTextSanitizer.SanitizeHttpUrl(raw);
            if (clean is not null && seen.Add(clean))
            {
                result.Add(clean);
            }
        }

        return result;
    }

    private static List<string> MergeStrings(
        IReadOnlyList<string> primary,
        IReadOnlyList<string> secondary,
        StringComparer comparer)
    {
        var result = new List<string>(primary.Count + secondary.Count);
        var seen = new HashSet<string>(comparer);
        foreach (string item in primary)
        {
            if (!string.IsNullOrWhiteSpace(item) && seen.Add(item)) result.Add(item);
        }

        foreach (string item in secondary)
        {
            if (!string.IsNullOrWhiteSpace(item) && seen.Add(item)) result.Add(item);
        }

        return result;
    }

    private static List<AssetRightsNotice> MergeNotices(
        IReadOnlyList<AssetRightsNotice> primary,
        IReadOnlyList<AssetRightsNotice> secondary,
        AssetUsageTerms mergedTerms)
    {
        var result = new List<AssetRightsNotice>();
        var seen = new HashSet<(string Code, string Message)>();

        foreach (AssetRightsNotice n in RightsRuleAnalyzer.BuildTermNotices(mergedTerms))
        {
            if (seen.Add((n.Code, n.Message))) result.Add(n);
        }

        foreach (AssetRightsNotice n in primary.Concat(secondary))
        {
            if (n.Code == RightsNoticeCodes.TermsUnknown && !mergedTerms.AreAllUnknown) continue;
            if (seen.Add((n.Code, n.Message))) result.Add(n);
        }

        return result;
    }
}

/// <summary>Plans private complete saves versus external share packages without blocking normal authoring,
/// generating a path-free missing asset manifest for user-excluded assets.</summary>
public static class SharePackageRightsPlanner
{
    public static SharePackagePreflightPlan CreatePlan(
        IReadOnlyList<AssetRightsRecord> records,
        SaveAudienceMode mode,
        IEnumerable<string>? excludedAssetKeys = null,
        CreditLanguage language = CreditLanguage.ZhCn)
    {
        ArgumentNullException.ThrowIfNull(records);

        var sorted = new List<AssetRightsRecord>(records.Count);
        foreach (AssetRightsRecord record in records)
        {
            if (record is not null) sorted.Add(record);
        }

        sorted.Sort(RightsCreditAggregator.CompareRecords);

        var excludedSet = new HashSet<string>(StringComparer.Ordinal);
        if (mode == SaveAudienceMode.PublicSharePackage && excludedAssetKeys is not null)
        {
            foreach (string rawKey in excludedAssetKeys)
            {
                if (string.IsNullOrWhiteSpace(rawKey)) continue;
                string sanitizedKey = RightsTextSanitizer.SanitizeAssetKey(rawKey, string.Empty);
                if (sanitizedKey.Length > 0) excludedSet.Add(sanitizedKey);
            }
        }

        var included = new List<string>(sorted.Count);
        var excluded = new List<string>();
        var assessments = new List<ShareAssetAssessment>(sorted.Count);
        var missingManifest = new List<MissingAssetManifestEntry>();

        foreach (AssetRightsRecord record in sorted)
        {
            string safeKey = RightsTextSanitizer.SanitizeAssetKey(record.AssetKey, "asset-000");
            string safeName = RightsTextSanitizer.SanitizeDisplayName(record.DisplayName, "unnamed-asset");
            (ShareRiskLevel risk, string reasonCode, string advisory) = AssessRedistribution(record, mode);

            assessments.Add(new ShareAssetAssessment(safeKey, record.AssetKind, safeName, risk, reasonCode, advisory));

            if (mode == SaveAudienceMode.PublicSharePackage && excludedSet.Contains(safeKey))
            {
                excluded.Add(safeKey);
                missingManifest.Add(new MissingAssetManifestEntry(
                    AssetKey: safeKey,
                    AssetKind: record.AssetKind,
                    DisplayName: safeName,
                    Authors: SanitizeStringList(record.Authors),
                    SourceUrls: SanitizeUrlList(record.SourceUrls),
                    ExclusionReason: reasonCode,
                    ReplacementHint: BuildReplacementHint(record.Authors, record.SourceUrls)));
            }
            else
            {
                included.Add(safeKey);
            }
        }

        return new SharePackagePreflightPlan(
            Mode: mode,
            Disclaimer: RightsExportFormatter.GetDisclaimer(language),
            IsBlocking: false,
            IncludedAssetKeys: included,
            ExcludedAssetKeys: excluded,
            Assessments: assessments,
            MissingAssetManifest: missingManifest);
    }

    private static (ShareRiskLevel Risk, string ReasonCode, string Advisory) AssessRedistribution(
        AssetRightsRecord record,
        SaveAudienceMode mode)
    {
        if (mode == SaveAudienceMode.PrivateComplete)
        {
            return record.Terms.Redistribution switch
            {
                TermPolicyState.Prohibited => (
                    ShareRiskLevel.Restricted,
                    "PrivateSaveRetainedWithRedistributionNotice",
                    "Private complete save retains all assets without blocking; redistribution appears prohibited if shared externally."),
                TermPolicyState.Allowed => (
                    ShareRiskLevel.ClearByRecord,
                    "PrivateSaveRetained",
                    "Private complete save retains all assets without blocking."),
                _ => (
                    ShareRiskLevel.NeedsReview,
                    "PrivateSaveRetainedTermsUnverified",
                    "Private complete save retains all assets without blocking; verify terms before sharing externally."),
            };
        }

        return record.Terms.Redistribution switch
        {
            TermPolicyState.Prohibited => (
                ShareRiskLevel.Restricted,
                RightsNoticeCodes.RedistributionProhibited,
                "Redistribution appears prohibited; consider excluding this asset from external share packages."),
            TermPolicyState.Conditional => (
                ShareRiskLevel.NeedsReview,
                "RedistributionConditional",
                "Redistribution appears conditional or ambiguous; verify original creator terms before sharing."),
            TermPolicyState.Allowed => (
                ShareRiskLevel.ClearByRecord,
                "RedistributionAllowedByRecord",
                "Recorded metadata indicates redistribution may be permitted (advisory only; verify original creator terms)."),
            _ => (
                ShareRiskLevel.NeedsReview,
                "RedistributionUnknown",
                "Redistribution terms are unknown; verify original creator terms before including in a share package."),
        };
    }

    private static string? BuildReplacementHint(IReadOnlyList<string> authors, IReadOnlyList<string> sourceUrls)
    {
        if (sourceUrls.Count > 0) return "Obtain directly from the creator source URL listed above.";
        if (authors.Count > 0) return "Search for the original distribution published by the listed creator.";
        return "Obtain the matching asset separately from its original creator.";
    }

    private static List<string> SanitizeStringList(IReadOnlyList<string> values)
    {
        var result = new List<string>(values.Count);
        foreach (string v in values)
        {
            string clean = RightsTextSanitizer.SanitizeSingleLine(v, 96, out _);
            if (clean.Length > 0 && !string.Equals(clean, RightsTextSanitizer.RedactedPathToken, StringComparison.Ordinal))
            {
                result.Add(clean);
            }
        }

        return result;
    }

    private static List<string> SanitizeUrlList(IReadOnlyList<string> values)
    {
        var result = new List<string>(values.Count);
        foreach (string v in values)
        {
            string? clean = RightsTextSanitizer.SanitizeHttpUrl(v);
            if (clean is not null) result.Add(clean);
        }

        return result;
    }
}

/// <summary>Renders trilingual PlainText/Markdown credit sheets and strictly validates round-trip
/// yukiori-asset-rights-archive v1 JSON exports with mandatory non-legal-advice disclaimers and
/// final local-path leak verification.</summary>
public static class RightsExportFormatter
{
    public const string ArchiveSchema = "yukiori-asset-rights-archive";
    public const int ArchiveSchemaVersion = 1;
    public const int MaxArchiveAssets = 10_000;
    public const int MaxArchiveBytes = 16 * 1024 * 1024;

    private static readonly UTF8Encoding Utf8Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
    };

    private sealed record LanguagePack(
        string Title,
        string DisclaimerPrefix,
        string DisclaimerBody,
        string AuthorLabel,
        string SourceLabel,
        string PendingAuthor,
        string UndetectedSource,
        string RemindersHeading,
        string MissingManifestHeading,
        string UnknownTermsTag,
        string UnknownTermsHint,
        string ExclusionReasonLabel,
        string OriginStructuredSpec,
        string OriginEmbeddedComment,
        string OriginCompanionReadme,
        string OriginManualOverride,
        string OriginManualUnreviewed,
        string OriginUnknown,
        IReadOnlyDictionary<RightsAssetKind, string> KindLabels,
        IReadOnlyDictionary<UsageTermDimension, string> ProhibitedLabels,
        IReadOnlyDictionary<UsageTermDimension, string> ConditionalLabels);

    private static readonly IReadOnlyDictionary<CreditLanguage, LanguagePack> LanguagePacks =
        new Dictionary<CreditLanguage, LanguagePack>
        {
            [CreditLanguage.ZhCn] = new(
                Title: "借物表 / Credits",
                DisclaimerPrefix: "[免责声明]",
                DisclaimerBody: "以下清单由 Yukiori/MDA 离线只读辅助整理，仅供参考，不构成法律意见或使用授权；发布与二次分发前请以原作者原始条款为准。",
                AuthorLabel: "作者",
                SourceLabel: "来源",
                PendingAuthor: "(待补充)",
                UndetectedSource: "(未检出)",
                RemindersHeading: "发布前使用限制提醒（仅供参考）",
                MissingManifestHeading: "对外分享包已排除素材清单（脱敏）",
                UnknownTermsTag: "条款未知",
                UnknownTermsHint: "未检出明确授权条款，对外分享工程包前请核实",
                ExclusionReasonLabel: "排除原因",
                OriginStructuredSpec: "来源: VRM 结构化元信息",
                OriginEmbeddedComment: "来源: 内嵌注释启发式线索，建议人工复核",
                OriginCompanionReadme: "来源: 伴随 Readme 启发式线索，建议人工复核",
                OriginManualOverride: "来源: 人工修订确认",
                OriginManualUnreviewed: "来源: 人工修订，尚未核对",
                OriginUnknown: "来源: 未检出明确说明",
                KindLabels: new Dictionary<RightsAssetKind, string>
                {
                    [RightsAssetKind.Model] = "模型 / Models",
                    [RightsAssetKind.Stage] = "场景 / Stages",
                    [RightsAssetKind.Motion] = "动作 / Motions",
                    [RightsAssetKind.Pose] = "姿势 / Poses",
                    [RightsAssetKind.Camera] = "镜头 / Cameras",
                    [RightsAssetKind.Accessory] = "附件 / Accessories",
                    [RightsAssetKind.Media] = "音视频与媒体 / Media",
                    [RightsAssetKind.Effect] = "特效 / Effects",
                    [RightsAssetKind.Other] = "其他 / Other",
                },
                ProhibitedLabels: new Dictionary<UsageTermDimension, string>
                {
                    [UsageTermDimension.Redistribution] = "禁止再配布",
                    [UsageTermDimension.Modification] = "禁止改模",
                    [UsageTermDimension.CommercialUse] = "禁止商用",
                    [UsageTermDimension.AdultOrSexualUse] = "禁止 R-18",
                    [UsageTermDimension.ViolentOrGoreUse] = "禁止暴力/R-18G",
                    [UsageTermDimension.PoliticalOrReligiousUse] = "禁止政治/宗教用途",
                    [UsageTermDimension.AiTrainingUse] = "禁止AI训练",
                    [UsageTermDimension.CreditRequired] = "署名受限",
                },
                ConditionalLabels: new Dictionary<UsageTermDimension, string>
                {
                    [UsageTermDimension.Redistribution] = "再配布需复核",
                    [UsageTermDimension.Modification] = "改模需复核",
                    [UsageTermDimension.CommercialUse] = "商用需复核",
                    [UsageTermDimension.AdultOrSexualUse] = "R-18 需复核",
                    [UsageTermDimension.ViolentOrGoreUse] = "暴力表现需复核",
                    [UsageTermDimension.PoliticalOrReligiousUse] = "政治/宗教用途需复核",
                    [UsageTermDimension.AiTrainingUse] = "AI训练需复核",
                    [UsageTermDimension.CreditRequired] = "必须署名",
                }),
            [CreditLanguage.En] = new(
                Title: "Credits",
                DisclaimerPrefix: "[Disclaimer]",
                DisclaimerBody: "Advisory only. Offline read-only extraction does not constitute legal advice or a license grant. Verify original creator terms before publishing or redistributing.",
                AuthorLabel: "Author",
                SourceLabel: "Source",
                PendingAuthor: "(to be filled)",
                UndetectedSource: "(not detected)",
                RemindersHeading: "Pre-Publication Usage Reminders (Advisory Only)",
                MissingManifestHeading: "Excluded Assets Manifest for Share Package (Sanitized)",
                UnknownTermsTag: "Terms Unknown",
                UnknownTermsHint: "No explicit license terms detected; verify before sharing",
                ExclusionReasonLabel: "Reason",
                OriginStructuredSpec: "Origin: Structured VRM metadata",
                OriginEmbeddedComment: "Origin: Embedded comment heuristic, manual review recommended",
                OriginCompanionReadme: "Origin: Companion Readme heuristic, manual review recommended",
                OriginManualOverride: "Origin: Manual user override",
                OriginManualUnreviewed: "Origin: Manual edit, not reviewed",
                OriginUnknown: "Origin: No explicit statement detected",
                KindLabels: new Dictionary<RightsAssetKind, string>
                {
                    [RightsAssetKind.Model] = "Models",
                    [RightsAssetKind.Stage] = "Stages",
                    [RightsAssetKind.Motion] = "Motions",
                    [RightsAssetKind.Pose] = "Poses",
                    [RightsAssetKind.Camera] = "Cameras",
                    [RightsAssetKind.Accessory] = "Accessories",
                    [RightsAssetKind.Media] = "Media",
                    [RightsAssetKind.Effect] = "Effects",
                    [RightsAssetKind.Other] = "Other",
                },
                ProhibitedLabels: new Dictionary<UsageTermDimension, string>
                {
                    [UsageTermDimension.Redistribution] = "No Redistribution",
                    [UsageTermDimension.Modification] = "No Modification",
                    [UsageTermDimension.CommercialUse] = "No Commercial Use",
                    [UsageTermDimension.AdultOrSexualUse] = "No R-18 / NSFW",
                    [UsageTermDimension.ViolentOrGoreUse] = "No Violence / Gore",
                    [UsageTermDimension.PoliticalOrReligiousUse] = "No Political / Religious Use",
                    [UsageTermDimension.AiTrainingUse] = "No AI Training",
                    [UsageTermDimension.CreditRequired] = "Credit Restricted",
                },
                ConditionalLabels: new Dictionary<UsageTermDimension, string>
                {
                    [UsageTermDimension.Redistribution] = "Conditional Redistribution",
                    [UsageTermDimension.Modification] = "Conditional Modification",
                    [UsageTermDimension.CommercialUse] = "Conditional Commercial Use",
                    [UsageTermDimension.AdultOrSexualUse] = "Conditional R-18",
                    [UsageTermDimension.ViolentOrGoreUse] = "Conditional Violence",
                    [UsageTermDimension.PoliticalOrReligiousUse] = "Conditional Political/Religious",
                    [UsageTermDimension.AiTrainingUse] = "Conditional AI Training",
                    [UsageTermDimension.CreditRequired] = "Credit Required",
                }),
            [CreditLanguage.Ja] = new(
                Title: "クレジット / Credits",
                DisclaimerPrefix: "[免責事項]",
                DisclaimerBody: "本リストは Yukiori/MDA によるオフライン読み取り専用補助出力であり、参考情報に過ぎません。法的助言や利用許諾を構成するものではないため、公開・再配布前に必ず原作者の利用規約をご確認ください。",
                AuthorLabel: "作者",
                SourceLabel: "配布元",
                PendingAuthor: "(要確認)",
                UndetectedSource: "(未検出)",
                RemindersHeading: "公開前の利用制限メモ（参考情報）",
                MissingManifestHeading: "共有パッケージ除外素材リスト（パス除外済）",
                UnknownTermsTag: "規約不明",
                UnknownTermsHint: "明確な利用規約が未検出のため、共有前にご確認ください",
                ExclusionReasonLabel: "除外理由",
                OriginStructuredSpec: "出典: VRM 構造化メタデータ",
                OriginEmbeddedComment: "出典: 埋め込みコメントからの参考抽出（手動確認推奨）",
                OriginCompanionReadme: "出典: 付属 Readme からの参考抽出（手動確認推奨）",
                OriginManualOverride: "出典: ユーザー手動編集",
                OriginManualUnreviewed: "出典: 手動編集（未確認）",
                OriginUnknown: "出典: 明確な記載なし",
                KindLabels: new Dictionary<RightsAssetKind, string>
                {
                    [RightsAssetKind.Model] = "モデル / Models",
                    [RightsAssetKind.Stage] = "ステージ / Stages",
                    [RightsAssetKind.Motion] = "モーション / Motions",
                    [RightsAssetKind.Pose] = "ポーズ / Poses",
                    [RightsAssetKind.Camera] = "カメラ / Cameras",
                    [RightsAssetKind.Accessory] = "アクセサリ / Accessories",
                    [RightsAssetKind.Media] = "メディア / Media",
                    [RightsAssetKind.Effect] = "エフェクト / Effects",
                    [RightsAssetKind.Other] = "その他 / Other",
                },
                ProhibitedLabels: new Dictionary<UsageTermDimension, string>
                {
                    [UsageTermDimension.Redistribution] = "再配布禁止",
                    [UsageTermDimension.Modification] = "改造禁止",
                    [UsageTermDimension.CommercialUse] = "商用禁止",
                    [UsageTermDimension.AdultOrSexualUse] = "R-18禁止",
                    [UsageTermDimension.ViolentOrGoreUse] = "暴力・R-18G禁止",
                    [UsageTermDimension.PoliticalOrReligiousUse] = "政治・宗教利用禁止",
                    [UsageTermDimension.AiTrainingUse] = "AI学習禁止",
                    [UsageTermDimension.CreditRequired] = "クレジット制限",
                },
                ConditionalLabels: new Dictionary<UsageTermDimension, string>
                {
                    [UsageTermDimension.Redistribution] = "再配布条件要確認",
                    [UsageTermDimension.Modification] = "改造条件要確認",
                    [UsageTermDimension.CommercialUse] = "商用条件要確認",
                    [UsageTermDimension.AdultOrSexualUse] = "R-18要確認",
                    [UsageTermDimension.ViolentOrGoreUse] = "暴力表現要確認",
                    [UsageTermDimension.PoliticalOrReligiousUse] = "政治・宗教利用要確認",
                    [UsageTermDimension.AiTrainingUse] = "AI学習要確認",
                    [UsageTermDimension.CreditRequired] = "クレジット必須",
                }),
        };

    public static string GetDisclaimer(CreditLanguage language)
        => GetPack(language).DisclaimerBody;

    /// <summary>Renders a deterministic, sanitized PlainText or Markdown credit sheet.</summary>
    public static RightsExportResult ExportCredits(
        IReadOnlyList<AssetRightsRecord> records,
        CreditExportOptions? options = null,
        SharePackagePreflightPlan? sharePlan = null)
    {
        ArgumentNullException.ThrowIfNull(records);

        CreditExportOptions effectiveOptions = options ?? new CreditExportOptions();
        LanguagePack pack = GetPack(effectiveOptions.Language);
        List<AssetRightsRecord> sorted = PrepareSortedRecords(records);

        int totalRedacted = sorted.Sum(r => Math.Max(0, r.RedactedPathCount));
        var sb = new StringBuilder();

        if (effectiveOptions.Format == CreditTextFormat.Markdown)
        {
            sb.Append("# ").Append(pack.Title).Append('\n');
            sb.Append('\n');
            sb.Append("> **").Append(pack.DisclaimerPrefix).Append("** ").Append(pack.DisclaimerBody).Append('\n');
        }
        else
        {
            sb.Append("=== ").Append(pack.Title).Append(" ===\n");
            sb.Append(pack.DisclaimerPrefix).Append(' ').Append(pack.DisclaimerBody).Append('\n');
        }

        foreach (IGrouping<RightsAssetKind, AssetRightsRecord> group in sorted.GroupBy(r => r.AssetKind))
        {
            string kindLabel = pack.KindLabels[group.Key];
            sb.Append('\n');
            if (effectiveOptions.Format == CreditTextFormat.Markdown)
            {
                sb.Append("## ").Append(kindLabel).Append('\n');
            }
            else
            {
                sb.Append('[').Append(kindLabel).Append("]\n");
            }

            foreach (AssetRightsRecord record in group)
            {
                string displayName = RightsTextSanitizer.SanitizeDisplayName(record.DisplayName, "unnamed-asset");
                string authorsText = FormatAuthors(record.Authors, pack.PendingAuthor);
                string sourcesText = FormatUrls(record.SourceUrls, pack.UndetectedSource);

                if (effectiveOptions.Format == CreditTextFormat.Markdown)
                {
                    sb.Append("- **").Append(displayName).Append("** | ")
                      .Append(pack.AuthorLabel).Append(": ").Append(authorsText).Append(" | ")
                      .Append(pack.SourceLabel).Append(": ").Append(sourcesText).Append('\n');
                }
                else
                {
                    sb.Append("- ").Append(displayName).Append(" | ")
                      .Append(pack.AuthorLabel).Append(": ").Append(authorsText).Append(" | ")
                      .Append(pack.SourceLabel).Append(": ").Append(sourcesText).Append('\n');
                }
            }
        }

        if (effectiveOptions.IncludeRestrictionReminders)
        {
            var reminderLines = BuildReminderLines(sorted, pack);
            if (reminderLines.Count > 0)
            {
                sb.Append('\n');
                if (effectiveOptions.Format == CreditTextFormat.Markdown)
                {
                    sb.Append("## ").Append(pack.RemindersHeading).Append('\n');
                }
                else
                {
                    sb.Append('[').Append(pack.RemindersHeading).Append("]\n");
                }

                foreach (string line in reminderLines)
                {
                    sb.Append("- ").Append(line).Append('\n');
                }
            }
        }

        if (effectiveOptions.IncludeMissingManifest && sharePlan?.MissingAssetManifest is { Count: > 0 } missing)
        {
            sb.Append('\n');
            if (effectiveOptions.Format == CreditTextFormat.Markdown)
            {
                sb.Append("## ").Append(pack.MissingManifestHeading).Append('\n');
            }
            else
            {
                sb.Append('[').Append(pack.MissingManifestHeading).Append("]\n");
            }

            foreach (MissingAssetManifestEntry entry in missing)
            {
                string name = RightsTextSanitizer.SanitizeDisplayName(entry.DisplayName, "unnamed-asset");
                string authorsText = FormatAuthors(entry.Authors, pack.PendingAuthor);
                string sourcesText = FormatUrls(entry.SourceUrls, pack.UndetectedSource);
                string reason = RightsTextSanitizer.SanitizeSingleLine(entry.ExclusionReason, 96, out int reasonRedacted);
                totalRedacted += reasonRedacted;

                sb.Append("- ").Append(name)
                  .Append(" | ").Append(pack.AuthorLabel).Append(": ").Append(authorsText)
                  .Append(" | ").Append(pack.SourceLabel).Append(": ").Append(sourcesText)
                  .Append(" | ").Append(pack.ExclusionReasonLabel).Append(": ").Append(reason)
                  .Append('\n');
            }
        }

        string rendered = sb.ToString();
        var diagnostics = new List<AssetRightsNotice>();
        bool finalSanitizationApplied = false;

        if (RightsTextSanitizer.ContainsLocalPathLeak(rendered) || RightsTextSanitizer.ContainsUrlCredentials(rendered))
        {
            rendered = RightsTextSanitizer.RedactFinalText(rendered, out int finalRedacted);
            totalRedacted += finalRedacted;
            finalSanitizationApplied = true;
            diagnostics.Add(new AssetRightsNotice(
                RightsNoticeCodes.ExportSanitizationApplied,
                RightsNoticeSeverity.Warning,
                $"Final export leak check redacted {finalRedacted} unexpected path or credential pattern(s)."));
        }

        return new RightsExportResult(rendered, totalRedacted, finalSanitizationApplied, diagnostics);
    }

    /// <summary>Builds a sanitized <see cref="RightsArchiveDocument"/> (yukiori-asset-rights-archive v1).</summary>
    public static RightsArchiveDocument BuildArchiveDocument(
        IReadOnlyList<AssetRightsRecord> records,
        SharePackagePreflightPlan? sharePlan = null,
        CreditLanguage language = CreditLanguage.En)
    {
        ArgumentNullException.ThrowIfNull(records);

        List<AssetRightsRecord> sorted = PrepareSortedRecords(records);
        if (sorted.Count > MaxArchiveAssets)
        {
            throw new InvalidDataException($"Rights archive cannot exceed {MaxArchiveAssets} assets.");
        }

        int totalRedacted = 0;
        int restrictedCount = 0;
        int unknownCount = 0;
        int reviewedCount = 0;

        var entries = new List<RightsArchiveAssetEntry>(sorted.Count);
        foreach (AssetRightsRecord record in sorted)
        {
            totalRedacted += Math.Max(0, record.RedactedPathCount);
            if (record.Terms.HasAnyRestrictionReminder) restrictedCount++;
            if (record.Terms.AreAllUnknown) unknownCount++;
            if (record.ReviewedByUser) reviewedCount++;

            entries.Add(ToSanitizedArchiveEntry(record, ref totalRedacted));
        }

        RightsArchiveSharePlan? archiveSharePlan = sharePlan is null
            ? null
            : SanitizeSharePlan(
                new RightsArchiveSharePlan(
                    sharePlan.Mode,
                    sharePlan.ExcludedAssetKeys,
                    sharePlan.MissingAssetManifest),
                ref totalRedacted);

        return new RightsArchiveDocument(
            Schema: ArchiveSchema,
            SchemaVersion: ArchiveSchemaVersion,
            Disclaimer: GetDisclaimer(language),
            NetworkAccessed: false,
            Sanitization: new RightsArchiveSanitizationMetadata(
                LocalPathsExcluded: true,
                RedactedPathCount: totalRedacted),
            Summary: new RightsArchiveSummary(
                TotalAssets: entries.Count,
                RestrictedReminderCount: restrictedCount,
                UnknownTermsCount: unknownCount,
                ReviewedByUserCount: reviewedCount),
            Assets: entries,
            SharePackagePlan: archiveSharePlan);
    }

    /// <summary>Builds and serializes records directly to a strictly validated UTF-8 LF JSON archive.</summary>
    public static RightsExportResult ExportArchiveJson(
        IReadOnlyList<AssetRightsRecord> records,
        SharePackagePreflightPlan? sharePlan = null,
        CreditLanguage language = CreditLanguage.En)
        => SerializeArchiveJson(BuildArchiveDocument(records, sharePlan, language));

    /// <summary>Serializes a <see cref="RightsArchiveDocument"/> to UTF-8 LF JSON with final leak protection.</summary>
    public static RightsExportResult SerializeArchiveJson(RightsArchiveDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        ValidateArchiveStructure(document, enforceNoLeaks: false);

        string json = JsonSerializer.Serialize(document, JsonOptions);
        var diagnostics = new List<AssetRightsNotice>();
        bool finalSanitizationApplied = false;
        int redactedCount = document.Sanitization.RedactedPathCount;

        if (RightsTextSanitizer.ContainsLocalPathLeak(json) || RightsTextSanitizer.ContainsUrlCredentials(json))
        {
            RightsArchiveDocument sanitizedDoc = SanitizeArchiveDocument(document, out int finalRedacted);
            redactedCount = sanitizedDoc.Sanitization.RedactedPathCount;
            json = JsonSerializer.Serialize(sanitizedDoc, JsonOptions);
            finalSanitizationApplied = true;
            diagnostics.Add(new AssetRightsNotice(
                RightsNoticeCodes.ExportSanitizationApplied,
                RightsNoticeSeverity.Warning,
                $"Final JSON export leak check sanitized {Math.Max(1, finalRedacted)} unexpected path or credential pattern(s)."));
        }

        if (Utf8Strict.GetByteCount(json) > MaxArchiveBytes)
        {
            throw new InvalidDataException($"Rights archive JSON exceeds the maximum supported size of {MaxArchiveBytes} bytes.");
        }

        return new RightsExportResult(json, redactedCount, finalSanitizationApplied, diagnostics);
    }

    /// <summary>Strictly deserializes and validates a yukiori-asset-rights-archive v1 JSON payload.</summary>
    public static RightsArchiveDocument DeserializeArchiveJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);

        if (Utf8Strict.GetByteCount(json) > MaxArchiveBytes)
        {
            throw new InvalidDataException($"Rights archive JSON exceeds the maximum supported size of {MaxArchiveBytes} bytes.");
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ArgumentException("Archive JSON cannot be empty or whitespace.", nameof(json));
        }

        RightsArchiveDocument? document = JsonSerializer.Deserialize<RightsArchiveDocument>(json, JsonOptions);
        if (document is null)
        {
            throw new InvalidDataException("Rights archive JSON deserialized to null.");
        }

        ValidateArchiveStructure(document, enforceNoLeaks: true);
        return document;
    }

    private static void ValidateArchiveStructure(RightsArchiveDocument document, bool enforceNoLeaks)
    {
        if (!string.Equals(document.Schema, ArchiveSchema, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Unsupported rights archive schema '{document.Schema}'. Expected '{ArchiveSchema}'.");
        }

        if (document.SchemaVersion != ArchiveSchemaVersion)
        {
            throw new InvalidDataException($"Unsupported rights archive schema version {document.SchemaVersion}. Expected {ArchiveSchemaVersion}.");
        }

        if (string.IsNullOrWhiteSpace(document.Disclaimer))
        {
            throw new InvalidDataException("Rights archive disclaimer is required.");
        }

        if (document.NetworkAccessed)
        {
            throw new InvalidDataException("Rights archive must declare networkAccessed=false.");
        }

        if (document.Sanitization is null || !document.Sanitization.LocalPathsExcluded || document.Sanitization.RedactedPathCount < 0)
        {
            throw new InvalidDataException("Rights archive sanitization metadata is missing or invalid.");
        }

        if (document.Summary is null)
        {
            throw new InvalidDataException("Rights archive summary is required.");
        }

        if (document.Assets is null)
        {
            throw new InvalidDataException("Rights archive assets list is required.");
        }

        if (document.Assets.Count > MaxArchiveAssets)
        {
            throw new InvalidDataException($"Rights archive asset count {document.Assets.Count} exceeds maximum {MaxArchiveAssets}.");
        }

        if (enforceNoLeaks)
        {
            AssertNoLeak(document.Disclaimer, "disclaimer");
        }

        for (int i = 0; i < document.Assets.Count; i++)
        {
            RightsArchiveAssetEntry asset = document.Assets[i]
                ?? throw new InvalidDataException($"Rights archive asset entry at index {i} is null.");

            if (string.IsNullOrWhiteSpace(asset.AssetKey))
            {
                throw new InvalidDataException($"Rights archive asset entry at index {i} is missing assetKey.");
            }

            if (asset.DisplayName is null ||
                asset.Authors is null ||
                asset.SourceUrls is null ||
                asset.Terms is null ||
                asset.Notices is null ||
                asset.SanitizedExcerpts is null)
            {
                throw new InvalidDataException($"Rights archive asset entry '{asset.AssetKey}' has null required fields.");
            }

            if (enforceNoLeaks)
            {
                AssertNoLeak(asset.AssetKey, "assetKey");
                AssertNoLeak(asset.DisplayName, "displayName");
                AssertNoLeak(asset.LicenseSummary, "licenseSummary");
                AssertNoLeak(asset.UserNote, "userNote");
                foreach (string author in asset.Authors) AssertNoLeak(author, "authors");
                foreach (string url in asset.SourceUrls) AssertNoLeak(url, "sourceUrls");
                foreach (string excerpt in asset.SanitizedExcerpts) AssertNoLeak(excerpt, "sanitizedExcerpts");
                foreach (AssetRightsNotice notice in asset.Notices)
                {
                    if (notice is null) throw new InvalidDataException("Rights archive contains a null notice.");
                    AssertNoLeak(notice.Code, "notices.code");
                    AssertNoLeak(notice.Message, "notices.message");
                }
            }
        }

        if (document.SharePackagePlan is not null)
        {
            if (document.SharePackagePlan.ExcludedAssetKeys is null ||
                document.SharePackagePlan.MissingAssetManifest is null)
            {
                throw new InvalidDataException("Rights archive sharePackagePlan has null required collections.");
            }

            if (enforceNoLeaks)
            {
                foreach (string key in document.SharePackagePlan.ExcludedAssetKeys)
                {
                    AssertNoLeak(key, "sharePackagePlan.excludedAssetKeys");
                }

                foreach (MissingAssetManifestEntry entry in document.SharePackagePlan.MissingAssetManifest)
                {
                    if (entry is null) throw new InvalidDataException("Missing asset manifest contains a null entry.");
                    if (entry.Authors is null || entry.SourceUrls is null)
                    {
                        throw new InvalidDataException("Missing asset manifest entry has null required collections.");
                    }

                    AssertNoLeak(entry.AssetKey, "missingAssetManifest.assetKey");
                    AssertNoLeak(entry.DisplayName, "missingAssetManifest.displayName");
                    AssertNoLeak(entry.ExclusionReason, "missingAssetManifest.exclusionReason");
                    AssertNoLeak(entry.ReplacementHint, "missingAssetManifest.replacementHint");
                    foreach (string author in entry.Authors) AssertNoLeak(author, "missingAssetManifest.authors");
                    foreach (string url in entry.SourceUrls) AssertNoLeak(url, "missingAssetManifest.sourceUrls");
                }
            }
        }
    }

    private static void AssertNoLeak(string? value, string fieldName)
    {
        if (RightsTextSanitizer.ContainsLocalPathLeak(value) || RightsTextSanitizer.ContainsUrlCredentials(value))
        {
            throw new InvalidDataException($"Rights archive field '{fieldName}' contains a prohibited local path or credential pattern.");
        }
    }

    private static RightsArchiveDocument SanitizeArchiveDocument(RightsArchiveDocument document, out int addedRedactions)
    {
        int added = 0;
        string cleanDisclaimer = RightsTextSanitizer.SanitizeSingleLine(document.Disclaimer, 512, out int dRedacted);
        added += dRedacted;
        if (cleanDisclaimer.Length == 0) cleanDisclaimer = GetDisclaimer(CreditLanguage.En);

        var cleanAssets = new List<RightsArchiveAssetEntry>(document.Assets.Count);
        int idx = 0;
        foreach (RightsArchiveAssetEntry asset in document.Assets)
        {
            idx++;
            string safeKey = RightsTextSanitizer.SanitizeAssetKey(asset.AssetKey, $"asset-{idx:D3}");
            if (!string.Equals(safeKey, asset.AssetKey, StringComparison.Ordinal)) added++;

            string safeName = RightsTextSanitizer.SanitizeDisplayName(asset.DisplayName, "unnamed-asset");
            if (!string.Equals(safeName, asset.DisplayName, StringComparison.Ordinal) &&
                RightsTextSanitizer.ContainsLocalPathLeak(asset.DisplayName))
            {
                added++;
            }

            cleanAssets.Add(new RightsArchiveAssetEntry(
                AssetKey: safeKey,
                AssetKind: asset.AssetKind,
                Format: asset.Format,
                DisplayName: safeName,
                Authors: SanitizeSingleLineList(asset.Authors, 96, ref added),
                SourceUrls: SanitizeStrictUrlList(asset.SourceUrls, ref added),
                LicenseSummary: SanitizeNullableSingleLine(asset.LicenseSummary, RightsTextSanitizer.DefaultMaxLicenseSummaryChars, ref added),
                Origin: asset.Origin,
                Confidence: asset.Confidence,
                ReviewedByUser: asset.ReviewedByUser,
                Terms: asset.Terms,
                Notices: SanitizeNotices(asset.Notices, ref added),
                SanitizedExcerpts: SanitizeSingleLineList(asset.SanitizedExcerpts, RightsTextSanitizer.DefaultMaxExcerptChars, ref added),
                UserNote: SanitizeNullableFreeText(asset.UserNote, RightsTextSanitizer.DefaultMaxUserNoteChars, ref added)));
        }

        RightsArchiveSharePlan? cleanPlan = document.SharePackagePlan is null
            ? null
            : SanitizeSharePlan(document.SharePackagePlan, ref added);

        addedRedactions = added;
        return document with
        {
            Disclaimer = cleanDisclaimer,
            Sanitization = new RightsArchiveSanitizationMetadata(
                LocalPathsExcluded: true,
                RedactedPathCount: document.Sanitization.RedactedPathCount + added),
            Assets = cleanAssets,
            SharePackagePlan = cleanPlan,
        };
    }

    private static RightsArchiveAssetEntry ToSanitizedArchiveEntry(AssetRightsRecord record, ref int redactedCount)
    {
        return new RightsArchiveAssetEntry(
            AssetKey: RightsTextSanitizer.SanitizeAssetKey(record.AssetKey, "asset-000"),
            AssetKind: record.AssetKind,
            Format: record.Format,
            DisplayName: RightsTextSanitizer.SanitizeDisplayName(record.DisplayName, "unnamed-asset"),
            Authors: SanitizeSingleLineList(record.Authors, 96, ref redactedCount),
            SourceUrls: SanitizeStrictUrlList(record.SourceUrls, ref redactedCount),
            LicenseSummary: SanitizeNullableSingleLine(record.LicenseSummary, RightsTextSanitizer.DefaultMaxLicenseSummaryChars, ref redactedCount),
            Origin: record.Origin,
            Confidence: record.Confidence,
            ReviewedByUser: record.ReviewedByUser,
            Terms: record.Terms,
            Notices: SanitizeNotices(record.Notices, ref redactedCount),
            SanitizedExcerpts: SanitizeSingleLineList(record.SanitizedExcerpts, RightsTextSanitizer.DefaultMaxExcerptChars, ref redactedCount),
            UserNote: SanitizeNullableFreeText(record.UserNote, RightsTextSanitizer.DefaultMaxUserNoteChars, ref redactedCount));
    }

    private static RightsArchiveSharePlan SanitizeSharePlan(RightsArchiveSharePlan plan, ref int redactedCount)
    {
        var keys = new List<string>(plan.ExcludedAssetKeys.Count);
        int index = 0;
        foreach (string key in plan.ExcludedAssetKeys)
        {
            index++;
            string cleanKey = RightsTextSanitizer.SanitizeAssetKey(key, $"excluded-{index:D3}");
            if (!string.Equals(cleanKey, key, StringComparison.Ordinal) && RightsTextSanitizer.ContainsLocalPathLeak(key))
            {
                redactedCount++;
            }

            keys.Add(cleanKey);
        }

        var manifest = new List<MissingAssetManifestEntry>(plan.MissingAssetManifest.Count);
        index = 0;
        foreach (MissingAssetManifestEntry entry in plan.MissingAssetManifest)
        {
            index++;
            string cleanKey = RightsTextSanitizer.SanitizeAssetKey(entry.AssetKey, $"missing-{index:D3}");
            string cleanName = RightsTextSanitizer.SanitizeDisplayName(entry.DisplayName, "unnamed-asset");
            if (RightsTextSanitizer.ContainsLocalPathLeak(entry.DisplayName)) redactedCount++;

            string cleanReason = RightsTextSanitizer.SanitizeSingleLine(entry.ExclusionReason, 96, out int reasonRedacted);
            redactedCount += reasonRedacted;

            manifest.Add(new MissingAssetManifestEntry(
                AssetKey: cleanKey,
                AssetKind: entry.AssetKind,
                DisplayName: cleanName,
                Authors: SanitizeSingleLineList(entry.Authors, 96, ref redactedCount),
                SourceUrls: SanitizeStrictUrlList(entry.SourceUrls, ref redactedCount),
                ExclusionReason: cleanReason.Length > 0 ? cleanReason : "ExcludedByUser",
                ReplacementHint: SanitizeNullableSingleLine(entry.ReplacementHint, 200, ref redactedCount)));
        }

        return new RightsArchiveSharePlan(plan.Mode, keys, manifest);
    }

    private static List<string> SanitizeSingleLineList(IReadOnlyList<string> values, int maxChars, ref int redactedCount)
    {
        var result = new List<string>(values.Count);
        foreach (string value in values)
        {
            string clean = RightsTextSanitizer.SanitizeSingleLine(value, maxChars, out int redacted);
            redactedCount += redacted;
            if (clean.Length > 0) result.Add(clean);
        }

        return result;
    }

    private static List<string> SanitizeStrictUrlList(IReadOnlyList<string> values, ref int redactedCount)
    {
        var result = new List<string>(values.Count);
        foreach (string value in values)
        {
            string? clean = RightsTextSanitizer.SanitizeHttpUrl(value);
            if (clean is not null)
            {
                result.Add(clean);
            }
            else if (RightsTextSanitizer.ContainsLocalPathLeak(value) || RightsTextSanitizer.ContainsUrlCredentials(value))
            {
                redactedCount++;
            }
        }

        return result;
    }

    private static List<AssetRightsNotice> SanitizeNotices(IReadOnlyList<AssetRightsNotice> notices, ref int redactedCount)
    {
        var result = new List<AssetRightsNotice>(notices.Count);
        foreach (AssetRightsNotice notice in notices)
        {
            string cleanCode = RightsTextSanitizer.SanitizeSingleLine(notice.Code, 64, out int cRedacted);
            string cleanMessage = RightsTextSanitizer.SanitizeSingleLine(notice.Message, RightsTextSanitizer.DefaultMaxExcerptChars, out int mRedacted);
            redactedCount += cRedacted + mRedacted;
            result.Add(new AssetRightsNotice(cleanCode, notice.Severity, cleanMessage));
        }

        return result;
    }

    private static string? SanitizeNullableSingleLine(string? value, int maxChars, ref int redactedCount)
    {
        if (value is null) return null;
        string clean = RightsTextSanitizer.SanitizeSingleLine(value, maxChars, out int redacted);
        redactedCount += redacted;
        return clean.Length > 0 ? clean : null;
    }

    private static string? SanitizeNullableFreeText(string? value, int maxChars, ref int redactedCount)
    {
        if (value is null) return null;
        string clean = RightsTextSanitizer.SanitizeFreeText(value, maxChars, out int redacted);
        redactedCount += redacted;
        return clean.Length > 0 ? clean : null;
    }

    private static List<AssetRightsRecord> PrepareSortedRecords(IReadOnlyList<AssetRightsRecord> records)
    {
        var sorted = new List<AssetRightsRecord>(records.Count);
        foreach (AssetRightsRecord record in records)
        {
            if (record is not null) sorted.Add(record);
        }

        sorted.Sort(RightsCreditAggregator.CompareRecords);
        return sorted;
    }

    private static List<string> BuildReminderLines(List<AssetRightsRecord> sorted, LanguagePack pack)
    {
        var lines = new List<string>();
        foreach (AssetRightsRecord record in sorted)
        {
            string name = RightsTextSanitizer.SanitizeDisplayName(record.DisplayName, "unnamed-asset");
            var tags = new List<string>();
            foreach (UsageTermDimension dim in AssetUsageTerms.AllDimensions)
            {
                TermPolicyState state = record.Terms.GetState(dim);
                if (state == TermPolicyState.Prohibited) tags.Add(pack.ProhibitedLabels[dim]);
                else if (state == TermPolicyState.Conditional) tags.Add(pack.ConditionalLabels[dim]);
            }

            if (tags.Count > 0)
            {
                lines.Add($"[{string.Join(" / ", tags)}] {name} ({FormatOriginLabel(record, pack)})");
            }
            else if (record.Terms.AreAllUnknown)
            {
                lines.Add($"[{pack.UnknownTermsTag}] {name} ({pack.UnknownTermsHint})");
            }
        }

        return lines;
    }

    private static string FormatOriginLabel(AssetRightsRecord record, LanguagePack pack) => record.Origin switch
    {
        RightsExtractionOrigin.StructuredSpec => pack.OriginStructuredSpec,
        RightsExtractionOrigin.EmbeddedComment => pack.OriginEmbeddedComment,
        RightsExtractionOrigin.CompanionReadme => pack.OriginCompanionReadme,
        RightsExtractionOrigin.ManualOverride => record.ReviewedByUser ? pack.OriginManualOverride : pack.OriginManualUnreviewed,
        _ => pack.OriginUnknown,
    };

    private static string FormatAuthors(IReadOnlyList<string> authors, string fallback)
    {
        if (authors.Count == 0) return fallback;
        var clean = new List<string>(authors.Count);
        foreach (string a in authors)
        {
            string s = RightsTextSanitizer.SanitizeSingleLine(a, 96, out _);
            if (s.Length > 0 && !string.Equals(s, RightsTextSanitizer.RedactedPathToken, StringComparison.Ordinal))
            {
                clean.Add(s);
            }
        }

        return clean.Count == 0 ? fallback : string.Join(", ", clean);
    }

    private static string FormatUrls(IReadOnlyList<string> urls, string fallback)
    {
        if (urls.Count == 0) return fallback;
        var clean = new List<string>(urls.Count);
        foreach (string u in urls)
        {
            string? s = RightsTextSanitizer.SanitizeHttpUrl(u);
            if (s is not null) clean.Add(s);
        }

        return clean.Count == 0 ? fallback : string.Join(", ", clean);
    }

    private static LanguagePack GetPack(CreditLanguage language)
        => LanguagePacks.TryGetValue(language, out LanguagePack? pack)
            ? pack
            : throw new ArgumentOutOfRangeException(nameof(language), language, "Unsupported credit language.");
}
