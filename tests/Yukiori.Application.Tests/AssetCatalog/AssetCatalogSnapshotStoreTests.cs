// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text;
using System.Text.Json;
using Xunit;
using Yukiori.Application.AssetCatalog;

namespace Yukiori.Application.Tests.AssetCatalog;

public sealed class AssetCatalogSnapshotStoreTests
{
    // === Group 05: Content-addressed atomic commit, fail-closed tamper rejection & explicit previous recovery ===

    [Fact]
    public void Group05_AtomicCommitFailClosedTamperRejectionAndExplicitPreviousRecovery()
    {
        using var ws = new TempCatalogWorkspace("snap-g5");
        string catalogDir = ws.CreateSubDirectory("catalog");
        var store = new AssetCatalogSnapshotStore(catalogDir);

        Assert.Null(store.TryLoadCurrent());

        // Commit rev 1
        AssetCatalogSnapshot snap1 = AssetCatalogSnapshot.CreateEmpty() with
        {
            Roots =
            [
                new AssetCatalogRootRecord
                {
                    RootId = "r1",
                    DisplayName = "Root One",
                    RootPath = ws.CreateSubDirectory("r1"),
                    SourceKind = AssetSourceKind.LocalFileSystem,
                    AddedAtUtc = DateTimeOffset.UtcNow
                }
            ]
        };
        AssetCatalogCommitResult commit1 = store.Commit(snap1, expectedRevision: 0, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1L, commit1.Head.Revision);
        Assert.Null(commit1.Head.PreviousSnapshotSha256);
        Assert.True(File.Exists(commit1.SnapshotFilePath));

        byte[] snap1Bytes = File.ReadAllBytes(commit1.SnapshotFilePath);
        Assert.Equal(commit1.Head.SnapshotSha256, AssetCatalogFileSystem.ComputeBytesSha256Hex(snap1Bytes));
        Assert.Equal(snap1Bytes.LongLength, commit1.Head.SnapshotByteLength);

        // Optimistic CAS mismatch is rejected
        Assert.Throws<AssetCatalogIntegrityException>(() => store.Commit(snap1, expectedRevision: 0, cancellationToken: TestContext.Current.CancellationToken));

        // Commit rev 2
        AssetCatalogSnapshot snap2 = commit1.Snapshot with
        {
            Roots =
            [
                .. commit1.Snapshot.Roots,
                new AssetCatalogRootRecord
                {
                    RootId = "r2",
                    DisplayName = "Root Two",
                    RootPath = ws.CreateSubDirectory("r2"),
                    SourceKind = AssetSourceKind.LocalFileSystem,
                    AddedAtUtc = DateTimeOffset.UtcNow
                }
            ]
        };
        AssetCatalogCommitResult commit2 = store.Commit(snap2, expectedRevision: 1, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(2L, commit2.Head.Revision);
        Assert.Equal(commit1.Head.SnapshotSha256, commit2.Head.PreviousSnapshotSha256);
        Assert.Equal(1L, commit2.Head.PreviousRevision);
        Assert.Equal(2, store.LoadCurrent().Roots.Count);

        // Tamper 1 byte of rev 2 snapshot -> LoadCurrent MUST fail closed (never silently fall back to rev 1)
        byte[] tampered = File.ReadAllBytes(commit2.SnapshotFilePath);
        tampered[^1] = tampered[^1] == (byte)' ' ? (byte)'\n' : (byte)' ';
        File.WriteAllBytes(commit2.SnapshotFilePath, tampered);

        Assert.Throws<AssetCatalogIntegrityException>(() => store.LoadCurrent());
        Assert.Throws<AssetCatalogIntegrityException>(() => store.TryLoadCurrent());

        // Explicit recovery restores rev 1 cleanly and verifies rev 1 SHA-256
        AssetCatalogRecoveryResult recovered = store.RecoverPreviousSnapshot(TestContext.Current.CancellationToken);
        Assert.Equal(1L, recovered.RecoveredHead.Revision);
        Assert.Equal(commit1.Head.SnapshotSha256, recovered.RecoveredHead.SnapshotSha256);
        Assert.Single(recovered.RecoveredSnapshot.Roots);
        Assert.Equal("r1", recovered.RecoveredSnapshot.Roots[0].RootId);

        // Subsequent LoadCurrent succeeds on recovered head
        AssetCatalogSnapshot reloaded = store.LoadCurrent();
        Assert.Equal(1L, reloaded.Revision);
        Assert.Single(reloaded.Roots);

        // Retention pruning: with MaxRetainedSnapshots = 2, committing 4 distinct revisions retains at most 2 snapshots (current + previous)
        string pruneDir = ws.CreateSubDirectory("catalog-prune");
        var pruneStore = new AssetCatalogSnapshotStore(pruneDir, new AssetCatalogLimits { MaxRetainedSnapshots = 2 });
        AssetCatalogCommitResult? prevCommit = null;
        for (int i = 1; i <= 4; i++)
        {
            AssetCatalogSnapshot s = (prevCommit?.Snapshot ?? AssetCatalogSnapshot.CreateEmpty()) with
            {
                Roots =
                [
                    new AssetCatalogRootRecord
                    {
                        RootId = $"r{i}",
                        DisplayName = $"Root {i}",
                        RootPath = ws.CreateSubDirectory($"pr{i}"),
                        SourceKind = AssetSourceKind.LocalFileSystem,
                        AddedAtUtc = DateTimeOffset.UtcNow
                    }
                ]
            };
            prevCommit = pruneStore.Commit(s, expectedRevision: i - 1, cancellationToken: TestContext.Current.CancellationToken);
        }

        string[] retainedFiles = Directory.GetFiles(pruneStore.SnapshotsDirectoryPath, "*.json");
        Assert.Equal(2, retainedFiles.Length);
        Assert.True(File.Exists(pruneStore.GetSnapshotFilePath(prevCommit!.Head.SnapshotSha256)));
        Assert.True(File.Exists(pruneStore.GetSnapshotFilePath(prevCommit.Head.PreviousSnapshotSha256!)));
    }

    // === Group 06: Lossless unknown extensions round-trip & minimumReaderVersion gate ===

    [Fact]
    public void Group06_LosslessUnknownExtensionsRoundTripAndMinimumReaderVersionGate()
    {
        using var ws = new TempCatalogWorkspace("snap-g6");
        string catalogDir = ws.CreateSubDirectory("catalog");
        var store = new AssetCatalogSnapshotStore(catalogDir);

        using JsonDocument extDoc = JsonDocument.Parse("""
        {
          "org.example.customScore": 42.5,
          "org.example.nested": { "flag": true, "items": ["a", "b", 3] }
        }
        """);
        var extensions = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (JsonProperty p in extDoc.RootElement.EnumerateObject())
            extensions[p.Name] = p.Value.Clone();

        string rootPath = ws.CreateSubDirectory("r1");
        var root = new AssetCatalogRootRecord
        {
            RootId = "r1",
            DisplayName = "Ext Root",
            RootPath = rootPath,
            SourceKind = AssetSourceKind.LocalFileSystem,
            AddedAtUtc = DateTimeOffset.UtcNow,
            Extensions = extensions
        };

        var asset = new AssetRecord
        {
            AssetId = "a1",
            RootId = "r1",
            StorageMode = AssetStorageMode.InPlace,
            RelativePath = "hero.pmx",
            FullPath = Path.Combine(rootPath, "hero.pmx"),
            FileName = "hero.pmx",
            Extension = ".pmx",
            Kind = LocalAssetKind.ModelPmx,
            Category = AssetCategory.Character,
            DisplayName = "Hero",
            Digest = AssetContentFingerprint.CreateSha256(3, "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"),
            Metadata = new AssetExtractedMetadata
            {
                Kind = LocalAssetKind.ModelPmx,
                Category = AssetCategory.Character,
                DisplayName = "Hero"
            },
            Extensions = extensions
        };

        AssetCatalogSnapshot initial = AssetCatalogSnapshot.CreateEmpty() with
        {
            Roots = [root],
            Assets = [asset],
            Extensions = extensions
        };

        AssetCatalogCommitResult c1 = store.Commit(initial, cancellationToken: TestContext.Current.CancellationToken);
        AssetCatalogSnapshot loaded1 = store.LoadCurrent();

        // Verify lossless preservation on snapshot, root, and asset
        Assert.NotNull(loaded1.Extensions);
        Assert.Equal(42.5, loaded1.Extensions!["org.example.customScore"].GetDouble());
        Assert.True(loaded1.Extensions["org.example.nested"].GetProperty("flag").GetBoolean());
        Assert.Equal(3, loaded1.Extensions["org.example.nested"].GetProperty("items")[2].GetInt32());

        Assert.NotNull(loaded1.Roots[0].Extensions);
        Assert.Equal(42.5, loaded1.Roots[0].Extensions!["org.example.customScore"].GetDouble());

        Assert.NotNull(loaded1.Assets[0].Extensions);
        Assert.Equal("b", loaded1.Assets[0].Extensions!["org.example.nested"].GetProperty("items")[1].GetString());

        // Mutate an unrelated field (favorite) and recommit -> unknown extensions still survive losslessly
        AssetCatalogSnapshot updated = loaded1 with
        {
            Assets = [loaded1.Assets[0] with { IsFavorite = true }]
        };
        store.Commit(updated, expectedRevision: c1.Head.Revision, cancellationToken: TestContext.Current.CancellationToken);
        AssetCatalogSnapshot loaded2 = store.LoadCurrent();
        Assert.True(loaded2.Assets[0].IsFavorite);
        Assert.Equal(42.5, loaded2.Extensions!["org.example.customScore"].GetDouble());
        Assert.Equal("b", loaded2.Assets[0].Extensions!["org.example.nested"].GetProperty("items")[1].GetString());

        // minimumReaderVersion > MaxSupportedReaderVersion MUST throw AssetCatalogVersionException
        string futureCatalogDir = ws.CreateSubDirectory("future-catalog");
        var futureStore = new AssetCatalogSnapshotStore(futureCatalogDir);
        string futureSnapDir = Path.Combine(futureCatalogDir, AssetCatalogSnapshotStore.SnapshotsDirectoryName);
        Directory.CreateDirectory(futureSnapDir);

        string futureSnapJson = """
        {
          "format": "yukiori-local-asset-catalog",
          "schemaVersion": 99,
          "minimumReaderVersion": 99,
          "revision": 1,
          "updatedAtUtc": "2026-12-18T00:00:00Z",
          "roots": [],
          "assets": [],
          "projectReferences": []
        }
        """;
        byte[] futureSnapBytes = Encoding.UTF8.GetBytes(futureSnapJson);
        string futureSnapSha = AssetCatalogFileSystem.ComputeBytesSha256Hex(futureSnapBytes);
        File.WriteAllBytes(Path.Combine(futureSnapDir, futureSnapSha + ".json"), futureSnapBytes);

        string futureHeadJson = $$"""
        {
          "format": "yukiori-local-asset-catalog",
          "schemaVersion": 99,
          "minimumReaderVersion": 99,
          "revision": 1,
          "snapshotSha256": "{{futureSnapSha}}",
          "snapshotByteLength": {{futureSnapBytes.Length}},
          "committedAtUtc": "2026-12-18T00:00:00Z"
        }
        """;
        File.WriteAllBytes(Path.Combine(futureCatalogDir, AssetCatalogSnapshotStore.HeadFileName), Encoding.UTF8.GetBytes(futureHeadJson));

        AssetCatalogVersionException verEx = Assert.Throws<AssetCatalogVersionException>(() => futureStore.LoadCurrent());
        Assert.Equal(99, verEx.RequiredReaderVersion);
        Assert.Equal(AssetCatalogSchema.MaxSupportedReaderVersion, verEx.SupportedReaderVersion);
    }

    [Fact]
    public void Group06_FutureMinimumReaderVersionWithUnknownEnumsThrowsVersionExceptionBeforeDtoDeserialization()
    {
        // C-BLK-1: When head.json is v1-readable, a v99 snapshot introducing brand-new enum values
        // MUST throw AssetCatalogVersionException (NOT AssetCatalogIntegrityException from JsonStringEnumConverter).
        using var ws = new TempCatalogWorkspace("snap-c-blk1");
        string catalogDir = ws.CreateSubDirectory("catalog");
        string snapDir = ws.CreateSubDirectory("catalog", AssetCatalogSnapshotStore.SnapshotsDirectoryName);
        var store = new AssetCatalogSnapshotStore(catalogDir);

        string futureSnapJson = """
        {
          "format": "yukiori-local-asset-catalog",
          "schemaVersion": 99,
          "minimumReaderVersion": 99,
          "revision": 1,
          "updatedAtUtc": "2026-12-18T00:00:00Z",
          "roots": [
            {
              "rootId": "r1",
              "displayName": "Future Cloud",
              "rootPath": "/future",
              "sourceKind": "FutureCloudV99",
              "isOffline": false,
              "addedAtUtc": "2026-12-18T00:00:00Z"
            }
          ],
          "assets": [
            {
              "assetId": "a1",
              "rootId": "r1",
              "storageMode": "FutureDistributedV99",
              "relativePath": "holo.v99",
              "fullPath": "/future/holo.v99",
              "fileName": "holo.v99",
              "extension": ".v99",
              "kind": "FutureHologramV99",
              "category": "FutureCategoryV99",
              "displayName": "Holo",
              "digest": { "algorithm": "sha256", "length": 3, "digest": "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad" },
              "availability": "FutureQuantumV99",
              "metadata": { "kind": "FutureHologramV99", "category": "FutureCategoryV99", "displayName": "Holo" }
            }
          ],
          "projectReferences": []
        }
        """;
        byte[] snapBytes = Encoding.UTF8.GetBytes(futureSnapJson);
        string snapSha = AssetCatalogFileSystem.ComputeBytesSha256Hex(snapBytes);
        File.WriteAllBytes(Path.Combine(snapDir, snapSha + ".json"), snapBytes);

        // Head itself declares minimumReaderVersion = 1 so LoadCurrent advances to DeserializeAndValidateSnapshot.
        string v1HeadJson = $$"""
        {
          "format": "yukiori-local-asset-catalog",
          "schemaVersion": 1,
          "minimumReaderVersion": 1,
          "revision": 1,
          "snapshotSha256": "{{snapSha}}",
          "snapshotByteLength": {{snapBytes.Length}},
          "committedAtUtc": "2026-12-18T00:00:00Z"
        }
        """;
        File.WriteAllBytes(Path.Combine(catalogDir, AssetCatalogSnapshotStore.HeadFileName), Encoding.UTF8.GetBytes(v1HeadJson));

        AssetCatalogVersionException snapVerEx = Assert.Throws<AssetCatalogVersionException>(() => store.LoadCurrent());
        Assert.Equal(99, snapVerEx.RequiredReaderVersion);
        Assert.Equal(AssetCatalogSchema.MaxSupportedReaderVersion, snapVerEx.SupportedReaderVersion);

        // C-NBLK-1 & C-NBLK-6: Duplicate keys, null collection entries, and zero-revision recovery fail closed as AssetCatalogIntegrityException.
        string dupKeyCatalog = ws.CreateSubDirectory("dup-key-catalog");
        var dupStore = new AssetCatalogSnapshotStore(dupKeyCatalog);
        string dupHead = $$"""
        {
          "format": "yukiori-local-asset-catalog",
          "format": "yukiori-local-asset-catalog",
          "schemaVersion": 1,
          "minimumReaderVersion": 1,
          "revision": 1,
          "snapshotSha256": "{{snapSha}}",
          "snapshotByteLength": 10,
          "committedAtUtc": "2026-12-18T00:00:00Z"
        }
        """;
        File.WriteAllBytes(Path.Combine(dupKeyCatalog, AssetCatalogSnapshotStore.HeadFileName), Encoding.UTF8.GetBytes(dupHead));
        Assert.Throws<AssetCatalogIntegrityException>(() => dupStore.LoadCurrent());

        string nullElemCatalog = ws.CreateSubDirectory("null-elem-catalog");
        string nullSnapDir = ws.CreateSubDirectory("null-elem-catalog", AssetCatalogSnapshotStore.SnapshotsDirectoryName);
        var nullStore = new AssetCatalogSnapshotStore(nullElemCatalog);
        string nullElemSnap = """
        {
          "format": "yukiori-local-asset-catalog",
          "schemaVersion": 1,
          "minimumReaderVersion": 1,
          "revision": 1,
          "updatedAtUtc": "2026-12-18T00:00:00Z",
          "roots": [null],
          "assets": [],
          "projectReferences": []
        }
        """;
        byte[] nullSnapBytes = Encoding.UTF8.GetBytes(nullElemSnap);
        string nullSnapSha = AssetCatalogFileSystem.ComputeBytesSha256Hex(nullSnapBytes);
        File.WriteAllBytes(Path.Combine(nullSnapDir, nullSnapSha + ".json"), nullSnapBytes);
        Assert.Throws<AssetCatalogIntegrityException>(() =>
            nullStore.RecoverFromSnapshotHash(nullSnapSha, TestContext.Current.CancellationToken));

        string zeroRevSnap = """
        {
          "format": "yukiori-local-asset-catalog",
          "schemaVersion": 1,
          "minimumReaderVersion": 1,
          "revision": 0,
          "updatedAtUtc": "2026-12-18T00:00:00Z",
          "roots": [],
          "assets": [],
          "projectReferences": []
        }
        """;
        byte[] zeroRevBytes = Encoding.UTF8.GetBytes(zeroRevSnap);
        string zeroRevSha = AssetCatalogFileSystem.ComputeBytesSha256Hex(zeroRevBytes);
        File.WriteAllBytes(Path.Combine(nullSnapDir, zeroRevSha + ".json"), zeroRevBytes);
        Assert.Throws<AssetCatalogIntegrityException>(() =>
            nullStore.RecoverFromSnapshotHash(zeroRevSha, TestContext.Current.CancellationToken));
    }
}
