// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Yukiori.ViewOutput.D3D12;
using Xunit;
using SceneSnapshot = Yukiori.Core.SceneSnapshot;

namespace Mda.Plugins.E2E.Tests.Tier1;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F17")]
[Trait("Category", "Gpu")]
[Collection(E2EGpuCollection.Name)]
public sealed class T1_F17_ModernV2StylePluginGpuTests
{
    private const int Width = 128;
    private const int Height = 96;

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_V2_Gpu01_AllThreeBundledPluginsRenderDeterministicallyInModernV2AndDifferFromBuiltInV2()
    {
        var starRail = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.star-rail", "star-rail");
        var wuthering = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        var endfield = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.endfield", "endfield");

        var catalog = new D3D12ViewStyleCatalog([starRail, wuthering, endfield]);
        var presets = catalog.ToD3D12PresetCatalog();
        var v2Options = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false)
        {
            PipelineMode = RenderPipelineMode.ModernV2,
            ModernV2 = ModernV2Options.Default,
        };
        var scene = D3D12GpuHarness.CreateSphereScene(options: v2Options, includeOutline: true);
        var objId = new Guid("c1111111-1111-1111-1111-111111111111");

        using var session = new D3D12FrameSession();
        Assert.False(session.IsWarp, $"Expected hardware D3D12 adapter, got WARP ('{session.AdapterName}').");
        var caps = session.QueryModernV2Capabilities();
        Assert.True(caps.Supported, $"Modern V2 is required on hardware GPU: {caps.FallbackReason}");

        byte[] CaptureV2(string styleId)
        {
            var resolved = D3D12ViewRenderingStyles.Resolve(
                scene,
                presets,
                [new SceneRenderingStyleBinding(objId, new RenderingPresetReference(styleId), ModelRole.Character, 0, 1, Visible: true)],
                styleCatalog: catalog);
            D3D12V2StylePluginAdapter.AttachToSession(session, resolved);
            var frame = session.Capture(resolved.Scene, Width, Height, surfaceStyles: resolved.SurfaceStyles);
            Assert.NotNull(session.ModernV2Statistics);
            Assert.True(session.ModernV2Statistics.Active, $"Style '{styleId}' did not activate Modern V2.");
            Assert.False(session.ModernV2Statistics.UsedV1Fallback, $"Style '{styleId}' unexpectedly fell back to V1: {session.ModernV2Statistics.FallbackReason}");
            return frame.Rgba;
        }

        byte[] builtInV2 = CaptureV2("mmd");
        byte[] starRail1 = CaptureV2("star-rail");
        byte[] starRail2 = CaptureV2("star-rail");
        byte[] wuthering1 = CaptureV2("wuthering-waves");
        byte[] wuthering2 = CaptureV2("wuthering-waves");
        byte[] endfield1 = CaptureV2("endfield");
        byte[] endfield2 = CaptureV2("endfield");

        D3D12GpuHarness.AssertPixelsMatch(starRail1, starRail2, maxChannelTolerance: 0);
        D3D12GpuHarness.AssertPixelsMatch(wuthering1, wuthering2, maxChannelTolerance: 0);
        D3D12GpuHarness.AssertPixelsMatch(endfield1, endfield2, maxChannelTolerance: 0);

        D3D12GpuHarness.AssertPixelsDiffer(builtInV2, starRail1, minMeanAbsDiff: 0.5);
        D3D12GpuHarness.AssertPixelsDiffer(builtInV2, wuthering1, minMeanAbsDiff: 0.5);
        D3D12GpuHarness.AssertPixelsDiffer(builtInV2, endfield1, minMeanAbsDiff: 0.5);
        D3D12GpuHarness.AssertPixelsDiffer(starRail1, wuthering1, minMeanAbsDiff: 0.5);
        D3D12GpuHarness.AssertPixelsDiffer(starRail1, endfield1, minMeanAbsDiff: 0.5);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_V2_Gpu02_DedicatedModesExecuteCleanlyInModernV2WithoutMikkTangentCorners()
    {
        var starRail = Assert.IsAssignableFrom<IModernV2RenderingStyleDefinition>(
            await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.star-rail", "star-rail"));
        var wuthering = Assert.IsAssignableFrom<IModernV2RenderingStyleDefinition>(
            await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves"));
        var endfield = Assert.IsAssignableFrom<IModernV2RenderingStyleDefinition>(
            await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.endfield", "endfield"));

        var texNormal = new SceneTexture("normal", 2, 2, RepeatRgba(4, 128, 128, 255, 255));
        var texDetail = new SceneTexture("detail", 2, 2, RepeatRgba(4, 180, 160, 200, 255));
        var texMask = new SceneTexture("mask", 2, 2, RepeatRgba(4, 210, 140, 220, 180));
        var texMatcap = new SceneTexture("matcap", 2, 2, RepeatRgba(4, 220, 180, 120, 255));
        var texRampWarm = new SceneTexture("warm-ramp", 8, 4, RepeatRgba(32, 235, 190, 160, 255));
        var texRampCool = new SceneTexture("cool-ramp", 8, 4, RepeatRgba(32, 160, 185, 235, 255));
        var texSdf = D3D12GpuHarness.CreateChannelIsolatedSdfTexture("sdf-alpha", 16, 2, encodeInAlpha: true);

        SceneTexture[] textures = [texNormal, texDetail, texMask, texMatcap, texRampWarm, texRampCool, texSdf];
        var v2Options = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false)
        {
            PipelineMode = RenderPipelineMode.ModernV2,
            ModernV2 = ModernV2Options.Default,
        };
        var baseScene = D3D12GpuHarness.CreateTexturedQuadScene(
            normal: -Vector3.UnitZ,
            lightDirection: Vector3.Normalize(new Vector3(1.0f, 0.0f, -0.05f)),
            diffuse: new Vector4(0.80f, 0.72f, 0.68f, 1f),
            uvMin: 0f,
            uvMax: 1f,
            textures: textures,
            diffuseTextureIndex: -1,
            materialName: "body");
        var scene = new OriginalFrameScene(
            baseScene.Surface,
            baseScene.Outline,
            baseScene.OutlineOptions,
            v2Options,
            baseScene.Materials,
            baseScene.Lighting,
            baseScene.EditorOverlay);

        var objId = new Guid("c2222222-2222-2222-2222-222222222222");
        var resolvedTextures = textures.Select((t, i) => new StyleSceneTextureInfo(i, i, t.Width, t.Height)).ToArray();

        using var session = new D3D12FrameSession();
        Assert.False(session.IsWarp);

        byte[] RenderMode(IModernV2RenderingStyleDefinition style, StyleMaterialRole role, StyleMaterialBindingData[] bindings)
        {
            var ctx = new StyleDrawContext(
                ObjectId: objId,
                MaterialIndex: 0,
                MaterialName: "body",
                ResolvedRole: role,
                Bindings: bindings,
                BaseDiffuseColor: new Vector4(0.80f, 0.72f, 0.68f, 1f),
                BaseSpecularColor: new Vector3(0.5f),
                BaseSpecularPower: 16f,
                BaseAmbientColor: new Vector3(0.3f),
                BaseTextureIndex: -1,
                SphereTextureIndex: -1,
                SphereMode: 0,
                ToonTextureIndex: -1,
                SubTextureIndex: -1,
                IsTransparent: false,
                PrimaryLightDirection: Vector3.Normalize(new Vector3(0.45f, 0.25f, -0.85f)),
                PrimaryLightColor: Vector3.One,
                CameraPosition: scene.Surface.Snapshot.Camera.Eye,
                StylizedShading: null,
                Treatment: null,
                FaceEyeDefaults: null,
                ResolvedTextures: resolvedTextures,
                EvaluatedBone: null,
                StyleGlobalParameters: null);
            var provider = D3D12V2StylePluginAdapter.CreateProvider(style, 1, new Dictionary<int, StyleDrawContext> { [0] = ctx });
            D3D12V2StylePluginAdapter.AttachToSession(session, provider);
            var frame = session.Capture(scene, Width, Height);
            Assert.NotNull(session.ModernV2Statistics);
            Assert.True(session.ModernV2Statistics.Active);
            Assert.False(session.ModernV2Statistics.UsedV1Fallback);
            return frame.Rgba;
        }

        // StarRail: body + lightmap-ramp + hair
        byte[] srBody = RenderMode(starRail, StyleMaterialRole.Body,
        [
            new StyleMaterialBindingData("star-rail", "body",
                new Dictionary<string, int> { ["normal"] = 0, ["detail"] = 1, ["mask"] = 2, ["matcap"] = 3 },
                NumberValues: new Dictionary<string, double> { ["highlightStrength"] = 0.8, ["rimStrength"] = 0.4 }),
        ]);
        byte[] srRamp = RenderMode(starRail, StyleMaterialRole.Body,
        [
            new StyleMaterialBindingData("star-rail", "lightmap-ramp",
                new Dictionary<string, int> { ["lightmap"] = 2, ["warmRamp"] = 4, ["coolRamp"] = 5 }),
        ]);
        byte[] srHair = RenderMode(starRail, StyleMaterialRole.Hair,
        [
            new StyleMaterialBindingData("star-rail", "hair",
                new Dictionary<string, int> { ["highlight"] = 2, ["shadow"] = 1 }),
        ]);

        // WutheringWaves: body (warmBand off vs on) + hair
        byte[] wwBodyOff = RenderMode(wuthering, StyleMaterialRole.Body,
        [
            new StyleMaterialBindingData("wuthering-waves", "body",
                new Dictionary<string, int> { ["normal"] = 0, ["detail"] = 1, ["mask"] = 2, ["matcap"] = 3 },
                NumberValues: new Dictionary<string, double> { ["warmBandStrength"] = 0.0, ["shadowSoftness"] = 0.5, ["highlightStrength"] = 0.0 }),
        ]);
        byte[] wwBodyOn = RenderMode(wuthering, StyleMaterialRole.Body,
        [
            new StyleMaterialBindingData("wuthering-waves", "body",
                new Dictionary<string, int> { ["normal"] = 0, ["detail"] = 1, ["mask"] = 2, ["matcap"] = 3 },
                NumberValues: new Dictionary<string, double> { ["warmBandStrength"] = 1.0, ["shadowSoftness"] = 0.5, ["highlightStrength"] = 0.0 }),
        ]);
        byte[] wwHair = RenderMode(wuthering, StyleMaterialRole.Hair,
        [
            new StyleMaterialBindingData("wuthering-waves", "hair",
                new Dictionary<string, int> { ["highlight"] = 2, ["shadow"] = 1 }),
        ]);

        // Endfield: full 5-feature composable (hair + rim + matcap + palette + base-image with analytical LUT)
        byte[] efFull = RenderMode(endfield, StyleMaterialRole.Body,
        [
            new StyleMaterialBindingData("endfield", "hair", new Dictionary<string, int> { ["texture"] = 2 }),
            new StyleMaterialBindingData("endfield", "rim", NumberValues: new Dictionary<string, double> { ["edgeStrength"] = 0.6 }),
            new StyleMaterialBindingData("endfield", "matcap", new Dictionary<string, int> { ["normal"] = 0, ["p"] = 2, ["matcap"] = 3 }),
            new StyleMaterialBindingData("endfield", "palette", new Dictionary<string, int> { ["paletteEmission"] = 1, ["paletteReceivedLight"] = 4 },
                NumberValues: new Dictionary<string, double> { ["paletteEmissionStrength"] = 0.5, ["paletteLightInfluence"] = 0.75 },
                StringValues: new Dictionary<string, string> { ["paletteEmissionInputMode"] = "Texture", ["paletteReceivedLightInputMode"] = "Texture" }),
            new StyleMaterialBindingData("endfield", "base-image", new Dictionary<string, int> { ["baseImage"] = 3, ["baseImageDetail"] = 1, ["baseImageShadow"] = 2 },
                StringValues: new Dictionary<string, string> { ["baseInputMode"] = "Texture", ["detailInputMode"] = "Texture", ["shadowInputMode"] = "Texture" }),
        ]);

        // Assert every rendered frame has valid lit foreground pixels.
        foreach (var (name, img) in new (string Name, byte[] Pixels)[]
        {
            ("srBody", srBody), ("srRamp", srRamp), ("srHair", srHair),
            ("wwBodyOff", wwBodyOff), ("wwBodyOn", wwBodyOn), ("wwHair", wwHair),
            ("efFull", efFull),
        })
        {
            double centerLuma = D3D12GpuHarness.ComputeRegionMeanLuma(img, Width, 40, 30, 88, 66);
            Assert.True(centerLuma > 10.0, $"Expected visible lit surface for '{name}', got mean luma {centerLuma:F2}.");
        }

        D3D12GpuHarness.AssertPixelsDiffer(srBody, srRamp, minMeanAbsDiff: 0.5);
        D3D12GpuHarness.AssertPixelsDiffer(wwBodyOff, wwBodyOn, minMeanAbsDiff: 0.3);
        D3D12GpuHarness.AssertPixelsDiffer(srBody, efFull, minMeanAbsDiff: 0.5);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_V2_Gpu03_StarRailFaceSdfReceivesCleanHairOnFaceShadowInModernV2()
    {
        var starRail = Assert.IsAssignableFrom<IModernV2RenderingStyleDefinition>(
            await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.star-rail", "star-rail"));

        // Uniform bright FaceSDF so face is fully lit by SDF, proving bangs shadow comes cleanly from Screen-Space Hair-on-Face Shadow!
        var flatSdf = new SceneTexture("face-sdf", 4, 4, RepeatRgba(16, 240, 240, 240, 240));
        SceneVertex[] vertices =
        [
            // Material 0: Face quad at z = 0
            new(new(-1.0f, -1.0f, 0.0f), -Vector3.UnitZ, new(0f, 1f)),
            new(new(-1.0f,  1.0f, 0.0f), -Vector3.UnitZ, new(0f, 0f)),
            new(new( 1.0f,  1.0f, 0.0f), -Vector3.UnitZ, new(1f, 0f)),
            new(new( 1.0f, -1.0f, 0.0f), -Vector3.UnitZ, new(1f, 1f)),
            // Material 1: Hair bangs strip slightly in front of upper face at z = -0.08, bottom edge at y = 0.0 (screen y = 48)
            new(new(-1.0f,  0.00f, -0.08f), -Vector3.UnitZ, new(0f, 1f)),
            new(new(-1.0f,  1.00f, -0.08f), -Vector3.UnitZ, new(0f, 0f)),
            new(new( 1.0f,  1.00f, -0.08f), -Vector3.UnitZ, new(1f, 0f)),
            new(new( 1.0f,  0.00f, -0.08f), -Vector3.UnitZ, new(1f, 1f)),
        ];
        uint[] indices = [0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7];
        SceneMaterial[] materials =
        [
            new("face", 0, 6, new Vector4(0.95f, 0.82f, 0.76f, 1f), new Vector3(0.2f), Vector3.Zero, 16f),
            new("hair_bangs", 6, 6, new Vector4(0.25f, 0.28f, 0.42f, 1f), new Vector3(0.15f), Vector3.Zero, 24f),
        ];

        Vector3 lightDir = Vector3.Normalize(new(0f, 0.85f, -0.52f)); // light from above-front casts bangs shadow downward onto face!
        var snapshot = new SceneSnapshot(
            vertices,
            indices,
            materials,
            textures: [flatSdf],
            camera: new SceneCamera(new(0f, 0f, -3.5f), Vector3.Zero, Vector3.UnitY, 2.2f, 0.1f, 20f),
            lightDirection: lightDir);

        var surface = new OriginalStyleScene(
            snapshot,
            [new OriginalStyleMaterialBinding(new(0.55f, 0.45f, 0.48f)), new OriginalStyleMaterialBinding(new(0.2f, 0.22f, 0.3f))],
            new(Vector3.One, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.LinearClamp));

        var objId = new Guid("c3333333-3333-3333-3333-333333333333");
        var faceSdfBinding = new StyleMaterialBindingData(
            "star-rail",
            "face-sdf",
            new Dictionary<string, int> { ["primary"] = 0 },
            new Dictionary<string, double> { ["transition"] = 1.0, ["offset"] = 1.0 },
            StringValues: new Dictionary<string, string> { ["encoding"] = "GrayRed" },
            BoneBinding: new StyleBoneAxisBinding(StyleBoneTrackingMode.FixedWorld, FixedWorldForward: -Vector3.UnitZ, FixedWorldRight: Vector3.UnitX));

        var faceCtx = new StyleDrawContext(
            ObjectId: objId,
            MaterialIndex: 0,
            MaterialName: "face",
            ResolvedRole: StyleMaterialRole.Face,
            Bindings: [faceSdfBinding],
            BaseDiffuseColor: materials[0].Diffuse,
            BaseSpecularColor: materials[0].Specular,
            BaseSpecularPower: materials[0].Shininess,
            BaseAmbientColor: materials[0].Ambient,
            BaseTextureIndex: -1,
            SphereTextureIndex: -1,
            SphereMode: 0,
            ToonTextureIndex: -1,
            SubTextureIndex: -1,
            IsTransparent: false,
            PrimaryLightDirection: lightDir,
            PrimaryLightColor: Vector3.One,
            CameraPosition: snapshot.Camera.Eye,
            StylizedShading: null,
            Treatment: null,
            FaceEyeDefaults: null,
            ResolvedTextures: [new StyleSceneTextureInfo(0, 0, flatSdf.Width, flatSdf.Height)],
            EvaluatedBone: null,
            StyleGlobalParameters: null);
        var hairCtx = faceCtx with { MaterialIndex = 1, MaterialName = "hair_bangs", ResolvedRole = StyleMaterialRole.Hair, Bindings = [] };
        var provider = D3D12V2StylePluginAdapter.CreateProvider(
            starRail,
            2,
            new Dictionary<int, StyleDrawContext> { [0] = faceCtx, [1] = hairCtx });

        using var session = new D3D12FrameSession();
        Assert.False(session.IsWarp);
        D3D12V2StylePluginAdapter.AttachToSession(session, provider);

        byte[] CaptureWithHairShadow(bool enableHairOnFaceShadow)
        {
            var opts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false)
            {
                PipelineMode = RenderPipelineMode.ModernV2,
                ModernV2 = ModernV2Options.Default with
                {
                    Shadow = ModernV2ShadowOptions.Default with
                    {
                        EnablePerCharacterShadow = false,
                        EnableSceneCsm = false,
                        EnableContactShadow = false,
                        EnableHairOnFaceShadow = enableHairOnFaceShadow,
                        HairOnFaceShadowStrength = 0.90f,
                        HairOnFaceShadowOffset = 0.16f,
                        HairOnFaceDepthThickness = 0.45f,
                    },
                },
            };
            var frameScene = new OriginalFrameScene(
                surface,
                options: opts,
                materials:
                [
                    new OriginalFrameMaterialFlags(true, true, true) { SemanticRole = MaterialSemanticRole.Face },
                    new OriginalFrameMaterialFlags(true, true, true) { SemanticRole = MaterialSemanticRole.Hair },
                ]);

            var rendered = session.Capture(frameScene, Width, Height);
            Assert.NotNull(session.ModernV2Statistics);
            Assert.True(session.ModernV2Statistics.Active);
            Assert.False(session.ModernV2Statistics.UsedV1Fallback);
            return rendered.Rgba;
        }

        byte[] withoutHairShadow = CaptureWithHairShadow(enableHairOnFaceShadow: false);
        byte[] withHairShadow = CaptureWithHairShadow(enableHairOnFaceShadow: true);

        // Right below the bangs strip edge (screen y = 48..51, within the 0.035 UV / ~3.3px bangs shadow offset),
        // the FaceSDF face MUST be noticeably darkened by clean Screen-Space Hair-on-Face shadow!
        double lumaOff = D3D12GpuHarness.ComputeRegionMeanLuma(withoutHairShadow, Width, 40, 48, 88, 51);
        double lumaOn = D3D12GpuHarness.ComputeRegionMeanLuma(withHairShadow, Width, 40, 48, 88, 51);
        Assert.True(lumaOn < lumaOff - 8.0,
            $"Expected StarRail V2 FaceSDF to receive clean Hair-on-Face shadow below bangs: on={lumaOn:F2} vs off={lumaOff:F2}.");
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_V2_Gpu04_BrightPastelDiffuseDoesNotBlowOutOrBloomUnderAllThreeV2Plugins()
    {
        var starRail = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.star-rail", "star-rail");
        var wuthering = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        var endfield = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.endfield", "endfield");

        var catalog = new D3D12ViewStyleCatalog([starRail, wuthering, endfield]);
        var presets = catalog.ToD3D12PresetCatalog();

        // Centered bright pastel pink quad on dark background under default MMD lighting (LightAmbient = 0.602 -> ~1.0 linear light):
        // verifies all 3 V2 plugins keep bright pastel cloth & hair vivid, unclipped, and strictly below the HDR Bloom threshold.
        SceneVertex[] vertices =
        [
            new(new(-0.55f, -0.45f, 0.0f), -Vector3.UnitZ, new(0f, 1f)),
            new(new(-0.55f,  0.45f, 0.0f), -Vector3.UnitZ, new(0f, 0f)),
            new(new( 0.55f,  0.45f, 0.0f), -Vector3.UnitZ, new(1f, 0f)),
            new(new( 0.55f, -0.45f, 0.0f), -Vector3.UnitZ, new(1f, 1f)),
        ];
        uint[] indices = [0, 1, 2, 0, 2, 3];
        Vector3 lightDir = Vector3.Normalize(new(0.05f, 0.15f, -0.98f));
        var objId = new Guid("c4444444-4444-4444-4444-444444444444");
        var bloomOn = new D3D12BloomOptions(Enabled: true, Threshold: 0.80f, SoftKnee: 0.50f, Intensity: 0.45f, Scatter: 0.65f);

        using var session = new D3D12FrameSession();
        Assert.False(session.IsWarp, $"Expected hardware D3D12 adapter, got WARP ('{session.AdapterName}').");

        foreach (var (matName, role) in new (string Name, MaterialSemanticRole Role)[]
        {
            ("pastel_cloth", MaterialSemanticRole.Body),
            ("pastel_hair", MaterialSemanticRole.Hair),
        })
        {
            SceneMaterial[] materials =
            [
                new(matName, 0, 6, new Vector4(0.94f, 0.80f, 0.88f, 1f), new Vector3(0.50f), new Vector3(0.35f), 24f),
            ];
            var snapshot = new SceneSnapshot(
                vertices,
                indices,
                materials,
                camera: new SceneCamera(new(0f, 0f, -3.5f), Vector3.Zero, Vector3.UnitY, 2.2f, 0.1f, 20f),
                lightDirection: lightDir);
            var surface = new OriginalStyleScene(
                snapshot,
                [new OriginalStyleMaterialBinding(new(0.62f, 0.54f, 0.60f))],
                new(new Vector3(0.602f), Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.LinearClamp));
            var v2Options = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false)
            {
                PipelineMode = RenderPipelineMode.ModernV2,
                ModernV2 = ModernV2Options.Default,
            };
            var frameScene = new OriginalFrameScene(
                surface,
                options: v2Options,
                materials: [new OriginalFrameMaterialFlags(true, true, true) { SemanticRole = role }]);

            foreach (string styleId in new[] { "star-rail", "wuthering-waves", "endfield" })
            {
                var resolved = D3D12ViewRenderingStyles.Resolve(
                    frameScene,
                    presets,
                    [new SceneRenderingStyleBinding(objId, new RenderingPresetReference(styleId), ModelRole.Character, 0, 1, Visible: true)],
                    styleCatalog: catalog);
                D3D12V2StylePluginAdapter.AttachToSession(session, resolved);

                byte[] imgNoBloom = session.Capture(resolved.Scene, Width, Height, surfaceStyles: resolved.SurfaceStyles, bloom: D3D12BloomOptions.Off).Rgba;
                byte[] imgBloom = session.Capture(resolved.Scene, Width, Height, surfaceStyles: resolved.SurfaceStyles, bloom: bloomOn).Rgba;

                var (meanR, meanG, meanB) = ComputeRegionMeanRgb(imgBloom, Width, 48, 36, 80, 60);
                double maxAllowedR = role == MaterialSemanticRole.Hair ? 252.0 : 246.0;
                Assert.True(meanR > 150.0 && meanR < maxAllowedR,
                    $"Expected vivid unclipped pastel red channel for '{styleId}/{matName}', got RGB=({meanR:F1},{meanG:F1},{meanB:F1}).");
                Assert.True(meanR - meanG >= 6.0,
                    $"Expected pastel pink hue preservation (not bleached white) for '{styleId}/{matName}', got RGB=({meanR:F1},{meanG:F1},{meanB:F1}).");

                double centerOff = D3D12GpuHarness.ComputeRegionMeanLuma(imgNoBloom, Width, 48, 36, 80, 60);
                double centerOn = D3D12GpuHarness.ComputeRegionMeanLuma(imgBloom, Width, 48, 36, 80, 60);
                double bgOff = D3D12GpuHarness.ComputeRegionMeanLuma(imgNoBloom, Width, 4, 4, 24, 92);
                double bgOn = D3D12GpuHarness.ComputeRegionMeanLuma(imgBloom, Width, 4, 4, 24, 92);

                Assert.True(Math.Abs(centerOn - centerOff) < 4.5,
                    $"Non-emissive pastel diffuse '{styleId}/{matName}' should not blow out under default HDR Bloom: center off={centerOff:F2}, on={centerOn:F2}.");
                Assert.True(bgOn - bgOff < 3.0,
                    $"Non-emissive pastel diffuse '{styleId}/{matName}' should not bleed bloom halo onto dark background: bg off={bgOff:F2}, on={bgOn:F2}.");
            }
        }
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_V2_Gpu05_ThreeStylesExhibitDistinctShadowDepthCoolClothAndWarmTerminator()
    {
        var starRail = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.star-rail", "star-rail");
        var wuthering = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        var endfield = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.endfield", "endfield");

        var catalog = new D3D12ViewStyleCatalog([starRail, wuthering, endfield]);
        var presets = catalog.ToD3D12PresetCatalog();
        var v2Options = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false)
        {
            PipelineMode = RenderPipelineMode.ModernV2,
            ModernV2 = ModernV2Options.Default,
        };

        // White/light-neutral body sphere lit from upper-right 3/4 (-X is screen-right in LookAt(0,0,-4.5 -> 0,0,0)):
        // screen-right is lit, center sweeps cleanly across the terminator, screen-left (x=30..44) is deep shadow (NdotL < -0.35).
        var baseScene = D3D12GpuHarness.CreateSphereScene(
            diffuse: new Vector4(0.92f, 0.92f, 0.92f, 1f),
            lightDirection: Vector3.Normalize(new Vector3(-0.88f, 0.20f, -0.43f)),
            options: v2Options,
            includeOutline: false);
        var surface = new OriginalStyleScene(
            baseScene.Surface.Snapshot,
            [new OriginalStyleMaterialBinding(new Vector3(0.70f, 0.72f, 0.78f))],
            new(new Vector3(0.602f), Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.LinearClamp));
        var scene = new OriginalFrameScene(
            surface,
            options: v2Options,
            materials: [new OriginalFrameMaterialFlags(true, true, true) { SemanticRole = MaterialSemanticRole.Cloth }]);
        var objId = new Guid("c5555555-5555-5555-5555-555555555555");

        using var session = new D3D12FrameSession();
        Assert.False(session.IsWarp);

        byte[] RenderStyle(string styleId)
        {
            var resolved = D3D12ViewRenderingStyles.Resolve(
                scene,
                presets,
                [new SceneRenderingStyleBinding(objId, new RenderingPresetReference(styleId), ModelRole.Character, 0, 1, Visible: true)],
                styleCatalog: catalog);
            D3D12V2StylePluginAdapter.AttachToSession(session, resolved);
            var frame = session.Capture(resolved.Scene, Width, Height, surfaceStyles: resolved.SurfaceStyles);
            Assert.NotNull(session.ModernV2Statistics);
            Assert.True(session.ModernV2Statistics.Active);
            Assert.False(session.ModernV2Statistics.UsedV1Fallback);
            return frame.Rgba;
        }

        byte[] mmdImg = RenderStyle("mmd");
        byte[] srImg = RenderStyle("star-rail");
        byte[] wwImg = RenderStyle("wuthering-waves");
        byte[] efImg = RenderStyle("endfield");

        // Strong pairwise differentiation across all 4 styles (no washed-out sameness).
        D3D12GpuHarness.AssertPixelsDiffer(mmdImg, srImg, minMeanAbsDiff: 1.5);
        D3D12GpuHarness.AssertPixelsDiffer(mmdImg, wwImg, minMeanAbsDiff: 1.5);
        D3D12GpuHarness.AssertPixelsDiffer(mmdImg, efImg, minMeanAbsDiff: 1.0);
        D3D12GpuHarness.AssertPixelsDiffer(srImg, wwImg, minMeanAbsDiff: 1.5);
        D3D12GpuHarness.AssertPixelsDiffer(srImg, efImg, minMeanAbsDiff: 3.0);
        D3D12GpuHarness.AssertPixelsDiffer(wwImg, efImg, minMeanAbsDiff: 2.0);

        // Screen-left shadow region of sphere (x = 30..44, y = 40..56):
        // Endfield airy high-key shadow must be dramatically brighter than StarRail cool deep shadow & WutheringWaves shadow.
        var (srShR, srShG, srShB) = ComputeRegionMeanRgb(srImg, Width, 30, 40, 44, 56);
        var (wwShR, wwShG, wwShB) = ComputeRegionMeanRgb(wwImg, Width, 30, 40, 44, 56);
        var (efShR, efShG, efShB) = ComputeRegionMeanRgb(efImg, Width, 30, 40, 44, 56);
        double srShLuma = 0.2126 * srShR + 0.7152 * srShG + 0.0722 * srShB;
        double wwShLuma = 0.2126 * wwShR + 0.7152 * wwShG + 0.0722 * wwShB;
        double efShLuma = 0.2126 * efShR + 0.7152 * efShG + 0.0722 * efShB;

        Assert.True(efShLuma > srShLuma + 22.0,
            $"Expected Endfield airy shadow >> StarRail deep shadow: Endfield={efShLuma:F1}, StarRail={srShLuma:F1}.");
        Assert.True(efShLuma > wwShLuma + 14.0,
            $"Expected Endfield airy shadow > WutheringWaves shadow: Endfield={efShLuma:F1}, Wuthering={wwShLuma:F1}.");
        Assert.True(srShB > srShR + 5.0,
            $"Expected StarRail cloth shadow cool blue-violet shift (B > R + 5): RGB=({srShR:F1},{srShG:F1},{srShB:F1}).");

        // WutheringWaves signature warm golden-amber terminator band near center transition (scan x = 44..74, y = 42..54):
        // At least one column along the terminator must exhibit strong warm golden hue (R - B >= 10).
        double maxWwWarmShift = double.MinValue;
        for (int x = 44; x <= 74; x += 2)
        {
            var (r, _, b) = ComputeRegionMeanRgb(wwImg, Width, x, 42, x + 2, 54);
            maxWwWarmShift = Math.Max(maxWwWarmShift, r - b);
        }
        Assert.True(maxWwWarmShift >= 10.0,
            $"Expected WutheringWaves signature golden-amber terminator band (max R-B >= 10), got {maxWwWarmShift:F1}.");
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_V2_Gpu06_FaceAndEyeOmitPcsmAndKeepEyeFreeOfHairShadowAcrossAllThreePlugins()
    {
        var starRail = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.star-rail", "star-rail");
        var wuthering = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        var endfield = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.endfield", "endfield");

        var catalog = new D3D12ViewStyleCatalog([starRail, wuthering, endfield]);
        var presets = catalog.ToD3D12PresetCatalog();

        // Geometry matches T1_V2_Gpu03: Material 0 is a front-facing quad at z=0 (tested as Face and as Eye);
        // Material 1 is a hair bangs strip at z=-0.08 covering y=[0, 1] so upper-front light casts both
        // a 3D PCSM shadow and a screen-space hair-on-face shadow right below y=0 (screen y=48..51).
        SceneVertex[] vertices =
        [
            new(new(-1.0f, -1.0f, 0.0f), -Vector3.UnitZ, new(0f, 1f)),
            new(new(-1.0f,  1.0f, 0.0f), -Vector3.UnitZ, new(0f, 0f)),
            new(new( 1.0f,  1.0f, 0.0f), -Vector3.UnitZ, new(1f, 0f)),
            new(new( 1.0f, -1.0f, 0.0f), -Vector3.UnitZ, new(1f, 1f)),
            new(new(-1.0f,  0.00f, -0.08f), -Vector3.UnitZ, new(0f, 1f)),
            new(new(-1.0f,  1.00f, -0.08f), -Vector3.UnitZ, new(0f, 0f)),
            new(new( 1.0f,  1.00f, -0.08f), -Vector3.UnitZ, new(1f, 0f)),
            new(new( 1.0f,  0.00f, -0.08f), -Vector3.UnitZ, new(1f, 1f)),
        ];
        uint[] indices = [0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7];
        Vector3 lightDir = Vector3.Normalize(new(0f, 0.85f, -0.52f));
        var objId = new Guid("c6666666-6666-6666-6666-666666666666");

        using var session = new D3D12FrameSession();
        Assert.False(session.IsWarp, $"Expected hardware D3D12 adapter, got WARP ('{session.AdapterName}').");

        byte[] CaptureRole(string styleId, MaterialSemanticRole targetRole, bool enablePcsm, bool enableHairOnFace)
        {
            string matName = targetRole == MaterialSemanticRole.Face ? "face_skin" : "eye_sclera";
            SceneMaterial[] materials =
            [
                new(matName, 0, 6, new Vector4(0.95f, 0.84f, 0.78f, 1f), new Vector3(0.20f), new Vector3(0.30f), 16f),
                new("hair_bangs", 6, 6, new Vector4(0.25f, 0.28f, 0.42f, 1f), new Vector3(0.15f), new Vector3(0.15f), 24f),
            ];
            var snapshot = new SceneSnapshot(
                vertices,
                indices,
                materials,
                camera: new SceneCamera(new(0f, 0f, -3.5f), Vector3.Zero, Vector3.UnitY, 2.2f, 0.1f, 20f),
                lightDirection: lightDir);
            var surface = new OriginalStyleScene(
                snapshot,
                [new OriginalStyleMaterialBinding(new(0.62f, 0.50f, 0.48f)), new OriginalStyleMaterialBinding(new(0.20f, 0.22f, 0.30f))],
                new(new Vector3(0.602f), Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.LinearClamp));
            var opts = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false)
            {
                PipelineMode = RenderPipelineMode.ModernV2,
                ModernV2 = ModernV2Options.Default with
                {
                    Shadow = ModernV2ShadowOptions.Default with
                    {
                        EnablePerCharacterShadow = enablePcsm,
                        EnableSceneCsm = false,
                        EnableContactShadow = false,
                        EnableHairOnFaceShadow = enableHairOnFace,
                        HairOnFaceShadowStrength = 0.90f,
                        HairOnFaceShadowOffset = 0.16f,
                        HairOnFaceDepthThickness = 0.45f,
                    },
                },
            };
            var frameScene = new OriginalFrameScene(
                surface,
                options: opts,
                materials:
                [
                    new OriginalFrameMaterialFlags(true, true, true) { SemanticRole = targetRole },
                    new OriginalFrameMaterialFlags(true, true, true) { SemanticRole = MaterialSemanticRole.Hair },
                ]);
            var resolved = D3D12ViewRenderingStyles.Resolve(
                frameScene,
                presets,
                [new SceneRenderingStyleBinding(objId, new RenderingPresetReference(styleId), ModelRole.Character, 0, 2, Visible: true)],
                styleCatalog: catalog);
            D3D12V2StylePluginAdapter.AttachToSession(session, resolved);
            var rendered = session.Capture(resolved.Scene, Width, Height, surfaceStyles: resolved.SurfaceStyles);
            Assert.NotNull(session.ModernV2Statistics);
            Assert.True(session.ModernV2Statistics.Active);
            Assert.False(session.ModernV2Statistics.UsedV1Fallback);
            return rendered.Rgba;
        }

        foreach (string styleId in new[] { "star-rail", "wuthering-waves", "endfield" })
        {
            byte[] faceBase = CaptureRole(styleId, MaterialSemanticRole.Face, enablePcsm: false, enableHairOnFace: false);
            byte[] facePcsmOnly = CaptureRole(styleId, MaterialSemanticRole.Face, enablePcsm: true, enableHairOnFace: false);
            byte[] facePcsmAndHair = CaptureRole(styleId, MaterialSemanticRole.Face, enablePcsm: true, enableHairOnFace: true);

            double faceBaseLuma = D3D12GpuHarness.ComputeRegionMeanLuma(faceBase, Width, 40, 48, 88, 51);
            double facePcsmLuma = D3D12GpuHarness.ComputeRegionMeanLuma(facePcsmOnly, Width, 40, 48, 88, 51);
            double faceHairLuma = D3D12GpuHarness.ComputeRegionMeanLuma(facePcsmAndHair, Width, 40, 48, 88, 51);

            Assert.True(Math.Abs(facePcsmLuma - faceBaseLuma) < 2.0,
                $"Style '{styleId}' Face must omit 3D PCSM self-shadowing: pcsmOn={facePcsmLuma:F2} vs base={faceBaseLuma:F2}.");
            Assert.True(faceHairLuma < faceBaseLuma - 5.0,
                $"Style '{styleId}' Face must still receive clean warm Hair-on-Face shadow below bangs: hairOn={faceHairLuma:F2} vs base={faceBaseLuma:F2}.");

            byte[] eyeBase = CaptureRole(styleId, MaterialSemanticRole.Eye, enablePcsm: false, enableHairOnFace: false);
            byte[] eyePcsmAndHair = CaptureRole(styleId, MaterialSemanticRole.Eye, enablePcsm: true, enableHairOnFace: true);

            double eyeBaseLuma = D3D12GpuHarness.ComputeRegionMeanLuma(eyeBase, Width, 40, 48, 88, 51);
            double eyeAllOnLuma = D3D12GpuHarness.ComputeRegionMeanLuma(eyePcsmAndHair, Width, 40, 48, 88, 51);

            Assert.True(Math.Abs(eyeAllOnLuma - eyeBaseLuma) < 2.0,
                $"Style '{styleId}' Eye must stay completely free of PCSM and Hair-on-Face shadow: on={eyeAllOnLuma:F2} vs base={eyeBaseLuma:F2}.");
            Assert.True(eyeAllOnLuma > 160.0,
                $"Style '{styleId}' Eye must stay clean and luminous under front-overhead light: luma={eyeAllOnLuma:F2}.");
        }
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T1_V2_Gpu07_MintHairDarkHatAndWhiteClothPreserveHueAndLuminanceAcrossAllThreePlugins()
    {
        var starRail = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.star-rail", "star-rail");
        var wuthering = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        var endfield = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.endfield", "endfield");

        var catalog = new D3D12ViewStyleCatalog([starRail, wuthering, endfield]);
        var presets = catalog.ToD3D12PresetCatalog();
        var v2Options = new OriginalFrameOptions(OriginalAlphaBlendMode.Normal, true, false)
        {
            PipelineMode = RenderPipelineMode.ModernV2,
            ModernV2 = ModernV2Options.Default,
        };

        // Cool-tinted studio primary light and cool-lavender PMX toon shadow matching real anime character assets.
        var studioLight = new Vector3(0.68f, 0.68f, 0.72f);
        var coolToonShadow = new Vector3(185f / 255f, 182f / 255f, 213f / 255f);
        var objId = new Guid("c7777777-7777-7777-7777-777777777777");

        SceneVertex[] quadVertices =
        [
            new(new(-0.85f, -0.75f, 0.0f), -Vector3.UnitZ, new(0f, 1f)),
            new(new(-0.85f,  0.75f, 0.0f), -Vector3.UnitZ, new(0f, 0f)),
            new(new( 0.85f,  0.75f, 0.0f), -Vector3.UnitZ, new(1f, 0f)),
            new(new( 0.85f, -0.75f, 0.0f), -Vector3.UnitZ, new(1f, 1f)),
        ];
        uint[] quadIndices = [0, 1, 2, 0, 2, 3];
        Vector3 litLightDir = Vector3.Normalize(new(0.05f, 0.15f, -0.98f));
        Vector3 shadowLightDir = Vector3.Normalize(new(0.05f, 0.15f, 0.98f));

        using var session = new D3D12FrameSession();
        Assert.False(session.IsWarp, $"Expected hardware D3D12 adapter, got WARP ('{session.AdapterName}').");

        byte[] RenderQuad(string styleId, string matName, MaterialSemanticRole role, Vector4 diffuse, Vector3 lightDir)
        {
            SceneMaterial[] materials =
            [
                new(matName, 0, 6, diffuse, Vector3.Zero, new Vector3(0.75f), 16f),
            ];
            var snapshot = new SceneSnapshot(
                quadVertices,
                quadIndices,
                materials,
                camera: new SceneCamera(new(0f, 0f, -3.5f), Vector3.Zero, Vector3.UnitY, 2.2f, 0.1f, 20f),
                lightDirection: lightDir);
            var surface = new OriginalStyleScene(
                snapshot,
                [new OriginalStyleMaterialBinding(coolToonShadow)],
                new(studioLight, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.LinearClamp));
            var frameScene = new OriginalFrameScene(
                surface,
                options: v2Options,
                materials: [new OriginalFrameMaterialFlags(true, true, true) { SemanticRole = role }]);
            var resolved = D3D12ViewRenderingStyles.Resolve(
                frameScene,
                presets,
                [new SceneRenderingStyleBinding(objId, new RenderingPresetReference(styleId), ModelRole.Character, 0, 1, Visible: true)],
                styleCatalog: catalog);
            D3D12V2StylePluginAdapter.AttachToSession(session, resolved);
            var frame = session.Capture(resolved.Scene, Width, Height, surfaceStyles: resolved.SurfaceStyles);
            Assert.NotNull(session.ModernV2Statistics);
            Assert.True(session.ModernV2Statistics.Active);
            Assert.False(session.ModernV2Statistics.UsedV1Fallback);
            return frame.Rgba;
        }

        // 1. Mint-green hair (shadow & lit), dark blue hat (shadow), and white cloth (shadow) across all 3 plugins.
        var mintHairDiffuse = new Vector4(167f / 255f, 203f / 255f, 183f / 255f, 1f);
        var darkHatDiffuse = new Vector4(80f / 255f, 100f / 255f, 125f / 255f, 1f);
        var whiteClothDiffuse = new Vector4(0.92f, 0.92f, 0.92f, 1f);

        foreach (string styleId in new[] { "star-rail", "wuthering-waves", "endfield" })
        {
            byte[] mintShadow = RenderQuad(styleId, "mint_hair", MaterialSemanticRole.Hair, mintHairDiffuse, shadowLightDir);
            byte[] mintLit = RenderQuad(styleId, "mint_hair", MaterialSemanticRole.Hair, mintHairDiffuse, litLightDir);
            var (shR, shG, shB) = ComputeRegionMeanRgb(mintShadow, Width, 44, 32, 84, 64);
            var (ltR, ltG, ltB) = ComputeRegionMeanRgb(mintLit, Width, 44, 32, 84, 64);

            Assert.True(shG >= 110.0,
                $"Style '{styleId}' mint hair shadow must not crush dark (G >= 110): RGB=({shR:F1},{shG:F1},{shB:F1}).");
            Assert.True(shG >= shB - 6.0,
                $"Style '{styleId}' mint hair shadow must retain mint-green hue (G >= B - 6): RGB=({shR:F1},{shG:F1},{shB:F1}).");
            Assert.True(ltG >= 170.0 && ltG > ltB + 5.0,
                $"Style '{styleId}' lit mint hair must stay bright mint green: RGB=({ltR:F1},{ltG:F1},{ltB:F1}).");

            byte[] hatShadow = RenderQuad(styleId, "dark_hat", MaterialSemanticRole.Cloth, darkHatDiffuse, shadowLightDir);
            double hatLuma = D3D12GpuHarness.ComputeRegionMeanLuma(hatShadow, Width, 44, 32, 84, 64);
            Assert.True(hatLuma > 30.0,
                $"Style '{styleId}' dark blue hat in shadow must not crush near black (luma > 30): luma={hatLuma:F1}.");

            byte[] whiteShadow = RenderQuad(styleId, "white_cloth", MaterialSemanticRole.Cloth, whiteClothDiffuse, shadowLightDir);
            var (wR, wG, wB) = ComputeRegionMeanRgb(whiteShadow, Width, 44, 32, 84, 64);
            double rOverB = wR / Math.Max(wB, 1.0);
            Assert.True(rOverB >= 0.60,
                $"Style '{styleId}' white cloth in shadow must not collapse into deep cobalt (R/B >= 0.60): RGB=({wR:F1},{wG:F1},{wB:F1}), R/B={rOverB:F2}.");
        }

        // 2. Verify all 3 styles remain unmistakably distinct on a 3/4-lit cloth sphere even after shadow-crush calibration.
        var baseSphere = D3D12GpuHarness.CreateSphereScene(
            diffuse: whiteClothDiffuse,
            lightDirection: Vector3.Normalize(new Vector3(-0.88f, 0.20f, -0.43f)),
            options: v2Options,
            includeOutline: false);
        var sphereSurface = new OriginalStyleScene(
            baseSphere.Surface.Snapshot,
            [new OriginalStyleMaterialBinding(coolToonShadow)],
            new(studioLight, Vector3.Zero, Matrix4x4.Identity, OriginalTextureSampling.LinearClamp));
        var sphereScene = new OriginalFrameScene(
            sphereSurface,
            options: v2Options,
            materials: [new OriginalFrameMaterialFlags(true, true, true) { SemanticRole = MaterialSemanticRole.Cloth }]);

        byte[] RenderSphere(string styleId)
        {
            var resolved = D3D12ViewRenderingStyles.Resolve(
                sphereScene,
                presets,
                [new SceneRenderingStyleBinding(objId, new RenderingPresetReference(styleId), ModelRole.Character, 0, 1, Visible: true)],
                styleCatalog: catalog);
            D3D12V2StylePluginAdapter.AttachToSession(session, resolved);
            return session.Capture(resolved.Scene, Width, Height, surfaceStyles: resolved.SurfaceStyles).Rgba;
        }

        byte[] srSphere = RenderSphere("star-rail");
        byte[] wwSphere = RenderSphere("wuthering-waves");
        byte[] efSphere = RenderSphere("endfield");

        D3D12GpuHarness.AssertPixelsDiffer(srSphere, wwSphere, minMeanAbsDiff: 1.5);
        D3D12GpuHarness.AssertPixelsDiffer(srSphere, efSphere, minMeanAbsDiff: 1.5);
        D3D12GpuHarness.AssertPixelsDiffer(wwSphere, efSphere, minMeanAbsDiff: 1.5);
    }

    private static (double R, double G, double B) ComputeRegionMeanRgb(byte[] rgba, int width, int x0, int y0, int x1, int y1)
    {
        double r = 0, g = 0, b = 0;
        int count = 0;
        for (int y = y0; y < y1; y++)
        {
            for (int x = x0; x < x1; x++)
            {
                int o = (y * width + x) * 4;
                r += rgba[o];
                g += rgba[o + 1];
                b += rgba[o + 2];
                count++;
            }
        }
        return count == 0 ? (0, 0, 0) : (r / count, g / count, b / count);
    }

    private static byte[] RepeatRgba(int pixels, byte r, byte g, byte b, byte a)
    {
        var data = new byte[pixels * 4];
        for (int i = 0; i < pixels; i++)
        {
            int o = i * 4;
            data[o] = r;
            data[o + 1] = g;
            data[o + 2] = b;
            data[o + 3] = a;
        }
        return data;
    }
}
