// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.RegularExpressions;
using Yukiori.Formats.Vrm;

namespace Yukiori.Formats.Rights;

/// <summary>Conservative, ReDoS-safe offline analyzer that maps structured VRM 0.x/1.0 metadata and
/// Japanese/Chinese/English free-text hints into the 8-dimension x 4-state model without assuming permission
/// from silence or blocking normal authoring.</summary>
public static class RightsRuleAnalyzer
{
    public const int MaxAnalyzedTextLength = 256 * 1024;
    public const int MaxExcerptsPerAsset = 8;
    public const int MaxAuthorsPerAsset = 32;
    public const int MaxUrlsPerAsset = 32;

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(50);
    private const RegexOptions SafeRegexOptions =
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;

    private sealed record DimensionRule(
        UsageTermDimension Dimension,
        Regex ProhibitedRegex,
        Regex ConditionalOrAllowRegex,
        bool AllowFreeTextAllowedState);

    private static readonly DimensionRule[] DimensionRules =
    [
        new(
            UsageTermDimension.Redistribution,
            new Regex(
                @"再配布禁止|二次配布禁止|無断再配布禁止|再配布不可|再配布NG|禁止再配布|禁止二次配布|禁止二配|禁二配|禁止转发配布|禁止转卖|禁止贩卖|転売禁止|\bno\s+redistribution\b|\bdo\s+not\s+redistribute\b|\bredistribution\s+(?:is\s+)?(?:prohibited|forbidden|not\s+allowed)\b|\bprohibit(?:ed|s)?\s+redistribution\b",
                SafeRegexOptions,
                RegexTimeout),
            new Regex(
                @"改造後(?:の)?再配布可|改変後(?:の)?再配布可|条件付き(?:で)?再配布可|仅限改模后配布|允许改模后配布|改模后可配布|改造后可再配布|再配布可|\bredistribution\s+(?:only\s+)?(?:with|after)\s+(?:modification|edit)\b|\ballow(?:ed|s)?\s+redistribution\b|\bredistribution\s+allowed\b",
                SafeRegexOptions,
                RegexTimeout),
            AllowFreeTextAllowedState: false),
        new(
            UsageTermDimension.Modification,
            new Regex(
                @"改造禁止|改変禁止|改変不可|改造不可|改造NG|禁止改造|禁止改模|禁止修改|禁改|\bno\s+edit(?:ing|s)?\b|\bno\s+modif(?:ication|y|ying)\b|\bmodification\s+(?:is\s+)?(?:prohibited|forbidden|not\s+allowed)\b|\bdo\s+not\s+(?:edit|modify)\b",
                SafeRegexOptions,
                RegexTimeout),
            new Regex(
                @"一部改造可|一部改変可|仅限微调|部分改造可|改造可|改変可|允许改模|允许改造|\ballow(?:ed|s)?\s+(?:partial\s+)?modif(?:ication|y)\b|\bedit(?:ing)?\s+allowed\b|\bmodification\s+allowed\b",
                SafeRegexOptions,
                RegexTimeout),
            AllowFreeTextAllowedState: false),
        new(
            UsageTermDimension.CommercialUse,
            new Regex(
                @"商用利用禁止|商用禁止|営利目的(?:での利用)?禁止|営利利用禁止|商業利用禁止|商用不可|商用NG|禁止商用|禁止商业用途|禁止商业使用|非商用限定|仅限非商用|\bnon[\s-]*commercial\b|\bno\s+commercial\s+use\b|\bcommercial\s+use\s+(?:is\s+)?(?:prohibited|forbidden|not\s+allowed)\b",
                SafeRegexOptions,
                RegexTimeout),
            new Regex(
                @"収益化可|営利利用要相談|商用(?:利用)?要相談|商用需联系|商用请咨询|商用可|允许商用|\bcommercial\s+(?:use\s+)?(?:with\s+permission|requires\s+permission|allowed|by\s+contact)\b",
                SafeRegexOptions,
                RegexTimeout),
            AllowFreeTextAllowedState: false),
        new(
            UsageTermDimension.AdultOrSexualUse,
            new Regex(
                @"R[\s-]*18(?:表現|利用)?禁止|成人向け(?:表現|利用)?禁止|性的表現禁止|エロ禁止|R18不可|R18NG|禁止R[\s-]*18|成人向禁止|禁止成人向|禁止色情|\bno\s+r[\s-]*18\b|\bno\s+nsfw\b|\bno\s+sexual\s+(?:content|use)\b|\bsexual\s+(?:use|content)\s+(?:is\s+)?(?:prohibited|forbidden|not\s+allowed)\b",
                SafeRegexOptions,
                RegexTimeout),
            new Regex(
                @"R[\s-]*18可|成人向可|\bnsfw\s+allowed\b|\br[\s-]*18\s+allowed\b",
                SafeRegexOptions,
                RegexTimeout),
            AllowFreeTextAllowedState: false),
        new(
            UsageTermDimension.ViolentOrGoreUse,
            new Regex(
                @"R[\s-]*18G(?:表現|利用)?禁止|暴力表現禁止|グロ表現禁止|グロ禁止|暴力[・･/／、]グロ禁止|血腥暴力禁止|禁止血腥|禁止暴力|禁止R[\s-]*18G|\bno\s+gore\b|\bno\s+violence\b|\bno\s+r[\s-]*18g\b|\bviolent\s+(?:use|content)\s+(?:is\s+)?(?:prohibited|forbidden|not\s+allowed)\b",
                SafeRegexOptions,
                RegexTimeout),
            new Regex(
                @"R[\s-]*18G可|暴力表現可|\bviolence\s+allowed\b|\bgore\s+allowed\b",
                SafeRegexOptions,
                RegexTimeout),
            AllowFreeTextAllowedState: false),
        new(
            UsageTermDimension.PoliticalOrReligiousUse,
            new Regex(
                @"政治[・･/／、,\s]*宗教(?:利用|目的)?禁止|政治利用禁止|宗教利用禁止|禁止政治[・･/／、,\s]*宗教(?:用途|利用|使用)?|禁止政治用途|禁止宗教用途|\bno\s+political(?:\s+(?:or|and)\s+religious)?(?:\s+use)?\b|\bno\s+religious\s+use\b|\bpolitical\s+(?:or|and)\s+religious\s+use\s+(?:is\s+)?(?:prohibited|forbidden|not\s+allowed)\b",
                SafeRegexOptions,
                RegexTimeout),
            new Regex(
                @"政治[・･/／、,\s]*宗教(?:利用)?可|\bpolitical\s+use\s+allowed\b",
                SafeRegexOptions,
                RegexTimeout),
            AllowFreeTextAllowedState: false),
        new(
            UsageTermDimension.AiTrainingUse,
            new Regex(
                @"AI学習禁止|AI生成禁止|機械学習禁止|生成AI(?:利用|学習)?禁止|AI(?:への)?利用禁止|AI読込禁止|禁止AI训练|禁止AI学习|禁投喂AI|禁止投喂AI|禁止机器学习|禁止用于AI|\bno\s+ai\s+training\b|\bno\s+machine\s+learning\b|\bai\s+training\s+(?:is\s+)?(?:prohibited|forbidden|not\s+allowed)\b|\bdo\s+not\s+use\s+for\s+ai(?:\s+training)?\b",
                SafeRegexOptions,
                RegexTimeout),
            new Regex(
                @"AI学習可|允许AI训练|\bai\s+training\s+allowed\b",
                SafeRegexOptions,
                RegexTimeout),
            AllowFreeTextAllowedState: false),
        new(
            UsageTermDimension.CreditRequired,
            new Regex(
                @"クレジット表記必須|クレジット必須|クレジット記載必須|作者名(?:の)?記載必須|必須署名|必须署名|借物表必写|请标注作者|需署名|\bcredit\s*(?:notation\s*)?required\b|\bmust\s+credit\b|\battribution\s+required\b",
                SafeRegexOptions,
                RegexTimeout),
            new Regex(
                @"クレジット(?:表記)?任意|クレジット不要|署名任意|无需署名|\bcredit\s*(?:is\s*)?(?:optional|unnecessary|not\s+required)\b",
                SafeRegexOptions,
                RegexTimeout),
            AllowFreeTextAllowedState: true),
    ];

    private static readonly Regex HttpUrlCandidateRegex = new(
        @"\bhttps?://[^\s""'<>\]）)】」』]+",
        SafeRegexOptions,
        RegexTimeout);

    private static readonly Regex AuthorLabelLineRegex = new(
        @"^\s*(?:author|creator|model\s+by|motion\s+by|pose\s+by|stage\s+by|credit|作者|制作|製作|モデリング|モーション|モデル制作)\s*[:：]\s*(.+)$",
        SafeRegexOptions,
        RegexTimeout);

    private static readonly Regex AuthorByPhraseRegex = new(
        @"^\s*(?:model|motion|pose|stage|camera|avatar)\s+by\s+(.+)$",
        SafeRegexOptions,
        RegexTimeout);

    private static readonly Regex CopyrightLineRegex = new(
        @"^\s*(?:©|\(c\))\s*(?:[0-9]{4}(?:\s*[-–]\s*[0-9]{4})?\s*)?(.+)$",
        SafeRegexOptions,
        RegexTimeout);

    /// <summary>
    /// Analyzes an <see cref="AssetRightsRawMetadata"/> snapshot (with optional companion Readmes) directly into a
    /// sanitized, non-blocking <see cref="AssetRightsRecord"/>.
    /// </summary>
    public static AssetRightsRecord Analyze(
        string assetKey,
        AssetRightsRawMetadata rawMetadata,
        RightsAssetKind? assetKind = null,
        string? displayNameOverride = null,
        IEnumerable<AssetRightsRawMetadata>? companionReadmes = null,
        IReadOnlyList<string>? additionalAuthors = null,
        IReadOnlyList<string>? additionalSourceUrls = null)
        => Analyze(RightsAnalysisInput.FromRawMetadata(
            assetKey,
            rawMetadata,
            assetKind,
            displayNameOverride,
            companionReadmes,
            additionalAuthors,
            additionalSourceUrls));

    /// <summary>Analyzes a single input into a sanitized, non-blocking <see cref="AssetRightsRecord"/>.</summary>
    public static AssetRightsRecord Analyze(RightsAnalysisInput input, string fallbackAssetKey = "asset-001")
    {
        ArgumentNullException.ThrowIfNull(input);

        string assetKey = RightsTextSanitizer.SanitizeAssetKey(input.AssetKey, fallbackAssetKey);
        string defaultFallbackName = "unnamed-" + input.AssetKind.ToString().ToLowerInvariant();
        string rawDisplayName = !string.IsNullOrWhiteSpace(input.DisplayName)
            ? input.DisplayName
            : input.StructuredVrm?.Name ?? input.StructuredVrm?.Title ?? string.Empty;
        string displayName = RightsTextSanitizer.SanitizeDisplayName(rawDisplayName, defaultFallbackName);

        var authors = new List<string>();
        var authorSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var urls = new List<string>();
        var urlSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var notices = new List<AssetRightsNotice>();
        var noticeSeen = new HashSet<(string Code, string Message)>();
        var excerpts = new List<string>();
        var excerptSeen = new HashSet<string>(StringComparer.Ordinal);
        int redactedPathCount = 0;

        AddSanitizedAuthors(input.Authors, authors, authorSeen, ref redactedPathCount);
        AddSanitizedUrls(input.SourceUrls, urls, urlSeen);

        AssetUsageTerms terms = AssetUsageTerms.AllUnknown;
        RightsExtractionOrigin highestOrigin = RightsExtractionOrigin.Unknown;
        string? licenseSummary = null;
        bool hasStructuredSpec = false;
        bool hasAmbiguousClause = false;

        if (input.StructuredVrm is not null)
        {
            VrmRawMetadata vrm = input.StructuredVrm;
            AddSanitizedAuthors(vrm.Authors, authors, authorSeen, ref redactedPathCount);
            AddSanitizedUrls(
                [vrm.LicenseUrl ?? string.Empty, vrm.OtherLicenseUrl ?? string.Empty, vrm.OtherPermissionUrl ?? string.Empty],
                urls,
                urlSeen);
            AddSanitizedUrls(vrm.References, urls, urlSeen);

            if (vrm.SpecVersion is VrmSpecVersion.Vrm1 or VrmSpecVersion.Vrm0)
            {
                terms = MapStructuredVrm(vrm, out licenseSummary);
                highestOrigin = RightsExtractionOrigin.StructuredSpec;
                hasStructuredSpec = true;
            }
            else
            {
                string? fallbackCopyright = !string.IsNullOrWhiteSpace(vrm.CopyrightInformation)
                    ? vrm.CopyrightInformation
                    : vrm.GltfAssetCopyright;
                if (!string.IsNullOrWhiteSpace(fallbackCopyright))
                {
                    string cleanCopyright = RightsTextSanitizer.SanitizeSingleLine(
                        fallbackCopyright,
                        RightsTextSanitizer.DefaultMaxLicenseSummaryChars,
                        out int redacted);
                    redactedPathCount += redacted;
                    if (cleanCopyright.Length > 0 && cleanCopyright != RightsTextSanitizer.RedactedPathToken)
                    {
                        licenseSummary = cleanCopyright;
                        highestOrigin = RightsExtractionOrigin.EmbeddedComment;
                    }
                }
            }
        }

        // Collect all free-text fragments (explicit TextSources + VRM/glTF free-text fields for dimensions like AI training).
        var textSources = new List<RightsTextSource>();
        if (input.StructuredVrm is not null)
        {
            AppendVrmFreeTextSource(textSources, input.StructuredVrm.ThirdPartyLicenses, "thirdPartyLicenses");
            AppendVrmFreeTextSource(textSources, input.StructuredVrm.CopyrightInformation, "copyrightInformation");
            AppendVrmFreeTextSource(textSources, input.StructuredVrm.ContactInformation, "contactInformation");
            if (!string.Equals(input.StructuredVrm.GltfAssetCopyright, input.StructuredVrm.CopyrightInformation, StringComparison.Ordinal))
            {
                AppendVrmFreeTextSource(textSources, input.StructuredVrm.GltfAssetCopyright, "gltf.asset.copyright");
            }
        }

        if (input.TextSources is not null)
        {
            foreach (RightsTextSource source in input.TextSources)
            {
                if (source is not null && !string.IsNullOrEmpty(source.Text))
                {
                    textSources.Add(source);
                }
            }
        }

        // Evaluate free-text sources ordered from higher precedence to lower precedence for deterministic origin selection.
        textSources.Sort((a, b) => b.Origin.CompareTo(a.Origin));

        var freeTextOrigins = new Dictionary<UsageTermDimension, RightsExtractionOrigin>();
        var freeTextStates = new Dictionary<UsageTermDimension, TermPolicyState>();

        foreach (RightsTextSource source in textSources)
        {
            RightsExtractionOrigin effectiveOrigin = source.Origin is RightsExtractionOrigin.Unknown or RightsExtractionOrigin.ManualOverride
                ? RightsExtractionOrigin.EmbeddedComment
                : source.Origin;

            string text = source.Text;
            if (text.Length > MaxAnalyzedTextLength)
            {
                text = text[..MaxAnalyzedTextLength];
                AddNotice(
                    notices,
                    noticeSeen,
                    new AssetRightsNotice(
                        RightsNoticeCodes.TextTruncatedForAnalysis,
                        RightsNoticeSeverity.Info,
                        $"Input text exceeded {MaxAnalyzedTextLength} characters and was truncated for bounded offline analysis."));
            }

            ExtractUrlsFromText(text, urls, urlSeen);
            ExtractAuthorsFromText(text, authors, authorSeen, ref redactedPathCount);

            if (effectiveOrigin > highestOrigin && (authors.Count > 0 || urls.Count > 0))
            {
                highestOrigin = effectiveOrigin;
            }

            AnalyzeFreeTextRules(
                text,
                effectiveOrigin,
                terms,
                freeTextStates,
                freeTextOrigins,
                excerpts,
                excerptSeen,
                notices,
                noticeSeen,
                ref redactedPathCount,
                ref hasAmbiguousClause);
        }

        // Merge free-text results into dimensions that structured VRM did not explicitly specify.
        foreach (UsageTermDimension dimension in AssetUsageTerms.AllDimensions)
        {
            if (terms.GetState(dimension) != TermPolicyState.Unknown) continue;
            if (freeTextStates.TryGetValue(dimension, out TermPolicyState state) && state != TermPolicyState.Unknown)
            {
                terms = terms.WithState(dimension, state);
                if (freeTextOrigins.TryGetValue(dimension, out RightsExtractionOrigin dimOrigin) && dimOrigin > highestOrigin)
                {
                    highestOrigin = dimOrigin;
                }
            }
        }

        if (input.UpstreamWarnings is not null)
        {
            foreach (string warning in input.UpstreamWarnings)
            {
                if (string.IsNullOrWhiteSpace(warning)) continue;
                string sanitizedWarning = RightsTextSanitizer.SanitizeSingleLine(
                    warning,
                    RightsTextSanitizer.DefaultMaxExcerptChars,
                    out int redacted);
                redactedPathCount += redacted;
                if (sanitizedWarning.Length > 0)
                {
                    AddNotice(
                        notices,
                        noticeSeen,
                        new AssetRightsNotice(RightsNoticeCodes.UpstreamParseWarning, RightsNoticeSeverity.Info, sanitizedWarning));
                }
            }
        }

        foreach (AssetRightsNotice termNotice in BuildTermNotices(terms))
        {
            AddNotice(notices, noticeSeen, termNotice);
        }

        if (redactedPathCount > 0)
        {
            AddNotice(
                notices,
                noticeSeen,
                new AssetRightsNotice(
                    RightsNoticeCodes.LocalPathRedacted,
                    RightsNoticeSeverity.Info,
                    $"Redacted {redactedPathCount} local path or credential pattern(s) during sanitization."));
        }

        RightsConfidence confidence = ComputeConfidence(hasStructuredSpec, terms, authors.Count, urls.Count, hasAmbiguousClause);

        return new AssetRightsRecord(
            AssetKey: assetKey,
            AssetKind: input.AssetKind,
            Format: ResolveFormat(input.Format, input.StructuredVrm),
            DisplayName: displayName,
            Authors: authors,
            SourceUrls: urls,
            LicenseSummary: licenseSummary,
            Origin: highestOrigin,
            Confidence: confidence,
            ReviewedByUser: false,
            Terms: terms,
            Notices: notices,
            SanitizedExcerpts: excerpts,
            UserNote: null,
            RedactedPathCount: redactedPathCount,
            AutomaticSnapshot: null);
    }

    internal static List<AssetRightsNotice> BuildTermNotices(AssetUsageTerms terms)
    {
        var result = new List<AssetRightsNotice>();
        if (terms.Redistribution == TermPolicyState.Prohibited)
        {
            result.Add(new AssetRightsNotice(
                RightsNoticeCodes.RedistributionProhibited,
                RightsNoticeSeverity.Reminder,
                "Asset metadata indicates redistribution is prohibited."));
        }

        if (terms.Modification == TermPolicyState.Prohibited)
        {
            result.Add(new AssetRightsNotice(
                RightsNoticeCodes.ModificationProhibited,
                RightsNoticeSeverity.Reminder,
                "Asset metadata indicates modification is prohibited."));
        }

        if (terms.CommercialUse == TermPolicyState.Prohibited)
        {
            result.Add(new AssetRightsNotice(
                RightsNoticeCodes.CommercialUseProhibited,
                RightsNoticeSeverity.Reminder,
                "Asset metadata indicates commercial use is prohibited."));
        }

        if (terms.AdultOrSexualUse == TermPolicyState.Prohibited)
        {
            result.Add(new AssetRightsNotice(
                RightsNoticeCodes.AdultOrSexualUseProhibited,
                RightsNoticeSeverity.Reminder,
                "Asset metadata indicates adult or sexual usage is prohibited."));
        }

        if (terms.ViolentOrGoreUse == TermPolicyState.Prohibited)
        {
            result.Add(new AssetRightsNotice(
                RightsNoticeCodes.ViolentOrGoreUseProhibited,
                RightsNoticeSeverity.Reminder,
                "Asset metadata indicates violent or gore usage is prohibited."));
        }

        if (terms.PoliticalOrReligiousUse == TermPolicyState.Prohibited)
        {
            result.Add(new AssetRightsNotice(
                RightsNoticeCodes.PoliticalOrReligiousUseProhibited,
                RightsNoticeSeverity.Reminder,
                "Asset metadata indicates political or religious usage is prohibited."));
        }

        if (terms.AiTrainingUse == TermPolicyState.Prohibited)
        {
            result.Add(new AssetRightsNotice(
                RightsNoticeCodes.AiTrainingUseProhibited,
                RightsNoticeSeverity.Reminder,
                "Asset metadata indicates AI or machine-learning training is prohibited."));
        }

        if (terms.CreditRequired == TermPolicyState.Conditional)
        {
            result.Add(new AssetRightsNotice(
                RightsNoticeCodes.CreditRequired,
                RightsNoticeSeverity.Reminder,
                "Asset metadata indicates creator credit attribution is required."));
        }

        if (terms.AreAllUnknown)
        {
            result.Add(new AssetRightsNotice(
                RightsNoticeCodes.TermsUnknown,
                RightsNoticeSeverity.Reminder,
                "No explicit usage terms were detected; verify the original creator terms before sharing or publishing."));
        }

        return result;
    }

    private static AssetUsageTerms MapStructuredVrm(VrmRawMetadata vrm, out string licenseSummary)
    {
        if (vrm.SpecVersion == VrmSpecVersion.Vrm1)
        {
            TermPolicyState redistribution = vrm.AllowRedistribution switch
            {
                false => TermPolicyState.Prohibited,
                true => TermPolicyState.Allowed,
                null => TermPolicyState.Unknown,
            };

            TermPolicyState modification = NormalizeToken(vrm.Modification) switch
            {
                "prohibited" => TermPolicyState.Prohibited,
                "allowmodification" => TermPolicyState.Allowed,
                "allowmodificationredistribution" => TermPolicyState.Allowed,
                _ => TermPolicyState.Unknown,
            };

            TermPolicyState commercial = NormalizeToken(vrm.CommercialUsage) switch
            {
                "personalnonprofit" => TermPolicyState.Prohibited,
                "personalprofit" => TermPolicyState.Conditional,
                "corporation" => TermPolicyState.Allowed,
                _ => TermPolicyState.Unknown,
            };

            TermPolicyState sexual = vrm.AllowExcessivelySexualUsage switch
            {
                false => TermPolicyState.Prohibited,
                true => TermPolicyState.Allowed,
                null => TermPolicyState.Unknown,
            };

            TermPolicyState violent = vrm.AllowExcessivelyViolentUsage switch
            {
                false => TermPolicyState.Prohibited,
                true => TermPolicyState.Allowed,
                null => TermPolicyState.Unknown,
            };

            TermPolicyState political = vrm.AllowPoliticalOrReligiousUsage switch
            {
                false => TermPolicyState.Prohibited,
                true => TermPolicyState.Allowed,
                null => TermPolicyState.Unknown,
            };

            TermPolicyState credit = NormalizeToken(vrm.CreditNotation) switch
            {
                "required" => TermPolicyState.Conditional,
                "unnecessary" => TermPolicyState.Allowed,
                _ => TermPolicyState.Unknown,
            };

            var details = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(vrm.CommercialUsage))
            {
                string cleanCommercial = RightsTextSanitizer.SanitizeSingleLine(vrm.CommercialUsage, 64, out _);
                if (cleanCommercial.Length > 0) details.Add(cleanCommercial);
            }

            if (redistribution == TermPolicyState.Prohibited) details.Add("Redistribution Prohibited");
            else if (redistribution == TermPolicyState.Allowed) details.Add("Redistribution Allowed");

            licenseSummary = details.Count > 0
                ? $"VRM 1.0 ({string.Join(", ", details)})"
                : "VRM 1.0";

            return new AssetUsageTerms(
                Redistribution: redistribution,
                Modification: modification,
                CommercialUse: commercial,
                AdultOrSexualUse: sexual,
                ViolentOrGoreUse: violent,
                PoliticalOrReligiousUse: political,
                AiTrainingUse: TermPolicyState.Unknown,
                CreditRequired: credit);
        }

        // VRM 0.x deterministic mapping
        string licenseToken = NormalizeToken(vrm.LicenseName);
        TermPolicyState vrm0Redistribution = licenseToken switch
        {
            "redistribution_prohibited" => TermPolicyState.Prohibited,
            "cc0" => TermPolicyState.Allowed,
            "other" => TermPolicyState.Conditional,
            _ when licenseToken.StartsWith("cc_by", StringComparison.Ordinal) => TermPolicyState.Allowed,
            _ => TermPolicyState.Unknown,
        };

        TermPolicyState vrm0Commercial = MapAllowDisallow(vrm.CommercialUsage, null);
        TermPolicyState vrm0Sexual = MapAllowDisallow(vrm.SexualUsageName, vrm.AllowExcessivelySexualUsage);
        TermPolicyState vrm0Violent = MapAllowDisallow(vrm.ViolentUsageName, vrm.AllowExcessivelyViolentUsage);
        TermPolicyState vrm0Credit = licenseToken switch
        {
            "cc0" => TermPolicyState.Allowed,
            _ when licenseToken.StartsWith("cc_by", StringComparison.Ordinal) => TermPolicyState.Conditional,
            _ => TermPolicyState.Unknown,
        };

        string cleanLicense = RightsTextSanitizer.SanitizeSingleLine(vrm.LicenseName, 64, out _);
        licenseSummary = cleanLicense.Length > 0 ? $"VRM 0.x ({cleanLicense})" : "VRM 0.x";

        return new AssetUsageTerms(
            Redistribution: vrm0Redistribution,
            Modification: TermPolicyState.Unknown,
            CommercialUse: vrm0Commercial,
            AdultOrSexualUse: vrm0Sexual,
            ViolentOrGoreUse: vrm0Violent,
            PoliticalOrReligiousUse: TermPolicyState.Unknown,
            AiTrainingUse: TermPolicyState.Unknown,
            CreditRequired: vrm0Credit);
    }

    private static TermPolicyState MapAllowDisallow(string? textValue, bool? boolValue)
    {
        if (boolValue.HasValue)
        {
            return boolValue.Value ? TermPolicyState.Allowed : TermPolicyState.Prohibited;
        }

        return NormalizeToken(textValue) switch
        {
            "disallow" => TermPolicyState.Prohibited,
            "allow" => TermPolicyState.Allowed,
            _ => TermPolicyState.Unknown,
        };
    }

    private static void AnalyzeFreeTextRules(
        string text,
        RightsExtractionOrigin origin,
        AssetUsageTerms structuredTerms,
        Dictionary<UsageTermDimension, TermPolicyState> freeTextStates,
        Dictionary<UsageTermDimension, RightsExtractionOrigin> freeTextOrigins,
        List<string> excerpts,
        HashSet<string> excerptSeen,
        List<AssetRightsNotice> notices,
        HashSet<(string Code, string Message)> noticeSeen,
        ref int redactedPathCount,
        ref bool hasAmbiguousClause)
    {
        foreach (DimensionRule rule in DimensionRules)
        {
            if (structuredTerms.GetState(rule.Dimension) != TermPolicyState.Unknown) continue;

            Match prohibitedMatch = SafeMatch(rule.ProhibitedRegex, text);
            Match conditionalOrAllowMatch = SafeMatch(rule.ConditionalOrAllowRegex, text);

            TermPolicyState detected;
            bool conflicted = false;

            if (rule.AllowFreeTextAllowedState)
            {
                // CreditRequired: ProhibitedRegex matches "required" (-> Conditional), ConditionalOrAllowRegex matches "optional" (-> Allowed).
                if (prohibitedMatch.Success && conditionalOrAllowMatch.Success)
                {
                    detected = TermPolicyState.Conditional;
                    conflicted = true;
                }
                else if (prohibitedMatch.Success)
                {
                    detected = TermPolicyState.Conditional;
                }
                else if (conditionalOrAllowMatch.Success)
                {
                    detected = TermPolicyState.Allowed;
                }
                else
                {
                    continue;
                }
            }
            else
            {
                if (prohibitedMatch.Success && conditionalOrAllowMatch.Success)
                {
                    detected = TermPolicyState.Conditional;
                    conflicted = true;
                }
                else if (prohibitedMatch.Success)
                {
                    detected = TermPolicyState.Prohibited;
                }
                else if (conditionalOrAllowMatch.Success)
                {
                    // Conservative policy: free-text conditional/allow mentions never promote to Allowed.
                    detected = IsExplicitConditionalCue(conditionalOrAllowMatch.Value)
                        ? TermPolicyState.Conditional
                        : TermPolicyState.Unknown;
                    if (detected == TermPolicyState.Unknown) continue;
                }
                else
                {
                    continue;
                }
            }

            if (prohibitedMatch.Success)
            {
                AddMatchExcerpt(text, prohibitedMatch.Index, excerpts, excerptSeen, ref redactedPathCount);
            }

            if (conditionalOrAllowMatch.Success && (!prohibitedMatch.Success || conflicted))
            {
                AddMatchExcerpt(text, conditionalOrAllowMatch.Index, excerpts, excerptSeen, ref redactedPathCount);
            }

            if (freeTextStates.TryGetValue(rule.Dimension, out TermPolicyState existing) && existing != detected)
            {
                freeTextStates[rule.Dimension] = TermPolicyState.Conditional;
                conflicted = true;
            }
            else
            {
                freeTextStates[rule.Dimension] = detected;
                if (!freeTextOrigins.TryGetValue(rule.Dimension, out RightsExtractionOrigin prevOrigin) || origin > prevOrigin)
                {
                    freeTextOrigins[rule.Dimension] = origin;
                }
            }

            if (conflicted)
            {
                hasAmbiguousClause = true;
                AddNotice(
                    notices,
                    noticeSeen,
                    new AssetRightsNotice(
                        RightsNoticeCodes.AmbiguousClause,
                        RightsNoticeSeverity.Reminder,
                        $"Conflicting or conditional clauses were detected for {rule.Dimension}; downgraded to Conditional for manual review."));
            }
        }
    }

    private static bool IsExplicitConditionalCue(string matchedCue)
    {
        return matchedCue.Contains("改造後", StringComparison.OrdinalIgnoreCase) ||
               matchedCue.Contains("改変後", StringComparison.OrdinalIgnoreCase) ||
               matchedCue.Contains("条件付き", StringComparison.OrdinalIgnoreCase) ||
               matchedCue.Contains("仅限", StringComparison.OrdinalIgnoreCase) ||
               matchedCue.Contains("改模后", StringComparison.OrdinalIgnoreCase) ||
               matchedCue.Contains("改造后", StringComparison.OrdinalIgnoreCase) ||
               matchedCue.Contains("一部", StringComparison.OrdinalIgnoreCase) ||
               matchedCue.Contains("部分", StringComparison.OrdinalIgnoreCase) ||
               matchedCue.Contains("要相談", StringComparison.OrdinalIgnoreCase) ||
               matchedCue.Contains("需联系", StringComparison.OrdinalIgnoreCase) ||
               matchedCue.Contains("请咨询", StringComparison.OrdinalIgnoreCase) ||
               matchedCue.Contains("収益化", StringComparison.OrdinalIgnoreCase) ||
               matchedCue.Contains("with permission", StringComparison.OrdinalIgnoreCase) ||
               matchedCue.Contains("requires permission", StringComparison.OrdinalIgnoreCase) ||
               matchedCue.Contains("by contact", StringComparison.OrdinalIgnoreCase) ||
               matchedCue.Contains("after modification", StringComparison.OrdinalIgnoreCase) ||
               matchedCue.Contains("after edit", StringComparison.OrdinalIgnoreCase) ||
               matchedCue.Contains("partial", StringComparison.OrdinalIgnoreCase);
    }

    private static Match SafeMatch(Regex regex, string input)
    {
        try
        {
            return regex.Match(input);
        }
        catch (RegexMatchTimeoutException)
        {
            return Match.Empty;
        }
    }

    private static void AddMatchExcerpt(
        string text,
        int matchIndex,
        List<string> excerpts,
        HashSet<string> excerptSeen,
        ref int redactedPathCount)
    {
        if (excerpts.Count >= MaxExcerptsPerAsset) return;

        int lineStart = text.LastIndexOf('\n', Math.Max(0, matchIndex - 1));
        lineStart = lineStart < 0 ? 0 : lineStart + 1;
        int lineEnd = text.IndexOf('\n', matchIndex);
        if (lineEnd < 0) lineEnd = text.Length;

        string rawLine = text[lineStart..lineEnd];
        string sanitized = RightsTextSanitizer.SanitizeSingleLine(
            rawLine,
            RightsTextSanitizer.DefaultMaxExcerptChars,
            out int redacted);
        redactedPathCount += redacted;

        if (sanitized.Length > 0 && excerptSeen.Add(sanitized))
        {
            excerpts.Add(sanitized);
        }
    }

    private static void ExtractUrlsFromText(string text, List<string> urls, HashSet<string> urlSeen)
    {
        if (urls.Count >= MaxUrlsPerAsset) return;

        try
        {
            foreach (Match match in HttpUrlCandidateRegex.Matches(text))
            {
                if (urls.Count >= MaxUrlsPerAsset) break;
                string? sanitized = RightsTextSanitizer.SanitizeHttpUrl(match.Value);
                if (sanitized is not null && urlSeen.Add(sanitized))
                {
                    urls.Add(sanitized);
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Non-blocking: timeout simply stops scanning remaining URL candidates.
        }
    }

    private static void ExtractAuthorsFromText(
        string text,
        List<string> authors,
        HashSet<string> authorSeen,
        ref int redactedPathCount)
    {
        if (authors.Count >= MaxAuthorsPerAsset) return;

        int pos = 0;
        while (pos < text.Length && authors.Count < MaxAuthorsPerAsset)
        {
            int nextBreak = text.IndexOf('\n', pos);
            int end = nextBreak < 0 ? text.Length : nextBreak;
            string line = text[pos..end].TrimEnd('\r');
            pos = nextBreak < 0 ? text.Length : nextBreak + 1;

            if (line.Length == 0 || line.Length > 512) continue;

            Match match = SafeMatch(AuthorLabelLineRegex, line);
            if (!match.Success) match = SafeMatch(AuthorByPhraseRegex, line);
            if (!match.Success) match = SafeMatch(CopyrightLineRegex, line);
            if (!match.Success) continue;

            string candidate = match.Groups[1].Value;
            candidate = HttpUrlCandidateRegex.Replace(candidate, string.Empty).Trim(' ', '\t', '-', '|', '/', '(', ')', '（', '）');
            string sanitized = RightsTextSanitizer.SanitizeSingleLine(candidate, 96, out int redacted);
            redactedPathCount += redacted;

            if (sanitized.Length > 0 &&
                !string.Equals(sanitized, RightsTextSanitizer.RedactedPathToken, StringComparison.Ordinal) &&
                authorSeen.Add(sanitized))
            {
                authors.Add(sanitized);
            }
        }
    }

    private static void AddSanitizedAuthors(
        IReadOnlyList<string>? rawAuthors,
        List<string> target,
        HashSet<string> seen,
        ref int redactedPathCount)
    {
        if (rawAuthors is null) return;
        foreach (string raw in rawAuthors)
        {
            if (target.Count >= MaxAuthorsPerAsset) break;
            string sanitized = RightsTextSanitizer.SanitizeSingleLine(raw, 96, out int redacted);
            redactedPathCount += redacted;
            if (sanitized.Length > 0 &&
                !string.Equals(sanitized, RightsTextSanitizer.RedactedPathToken, StringComparison.Ordinal) &&
                seen.Add(sanitized))
            {
                target.Add(sanitized);
            }
        }
    }

    private static void AddSanitizedUrls(
        IReadOnlyList<string>? rawUrls,
        List<string> target,
        HashSet<string> seen)
    {
        if (rawUrls is null) return;
        foreach (string raw in rawUrls)
        {
            if (target.Count >= MaxUrlsPerAsset) break;
            string? sanitized = RightsTextSanitizer.SanitizeHttpUrl(raw);
            if (sanitized is not null && seen.Add(sanitized))
            {
                target.Add(sanitized);
            }
        }
    }

    private static void AppendVrmFreeTextSource(List<RightsTextSource> sources, string? value, string label)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            sources.Add(new RightsTextSource(RightsExtractionOrigin.EmbeddedComment, label, value));
        }
    }

    private static void AddNotice(
        List<AssetRightsNotice> notices,
        HashSet<(string Code, string Message)> seen,
        AssetRightsNotice notice)
    {
        if (seen.Add((notice.Code, notice.Message)))
        {
            notices.Add(notice);
        }
    }

    private static AssetSourceFormat ResolveFormat(AssetSourceFormat declared, VrmRawMetadata? vrm)
    {
        if (declared != AssetSourceFormat.Unknown) return declared;
        if (vrm is null) return AssetSourceFormat.Unknown;
        return vrm.SpecVersion switch
        {
            VrmSpecVersion.Vrm1 => AssetSourceFormat.Vrm10,
            VrmSpecVersion.Vrm0 => AssetSourceFormat.Vrm0x,
            _ when !string.IsNullOrWhiteSpace(vrm.GltfAssetVersion) ||
                   !string.IsNullOrWhiteSpace(vrm.GltfAssetCopyright) ||
                   !string.IsNullOrWhiteSpace(vrm.GltfAssetGenerator)
                => AssetSourceFormat.Gltf20,
            _ => AssetSourceFormat.Unknown,
        };
    }

    private static RightsConfidence ComputeConfidence(
        bool hasStructuredSpec,
        AssetUsageTerms terms,
        int authorCount,
        int urlCount,
        bool hasAmbiguousClause)
    {
        if (hasStructuredSpec) return RightsConfidence.High;
        if (!terms.AreAllUnknown) return hasAmbiguousClause ? RightsConfidence.Low : RightsConfidence.Medium;
        if (authorCount > 0 || urlCount > 0) return RightsConfidence.Low;
        return RightsConfidence.None;
    }

    private static string NormalizeToken(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? string.Empty : raw.Trim().ToLowerInvariant();
}
