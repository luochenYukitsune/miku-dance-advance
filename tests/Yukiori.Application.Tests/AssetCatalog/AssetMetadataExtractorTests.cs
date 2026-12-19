// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using System.Text;
using Xunit;
using Yukiori.Application.AssetCatalog;
using Yukiori.Core;
using Yukiori.Formats;

namespace Yukiori.Application.Tests.AssetCatalog;

public sealed class AssetMetadataExtractorTests
{
    // === Group 03: Read-only extraction for PMX, PMD, VMD, VPD, X + corruption resilience ===

    [Fact]
    public void Group03_ExtractsPmxPmdVmdVpdAndXMetadataAccurately()
    {
        using var ws = new TempCatalogWorkspace("meta-g3");
        string root = ws.CreateSubDirectory("lib");
        string texDir = ws.CreateSubDirectory("lib", "tex");
        File.WriteAllBytes(Path.Combine(texDir, "albedo.png"), [1, 2, 3, 4]);
        File.WriteAllBytes(Path.Combine(texDir, "sphere.spa"), [5, 6, 7]);
        File.WriteAllBytes(Path.Combine(root, "body.png"), [9, 8, 7]);
        File.WriteAllBytes(Path.Combine(root, "prop_albedo.png"), [4, 3, 2]);

        // PMX
        string pmxPath = Path.Combine(root, "yuki.pmx");
        File.WriteAllBytes(pmxPath, AssetCatalogTestFixtures.CreateMinimalPmxBytes(
            name: "雪織",
            englishName: "Yukiori",
            textures: ["tex/albedo.png", "tex/sphere.spa"],
            morphCount: 2));
        AssetExtractedMetadata pmx = AssetMetadataExtractor.ExtractFromFile(pmxPath, root);
        Assert.True(pmx.ParseSucceeded);
        Assert.Equal(LocalAssetKind.ModelPmx, pmx.Kind);
        Assert.Equal(AssetCategory.Character, pmx.Category);
        Assert.Equal("雪織", pmx.DisplayName);
        Assert.Equal("Yukiori", pmx.SecondaryName);
        Assert.Equal("2.0", pmx.FormatVersion);
        Assert.Equal(3, pmx.VertexCount);
        Assert.Equal(1, pmx.MaterialCount);
        Assert.Equal(1, pmx.BoneCount);
        Assert.Equal(2, pmx.MorphCount);
        Assert.Equal(2, pmx.Dependencies.Count);
        Assert.Contains(pmx.Dependencies, d => d.NormalizedRelativePath == "tex/albedo.png" && d.Kind == AssetDependencyKind.Texture && d.Status == AssetDependencyStatus.Resolved);
        Assert.Contains(pmx.Dependencies, d => d.NormalizedRelativePath == "tex/sphere.spa" && d.Kind == AssetDependencyKind.SphereTexture && d.Status == AssetDependencyStatus.Resolved);

        // PMD
        string pmdPath = Path.Combine(root, "classic.pmd");
        File.WriteAllBytes(pmdPath, AssetCatalogTestFixtures.CreateMinimalPmdBytes(name: "ClassicHero", texture: "body.png", toonIndex: 0));
        AssetExtractedMetadata pmd = AssetMetadataExtractor.ExtractFromFile(pmdPath, root);
        Assert.True(pmd.ParseSucceeded);
        Assert.Equal(LocalAssetKind.ModelPmd, pmd.Kind);
        Assert.Equal("ClassicHero", pmd.DisplayName);
        Assert.Equal("1.0", pmd.FormatVersion);
        Assert.Equal(3, pmd.VertexCount);
        Assert.Equal(1, pmd.BoneCount);
        Assert.Contains(pmd.Dependencies, d => d.NormalizedRelativePath == "body.png" && d.Status == AssetDependencyStatus.Resolved);
        Assert.Contains(pmd.Dependencies, d => d.RawReference == "toon01.bmp" && d.Status == AssetDependencyStatus.OptionalSharedBuiltin);

        // VMD
        string vmdPath = Path.Combine(root, "walk.vmd");
        File.WriteAllBytes(vmdPath, AssetCatalogTestFixtures.CreateMinimalVmdBytes(modelName: "Yukiori", lastFrame: 120));
        AssetExtractedMetadata vmd = AssetMetadataExtractor.ExtractFromFile(vmdPath, root);
        Assert.True(vmd.ParseSucceeded);
        Assert.Equal(LocalAssetKind.MotionVmd, vmd.Kind);
        Assert.Equal(AssetCategory.Motion, vmd.Category);
        Assert.Equal("Yukiori", vmd.SecondaryName);
        Assert.Equal(3, vmd.KeyframeCount);
        Assert.Equal(120u, vmd.DurationFrames);
        Assert.Contains("Yukiori", vmd.ModelReferences);

        // VPD
        string vpdPath = Path.Combine(root, "wave.vpd");
        File.WriteAllBytes(vpdPath, AssetCatalogTestFixtures.CreateMinimalVpdBytes(parentFileName: "yuki.osm"));
        AssetExtractedMetadata vpd = AssetMetadataExtractor.ExtractFromFile(vpdPath, root);
        Assert.True(vpd.ParseSucceeded);
        Assert.Equal(LocalAssetKind.PoseVpd, vpd.Kind);
        Assert.Equal(AssetCategory.Pose, vpd.Category);
        Assert.Equal(1, vpd.BoneCount);
        Assert.Equal(1, vpd.MorphCount);
        Assert.Contains("yuki.osm", vpd.ModelReferences);

        // DirectX .x
        string xPath = Path.Combine(root, "prop.x");
        File.WriteAllBytes(xPath, AssetCatalogTestFixtures.CreateMinimalXBytes("prop_albedo.png"));
        AssetExtractedMetadata xMeta = AssetMetadataExtractor.ExtractFromFile(xPath, root);
        Assert.True(xMeta.ParseSucceeded);
        Assert.Equal(LocalAssetKind.AccessoryX, xMeta.Kind);
        Assert.Equal(AssetCategory.Accessory, xMeta.Category);
        Assert.Equal(3, xMeta.VertexCount);
        Assert.Equal(1, xMeta.MaterialCount);
        Assert.Contains(xMeta.Dependencies, d => d.NormalizedRelativePath == "prop_albedo.png" && d.Status == AssetDependencyStatus.Resolved);

        // Corrupted PMX captures diagnostic instead of throwing unhandled exception
        string corruptPath = Path.Combine(root, "broken.pmx");
        File.WriteAllBytes(corruptPath, [0x00, 0x01, 0x02, 0x03]);
        AssetExtractedMetadata corrupt = AssetMetadataExtractor.ExtractFromFile(corruptPath, root);
        Assert.False(corrupt.ParseSucceeded);
        Assert.Equal(LocalAssetKind.ModelPmx, corrupt.Kind);
        Assert.NotEmpty(corrupt.Diagnostics);
    }

    // === Group 04: Read-only extraction for EMM, PMM, PMA, PMC, .mmdscene, and Lighting Preset ===

    [Fact]
    public void Group04_ExtractsEmmPmmPmaPmcMmdSceneAndLightingPresetMetadataAccurately()
    {
        using var ws = new TempCatalogWorkspace("meta-g4");
        string root = ws.CreateSubDirectory("proj");
        File.WriteAllBytes(Path.Combine(root, "hero.pmx"), AssetCatalogTestFixtures.CreateMinimalPmxBytes());
        File.WriteAllBytes(Path.Combine(root, "prop.x"), AssetCatalogTestFixtures.CreateMinimalXBytes());
        File.WriteAllText(Path.Combine(root, "toon.fx"), "// shader");
        string motionsDir = ws.CreateSubDirectory("proj", "motions");
        File.WriteAllBytes(Path.Combine(motionsDir, "dance.vmd"), AssetCatalogTestFixtures.CreateMinimalVmdBytes());

        // EMM
        string emmPath = Path.Combine(root, "scene.emm");
        File.WriteAllBytes(emmPath, AssetCatalogTestFixtures.CreateMinimalEmmBytes("hero.pmx", "prop.x", "toon.fx"));
        AssetExtractedMetadata emm = AssetMetadataExtractor.ExtractFromFile(emmPath, root);
        Assert.True(emm.ParseSucceeded);
        Assert.Equal(LocalAssetKind.EffectEmm, emm.Kind);
        Assert.Equal(AssetCategory.Effect, emm.Category);
        Assert.Equal("3", emm.FormatVersion);
        Assert.Equal(2, emm.ObjectCount);
        Assert.Contains(emm.Dependencies, d => d.RawReference == "none" && d.Status == AssetDependencyStatus.ReservedKeyword);
        Assert.Contains(emm.Dependencies, d => d.RawReference == "hide" && d.Status == AssetDependencyStatus.ReservedKeyword);
        Assert.Contains(emm.Dependencies, d => d.RawReference == "main_default" && d.Status == AssetDependencyStatus.ReservedKeyword);
        Assert.Contains(emm.Dependencies, d => d.NormalizedRelativePath == "toon.fx" && d.Status == AssetDependencyStatus.Resolved);

        // PMM v2
        string pmmPath = Path.Combine(root, "legacy.pmm");
        File.WriteAllBytes(pmmPath, AssetCatalogTestFixtures.CreateMinimalPmmV2Bytes("hero.pmx"));
        AssetExtractedMetadata pmm = AssetMetadataExtractor.ExtractFromFile(pmmPath, root);
        Assert.True(pmm.ParseSucceeded);
        Assert.Equal(LocalAssetKind.ProjectPmm, pmm.Kind);
        Assert.Equal(AssetCategory.Project, pmm.Category);
        Assert.Equal("2", pmm.FormatVersion);
        Assert.Equal(1, pmm.ObjectCount);
        Assert.Equal("1280", pmm.ExtraFields["outputWidth"]);
        Assert.Contains(pmm.Dependencies, d => d.NormalizedRelativePath == "hero.pmx" && d.Status == AssetDependencyStatus.Resolved);

        // PMA (validated via canonical PmaProjectStore.InspectPackageMetadata)
        string pmaPath = Path.Combine(root, "modern.pma");
        File.WriteAllBytes(pmaPath, AssetCatalogTestFixtures.CreateMinimalArchiveProjectBytes(PmaProjectStore.Format, "hero.pmx"));
        AssetExtractedMetadata pma = AssetMetadataExtractor.ExtractFromFile(pmaPath, root);
        Assert.True(pma.ParseSucceeded);
        Assert.Equal(LocalAssetKind.ProjectPma, pma.Kind);
        Assert.Equal(AssetCategory.Project, pma.Category);
        Assert.Equal(1, pma.ObjectCount);
        Assert.Equal(PmaProjectStore.Format, pma.ExtraFields["archiveFormat"]);
        Assert.Contains("hero.pmx", pma.ModelReferences);

        // PMC (validated via canonical PmcProjectStore.InspectPackageMetadata)
        string pmcPath = Path.Combine(root, "classic.pmc");
        File.WriteAllBytes(pmcPath, AssetCatalogTestFixtures.CreateMinimalArchiveProjectBytes(PmcProjectStore.Format, "hero.pmx"));
        AssetExtractedMetadata pmc = AssetMetadataExtractor.ExtractFromFile(pmcPath, root);
        Assert.True(pmc.ParseSucceeded);
        Assert.Equal(LocalAssetKind.ProjectPmc, pmc.Kind);
        Assert.Equal(PmcProjectStore.Format, pmc.ExtraFields["archiveFormat"]);
        Assert.Contains("hero.pmx", pmc.ModelReferences);

        // .mmdscene (animated + static)
        string animScenePath = Path.Combine(root, "anim.mmdscene");
        File.WriteAllBytes(animScenePath, AssetCatalogTestFixtures.CreateMinimalMmdSceneBytes("hero.pmx", "motions/dance.vmd", animated: true));
        AssetExtractedMetadata animScene = AssetMetadataExtractor.ExtractFromFile(animScenePath, root);
        Assert.True(animScene.ParseSucceeded);
        Assert.Equal(LocalAssetKind.ProjectMmdScene, animScene.Kind);
        Assert.Equal("10", animScene.FormatVersion);
        Assert.Equal(1, animScene.ObjectCount);
        Assert.Equal(1, animScene.LightCount);
        Assert.Contains(animScene.Dependencies, d => d.NormalizedRelativePath == "hero.pmx" && d.Status == AssetDependencyStatus.Resolved);
        Assert.Contains(animScene.Dependencies, d => d.NormalizedRelativePath == "motions/dance.vmd" && d.Status == AssetDependencyStatus.Resolved);

        string staticScenePath = Path.Combine(root, "static.mmdscene");
        File.WriteAllBytes(staticScenePath, AssetCatalogTestFixtures.CreateMinimalMmdSceneBytes("hero.pmx", null, animated: false));
        AssetExtractedMetadata staticScene = AssetMetadataExtractor.ExtractFromFile(staticScenePath, root);
        Assert.True(staticScene.ParseSucceeded);
        Assert.Equal(SceneProjectStore.Format, staticScene.ExtraFields["sceneFormat"]);

        // Lighting Preset (.json)
        string lightPath = Path.Combine(root, "portrait-soft.json");
        File.WriteAllBytes(lightPath, AssetCatalogTestFixtures.CreateMinimalLightingPresetBytes());
        AssetExtractedMetadata light = AssetMetadataExtractor.ExtractFromFile(lightPath, root);
        Assert.True(light.ParseSucceeded);
        Assert.Equal(LocalAssetKind.LightingPreset, light.Kind);
        Assert.Equal(AssetCategory.Lighting, light.Category);
        Assert.Equal("Portrait soft light", light.DisplayName);
        Assert.Equal(3, light.LightCount);

        // B-NBLK-1: EMM duplicate shader references ("toon.fx") are deduplicated.
        Assert.Single(emm.Dependencies, d => d.NormalizedRelativePath == "toon.fx" && d.Kind == AssetDependencyKind.EffectShader);
    }

    [Fact]
    public void Group04_NonObjectJsonRootsAndArrayItemsDoNotThrowInvalidOperationException()
    {
        // B-BLK-2: Malformed non-object JSON roots and array items in .mmdscene/.pma/.pmc must produce ParseSucceeded=false, never throw.
        using var ws = new TempCatalogWorkspace("meta-b-blk2");
        string root = ws.CreateSubDirectory("proj");

        string[] malformedScenes =
        [
            "[]",
            "null",
            "123",
            "{\"format\":\"yukiori.scene-animation-project\",\"version\":10,\"layout\":{\"objects\":[null]},\"motions\":[],\"media\":[]}",
            "{\"format\":\"yukiori.scene-animation-project\",\"version\":10,\"layout\":{\"objects\":[]},\"motions\":[42],\"media\":[]}",
            "{\"format\":\"yukiori.scene-animation-project\",\"version\":10,\"layout\":{\"objects\":[]},\"motions\":[],\"media\":[\"bad\"]}"
        ];

        for (int i = 0; i < malformedScenes.Length; i++)
        {
            string scenePath = Path.Combine(root, $"bad_{i}.mmdscene");
            File.WriteAllText(scenePath, malformedScenes[i], Encoding.UTF8);
            AssetExtractedMetadata meta = AssetMetadataExtractor.ExtractFromFile(scenePath, root);
            Assert.False(meta.ParseSucceeded);
            Assert.Equal(LocalAssetKind.ProjectMmdScene, meta.Kind);
            Assert.NotEmpty(meta.Diagnostics);
        }

        string[] malformedManifests =
        [
            "[]",
            "null",
            $"{{\"format\":\"{PmaProjectStore.Format}\",\"version\":1,\"models\":[null]}}"
        ];

        for (int i = 0; i < malformedManifests.Length; i++)
        {
            string pmaPath = Path.Combine(root, $"bad_{i}.pma");
            using (var ms = new MemoryStream())
            {
                using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                {
                    ZipArchiveEntry entry = zip.CreateEntry("manifest.json");
                    using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
                    writer.Write(malformedManifests[i]);
                }

                File.WriteAllBytes(pmaPath, ms.ToArray());
            }

            AssetExtractedMetadata meta = AssetMetadataExtractor.ExtractFromFile(pmaPath, root);
            Assert.False(meta.ParseSucceeded);
            Assert.Equal(LocalAssetKind.ProjectPma, meta.Kind);
            Assert.NotEmpty(meta.Diagnostics);
        }
    }

    [Fact]
    public void Group04_OrdinaryJsonFilesAreOtherAndReparseAndSizeLimitsAreEnforced()
    {
        // B-BLK-3: Ordinary .json files (with comments/trailing commas, deep nesting, or invalid syntax) must NOT be classified as corrupted LightingPreset.
        using var ws = new TempCatalogWorkspace("meta-b-blk3");
        string root = ws.CreateSubDirectory("proj");

        string commentJson = Path.Combine(root, "tsconfig.json");
        File.WriteAllText(commentJson, "// comment\n{ \"trailing\": true, }\n", Encoding.UTF8);
        AssetExtractedMetadata commentMeta = AssetMetadataExtractor.ExtractFromFile(commentJson, root);
        Assert.Equal(LocalAssetKind.Other, commentMeta.Kind);
        Assert.Equal(AssetCategory.Other, commentMeta.Category);
        Assert.True(commentMeta.ParseSucceeded);

        string deepJson = Path.Combine(root, "deep.json");
        File.WriteAllText(deepJson, new string('[', 24) + new string(']', 24), Encoding.UTF8);
        AssetExtractedMetadata deepMeta = AssetMetadataExtractor.ExtractFromFile(deepJson, root);
        Assert.Equal(LocalAssetKind.Other, deepMeta.Kind);
        Assert.True(deepMeta.ParseSucceeded);

        string brokenOrdinaryJson = Path.Combine(root, "broken.json");
        File.WriteAllText(brokenOrdinaryJson, "{ not valid json", Encoding.UTF8);
        AssetExtractedMetadata brokenOrdinaryMeta = AssetMetadataExtractor.ExtractFromFile(brokenOrdinaryJson, root);
        Assert.Equal(LocalAssetKind.Other, brokenOrdinaryMeta.Kind);
        Assert.True(brokenOrdinaryMeta.ParseSucceeded);

        // Confirmed MDA_LIGHTING_PRESET with broken payload MUST still be classified as corrupted LightingPreset.
        string brokenPreset = Path.Combine(root, "broken_preset.json");
        File.WriteAllText(brokenPreset, "{\"format\":\"MDA_LIGHTING_PRESET\",\"version\":1,\"lighting\":\"invalid\"}", Encoding.UTF8);
        AssetExtractedMetadata brokenPresetMeta = AssetMetadataExtractor.ExtractFromFile(brokenPreset, root);
        Assert.Equal(LocalAssetKind.LightingPreset, brokenPresetMeta.Kind);
        Assert.Equal(AssetCategory.Lighting, brokenPresetMeta.Category);
        Assert.False(brokenPresetMeta.ParseSucceeded);

        // Tight MaxAssetFileBytes MUST be enforced on .json files.
        string overLimitJson = Path.Combine(root, "overlimit.json");
        File.WriteAllText(overLimitJson, "{\"key\":\"" + new string('x', 200) + "\"}", Encoding.UTF8);
        AssetExtractedMetadata overLimitMeta = AssetMetadataExtractor.ExtractFromFile(
            overLimitJson,
            root,
            new AssetCatalogLimits { MaxAssetFileBytes = 64 });
        Assert.Equal(LocalAssetKind.Other, overLimitMeta.Kind);
        Assert.False(overLimitMeta.ParseSucceeded);

        // Large .json (> SceneLightingPreset.MaxFileBytes) behind a reparse point MUST NOT bypass RejectReparsePoints!
        string linkedDir = ws.CreateSubDirectory("proj", "linked-json-dir");
        string linkedLargeJson = Path.Combine(linkedDir, "large.json");
        File.WriteAllBytes(linkedLargeJson, new byte[SceneLightingPreset.MaxFileBytes + 64]);

        AssetCatalogLimits reparseLimits = AssetCatalogTestFixtures.CreateLimitsWithSimulatedReparsePoints(linkedDir);
        Assert.Throws<AssetCatalogSecurityException>(() =>
            AssetMetadataExtractor.ExtractFromFile(linkedLargeJson, root, reparseLimits));
    }
}
