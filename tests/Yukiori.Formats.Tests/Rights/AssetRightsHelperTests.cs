// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Xunit;
using Yukiori.Formats.Rights;
using Yukiori.Formats.Vrm;

namespace Yukiori.Formats.Tests.Rights;

public sealed class AssetRightsHelperTests
{
    [Fact]
    public void SanitizationMatrix_RedactsAllLocalPathAndCredentialPatternsAcrossExports()
    {
        var input = new RightsAnalysisInput(
            AssetKey: "sha256:9f86d081884c7d65",
            AssetKind: RightsAssetKind.Model,
            Format: AssetSourceFormat.Pmx21,
            DisplayName: @"C:\Users\Alice\Models\m.pmx",
            Authors: ["\u202EAuthorA\u0007", @"\\NAS\share\author.txt"],
            SourceUrls:
            [
                "https://u:p@example.invalid/x",
                "file:///D:/secret/a.txt",
                "https://example.invalid/dl?id=42&token=secret99",
            ],
            TextSources:
            [
                new RightsTextSource(
                    RightsExtractionOrigin.EmbeddedComment,
                    @"/Users/bob/mmd/readme.txt",
                    "再配布禁止 - C:\\Users\\Alice\\Models\\m.pmx\n" +
                    "禁止商用 - \\\\NAS\\share\\a.vmd\n" +
                    "AI学習禁止 - /Users/bob/mmd/readme.txt\n" +
                    "R-18禁止 - file:///D:/secret/a.txt\n" +
                    "配布元: https://u:p@example.invalid/x\n" +
                    "配布先: https://example.invalid/model-a"),
            ]);

        var manualOverride = new AssetRightsOverride(
            AssetKey: "sha256:9f86d081884c7d65",
            UserNote: "Checked C:\\Users\\Alice\\Models\\m.pmx and \\\\NAS\\share\\a.vmd and /Users/bob/mmd/readme.txt and file:///D:/secret/a.txt and https://u:p@example.invalid/x",
            ReviewedByUser: true);

        IReadOnlyList<AssetRightsRecord> records = RightsCreditAggregator.Aggregate([input], [manualOverride]);
        AssetRightsRecord record = Assert.Single(records);

        Assert.Equal("m.pmx", record.DisplayName);
        Assert.Contains("AuthorA", record.Authors);
        Assert.DoesNotContain(record.Authors, a => a.Contains("NAS", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("https://example.invalid/dl?id=42", record.SourceUrls);
        Assert.Contains("https://example.invalid/model-a", record.SourceUrls);
        Assert.DoesNotContain(record.SourceUrls, u => u.Contains("u:p", StringComparison.Ordinal) || u.Contains("secret99", StringComparison.Ordinal));
        Assert.True(record.RedactedPathCount > 0);
        Assert.NotNull(record.UserNote);
        Assert.False(RightsTextSanitizer.ContainsLocalPathLeak(record.UserNote));
        Assert.False(RightsTextSanitizer.ContainsUrlCredentials(record.UserNote));

        SharePackagePreflightPlan sharePlan = SharePackageRightsPlanner.CreatePlan(
            records,
            SaveAudienceMode.PublicSharePackage,
            excludedAssetKeys: [record.AssetKey]);

        RightsExportResult plain = RightsExportFormatter.ExportCredits(
            records,
            new CreditExportOptions(CreditTextFormat.PlainText, CreditLanguage.ZhCn),
            sharePlan);
        RightsExportResult markdown = RightsExportFormatter.ExportCredits(
            records,
            new CreditExportOptions(CreditTextFormat.Markdown, CreditLanguage.En),
            sharePlan);
        RightsExportResult json = RightsExportFormatter.ExportArchiveJson(records, sharePlan, CreditLanguage.En);

        foreach (string exported in new[] { plain.Content, markdown.Content, json.Content })
        {
            Assert.False(RightsTextSanitizer.ContainsLocalPathLeak(exported));
            Assert.False(RightsTextSanitizer.ContainsUrlCredentials(exported));
            Assert.DoesNotContain("Alice", exported, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("bob", exported, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("NAS", exported, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(@"C:\", exported, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("D:/", exported, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("file://", exported, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("u:p@", exported, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("secret99", exported, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("\u202E", exported, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TypeLevelContract_ExposesZeroLocalPathProperties()
    {
        Assembly assembly = typeof(RightsArchiveDocument).Assembly;
        Type[] rightsTypes = assembly.GetTypes()
            .Where(t => t.Namespace == "Yukiori.Formats.Rights" && t.IsPublic)
            .ToArray();

        Assert.NotEmpty(rightsTypes);

        string[] allowedSanitizationMetadataNames = ["RedactedPathCount", "LocalPathsExcluded"];
        string[] forbiddenTokens = ["Path", "Directory", "MachineName", "UserName"];

        foreach (Type type in rightsTypes)
        {
            foreach (PropertyInfo prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            {
                if (allowedSanitizationMetadataNames.Contains(prop.Name, StringComparer.Ordinal)) continue;
                foreach (string token in forbiddenTokens)
                {
                    Assert.DoesNotContain(token, prop.Name, StringComparison.OrdinalIgnoreCase);
                }
            }
        }
    }

    [Fact]
    public void FinalExportLeakCheck_SanitizesBypassedArchiveDocumentAndRemainsValidJson()
    {
        var forgedDoc = new RightsArchiveDocument(
            Schema: RightsExportFormatter.ArchiveSchema,
            SchemaVersion: RightsExportFormatter.ArchiveSchemaVersion,
            Disclaimer: RightsExportFormatter.GetDisclaimer(CreditLanguage.En),
            NetworkAccessed: false,
            Sanitization: new RightsArchiveSanitizationMetadata(LocalPathsExcluded: true, RedactedPathCount: 0),
            Summary: new RightsArchiveSummary(TotalAssets: 1, RestrictedReminderCount: 1, UnknownTermsCount: 0, ReviewedByUserCount: 0),
            Assets:
            [
                new RightsArchiveAssetEntry(
                    AssetKey: @"C:\Users\Alice\bad-key.pmx",
                    AssetKind: RightsAssetKind.Model,
                    Format: AssetSourceFormat.Pmx21,
                    DisplayName: @"C:\Users\Alice\Models\forged.pmx",
                    Authors: ["CreatorA"],
                    SourceUrls: ["https://u:p@example.invalid/x", "file:///D:/secret/a.txt"],
                    LicenseSummary: "From /Users/bob/mmd/readme.txt",
                    Origin: RightsExtractionOrigin.EmbeddedComment,
                    Confidence: RightsConfidence.Medium,
                    ReviewedByUser: false,
                    Terms: new AssetUsageTerms(Redistribution: TermPolicyState.Prohibited),
                    Notices: [new AssetRightsNotice(RightsNoticeCodes.RedistributionProhibited, RightsNoticeSeverity.Reminder, @"See \\NAS\share\a.vmd")],
                    SanitizedExcerpts: [@"C:\Users\Alice\Models\forged.pmx"],
                    UserNote: "file:///D:/secret/a.txt"),
            ]);

        RightsExportResult exported = RightsExportFormatter.SerializeArchiveJson(forgedDoc);

        Assert.True(exported.FinalSanitizationApplied);
        Assert.Contains(exported.Diagnostics, d => d.Code == RightsNoticeCodes.ExportSanitizationApplied);
        Assert.False(RightsTextSanitizer.ContainsLocalPathLeak(exported.Content));
        Assert.False(RightsTextSanitizer.ContainsUrlCredentials(exported.Content));
        Assert.DoesNotContain("Alice", exported.Content, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("bob", exported.Content, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("NAS", exported.Content, StringComparison.OrdinalIgnoreCase);

        RightsArchiveDocument reparsed = RightsExportFormatter.DeserializeArchiveJson(exported.Content);
        Assert.Single(reparsed.Assets);
        Assert.Equal("forged.pmx", reparsed.Assets[0].DisplayName);
        Assert.True(reparsed.Sanitization.RedactedPathCount > 0);
    }

    [Fact]
    public void DirectoryMigrationInvariance_ExportsAreByteForByteIdentical()
    {
        RightsAnalysisInput[] runA =
        [
            new(
                AssetKey: "sha256:aaaa1111bbbb2222",
                AssetKind: RightsAssetKind.Model,
                Format: AssetSourceFormat.Pmx21,
                DisplayName: @"C:\Users\Alice\WorkspaceA\Chars\hero.pmx",
                TextSources:
                [
                    new RightsTextSource(
                        RightsExtractionOrigin.CompanionReadme,
                        @"C:\Users\Alice\WorkspaceA\Chars\readme.txt",
                        "Author: AuthorA\n配布元: https://example.invalid/hero\n再配布禁止 - C:\\Users\\Alice\\WorkspaceA\\Chars\\hero.pmx"),
                ]),
            new(
                AssetKey: "sha256:cccc3333dddd4444",
                AssetKind: RightsAssetKind.Motion,
                Format: AssetSourceFormat.Vmd0002,
                DisplayName: @"C:\Users\Alice\WorkspaceA\Motions\dance.vmd",
                TextSources:
                [
                    new RightsTextSource(
                        RightsExtractionOrigin.CompanionReadme,
                        @"C:\Users\Alice\WorkspaceA\Motions\readme.txt",
                        "Motion by: MotionAuthor\n禁止商用\nAI学習禁止"),
                ]),
        ];

        RightsAnalysisInput[] runB =
        [
            new(
                AssetKey: "sha256:aaaa1111bbbb2222",
                AssetKind: RightsAssetKind.Model,
                Format: AssetSourceFormat.Pmx21,
                DisplayName: "/home/bob/migrated_project/models/hero.pmx",
                TextSources:
                [
                    new RightsTextSource(
                        RightsExtractionOrigin.CompanionReadme,
                        "/home/bob/migrated_project/models/readme.txt",
                        "Author: AuthorA\n配布元: https://example.invalid/hero\n再配布禁止 - /home/bob/migrated_project/models/hero.pmx"),
                ]),
            new(
                AssetKey: "sha256:cccc3333dddd4444",
                AssetKind: RightsAssetKind.Motion,
                Format: AssetSourceFormat.Vmd0002,
                DisplayName: @"\\NAS\shared\moved\dance.vmd",
                TextSources:
                [
                    new RightsTextSource(
                        RightsExtractionOrigin.CompanionReadme,
                        @"\\NAS\shared\moved\readme.txt",
                        "Motion by: MotionAuthor\n禁止商用\nAI学習禁止"),
                ]),
        ];

        IReadOnlyList<AssetRightsRecord> recordsA = RightsCreditAggregator.Aggregate(runA);
        IReadOnlyList<AssetRightsRecord> recordsB = RightsCreditAggregator.Aggregate(runB);

        string plainA = RightsExportFormatter.ExportCredits(recordsA, new(CreditTextFormat.PlainText, CreditLanguage.ZhCn)).Content;
        string plainB = RightsExportFormatter.ExportCredits(recordsB, new(CreditTextFormat.PlainText, CreditLanguage.ZhCn)).Content;
        Assert.Equal(plainA, plainB);

        string mdA = RightsExportFormatter.ExportCredits(recordsA, new(CreditTextFormat.Markdown, CreditLanguage.Ja)).Content;
        string mdB = RightsExportFormatter.ExportCredits(recordsB, new(CreditTextFormat.Markdown, CreditLanguage.Ja)).Content;
        Assert.Equal(mdA, mdB);

        string jsonA = RightsExportFormatter.ExportArchiveJson(recordsA).Content;
        string jsonB = RightsExportFormatter.ExportArchiveJson(recordsB).Content;
        Assert.Equal(jsonA, jsonB);
    }

    [Fact]
    public void SameNameDifferentContent_RetainsIndependentRecordsAndTargetedOverride()
    {
        RightsAnalysisInput modelA = new(
            AssetKey: "sha256:1111111111111111",
            AssetKind: RightsAssetKind.Model,
            Format: AssetSourceFormat.Pmx21,
            DisplayName: @"C:\Users\Alice\Pack1\model.pmx",
            Authors: ["AuthorOne"]);

        RightsAnalysisInput modelB = new(
            AssetKey: "sha256:2222222222222222",
            AssetKind: RightsAssetKind.Model,
            Format: AssetSourceFormat.Pmx21,
            DisplayName: @"D:\Projects\Pack2\model.pmx",
            Authors: ["AuthorTwo"]);

        // Duplicate entry with same AssetKey as modelA should deduplicate cleanly.
        RightsAnalysisInput modelADuplicate = new(
            AssetKey: "sha256:1111111111111111",
            AssetKind: RightsAssetKind.Model,
            Format: AssetSourceFormat.Pmx21,
            DisplayName: "model.pmx",
            SourceUrls: ["https://example.invalid/model-one"]);

        AssetRightsOverride overrideForB = new(
            AssetKey: "sha256:2222222222222222",
            Authors: ["VerifiedAuthorTwo"],
            Terms: new AssetUsageTerms(Redistribution: TermPolicyState.Prohibited));

        IReadOnlyList<AssetRightsRecord> records = RightsCreditAggregator.Aggregate(
            [modelB, modelA, modelADuplicate],
            [overrideForB]);

        Assert.Equal(2, records.Count);
        Assert.Equal("sha256:1111111111111111", records[0].AssetKey);
        Assert.Equal("sha256:2222222222222222", records[1].AssetKey);

        Assert.Equal(["AuthorOne"], records[0].Authors);
        Assert.Equal(["https://example.invalid/model-one"], records[0].SourceUrls);
        Assert.False(records[0].ReviewedByUser);
        Assert.Equal(TermPolicyState.Unknown, records[0].Terms.Redistribution);

        Assert.Equal(["VerifiedAuthorTwo"], records[1].Authors);
        Assert.True(records[1].ReviewedByUser);
        Assert.Equal(RightsExtractionOrigin.ManualOverride, records[1].Origin);
        Assert.Equal(TermPolicyState.Prohibited, records[1].Terms.Redistribution);
    }

    [Fact]
    public void StructuredVrm10AndVrm0x_MapDeterministically()
    {
        var vrm10Input = new RightsAnalysisInput(
            AssetKey: "sha256:vrm1000000000001",
            AssetKind: RightsAssetKind.Model,
            Format: AssetSourceFormat.Vrm10,
            StructuredVrm: new VrmRawMetadata
            {
                SpecVersion = VrmSpecVersion.Vrm1,
                Name = "SampleAvatar",
                Title = "SampleAvatar",
                Authors = ["CreatorA"],
                LicenseUrl = "https://example.invalid/vrm10-license",
                AllowRedistribution = false,
                Modification = "allowModification",
                CommercialUsage = "personalNonProfit",
                AllowExcessivelySexualUsage = false,
                AllowExcessivelyViolentUsage = false,
                AllowPoliticalOrReligiousUsage = false,
                CreditNotation = "required",
                ThirdPartyLicenses = "No AI Training",
            });

        AssetRightsRecord vrm10 = RightsRuleAnalyzer.Analyze(vrm10Input);
        Assert.Equal(RightsExtractionOrigin.StructuredSpec, vrm10.Origin);
        Assert.Equal(RightsConfidence.High, vrm10.Confidence);
        Assert.Equal(TermPolicyState.Prohibited, vrm10.Terms.Redistribution);
        Assert.Equal(TermPolicyState.Allowed, vrm10.Terms.Modification);
        Assert.Equal(TermPolicyState.Prohibited, vrm10.Terms.CommercialUse);
        Assert.Equal(TermPolicyState.Prohibited, vrm10.Terms.AdultOrSexualUse);
        Assert.Equal(TermPolicyState.Prohibited, vrm10.Terms.ViolentOrGoreUse);
        Assert.Equal(TermPolicyState.Prohibited, vrm10.Terms.PoliticalOrReligiousUse);
        Assert.Equal(TermPolicyState.Prohibited, vrm10.Terms.AiTrainingUse);
        Assert.Equal(TermPolicyState.Conditional, vrm10.Terms.CreditRequired);

        var vrm0xInput = new RightsAnalysisInput(
            AssetKey: "sha256:vrm0x00000000001",
            AssetKind: RightsAssetKind.Model,
            Format: AssetSourceFormat.Vrm0x,
            StructuredVrm: new VrmRawMetadata
            {
                SpecVersion = VrmSpecVersion.Vrm0,
                Title = "LegacyAvatar",
                Authors = ["LegacyCreator"],
                LicenseName = "Redistribution_Prohibited",
                CommercialUsage = "Disallow",
                SexualUsageName = "Disallow",
                ViolentUsageName = "Allow",
            });

        AssetRightsRecord vrm0x = RightsRuleAnalyzer.Analyze(vrm0xInput);
        Assert.Equal(RightsExtractionOrigin.StructuredSpec, vrm0x.Origin);
        Assert.Equal(TermPolicyState.Prohibited, vrm0x.Terms.Redistribution);
        Assert.Equal(TermPolicyState.Unknown, vrm0x.Terms.Modification);
        Assert.Equal(TermPolicyState.Prohibited, vrm0x.Terms.CommercialUse);
        Assert.Equal(TermPolicyState.Prohibited, vrm0x.Terms.AdultOrSexualUse);
        Assert.Equal(TermPolicyState.Allowed, vrm0x.Terms.ViolentOrGoreUse);
        Assert.Equal(TermPolicyState.Unknown, vrm0x.Terms.PoliticalOrReligiousUse);
        Assert.Equal(TermPolicyState.Unknown, vrm0x.Terms.AiTrainingUse);
        Assert.Equal(TermPolicyState.Unknown, vrm0x.Terms.CreditRequired);

        var vrm0CcBy = RightsRuleAnalyzer.Analyze(new RightsAnalysisInput(
            AssetKey: "sha256:vrm0xccby0000001",
            AssetKind: RightsAssetKind.Model,
            Format: AssetSourceFormat.Vrm0x,
            StructuredVrm: new VrmRawMetadata
            {
                SpecVersion = VrmSpecVersion.Vrm0,
                Title = "CcByAvatar",
                LicenseName = "CC_BY",
                CommercialUsage = "Allow",
            }));
        Assert.Equal(TermPolicyState.Allowed, vrm0CcBy.Terms.Redistribution);
        Assert.Equal(TermPolicyState.Allowed, vrm0CcBy.Terms.CommercialUse);
        Assert.Equal(TermPolicyState.Conditional, vrm0CcBy.Terms.CreditRequired);
    }

    [Fact]
    public void FreeTextConservativeRules_DetectTrilingualRestrictionsAndNeverGuessAllowed()
    {
        var restricted = RightsRuleAnalyzer.Analyze(new RightsAnalysisInput(
            AssetKey: "sha256:textrules0000001",
            AssetKind: RightsAssetKind.Motion,
            Format: AssetSourceFormat.Vmd0002,
            DisplayName: "dance.vmd",
            TextSources:
            [
                new RightsTextSource(
                    RightsExtractionOrigin.CompanionReadme,
                    "readme.txt",
                    "作者：MotionCreator\n" +
                    "再配布禁止 / 禁止商用 / R-18禁止 / AI学習禁止 / Credit Required\n" +
                    "配布元: https://example.invalid/motion-1"),
            ]));

        Assert.Equal(RightsExtractionOrigin.CompanionReadme, restricted.Origin);
        Assert.Equal(["MotionCreator"], restricted.Authors);
        Assert.Equal(["https://example.invalid/motion-1"], restricted.SourceUrls);
        Assert.Equal(TermPolicyState.Prohibited, restricted.Terms.Redistribution);
        Assert.Equal(TermPolicyState.Prohibited, restricted.Terms.CommercialUse);
        Assert.Equal(TermPolicyState.Prohibited, restricted.Terms.AdultOrSexualUse);
        Assert.Equal(TermPolicyState.Prohibited, restricted.Terms.AiTrainingUse);
        Assert.Equal(TermPolicyState.Conditional, restricted.Terms.CreditRequired);
        // Unmentioned dimensions MUST remain Unknown, never Allowed.
        Assert.Equal(TermPolicyState.Unknown, restricted.Terms.Modification);
        Assert.Equal(TermPolicyState.Unknown, restricted.Terms.ViolentOrGoreUse);
        Assert.Equal(TermPolicyState.Unknown, restricted.Terms.PoliticalOrReligiousUse);

        // Positive free-text without structured VRM must NOT promote non-credit dimensions to Allowed.
        var permissiveText = RightsRuleAnalyzer.Analyze(new RightsAnalysisInput(
            AssetKey: "sha256:textrules0000002",
            AssetKind: RightsAssetKind.Pose,
            Format: AssetSourceFormat.Vpd,
            DisplayName: "pose.vpd",
            TextSources:
            [
                new RightsTextSource(
                    RightsExtractionOrigin.EmbeddedComment,
                    "pose.vpd",
                    "自由にお使いください。改造可。商用可。クレジット任意。"),
            ]));

        Assert.Equal(TermPolicyState.Unknown, permissiveText.Terms.Redistribution);
        Assert.Equal(TermPolicyState.Unknown, permissiveText.Terms.Modification);
        Assert.Equal(TermPolicyState.Unknown, permissiveText.Terms.CommercialUse);
        Assert.Equal(TermPolicyState.Allowed, permissiveText.Terms.CreditRequired);
    }

    [Fact]
    public void ConflictingClauses_DowngradeToConditionalWithAmbiguousClauseNotice()
    {
        var record = RightsRuleAnalyzer.Analyze(new RightsAnalysisInput(
            AssetKey: "sha256:conflict00000001",
            AssetKind: RightsAssetKind.Model,
            Format: AssetSourceFormat.Pmx21,
            DisplayName: "conflict.pmx",
            TextSources:
            [
                new RightsTextSource(
                    RightsExtractionOrigin.CompanionReadme,
                    "readme.txt",
                    "禁止未改模再配布，允许改模后配布。\n改造禁止だが一部改造可。"),
            ]));

        Assert.Equal(TermPolicyState.Conditional, record.Terms.Redistribution);
        Assert.Equal(TermPolicyState.Conditional, record.Terms.Modification);
        Assert.Contains(record.Notices, n => n.Code == RightsNoticeCodes.AmbiguousClause);
        Assert.NotEmpty(record.SanitizedExcerpts);
    }

    [Fact]
    public void SanitizationPreservesPlainFallbackKeysAndRejectsPathFallbacks()
    {
        var input = new RightsAnalysisInput(
            AssetKey: "", AssetKind: RightsAssetKind.Other, DisplayName: "credits");
        Assert.Equal("asset-001", RightsRuleAnalyzer.Analyze(input).AssetKey);
        Assert.Equal("custom-123", RightsRuleAnalyzer.Analyze(input, "custom-123").AssetKey);
        Assert.Equal("asset-000", RightsRuleAnalyzer.Analyze(input, "folder/item").AssetKey);
        Assert.Equal("asset-000", RightsRuleAnalyzer.Analyze(input, @"folder\item").AssetKey);
        Assert.False(RightsTextSanitizer.ContainsLocalPathLeak("sha256:sample"));
        Assert.True(RightsTextSanitizer.ContainsLocalPathLeak("file://example.invalid/item"));
        Assert.True(RightsTextSanitizer.ContainsLocalPathLeak(@"\\example.invalid\share\item"));
        Assert.Equal("fallback", RightsTextSanitizer.SanitizeDisplayName("folder/..", "fallback"));
    }

    [Fact]
    public void AdversarialLargeInput_CompletesWithinLinearBudgetAndEmitsTruncationNotice()
    {
        var sb = new StringBuilder(320_000);
        for (int i = 0; i < 40_000; i++) sb.Append("no-match ");
        sb.Append("\n再配布禁止\n");

        var sw = Stopwatch.StartNew();
        AssetRightsRecord record = RightsRuleAnalyzer.Analyze(new RightsAnalysisInput(
            AssetKey: "sha256:redos00000000001",
            AssetKind: RightsAssetKind.Other,
            DisplayName: "large-readme.txt",
            TextSources:
            [
                new RightsTextSource(RightsExtractionOrigin.CompanionReadme, "readme.txt", sb.ToString()),
            ]));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Expected linear-time analysis, actual {sw.ElapsedMilliseconds}ms.");
        Assert.Contains(record.Notices, n => n.Code == RightsNoticeCodes.TextTruncatedForAnalysis);
    }

    [Fact]
    public void ManualOverride_TakesPrecedenceAndPreservesAutomaticSnapshot()
    {
        var input = new RightsAnalysisInput(
            AssetKey: "sha256:override00000001",
            AssetKind: RightsAssetKind.Model,
            Format: AssetSourceFormat.Pmx21,
            DisplayName: "draft.pmx",
            TextSources:
            [
                new RightsTextSource(RightsExtractionOrigin.CompanionReadme, "readme.txt", "再配布禁止\nAuthor: AutoAuthor"),
            ]);

        var manual = new AssetRightsOverride(
            AssetKey: "sha256:override00000001",
            DisplayName: "VerifiedHero",
            Authors: ["ConfirmedAuthor"],
            SourceUrls: ["https://example.invalid/verified"],
            LicenseSummary: "Creator confirmed personal non-profit video use",
            TermOverrides: new Dictionary<UsageTermDimension, TermPolicyState>
            {
                [UsageTermDimension.CommercialUse] = TermPolicyState.Prohibited,
                [UsageTermDimension.CreditRequired] = TermPolicyState.Conditional,
            },
            UserNote: "Confirmed with creator readme revision 2.",
            ReviewedByUser: true);

        AssetRightsRecord record = Assert.Single(RightsCreditAggregator.Aggregate([input], [manual]));

        Assert.Equal(RightsExtractionOrigin.ManualOverride, record.Origin);
        Assert.Equal(RightsConfidence.UserConfirmed, record.Confidence);
        Assert.True(record.ReviewedByUser);
        Assert.Equal("VerifiedHero", record.DisplayName);
        Assert.Equal(["ConfirmedAuthor"], record.Authors);
        Assert.Equal(TermPolicyState.Prohibited, record.Terms.Redistribution);
        Assert.Equal(TermPolicyState.Prohibited, record.Terms.CommercialUse);
        Assert.Equal(TermPolicyState.Conditional, record.Terms.CreditRequired);
        Assert.Contains(record.Notices, n => n.Code == RightsNoticeCodes.ManualOverrideApplied);

        Assert.NotNull(record.AutomaticSnapshot);
        Assert.Equal(RightsExtractionOrigin.CompanionReadme, record.AutomaticSnapshot.Origin);
        Assert.Equal(["AutoAuthor"], record.AutomaticSnapshot.Authors);
        Assert.Contains(record.AutomaticSnapshot.Notices, n => n.Code == RightsNoticeCodes.RedistributionProhibited);
    }

    [Theory]
    [InlineData(CreditLanguage.ZhCn, "不构成法律意见或使用授权")]
    [InlineData(CreditLanguage.En, "does not constitute legal advice or a license grant")]
    [InlineData(CreditLanguage.Ja, "法的助言や利用許諾を構成するものではない")]
    public void TrilingualExports_AlwaysIncludeNonLegalAdviceDisclaimerAndPureLf(
        CreditLanguage language,
        string expectedDisclaimerFragment)
    {
        IReadOnlyList<AssetRightsRecord> records = RightsCreditAggregator.Aggregate(
        [
            new RightsAnalysisInput(
                AssetKey: "sha256:lang000000000001",
                AssetKind: RightsAssetKind.Model,
                Format: AssetSourceFormat.Pmx21,
                DisplayName: "SampleModel",
                Authors: ["AuthorA"],
                SourceUrls: ["https://example.invalid/model"],
                TextSources: [new RightsTextSource(RightsExtractionOrigin.CompanionReadme, "readme.txt", "再配布禁止")]),
            new RightsAnalysisInput(
                AssetKey: "sha256:lang000000000002",
                AssetKind: RightsAssetKind.Motion,
                Format: AssetSourceFormat.Vmd0002,
                DisplayName: "SampleMotion"),
        ]);

        RightsExportResult plain = RightsExportFormatter.ExportCredits(records, new(CreditTextFormat.PlainText, language));
        RightsExportResult md = RightsExportFormatter.ExportCredits(records, new(CreditTextFormat.Markdown, language));
        RightsExportResult json = RightsExportFormatter.ExportArchiveJson(records, language: language);

        Assert.Contains(expectedDisclaimerFragment, plain.Content);
        Assert.Contains(expectedDisclaimerFragment, md.Content);
        Assert.Contains(expectedDisclaimerFragment, json.Content);
        Assert.DoesNotContain('\r', plain.Content);
        Assert.DoesNotContain('\r', md.Content);
        Assert.DoesNotContain('\r', json.Content);

        RightsArchiveDocument doc = RightsExportFormatter.DeserializeArchiveJson(json.Content);
        Assert.False(doc.NetworkAccessed);
        Assert.True(doc.Sanitization.LocalPathsExcluded);
        Assert.Equal(2, doc.Summary.TotalAssets);
        Assert.Equal(1, doc.Summary.RestrictedReminderCount);
        Assert.Equal(1, doc.Summary.UnknownTermsCount);
    }

    [Fact]
    public void PrivateCompleteVsPublicSharePackage_NeverBlocksAndProducesSanitizedMissingManifest()
    {
        IReadOnlyList<AssetRightsRecord> records = RightsCreditAggregator.Aggregate(
        [
            new RightsAnalysisInput(
                AssetKey: "sha256:share00000000001",
                AssetKind: RightsAssetKind.Model,
                Format: AssetSourceFormat.Vrm10,
                DisplayName: @"C:\Users\Alice\RestrictedModel.vrm",
                StructuredVrm: new VrmRawMetadata
                {
                    SpecVersion = VrmSpecVersion.Vrm1,
                    Title = "RestrictedAvatar",
                    Authors = ["CreatorA"],
                    LicenseUrl = "https://example.invalid/avatar",
                    AllowRedistribution = false,
                }),
            new RightsAnalysisInput(
                AssetKey: "sha256:share00000000002",
                AssetKind: RightsAssetKind.Motion,
                Format: AssetSourceFormat.Vmd0002,
                DisplayName: "UnknownMotion.vmd"),
            new RightsAnalysisInput(
                AssetKey: "sha256:share00000000003",
                AssetKind: RightsAssetKind.Stage,
                Format: AssetSourceFormat.Vrm10,
                DisplayName: "OpenStage.vrm",
                StructuredVrm: new VrmRawMetadata
                {
                    SpecVersion = VrmSpecVersion.Vrm1,
                    Title = "OpenStage",
                    AllowRedistribution = true,
                }),
        ]);

        SharePackagePreflightPlan privatePlan = SharePackageRightsPlanner.CreatePlan(
            records,
            SaveAudienceMode.PrivateComplete,
            excludedAssetKeys: ["sha256:share00000000001"]);

        Assert.False(privatePlan.IsBlocking);
        Assert.Equal(3, privatePlan.IncludedAssetKeys.Count);
        Assert.Empty(privatePlan.ExcludedAssetKeys);
        Assert.Empty(privatePlan.MissingAssetManifest);

        SharePackagePreflightPlan publicPlan = SharePackageRightsPlanner.CreatePlan(
            records,
            SaveAudienceMode.PublicSharePackage,
            excludedAssetKeys: ["sha256:share00000000001"]);

        Assert.False(publicPlan.IsBlocking);
        Assert.Equal(ShareRiskLevel.Restricted, publicPlan.Assessments.Single(a => a.AssetKey == "sha256:share00000000001").RiskLevel);
        Assert.Equal(ShareRiskLevel.NeedsReview, publicPlan.Assessments.Single(a => a.AssetKey == "sha256:share00000000002").RiskLevel);
        Assert.Equal(ShareRiskLevel.ClearByRecord, publicPlan.Assessments.Single(a => a.AssetKey == "sha256:share00000000003").RiskLevel);

        Assert.Equal(["sha256:share00000000001"], publicPlan.ExcludedAssetKeys);
        Assert.Equal(2, publicPlan.IncludedAssetKeys.Count);
        MissingAssetManifestEntry missing = Assert.Single(publicPlan.MissingAssetManifest);
        Assert.Equal("RestrictedModel.vrm", missing.DisplayName);
        Assert.Equal(["CreatorA"], missing.Authors);
        Assert.Equal(["https://example.invalid/avatar"], missing.SourceUrls);
        Assert.Equal(RightsNoticeCodes.RedistributionProhibited, missing.ExclusionReason);
        Assert.False(RightsTextSanitizer.ContainsLocalPathLeak(missing.DisplayName));
    }

    [Fact]
    public void ArchiveJson_StrictRoundtripIsByteIdenticalAndRejectsInvalidPayloads()
    {
        IReadOnlyList<AssetRightsRecord> records = RightsCreditAggregator.Aggregate(
        [
            new RightsAnalysisInput(
                AssetKey: "sha256:rt00000000000001",
                AssetKind: RightsAssetKind.Model,
                Format: AssetSourceFormat.Vrm10,
                DisplayName: "RoundtripAvatar",
                StructuredVrm: new VrmRawMetadata
                {
                    SpecVersion = VrmSpecVersion.Vrm1,
                    Title = "RoundtripAvatar",
                    Authors = ["CreatorA"],
                    LicenseUrl = "https://example.invalid/avatar",
                    AllowRedistribution = false,
                    Modification = "allowModification",
                    CommercialUsage = "personalNonProfit",
                    AllowExcessivelySexualUsage = false,
                    AllowExcessivelyViolentUsage = false,
                    AllowPoliticalOrReligiousUsage = false,
                    CreditNotation = "required",
                }),
        ]);

        SharePackagePreflightPlan plan = SharePackageRightsPlanner.CreatePlan(
            records,
            SaveAudienceMode.PublicSharePackage,
            excludedAssetKeys: ["sha256:rt00000000000001"]);

        string json1 = RightsExportFormatter.ExportArchiveJson(records, plan, CreditLanguage.En).Content;
        Assert.DoesNotContain('\r', json1);

        RightsArchiveDocument doc = RightsExportFormatter.DeserializeArchiveJson(json1);
        string json2 = RightsExportFormatter.SerializeArchiveJson(doc).Content;
        Assert.Equal(json1, json2);

        // Wrong schema
        string wrongSchema = json1.Replace("\"yukiori-asset-rights-archive\"", "\"other-schema\"", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => RightsExportFormatter.DeserializeArchiveJson(wrongSchema));

        // Wrong schema version
        string wrongVersion = json1.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 2", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => RightsExportFormatter.DeserializeArchiveJson(wrongVersion));

        // networkAccessed = true
        string networkTrue = json1.Replace("\"networkAccessed\": false", "\"networkAccessed\": true", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => RightsExportFormatter.DeserializeArchiveJson(networkTrue));

        // localPathsExcluded = false
        string pathsNotExcluded = json1.Replace("\"localPathsExcluded\": true", "\"localPathsExcluded\": false", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => RightsExportFormatter.DeserializeArchiveJson(pathsNotExcluded));

        // Unmapped / unknown property
        string extraProperty = json1.Replace("\"schemaVersion\": 1,", "\"schemaVersion\": 1,\n  \"filePath\": \"C:/bad\",", StringComparison.Ordinal);
        Assert.Throws<JsonException>(() => RightsExportFormatter.DeserializeArchiveJson(extraProperty));

        // Duplicate property
        string duplicateProperty = json1.Replace("\"schemaVersion\": 1,", "\"schemaVersion\": 1,\n  \"schemaVersion\": 1,", StringComparison.Ordinal);
        Assert.Throws<JsonException>(() => RightsExportFormatter.DeserializeArchiveJson(duplicateProperty));

        // Integer enum value
        string integerEnum = json1.Replace("\"assetKind\": \"Model\"", "\"assetKind\": 0", StringComparison.Ordinal);
        Assert.Throws<JsonException>(() => RightsExportFormatter.DeserializeArchiveJson(integerEnum));

        // Local path injected into JSON payload
        string leakingJson = json1.Replace("\"RoundtripAvatar\"", "\"C:\\\\Users\\\\Alice\\\\a.pmx\"", StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => RightsExportFormatter.DeserializeArchiveJson(leakingJson));

        // Empty / whitespace payload
        Assert.Throws<ArgumentException>(() => RightsExportFormatter.DeserializeArchiveJson("   "));

        // Oversized payload (> 16 MiB)
        string oversized = "{" + new string(' ', RightsExportFormatter.MaxArchiveBytes) + "}";
        Assert.Throws<InvalidDataException>(() => RightsExportFormatter.DeserializeArchiveJson(oversized));

        // Oversized asset count (> 10,000)
        var tooMany = Enumerable.Range(0, RightsExportFormatter.MaxArchiveAssets + 1)
            .Select(i => new RightsArchiveAssetEntry(
                AssetKey: $"asset-{i:D5}",
                AssetKind: RightsAssetKind.Other,
                Format: AssetSourceFormat.Other,
                DisplayName: $"item-{i}",
                Authors: [],
                SourceUrls: [],
                LicenseSummary: null,
                Origin: RightsExtractionOrigin.Unknown,
                Confidence: RightsConfidence.None,
                ReviewedByUser: false,
                Terms: AssetUsageTerms.AllUnknown,
                Notices: [],
                SanitizedExcerpts: []))
            .ToArray();
        var tooManyDoc = doc with { Assets = tooMany };
        Assert.Throws<InvalidDataException>(() => RightsExportFormatter.SerializeArchiveJson(tooManyDoc));
    }

    [Fact]
    public void EndToEndPipeline_ReadsSyntheticAssetsAnalyzesAggregatesPlansAndExportsSanitizedArtifacts()
    {
        // 1. PMX 2.1 header + companion Readme (local paths embedded in matched clauses must be redacted).
        byte[] pmxBytes = BuildSyntheticPmx21Header(
            name: "HeroModel",
            englishName: "HeroModelEn",
            comment: "作者: HeroCreator\n配布元: https://example.invalid/hero-pmx\n再配布禁止 - C:\\Users\\Alice\\Hero\\hero.pmx",
            englishComment: "No AI training");
        using var pmxStream = new MemoryStream([.. pmxBytes, 0xFF, 0xFF, 0xFF, 0x7F]);
        AssetRightsRawMetadata pmxRaw = AssetRightsMetadataReader.ReadPmxHeader(pmxStream);
        Assert.Equal(pmxBytes.Length, pmxStream.Position);

        using var readmeStream = new MemoryStream(Encoding.UTF8.GetBytes("禁止商用 - /Users/bob/readme.txt\nCredit Required"));
        AssetRightsRawMetadata readmeRaw = AssetRightsMetadataReader.ReadCompanionReadme(readmeStream);

        // 2. VRM 1.0 GLB via shared 4B VrmMetadataReader.TryReadHeaderMetadata (trailing BIN untouched).
        const string vrm10Json = """
        {
          "asset": { "version": "2.0", "copyright": "Copyright (c) 2026 VrmStudio" },
          "extensions": {
            "VRMC_vrm": {
              "specVersion": "1.0",
              "meta": {
                "name": "AvatarV1",
                "authors": ["VrmCreatorA"],
                "licenseUrl": "https://example.invalid/vrm10-license",
                "allowRedistribution": false,
                "modification": "allowModification",
                "commercialUsage": "personalNonProfit",
                "allowExcessivelySexualUsage": false,
                "allowExcessivelyViolentUsage": false,
                "allowPoliticalOrReligiousUsage": false,
                "creditNotation": "required",
                "thirdPartyLicenses": "Do not use for AI training"
              }
            }
          }
        }
        """;
        byte[] vrm10Glb = BuildSyntheticGlb(vrm10Json, binPayloadLength: 2048, out long vrm10JsonEnd);
        using var vrm10Stream = new MemoryStream(vrm10Glb);
        AssetRightsRawMetadata vrm10Raw = AssetRightsMetadataReader.ReadVrm(vrm10Stream);
        Assert.Equal(vrm10JsonEnd, vrm10Stream.Position);

        // 3. VRM 0.x GLB with CC_BY license and ussage spelling.
        const string vrm0xJson = """
        {
          "asset": { "version": "2.0" },
          "extensions": {
            "VRM": {
              "specVersion": "0.0",
              "meta": {
                "title": "OpenStageV0",
                "author": "StageAuthor",
                "reference": "https://example.invalid/stage-v0",
                "licenseName": "CC_BY",
                "commercialUssageName": "Allow",
                "violentUssageName": "Disallow",
                "sexualUssageName": "Disallow"
              }
            }
          }
        }
        """;
        byte[] vrm0xGlb = BuildSyntheticGlb(vrm0xJson, binPayloadLength: 512, out long vrm0xJsonEnd);
        using var vrm0xStream = new MemoryStream(vrm0xGlb);
        AssetRightsRawMetadata vrm0xRaw = AssetRightsMetadataReader.ReadVrm(vrm0xStream);
        Assert.Equal(vrm0xJsonEnd, vrm0xStream.Position);

        // 4. Plain glTF 2.0 JSON with UTF-8 BOM and asset.copyright fallback.
        const string plainGltfJson = """
        {
          "asset": {
            "version": "2.0",
            "generator": "SyntheticGltf",
            "copyright": "Copyright (c) 2026 PropStudio - No Redistribution"
          }
        }
        """;
        using var gltfStream = new MemoryStream([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(plainGltfJson)]);
        AssetRightsRawMetadata gltfRaw = AssetRightsMetadataReader.ReadVrm(gltfStream);

        // 5. Camera-only VMD 0002 (auto-inferred as RightsAssetKind.Camera).
        byte[] cameraVmdBytes = BuildSyntheticCameraVmd("CameraTrack");
        using var vmdStream = new MemoryStream(cameraVmdBytes);
        AssetRightsRawMetadata vmdRaw = AssetRightsMetadataReader.ReadVmdHeader(vmdStream);

        // 6. VPD pose with line comments and Windows path parent filename.
        string vpdText = "Vocaloid Pose Data file\r\n// 作者: PoseAuthor\r\n// 配布元: https://example.invalid/pose\r\nC:\\Users\\Alice\\hero.osm; // クレジット必須\r\n0;\r\n";
        using var vpdStream = new MemoryStream(Encoding.UTF8.GetBytes(vpdText));
        AssetRightsRawMetadata vpdRaw = AssetRightsMetadataReader.ReadVpd(vpdStream);

        // Analyze every raw snapshot directly via single-source Yukiori.Formats.Rights pipeline (no mirror DTOs).
        AssetRightsRecord[] analyzed =
        [
            RightsRuleAnalyzer.Analyze("sha256:e2e0000000000001", pmxRaw, companionReadmes: [readmeRaw]),
            RightsRuleAnalyzer.Analyze("sha256:e2e0000000000002", vrm10Raw),
            RightsRuleAnalyzer.Analyze("sha256:e2e0000000000003", vrm0xRaw, assetKind: RightsAssetKind.Stage),
            RightsRuleAnalyzer.Analyze("sha256:e2e0000000000004", gltfRaw, assetKind: RightsAssetKind.Accessory, displayNameOverride: "CrystalProp.gltf"),
            RightsRuleAnalyzer.Analyze("sha256:e2e0000000000005", vmdRaw),
            RightsRuleAnalyzer.Analyze("sha256:e2e0000000000006", vpdRaw),
        ];

        // Aggregate + apply targeted manual override on the camera VMD.
        AssetRightsOverride cameraOverride = new(
            AssetKey: "sha256:e2e0000000000005",
            DisplayName: "OpeningCamera",
            Authors: ["CamAuthor"],
            SourceUrls: ["https://example.invalid/cam"],
            ReviewedByUser: true);

        IReadOnlyList<AssetRightsRecord> aggregated = RightsCreditAggregator.AggregateRecords(analyzed, [cameraOverride]);
        Assert.Equal(6, aggregated.Count);

        AssetRightsRecord pmxRecord = aggregated.Single(r => r.AssetKey == "sha256:e2e0000000000001");
        Assert.Equal(RightsAssetKind.Model, pmxRecord.AssetKind);
        Assert.Equal(AssetSourceFormat.Pmx21, pmxRecord.Format);
        Assert.Equal(["HeroCreator"], pmxRecord.Authors);
        Assert.Equal(["https://example.invalid/hero-pmx"], pmxRecord.SourceUrls);
        Assert.Equal(TermPolicyState.Prohibited, pmxRecord.Terms.Redistribution);
        Assert.Equal(TermPolicyState.Prohibited, pmxRecord.Terms.CommercialUse);
        Assert.Equal(TermPolicyState.Prohibited, pmxRecord.Terms.AiTrainingUse);
        Assert.Equal(TermPolicyState.Conditional, pmxRecord.Terms.CreditRequired);
        Assert.True(pmxRecord.RedactedPathCount >= 2);

        AssetRightsRecord vrm10Record = aggregated.Single(r => r.AssetKey == "sha256:e2e0000000000002");
        Assert.Equal(AssetSourceFormat.Vrm10, vrm10Record.Format);
        Assert.Equal(RightsExtractionOrigin.StructuredSpec, vrm10Record.Origin);
        Assert.Equal(TermPolicyState.Prohibited, vrm10Record.Terms.Redistribution);
        Assert.Equal(TermPolicyState.Allowed, vrm10Record.Terms.Modification);
        Assert.Equal(TermPolicyState.Prohibited, vrm10Record.Terms.CommercialUse);
        Assert.Equal(TermPolicyState.Prohibited, vrm10Record.Terms.AiTrainingUse);
        Assert.Equal(TermPolicyState.Conditional, vrm10Record.Terms.CreditRequired);

        AssetRightsRecord vrm0xRecord = aggregated.Single(r => r.AssetKey == "sha256:e2e0000000000003");
        Assert.Equal(RightsAssetKind.Stage, vrm0xRecord.AssetKind);
        Assert.Equal(AssetSourceFormat.Vrm0x, vrm0xRecord.Format);
        Assert.Equal(TermPolicyState.Allowed, vrm0xRecord.Terms.Redistribution);
        Assert.Equal(TermPolicyState.Allowed, vrm0xRecord.Terms.CommercialUse);
        Assert.Equal(TermPolicyState.Prohibited, vrm0xRecord.Terms.ViolentOrGoreUse);
        Assert.Equal(TermPolicyState.Prohibited, vrm0xRecord.Terms.AdultOrSexualUse);
        Assert.Equal(TermPolicyState.Conditional, vrm0xRecord.Terms.CreditRequired);

        AssetRightsRecord gltfRecord = aggregated.Single(r => r.AssetKey == "sha256:e2e0000000000004");
        Assert.Equal(AssetSourceFormat.Gltf20, gltfRecord.Format);
        Assert.Equal(TermPolicyState.Prohibited, gltfRecord.Terms.Redistribution);
        Assert.Contains("PropStudio", gltfRecord.LicenseSummary ?? string.Empty);
        Assert.Contains(gltfRecord.Notices, n => n.Code == RightsNoticeCodes.UpstreamParseWarning);

        AssetRightsRecord camRecord = aggregated.Single(r => r.AssetKey == "sha256:e2e0000000000005");
        Assert.Equal(RightsAssetKind.Camera, camRecord.AssetKind);
        Assert.Equal("OpeningCamera", camRecord.DisplayName);
        Assert.True(camRecord.ReviewedByUser);

        AssetRightsRecord poseRecord = aggregated.Single(r => r.AssetKey == "sha256:e2e0000000000006");
        Assert.Equal(RightsAssetKind.Pose, poseRecord.AssetKind);
        Assert.Equal("hero.osm", poseRecord.DisplayName);
        Assert.Equal(["PoseAuthor"], poseRecord.Authors);
        Assert.Equal(TermPolicyState.Conditional, poseRecord.Terms.CreditRequired);

        // Public share preflight excludes redistribution-prohibited PMX and VRM 1.0 assets without blocking.
        SharePackagePreflightPlan sharePlan = SharePackageRightsPlanner.CreatePlan(
            aggregated,
            SaveAudienceMode.PublicSharePackage,
            excludedAssetKeys: ["sha256:e2e0000000000001", "sha256:e2e0000000000002"],
            language: CreditLanguage.ZhCn);

        Assert.False(sharePlan.IsBlocking);
        Assert.Equal(4, sharePlan.IncludedAssetKeys.Count);
        Assert.Equal(2, sharePlan.ExcludedAssetKeys.Count);
        Assert.Equal(2, sharePlan.MissingAssetManifest.Count);

        // Export PlainText (ZhCn), Markdown (En & Ja), and JSON archive, verifying observable outputs & zero leaks.
        RightsExportResult plainZh = RightsExportFormatter.ExportCredits(
            aggregated,
            new CreditExportOptions(CreditTextFormat.PlainText, CreditLanguage.ZhCn),
            sharePlan);
        RightsExportResult mdEn = RightsExportFormatter.ExportCredits(
            aggregated,
            new CreditExportOptions(CreditTextFormat.Markdown, CreditLanguage.En),
            sharePlan);
        RightsExportResult mdJa = RightsExportFormatter.ExportCredits(
            aggregated,
            new CreditExportOptions(CreditTextFormat.Markdown, CreditLanguage.Ja),
            sharePlan);
        RightsExportResult archiveJson = RightsExportFormatter.ExportArchiveJson(aggregated, sharePlan, CreditLanguage.En);

        Assert.Contains("HeroModel", plainZh.Content);
        Assert.Contains("AvatarV1", plainZh.Content);
        Assert.Contains("OpenStageV0", plainZh.Content);
        Assert.Contains("OpeningCamera", plainZh.Content);
        Assert.Contains("hero.osm", plainZh.Content);
        Assert.Contains("CrystalProp.gltf", plainZh.Content);
        Assert.Contains("不构成法律意见或使用授权", plainZh.Content);
        Assert.Contains("## Excluded Assets Manifest for Share Package (Sanitized)", mdEn.Content);
        Assert.Contains("法的助言や利用許諾を構成するものではない", mdJa.Content);

        foreach (string exported in new[] { plainZh.Content, mdEn.Content, mdJa.Content, archiveJson.Content })
        {
            Assert.DoesNotContain('\r', exported);
            Assert.False(RightsTextSanitizer.ContainsLocalPathLeak(exported));
            Assert.False(RightsTextSanitizer.ContainsUrlCredentials(exported));
            Assert.DoesNotContain("Alice", exported, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("bob", exported, StringComparison.OrdinalIgnoreCase);
        }

        // Strict JSON archive roundtrip is byte-for-byte identical.
        RightsArchiveDocument parsed = RightsExportFormatter.DeserializeArchiveJson(archiveJson.Content);
        Assert.Equal(6, parsed.Summary.TotalAssets);
        Assert.Equal(1, parsed.Summary.ReviewedByUserCount);
        Assert.NotNull(parsed.SharePackagePlan);
        Assert.Equal(2, parsed.SharePackagePlan.ExcludedAssetKeys.Count);
        string reserialized = RightsExportFormatter.SerializeArchiveJson(parsed).Content;
        Assert.Equal(archiveJson.Content, reserialized);
    }

    private static byte[] BuildSyntheticPmx21Header(string name, string englishName, string comment, string englishComment)
    {
        using var ms = new MemoryStream();
        ms.Write("PMX "u8);
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(buf, 2.1f);
        ms.Write(buf);
        ms.WriteByte(8);
        ms.WriteByte(1); // UTF-8
        ms.Write([0, 1, 1, 1, 1, 1, 1]);

        foreach (string s in new[] { name, englishName, comment, englishComment })
        {
            byte[] bytes = Encoding.UTF8.GetBytes(s);
            BinaryPrimitives.WriteInt32LittleEndian(buf, bytes.Length);
            ms.Write(buf);
            ms.Write(bytes);
        }

        return ms.ToArray();
    }

    private static byte[] BuildSyntheticGlb(string json, int binPayloadLength, out long jsonChunkEndOffset)
    {
        byte[] rawJson = Encoding.UTF8.GetBytes(json);
        int paddedJsonLength = (rawJson.Length + 3) & ~3;
        int paddedBinLength = (binPayloadLength + 3) & ~3;
        uint totalLength = (uint)(12 + 8 + paddedJsonLength + 8 + paddedBinLength);

        using var ms = new MemoryStream((int)totalLength);
        WriteU32(ms, 0x46546C67u);
        WriteU32(ms, 2u);
        WriteU32(ms, totalLength);

        WriteU32(ms, (uint)paddedJsonLength);
        WriteU32(ms, 0x4E4F534Au);
        ms.Write(rawJson);
        for (int i = rawJson.Length; i < paddedJsonLength; i++)
            ms.WriteByte(0x20);
        jsonChunkEndOffset = ms.Position;

        WriteU32(ms, (uint)paddedBinLength);
        WriteU32(ms, 0x004E4942u);
        ms.Write(new byte[paddedBinLength]);
        return ms.ToArray();
    }

    private static byte[] BuildSyntheticCameraVmd(string modelName)
    {
        using var ms = new MemoryStream();
        byte[] sig = new byte[30];
        Encoding.ASCII.GetBytes("Vocaloid Motion Data 0002").CopyTo(sig, 0);
        ms.Write(sig);

        byte[] nameField = new byte[20];
        Encoding.ASCII.GetBytes(modelName).CopyTo(nameField, 0);
        ms.Write(nameField);

        WriteU32(ms, 0); // bones
        WriteU32(ms, 0); // morphs
        WriteU32(ms, 2); // cameras
        ms.Write(new byte[2 * 61]);
        WriteU32(ms, 0); // lights
        WriteU32(ms, 0); // shadows
        WriteU32(ms, 0); // ik
        return ms.ToArray();
    }

    private static void WriteU32(Stream stream, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
        stream.Write(buf);
    }
}
