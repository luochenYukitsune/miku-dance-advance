// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Yukiori.ViewOutput.D3D12;
using Xunit;
using SceneSnapshot = Yukiori.Core.SceneSnapshot;

namespace Mda.Plugins.E2E.Tests.Tier1;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F16")]
public sealed class T1_F16_StylePluginContractsAndCompatTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T1_A1_01_BundledSuiteContainsExactlyThreeStylePluginsAndZeroGenshin()
    {
        using var scope = new E2ETempScope();
        string repoRoot = RepoGateRunner.FindRepoRoot();
        string appDir = T1_F16_BundledPluginsExamplesDocsTests.ResolveAppOutputDirectory(repoRoot);
        bool isSelfContained = File.Exists(Path.Combine(appDir, "System.Private.CoreLib.dll"));

        var (exitCode, stdout, stderr) = await RepoGateRunner.RunVerifyBundledPluginsAsync(
            appDir,
            skipRuntimeLoad: !isSelfContained,
            workDirectory: scope.Subdir("verify-work"),
            cancellationToken: Token);
        Assert.True(exitCode == 0, $"verify-bundled-plugins.ps1 failed for '{appDir}':\n{stdout}\n{stderr}");

        string[] expectedIds = ["mda.style.star-rail", "mda.style.wuthering-waves", "mda.style.endfield"];
        Assert.Equal(expectedIds, EditorPluginService.BundledDefaultPluginIds);

        string pluginsRoot = Path.Combine(AppContext.BaseDirectory, "plugins");
        await using var svc = new EditorPluginService(
            scope.Subdir("user-plugins"),
            scope.FilePath("settings/enabled.json"),
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            [pluginsRoot],
            EditorPluginAuthorization.IsBundled,
            settingsDirectory: scope.Subdir("settings"));
        await svc.InitializeAsync(Token);

        Assert.Equal(3, svc.Manager.Plugins.Count);
        Assert.Equal(3, svc.Styles.Count);
        Assert.Null(svc.CurrentStyleCatalog.FindStyle("genshin"));
        Assert.NotNull(svc.CurrentStyleCatalog.FindStyle("star-rail"));
        Assert.NotNull(svc.CurrentStyleCatalog.FindStyle("wuthering-waves"));
        Assert.NotNull(svc.CurrentStyleCatalog.FindStyle("endfield"));
    }

    [Fact]
    public void T1_A1_02_EachBundledStylePluginDependsSolelyOnContractsAndOmitsPdbs()
    {
        RepoGateRunner.VerifyBundledStylePluginContractsOnly();

        string stagedPlugins = Path.Combine(AppContext.BaseDirectory, "plugins");
        if (Directory.Exists(stagedPlugins))
            RepoGateRunner.VerifyBundledStylePluginContractsOnly(stagedPlugins);
    }

    [Fact]
    public async Task T1_A1_03_LocalizationGateAndSourceIndexSyncWithZeroGenshinKeys()
    {
        var (exitCode, stdout, stderr) = await RepoGateRunner.RunCheckLocalizationAsync(Token);
        Assert.True(exitCode == 0, $"check-localization.py failed:\n{stdout}\n{stderr}");

        RepoGateRunner.VerifySourceIndex();

        string repoRoot = RepoGateRunner.FindRepoRoot();
        string locDir = Path.Combine(repoRoot, "src", "Mda.App", "Assets", "Localization");
        foreach (string lang in new[] { "zh-CN", "en", "ja" })
        {
            string path = Path.Combine(locDir, $"{lang}.json");
            Assert.True(File.Exists(path), $"Localization file missing: '{path}'.");
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                Assert.DoesNotContain("genshin", prop.Name, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public async Task T1_A1_05_StarRailContractMetadataModesAndGlobalParametersUnmodified()
    {
        string pluginsRoot = Path.Combine(AppContext.BaseDirectory, "plugins");
        await using var manager = new PluginManager(
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            [new(PluginCapabilities.RenderingStyles, typeof(IRenderingStyleProvider))]);
        Assert.True((await manager.RefreshAsync([pluginsRoot], Token)).Succeeded);
        Assert.True((await manager.EnableAsync("mda.style.star-rail", Token)).Succeeded);

        var style = manager.Extensions
            .GetExtensions<IRenderingStyleProvider>(PluginCapabilities.RenderingStyles)
            .SelectMany(static p => p.Value.GetStyles())
            .Single(static s => string.Equals(s.StyleId, "star-rail", StringComparison.Ordinal));

        Assert.True(style.SupportsMaterialRoleGuessing);
        Assert.Equal(new StyleFaceEyeDefaults(0.14f, 0.08f, 0.05f), style.DefaultFaceEye);
        Assert.Equal(["default", "face-sdf", "hair", "body", "lightmap-ramp"],
            style.MaterialModes.Select(static m => m.ModeId).ToArray());

        string[] expectedParamKeys =
        [
            "shadowStrength", "shadowValue", "shadowHue", "shadowTint",
            "warmColor", "warmStrength", "rimEdge", "rimStrength",
            "saturation", "contrast", "brightness", "outlineValue", "outlineSaturation"
        ];
        Assert.Equal(expectedParamKeys, style.StyleParameters.Select(static p => p.Key).ToArray());
    }

    [Fact]
    public void T1_A2_03_LegacySchemaV1ThroughV12GenshinProfilesDecodeAndResolveToMmd()
    {
        var tex = new SceneTexture("tex", 2, 3, new byte[2 * 3 * 4]);
        var snapshot = new SceneSnapshot(
            [
                new(new(-1f, -1f, 0f), -Vector3.UnitZ, new(0f, 0f)),
                new(new(0f, 1f, 0f), -Vector3.UnitZ, new(0.5f, 1f)),
                new(new(1f, -1f, 0f), -Vector3.UnitZ, new(1f, 0f))
            ],
            [0, 1, 2],
            [new("mat0", 0, 3, Vector4.One, Vector3.Zero, Vector3.Zero, 1f)],
            [tex, tex, tex, tex]);
        var sourceRest = new OriginalFrameScene(new OriginalStyleScene(snapshot, [new(Vector3.One)]));
        var layout = D3D12MaterialBindingLayout.Capture(sourceRest);

        static JsonObject TexGuardJson(int ordinal, D3D12MaterialBindingLayout l)
        {
            var g = l.CaptureTexture(ordinal);
            return new JsonObject
            {
                ["sourceSceneTextureOrdinal"] = g.SourceSceneTextureOrdinal,
                ["width"] = g.Width,
                ["height"] = g.Height,
                ["kind"] = g.Kind.ToString(),
                ["rgbaSha256"] = g.RgbaSha256
            };
        }

        foreach (var (schema, modeKind) in new (int Schema, string Mode)[]
        {
            (1, "face"),
            (3, "hair-atlas"),
            (6, "metallic-v6"),
            (7, "metallic-v7"),
            (12, "hair")
        })
        {
            var row = new JsonObject
            {
                ["localMaterialIndex"] = 0,
                ["role"] = modeKind == "face" ? "Face" : "Hair",
                ["faceNormalShadeStrength"] = 0.35,
                ["faceGeometricShadowStrength"] = 1.0,
                ["eyeGeometricShadowStrength"] = 0.2,
                ["pmxMaterialTreatment"] = null,
                ["face"] = modeKind == "face" ? new JsonObject
                {
                    ["pipelineId"] = "genshin",
                    ["primary"] = TexGuardJson(0, layout),
                    ["secondary"] = null,
                    ["headBasis"] = "FixedWorld",
                    ["headWorldForward"] = new JsonArray(0, 0, 1),
                    ["headWorldRight"] = new JsonArray(1, 0, 0),
                    ["transition"] = 0.01,
                    ["offset"] = 0.5,
                    ["encoding"] = "GenshinSoftFace"
                } : null,
                ["genshinHair"] = modeKind == "hair" ? new JsonObject
                {
                    ["texture"] = TexGuardJson(0, layout),
                    ["globalSpecularScale"] = 0.5,
                    ["shininess"] = 16.0,
                    ["multiplier"] = 0.5,
                    ["intensity"] = 0.8
                } : null,
                ["starMcHair"] = null
            };

            if (schema >= 2) row["endfieldRim"] = null;
            if (schema >= 3) row["genshinHairAtlas"] = modeKind == "hair-atlas" ? new JsonObject
            {
                ["lightmap"] = TexGuardJson(0, layout),
                ["atlas"] = TexGuardJson(1, layout),
                ["atlasEncoding"] = "LinearRgb",
                ["explicitRowId"] = 1.0,
                ["dayNight"] = 0.0,
                ["shadowPosition"] = 0.7,
                ["shadowRampWidth"] = 0.18,
                ["vertexWidth"] = 1.0,
                ["vertexAo"] = 1.0,
                ["useLightmapAo"] = 0.0,
                ["useVertexColorAo"] = 0.0
            } : null;
            if (schema >= 4) row["endfieldHair"] = null;
            if (schema >= 5) row["endfieldMatcap"] = null;
            if (schema >= 6) row["genshinMetallic"] = modeKind is "metallic-v6" or "metallic-v7" ? new JsonObject
            {
                ["lightmap"] = TexGuardJson(0, layout),
                ["matcap"] = TexGuardJson(1, layout),
                ["matcapEncoding"] = "LinearRgb",
                ["darkColor"] = new JsonArray(0.7, 0.7, 0.7),
                ["lightColor"] = new JsonArray(1.0, 1.0, 1.0),
                ["shadowMultiplyColor"] = new JsonArray(0.85, 0.85, 0.85),
                ["enableMetallics"] = 0.3,
                ["tileScale"] = 1.0,
                ["brightness"] = 1.0,
                ["litMode"] = "PrimaryResponse",
                ["uniformLitFactor"] = 1.0
            } : null;
            if (modeKind == "metallic-v7")
            {
                row["genshinMetallic"]!["specular"] = new JsonObject
                {
                    ["color"] = new JsonArray(1.0, 1.0, 1.0),
                    ["sharpColor"] = new JsonArray(1.0, 1.0, 1.0),
                    ["shininess"] = 12.0,
                    ["scale"] = 0.5,
                    ["attenuation"] = 1.0,
                    ["sharpOffset"] = 0.2,
                    ["ramp"] = null,
                    ["rampMix"] = 0.0
                };
            }
            if (schema >= 12) row["starMcBody"] = null;

            var doc = new JsonObject
            {
                ["format"] = "mda-d3d12-material-binding-profile",
                ["schemaVersion"] = schema,
                ["stableId"] = $"legacy-v{schema}-{modeKind}",
                ["name"] = "Legacy Genshin Profile",
                ["layoutVersion"] = layout.Version,
                ["layoutFingerprint"] = layout.Fingerprint,
                ["materials"] = new JsonArray(row)
            };

            byte[] payload = Encoding.UTF8.GetBytes(doc.ToJsonString());
            var profile = D3D12MaterialBindingProfileJson.Decode(payload);
            Assert.NotEmpty(profile.Materials[0].PluginBindings);
            Assert.Equal("genshin", profile.Materials[0].PluginBindings[0].StyleId);

            var resolved = D3D12MaterialBindingProfileResolver.Resolve(
                profile, sourceRest, Guid.NewGuid(), "mmd", D3D12ViewStyleCatalog.Empty);
            Assert.Empty(resolved.PluginBindings);
            Assert.Equal(64, layout.Fingerprint.Length);
            Assert.NotEqual(new string('0', 64), layout.Fingerprint);
        }
    }

    [Fact]
    public void T1_A2_04_GeneratedStyleMaterialRestoreAcceptsHistoricalGenshinManifest()
    {
        var sourceTex = new SceneTexture("src-albedo", 2, 2, new byte[]
        {
            200, 180, 160, 255,
            200, 180, 160, 255,
            200, 180, 160, 255,
            200, 180, 160, 255
        });
        var map0 = new SceneTexture("GENERATED/mda-four-style-aux-v1/lightmap", 16, 16, Enumerable.Repeat((byte)160, 16 * 16 * 4).ToArray());
        var map1 = new SceneTexture("GENERATED/mda-four-style-aux-v1/atlas", 16, 16, Enumerable.Repeat((byte)220, 16 * 16 * 4).ToArray());

        var snapshot = new SceneSnapshot(
            [
                new(new(-1f, -1f, 0f), -Vector3.UnitZ, new(0f, 0f)),
                new(new(0f, 1f, 0f), -Vector3.UnitZ, new(0.5f, 1f)),
                new(new(1f, -1f, 0f), -Vector3.UnitZ, new(1f, 0f))
            ],
            [0, 1, 2],
            [new("hair", 0, 3, new(0.9f, 0.8f, 0.7f, 1f), Vector3.Zero, Vector3.Zero, 1f, DiffuseTexture: 0)],
            [sourceTex, map0, map1]);
        var sourceRest = new OriginalFrameScene(new OriginalStyleScene(snapshot, [new(Vector3.One)]));
        var layout = D3D12MaterialBindingLayout.Capture(sourceRest);

        var lightmapGuard = layout.CaptureTexture(1);
        var atlasGuard = layout.CaptureTexture(2);
        var binding = new StyleMaterialBindingData(
            "genshin",
            "hair-atlas",
            new Dictionary<string, int>(StringComparer.Ordinal) { ["lightmap"] = 1, ["atlas"] = 2 });
        var profile = new D3D12MaterialBindingProfile(
            "legacy-genshin-gen",
            "Legacy Genshin Generated",
            layout.Fingerprint,
            [
                new D3D12MaterialBindingProfileRow(
                    0,
                    D3D12CharacterMaterialRole.Hair,
                    pluginBindings: [binding],
                    textureGuards: [lightmapGuard, atlasGuard])
            ],
            layout.Version,
            pipelineId: "genshin");

        string srcSha = Convert.ToHexString(SHA256.HashData(sourceTex.Rgba));
        var manifest = new JsonObject
        {
            ["schemaVersion"] = 2,
            ["generatorRevision"] = D3D12GeneratedStyleMaterialPreparation.GeneratorRevision,
            ["isGenerated"] = true,
            ["pipelineId"] = "genshin",
            ["profileStableId"] = "legacy-genshin-gen",
            ["firstGeneratedOrdinal"] = 1,
            ["materials"] = new JsonArray(new JsonObject
            {
                ["localMaterialIndex"] = 0,
                ["sourceOrdinal"] = 0,
                ["sourceRgbaSha256"] = srcSha,
                ["sourceWidth"] = 2,
                ["sourceHeight"] = 2,
                ["options"] = new JsonObject
                {
                    ["kind"] = (int)D3D12GeneratedPmxSurfaceKind.Hair,
                    ["mapSize"] = 16,
                    ["heightFromLuminanceStrength"] = 0.0
                },
                ["outputs"] = new JsonArray(
                    new JsonObject
                    {
                        ["name"] = "lightmap",
                        ["guard"] = new JsonObject
                        {
                            ["sourceSceneTextureOrdinal"] = lightmapGuard.SourceSceneTextureOrdinal,
                            ["width"] = lightmapGuard.Width,
                            ["height"] = lightmapGuard.Height,
                            ["kind"] = (int)lightmapGuard.Kind,
                            ["rgbaSha256"] = lightmapGuard.RgbaSha256
                        },
                        ["userEdited"] = false
                    },
                    new JsonObject
                    {
                        ["name"] = "atlas",
                        ["guard"] = new JsonObject
                        {
                            ["sourceSceneTextureOrdinal"] = atlasGuard.SourceSceneTextureOrdinal,
                            ["width"] = atlasGuard.Width,
                            ["height"] = atlasGuard.Height,
                            ["kind"] = (int)atlasGuard.Kind,
                            ["rgbaSha256"] = atlasGuard.RgbaSha256
                        },
                        ["userEdited"] = false
                    })
            })
        };

        byte[] manifestBytes = Encoding.UTF8.GetBytes(manifest.ToJsonString());
        var restored = D3D12GeneratedStyleMaterialPreparation.Restore(sourceRest, profile, manifestBytes);
        Assert.Equal("genshin", restored.PipelineId);
        Assert.Single(restored.Profile.Materials);
    }

    [Fact]
    public async Task T1_A3_01_WutheringWavesClassifyMaterialResolvesBindingsWithoutNameOrGuessing()
    {
        var style = await LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        Assert.True(style.SupportsMaterialRoleGuessing);

        var faceBinding = new StyleMaterialBindingData(
            "wuthering-waves", "face-sdf",
            new Dictionary<string, int>(StringComparer.Ordinal) { ["primary"] = 0 },
            new Dictionary<string, double>(StringComparer.Ordinal) { ["transition"] = 0.05, ["offset"] = 0.5 },
            StringValues: new Dictionary<string, string>(StringComparer.Ordinal) { ["encoding"] = "Alpha" },
            BoneBinding: new StyleBoneAxisBinding(StyleBoneTrackingMode.FixedWorld, FixedWorldForward: Vector3.UnitZ, FixedWorldRight: Vector3.UnitX));
        var hairBinding = new StyleMaterialBindingData(
            "wuthering-waves", "hair",
            new Dictionary<string, int>(StringComparer.Ordinal) { ["highlight"] = 0, ["shadow"] = 1 },
            StringValues: new Dictionary<string, string>(StringComparer.Ordinal) { ["highlightChannel"] = "Alpha" });
        var bodyBinding = new StyleMaterialBindingData(
            "wuthering-waves", "body",
            new Dictionary<string, int>(StringComparer.Ordinal) { ["normal"] = 0, ["detail"] = 1, ["mask"] = 2, ["matcap"] = 3 },
            new Dictionary<string, double>(StringComparer.Ordinal) { ["warmBandStrength"] = 0.6 });

        Assert.Equal(StyleMaterialRole.Face, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, null, null, false, [faceBinding])).ResolvedRole);
        Assert.Equal(StyleMaterialRole.Hair, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, null, null, false, [hairBinding])).ResolvedRole);
        Assert.Equal(StyleMaterialRole.Body, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, null, null, false, [bodyBinding])).ResolvedRole);
        Assert.Equal(StyleMaterialRole.Hair, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, "hair", null, true, null)).ResolvedRole);

        var objId = Guid.NewGuid();
        var catalog = new D3D12ViewStyleCatalog([style]);
        D3D12ViewPluginMaterialBindings.Validate(
            [],
            [
                new D3D12ViewPluginMaterialBinding(objId, 0, faceBinding),
                new D3D12ViewPluginMaterialBinding(objId, 1, hairBinding),
                new D3D12ViewPluginMaterialBinding(objId, 2, bodyBinding)
            ],
            catalog);
    }

    [Fact]
    public async Task T1_A3_02_WutheringWavesExposesAll13GlobalStyleParametersAndBuildsDefaultOverride()
    {
        var style = await LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        string[] expectedKeys =
        [
            "shadowStrength", "shadowValue", "shadowHue", "shadowTint",
            "warmColor", "warmStrength", "rimEdge", "rimStrength",
            "saturation", "contrast", "brightness", "outlineValue", "outlineSaturation"
        ];
        Assert.Equal(expectedKeys, style.StyleParameters.Select(static p => p.Key).ToArray());

        var globals = new StyleMaterialBindingData(
            "wuthering-waves",
            "global",
            NumberValues: new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["brightness"] = 1.6,
                ["saturation"] = 1.5
            });
        var draw = Assert.IsAssignableFrom<IModernV2RenderingStyleDefinition>(style).BuildV2MaterialDrawData(new StyleDrawContext(
            Guid.Empty, 0, "clothes", StyleMaterialRole.Body, [],
            Vector4.One, Vector3.Zero, 1f, Vector3.Zero, -1, -1, 0, -1, -1, false,
            -Vector3.UnitZ, Vector3.One, new Vector3(0f, 0f, -5f),
            null, null, style.DefaultFaceEye, StyleGlobalParameters: globals), StyleV2SemanticRole.Body);

        Assert.NotNull(draw);
        Assert.Equal("default", draw!.ShaderModuleId);
        Assert.NotNull(draw.StylizedShadingOverride);
        Assert.Equal(1.6f, draw.StylizedShadingOverride!.Brightness, 3);
        Assert.Equal(1.5f, draw.StylizedShadingOverride.Saturation, 3);
    }

    [Fact]
    public async Task T1_A5_01_EndfieldClassifyMaterialPrioritizesHairOverCoupledMatcapAndHandlesNullName()
    {
        var style = await LoadBundledStyleAsync("mda.style.endfield", "endfield");
        Assert.True(style.SupportsMaterialRoleGuessing);

        var faceBinding = new StyleMaterialBindingData(
            "endfield", "face-sdf",
            new Dictionary<string, int>(StringComparer.Ordinal) { ["primary"] = 0, ["secondary"] = 1 },
            new Dictionary<string, double>(StringComparer.Ordinal) { ["transition"] = 0.05, ["offset"] = 0.5 },
            StringValues: new Dictionary<string, string>(StringComparer.Ordinal) { ["encoding"] = "EndfieldRgbCmM" },
            BoneBinding: new StyleBoneAxisBinding(StyleBoneTrackingMode.FixedWorld, FixedWorldForward: Vector3.UnitZ, FixedWorldRight: Vector3.UnitX));
        var hairBinding = new StyleMaterialBindingData(
            "endfield", "hair",
            new Dictionary<string, int>(StringComparer.Ordinal) { ["texture"] = 0 },
            VectorValues: new Dictionary<string, float[]>(StringComparer.Ordinal) { ["paletteColor"] = [1f, 1f, 1f] });
        var matcapBinding = new StyleMaterialBindingData(
            "endfield", "matcap",
            new Dictionary<string, int>(StringComparer.Ordinal) { ["normal"] = 0, ["p"] = 1, ["matcap"] = 2 },
            BoolValues: new Dictionary<string, bool>(StringComparer.Ordinal) { ["coupleEndfieldPalette"] = true },
            VectorValues: new Dictionary<string, float[]>(StringComparer.Ordinal) { ["baseColor"] = [1f, 1f, 1f] },
            StringValues: new Dictionary<string, string>(StringComparer.Ordinal) { ["matcapEncoding"] = "LinearRgb" });
        var rimBinding = new StyleMaterialBindingData(
            "endfield", "rim",
            VectorValues: new Dictionary<string, float[]>(StringComparer.Ordinal)
            {
                ["baseColor"] = [1f, 1f, 1f],
                ["rimColor"] = [1f, 1f, 1f]
            });

        Assert.Equal(StyleMaterialRole.Face, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, null, null, false, [faceBinding])).ResolvedRole);
        Assert.Equal(StyleMaterialRole.Hair, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, null, null, false, [hairBinding, matcapBinding, rimBinding])).ResolvedRole);
        Assert.Equal(StyleMaterialRole.Hair, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, null, null, false, [matcapBinding, hairBinding])).ResolvedRole);
        Assert.Equal(StyleMaterialRole.Body, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, null, null, false, [matcapBinding])).ResolvedRole);
        Assert.Equal(StyleMaterialRole.Body, style.ClassifyMaterial(new StyleMaterialInspectionContext(
            Guid.Empty, 0, null, null, false, [rimBinding])).ResolvedRole);

        var objId = Guid.NewGuid();
        var catalog = new D3D12ViewStyleCatalog([style]);
        D3D12ViewPluginMaterialBindings.Validate(
            [],
            [
                new D3D12ViewPluginMaterialBinding(objId, 0, faceBinding),
                new D3D12ViewPluginMaterialBinding(objId, 1, matcapBinding),
                new D3D12ViewPluginMaterialBinding(objId, 1, hairBinding)
            ],
            catalog);
    }

    [Fact]
    public async Task T1_A5_03_EndfieldInternalSplitPreservesPublicContractAndSourceIndex()
    {
        RepoGateRunner.VerifyBundledStylePluginContractsOnly();
        RepoGateRunner.VerifySourceIndex();

        var style = await LoadBundledStyleAsync("mda.style.endfield", "endfield");
        Assert.Equal(
            ["face-sdf", "hair", "rim", "matcap", "palette", "base-image", "highlight-range"],
            style.MaterialModes.Select(static m => m.ModeId).ToArray());
        Assert.Equal(13, style.StyleParameters.Count);
        Assert.NotEmpty(Assert.IsAssignableFrom<IModernV2RenderingStyleDefinition>(style).GetV2ShaderModules());

        // Validate every Endfield mode still validates and builds texture requests cleanly through IRenderingStyleDefinition.
        var face = new StyleMaterialBindingData(
            "endfield", "face-sdf",
            new Dictionary<string, int>(StringComparer.Ordinal) { ["primary"] = 0, ["secondary"] = 1 },
            new Dictionary<string, double>(StringComparer.Ordinal) { ["transition"] = 0.05, ["offset"] = 0.5 },
            StringValues: new Dictionary<string, string>(StringComparer.Ordinal) { ["encoding"] = "EndfieldRgbCmM" },
            BoneBinding: new StyleBoneAxisBinding(StyleBoneTrackingMode.FixedWorld, FixedWorldForward: Vector3.UnitZ, FixedWorldRight: Vector3.UnitX));
        Assert.True(style.ValidateMaterial(new StyleMaterialValidationContext(Guid.Empty, 0, null, StyleMaterialRole.Face, [face], 2)).IsValid);
        Assert.Equal(2, style.GetSceneTextureRequests(new StyleMaterialBindingContext(Guid.Empty, 0, null, StyleMaterialRole.Face, [face], 2)).Count);
    }

    internal static async Task<IRenderingStyleDefinition> LoadBundledStyleAsync(string pluginId, string styleId)
    {
        string pluginsRoot = Path.Combine(AppContext.BaseDirectory, "plugins");
        await using var manager = new PluginManager(
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            [new(PluginCapabilities.RenderingStyles, typeof(IRenderingStyleProvider))]);
        var refresh = await manager.RefreshAsync([pluginsRoot], Token);
        Assert.True(refresh.Succeeded, refresh.Diagnostic);
        var enable = await manager.EnableAsync(pluginId, Token);
        Assert.True(enable.Succeeded, enable.Diagnostic);
        return manager.Extensions
            .GetExtensions<IRenderingStyleProvider>(PluginCapabilities.RenderingStyles)
            .SelectMany(static p => p.Value.GetStyles())
            .Single(s => string.Equals(s.StyleId, styleId, StringComparison.Ordinal));
    }
}

[Trait("Tier", "Tier1")]
[Trait("Feature", "F16")]
[Collection(E2EUiCollection.Name)]
public sealed class T1_F16_StylePluginUiAndPmaCompatTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T1_A1_04_StyleInspectorAndModelPropsExcludeGenshinFromSelectableOptions()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = CopyBundledPlugins(scope);
        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor(show: true, recoveryDirectory: scope.Subdir("Editor"));
                var workspace = shell.Workspace;
                await using var svc = CreateBundledPluginService(pluginsRoot, scope, workspace);
                window.AttachPlugins(svc);
                try
                {
                    await svc.InitializeAsync(Token);
                    Guid actorId = SeedWorkspaceModel(workspace, scope);
                    shell.ShowInspectorPage(EditorInspectorPage.Style);
                    shell.RefreshInspectorPages();
                    HeadlessUiHarness.PumpUi();

                    string[] inspectorIds = shell.StyleInspector.Options
                        .Select(static o => o.StableId)
                        .ToArray();
                    Assert.Equal(["mmd", "star-rail", "wuthering-waves", "endfield"], inspectorIds);
                    Assert.DoesNotContain("genshin", inspectorIds, StringComparer.OrdinalIgnoreCase);

                    var modelProps = new EditorModelPropertiesViewModel(workspace, actorId);
                    string[] modelStyleIds = modelProps.StyleChoices
                        .Select(static c => c.Reference?.StableId ?? "inherit")
                        .ToArray();
                    Assert.Equal(["inherit", "mmd", "star-rail", "wuthering-waves", "endfield"], modelStyleIds);
                    Assert.DoesNotContain("genshin", modelStyleIds, StringComparer.OrdinalIgnoreCase);
                    Assert.All(modelProps.Materials[0].ModeChoices, static mode =>
                        Assert.DoesNotContain("genshin", mode, StringComparison.OrdinalIgnoreCase));
                    return true;
                }
                finally
                {
                    await window.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window);
                }
            }, Token).WaitAsync(TimeSpan.FromSeconds(30), Token);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }

    [Fact]
    public async Task T1_A2_01_LegacyGenshinDefaultStylePmaOpensGracefullyAndSignalsMissingStyle()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = CopyBundledPlugins(scope);
        string legacyPma = CreateLegacyGenshinPma(scope, out _, includeModelOverride: false);

        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor(show: true, recoveryDirectory: scope.Subdir("Editor"));
                await using var svc = CreateBundledPluginService(pluginsRoot, scope, shell.Workspace);
                window.AttachPlugins(svc);
                try
                {
                    await svc.InitializeAsync(Token);
                    shell.Workspace.Open(legacyPma, Token);
                    shell.ShowInspectorPage(EditorInspectorPage.Style);
                    shell.RefreshInspectorPages();
                    HeadlessUiHarness.PumpUi();

                    Assert.NotEqual(EditorActivityState.Failed, shell.ActivityState);
                    Assert.True(shell.StyleInspector.HasMissingStyle);
                    Assert.Equal("genshin", shell.StyleInspector.MissingStyleId);
                    var binding = shell.Workspace.CaptureRenderBinding();
                    Assert.NotSame(shell.Workspace.RenderEngine.EmptyBinding, binding);
                    return true;
                }
                finally
                {
                    await window.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window);
                }
            }, Token).WaitAsync(TimeSpan.FromSeconds(30), Token);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }

    [Fact]
    public async Task T1_A2_02_LegacyGenshinPmaRoundTripsThroughSaveAndPmcWithoutDataLoss()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = CopyBundledPlugins(scope);
        string legacyPma = CreateLegacyGenshinPma(scope, out Guid actorId, includeModelOverride: true);
        string editedPma = scope.FilePath("out/edited.pma");
        string compatPmc = scope.FilePath("out/compat.pmc");
        string restoredPma = scope.FilePath("out/restored.pma");
        Directory.CreateDirectory(Path.GetDirectoryName(editedPma)!);

        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor(show: true, recoveryDirectory: scope.Subdir("Editor"));
                await using var svc = CreateBundledPluginService(pluginsRoot, scope, shell.Workspace);
                window.AttachPlugins(svc);
                try
                {
                    await svc.InitializeAsync(Token);
                    shell.Workspace.Open(legacyPma, Token);
                    var wsSvc = HeadlessUiHarness.CreateScopedWorkspaceService(shell.Workspace, PluginCapabilities.All.ToArray());
                    var snap = await wsSvc.GetSnapshotAsync(Token);
                    await wsSvc.EditAsync("RenameLegacyActor", tx =>
                    {
                        tx.RenameModel(snap.Scene.Models[0].ObjectId, "renamed-legacy-actor");
                        return ValueTask.CompletedTask;
                    }, Token);
                    shell.Workspace.Save(editedPma, Token);
                    return true;
                }
                finally
                {
                    await window.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window);
                }
            }, Token).WaitAsync(TimeSpan.FromSeconds(30), Token);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }

        PmaProjectStore.ConvertPackage(editedPma, compatPmc, scope.Subdir("to-pmc"), Token);
        PmaProjectStore.ConvertPackage(compatPmc, restoredPma, scope.Subdir("to-pma"), Token);

        using var loaded = PmaProjectStore.Load(
            restoredPma,
            scope.Subdir("load-cache"),
            SyntheticAssetBuilders.LoadModelAsset,
            new NoPhysicsProvider(),
            cancellationToken: Token);
        Assert.Equal("genshin", loaded.Session.RenderingStyles.DefaultStyle.StableId);
        Assert.Equal("genshin", loaded.Session.RenderingStyles.ModelOverrides[actorId].StableId);
        var reopenedActor = Assert.Single(loaded.Session.Objects, o => o.Id == actorId);
        Assert.Equal("renamed-legacy-actor", reopenedActor.Name);
    }

    [Fact]
    public async Task T1_A2_05_EditorModelPropertiesRetainsExistingGenshinOverrideWithoutExposingNewChoice()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = CopyBundledPlugins(scope);
        string legacyPma = CreateLegacyGenshinPma(scope, out Guid actorId, includeModelOverride: true);

        using var workspace = new EditorProjectWorkspace();
        workspace.PackageCacheDirectory = scope.Subdir("ws-cache");
        workspace.PhysicsProviderFactory = static () => new NoPhysicsProvider();
        await using var svc = CreateBundledPluginService(pluginsRoot, scope, workspace);
        await svc.InitializeAsync(Token);
        workspace.AttachPluginService(svc);
        try
        {
            workspace.Open(legacyPma, Token);
            var vm = new EditorModelPropertiesViewModel(workspace, actorId);
            Assert.Equal("genshin", vm.StyleChoices[vm.StyleIndex].Reference?.StableId);

            int wwIndex = -1;
            for (int i = 0; i < vm.StyleChoices.Count; i++)
            {
                if (string.Equals(vm.StyleChoices[i].Reference?.StableId, "wuthering-waves", StringComparison.Ordinal))
                {
                    wwIndex = i;
                    break;
                }
            }
            Assert.True(wwIndex >= 0);
            vm.StyleIndex = wwIndex;
            Assert.True(vm.TryCreate(out var draft));
            Assert.Equal("wuthering-waves", draft!.StyleOverride?.StableId);

            using var freshWs = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, svc, token: Token);
            Guid freshId = freshWs.Session!.Objects[0].Id;
            var freshVm = new EditorModelPropertiesViewModel(freshWs, freshId);
            Assert.DoesNotContain(freshVm.StyleChoices, static c => string.Equals(c.Reference?.StableId, "genshin", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            workspace.AttachPluginService(null);
        }
    }

    [Fact]
    public async Task T1_A3_03_WutheringWavesStyleInspectorEditsUndoAndPersistsGlobalSliders()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = CopyBundledPlugins(scope);
        string savedPma = scope.FilePath("out/ww-sliders.pma");
        Directory.CreateDirectory(Path.GetDirectoryName(savedPma)!);

        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor(show: true, recoveryDirectory: scope.Subdir("Editor"));
                var workspace = shell.Workspace;
                await using var svc = CreateBundledPluginService(pluginsRoot, scope, workspace);
                window.AttachPlugins(svc);
                try
                {
                    await svc.InitializeAsync(Token);
                    SeedWorkspaceModel(workspace, scope);
                    workspace.SetDefaultRenderingStyle(new RenderingPresetReference("wuthering-waves"));
                    shell.ShowInspectorPage(EditorInspectorPage.Style);
                    shell.RefreshInspectorPages();
                    HeadlessUiHarness.PumpUi();

                    Assert.True(shell.StyleInspector.HasStyleGlobalParameters);
                    Assert.Equal(13, shell.StyleInspector.ActiveStyleParameterDescriptors.Count);

                    shell.StyleInspector.UpdateStyleGlobalParameters(new StyleMaterialBindingData(
                        "wuthering-waves",
                        "global",
                        NumberValues: new Dictionary<string, double>(StringComparer.Ordinal)
                        {
                            ["brightness"] = 1.45,
                            ["warmStrength"] = 0.88
                        }));
                    Assert.Equal(1.45, workspace.StyleGlobalParameters["wuthering-waves"].NumberValues!["brightness"], 3);

                    shell.StyleInspector.ResetStyleGlobalParameters();
                    Assert.False(workspace.StyleGlobalParameters.ContainsKey("wuthering-waves"));

                    Assert.True(workspace.Undo());
                    Assert.Equal(1.45, workspace.StyleGlobalParameters["wuthering-waves"].NumberValues!["brightness"], 3);

                    workspace.Save(savedPma, Token);
                    return true;
                }
                finally
                {
                    await window.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window);
                }
            }, Token).WaitAsync(TimeSpan.FromSeconds(30), Token);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }

        using var reopened = new EditorProjectWorkspace();
        reopened.PackageCacheDirectory = scope.Subdir("reopen-cache");
        reopened.PhysicsProviderFactory = static () => new NoPhysicsProvider();
        await using var svcReopen = CreateBundledPluginService(pluginsRoot, scope, reopened);
        await svcReopen.InitializeAsync(Token);
        reopened.AttachPluginService(svcReopen);
        try
        {
            reopened.Open(savedPma, Token);
            Assert.Equal("wuthering-waves", reopened.Session!.RenderingStyles.DefaultStyle.StableId);
            Assert.Equal(1.45, reopened.StyleGlobalParameters["wuthering-waves"].NumberValues!["brightness"], 3);
            Assert.Equal(0.88, reopened.StyleGlobalParameters["wuthering-waves"].NumberValues!["warmStrength"], 3);
        }
        finally
        {
            reopened.AttachPluginService(null);
        }
    }

    internal static string CopyBundledPlugins(E2ETempScope scope)
    {
        string pluginsRoot = scope.Subdir("Plugins");
        foreach (string id in EditorPluginService.BundledDefaultPluginIds)
            PluginPackageBuilder.CopyStagedPlugin("plugins", id, pluginsRoot);
        return pluginsRoot;
    }

    internal static EditorPluginService CreateBundledPluginService(
        string pluginsRoot,
        E2ETempScope scope,
        EditorProjectWorkspace workspace)
        => new(
            pluginsRoot,
            scope.FilePath($"settings/enabled-{Guid.NewGuid():N}.json"),
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            isDefaultPlugin: plugin => EditorPluginService.BundledDefaultPluginIds.Contains(plugin.Id),
            workspace: workspace,
            settingsDirectory: scope.Subdir($"PluginSettings-{Guid.NewGuid():N}"));

    private static Guid SeedWorkspaceModel(EditorProjectWorkspace workspace, E2ETempScope scope)
    {
        string modelDir = scope.Subdir("model-" + Guid.NewGuid().ToString("N"));
        var model = SyntheticAssetBuilders.CreateMinimalPmxModel();
        string pmxPath = Path.Combine(modelDir, "actor.pmx");
        File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(model));
        File.WriteAllBytes(Path.Combine(modelDir, "texture.png"), SyntheticAssetBuilders.CreateSolidPng2x2(200, 180, 160));
        var asset = EditorProjectWorkspace.CreateModelAsset(model, pmxPath, Token);
        return workspace.AddModel(pmxPath, asset, ModelRole.Character);
    }

    private static string CreateLegacyGenshinPma(E2ETempScope scope, out Guid actorId, bool includeModelOverride)
    {
        string pmaPath = scope.FilePath($"legacy/legacy-{Guid.NewGuid():N}.pma");
        Directory.CreateDirectory(Path.GetDirectoryName(pmaPath)!);
        using var session = SyntheticAssetBuilders.CreateSceneProjectSession(
            scope.Subdir("legacy-src-" + Guid.NewGuid().ToString("N")),
            out _,
            out actorId,
            cancellationToken: Token);
        session.SetDefaultRenderingStyle(new RenderingPresetReference("genshin"), Token);
        if (includeModelOverride)
            session.SetModelRenderingStyle(actorId, new RenderingPresetReference("genshin"), Token);
        PmaProjectStore.Save(pmaPath, session, cancellationToken: Token);
        return pmaPath;
    }
}
