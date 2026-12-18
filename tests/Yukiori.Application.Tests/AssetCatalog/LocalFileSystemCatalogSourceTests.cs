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

    [Fact]
    public void Group09_CorruptedAssetIsNotPromotedToAvailableAcrossOfflineRemountCycle()
    {
        // C-BLK-3: Corrupted asset MUST preserve Corrupted status across offline -> remount,
        // and even a legacy snapshot marking it OfflineRoot with ParseSucceeded=false MUST NOT promote it to Available.
        using var ws = new TempCatalogWorkspace("local-c-blk3");
        string catalogDir = ws.CreateSubDirectory("catalog");
        string rootDir = ws.CreateSubDirectory("library");

        File.WriteAllBytes(Path.Combine(rootDir, "good.pmx"), AssetCatalogTestFixtures.CreateMinimalPmxBytes(name: "Healthy"));
        File.WriteAllBytes(Path.Combine(rootDir, "broken.pmx"), [0x01, 0x02, 0x03, 0x04]);

        CancellationToken ct = TestContext.Current.CancellationToken;
        var engine = new LocalAssetCatalogEngine(catalogDir);
        AssetCatalogRootRecord root = engine.AddLocalRoot(rootDir, "Lib", cancellationToken: ct);

        LocalRootIndexResult scan1 = engine.ScanLocalRoot(root.RootId, cancellationToken: ct);
        AssetRecord good1 = scan1.Snapshot.Assets.Single(a => a.RelativePath == "good.pmx");
        AssetRecord broken1 = scan1.Snapshot.Assets.Single(a => a.RelativePath == "broken.pmx");
        Assert.Equal(AssetAvailabilityStatus.Available, good1.Availability);
        Assert.Equal(AssetAvailabilityStatus.Corrupted, broken1.Availability);
        Assert.False(broken1.Metadata.ParseSucceeded);

        // Unmount root -> good becomes OfflineRoot, broken REMAINS Corrupted.
        string parkedDir = ws.SubPath("library_offline");
        Directory.Move(rootDir, parkedDir);

        LocalRootIndexResult offlineScan = engine.ScanLocalRoot(root.RootId, cancellationToken: ct);
        Assert.True(offlineScan.IsOffline);
        Assert.Equal(AssetAvailabilityStatus.OfflineRoot, offlineScan.Snapshot.Assets.Single(a => a.AssetId == good1.AssetId).Availability);
        Assert.Equal(AssetAvailabilityStatus.Corrupted, offlineScan.Snapshot.Assets.Single(a => a.AssetId == broken1.AssetId).Availability);

        // Remount root -> good returns to Available, broken STAYS Corrupted.
        Directory.Move(parkedDir, rootDir);
        LocalRootIndexResult remountScan = engine.ScanLocalRoot(root.RootId, cancellationToken: ct);
        Assert.Equal(AssetAvailabilityStatus.Available, remountScan.Snapshot.Assets.Single(a => a.AssetId == good1.AssetId).Availability);
        AssetRecord brokenAfterRemount = remountScan.Snapshot.Assets.Single(a => a.AssetId == broken1.AssetId);
        Assert.Equal(AssetAvailabilityStatus.Corrupted, brokenAfterRemount.Availability);
        Assert.False(brokenAfterRemount.Metadata.ParseSucceeded);

        // Also test legacy snapshot where broken.pmx was previously overwritten to OfflineRoot while ParseSucceeded == false.
        AssetCatalogSnapshot legacyOffline = remountScan.Snapshot with
        {
            Assets = remountScan.Snapshot.Assets.Select(a =>
                a.AssetId == broken1.AssetId ? a with { Availability = AssetAvailabilityStatus.OfflineRoot } : a).ToArray()
        };
        var source = new LocalFileSystemCatalogSource();
        LocalRootIndexResult legacyRemount = source.IndexRootIncrementally(legacyOffline, root, cancellationToken: ct);
        AssetRecord brokenAfterLegacy = legacyRemount.Snapshot.Assets.Single(a => a.AssetId == broken1.AssetId);
        Assert.Equal(AssetAvailabilityStatus.Corrupted, brokenAfterLegacy.Availability);
        Assert.False(brokenAfterLegacy.Metadata.ParseSucceeded);
    }

    [Fact]
    public void Group09_AclDeniedOrLockedSingleFileIsIsolatedWithoutAbortingRootScan()
    {
        // C-BLK-2: A single UnauthorizedAccessException (ACL-denied) or locked file in a readable directory
        // MUST be isolated in Parallel.For without aborting the entire root scan.
        using var ws = new TempCatalogWorkspace("local-c-blk2");
        string catalogDir = ws.CreateSubDirectory("catalog");
        string rootDir = ws.CreateSubDirectory("library");

        string goodA = Path.Combine(rootDir, "a_good.pmx");
        string deniedFile = Path.Combine(rootDir, "b_denied.pmx");
        string lockedFile = Path.Combine(rootDir, "c_locked.pmx");
        string goodD = Path.Combine(rootDir, "d_good.pmx");

        File.WriteAllBytes(goodA, AssetCatalogTestFixtures.CreateMinimalPmxBytes(name: "GoodA"));
        File.WriteAllBytes(deniedFile, AssetCatalogTestFixtures.CreateMinimalPmxBytes(name: "DeniedB"));
        File.WriteAllBytes(lockedFile, AssetCatalogTestFixtures.CreateMinimalPmxBytes(name: "LockedC"));
        File.WriteAllBytes(goodD, AssetCatalogTestFixtures.CreateMinimalPmxBytes(name: "GoodD"));

        // Deterministically throw UnauthorizedAccessException for b_denied.pmx inside Parallel.For via the internal seam
        // (zero external processes, portable across Windows/Linux/macOS), alongside a real FileShare.None locked file.
        string canonicalDenied = AssetCatalogFileSystem.NormalizeFullPath(deniedFile);
        var faultInjectedSource = new LocalFileSystemCatalogSource((path, limits, token, stopAtRoot) =>
        {
            if (string.Equals(path, canonicalDenied, AssetCatalogFileSystem.PathComparison))
                throw new UnauthorizedAccessException($"Access denied for '{path}'.");

            return AssetCatalogFileSystem.ComputeFileDigestVerified(path, limits, token, stopAtRoot);
        });

        using (new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            CancellationToken ct = TestContext.Current.CancellationToken;
            var engine = new LocalAssetCatalogEngine(catalogDir, localSource: faultInjectedSource);
            AssetCatalogRootRecord root = engine.AddLocalRoot(rootDir, "ACL Lib", cancellationToken: ct);

            LocalRootIndexResult result = engine.ScanLocalRoot(root.RootId, cancellationToken: ct);
            Assert.False(result.IsOffline);

            AssetRecord recA = result.Snapshot.Assets.Single(a => a.RelativePath == "a_good.pmx");
            AssetRecord recDenied = result.Snapshot.Assets.Single(a => a.RelativePath == "b_denied.pmx");
            AssetRecord recLocked = result.Snapshot.Assets.Single(a => a.RelativePath == "c_locked.pmx");
            AssetRecord recD = result.Snapshot.Assets.Single(a => a.RelativePath == "d_good.pmx");

            Assert.Equal(AssetAvailabilityStatus.Available, recA.Availability);
            Assert.Equal(AssetAvailabilityStatus.Available, recD.Availability);
            Assert.Equal(AssetAvailabilityStatus.Corrupted, recLocked.Availability);
            Assert.Equal(AssetAvailabilityStatus.SecurityRejected, recDenied.Availability);
            Assert.False(recDenied.Metadata.ParseSucceeded);
            Assert.Contains(result.Diagnostics, d => d.Contains("b_denied.pmx", StringComparison.Ordinal));
        }

        // C-NBLK-4: Filtered-out files MUST NOT falsely set TruncatedByBudget when IncludeExtensions is active.
        string budgetRootDir = ws.CreateSubDirectory("budget-lib");
        File.WriteAllBytes(Path.Combine(budgetRootDir, "a.pmx"), AssetCatalogTestFixtures.CreateMinimalPmxBytes(name: "One"));
        File.WriteAllText(Path.Combine(budgetRootDir, "z_ignored.txt"), "ignored");
        var budgetSource = new LocalFileSystemCatalogSource();
        var budgetRoot = new AssetCatalogRootRecord
        {
            RootId = "budget-r",
            DisplayName = "Budget",
            RootPath = budgetRootDir,
            SourceKind = AssetSourceKind.LocalFileSystem
        };
        AssetSourceScanResult budgetScan = budgetSource.Scan(budgetRoot, new AssetSourceScanOptions
        {
            Limits = new AssetCatalogLimits { MaxScannedFiles = 1 },
            IncludeExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".pmx" }
        }, TestContext.Current.CancellationToken);
        Assert.Single(budgetScan.Files);
        Assert.False(budgetScan.TruncatedByBudget);
    }
}
