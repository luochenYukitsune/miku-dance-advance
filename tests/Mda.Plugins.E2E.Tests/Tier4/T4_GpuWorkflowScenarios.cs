// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Text.Json;
using Avalonia.Controls;
using Mda.App;
using Mda.App.Controls;
using Yukiori.Application;
using Yukiori.Core;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier4;

[Trait("Tier", "Tier4")]
[Trait("Category", "Gpu")]
[Collection("E2E.Gpu")]
public sealed class T4_GpuWorkflowScenarios
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact, Trait("Category", "Gpu")]
    public async Task T4_03_LookDevAndLightingArtistEndToEndD3D12Workflow()
    {
        // F5, F6, F7, F11, F12, F15, F16:
        // Real plugin + bundled star-rail style + StyleGlobalParameters + KeyRig/rim-area (preserving pose draft) +
        // Procedural Sky IBL (Character no-realistic-specular vs EnvironmentIndoor IBL) +
        // 2-pass depth BeforePostProcess + AfterToneCurve + StyleInspector UI + lookdev.pma round-trip.
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("Plugins");
        PluginPackageBuilder.CopyStagedPlugin("plugins", "mda.style.star-rail", pluginsRoot);
        await BuildLookDevPluginAsync(scope.Subdir("Plugins/com.e2e.t403.lookdev"));

        var session = HeadlessUiHarness.StartSession();
        try
        {
            const int width = 128, height = 96;
            string lookdevPma = scope.FilePath("out/lookdev.pma");
            Directory.CreateDirectory(Path.GetDirectoryName(lookdevPma)!);

            await session.Dispatch(async () =>
            {
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor(show: true, recoveryDirectory: scope.Subdir("Editor"));
                var workspace = shell.Workspace;
                var spherePmx = SyntheticAssetBuilders.CreateSpherePmxModel(diffuse: new Vector4(0.75f, 0.75f, 0.75f, 1f));
                string pmxPath = scope.FilePath("in/sphere.pmx");
                Directory.CreateDirectory(Path.GetDirectoryName(pmxPath)!);
                File.WriteAllBytes(pmxPath, Yukiori.Formats.PmxWriter.ToBytes(spherePmx));
                File.WriteAllBytes(scope.FilePath("in/texture.png"), SyntheticAssetBuilders.CreateSolidPng2x2(200, 200, 200));
                var asset = EditorProjectWorkspace.CreateModelAsset(spherePmx, pmxPath, Token);
                Guid charId = workspace.AddModel(pmxPath, asset, ModelRole.Character);

                await using var pluginService = new EditorPluginService(
                    pluginsRoot,
                    scope.FilePath("settings/plugins.json"),
                    new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                    isDefaultPlugin: plugin => plugin.Id is "mda.style.star-rail" or "com.e2e.t403.lookdev",
                    workspace: workspace,
                    settingsDirectory: scope.Subdir("PluginSettings"));
                window.AttachPlugins(pluginService);
                try
                {
                    await pluginService.InitializeAsync(Token);
                    var wsSvc = HeadlessUiHarness.CreateScopedWorkspaceService(workspace, PluginCapabilities.All.ToArray());

                    // Setup 2-sphere scene: Character on left (-1.15, 0, 0) + EnvironmentIndoor on right (+1.15, 0, +0.8),
                    // framed at origin plus active unregistered pose draft.
                    await wsSvc.EditAsync("SetupLookDevScene", async tx =>
                    {
                        tx.SetModelTransform(charId, new Vector3(-1.15f, 0f, 0f), Quaternion.Identity, 1f);
                        await tx.AddModelAsync(new WorkspaceAddModelRequest(
                            pmxPath,
                            "env-stage",
                            WorkspaceModelRole.Environment,
                            EnvironmentIndoor: true,
                            Position: new Vector3(1.15f, 0f, 0.8f)), Token);
                        tx.SetCameraPose(new CameraSnapshot(Vector3.Zero, Vector3.Zero, Distance: -5.5f, FovDegrees: 35f, Perspective: true), registerKeyframe: true, frame: 0);
                        tx.SetBonePoseDraft(charId, 0, new Vector3(0.05f, 0.05f, 0f), Quaternion.Identity);
                    }, Token);

                    // Stage (a): Baseline MMD -> star-rail -> star-rail + StyleGlobalParameters.
                    byte[] baselinePixels = await CaptureWorkspacePixelsAsync(workspace, width, height, Token);

                    workspace.SetDefaultRenderingStyle(new RenderingPresetReference("star-rail"));
                    byte[] starRailPixels = await CaptureWorkspacePixelsAsync(workspace, width, height, Token);
                    D3D12GpuHarness.AssertPixelsDiffer(baselinePixels, starRailPixels, minMeanAbsDiff: 0.5);

                    var globalEdit = await wsSvc.EditAsync("StarRailGlobals", tx =>
                    {
                        tx.SetStyleGlobalParameters("star-rail", new StyleMaterialBindingData(
                            "star-rail",
                            "global",
                            NumberValues: new Dictionary<string, double> { ["shadowStrength"] = 0.85, ["brightness"] = 1.45 },
                            VectorValues: new Dictionary<string, float[]> { ["shadowTint"] = [0.45f, 0.65f, 1.0f] }));
                        return ValueTask.CompletedTask;
                    }, Token);
                    Assert.True(globalEdit.Succeeded, globalEdit.ErrorMessage);
                    byte[] starRailGlobalPixels = await CaptureWorkspacePixelsAsync(workspace, width, height, Token);
                    D3D12GpuHarness.AssertPixelsDiffer(starRailPixels, starRailGlobalPixels, minMeanAbsDiff: 0.5);

                    // Stage (b): KeyRig + rim-area aiming +Z at right Environment sphere while preserving pose draft.
                    Guid grpId = Guid.Empty;
                    var lightEdit = await wsSvc.EditAsync("KeyRigLights", tx =>
                    {
                        grpId = tx.AddLightGroup("KeyRig", enabled: true, intensity: 1.35f);
                        tx.AddNativeLight(new NativeLightSnapshot(
                            Guid.NewGuid(),
                            "rim-area",
                            NativeLightKind.Area,
                            new Vector3(1.15f, 0.5f, -1.5f),
                            Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI),
                            new Vector3(0.15f, 1.0f, 0.25f),
                            Intensity: 4.5f,
                            GroupId: grpId,
                            AreaSize: new Vector2(2f, 2f)));
                        return ValueTask.CompletedTask;
                    }, Token);
                    Assert.True(lightEdit.Succeeded, lightEdit.ErrorMessage);

                    var snapAfter = await wsSvc.GetSnapshotAsync(Token);
                    Assert.NotEmpty(snapAfter.Scene.Models[0].PoseDrafts);
                    Assert.Contains(snapAfter.Scene.LightGroups, static g => g.Name == "KeyRig");

                    byte[] litPixels = await CaptureWorkspacePixelsAsync(workspace, width, height, Token);
                    double rightSphereLightDelta = ComputeRegionMeanAbsDiff(starRailGlobalPixels, litPixels, width, 78, 34, 106, 62);
                    Assert.True(rightSphereLightDelta >= 1.0, $"Expected rim-area lighting delta >= 1.0 on right sphere, actual {rightSphereLightDelta:F4}.");

                    // Stage (c): Sky IBL (Character keeps no-realistic-specular vs EnvironmentIndoor receives Sky IBL).
                    var skyEdit = await wsSvc.EditAsync("EnableSky", tx =>
                    {
                        tx.SetSkyEnvironment(new SkyEnvironmentConfig(true, "e2e.procedural-sky"));
                        return ValueTask.CompletedTask;
                    }, Token);
                    Assert.True(skyEdit.Succeeded, skyEdit.ErrorMessage);

                    byte[] skyPixels = await CaptureWorkspacePixelsAsync(workspace, width, height, Token);
                    double bgDelta = ComputePixelAbsDiff(litPixels, skyPixels, width, 4, 4);
                    Assert.True(bgDelta >= 10.0, $"Expected sky background pixel (4,4) shift >= 10.0, actual {bgDelta:F2}.");

                    double charPatchDelta = ComputeRegionMeanAbsDiff(litPixels, skyPixels, width, 24, 40, 40, 56);
                    double envPatchDelta = ComputeRegionMeanAbsDiff(litPixels, skyPixels, width, 84, 40, 100, 56);
                    Assert.True(charPatchDelta <= 2.0, $"Expected Character sphere IBL delta <= 2.0, actual {charPatchDelta:F4}.");
                    Assert.True(envPatchDelta > charPatchDelta + 5.0, $"Expected Environment sphere IBL delta ({envPatchDelta:F4}) > Character ({charPatchDelta:F4}) + 5.0.");

                    // Stage (d): Depth-aware 2-pass BeforePostProcess + AfterToneCurve.
                    var depthEdit = await wsSvc.EditAsync("DepthPostProcess", tx =>
                    {
                        tx.SetPostProcessStack([new PostProcessEntryConfig("e2e.depth-2pass", true)]);
                        return ValueTask.CompletedTask;
                    }, Token);
                    Assert.True(depthEdit.Succeeded, depthEdit.ErrorMessage);

                    byte[] depthPpPixels = await CaptureWorkspacePixelsAsync(workspace, width, height, Token);
                    D3D12GpuHarness.AssertPixelsDiffer(skyPixels, depthPpPixels, minMeanAbsDiff: 0.5);

                    double nearLumaBefore = ComputePixelLuma(skyPixels, width, 32, 48);
                    double nearLumaAfter = ComputePixelLuma(depthPpPixels, width, 32, 48);
                    double bgLumaBefore = ComputePixelLuma(skyPixels, width, 4, 4);
                    double bgLumaAfter = ComputePixelLuma(depthPpPixels, width, 4, 4);
                    double nearAtten = nearLumaAfter / Math.Max(1.0, nearLumaBefore);
                    double bgAtten = bgLumaAfter / Math.Max(1.0, bgLumaBefore);
                    Assert.True(nearAtten < bgAtten - 0.1, $"Expected depth-aware attenuation stronger on near sphere ({nearAtten:F3}) than background ({bgAtten:F3}).");

                    var afterToneEdit = await wsSvc.EditAsync("AfterTonePostProcess", tx =>
                    {
                        tx.SetPostProcessStack(
                        [
                            new PostProcessEntryConfig("e2e.depth-2pass", true),
                            new PostProcessEntryConfig("e2e.after-tone", true)
                        ]);
                        return ValueTask.CompletedTask;
                    }, Token);
                    Assert.True(afterToneEdit.Succeeded, afterToneEdit.ErrorMessage);

                    byte[] lookdevPixels = await CaptureWorkspacePixelsAsync(workspace, width, height, Token);
                    D3D12GpuHarness.AssertPixelsDiffer(depthPpPixels, lookdevPixels, minMeanAbsDiff: 0.5);

                    // Stage (e): StyleInspectorPage UI assertions & save lookdev.pma.
                    shell.ShowInspectorPage(EditorInspectorPage.Style);
                    shell.RefreshInspectorPages();
                    HeadlessUiHarness.PumpUi();

                    Assert.Equal("star-rail", shell.StyleInspector.SelectedChoice?.StableId);
                    Assert.True(shell.StyleInspector.HasStyleGlobalParameters);
                    var globalHost = HeadlessUiHarness.FindNamed<Control>(window, "StyleGlobalParametersHost");
                    Assert.NotEmpty(HeadlessUiHarness.FindAll<EditorValueSlider>(globalHost));
                    Assert.Equal(2, shell.StyleInspector.PostProcessEntries.Count);
                    Assert.All(shell.StyleInspector.PostProcessEntries, static entry => Assert.False(entry.IsPluginMissing));
                    Assert.True(shell.StyleInspector.SkyEnabled);
                    Assert.False(shell.StyleInspector.IsSkyPluginMissing);
                    Assert.Equal("e2e.procedural-sky", shell.StyleInspector.SelectedSkyChoice?.EnvironmentId);

                    workspace.Save(lookdevPma, Token);
                    return true;
                }
                finally
                {
                    await window.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window);
                }
            }, Token).WaitAsync(TimeSpan.FromSeconds(90), Token);

            Assert.Empty(SyntheticAssetBuilders.GetRequiredExtensions(lookdevPma));
            string[] optKeys = SyntheticAssetBuilders.GetOptionalExtensionKeys(lookdevPma);
            Assert.Contains("org.mda.style-global-parameters", optKeys);
            Assert.Contains("org.mda.postprocess-stack", optKeys);
            Assert.Contains("org.mda.sky-environment", optKeys);

            // Reopen lookdev.pma in fresh workspace and assert exact saved payload values.
            using var wsReopen = new EditorProjectWorkspace();
            wsReopen.PackageCacheDirectory = scope.Subdir("ReopenCache");
            wsReopen.PhysicsProviderFactory = static () => new NoPhysicsProvider();
            await using var psReopen = new EditorPluginService(
                pluginsRoot,
                scope.FilePath("settings/reopen.json"),
                new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                isDefaultPlugin: plugin => plugin.Id is "mda.style.star-rail" or "com.e2e.t403.lookdev",
                workspace: wsReopen,
                settingsDirectory: scope.Subdir("PluginSettingsReopen"));
            await psReopen.InitializeAsync(Token);
            wsReopen.AttachPluginService(psReopen);
            try
            {
                wsReopen.Open(lookdevPma, Token);
                var wsSvcReopen = HeadlessUiHarness.CreateScopedWorkspaceService(wsReopen, PluginCapabilities.All.ToArray());
                var reopenedSnap = await wsSvcReopen.GetSnapshotAsync(Token);
                Assert.Equal("star-rail", reopenedSnap.Scene.Styles.DefaultStyleId);
                Assert.Equal(1.45, reopenedSnap.Scene.Styles.StyleGlobalParameters["star-rail"].NumberValues!["brightness"], 3);
                Assert.Equal(["e2e.depth-2pass", "e2e.after-tone"], reopenedSnap.Scene.PostProcessStack.Select(static e => e.EffectId).ToArray());
                Assert.True(reopenedSnap.Scene.SkyEnvironment.Enabled);
                Assert.Equal("e2e.procedural-sky", reopenedSnap.Scene.SkyEnvironment.EnvironmentId);
                var keyRig = Assert.Single(reopenedSnap.Scene.LightGroups, static g => g.Name == "KeyRig");
                Assert.Equal(1.35f, keyRig.Intensity, 3);
                var rimLight = Assert.Single(reopenedSnap.Scene.NativeLights, static l => l.Name == "rim-area");
                Assert.Equal(NativeLightKind.Area, rimLight.Kind);
                Assert.Equal(keyRig.Id, rimLight.GroupId);
            }
            finally
            {
                wsReopen.AttachPluginService(null);
            }
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T4_06_StudioBatchOfflineRenderPipelineWithD3D12AndConcurrentScrub()
    {
        // F4, F6, F9, F11, F16:
        // Animated project + active post-process + plugin-registered IPluginExportFrameProcessor (watermark + sidecar) +
        // plugin-registered IPluginExportSink + concurrent live preview scrub + editor.events export lifecycle notifications.
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("Plugins");
        await BuildT406PipelinePluginAsync(scope.Subdir("Plugins/com.e2e.t406.pipeline"));

        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
        await using var host = new EditorPluginService(
            pluginsRoot,
            scope.FilePath("settings/plugins.json"),
            new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
            isDefaultPlugin: plugin => plugin.Id is "com.e2e.t406.pipeline",
            workspace: workspace,
            settingsDirectory: scope.Subdir("PluginSettings"));
        await host.InitializeAsync(Token);
        workspace.AttachPluginService(host);

        try
        {
            var wsSvc = HeadlessUiHarness.CreateScopedWorkspaceService(workspace, PluginCapabilities.All.ToArray());
            Guid actorId = workspace.Session!.Objects[0].Id;
            await wsSvc.EditAsync("AnimateBatch", tx =>
            {
                tx.SetCameraPose(new CameraSnapshot(Vector3.Zero, Vector3.Zero, -4.5f, 30f, Perspective: true), registerKeyframe: true, frame: 0);
                tx.RegisterBoneKeyframes(actorId,
                [
                    new BoneKeyframeData("root", 0, Vector3.Zero, Quaternion.Identity),
                    new BoneKeyframeData("root", 4, new Vector3(1f, 0.5f, 0f), Quaternion.Identity)
                ]);
                return ValueTask.CompletedTask;
            }, Token);

            const int width = 64, height = 48;
            var plan = new OfflineFramePlan(width, height, new(30), 0, 4);
            var deviceRecorder = new SynchronousDeviceRecorder();

            // 1. Un-styled baseline export (PostProcessStack = [], no frame processors, no concurrent scrub).
            string cleanDest = scope.FilePath("export/clean.raw");
            var cleanDraft = OfflineExportHarness.CreatePluginOutputDraft(
                plan,
                cleanDest,
                OutputMediaKind.PngSequence,
                sinkPluginId: "com.e2e.t406.pipeline",
                sinkRegistrationId: "t4-06-sink",
                frameProcessorRegistrationIds: []);
            var cleanResult = await EditorExportService.ExportWithResourcesAsync(
                workspace, cleanDraft, null, null, null, deviceRecorder, Token);
            Assert.Equal(5, cleanResult.CompletedFrames);
            Assert.NotNull(deviceRecorder.LastDevice);
            Assert.False(deviceRecorder.LastDevice!.IsSoftware);
            Assert.Equal("d3d12-hardware", deviceRecorder.LastDevice.BackendId);

            string cleanFramesDir = Path.ChangeExtension(cleanDest, null) + ".frames";
            byte[] cleanFrame0 = await File.ReadAllBytesAsync(Path.Combine(cleanFramesDir, "sink-0000.rgba"), Token);
            byte[] cleanFrame4 = await File.ReadAllBytesAsync(Path.Combine(cleanFramesDir, "sink-0004.rgba"), Token);
            D3D12GpuHarness.AssertPixelsDiffer(cleanFrame0, cleanFrame4, minMeanAbsDiff: 0.5);

            // Enable AfterToneCurve post-process for styled reference & scrubbed runs.
            await wsSvc.EditAsync("EnableAfterTone", tx =>
            {
                tx.SetPostProcessStack([new PostProcessEntryConfig("e2e.after-tone", true)]);
                return ValueTask.CompletedTask;
            }, Token);

            // 2. Styled un-scrubbed reference export (with registered processor + sink).
            string refSidecarDir = scope.Subdir("export/ref-sidecars");
            string refDest = scope.FilePath("export/styled-ref.raw");
            var refDraft = OfflineExportHarness.CreatePluginOutputDraft(
                plan,
                refDest,
                OutputMediaKind.PngSequence,
                sinkPluginId: "com.e2e.t406.pipeline",
                sinkRegistrationId: "t4-06-sink",
                frameProcessorRegistrationIds: ["t4-06-watermark"],
                frameProcessorParameters: new Dictionary<string, StyleMaterialBindingData>
                {
                    ["t4-06-watermark"] = new("t4-06-watermark", "default", StringValues: new Dictionary<string, string> { ["sidecarDir"] = refSidecarDir })
                });
            var refResult = await EditorExportService.ExportWithResourcesAsync(
                workspace, refDraft, null, null, null, deviceRecorder, Token);
            Assert.Equal(5, refResult.CompletedFrames);

            string refFramesDir = Path.ChangeExtension(refDest, null) + ".frames";
            byte[][] refFrames = new byte[5][];
            for (int i = 0; i < 5; i++)
                refFrames[i] = await File.ReadAllBytesAsync(Path.Combine(refFramesDir, $"sink-{i:D4}.rgba"), Token);
            D3D12GpuHarness.AssertPixelsDiffer(cleanFrame0.AsSpan(4), refFrames[0].AsSpan(4), minMeanAbsDiff: 0.5);

            // 3. Styled + concurrent SeekAsync(10..20) scrub + ExportLifecycleEvent observation.
            var stages = new List<PluginExportStage>();
            var completedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var sub = host.EventBus.Subscribe<ExportLifecycleEvent>(evt =>
            {
                lock (stages) stages.Add(evt.Stage);
                if (evt.Stage == PluginExportStage.Completed)
                    completedTcs.TrySetResult();
            });

            string scrubSidecarDir = scope.Subdir("export/scrub-sidecars");
            string scrubDest = scope.FilePath("export/styled-scrub.raw");
            var scrubDraft = OfflineExportHarness.CreatePluginOutputDraft(
                plan,
                scrubDest,
                OutputMediaKind.PngSequence,
                sinkPluginId: "com.e2e.t406.pipeline",
                sinkRegistrationId: "t4-06-sink",
                frameProcessorRegistrationIds: ["t4-06-watermark"],
                frameProcessorParameters: new Dictionary<string, StyleMaterialBindingData>
                {
                    ["t4-06-watermark"] = new("t4-06-watermark", "default", StringValues: new Dictionary<string, string> { ["sidecarDir"] = scrubSidecarDir })
                });

            var exportTask = EditorExportService.ExportWithResourcesAsync(
                workspace, scrubDraft, null, null, null, deviceRecorder, Token);

            for (int f = 10; f <= 20; f += 2)
                await wsSvc.SeekAsync(f, runPhysicsPreRoll: false, Token);

            var exportResult = await exportTask;
            Assert.Equal(5, exportResult.CompletedFrames);
            Assert.NotNull(deviceRecorder.LastDevice);
            Assert.False(deviceRecorder.LastDevice!.IsSoftware);

            string scrubFramesDir = Path.ChangeExtension(scrubDest, null) + ".frames";
            Assert.True(File.Exists(Path.Combine(scrubFramesDir, "sink-complete.flag")));

            (string Num, string Den)[] expectedPts = [("0", "1"), ("1", "30"), ("1", "15"), ("1", "10"), ("2", "15")];
            byte[][] scrubFrames = new byte[5][];
            for (int i = 0; i < 5; i++)
            {
                scrubFrames[i] = await File.ReadAllBytesAsync(Path.Combine(scrubFramesDir, $"sink-{i:D4}.rgba"), Token);
                Assert.Equal((byte)201, scrubFrames[i][0]);
                D3D12GpuHarness.AssertPixelsMatch(refFrames[i], scrubFrames[i], maxChannelTolerance: 0);

                string sidecarFile = Path.Combine(scrubSidecarDir, $"frame-{i:D4}.json");
                Assert.True(File.Exists(sidecarFile));
                using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(sidecarFile, Token));
                Assert.Equal(i, doc.RootElement.GetProperty("frameIndex").GetInt64());
                Assert.Equal(expectedPts[i].Num, doc.RootElement.GetProperty("ptsNum").GetString());
                Assert.Equal(expectedPts[i].Den, doc.RootElement.GetProperty("ptsDen").GetString());
                var lookAt = doc.RootElement.GetProperty("cameraLookAt");
                Assert.Equal(0.0, lookAt[0].GetDouble(), 3);
                Assert.Equal(0.0, lookAt[1].GetDouble(), 3);
                Assert.Equal(0.0, lookAt[2].GetDouble(), 3);
                Assert.Equal(1, doc.RootElement.GetProperty("modelCount").GetInt32());
            }

            D3D12GpuHarness.AssertPixelsDiffer(scrubFrames[0].AsSpan(4), scrubFrames[4].AsSpan(4), minMeanAbsDiff: 0.5);

            await completedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            lock (stages)
                Assert.Equal([PluginExportStage.Started, PluginExportStage.Completed], stages);
        }
        finally
        {
            workspace.AttachPluginService(null);
        }
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T4_10_FullReleaseStagingAndBundledSuiteAcceptance()
    {
        // F1-F16:
        // check-localization.py + verify-bundled-plugins.ps1 + full architecture audit +
        // activate all 3 bundled + 3 example plugins + pairwise distinct D3D12 stylized frames + showcase PP/sky.
        using var scope = new E2ETempScope();

        // 1. Localization check & full architecture boundary audit.
        var (locExit, locOut, locErr) = await RepoGateRunner.RunCheckLocalizationAsync(Token);
        Assert.True(locExit == 0, $"check-localization.py failed:\n{locOut}\n{locErr}");
        RepoGateRunner.VerifyCoreNeutrality();
        RepoGateRunner.VerifyD3D12RenderingDecoupling();
        RepoGateRunner.VerifyD3D12ViewOutputBoundary();
        RepoGateRunner.VerifyClassicIsolation();

        // 2. Verify staged app plugins directory exists and contains zero .pdb and zero Contracts.dll duplication.
        string stagedAppDir = RepoGateRunner.ResolveAppOutputDirectory();
        string appDepsPath = Path.Combine(stagedAppDir, "Mda.App.deps.json");
        if (File.Exists(appDepsPath))
            RepoGateRunner.VerifyAppDepsJsonZeroPluginCoupling(appDepsPath);

        string stagedPluginsDir = Path.Combine(stagedAppDir, "plugins");
        Assert.True(Directory.Exists(stagedPluginsDir), $"Expected staged plugins directory at '{stagedPluginsDir}'.");
        Assert.Empty(Directory.EnumerateFiles(stagedPluginsDir, "*.pdb", SearchOption.AllDirectories));
        Assert.Empty(Directory.EnumerateFiles(stagedPluginsDir, "Yukiori.Plugins.Contracts.dll", SearchOption.AllDirectories));
        bool isSelfContained = File.Exists(Path.Combine(stagedAppDir, "System.Private.CoreLib.dll"));
        var (verifyExit, verifyOut, verifyErr) = await RepoGateRunner.RunVerifyBundledPluginsAsync(
            stagedAppDir,
            skipRuntimeLoad: !isSelfContained,
            workDirectory: scope.Subdir("verify-work"),
            cancellationToken: Token);
        Assert.True(verifyExit == 0, $"verify-bundled-plugins.ps1 failed:\n{verifyOut}\n{verifyErr}");

        // 3. Stage & activate all 3 bundled style plugins + 3 example plugins and render each style in D3D12.
        string pluginsRoot = scope.Subdir("StagedPlugins");
        string[] bundledIds =
        [
            "mda.style.star-rail",
            "mda.style.wuthering-waves",
            "mda.style.endfield"
        ];
        foreach (string id in bundledIds)
            PluginPackageBuilder.CopyStagedPlugin("plugins", id, pluginsRoot);
        PluginPackageBuilder.CopyStagedPlugin("ExampleHelloPlugins", "mda.hello", pluginsRoot);
        PluginPackageBuilder.CopyStagedPlugin("ExampleStylePlugins", "mda.style.custom-ink-cel", pluginsRoot);
        PluginPackageBuilder.CopyStagedPlugin("ExampleShowcasePlugins", "mda.examples.api2-showcase", pluginsRoot);

        string[] allPluginIds = [.. bundledIds, "mda.hello", "mda.style.custom-ink-cel", "mda.examples.api2-showcase"];
        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
        await using var host = new EditorPluginService(
            pluginsRoot,
            scope.FilePath("settings/plugins.json"),
            new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
            isDefaultPlugin: plugin => allPluginIds.Contains(plugin.Id),
            workspace: workspace,
            settingsDirectory: scope.Subdir("PluginSettings"));
        await host.InitializeAsync(Token);
        Assert.Equal(6, host.Manager.Plugins.Count);

        const int width = 128, height = 96;
        var scene = D3D12GpuHarness.CreateSphereScene();
        var baseFrame = D3D12GpuHarness.CreateOfflineFrame(width, height, scene);

        byte[] baseline;
        await using (var baseRenderer = D3D12GpuHarness.CreateHardwareRenderer(width, height))
        {
            using var lease = await baseRenderer.CaptureAsync(baseFrame, Token);
            baseline = lease.Pixels.ToArray();
        }

        var styles = host.Styles.SelectMany(static p => p.Value.GetStyles()).ToList();
        Assert.Equal(4, styles.Count);
        var renderedByStyle = new List<(string StyleId, byte[] Pixels)>(styles.Count);
        foreach (var style in styles)
        {
            var styleFrame = D3D12GpuHarness.CreateOfflineFrame(width, height, scene, style.StyleId);
            await using var renderer = D3D12GpuHarness.CreateHardwareRenderer(
                width,
                height,
                styleCatalog: new D3D12ViewStyleCatalog([style]));
            using var lease = await renderer.CaptureAsync(styleFrame, Token);
            byte[] rendered = lease.Pixels.ToArray();
            Assert.Equal(baseline.Length, rendered.Length);
            D3D12GpuHarness.AssertPixelsDiffer(baseline, rendered, minMeanAbsDiff: 0.1);
            renderedByStyle.Add((style.StyleId, rendered));
        }

        for (int i = 0; i < renderedByStyle.Count; i++)
        {
            for (int j = i + 1; j < renderedByStyle.Count; j++)
            {
                D3D12GpuHarness.AssertPixelsDiffer(renderedByStyle[i].Pixels, renderedByStyle[j].Pixels, minMeanAbsDiff: 0.1);
            }
        }

        // 4. Exercise Mda.ShowcasePlugin post-process & sky in D3D12.
        var sceneLit = D3D12GpuHarness.CreateSphereScene(useSceneLighting: true);
        var sceneLitFrame = D3D12GpuHarness.CreateOfflineFrame(width, height, sceneLit);
        byte[] baselineSceneLit;
        await using (var rBaseLit = D3D12GpuHarness.CreateHardwareRenderer(width, height))
        {
            using var lease = await rBaseLit.CaptureAsync(sceneLitFrame, Token);
            baselineSceneLit = lease.Pixels.ToArray();
        }

        PostProcessEntrySnapshot[] showcasePpStack = [new("api2-showcase-warm-vignette", true)];
        byte[] showcasePpOnly;
        await using (var rPp = D3D12GpuHarness.CreateHardwareRenderer(
            width,
            height,
            postProcessCatalog: host.CurrentPostProcessCatalog,
            postProcessStack: showcasePpStack))
        {
            using var lease = await rPp.CaptureAsync(sceneLitFrame, Token);
            showcasePpOnly = lease.Pixels.ToArray();
        }
        D3D12GpuHarness.AssertPixelsDiffer(baselineSceneLit, showcasePpOnly, minMeanAbsDiff: 0.5);

        byte[] showcaseCombined;
        await using (var rCombined = D3D12GpuHarness.CreateHardwareRenderer(
            width,
            height,
            postProcessCatalog: host.CurrentPostProcessCatalog,
            postProcessStack: showcasePpStack,
            skyCatalog: host.CurrentSkyCatalog,
            skyEnvironment: new SkyEnvironmentStateSnapshot(Enabled: true, EnvironmentId: "api2-showcase-studio-sky")))
        {
            using var lease = await rCombined.CaptureAsync(sceneLitFrame, Token);
            showcaseCombined = lease.Pixels.ToArray();
        }
        D3D12GpuHarness.AssertPixelsDiffer(showcasePpOnly, showcaseCombined, minMeanAbsDiff: 0.5);
    }

    private static async Task<byte[]> CaptureWorkspacePixelsAsync(
        EditorProjectWorkspace workspace,
        int width,
        int height,
        CancellationToken cancellationToken)
    {
        var binding = workspace.CaptureRenderBinding();
        await using var renderer = binding.CreateCapture(new ViewRenderRequest(width, height), new Vector4(0f, 0f, 0f, 1f));
        var devInfo = Assert.IsAssignableFrom<IViewRendererDeviceInfoProvider>(renderer).DeviceInfo;
        Assert.False(devInfo.IsSoftware, $"Expected hardware D3D12 device, got '{devInfo.BackendId}'.");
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
            ObjectMaterialInputs = snap.ObjectMaterialInputs,
            Accessories = snap.Accessories,
            MixedDrawOrder = snap.MixedDrawOrder,
            AccessoryIndexAfterModels = snap.AccessoryIndexAfterModels,
            UnpreparedAccessoryIndices = snap.UnpreparedAccessoryIndices,
            AccessoryParentBoneWorldMatrices = snap.AccessoryParentBoneWorldMatrices
        };
        using var lease = await renderer.CaptureAsync(frame, cancellationToken);
        return lease.Pixels.ToArray();
    }

    private static double ComputeRegionMeanAbsDiff(byte[] a, byte[] b, int width, int x0, int y0, int x1, int y1)
    {
        long sum = 0;
        int count = 0;
        for (int y = y0; y <= y1; y++)
        {
            for (int x = x0; x <= x1; x++)
            {
                int idx = (y * width + x) * 4;
                sum += Math.Abs(a[idx] - b[idx]) + Math.Abs(a[idx + 1] - b[idx + 1]) + Math.Abs(a[idx + 2] - b[idx + 2]);
                count++;
            }
        }
        return count == 0 ? 0.0 : sum / (3.0 * count);
    }

    private static double ComputePixelAbsDiff(byte[] a, byte[] b, int width, int x, int y)
    {
        int idx = (y * width + x) * 4;
        return (Math.Abs(a[idx] - b[idx]) + Math.Abs(a[idx + 1] - b[idx + 1]) + Math.Abs(a[idx + 2] - b[idx + 2])) / 3.0;
    }

    private static double ComputePixelLuma(byte[] pixels, int width, int x, int y)
    {
        int idx = (y * width + x) * 4;
        return 0.2126 * pixels[idx] + 0.7152 * pixels[idx + 1] + 0.0722 * pixels[idx + 2];
    }

    private sealed class SynchronousDeviceRecorder : IProgress<ViewRendererDeviceInfo>
    {
        public ViewRendererDeviceInfo? LastDevice { get; private set; }
        public void Report(ViewRendererDeviceInfo value) => LastDevice = value;
    }

    private static async Task BuildLookDevPluginAsync(string pluginDir)
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace T403Fixture;

            public sealed class LookDevPlugin : IMdaPlugin, IPostProcessEffectProvider, ISkyEnvironmentProvider
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.RenderingPostProcess, "t403.pp", this);
                    context.RegisterExtension(PluginCapabilities.RenderingEnvironment, "t403.sky", this);
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
                public IReadOnlyList<IPostProcessEffectDefinition> GetEffects() => [new TwoPassDepthEffect(), new AfterToneCurveEffect()];
                public IReadOnlyList<ISkyEnvironmentDefinition> GetEnvironments() => [new ProceduralLookDevSky()];

                private sealed class TwoPassDepthEffect : IPostProcessEffectDefinition
                {
                    public string EffectId => "e2e.depth-2pass";
                    public LocalizedText DisplayName => LocalizedText.From("Depth 2-Pass");
                    public LocalizedText? Description => null;
                    public string? Author => "E2E";
                    public Version Version => new(1, 0, 0);
                    public PostProcessHookPoint HookPoint => PostProcessHookPoint.BeforePostProcess;
                    public bool NeedsSceneDepth => true;
                    public IReadOnlyList<StyleParameterDescriptor> Parameters => [];
                    public IReadOnlyList<PostProcessSubPassDefinition> GetSubPasses() =>
                    [
                        new("p0", "float4 PSMain(MdaPostProcessVSOut v) : SV_Target { float4 c = MdaSampleSceneColor(v.Uv); float d = MdaSampleSceneDepth(v.Uv); float depthFactor = saturate(1.0 - (1.0 - d) * 25.0); return float4(c.rgb * (0.2 + 0.8 * depthFactor), c.a); }"),
                        new("p1", "float4 PSMain(MdaPostProcessVSOut v) : SV_Target { float4 prev = MdaSamplePrevPassColor(v.Uv); return float4(prev.r * 0.9, prev.g, saturate(prev.b * 1.15 + 0.04), prev.a); }")
                    ];
                    public PostProcessRenderData BuildRenderData(PostProcessBuildContext context)
                        => new([new PostProcessSubPassDrawData("p0"), new PostProcessSubPassDrawData("p1")]);
                }

                private sealed class AfterToneCurveEffect : IPostProcessEffectDefinition
                {
                    public string EffectId => "e2e.after-tone";
                    public LocalizedText DisplayName => LocalizedText.From("After Tone");
                    public LocalizedText? Description => null;
                    public string? Author => "E2E";
                    public Version Version => new(1, 0, 0);
                    public PostProcessHookPoint HookPoint => PostProcessHookPoint.AfterToneCurve;
                    public bool NeedsSceneDepth => false;
                    public IReadOnlyList<StyleParameterDescriptor> Parameters => [];
                    public IReadOnlyList<PostProcessSubPassDefinition> GetSubPasses() =>
                        [new("p0", "float4 PSMain(MdaPostProcessVSOut v) : SV_Target { float4 c = MdaSampleSceneColor(v.Uv); return float4(c.r * 0.92, c.g * 1.06, c.b * 1.12, c.a); }")];
                    public PostProcessRenderData BuildRenderData(PostProcessBuildContext context)
                        => new([new PostProcessSubPassDrawData("p0")]);
                }

                private sealed class ProceduralLookDevSky : ISkyEnvironmentDefinition
                {
                    public string EnvironmentId => "e2e.procedural-sky";
                    public LocalizedText DisplayName => LocalizedText.From("Procedural LookDev Sky");
                    public LocalizedText? Description => null;
                    public string? Author => "E2E";
                    public Version Version => new(1, 0, 0);
                    public SkyEnvironmentSourceKind SourceKind => SkyEnvironmentSourceKind.Procedural;
                    public IReadOnlyList<StyleParameterDescriptor> Parameters => [];
                    public SkyEnvironmentBuildResult BuildEnvironment(SkyEnvironmentBuildContext context)
                        => new(
                            SkyEnvironmentSourceKind.Procedural,
                            ProceduralHlslSource: "float3 MdaSampleProceduralSky(float3 dir) { return lerp(float3(0.15, 0.45, 0.95), float3(0.65, 0.90, 1.0), saturate(dir.y * 0.5 + 0.5)); }",
                            Intensity: 1.8f,
                            AllowCharacterDiffuseAmbient: false);
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "com.e2e.t403.lookdev",
                Name = "T4-03 LookDev",
                EntryAssembly = "T403LookDev.dll",
                EntryType = "T403Fixture.LookDevPlugin",
                Capabilities = [PluginCapabilities.RenderingPostProcess, PluginCapabilities.RenderingEnvironment]
            },
            source);
    }

    private static async Task BuildT406PipelinePluginAsync(string pluginDir)
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Globalization;
            using System.IO;
            using System.Text.Json;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace T406Fixture;

            public sealed class PipelinePlugin : IMdaPlugin, IPostProcessEffectProvider, IPostProcessEffectDefinition, IPluginExportFrameProcessor, IPluginExportSinkProvider
            {
                public string EffectId => "e2e.after-tone";
                public string ProcessorId => "t4-06-watermark";
                public LocalizedText DisplayName => LocalizedText.From("After Tone + Watermark");
                public LocalizedText? Description => null;
                public string? Author => "E2E";
                public Version Version => new(1, 0, 0);
                public PostProcessHookPoint HookPoint => PostProcessHookPoint.AfterToneCurve;
                public bool NeedsSceneDepth => false;
                public int Order => 0;
                public IReadOnlyList<StyleParameterDescriptor> Parameters => [];
                public ExportSinkMetadata Metadata { get; } = new("t4-06-sink", LocalizedText.From("T4-06 Recording Sink"), ".raw", SupportsAudio: false);

                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.RenderingPostProcess, EffectId, this);
                    context.RegisterExtension(PluginCapabilities.ExportFrameProcessors, ProcessorId, this);
                    context.RegisterExtension(PluginCapabilities.ExportSinks, Metadata.SinkId, this);
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
                public IReadOnlyList<IPostProcessEffectDefinition> GetEffects() => [this];
                public IReadOnlyList<PostProcessSubPassDefinition> GetSubPasses() =>
                    [new PostProcessSubPassDefinition("p0", "float4 PSMain(MdaPostProcessVSOut v) : SV_Target { float4 c = MdaSampleSceneColor(v.Uv); return float4(c.r * 0.9, c.g * 1.05, c.b * 1.1, c.a); }")];
                public PostProcessRenderData BuildRenderData(PostProcessBuildContext context) => new([new PostProcessSubPassDrawData("p0")]);

                public async ValueTask ProcessFrameAsync(ExportFrameProcessorContext context, CancellationToken cancellationToken = default)
                {
                    context.RgbaPixels.Span[0] = 201;
                    string sidecarDir = context.Parameters!.StringValues!["sidecarDir"];
                    Directory.CreateDirectory(sidecarDir);
                    string payload = JsonSerializer.Serialize(new
                    {
                        frameIndex = context.FrameIndex,
                        ptsNum = context.PresentationTimeNumerator.ToString(CultureInfo.InvariantCulture),
                        ptsDen = context.PresentationTimeDenominator.ToString(CultureInfo.InvariantCulture),
                        cameraLookAt = new[] { context.Camera.LookAt.X, context.Camera.LookAt.Y, context.Camera.LookAt.Z },
                        modelCount = context.Models.Count
                    });
                    await File.WriteAllTextAsync(Path.Combine(sidecarDir, $"frame-{context.FrameIndex:D4}.json"), payload, cancellationToken);
                }

                public IPluginExportSink CreateSink(ExportSinkCreateContext context)
                    => new FileFramesSink(Path.ChangeExtension(context.DestinationPath, null) + ".frames");

                private sealed class FileFramesSink(string framesDir) : IPluginExportSink
                {
                    public Task BeginAsync(ExportSinkBeginContext context, CancellationToken cancellationToken = default)
                    {
                        Directory.CreateDirectory(framesDir);
                        return Task.CompletedTask;
                    }

                    public async Task WriteFrameAsync(ExportSinkFrame frame, CancellationToken cancellationToken = default)
                    {
                        await File.WriteAllBytesAsync(Path.Combine(framesDir, $"sink-{frame.FrameIndex:D4}.rgba"), frame.RgbaPixels.ToArray(), cancellationToken);
                    }

                    public async Task CompleteAsync(CancellationToken cancellationToken = default)
                    {
                        await File.WriteAllTextAsync(Path.Combine(framesDir, "sink-complete.flag"), "ok", cancellationToken);
                    }

                    public Task AbortAsync(Exception? error, CancellationToken cancellationToken = default) => Task.CompletedTask;
                    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "com.e2e.t406.pipeline",
                Name = "T4-06 Pipeline",
                EntryAssembly = "T406Pipeline.dll",
                EntryType = "T406Fixture.PipelinePlugin",
                Capabilities =
                [
                    PluginCapabilities.RenderingPostProcess,
                    PluginCapabilities.ExportFrameProcessors,
                    PluginCapabilities.ExportSinks
                ]
            },
            source);
    }
}
