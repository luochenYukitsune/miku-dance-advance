// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Xunit;
using Yukiori.Application.AssetCatalog;
using Yukiori.Application.Assets;

namespace Yukiori.Application.Tests.AssetCatalog;

public sealed class AssetDependencyGraphTests
{
    // === Group 11: Forward/reverse dependency graph, PMD common toons & EMM reserved keywords ===

    [Fact]
    public void Group11_ForwardReverseDependenciesPmdCommonToonsAndEmmReservedKeywords()
    {
        // Unit verification of classifiers
        Assert.True(AssetDependencyGraph.IsPmdCommonBuiltinToon("toon01.bmp"));
        Assert.True(AssetDependencyGraph.IsPmdCommonBuiltinToon("TOON10.BMP"));
        Assert.False(AssetDependencyGraph.IsPmdCommonBuiltinToon("toon00.bmp"));
        Assert.False(AssetDependencyGraph.IsPmdCommonBuiltinToon("toon11.bmp"));
        Assert.False(AssetDependencyGraph.IsPmdCommonBuiltinToon("sub/toon01.bmp"));

        Assert.True(AssetDependencyGraph.IsEmmReservedKeyword("none", isNamedSection: false));
        Assert.False(AssetDependencyGraph.IsEmmReservedKeyword("hide", isNamedSection: false));
        Assert.True(AssetDependencyGraph.IsEmmReservedKeyword("hide", isNamedSection: true));
        Assert.True(AssetDependencyGraph.IsEmmReservedKeyword("main_default", isNamedSection: true));
        Assert.False(AssetDependencyGraph.IsEmmReservedKeyword("toon.fx", isNamedSection: true));

        using var ws = new TempCatalogWorkspace("graph-g11");
        string catalogDir = ws.CreateSubDirectory("catalog");
        string libDir = ws.CreateSubDirectory("lib");

        File.WriteAllBytes(Path.Combine(libDir, "shared_albedo.png"), [10, 20, 30, 40]);
        File.WriteAllBytes(Path.Combine(libDir, "toon02.bmp"), [77, 88, 99]); // local override for built-in toon02
        File.WriteAllText(Path.Combine(libDir, "shader.fx"), "// fx");

        // PMX uses shared_albedo.png
        File.WriteAllBytes(Path.Combine(libDir, "hero.pmx"), AssetCatalogTestFixtures.CreateMinimalPmxBytes(
            name: "Hero",
            textures: ["shared_albedo.png"]));

        // PMD uses shared_albedo.png + toon01.bmp (no local file -> OptionalSharedBuiltin) + toon02.bmp (local override -> Resolved)
        // Use toonIndex=1 (toon02.bmp) and also check toon01 when toonIndex=0 in a second PMD
        File.WriteAllBytes(Path.Combine(libDir, "retro_builtin.pmd"), AssetCatalogTestFixtures.CreateMinimalPmdBytes(
            name: "RetroBuiltin",
            texture: "shared_albedo.png",
            toonIndex: 0));
        File.WriteAllBytes(Path.Combine(libDir, "retro_override.pmd"), AssetCatalogTestFixtures.CreateMinimalPmdBytes(
            name: "RetroOverride",
            texture: "shared_albedo.png",
            toonIndex: 1));

        // EMM references hero.pmx, shader.fx, and reserved keywords none/hide/main_default
        File.WriteAllBytes(Path.Combine(libDir, "look.emm"), AssetCatalogTestFixtures.CreateMinimalEmmBytes(
            modelPath: "hero.pmx",
            accessoryPath: "missing_prop.x",
            shaderPath: "shader.fx"));

        CancellationToken ct = TestContext.Current.CancellationToken;
        var engine = new LocalAssetCatalogEngine(catalogDir);
        AssetCatalogRootRecord root = engine.AddLocalRoot(libDir, "Lib", cancellationToken: ct);
        engine.ScanLocalRoot(root.RootId, cancellationToken: ct);

        AssetCatalogSnapshot snap = engine.LoadSnapshot();
        AssetDependencyGraph graph = engine.BuildDependencyGraph();

        AssetRecord tex = snap.Assets.Single(a => a.RelativePath == "shared_albedo.png");
        AssetRecord pmx = snap.Assets.Single(a => a.RelativePath == "hero.pmx");
        AssetRecord pmdBuiltin = snap.Assets.Single(a => a.RelativePath == "retro_builtin.pmd");
        AssetRecord pmdOverride = snap.Assets.Single(a => a.RelativePath == "retro_override.pmd");
        AssetRecord toon2 = snap.Assets.Single(a => a.RelativePath == "toon02.bmp");
        AssetRecord emm = snap.Assets.Single(a => a.RelativePath == "look.emm");
        AssetRecord fx = snap.Assets.Single(a => a.RelativePath == "shader.fx");

        // Forward edges
        IReadOnlyList<AssetDependencyEdge> pmxFwd = graph.GetForwardDependencies(pmx.AssetId);
        Assert.Single(pmxFwd);
        Assert.Equal(tex.AssetId, pmxFwd[0].TargetAssetId);

        IReadOnlyList<AssetDependencyEdge> pmdBuiltinFwd = graph.GetForwardDependencies(pmdBuiltin.AssetId);
        Assert.Contains(pmdBuiltinFwd, e => e.RawReference == "toon01.bmp" && e.Status == AssetDependencyStatus.OptionalSharedBuiltin && e.TargetAssetId is null);

        IReadOnlyList<AssetDependencyEdge> pmdOverrideFwd = graph.GetForwardDependencies(pmdOverride.AssetId);
        Assert.Contains(pmdOverrideFwd, e => e.RawReference == "toon02.bmp" && e.Status == AssetDependencyStatus.Resolved && e.TargetAssetId == toon2.AssetId);

        IReadOnlyList<AssetDependencyEdge> emmFwd = graph.GetForwardDependencies(emm.AssetId);
        Assert.Contains(emmFwd, e => e.RawReference == "none" && e.Status == AssetDependencyStatus.ReservedKeyword);
        Assert.Contains(emmFwd, e => e.RawReference == "hide" && e.Status == AssetDependencyStatus.ReservedKeyword);
        Assert.Contains(emmFwd, e => e.RawReference == "main_default" && e.Status == AssetDependencyStatus.ReservedKeyword);
        Assert.Contains(emmFwd, e => e.TargetAssetId == fx.AssetId && e.Status == AssetDependencyStatus.Resolved);
        Assert.Contains(emmFwd, e => e.RawReference == "missing_prop.x" && e.Status == AssetDependencyStatus.Missing);

        // Reverse dependents of shared_albedo.png MUST include hero.pmx, retro_builtin.pmd, retro_override.pmd
        IReadOnlyList<string> texDependents = graph.GetReverseDependents(tex.AssetId);
        Assert.Equal(3, texDependents.Count);
        Assert.Contains(pmx.AssetId, texDependents);
        Assert.Contains(pmdBuiltin.AssetId, texDependents);
        Assert.Contains(pmdOverride.AssetId, texDependents);

        // Reverse dependents of hero.pmx MUST include look.emm
        Assert.Contains(emm.AssetId, graph.GetReverseDependents(pmx.AssetId));
    }

    // === Group 12: Directory migration (rejects tampered target) & single-asset relocation ambiguity rejection ===

    [Fact]
    public void Group12_DirectoryMigrationAndSingleAssetRelocationRejectTamperAndAmbiguity()
    {
        using var ws = new TempCatalogWorkspace("graph-g12");
        string catalogDir = ws.CreateSubDirectory("catalog");
        string oldLib = ws.CreateSubDirectory("old-lib");

        byte[] goodPmx = AssetCatalogTestFixtures.CreateMinimalPmxBytes(name: "GoodHero", comment: "GOOD");
        byte[] otherPmx = AssetCatalogTestFixtures.CreateMinimalPmxBytes(name: "SideHero", comment: "SIDE");
        byte[] wrongSameLen = AssetCatalogTestFixtures.CreateMinimalPmxBytes(name: "FakeHero", comment: "FAKE");
        Assert.Equal(otherPmx.Length, wrongSameLen.Length);

        File.WriteAllBytes(Path.Combine(oldLib, "good.pmx"), goodPmx);
        File.WriteAllBytes(Path.Combine(oldLib, "side.pmx"), otherPmx);

        CancellationToken ct = TestContext.Current.CancellationToken;
        var engine = new LocalAssetCatalogEngine(catalogDir);
        AssetCatalogRootRecord root = engine.AddLocalRoot(oldLib, "Old", cancellationToken: ct);
        engine.ScanLocalRoot(root.RootId, cancellationToken: ct);

        AssetRecord goodRecord = engine.LoadSnapshot().Assets.Single(a => a.RelativePath == "good.pmx");
        AssetRecord sideRecord = engine.LoadSnapshot().Assets.Single(a => a.RelativePath == "side.pmx");

        // Move directory to new-lib, but tamper side.pmx with same-length wrong bytes!
        string newLib = ws.CreateSubDirectory("new-lib");
        File.WriteAllBytes(Path.Combine(newLib, "good.pmx"), goodPmx);
        File.WriteAllBytes(Path.Combine(newLib, "side.pmx"), wrongSameLen);

        DirectoryMigrationResult mig = engine.MigrateDirectory(oldLib, newLib, ct);
        Assert.Contains(goodRecord.AssetId, mig.RelocatedAssetIds);
        Assert.Contains(sideRecord.AssetId, mig.MismatchedAssetIds);

        AssetRecord migratedGood = mig.UpdatedSnapshot.Assets.Single(a => a.AssetId == goodRecord.AssetId);
        AssetRecord rejectedSide = mig.UpdatedSnapshot.Assets.Single(a => a.AssetId == sideRecord.AssetId);
        Assert.Equal(Path.Combine(newLib, "good.pmx"), migratedGood.FullPath);
        Assert.Equal(AssetAvailabilityStatus.Available, migratedGood.Availability);
        // Tampered file was NOT silently rebound to new path
        Assert.Equal(AssetAvailabilityStatus.Modified, rejectedSide.Availability);
        Assert.Equal(Path.Combine(oldLib, "side.pmx"), rejectedSide.FullPath);

        // Remove original file after directory migration so 4D+4E AssetRelocationPlanner treats it as Missing.
        File.Delete(Path.Combine(oldLib, "side.pmx"));

        // Single-asset & batch relocation delegated to 4D+4E AssetRelocationPlanner:
        string searchRootA = ws.CreateSubDirectory("searchA");
        string searchRootB = ws.CreateSubDirectory("searchB");

        // 1. Only wrong same-length candidate -> NotFound (never binds wrong content; records rejected same-name candidate)
        string wrongNamed = Path.Combine(searchRootA, "side.pmx");
        File.WriteAllBytes(wrongNamed, wrongSameLen);
        CatalogRelocationPlanResult missPlan = engine.PlanAssetRelocation(
            [sideRecord.AssetId],
            new AssetRelocationScanOptions { SearchRoots = [searchRootA] },
            ct);
        AssetRelocationEntry missEntry = missPlan.Plan.FindEntry(missPlan.StableIdsByAssetId[sideRecord.AssetId])!;
        Assert.Equal(AssetRelocationEntryStatus.NotFound, missEntry.Status);
        Assert.Contains(wrongNamed, missEntry.RejectedSameNameCandidates);

        // 2. Unique exact SHA-256 match (even under a new filename!) -> Proposed (awaiting explicit confirmation)
        string uniqueRenamed = Path.Combine(searchRootA, "side_renamed.pmx");
        File.WriteAllBytes(uniqueRenamed, otherPmx);
        CatalogRelocationPlanResult uniquePlan = engine.PlanAssetRelocation(
            [sideRecord.AssetId],
            new AssetRelocationScanOptions { SearchRoots = [searchRootA] },
            ct);
        AssetRelocationEntry uniqueEntry = uniquePlan.Plan.FindEntry(uniquePlan.StableIdsByAssetId[sideRecord.AssetId])!;
        Assert.Equal(AssetRelocationEntryStatus.Proposed, uniqueEntry.Status);
        Assert.Equal(uniqueRenamed, uniqueEntry.ProposedPath);

        // 3. Second identical copy in searchRootB -> Ambiguous (MUST NOT pick one silently!)
        string duplicateCopy = Path.Combine(searchRootB, "side_copy.pmx");
        File.WriteAllBytes(duplicateCopy, otherPmx);
        CatalogRelocationPlanResult ambiguousPlan = engine.PlanAssetRelocation(
            [sideRecord.AssetId],
            new AssetRelocationScanOptions { SearchRoots = [searchRootA, searchRootB] },
            ct);
        AssetRelocationEntry ambiguousEntry = ambiguousPlan.Plan.FindEntry(ambiguousPlan.StableIdsByAssetId[sideRecord.AssetId])!;
        Assert.Equal(AssetRelocationEntryStatus.Ambiguous, ambiguousEntry.Status);
        Assert.Null(ambiguousEntry.ProposedPath);
        Assert.Equal(2, ambiguousEntry.CandidatePaths.Count);
        Assert.Contains(uniqueRenamed, ambiguousEntry.CandidatePaths);
        Assert.Contains(duplicateCopy, ambiguousEntry.CandidatePaths);

        // 4. Tight MaxScannedFiles budget caps scan cleanly without guessing
        CatalogRelocationPlanResult budgetPlan = engine.PlanAssetRelocation(
            [sideRecord.AssetId],
            new AssetRelocationScanOptions { SearchRoots = [searchRootA, searchRootB], MaxScannedFiles = 1 },
            ct);
        Assert.Contains(budgetPlan.Plan.Diagnostics, d => d.Contains("MaxScannedFiles", StringComparison.Ordinal));

        // 5. Batch relocation flags Contested when two distinct missing assets resolve to the same single physical file
        string extraRootDir = ws.CreateSubDirectory("extra-lib");
        string dupAssetPath = Path.Combine(extraRootDir, "side_dup.pmx");
        File.WriteAllBytes(dupAssetPath, otherPmx);
        AssetCatalogRootRecord extraRoot = engine.AddLocalRoot(extraRootDir, "Extra", cancellationToken: ct);
        engine.ScanLocalRoot(extraRoot.RootId, cancellationToken: ct);
        AssetRecord secondAsset = engine.LoadSnapshot().Assets.Single(a => a.RootId == extraRoot.RootId && a.RelativePath == "side_dup.pmx");
        File.Delete(dupAssetPath);

        CatalogRelocationPlanResult batchPlan = engine.PlanAssetRelocation(
            [sideRecord.AssetId, secondAsset.AssetId],
            new AssetRelocationScanOptions { SearchRoots = [searchRootA] },
            ct);
        Assert.Equal(2, batchPlan.Plan.Entries.Count);
        Assert.All(batchPlan.Plan.Entries, e => Assert.Equal(AssetRelocationEntryStatus.Contested, e.Status));

        // Duplicate input of the SAME AssetId is deduplicated cleanly and NOT falsely marked Contested.
        CatalogRelocationPlanResult sameIdPlan = engine.PlanAssetRelocation(
            [sideRecord.AssetId, sideRecord.AssetId],
            new AssetRelocationScanOptions { SearchRoots = [searchRootA] },
            ct);
        Assert.Single(sameIdPlan.Plan.Entries);
        Assert.Equal(AssetRelocationEntryStatus.Proposed, sameIdPlan.Plan.Entries[0].Status);
    }

    [Fact]
    public void Group12_RelocateAndMigrateRejectAncestorSubpathAndDependencyReparsePointsAndPreserveSecurityRejected()
    {
        using var ws = new TempCatalogWorkspace("graph-d-blk2-3");
        string catalogDir = ws.CreateSubDirectory("catalog");
        string oldLib = ws.CreateSubDirectory("old-lib");
        string oldTexDir = ws.CreateSubDirectory("old-lib", "tex");
        string oldSubDir = ws.CreateSubDirectory("old-lib", "sub");

        byte[] texBytes = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4];
        File.WriteAllBytes(Path.Combine(oldTexDir, "albedo.png"), texBytes);
        byte[] heroPmx = AssetCatalogTestFixtures.CreateMinimalPmxBytes(name: "Hero", textures: ["tex/albedo.png"]);
        byte[] subPmx = AssetCatalogTestFixtures.CreateMinimalPmxBytes(name: "SubHero", comment: "SUB1");
        File.WriteAllBytes(Path.Combine(oldLib, "hero.pmx"), heroPmx);
        File.WriteAllBytes(Path.Combine(oldSubDir, "sub.pmx"), subPmx);

        CancellationToken ct = TestContext.Current.CancellationToken;
        var engine = new LocalAssetCatalogEngine(catalogDir);
        AssetCatalogRootRecord root = engine.AddLocalRoot(oldLib, "OldLib", cancellationToken: ct);
        engine.ScanLocalRoot(root.RootId, cancellationToken: ct);

        AssetCatalogSnapshot snap = engine.LoadSnapshot();
        AssetRecord heroRecord = snap.Assets.Single(a => a.RelativePath == "hero.pmx");
        AssetRecord subRecord = snap.Assets.Single(a => a.RelativePath == "sub/sub.pmx");

        // D-BLK-2: PlanAssetRelocation (delegating to 4D+4E AssetRelocationPlanner) MUST reject searchRoot
        // under an ancestor reparse point (<reparse>/nested) and never propose it.
        string searchReparseBase = ws.CreateSubDirectory("search-reparse-base");
        string nestedUnderReparse = ws.CreateSubDirectory("search-reparse-base", "nested");
        File.WriteAllBytes(Path.Combine(nestedUnderReparse, "hero.pmx"), heroPmx);
        File.Delete(Path.Combine(oldLib, "hero.pmx"));

        AssetCatalogLimits reparseSearchLimits = AssetCatalogTestFixtures.CreateLimitsWithSimulatedReparsePoints(searchReparseBase);
        var reparseEngine = new LocalAssetCatalogEngine(catalogDir, reparseSearchLimits);
        CatalogRelocationPlanResult ancestorRejectedPlan = reparseEngine.PlanAssetRelocation(
            [heroRecord.AssetId],
            new AssetRelocationScanOptions { SearchRoots = [nestedUnderReparse] },
            ct);
        AssetRelocationEntry ancestorRejectedEntry = ancestorRejectedPlan.Plan.FindEntry(ancestorRejectedPlan.StableIdsByAssetId[heroRecord.AssetId])!;
        Assert.Equal(AssetRelocationEntryStatus.NotFound, ancestorRejectedEntry.Status);
        Assert.Null(ancestorRejectedEntry.ProposedPath);
        Assert.Contains(ancestorRejectedPlan.Plan.Diagnostics, d => d.Contains("reparse point", StringComparison.OrdinalIgnoreCase));

        // D-BLK-3: MigrateDirectory MUST reject:
        //  (1) dangling reparse point at candidate asset subpath (SecurityRejected, NOT Missing);
        //  (2) dependency resolved through a reparse point in newLib (dependency marked SecurityRejected);
        //  (3) pre-existing SecurityRejected dependency MUST NOT be overwritten to Resolved.
        string newLib = ws.CreateSubDirectory("new-lib");
        File.WriteAllBytes(Path.Combine(newLib, "hero.pmx"), heroPmx);

        // (1) Dangling reparse point at new-lib/sub (does not exist on disk)
        string newSubDangling = Path.Combine(newLib, "sub");
        Assert.False(Directory.Exists(newSubDangling));

        // (2) Reparse point at new-lib/tex containing albedo.png
        string newTexReparse = ws.CreateSubDirectory("new-lib", "tex");
        File.WriteAllBytes(Path.Combine(newTexReparse, "albedo.png"), texBytes);

        // (3) Inject a pre-existing SecurityRejected dependency on heroRecord that happens to exist in newLib
        File.WriteAllBytes(Path.Combine(newLib, "blocked_dep.png"), [9, 9, 9]);
        AssetDependencyRecord preRejectedDep = new()
        {
            RawReference = "blocked_dep.png",
            NormalizedRelativePath = "blocked_dep.png",
            ResolvedFullPath = Path.Combine(oldLib, "blocked_dep.png"),
            Kind = AssetDependencyKind.Texture,
            Status = AssetDependencyStatus.SecurityRejected,
            Diagnostic = "Previously rejected"
        };
        AssetCatalogSnapshot snapWithRejectedDep = snap with
        {
            Assets = snap.Assets.Select(a =>
                a.AssetId == heroRecord.AssetId
                    ? a with { Dependencies = [.. a.Dependencies, preRejectedDep] }
                    : a).ToArray()
        };

        AssetCatalogLimits migrateReparseLimits = AssetCatalogTestFixtures.CreateLimitsWithSimulatedReparsePoints(newSubDangling, newTexReparse);
        DirectoryMigrationResult mig = AssetDependencyGraph.MigrateDirectory(
            snapWithRejectedDep,
            oldLib,
            newLib,
            migrateReparseLimits,
            cancellationToken: ct);

        // Sub asset behind dangling junction MUST be SecurityRejected (NOT Missing).
        AssetRecord migratedSub = mig.UpdatedSnapshot.Assets.Single(a => a.AssetId == subRecord.AssetId);
        Assert.Equal(AssetAvailabilityStatus.SecurityRejected, migratedSub.Availability);
        Assert.DoesNotContain(subRecord.AssetId, mig.MissingAssetIds);
        Assert.Contains(subRecord.AssetId, mig.MismatchedAssetIds);

        // Hero asset migrated, its symlinked tex/albedo.png dependency is SecurityRejected,
        // and its pre-existing SecurityRejected dependency stays SecurityRejected.
        AssetRecord migratedHero = mig.UpdatedSnapshot.Assets.Single(a => a.AssetId == heroRecord.AssetId);
        Assert.Equal(AssetAvailabilityStatus.Available, migratedHero.Availability);

        AssetDependencyRecord albedoDep = migratedHero.Dependencies.Single(d => d.RawReference == "tex/albedo.png");
        Assert.Equal(AssetDependencyStatus.SecurityRejected, albedoDep.Status);
        Assert.Null(albedoDep.ResolvedFullPath);

        AssetDependencyRecord keptRejectedDep = migratedHero.Dependencies.Single(d => d.RawReference == "blocked_dep.png");
        Assert.Equal(AssetDependencyStatus.SecurityRejected, keptRejectedDep.Status);
    }
}
