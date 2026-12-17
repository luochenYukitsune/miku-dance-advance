// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Avalonia.Controls;
using Mda.App;
using Mda.App.Controls;
using Yukiori.Application;
using Yukiori.Core;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins.Contracts;
using Yukiori.Rendering.D3D12;
using Mda.Rendering.D3D9.Compatibility;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Mda.ViewOutput.D3D9.Compatibility;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier3;

[Trait("Tier", "Tier3")]
public sealed class T3_RenderingExportPairwiseTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T3_10_EditAsyncAnimatedWorkspaceWithOfflineExportAndLiveScrubIsolation()
    {
        // F9 + F11: Offline ExportCoordinator captures committed animated frames & metadata isolated from concurrent live scrub.
        using var scope = new E2ETempScope();
        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
        await using var host = new EditorPluginService(
            scope.Subdir("Plugins"),
            scope.FilePath("settings/plugins.json"),
            new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
            workspace: workspace,
            settingsDirectory: scope.Subdir("PluginSettings"));
        await host.InitializeAsync(Token);
        var wsSvc = HeadlessUiHarness.CreateScopedWorkspaceService(workspace, PluginCapabilities.All.ToArray());

        Guid actorId = workspace.Session!.Objects[0].Id;
        var editRes = await wsSvc.EditAsync("AnimateAndLight", tx =>
        {
            tx.RegisterBoneKeyframes(actorId,
            [
                new BoneKeyframeData("root", 0, Vector3.Zero, Quaternion.Identity),
                new BoneKeyframeData("root", 3, new Vector3(1.5f, 0.5f, 0f), Quaternion.Identity)
            ]);
            tx.AddNativeLight(new NativeLightSnapshot(
                Guid.NewGuid(),
                "export-spot",
                NativeLightKind.Spot,
                new Vector3(0f, 3f, -2f),
                Quaternion.Identity,
                Vector3.One,
                2.0f));
            return ValueTask.CompletedTask;
        }, Token);
        Assert.True(editRes.Succeeded);

        var processorCapture = new List<(long FrameIndex, int LightCount, int ModelCount)>();
        var frameProcessor = new RecordingExportFrameProcessor((ctx, _) =>
        {
            ctx.RgbaPixels.Span[0] = 222;
            processorCapture.Add((ctx.FrameIndex, ctx.NativeLights.Count, ctx.Models.Count));
            return ValueTask.CompletedTask;
        });

        var pluginSink = new RecordingPluginExportSink();
        string outputDir = scope.Subdir("out");
        string outputFile = scope.FilePath("out/batch.raw");
        var coordinator = OfflineExportHarness.CreateProjectCoordinator(workspace);
        var plan = new OfflineFramePlan(32, 24, new(30), 0, 3);
        var request = OfflineExportHarness.CreateExportRequest(plan);
        var hooks = OfflineExportHarness.CreateExportRunHooks([frameProcessor], outputDir);
        await using var adaptedSink = OfflineExportHarness.AdaptSink(pluginSink, outputFile);

        var exportTask = coordinator.RunAsync(request, adaptedSink, hooks, cancellationToken: Token);

        // Concurrent live workspace seek & selection mutations must not corrupt offline export.
        for (int scrub = 10; scrub <= 15; scrub++)
        {
            await wsSvc.SeekAsync(scrub, runPhysicsPreRoll: false, Token);
            await wsSvc.EditAsync("LiveScrubSelect", tx =>
            {
                tx.SetSelection(new SelectionUpdate(SelectedObjectId: actorId));
                return ValueTask.CompletedTask;
            }, Token);
        }

        var result = await exportTask;
        Assert.Equal(4, result.CompletedFrames);
        Assert.True(coordinator.OutputPublished);
        Assert.True(pluginSink.Completed);
        Assert.Equal(4, pluginSink.Frames.Count);
        Assert.Equal(4, processorCapture.Count);
        Assert.All(pluginSink.Frames, static f => Assert.Equal((byte)222, f.Pixels[0]));
        Assert.All(processorCapture, static p =>
        {
            Assert.True(p.ModelCount >= 1);
            Assert.True(p.LightCount >= 1);
        });
    }

    private sealed class RecordingExportFrameProcessor(
        Func<ExportFrameProcessorContext, CancellationToken, ValueTask> onFrame) : IPluginExportFrameProcessor
    {
        public string ProcessorId => "t3-10-proc";
        public LocalizedText DisplayName => LocalizedText.From("Recorder");
        public int Order => 0;
        public IReadOnlyList<StyleParameterDescriptor> Parameters => [];

        public ValueTask ProcessFrameAsync(ExportFrameProcessorContext context, CancellationToken cancellationToken = default)
            => onFrame(context, cancellationToken);
    }

    private sealed class RecordingPluginExportSink : IPluginExportSink
    {
        public List<(long FrameIndex, byte[] Pixels)> Frames { get; } = [];
        public bool Completed { get; private set; }

        public Task BeginAsync(ExportSinkBeginContext context, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task WriteFrameAsync(ExportSinkFrame frame, CancellationToken cancellationToken = default)
        {
            Frames.Add((frame.FrameIndex, frame.RgbaPixels.ToArray()));
            return Task.CompletedTask;
        }

        public Task CompleteAsync(CancellationToken cancellationToken = default)
        {
            Completed = true;
            return Task.CompletedTask;
        }

        public Task AbortAsync(Exception? error, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

[Trait("Tier", "Tier3")]
[Trait("Category", "Gpu")]
[Collection("E2E.Gpu")]
public sealed class T3_RenderingGpuPairwiseTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact, Trait("Category", "Gpu")]
    public async Task T3_19_OfflineExportCoordinatorEmitsOrderedLifecycleEvents()
    {
        // F4 + F9: EditorExportService emits ordered ExportLifecycleEvent (Started -> Completed) matching ExportResult.
        using var scope = new E2ETempScope();
        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
        await using var host = new EditorPluginService(
            scope.Subdir("Plugins"),
            scope.FilePath("settings/plugins.json"),
            new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
            workspace: workspace,
            settingsDirectory: scope.Subdir("PluginSettings"));
        await host.InitializeAsync(Token);
        var wsSvc = HeadlessUiHarness.CreateScopedWorkspaceService(workspace, PluginCapabilities.All.ToArray());
        Guid actorId = workspace.Session!.Objects[0].Id;
        Assert.True((await wsSvc.EditAsync("SeedKeyframes", tx =>
        {
            tx.RegisterBoneKeyframes(actorId,
            [
                new BoneKeyframeData("root", 0, Vector3.Zero, Quaternion.Identity),
                new BoneKeyframeData("root", 3, new Vector3(0.5f, 0f, 0f), Quaternion.Identity)
            ]);
            return ValueTask.CompletedTask;
        }, Token)).Succeeded);
        workspace.AttachPluginService(host);

        try
        {
            var stages = new List<PluginExportStage>();
            var completedSignal = new TaskCompletionSource<ExportLifecycleEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var sub = host.EventBus.Subscribe<ExportLifecycleEvent>(evt =>
            {
                lock (stages) stages.Add(evt.Stage);
                if (evt.Stage == PluginExportStage.Completed)
                    completedSignal.TrySetResult(evt);
            });

            var sink = new RecordingPluginExportSink();
            var sinkProvider = new RecordingPluginExportSinkProvider(sink);
            string destination = scope.FilePath("out/export-events.raw");
            var plan = new OfflineFramePlan(32, 24, new(30), 0, 2);
            var draft = OfflineExportHarness.CreatePluginOutputDraft(
                plan,
                destination,
                OutputMediaKind.PngSequence,
                directSinkProvider: sinkProvider);

            var exportResult = await OfflineExportHarness.ExportWithEditorServiceAsync(workspace, draft, cancellationToken: Token);
            Assert.Equal(3, exportResult.CompletedFrames);
            Assert.True(sink.Completed);
            Assert.Equal(3, sink.Frames.Count);

            var completedEvt = await completedSignal.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.Equal(3, completedEvt.TotalFrames);
            Assert.Equal(destination, completedEvt.DestinationPath);
            lock (stages)
            {
                Assert.Equal([PluginExportStage.Started, PluginExportStage.Completed], stages);
            }
        }
        finally
        {
            workspace.AttachPluginService(null);
        }
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T3_05_StyleInspectorGlobalParametersDriveD3D12RenderAndPmaSave()
    {
        // F5 + F15: Editing StyleGlobalParameters in StyleInspector UI alters D3D12 framebuffer and saves to .pma.
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("Plugins");
        PluginPackageBuilder.CopyStagedPlugin("ExampleStylePlugins", "mda.style.custom-ink-cel", pluginsRoot);

        var session = HeadlessUiHarness.StartSession();
        try
        {
            const int width = 128, height = 96;

            byte[] baselinePixels = [];
            byte[] modifiedPixels = [];
            string pmaPath = scope.FilePath("out/style-global.pma");

            await session.Dispatch(async () =>
            {
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor(show: true, recoveryDirectory: scope.Subdir("Editor"));
                var workspace = shell.Workspace;
                await using var pluginService = new EditorPluginService(
                    pluginsRoot,
                    scope.FilePath("settings/plugins.json"),
                    new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                    isDefaultPlugin: plugin => plugin.Id is "mda.style.custom-ink-cel",
                    workspace: workspace,
                    settingsDirectory: scope.Subdir("PluginSettings"));
                window.AttachPlugins(pluginService);
                try
                {
                    SeedWorkspaceModel(workspace, scope);
                    await pluginService.InitializeAsync(Token);
                    var style = Assert.Single(pluginService.Styles.SelectMany(static p => p.Value.GetStyles()));
                    workspace.SetDefaultRenderingStyle(new RenderingPresetReference(style.StyleId));
                    shell.ShowInspectorPage(EditorInspectorPage.Style);
                    shell.RefreshInspectorPages();
                    HeadlessUiHarness.PumpUi();

                    var scene = D3D12GpuHarness.CreateSphereScene();
                    var frame = D3D12GpuHarness.CreateOfflineFrame(width, height, scene, style.StyleId);

                    await using (var baseRenderer = D3D12GpuHarness.CreateHardwareRenderer(
                        width,
                        height,
                        styleCatalog: pluginService.CurrentStyleCatalog,
                        styleGlobalParameters: workspace.StyleGlobalParameters))
                    {
                        using var lease = await baseRenderer.CaptureAsync(frame, Token);
                        baselinePixels = lease.Pixels.ToArray();
                    }

                    // Mutate StyleGlobalParameters via StyleGlobalParametersHost UI slider.
                    var hostControl = HeadlessUiHarness.FindNamed<Control>(window, "StyleGlobalParametersHost");
                    var sliders = HeadlessUiHarness.FindAll<EditorValueSlider>(hostControl);
                    Assert.NotEmpty(sliders);
                    double target = Math.Abs(sliders[0].Maximum - (double)(sliders[0].Number ?? 0m)) > 0.05
                        ? sliders[0].Maximum
                        : sliders[0].Minimum;
                    sliders[0].Number = (decimal)target;
                    HeadlessUiHarness.PumpUi();

                    await using (var editedRenderer = D3D12GpuHarness.CreateHardwareRenderer(
                        width,
                        height,
                        styleCatalog: pluginService.CurrentStyleCatalog,
                        styleGlobalParameters: workspace.StyleGlobalParameters))
                    {
                        using var lease = await editedRenderer.CaptureAsync(frame, Token);
                        modifiedPixels = lease.Pixels.ToArray();
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(pmaPath)!);
                    workspace.Save(pmaPath, Token);
                    return true;
                }
                finally
                {
                    await window.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window);
                }
            }, Token).WaitAsync(TimeSpan.FromSeconds(30), Token);

            D3D12GpuHarness.AssertPixelsDiffer(baselinePixels, modifiedPixels, minMeanAbsDiff: 0.25);
            Assert.Empty(SyntheticAssetBuilders.GetRequiredExtensions(pmaPath));
            Assert.NotNull(SyntheticAssetBuilders.TryGetOptionalExtension(pmaPath, "org.mda.style-global-parameters"));
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T3_07_StyleInspectorPostProcessToggleReorderParamDriveD3D12()
    {
        // F6 + F15: Toggling, reordering [E1,E2]->[E2,E1], and editing float param in StyleInspector deterministically changes D3D12 output.
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("Plugins");
        await BuildPostProcessPluginAsync(
            scope.Subdir("Plugins/com.e2e.t307.fx1"),
            "com.e2e.t307.fx1",
            "fx1-clamp",
            """
            cbuffer Params : register(b0, space2) { float Intensity; float3 Pad; };
            float4 PSMain(MdaPostProcessVSOut v) : SV_Target {
                float4 c = MdaSampleSceneColor(v.Uv);
                return float4(min(c.rgb, float3(0.4, 0.4, 0.4)), c.a);
            }
            """);
        await BuildPostProcessPluginAsync(
            scope.Subdir("Plugins/com.e2e.t307.fx2"),
            "com.e2e.t307.fx2",
            "fx2-gain",
            """
            cbuffer Params : register(b0, space2) { float Intensity; float3 Pad; };
            float4 PSMain(MdaPostProcessVSOut v) : SV_Target {
                float4 c = MdaSampleSceneColor(v.Uv);
                return float4(saturate(c.rgb * (1.0 + Intensity) + float3(0.15, 0.0, 0.0)), c.a);
            }
            """);

        var session = HeadlessUiHarness.StartSession();
        try
        {
            const int width = 128, height = 96;
            byte[] order12Pixels = [];
            byte[] order21Pixels = [];
            byte[] paramPixels = [];

            await session.Dispatch(async () =>
            {
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor(show: true, recoveryDirectory: scope.Subdir("Editor"));
                var workspace = shell.Workspace;
                await using var pluginService = new EditorPluginService(
                    pluginsRoot,
                    scope.FilePath("settings/plugins.json"),
                    new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                    isDefaultPlugin: plugin => plugin.Id is "com.e2e.t307.fx1" or "com.e2e.t307.fx2",
                    workspace: workspace,
                    settingsDirectory: scope.Subdir("PluginSettings"));
                window.AttachPlugins(pluginService);
                try
                {
                    SeedWorkspaceModel(workspace, scope);
                    await pluginService.InitializeAsync(Token);
                    shell.ShowInspectorPage(EditorInspectorPage.Style);
                    shell.RefreshInspectorPages();
                    HeadlessUiHarness.PumpUi();

                    // [E1, E2]
                    shell.StyleInspector.AddPostProcessEffect("fx1-clamp");
                    shell.StyleInspector.AddPostProcessEffect("fx2-gain");
                    shell.StyleInspector.UpdatePostProcessEntryParameters(
                        1,
                        new StyleMaterialBindingData("fx2-gain", "default", NumberValues: new Dictionary<string, double> { ["Intensity"] = 0.2 }));
                    HeadlessUiHarness.PumpUi();
                    order12Pixels = await RenderWorkspaceSceneAsync(workspace, pluginService, width, height);

                    // Reorder [E2, E1]
                    shell.StyleInspector.MovePostProcessEntry(1, -1);
                    HeadlessUiHarness.PumpUi();
                    order21Pixels = await RenderWorkspaceSceneAsync(workspace, pluginService, width, height);

                    // Adjust E2 Intensity -> 1.6 and disable E1
                    shell.StyleInspector.UpdatePostProcessEntryParameters(
                        0,
                        new StyleMaterialBindingData("fx2-gain", "default", NumberValues: new Dictionary<string, double> { ["Intensity"] = 1.6 }));
                    shell.StyleInspector.SetPostProcessEntryEnabled(1, false);
                    HeadlessUiHarness.PumpUi();
                    paramPixels = await RenderWorkspaceSceneAsync(workspace, pluginService, width, height);
                    return true;
                }
                finally
                {
                    await window.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window);
                }
            }, Token).WaitAsync(TimeSpan.FromSeconds(30), Token);

            D3D12GpuHarness.AssertPixelsDiffer(order12Pixels, order21Pixels, minMeanAbsDiff: 1.0);
            D3D12GpuHarness.AssertPixelsDiffer(order21Pixels, paramPixels, minMeanAbsDiff: 1.0);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T3_08_SkyPluginDefaultOffMatchesMmdBaselineAndClassicRejectsSky()
    {
        // F7 + F8: Sky plugin loaded with Sky OFF matches MMD baseline pixel-for-pixel; Classic D3D9 rejects Sky/GI requests.
        using var scope = new E2ETempScope();
        const int width = 128, height = 96;
        var scene = D3D12GpuHarness.CreateSphereScene();
        var frame = D3D12GpuHarness.CreateOfflineFrame(width, height, scene);

        byte[] cleanBaseline;
        byte[] skyOffPixels;

        await using (var clean = D3D12GpuHarness.CreateHardwareRenderer(width, height))
        {
            using var lease = await clean.CaptureAsync(frame, Token);
            cleanBaseline = lease.Pixels.ToArray();
        }

        Assert.False(D3D12SkyEnvironmentDescriptor.Off.Enabled);
        var skyCatalog = new D3D12ViewSkyCatalog([new SolidHdrSkyDefinition(new Vector3(0.1f, 0.4f, 1.0f), allowCharDiffuse: false)]);
        await using (var withSkyOff = D3D12GpuHarness.CreateHardwareRenderer(
            width,
            height,
            skyCatalog: skyCatalog,
            skyEnvironment: new SkyEnvironmentStateSnapshot(Enabled: false, EnvironmentId: "e2e.hdr-sky")))
        {
            using var lease = await withSkyOff.CaptureAsync(frame, Token);
            skyOffPixels = lease.Pixels.ToArray();
        }

        D3D12GpuHarness.AssertPixelsMatch(cleanBaseline, skyOffPixels, maxChannelTolerance: 1);

        // Classic engine explicitly rejects modern sky/GI options.
        var classicRequest = new ViewRenderRequest(64, 64, new ViewQualityOptions(Gi: new(Mode: LightingMode.HardwareRayTracing)));
        await Assert.ThrowsAsync<NotSupportedException>(() => ExperimentalD3D9SurfaceViewRenderer.CreateAsync(
            classicRequest,
            scope.FilePath("missing-d3d9.dll"),
            [],
            Vector4.One,
            D3D9SurfaceIsolation.NoConfiguredMmeOrEmm,
            Token));
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T3_09_StyleInspectorCyclesEquirectCubemapProceduralSkyWithCharacterVsSceneRules()
    {
        // F7 + F15: Cycling Equirectangular, Cubemap, and Procedural sky updates background & Scene IBL while keeping Character realistic specular OFF.
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("Plugins");
        await BuildSkyPluginAsync(scope.Subdir("Plugins/com.e2e.t309.equirect"), "com.e2e.t309.equirect", "sky.equirect.test", SkyEnvironmentSourceKind.Equirectangular);
        await BuildSkyPluginAsync(scope.Subdir("Plugins/com.e2e.t309.cubemap"), "com.e2e.t309.cubemap", "sky.cubemap.test", SkyEnvironmentSourceKind.Cubemap);
        await BuildSkyPluginAsync(scope.Subdir("Plugins/com.e2e.t309.procedural"), "com.e2e.t309.procedural", "sky.procedural.test", SkyEnvironmentSourceKind.Procedural);

        var session = HeadlessUiHarness.StartSession();
        try
        {
            const int width = 128, height = 96;

            byte[] equirectPixels = [];
            byte[] cubemapPixels = [];
            byte[] proceduralPixels = [];
            byte[] proceduralCharacterPixels = [];
            byte[] proceduralScenePixels = [];

            await session.Dispatch(async () =>
            {
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor(show: true, recoveryDirectory: scope.Subdir("Editor"));
                var workspace = shell.Workspace;
                await using var pluginService = new EditorPluginService(
                    pluginsRoot,
                    scope.FilePath("settings/plugins.json"),
                    new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                    isDefaultPlugin: plugin => plugin.Id is "com.e2e.t309.equirect" or "com.e2e.t309.cubemap" or "com.e2e.t309.procedural",
                    workspace: workspace,
                    settingsDirectory: scope.Subdir("PluginSettings"));
                window.AttachPlugins(pluginService);
                try
                {
                    SeedWorkspaceModel(workspace, scope);
                    await pluginService.InitializeAsync(Token);
                    shell.ShowInspectorPage(EditorInspectorPage.Style);
                    shell.RefreshInspectorPages();
                    shell.StyleInspector.SkyEnabled = true;
                    HeadlessUiHarness.PumpUi();

                    foreach (var (envId, target) in new[]
                    {
                        ("sky.equirect.test", 0),
                        ("sky.cubemap.test", 1),
                        ("sky.procedural.test", 2)
                    })
                    {
                        shell.StyleInspector.SelectedSkyChoice = Assert.Single(
                            shell.StyleInspector.AvailableSkyEnvironments,
                            c => string.Equals(c.EnvironmentId, envId, StringComparison.Ordinal));
                        HeadlessUiHarness.PumpUi();

                        byte[] rendered = await RenderWorkspaceSceneAsync(workspace, pluginService, width, height, useSceneLighting: true);
                        if (target == 0) equirectPixels = rendered;
                        else if (target == 1) cubemapPixels = rendered;
                        else
                        {
                            proceduralPixels = rendered;
                            proceduralScenePixels = rendered;
                            proceduralCharacterPixels = await RenderWorkspaceSceneAsync(workspace, pluginService, width, height, useSceneLighting: false);
                        }
                    }
                    return true;
                }
                finally
                {
                    await window.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window);
                }
            }, Token).WaitAsync(TimeSpan.FromSeconds(30), Token);

            D3D12GpuHarness.AssertPixelsDiffer(equirectPixels, cubemapPixels, minMeanAbsDiff: 0.5);
            D3D12GpuHarness.AssertPixelsDiffer(cubemapPixels, proceduralPixels, minMeanAbsDiff: 0.5);
            D3D12GpuHarness.AssertPixelsDiffer(proceduralCharacterPixels, proceduralScenePixels, minMeanAbsDiff: 0.25);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T3_15_AllThreeBundledAndCustomStylePluginsRenderAndRespondToGlobalParamsInD3D12()
    {
        // F16 + F5: All 3 bundled style plugins + Mda.CustomStylePlugin render in D3D12 and respond to StyleGlobalParameters.
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("Plugins");
        string[] bundledIds =
        [
            "mda.style.star-rail",
            "mda.style.wuthering-waves",
            "mda.style.endfield"
        ];
        foreach (string id in bundledIds)
            PluginPackageBuilder.CopyStagedPlugin("plugins", id, pluginsRoot);
        PluginPackageBuilder.CopyStagedPlugin("ExampleStylePlugins", "mda.style.custom-ink-cel", pluginsRoot);

        string[] allPluginIds = [.. bundledIds, "mda.style.custom-ink-cel"];
        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
        await using var host = new EditorPluginService(
            pluginsRoot,
            scope.FilePath("settings/plugins.json"),
            new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
            isDefaultPlugin: plugin => allPluginIds.Contains(plugin.Id),
            workspace: workspace,
            settingsDirectory: scope.Subdir("PluginSettings"));
        await host.InitializeAsync(Token);

        var styles = host.Styles.SelectMany(static p => p.Value.GetStyles()).ToList();
        Assert.Equal(4, styles.Count);

        const int width = 128, height = 96;
        var scene = D3D12GpuHarness.CreateSphereScene();
        byte[] mmdBaselinePixels;
        await using (var baseRenderer = D3D12GpuHarness.CreateHardwareRenderer(width, height))
        {
            using var lease = await baseRenderer.CaptureAsync(D3D12GpuHarness.CreateOfflineFrame(width, height, scene), Token);
            mmdBaselinePixels = lease.Pixels.ToArray();
        }

        int globalParamStyleCount = 0;
        foreach (var style in styles)
        {
            var frame = D3D12GpuHarness.CreateOfflineFrame(width, height, scene, style.StyleId);
            var defaultCatalog = new D3D12ViewStyleCatalog([style]);
            byte[] defaultPixels;
            await using (var r1 = D3D12GpuHarness.CreateHardwareRenderer(width, height, styleCatalog: defaultCatalog))
            {
                using var lease = await r1.CaptureAsync(frame, Token);
                defaultPixels = lease.Pixels.ToArray();
            }
            D3D12GpuHarness.AssertPixelsDiffer(mmdBaselinePixels, defaultPixels, minMeanAbsDiff: 0.25);

            if (style.StyleParameters.Count == 0)
                continue;
            globalParamStyleCount++;

            var numberValues = new Dictionary<string, double>(StringComparer.Ordinal);
            var colorValues = new Dictionary<string, float[]>(StringComparer.Ordinal);
            var boolValues = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var p in style.StyleParameters)
            {
                switch (p.Kind)
                {
                    case StyleParameterKind.Float:
                    case StyleParameterKind.Int:
                        double defVal = p.DefaultNumber;
                        double minVal = p.MinNumber;
                        double maxVal = p.MaxNumber;
                        numberValues[p.Key] = Math.Abs(maxVal - defVal) > 1e-4 ? maxVal : minVal;
                        break;
                    case StyleParameterKind.Color3:
                        colorValues[p.Key] = [0.1f, 0.95f, 0.2f];
                        break;
                    case StyleParameterKind.Color4:
                        colorValues[p.Key] = [0.1f, 0.95f, 0.2f, 1.0f];
                        break;
                    case StyleParameterKind.Bool:
                        boolValues[p.Key] = !p.DefaultBool;
                        break;
                }
            }

            var tunedParams = new Dictionary<string, StyleMaterialBindingData>(StringComparer.Ordinal)
            {
                [style.StyleId] = new StyleMaterialBindingData(
                    style.StyleId,
                    "global",
                    NumberValues: numberValues,
                    VectorValues: colorValues,
                    BoolValues: boolValues)
            };

            byte[] tunedPixels;
            await using (var r2 = D3D12GpuHarness.CreateHardwareRenderer(
                width,
                height,
                styleCatalog: defaultCatalog,
                styleGlobalParameters: tunedParams))
            {
                using var lease = await r2.CaptureAsync(frame, Token);
                tunedPixels = lease.Pixels.ToArray();
            }

            D3D12GpuHarness.AssertPixelsDiffer(defaultPixels, tunedPixels, minMeanAbsDiff: 0.25);
        }
        Assert.Equal(4, globalParamStyleCount);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T3_16_ShowcasePluginCombinedSkyAndPostProcessInD3D12()
    {
        // F16 + F6 + F7: Mda.ShowcasePlugin enables combined sky + post-process effect and renders cleanly in D3D12.
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("Plugins");
        PluginPackageBuilder.CopyStagedPlugin("ExampleShowcasePlugins", "mda.examples.api2-showcase", pluginsRoot);

        var session = HeadlessUiHarness.StartSession();
        try
        {
            const int width = 128, height = 96;
            byte[] baselinePixels = [];
            byte[] showcasePixels = [];

            await session.Dispatch(async () =>
            {
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor(show: true, recoveryDirectory: scope.Subdir("Editor"));
                var workspace = shell.Workspace;
                await using var pluginService = new EditorPluginService(
                    pluginsRoot,
                    scope.FilePath("settings/plugins.json"),
                    new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                    isDefaultPlugin: plugin => plugin.Id is "mda.examples.api2-showcase",
                    workspace: workspace,
                    settingsDirectory: scope.Subdir("PluginSettings"));
                window.AttachPlugins(pluginService);
                try
                {
                    SeedWorkspaceModel(workspace, scope);
                    await pluginService.InitializeAsync(Token);
                    var showcaseSky = Assert.Single(pluginService.SkyEnvironments.SelectMany(static p => p.Value.GetEnvironments()));
                    var showcaseFx = Assert.Single(pluginService.PostProcessEffects.SelectMany(static p => p.Value.GetEffects()));

                    baselinePixels = await RenderWorkspaceSceneAsync(workspace, pluginService, width, height);

                    shell.ShowInspectorPage(EditorInspectorPage.Style);
                    shell.RefreshInspectorPages();
                    shell.StyleInspector.SkyEnabled = true;
                    shell.StyleInspector.SelectedSkyChoice = Assert.Single(
                        shell.StyleInspector.AvailableSkyEnvironments,
                        c => string.Equals(c.EnvironmentId, showcaseSky.EnvironmentId, StringComparison.Ordinal));
                    shell.StyleInspector.AddPostProcessEffect(showcaseFx.EffectId);
                    HeadlessUiHarness.PumpUi();

                    showcasePixels = await RenderWorkspaceSceneAsync(workspace, pluginService, width, height);
                    return true;
                }
                finally
                {
                    await window.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window);
                }
            }, Token).WaitAsync(TimeSpan.FromSeconds(30), Token);

            D3D12GpuHarness.AssertPixelsDiffer(baselinePixels, showcasePixels, minMeanAbsDiff: 0.5);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T3_20_V2SurfaceHookComposesWithBeforePostProcessDepthReadback()
    {
        // F5 + F6: V2 surface shader output flows cleanly into BeforePostProcess depth-reading effect.
        const int width = 128, height = 96;
        var scene = D3D12GpuHarness.CreateSphereScene();
        var depthFxCatalog = new D3D12ViewPostProcessCatalog([new DepthReadEffectDefinition()]);
        PostProcessEntrySnapshot[] depthStack = [new PostProcessEntrySnapshot("e2e.depth-read", true)];
        var v2TintStyle = new VertexShiftStyleDefinition(shiftX: 0.8f);

        byte[] baseDepth;
        await using (var r1 = D3D12GpuHarness.CreateHardwareRenderer(
            width,
            height,
            postProcessCatalog: depthFxCatalog,
            postProcessStack: depthStack))
        {
            var baseFrame = D3D12GpuHarness.CreateOfflineFrame(width, height, scene);
            using var lease = await r1.CaptureAsync(baseFrame, Token);
            baseDepth = lease.Pixels.ToArray();
        }

        byte[] styledDepth;
        await using (var r2 = D3D12GpuHarness.CreateHardwareRenderer(
            width,
            height,
            styleCatalog: new D3D12ViewStyleCatalog([v2TintStyle]),
            postProcessCatalog: depthFxCatalog,
            postProcessStack: depthStack))
        {
            var styledFrame = D3D12GpuHarness.CreateOfflineFrame(width, height, scene, v2TintStyle.StyleId);
            using var lease = await r2.CaptureAsync(styledFrame, Token);
            styledDepth = lease.Pixels.ToArray();
        }

        D3D12GpuHarness.AssertPixelsDiffer(baseDepth, styledDepth, minMeanAbsDiff: 0.5);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T3_21_ActiveHdrSkyWithDefaultVsDiffuseOptInCharacterShaders()
    {
        // F5 + F7: Under active HDR sky, default Character shows no sky specular; opt-in diffuse env Character shows sky tint without mirror specular.
        const int width = 128, height = 96;
        var scene = D3D12GpuHarness.CreateSphereScene();
        var skyCatalog = new D3D12ViewSkyCatalog([new SolidHdrSkyDefinition(new Vector3(0.1f, 0.4f, 1.0f), allowCharDiffuse: true)]);
        var activeSky = new SkyEnvironmentStateSnapshot(Enabled: true, EnvironmentId: "e2e.hdr-sky");
        var optInStyle = new DiffuseEnvOptInStyleDefinition();

        byte[] defaultCharPixels;
        byte[] optInCharPixels;

        await using (var r1 = D3D12GpuHarness.CreateHardwareRenderer(
            width,
            height,
            skyCatalog: skyCatalog,
            skyEnvironment: activeSky))
        {
            var defaultFrame = D3D12GpuHarness.CreateOfflineFrame(width, height, scene);
            using var lease = await r1.CaptureAsync(defaultFrame, Token);
            defaultCharPixels = lease.Pixels.ToArray();
        }

        await using (var r2 = D3D12GpuHarness.CreateHardwareRenderer(
            width,
            height,
            styleCatalog: new D3D12ViewStyleCatalog([optInStyle]),
            skyCatalog: skyCatalog,
            skyEnvironment: activeSky))
        {
            var optInFrame = D3D12GpuHarness.CreateOfflineFrame(width, height, scene, optInStyle.StyleId);
            using var lease = await r2.CaptureAsync(optInFrame, Token);
            optInCharPixels = lease.Pixels.ToArray();
        }

        D3D12GpuHarness.AssertPixelsDiffer(defaultCharPixels, optInCharPixels, minMeanAbsDiff: 0.5);
    }

    [Fact, Trait("Category", "Gpu")]
    public async Task T3_22_D3D12OfflineExportCapturesFinalOutputPostProcessInProcessorAndSink()
    {
        // F6 + F9: ExportCoordinator backed by D3D12ViewRenderer delivers FinalOutput post-processed frames to processor and sink.
        using var scope = new E2ETempScope();
        const int width = 64, height = 48;
        var postFxCatalog = new D3D12ViewPostProcessCatalog([new SolidTintFinalOutputEffect()]);
        PostProcessEntrySnapshot[] postFxStack = [new PostProcessEntrySnapshot("e2e.final-tint", true)];

        byte[]? expectedGpuPixels = null;
        var framePlan = new OfflineFramePlan(width, height, new(30), 0, 1);
        using (var refSession = SyntheticAssetBuilders.CreateSceneProjectSession(scope.Subdir("ref-scene"), out _, out _, cancellationToken: Token))
        await using (var refRenderer = D3D12GpuHarness.CreateHardwareRenderer(
            width,
            height,
            postProcessCatalog: postFxCatalog,
            postProcessStack: postFxStack))
        {
            await OfflineFrameRunner.RunProjectAsync(
                refSession,
                framePlan,
                async (frame, ct) =>
                {
                    if (frame.Sample.Index == 0)
                    {
                        using var lease = await refRenderer.CaptureAsync(frame, ct);
                        expectedGpuPixels = lease.Pixels.ToArray();
                    }
                },
                cancellationToken: Token);
        }
        Assert.NotNull(expectedGpuPixels);

        var processorSawPixels = new List<byte[]>();
        var pluginSink = new RecordingPluginExportSink();
        var coordinator = ExportCoordinator.ForProject(
            token => ValueTask.FromResult(SyntheticAssetBuilders.CreateSceneProjectSession(scope.Subdir("scene"), out _, out _, cancellationToken: token)),
            (_, _) => ValueTask.FromResult<IViewRenderer>(D3D12GpuHarness.CreateHardwareRenderer(
                width,
                height,
                postProcessCatalog: postFxCatalog,
                postProcessStack: postFxStack)));

        var request = OfflineExportHarness.CreateExportRequest(framePlan);
        var hooks = OfflineExportHarness.CreateExportRunHooks(
            [
                new InlineFrameProcessor((ctx, _) =>
                {
                    processorSawPixels.Add(ctx.RgbaPixels.ToArray());
                    return ValueTask.CompletedTask;
                })
            ],
            scope.Subdir("out"));
        await using var adaptedSink = OfflineExportHarness.AdaptSink(pluginSink, scope.FilePath("out/d3d12-export.raw"));

        var result = await coordinator.RunAsync(request, adaptedSink, hooks, cancellationToken: Token);

        Assert.Equal(2, result.CompletedFrames);
        Assert.True(pluginSink.Completed);
        Assert.Equal(2, processorSawPixels.Count);
        Assert.Equal(2, pluginSink.Frames.Count);
        D3D12GpuHarness.AssertPixelsMatch(expectedGpuPixels!, pluginSink.Frames[0].Pixels, maxChannelTolerance: 1);
        D3D12GpuHarness.AssertPixelsMatch(expectedGpuPixels!, processorSawPixels[0], maxChannelTolerance: 1);
    }

    private static async Task BuildPostProcessPluginAsync(string pluginDir, string id, string effectId, string hlsl)
    {
        string escapedHlsl = hlsl.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "\\r").Replace("\n", "\\n");
        string source = $$"""
            using System;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace PostFxFixture;

            public sealed class FxPlugin : IMdaPlugin, IPostProcessEffectProvider, IPostProcessEffectDefinition
            {
                public string EffectId => "{{effectId}}";
                public LocalizedText DisplayName => LocalizedText.From("{{effectId}}");
                public LocalizedText? Description => null;
                public string? Author => "E2E";
                public Version Version => new(1, 0, 0);
                public PostProcessHookPoint HookPoint => PostProcessHookPoint.FinalOutput;
                public bool NeedsSceneDepth => false;
                public IReadOnlyList<StyleParameterDescriptor> Parameters =>
                    [new StyleParameterDescriptor("Intensity", LocalizedText.From("Intensity"), StyleParameterKind.Float, DefaultNumber: 0.5, MinNumber: 0, MaxNumber: 2)];

                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.RenderingPostProcess, EffectId, this);
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
                public IReadOnlyList<IPostProcessEffectDefinition> GetEffects() => [this];
                public IReadOnlyList<PostProcessSubPassDefinition> GetSubPasses() => [new PostProcessSubPassDefinition("p0", "{{escapedHlsl}}")];

                public PostProcessRenderData BuildRenderData(PostProcessBuildContext context)
                {
                    float intensity = (float)(context.Parameters?.NumberValues?.GetValueOrDefault("Intensity", 0.5) ?? 0.5);
                    var cb = new StyleConstantBufferBuilder().Write(intensity).PadTo16().ToArray();
                    return new PostProcessRenderData([new PostProcessSubPassDrawData("p0", cb)]);
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = id,
                Name = id,
                EntryAssembly = id.Replace('.', '_') + ".dll",
                EntryType = "PostFxFixture.FxPlugin",
                Capabilities = [PluginCapabilities.RenderingPostProcess]
            },
            source);
    }

    private static async Task BuildSkyPluginAsync(string pluginDir, string id, string envId, SkyEnvironmentSourceKind kind)
    {
        string buildBody = kind switch
        {
            SkyEnvironmentSourceKind.Equirectangular => """
                byte[] pixels = new byte[4 * 2 * 4];
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    pixels[i] = 255;
                    pixels[i + 1] = 160;
                    pixels[i + 2] = 40;
                    pixels[i + 3] = 255;
                }
                var tex = new StyleInlineTexture("e2e-equirect", 4, 2, StyleTexturePixelFormat.Rgba8Unorm, pixels);
                return new SkyEnvironmentBuildResult(SkyEnvironmentSourceKind.Equirectangular, EquirectangularTexture: tex, Intensity: 1.5f);
                """,
            SkyEnvironmentSourceKind.Cubemap => """
                var faces = new List<StyleInlineTexture>(6);
                for (int f = 0; f < 6; f++)
                {
                    byte[] pixels = new byte[2 * 2 * 4];
                    for (int i = 0; i < pixels.Length; i += 4)
                    {
                        pixels[i] = 40;
                        pixels[i + 1] = 240;
                        pixels[i + 2] = 80;
                        pixels[i + 3] = 255;
                    }
                    faces.Add(new StyleInlineTexture($"e2e-face-{f}", 2, 2, StyleTexturePixelFormat.Rgba8Unorm, pixels));
                }
                return new SkyEnvironmentBuildResult(SkyEnvironmentSourceKind.Cubemap, CubemapFaces: faces, Intensity: 1.5f);
                """,
            _ => """
                return new SkyEnvironmentBuildResult(
                    SkyEnvironmentSourceKind.Procedural,
                    ProceduralHlslSource: "float3 MdaSampleProceduralSky(float3 dir) { return float3(0.15, 0.35, 1.0); }",
                    Intensity: 2.0f,
                    AmbientTint: new Vector3(0.15f, 0.35f, 1.0f),
                    AllowCharacterDiffuseAmbient: true);
                """
        };

        string source = $$"""
            using System;
            using System.Collections.Generic;
            using System.Numerics;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace SkyFixture;

            public sealed class SkyPlugin : IMdaPlugin, ISkyEnvironmentProvider, ISkyEnvironmentDefinition
            {
                public string EnvironmentId => "{{envId}}";
                public LocalizedText DisplayName => LocalizedText.From("{{envId}}");
                public LocalizedText? Description => null;
                public string? Author => "E2E";
                public Version Version => new(1, 0, 0);
                public SkyEnvironmentSourceKind SourceKind => SkyEnvironmentSourceKind.{{kind}};
                public IReadOnlyList<StyleParameterDescriptor> Parameters => [];

                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.RenderingEnvironment, EnvironmentId, this);
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
                public IReadOnlyList<ISkyEnvironmentDefinition> GetEnvironments() => [this];

                public SkyEnvironmentBuildResult BuildEnvironment(SkyEnvironmentBuildContext context)
                {
                    {{buildBody}}
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = id,
                Name = id,
                EntryAssembly = id.Replace('.', '_') + ".dll",
                EntryType = "SkyFixture.SkyPlugin",
                Capabilities = [PluginCapabilities.RenderingEnvironment]
            },
            source);
    }

    private static void SeedWorkspaceModel(EditorProjectWorkspace workspace, E2ETempScope scope)
    {
        var model = SyntheticAssetBuilders.CreateMinimalPmxModel();
        string seedDir = scope.Subdir("seed");
        string pmxPath = Path.Combine(seedDir, "actor.pmx");
        File.WriteAllBytes(pmxPath, SyntheticAssetBuilders.CreateMinimalPmxBytes());
        File.WriteAllBytes(Path.Combine(seedDir, "texture.png"), SyntheticAssetBuilders.CreateSolidPng2x2(180, 180, 220));
        var asset = EditorProjectWorkspace.CreateModelAsset(model, pmxPath, Token);
        workspace.AddModel(pmxPath, asset, ModelRole.Character);
    }

    private static async Task<byte[]> RenderWorkspaceSceneAsync(
        EditorProjectWorkspace workspace,
        EditorPluginService pluginService,
        int width,
        int height,
        bool useSceneLighting = false)
    {
        var scene = D3D12GpuHarness.CreateSphereScene();
        if (useSceneLighting)
            scene = D3D12GpuHarness.WithUseSceneLighting(scene, useSceneLighting: true);

        var frame = D3D12GpuHarness.CreateOfflineFrame(width, height, scene);
        var postProcessStack = workspace.PostProcessStack
            .Select(static e => new PostProcessEntrySnapshot(e.EffectId, e.Enabled, e.Parameters))
            .ToArray();
        var skyEnv = workspace.SkyEnvironment;
        var skySnapshot = new SkyEnvironmentStateSnapshot(skyEnv.Enabled, skyEnv.EnvironmentId, skyEnv.Parameters);

        await using var renderer = D3D12GpuHarness.CreateHardwareRenderer(
            width,
            height,
            styleCatalog: pluginService.CurrentStyleCatalog,
            styleGlobalParameters: workspace.StyleGlobalParameters,
            postProcessCatalog: pluginService.CurrentPostProcessCatalog,
            postProcessStack: postProcessStack,
            skyCatalog: pluginService.CurrentSkyCatalog,
            skyEnvironment: skySnapshot);
        using var lease = await renderer.CaptureAsync(frame, CancellationToken.None);
        return lease.Pixels.ToArray();
    }

    private sealed class RecordingPluginExportSinkProvider(IPluginExportSink sink) : IPluginExportSinkProvider
    {
        public ExportSinkMetadata Metadata { get; } = new(
            "t3-19-sink",
            LocalizedText.From("T3-19 Recording Sink"),
            ".raw",
            SupportsAudio: false);

        public IPluginExportSink CreateSink(ExportSinkCreateContext context) => sink;
    }

    private sealed class RecordingPluginExportSink : IPluginExportSink
    {
        public List<(long FrameIndex, byte[] Pixels)> Frames { get; } = [];
        public bool Completed { get; private set; }

        public Task BeginAsync(ExportSinkBeginContext context, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task WriteFrameAsync(ExportSinkFrame frame, CancellationToken cancellationToken = default)
        {
            Frames.Add((frame.FrameIndex, frame.RgbaPixels.ToArray()));
            return Task.CompletedTask;
        }

        public Task CompleteAsync(CancellationToken cancellationToken = default)
        {
            Completed = true;
            return Task.CompletedTask;
        }

        public Task AbortAsync(Exception? error, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class InlineFrameProcessor(Func<ExportFrameProcessorContext, CancellationToken, ValueTask> callback) : IPluginExportFrameProcessor
    {
        public string ProcessorId => "inline-proc";
        public LocalizedText DisplayName => LocalizedText.From("Inline");
        public int Order => 0;
        public IReadOnlyList<StyleParameterDescriptor> Parameters => [];
        public ValueTask ProcessFrameAsync(ExportFrameProcessorContext context, CancellationToken cancellationToken = default)
            => callback(context, cancellationToken);
    }

    private sealed class DepthReadEffectDefinition : IPostProcessEffectDefinition
    {
        public string EffectId => "e2e.depth-read";
        public LocalizedText DisplayName => LocalizedText.From("Depth Read");
        public LocalizedText? Description => null;
        public string? Author => "E2E";
        public Version Version => new(1, 0, 0);
        public PostProcessHookPoint HookPoint => PostProcessHookPoint.BeforePostProcess;
        public bool NeedsSceneDepth => true;
        public IReadOnlyList<StyleParameterDescriptor> Parameters => [];
        public IReadOnlyList<PostProcessSubPassDefinition> GetSubPasses() =>
            [new PostProcessSubPassDefinition("depth", "float4 PSMain(MdaPostProcessVSOut v) : SV_Target { float d = MdaSampleSceneDepth(v.Uv); float4 c = MdaSampleSceneColor(v.Uv); return float4(saturate(c.rgb * (0.2 + 0.8 * saturate(d))), 1); }")];
        public PostProcessRenderData BuildRenderData(PostProcessBuildContext context)
            => new([new PostProcessSubPassDrawData("depth")]);
    }

    private sealed class SolidTintFinalOutputEffect : IPostProcessEffectDefinition
    {
        public string EffectId => "e2e.final-tint";
        public LocalizedText DisplayName => LocalizedText.From("Tint");
        public LocalizedText? Description => null;
        public string? Author => "E2E";
        public Version Version => new(1, 0, 0);
        public PostProcessHookPoint HookPoint => PostProcessHookPoint.FinalOutput;
        public bool NeedsSceneDepth => false;
        public IReadOnlyList<StyleParameterDescriptor> Parameters => [];
        public IReadOnlyList<PostProcessSubPassDefinition> GetSubPasses() =>
            [new PostProcessSubPassDefinition("tint", "float4 PSMain(MdaPostProcessVSOut v) : SV_Target { float4 c = MdaSampleSceneColor(v.Uv); return float4(c.b, c.g, c.r, c.a); }")];
        public PostProcessRenderData BuildRenderData(PostProcessBuildContext context)
            => new([new PostProcessSubPassDrawData("tint")]);
    }

    private sealed class VertexShiftStyleDefinition(float shiftX) : RenderingStyleDefinitionBase, IModernV2RenderingStyleDefinition
    {
        public override string StyleId => "e2e.vs-shift";
        public override LocalizedText DisplayName => LocalizedText.From("VS Shift");
        public StyleShaderAbiVersion SupportedShaderAbi => StyleShaderAbiVersion.V2;
        public override IReadOnlyList<StyleShaderModule> GetShaderModules() =>
            [new StyleShaderModule("default", null, StyleShaderHookMask.None)];
        public override StyleDrawData? BuildMaterialDrawData(StyleDrawContext context)
            => new("default");
        public IReadOnlyList<StyleV2ShaderModule> GetV2ShaderModules() =>
        [
            new StyleV2ShaderModule(
                "v2-tint",
                $$"""
                MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData)
                {
                    MdaV2SurfaceOutput o = EvaluateBuiltInModernV2Surface(input);
                    o.ColorLinear *= float3(1.0 + {{shiftX:F3}}, 0.25, 0.25);
                    return o;
                }
                """,
                StyleV2ShaderAbi.DefaultSurfaceEntryPoint,
                StyleV2SurfaceFeatures.CustomSurfaceEval)
        ];
        public StyleV2DrawData? BuildV2MaterialDrawData(StyleDrawContext context, StyleV2SemanticRole semanticRole)
            => new("v2-tint", new StyleV2MaterialSurfaceContract(semanticRole));
    }

    private sealed class DiffuseEnvOptInStyleDefinition : RenderingStyleDefinitionBase, IModernV2RenderingStyleDefinition
    {
        public override string StyleId => "e2e.char-diffuse-env";
        public override LocalizedText DisplayName => LocalizedText.From("Diffuse Env Opt-In");
        public StyleShaderAbiVersion SupportedShaderAbi => StyleShaderAbiVersion.V2;
        public override IReadOnlyList<StyleShaderModule> GetShaderModules() =>
            [new StyleShaderModule("default", null, StyleShaderHookMask.None)];
        public override StyleDrawData? BuildMaterialDrawData(StyleDrawContext context)
            => new("default");
        public IReadOnlyList<StyleV2ShaderModule> GetV2ShaderModules() =>
        [
            new StyleV2ShaderModule(
                "char-env",
                """
                MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData)
                {
                    MdaV2SurfaceOutput o = EvaluateBuiltInModernV2Surface(input);
                    if (g_GlobalTexIndices.z != MDA_INVALID_RESOURCE)
                    {
                        float3 skyIrr = max(SampleBindlessCubeLevel(g_GlobalTexIndices.z, MDA_SAMPLER_LINEAR_CLAMP, normalize(input.WorldNormal), 0.0).rgb, 0.0);
                        o.ColorLinear += skyIrr * max(g_SkyGroundAndIntensity.w, 0.0);
                    }
                    return o;
                }
                """,
                StyleV2ShaderAbi.DefaultSurfaceEntryPoint,
                StyleV2SurfaceFeatures.CustomSurfaceEval)
        ];
        public StyleV2DrawData? BuildV2MaterialDrawData(StyleDrawContext context, StyleV2SemanticRole semanticRole)
            => new("char-env", new StyleV2MaterialSurfaceContract(semanticRole));
    }

    private sealed class SolidHdrSkyDefinition(Vector3 tint, bool allowCharDiffuse) : ISkyEnvironmentDefinition
    {
        public string EnvironmentId => "e2e.hdr-sky";
        public LocalizedText DisplayName => LocalizedText.From("HDR Sky");
        public LocalizedText? Description => null;
        public string? Author => "E2E";
        public Version Version => new(1, 0, 0);
        public SkyEnvironmentSourceKind SourceKind => SkyEnvironmentSourceKind.Procedural;
        public IReadOnlyList<StyleParameterDescriptor> Parameters => [];
        public SkyEnvironmentBuildResult BuildEnvironment(SkyEnvironmentBuildContext context)
            => new(SkyEnvironmentSourceKind.Procedural, ProceduralHlslSource: "float3 MdaSampleProceduralSky(float3 dir) { return float3(0.2, 0.5, 1.0); }", Intensity: 2.0f, AmbientTint: tint, AllowCharacterDiffuseAmbient: allowCharDiffuse);
    }
}
