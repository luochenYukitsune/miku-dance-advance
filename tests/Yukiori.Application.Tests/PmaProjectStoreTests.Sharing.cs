// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Yukiori.Application.Rights;
using Yukiori.Formats;
using Yukiori.Formats.Rights;
using Xunit;

namespace Yukiori.Application.Tests;

public sealed partial class PmaProjectStoreTests
{
    [Fact]
    public void ShareExclusionRemovesPayloadWithoutChangingPrivateState()
    {
        using var project = Fixture(out _, out _);
        byte[] bytes = [0x46, 0x52, 0, 0xff];
        var media = SceneMediaAsset.FromBytes(bytes, "music.wav");
        project.Edit(edit => edit.Media.Add(new(Guid.NewGuid(), SceneMediaKind.Audio, media, 0, true)), Token);
        string copy = Path.Combine(directory, "public.pma");
        string key = "sha256:" + media.Sha256;
        var review = SceneProjectRightsInspector.Inspect(project, cancellationToken: Token);
        var plan = review.PlanShare([key]);
        Assert.Equal(key, Assert.Single(plan.MissingAssetManifest).AssetKey);
        PmaSharePackageExporter.SaveSharePackage(copy, project, review, [key], cancellationToken: Token);
        Assert.Single(project.Media);
        using var zip = ZipFile.OpenRead(copy);
        Assert.Null(zip.GetEntry("blobs/" + Convert.ToHexStringLower(SHA256.HashData(bytes))));
    }

    [Fact]
    public void ShareRevisionRoundTripsAndOnlyRetainedAssetsReachTheArchive()
    {
        using var project = Fixture(out var model, out var restricted);
        File.WriteAllText(Path.Combine(directory, "readme.txt"), "Author: AutoAuthor\n再配布禁止\n", System.Text.Encoding.UTF8);
        var second = Directory.CreateDirectory(Path.Combine(directory, "second"));
        string other = Path.Combine(second.FullName, "actor.pmx");
        var keep = Copy(model, "other model");
        File.WriteAllBytes(other, PmxWriter.ToBytes(keep));
        File.WriteAllBytes(Path.Combine(second.FullName, "texture.png"), [9, 8, 7]);
        var actorMotion = SceneMotionAsset.FromMotion(new() { BoneKeyframes = [new() { BoneName = "root", Frame = 10 }] });
        var camera = SceneMotionAsset.FromMotion(new() { CameraKeyframes = [new() { Distance = -30, ViewAngle = 35 }] });
        var sound = SceneMediaAsset.FromBytes([0x41, 0x4c, 0x50, 0x48, 0x41], "audio.wav");
        Guid retained = Guid.Empty;
        project.Edit(edit =>
        {
            retained = edit.Composition.Add("角色", other, ModelRole.Character, Rest(keep)).Id;
            edit.Motions.Add(new(retained, keep, actorMotion.Motion, PhysicsEnabled: false, Asset: actorMotion));
            edit.OutsideParents.Add(new(retained, 0, restricted, 0, System.Numerics.Matrix4x4.Identity));
            edit.Composition.Select(restricted);
            edit.SceneMotion = camera;
            edit.Media.Add(new(Guid.NewGuid(), SceneMediaKind.Audio, sound, 0, true));
        }, Token);
        var initial = SceneProjectRightsInspector.Inspect(project, scanCompanionReadmes: true, cancellationToken: Token);
        string key = initial.ModelKeys[restricted];
        Assert.NotEqual(key, initial.ModelKeys[retained]);
        var auto = Assert.Single(initial.Records, record => record.AssetKey == key);
        Assert.Contains("AutoAuthor", auto.Authors);
        Assert.Equal(TermPolicyState.Prohibited, auto.Terms.Redistribution);
        var review = initial.Revise(
            new AssetRightsOverride(key, "Original", ["Corrected"],
                ["https://example.org/model", "file:///private/sample"], "No redistribution", UserNote: "private-note"),
            new AssetRightsOverride(initial.ModelKeys[retained], Authors: ["SecondAuthor"]));
        var exclusions = new[] { key, "sha256:" + camera.Sha256, "sha256:" + sound.Sha256 };
        var plan = review.PlanShare(exclusions);
        Assert.Contains(plan.Assessments, item => item.AssetKey == key && item.RiskLevel == ShareRiskLevel.Restricted);
        Assert.Contains(plan.Assessments, item => item.AssetKey == initial.ModelKeys[retained] && item.RiskLevel == ShareRiskLevel.NeedsReview);
        string complete = Path.Combine(directory, "private.pma"), share = Path.Combine(directory, "share.pma");
        var original = PmaSharePackageExporter.SavePrivateCopy(complete, project, review, cancellationToken: Token);
        Assert.Empty(original.Plan.MissingAssetManifest);
        var before = File.ReadAllBytes(complete);
        using (var loaded = Reopen(complete))
        {
            var session = loaded.Session;
            var restored = SceneProjectRightsInspector.Inspect(session, cancellationToken: Token);
            var correction = Assert.Single(restored.Records, item => item.AssetKey == key);
            Assert.Equal("Corrected", Assert.Single(correction.Authors));
            Assert.Equal("private-note", correction.UserNote);
            Assert.Equal("https://example.org/model", Assert.Single(correction.SourceUrls));
            var state = (session.CurrentFrame, session.CanUndo, session.CanRedo);
            var result = PmaSharePackageExporter.SaveSharePackage(share, session, restored, exclusions,
                new(CreditTextFormat.Markdown, CreditLanguage.En), Token);
            Assert.Equal(state, (session.CurrentFrame, session.CanUndo, session.CanRedo));
            Assert.Equal(2, session.Objects.Count);
            Assert.Single(session.OutsideParents);
            Assert.Single(session.Media);
            Assert.NotNull(session.CaptureAuthoredContent().SceneMotion);
            Assert.Contains("Corrected", result.CreditSheet.Content);
            Assert.DoesNotContain("private-note", result.ArchiveJson.Content);
            Assert.DoesNotContain("file://", result.CreditSheet.Content);
            Assert.False(RightsTextSanitizer.ContainsLocalPathLeak(result.ArchiveJson.Content));
            Assert.Equal(4, result.Plan.MissingAssetManifest.Count);
            var version = Assert.Single(loaded.Models, m => m.ObjectId == restricted);
            using var zip = ZipFile.OpenRead(share);
            using var manifest = JsonDocument.Parse(zip.GetEntry("manifest.json")!.Open());
            Assert.Equal(retained, Assert.Single(manifest.RootElement.GetProperty("models").EnumerateArray())
                .GetProperty("objectId").GetGuid());
            Assert.DoesNotContain("private-note", manifest.RootElement.GetRawText());
            Assert.DoesNotContain(directory, manifest.RootElement.GetRawText());
            var denied = new HashSet<string> { sound.Sha256, camera.Sha256,
                project.CaptureAuthoredContent().Motions.Single(m => m.ObjectId == restricted).Asset!.Sha256,
                Convert.ToHexStringLower(SHA256.HashData(new byte[] { 1, 2, 3, 4 })) };
            foreach (var name in new[] { version.OriginalSourcePath, version.OriginalModelPath, version.EditedModelPath })
                denied.Add(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(loaded.CacheDirectory, name)))));
            Assert.All(denied, hash => Assert.Null(zip.GetEntry("blobs/" + hash)));
            Assert.NotNull(zip.GetEntry("blobs/" + actorMotion.Sha256));
        }
        Assert.Equal(before, File.ReadAllBytes(complete));
        File.Move(complete, complete + ".away");
        File.Delete(other);
        File.Delete(project.Objects[0].SourcePath);
        using var reopened = Reopen(share);
        Assert.Equal(retained, Assert.Single(reopened.Session.Objects).Id);
        Assert.Empty(reopened.Session.OutsideParents);
        Assert.Empty(reopened.Session.Media);
        Assert.Null(reopened.Session.CaptureAuthoredContent().SceneMotion);
        Assert.Equal(actorMotion.Sha256, Assert.Single(reopened.Session.CaptureAuthoredContent().Motions).Asset!.Sha256);
        var reopenedReview = SceneProjectRightsInspector.Inspect(reopened.Session, cancellationToken: Token);
        var keptCredit = Assert.Single(reopenedReview.Records, r => r.AssetKey == reopenedReview.ModelKeys[retained]);
        Assert.Equal("SecondAuthor", Assert.Single(keptCredit.Authors));
        var archive = PmaAssetRightsExtension.Read(reopened)!;
        var missing = archive.SharePackagePlan!.MissingAssetManifest;
        var expected = exclusions.Append("sha256:" + project.CaptureAuthoredContent().Motions
            .Single(m => m.ObjectId == restricted).Asset!.Sha256);
        Assert.Equal(expected.Order(), missing.Select(m => m.AssetKey).Order());
        Assert.Equal("Corrected", Assert.Single(Assert.Single(missing, m => m.AssetKey == key).Authors));
    }

    [Fact]
    public void ShareRejectsUnknownStaleEmptyCancelledAndOccupiedRequests()
    {
        using var session = Fixture(out _, out var id);
        var review = SceneProjectRightsInspector.Inspect(session, cancellationToken: Token);
        string copy = Path.Combine(directory, "public.pma");
        void Publish(string[] keys, CancellationToken token) =>
            PmaSharePackageExporter.SaveSharePackage(copy, session, review, keys, cancellationToken: token);
        Assert.Throws<ArgumentException>(() => Publish(["missing"], Token));
        Assert.Throws<InvalidOperationException>(() => Publish([review.ModelKeys[id]], Token));
        Assert.ThrowsAny<OperationCanceledException>(() => Publish([], new(true)));
        Assert.False(File.Exists(copy));
        File.WriteAllBytes(copy, [23, 4]);
        Assert.ThrowsAny<IOException>(() => Publish([], Token));
        session.Edit(edit => edit.Media.Add(new(Guid.NewGuid(), SceneMediaKind.Audio,
            SceneMediaAsset.FromBytes([1], "m.wav"), 0, true)), Token);
        Assert.Throws<InvalidOperationException>(() => Publish([], Token));
        Assert.Equal(new byte[] { 23, 4 }, File.ReadAllBytes(copy));
        Assert.True(session.Undo(Token));
        Assert.Empty(session.Media);
    }

    [Fact]
    public void ShareKeepsSharedMotionAndDetachesLightFromRemovedActor()
    {
        using var session = Fixture(out var pmx, out var first);
        var sameMotion = Assert.Single(session.CaptureAuthoredContent().Motions);
        var other = Copy(pmx, "retained");
        string source = Path.Combine(directory, "second.pmx");
        File.WriteAllBytes(source, PmxWriter.ToBytes(other));
        Guid keep = Guid.Empty;
        session.Edit(edit =>
        {
            keep = edit.Composition.Add("second", source, ModelRole.Character, Rest(other)).Id;
            edit.Motions.Add(sameMotion with { ObjectId = keep, Model = other });
            edit.Lighting.Update(edit.Lighting.Lights[0] with
            {
                Parent = new(first),
                Receivers = new(Yukiori.Core.SceneLightReceiverMode.Include, [first, keep])
            });
        }, Token);
        var review = SceneProjectRightsInspector.Inspect(session, cancellationToken: Token);
        string copy = Path.Combine(directory, "lights.pma");
        var result = PmaSharePackageExporter.SaveSharePackage(copy, session, review, [review.ModelKeys[first]],
            cancellationToken: Token);
        Assert.Single(result.Plan.MissingAssetManifest);
        Assert.Equal(first, session.Lighting.Lights[0].Parent!.ObjectId);
        using var loaded = Reopen(copy);
        Assert.Equal(keep, Assert.Single(loaded.Session.Objects).Id);
        Assert.Equal(sameMotion.Asset!.Sha256, Assert.Single(loaded.Session.CaptureAuthoredContent().Motions).Asset!.Sha256);
        var light = loaded.Session.Lighting.Lights[0];
        Assert.Null(light.Parent);
        Assert.Equal(keep, Assert.Single(light.Receivers!.ObjectIds));
    }

    [Fact]
    public void ShareRefusesExcludedBytesAlsoRequiredByRetainedTexture()
    {
        using var session = Fixture(out _, out _);
        var media = SceneMediaAsset.FromBytes([1, 2, 3, 4], "same.png");
        session.Edit(edit => edit.Media.Add(new(Guid.NewGuid(), SceneMediaKind.BackgroundImage, media, 0, true)), Token);
        var review = SceneProjectRightsInspector.Inspect(session, cancellationToken: Token);
        string copy = Path.Combine(directory, "conflict.pma");
        Assert.Throws<InvalidDataException>(() => PmaSharePackageExporter.SaveSharePackage(
            copy, session, review, ["sha256:" + media.Sha256], cancellationToken: Token));
        Assert.Empty(Directory.GetFiles(directory, "*.pma"));
        Assert.Single(session.Media);
    }

    [Fact]
    public void ShareSameModelInstancesAreExcludedTogetherAndFutureRightsRemainOpaque()
    {
        using var session = Fixture(out var pmx, out var first);
        string source = session.Objects[0].SourcePath;
        session.Edit(edit => edit.Composition.Add("duplicate", source, ModelRole.Character, Rest(pmx)), Token);
        var review = SceneProjectRightsInspector.Inspect(session, cancellationToken: Token);
        Assert.Equal(2, review.ModelKeys.Count);
        Assert.Single(review.ModelKeys.Values.Distinct());
        string copy = Path.Combine(directory, "two.pma");
        Assert.Throws<InvalidOperationException>(() => PmaSharePackageExporter.SaveSharePackage(
            copy, session, review, [review.ModelKeys[first]], cancellationToken: Token));
        Assert.False(File.Exists(copy));

        var future = JsonSerializer.SerializeToElement(new { schemaVersion = 7, opaque = "retain" });
        PmaProjectStore.Save(copy, session, new()
        {
            OptionalExtensions = new Dictionary<string, JsonElement> { [PmaAssetRightsExtension.ExtensionName] = future }
        }, Token);
        using var loaded = Reopen(copy);
        Assert.Throws<NotSupportedException>(() => SceneProjectRightsInspector.Inspect(loaded.Session, cancellationToken: Token));
        string next = Path.Combine(directory, "again.pma");
        PmaProjectStore.Save(next, loaded.Session, cancellationToken: Token);
        using var reopened = Reopen(next);
        Assert.Equal(future.GetRawText(), reopened.OptionalExtensions[PmaAssetRightsExtension.ExtensionName].GetRawText());
    }

    [Fact]
    public void ShareReplacementRejectsStaleReviewAndDoesNotTransferCredit()
    {
        using var project = Fixture(out var model, out var id);
        var first = SceneProjectRightsInspector.Inspect(project, cancellationToken: Token);
        string key = first.ModelKeys[id];
        var reviewed = first.Revise(new AssetRightsOverride(key, Authors: ["Alpha"],
            SourceUrls: ["https://example.org/alpha"], Terms: new(TermPolicyState.Prohibited), UserNote: "private"));
        string original = Path.Combine(directory, "original.pma");
        PmaSharePackageExporter.SavePrivateCopy(original, project, reviewed, cancellationToken: Token);
        byte[] before = File.ReadAllBytes(original);
        using var loaded = Reopen(original);
        var session = loaded.Session;
        var old = SceneProjectRightsInspector.Inspect(session, cancellationToken: Token);
        Assert.Equal("Alpha", Assert.Single(old.Records.Single(r => r.AssetKey == key).Authors));

        string source = Path.Combine(directory, "replacement.pmx");
        byte[] bytes = PmxWriter.ToBytes(Copy(model, "Author: Bravo"));
        File.WriteAllBytes(source, bytes);
        var replacement = session.PrepareModelReplacement(id, source, LoadModel(source, Token), Token);
        session.ApplyModelReplacement(replacement, cancellationToken: Token);
        string path = Path.Combine(directory, "fresh.pma");
        Assert.Throws<InvalidOperationException>(() => PmaSharePackageExporter.SaveSharePackage(
            path, session, old, [], cancellationToken: Token));
        Assert.Throws<InvalidOperationException>(() => PmaSharePackageExporter.SavePrivateCopy(
            path, session, old, cancellationToken: Token));
        Assert.False(File.Exists(path));
        Assert.Equal(before, File.ReadAllBytes(original));

        var fresh = SceneProjectRightsInspector.Inspect(session, true, Token);
        string expected = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));
        Assert.NotEqual(key, expected);
        CheckReplacement(fresh);
        var published = PmaSharePackageExporter.SaveSharePackage(path, session, fresh, [], cancellationToken: Token);
        Assert.DoesNotContain("Alpha", published.ArchiveJson.Content);
        using var reopened = Reopen(path);
        Assert.Equal("Author: Bravo", Assert.Single(reopened.Session.CaptureAuthoredContent().Motions).Model.Comment);
        CheckReplacement(SceneProjectRightsInspector.Inspect(reopened.Session, cancellationToken: Token));

        Assert.True(session.Undo(Token));
        var restored = SceneProjectRightsInspector.Inspect(session, cancellationToken: Token);
        Assert.Equal(key, restored.ModelKeys[id]);
        var alpha = Assert.Single(restored.Records, r => r.AssetKey == key);
        Assert.Equal("Alpha", Assert.Single(alpha.Authors));
        Assert.Equal("https://example.org/alpha", Assert.Single(alpha.SourceUrls));
        Assert.True(alpha.ReviewedByUser);
        Assert.Equal(TermPolicyState.Prohibited, alpha.Terms.Redistribution);
        Assert.Equal("private", alpha.UserNote);
        Assert.Equal(before, File.ReadAllBytes(original));

        void CheckReplacement(ProjectRightsInspection inspection)
        {
            Assert.Equal(expected, inspection.ModelKeys[id]);
            var current = Assert.Single(inspection.Records, r => r.AssetKey == expected);
            Assert.DoesNotContain("Alpha", current.Authors);
            Assert.Empty(current.SourceUrls);
            Assert.False(current.ReviewedByUser);
            Assert.True(current.Terms.AreAllUnknown);
            Assert.Null(current.UserNote);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShareReplacementSurvivesPrivateResaveWithoutBorrowingTheBackupCredit(bool reviseReplacement)
    {
        using var project = Fixture(out var model, out var id);
        var review = SceneProjectRightsInspector.Inspect(project, cancellationToken: Token);
        string key = review.ModelKeys[id];
        string original = Path.Combine(directory, "original.pma");
        var alpha = review.Revise(new AssetRightsOverride(key, Authors: ["Alpha"],
            SourceUrls: ["https://example.org/alpha"], Terms: new(TermPolicyState.Prohibited)));
        PmaSharePackageExporter.SavePrivateCopy(original, project, alpha, cancellationToken: Token);
        using var loaded = Reopen(original);
        string source = Path.Combine(directory, "replacement.pmx");
        File.WriteAllBytes(source, PmxWriter.ToBytes(Copy(model, "replacement")));
        var session = loaded.Session;
        session.ApplyModelReplacement(session.PrepareModelReplacement(id, source, LoadModel(source, Token), Token),
            cancellationToken: Token);
        string next = Path.Combine(directory, "next.pma");
        if (reviseReplacement)
        {
            var fresh = SceneProjectRightsInspector.Inspect(session, cancellationToken: Token);
            var bravo = fresh.Revise(new AssetRightsOverride(fresh.ModelKeys[id], Authors: ["Bravo"]));
            PmaSharePackageExporter.SavePrivateCopy(next, session, bravo, cancellationToken: Token);
        }
        else
        {
            PmaProjectStore.Save(next, session, cancellationToken: Token);
        }

        using var reopened = Reopen(next);
        var current = SceneProjectRightsInspector.Inspect(reopened.Session, cancellationToken: Token);
        var record = Assert.Single(current.Records, r => r.AssetKey == current.ModelKeys[id]);
        Assert.DoesNotContain("Alpha", record.Authors);
        Assert.Empty(record.SourceUrls);
        Assert.True(record.Terms.AreAllUnknown);
        Assert.Equal(reviseReplacement, record.ReviewedByUser);
        if (reviseReplacement) Assert.Equal("Bravo", Assert.Single(record.Authors));
        Assert.NotEqual(key, record.AssetKey);
        var backup = Assert.Single(reopened.Models).OriginalSourcePath;
        Assert.Equal(File.ReadAllBytes(project.Objects[0].SourcePath),
            File.ReadAllBytes(Path.Combine(reopened.CacheDirectory, backup)));
    }

    [Fact]
    public void ShareRetainedAliasCannotRepublishAnExcludedModel()
    {
        using var project = Fixture(out _, out var id);
        var first = SceneProjectRightsInspector.Inspect(project, cancellationToken: Token);
        string original = Path.Combine(directory, "original.pma");
        PmaSharePackageExporter.SavePrivateCopy(original, project, first, cancellationToken: Token);
        byte[] before = File.ReadAllBytes(original);
        using var loaded = Reopen(original);
        var session = loaded.Session;
        string path = Assert.Single(session.Objects).SourcePath;
        var asset = LoadModel(path, Token);
        var motion = Assert.Single(session.CaptureAuthoredContent().Motions);
        session.Edit(edit =>
        {
            var added = edit.Composition.Add("second", path, ModelRole.Character, asset.Source);
            edit.Motions.Add(motion with { ObjectId = added.Id, Model = asset.Model });
        }, Token);
        var review = SceneProjectRightsInspector.Inspect(session, cancellationToken: Token);
        string target = Path.Combine(directory, "share.pma");
        string key = first.ModelKeys[id];
        Assert.Throws<InvalidOperationException>(() => PmaSharePackageExporter.SaveSharePackage(
            target, session, review, [key], cancellationToken: Token));
        Assert.False(File.Exists(target));
        Assert.Equal(2, review.ModelKeys.Count);
        Assert.All(review.ModelKeys.Values, actual => Assert.Equal(key, actual));
        PmaSharePackageExporter.SaveSharePackage(target, session, review, [], cancellationToken: Token);
        using var reopened = Reopen(target);
        Assert.Equal(2, reopened.Session.Objects.Count);
        Assert.Equal(before, File.ReadAllBytes(original));
    }

    [Fact]
    public void ShareDeniesPortableModelUnderAnUnrelatedMediaKeyButKeepsSharedTextureAndMotion()
    {
        using var project = Fixture(out var model, out var id);
        var other = Copy(model, "independent");
        string source = Path.Combine(directory, "other.pmx");
        File.WriteAllBytes(source, PmxWriter.ToBytes(other));
        var motion = Assert.Single(project.CaptureAuthoredContent().Motions);
        Guid keep = Guid.Empty;
        project.Edit(edit =>
        {
            keep = edit.Composition.Add("other", source, ModelRole.Character, Rest(other)).Id;
            edit.Motions.Add(motion with { ObjectId = keep, Model = other });
        }, Token);
        string original = Path.Combine(directory, "original.pma");
        PmaProjectStore.Save(original, project, cancellationToken: Token);
        using var loaded = Reopen(original);
        var session = loaded.Session;
        var portable = File.ReadAllBytes(session.Objects.Single(o => o.Id == id).SourcePath);
        var alias = SceneMediaAsset.FromBytes(portable, "alias.wav");
        session.Edit(edit => edit.Media.Add(new(Guid.NewGuid(), SceneMediaKind.Audio, alias, 0, true)), Token);
        var review = SceneProjectRightsInspector.Inspect(session, cancellationToken: Token);
        string key = review.ModelKeys[id];
        Assert.NotEqual("sha256:" + alias.Sha256, key);
        string path = Path.Combine(directory, "share.pma");
        Assert.Throws<InvalidDataException>(() => PmaSharePackageExporter.SaveSharePackage(
            path, session, review, [key], cancellationToken: Token));
        Assert.False(File.Exists(path));
        Assert.Equal(original, Assert.Single(Directory.GetFiles(directory, "*.pma")));

        var result = PmaSharePackageExporter.SaveSharePackage(path, session, review, [key, "sha256:" + alias.Sha256],
            cancellationToken: Token);
        Assert.Equal(2, result.Plan.MissingAssetManifest.Count);
        using var zip = ZipFile.OpenRead(path);
        Assert.Null(zip.GetEntry("blobs/" + alias.Sha256));
        Assert.NotNull(zip.GetEntry("blobs/" + Convert.ToHexStringLower(SHA256.HashData(new byte[] { 1, 2, 3, 4 }))));
        using var reopened = Reopen(path);
        Assert.Equal(keep, Assert.Single(reopened.Session.Objects).Id);
        Assert.Equal(motion.Asset!.Sha256, Assert.Single(reopened.Session.CaptureAuthoredContent().Motions).Asset!.Sha256);
    }

    [Fact]
    public void SharePrivateNotePreservesInferredRestrictionUntilExplicitReview()
    {
        using var project = Fixture(out _, out var id);
        File.WriteAllText(Path.Combine(directory, "readme.txt"), "Author: Auto\n再配布禁止\n", System.Text.Encoding.UTF8);
        var initial = SceneProjectRightsInspector.Inspect(project, true, Token);
        string key = initial.ModelKeys[id];
        var note = initial.Revise(new AssetRightsOverride(key, UserNote: "private-note"));
        string original = Path.Combine(directory, "private.pma");
        PmaSharePackageExporter.SavePrivateCopy(original, project, note, cancellationToken: Token);
        using var loaded = Reopen(original);
        var restored = SceneProjectRightsInspector.Inspect(loaded.Session, cancellationToken: Token);
        var record = Assert.Single(restored.Records, r => r.AssetKey == key);
        Assert.Equal("private-note", record.UserNote);
        Assert.Equal(RightsExtractionOrigin.CompanionReadme, record.Origin);
        Assert.False(record.ReviewedByUser);
        Assert.Equal(TermPolicyState.Prohibited, record.Terms.Redistribution);
        string path = Path.Combine(directory, "note.pma");
        var output = PmaSharePackageExporter.SaveSharePackage(path, loaded.Session, restored, [], cancellationToken: Token);
        Assert.Contains("伴随 Readme", output.CreditSheet.Content);
        Assert.DoesNotContain("人工修订确认", output.CreditSheet.Content);
        Assert.DoesNotContain("private-note", output.ArchiveJson.Content);
        using var reopened = Reopen(path);
        var publicReview = SceneProjectRightsInspector.Inspect(reopened.Session, cancellationToken: Token);
        var saved = publicReview.Records.Single(r => r.AssetKey == publicReview.ModelKeys[id]);
        Assert.Equal(record.Origin, saved.Origin);
        Assert.Equal(record.Terms, saved.Terms);
        Assert.False(saved.ReviewedByUser);
        Assert.Null(saved.UserNote);

        var manual = restored.Revise(new AssetRightsOverride(key, Terms: new(TermPolicyState.Prohibited)));
        var confirmed = PmaSharePackageExporter.SaveSharePackage(Path.Combine(directory, "confirmed.pma"),
            loaded.Session, manual, [], cancellationToken: Token);
        Assert.Contains("人工修订确认", confirmed.CreditSheet.Content);
        Assert.Contains("禁止再配布", confirmed.CreditSheet.Content);
        Assert.DoesNotContain("private-note", confirmed.CreditSheet.Content);
    }

    private PmaLoadedProject Reopen(string path) =>
        PmaProjectStore.Load(path, Path.Combine(directory, "cache"), LoadModel, new NoPhysics(), cancellationToken: Token);
}
