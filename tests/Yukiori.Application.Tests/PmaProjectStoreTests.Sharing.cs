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
    [Theory]
    [InlineData(CreditLanguage.ZhCn, "尚未核对", "人工修订确认")]
    [InlineData(CreditLanguage.En, "not reviewed", "Manual user override")]
    [InlineData(CreditLanguage.Ja, "未確認", "ユーザー手動編集")]
    public void ShareManualTermsDoNotClaimConfirmationUntilReviewed(CreditLanguage language,
        string unreviewed, string confirmed)
    {
        using var project = Fixture(out _, out var id);
        var review = SceneProjectRightsInspector.Inspect(project, cancellationToken: Token);
        string key = review.ModelKeys[id];
        var draft = review.Revise(new AssetRightsOverride(key, Terms: new(TermPolicyState.Prohibited),
            ReviewedByUser: false));
        var before = RightsExportFormatter.ExportCredits(draft.Records, new(Language: language)).Content;
        Assert.Contains(unreviewed, before);
        Assert.DoesNotContain(confirmed, before);
        var approved = draft.Revise(new AssetRightsOverride(key, ReviewedByUser: true));
        var after = RightsExportFormatter.ExportCredits(approved.Records, new(Language: language)).Content;
        Assert.Contains(confirmed, after);
        Assert.DoesNotContain(unreviewed, after);
    }

    [Fact]
    public void ShareEditorArchiveSeparatesActiveCopyAndReplacementFromOriginalBackup()
    {
        using var project = Fixture(out var pmx, out var first);
        var initial = SceneProjectRightsInspector.Inspect(project, cancellationToken: Token);
        string raw = initial.ModelKeys[first];
        var alpha = initial.Revise(new AssetRightsOverride(raw, Authors: ["Alpha"], Terms: new(TermPolicyState.Prohibited)));
        string original = Path.Combine(directory, "editor-original.pma");
        PmaSharePackageExporter.SavePrivateCopy(original, project, alpha, cancellationToken: Token);
        using var loaded = Reopen(original);
        var session = loaded.Session;
        string path = Assert.Single(session.Objects).SourcePath;
        var model = LoadModel(path, Token);
        var motion = Assert.Single(session.CaptureAuthoredContent().Motions);
        Guid copy = default;
        session.Edit(edit =>
        {
            var second = edit.Composition.Add("copy", path, ModelRole.Character, model.Source);
            copy = second.Id;
            edit.Motions.Add(motion with { ObjectId = copy, Model = model.Model });
        }, Token);
        var prior = SceneProjectRightsInspector.Inspect(session, cancellationToken: Token);
        Assert.Equal(raw, prior.ModelKeys[copy]);
        string replacement = Path.Combine(directory, "editor-replacement.pmx");
        File.WriteAllBytes(replacement, PmxWriter.ToBytes(Copy(pmx, "Author: Bravo")));
        session.ApplyModelReplacement(session.PrepareModelReplacement(first, replacement,
            LoadModel(replacement, Token), Token), cancellationToken: Token);
        Assert.Throws<InvalidOperationException>(() =>
            PmaSharePackageExporter.PreparePrivateArchive(session, prior, CreditLanguage.En, Token));
        var active = SceneProjectRightsInspector.Inspect(session, cancellationToken: Token).WithCreditsFrom(prior);
        Assert.NotEqual(active.ModelKeys[copy], active.ModelKeys[first]);
        var revised = active.Revise(new AssetRightsOverride(active.ModelKeys[copy], Authors: ["CopyOnly"]));
        var options = new PmaSaveOptions
        {
            OptionalExtensions = new Dictionary<string, JsonElement>
            {
                [PmaAssetRightsExtension.ExtensionName] =
                    PmaSharePackageExporter.PreparePrivateArchive(session, revised, CreditLanguage.En, Token)
            }
        };
        string saved = Path.Combine(directory, "editor-result.pma");
        PmaProjectStore.Save(saved, session, options, Token);
        using var reopened = Reopen(saved);
        var entries = PmaAssetRightsExtension.Read(reopened)!.Assets;
        Assert.Equal("Alpha", Assert.Single(entries.Single(a => a.AssetKey == raw).Authors));
        var current = SceneProjectRightsInspector.Inspect(reopened.Session, cancellationToken: Token);
        var kept = current.Records.Single(a => a.AssetKey == current.ModelKeys[copy]);
        Assert.Equal("CopyOnly", Assert.Single(kept.Authors));
        Assert.Equal(TermPolicyState.Prohibited, kept.Terms.Redistribution);
        var other = current.Records.Single(a => a.AssetKey == current.ModelKeys[first]);
        Assert.DoesNotContain("Alpha", other.Authors);
        Assert.DoesNotContain("CopyOnly", other.Authors);
        Assert.False(other.ReviewedByUser);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShareVersionedActorsKeepDistinctCreditsAndExcludeOnlyTheirActiveBytes(bool editBoth)
    {
        using var project = Fixture(out var model, out var first);
        string source = Assert.Single(project.Objects).SourcePath;
        Guid second = default;
        project.Edit(edit =>
        {
            second = edit.Composition.Add("second", source, ModelRole.Character, Rest(model)).Id;
            edit.Motions.Add(edit.Motions[0] with { ObjectId = second });
        }, Token);
        var common = SceneProjectRightsInspector.Inspect(project, cancellationToken: Token);
        string raw = common.ModelKeys[first];
        Assert.Equal(raw, common.ModelKeys[second]);
        var previous = common.Revise(new AssetRightsOverride(raw, Authors: ["Original"],
            Terms: new(TermPolicyState.Allowed)));
        PmxModel Variant(float opacity) => ChangeModel(model, node => node["Materials"]![0]!["Diffuse"]!["W"] = opacity);
        var overrides = new Dictionary<Guid, PmxModel> { [first] = Variant(.25f) };
        if (editBoth) overrides.Add(second, Variant(.75f));
        string input = Path.Combine(directory, "variants.pma");
        PmaProjectStore.Save(input, project, new() { ModelOverrides = overrides }, Token);
        byte[] before = File.ReadAllBytes(input);
        using var opened = Reopen(input);
        var session = opened.Session;
        var inspection = SceneProjectRightsInspector.Inspect(session, cancellationToken: Token);
        string ActiveDigest(Guid id) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(
            session.Objects.Single(item => item.Id == id).SourcePath)));
        string a = "sha256:" + ActiveDigest(first);
        string b = editBoth ? "sha256:" + ActiveDigest(second) : raw;
        Assert.NotEqual(a, b);
        Assert.Equal(a, inspection.ModelKeys[first]);
        Assert.Equal(b, inspection.ModelKeys[second]);
        var carried = inspection.WithCreditsFrom(previous);
        Assert.False(carried.Records.Single(r => r.AssetKey == a).ReviewedByUser);
        Assert.Equal(!editBoth, carried.Records.Single(r => r.AssetKey == b).ReviewedByUser);
        var reviewed = inspection.Revise(
            new AssetRightsOverride(a, Authors: ["Alpha"], UserNote: "private-a", Terms: new(TermPolicyState.Prohibited)),
            new AssetRightsOverride(b, Authors: ["Bravo"], UserNote: "private-b", Terms: new(TermPolicyState.Conditional)));

        string full = Path.Combine(directory, "full.pma");
        PmaSharePackageExporter.SavePrivateCopy(full, session, reviewed, cancellationToken: Token);
        Check(full, null, true);
        foreach (Guid? excluded in new Guid?[] { null, first, second })
        {
            string path = Path.Combine(directory, $"share-{excluded}.pma");
            var result = PmaSharePackageExporter.SaveSharePackage(path, session, reviewed,
                excluded is { } id ? [reviewed.ModelKeys[id]] : [], cancellationToken: Token);
            Assert.DoesNotContain("private-", result.ArchiveJson.Content);
            Check(path, excluded, false);
        }

        var alias = SceneMediaAsset.FromBytes(File.ReadAllBytes(session.Objects.Single(o => o.Id == first).SourcePath),
            "alias.wav");
        session.Edit(edit => edit.Media.Add(new(Guid.NewGuid(), SceneMediaKind.Audio, alias, 0, true)), Token);
        string denied = Path.Combine(directory, "denied.pma");
        Assert.Throws<InvalidDataException>(() => SceneProjectRightsInspector.Inspect(session, cancellationToken: Token));
        Assert.Throws<InvalidDataException>(() =>
            PmaSharePackageExporter.SaveSharePackage(denied, session, reviewed, [a], cancellationToken: Token));
        Assert.False(File.Exists(denied));
        Assert.Equal(before, File.ReadAllBytes(input));

        void Check(string path, Guid? excluded, bool keepPrivate)
        {
            using var reopened = Reopen(path);
            var again = SceneProjectRightsInspector.Inspect(reopened.Session, cancellationToken: Token);
            var plan = PmaAssetRightsExtension.Read(reopened)!.SharePackagePlan!;
            if (excluded is { } missing)
            {
                Assert.Equal(reviewed.ModelKeys[missing], Assert.Single(plan.MissingAssetManifest).AssetKey);
                using var zip = ZipFile.OpenRead(path);
                Assert.Null(zip.GetEntry("blobs/" + ActiveDigest(missing)));
            }
            else Assert.Empty(plan.MissingAssetManifest);
            Assert.Equal(excluded is null ? 2 : 1, again.ModelKeys.Count);
            foreach (var id in new[] { first, second }.Where(id => id != excluded))
            {
                var record = again.Records.Single(r => r.AssetKey == again.ModelKeys[id]);
                Assert.Equal(id == first ? "Alpha" : "Bravo", Assert.Single(record.Authors));
                Assert.Equal(id == first ? TermPolicyState.Prohibited : TermPolicyState.Conditional, record.Terms.Redistribution);
                Assert.Equal(keepPrivate ? (id == first ? "private-a" : "private-b") : null, record.UserNote);
                Assert.Equal(id == first ? .25f : editBoth ? .75f : 1f,
                    reopened.Session.CaptureAuthoredContent().Motions.Single(m => m.ObjectId == id).Model.Materials[0].Diffuse.W);
            }
        }
    }

    [Fact]
    public void SharePrivateCopyPreservesDormantCreditOnlyInCompleteArchive()
    {
        using var project = Fixture(out _, out var id);
        var first = SceneProjectRightsInspector.Inspect(project, cancellationToken: Token);
        string raw = first.ModelKeys[id];
        var reviewed = first.Revise(new AssetRightsOverride(raw, Authors: ["Dormant"],
            Terms: new(TermPolicyState.Prohibited), UserNote: "Unshared"));
        string path = Path.Combine(directory, "prior.pma");
        PmaSharePackageExporter.SavePrivateCopy(path, project, reviewed, cancellationToken: Token);
        byte[] before = File.ReadAllBytes(path);
        using var loaded = Reopen(path);
        var session = loaded.Session;
        session.Edit(edit =>
        {
            var actor = Assert.Single(edit.Motions);
            var model = ChangeModel(actor.Model, node => node["Materials"]![0]!["Diffuse"]!["W"] = .875f);
            edit.Motions[0] = actor with { Model = model };
        }, Token);
        var current = SceneProjectRightsInspector.Inspect(session, cancellationToken: Token);
        string variant = current.ModelKeys[id];
        Assert.NotEqual(raw, variant);
        var revised = current.Revise(new AssetRightsOverride(variant, Authors: ["Active"], UserNote: "Private"));
        string copy = Path.Combine(directory, "complete.pma");
        var result = PmaSharePackageExporter.SavePrivateCopy(copy, session, revised, cancellationToken: Token);
        CheckComplete(copy, result);
        using var reopened = Reopen(copy);
        var fresh = SceneProjectRightsInspector.Inspect(reopened.Session, cancellationToken: Token);
        string again = Path.Combine(directory, "again.pma");
        CheckComplete(again, PmaSharePackageExporter.SavePrivateCopy(again, reopened.Session, fresh, cancellationToken: Token));

        string share = Path.Combine(directory, "share.pma");
        var published = PmaSharePackageExporter.SaveSharePackage(share, reopened.Session, fresh, [], cancellationToken: Token);
        Assert.DoesNotContain("Dormant", published.CreditSheet.Content);
        using var shared = Reopen(share);
        var assets = PmaAssetRightsExtension.Read(shared)!.Assets;
        Assert.DoesNotContain(assets, a => a.AssetKey == raw || a.Authors.Contains("Dormant") || a.UserNote is not null);
        Assert.Equal("Active", Assert.Single(assets.Single(a => a.AssetKey == variant).Authors));
        using var zip = ZipFile.OpenRead(share);
        Assert.Null(zip.GetEntry("blobs/" + raw["sha256:".Length..]));
        Assert.Equal(before, File.ReadAllBytes(path));

        void CheckComplete(string file, PmaRightsExport saved)
        {
            using var package = Reopen(file);
            Assert.True(JsonElement.DeepEquals(JsonSerializer.Deserialize<JsonElement>(saved.ArchiveJson.Content),
                package.OptionalExtensions[PmaAssetRightsExtension.ExtensionName]));
            var backup = Assert.Single(PmaAssetRightsExtension.Read(package)!.Assets, a => a.AssetKey == raw);
            Assert.Equal("Dormant", Assert.Single(backup.Authors));
            Assert.Equal(TermPolicyState.Prohibited, backup.Terms.Redistribution);
            Assert.Equal("Unshared", backup.UserNote);
            var active = SceneProjectRightsInspector.Inspect(package.Session, cancellationToken: Token);
            Assert.DoesNotContain(active.Records, r => r.AssetKey == raw || r.Authors.Contains("Dormant"));
            Assert.Equal("Private", active.Records.Single(r => r.AssetKey == variant).UserNote);
            using var archive = ZipFile.OpenRead(file);
            Assert.NotNull(archive.GetEntry("blobs/" + raw["sha256:".Length..]));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Alias")]
    public void ShareSplitRefreshesAutomaticNamesWithoutChangingManualCredits(string? alias)
    {
        using var project = Fixture(out var model, out var first);
        string source = Assert.Single(project.Objects).SourcePath;
        Guid second = default;
        project.Edit(edit =>
        {
            second = edit.Composition.Add("Bravo", source, ModelRole.Character, Rest(model)).Id;
            edit.Motions.Add(edit.Motions[0] with { ObjectId = second });
        }, Token);
        var common = SceneProjectRightsInspector.Inspect(project, cancellationToken: Token);
        string key = Assert.Single(common.ModelKeys.Values.Distinct());
        var original = common.Records.Single(r => r.AssetKey == key);
        Assert.NotEqual("Bravo", original.DisplayName);
        var named = alias is null ? common : common.Revise(new AssetRightsOverride(key, DisplayName: alias));
        var credits = named.Revise(new AssetRightsOverride(key, Authors: ["Before"],
            Terms: new(TermPolicyState.Conditional)));
        string prior = Path.Combine(directory, "before-split.pma");
        PmaSharePackageExporter.SavePrivateCopy(prior, project, credits, cancellationToken: Token);
        using var before = Reopen(prior);
        var archived = SceneProjectRightsInspector.Inspect(before.Session, cancellationToken: Token);
        var variant = ChangeModel(model, node => node["Materials"]![0]!["Diffuse"]!["W"] = .25f);
        project.Edit(edit => edit.Motions[0] = edit.Motions[0] with { Model = variant }, Token);

        var fresh = SceneProjectRightsInspector.Inspect(project, cancellationToken: Token);
        Assert.Equal("Bravo", fresh.WithCreditsFrom(common).Records.Single(r => r.AssetKey == key).DisplayName);
        // A deliberate alias can equal the old automatic name. A v1 archive also
        // lacks a reliable signal that its stored name can be regenerated.
        var explicitName = common.Revise(new AssetRightsOverride(key, DisplayName: original.DisplayName));
        Assert.Equal(original.DisplayName, fresh.WithCreditsFrom(explicitName).Records.Single(r => r.AssetKey == key).DisplayName);
        Assert.Equal(alias ?? original.DisplayName, fresh.WithCreditsFrom(archived).Records.Single(r => r.AssetKey == key).DisplayName);
        var live = fresh.WithCreditsFrom(credits);
        Assert.Equal(key, live.ModelKeys[second]);
        var actor = live.Records.Single(r => r.AssetKey == key);
        Assert.Equal(alias ?? "Bravo", actor.DisplayName);
        Assert.Equal("Before", Assert.Single(actor.Authors));
        Assert.Equal(TermPolicyState.Conditional, actor.Terms.Redistribution);
        Assert.False(live.Records.Single(r => r.AssetKey == live.ModelKeys[first]).ReviewedByUser);
        string path = Path.Combine(directory, "both.pma");
        PmaSharePackageExporter.SavePrivateCopy(path, project, live, cancellationToken: Token);
        using var loaded = Reopen(path);
        var next = SceneProjectRightsInspector.Inspect(loaded.Session, cancellationToken: Token);
        string share = Path.Combine(directory, "one.pma");
        PmaSharePackageExporter.SaveSharePackage(share, loaded.Session, next, [key], cancellationToken: Token);
        using var published = Reopen(share);
        Assert.Equal(first, Assert.Single(published.Session.Objects).Id);
        var missing = Assert.Single(PmaAssetRightsExtension.Read(published)!.SharePackagePlan!.MissingAssetManifest);
        Assert.Equal(key, missing.AssetKey);
        Assert.Equal(alias ?? "Bravo", missing.DisplayName);
        Assert.Equal("Before", Assert.Single(missing.Authors));
    }

    private SceneProjectSession PmdFixture(out PmxModel model, out Guid first)
    {
        string path = WritePmd("source.pmd", out model);
        var composition = new SceneCompositionEditor();
        first = composition.Add("legacy", path, ModelRole.Character, Rest(model)).Id;
        var asset = SceneMotionAsset.FromMotion(new() { BoneKeyframes = [new() { BoneName = "root", Frame = 10 }] });
        return new(composition, new(), [new(first, model, asset.Motion, PhysicsEnabled: false, Asset: asset)],
            new NoPhysics(), cancellationToken: Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShareLiveEditsInvalidatePriorReviewAndBindTheActualPortableVersion(bool pmd)
    {
        using var project = pmd ? PmdFixture(out var model, out var first) : Fixture(out model, out first);
        string source = Assert.Single(project.Objects).SourcePath;
        Guid second = default;
        project.Edit(edit =>
        {
            second = edit.Composition.Add("other", source, ModelRole.Character, Rest(model)).Id;
            edit.Motions.Add(edit.Motions[0] with { ObjectId = second });
        }, Token);
        var initial = SceneProjectRightsInspector.Inspect(project, cancellationToken: Token);
        Assert.Equal(initial.ModelKeys[first], initial.ModelKeys[second]);
        var approved = initial.Revise(new AssetRightsOverride(initial.ModelKeys[first], Authors: ["Base"],
            Terms: new(TermPolicyState.Allowed)));
        var edited = ChangeModel(model, node => node["Materials"]![0]!["Diffuse"]!["W"] = .25f);
        project.Edit(edit => edit.Motions[0] = edit.Motions[0] with { Model = edited }, Token);
        string path = Path.Combine(directory, "live.pma");
        Assert.Throws<InvalidOperationException>(() =>
            PmaSharePackageExporter.SavePrivateCopy(path, project, approved, cancellationToken: Token));
        Assert.False(File.Exists(path));
        var current = SceneProjectRightsInspector.Inspect(project, cancellationToken: Token).WithCreditsFrom(approved);
        string changed = current.ModelKeys[first];
        Assert.NotEqual(current.ModelKeys[second], changed);
        Assert.False(current.Records.Single(r => r.AssetKey == changed).ReviewedByUser);
        var review = current.Revise(new AssetRightsOverride(changed, Authors: ["Variant"],
            Terms: new(TermPolicyState.Prohibited)));
        PmaSharePackageExporter.SavePrivateCopy(path, project, review, cancellationToken: Token);
        Check(path);
        string both = Path.Combine(directory, "both.pma");
        PmaSharePackageExporter.SaveSharePackage(both, project, review, [], cancellationToken: Token);
        Check(both);
        string motionless = Path.Combine(directory, "motionless.pma");
        string motion = "sha256:" + project.CaptureAuthoredContent().Motions[0].Asset!.Sha256;
        PmaSharePackageExporter.SaveSharePackage(motionless, project, review, [motion], cancellationToken: Token);
        Check(motionless);
        using (var withoutMotion = Reopen(motionless))
            Assert.Empty(withoutMotion.Session.CaptureAuthoredContent().Motions);
        string single = Path.Combine(directory, "one.pma");
        PmaSharePackageExporter.SaveSharePackage(single, project, review, [changed], cancellationToken: Token);
        using var kept = Reopen(single);
        Assert.Equal(second, Assert.Single(kept.Session.Objects).Id);
        using var zip = ZipFile.OpenRead(single);
        Assert.Null(zip.GetEntry("blobs/" + changed["sha256:".Length..]));

        // Keeping the unsaved edit would package the excluded base PMX as its raw
        // backup. Until the versions have separate disk sources this is unsafe.
        string denied = Path.Combine(directory, "denied.pma");
        Assert.Throws<InvalidDataException>(() =>
            PmaSharePackageExporter.SaveSharePackage(denied, project, review, [review.ModelKeys[second]], cancellationToken: Token));
        Assert.False(File.Exists(denied));
        Assert.True(project.Undo(Token));
        Assert.Equal(initial.ModelKeys[first], SceneProjectRightsInspector.Inspect(project, cancellationToken: Token).ModelKeys[first]);

        void Check(string file)
        {
            using var reopened = Reopen(file);
            var fresh = SceneProjectRightsInspector.Inspect(reopened.Session, cancellationToken: Token);
            Assert.Equal(changed, fresh.ModelKeys[first]);
            var variant = fresh.Records.Single(r => r.AssetKey == changed);
            Assert.Equal("Variant", Assert.Single(variant.Authors));
            Assert.Equal(TermPolicyState.Prohibited, variant.Terms.Redistribution);
            Assert.Equal("Base", Assert.Single(fresh.Records.Single(r => r.AssetKey == fresh.ModelKeys[second]).Authors));
        }
    }

    [Fact]
    public void ShareIdenticalLiveEditsOfIndependentOriginalsCannotMergeApprovals()
    {
        using var project = Fixture(out var model, out var first);
        var independent = Copy(model, "independent");
        string source = Path.Combine(directory, "other.pmx");
        File.WriteAllBytes(source, PmxWriter.ToBytes(independent));
        project.Edit(edit =>
        {
            var other = edit.Composition.Add("second", source, ModelRole.Character, Rest(independent));
            edit.Motions.Add(edit.Motions[0] with { ObjectId = other.Id, Model = independent });
        }, Token);
        var previous = SceneProjectRightsInspector.Inspect(project, cancellationToken: Token);
        Assert.Equal(2, previous.ModelKeys.Values.Distinct().Count());
        var review = previous.Revise(new AssetRightsOverride(previous.ModelKeys[first], Authors: ["FirstOnly"]));
        string prior = Path.Combine(directory, "prior.pma");
        PmaSharePackageExporter.SavePrivateCopy(prior, project, review, cancellationToken: Token);
        byte[] before = File.ReadAllBytes(prior);
        var common = Copy(model, "common edit");
        project.Edit(edit =>
        {
            for (int i = 0; i < edit.Motions.Count; i++)
                edit.Motions[i] = edit.Motions[i] with { Model = common };
        }, Token);
        Assert.Throws<InvalidDataException>(() => SceneProjectRightsInspector.Inspect(project, cancellationToken: Token));
        string target = Path.Combine(directory, "collision.pma");
        Assert.Throws<InvalidDataException>(() =>
            PmaSharePackageExporter.SaveSharePackage(target, project, review, [], cancellationToken: Token));
        Assert.Throws<InvalidDataException>(() =>
            PmaSharePackageExporter.SavePrivateCopy(target, project, review, cancellationToken: Token));
        Assert.False(File.Exists(target));
        Assert.Equal(before, File.ReadAllBytes(prior));
    }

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
    public void ShareExcludedMotionStillPublishesTheReviewedLiveModelEdit()
    {
        using var project = Fixture(out var model, out var id);
        var edited = ChangeModel(model, node => node["Materials"]![0]!["Diffuse"]!["W"] = .25f);
        project.Edit(edit => edit.Motions[0] = edit.Motions[0] with { Model = edited }, Token);
        var initial = SceneProjectRightsInspector.Inspect(project, cancellationToken: Token);
        string key = initial.ModelKeys[id];
        string motion = "sha256:" + Assert.Single(project.CaptureAuthoredContent().Motions).Asset!.Sha256;
        var review = initial.Revise(new AssetRightsOverride(key, Authors: ["Variant"]));
        string share = Path.Combine(directory, "motionless.pma");
        var result = PmaSharePackageExporter.SaveSharePackage(share, project, review, [motion], cancellationToken: Token);
        Assert.Equal(motion, Assert.Single(result.Plan.MissingAssetManifest).AssetKey);
        Assert.Single(project.CaptureAuthoredContent().Motions);

        // The binding is gone, but the package must still hold the model that was reviewed.
        using var reopened = Reopen(share);
        Assert.Empty(reopened.Session.CaptureAuthoredContent().Motions);
        using (var input = File.OpenRead(Assert.Single(reopened.Session.Objects).SourcePath))
            Assert.Equal(.25f, PmxReader.Read(input).Materials[0].Diffuse.W);
        var fresh = SceneProjectRightsInspector.Inspect(reopened.Session, cancellationToken: Token);
        Assert.Equal(key, fresh.ModelKeys[id]);
        Assert.Equal("Variant", Assert.Single(Assert.Single(fresh.Records, r => r.AssetKey == key).Authors));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShareFirstSaveBindsBoundPmdCreditToTheConvertedModelThatReopens(bool share)
    {
        using var project = Fixture(out _, out _);
        string source = WritePmd("legacy.pmd", out var converted);
        Guid id = Guid.Empty;
        project.Edit(edit =>
        {
            id = edit.Composition.Add("legacy", source, ModelRole.Character, Rest(converted)).Id;
            edit.Motions.Add(edit.Motions[0] with { ObjectId = id, Model = converted });
        }, Token);
        var initial = SceneProjectRightsInspector.Inspect(project, cancellationToken: Token);
        string key = initial.ModelKeys[id];
        var review = initial.Revise(new AssetRightsOverride(key, Authors: ["Corrected"],
            Terms: new(TermPolicyState.Prohibited)));
        string path = Path.Combine(directory, share ? "pmd-share.pma" : "pmd-private.pma");
        if (share) PmaSharePackageExporter.SaveSharePackage(path, project, review, [], cancellationToken: Token);
        else PmaSharePackageExporter.SavePrivateCopy(path, project, review, cancellationToken: Token);

        // A bound PMD is stored as its converted PMX, whose digest names the model on reopen.
        using var reopened = Reopen(path);
        var fresh = SceneProjectRightsInspector.Inspect(reopened.Session, cancellationToken: Token);
        string active = fresh.ModelKeys[id];
        Assert.NotEqual(key, active);
        var credit = Assert.Single(fresh.Records, r => r.AssetKey == active);
        Assert.Equal("Corrected", Assert.Single(credit.Authors));
        Assert.Equal(TermPolicyState.Prohibited, credit.Terms.Redistribution);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShareDuplicatePortableInstanceKeepsOneReviewedOriginalAcrossSaves(bool privateCopy)
    {
        using var project = Fixture(out var pmx, out var first);
        var initial = SceneProjectRightsInspector.Inspect(project, cancellationToken: Token);
        string key = initial.ModelKeys[first];
        var corrected = initial.Revise(new AssetRightsOverride(key, Authors: ["Alpha"],
            SourceUrls: ["https://example.org/alpha"], Terms: new(TermPolicyState.Prohibited)));
        string original = Path.Combine(directory, "original.pma");
        PmaSharePackageExporter.SavePrivateCopy(original, project, corrected, cancellationToken: Token);
        byte[] before = File.ReadAllBytes(original);
        using var loaded = Reopen(original);
        var session = loaded.Session;
        var old = SceneProjectRightsInspector.Inspect(session, cancellationToken: Token);
        var motion = Assert.Single(session.CaptureAuthoredContent().Motions);
        string path = Assert.Single(session.Objects).SourcePath;
        var copy = LoadModel(path, Token);
        var independent = Copy(pmx, "independent");
        string other = Path.Combine(directory, "other.pmx");
        File.WriteAllBytes(other, PmxWriter.ToBytes(independent));
        Guid duplicate = Guid.Empty, keep = Guid.Empty;
        session.Edit(edit =>
        {
            duplicate = edit.Composition.Add("duplicate", path, ModelRole.Character, copy.Source).Id;
            edit.Motions.Add(motion with { ObjectId = duplicate, Model = copy.Model });
            keep = edit.Composition.Add("keep", other, ModelRole.Character, Rest(independent)).Id;
            edit.Motions.Add(motion with { ObjectId = keep, Model = independent });
        }, Token);
        string next = Path.Combine(directory, "next.pma");
        Assert.Throws<InvalidOperationException>(() => PmaSharePackageExporter.SavePrivateCopy(
            next, session, old, cancellationToken: Token));
        Assert.False(File.Exists(next));
        var review = SceneProjectRightsInspector.Inspect(session, cancellationToken: Token);
        Assert.Equal(key, review.ModelKeys[duplicate]);
        if (privateCopy)
            PmaSharePackageExporter.SavePrivateCopy(next, session, review, cancellationToken: Token);
        else
            PmaProjectStore.Save(next, session, cancellationToken: Token);

        using var reopened = Reopen(next);
        var current = SceneProjectRightsInspector.Inspect(reopened.Session, cancellationToken: Token);
        Assert.Equal(key, current.ModelKeys[first]);
        Assert.Equal(key, current.ModelKeys[duplicate]);
        Assert.NotEqual(key, current.ModelKeys[keep]);
        var alpha = Assert.Single(current.Records, r => r.AssetKey == key);
        Assert.Equal("Alpha", Assert.Single(alpha.Authors));
        Assert.Equal("https://example.org/alpha", Assert.Single(alpha.SourceUrls));
        Assert.Equal(TermPolicyState.Prohibited, alpha.Terms.Redistribution);
        var joint = current.Revise(new AssetRightsOverride(key, Authors: ["Corrected"]));
        string again = Path.Combine(directory, "reviewed.pma");
        PmaSharePackageExporter.SavePrivateCopy(again, reopened.Session, joint, cancellationToken: Token);
        using var reviewed = Reopen(again);
        var final = SceneProjectRightsInspector.Inspect(reviewed.Session, cancellationToken: Token);
        Assert.Equal(2, final.ModelKeys.Values.Count(value => value == key));
        Assert.Equal("Corrected", Assert.Single(final.Records.Single(r => r.AssetKey == key).Authors));

        string target = Path.Combine(directory, "shared.pma");
        var result = PmaSharePackageExporter.SaveSharePackage(target, reviewed.Session, final, [key], cancellationToken: Token);
        Assert.Equal(key, Assert.Single(result.Plan.MissingAssetManifest).AssetKey);
        using var shared = Reopen(target);
        Assert.Equal(keep, Assert.Single(shared.Session.Objects).Id);
        Assert.Equal(motion.Asset!.Sha256, Assert.Single(shared.Session.CaptureAuthoredContent().Motions).Asset!.Sha256);
        using var zip = ZipFile.OpenRead(target);
        Assert.Null(zip.GetEntry("blobs/" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))));
        Assert.Equal(before, File.ReadAllBytes(original));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ShareReplacementKeepsBackupAndActiveCopiesSeparate(bool replaceFirst, bool independentCredit)
    {
        using var project = Fixture(out var pmx, out var first);
        var initial = SceneProjectRightsInspector.Inspect(project, cancellationToken: Token);
        string raw = initial.ModelKeys[first];
        var corrected = initial.Revise(new AssetRightsOverride(raw, Authors: ["Alpha"],
            SourceUrls: ["https://example.org/alpha"], Terms: new(TermPolicyState.Prohibited), UserNote: "private"));
        string original = Path.Combine(directory, "original.pma");
        PmaSharePackageExporter.SavePrivateCopy(original, project, corrected, cancellationToken: Token);
        byte[] before = File.ReadAllBytes(original);
        string source = Path.Combine(directory, "replacement.pmx");
        File.WriteAllBytes(source, PmxWriter.ToBytes(Copy(pmx, "Author: Bravo")));
        string seed = original;
        string portable;
        using (var loaded = Reopen(original))
        {
            portable = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(
                Assert.Single(loaded.Session.Objects).SourcePath)));
            Assert.NotEqual(raw, portable);
            if (independentCredit)
            {
                var archive = PmaAssetRightsExtension.Read(loaded)!;
                var separate = archive.Assets.Single(a => a.AssetKey == raw) with
                {
                    AssetKey = portable, Authors = ["Separate"], UserNote = "other"
                };
                var supplied = archive with
                {
                    Assets = [.. archive.Assets, separate],
                    Summary = new(archive.Assets.Count + 1, 2, 1, 2)
                };
                seed = Path.Combine(directory, "separate.pma");
                PmaProjectStore.Save(seed, loaded.Session, new()
                {
                    OptionalExtensions = new Dictionary<string, JsonElement>
                    {
                        [PmaAssetRightsExtension.ExtensionName] = JsonSerializer.Deserialize<JsonElement>(
                            RightsExportFormatter.SerializeArchiveJson(supplied).Content)
                    }
                }, Token);
            }
        }

        PmaSaveSnapshot snapshot;
        using (var opened = Reopen(seed))
        {
            var session = opened.Session;
            var motion = Assert.Single(session.CaptureAuthoredContent().Motions);
            string path = Assert.Single(session.Objects).SourcePath;
            var model = LoadModel(path, Token);
            void Replace() => session.ApplyModelReplacement(
                session.PrepareModelReplacement(first, source, LoadModel(source, Token), Token), cancellationToken: Token);
            if (replaceFirst) Replace();
            session.Edit(edit =>
            {
                foreach (string name in new[] { "copy1", "copy2" })
                {
                    var copy = edit.Composition.Add(name, path, ModelRole.Character, model.Source);
                    edit.Motions.Add(motion with { ObjectId = copy.Id, Model = model.Model });
                }
            }, Token);
            if (!replaceFirst) Replace();
            snapshot = PmaProjectStore.CaptureSnapshot(session, cancellationToken: Token);
            Assert.True(session.Undo(Token));
            if (replaceFirst) Assert.True(session.Undo(Token));
            Assert.Equal(raw, SceneProjectRightsInspector.Inspect(session, cancellationToken: Token).ModelKeys[first]);
        }
        string next = Path.Combine(directory, "next.pma");
        using (snapshot) snapshot.SaveNewCopy(next, Token);
        using var reopened = Reopen(next);
        var backup = reopened.Models.Single(m => m.ObjectId == first);
        Assert.Equal(File.ReadAllBytes(project.Objects[0].SourcePath),
            File.ReadAllBytes(Path.Combine(reopened.CacheDirectory, backup.OriginalSourcePath)));
        var records = PmaAssetRightsExtension.Read(reopened)!;
        Assert.Equal("Alpha", Assert.Single(records.Assets.Single(a => a.AssetKey == raw).Authors));
        Assert.Equal(new RightsArchiveSummary(3, 2, 1, 2), records.Summary);
        string again = Path.Combine(directory, "again.pma");
        PmaProjectStore.Save(again, reopened.Session, cancellationToken: Token);
        using var resaved = Reopen(again);
        const string extension = PmaAssetRightsExtension.ExtensionName;
        Assert.Equal(reopened.OptionalExtensions[extension].GetRawText(), resaved.OptionalExtensions[extension].GetRawText());
        var review = SceneProjectRightsInspector.Inspect(resaved.Session, cancellationToken: Token);
        Assert.Equal(2, review.ModelKeys.Values.Count(k => k == portable));
        var active = Assert.Single(review.Records, r => r.AssetKey == portable);
        Assert.Equal(independentCredit ? "Separate" : "Alpha", Assert.Single(active.Authors));
        Assert.Equal(independentCredit ? "other" : "private", active.UserNote);
        Assert.Equal(TermPolicyState.Prohibited, active.Terms.Redistribution);
        Assert.True(active.ReviewedByUser);
        var bravo = Assert.Single(review.Records, r => r.AssetKey == review.ModelKeys[first]);
        Assert.Equal("Bravo", Assert.Single(bravo.Authors));
        Assert.Empty(bravo.SourceUrls);
        Assert.False(bravo.ReviewedByUser);
        Assert.True(bravo.Terms.AreAllUnknown);

        string share = Path.Combine(directory, "share.pma");
        var result = PmaSharePackageExporter.SaveSharePackage(share, resaved.Session, review, [portable], cancellationToken: Token);
        Assert.Equal(portable, Assert.Single(result.Plan.MissingAssetManifest).AssetKey);
        using var shared = Reopen(share);
        Assert.Equal(first, Assert.Single(shared.Session.Objects).Id);
        Assert.Equal("Author: Bravo", Assert.Single(shared.Session.CaptureAuthoredContent().Motions).Model.Comment);
        using var zip = ZipFile.OpenRead(share);
        Assert.Null(zip.GetEntry("blobs/" + raw["sha256:".Length..]));
        Assert.Null(zip.GetEntry("blobs/" + portable["sha256:".Length..]));
        Assert.Equal(before, File.ReadAllBytes(original));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShareDuplicateKeepsCreditWhenOnlyPortableCopyRemains(bool privateCopy)
    {
        using var project = Fixture(out _, out var first);
        var initial = SceneProjectRightsInspector.Inspect(project, cancellationToken: Token);
        var review = initial.Revise(new AssetRightsOverride(initial.ModelKeys[first], Authors: ["Alpha"],
            SourceUrls: ["https://example.org/alpha"], Terms: new(TermPolicyState.Prohibited), UserNote: "private-note"));
        string path = Path.Combine(directory, "original.pma");
        PmaSharePackageExporter.SavePrivateCopy(path, project, review, cancellationToken: Token);
        byte[] before = File.ReadAllBytes(path);
        using var opened = Reopen(path);
        var session = opened.Session;
        string source = Assert.Single(session.Objects).SourcePath;
        KeepCopy(session, first, source);
        var current = SceneProjectRightsInspector.Inspect(session, cancellationToken: Token);
        string next = Path.Combine(directory, "solo.pma");
        if (privateCopy)
            PmaSharePackageExporter.SavePrivateCopy(next, session, current, cancellationToken: Token);
        else
            PmaProjectStore.Save(next, session, cancellationToken: Token);
        using var reopened = Reopen(next);
        var restored = SceneProjectRightsInspector.Inspect(reopened.Session, cancellationToken: Token);
        string key = Assert.Single(restored.ModelKeys).Value;
        Assert.Equal("sha256:" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(source))), key);
        Assert.NotEqual(initial.ModelKeys[first], key);
        var record = restored.Records.Single(r => r.AssetKey == key);
        Assert.Equal("Alpha", Assert.Single(record.Authors));
        Assert.Equal("https://example.org/alpha", Assert.Single(record.SourceUrls));
        Assert.Equal("private-note", record.UserNote);
        Assert.True(record.ReviewedByUser);
        Assert.Equal(TermPolicyState.Prohibited, record.Terms.Redistribution);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(initial.ModelKeys[first], Assert.Single(SceneProjectRightsInspector
            .Inspect(session, cancellationToken: Token).ModelKeys).Value);

        string share = Path.Combine(directory, "share.pma");
        var result = PmaSharePackageExporter.SaveSharePackage(share, reopened.Session, restored, [], cancellationToken: Token);
        Assert.DoesNotContain("private-note", result.ArchiveJson.Content);
        using var shared = Reopen(share);
        var published = SceneProjectRightsInspector.Inspect(shared.Session, cancellationToken: Token);
        var credit = Assert.Single(published.Records, r => r.AssetKey == key);
        Assert.Equal("Alpha", Assert.Single(credit.Authors));
        Assert.Equal("https://example.org/alpha", Assert.Single(credit.SourceUrls));
        Assert.True(credit.ReviewedByUser);
        Assert.Equal(record.Terms, credit.Terms);
        Assert.Null(credit.UserNote);
    }

    [Fact]
    public void ShareOrdinarySaveRespectsExplicitArchiveSelectionAndFutureVersions()
    {
        using var project = Fixture(out _, out var first);
        var initial = SceneProjectRightsInspector.Inspect(project, cancellationToken: Token);
        string original = Path.Combine(directory, "original.pma");
        var review = initial.Revise(new AssetRightsOverride(initial.ModelKeys[first], Authors: ["Alpha"]));
        PmaSharePackageExporter.SavePrivateCopy(original, project, review, cancellationToken: Token);
        using var opened = Reopen(original);
        const string name = PmaAssetRightsExtension.ExtensionName;
        var session = opened.Session;
        KeepCopy(session, first, Assert.Single(session.Objects).SourcePath);

        var supplied = new Dictionary<string, JsonElement> { [name] = opened.OptionalExtensions[name] };
        using var snapshot = PmaProjectStore.CaptureSnapshot(session, new() { OptionalExtensions = supplied }, Token);
        supplied.Clear();
        string copy = Path.Combine(directory, "explicit.pma");
        snapshot.SaveNewCopy(copy, Token);
        using var explicitCopy = Reopen(copy);
        Assert.Equal(opened.OptionalExtensions[name].GetRawText(), explicitCopy.OptionalExtensions[name].GetRawText());

        string removed = Path.Combine(directory, "removed.pma");
        PmaProjectStore.Save(removed, session, new() { RemovedOptionalExtensions = new HashSet<string> { name } }, Token);
        using var without = Reopen(removed);
        Assert.False(without.OptionalExtensions.ContainsKey(name));

        var future = JsonSerializer.SerializeToElement(new { schemaVersion = 7, opaque = "future" });
        string later = Path.Combine(directory, "later.pma");
        PmaProjectStore.Save(later, project, new()
        {
            OptionalExtensions = new Dictionary<string, JsonElement> { [name] = future }
        }, Token);
        using var newer = Reopen(later);
        KeepCopy(newer.Session, first, Assert.Single(newer.Session.Objects).SourcePath);
        string resaved = Path.Combine(directory, "preserved.pma");
        PmaProjectStore.Save(resaved, newer.Session, cancellationToken: Token);
        using var preserved = Reopen(resaved);
        Assert.Equal(future.GetRawText(), preserved.OptionalExtensions[name].GetRawText());
        Assert.Throws<NotSupportedException>(() => SceneProjectRightsInspector.Inspect(preserved.Session, cancellationToken: Token));
    }

    [Fact]
    public void ShareOrdinarySaveDoesNotInferAliasFromAnIndependentFileWithMatchingBytes()
    {
        using var project = Fixture(out _, out var first);
        var initial = SceneProjectRightsInspector.Inspect(project, cancellationToken: Token);
        var review = initial.Revise(new AssetRightsOverride(initial.ModelKeys[first], Authors: ["Alpha"]));
        string original = Path.Combine(directory, "original.pma");
        PmaSharePackageExporter.SavePrivateCopy(original, project, review, cancellationToken: Token);
        using var opened = Reopen(original);
        string other = Path.Combine(directory, "independent.pmx");
        File.Copy(Assert.Single(opened.Session.Objects).SourcePath, other);
        File.Copy(Path.Combine(directory, "texture.png"), Path.Combine(directory, "0.png"));
        KeepCopy(opened.Session, first, other);
        string path = Path.Combine(directory, "saved.pma");
        PmaProjectStore.Save(path, opened.Session, cancellationToken: Token);
        using var reopened = Reopen(path);
        var current = SceneProjectRightsInspector.Inspect(reopened.Session, cancellationToken: Token);
        var record = current.Records.Single(r => r.AssetKey == Assert.Single(current.ModelKeys).Value);
        Assert.DoesNotContain("Alpha", record.Authors);
        Assert.False(record.ReviewedByUser);
        const string name = PmaAssetRightsExtension.ExtensionName;
        Assert.Equal(opened.OptionalExtensions[name].GetRawText(), reopened.OptionalExtensions[name].GetRawText());
    }

    private static void KeepCopy(SceneProjectSession session, Guid first, string source)
    {
        var motion = Assert.Single(session.CaptureAuthoredContent().Motions);
        var model = LoadModel(source, Token);
        session.Edit(edit =>
        {
            var copy = edit.Composition.Add("second", source, ModelRole.Character, model.Source);
            edit.Motions.Add(motion with { ObjectId = copy.Id, Model = model.Model });
            edit.RemoveObject(first);
        }, Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShareDuplicateRejectsDifferentOriginalsOrIndependentPortableCredits(bool portable)
    {
        using var project = Fixture(out var model, out var id);
        string path;
        if (portable)
        {
            string first = Path.Combine(directory, "first.pma");
            PmaProjectStore.Save(first, project, cancellationToken: Token);
            using var loaded = Reopen(first);
            path = Path.Combine(directory, "portable.pmx");
            File.Copy(Assert.Single(loaded.Session.Objects).SourcePath, path);
            File.Copy(Path.Combine(directory, "texture.png"), Path.Combine(directory, "0.png"));
        }
        else
        {
            path = Path.Combine(directory, "independent.pmx");
            File.Copy(Path.Combine(directory, "texture.png"), Path.Combine(directory, "second.png"));
            File.WriteAllBytes(path, PmxWriter.ToBytes(Copy(model, model.Comment, ["second.png"])));
        }
        var second = LoadModel(path, Token);
        Guid other = Guid.Empty;
        project.Edit(edit => other = edit.Composition.Add("other", path, ModelRole.Character, second.Source).Id, Token);
        var review = SceneProjectRightsInspector.Inspect(project, cancellationToken: Token);
        Assert.NotEqual(review.ModelKeys[id], review.ModelKeys[other]);
        string target = Path.Combine(directory, "distinct.pma");
        if (portable)
        {
            var separate = review.Revise(new AssetRightsOverride(review.ModelKeys[id], Authors: ["Alpha"]),
                new AssetRightsOverride(review.ModelKeys[other], Authors: ["Bravo"]));
            PmaSharePackageExporter.SavePrivateCopy(target, project, separate, cancellationToken: Token);
        }
        else
        {
            PmaProjectStore.Save(target, project, cancellationToken: Token);
        }
        byte[] before = File.ReadAllBytes(target);
        using var reopened = Reopen(target);
        Assert.Single(reopened.Models.Select(v => v.EditedModelPath).Distinct());
        Assert.Throws<InvalidDataException>(() =>
            SceneProjectRightsInspector.Inspect(reopened.Session, cancellationToken: Token));
        Assert.Equal(before, File.ReadAllBytes(target));
    }

    [Fact]
    public void ShareAuthorRevisionDoesNotConfirmInferredTermsAcrossArchives()
    {
        using var project = Fixture(out _, out var id);
        File.WriteAllText(Path.Combine(directory, "readme.txt"), "Author: Auto\n再配布禁止\n", System.Text.Encoding.UTF8);
        var review = SceneProjectRightsInspector.Inspect(project, true, Token);
        string key = review.ModelKeys[id];
        var author = review.Revise(new AssetRightsOverride(key, Authors: ["AuthorOnly"]));
        string original = Path.Combine(directory, "author.pma");
        var result = PmaSharePackageExporter.SavePrivateCopy(original, project, author, cancellationToken: Token);
        CheckReminder(result);
        using var loaded = Reopen(original);
        var current = SceneProjectRightsInspector.Inspect(loaded.Session, cancellationToken: Token);
        var record = Assert.Single(current.Records, r => r.AssetKey == key);
        Assert.Equal("AuthorOnly", Assert.Single(record.Authors));
        Assert.True(record.ReviewedByUser);
        Assert.Equal(TermPolicyState.Prohibited, record.Terms.Redistribution);
        string target = Path.Combine(directory, "public.pma");
        CheckReminder(PmaSharePackageExporter.SaveSharePackage(target, loaded.Session, current, [], cancellationToken: Token));
        using var reopened = Reopen(target);
        var shared = SceneProjectRightsInspector.Inspect(reopened.Session, cancellationToken: Token);
        var confirmed = shared.Revise(new AssetRightsOverride(shared.ModelKeys[id],
            TermOverrides: new Dictionary<UsageTermDimension, TermPolicyState>
            {
                [UsageTermDimension.Redistribution] = TermPolicyState.Prohibited
            }));
        var explicitTerms = PmaSharePackageExporter.SaveSharePackage(Path.Combine(directory, "explicit.pma"),
            reopened.Session, confirmed, [], cancellationToken: Token);
        Assert.Contains("人工修订确认", explicitTerms.CreditSheet.Content);
        Assert.Contains("禁止再配布", explicitTerms.CreditSheet.Content);

        static void CheckReminder(PmaRightsExport export)
        {
            Assert.Contains("AuthorOnly", export.CreditSheet.Content);
            Assert.Contains("禁止再配布", export.CreditSheet.Content);
            Assert.Contains("伴随 Readme", export.CreditSheet.Content);
            Assert.DoesNotContain("人工修订确认", export.CreditSheet.Content);
        }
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
