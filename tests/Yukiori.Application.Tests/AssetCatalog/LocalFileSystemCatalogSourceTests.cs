// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Xunit;
using Yukiori.Application.AssetCatalog;

namespace Yukiori.Application.Tests.AssetCatalog;

public sealed class LocalFileSystemCatalogSourceTests
{
    // === Group 09: In-place incremental indexing & offline-root metadata preservation ===

    [Fact]
    public void Group09_IncrementalIndexingAndOfflineRootPreservesAllMetadataAndCuration()
    {
        using var ws = new TempCatalogWorkspace("local-g9");
        string catalogDir = ws.CreateSubDirectory("catalog");
        string rootDir = ws.CreateSubDirectory("library");

        string pmxPath = Path.Combine(rootDir, "hero.pmx");
        string vmdPath = Path.Combine(rootDir, "dance.vmd");
        string vpdPath = Path.Combine(rootDir, "pose.vpd");
        File.WriteAllBytes(pmxPath, AssetCatalogTestFixtures.CreateMinimalPmxBytes(name: "HeroV1"));
        File.WriteAllBytes(vmdPath, AssetCatalogTestFixtures.CreateMinimalVmdBytes(lastFrame: 30));
        File.WriteAllBytes(vpdPath, AssetCatalogTestFixtures.CreateMinimalVpdBytes());

        CancellationToken ct = TestContext.Current.CancellationToken;
        var engine = new LocalAssetCatalogEngine(catalogDir);
        AssetCatalogRootRecord root = engine.AddLocalRoot(rootDir, "Removable Library", cancellationToken: ct);

        // 1. Initial scan indexes 3 assets
        LocalRootIndexResult scan1 = engine.ScanLocalRoot(root.RootId, cancellationToken: ct);
        Assert.False(scan1.IsOffline);
        Assert.Equal(3, scan1.AddedCount);
        Assert.Equal(0, scan1.UpdatedCount);
        Assert.Equal(0, scan1.UnchangedCount);
        Assert.Equal(0, scan1.MissingCount);

        AssetRecord hero = scan1.Snapshot.Assets.Single(a => a.RelativePath == "hero.pmx");
        engine.UpdateAssetTags(hero.AssetId, ["idol", "main"], ct);
        engine.SetFavorite(hero.AssetId, true, ct);

        // 2. Second scan with no disk changes skips hashing incrementally and keeps tags/favorites
        LocalRootIndexResult scan2 = engine.ScanLocalRoot(root.RootId, cancellationToken: ct);
        Assert.Equal(0, scan2.AddedCount);
        Assert.Equal(0, scan2.UpdatedCount);
        Assert.Equal(3, scan2.UnchangedCount);
        AssetRecord heroAfterScan2 = scan2.Snapshot.Assets.Single(a => a.AssetId == hero.AssetId);
        Assert.True(heroAfterScan2.IsFavorite);
        Assert.Contains("idol", heroAfterScan2.Tags);

        // 3. Modify hero.pmx on disk -> incremental update updates digest while preserving AssetId/tags/favorite
        byte[] heroV2Bytes = AssetCatalogTestFixtures.CreateMinimalPmxBytes(name: "HeroV2", comment: "Updated model bytes");
        File.WriteAllBytes(pmxPath, heroV2Bytes);
        File.SetLastWriteTimeUtc(pmxPath, DateTime.UtcNow.AddSeconds(5));

        LocalRootIndexResult scan3 = engine.ScanLocalRoot(root.RootId, cancellationToken: ct);
        Assert.Equal(0, scan3.AddedCount);
        Assert.Equal(1, scan3.UpdatedCount);
        Assert.Equal(2, scan3.UnchangedCount);
        AssetRecord heroAfterScan3 = scan3.Snapshot.Assets.Single(a => a.AssetId == hero.AssetId);
        Assert.Equal(AssetCatalogFileSystem.ComputeBytesSha256Hex(heroV2Bytes), heroAfterScan3.Digest.Sha256Hex);
        Assert.True(heroAfterScan3.IsFavorite);
        Assert.Contains("idol", heroAfterScan3.Tags);

        // 4. Simulate offline root (unmount/move away) -> preserves ALL metadata, tags, favorites, digests
        string parkedDir = ws.SubPath("library_unmounted");
        Directory.Move(rootDir, parkedDir);

        LocalRootIndexResult offlineScan = engine.ScanLocalRoot(root.RootId, cancellationToken: ct);
        Assert.True(offlineScan.IsOffline);
        Assert.True(offlineScan.Root.IsOffline);
        Assert.Equal(3, offlineScan.Snapshot.Assets.Count);
        Assert.All(offlineScan.Snapshot.Assets, a => Assert.Equal(AssetAvailabilityStatus.OfflineRoot, a.Availability));

        AssetRecord offlineHero = offlineScan.Snapshot.Assets.Single(a => a.AssetId == hero.AssetId);
        Assert.True(offlineHero.IsFavorite);
        Assert.Contains("idol", offlineHero.Tags);
        Assert.Equal(heroAfterScan3.Digest, offlineHero.Digest);

        // 5. Remount root -> assets return to Available with 0 data loss
        Directory.Move(parkedDir, rootDir);
        LocalRootIndexResult remountScan = engine.ScanLocalRoot(root.RootId, cancellationToken: ct);
        Assert.False(remountScan.IsOffline);
        Assert.All(remountScan.Snapshot.Assets, a => Assert.Equal(AssetAvailabilityStatus.Available, a.Availability));
    }
}
