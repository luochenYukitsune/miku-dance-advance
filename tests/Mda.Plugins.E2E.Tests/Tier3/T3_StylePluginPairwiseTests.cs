// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Mda.Plugins.E2E.Tests.Harness;
using Mda.Plugins.E2E.Tests.Tier1;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Yukiori.ViewOutput.D3D12;
using Xunit;
using SceneSnapshot = Yukiori.Core.SceneSnapshot;

namespace Mda.Plugins.E2E.Tests.Tier3;

[Trait("Tier", "Tier3")]
public sealed class T3_StylePluginPairwiseTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T3_S2_RoleClassificationAndBindingModePairwise()
    {
        var ww = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        var ef = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.endfield", "endfield");
        var catalog = new D3D12ViewStyleCatalog([ww, ef]);

        var tex = new SceneTexture("tex", 2, 2, new byte[2 * 2 * 4]);
        var snapshot = new SceneSnapshot(
            [new(new(-1, -1, 0), -Vector3.UnitZ, Vector2.Zero), new(new(0, 1, 0), -Vector3.UnitZ, Vector2.One), new(new(1, -1, 0), -Vector3.UnitZ, Vector2.UnitX)],
            [0, 1, 2],
            [new("hair", 0, 3, Vector4.One, Vector3.Zero, Vector3.Zero, 1f, DiffuseTexture: 0)],
            [tex, tex, tex]);
        var sourceRest = new OriginalFrameScene(new OriginalStyleScene(snapshot, [new(Vector3.One)]));
        var layout = D3D12MaterialBindingLayout.Capture(sourceRest);
        D3D12MaterialBindingProfileTexture[] guards = [layout.CaptureTexture(0), layout.CaptureTexture(1), layout.CaptureTexture(2)];

        var wwFace = new StyleMaterialBindingData("wuthering-waves", "face-sdf",
            new Dictionary<string, int> { ["primary"] = 0 },
            new Dictionary<string, double> { ["transition"] = 0.05, ["offset"] = 0.5 },
            StringValues: new Dictionary<string, string> { ["encoding"] = "Alpha" },
            BoneBinding: new StyleBoneAxisBinding(StyleBoneTrackingMode.FixedWorld, FixedWorldForward: Vector3.UnitZ, FixedWorldRight: Vector3.UnitX));
        var wwHair = new StyleMaterialBindingData("wuthering-waves", "hair",
            new Dictionary<string, int> { ["highlight"] = 0, ["shadow"] = 1 },
            StringValues: new Dictionary<string, string> { ["highlightChannel"] = "Alpha" });

        var efFace = new StyleMaterialBindingData("endfield", "face-sdf",
            new Dictionary<string, int> { ["primary"] = 0, ["secondary"] = 1 },
            new Dictionary<string, double> { ["transition"] = 0.05, ["offset"] = 0.5 },
            StringValues: new Dictionary<string, string> { ["encoding"] = "EndfieldRgbCmM" },
            BoneBinding: new StyleBoneAxisBinding(StyleBoneTrackingMode.FixedWorld, FixedWorldForward: Vector3.UnitZ, FixedWorldRight: Vector3.UnitX));
        var efHair = new StyleMaterialBindingData("endfield", "hair",
            new Dictionary<string, int> { ["texture"] = 0 },
            VectorValues: new Dictionary<string, float[]> { ["paletteColor"] = [1f, 1f, 1f] });
        var efMatcap = new StyleMaterialBindingData("endfield", "matcap",
            new Dictionary<string, int> { ["normal"] = 0, ["p"] = 1, ["matcap"] = 2 },
            BoolValues: new Dictionary<string, bool> { ["coupleEndfieldPalette"] = true },
            VectorValues: new Dictionary<string, float[]> { ["baseColor"] = [1f, 1f, 1f] },
            StringValues: new Dictionary<string, string> { ["matcapEncoding"] = "LinearRgb" });

        foreach (bool guess in new[] { false, true })
        {
            string? matName = guess ? "hair" : null;
            Assert.Equal(StyleMaterialRole.Face, ww.ClassifyMaterial(new(Guid.Empty, 0, matName, null, guess, [wwFace])).ResolvedRole);
            Assert.Equal(StyleMaterialRole.Hair, ww.ClassifyMaterial(new(Guid.Empty, 0, matName, null, guess, [wwHair])).ResolvedRole);
            Assert.Equal(guess ? StyleMaterialRole.Hair : StyleMaterialRole.Body,
                ww.ClassifyMaterial(new(Guid.Empty, 0, matName, null, guess, null)).ResolvedRole);

            Assert.Equal(StyleMaterialRole.Face, ef.ClassifyMaterial(new(Guid.Empty, 0, matName, null, guess, [efFace])).ResolvedRole);
            Assert.Equal(StyleMaterialRole.Hair, ef.ClassifyMaterial(new(Guid.Empty, 0, matName, null, guess, [efHair])).ResolvedRole);
            Assert.Equal(StyleMaterialRole.Hair, ef.ClassifyMaterial(new(Guid.Empty, 0, matName, null, guess, [efMatcap, efHair])).ResolvedRole);

            var objId = Guid.NewGuid();
            var profile = new D3D12MaterialBindingProfile(
                "pairwise-profile", "Pairwise", layout.Fingerprint,
                [new(0, D3D12CharacterMaterialRole.Body, explicitRole: false, pluginBindings: [efMatcap, efHair], textureGuards: guards)],
                layout.Version, pipelineId: "endfield", guessMaterialRoles: guess);
            var resolved = D3D12MaterialBindingProfileResolver.Resolve(profile, sourceRest, objId, "endfield", catalog);
            var resolvedMat = Assert.Single(resolved.CharacterMaterials);
            Assert.Equal(D3D12CharacterMaterialRole.Body, resolvedMat.Role);
            Assert.False(resolvedMat.ExplicitRole);
            Assert.Equal(2, resolved.PluginBindings.Count);
            Assert.Contains(resolved.PluginBindings, static b => b.Binding.StyleId == "endfield" && b.Binding.ModeId == "matcap");
            Assert.Contains(resolved.PluginBindings, static b => b.Binding.StyleId == "endfield" && b.Binding.ModeId == "hair");
            Assert.Equal(
                StyleMaterialRole.Hair,
                ef.ClassifyMaterial(new StyleMaterialInspectionContext(
                    objId,
                    0,
                    MaterialName: guess ? "hair" : null,
                    ExplicitRole: resolvedMat.ExplicitRole ? StyleMaterialRole.Body : null,
                    GuessMaterialRoles: guess,
                    Bindings: resolved.PluginBindings.Select(static b => b.Binding).ToArray())).ResolvedRole);
            D3D12ViewPluginMaterialBindings.Validate(resolved.CharacterMaterials, resolved.PluginBindings, catalog);
        }
    }

    [Fact]
    public async Task T3_S6_GeneratedPrepRestoreAndEditorViewModelPairwise()
    {
        using var scope = new E2ETempScope();
        var sr = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.star-rail", "star-rail");
        var ww = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        var ef = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.endfield", "endfield");
        var catalog = new D3D12ViewStyleCatalog([sr, ww, ef]);

        var srcTex = new SceneTexture("albedo", 4, 4, Enumerable.Repeat((byte)200, 4 * 4 * 4).ToArray());
        var srcSnap = new SceneSnapshot(
            [new(new(-1, -1, 0), -Vector3.UnitZ, Vector2.Zero), new(new(0, 1, 0), -Vector3.UnitZ, Vector2.One), new(new(1, -1, 0), -Vector3.UnitZ, Vector2.UnitX)],
            [0, 1, 2],
            [new("body", 0, 3, new(0.8f, 0.7f, 0.6f, 1f), Vector3.Zero, Vector3.Zero, 1f, DiffuseTexture: 0)],
            [srcTex]);
        var sourceRest = new OriginalFrameScene(new OriginalStyleScene(srcSnap, [new(Vector3.One)]));
        D3D12GeneratedStyleMaterialSelection[] selections = [new(0, new D3D12GeneratedPmxMapOptions(D3D12GeneratedPmxSurfaceKind.Cloth, MapSize: 16))];

        foreach (string pipeline in new[] { "star-rail", "wuthering-waves", "endfield" })
        {
            var prepared = D3D12GeneratedStyleMaterialPreparation.Prepare(sourceRest, selections, pipeline, $"id-{pipeline}", pipeline, Token);
            byte[] encoded = D3D12MaterialBindingProfileJson.Encode(prepared.Profile);
            var decoded = D3D12MaterialBindingProfileJson.Decode(encoded, $"id-{pipeline}");
            var resolved = D3D12MaterialBindingProfileResolver.Resolve(decoded, prepared.SourceRest, Guid.NewGuid(), pipeline, catalog);
            Assert.NotEmpty(resolved.PluginBindings);

            var restored = D3D12GeneratedStyleMaterialPreparation.Restore(prepared.SourceRest, decoded, prepared.ManifestBytes);
            Assert.Equal(pipeline, restored.PipelineId);
        }

        // Verify EditorModelPropertiesViewModel round-trips a GuessMaterialRoles=false profile cleanly.
        using var ws = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
        Guid actorId = ws.Session!.Objects[0].Id;
        var vm = new EditorModelPropertiesViewModel(ws, actorId);
        var modelRest = ws.Session.Objects[0].Source;
        var modelLayout = D3D12MaterialBindingLayout.Capture(modelRest);
        var faceProfile = new D3D12MaterialBindingProfile(
            "vm-ww-profile", "VM WW", modelLayout.Fingerprint,
            [
                new(0, D3D12CharacterMaterialRole.Face, explicitRole: false,
                    pluginBindings:
                    [
                        new StyleMaterialBindingData(
                            "wuthering-waves", "face-sdf",
                            new Dictionary<string, int> { ["primary"] = 0 },
                            new Dictionary<string, double> { ["transition"] = 0.05, ["offset"] = 0.5 },
                            StringValues: new Dictionary<string, string> { ["encoding"] = "Alpha" },
                            BoneBinding: new StyleBoneAxisBinding(StyleBoneTrackingMode.FixedWorld, FixedWorldForward: Vector3.UnitZ, FixedWorldRight: Vector3.UnitX))
                    ],
                    textureGuards: [modelLayout.CaptureTexture(0)])
            ],
            modelLayout.Version, pipelineId: "wuthering-waves", guessMaterialRoles: false);
        vm.ImportProfile(D3D12MaterialBindingProfileJson.Encode(faceProfile));
        var exported = D3D12MaterialBindingProfileJson.Decode(vm.ExportProfile());
        Assert.False(exported.GuessMaterialRoles);
        Assert.True(vm.TryCreate(out _));

        // Prepare("genshin") rejects while Restore("genshin") succeeds.
        Assert.Throws<ArgumentException>(() => D3D12GeneratedStyleMaterialPreparation.Prepare(sourceRest, selections, "genshin", "id-g", "Genshin", Token));

        var map0 = new SceneTexture("GENERATED/mda-four-style-aux-v1/lightmap", 16, 16, new byte[16 * 16 * 4]);
        var map1 = new SceneTexture("GENERATED/mda-four-style-aux-v1/matcap", 16, 16, new byte[16 * 16 * 4]);
        var legacySnap = new SceneSnapshot(
            srcSnap.Vertices, srcSnap.Indices, srcSnap.Materials, [srcTex, map0, map1]);
        var legacyRest = new OriginalFrameScene(new OriginalStyleScene(legacySnap, [new(Vector3.One)]));
        var legacyLayout = D3D12MaterialBindingLayout.Capture(legacyRest);
        var g1 = legacyLayout.CaptureTexture(1);
        var g2 = legacyLayout.CaptureTexture(2);
        var legacyProfile = new D3D12MaterialBindingProfile(
            "legacy-g-pw", "Legacy G", legacyLayout.Fingerprint,
            [
                new(0, D3D12CharacterMaterialRole.Body,
                    pluginBindings: [new StyleMaterialBindingData("genshin", "metallic", new Dictionary<string, int> { ["lightmap"] = 1, ["matcap"] = 2 })],
                    textureGuards: [g1, g2])
            ],
            legacyLayout.Version, pipelineId: "genshin");
        var legacyManifest = new JsonObject
        {
            ["schemaVersion"] = 2,
            ["generatorRevision"] = D3D12GeneratedStyleMaterialPreparation.GeneratorRevision,
            ["isGenerated"] = true,
            ["pipelineId"] = "genshin",
            ["profileStableId"] = "legacy-g-pw",
            ["firstGeneratedOrdinal"] = 1,
            ["materials"] = new JsonArray(new JsonObject
            {
                ["localMaterialIndex"] = 0,
                ["sourceOrdinal"] = 0,
                ["sourceRgbaSha256"] = Convert.ToHexString(SHA256.HashData(srcTex.Rgba)),
                ["sourceWidth"] = 4,
                ["sourceHeight"] = 4,
                ["options"] = new JsonObject { ["kind"] = (int)D3D12GeneratedPmxSurfaceKind.Coated, ["mapSize"] = 16, ["heightFromLuminanceStrength"] = 0.0 },
                ["outputs"] = new JsonArray(
                    new JsonObject { ["name"] = "lightmap", ["guard"] = new JsonObject { ["sourceSceneTextureOrdinal"] = 1, ["width"] = 16, ["height"] = 16, ["kind"] = (int)g1.Kind, ["rgbaSha256"] = g1.RgbaSha256 }, ["userEdited"] = false },
                    new JsonObject { ["name"] = "matcap", ["guard"] = new JsonObject { ["sourceSceneTextureOrdinal"] = 2, ["width"] = 16, ["height"] = 16, ["kind"] = (int)g2.Kind, ["rgbaSha256"] = g2.RgbaSha256 }, ["userEdited"] = false })
            })
        };
        var legacyRestored = D3D12GeneratedStyleMaterialPreparation.Restore(legacyRest, legacyProfile, Encoding.UTF8.GetBytes(legacyManifest.ToJsonString()));
        Assert.Equal("genshin", legacyRestored.PipelineId);
    }
}

[Trait("Tier", "Tier3")]
[Collection(E2EUiCollection.Name)]
public sealed class T3_StylePluginUiPairwiseTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T3_S4_LegacyGenshinPmaAndModernStyleOverridePairwise()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = T1_F16_StylePluginUiAndPmaCompatTests.CopyBundledPlugins(scope);

        foreach (string overrideStyle in new[] { "wuthering-waves", "endfield" })
        {
            string pmaPath = scope.FilePath($"pw-{overrideStyle}/scene.pma");
            string pmcPath = scope.FilePath($"pw-{overrideStyle}/scene.pmc");
            string roundPma = scope.FilePath($"pw-{overrideStyle}/round.pma");
            Directory.CreateDirectory(Path.GetDirectoryName(pmaPath)!);

            Guid actorId;
            using (var src = SyntheticAssetBuilders.CreateSceneProjectSession(scope.Subdir($"src-{overrideStyle}"), out _, out actorId, cancellationToken: Token))
            {
                src.SetDefaultRenderingStyle(new RenderingPresetReference("genshin"), Token);
                src.SetModelRenderingStyle(actorId, new RenderingPresetReference(overrideStyle), Token);
                PmaProjectStore.Save(pmaPath, src, cancellationToken: Token);
            }

            var session = HeadlessUiHarness.StartSession();
            try
            {
                await session.Dispatch(async () =>
                {
                    var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor(show: true, recoveryDirectory: scope.Subdir($"ed-{overrideStyle}"));
                    await using var svc = T1_F16_StylePluginUiAndPmaCompatTests.CreateBundledPluginService(pluginsRoot, scope, shell.Workspace);
                    window.AttachPlugins(svc);
                    try
                    {
                        await svc.InitializeAsync(Token);
                        shell.Workspace.Open(pmaPath, Token);
                        shell.ShowInspectorPage(EditorInspectorPage.Style);
                        shell.RefreshInspectorPages();
                        HeadlessUiHarness.PumpUi();

                        Assert.True(shell.StyleInspector.HasMissingStyle);
                        Assert.Equal("genshin", shell.StyleInspector.MissingStyleId);
                        Assert.Equal(overrideStyle, shell.Workspace.Session!.GetRenderingStyle(actorId).StableId);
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

            PmaProjectStore.ConvertPackage(pmaPath, pmcPath, scope.Subdir($"to-pmc-{overrideStyle}"), Token);
            PmaProjectStore.ConvertPackage(pmcPath, roundPma, scope.Subdir($"to-pma-{overrideStyle}"), Token);
            using var reopened = PmaProjectStore.Load(roundPma, scope.Subdir($"reopen-{overrideStyle}"),
                SyntheticAssetBuilders.LoadModelAsset, new NoPhysicsProvider(), cancellationToken: Token);
            Assert.Equal("genshin", reopened.Session.RenderingStyles.DefaultStyle.StableId);
            Assert.Equal(overrideStyle, reopened.Session.RenderingStyles.ModelOverrides[actorId].StableId);
        }
    }
}

[Trait("Tier", "Tier3")]
[Trait("Category", "Gpu")]
[Collection(E2EGpuCollection.Name)]
public sealed class T3_StylePluginGpuPairwiseTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const int Width = 128;
    private const int Height = 96;

    [Fact, Trait("Category", "Gpu")]
    public async Task T3_S1_PluginSwitchAndGlobalSlidersPairwise()
    {
        var sr = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.star-rail", "star-rail");
        var ww = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        var ef = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.endfield", "endfield");
        var catalog = new D3D12ViewStyleCatalog([sr, ww, ef]);
        var scene = D3D12GpuHarness.CreateSphereScene();

        string[] styleIds = ["star-rail", "wuthering-waves", "endfield"];
        var defaultFrames = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (string id in styleIds)
        {
            byte[] def = await CaptureAsync(scene, id, catalog);
            byte[] tuned = await CaptureAsync(scene, id, catalog, globals: new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal)
            {
                [id] = new StyleMaterialBindingData(id, "global",
                    NumberValues: new Dictionary<string, double> { ["warmStrength"] = 1.0, ["brightness"] = 1.6, ["rimStrength"] = 0.8 })
            });
            D3D12GpuHarness.AssertPixelsDiffer(def, tuned, minMeanAbsDiff: 0.5);
            defaultFrames[id] = def;
        }

        D3D12GpuHarness.AssertPixelsDiffer(defaultFrames["star-rail"], defaultFrames["wuthering-waves"], minMeanAbsDiff: 0.5);
        D3D12GpuHarness.AssertPixelsDiffer(defaultFrames["wuthering-waves"], defaultFrames["endfield"], minMeanAbsDiff: 0.5);
        D3D12GpuHarness.AssertPixelsDiffer(defaultFrames["star-rail"], defaultFrames["endfield"], minMeanAbsDiff: 0.5);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T3_S3_FaceSdfEncodingAndBoneTrackingPairwise()
    {
        var ww = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        var sr = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.star-rail", "star-rail");
        var catalog = new D3D12ViewStyleCatalog([ww, sr]);

        var probeTex = D3D12GpuHarness.CreateDualChannelSdfProbeTexture();
        var pmx = SyntheticAssetBuilders.CreateMultiRolePmxModel(boneNames: ["root", "head"], textureNames: ["probe.png"]);
        var quadScene = D3D12GpuHarness.CreateTexturedQuadScene(
            normal: -Vector3.UnitZ,
            lightDirection: Vector3.UnitX,
            diffuse: new Vector4(0.6f, 0.4f, 0.2f, 1f),
            uvMin: 0.375f,
            uvMax: 0.375f,
            textures: [probeTex],
            materialName: "face");

        var rotMotion = SyntheticAssetBuilders.CreateBoneRotationVmdMotion("head", 10, Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI));
        var objId = new Guid("66666666-6666-6666-6666-666666666666");
        var boneMap = new Dictionary<Guid, IReadOnlyDictionary<string, int>>
        {
            [objId] = new Dictionary<string, int>(StringComparer.Ordinal) { ["head"] = 1 }
        };

        foreach (string styleId in new[] { "wuthering-waves", "star-rail" })
        {
            foreach (string encoding in new[] { "GrayRed", "Alpha" })
            {
                var fixedBinding = new StyleMaterialBindingData(
                    styleId, "face-sdf",
                    new Dictionary<string, int> { ["primary"] = 0 },
                    new Dictionary<string, double> { ["transition"] = 1.0, ["offset"] = 1.0 },
                    StringValues: new Dictionary<string, string> { ["encoding"] = encoding },
                    BoneBinding: new StyleBoneAxisBinding(StyleBoneTrackingMode.FixedWorld, FixedWorldForward: Vector3.UnitZ, FixedWorldRight: Vector3.UnitX));
                var boneBinding = new StyleMaterialBindingData(
                    styleId, "face-sdf",
                    new Dictionary<string, int> { ["primary"] = 0 },
                    new Dictionary<string, double> { ["transition"] = 1.0, ["offset"] = 1.0 },
                    StringValues: new Dictionary<string, string> { ["encoding"] = encoding },
                    BoneBinding: new StyleBoneAxisBinding(StyleBoneTrackingMode.SelectedBone, BoneName: "head", LocalForward: Vector3.UnitZ, LocalUp: -Vector3.UnitY));

                byte[] fixedPixels = await D3D12GpuHarness.RenderSceneWithSessionAsync(
                    Width, Height, quadScene, pmx, styleId,
                    characterMaterials: [new D3D12ViewCharacterMaterial(objId, 0, D3D12CharacterMaterialRole.Face, true)],
                    pluginBindings: [new D3D12ViewPluginMaterialBinding(objId, 0, fixedBinding)],
                    styleCatalog: catalog, objectId: objId, cancellationToken: Token);

                byte[] frame0 = await D3D12GpuHarness.RenderSceneWithSessionAsync(
                    Width, Height, quadScene, pmx, styleId, motion: rotMotion, frameIndex: 0,
                    characterMaterials: [new D3D12ViewCharacterMaterial(objId, 0, D3D12CharacterMaterialRole.Face, true)],
                    pluginBindings: [new D3D12ViewPluginMaterialBinding(objId, 0, boneBinding)],
                    styleCatalog: catalog, boneIndicesByObject: boneMap, objectId: objId, cancellationToken: Token);

                byte[] frame10 = await D3D12GpuHarness.RenderSceneWithSessionAsync(
                    Width, Height, quadScene, pmx, styleId, motion: rotMotion, frameIndex: 10,
                    characterMaterials: [new D3D12ViewCharacterMaterial(objId, 0, D3D12CharacterMaterialRole.Face, true)],
                    pluginBindings: [new D3D12ViewPluginMaterialBinding(objId, 0, boneBinding)],
                    styleCatalog: catalog, boneIndicesByObject: boneMap, objectId: objId, cancellationToken: Token);

                byte[] fixedFrame10 = await D3D12GpuHarness.RenderSceneWithSessionAsync(
                    Width, Height, quadScene, pmx, styleId, motion: rotMotion, frameIndex: 10,
                    characterMaterials: [new D3D12ViewCharacterMaterial(objId, 0, D3D12CharacterMaterialRole.Face, true)],
                    pluginBindings: [new D3D12ViewPluginMaterialBinding(objId, 0, fixedBinding)],
                    styleCatalog: catalog, boneIndicesByObject: boneMap, objectId: objId, cancellationToken: Token);

                D3D12GpuHarness.AssertPixelsMatch(fixedPixels, frame0, maxChannelTolerance: 1);
                D3D12GpuHarness.AssertPixelsDiffer(frame0, frame10, minMeanAbsDiff: 5.0);
                D3D12GpuHarness.AssertPixelsDiffer(fixedFrame10, frame10, minMeanAbsDiff: 5.0);
            }
        }
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T3_S5_OrdinaryPmxRolesAndSelfShadowBackfacePairwise()
    {
        var ww = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        var ef = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.endfield", "endfield");
        var catalog = new D3D12ViewStyleCatalog([ww, ef]);
        var objId = new Guid("11111111-1111-1111-1111-111111111111");

        // SelfShadow: Face weakens cast shadow vs Body in WW & Endfield.
        var shadowScene = D3D12GpuHarness.CreateSelfShadowScene("receiver", Vector4.One);
        var shadowPt = ProjectPoint(shadowScene, new Vector3(-0.9f, 0f, 0f));
        var litPt = ProjectPoint(shadowScene, new Vector3(0.9f, 0f, 0f));
        foreach (string styleId in new[] { "wuthering-waves", "endfield" })
        {
            byte[] bodyPx = await CaptureAsync(shadowScene, styleId, catalog,
                characterMaterials: [new(objId, 0, D3D12CharacterMaterialRole.Body, true), new(objId, 1, D3D12CharacterMaterialRole.Body, true)]);
            byte[] facePx = await CaptureAsync(shadowScene, styleId, catalog,
                characterMaterials: [new(objId, 0, D3D12CharacterMaterialRole.Body, true), new(objId, 1, D3D12CharacterMaterialRole.Face, true)]);
            double bodyRatio = PixelLuma(bodyPx, shadowPt.X, shadowPt.Y) / Math.Max(1.0, PixelLuma(bodyPx, litPt.X, litPt.Y));
            double faceRatio = PixelLuma(facePx, shadowPt.X, shadowPt.Y) / Math.Max(1.0, PixelLuma(facePx, litPt.X, litPt.Y));
            Assert.True(faceRatio > bodyRatio + 0.05, $"{styleId}: faceRatio={faceRatio:F3} vs bodyRatio={bodyRatio:F3}");
        }

        // Backface: darkens on WW & Endfield, invariant on mmd.
        var fbScene = D3D12GpuHarness.CreateDoubleSidedLightScene();
        foreach (string styleId in new[] { "mmd", "wuthering-waves", "endfield" })
        {
            byte[] fbPx = await CaptureAsync(fbScene, styleId, catalog);
            double front = D3D12GpuHarness.ComputeRegionMeanLinearLuma(fbPx, Width, 44, 16, 84, 38);
            double back = D3D12GpuHarness.ComputeRegionMeanLinearLuma(fbPx, Width, 44, 58, 84, 80);
            if (styleId == "mmd")
                Assert.InRange(Math.Abs(front - back), 0.0, 0.02);
            else
                Assert.True(back < front * 0.85, $"{styleId} (linear): back={back:F4} vs front={front:F4}");
        }

        // Hair UV striation: present on Endfield Hair only.
        var hairQuad = D3D12GpuHarness.CreateTexturedQuadScene(-Vector3.UnitZ, -Vector3.UnitZ, new Vector4(0.8f, 0.8f, 0.8f, 1f), uvMin: 0f, uvMax: 0.01f, materialName: "hair");
        var noRimEf = new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal)
        {
            ["endfield"] = new StyleMaterialBindingData("endfield", "global", NumberValues: new Dictionary<string, double> { ["rimStrength"] = 0.0 })
        };
        byte[] efHairPx = await CaptureAsync(hairQuad, "endfield", catalog, characterMaterials: [new(objId, 0, D3D12CharacterMaterialRole.Hair, true)], globals: noRimEf);
        byte[] wwHairPx = await CaptureAsync(hairQuad, "wuthering-waves", catalog, characterMaterials: [new(objId, 0, D3D12CharacterMaterialRole.Hair, true)]);
        Assert.True(D3D12GpuHarness.ComputeHorizontalAdjacentLumaDiff(efHairPx, Width, 44, 36, 84, 60)
            > D3D12GpuHarness.ComputeHorizontalAdjacentLumaDiff(wwHairPx, Width, 44, 36, 84, 60) + 1.0);
    }

    private async Task<byte[]> CaptureAsync(
        OriginalFrameScene scene,
        string styleId,
        D3D12ViewStyleCatalog catalog,
        IEnumerable<D3D12ViewCharacterMaterial>? characterMaterials = null,
        IReadOnlyDictionary<string, StyleMaterialBindingData>? globals = null)
    {
        var frame = D3D12GpuHarness.CreateOfflineFrame(Width, Height, scene, styleId);
        await using var renderer = D3D12GpuHarness.CreateHardwareRenderer(
            Width, Height, styleCatalog: catalog, characterMaterials: characterMaterials, styleGlobalParameters: globals);
        using var lease = await renderer.CaptureAsync(frame, Token);
        return lease.Pixels.ToArray();
    }

    private static (int X, int Y) ProjectPoint(OriginalFrameScene scene, Vector3 point)
    {
        var clip = Vector4.Transform(new Vector4(point, 1f), scene.Surface.Snapshot.Camera.ViewProjection(Width, Height));
        return ((int)((clip.X / clip.W * 0.5f + 0.5f) * Width), (int)((0.5f - clip.Y / clip.W * 0.5f) * Height));
    }

    private static double PixelLuma(ReadOnlySpan<byte> rgba, int x, int y)
    {
        var (r, g, b, _) = D3D12GpuHarness.SamplePixel(rgba, Width, x, y);
        return 0.2126 * r + 0.7152 * g + 0.0722 * b;
    }
}
