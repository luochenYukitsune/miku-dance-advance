// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier1;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F16")]
[Trait("Category", "Gpu")]
[Collection(E2EGpuCollection.Name)]
public sealed class T1_F16_StylePluginRenderingTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const int Width = 128;
    private const int Height = 96;

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_A1_06_StarRailD3D12BaselineRenderRemainsDeterministicAndDistinctFromMmd()
    {
        var starRail = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.star-rail", "star-rail");
        var catalog = new D3D12ViewStyleCatalog([starRail]);
        var scene = D3D12GpuHarness.CreateSphereScene();

        byte[] sr1 = await CaptureAsync(scene, "star-rail", catalog);
        byte[] sr2 = await CaptureAsync(scene, "star-rail", catalog);
        byte[] mmd = await CaptureAsync(scene, "mmd", D3D12ViewStyleCatalog.Empty);

        D3D12GpuHarness.AssertPixelsMatch(sr1, sr2, maxChannelTolerance: 0);
        D3D12GpuHarness.AssertPixelsDiffer(sr1, mmd, minMeanAbsDiff: 0.5);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_A2_06_LegacyGenshinPmaRendersBaselineD3D12FrameWithoutCrash()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = T1_F16_StylePluginUiAndPmaCompatTests.CopyBundledPlugins(scope);
        string pmaPath = scope.FilePath("legacy/genshin-scene.pma");
        string mmdPmaPath = scope.FilePath("legacy/mmd-scene.pma");
        Directory.CreateDirectory(Path.GetDirectoryName(pmaPath)!);

        using (var srcSession = SyntheticAssetBuilders.CreateSceneProjectSession(scope.Subdir("src"), out _, out _, cancellationToken: Token))
        {
            PmaProjectStore.Save(mmdPmaPath, srcSession, cancellationToken: Token);
            srcSession.SetDefaultRenderingStyle(new RenderingPresetReference("genshin"), Token);
            PmaProjectStore.Save(pmaPath, srcSession, cancellationToken: Token);
        }

        async Task<byte[]> CaptureFromPmaAsync(string path, string cacheSubdir)
        {
            using var ws = new EditorProjectWorkspace();
            ws.PackageCacheDirectory = scope.Subdir(cacheSubdir);
            ws.PhysicsProviderFactory = static () => new NoPhysicsProvider();
            await using var svc = T1_F16_StylePluginUiAndPmaCompatTests.CreateBundledPluginService(pluginsRoot, scope, ws);
            await svc.InitializeAsync(Token);
            ws.AttachPluginService(svc);
            try
            {
                ws.Open(path, Token);
                var renderBinding = ws.CaptureRenderBinding();
                Assert.NotSame(ws.RenderEngine.EmptyBinding, renderBinding);

                await using var renderer = renderBinding.CreateCapture(new ViewRenderRequest(Width, Height), new Vector4(0f, 0f, 0f, 1f));
                var requests = (renderer as IViewSceneInputRequests)?.SceneInputRequests;
                var snap = ws.Session!.CaptureRenderSnapshot(requests);
                var plan = new OfflineFramePlan(Width, Height, new(30), 0, 1);
                var frame = new OfflineFrame(plan.GetSample(0), Width, Height, snap.Scene, snap.Camera, snap.Light, snap.SelfShadow)
                {
                    ResolvedCamera = snap.ResolvedCamera,
                    CameraParentTransform = snap.CameraParentTransform,
                    MorphChannels = snap.MorphChannels,
                    RenderingStyles = snap.RenderingStyles,
                    SceneInputs = snap.SceneInputs,
                    ObjectMaterialInputs = snap.ObjectMaterialInputs
                };
                using var lease = await renderer.CaptureAsync(frame, Token);
                return lease.Pixels.ToArray();
            }
            finally
            {
                ws.AttachPluginService(null);
            }
        }

        byte[] legacyFallbackPixels = await CaptureFromPmaAsync(pmaPath, "cache-genshin");
        byte[] mmdBaselinePixels = await CaptureFromPmaAsync(mmdPmaPath, "cache-mmd");
        D3D12GpuHarness.AssertPixelsMatch(mmdBaselinePixels, legacyFallbackPixels, maxChannelTolerance: 0);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_A3_04_WutheringWavesBodyShadowWarmProducesWarmTerminatorBandInD3D12()
    {
        var ww = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        var catalog = new D3D12ViewStyleCatalog([ww]);

        var texNormal = new SceneTexture("normal", 1, 1, [132, 128, 0, 0]);
        var texDetail = new SceneTexture("detail", 1, 1, [0, 128, 0, 0]);
        var texMask = new SceneTexture("mask", 1, 1, [220, 37, 190, 0]);
        var texMatcap = new SceneTexture("matcap", 2, 2, [20, 190, 80, 0, 20, 190, 80, 0, 20, 190, 80, 0, 20, 190, 80, 0]);

        var scene = D3D12GpuHarness.CreateTexturedQuadScene(
            normal: -Vector3.UnitZ,
            lightDirection: Vector3.UnitX,
            diffuse: new Vector4(0.8f, 0.8f, 0.8f, 1f),
            uvMin: 0f,
            uvMax: 1f,
            textures: [texNormal, texDetail, texMask, texMatcap],
            diffuseTextureIndex: -1,
            materialName: "body");

        var pmx = SyntheticAssetBuilders.CreateMinimalPmxModel(textureNames: ["n.png", "d.png", "m.png", "mc.png"]);
        var objId = new Guid("22222222-2222-2222-2222-222222222222");

        StyleMaterialBindingData MakeBodyBinding(double warmBandStrength) => new(
            "wuthering-waves",
            "body",
            new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["normal"] = 0,
                ["detail"] = 1,
                ["mask"] = 2,
                ["matcap"] = 3
            },
            new Dictionary<string, double>(StringComparer.Ordinal)
            {
                ["uvChannel"] = 0,
                ["normalStrength"] = 1.0,
                ["detailStrength"] = 0.0,
                ["metallicSaturation"] = 0.8,
                ["highlightCoefficient"] = 0.0,
                ["highlightStrength"] = 0.0,
                ["rotationRadians"] = 0.0,
                ["shadowCoefficient"] = 0.5,
                ["shadowSoftness"] = 0.4,
                ["shadowColorStrength"] = 1.0,
                ["warmBandStrength"] = warmBandStrength,
                ["rimStrength"] = 0.0,
                ["rimSize"] = 0.75,
                ["rimDirectionRadians"] = 0.0
            },
            VectorValues: new Dictionary<string, float[]>(StringComparer.Ordinal)
            {
                ["shadowColor"] = [0.6f, 0.6f, 0.6f],
                ["rimColor"] = [0.8f, 0.8f, 0.9f]
            },
            StringValues: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["matcapEncoding"] = "LinearRgb"
            });

        byte[] warmOff = await D3D12GpuHarness.RenderSceneWithSessionAsync(
            Width, Height, scene, pmx, "wuthering-waves",
            characterMaterials: [new D3D12ViewCharacterMaterial(objId, 0, D3D12CharacterMaterialRole.Body, true)],
            pluginBindings: [new D3D12ViewPluginMaterialBinding(objId, 0, MakeBodyBinding(0.0))],
            styleCatalog: catalog,
            objectId: objId,
            cancellationToken: Token);

        byte[] warmOn = await D3D12GpuHarness.RenderSceneWithSessionAsync(
            Width, Height, scene, pmx, "wuthering-waves",
            characterMaterials: [new D3D12ViewCharacterMaterial(objId, 0, D3D12CharacterMaterialRole.Body, true)],
            pluginBindings: [new D3D12ViewPluginMaterialBinding(objId, 0, MakeBodyBinding(1.0))],
            styleCatalog: catalog,
            objectId: objId,
            cancellationToken: Token);

        D3D12GpuHarness.AssertPixelsDiffer(warmOff, warmOn, minMeanAbsDiff: 0.3);
        double offWarmth = D3D12GpuHarness.ComputeRegionMeanWarmth(warmOff, Width, 0, 0, Width, Height);
        double onWarmth = D3D12GpuHarness.ComputeRegionMeanWarmth(warmOn, Width, 0, 0, Width, Height);
        Assert.True(onWarmth > offWarmth + 1.0, $"Expected warm terminator shift: on={onWarmth:F2} vs off={offWarmth:F2}.");
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_A3_05_WutheringWavesFaceSdfAlphaChannelDrivesFacialShadingInD3D12()
    {
        var ww = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        var catalog = new D3D12ViewStyleCatalog([ww]);

        var alphaGradTex = D3D12GpuHarness.CreateChannelIsolatedSdfTexture("alpha-grad", width: 16, height: 2, encodeInAlpha: true);
        var scene = D3D12GpuHarness.CreateTexturedQuadScene(
            normal: Vector3.UnitX,
            lightDirection: Vector3.UnitX,
            diffuse: new Vector4(0.75f, 0.55f, 0.45f, 1f),
            uvMin: 0f,
            uvMax: 1f,
            textures: [alphaGradTex],
            materialName: "face");
        var pmx = SyntheticAssetBuilders.CreateMinimalPmxModel(textureNames: ["alpha-grad.png"]);
        var objId = new Guid("33333333-3333-3333-3333-333333333333");

        StyleMaterialBindingData MakeSdf(string encoding, double offset) => new(
            "wuthering-waves",
            "face-sdf",
            new Dictionary<string, int>(StringComparer.Ordinal) { ["primary"] = 0 },
            new Dictionary<string, double>(StringComparer.Ordinal) { ["transition"] = 0.05, ["offset"] = offset },
            StringValues: new Dictionary<string, string>(StringComparer.Ordinal) { ["encoding"] = encoding },
            BoneBinding: new StyleBoneAxisBinding(StyleBoneTrackingMode.FixedWorld, FixedWorldForward: Vector3.UnitZ, FixedWorldRight: Vector3.UnitX));

        byte[] alphaLowOffset = await D3D12GpuHarness.RenderSceneWithSessionAsync(
            Width, Height, scene, pmx, "wuthering-waves",
            characterMaterials: [new D3D12ViewCharacterMaterial(objId, 0, D3D12CharacterMaterialRole.Face, true)],
            pluginBindings: [new D3D12ViewPluginMaterialBinding(objId, 0, MakeSdf("Alpha", 0.85))],
            styleCatalog: catalog,
            objectId: objId,
            cancellationToken: Token);

        byte[] alphaHighOffset = await D3D12GpuHarness.RenderSceneWithSessionAsync(
            Width, Height, scene, pmx, "wuthering-waves",
            characterMaterials: [new D3D12ViewCharacterMaterial(objId, 0, D3D12CharacterMaterialRole.Face, true)],
            pluginBindings: [new D3D12ViewPluginMaterialBinding(objId, 0, MakeSdf("Alpha", 1.25))],
            styleCatalog: catalog,
            objectId: objId,
            cancellationToken: Token);

        byte[] grayRedOnAlphaOnlyTex = await D3D12GpuHarness.RenderSceneWithSessionAsync(
            Width, Height, scene, pmx, "wuthering-waves",
            characterMaterials: [new D3D12ViewCharacterMaterial(objId, 0, D3D12CharacterMaterialRole.Face, true)],
            pluginBindings: [new D3D12ViewPluginMaterialBinding(objId, 0, MakeSdf("GrayRed", 0.85))],
            styleCatalog: catalog,
            objectId: objId,
            cancellationToken: Token);

        D3D12GpuHarness.AssertPixelsDiffer(alphaLowOffset, alphaHighOffset, minMeanAbsDiff: 2.0);

        // On RGB=0 / A=gradient, Alpha has distinct left vs right luma while GrayRed stays uniformly shadowed.
        double alphaLeftLuma = D3D12GpuHarness.ComputeRegionMeanLuma(alphaLowOffset, Width, 42, 36, 56, 60);
        double alphaRightLuma = D3D12GpuHarness.ComputeRegionMeanLuma(alphaLowOffset, Width, 72, 36, 86, 60);
        Assert.True(Math.Abs(alphaRightLuma - alphaLeftLuma) > 15.0,
            $"Expected Alpha SDF gradient across quad: left={alphaLeftLuma:F2}, right={alphaRightLuma:F2}.");

        double grayLeftLuma = D3D12GpuHarness.ComputeRegionMeanLuma(grayRedOnAlphaOnlyTex, Width, 42, 36, 56, 60);
        double grayRightLuma = D3D12GpuHarness.ComputeRegionMeanLuma(grayRedOnAlphaOnlyTex, Width, 72, 36, 86, 60);
        Assert.True(Math.Abs(grayRightLuma - grayLeftLuma) < 3.0,
            $"Expected GrayRed to ignore alpha-only SDF gradient: left={grayLeftLuma:F2}, right={grayRightLuma:F2}.");
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_A3_06_WutheringWavesGlobalStyleParametersModifyOrdinaryPmxRenderInD3D12()
    {
        var ww = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        var catalog = new D3D12ViewStyleCatalog([ww]);
        var scene = D3D12GpuHarness.CreateSphereScene();

        byte[] baseline = await CaptureAsync(scene, "wuthering-waves", catalog);
        byte[] bright = await CaptureAsync(scene, "wuthering-waves", catalog, globals: new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal)
        {
            ["wuthering-waves"] = new StyleMaterialBindingData(
                "wuthering-waves", "global",
                NumberValues: new Dictionary<string, double>(StringComparer.Ordinal) { ["brightness"] = 1.8, ["rimStrength"] = 0.9 },
                VectorValues: new Dictionary<string, float[]>(StringComparer.Ordinal) { ["shadowTint"] = [0.4f, 0.5f, 1.0f] })
        });
        byte[] dim = await CaptureAsync(scene, "wuthering-waves", catalog, globals: new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal)
        {
            ["wuthering-waves"] = new StyleMaterialBindingData(
                "wuthering-waves", "global",
                NumberValues: new Dictionary<string, double>(StringComparer.Ordinal) { ["brightness"] = 0.6 })
        });

        D3D12GpuHarness.AssertPixelsDiffer(baseline, bright, minMeanAbsDiff: 1.0);
        double brightLuma = D3D12GpuHarness.ComputeRegionMeanLuma(bright, Width, 48, 36, 80, 60);
        double dimLuma = D3D12GpuHarness.ComputeRegionMeanLuma(dim, Width, 48, 36, 80, 60);
        Assert.True(brightLuma > dimLuma + 20.0, $"Expected bright ({brightLuma:F2}) > dim ({dimLuma:F2}).");
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_A4_01_WutheringWavesOrdinaryFaceWeakensGeometricCastShadowVsBody()
    {
        var ww = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        Assert.True(ww.DefaultFaceEye.FaceGeometricShadowStrength < 0.35f);
        var catalog = new D3D12ViewStyleCatalog([ww]);

        var scene = D3D12GpuHarness.CreateSelfShadowScene("receiver", diffuse: Vector4.One);
        var objId = new Guid("11111111-1111-1111-1111-111111111111");

        byte[] bodyPixels = await CaptureAsync(scene, "wuthering-waves", catalog,
            characterMaterials:
            [
                new D3D12ViewCharacterMaterial(objId, 0, D3D12CharacterMaterialRole.Body, true),
                new D3D12ViewCharacterMaterial(objId, 1, D3D12CharacterMaterialRole.Body, true)
            ]);
        byte[] facePixels = await CaptureAsync(scene, "wuthering-waves", catalog,
            characterMaterials:
            [
                new D3D12ViewCharacterMaterial(objId, 0, D3D12CharacterMaterialRole.Body, true),
                new D3D12ViewCharacterMaterial(objId, 1, D3D12CharacterMaterialRole.Face, true)
            ]);

        var shadowPt = ProjectPoint(scene, new Vector3(-0.9f, 0f, 0f));
        var litPt = ProjectPoint(scene, new Vector3(0.9f, 0f, 0f));
        double bodyRatio = PixelLuma(bodyPixels, shadowPt.X, shadowPt.Y) / Math.Max(1.0, PixelLuma(bodyPixels, litPt.X, litPt.Y));
        double faceRatio = PixelLuma(facePixels, shadowPt.X, shadowPt.Y) / Math.Max(1.0, PixelLuma(facePixels, litPt.X, litPt.Y));
        Assert.True(faceRatio > bodyRatio + 0.10, $"Expected Face shadow ratio ({faceRatio:F3}) > Body ({bodyRatio:F3}) + 0.10.");
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_A4_02_WutheringWavesOrdinaryBodyHasSofterShadowEdgeThanStarRail()
    {
        var ww = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        var sr = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.star-rail", "star-rail");
        Assert.True(ww.DefaultRoleTreatments[StyleMaterialRole.Body].TransitionWidthScale >= 1.4f);
        Assert.True(ww.DefaultRoleTreatments[StyleMaterialRole.Body].TransitionWidthScale > sr.DefaultRoleTreatments[StyleMaterialRole.Body].TransitionWidthScale * 2.0f);

        var catalog = new D3D12ViewStyleCatalog([ww, sr]);
        const int wide = 256;
        const int tall = 128;
        var scene = D3D12GpuHarness.CreateSphereScene(
            diffuse: new Vector4(0.75f, 0.75f, 0.75f, 1f),
            lightDirection: Vector3.Normalize(new Vector3(0.95f, 0f, -0.30f)));
        var frame = D3D12GpuHarness.CreateOfflineFrame(wide, tall, scene, "wuthering-waves");
        var srFrame = D3D12GpuHarness.CreateOfflineFrame(wide, tall, scene, "star-rail");
        var neutralGlobals = new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal)
        {
            ["wuthering-waves"] = new StyleMaterialBindingData("wuthering-waves", "global",
                NumberValues: new Dictionary<string, double> { ["warmStrength"] = 0.0, ["rimStrength"] = 0.0 }),
            ["star-rail"] = new StyleMaterialBindingData("star-rail", "global",
                NumberValues: new Dictionary<string, double> { ["warmStrength"] = 0.0, ["rimStrength"] = 0.0 })
        };

        byte[] wwPixels;
        await using (var r1 = D3D12GpuHarness.CreateHardwareRenderer(wide, tall, styleCatalog: catalog, styleGlobalParameters: neutralGlobals))
        {
            using var l1 = await r1.CaptureAsync(frame, Token);
            wwPixels = l1.Pixels.ToArray();
        }
        byte[] srPixels;
        await using (var r2 = D3D12GpuHarness.CreateHardwareRenderer(wide, tall, styleCatalog: catalog, styleGlobalParameters: neutralGlobals))
        {
            using var l2 = await r2.CaptureAsync(srFrame, Token);
            srPixels = l2.Pixels.ToArray();
        }

        double wwShadowLuma = D3D12GpuHarness.ComputeRegionMeanLuma(wwPixels, wide, 148, tall / 2 - 4, 162, tall / 2 + 4);
        double wwLitLuma = D3D12GpuHarness.ComputeRegionMeanLuma(wwPixels, wide, 90, tall / 2 - 4, 106, tall / 2 + 4);
        double srShadowLuma = D3D12GpuHarness.ComputeRegionMeanLuma(srPixels, wide, 148, tall / 2 - 4, 162, tall / 2 + 4);
        double srLitLuma = D3D12GpuHarness.ComputeRegionMeanLuma(srPixels, wide, 90, tall / 2 - 4, 106, tall / 2 + 4);

        int wwBand = D3D12GpuHarness.CountTransitionBandPixels(wwPixels, wide, tall / 2, wwShadowLuma, wwLitLuma, margin: 5.0);
        int srBand = D3D12GpuHarness.CountTransitionBandPixels(srPixels, wide, tall / 2, srShadowLuma, srLitLuma, margin: 5.0);
        Assert.True(wwBand > srBand, $"Expected WutheringWaves softer terminator band ({wwBand} px) > StarRail ({srBand} px).");
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_A4_03_WutheringWavesOrdinaryPmxEmitsDualWarmTerminatorBand()
    {
        var ww = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        var catalog = new D3D12ViewStyleCatalog([ww]);

        var terminatorNormal = Vector3.Normalize(new Vector3(MathF.Sqrt(1f - 0.08f * 0.08f), 0f, -0.08f));
        var scene = D3D12GpuHarness.CreateTexturedQuadScene(
            normal: terminatorNormal,
            lightDirection: -Vector3.UnitZ,
            diffuse: new Vector4(0.7f, 0.7f, 0.7f, 1f),
            materialName: "body");

        byte[] warmPixels = await CaptureAsync(scene, "wuthering-waves", catalog);
        byte[] noWarmPixels = await CaptureAsync(scene, "wuthering-waves", catalog,
            globals: new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal)
            {
                ["wuthering-waves"] = new StyleMaterialBindingData(
                    "wuthering-waves", "global",
                    NumberValues: new Dictionary<string, double>(StringComparer.Ordinal) { ["warmStrength"] = 0.0 })
            });

        D3D12GpuHarness.AssertPixelsDiffer(warmPixels, noWarmPixels, minMeanAbsDiff: 1.0);
        double warmScore = D3D12GpuHarness.ComputeRegionMeanWarmth(warmPixels, Width, 0, 0, Width, Height);
        double noWarmScore = D3D12GpuHarness.ComputeRegionMeanWarmth(noWarmPixels, Width, 0, 0, Width, Height);
        Assert.True(warmScore > noWarmScore + 8.0, $"Expected warm terminator lift: warm={warmScore:F2} vs noWarm={noWarmScore:F2}.");
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_A4_04_WutheringWavesOrdinaryPmxShadowPreservesChromaViaSelfMultiply()
    {
        var ww = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        var catalog = new D3D12ViewStyleCatalog([ww]);

        var darkNormal = Vector3.Normalize(new Vector3(0.4f, 0f, 0.9f));
        var scene = D3D12GpuHarness.CreateTexturedQuadScene(
            normal: darkNormal,
            lightDirection: -Vector3.UnitZ,
            diffuse: new Vector4(0.90f, 0.55f, 0.40f, 1f),
            materialName: "body");

        byte[] defaultShadow = await CaptureAsync(scene, "wuthering-waves", catalog);
        byte[] neutralShadow = await CaptureAsync(scene, "wuthering-waves", catalog,
            globals: new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal)
            {
                ["wuthering-waves"] = new StyleMaterialBindingData(
                    "wuthering-waves", "global",
                    NumberValues: new Dictionary<string, double>(StringComparer.Ordinal) { ["shadowHue"] = 0.0 },
                    VectorValues: new Dictionary<string, float[]>(StringComparer.Ordinal) { ["shadowTint"] = [1f, 1f, 1f] })
            });

        double defaultPurity = D3D12GpuHarness.ComputeRegionMeanChromaPurity(defaultShadow, Width, 0, 0, Width, Height);
        double neutralPurity = D3D12GpuHarness.ComputeRegionMeanChromaPurity(neutralShadow, Width, 0, 0, Width, Height);
        Assert.True(defaultPurity > neutralPurity,
            $"Expected self-multiply shadow chroma purity ({defaultPurity:F4}) > neutral ({neutralPurity:F4}).");
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_A4_05_WutheringWavesOrdinaryPmxDarkensBackfacesRelativeToFrontfaces()
    {
        var ww = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        var catalog = new D3D12ViewStyleCatalog([ww]);
        var scene = D3D12GpuHarness.CreateDoubleSidedLightScene();

        byte[] mmdPixels = await CaptureAsync(scene, "mmd", D3D12ViewStyleCatalog.Empty);
        byte[] wwPixels = await CaptureAsync(scene, "wuthering-waves", catalog);

        double mmdFront = D3D12GpuHarness.ComputeRegionMeanLuma(mmdPixels, Width, 44, 16, 84, 38);
        double mmdBack = D3D12GpuHarness.ComputeRegionMeanLuma(mmdPixels, Width, 44, 58, 84, 80);
        Assert.InRange(Math.Abs(mmdFront - mmdBack), 0.0, 2.0);

        double wwFront = D3D12GpuHarness.ComputeRegionMeanLinearLuma(wwPixels, Width, 44, 16, 84, 38);
        double wwBack = D3D12GpuHarness.ComputeRegionMeanLinearLuma(wwPixels, Width, 44, 58, 84, 80);
        Assert.True(wwBack < wwFront * 0.85, $"Expected WW backface darkening (linear): back={wwBack:F4} vs front={wwFront:F4}.");
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_A5_02_EndfieldExposesAll13GlobalStyleParametersAndAppliesOverridesInD3D12()
    {
        var ef = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.endfield", "endfield");
        string[] expectedKeys =
        [
            "shadowStrength", "shadowValue", "shadowHue", "shadowTint",
            "warmColor", "warmStrength", "rimEdge", "rimStrength",
            "saturation", "contrast", "brightness", "outlineValue", "outlineSaturation"
        ];
        Assert.Equal(expectedKeys, ef.StyleParameters.Select(static p => p.Key).ToArray());

        var globals = new StyleMaterialBindingData(
            "endfield", "global",
            NumberValues: new Dictionary<string, double>(StringComparer.Ordinal) { ["brightness"] = 1.75, ["rimStrength"] = 0.9 });
        var draw = Assert.IsAssignableFrom<IModernV2RenderingStyleDefinition>(ef).BuildV2MaterialDrawData(new StyleDrawContext(
            Guid.Empty, 0, "clothes", StyleMaterialRole.Body, [],
            Vector4.One, Vector3.Zero, 1f, Vector3.Zero, -1, -1, 0, -1, -1, false,
            -Vector3.UnitZ, Vector3.One, new Vector3(0f, 0f, -5f),
            null, null, ef.DefaultFaceEye, StyleGlobalParameters: globals), StyleV2SemanticRole.Body);
        Assert.NotNull(draw);
        Assert.Equal("default", draw!.ShaderModuleId);
        Assert.NotNull(draw.StylizedShadingOverride);

        var catalog = new D3D12ViewStyleCatalog([ef]);
        var scene = D3D12GpuHarness.CreateSphereScene();
        byte[] basePixels = await CaptureAsync(scene, "endfield", catalog);
        byte[] tunedPixels = await CaptureAsync(scene, "endfield", catalog,
            globals: new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal) { ["endfield"] = globals });
        D3D12GpuHarness.AssertPixelsDiffer(basePixels, tunedPixels, minMeanAbsDiff: 1.0);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_A5_04_EndfieldOrdinaryPmxBrightClearBaseToneAndWeakFaceShadow()
    {
        var ef = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.endfield", "endfield");
        var ww = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        Assert.True(ef.DefaultFaceEye.FaceGeometricShadowStrength < 0.35f);

        var catalog = new D3D12ViewStyleCatalog([ef, ww]);
        var litScene = D3D12GpuHarness.CreateSphereScene(
            diffuse: new Vector4(0.65f, 0.65f, 0.65f, 1f),
            lightDirection: -Vector3.UnitZ);

        byte[] efPixels = await CaptureAsync(litScene, "endfield", catalog);
        byte[] wwPixels = await CaptureAsync(litScene, "wuthering-waves", catalog);
        double efLitLuma = D3D12GpuHarness.ComputeRegionMeanLuma(efPixels, Width, 52, 38, 76, 58);
        double wwLitLuma = D3D12GpuHarness.ComputeRegionMeanLuma(wwPixels, Width, 52, 38, 76, 58);
        Assert.True(efLitLuma > wwLitLuma, $"Expected Endfield bright clear tone ({efLitLuma:F2}) > WutheringWaves ({wwLitLuma:F2}).");

        var shadowScene = D3D12GpuHarness.CreateSelfShadowScene("receiver", diffuse: Vector4.One);
        var objId = new Guid("11111111-1111-1111-1111-111111111111");
        byte[] bodyShadow = await CaptureAsync(shadowScene, "endfield", catalog,
            characterMaterials:
            [
                new D3D12ViewCharacterMaterial(objId, 0, D3D12CharacterMaterialRole.Body, true),
                new D3D12ViewCharacterMaterial(objId, 1, D3D12CharacterMaterialRole.Body, true)
            ]);
        byte[] faceShadow = await CaptureAsync(shadowScene, "endfield", catalog,
            characterMaterials:
            [
                new D3D12ViewCharacterMaterial(objId, 0, D3D12CharacterMaterialRole.Body, true),
                new D3D12ViewCharacterMaterial(objId, 1, D3D12CharacterMaterialRole.Face, true)
            ]);

        var shadowPt = ProjectPoint(shadowScene, new Vector3(-0.9f, 0f, 0f));
        var litPt = ProjectPoint(shadowScene, new Vector3(0.9f, 0f, 0f));
        double bodyRatio = PixelLuma(bodyShadow, shadowPt.X, shadowPt.Y) / Math.Max(1.0, PixelLuma(bodyShadow, litPt.X, litPt.Y));
        double faceRatio = PixelLuma(faceShadow, shadowPt.X, shadowPt.Y) / Math.Max(1.0, PixelLuma(faceShadow, litPt.X, litPt.Y));
        Assert.True(faceRatio > bodyRatio + 0.05, $"Expected Endfield Face shadow ratio ({faceRatio:F3}) > Body ({bodyRatio:F3}).");
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_A5_05_EndfieldOrdinaryPmxThickGrazingEdgeDarkeningAndRim()
    {
        var ef = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.endfield", "endfield");
        var catalog = new D3D12ViewStyleCatalog([ef]);

        var grazingNormal = Vector3.Normalize(new Vector3(0.99f, 0f, -0.14f));
        var frontScene = D3D12GpuHarness.CreateTexturedQuadScene(-Vector3.UnitZ, -Vector3.UnitZ, new Vector4(0.55f, 0.55f, 0.55f, 1f), materialName: "body");
        var grazingScene = D3D12GpuHarness.CreateTexturedQuadScene(grazingNormal, grazingNormal, new Vector4(0.55f, 0.55f, 0.55f, 1f), materialName: "body");

        var noRimGlobals = new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal)
        {
            ["endfield"] = new StyleMaterialBindingData(
                "endfield", "global",
                NumberValues: new Dictionary<string, double>(StringComparer.Ordinal) { ["rimStrength"] = 0.0 })
        };

        byte[] frontPixels = await CaptureAsync(frontScene, "endfield", catalog, globals: noRimGlobals);
        byte[] grazingPixels = await CaptureAsync(grazingScene, "endfield", catalog, globals: noRimGlobals);
        double frontLuma = D3D12GpuHarness.ComputeRegionMeanLuma(frontPixels, Width, 48, 38, 80, 58);
        double grazingLuma = D3D12GpuHarness.ComputeRegionMeanLuma(grazingPixels, Width, 48, 38, 80, 58);
        Assert.True(frontLuma > grazingLuma + 5.0, $"Expected heavy grazing-angle darkening: front={frontLuma:F2} vs grazing={grazingLuma:F2}.");

        var sphere = D3D12GpuHarness.CreateSphereScene(diffuse: new Vector4(0.65f, 0.65f, 0.65f, 1f), lightDirection: -Vector3.UnitZ);
        byte[] sphereDefaultRim = await CaptureAsync(sphere, "endfield", catalog);
        byte[] sphereNoRim = await CaptureAsync(sphere, "endfield", catalog, globals: noRimGlobals);
        D3D12GpuHarness.AssertPixelsDiffer(sphereDefaultRim, sphereNoRim, minMeanAbsDiff: 0.25);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_A5_06_EndfieldOrdinaryPmxHairOnlyUvWaveMicroStriation()
    {
        var ef = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.endfield", "endfield");
        var catalog = new D3D12ViewStyleCatalog([ef]);
        var noRimGlobals = new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal)
        {
            ["endfield"] = new StyleMaterialBindingData(
                "endfield", "global",
                NumberValues: new Dictionary<string, double>(StringComparer.Ordinal) { ["rimStrength"] = 0.0 })
        };

        var hairQuad = D3D12GpuHarness.CreateTexturedQuadScene(-Vector3.UnitZ, -Vector3.UnitZ, new Vector4(0.8f, 0.8f, 0.8f, 1f), uvMin: 0f, uvMax: 0.01f, materialName: "hair");
        var bodyQuad = D3D12GpuHarness.CreateTexturedQuadScene(-Vector3.UnitZ, -Vector3.UnitZ, new Vector4(0.8f, 0.8f, 0.8f, 1f), uvMin: 0f, uvMax: 0.01f, materialName: "body");
        var objId = new Guid("11111111-1111-1111-1111-111111111111");

        byte[] hairPixels = await CaptureAsync(hairQuad, "endfield", catalog,
            characterMaterials: [new D3D12ViewCharacterMaterial(objId, 0, D3D12CharacterMaterialRole.Hair, true)],
            globals: noRimGlobals);
        byte[] bodyPixels = await CaptureAsync(bodyQuad, "endfield", catalog,
            characterMaterials: [new D3D12ViewCharacterMaterial(objId, 0, D3D12CharacterMaterialRole.Body, true)],
            globals: noRimGlobals);

        double hairDiff = D3D12GpuHarness.ComputeHorizontalAdjacentLumaDiff(hairPixels, Width, 44, 36, 84, 60);
        double bodyDiff = D3D12GpuHarness.ComputeHorizontalAdjacentLumaDiff(bodyPixels, Width, 44, 36, 84, 60);
        Assert.True(hairDiff > bodyDiff + 1.0, $"Expected Hair-only UV-X micro-striation: hairDiff={hairDiff:F3} vs bodyDiff={bodyDiff:F3}.");
        Assert.True(bodyDiff < 0.5, $"Expected Body quad to remain spatially smooth: bodyDiff={bodyDiff:F3}.");
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_A5_07_EndfieldOrdinaryPmxBackfaceDarkeningAndSpecularOffParity()
    {
        var ef = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.endfield", "endfield");
        var defaultModule = Assert.Single(Assert.IsAssignableFrom<IModernV2RenderingStyleDefinition>(ef).GetV2ShaderModules(), static m => string.Equals(m.ModuleId, "default", StringComparison.Ordinal));
        Assert.False(defaultModule.Features.HasFlag(StyleV2SurfaceFeatures.CustomHairSpecular));

        var catalog = new D3D12ViewStyleCatalog([ef]);
        var fbScene = D3D12GpuHarness.CreateDoubleSidedLightScene();
        byte[] fbPixels = await CaptureAsync(fbScene, "endfield", catalog);
        double frontLuma = D3D12GpuHarness.ComputeRegionMeanLinearLuma(fbPixels, Width, 44, 16, 84, 38);
        double backLuma = D3D12GpuHarness.ComputeRegionMeanLinearLuma(fbPixels, Width, 44, 58, 84, 80);
        Assert.True(backLuma < frontLuma * 0.85, $"Expected Endfield backface darkening (linear): back={backLuma:F4} vs front={frontLuma:F4}.");

        // Null StylizedShading guard: D3D12FrameSession with StylizedRoles == null leaves EffectiveStylizedShading == null.
        using var frameSession = new D3D12FrameSession();
        Assert.False(frameSession.IsWarp);
        var directMap = new D3D12SurfaceStyleMap(["endfield", "endfield"], registeredStyles: catalog.Registrations);
        Assert.Null(directMap.EffectiveStylizedShading(0));
        Assert.Null(directMap.EffectiveStylizedShading(1));
        var nullFb = frameSession.Capture(fbScene, Width, Height, surfaceStyles: directMap);
        double nullFront = D3D12GpuHarness.ComputeRegionMeanLuma(nullFb.Rgba, Width, 44, 16, 84, 38);
        double nullBack = D3D12GpuHarness.ComputeRegionMeanLuma(nullFb.Rgba, Width, 44, 58, 84, 80);
        Assert.InRange(Math.Abs(nullFront - nullBack), 0.0, 2.0);
        D3D12GpuHarness.AssertPixelsDiffer(nullFb.Rgba, fbPixels, minMeanAbsDiff: 5.0);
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
            Width,
            Height,
            styleCatalog: catalog,
            characterMaterials: characterMaterials,
            styleGlobalParameters: globals);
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
