// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Yukiori.Application.Assets;
using Yukiori.Core;
using Yukiori.Formats;
using Xunit;

namespace Yukiori.Application.Tests;

public sealed class AssetRelocationPlannerTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly string root = Path.Combine(Path.GetTempPath(), "p4d-relocation-tests-" + Guid.NewGuid().ToString("N"));

    public AssetRelocationPlannerTests()
    {
        Directory.CreateDirectory(root);
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }

    private string PathAt(string relative) => Path.GetFullPath(Path.Combine(root, relative));

    private string WriteBytes(string relative, byte[] content)
    {
        string path = PathAt(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        return path;
    }

    private static AssetFingerprintRecord IndependentSha256(byte[] content)
        => AssetFingerprintRecord.FromSha256(content.LongLength, Convert.ToHexStringLower(SHA256.HashData(content)));

    /// <summary>Builds a genuine parseable PMX 2.0 model. Changing modelName (same UTF-16 code-unit count) or vertexOffsetX produces another valid PMX of identical byte length.</summary>
    private static byte[] BuildSyntheticPmx(string modelName, float vertexOffsetX)
    {
        var pmd = new PmdModel(
            modelName,
            [
                new(new Vector3(0f + vertexOffsetX, 0f, 0f), Vector3.UnitZ, Vector2.Zero, 0, 0, 1),
                new(new Vector3(1f + vertexOffsetX, 0f, 0f), Vector3.UnitZ, Vector2.Zero, 0, 0, 1),
                new(new Vector3(0f + vertexOffsetX, 1f, 0f), Vector3.UnitZ, Vector2.Zero, 0, 0, 1),
            ],
            [0, 1, 2],
            [new(Vector4.One, Vector3.Zero, new Vector3(0.3f), 4, string.Empty, 0, 3)],
            [new("root", -1, Vector3.Zero)],
            0);
        PmxModel model = PmdPmxAdapter.Convert(pmd);
        return PmxWriter.ToBytes(model);
    }

    private static ExternalAssetBinding BindingFor(
        string id,
        ExternalAssetKind kind,
        string sourcePath,
        byte[] content,
        string? logicalName = null,
        bool allowLocalModification = false)
        => new()
        {
            AssetId = StableAssetId.Parse(id),
            Kind = kind,
            SourcePath = sourcePath,
            ExpectedFingerprint = IndependentSha256(content),
            LogicalName = logicalName,
            ExpectedFileName = Path.GetFileName(sourcePath.Replace('\\', '/')),
            AllowLocalModification = allowLocalModification,
        };

    [Fact]
    public void ManifestJsonRoundTripPreservesAllFieldsAndUnicodeNames()
    {
        byte[] modelBytes = BuildSyntheticPmx("ActorA", 0f);
        byte[] motionBytes = Encoding.UTF8.GetBytes("synthetic-vmd-payload-v1");
        var recorded = new DateTimeOffset(2026, 12, 17, 1, 2, 3, TimeSpan.Zero);

        var original = ExternalAssetManifest.Create(
        [
            new ExternalAssetBinding
            {
                AssetId = StableAssetId.Parse("actor:hero-01"),
                Kind = ExternalAssetKind.Model,
                SourcePath = "models/中文角色/初音テスト.pmx",
                ExpectedFingerprint = IndependentSha256(modelBytes),
                LogicalName = "主演角色A",
                ExpectedFileName = "初音テスト.pmx",
                RecordedWriteUtc = recorded,
                AllowLocalModification = false,
            },
            new ExternalAssetBinding
            {
                AssetId = StableAssetId.Parse("motion:dance-01"),
                Kind = ExternalAssetKind.Motion,
                SourcePath = "motions/dance.vmd",
                ExpectedFingerprint = IndependentSha256(motionBytes),
                LogicalName = "舞蹈轨道",
                ExpectedFileName = "dance.vmd",
                AllowLocalModification = true,
            },
        ]);

        byte[] utf8 = original.ToJsonUtf8Bytes();
        ExternalAssetManifest reloaded = ExternalAssetManifest.FromJsonUtf8Bytes(utf8);

        Assert.Equal(ExternalAssetManifest.FormatId, reloaded.Format);
        Assert.Equal(ExternalAssetManifest.CurrentSchemaVersion, reloaded.SchemaVersion);
        Assert.Equal(2, reloaded.Bindings.Count);
        Assert.Equal(original.Bindings[0], reloaded.Bindings[0]);
        Assert.Equal(original.Bindings[1], reloaded.Bindings[1]);
        Assert.True(reloaded.TryGetBinding(StableAssetId.Parse("actor:hero-01"), out var found));
        Assert.Equal("初音テスト.pmx", found.EffectiveFileName);
    }

    [Fact]
    public void ManifestStrictDeserializationRejectsMalformedUnknownDuplicateAndInvalidPayloads()
    {
        string validHash = new('a', 64);
        string validJson = $$"""
            {
              "format": "yukiori-external-asset-manifest",
              "schemaVersion": 1,
              "bindings": [
                {
                  "assetId": "asset-1",
                  "kind": "Model",
                  "sourcePath": "models/a.pmx",
                  "expectedFingerprint": {
                    "algorithm": "SHA-256",
                    "length": 128,
                    "sha256": "{{validHash}}"
                  }
                }
              ]
            }
            """;

        // Sanity check valid JSON passes.
        var parsed = ExternalAssetManifest.FromJson(validJson);
        Assert.Single(parsed.Bindings);

        // Unknown top-level property.
        string unknownField = validJson.Replace("\"schemaVersion\": 1,", "\"schemaVersion\": 1, \"unexpected\": true,");
        Assert.Throws<InvalidDataException>(() => ExternalAssetManifest.FromJson(unknownField));

        // Duplicate top-level property.
        string duplicateTop = validJson.Replace("\"schemaVersion\": 1,", "\"schemaVersion\": 1, \"schemaVersion\": 1,");
        Assert.Throws<InvalidDataException>(() => ExternalAssetManifest.FromJson(duplicateTop));

        // Duplicate nested property inside expectedFingerprint.
        string duplicateNested = validJson.Replace("\"length\": 128,", "\"length\": 128, \"length\": 256,");
        Assert.Throws<InvalidDataException>(() => ExternalAssetManifest.FromJson(duplicateNested));

        // Missing required length property.
        string missingLength = validJson.Replace("\"length\": 128,", string.Empty);
        Assert.Throws<InvalidDataException>(() => ExternalAssetManifest.FromJson(missingLength));

        // Integer enum instead of strict enum string.
        string integerEnum = validJson.Replace("\"kind\": \"Model\"", "\"kind\": 0");
        Assert.Throws<InvalidDataException>(() => ExternalAssetManifest.FromJson(integerEnum));

        // Uppercase SHA-256 hex rejected.
        string uppercaseHash = validJson.Replace(validHash, new string('A', 64));
        Assert.Throws<InvalidDataException>(() => ExternalAssetManifest.FromJson(uppercaseHash));

        // Wrong algorithm rejected.
        string wrongAlgorithm = validJson.Replace("\"SHA-256\"", "\"SHA-1\"");
        Assert.Throws<InvalidDataException>(() => ExternalAssetManifest.FromJson(wrongAlgorithm));

        // Negative length rejected.
        string negativeLength = validJson.Replace("\"length\": 128", "\"length\": -1");
        Assert.Throws<InvalidDataException>(() => ExternalAssetManifest.FromJson(negativeLength));

        // Unsupported schema version rejected.
        string wrongVersion = validJson.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 99");
        Assert.Throws<InvalidDataException>(() => ExternalAssetManifest.FromJson(wrongVersion));

        // Duplicate StableAssetId across bindings rejected.
        string duplicateAssetId = $$"""
            {
              "format": "yukiori-external-asset-manifest",
              "schemaVersion": 1,
              "bindings": [
                {
                  "assetId": "dup-id",
                  "kind": "Model",
                  "sourcePath": "a.pmx",
                  "expectedFingerprint": { "algorithm": "SHA-256", "length": 10, "sha256": "{{validHash}}" }
                },
                {
                  "assetId": "dup-id",
                  "kind": "Model",
                  "sourcePath": "b.pmx",
                  "expectedFingerprint": { "algorithm": "SHA-256", "length": 10, "sha256": "{{validHash}}" }
                }
              ]
            }
            """;
        Assert.Throws<InvalidDataException>(() => ExternalAssetManifest.FromJson(duplicateAssetId));

        // Empty payload rejected.
        Assert.Throws<InvalidDataException>(() => ExternalAssetManifest.FromJsonUtf8Bytes(ReadOnlySpan<byte>.Empty));

        // Invalid StableAssetId characters rejected.
        Assert.Throws<ArgumentException>(() => StableAssetId.Parse("../escape"));
        Assert.Throws<ArgumentException>(() => StableAssetId.Parse("has space"));
        Assert.Throws<ArgumentException>(() => StableAssetId.Parse(new string('x', StableAssetId.MaxLength + 1)));
    }

    [Fact]
    public void SameNameSameLengthValidWrongPmxIsClassifiedSubstitutedMismatchAndBlockedBeforeModelLoader()
    {
        byte[] originalPmx = BuildSyntheticPmx("Char01", 0.0f);
        byte[] wrongValidPmx = BuildSyntheticPmx("Char02", 5.0f);

        // Verify both synthetic PMX files have exact same byte length and both are legitimately parseable by PmxReader.
        Assert.Equal(originalPmx.Length, wrongValidPmx.Length);
        Assert.NotEqual(IndependentSha256(originalPmx), IndependentSha256(wrongValidPmx));
        using (var ms1 = new MemoryStream(originalPmx)) Assert.Equal("Char01", PmxReader.Read(ms1).Name);
        using (var ms2 = new MemoryStream(wrongValidPmx)) Assert.Equal("Char02", PmxReader.Read(ms2).Name);

        string modelPath = WriteBytes("project/models/character.pmx", originalPmx);
        var binding = BindingFor("actor-primary", ExternalAssetKind.Model, "models/character.pmx", originalPmx, "Hero");

        int hashCalls = 0;
        var detector = new AssetChangeDetector((stream, ct) =>
        {
            hashCalls++;
            return AssetChangeDetector.ComputeStreamingSha256(stream, ct);
        });

        // Baseline: authentic file is Unchanged and guarded loader runs once.
        int loaderCalls = 0;
        PmxModel loadedOriginal = detector.ExecuteGuardedLoad(
            binding,
            verifiedPath =>
            {
                loaderCalls++;
                using var fs = File.OpenRead(verifiedPath);
                return PmxReader.Read(fs);
            },
            baseDirectory: PathAt("project"),
            cancellationToken: Token);
        Assert.Equal(1, loaderCalls);
        Assert.Equal(1, hashCalls);
        Assert.Equal("Char01", loadedOriginal.Name);

        // Substitute with same-name, same-length legitimate wrong PMX (4E-03/04 scenario).
        File.WriteAllBytes(modelPath, wrongValidPmx);

        AssetChangeDetectionResult detection = detector.Detect(binding, PathAt("project"), Token);
        Assert.Equal(AssetChangeState.SubstitutedMismatch, detection.State);
        Assert.False(detection.CanLoadDirectly);
        Assert.True(detection.IsSameLengthHashMismatch);
        Assert.Equal(IndependentSha256(wrongValidPmx), detection.ObservedFingerprint);

        // Guarded loader MUST intercept BEFORE invoking model loader callback (callback count stays 0).
        int blockedLoaderCalls = 0;
        var error = Assert.Throws<ExternalAssetVerificationException>(() =>
            detector.ExecuteGuardedLoad(
                binding,
                verifiedPath =>
                {
                    blockedLoaderCalls++;
                    using var fs = File.OpenRead(verifiedPath);
                    return PmxReader.Read(fs);
                },
                baseDirectory: PathAt("project"),
                cancellationToken: Token));

        Assert.Equal(0, blockedLoaderCalls);
        Assert.Equal(AssetChangeState.SubstitutedMismatch, error.State);
        Assert.Equal(binding.AssetId, error.AssetId);
    }

    [Fact]
    public void DetectorDistinguishesAllFourStatesAndSupportsOptInSemanticEquivalence()
    {
        byte[] unchangedBytes = Encoding.UTF8.GetBytes("unchanged-asset-v1");
        byte[] editableBytes = Encoding.UTF8.GetBytes("editable-asset-v1");
        byte[] editedDifferentLength = Encoding.UTF8.GetBytes("editable-asset-v2-extended");
        byte[] editedSameLength = Encoding.UTF8.GetBytes("editable-asset-vX");
        byte[] missingBytes = Encoding.UTF8.GetBytes("missing-asset-v1");

        WriteBytes("work/unchanged.bin", unchangedBytes);
        string editablePath = WriteBytes("work/editable.bin", editableBytes);
        // Do not write missing.bin.

        var manifest = ExternalAssetManifest.Create(
        [
            BindingFor("id-unchanged", ExternalAssetKind.Texture, "unchanged.bin", unchangedBytes),
            BindingFor("id-editable", ExternalAssetKind.Texture, "editable.bin", editableBytes, allowLocalModification: true),
            BindingFor("id-missing", ExternalAssetKind.Texture, "missing.bin", missingBytes),
        ]);

        // Modify editable.bin with a different byte length -> LocallyModified.
        File.WriteAllBytes(editablePath, editedDifferentLength);

        var detector = new AssetChangeDetector();
        AssetChangeReport report = detector.DetectAll(manifest, PathAt("work"), Token);

        Assert.Equal(1, report.UnchangedCount);
        Assert.Equal(1, report.LocallyModifiedCount);
        Assert.Equal(1, report.MissingCount);
        Assert.Equal(0, report.SubstitutedMismatchCount);
        Assert.True(report.HasBlockingIssues);

        // LocallyModified is blocked by default on guarded load, allowed only when caller opts in.
        int blockedCount = 0;
        Assert.Throws<ExternalAssetVerificationException>(() =>
            detector.ExecuteGuardedLoad(manifest.Bindings[1], _ => ++blockedCount, PathAt("work"), allowLocallyModified: false, Token));
        Assert.Equal(0, blockedCount);
        int allowedCount = detector.ExecuteGuardedLoad(manifest.Bindings[1], _ => 42, PathAt("work"), allowLocallyModified: true, Token);
        Assert.Equal(42, allowedCount);

        // Same-length change on AllowLocalModification without confirming identity probe -> SubstitutedMismatch.
        File.WriteAllBytes(editablePath, editedSameLength);
        Assert.Equal(AssetChangeState.SubstitutedMismatch, detector.Detect(manifest.Bindings[1], PathAt("work"), Token).State);

        // With explicit IdentityProbe confirming SameAssetIdentity -> LocallyModified; SubstitutedAsset -> SubstitutedMismatch.
        var confirmedDetector = new AssetChangeDetector(options: new AssetChangeDetectionOptions
        {
            IdentityProbe = (_, _, _, _) => AssetIdentityProbeOutcome.SameAssetIdentity,
        });
        Assert.Equal(AssetChangeState.LocallyModified, confirmedDetector.Detect(manifest.Bindings[1], PathAt("work"), Token).State);

        var rejectedDetector = new AssetChangeDetector(options: new AssetChangeDetectionOptions
        {
            IdentityProbe = (_, _, _, _) => AssetIdentityProbeOutcome.SubstitutedAsset,
        });
        Assert.Equal(AssetChangeState.SubstitutedMismatch, rejectedDetector.Detect(manifest.Bindings[1], PathAt("work"), Token).State);

        // Opt-in semantic equivalence (e.g., CRLF vs LF text pose file) does not produce false-positive mismatch.
        byte[] lfText = Encoding.UTF8.GetBytes("Vocaloid Pose Data file\nBone0\n");
        byte[] crlfText = Encoding.UTF8.GetBytes("Vocaloid Pose Data file\r\nBone0\r\n");
        string posePath = WriteBytes("work/pose.vpd", crlfText);
        var poseBinding = BindingFor("id-pose", ExternalAssetKind.Pose, "pose.vpd", lfText);
        var semanticDetector = new AssetChangeDetector(options: new AssetChangeDetectionOptions
        {
            SemanticEquivalenceCheck = (_, path, _, _) =>
                File.ReadAllText(path, Encoding.UTF8).Replace("\r\n", "\n", StringComparison.Ordinal) == Encoding.UTF8.GetString(lfText),
        });
        AssetChangeDetectionResult semanticResult = semanticDetector.Detect(poseBinding, PathAt("work"), Token);
        Assert.Equal(AssetChangeState.Unchanged, semanticResult.State);
        Assert.True(semanticResult.IsSemanticallyEquivalent);
        Assert.True(semanticResult.CanLoadDirectly);
        Assert.Equal(posePath, semanticResult.ResolvedPath);
    }

    [Fact]
    public void MovedDirectoryRelocatesByStableAssetIdAndSha256AfterExplicitConfirmation()
    {
        byte[] actorABytes = BuildSyntheticPmx("RoleA1", 0.0f);
        byte[] actorBBytes = BuildSyntheticPmx("RoleB2", 2.5f);
        byte[] wrongSameNameBytes = BuildSyntheticPmx("Wrong9", 9.0f);
        Assert.Equal(actorABytes.Length, wrongSameNameBytes.Length);

        string originalA = WriteBytes("old-root/charA/主役.pmx", actorABytes);
        string originalB = WriteBytes("old-root/charB/sub.pmx", actorBBytes);

        var manifest = ExternalAssetManifest.Create(
        [
            BindingFor("actor-a", ExternalAssetKind.Model, originalA, actorABytes, "主役A"),
            BindingFor("actor-b", ExternalAssetKind.Model, originalB, actorBBytes, "配角B"),
        ]);

        // Move files into a new migrated library directory (actor-a even renamed, plus a decoy same-name wrong file).
        File.Delete(originalA);
        File.Delete(originalB);
        string movedA = WriteBytes("migrated-lib/pack-v2/主役_renamed.pmx", actorABytes);
        string movedB = WriteBytes("migrated-lib/pack-v2/sub.pmx", actorBBytes);
        string decoyA = WriteBytes("migrated-lib/decoy/主役.pmx", wrongSameNameBytes);

        int streamHashInvocations = 0;
        var planner = new AssetRelocationPlanner((stream, ct) =>
        {
            streamHashInvocations++;
            return AssetChangeDetector.ComputeStreamingSha256(stream, ct);
        });

        AssetRelocationPlan plan = planner.CreatePlan(
            manifest,
            new AssetRelocationScanOptions { SearchRoots = [PathAt("migrated-lib")] },
            baseDirectory: PathAt("project"),
            cancellationToken: Token);

        // Planning MUST be read-only and never silently rebind original manifest.
        Assert.Equal(originalA, manifest.FindById(StableAssetId.Parse("actor-a"))!.SourcePath);
        Assert.Equal(originalB, manifest.FindById(StableAssetId.Parse("actor-b"))!.SourcePath);

        Assert.Equal(2, plan.ProposedCount);
        Assert.Equal(0, plan.AmbiguousCount);
        Assert.Equal(0, plan.ContestedCount);

        var entryA = plan.FindEntry(StableAssetId.Parse("actor-a"))!;
        Assert.Equal(AssetRelocationEntryStatus.Proposed, entryA.Status);
        Assert.Equal(movedA, entryA.ProposedPath);
        Assert.Contains(decoyA, entryA.RejectedSameNameCandidates);

        var entryB = plan.FindEntry(StableAssetId.Parse("actor-b"))!;
        Assert.Equal(AssetRelocationEntryStatus.Proposed, entryB.Status);
        Assert.Equal(movedB, entryB.ProposedPath);

        // Silent commit without ExplicitUserConfirmation is strictly prohibited.
        var unconfirmed = new AssetRelocationConfirmation(
            plan.PlanId,
            [new AssetRelocationDecision(entryA.AssetId, movedA, ConfirmedByUser: true)],
            ExplicitUserConfirmation: false);
        AssetRelocationCommitResult denied = planner.Commit(plan, unconfirmed, cancellationToken: Token);
        Assert.False(denied.Committed);
        Assert.Equal(AssetRelocationCommitFailureReason.NotExplicitlyConfirmed, denied.FailureReason);
        Assert.Same(manifest, denied.ResultingManifest);

        // Explicit user confirmation commits both assets after re-verifying SHA-256.
        int hashesBeforeCommit = streamHashInvocations;
        var confirmation = AssetRelocationConfirmation.ConfirmProposed(plan, [entryA.AssetId, entryB.AssetId]);
        AssetRelocationCommitResult committed = planner.Commit(plan, confirmation, cancellationToken: Token);

        Assert.True(committed.Committed);
        Assert.Equal(AssetRelocationCommitFailureReason.None, committed.FailureReason);
        Assert.Equal(2, committed.AppliedAssetIds.Count);
        Assert.True(streamHashInvocations >= hashesBeforeCommit + 2, "Commit must re-hash every confirmed target to guard against TOCTOU.");

        // Reload manifest through strict JSON roundtrip and verify all assets are Unchanged.
        var reloaded = ExternalAssetManifest.FromJson(committed.ResultingManifest.ToJson());
        AssetChangeReport postReport = planner.Detector.DetectAll(reloaded, PathAt("project"), Token);
        Assert.False(postReport.HasBlockingIssues);
        Assert.Equal(2, postReport.UnchangedCount);
    }

    [Fact]
    public void MultipleMissingIdsCompetingForSingleCandidateAreMarkedContestedWithNoProposal()
    {
        byte[] sharedModel = BuildSyntheticPmx("Twin01", 0.0f);
        string oldPath1 = PathAt("missing/slot1/twin.pmx");
        string oldPath2 = PathAt("missing/slot2/twin.pmx");
        string singleCandidate = WriteBytes("search/twin_copy.pmx", sharedModel);

        var id1 = StableAssetId.Parse("actor-twin-1");
        var id2 = StableAssetId.Parse("actor-twin-2");
        var manifest = ExternalAssetManifest.Create(
        [
            BindingFor("actor-twin-1", ExternalAssetKind.Model, oldPath1, sharedModel, "Twin1"),
            BindingFor("actor-twin-2", ExternalAssetKind.Model, oldPath2, sharedModel, "Twin2"),
        ]);

        var planner = new AssetRelocationPlanner();
        AssetRelocationPlan plan = planner.CreatePlan(
            manifest,
            new AssetRelocationScanOptions { SearchRoots = [PathAt("search")] },
            cancellationToken: Token);

        Assert.Equal(2, plan.ContestedCount);
        Assert.Equal(0, plan.ProposedCount);

        var entry1 = plan.FindEntry(id1)!;
        var entry2 = plan.FindEntry(id2)!;
        Assert.Equal(AssetRelocationEntryStatus.Contested, entry1.Status);
        Assert.Equal(AssetRelocationEntryStatus.Contested, entry2.Status);
        Assert.Null(entry1.ProposedPath);
        Assert.Null(entry2.ProposedPath);
        Assert.Equal([singleCandidate], entry1.CandidatePaths);
        Assert.Equal([id2], entry1.ContendingAssetIds);
        Assert.Equal([id1], entry2.ContendingAssetIds);

        // ConfirmProposed MUST refuse contested entries.
        Assert.Throws<InvalidOperationException>(() => AssetRelocationConfirmation.ConfirmProposed(plan, [id1]));

        // Even manual commit trying to bind both IDs to the single file is rejected by default (TargetContested).
        var contestedCommit = AssetRelocationConfirmation.ConfirmManualDecisions(
            plan.PlanId,
            [
                new AssetRelocationDecision(id1, singleCandidate, ConfirmedByUser: true),
                new AssetRelocationDecision(id2, singleCandidate, ConfirmedByUser: true),
            ]);
        AssetRelocationCommitResult result = planner.Commit(plan, contestedCommit, cancellationToken: Token);
        Assert.False(result.Committed);
        Assert.Equal(AssetRelocationCommitFailureReason.TargetContested, result.FailureReason);
        Assert.Empty(result.AppliedAssetIds);
        Assert.Same(manifest, result.ResultingManifest);
    }

    [Fact]
    public void AmbiguousDuplicateCandidatesRequireExplicitManualDisambiguation()
    {
        byte[] modelBytes = BuildSyntheticPmx("DupMdl", 1.0f);
        string copyOne = WriteBytes("library/copy1/model.pmx", modelBytes);
        string copyTwo = WriteBytes("library/copy2/model.pmx", modelBytes);

        var assetId = StableAssetId.Parse("actor-ambiguous");
        var manifest = ExternalAssetManifest.Create(
        [
            BindingFor("actor-ambiguous", ExternalAssetKind.Model, PathAt("gone/model.pmx"), modelBytes),
        ]);

        var planner = new AssetRelocationPlanner();
        AssetRelocationPlan plan = planner.CreatePlan(
            manifest,
            new AssetRelocationScanOptions { SearchRoots = [PathAt("library")] },
            cancellationToken: Token);

        Assert.Equal(1, plan.AmbiguousCount);
        Assert.Equal(0, plan.ProposedCount);
        var entry = plan.FindEntry(assetId)!;
        Assert.Equal(AssetRelocationEntryStatus.Ambiguous, entry.Status);
        Assert.Null(entry.ProposedPath);
        Assert.Equal(new[] { copyOne, copyTwo }.OrderBy(p => p, StringComparer.OrdinalIgnoreCase), entry.CandidatePaths);

        // ConfirmProposed refuses ambiguous entries.
        Assert.Throws<InvalidOperationException>(() => AssetRelocationConfirmation.ConfirmProposed(plan, [assetId]));

        // Explicit manual choice of copyTwo succeeds after SHA-256 verification.
        var manual = AssetRelocationConfirmation.ConfirmManualDecisions(
            plan.PlanId,
            [new AssetRelocationDecision(assetId, copyTwo, ConfirmedByUser: true)]);
        AssetRelocationCommitResult commit = planner.Commit(plan, manual, cancellationToken: Token);
        Assert.True(commit.Committed);
        Assert.Equal(copyTwo, commit.ResultingManifest.FindById(assetId)!.SourcePath);
    }

    [Fact]
    public void TargetReplacedBetweenConfirmationAndCommitAbortsAtomicallyAndPreservesOldManifest()
    {
        byte[] goodA = BuildSyntheticPmx("GoodA1", 0.0f);
        byte[] goodB = BuildSyntheticPmx("GoodB2", 3.0f);
        byte[] tamperedSameLengthB = BuildSyntheticPmx("EvilB2", 9.0f);
        Assert.Equal(goodB.Length, tamperedSameLengthB.Length);

        string oldA = PathAt("old/a.pmx");
        string oldB = PathAt("old/b.pmx");
        string relocatedA = WriteBytes("new-root/a.pmx", goodA);
        string relocatedB = WriteBytes("new-root/b.pmx", goodB);

        var idA = StableAssetId.Parse("asset-a");
        var idB = StableAssetId.Parse("asset-b");
        var manifest = ExternalAssetManifest.Create(
        [
            BindingFor("asset-a", ExternalAssetKind.Model, oldA, goodA),
            BindingFor("asset-b", ExternalAssetKind.Model, oldB, goodB),
        ]);

        var planner = new AssetRelocationPlanner();
        AssetRelocationPlan plan = planner.CreatePlan(
            manifest,
            new AssetRelocationScanOptions { SearchRoots = [PathAt("new-root")] },
            cancellationToken: Token);

        Assert.Equal(2, plan.ProposedCount);
        var confirmation = AssetRelocationConfirmation.ConfirmProposed(plan, [idA, idB]);

        // TOCTOU attack: after user confirmed, swap relocatedB with same-name same-length valid wrong PMX!
        File.WriteAllBytes(relocatedB, tamperedSameLengthB);

        AssetRelocationCommitResult result = planner.Commit(plan, confirmation, cancellationToken: Token);

        Assert.False(result.Committed);
        Assert.Equal(AssetRelocationCommitFailureReason.ToctouFingerprintMismatch, result.FailureReason);
        Assert.Empty(result.AppliedAssetIds);
        Assert.Single(result.Failures);
        Assert.Equal(idB, result.Failures[0].AssetId);
        Assert.Equal(IndependentSha256(goodB), result.Failures[0].ExpectedFingerprint);
        Assert.Equal(IndependentSha256(tamperedSameLengthB), result.Failures[0].ReverifiedFingerprint);

        // Atomic rollback: NEITHER asset-a NOR asset-b was modified; old manifest is preserved intact.
        Assert.Same(manifest, result.ResultingManifest);
        Assert.Equal(oldA, result.ResultingManifest.FindById(idA)!.SourcePath);
        Assert.Equal(oldB, result.ResultingManifest.FindById(idB)!.SourcePath);

        // Also test target disappearing between confirmation and commit.
        File.WriteAllBytes(relocatedB, goodB);
        File.Delete(relocatedA);
        AssetRelocationCommitResult missingResult = planner.Commit(plan, confirmation, cancellationToken: Token);
        Assert.False(missingResult.Committed);
        Assert.Equal(AssetRelocationCommitFailureReason.TargetMissing, missingResult.FailureReason);
        Assert.Same(manifest, missingResult.ResultingManifest);
    }

    [Fact]
    public void ControlledScanNeverSearchesOutsideConfiguredRootsAndRecoversFromSubstitutedOriginal()
    {
        byte[] authenticPmx = BuildSyntheticPmx("Real01", 0.0f);
        byte[] decoyPmx = BuildSyntheticPmx("Fake01", 7.0f);
        Assert.Equal(authenticPmx.Length, decoyPmx.Length);

        // Original bound path was silently overwritten by same-name same-length wrong PMX.
        string boundPath = WriteBytes("project/models/hero.pmx", decoyPmx);
        // Authentic file sits outside search root first.
        string outsidePath = WriteBytes("unscoped-folder/hero.pmx", authenticPmx);

        var id = StableAssetId.Parse("hero-main");
        var manifest = ExternalAssetManifest.Create(
        [
            BindingFor("hero-main", ExternalAssetKind.Model, "models/hero.pmx", authenticPmx),
        ]);

        var planner = new AssetRelocationPlanner();

        // Controlled scan over an unrelated root must NOT discover unscoped-folder.
        Directory.CreateDirectory(PathAt("approved-root"));
        AssetRelocationPlan unscopedPlan = planner.CreatePlan(
            manifest,
            new AssetRelocationScanOptions { SearchRoots = [PathAt("approved-root")] },
            baseDirectory: PathAt("project"),
            cancellationToken: Token);

        var unscopedEntry = unscopedPlan.FindEntry(id)!;
        Assert.Equal(AssetChangeState.SubstitutedMismatch, unscopedEntry.InitialState);
        Assert.Equal(AssetRelocationEntryStatus.NotFound, unscopedEntry.Status);
        Assert.Null(unscopedEntry.ProposedPath);

        // Now move authentic file into approved-root -> planner recovers from SubstitutedMismatch via SHA-256.
        string approvedCopy = WriteBytes("approved-root/restored/hero.pmx", authenticPmx);
        File.Delete(outsidePath);

        AssetRelocationPlan recoveryPlan = planner.CreatePlan(
            manifest,
            new AssetRelocationScanOptions { SearchRoots = [PathAt("approved-root")] },
            baseDirectory: PathAt("project"),
            cancellationToken: Token);

        var recoveryEntry = recoveryPlan.FindEntry(id)!;
        Assert.Equal(AssetChangeState.SubstitutedMismatch, recoveryEntry.InitialState);
        Assert.Equal(AssetRelocationEntryStatus.Proposed, recoveryEntry.Status);
        Assert.Equal(approvedCopy, recoveryEntry.ProposedPath);

        var confirm = AssetRelocationConfirmation.ConfirmProposed(recoveryPlan, [id]);
        AssetRelocationCommitResult committed = planner.Commit(recoveryPlan, confirm, cancellationToken: Token);
        Assert.True(committed.Committed);
        Assert.Equal(approvedCopy, committed.ResultingManifest.FindById(id)!.SourcePath);
        Assert.NotEqual(boundPath, committed.ResultingManifest.FindById(id)!.SourcePath);
        Assert.Equal(AssetChangeState.Unchanged, planner.Detector.Detect(committed.ResultingManifest.FindById(id)!, PathAt("project"), Token).State);
    }

    [Fact]
    public void CommitRejectsPlanMismatchUnconfirmedDecisionAndDuplicateAssetDecision()
    {
        byte[] content = BuildSyntheticPmx("Edge01", 0.0f);
        string target = WriteBytes("found/edge.pmx", content);
        var id = StableAssetId.Parse("edge-asset");
        var manifest = ExternalAssetManifest.Create(
        [
            BindingFor("edge-asset", ExternalAssetKind.Model, PathAt("gone/edge.pmx"), content),
        ]);

        var planner = new AssetRelocationPlanner();
        AssetRelocationPlan plan = planner.CreatePlan(
            manifest,
            new AssetRelocationScanOptions { SearchRoots = [PathAt("found")] },
            cancellationToken: Token);

        // Wrong PlanId.
        var wrongPlan = new AssetRelocationConfirmation(
            Guid.NewGuid(),
            [new AssetRelocationDecision(id, target, ConfirmedByUser: true)],
            ExplicitUserConfirmation: true);
        Assert.Equal(AssetRelocationCommitFailureReason.PlanMismatch, planner.Commit(plan, wrongPlan, cancellationToken: Token).FailureReason);

        // Decision ConfirmedByUser == false.
        var unconfirmedDecision = new AssetRelocationConfirmation(
            plan.PlanId,
            [new AssetRelocationDecision(id, target, ConfirmedByUser: false)],
            ExplicitUserConfirmation: true);
        Assert.Equal(AssetRelocationCommitFailureReason.NotExplicitlyConfirmed, planner.Commit(plan, unconfirmedDecision, cancellationToken: Token).FailureReason);

        // Empty decisions.
        var emptyDecisions = new AssetRelocationConfirmation(
            plan.PlanId,
            Array.Empty<AssetRelocationDecision>(),
            ExplicitUserConfirmation: true);
        Assert.Equal(AssetRelocationCommitFailureReason.EmptyDecisions, planner.Commit(plan, emptyDecisions, cancellationToken: Token).FailureReason);

        // Duplicate decisions for same asset.
        var duplicateDecisions = new AssetRelocationConfirmation(
            plan.PlanId,
            [
                new AssetRelocationDecision(id, target, ConfirmedByUser: true),
                new AssetRelocationDecision(id, target, ConfirmedByUser: true),
            ],
            ExplicitUserConfirmation: true);
        Assert.Equal(AssetRelocationCommitFailureReason.InvalidDecision, planner.Commit(plan, duplicateDecisions, cancellationToken: Token).FailureReason);
    }

    [Fact]
    public void MultiChunkStreamingHashBudgetExtensionFilterRelativePathAndOccupiedContentionBehaveStrictly()
    {
        // Multi-chunk (>64 KiB) streaming hash matches independent SHA256.HashData exactly.
        byte[] largePayload = new byte[200 * 1024 + 37];
        for (int i = 0; i < largePayload.Length; i++)
            largePayload[i] = (byte)((i * 31 + 17) & 0xFF);
        string largePath = WriteBytes("project/assets/large.pmx", largePayload);
        var defaultDetector = new AssetChangeDetector();
        Assert.Equal(IndependentSha256(largePayload), defaultDetector.ComputeFileFingerprint(largePath, Token));

        // MaxFileBytes budget rejects oversized inputs cleanly.
        var tinyBudgetDetector = new AssetChangeDetector(options: new AssetChangeDetectionOptions { MaxFileBytes = 1024 });
        Assert.Throws<InvalidDataException>(() => tinyBudgetDetector.ComputeFileFingerprint(largePath, Token));

        // Relative path storage when relocated target is under BaseDirectory + extension filtering.
        byte[] motionPayload = Encoding.UTF8.GetBytes("synthetic-vmd-relocated-01");
        WriteBytes("project/migrated/dance.txt", motionPayload);
        string relocatedVmd = WriteBytes("project/migrated/dance.vmd", motionPayload);
        var motionId = StableAssetId.Parse("motion-main");
        var motionManifest = ExternalAssetManifest.Create(
        [
            BindingFor("motion-main", ExternalAssetKind.Motion, "old/dance.vmd", motionPayload),
        ]);

        var planner = new AssetRelocationPlanner();
        AssetRelocationPlan filteredPlan = planner.CreatePlan(
            motionManifest,
            new AssetRelocationScanOptions
            {
                SearchRoots = [PathAt("project/migrated")],
                AllowedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".vmd" },
            },
            baseDirectory: PathAt("project"),
            cancellationToken: Token);

        var motionEntry = filteredPlan.FindEntry(motionId)!;
        Assert.Equal(AssetRelocationEntryStatus.Proposed, motionEntry.Status);
        Assert.Equal(relocatedVmd, motionEntry.ProposedPath);

        AssetRelocationCommitResult relativeCommit = planner.Commit(
            filteredPlan,
            AssetRelocationConfirmation.ConfirmProposed(filteredPlan, [motionId]),
            new AssetRelocationCommitOptions { StoreRelativePathsWhenUnderBaseDirectory = true },
            Token);
        Assert.True(relativeCommit.Committed);
        Assert.Equal("migrated/dance.vmd", relativeCommit.ResultingManifest.FindById(motionId)!.SourcePath);

        // Candidate already occupied by an AlreadyValid binding is marked Contested for a missing twin binding.
        byte[] sharedBytes = BuildSyntheticPmx("Live01", 0.0f);
        string livePath = WriteBytes("shared-lib/live.pmx", sharedBytes);
        var liveId = StableAssetId.Parse("actor-live");
        var missingTwinId = StableAssetId.Parse("actor-missing-twin");
        var occupiedManifest = ExternalAssetManifest.Create(
        [
            BindingFor("actor-live", ExternalAssetKind.Model, livePath, sharedBytes),
            BindingFor("actor-missing-twin", ExternalAssetKind.Model, PathAt("gone/twin.pmx"), sharedBytes),
        ]);

        AssetRelocationPlan occupiedPlan = planner.CreatePlan(
            occupiedManifest,
            new AssetRelocationScanOptions { SearchRoots = [PathAt("shared-lib")] },
            cancellationToken: Token);
        Assert.Equal(AssetRelocationEntryStatus.AlreadyValid, occupiedPlan.FindEntry(liveId)!.Status);
        var missingTwinEntry = occupiedPlan.FindEntry(missingTwinId)!;
        Assert.Equal(AssetRelocationEntryStatus.Contested, missingTwinEntry.Status);
        Assert.Null(missingTwinEntry.ProposedPath);
        Assert.Equal([liveId], missingTwinEntry.ContendingAssetIds);

        // AssetFingerprintRecord rejects invalid mutations via `with` expression.
        AssetFingerprintRecord validFp = IndependentSha256(motionPayload);
        Assert.Throws<ArgumentOutOfRangeException>(() => validFp with { Length = -1 });
        Assert.Throws<ArgumentException>(() => validFp with { Sha256 = "NOTHEX" });
        Assert.Throws<ArgumentException>(() => validFp with { Algorithm = "MD5" });
    }

    [Fact]
    public void PathSafetyRejectsDriveRelativeRootlessUncDeviceAdsDosReservedAndControlCharacters()
    {
        byte[] validPmx = BuildSyntheticPmx("Safe01", 0.0f);
        string legitimateTarget = WriteBytes("project/valid-root/safe.pmx", validPmx);
        var assetId = StableAssetId.Parse("asset-path-guard");

        var baseManifest = ExternalAssetManifest.Create(
        [
            BindingFor("asset-path-guard", ExternalAssetKind.Model, "missing/safe.pmx", validPmx),
        ]);
        var planner = new AssetRelocationPlanner();
        AssetRelocationPlan basePlan = planner.CreatePlan(
            baseManifest,
            new AssetRelocationScanOptions { SearchRoots = [PathAt("project/valid-root")] },
            baseDirectory: PathAt("project"),
            cancellationToken: Token);

        var unsafePaths = new List<string>
        {
            "D:models/a.pmx",
            "C:relative.pmx",
            "Z:",
            "\\models\\a.pmx",
            "\\foo.pmx",
            "\\\\host\\share\\a.pmx",
            "//host/share/a.pmx",
            "\\/host\\share\\a.pmx",
            "/\\host/share/a.pmx",
            "\\\\.\\NUL",
            "\\\\.\\pipe\\yukiori",
            "\\\\?\\C:\\models\\a.pmx",
            "//./NUL",
            "//?/C:/models/a.pmx",
            "\\??\\C:\\models\\a.pmx",
            "models/CON",
            "models/NUL.pmx",
            "models/aux.vmd",
            "models/PRN.txt",
            "models/COM1.pmx",
            "models/lpt9.pmx",
            "models/CON .pmx",
            "models/CONIN$",
            "models/CONOUT$",
            "C:\\dir\\a.pmx:ads",
            "models/a.pmx:Zone.Identifier",
            "foo:bar.pmx",
            ":stream",
            "models/a\0.pmx",
            "models/a\n.pmx",
            "models/a\r.pmx",
            "models/a\t.pmx",
            "models/a\x07.pmx",
            "models/a\x7f.pmx",
            "../outside.pmx",
            "models/../../outside.pmx",
        };
        if (OperatingSystem.IsWindows())
        {
            unsafePaths.Add("/models/a.pmx");
            unsafePaths.Add("/foo.pmx");
        }

        foreach (string unsafePath in unsafePaths)
        {
            var badBinding = new ExternalAssetBinding
            {
                AssetId = assetId,
                Kind = ExternalAssetKind.Model,
                SourcePath = unsafePath,
                ExpectedFingerprint = IndependentSha256(validPmx),
            };
            Assert.Throws<InvalidDataException>(() => badBinding.Validate());
            Assert.Throws<ArgumentException>(() => planner.Detector.ComputeFileFingerprint(unsafePath, Token));

            // Commit must reject unsafe ConfirmedTargetPath structurally as InvalidDecision without throwing.
            var badConfirm = AssetRelocationConfirmation.ConfirmManualDecisions(
                basePlan.PlanId,
                [new AssetRelocationDecision(assetId, unsafePath, ConfirmedByUser: true)]);
            AssetRelocationCommitResult commitResult = planner.Commit(basePlan, badConfirm, cancellationToken: Token);
            Assert.False(commitResult.Committed);
            Assert.Equal(AssetRelocationCommitFailureReason.InvalidDecision, commitResult.FailureReason);
            Assert.Same(baseManifest, commitResult.ResultingManifest);
        }

        // ScanControlledRoots skips invalid search roots with diagnostics while still scanning valid roots.
        var mixedRoots = new List<string>(unsafePaths) { PathAt("project/valid-root") };
        AssetRelocationPlan mixedPlan = planner.CreatePlan(
            baseManifest,
            new AssetRelocationScanOptions { SearchRoots = mixedRoots },
            baseDirectory: PathAt("project"),
            cancellationToken: Token);
        var entry = mixedPlan.FindEntry(assetId)!;
        Assert.Equal(AssetRelocationEntryStatus.Proposed, entry.Status);
        Assert.Equal(legitimateTarget, entry.ProposedPath);
        Assert.True(mixedPlan.Diagnostics.Count >= unsafePaths.Count);

        // Non-reserved lookalike names remain accepted.
        var lookalike1 = BindingFor("ok-console", ExternalAssetKind.Model, "models/console.pmx", validPmx);
        var lookalike2 = BindingFor("ok-com10", ExternalAssetKind.Model, "models/com10.pmx", validPmx);
        lookalike1.Validate();
        lookalike2.Validate();

        // StableAssetId rejects "." and ".." while preserving valid colon-delimited IDs.
        Assert.Throws<ArgumentException>(() => StableAssetId.Parse("."));
        Assert.Throws<ArgumentException>(() => StableAssetId.Parse(".."));
        Assert.Equal("actor:hero-01", StableAssetId.Parse("actor:hero-01").Value);

        // ExpectedFileName and LogicalName reject control chars, traversal names, ADS colons, and DOS device names.
        foreach (string badFileName in new[] { ".", "..", "NUL.pmx", "CON", "a:ads.pmx", "bad\tname.pmx", "sub/a.pmx" })
        {
            var badExpectedName = new ExternalAssetBinding
            {
                AssetId = assetId,
                Kind = ExternalAssetKind.Model,
                SourcePath = "models/safe.pmx",
                ExpectedFingerprint = IndependentSha256(validPmx),
                ExpectedFileName = badFileName,
            };
            Assert.Throws<InvalidDataException>(() => badExpectedName.Validate());
        }

        var badLogicalName = new ExternalAssetBinding
        {
            AssetId = assetId,
            Kind = ExternalAssetKind.Model,
            SourcePath = "models/safe.pmx",
            ExpectedFingerprint = IndependentSha256(validPmx),
            LogicalName = "bad\nname",
        };
        Assert.Throws<InvalidDataException>(() => badLogicalName.Validate());
    }

    [Fact]
    public void ManifestStrictDeserializationRejectsNullBindingsAndUnsafeSourcePaths()
    {
        string validHash = new('b', 64);

        string nullBindingsJson = """
            {
              "format": "yukiori-external-asset-manifest",
              "schemaVersion": 1,
              "bindings": null
            }
            """;
        Assert.Throws<InvalidDataException>(() => ExternalAssetManifest.FromJson(nullBindingsJson));

        string nullElementJson = """
            {
              "format": "yukiori-external-asset-manifest",
              "schemaVersion": 1,
              "bindings": [null]
            }
            """;
        Assert.Throws<InvalidDataException>(() => ExternalAssetManifest.FromJson(nullElementJson));

        foreach (string badSourceJson in new[]
        {
            "\\\\host\\\\share\\\\a.pmx",
            "//host/share/a.pmx",
            "D:models/a.pmx",
            "models/a.pmx:ads",
            "../escape.pmx",
            "models/NUL.pmx",
        })
        {
            string unsafeJson = $$"""
                {
                  "format": "yukiori-external-asset-manifest",
                  "schemaVersion": 1,
                  "bindings": [
                    {
                      "assetId": "asset-unsafe",
                      "kind": "Model",
                      "sourcePath": "{{badSourceJson}}",
                      "expectedFingerprint": {
                        "algorithm": "SHA-256",
                        "length": 64,
                        "sha256": "{{validHash}}"
                      }
                    }
                  ]
                }
                """;
            Assert.Throws<InvalidDataException>(() => ExternalAssetManifest.FromJson(unsafeJson));
        }
    }

    [Fact]
    public void LocallyModifiedAndUnrelocatedSubstitutedBindingsPreventSharedPathBypass()
    {
        // Scenario A: Asset A (AllowLocalModification=true) is LocallyModified to match Asset B's bytes (different length).
        byte[] assetAOrig = Encoding.UTF8.GetBytes("asset-A-original-payload");
        byte[] assetBBytes = Encoding.UTF8.GetBytes("asset-B-distinct-length-payload-v2");
        Assert.NotEqual(assetAOrig.Length, assetBBytes.Length);

        string sharedPathA = WriteBytes("shared/a.pmx", assetBBytes);
        var idA = StableAssetId.Parse("asset-local-mod");
        var idB = StableAssetId.Parse("asset-missing-b");

        var localModManifest = ExternalAssetManifest.Create(
        [
            BindingFor("asset-local-mod", ExternalAssetKind.Model, sharedPathA, assetAOrig, allowLocalModification: true),
            BindingFor("asset-missing-b", ExternalAssetKind.Model, PathAt("gone/b.pmx"), assetBBytes),
        ]);

        var planner = new AssetRelocationPlanner();
        AssetRelocationPlan localModPlan = planner.CreatePlan(
            localModManifest,
            new AssetRelocationScanOptions { SearchRoots = [PathAt("shared")] },
            cancellationToken: Token);

        Assert.Equal(AssetRelocationEntryStatus.LocallyModified, localModPlan.FindEntry(idA)!.Status);
        var entryB = localModPlan.FindEntry(idB)!;
        Assert.Equal(AssetRelocationEntryStatus.Contested, entryB.Status);
        Assert.Null(entryB.ProposedPath);
        Assert.Equal([idA], entryB.ContendingAssetIds);
        Assert.Throws<InvalidOperationException>(() => AssetRelocationConfirmation.ConfirmProposed(localModPlan, [idB]));

        // Manual commit trying to bind B onto LocallyModified A's path must fail with TargetContested by default.
        var contestedLocalConfirm = AssetRelocationConfirmation.ConfirmManualDecisions(
            localModPlan.PlanId,
            [new AssetRelocationDecision(idB, sharedPathA, ConfirmedByUser: true)]);
        AssetRelocationCommitResult deniedLocal = planner.Commit(localModPlan, contestedLocalConfirm, cancellationToken: Token);
        Assert.False(deniedLocal.Committed);
        Assert.Equal(AssetRelocationCommitFailureReason.TargetContested, deniedLocal.FailureReason);
        Assert.Same(localModManifest, deniedLocal.ResultingManifest);

        // Opt-in AllowSharedTargetPath=true remains honored when explicitly requested.
        AssetRelocationCommitResult sharedLocal = planner.Commit(
            localModPlan,
            contestedLocalConfirm,
            new AssetRelocationCommitOptions { AllowSharedTargetPath = true },
            Token);
        Assert.True(sharedLocal.Committed);

        // Scenario B: Asset C (strict) is SubstitutedMismatch because shared/sub.pmx was overwritten with Asset D's bytes.
        byte[] assetCBytes = BuildSyntheticPmx("OrigC1", 0.0f);
        byte[] assetDBytes = BuildSyntheticPmx("SwapD2", 4.0f);
        Assert.Equal(assetCBytes.Length, assetDBytes.Length);

        string substitutedPathC = WriteBytes("sub-shared/sub.pmx", assetDBytes);
        string restoredPathC = WriteBytes("restored/c.pmx", assetCBytes);
        var idC = StableAssetId.Parse("asset-sub-c");
        var idD = StableAssetId.Parse("asset-missing-d");

        var subManifest = ExternalAssetManifest.Create(
        [
            BindingFor("asset-sub-c", ExternalAssetKind.Model, substitutedPathC, assetCBytes),
            BindingFor("asset-missing-d", ExternalAssetKind.Model, PathAt("gone/d.pmx"), assetDBytes),
        ]);

        AssetRelocationPlan subPlan = planner.CreatePlan(
            subManifest,
            new AssetRelocationScanOptions { SearchRoots = [PathAt("sub-shared"), PathAt("restored")] },
            cancellationToken: Token);

        var entryC = subPlan.FindEntry(idC)!;
        var entryD = subPlan.FindEntry(idD)!;
        Assert.Equal(AssetChangeState.SubstitutedMismatch, entryC.InitialState);
        Assert.Equal(AssetRelocationEntryStatus.Proposed, entryC.Status);
        Assert.Equal(restoredPathC, entryC.ProposedPath);

        Assert.Equal(AssetRelocationEntryStatus.Contested, entryD.Status);
        Assert.Null(entryD.ProposedPath);
        Assert.Equal([idC], entryD.ContendingAssetIds);

        // Committing ONLY D -> sub.pmx while C stays unrelocated at sub.pmx must fail with TargetContested.
        var dOnlyConfirm = AssetRelocationConfirmation.ConfirmManualDecisions(
            subPlan.PlanId,
            [new AssetRelocationDecision(idD, substitutedPathC, ConfirmedByUser: true)]);
        AssetRelocationCommitResult deniedSub = planner.Commit(subPlan, dOnlyConfirm, cancellationToken: Token);
        Assert.False(deniedSub.Committed);
        Assert.Equal(AssetRelocationCommitFailureReason.TargetContested, deniedSub.FailureReason);
        Assert.Same(subManifest, deniedSub.ResultingManifest);

        // Committing BOTH C -> restored/c.pmx AND D -> sub.pmx atomically in the same batch succeeds with AllowSharedTargetPath=false.
        var atomicSwapConfirm = AssetRelocationConfirmation.ConfirmManualDecisions(
            subPlan.PlanId,
            [
                new AssetRelocationDecision(idC, restoredPathC, ConfirmedByUser: true),
                new AssetRelocationDecision(idD, substitutedPathC, ConfirmedByUser: true),
            ]);
        AssetRelocationCommitResult swapped = planner.Commit(subPlan, atomicSwapConfirm, cancellationToken: Token);
        Assert.True(swapped.Committed);
        Assert.Equal(2, swapped.AppliedAssetIds.Count);
        AssetChangeReport postSwap = planner.Detector.DetectAll(swapped.ResultingManifest, cancellationToken: Token);
        Assert.False(postSwap.HasBlockingIssues);
        Assert.Equal(2, postSwap.UnchangedCount);
    }

    [Fact]
    public void BoundedStreamingHashEnforcesHardBudgetDuringRead()
    {
        byte[] exactPayload = new byte[512];
        for (int i = 0; i < exactPayload.Length; i++)
            exactPayload[i] = (byte)(i & 0xFF);
        string exactPath = WriteBytes("budget/exact.bin", exactPayload);

        // Exact MaxFileBytes boundary succeeds cleanly.
        var exactDetector = new AssetChangeDetector(options: new AssetChangeDetectionOptions { MaxFileBytes = exactPayload.Length });
        Assert.Equal(IndependentSha256(exactPayload), exactDetector.ComputeFileFingerprint(exactPath, Token));

        // Streaming wrapper enforces hard cumulative read budget even if a reader seeks and keeps reading past MaxFileBytes.
        var greedySyncDetector = new AssetChangeDetector(
            streamHasher: (stream, ct) =>
            {
                byte[] buf = new byte[256];
                while (stream.Read(buf, 0, buf.Length) > 0) { }
                stream.Position = 0;
                // Attempting to read even 1 byte past MaxFileBytes must throw InvalidDataException immediately.
                _ = stream.Read(buf, 0, 1);
                return IndependentSha256(exactPayload);
            },
            options: new AssetChangeDetectionOptions { MaxFileBytes = exactPayload.Length });
        Assert.Throws<InvalidDataException>(() => greedySyncDetector.ComputeFileFingerprint(exactPath, Token));

        // Async read path enforces the same hard byte cap.
        var greedyAsyncDetector = new AssetChangeDetector(
            streamHasher: (stream, ct) =>
            {
                byte[] buf = new byte[256];
                while (stream.ReadAsync(buf.AsMemory(), ct).AsTask().GetAwaiter().GetResult() > 0) { }
                stream.Position = 0;
                _ = stream.ReadAsync(buf.AsMemory(0, 1), ct).AsTask().GetAwaiter().GetResult();
                return IndependentSha256(exactPayload);
            },
            options: new AssetChangeDetectionOptions { MaxFileBytes = exactPayload.Length });
        Assert.Throws<InvalidDataException>(() => greedyAsyncDetector.ComputeFileFingerprint(exactPath, Token));
    }

    [Fact]
    public void RelativeSearchRootsAllowedExtensionsValidationAndReparsePolicyStayConsistent()
    {
        byte[] payload = BuildSyntheticPmx("RelRt1", 0.0f);
        string targetPath = WriteBytes("proj/lib-rel/model.pmx", payload);
        var assetId = StableAssetId.Parse("rel-root-asset");

        var manifest = ExternalAssetManifest.Create(
        [
            BindingFor("rel-root-asset", ExternalAssetKind.Model, "old/model.pmx", payload),
        ]);

        var planner = new AssetRelocationPlanner();

        // Relative SearchRoots resolves against baseDirectory (not process CWD).
        AssetRelocationPlan relPlan = planner.CreatePlan(
            manifest,
            new AssetRelocationScanOptions
            {
                SearchRoots = ["lib-rel"],
                RejectReparsePoints = false,
            },
            baseDirectory: PathAt("proj"),
            cancellationToken: Token);

        var entry = relPlan.FindEntry(assetId)!;
        Assert.Equal(AssetRelocationEntryStatus.Proposed, entry.Status);
        Assert.Equal(targetPath, entry.ProposedPath);
        Assert.Contains(relPlan.Diagnostics, d => d.Contains("RejectReparsePoints", StringComparison.Ordinal));

        // AllowedExtensions rejects null, whitespace, bare ".", and path separators with ArgumentException (never NullReferenceException).
        foreach (string? badExt in new string?[] { null, "", "   ", ".", "../.pmx", "a/b" })
        {
            var badSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { badExt! };
            Assert.Throws<ArgumentException>(() => planner.CreatePlan(
                manifest,
                new AssetRelocationScanOptions
                {
                    SearchRoots = ["lib-rel"],
                    AllowedExtensions = badSet,
                },
                baseDirectory: PathAt("proj"),
                cancellationToken: Token));
        }
    }

    [Fact]
    public void CommitAndDetectHandleTransientMissingIoNotSupportedAndReparsePointsStructurally()
    {
        byte[] payload = BuildSyntheticPmx("Guard1", 0.0f);
        string targetPath = WriteBytes("proj/found/guard.pmx", payload);
        var assetId = StableAssetId.Parse("guard-asset");

        var manifest = ExternalAssetManifest.Create(
        [
            BindingFor("guard-asset", ExternalAssetKind.Model, "gone/guard.pmx", payload),
        ]);

        var baselinePlanner = new AssetRelocationPlanner();
        AssetRelocationPlan plan = baselinePlanner.CreatePlan(
            manifest,
            new AssetRelocationScanOptions { SearchRoots = [PathAt("proj/found")] },
            baseDirectory: PathAt("proj"),
            cancellationToken: Token);
        var confirm = AssetRelocationConfirmation.ConfirmProposed(plan, [assetId]);

        // NotSupportedException during commit hashing returns InvalidDecision (never crashes Commit).
        var notSupportedPlanner = new AssetRelocationPlanner((stream, ct) => throw new NotSupportedException("Non-seekable stream"));
        AssetRelocationCommitResult nsResult = notSupportedPlanner.Commit(plan, confirm, cancellationToken: Token);
        Assert.False(nsResult.Committed);
        Assert.Equal(AssetRelocationCommitFailureReason.InvalidDecision, nsResult.FailureReason);
        Assert.Same(manifest, nsResult.ResultingManifest);

        // Transient FileNotFoundException during commit hashing maps accurately to TargetMissing.
        var vanishedCommitPlanner = new AssetRelocationPlanner((stream, ct) => throw new FileNotFoundException("Disappeared mid-open", targetPath));
        AssetRelocationCommitResult vanishedResult = vanishedCommitPlanner.Commit(plan, confirm, cancellationToken: Token);
        Assert.False(vanishedResult.Committed);
        Assert.Equal(AssetRelocationCommitFailureReason.TargetMissing, vanishedResult.FailureReason);
        Assert.Same(manifest, vanishedResult.ResultingManifest);

        // Transient UnauthorizedAccessException during commit hashing maps to IoError atomically.
        var deniedCommitPlanner = new AssetRelocationPlanner((stream, ct) => throw new UnauthorizedAccessException("Access denied"));
        AssetRelocationCommitResult deniedResult = deniedCommitPlanner.Commit(plan, confirm, cancellationToken: Token);
        Assert.False(deniedResult.Committed);
        Assert.Equal(AssetRelocationCommitFailureReason.IoError, deniedResult.FailureReason);
        Assert.Same(manifest, deniedResult.ResultingManifest);

        // Transient FileNotFoundException during Detect maps cleanly to AssetChangeState.Missing.
        var existingBinding = BindingFor("vanishing-asset", ExternalAssetKind.Model, "found/guard.pmx", payload);
        var vanishedDetector = new AssetChangeDetector((stream, ct) => throw new FileNotFoundException("Disappeared", targetPath));
        AssetChangeDetectionResult vanishedDetect = vanishedDetector.Detect(existingBinding, PathAt("proj"), Token);
        Assert.Equal(AssetChangeState.Missing, vanishedDetect.State);

        // Real reparse point / directory junction test (NTFS junction on Windows needs no elevated privileges; symlink on Unix).
        string realTargetDir = PathAt("reparse-real");
        string realFile = WriteBytes("reparse-real/linked.pmx", payload);
        string linkDir = PathAt("reparse-container/link-dir");
        Directory.CreateDirectory(Path.GetDirectoryName(linkDir)!);

        bool createdReparse = TryCreateDirectoryReparsePoint(linkDir, realTargetDir);
        Assert.True(createdReparse, "Expected to create a local directory junction/symlink inside the temp test root.");
        try
        {
            string throughLinkFile = Path.Combine(linkDir, "linked.pmx");
            Assert.True(File.Exists(throughLinkFile));
            Assert.True((File.GetAttributes(linkDir) & FileAttributes.ReparsePoint) != 0);

            // Detect rejects binding traversing the reparse point.
            var linkBinding = BindingFor("link-asset", ExternalAssetKind.Model, throughLinkFile, payload);
            Assert.Throws<IOException>(() => baselinePlanner.Detector.Detect(linkBinding, cancellationToken: Token));

            // CreatePlan skips candidates under the reparse point and records diagnostic.
            AssetRelocationPlan linkPlan = baselinePlanner.CreatePlan(
                manifest,
                new AssetRelocationScanOptions { SearchRoots = [PathAt("reparse-container"), linkDir] },
                cancellationToken: Token);
            Assert.Equal(AssetRelocationEntryStatus.NotFound, linkPlan.FindEntry(assetId)!.Status);
            Assert.Contains(linkPlan.Diagnostics, d => d.Contains("reparse point", StringComparison.OrdinalIgnoreCase));

            // Commit rejects confirmed path traversing the reparse point with ReparsePointRejected and rolls back atomically.
            var linkConfirm = AssetRelocationConfirmation.ConfirmManualDecisions(
                plan.PlanId,
                [new AssetRelocationDecision(assetId, throughLinkFile, ConfirmedByUser: true)]);
            AssetRelocationCommitResult linkCommit = baselinePlanner.Commit(plan, linkConfirm, cancellationToken: Token);
            Assert.False(linkCommit.Committed);
            Assert.Equal(AssetRelocationCommitFailureReason.ReparsePointRejected, linkCommit.FailureReason);
            Assert.Same(manifest, linkCommit.ResultingManifest);

            // Opt-out RejectReparsePoints=false on both detector and scan options permits the same path.
            var permissivePlanner = new AssetRelocationPlanner(
                detectionOptions: new AssetChangeDetectionOptions { RejectReparsePoints = false });
            AssetRelocationPlan permissivePlan = permissivePlanner.CreatePlan(
                manifest,
                new AssetRelocationScanOptions
                {
                    SearchRoots = [linkDir],
                    RejectReparsePoints = false,
                },
                cancellationToken: Token);
            Assert.Equal(AssetRelocationEntryStatus.Proposed, permissivePlan.FindEntry(assetId)!.Status);
            Assert.Equal(throughLinkFile, permissivePlan.FindEntry(assetId)!.ProposedPath);
            Assert.True(File.Exists(realFile));
        }
        finally
        {
            if (Directory.Exists(linkDir))
                Directory.Delete(linkDir, recursive: false);
        }
    }

    [Fact]
    public void ComputeStreamingSha256DelegatesToAssetContentHasherAndPreservesContracts()
    {
        byte[] payload = new byte[(AssetHashOptions.DefaultBufferSize * 2) + 123];
        for (int i = 0; i < payload.Length; i++)
            payload[i] = (byte)((i * 37 + 11) & 0xFF);

        using var detectorStream = new MemoryStream(payload, writable: false);
        AssetFingerprintRecord record = AssetChangeDetector.ComputeStreamingSha256(detectorStream, Token);

        using var hasherStream = new MemoryStream(payload, writable: false);
        AssetContentFingerprint expected = AssetContentHasher.Compute(hasherStream, cancellationToken: Token);

        Assert.Equal(AssetFingerprintRecord.Sha256Algorithm, record.Algorithm);
        Assert.Equal(payload.LongLength, record.Length);
        Assert.Equal(expected.Length, record.Length);
        Assert.Equal(expected.Digest, record.Sha256);
        Assert.Equal(IndependentSha256(payload), record);

        var nullError = Assert.Throws<ArgumentNullException>(() => AssetChangeDetector.ComputeStreamingSha256(null!, Token));
        Assert.Equal("stream", nullError.ParamName);

        using var closedStream = new MemoryStream(payload, writable: false);
        closedStream.Dispose();
        var unreadableError = Assert.Throws<ArgumentException>(() => AssetChangeDetector.ComputeStreamingSha256(closedStream, Token));
        Assert.Equal("stream", unreadableError.ParamName);

        using var canceledSource = new CancellationTokenSource();
        canceledSource.Cancel();
        using var cancelStream = new MemoryStream(payload, writable: false);
        Assert.Throws<OperationCanceledException>(() => AssetChangeDetector.ComputeStreamingSha256(cancelStream, canceledSource.Token));
    }

    private static bool TryCreateDirectoryReparsePoint(string linkPath, string targetPath)
    {
        if (OperatingSystem.IsWindows())
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            });
            if (process is null)
                return false;
            process.WaitForExit(10_000);
            return process.ExitCode == 0 && Directory.Exists(linkPath);
        }

        Directory.CreateSymbolicLink(linkPath, targetPath);
        return Directory.Exists(linkPath);
    }
}
