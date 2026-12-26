// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.


using Xunit;
using Yukiori.Application.AssetCatalog;
using Yukiori.Application.Assets;

namespace Yukiori.Application.Tests.AssetCatalog;

public sealed class AssetCatalogSelectionTests
{
    [Fact]
    public void MovingOnlyTheTextureCannotEraseTheOriginalModelDependencyDigest()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TempCatalogWorkspace("texture-relocation");
        var engine = new LocalAssetCatalogEngine(ws.CreateSubDirectory("db"));
        string first = ws.CreateSubDirectory("first");
        string second = ws.CreateSubDirectory("second");
        string model = Path.Combine(first, "a.pmx");
        string image = Path.Combine(first, "diffuse.bmp");
        File.WriteAllBytes(model, AssetCatalogTestFixtures.CreateMinimalPmxBytes(textures: ["diffuse.bmp"]));
        byte[] pixels = [66, 77, 1, 2, 3, 4];
        File.WriteAllBytes(image, pixels);
        var stamp = File.GetLastWriteTimeUtc(image);
        var root = engine.AddLocalRoot(first, cancellationToken: ct);
        engine.ScanLocalRoot(root.RootId, cancellationToken: ct);
        var assets = engine.LoadSnapshot().Assets;
        var texture = assets.Single(a => a.FullPath == image);
        var actor = assets.Single(a => a.FullPath == model);
        var before = engine.VerifySelection(actor.AssetId, ct);
        Assert.True(before.Verification.IsHealthy);
        Assert.Equal(texture.Digest, Assert.Single(before.Asset.Dependencies).ExpectedDigest);
        File.Move(image, Path.Combine(second, "diffuse.bmp"));
        var plan = engine.PlanAssetRelocation([texture.AssetId], new AssetRelocationScanOptions { SearchRoots = [second] }, ct);
        var id = plan.StableIdsByAssetId[texture.AssetId];
        var result = engine.CommitSelectionRelocation(plan, AssetRelocationConfirmation.ConfirmProposed(plan.Plan, [id]), ct);
        Assert.True(result.CommitResult.Committed);
        Assert.False(engine.VerifySelection(actor.AssetId, ct).Verification.IsHealthy);
        var replacement = pixels.ToArray();
        replacement[^1] ^= 1;
        File.WriteAllBytes(image, replacement);
        File.SetLastWriteTimeUtc(image, stamp);
        var changed = engine.VerifySelection(actor.AssetId, ct);
        Assert.True(Assert.Single(changed.Verification.DependencyResults).Result?.IsSameLengthHashMismatch);
        Assert.False(changed.Verification.IsHealthy);
        Assert.Equal(texture.Digest, Assert.Single(changed.Asset.Dependencies).ExpectedDigest);
        File.WriteAllBytes(image, pixels);
        Assert.True(engine.VerifySelection(actor.AssetId, ct).Verification.IsHealthy);
    }

    [Fact]
    public void IndexedDependencyReplacedWithSameSizeAndTimestampRejectsSelectionWithoutWriting()
    {
        var token = TestContext.Current.CancellationToken;
        using var ws = new TempCatalogWorkspace("selection");
        var engine = new LocalAssetCatalogEngine(ws.CreateSubDirectory("catalog"));
        var source = ws.CreateSubDirectory("assets");
        var texture = Path.Combine(source, "tex.png");
        File.WriteAllBytes(texture, [1, 2]);
        File.WriteAllBytes(Path.Combine(source, "actor.pmx"),
            AssetCatalogTestFixtures.CreateMinimalPmxBytes(textures: ["tex.png"]));
        var root = engine.AddLocalRoot(source, cancellationToken: token);
        engine.ScanLocalRoot(root.RootId, cancellationToken: token);
        var snapshot = engine.LoadSnapshot();
        var model = snapshot.Assets.Single(a => a.Kind == LocalAssetKind.ModelPmx);
        Assert.True(engine.VerifySelection(model.AssetId, token).Verification.IsHealthy);
        var stamp = File.GetLastWriteTimeUtc(texture);
        File.WriteAllBytes(texture, [2, 1]);
        File.SetLastWriteTimeUtc(texture, stamp);
        var check = engine.VerifySelection(model.AssetId, token).Verification;
        Assert.False(check.IsHealthy);
        Assert.Equal(AssetChangeState.Unchanged, check.PrimaryResult?.State);
        Assert.True(Assert.Single(check.DependencyResults).Result?.IsSameLengthHashMismatch);
        Assert.Equal(snapshot.Revision, engine.LoadSnapshot().Revision);
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("no-index")]
    [InlineData("swapped")]
    [InlineData("indexed-replacement")]
    [InlineData("missing")]
    [InlineData("rescan")]
    public void SelectionMoveKeepsTheOriginalTextureBinding(string scenario)
    {
        var token = TestContext.Current.CancellationToken;
        using var ws = new TempCatalogWorkspace("binding");
        var catalog = ws.CreateSubDirectory("catalog");
        var engine = new LocalAssetCatalogEngine(catalog);
        var first = ws.CreateSubDirectory("old");
        var next = ws.CreateSubDirectory("new");
        var model = Path.Combine(first, "model.pmx");
        var original = Path.Combine(first, "tex.png");
        var target = Path.Combine(next, "tex.png");
        File.WriteAllBytes(model, AssetCatalogTestFixtures.CreateMinimalPmxBytes(textures: ["tex.png"]));
        byte[] pixels = [11, 22, 33];
        if (scenario != "no-index") File.WriteAllBytes(original, pixels);
        var root = engine.AddLocalRoot(first, cancellationToken: token);
        engine.ScanLocalRoot(root.RootId, cancellationToken: token);
        var id = engine.LoadSnapshot().Assets.Single(a => a.FullPath == model).AssetId;
        var expected = Assert.Single(engine.VerifySelection(id, token).Asset.Dependencies).ExpectedDigest;
        Assert.Equal(scenario != "no-index", expected.HasValue);
        if (scenario == "indexed-replacement")
        {
            File.WriteAllBytes(target, [11, 22, 34]);
            var other = engine.AddLocalRoot(next, cancellationToken: token);
            engine.ScanLocalRoot(other.RootId, cancellationToken: token);
        }
        else if (scenario != "missing")
            File.WriteAllBytes(target, pixels);
        var destination = Path.Combine(next, "model.pmx");
        File.Move(model, destination);
        var before = engine.LoadSnapshot();
        var plan = engine.PlanAssetRelocation([id], new AssetRelocationScanOptions { SearchRoots = [next] }, token);
        var confirm = AssetRelocationConfirmation.ConfirmProposed(plan.Plan, [plan.StableIdsByAssetId[id]]);
        if (scenario == "swapped") Replace();
        var result = engine.CommitSelectionRelocation(plan, confirm, token);
        var reopened = new LocalAssetCatalogEngine(catalog);
        var snapshot = reopened.LoadSnapshot();
        if (scenario is "swapped" or "indexed-replacement" or "missing")
        {
            Assert.False(result.CommitResult.Committed);
            Assert.Equal(AssetRelocationCommitFailureReason.ToctouFingerprintMismatch, result.CommitResult.FailureReason);
            Assert.Equal(before.Revision, snapshot.Revision);
            Assert.Equal(model, snapshot.Assets.Single(a => a.AssetId == id).FullPath);
            Assert.Equal(before.Roots.Count, snapshot.Roots.Count);
            Assert.Empty(result.RelocatedAssetIds);
            return;
        }

        Assert.True(result.CommitResult.Committed);
        var moved = snapshot.Assets.Single(a => a.AssetId == id);
        Assert.Equal(destination, moved.FullPath);
        Assert.Equal(expected, Assert.Single(moved.Dependencies).ExpectedDigest);
        Assert.Equal(moved.Dependencies, moved.Metadata.Dependencies);
        Assert.True(reopened.VerifySelection(id, token).Verification.IsHealthy);
        if (scenario == "rescan")
        {
            Replace();
            reopened.ScanLocalRoot(moved.RootId, forceRehash: true, cancellationToken: token);
            var check = reopened.VerifySelection(id, token);
            Assert.Equal(expected, Assert.Single(check.Asset.Dependencies).ExpectedDigest);
            Assert.False(check.Verification.IsHealthy);
            Assert.True(Assert.Single(check.Verification.DependencyResults).Result?.IsSameLengthHashMismatch);
            return;
        }

        var undone = reopened.UndoAssetRelocation(result, token);
        Assert.Equal(model, undone.Assets.Single(a => a.AssetId == id).FullPath);
        Assert.Equal(before.Roots.Count, undone.Roots.Count);
        Assert.False(File.Exists(model));
        Assert.True(File.Exists(destination));
        Assert.Equal(pixels, File.ReadAllBytes(target));

        void Replace()
        {
            var stamp = File.GetLastWriteTimeUtc(target);
            File.WriteAllBytes(target, [11, 22, 34]);
            File.SetLastWriteTimeUtc(target, stamp);
        }
    }

    [Fact]
    public void UndoCannotOverwriteADifferentHeadAtTheSameRevision()
    {
        var token = TestContext.Current.CancellationToken;
        using var ws = new TempCatalogWorkspace("undo");
        var engine = new LocalAssetCatalogEngine(ws.CreateSubDirectory("catalog"));
        var source = ws.CreateSubDirectory("original");
        var folder = ws.CreateSubDirectory("destination");
        var original = Path.Combine(source, "actor.pmx");
        File.WriteAllBytes(original, AssetCatalogTestFixtures.CreateMinimalPmxBytes());
        var root = engine.AddLocalRoot(source, cancellationToken: token);
        engine.ScanLocalRoot(root.RootId, cancellationToken: token);
        var id = Assert.Single(engine.LoadSnapshot().Assets).AssetId;
        File.Move(original, Path.Combine(folder, "actor.pmx"));
        var plan = engine.PlanAssetRelocation([id], new AssetRelocationScanOptions { SearchRoots = [folder] }, token);
        var confirmation = AssetRelocationConfirmation.ConfirmProposed(plan.Plan, [plan.StableIdsByAssetId[id]]);
        var result = engine.CommitAssetRelocation(plan, confirmation, cancellationToken: token);
        Assert.True(result.CommitResult.Committed);
        engine.RecoverPreviousSnapshot(token);
        engine.SetFavorite(id, true, token);
        var head = engine.LoadSnapshot();
        Assert.Equal(result.Snapshot.Revision, head.Revision);
        Assert.Throws<AssetCatalogIntegrityException>(() => engine.UndoAssetRelocation(result, token));
        var after = engine.LoadSnapshot();
        Assert.Equal(head.Revision, after.Revision);
        Assert.True(Assert.Single(after.Assets).IsFavorite);
        Assert.Equal(original, after.Assets.Single().FullPath);
    }
}
