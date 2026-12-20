// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Reflection;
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
        Assert.Equal(shaA, res1.Asset.Digest.Digest);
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
        Assert.Equal(shaB, resB.Asset.Digest.Digest);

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

    [Fact]
    public void Group07_PreRenameExpectedDigestPreventsBlobPollutionAndConcurrentImportIsIdempotent()
    {
        using var ws = new TempCatalogWorkspace("vault-b-blk1");
        string srcDir = ws.CreateSubDirectory("src");
        string vaultDir = ws.CreateSubDirectory("vault");

        byte[] contentA = AssetCatalogTestFixtures.CreateMinimalPmxBytes(name: "ContentA", comment: "AAAA");
        byte[] contentB = AssetCatalogTestFixtures.CreateMinimalPmxBytes(name: "ContentB", comment: "BBBB");
        AssetContentFingerprint expectedDigestA = AssetContentFingerprint.CreateSha256(
            contentA.Length,
            AssetCatalogFileSystem.ComputeBytesSha256Hex(contentA));

        string srcFile = Path.Combine(srcDir, "mutated.pmx");
        File.WriteAllBytes(srcFile, contentB); // Source changed to B while caller expects A (simulated TOCTOU)

        string targetBlob = Path.Combine(vaultDir, "blobs", expectedDigestA.Digest[..2], expectedDigestA.Digest + ".pmx");

        // B-BLK-1: Pre-rename expectedDigest check MUST throw without creating/polluting targetBlob or leaving .tmp files.
        Assert.Throws<AssetCatalogSecurityException>(() =>
            AssetCatalogFileSystem.CopyFileAtomicallyWithDigest(
                srcFile,
                targetBlob,
                cancellationToken: TestContext.Current.CancellationToken,
                sourceStopAtRoot: srcDir,
                destinationStopAtRoot: vaultDir,
                expectedDigest: expectedDigestA,
                overwrite: false));

        Assert.False(File.Exists(targetBlob));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(targetBlob)!, "*.tmp"));

        // B-BLK-1: Concurrent idempotent vault imports of identical bytes across threads MUST all succeed cleanly.
        string validFile = Path.Combine(srcDir, "concurrent.pmx");
        File.WriteAllBytes(validFile, contentA);
        var vault = new ManagedAssetVault(vaultDir);

        var results = new ManagedVaultImportResult[4];
        Parallel.For(0, results.Length, i =>
        {
            results[i] = vault.ImportFile(
                validFile,
                options: new ManagedVaultImportOptions { SourceRootDirectory = srcDir },
                cancellationToken: TestContext.Current.CancellationToken);
        });

        Assert.All(results, r =>
        {
            Assert.Equal(expectedDigestA, r.Asset.Digest);
            Assert.True(File.Exists(r.StoredBlobPath));
        });
        Assert.Equal(contentA, File.ReadAllBytes(results[0].StoredBlobPath));
    }

    [Fact]
    public void Group08_FailedDependencyStageRollsBackBlobsAndHealsMissingDependenciesOnReimport()
    {
        using var ws = new TempCatalogWorkspace("vault-rollback");
        string vaultDir = ws.CreateSubDirectory("vault");
        string srcRoot = ws.CreateSubDirectory("src");
        string texDir = ws.CreateSubDirectory("src", "tex");

        // 1. FailClosed leaves zero files under blobs/
        string pmxMissing = Path.Combine(srcRoot, "need_tex.pmx");
        File.WriteAllBytes(pmxMissing, AssetCatalogTestFixtures.CreateMinimalPmxBytes(
            name: "NeedsTex",
            textures: ["tex/albedo.png"]));

        var vault = new ManagedAssetVault(vaultDir);
        Assert.Throws<AssetCatalogException>(() =>
            vault.ImportFile(pmxMissing, options: new ManagedVaultImportOptions
            {
                SourceRootDirectory = srcRoot,
                MissingDependencyPolicy = MissingDependencyPolicy.FailClosed
            }, cancellationToken: TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(vault.BlobsDirectory));

        // 2. Step 5 failure (dependency exceeds MaxAssetFileBytes after Step 4 wrote primary blob) rolls back primary blob!
        byte[] pmxBytes = AssetCatalogTestFixtures.CreateMinimalPmxBytes(name: "BigDepModel", textures: ["tex/huge.png"]);
        string bigDepPmx = Path.Combine(srcRoot, "big_dep.pmx");
        File.WriteAllBytes(bigDepPmx, pmxBytes);
        File.WriteAllBytes(Path.Combine(texDir, "huge.png"), new byte[pmxBytes.Length + 256]);

        var tightVault = new ManagedAssetVault(
            ws.CreateSubDirectory("vault-tight"),
            new AssetCatalogLimits { MaxAssetFileBytes = pmxBytes.Length + 32 });

        Assert.Throws<InvalidDataException>(() =>
            tightVault.ImportFile(bigDepPmx, options: new ManagedVaultImportOptions
            {
                SourceRootDirectory = srcRoot,
                MissingDependencyPolicy = MissingDependencyPolicy.FailClosed
            }, cancellationToken: TestContext.Current.CancellationToken));

        string[] leftoverBlobs = Directory.Exists(tightVault.BlobsDirectory)
            ? Directory.GetFiles(tightVault.BlobsDirectory, "*", SearchOption.AllDirectories)
            : [];
        Assert.Empty(leftoverBlobs);

        // 3. Invalid single-dot extension and illegal dependency extension are rejected before writing blobs.
        AssetContentFingerprint sampleDigest = AssetContentFingerprint.CreateSha256(
            pmxBytes.Length,
            AssetCatalogFileSystem.ComputeBytesSha256Hex(pmxBytes));
        Assert.Throws<AssetCatalogSecurityException>(() => vault.GetBlobRelativePath(sampleDigest, "."));

        string badExtPmx = Path.Combine(srcRoot, "bad_dep_ext.pmx");
        File.WriteAllBytes(badExtPmx, AssetCatalogTestFixtures.CreateMinimalPmxBytes(name: "BadExt", textures: ["tex/bad.png_1"]));
        File.WriteAllBytes(Path.Combine(texDir, "bad.png_1"), [1, 2, 3]);
        Assert.Throws<AssetCatalogSecurityException>(() =>
            vault.ImportFile(badExtPmx, options: new ManagedVaultImportOptions { SourceRootDirectory = srcRoot }, cancellationToken: TestContext.Current.CancellationToken));
        Assert.False(Directory.Exists(vault.BlobsDirectory));

        // 4. B-NBLK-3: Missing dependency imported with ImportWithMissingDiagnostics clears external ResolvedFullPath,
        //    and re-importing after supplying the texture heals the existing record's dependency to Resolved.
        ManagedVaultImportResult firstImport = vault.ImportFile(pmxMissing, options: new ManagedVaultImportOptions
        {
            SourceRootDirectory = srcRoot,
            MissingDependencyPolicy = MissingDependencyPolicy.ImportWithMissingDiagnostics
        }, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Single(firstImport.MissingDependencies);
        Assert.Null(firstImport.Asset.Dependencies[0].ResolvedFullPath);
        Assert.Equal(AssetDependencyStatus.Missing, firstImport.Asset.Dependencies[0].Status);

        File.WriteAllBytes(Path.Combine(texDir, "albedo.png"), [0x89, 0x50, 0x4E, 0x47]);
        ManagedVaultImportResult healedImport = vault.ImportFile(
            pmxMissing,
            existingVaultAssets: [firstImport.Asset],
            options: new ManagedVaultImportOptions { SourceRootDirectory = srcRoot },
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(healedImport.WasDeduplicated);
        Assert.Equal(firstImport.Asset.AssetId, healedImport.Asset.AssetId);
        Assert.Equal(AssetDependencyStatus.Resolved, healedImport.Asset.Dependencies[0].Status);
        Assert.NotNull(healedImport.Asset.Dependencies[0].ExpectedDigest);
    }

    [Fact]
    public void Group08_GetBlobPathsValidateFingerprintAndRejectDefaultIncompleteOrTraversalDigest()
    {
        using var ws = new TempCatalogWorkspace("vault-digest-validation");
        var vault = new ManagedAssetVault(ws.CreateSubDirectory("vault"));
        string validHex = new('a', 64);

        // 1. Default uninitialized struct must fail validation with ArgumentException (not NullReferenceException / ArgumentOutOfRangeException).
        Assert.Throws<ArgumentException>(() => vault.GetBlobRelativePath(default, ".pmx"));
        Assert.Throws<ArgumentException>(() => vault.GetBlobFullPath(default, ".pmx"));

        // 2. Partially initialized structs missing Algorithm or Digest must be rejected.
        var missingAlgorithm = new AssetContentFingerprint { Digest = validHex };
        Assert.Throws<ArgumentException>(() => vault.GetBlobRelativePath(missingAlgorithm, ".pmx"));
        Assert.Throws<ArgumentException>(() => vault.GetBlobFullPath(missingAlgorithm, ".pmx"));

        var missingDigest = new AssetContentFingerprint { Algorithm = AssetContentFingerprint.Sha256Algorithm };
        Assert.Throws<ArgumentException>(() => vault.GetBlobRelativePath(missingDigest, ".pmx"));
        Assert.Throws<ArgumentException>(() => vault.GetBlobFullPath(missingDigest, ".pmx"));

        // 3. Corrupted/malicious backing fields containing path separators, "..", uppercase hex, wrong length, or unknown algorithm must be rejected.
        (string? Algorithm, string? Digest)[] maliciousCases =
        [
            (AssetContentFingerprint.Sha256Algorithm, "../../escape"),
            (AssetContentFingerprint.Sha256Algorithm, "aa/../../outside"),
            (AssetContentFingerprint.Sha256Algorithm, "..\\..\\escape"),
            (AssetContentFingerprint.Sha256Algorithm, "ab"),
            (AssetContentFingerprint.Sha256Algorithm, new string('A', 64)),
            ("md5", validHex),
            (null, "../../escape")
        ];

        foreach ((string? alg, string? rawDigest) in maliciousCases)
        {
            AssetContentFingerprint forged = ForgeFingerprint(alg, 16, rawDigest);
            Assert.Throws<ArgumentException>(() => vault.GetBlobRelativePath(forged, ".pmx"));
            Assert.Throws<ArgumentException>(() => vault.GetBlobFullPath(forged, ".pmx"));
        }

        // 4. Valid 64-char lowercase SHA-256 fingerprint produces canonical relative & contained full path.
        AssetContentFingerprint valid = AssetContentFingerprint.CreateSha256(16, validHex);
        Assert.Equal($"blobs/aa/{validHex}.pmx", vault.GetBlobRelativePath(valid, ".pmx"));
        string fullPath = vault.GetBlobFullPath(valid, ".pmx");
        Assert.True(AssetCatalogFileSystem.IsPathWithinRoot(vault.BlobsDirectory, fullPath));
    }

    private static AssetContentFingerprint ForgeFingerprint(string? algorithm, long length, string? digest)
    {
        object boxed = default(AssetContentFingerprint);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(AssetContentFingerprint).GetField("algorithm", flags)!.SetValue(boxed, algorithm);
        typeof(AssetContentFingerprint).GetField("length", flags)!.SetValue(boxed, length);
        typeof(AssetContentFingerprint).GetField("digest", flags)!.SetValue(boxed, digest);
        return (AssetContentFingerprint)boxed;
    }
}
