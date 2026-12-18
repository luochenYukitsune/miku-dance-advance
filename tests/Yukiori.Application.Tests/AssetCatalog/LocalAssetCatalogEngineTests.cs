// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Xunit;
using Yukiori.Application.AssetCatalog;

namespace Yukiori.Application.Tests.AssetCatalog;

public sealed class LocalAssetCatalogEngineTests
{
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

        // 1. Healthy baseline across both actor slots of Project A
        IReadOnlyList<AssetDriftDiagnosis> healthy = reloadedEngine.DiagnoseProjectReferences("proj-a", ct);
        Assert.Equal(2, healthy.Count);
        Assert.All(healthy, d => Assert.Equal(AssetDriftStatus.Healthy, d.Status));

        // 2. Replace texture with same-length wrong bytes -> DependencyDrifted with exact relative path
        File.WriteAllBytes(texPath, texTamperedSameLen);
        IReadOnlyList<AssetDriftDiagnosis> depDrifted = reloadedEngine.DiagnoseProjectReferences("proj-a", ct);
        Assert.Equal(2, depDrifted.Count);
        Assert.All(depDrifted, d =>
        {
            Assert.Equal(AssetDriftStatus.DependencyDrifted, d.Status);
            Assert.Equal("tex/face.png", d.AffectedDependencyRelativePath);
        });

        // 3. Restore texture, replace primary PMX with same-name same-length wrong PMX -> ContentDrifted
        File.WriteAllBytes(texPath, texOriginal);
        File.WriteAllBytes(pmxPath, pmxWrongSameLen);
        IReadOnlyList<AssetDriftDiagnosis> contentDrifted = reloadedEngine.DiagnoseProjectReferences("proj-b", ct);
        Assert.Single(contentDrifted);
        Assert.Equal(AssetDriftStatus.ContentDrifted, contentDrifted[0].Status);
        Assert.Equal(leadAsset.Digest, contentDrifted[0].ExpectedDigest);
        Assert.Equal(AssetCatalogFileSystem.ComputeBytesSha256Hex(pmxWrongSameLen), contentDrifted[0].ObservedDigest?.Sha256Hex);

        // 4. Delete primary PMX -> Missing
        File.Delete(pmxPath);
        IReadOnlyList<AssetDriftDiagnosis> missingDiag = reloadedEngine.DiagnoseProjectReferences("proj-a", ct);
        Assert.Equal(2, missingDiag.Count);
        Assert.All(missingDiag, d => Assert.Equal(AssetDriftStatus.Missing, d.Status));
    }
}
