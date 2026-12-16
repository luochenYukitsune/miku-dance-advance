// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Text.Json;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Yukiori.Plugins.Tests;

public sealed class ExamplePluginTests
{
    [Fact]
    public async Task ActualExamplePackageLoadsWithoutItsOwnContractCopyAndReportsTheHostVersion()
    {
        string directory = Path.Combine(Path.GetTempPath(), "MDA", "Tests", "Plugins", "sample-" + Guid.NewGuid().ToString("N"));
        string plugin = Path.Combine(directory, "mda.hello");
        Directory.CreateDirectory(plugin);
        foreach (string file in Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "ExamplePlugin")))
            File.Copy(file, Path.Combine(plugin, Path.GetFileName(file)));
        Assert.False(File.Exists(Path.Combine(plugin, "Yukiori.Plugins.Contracts.dll")));
        await using var manager = new PluginManager(new(new(0, 1, 21), 3, "zh-CN"),
            [new(PluginCapabilities.EditorCommands, typeof(IPluginCommand))]);
        Assert.True((await manager.RefreshAsync([directory], TestContext.Current.CancellationToken)).Succeeded);
        var enabled = await manager.EnableAsync("mda.hello", TestContext.Current.CancellationToken);
        Assert.True(enabled.Succeeded, enabled.Diagnostic);
        var command = Assert.Single(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
        Assert.Equal("hello", command.RegistrationId);
        Assert.Equal("插件信息", command.Value.Title.Resolve("zh-CN"));
        Assert.Equal("Plugin Info", command.Value.Title.Resolve("en"));
        var ctx = new PluginCommandContext("zh-CN", WorkspaceSelectionSummary.Empty, null);
        Assert.Equal("MDA 宿主版本：0.1.21\n插件接口版本：3",
            (await command.Value.ExecuteAsync(ctx, TestContext.Current.CancellationToken)).Message);
        Assert.True((await manager.DisableAsync("mda.hello", TestContext.Current.CancellationToken)).Succeeded);
        Assert.Empty(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
    }

    [Fact]
    public async Task ShowcasePluginLoadsWithoutContractCopyAndExercisesAllFiveDomains()
    {
        string root = Path.Combine(Path.GetTempPath(), "MDA", "Tests", "Plugins", "showcase-" + Guid.NewGuid().ToString("N"));
        string pluginsDir = Path.Combine(root, "plugins");
        string pluginDir = Path.Combine(pluginsDir, "mda.examples.api2-showcase");
        Directory.CreateDirectory(pluginDir);

        try
        {
            foreach (string file in Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "ShowcasePlugin")))
                File.Copy(file, Path.Combine(pluginDir, Path.GetFileName(file)));

            Assert.False(File.Exists(Path.Combine(pluginDir, "Yukiori.Plugins.Contracts.dll")));

            var settingsStore = new PluginSettingsStore(Path.Combine(root, "settings"));
            var projectHost = new InMemoryPluginProjectStorageBackend();
            var workspace = new FakeWorkspaceService();
            var ui = new FakeEditorUiService();
            await using var eventBus = new PluginEventBus();

            await using var manager = new PluginManager(
                new(new(0, 2, 0), 3, "zh-CN"),
                [
                    new(PluginCapabilities.WorkspaceRead),
                    new(PluginCapabilities.WorkspaceScene),
                    new(PluginCapabilities.WorkspaceMaterials),
                    new(PluginCapabilities.WorkspaceLighting),
                    new(PluginCapabilities.WorkspaceSettings),
                    new(PluginCapabilities.EditorCommands, typeof(IPluginCommand)),
                    new(PluginCapabilities.EditorMenus, typeof(IPluginMenuContributor)),
                    new(PluginCapabilities.EditorPanels, typeof(IPluginPanelProvider)),
                    new(PluginCapabilities.EditorUi),
                    new(PluginCapabilities.RenderingPostProcess, typeof(IPostProcessEffectProvider)),
                    new(PluginCapabilities.RenderingEnvironment, typeof(ISkyEnvironmentProvider)),
                    new(PluginCapabilities.IoImporters, typeof(IPluginAssetImporter)),
                    new(PluginCapabilities.IoExporters, typeof(IPluginAssetExporter)),
                    new(PluginCapabilities.ExportFrameProcessors, typeof(IPluginExportFrameProcessor)),
                    new(PluginCapabilities.ExportSinks, typeof(IPluginExportSinkProvider)),
                    new(PluginCapabilities.EditorEvents),
                    new(PluginCapabilities.StorageSettings),
                    new(PluginCapabilities.StorageProject)
                ],
                [
                    new(typeof(IWorkspaceService), [PluginCapabilities.WorkspaceRead], _ => workspace),
                    new(typeof(IEditorUiService), [PluginCapabilities.EditorUi], _ => ui),
                    new(typeof(IPluginEventBus), [PluginCapabilities.EditorEvents], s => eventBus.CreateScope(s.PluginId)),
                    new(typeof(IPluginSettingsStorage), [PluginCapabilities.StorageSettings], s => settingsStore.CreateScopedStorage(s.PluginId)),
                    new(typeof(IPluginProjectStorage), [PluginCapabilities.StorageProject], s => new ScopedPluginProjectStorage(projectHost, s.PluginId))
                ]);

            var ct = TestContext.Current.CancellationToken;
            var refresh = await manager.RefreshAsync([pluginsDir], ct);
            Assert.True(refresh.Succeeded, refresh.Diagnostic);

            var info = Assert.Single(manager.Plugins);
            Assert.Equal("mda.examples.api2-showcase", info.Id);
            Assert.Equal("API 3 Full-Domain Showcase (Example)", info.GetDisplayName("en"));
            Assert.NotNull(info.Capabilities);
            Assert.True(info.Capabilities!.Count >= 18);

            var enabled = await manager.EnableAsync("mda.examples.api2-showcase", ct);
            Assert.True(enabled.Succeeded, enabled.Diagnostic);

            // Domain 2: Menus & Commands + Domain 1 Workspace Edit
            var menus = Assert.Single(manager.Extensions.GetExtensions<IPluginMenuContributor>(PluginCapabilities.EditorMenus))
                .Value.GetMenuContributions();
            Assert.True(menus.Count(m => m.Location == PluginMenuLocation.PluginsMainMenu) >= 2);
            Assert.Contains(menus, m => m.Location == PluginMenuLocation.ViewportContextMenu);
            Assert.Contains(menus, m => m.Location == PluginMenuLocation.ModelContextMenu);

            var commands = manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands);
            Assert.Equal(2, commands.Count);
            var applyCmd = commands.Single(c => c.RegistrationId == "showcase.apply-mood-rig").Value;
            var cmdResult = await applyCmd.ExecuteAsync(new("en", WorkspaceSelectionSummary.Empty, ui), ct);
            Assert.Contains("Applied showcase rig", cmdResult.Message);
            Assert.Single(workspace.LightGroups);
            Assert.Single(workspace.NativeLights);
            Assert.Single(workspace.PostProcessStack);
            Assert.True(workspace.SkyConfig.Enabled);
            Assert.NotEmpty(ui.Notifications);
            Assert.Contains("plugin.mda.examples.api2-showcase.mood-note", projectHost.ExtensionsSnapshot.Keys);

            // Domain 2: Dual-mode panel + slider persistence + settings storage
            var panel = Assert.Single(
                Assert.Single(manager.Extensions.GetExtensions<IPluginPanelProvider>(PluginCapabilities.EditorPanels))
                    .Value.GetPanels());
            Assert.True(panel.CanPopOut);
            var initialTree = Assert.IsType<PluginUiColumn>(panel.BuildContent(new("en", WorkspaceSelectionSummary.Empty, ui)));
            var firstSlider = Assert.IsType<PluginUiSlider>(initialTree.Children[0]);
            await panel.OnActionAsync(new PluginUiActionEvent(firstSlider.NodeId, "changed", 0.92), ct);
            var popoutTree = Assert.IsType<PluginUiColumn>(panel.BuildContent(new("en", WorkspaceSelectionSummary.Empty, ui)));
            Assert.Equal(0.92, Assert.IsType<PluginUiSlider>(popoutTree.Children[0]).Value, 3);

            await panel.OnActionAsync(new PluginUiActionEvent("btn-save-settings", "save-settings"), ct);
            Assert.True(File.Exists(Path.Combine(root, "settings", "mda.examples.api2-showcase.json")));

            // Domain 5: Event bus updates panel status
            var eventsHandled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnPanelStateChanged(object? sender, EventArgs args)
            {
                if (panel.BuildContent(new("en", WorkspaceSelectionSummary.Empty, ui)) is PluginUiColumn tree
                    && tree.Children.Count > 1
                    && tree.Children[1] is PluginUiStatusCard card
                    && card.Message.Resolve("en") is { } msg
                    && msg.Contains("Miku", StringComparison.Ordinal)
                    && msg.Contains("Frame: 42", StringComparison.Ordinal)
                    && msg.Contains("Opened Modern", StringComparison.Ordinal))
                {
                    eventsHandled.TrySetResult();
                }
            }

            panel.StateChanged += OnPanelStateChanged;
            try
            {
                eventBus.Publish(new SelectionChangedEvent(
                    DateTimeOffset.UtcNow,
                    new WorkspaceSelectionSummary(Guid.NewGuid(), "Miku", [], null, null, [], 42)));
                eventBus.Publish(new ProjectOpenedEvent(DateTimeOffset.UtcNow, Guid.NewGuid(), null, "Modern"));
                await eventsHandled.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
            finally
            {
                panel.StateChanged -= OnPanelStateChanged;
            }

            var afterEventTree = Assert.IsType<PluginUiColumn>(panel.BuildContent(new("en", WorkspaceSelectionSummary.Empty, ui)));
            var statusCard = Assert.IsType<PluginUiStatusCard>(afterEventTree.Children[1]);
            string statusMessage = statusCard.Message.Resolve("en");
            Assert.Contains("Miku", statusMessage);
            Assert.Contains("Frame: 42", statusMessage);
            Assert.Contains("Opened Modern", statusMessage);

            // Domain 3: Post-process (2 passes) & Procedural Sky
            var pp = Assert.Single(
                Assert.Single(manager.Extensions.GetExtensions<IPostProcessEffectProvider>(PluginCapabilities.RenderingPostProcess))
                    .Value.GetEffects());
            Assert.Equal(PostProcessHookPoint.AfterToneCurve, pp.HookPoint);
            Assert.Equal(2, pp.GetSubPasses().Count);
            Assert.Equal(2, pp.BuildRenderData(new(64, 64, 0f, 1, null, null)).SubPasses.Count);

            var sky = Assert.Single(
                Assert.Single(manager.Extensions.GetExtensions<ISkyEnvironmentProvider>(PluginCapabilities.RenderingEnvironment))
                    .Value.GetEnvironments());
            Assert.Equal(SkyEnvironmentSourceKind.Procedural, sky.SourceKind);
            var skyBuild = sky.BuildEnvironment(new(0f, 1, -Vector3.UnitZ, Vector3.One, null));
            Assert.False(string.IsNullOrWhiteSpace(skyBuild.ProceduralHlslSource));
            Assert.Contains("MdaSampleProceduralSky", skyBuild.ProceduralHlslSource);

            // Domain 4: Importer, Exporter, FrameProcessor, Sink
            string ioDir = Path.Combine(root, "io");
            Directory.CreateDirectory(ioDir);
            string lightPackPath = Path.Combine(ioDir, "rig.mdalight.json");
            await File.WriteAllTextAsync(lightPackPath, """{"name":"TestPack","lights":[{"name":"Key","position":[1,2,3],"color":[1,0.9,0.8],"intensity":1.5}]}""", ct);
            var importer = Assert.Single(manager.Extensions.GetExtensions<IPluginAssetImporter>(PluginCapabilities.IoImporters)).Value;
            var imported = Assert.IsType<ImportedLightPackAsset>(await importer.ImportAsync(new(lightPackPath), ct));
            Assert.Equal("TestPack", imported.Name);
            Assert.Single(imported.Lights);

            var exporter = Assert.Single(manager.Extensions.GetExtensions<IPluginAssetExporter>(PluginCapabilities.IoExporters)).Value;
            string sceneManifestPath = Path.Combine(ioDir, "scene.mdascene.json");
            await exporter.ExportAsync(new(sceneManifestPath, await workspace.GetSnapshotAsync(ct)), ct);
            Assert.True(File.Exists(sceneManifestPath));

            var processor = Assert.Single(manager.Extensions.GetExtensions<IPluginExportFrameProcessor>(PluginCapabilities.ExportFrameProcessors)).Value;
            byte[] rgba = new byte[8 * 8 * 4];
            await processor.ProcessFrameAsync(new ExportFrameProcessorContext(
                0, 1, 0, 1, 0, 1, 8, 8, rgba,
                new(Vector3.Zero, Vector3.Zero, 10f, 30f, true),
                new(Vector3.One, -Vector3.UnitZ),
                new(0, 100f),
                workspace.NativeLights,
                [],
                ioDir,
                new(processor.ProcessorId, processor.ProcessorId, BoolValues: new Dictionary<string, bool> { ["stampCorner"] = true, ["writeSidecar"] = true })), ct);
            Assert.Equal(255, rgba[(7 * 8 + 7) * 4 + 3]);
            Assert.True(File.Exists(Path.Combine(ioDir, "api2-showcase-frames.jsonl")));

            var sinkProvider = Assert.Single(manager.Extensions.GetExtensions<IPluginExportSinkProvider>(PluginCapabilities.ExportSinks)).Value;
            string sinkOut = Path.Combine(ioDir, "out.mdaframes.json");
            await using (var sink = sinkProvider.CreateSink(new(sinkOut)))
            {
                await sink.BeginAsync(new(sinkOut, 8, 8, 30, 1, 1, false), ct);
                await sink.WriteFrameAsync(new(0, 0, 1, 8, 8, rgba), ct);
                await sink.CompleteAsync(ct);
            }
            Assert.True(File.Exists(sinkOut));
            using (var doc = JsonDocument.Parse(await File.ReadAllTextAsync(sinkOut, ct)))
            {
                Assert.Equal(1, doc.RootElement.GetProperty("writtenFrames").GetInt32());
            }

            Assert.True((await manager.DisableAsync("mda.examples.api2-showcase", ct)).Succeeded);
            Assert.Empty(manager.Extensions.GetExtensions<IPluginCommand>(PluginCapabilities.EditorCommands));
        }
        finally
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            if (Directory.Exists(root))
            {
                try { Directory.Delete(root, recursive: true); }
                catch (UnauthorizedAccessException) { }
                catch (IOException) { }
            }
        }
    }

    private sealed class FakeEditorUiService : IEditorUiService
    {
        public List<string> Notifications { get; } = [];
        public Task<PluginFormResult?> ShowFormAsync(PluginFormRequest request, CancellationToken ct = default)
            => Task.FromResult<PluginFormResult?>(new PluginFormResult(true, new Dictionary<string, object?>
            {
                ["tintStrength"] = 0.6,
                ["vignetteStrength"] = 0.4,
                ["enableSky"] = true,
                ["note"] = "FromForm"
            }));
        public Task<IReadOnlyList<string>?> PickOpenFilesAsync(PluginFilePickerOptions options, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>?>(null);
        public Task<string?> PickSaveFileAsync(PluginSaveFilePickerOptions options, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string?> PickFolderAsync(PluginFolderPickerOptions options, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<T> RunWithProgressAsync<T>(LocalizedText title, Func<IPluginProgressReporter, CancellationToken, Task<T>> work, bool isCancellable = true, CancellationToken ct = default)
            => work(new NoopReporter(), ct);
        public void NotifyStatus(LocalizedText message, PluginNotificationSeverity severity = PluginNotificationSeverity.Info)
            => Notifications.Add(message.DefaultText);
        private sealed class NoopReporter : IPluginProgressReporter { public void Report(double? progress, LocalizedText? statusMessage = null) { } }
    }

    private sealed class FakeWorkspaceService : IWorkspaceService, IWorkspaceTransaction
    {
        public List<NativeLightSnapshot> NativeLights { get; } = [];
        public List<LightGroupSnapshot> LightGroups { get; } = [];
        public List<PostProcessEntrySnapshot> PostProcessStack { get; } = [];
        public SkyEnvironmentStateSnapshot SkyConfig { get; private set; } = new(false, null);
        private int _revision;

        public WorkspaceSnapshot Snapshot => new(
            Guid.Empty, null, false, false, "Modern",
            new SceneSnapshot([], new(Vector3.Zero, Vector3.Zero, 10f, 30f, true), new(Vector3.One, -Vector3.UnitZ), new(0, 100f),
                NativeLights.ToArray(), LightGroups.ToArray(), new(),
                new("default", true, new Dictionary<Guid, string>(), new Dictionary<string, StyleMaterialBindingData>()),
                PostProcessStack.ToArray(), SkyConfig),
            new(1920, 1080, 30, 1, WorkspacePhysicsBackend.Bullet, false, false, new(0, -9.8f, 0), true, true, true, true, new(1, 1, 1, 1)),
            new(null, [], null, null, [], [], "Style"),
            new(0, 0, false, 30, 1));

        public Task<WorkspaceSnapshot> GetSnapshotAsync(CancellationToken ct = default) => Task.FromResult(Snapshot);
        public Task<ActorMotionSnapshot> GetActorMotionAsync(Guid objectId, CancellationToken ct = default) => Task.FromResult(new ActorMotionSnapshot(objectId, "", [], [], []));
        public Task<SceneTracksSnapshot> GetSceneTracksAsync(CancellationToken ct = default) => Task.FromResult(new SceneTracksSnapshot([], [], []));
        public async Task<WorkspaceEditResult> EditAsync(string undoDescription, Func<IWorkspaceTransaction, ValueTask> action, CancellationToken ct = default)
        {
            await action(this);
            return new WorkspaceEditResult(true, null, ++_revision);
        }
        public Task SeekAsync(double frame, bool runPhysicsPreRoll = true, CancellationToken ct = default) => Task.CompletedTask;

        public ValueTask<ModelSnapshot> AddModelAsync(WorkspaceAddModelRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public void RemoveModel(Guid objectId) { }
        public void SetModelTransform(Guid objectId, Vector3 position, Quaternion rotation, float scale) { }
        public void RenameModel(Guid objectId, string name) { }
        public void SetModelPurpose(Guid objectId, WorkspaceModelRole role, bool? environmentIndoor = null) { }
        public void SetModelVisibility(Guid objectId, bool visible) { }
        public void SetDefaultStyle(string styleId) { }
        public void SetModelStyleOverride(Guid objectId, string? styleId) { }
        public void SetGuessMaterialRoles(bool enabled) { }
        public void SetStyleGlobalParameters(string styleId, StyleMaterialBindingData parameters) { }
        public void SetMaterialRole(Guid objectId, int materialIndex, StyleMaterialRole? role) { }
        public void SetMaterialBindings(Guid objectId, int materialIndex, IReadOnlyList<StyleMaterialBindingData> bindings) { }
        public void SetMaterialTreatment(Guid objectId, int materialIndex, StyleMaterialTreatmentParameters? treatmentOverride, StyleFaceEyeDefaults? faceEyeOverride = null, float? outlineWidthOverride = null) { }
        public void SetPostProcessStack(IReadOnlyList<PostProcessEntryConfig> entries)
        {
            PostProcessStack.Clear();
            PostProcessStack.AddRange(entries.Select(e => new PostProcessEntrySnapshot(e.EffectId, e.Enabled, e.Parameters)));
        }
        public void SetModelAnimationFlags(Guid objectId, bool? ikEnabled = null, bool? morphsEnabled = null, bool? physicsEnabled = null) { }
        public void SetBonePoseDraft(Guid objectId, int boneIndex, Vector3 translation, Quaternion rotation) { }
        public void ClearBonePoseDraft(Guid objectId, int boneIndex) { }
        public void SetMorphPoseDraft(Guid objectId, int morphIndex, float weight) { }
        public void ClearMorphPoseDraft(Guid objectId, int morphIndex) { }
        public void RegisterBoneKeyframes(Guid objectId, IReadOnlyList<BoneKeyframeData> keyframes) { }
        public void RemoveBoneKeyframes(Guid objectId, string boneName, IReadOnlyList<uint> frames) { }
        public void RegisterMorphKeyframes(Guid objectId, IReadOnlyList<MorphKeyframeData> keyframes) { }
        public void RemoveMorphKeyframes(Guid objectId, string morphName, IReadOnlyList<uint> frames) { }
        public void RegisterIkKeyframe(Guid objectId, IkKeyframeData keyframe) { }
        public void SetCameraPose(CameraSnapshot pose, bool registerKeyframe = false, uint? frame = null, ReadOnlyMemory<byte> interpolation = default) { }
        public void SetMainLightPose(LightSnapshot pose, bool registerKeyframe = false, uint? frame = null) { }
        public void SetSelfShadowPose(SelfShadowSnapshot pose, bool registerKeyframe = false, uint? frame = null) { }
        public Guid AddNativeLight(NativeLightSnapshot light) { NativeLights.Add(light); return light.Id; }
        public void UpdateNativeLight(NativeLightSnapshot light) { int idx = NativeLights.FindIndex(l => l.Id == light.Id); if (idx >= 0) NativeLights[idx] = light; }
        public void RemoveNativeLight(Guid lightId) => NativeLights.RemoveAll(l => l.Id == lightId);
        public Guid AddLightGroup(string name, bool enabled = true, float intensity = 1f) { var g = new LightGroupSnapshot(Guid.NewGuid(), name, enabled, intensity); LightGroups.Add(g); return g.Id; }
        public void UpdateLightGroup(LightGroupSnapshot group) { int idx = LightGroups.FindIndex(g => g.Id == group.Id); if (idx >= 0) LightGroups[idx] = group; }
        public void RemoveLightGroup(Guid groupId) => LightGroups.RemoveAll(g => g.Id == groupId);
        public void AssignLightsToGroup(IReadOnlyList<Guid> lightIds, Guid? groupId) { }
        public void SetLightingSettings(float environmentStrength, float exposureEv) { }
        public void SetSkyEnvironment(SkyEnvironmentConfig config) => SkyConfig = new(config.Enabled, config.EnvironmentId, config.Parameters);
        public void UpdateProjectSettings(ProjectSettingsUpdate update) { }
        public void SetSelection(SelectionUpdate update) { }
    }
}
