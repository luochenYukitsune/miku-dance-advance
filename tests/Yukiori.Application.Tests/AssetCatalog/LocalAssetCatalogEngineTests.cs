// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Xunit;
using Yukiori.Application.AssetCatalog;
using Yukiori.Application.Assets;

namespace Yukiori.Application.Tests.AssetCatalog;

public sealed class LocalAssetCatalogEngineTests
{
    [Fact]
    public void CatalogGuardRejectsOccupiedUnselectedPath()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TempCatalogWorkspace("occupied");
        var engine = new LocalAssetCatalogEngine(ws.CreateSubDirectory("catalog"));
        string root = ws.CreateSubDirectory("lib");
        string a = Path.Combine(root, "a.pmx");
        File.WriteAllBytes(a, AssetCatalogTestFixtures.CreateMinimalPmxBytes());
        File.Copy(a, Path.Combine(root, "b.pmx"));
        var id = engine.AddLocalRoot(root, cancellationToken: ct).RootId;
        engine.ScanLocalRoot(id, cancellationToken: ct);
        var assets = engine.LoadSnapshot().Assets;
        string first = assets.Single(asset => asset.FileName == "a.pmx").AssetId;
        string second = assets.Single(asset => asset.FileName == "b.pmx").AssetId;
        engine.UpdateAssetTags(second, ["keep"], ct);
        engine.RegisterProjectActorUsage("project", "Project", "lead", "Lead", second, cancellationToken: ct);
        File.Delete(a);
        var before = engine.LoadSnapshot();
        var plan = engine.PlanAssetRelocation([first], new AssetRelocationScanOptions { SearchRoots = [root] }, ct);
        var stable = plan.StableIdsByAssetId[first];
        var entry = Assert.Single(plan.Plan.Entries);
        Assert.Equal(AssetRelocationEntryStatus.Contested, entry.Status);
        Assert.Null(entry.ProposedPath);
        Assert.Throws<InvalidOperationException>(() => AssetRelocationConfirmation.ConfirmProposed(plan.Plan, [stable]));
        var confirm = new AssetRelocationConfirmation(plan.Plan.PlanId, [new(stable, Path.Combine(root, "b.pmx"), true)], true);
        var result = engine.CommitAssetRelocation(plan, confirm, cancellationToken: ct);
        Assert.False(result.CommitResult.Committed);
        Assert.Equal(AssetRelocationCommitFailureReason.TargetContested, result.CommitResult.FailureReason);
        Assert.Equal(before.Revision, engine.LoadSnapshot().Revision);
        engine.ScanLocalRoot(id, cancellationToken: ct);
        var rescanned = engine.LoadSnapshot().Assets;
        Assert.Equal("keep", Assert.Single(rescanned.Single(asset => asset.AssetId == second).Tags));
        Assert.Equal("a.pmx", rescanned.Single(asset => asset.AssetId == first).FileName);
        Assert.True(Assert.Single(engine.VerifyProjectReferences("project", ct)).IsHealthy);
    }

    [Fact]
    public void CatalogGuardAllowsAtomicSwapButNeverDropsDuplicateScanKeys()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TempCatalogWorkspace("swap");
        var engine = new LocalAssetCatalogEngine(ws.CreateSubDirectory("catalog"));
        string root = ws.CreateSubDirectory("lib");
        string a = Path.Combine(root, "a.pmx");
        string b = Path.Combine(root, "b.pmx");
        byte[] first = AssetCatalogTestFixtures.CreateMinimalPmxBytes(name: "A");
        byte[] second = AssetCatalogTestFixtures.CreateMinimalPmxBytes(name: "B");
        File.WriteAllBytes(a, first);
        File.WriteAllBytes(b, second);
        string id = engine.AddLocalRoot(root, cancellationToken: ct).RootId;
        var assets = engine.ScanLocalRoot(id, cancellationToken: ct).Snapshot.Assets;
        string one = assets.Single(asset => asset.FullPath == a).AssetId;
        string two = assets.Single(asset => asset.FullPath == b).AssetId;
        File.WriteAllBytes(a, second);
        File.WriteAllBytes(b, first);

        var plan = engine.PlanAssetRelocation([one, two], new AssetRelocationScanOptions { SearchRoots = [root] }, ct);
        var confirm = new AssetRelocationConfirmation(plan.Plan.PlanId,
            [new(plan.StableIdsByAssetId[one], b, true), new(plan.StableIdsByAssetId[two], a, true)], true);
        Assert.True(engine.CommitAssetRelocation(plan, confirm, cancellationToken: ct).CommitResult.Committed);
        var swapped = engine.ScanLocalRoot(id, cancellationToken: ct).Snapshot;
        var atA = swapped.Assets.Single(asset => asset.FullPath == a);
        var atB = swapped.Assets.Single(asset => asset.FullPath == b);
        Assert.Equal(one, atB.AssetId);
        Assert.Equal(two, atA.AssetId);

        // Simulate a pre-fix catalog in which both IDs own the same scan key.
        var duplicate = swapped with { Assets = [atA, atA with { AssetId = one }] };
        var committed = engine.SnapshotStore.Commit(duplicate, swapped.Revision, ct);
        Assert.Throws<AssetCatalogIntegrityException>(() => engine.ScanLocalRoot(id, cancellationToken: ct));
        Assert.Equal(committed.Head.Revision, engine.LoadSnapshot().Revision);
        Assert.Equal(2, engine.LoadSnapshot().Assets.Count);
    }

    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(false, false, 1)]
    [InlineData(false, false, 2)]
    [InlineData(false, true, 0)]
    [InlineData(false, true, 1)]
    [InlineData(false, true, 2)]
    [InlineData(true, false, 0)]
    [InlineData(true, false, 1)]
    [InlineData(true, false, 2)]
    public void CatalogGuardMovePreservesIdentityAndRebindsDependencies(bool migrate, bool acrossRoots, int texture)
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TempCatalogWorkspace("move");
        var engine = new LocalAssetCatalogEngine(ws.CreateSubDirectory("catalog"));
        string root = ws.CreateSubDirectory("lib");
        string oldDir = ws.CreateSubDirectory("lib", "old");
        string newDir = acrossRoots ? ws.CreateSubDirectory("new") : ws.CreateSubDirectory("lib", "new");
        string source = Path.Combine(oldDir, "a.pmx");
        File.WriteAllBytes(source, AssetCatalogTestFixtures.CreateMinimalPmxBytes(textures: ["tex.png"]));
        File.WriteAllBytes(Path.Combine(oldDir, "tex.png"), [1]);
        var id = engine.AddLocalRoot(root, cancellationToken: ct).RootId;
        engine.ScanLocalRoot(id, cancellationToken: ct);
        string model = engine.LoadSnapshot().Assets.Single(a => a.FileName == "a.pmx").AssetId;
        engine.RegisterProjectActorUsage("p", "project", "slot", "actor", model, cancellationToken: ct);
        var timestamp = File.GetLastWriteTimeUtc(source);
        File.Move(source, Path.Combine(newDir, "a.pmx"));
        string target = Path.Combine(newDir, "tex.png");
        if (texture != 0)
            File.WriteAllBytes(target, [(byte)texture]);

        if (migrate)
            Assert.Contains(model, engine.MigrateDirectory(oldDir, newDir, ct).RelocatedAssetIds);
        else
        {
            var plan = engine.PlanAssetRelocation([model], new AssetRelocationScanOptions { SearchRoots = [newDir] }, ct);
            var confirm = AssetRelocationConfirmation.ConfirmProposed(plan.Plan, [plan.StableIdsByAssetId[model]]);
            Assert.True(engine.CommitAssetRelocation(plan, confirm, cancellationToken: ct).CommitResult.Committed);
        }

        void Verify()
        {
            var record = Assert.Single(engine.LoadSnapshot().Assets, a => a.FileName == "a.pmx");
            Assert.Equal(model, record.AssetId);
            Assert.Equal(acrossRoots ? "a.pmx" : "new/a.pmx", record.RelativePath);
            Assert.Equal(timestamp, record.LastWriteTimeUtc.UtcDateTime);
            var verification = Assert.Single(engine.VerifyProjectReferences("p", ct));
            Assert.Equal(texture == 1, verification.IsHealthy);
            var result = Assert.Single(verification.DependencyResults).Result;
            Assert.NotNull(result);
            Assert.Equal(target, result.ResolvedPath);
            Assert.Equal(texture switch
            {
                0 => AssetChangeState.Missing,
                1 => AssetChangeState.Unchanged,
                _ => AssetChangeState.SubstitutedMismatch
            }, result.State);
            var dep = Assert.Single(record.Dependencies);
            Assert.Equal(dep, Assert.Single(record.Metadata.Dependencies));
            Assert.Equal(acrossRoots ? "tex.png" : "new/tex.png", dep.NormalizedRelativePath);
            Assert.Equal(texture != 0, engine.VerifyAsset(model, ct).IsHealthy);
            if (texture == 0)
                Assert.Equal(AssetDependencyStatus.Missing, dep.Status);
            else
                Assert.Equal(target, dep.ResolvedFullPath);
        }
        Verify();
        string destinationRoot = engine.LoadSnapshot().Assets.Single(a => a.AssetId == model).RootId;
        Assert.Equal(acrossRoots, id != destinationRoot);
        engine.ScanLocalRoot(destinationRoot, cancellationToken: ct);
        Verify();
        if (texture == 0)
        {
            File.WriteAllBytes(target, [1]);
            engine.ScanLocalRoot(destinationRoot, cancellationToken: ct);
            Assert.True(engine.VerifyAsset(model, ct).IsHealthy);
            Assert.True(Assert.Single(engine.VerifyProjectReferences("p", ct)).IsHealthy);
        }
    }

    [Theory]
    [InlineData("intact")]
    [InlineData("missing")]
    [InlineData("substituted")]
    [InlineData("reparse")]
    public void ManagedVaultMoveKeepsLogicalTextureKeyAndVerifiesOnlyMovedBlob(string scenario)
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TempCatalogWorkspace("vault-move");
        string oldCatalog = ws.CreateSubDirectory("catalog");
        string newCatalog = ws.SubPath("moved");
        string source = ws.CreateSubDirectory("source");
        string model = Path.Combine(source, "a.pmx");
        File.WriteAllBytes(model, AssetCatalogTestFixtures.CreateMinimalPmxBytes(textures: ["tex.png"]));
        File.WriteAllBytes(Path.Combine(source, "tex.png"), [1]);

        var original = new LocalAssetCatalogEngine(oldCatalog);
        var imported = original.ImportToManagedVault(model, cancellationToken: ct);
        string id = imported.Asset.AssetId;
        var texture = Assert.Single(imported.ImportedDependencies);
        Assert.NotNull(texture.ExpectedDigest);
        string oldBlob = Assert.IsType<string>(texture.ResolvedFullPath);
        original.RegisterProjectActorUsage("p", "Project", "actor", "Actor", id, cancellationToken: ct);
        Assert.True(Assert.Single(original.VerifyProjectReferences("p", ct)).IsHealthy);

        Directory.Move(oldCatalog, newCatalog);
        string newBlob = Path.Combine(newCatalog, Path.GetRelativePath(oldCatalog, oldBlob));
        string newModel = Path.Combine(newCatalog, Path.GetRelativePath(oldCatalog, imported.StoredBlobPath));
        Assert.True(File.Exists(newBlob));
        if (scenario == "missing")
            File.Delete(newBlob);
        if (scenario == "substituted")
            File.WriteAllBytes(newBlob, [2]);
        if (scenario != "intact")
        {
            // Neither a previous copy nor a source-style sibling may mask a bad vault blob.
            Directory.CreateDirectory(Path.GetDirectoryName(oldBlob)!);
            File.WriteAllBytes(oldBlob, [1]);
            File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(newModel)!, "tex.png"), [1]);
        }

        var limits = scenario == "reparse"
            ? AssetCatalogTestFixtures.CreateLimitsWithSimulatedReparsePoints(newBlob)
            : AssetCatalogLimits.Default;
        var moved = new LocalAssetCatalogEngine(newCatalog, limits);
        Assert.Contains(id, moved.MigrateDirectory(oldCatalog, newCatalog, ct).RelocatedAssetIds);
        var reopened = new LocalAssetCatalogEngine(newCatalog, limits);
        var snapshot = reopened.LoadSnapshot();
        var asset = Assert.Single(snapshot.Assets);
        var dep = Assert.Single(asset.Dependencies);
        Assert.Equal(AssetStorageMode.ManagedVault, asset.StorageMode);
        Assert.Equal(newModel, asset.FullPath);
        Assert.Equal(imported.Asset.RelativePath, asset.RelativePath);
        var project = Assert.Single(reopened.VerifyProjectReferences("p", ct));
        Assert.Equal(scenario == "intact", project.IsHealthy);
        Assert.Equal(scenario == "intact", reopened.VerifyAsset(id, ct).IsHealthy);
        Assert.Equal("tex.png", dep.RawReference);
        Assert.Equal("tex.png", dep.NormalizedRelativePath);
        Assert.Equal(texture.ExpectedDigest, dep.ExpectedDigest);
        Assert.Equal(dep, Assert.Single(asset.Metadata.Dependencies));
        Assert.Equal(texture.ExpectedDigest, Assert.Single(snapshot.ProjectReferences).ExpectedDependencyDigests!["tex.png"]);
        if (scenario == "reparse")
        {
            Assert.Equal(AssetDependencyStatus.SecurityRejected, dep.Status);
            Assert.Null(dep.ResolvedFullPath);
            Assert.True(project.IsSecurityRejected);
            return;
        }
        Assert.Equal(newBlob, dep.ResolvedFullPath);
        Assert.Equal(scenario == "missing" ? AssetDependencyStatus.Missing : AssetDependencyStatus.Resolved, dep.Status);
        var result = Assert.Single(project.DependencyResults).Result;
        Assert.NotNull(result);
        Assert.Equal(newBlob, result.ResolvedPath);
        Assert.Equal("a.pmx", asset.FileName);
        Assert.Equal(scenario switch
        {
            "missing" => AssetChangeState.Missing,
            "substituted" => AssetChangeState.SubstitutedMismatch,
            _ => AssetChangeState.Unchanged
        }, result.State);

        if (scenario == "intact")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(oldBlob)!);
            File.WriteAllBytes(oldBlob, [2]);
            Assert.True(Assert.Single(reopened.VerifyProjectReferences("p", ct)).IsHealthy);
            File.WriteAllBytes(oldBlob, [1]);
            File.WriteAllBytes(newBlob, [2]);
            Assert.False(Assert.Single(reopened.VerifyProjectReferences("p", ct)).IsHealthy);
            Assert.False(reopened.VerifyAsset(id, ct).IsHealthy);
        }
    }

    [Fact]
    public void CatalogGuardRollbackCannotDeleteAnotherImport()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TempCatalogWorkspace("rollback");
        string catalog = ws.CreateSubDirectory("catalog");
        string a = ws.CreateSubDirectory("a");
        string b = ws.CreateSubDirectory("b");
        byte[] pmx = AssetCatalogTestFixtures.CreateMinimalPmxBytes(textures: ["tex.png"]);
        string source = Path.Combine(a, "a.pmx");
        string other = Path.Combine(b, "a.pmx");
        string oversized = Path.Combine(a, "tex.png");
        File.WriteAllBytes(source, pmx);
        File.WriteAllBytes(other, pmx);
        File.WriteAllBytes(oversized, new byte[pmx.Length + 1]);
        File.WriteAllBytes(Path.Combine(b, "tex.png"), [1]);
        var writer = new LocalAssetCatalogEngine(catalog, new AssetCatalogLimits { LockTimeout = TimeSpan.Zero });
        ManagedVaultImportResult? imported = null;
        bool entered = false;
        var failing = new LocalAssetCatalogEngine(catalog, new AssetCatalogLimits
        {
            MaxAssetFileBytes = pmx.Length,
            FileAttributeReader = path =>
            {
                if (!entered && path == oversized && Directory.Exists(writer.Vault.BlobsDirectory) &&
                    Directory.EnumerateFiles(writer.Vault.BlobsDirectory, "*.pmx", SearchOption.AllDirectories).Any())
                {
                    entered = true;
                    try { imported = writer.ImportToManagedVault(other, cancellationToken: ct); }
                    catch (AssetCatalogLockException) { /* Retry after rollback. */ }
                }
                return File.GetAttributes(path);
            }
        });
        Assert.Throws<InvalidDataException>(() => failing.ImportToManagedVault(source, cancellationToken: ct));
        Assert.True(entered);
        imported ??= writer.ImportToManagedVault(other, cancellationToken: ct);
        Assert.True(File.Exists(imported.StoredBlobPath));
        Assert.True(new LocalAssetCatalogEngine(catalog).VerifyAsset(imported.Asset.AssetId, ct).IsHealthy);
    }

    [Fact]
    public void CatalogGuardRecoveryRejectsStaleContentAtSameRevision()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TempCatalogWorkspace("revision");
        string catalog = ws.CreateSubDirectory("catalog");
        var a = new LocalAssetCatalogEngine(catalog);
        a.AddLocalRoot(ws.CreateSubDirectory("one"), cancellationToken: ct);
        a.AddLocalRoot(ws.CreateSubDirectory("two"), cancellationToken: ct);
        var stale = a.LoadSnapshot();
        var b = new LocalAssetCatalogEngine(catalog);
        Assert.Equal(1, b.RecoverPreviousSnapshot(ct).RecoveredHead.Revision);
        var root = b.AddLocalRoot(ws.CreateSubDirectory("other"), cancellationToken: ct);
        Assert.Equal(stale.Revision, b.LoadSnapshot().Revision);
        Assert.Throws<AssetCatalogIntegrityException>(() => a.SnapshotStore.Commit(stale with { Roots = [] }, stale.Revision, ct));
        Assert.Contains(a.LoadSnapshot().Roots, item => item.RootId == root.RootId);
    }

    [Fact]
    public void RelocationRejectsConfirmedPlanAfterSameIdRescan()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TempCatalogWorkspace("stale-relocation");
        string catalog = ws.CreateSubDirectory("catalog");
        string source = ws.CreateSubDirectory("source");
        string moved = ws.CreateSubDirectory("moved");
        string path = Path.Combine(source, "model.pmx");
        File.WriteAllBytes(path, AssetCatalogTestFixtures.CreateMinimalPmxBytes(name: "Old", comment: "first"));
        var engine = new LocalAssetCatalogEngine(catalog);
        string rootId = engine.AddLocalRoot(source, cancellationToken: ct).RootId;
        engine.ScanLocalRoot(rootId, cancellationToken: ct);
        AssetRecord initial = Assert.Single(engine.LoadSnapshot().Assets);
        File.Move(path, Path.Combine(moved, "model.pmx"));
        var plan = engine.PlanAssetRelocation([initial.AssetId], new AssetRelocationScanOptions { SearchRoots = [moved] }, ct);
        var confirm = AssetRelocationConfirmation.ConfirmProposed(plan.Plan, [plan.StableIdsByAssetId[initial.AssetId]]);

        File.WriteAllBytes(path, AssetCatalogTestFixtures.CreateMinimalPmxBytes(name: "New", comment: "replacement"));
        engine.ScanLocalRoot(rootId, cancellationToken: ct);
        var rescanned = engine.LoadSnapshot();
        AssetRecord replacement = Assert.Single(rescanned.Assets);
        Assert.Equal(initial.AssetId, replacement.AssetId);
        Assert.False(initial.Digest.Matches(replacement.Digest));
        var result = engine.CommitAssetRelocation(plan, confirm, cancellationToken: ct);
        Assert.False(result.CommitResult.Committed);
        Assert.Equal(AssetRelocationCommitFailureReason.PlanMismatch, result.CommitResult.FailureReason);
        Assert.Empty(result.RelocatedAssetIds);
        var reopened = new LocalAssetCatalogEngine(catalog);
        var persisted = reopened.LoadSnapshot();
        Assert.Equal(rescanned.Revision, persisted.Revision);
        Assert.Equal(path, Assert.Single(persisted.Assets).FullPath);
        Assert.True(reopened.VerifyAsset(initial.AssetId, ct).IsHealthy);
    }

    // === Group 13: Cross-project multi-actor reuse & missing/drift diagnosis + full persistence round-trip ===

    [Fact]
    public void Group13_CrossProjectMultiActorReuseAndMissingOrDriftDiagnosisEndToEnd()
    {
        using var ws = new TempCatalogWorkspace("engine-g13");
        string catalogDir = ws.CreateSubDirectory("catalog");
        string libDir = ws.CreateSubDirectory("assets");
        string texDir = ws.CreateSubDirectory("assets", "tex");

        byte[] texOriginal = [0x89, 0x50, 0x4E, 0x47, 0x01, 0x02, 0x03, 0x04];
        byte[] texTamperedSameLen = [0x89, 0x50, 0x4E, 0x47, 0xFF, 0xFE, 0xFD, 0xFC];
        string texPath = Path.Combine(texDir, "face.png");
        File.WriteAllBytes(texPath, texOriginal);

        byte[] pmxOriginal = AssetCatalogTestFixtures.CreateMinimalPmxBytes(
            name: "LeadStar",
            comment: "ORIG",
            textures: ["tex/face.png"]);
        byte[] pmxWrongSameLen = AssetCatalogTestFixtures.CreateMinimalPmxBytes(
            name: "FakeStar",
            comment: "FAKE",
            textures: ["tex/face.png"]);
        Assert.Equal(pmxOriginal.Length, pmxWrongSameLen.Length);

        string pmxPath = Path.Combine(libDir, "lead.pmx");
        File.WriteAllBytes(pmxPath, pmxOriginal);

        CancellationToken ct = TestContext.Current.CancellationToken;
        var engine = new LocalAssetCatalogEngine(catalogDir);
        AssetCatalogRootRecord root = engine.AddLocalRoot(libDir, "Main Assets", cancellationToken: ct);
        engine.ScanLocalRoot(root.RootId, cancellationToken: ct);

        AssetRecord leadAsset = engine.LoadSnapshot().Assets.Single(a => a.RelativePath == "lead.pmx");

        // Register cross-project AND multi-actor reuse of the exact same physical character asset:
        // Project A uses LeadStar in TWO actor slots (MainDancer + MirrorClone); Project B uses LeadStar in ONE slot.
        engine.RegisterProjectActorUsage("proj-a", "Concert MV", "actor-1", "MainDancer", leadAsset.AssetId, cancellationToken: ct);
        engine.RegisterProjectActorUsage("proj-a", "Concert MV", "actor-2", "MirrorClone", leadAsset.AssetId, cancellationToken: ct);
        engine.RegisterProjectActorUsage("proj-b", "PV Teaser", "actor-1", "GuestLead", leadAsset.AssetId, cancellationToken: ct);

        // Reload via fresh engine instance to verify complete persistence round-trip
        var reloadedEngine = new LocalAssetCatalogEngine(catalogDir);
        ProjectAssetUsageReport usage = reloadedEngine.GetAssetUsageAcrossProjects(leadAsset.AssetId);
        Assert.Equal(2, usage.DistinctProjectCount);
        Assert.Equal(3, usage.TotalActorSlotCount);
        Assert.Equal(
            [("proj-a", "actor-1"), ("proj-a", "actor-2"), ("proj-b", "actor-1")],
            usage.References.Select(r => (r.ProjectId, r.ActorSlotId)).ToArray());

        // 1. Healthy baseline across both actor slots of Project A (delegated to 4D+4E AssetChangeDetector)
        IReadOnlyList<CatalogProjectReferenceVerification> healthy = reloadedEngine.VerifyProjectReferences("proj-a", ct);
        Assert.Equal(2, healthy.Count);
        Assert.All(healthy, d =>
        {
            Assert.True(d.IsHealthy);
            Assert.Equal(AssetChangeState.Unchanged, d.PrimaryResult?.State);
        });

        // 2. Replace texture with same-length wrong bytes -> Dependency SubstitutedMismatch with exact relative path
        File.WriteAllBytes(texPath, texTamperedSameLen);
        IReadOnlyList<CatalogProjectReferenceVerification> depDrifted = reloadedEngine.VerifyProjectReferences("proj-a", ct);
        Assert.Equal(2, depDrifted.Count);
        Assert.All(depDrifted, d =>
        {
            Assert.False(d.IsHealthy);
            CatalogDependencyVerification texCheck = Assert.Single(d.DependencyResults, dep => dep.RelativePath == "tex/face.png");
            Assert.Equal(AssetChangeState.SubstitutedMismatch, texCheck.Result?.State);
            Assert.True(texCheck.Result?.IsSameLengthHashMismatch);
        });

        // 3. Restore texture, replace primary PMX with same-name same-length wrong PMX -> Primary SubstitutedMismatch
        File.WriteAllBytes(texPath, texOriginal);
        File.WriteAllBytes(pmxPath, pmxWrongSameLen);
        IReadOnlyList<CatalogProjectReferenceVerification> contentDrifted = reloadedEngine.VerifyProjectReferences("proj-b", ct);
        Assert.Single(contentDrifted);
        Assert.False(contentDrifted[0].IsHealthy);
        Assert.Equal(AssetChangeState.SubstitutedMismatch, contentDrifted[0].PrimaryResult?.State);
        Assert.True(contentDrifted[0].PrimaryResult?.IsSameLengthHashMismatch);
        Assert.Equal(leadAsset.Digest, contentDrifted[0].PrimaryResult?.ExpectedFingerprint);
        Assert.Equal(AssetCatalogFileSystem.ComputeBytesSha256Hex(pmxWrongSameLen), contentDrifted[0].PrimaryResult?.ObservedFingerprint?.Digest);

        // 4. Delete primary PMX -> Missing
        File.Delete(pmxPath);
        IReadOnlyList<CatalogProjectReferenceVerification> missingDiag = reloadedEngine.VerifyProjectReferences("proj-a", ct);
        Assert.Equal(2, missingDiag.Count);
        Assert.All(missingDiag, d =>
        {
            Assert.False(d.IsHealthy);
            Assert.Equal(AssetChangeState.Missing, d.PrimaryResult?.State);
        });
    }

    [Fact]
    public void Group13_AddLocalRootRejectsDuplicateAndVaultIdsAndRelocateApplyIfUniqueMaintainsRootInvariant()
    {
        using var ws = new TempCatalogWorkspace("engine-d-blk1-4");
        string catalogDir = ws.CreateSubDirectory("catalog");
        string dirA = ws.CreateSubDirectory("rootA");
        string dirB = ws.CreateSubDirectory("rootB");
        string dirC = ws.CreateSubDirectory("rootC");
        string unregisteredSearch = ws.CreateSubDirectory("unregistered-search");

        CancellationToken ct = TestContext.Current.CancellationToken;
        var engine = new LocalAssetCatalogEngine(catalogDir);

        // D-BLK-4: AddLocalRoot rejects VaultRootId and duplicate rootIds so snapshot Roots.ToDictionary never crashes.
        Assert.Throws<ArgumentException>(() =>
            engine.AddLocalRoot(dirA, "Illegal Vault Collision", rootId: ManagedAssetVault.VaultRootId, cancellationToken: ct));

        AssetCatalogRootRecord rootA = engine.AddLocalRoot(dirA, "Root A", rootId: "custom-root", cancellationToken: ct);
        Assert.Equal("custom-root", rootA.RootId);

        // Same RootPath with no explicit rootId returns existing idempotently; conflicting rootId throws.
        AssetCatalogRootRecord sameA = engine.AddLocalRoot(dirA, cancellationToken: ct);
        Assert.Equal(rootA.RootId, sameA.RootId);
        Assert.Throws<ArgumentException>(() =>
            engine.AddLocalRoot(dirA, rootId: "different-id", cancellationToken: ct));

        // Different RootPath reusing "custom-root" MUST throw ArgumentException.
        Assert.Throws<ArgumentException>(() =>
            engine.AddLocalRoot(dirB, "Root B", rootId: "custom-root", cancellationToken: ct));

        // D-BLK-1: RelocateAsset(applyIfUnique: true) verifies digest, commits via expectedRevision CAS,
        // and maintains RootId/RelativePath/FullPath ownership for both registered and unregistered search roots.
        byte[] pmxA = AssetCatalogTestFixtures.CreateMinimalPmxBytes(name: "MoverA", comment: "MOVE-A");
        byte[] pmxB = AssetCatalogTestFixtures.CreateMinimalPmxBytes(name: "MoverB", comment: "MOVE-B");
        string origA = Path.Combine(dirA, "moverA.pmx");
        string origB = Path.Combine(dirA, "moverB.pmx");
        File.WriteAllBytes(origA, pmxA);
        File.WriteAllBytes(origB, pmxB);

        AssetCatalogRootRecord rootC = engine.AddLocalRoot(dirC, "Root C", rootId: "root-c", cancellationToken: ct);
        engine.ScanLocalRoot(rootA.RootId, cancellationToken: ct);

        AssetRecord assetA = engine.LoadSnapshot().Assets.Single(a => a.RelativePath == "moverA.pmx");
        AssetRecord assetB = engine.LoadSnapshot().Assets.Single(a => a.RelativePath == "moverB.pmx");

        // Move assetA into registered rootC/sub/renamedA.pmx -> two-phase Plan + explicit Confirm + Commit
        File.Delete(origA);
        string subC = ws.CreateSubDirectory("rootC", "sub");
        string targetA = Path.Combine(subC, "renamedA.pmx");
        File.WriteAllBytes(targetA, pmxA);

        long revBeforeA = engine.LoadSnapshot().Revision;
        CatalogRelocationPlanResult planA = engine.PlanAssetRelocation(
            [assetA.AssetId],
            new AssetRelocationScanOptions { SearchRoots = [dirC] },
            ct);
        StableAssetId stableA = planA.StableIdsByAssetId[assetA.AssetId];
        Assert.Equal(AssetRelocationEntryStatus.Proposed, planA.Plan.FindEntry(stableA)!.Status);
        Assert.Equal(targetA, planA.Plan.FindEntry(stableA)!.ProposedPath);

        CatalogRelocationCommitResult committedA = engine.CommitAssetRelocation(
            planA,
            AssetRelocationConfirmation.ConfirmProposed(planA.Plan, [stableA]),
            cancellationToken: ct);
        Assert.True(committedA.CommitResult.Committed);
        Assert.Equal([assetA.AssetId], committedA.RelocatedAssetIds);

        AssetCatalogSnapshot afterA = engine.LoadSnapshot();
        Assert.Equal(revBeforeA + 1, afterA.Revision);
        AssetRecord updatedA = afterA.Assets.Single(a => a.AssetId == assetA.AssetId);
        Assert.Equal(rootC.RootId, updatedA.RootId);
        Assert.Equal("sub/renamedA.pmx", updatedA.RelativePath);
        Assert.Equal(targetA, updatedA.FullPath);
        Assert.Equal(AssetAvailabilityStatus.Available, updatedA.Availability);
        Assert.True(engine.VerifyAsset(assetA.AssetId, ct).IsHealthy);

        // Move assetB into unregistered search root -> auto-registers root atomically preserving RootPath + RelativePath == FullPath,
        // and rejects TOCTOU tampering between Plan and Commit without mutating the catalog snapshot!
        File.Delete(origB);
        string subUnreg = ws.CreateSubDirectory("unregistered-search", "deep");
        string targetB = Path.Combine(subUnreg, "renamedB.pmx");
        File.WriteAllBytes(targetB, pmxB);

        CatalogRelocationPlanResult planB = engine.PlanAssetRelocation(
            [assetB.AssetId],
            new AssetRelocationScanOptions { SearchRoots = [unregisteredSearch] },
            ct);
        StableAssetId stableB = planB.StableIdsByAssetId[assetB.AssetId];
        Assert.Equal(AssetRelocationEntryStatus.Proposed, planB.Plan.FindEntry(stableB)!.Status);

        // Tamper targetB before commit -> 4D+4E anti-TOCTOU aborts commit leaving catalog untouched!
        long revBeforeToctou = engine.LoadSnapshot().Revision;
        File.WriteAllBytes(targetB, pmxA);
        CatalogRelocationCommitResult abortedB = engine.CommitAssetRelocation(
            planB,
            AssetRelocationConfirmation.ConfirmProposed(planB.Plan, [stableB]),
            cancellationToken: ct);
        Assert.False(abortedB.CommitResult.Committed);
        Assert.Equal(AssetRelocationCommitFailureReason.ToctouFingerprintMismatch, abortedB.CommitResult.FailureReason);
        Assert.Equal(revBeforeToctou, engine.LoadSnapshot().Revision);

        // Restore targetB and commit cleanly
        File.WriteAllBytes(targetB, pmxB);
        CatalogRelocationCommitResult committedB = engine.CommitAssetRelocation(
            planB,
            AssetRelocationConfirmation.ConfirmProposed(planB.Plan, [stableB]),
            cancellationToken: ct);
        Assert.True(committedB.CommitResult.Committed);

        AssetCatalogSnapshot afterB = new LocalAssetCatalogEngine(catalogDir).LoadSnapshot();
        AssetRecord updatedB = afterB.Assets.Single(a => a.AssetId == assetB.AssetId);
        AssetCatalogRootRecord owningRootB = afterB.Roots.Single(r => r.RootId == updatedB.RootId);
        Assert.Equal(AssetCatalogFileSystem.NormalizeFullPath(unregisteredSearch), owningRootB.RootPath);
        Assert.Equal("deep/renamedB.pmx", updatedB.RelativePath);
        Assert.Equal(targetB, updatedB.FullPath);
        Assert.True(engine.VerifyAsset(assetB.AssetId, ct).IsHealthy);
    }
}
