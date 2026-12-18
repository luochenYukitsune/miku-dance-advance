// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Xunit;
using Yukiori.Application.AssetCatalog;

namespace Yukiori.Application.Tests.AssetCatalog;

public sealed class ManagedAssetVaultTests
{
    // === Group 07: Content-addressed vault deduplication & same-name different-content non-overwrite ===

    [Fact]
    public void Group07_ManagedVaultDeduplicatesIdenticalContentAndNeverOverwritesSameNameDifferentContent()
    {
        using var ws = new TempCatalogWorkspace("vault-g7");
        string catalogDir = ws.CreateSubDirectory("catalog");
        string srcA = ws.CreateSubDirectory("srcA");
        string srcB = ws.CreateSubDirectory("srcB");

        byte[] pmxA = AssetCatalogTestFixtures.CreateMinimalPmxBytes(name: "DancerA", comment: "AAAA");
        byte[] pmxB = AssetCatalogTestFixtures.CreateMinimalPmxBytes(name: "DancerB", comment: "BBBB");
        // Verify same byte length, different SHA-256 (classic same-name same-length collision test)
        Assert.Equal(pmxA.Length, pmxB.Length);
        string shaA = AssetCatalogFileSystem.ComputeBytesSha256Hex(pmxA);
        string shaB = AssetCatalogFileSystem.ComputeBytesSha256Hex(pmxB);
        Assert.NotEqual(shaA, shaB);

        string fileA1 = Path.Combine(srcA, "dancer.pmx");
        string fileA2 = Path.Combine(srcA, "dancer_duplicate.pmx");
        string fileB = Path.Combine(srcB, "dancer.pmx");
        File.WriteAllBytes(fileA1, pmxA);
        File.WriteAllBytes(fileA2, pmxA);
        File.WriteAllBytes(fileB, pmxB);

        var engine = new LocalAssetCatalogEngine(catalogDir);

        // 1. Initial import of DancerA
        ManagedVaultImportResult res1 = engine.ImportToManagedVault(fileA1, new ManagedVaultImportOptions
        {
            InitialTags = ["character", "v1"]
        }, TestContext.Current.CancellationToken);
        Assert.False(res1.WasDeduplicated);
        Assert.Equal(shaA, res1.Asset.Digest.Sha256Hex);
        Assert.True(File.Exists(res1.StoredBlobPath));

        // 2. Re-import identical bytes under another name -> deduplicated, same AssetId & single blob
        ManagedVaultImportResult resDup = engine.ImportToManagedVault(fileA2, new ManagedVaultImportOptions
        {
            InitialTags = ["extra"]
        }, TestContext.Current.CancellationToken);
        Assert.True(resDup.WasDeduplicated);
        Assert.Equal(res1.Asset.AssetId, resDup.Asset.AssetId);
        Assert.Equal(res1.StoredBlobPath, resDup.StoredBlobPath);
        Assert.Contains("extra", resDup.Asset.Tags);

        // 3. Import same filename "dancer.pmx" with DIFFERENT bytes (same length!) -> MUST NOT overwrite DancerA
        ManagedVaultImportResult resB = engine.ImportToManagedVault(fileB, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(resB.WasDeduplicated);
        Assert.NotEqual(res1.Asset.AssetId, resB.Asset.AssetId);
        Assert.NotEqual(res1.StoredBlobPath, resB.StoredBlobPath);
        Assert.Equal(shaB, resB.Asset.Digest.Sha256Hex);

        // Verify BOTH blobs coexist intact on disk with exact original bytes
        Assert.Equal(pmxA, File.ReadAllBytes(res1.StoredBlobPath));
        Assert.Equal(pmxB, File.ReadAllBytes(resB.StoredBlobPath));

        AssetCatalogSnapshot snap = engine.LoadSnapshot();
        Assert.Equal(2, snap.Assets.Count);
    }

    // === Group 08: Missing-dependency policy & ../ path traversal rejection ===

    [Fact]
    public void Group08_MissingDependencyPolicyAndParentTraversalRejection()
    {
        using var ws = new TempCatalogWorkspace("vault-g8");
        string catalogDir = ws.CreateSubDirectory("catalog");
        string srcRoot = ws.CreateSubDirectory("src");
        string subModelDir = ws.CreateSubDirectory("src", "model");

        // Case 1: PMX referencing missing in-tree texture
        string missingTexPmx = Path.Combine(subModelDir, "missing_dep.pmx");
        File.WriteAllBytes(missingTexPmx, AssetCatalogTestFixtures.CreateMinimalPmxBytes(
            name: "Incomplete",
            textures: ["tex/missing.png"]));

        var engine = new LocalAssetCatalogEngine(catalogDir);

        // FailClosed rejects and commits zero assets
        Assert.Throws<AssetCatalogException>(() =>
            engine.ImportToManagedVault(missingTexPmx, new ManagedVaultImportOptions
            {
                SourceRootDirectory = srcRoot,
                MissingDependencyPolicy = MissingDependencyPolicy.FailClosed
            }, TestContext.Current.CancellationToken));
        Assert.Empty(engine.LoadSnapshot().Assets);

        // ImportWithMissingDiagnostics imports primary and records missing dependency cleanly
        ManagedVaultImportResult diagResult = engine.ImportToManagedVault(missingTexPmx, new ManagedVaultImportOptions
        {
            SourceRootDirectory = srcRoot,
            MissingDependencyPolicy = MissingDependencyPolicy.ImportWithMissingDiagnostics
        }, TestContext.Current.CancellationToken);
        Assert.Single(diagResult.MissingDependencies);
        Assert.Equal("model/tex/missing.png", diagResult.MissingDependencies[0].NormalizedRelativePath);
        Assert.Equal(AssetDependencyStatus.Missing, diagResult.MissingDependencies[0].Status);

        // Case 2: PMX referencing ../../outside_secret.png -> ALWAYS rejected under BOTH policies
        File.WriteAllBytes(ws.SubPath("outside_secret.png"), [1, 2, 3, 4]);
        string escapePmx = Path.Combine(subModelDir, "escape.pmx");
        File.WriteAllBytes(escapePmx, AssetCatalogTestFixtures.CreateMinimalPmxBytes(
            name: "Escaper",
            textures: ["../../outside_secret.png"]));

        Assert.Throws<AssetCatalogSecurityException>(() =>
            engine.ImportToManagedVault(escapePmx, new ManagedVaultImportOptions
            {
                SourceRootDirectory = srcRoot,
                MissingDependencyPolicy = MissingDependencyPolicy.FailClosed
            }, TestContext.Current.CancellationToken));

        Assert.Throws<AssetCatalogSecurityException>(() =>
            engine.ImportToManagedVault(escapePmx, new ManagedVaultImportOptions
            {
                SourceRootDirectory = srcRoot,
                MissingDependencyPolicy = MissingDependencyPolicy.ImportWithMissingDiagnostics
            }, TestContext.Current.CancellationToken));
    }
}
