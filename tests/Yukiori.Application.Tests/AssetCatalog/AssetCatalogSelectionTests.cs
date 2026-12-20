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
