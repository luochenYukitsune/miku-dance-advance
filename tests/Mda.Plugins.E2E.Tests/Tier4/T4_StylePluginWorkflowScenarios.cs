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
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Xunit;
using SceneSnapshot = Yukiori.Core.SceneSnapshot;

namespace Mda.Plugins.E2E.Tests.Tier4;

[Trait("Tier", "Tier4")]
[Trait("Category", "Gpu")]
[Collection(E2EGpuCollection.Name)]
public sealed class T4_StylePluginWorkflowScenarios
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const int Width = 128;
    private const int Height = 96;

    [Fact, Trait("Category", "Gpu")]
    public async Task T4_S1_LegacyGenshinProjectMigrationToWutheringWavesLookDevWorkflow()
    {
        using var scope = new E2ETempScope();
        string pluginsRoot = T1_F16_StylePluginUiAndPmaCompatTests.CopyBundledPlugins(scope);

        // 1) Historical restore check for mda-four-style-aux-v1 "genshin" manifest + v12 decode.
        var srcTex = new SceneTexture("albedo", 2, 2, [200, 180, 160, 255, 200, 180, 160, 255, 200, 180, 160, 255, 200, 180, 160, 255]);
        var lm = new SceneTexture("GENERATED/mda-four-style-aux-v1/lightmap", 16, 16, new byte[16 * 16 * 4]);
        var mc = new SceneTexture("GENERATED/mda-four-style-aux-v1/matcap", 16, 16, new byte[16 * 16 * 4]);
        var histSnap = new SceneSnapshot(
            [new(new(-1, -1, 0), -Vector3.UnitZ, Vector2.Zero), new(new(0, 1, 0), -Vector3.UnitZ, Vector2.One), new(new(1, -1, 0), -Vector3.UnitZ, Vector2.UnitX)],
            [0, 1, 2],
            [new("body", 0, 3, Vector4.One, Vector3.Zero, Vector3.Zero, 1f, DiffuseTexture: 0)],
            [srcTex, lm, mc]);
        var histRest = new OriginalFrameScene(new OriginalStyleScene(histSnap, [new(Vector3.One)]));
        var histLayout = D3D12MaterialBindingLayout.Capture(histRest);
        var g1 = histLayout.CaptureTexture(1);
        var g2 = histLayout.CaptureTexture(2);
        var histProfile = new D3D12MaterialBindingProfile(
            "hist-genshin", "Historical", histLayout.Fingerprint,
            [new(0, D3D12CharacterMaterialRole.Body,
                pluginBindings: [new StyleMaterialBindingData("genshin", "metallic", new Dictionary<string, int> { ["lightmap"] = 1, ["matcap"] = 2 })],
                textureGuards: [g1, g2])],
            histLayout.Version, pipelineId: "genshin");
        var histManifest = new JsonObject
        {
            ["schemaVersion"] = 2,
            ["generatorRevision"] = D3D12GeneratedStyleMaterialPreparation.GeneratorRevision,
            ["isGenerated"] = true,
            ["pipelineId"] = "genshin",
            ["profileStableId"] = "hist-genshin",
            ["firstGeneratedOrdinal"] = 1,
            ["materials"] = new JsonArray(new JsonObject
            {
                ["localMaterialIndex"] = 0,
                ["sourceOrdinal"] = 0,
                ["sourceRgbaSha256"] = Convert.ToHexString(SHA256.HashData(srcTex.Rgba)),
                ["sourceWidth"] = 2,
                ["sourceHeight"] = 2,
                ["options"] = new JsonObject { ["kind"] = (int)D3D12GeneratedPmxSurfaceKind.Coated, ["mapSize"] = 16, ["heightFromLuminanceStrength"] = 0.0 },
                ["outputs"] = new JsonArray(
                    new JsonObject { ["name"] = "lightmap", ["guard"] = new JsonObject { ["sourceSceneTextureOrdinal"] = 1, ["width"] = 16, ["height"] = 16, ["kind"] = (int)g1.Kind, ["rgbaSha256"] = g1.RgbaSha256 }, ["userEdited"] = false },
                    new JsonObject { ["name"] = "matcap", ["guard"] = new JsonObject { ["sourceSceneTextureOrdinal"] = 2, ["width"] = 16, ["height"] = 16, ["kind"] = (int)g2.Kind, ["rgbaSha256"] = g2.RgbaSha256 }, ["userEdited"] = false })
            })
        };
        Assert.Equal("genshin", D3D12GeneratedStyleMaterialPreparation.Restore(histRest, histProfile, Encoding.UTF8.GetBytes(histManifest.ToJsonString())).PipelineId);

        // 2) Save a legacy Genshin .pma, open in EditorWindow, verify graceful fallback, then migrate to WutheringWaves.
        string legacyPma = scope.FilePath("t4s1/legacy.pma");
        string migratedPma = scope.FilePath("t4s1/migrated.pma");
        string compatPmc = scope.FilePath("t4s1/compat.pmc");
        string finalPma = scope.FilePath("t4s1/final.pma");
        Directory.CreateDirectory(Path.GetDirectoryName(legacyPma)!);

        using (var src = SyntheticAssetBuilders.CreateSceneProjectSession(scope.Subdir("src"), out _, out _, cancellationToken: Token))
        {
            src.SetDefaultRenderingStyle(new RenderingPresetReference("genshin"), Token);
            PmaProjectStore.Save(legacyPma, src, cancellationToken: Token);
        }

        byte[] fallbackRender = [];
        byte[] wwMigratedRender = [];
        Guid actorId = Guid.Empty;
        D3D12ViewStyleCatalog? activeCatalog = null;

        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor(show: true, recoveryDirectory: scope.Subdir("Editor"));
                var workspace = shell.Workspace;
                await using var svc = T1_F16_StylePluginUiAndPmaCompatTests.CreateBundledPluginService(pluginsRoot, scope, workspace);
                window.AttachPlugins(svc);
                try
                {
                    await svc.InitializeAsync(Token);
                    activeCatalog = svc.CurrentStyleCatalog;
                    workspace.Open(legacyPma, Token);
                    shell.ShowInspectorPage(EditorInspectorPage.Style);
                    shell.RefreshInspectorPages();
                    HeadlessUiHarness.PumpUi();

                    Assert.NotEqual(EditorActivityState.Failed, shell.ActivityState);
                    Assert.True(shell.StyleInspector.HasMissingStyle);
                    Assert.Equal("genshin", shell.StyleInspector.MissingStyleId);
                    var renderBinding = workspace.CaptureRenderBinding();
                    Assert.NotSame(workspace.RenderEngine.EmptyBinding, renderBinding);

                    fallbackRender = await CaptureWorkspaceRenderAsync(workspace, Width, Height, Token);

                    // Artist switches to WutheringWaves and edits global sliders + imports profile.
                    workspace.SetDefaultRenderingStyle(new RenderingPresetReference("wuthering-waves"));
                    workspace.SetGuessMaterialRoles(true);
                    shell.RefreshInspectorPages();
                    HeadlessUiHarness.PumpUi();
                    Assert.False(shell.StyleInspector.HasMissingStyle);

                    shell.StyleInspector.UpdateStyleGlobalParameters(new StyleMaterialBindingData(
                        "wuthering-waves", "global",
                        NumberValues: new Dictionary<string, double> { ["warmStrength"] = 0.95, ["brightness"] = 1.45 },
                        VectorValues: new Dictionary<string, float[]> { ["shadowTint"] = [0.7f, 0.75f, 1.0f] }));

                    actorId = workspace.Session!.Objects[0].Id;
                    var vm = new EditorModelPropertiesViewModel(workspace, actorId);
                    var layout = D3D12MaterialBindingLayout.Capture(workspace.Session.Objects[0].Source);
                    var wwProfile = new D3D12MaterialBindingProfile(
                        "t4s1-ww-face", "WW Face Alpha", layout.Fingerprint,
                        [
                            new(0, D3D12CharacterMaterialRole.Face,
                                pluginBindings:
                                [
                                    new StyleMaterialBindingData(
                                        "wuthering-waves", "face-sdf",
                                        new Dictionary<string, int> { ["primary"] = 0 },
                                        new Dictionary<string, double> { ["transition"] = 0.05, ["offset"] = 0.5 },
                                        StringValues: new Dictionary<string, string> { ["encoding"] = "Alpha" },
                                        BoneBinding: new StyleBoneAxisBinding(StyleBoneTrackingMode.FixedWorld, FixedWorldForward: Vector3.UnitZ, FixedWorldRight: Vector3.UnitX))
                                ],
                                textureGuards: [layout.CaptureTexture(0)])
                        ],
                        layout.Version, pipelineId: "wuthering-waves", guessMaterialRoles: true);
                    vm.ImportProfile(D3D12MaterialBindingProfileJson.Encode(wwProfile));
                    Assert.True(vm.TryCreate(out var draft), vm.ValidationMessage);
                    Assert.NotNull(draft);
                    workspace.ApplyModelProperties(draft!);

                    wwMigratedRender = await CaptureWorkspaceRenderAsync(workspace, Width, Height, Token);

                    workspace.Save(migratedPma, Token);
                    return true;
                }
                finally
                {
                    await window.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window);
                }
            }, Token).WaitAsync(TimeSpan.FromSeconds(45), Token);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }

        Assert.Equal(fallbackRender.Length, wwMigratedRender.Length);
        byte bgR0 = fallbackRender[0], bgG0 = fallbackRender[1], bgB0 = fallbackRender[2];
        byte bgR1 = wwMigratedRender[0], bgG1 = wwMigratedRender[1], bgB1 = wwMigratedRender[2];
        long fgDiffSum = 0;
        int fgCount = 0;
        for (int i = 0; i < fallbackRender.Length; i += 4)
        {
            bool isFg = (Math.Abs(fallbackRender[i] - bgR0) + Math.Abs(fallbackRender[i + 1] - bgG0) + Math.Abs(fallbackRender[i + 2] - bgB0) > 3)
                || (Math.Abs(wwMigratedRender[i] - bgR1) + Math.Abs(wwMigratedRender[i + 1] - bgG1) + Math.Abs(wwMigratedRender[i + 2] - bgB1) > 3);
            if (!isFg)
                continue;
            fgDiffSum += Math.Abs(fallbackRender[i] - wwMigratedRender[i])
                + Math.Abs(fallbackRender[i + 1] - wwMigratedRender[i + 1])
                + Math.Abs(fallbackRender[i + 2] - wwMigratedRender[i + 2]);
            fgCount++;
        }
        Assert.True(fgCount >= 20, $"Expected at least 20 foreground mesh pixels in 128x96 offline render, got {fgCount}.");
        double fgMeanDiff = fgDiffSum / (3.0 * fgCount);
        Assert.True(fgMeanDiff >= 5.0, $"Expected foreground WutheringWaves render to differ clearly from fallback render (fgPixels={fgCount}, fgMeanAbsDiff={fgMeanDiff:F2}).");

        PmaProjectStore.ConvertPackage(migratedPma, compatPmc, scope.Subdir("to-pmc"), Token);
        PmaProjectStore.ConvertPackage(compatPmc, finalPma, scope.Subdir("to-pma"), Token);

        using var reopened = new EditorProjectWorkspace();
        reopened.PackageCacheDirectory = scope.Subdir("reopen-cache");
        reopened.PhysicsProviderFactory = static () => new NoPhysicsProvider();
        await using var svcReopen = T1_F16_StylePluginUiAndPmaCompatTests.CreateBundledPluginService(pluginsRoot, scope, reopened);
        await svcReopen.InitializeAsync(Token);
        reopened.AttachPluginService(svcReopen);
        try
        {
            reopened.Open(finalPma, Token);
            Assert.Equal("wuthering-waves", reopened.Session!.RenderingStyles.DefaultStyle.StableId);
            Assert.Equal(1.45, reopened.StyleGlobalParameters["wuthering-waves"].NumberValues!["brightness"], 3);
            Assert.Equal(0.95, reopened.StyleGlobalParameters["wuthering-waves"].NumberValues!["warmStrength"], 3);
            Assert.True(reopened.MaterialBindings.TryGetValue(actorId, out var reopenedProfile));
            var reopenedRow = Assert.Single(reopenedProfile!.Materials, static r => r.LocalMaterialIndex == 0);
            var reopenedFace = Assert.Single(reopenedRow.PluginBindings, static b => b.StyleId == "wuthering-waves" && b.ModeId == "face-sdf");
            Assert.Equal("Alpha", reopenedFace.StringValues?["encoding"]);
        }
        finally
        {
            reopened.AttachPluginService(null);
        }
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T4_S2_MultiMaterialCharacterPmxLookDevAcrossWutheringWavesAndEndfield()
    {
        var sr = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.star-rail", "star-rail");
        var ww = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.wuthering-waves", "wuthering-waves");
        var ef = await T1_F16_StylePluginContractsAndCompatTests.LoadBundledStyleAsync("mda.style.endfield", "endfield");
        var catalog = new D3D12ViewStyleCatalog([sr, ww, ef]);

        var scene = D3D12GpuHarness.CreateMultiRoleCharacterScene(includeOutline: true, includeSelfShadow: true);
        var objId = new Guid("11111111-1111-1111-1111-111111111111");
        D3D12ViewCharacterMaterial[] charMats =
        [
            new(objId, 0, D3D12CharacterMaterialRole.Face, true),
            new(objId, 1, D3D12CharacterMaterialRole.Hair, true),
            new(objId, 2, D3D12CharacterMaterialRole.Body, true),
            new(objId, 3, D3D12CharacterMaterialRole.Eye, true)
        ];

        byte[] mmdPx = await CaptureAsync(scene, "mmd", catalog, charMats);
        byte[] srPx1 = await CaptureAsync(scene, "star-rail", catalog, charMats);
        byte[] srPx2 = await CaptureAsync(scene, "star-rail", catalog, charMats);
        byte[] wwPx = await CaptureAsync(scene, "wuthering-waves", catalog, charMats);
        byte[] efPx = await CaptureAsync(scene, "endfield", catalog, charMats);

        D3D12GpuHarness.AssertPixelsMatch(srPx1, srPx2, maxChannelTolerance: 0);
        D3D12GpuHarness.AssertPixelsDiffer(mmdPx, srPx1, minMeanAbsDiff: 0.5);
        D3D12GpuHarness.AssertPixelsDiffer(srPx1, wwPx, minMeanAbsDiff: 0.5);
        D3D12GpuHarness.AssertPixelsDiffer(wwPx, efPx, minMeanAbsDiff: 0.5);
        D3D12GpuHarness.AssertPixelsDiffer(srPx1, efPx, minMeanAbsDiff: 0.5);

        // Verify Endfield bright clear Body tone vs WutheringWaves, and backface darkening on Hair sub-quads.
        var bodyPt = ProjectPoint(scene, new Vector3(0.5f, -0.5f, 0f));
        var hairFrontPt = ProjectPoint(scene, new Vector3(-0.5f, 0.675f, 0f));
        var hairBackPt = ProjectPoint(scene, new Vector3(-0.5f, 0.225f, 0f));

        Assert.True(PixelLuma(efPx, bodyPt.X, bodyPt.Y) > PixelLuma(wwPx, bodyPt.X, bodyPt.Y),
            "Expected Endfield bright clear Body tone > WutheringWaves.");
        Assert.True(PixelLinearLuma(wwPx, hairBackPt.X, hairBackPt.Y) < PixelLinearLuma(wwPx, hairFrontPt.X, hairFrontPt.Y) * 0.90,
            "Expected WutheringWaves backface darkening on Hair.");
        Assert.True(PixelLinearLuma(efPx, hairBackPt.X, hairBackPt.Y) < PixelLinearLuma(efPx, hairFrontPt.X, hairFrontPt.Y) * 0.90,
            "Expected Endfield backface darkening on Hair.");

        // Coupled hair+matcap Endfield binding with MaterialName=null, GuessMaterialRoles=false classifies as Hair and renders cleanly.
        var tex0 = new SceneTexture("lm", 2, 2, [200, 200, 200, 255, 200, 200, 200, 255, 200, 200, 200, 255, 200, 200, 200, 255]);
        var tex1 = new SceneTexture("p", 2, 2, [128, 128, 128, 255, 128, 128, 128, 255, 128, 128, 128, 255, 128, 128, 128, 255]);
        var tex2 = new SceneTexture("mc", 2, 2, [180, 180, 180, 255, 180, 180, 180, 255, 180, 180, 180, 255, 180, 180, 180, 255]);
        var texScene = D3D12GpuHarness.CreateMultiRoleCharacterScene(includeOutline: false, includeSelfShadow: false, extraTextures: [tex0, tex1, tex2]);
        var pmx = SyntheticAssetBuilders.CreateMultiRolePmxModel(textureNames: ["lm.png", "p.png", "mc.png"]);
        var hairBinding = new StyleMaterialBindingData("endfield", "hair",
            new Dictionary<string, int> { ["texture"] = 0 },
            VectorValues: new Dictionary<string, float[]> { ["paletteColor"] = [0.8f, 0.8f, 0.8f] });
        var matcapBinding = new StyleMaterialBindingData("endfield", "matcap",
            new Dictionary<string, int> { ["normal"] = 0, ["p"] = 1, ["matcap"] = 2 },
            BoolValues: new Dictionary<string, bool> { ["coupleEndfieldPalette"] = true },
            VectorValues: new Dictionary<string, float[]> { ["baseColor"] = [0.8f, 0.8f, 0.8f] },
            StringValues: new Dictionary<string, string> { ["matcapEncoding"] = "LinearRgb" });

        Assert.Equal(StyleMaterialRole.Hair, ef.ClassifyMaterial(new StyleMaterialInspectionContext(
            objId, 1, null, ExplicitRole: null, GuessMaterialRoles: false, Bindings: [matcapBinding, hairBinding])).ResolvedRole);

        byte[] coupledRender = await D3D12GpuHarness.RenderSceneWithSessionAsync(
            Width, Height, texScene, pmx, "endfield",
            pluginBindings:
            [
                new D3D12ViewPluginMaterialBinding(objId, 1, matcapBinding),
                new D3D12ViewPluginMaterialBinding(objId, 1, hairBinding)
            ],
            styleCatalog: catalog, objectId: objId, cancellationToken: Token);
        Assert.Contains(coupledRender, static b => b > 0);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T4_S3_FullReleaseBundledSuiteAndZeroCouplingAcceptance()
    {
        using var scope = new E2ETempScope();
        string repoRoot = RepoGateRunner.FindRepoRoot();
        string appDir = T1_F16_BundledPluginsExamplesDocsTests.ResolveAppOutputDirectory(repoRoot);
        bool isSelfContained = File.Exists(Path.Combine(appDir, "System.Private.CoreLib.dll"));

        var (locExit, locOut, locErr) = await RepoGateRunner.RunCheckLocalizationAsync(Token);
        Assert.True(locExit == 0, $"check-localization.py failed:\n{locOut}\n{locErr}");

        var (bundleExit, bundleOut, bundleErr) = await RepoGateRunner.RunVerifyBundledPluginsAsync(
            appDir, skipRuntimeLoad: !isSelfContained, workDirectory: scope.Subdir("verify-work"), cancellationToken: Token);
        Assert.True(bundleExit == 0, $"verify-bundled-plugins.ps1 failed:\n{bundleOut}\n{bundleErr}");

        RepoGateRunner.VerifySourceIndex();
        RepoGateRunner.VerifyBundledStylePluginContractsOnly();
        RepoGateRunner.VerifyCoreNeutrality();
        RepoGateRunner.VerifyD3D12RenderingDecoupling();
        RepoGateRunner.VerifyD3D12ViewOutputBoundary();
        RepoGateRunner.VerifyClassicIsolation();
        RepoGateRunner.VerifyAppDepsJsonZeroPluginCoupling();

        string pluginsRoot = T1_F16_StylePluginUiAndPmaCompatTests.CopyBundledPlugins(scope);
        PluginPackageBuilder.CopyStagedPlugin("ExampleStylePlugins", "mda.style.custom-ink-cel", pluginsRoot);
        PluginPackageBuilder.CopyStagedPlugin("ExampleHelloPlugins", "mda.hello", pluginsRoot);
        PluginPackageBuilder.CopyStagedPlugin("ExampleShowcasePlugins", "mda.examples.api2-showcase", pluginsRoot);

        string[] allIds =
        [
            "mda.style.star-rail",
            "mda.style.wuthering-waves",
            "mda.style.endfield",
            "mda.style.custom-ink-cel",
            "mda.hello",
            "mda.examples.api2-showcase"
        ];
        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
        await using var host = new EditorPluginService(
            pluginsRoot,
            scope.FilePath("settings/plugins.json"),
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            isDefaultPlugin: plugin => allIds.Contains(plugin.Id),
            workspace: workspace,
            settingsDirectory: scope.Subdir("PluginSettings"));
        await host.InitializeAsync(Token);

        Assert.Equal(6, host.Manager.Plugins.Count);
        Assert.Null(host.CurrentStyleCatalog.FindStyle("genshin"));
        var styles = host.Styles.SelectMany(static p => p.Value.GetStyles()).ToArray();
        Assert.Equal(4, styles.Length);

        var sphere = D3D12GpuHarness.CreateSphereScene();
        var renders = new List<byte[]>();
        foreach (var style in styles)
            renders.Add(await CaptureAsync(sphere, style.StyleId, host.CurrentStyleCatalog));

        for (int i = 0; i < renders.Count; i++)
        {
            for (int j = i + 1; j < renders.Count; j++)
                D3D12GpuHarness.AssertPixelsDiffer(renders[i], renders[j], minMeanAbsDiff: 0.25);
        }
    }

    private static async Task<byte[]> CaptureWorkspaceRenderAsync(
        EditorProjectWorkspace workspace,
        int width,
        int height,
        CancellationToken cancellationToken)
    {
        var binding = workspace.CaptureRenderBinding();
        await using var renderer = binding.CreateCapture(new ViewRenderRequest(width, height), new Vector4(0f, 0f, 0f, 1f));
        var requests = (renderer as IViewSceneInputRequests)?.SceneInputRequests;
        var snap = workspace.Session!.CaptureRenderSnapshot(requests);
        var plan = new OfflineFramePlan(width, height, new(30), 0, 1);
        var frame = new OfflineFrame(plan.GetSample(0), width, height, snap.Scene, snap.Camera, snap.Light, snap.SelfShadow)
        {
            ResolvedCamera = snap.ResolvedCamera,
            CameraParentTransform = snap.CameraParentTransform,
            MorphChannels = snap.MorphChannels,
            RenderingStyles = snap.RenderingStyles,
            SceneInputs = snap.SceneInputs,
            ObjectMaterialInputs = snap.ObjectMaterialInputs
        };
        using var lease = await renderer.CaptureAsync(frame, cancellationToken).ConfigureAwait(false);
        return lease.Pixels.ToArray();
    }

    private async Task<byte[]> CaptureAsync(
        OriginalFrameScene scene,
        string styleId,
        D3D12ViewStyleCatalog catalog,
        IEnumerable<D3D12ViewCharacterMaterial>? characterMaterials = null)
    {
        var frame = D3D12GpuHarness.CreateOfflineFrame(Width, Height, scene, styleId);
        await using var renderer = D3D12GpuHarness.CreateHardwareRenderer(
            Width, Height, styleCatalog: catalog, characterMaterials: characterMaterials);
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

    private static double PixelLinearLuma(ReadOnlySpan<byte> rgba, int x, int y)
    {
        var (r, g, b, _) = D3D12GpuHarness.SamplePixel(rgba, Width, x, y);
        return 0.2126 * D3D12GpuHarness.SrgbByteToLinear(r)
            + 0.7152 * D3D12GpuHarness.SrgbByteToLinear(g)
            + 0.0722 * D3D12GpuHarness.SrgbByteToLinear(b);
    }
}
