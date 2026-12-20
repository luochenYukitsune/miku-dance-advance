// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Yukiori.ViewOutput;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class PluginWorkspaceAndPersistenceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mda-m3-api2-tests-" + Guid.NewGuid().ToString("N"));
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public PluginWorkspaceAndPersistenceTests() => Directory.CreateDirectory(_directory);

    private static PluginServiceScope MakeScope(string pluginId, IEnumerable<string> capabilities)
        => new(
            pluginId,
            new PluginHostInfo(new Version(0, 2, 0), 3, "zh-CN"),
            new HashSet<string>(capabilities, StringComparer.Ordinal));

    [Fact]
    public async Task EditorPluginService_ConfiguresApi2_All20Capabilities_SettingsDir_AndEventBus()
    {
        string installDir = Path.Combine(_directory, "Plugins");
        string settingsDir = Path.Combine(installDir, "settings");
        using var workspace = CreateHeadlessWorkspace();
        await using var service = new EditorPluginService(
            installDir,
            Path.Combine(installDir, "enabled.json"),
            new PluginHostInfo(new Version(0, 2, 0), 3, "zh-CN"),
            workspace: workspace);

        Assert.Equal(Path.GetFullPath(settingsDir), service.SettingsDirectory);
        Assert.NotNull(service.Manager);

        // Stage real compiled PluginFixture assemblies with apiVersion: 3 manifests
        string fixtureDir = Path.Combine(AppContext.BaseDirectory, "PluginFixtures");
        Assert.True(File.Exists(Path.Combine(fixtureDir, "Yukiori.PluginFixture.dll")), "Compiled PluginFixture is missing.");

        string fullPluginDir = Path.Combine(installDir, "com.example.full");
        Directory.CreateDirectory(fullPluginDir);
        foreach (var file in Directory.EnumerateFiles(fixtureDir))
            File.Copy(file, Path.Combine(fullPluginDir, Path.GetFileName(file)), overwrite: true);
        File.WriteAllText(Path.Combine(fullPluginDir, "mda-plugin.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = "com.example.full",
            name = "Full Services Probe",
            version = "1.0.0",
            entryAssembly = "Yukiori.PluginFixture.dll",
            entryType = "Yukiori.PluginFixture.FullServicesProbePlugin",
            apiVersion = 3,
            minimumHostVersion = "0.1.0",
            dependencies = Array.Empty<object>(),
            capabilities = PluginCapabilities.All.ToArray()
        }));

        string restrictedPluginDir = Path.Combine(installDir, "com.example.restricted");
        Directory.CreateDirectory(restrictedPluginDir);
        foreach (var file in Directory.EnumerateFiles(fixtureDir))
            File.Copy(file, Path.Combine(restrictedPluginDir, Path.GetFileName(file)), overwrite: true);
        File.WriteAllText(Path.Combine(restrictedPluginDir, "mda-plugin.json"), JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            id = "com.example.restricted",
            name = "Restricted Probe",
            version = "1.0.0",
            entryAssembly = "Yukiori.PluginFixture.dll",
            entryType = "Yukiori.PluginFixture.FullServicesProbePlugin",
            apiVersion = 3,
            minimumHostVersion = "0.1.0",
            dependencies = Array.Empty<object>(),
            capabilities = new[] { PluginCapabilities.EditorCommands }
        }));

        await service.InitializeAsync(Token);
        var enableFull = await service.EnablePluginAsync("com.example.full", Token);
        Assert.True(enableFull.Succeeded, enableFull.Diagnostic);
        var enableRestricted = await service.EnablePluginAsync("com.example.restricted", Token);
        Assert.True(enableRestricted.Succeeded, enableRestricted.Diagnostic);

        var fullCmd = service.Commands.Single(c => c.PluginId == "com.example.full" && c.RegistrationId == "services-probe");
        var probeResult = await fullCmd.Value.ExecuteAsync(
            new PluginCommandContext("zh-CN", WorkspaceSelectionSummary.Empty, null), Token);
        Assert.Contains("ws=True|ui=True|bus=True|settings=True|project=True|allCaps=True", probeResult.Message);
        Assert.Contains("dark", probeResult.Message);

        // Verify capability gating via real PluginManager-activated plugin
        var restrictedCmd = service.Commands.Single(c => c.PluginId == "com.example.restricted" && c.RegistrationId == "services-probe");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await restrictedCmd.Value.ExecuteAsync(
                new PluginCommandContext("zh-CN", WorkspaceSelectionSummary.Empty, null,
                    new Dictionary<string, string> { ["mode"] = "missing-workspace" }),
                Token));

        string expectedSettingsFile = Path.Combine(settingsDir, "com.example.full.json");
        Assert.True(File.Exists(expectedSettingsFile));
        Assert.Contains("dark", await File.ReadAllTextAsync(expectedSettingsFile, Token));

        // Verify EventBus coalescing for FrameChangedEvent while preserving causal non-frame events
        var received = new List<PluginEvent>();
        var allDelivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var busScope = service.EventBus.CreateScope("com.example.full");
        using var sub = busScope.Subscribe<PluginEvent>(async (ev, ct) =>
        {
            await Task.Delay(15, ct);
            lock (received)
            {
                received.Add(ev);
                if (ev is ProjectSavedEvent)
                    allDelivered.TrySetResult();
            }
        });

        for (int i = 1; i <= 50; i++)
            service.EventBus.Publish(new FrameChangedEvent(DateTimeOffset.UtcNow, i, 100, true));
        service.EventBus.Publish(new ProjectSavedEvent(DateTimeOffset.UtcNow, Guid.NewGuid(), "demo.pma", "Modern"));

        await allDelivered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Contains(received, static e => e is ProjectSavedEvent);
        Assert.True(received.Count(static e => e is FrameChangedEvent) < 50);
    }

    [Fact]
    public async Task WorkspaceService_EditAsync_CommitsAtomically_RollsBackOnError_AndSupportsSingleStepUndo()
    {
        using var workspace = CreateHeadlessWorkspace();
        string pmxPath = WriteTestPmx("hero.pmx");
        var asset = EditorProjectWorkspace.LoadModelAssetWithLimits(pmxPath, workspace.Preferences.PmxMaxBytes, Token);
        Guid modelId = workspace.AddModel(pmxPath, asset, ModelRole.Character);

        var fullScope = MakeScope("com.example.editor", PluginCapabilities.All);
        var ws = workspace.CreateScopedWorkspaceService(fullScope);

        // Background thread snapshot read safety
        var initialSnap = await Task.Run(() => ws.GetSnapshotAsync(Token), Token);
        Assert.Single(initialSnap.Scene.Models);
        Assert.Equal("hero", initialSnap.Scene.Models[0].Name);

        // Multi-domain EditAsync with read-your-own-writes in tx.Snapshot
        Guid createdLightId = Guid.Empty;
        var editResult = await ws.EditAsync("Plugin multi-edit", async tx =>
        {
            tx.RenameModel(modelId, "HeroRenamed");
            tx.SetModelTransform(modelId, new Vector3(1, 2, 3), Quaternion.Identity, 1.5f);
            createdLightId = tx.AddNativeLight(new NativeLightSnapshot(
                Guid.Empty, "KeyLight", NativeLightKind.Point, new Vector3(0, 5, 0), Quaternion.Identity, Vector3.One,
                ReceiverMode: NativeLightReceiverMode.StageAndCharacters, ReceiverObjectIds: [modelId]));
            tx.SetPostProcessStack([new PostProcessEntryConfig("fx.vignette", true)]);
            tx.SetSkyEnvironment(new SkyEnvironmentConfig(true, "sky.studio"));
            tx.RegisterBoneKeyframes(modelId, [new BoneKeyframeData("root", 10, new Vector3(0, 1, 0), Quaternion.Identity)]);

            var liveTxSnap = tx.Snapshot;
            Assert.Equal("HeroRenamed", liveTxSnap.Scene.Models[0].Name);
            Assert.Equal(initialSnap.Scene.NativeLights.Count + 1, liveTxSnap.Scene.NativeLights.Count);
            Assert.Single(liveTxSnap.Scene.PostProcessStack);
            Assert.True(liveTxSnap.Scene.SkyEnvironment.Enabled);
            await ValueTask.CompletedTask;
        }, Token);

        Assert.True(editResult.Succeeded);
        var afterSnap = await ws.GetSnapshotAsync(Token);
        Assert.Equal("HeroRenamed", afterSnap.Scene.Models[0].Name);
        Assert.Equal(new Vector3(1, 2, 3), afterSnap.Scene.Models[0].Position);
        Assert.Equal(initialSnap.Scene.NativeLights.Count + 1, afterSnap.Scene.NativeLights.Count);
        var keyLight = Assert.Single(afterSnap.Scene.NativeLights, light => light.Id == createdLightId);
        Assert.Equal(NativeLightReceiverMode.StageAndCharacters, keyLight.ReceiverMode);
        Assert.Equal(modelId, Assert.Single(keyLight.ReceiverObjectIds!));
        Assert.Equal(SceneLightReceiverMode.StageAndCharacters, Assert.Single(workspace.Session!.Lighting.Lights, light => light.Id == createdLightId).Receivers!.Mode);
        Assert.Single(afterSnap.Scene.PostProcessStack);
        Assert.True(afterSnap.Scene.SkyEnvironment.Enabled);

        // Failed transaction rolls back ALL staged mutations cleanly
        var failResult = await ws.EditAsync("Failing edit", tx =>
        {
            tx.RenameModel(modelId, "ShouldRollBack");
            tx.SetSkyEnvironment(new SkyEnvironmentConfig(false));
            throw new InvalidOperationException("Simulated plugin failure");
        }, Token);

        Assert.False(failResult.Succeeded);
        var afterFailSnap = await ws.GetSnapshotAsync(Token);
        Assert.Equal("HeroRenamed", afterFailSnap.Scene.Models[0].Name);
        Assert.True(afterFailSnap.Scene.SkyEnvironment.Enabled);

        // Single Ctrl+Z Undo reverts the entire EditAsync transaction
        Assert.True(workspace.Undo());
        var afterUndoSnap = await ws.GetSnapshotAsync(Token);
        Assert.Equal("hero", afterUndoSnap.Scene.Models[0].Name);
        Assert.Equal(initialSnap.Scene.NativeLights.Select(light => light.Id), afterUndoSnap.Scene.NativeLights.Select(light => light.Id));
        Assert.Empty(afterUndoSnap.Scene.PostProcessStack);
        Assert.False(afterUndoSnap.Scene.SkyEnvironment.Enabled);

        // Single Redo restores it
        Assert.True(workspace.Redo());
        var afterRedoSnap = await ws.GetSnapshotAsync(Token);
        Assert.Equal("HeroRenamed", afterRedoSnap.Scene.Models[0].Name);
        Assert.Equal(afterSnap.Scene.NativeLights.Select(light => light.Id), afterRedoSnap.Scene.NativeLights.Select(light => light.Id));
    }

    [Fact]
    public async Task WorkspaceService_EnforcesCapabilitySubGates()
    {
        using var workspace = CreateHeadlessWorkspace();
        string pmxPath = WriteTestPmx("gate.pmx");
        var asset = EditorProjectWorkspace.LoadModelAssetWithLimits(pmxPath, workspace.Preferences.PmxMaxBytes, Token);
        Guid modelId = workspace.AddModel(pmxPath, asset, ModelRole.Character);

        var readOnlyScope = MakeScope("com.example.reader", [PluginCapabilities.WorkspaceRead]);
        var readOnlyWs = workspace.CreateScopedWorkspaceService(readOnlyScope);

        _ = await readOnlyWs.GetSnapshotAsync(Token);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            readOnlyWs.SeekAsync(5, cancellationToken: Token));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            readOnlyWs.EditAsync("Denied scene", tx =>
            {
                tx.RenameModel(modelId, "NoPerm");
                return ValueTask.CompletedTask;
            }, Token));

        var noReadScope = MakeScope("com.example.sceneonly", [PluginCapabilities.WorkspaceScene]);
        var noReadWs = workspace.CreateScopedWorkspaceService(noReadScope);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => noReadWs.GetSnapshotAsync(Token));
    }

    [Fact]
    public async Task LightingOnlyEditAsync_HitsTryFreezeLightingOnly_WithoutResettingPhysics()
    {
        var physicsTracker = new CountingPhysicsProvider();
        using var workspace = CreateHeadlessWorkspace(physicsTracker);
        string pmxPath = WriteTestPmx("phys.pmx");
        var asset = EditorProjectWorkspace.LoadModelAssetWithLimits(pmxPath, workspace.Preferences.PmxMaxBytes, Token);
        workspace.AddModel(pmxPath, asset, ModelRole.Character);

        int createsAfterLoad = physicsTracker.CreateCount;
        var ws = workspace.CreateScopedWorkspaceService(MakeScope("com.example.lights", [PluginCapabilities.WorkspaceRead, PluginCapabilities.WorkspaceLighting]));

        var result = await ws.EditAsync("Add native light", tx =>
        {
            tx.AddNativeLight(new NativeLightSnapshot(
                Guid.NewGuid(), "RimLight", NativeLightKind.Spot, new Vector3(0, 3, -4), Quaternion.Identity, Vector3.One));
            return ValueTask.CompletedTask;
        }, Token);

        Assert.True(result.Succeeded);
        // Physics backend must NOT have been recreated!
        Assert.Equal(createsAfterLoad, physicsTracker.CreateCount);
    }

    [Fact]
    public async Task PluginInterchange_ImportsNeutralAssets_AndExportsReadOnlySnapshot_WithoutPluginDependency()
    {
        using var workspace = CreateHeadlessWorkspace();
        var meshImporter = new TestMeshImporter();
        var commit = await EditorPluginInterchangeService.ImportWithPluginAsync(
            workspace, meshImporter, "synthetic.obj", ImportedAssetKind.Mesh, cancellationToken: Token);

        Assert.Equal(ImportedAssetKind.Mesh, commit.Kind);
        Assert.NotNull(commit.ObjectId);
        Assert.Single(workspace.Session!.Objects);

        var importedFill = Assert.Single(workspace.Session.Lighting.Lights);
        Assert.Equal(SceneLightReceiverMode.Include, importedFill.Receivers!.Mode);
        Assert.Equal(commit.ObjectId.Value, Assert.Single(importedFill.Receivers.ObjectIds));

        string pmaPath = Path.Combine(_directory, "imported-mesh.pma");
        workspace.Save(pmaPath, Token);

        // Reopen in a fresh workspace with NO plugins attached at all
        using var freshWorkspace = CreateHeadlessWorkspace();
        freshWorkspace.Open(pmaPath, Token);
        Assert.Single(freshWorkspace.Session!.Objects);
        Assert.Equal(importedFill, Assert.Single(freshWorkspace.Session.Lighting.Lights));
        AssertEmptyRequiredExtensions(pmaPath);

        // Import pose & light pack in 1 Undo step each
        var poseResult = await EditorPluginInterchangeService.ImportWithPluginAsync(
            freshWorkspace, new TestPoseImporter(), "wave.pose", ImportedAssetKind.Pose, cancellationToken: Token);
        Assert.Equal(ImportedAssetKind.Pose, poseResult.Kind);
        Assert.Contains(freshWorkspace.Motions[0].Motion.BoneKeyframes, k => k.BoneName == "root");
        Assert.True(freshWorkspace.Undo());
        Assert.Empty(freshWorkspace.Motions[0].Motion.BoneKeyframes);

        var lightResult = await EditorPluginInterchangeService.ImportWithPluginAsync(
            freshWorkspace, new TestLightPackImporter(), "studio.lpk", ImportedAssetKind.LightPack, cancellationToken: Token);
        Assert.Equal(ImportedAssetKind.LightPack, lightResult.Kind);
        var packLight = Assert.Single(freshWorkspace.Session.Lighting.Lights);
        Assert.Equal("Key", packLight.Name);
        Assert.True(freshWorkspace.Undo());
        Assert.Equal(importedFill, Assert.Single(freshWorkspace.Session.Lighting.Lights));

        // Exporter runs off-thread with immutable snapshot
        var exporter = new RecordingExporter();
        await EditorPluginInterchangeService.ExportWithPluginAsync(
            freshWorkspace, exporter, Path.Combine(_directory, "out.scene"), cancellationToken: Token);
        Assert.NotNull(exporter.LastRequest);
        Assert.Single(exporter.LastRequest!.Snapshot.Scene.Models);
    }

    [Fact]
    public async Task Persistence_RoundTripsMissingPluginsLosslessly_WithEmptyRequiredExtensions()
    {
        string pmaPath = Path.Combine(_directory, "missing-plugins.pma");
        string resavedPath = Path.Combine(_directory, "missing-plugins-resaved.pma");

        using (var ws1 = CreateHeadlessWorkspace())
        {
            string pmxPath = WriteTestPmx("model.pmx");
            var asset = EditorProjectWorkspace.LoadModelAssetWithLimits(pmxPath, ws1.Preferences.PmxMaxBytes, Token);
            ws1.AddModel(pmxPath, asset, ModelRole.Character);

            var api = ws1.CreateScopedWorkspaceService(MakeScope("com.example.all", PluginCapabilities.All));
            await api.EditAsync("Configure postprocess & sky & style globals", tx =>
            {
                tx.SetStyleGlobalParameters("missing.style", new StyleMaterialBindingData(
                    "missing.style", "global", NumberValues: new Dictionary<string, double> { ["bloom"] = 0.8 }));
                tx.SetPostProcessStack([new PostProcessEntryConfig("missing.effect", true, new StyleMaterialBindingData("missing.effect", "pp", NumberValues: new Dictionary<string, double> { ["strength"] = 0.5 }))]);
                tx.SetSkyEnvironment(new SkyEnvironmentConfig(true, "missing.sky", new StyleMaterialBindingData("missing.sky", "sky", NumberValues: new Dictionary<string, double> { ["intensity"] = 1.2 })));
                return ValueTask.CompletedTask;
            }, Token);

            var storage = new ScopedPluginProjectStorage(ws1.PluginStorageBackend, "missing.owner");
            await storage.WriteExtensionJsonAsync("state", """{"custom":42}""", isModernExclusive: true, Token);
            await storage.WriteResourceAsync("lut.bin", new byte[] { 9, 8, 7, 6 }, isModernExclusive: true, Token);

            ws1.Save(pmaPath, Token);
            AssertEmptyRequiredExtensions(pmaPath);
        }

        // Open in a workspace whose EditorPluginService has NO matching plugins installed
        string emptyPluginsDir = Path.Combine(_directory, "empty-plugins");
        await using var emptyPluginSvc = new EditorPluginService(
            emptyPluginsDir,
            Path.Combine(emptyPluginsDir, "enabled.json"),
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"));
        await emptyPluginSvc.InitializeAsync(Token);

        using (var ws2 = CreateHeadlessWorkspace())
        {
            ws2.AttachPluginService(emptyPluginSvc);
            ws2.Open(pmaPath, Token);

            var snap = await ws2.CaptureWorkspaceSnapshotAsync(Token);
            Assert.Single(snap.Scene.PostProcessStack);
            Assert.True(snap.Scene.PostProcessStack[0].IsPluginMissing);
            Assert.True(snap.Scene.SkyEnvironment.Enabled);
            Assert.True(snap.Scene.SkyEnvironment.IsPluginMissing);
            Assert.Equal(0.8, snap.Scene.Styles.StyleGlobalParameters["missing.style"].NumberValues!["bloom"]);

            ws2.Save(resavedPath, Token);
            AssertEmptyRequiredExtensions(resavedPath);
        }

        // Verify untouched missing-plugin extensions & resources survived the resave losslessly
        using var verifyWs = CreateHeadlessWorkspace();
        verifyWs.Open(resavedPath, Token);
        var verifiedSnap = await verifyWs.CaptureWorkspaceSnapshotAsync(Token);
        Assert.Equal("missing.effect", verifiedSnap.Scene.PostProcessStack[0].EffectId);
        Assert.Equal(0.5, verifiedSnap.Scene.PostProcessStack[0].Parameters!.NumberValues!["strength"]);
        Assert.Equal("missing.sky", verifiedSnap.Scene.SkyEnvironment.EnvironmentId);

        var verifyStorage = new ScopedPluginProjectStorage(verifyWs.PluginStorageBackend, "missing.owner");
        Assert.Equal("""{"custom":42}""", await verifyStorage.ReadExtensionJsonAsync("state", Token));
        Assert.Equal(new byte[] { 9, 8, 7, 6 }, await verifyStorage.ReadResourceAsync("lut.bin", Token));
    }

    [Fact]
    public async Task WorkspaceService_SeekAsync_UpdatesFrame_AndSyncsSelectionAndPoseDraftsInOneUndoStep()
    {
        string installDir = Path.Combine(_directory, "ShellPlugins");
        using var workspace = CreateHeadlessWorkspace();

        await using var pluginSvc = new EditorPluginService(
            installDir,
            Path.Combine(installDir, "enabled.json"),
            new PluginHostInfo(new Version(0, 2, 0), 3, "zh-CN"),
            workspace: workspace);
        workspace.AttachPluginService(pluginSvc);

        string pmxPath = WriteTestPmx("actor.pmx");
        var asset = EditorProjectWorkspace.LoadModelAssetWithLimits(pmxPath, workspace.Preferences.PmxMaxBytes, Token);
        Guid modelId = workspace.AddModel(pmxPath, asset, ModelRole.Character);

        var framesSeen = new List<double>();
        var frameEventSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var busScope = pluginSvc.EventBus.CreateScope("com.example.seek");
        using var sub = busScope.Subscribe<FrameChangedEvent>((ev, _) =>
        {
            lock (framesSeen)
            {
                framesSeen.Add(ev.CurrentFrame);
                if (Math.Abs(ev.CurrentFrame - 12.0) < 1e-6)
                    frameEventSeen.TrySetResult();
            }
            return ValueTask.CompletedTask;
        });

        var ws = workspace.CreateScopedWorkspaceService(MakeScope("com.example.seek", PluginCapabilities.All));
        await ws.SeekAsync(12.0, cancellationToken: Token);
        await frameEventSeen.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal(12.0, workspace.Session!.CurrentFrame);

        var editResult = await ws.EditAsync("Stage and register pose draft", tx =>
        {
            tx.SetSelection(new SelectionUpdate(SelectedObjectId: modelId));
            tx.SetBonePoseDraft(modelId, 0, new Vector3(0.5f, 0f, 0f), Quaternion.Identity);
            tx.SetMorphPoseDraft(modelId, 0, 0.75f);
            tx.RegisterBoneKeyframes(modelId, [new BoneKeyframeData("root", 12, new Vector3(0.5f, 0f, 0f), Quaternion.Identity)]);
            tx.RegisterMorphKeyframes(modelId, [new MorphKeyframeData("smile", 12, 0.75f)]);
            return ValueTask.CompletedTask;
        }, Token);
        Assert.True(editResult.Succeeded);

        var snapAfter = await ws.GetSnapshotAsync(Token);
        Assert.Equal(modelId, snapAfter.Selection.SelectedObjectId);
        Assert.Contains(snapAfter.Scene.Models[0].PoseDrafts, p => p.Frame == 12 && p.Bones.Any(b => b.BoneIndex == 0));
        Assert.Contains(snapAfter.Scene.Models[0].PoseDrafts, p => p.Frame == 12 && p.Morphs.Any(m => m.MorphIndex == 0));
        Assert.Contains(workspace.Motions[0].Motion.BoneKeyframes, k => k.BoneName == "root" && k.Frame == 12);
        Assert.Contains(workspace.Motions[0].Motion.MorphKeyframes, k => k.MorphName == "smile" && k.Frame == 12);

        Assert.True(workspace.Undo());
        Assert.DoesNotContain(workspace.Motions[0].Motion.BoneKeyframes, k => k.Frame == 12);
        Assert.DoesNotContain(workspace.Motions[0].Motion.MorphKeyframes, k => k.Frame == 12);
        var snapUndo = await ws.GetSnapshotAsync(Token);
        Assert.DoesNotContain(snapUndo.Scene.Models[0].PoseDrafts, p => p.Frame == 12);
    }

    [Fact]
    public async Task PluginExportAdapters_BridgeFrameProcessorAndSink_AndSupportIdempotentAbort()
    {
        using var ws = CreateHeadlessWorkspace();
        string pmxPath = WriteTestPmx("f9-export.pmx");
        var loaded = EditorProjectWorkspace.LoadModelAssetWithLimits(pmxPath, ws.Preferences.PmxMaxBytes, Token);

        var pluginProc = new RecordingFrameProcessor();
        var adapter = new PluginExportFrameProcessorAdapter(
            new ExportFrameProcessorBinding(pluginProc, new StyleMaterialBindingData("proc.test", "run", NumberValues: new Dictionary<string, double> { ["gain"] = 2.0 })),
            new Dictionary<Guid, WorkspaceModelRole>());

        var pluginSink = new RecordingPluginExportSink();
        await using var sinkAdapter = new PluginExportSinkAdapter(pluginSink, Path.Combine(_directory, "out.custom"));

        var modelId = Guid.NewGuid();
        var plan = new OfflineFramePlan(4, 4, new OfflineFrameRate(30, 1), 0, 0);
        var sample = plan.GetSample(0);
        var offlineFrame = new OfflineFrame(
            sample,
            4,
            4,
            loaded.Source,
            null,
            null,
            null)
        {
            ExportModelPoses = [new OfflineExportModelPose(modelId, "Hero", ModelRole.Character, new Dictionary<string, Matrix4x4> { ["root"] = Matrix4x4.Identity }, new Dictionary<string, float> { ["smile"] = 0.5f })]
        };

        byte[] rgba = new byte[4 * 4 * 4];
        using var lease = new FrameBufferLease(4, 4, 16, rgba.AsMemory());
        await adapter.ProcessFrameAsync(new ExportFrameContext(0, 1, sample, offlineFrame, 4, 4, rgba.AsMemory(), _directory), Token);

        Assert.NotNull(pluginProc.LastContext);
        Assert.Equal(2.0, pluginProc.LastContext!.Parameters!.NumberValues!["gain"]);
        Assert.Single(pluginProc.LastContext.Models);
        Assert.Equal(255, rgba[0]);

        var request = new ExportRequest(plan);
        await sinkAdapter.BeginAsync(request, Token);
        await sinkAdapter.WriteAsync(sample, lease, Token);
        await sinkAdapter.AbortAsync(new InvalidOperationException("boom"), Token);
        await sinkAdapter.AbortAsync(new InvalidOperationException("second"), Token);

        Assert.Equal(1, pluginSink.BeginCount);
        Assert.Equal(1, pluginSink.WriteCount);
        Assert.Equal(1, pluginSink.AbortCount);
    }

    [Fact]
    public async Task BuildBoneAndMorphSnapshots_ReflectEvaluatedKeyframes_IkOverrides_AndDrafts()
    {
        using var ws = CreateHeadlessWorkspace();
        string pmxPath = WriteRiggedTestPmx("rigged.pmx");
        var asset = EditorProjectWorkspace.LoadModelAssetWithLimits(pmxPath, ws.Preferences.PmxMaxBytes, Token);
        Guid modelId = ws.AddModel(pmxPath, asset, ModelRole.Character);

        var api = ws.CreateScopedWorkspaceService(MakeScope("com.example.eval", PluginCapabilities.All));
        var rot90Y = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f);

        // Register bone/morph/IK keyframes at frame 5 AND inspect tx.Snapshot inside EditAsync
        var editResult = await api.EditAsync("Author keyframes", tx =>
        {
            tx.RegisterBoneKeyframes(modelId,
            [
                new BoneKeyframeData("root", 5, new Vector3(1.5f, 2.0f, -0.5f), rot90Y)
            ]);
            tx.RegisterMorphKeyframes(modelId,
            [
                new MorphKeyframeData("smile", 5, 0.65f)
            ]);
            tx.RegisterIkKeyframe(modelId, new IkKeyframeData(5, true, new Dictionary<string, bool> { ["ik_leg"] = false }));

            // At frame 0, pose draft overrides CurrentTranslation/CurrentRotation/CurrentWeight in tx.Snapshot
            tx.SetBonePoseDraft(modelId, 0, new Vector3(9f, 0f, 0f), Quaternion.Identity);
            tx.SetMorphPoseDraft(modelId, 0, 0.42f);

            var txSnap = tx.Snapshot;
            var txRoot = txSnap.Scene.Models[0].Bones[0];
            Assert.Equal(new Vector3(9f, 0f, 0f), txRoot.CurrentTranslation);
            Assert.Equal(0.42f, txSnap.Scene.Models[0].Morphs[0].CurrentWeight, 3);
            return ValueTask.CompletedTask;
        }, Token);
        Assert.True(editResult.Succeeded);

        // Seek to frame 5 (also testing fractional flooring: 5.75 -> 5.0)
        await api.SeekAsync(5.75, cancellationToken: Token);
        Assert.Equal(5.0, ws.Session!.CurrentFrame);

        var snap = await api.GetSnapshotAsync(Token);
        var model = Assert.Single(snap.Scene.Models);
        var rootBone = model.Bones[0];
        var ikBone = model.Bones.Single(b => b.Name == "ik_leg");
        var smileMorph = model.Morphs[0];

        Assert.Equal(1.5f, rootBone.CurrentTranslation.X, 3);
        Assert.Equal(2.0f, rootBone.CurrentTranslation.Y, 3);
        Assert.Equal(-0.5f, rootBone.CurrentTranslation.Z, 3);
        Assert.True(MathF.Abs(Quaternion.Dot(rot90Y, rootBone.CurrentRotation)) > 0.999f);
        Assert.False(ikBone.IkEnabledOverride);
        Assert.Equal(0.65f, smileMorph.CurrentWeight, 3);
    }

    [Fact]
    public async Task ScenePoses_StageAtomically_RollbackOnThrow_PreserveAllCameraFields_AndUndoRedo()
    {
        using var ws = CreateHeadlessWorkspace();
        string pmxPath = WriteTestPmx("scene-poses.pmx");
        var asset = EditorProjectWorkspace.LoadModelAssetWithLimits(pmxPath, ws.Preferences.PmxMaxBytes, Token);
        ws.AddModel(pmxPath, asset, ModelRole.Character);

        var api = ws.CreateScopedWorkspaceService(MakeScope("com.example.poses", PluginCapabilities.All));
        var bridge = new TrackingHostBridge();
        ws.HostBridge = bridge;

        var camPose = new CameraSnapshot(
            new Vector3(1f, 12f, 2f),
            new Vector3(0.2f, -0.4f, 0.1f),
            -35f,
            42f,
            false,
            IgnoreParentRotation: true,
            ViewOffset: new Vector2(0.5f, -0.25f));
        var lightPose = new LightSnapshot(new Vector3(0.9f, 0.8f, 0.7f), new Vector3(0f, -1f, 0.2f));
        var shadowPose = new SelfShadowSnapshot(2, 120f);

        // 1. Throw inside EditAsync must NOT mutate HostBridge or snapshots
        var failed = await api.EditAsync("Fail scene poses", tx =>
        {
            tx.SetCameraPose(camPose, registerKeyframe: false);
            tx.SetMainLightPose(lightPose, registerKeyframe: false);
            tx.SetSelfShadowPose(shadowPose, registerKeyframe: false);
            throw new InvalidOperationException("Abort scene pose");
        }, Token);
        Assert.False(failed.Succeeded);
        Assert.Equal(0, bridge.ApplyCameraDraftCalls);
        Assert.Equal(0, bridge.ApplyMainLightDraftCalls);
        Assert.Equal(0, bridge.ApplySelfShadowDraftCalls);

        // 2. Commit draft-only scene poses via HostBridge and verify full field preservation + Undo/Redo
        var committed = await api.EditAsync("Stage scene pose drafts", tx =>
        {
            tx.SetCameraPose(camPose, registerKeyframe: false);
            tx.SetMainLightPose(lightPose, registerKeyframe: false);
            tx.SetSelfShadowPose(shadowPose, registerKeyframe: false);

            var liveTx = tx.Snapshot;
            Assert.Equal(camPose, liveTx.Scene.Camera);
            Assert.Equal(lightPose, liveTx.Scene.MainLight);
            Assert.Equal(shadowPose, liveTx.Scene.SelfShadow);
            return ValueTask.CompletedTask;
        }, Token);
        Assert.True(committed.Succeeded);
        Assert.Equal(1, bridge.ApplyCameraDraftCalls);
        Assert.Equal(camPose, bridge.CameraDraft);
        Assert.Equal(lightPose, bridge.MainLightDraft);
        Assert.Equal(shadowPose, bridge.SelfShadowDraft);

        var snapAfter = await api.GetSnapshotAsync(Token);
        Assert.Equal(camPose, snapAfter.Scene.Camera);
        Assert.Equal(lightPose, snapAfter.Scene.MainLight);
        Assert.Equal(shadowPose, snapAfter.Scene.SelfShadow);

        Assert.True(ws.Undo());
        Assert.Null(bridge.CameraDraft);
        Assert.Null(bridge.MainLightDraft);
        Assert.Null(bridge.SelfShadowDraft);

        Assert.True(ws.Redo());
        Assert.Equal(camPose, bridge.CameraDraft);
        Assert.Equal(lightPose, bridge.MainLightDraft);
        Assert.Equal(shadowPose, bridge.SelfShadowDraft);

        // 3. Headless mode (HostBridge = null) draft-only + registerKeyframe: true
        ws.HostBridge = null;
        var headlessCam = new CameraSnapshot(new Vector3(2f, 8f, -1f), new Vector3(0.1f, 0.2f, 0f), -25f, 55f, true);
        var headlessLight = new LightSnapshot(new Vector3(0.4f, 0.5f, 0.6f), new Vector3(0.3f, -1f, 0.4f));
        var headlessShadow = new SelfShadowSnapshot(1, 88f);

        var hlDraft = await api.EditAsync("Headless drafts", tx =>
        {
            tx.SetCameraPose(headlessCam, registerKeyframe: false);
            tx.SetMainLightPose(headlessLight, registerKeyframe: false);
            tx.SetSelfShadowPose(headlessShadow, registerKeyframe: false);
            return ValueTask.CompletedTask;
        }, Token);
        Assert.True(hlDraft.Succeeded);
        var hlSnap = await api.GetSnapshotAsync(Token);
        Assert.Equal(headlessCam, hlSnap.Scene.Camera);
        Assert.Equal(headlessLight, hlSnap.Scene.MainLight);
        Assert.Equal(headlessShadow, hlSnap.Scene.SelfShadow);

        Assert.True(ws.Undo());
        var hlUndo = await api.GetSnapshotAsync(Token);
        Assert.NotEqual(headlessCam, hlUndo.Scene.Camera);
        Assert.True(ws.Redo());
        Assert.Equal(headlessCam, (await api.GetSnapshotAsync(Token)).Scene.Camera);

        // Register keyframe at current frame clears headless draft and commits keyframe
        var regCam = new CameraSnapshot(new Vector3(3f, 9f, 0f), Vector3.Zero, -40f, 35f, true);
        var hlReg = await api.EditAsync("Register camera keyframe", tx =>
        {
            tx.SetCameraPose(regCam, registerKeyframe: true);
            return ValueTask.CompletedTask;
        }, Token);
        Assert.True(hlReg.Succeeded);
        Assert.Equal(regCam.LookAt, (await api.GetSnapshotAsync(Token)).Scene.Camera.LookAt);
        Assert.True(ws.Undo());
        Assert.Equal(headlessCam, (await api.GetSnapshotAsync(Token)).Scene.Camera);
    }

    [Fact]
    public async Task SetCameraPose_RegisterKeyframeWithViewOffset_PreservesActualCameraFramingAndUndoRestores()
    {
        using var ws = CreateHeadlessWorkspace();
        string pmxPath = WriteTestPmx("cam-offset-kf.pmx");
        var asset = EditorProjectWorkspace.LoadModelAssetWithLimits(pmxPath, ws.Preferences.PmxMaxBytes, Token);
        ws.AddModel(pmxPath, asset, ModelRole.Character);

        var api = ws.CreateScopedWorkspaceService(MakeScope("com.example.camoffset", PluginCapabilities.All));
        CameraSnapshot initialCamera = (await api.GetSnapshotAsync(Token)).Scene.Camera;

        var requested = new CameraSnapshot(
            LookAt: new Vector3(1f, 12.5f, -2f),
            AngleRadians: new Vector3(0.15f, -0.35f, 0.08f),
            Distance: -38.5f,
            FovDegrees: 42f,
            Perspective: true,
            ViewOffset: new Vector2(2.5f, -1.75f));
        var requestedPmm = new PmmCameraPose(
            requested.LookAt,
            requested.AngleRadians,
            requested.Distance,
            requested.FovDegrees,
            requested.Perspective,
            ViewOffset: requested.ViewOffset);
        var expectedFolded = requestedPmm.ToKeyframePose();
        var expectedSceneCam = requestedPmm.CreateCamera();
        Matrix4x4 expectedVp = expectedSceneCam.ViewProjection(1920, 1080);

        WorkspaceEditResult regResult = await api.EditAsync("Register offset camera keyframe", tx =>
        {
            tx.SetCameraPose(requested, registerKeyframe: true, frame: 10);
            return ValueTask.CompletedTask;
        }, Token);
        Assert.True(regResult.Succeeded, regResult.ErrorMessage);

        await api.SeekAsync(10d, runPhysicsPreRoll: false, Token);
        WorkspaceSnapshot snapAt10 = await api.GetSnapshotAsync(Token);
        CameraSnapshot evaluated = snapAt10.Scene.Camera;

        // Persisted keyframe and evaluated live camera must fold ViewOffset so actual framing matches exactly.
        Assert.Equal(expectedFolded.LookAt.X, evaluated.LookAt.X, 1e-4f);
        Assert.Equal(expectedFolded.LookAt.Y, evaluated.LookAt.Y, 1e-4f);
        Assert.Equal(expectedFolded.LookAt.Z, evaluated.LookAt.Z, 1e-4f);
        Assert.Equal(Vector2.Zero, evaluated.ViewOffset);

        var actualSceneCam = new PmmCameraPose(
            evaluated.LookAt,
            evaluated.AngleRadians,
            evaluated.Distance,
            evaluated.FovDegrees,
            evaluated.Perspective,
            ViewOffset: evaluated.ViewOffset).CreateCamera();
        Matrix4x4 actualVp = actualSceneCam.ViewProjection(1920, 1080);

        Assert.Equal(expectedSceneCam.Eye.X, actualSceneCam.Eye.X, 1e-4f);
        Assert.Equal(expectedSceneCam.Eye.Y, actualSceneCam.Eye.Y, 1e-4f);
        Assert.Equal(expectedSceneCam.Eye.Z, actualSceneCam.Eye.Z, 1e-4f);
        Assert.Equal(expectedSceneCam.Target.X, actualSceneCam.Target.X, 1e-4f);
        Assert.Equal(expectedSceneCam.Target.Y, actualSceneCam.Target.Y, 1e-4f);
        Assert.Equal(expectedSceneCam.Target.Z, actualSceneCam.Target.Z, 1e-4f);
        Assert.Equal(expectedVp.M11, actualVp.M11, 1e-4f);
        Assert.Equal(expectedVp.M41, actualVp.M41, 1e-4f);
        Assert.Equal(expectedVp.M42, actualVp.M42, 1e-4f);
        Assert.Equal(expectedVp.M43, actualVp.M43, 1e-4f);

        SceneTracksSnapshot tracks = await api.GetSceneTracksAsync(Token);
        CameraKeyframeData kf10 = Assert.Single(tracks.CameraKeyframes, k => k.Frame == 10u);
        Assert.Equal(expectedFolded.LookAt.X, kf10.LookAt.X, 1e-4f);
        Assert.Equal(expectedFolded.LookAt.Y, kf10.LookAt.Y, 1e-4f);
        Assert.Equal(expectedFolded.LookAt.Z, kf10.LookAt.Z, 1e-4f);

        // Undo must restore the pre-registration camera framing cleanly.
        Assert.True(ws.Undo());
        CameraSnapshot afterUndo = (await api.GetSnapshotAsync(Token)).Scene.Camera;
        Assert.Equal(initialCamera.LookAt.X, afterUndo.LookAt.X, 1e-4f);
        Assert.Equal(initialCamera.LookAt.Y, afterUndo.LookAt.Y, 1e-4f);
        Assert.Equal(initialCamera.LookAt.Z, afterUndo.LookAt.Z, 1e-4f);
    }

    [Fact]
    public async Task EditAsync_AndSeekAsync_PreserveUiSynchronizationContext_AndEmitSingleSelectionEvent()
    {
        using var pump = new SingleThreadSyncContextPump();
        using var ws = CreateHeadlessWorkspace();
        string installDir = Path.Combine(_directory, "UiCtxPlugins");
        await using var pluginSvc = new EditorPluginService(
            installDir,
            Path.Combine(installDir, "enabled.json"),
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            workspace: ws);
        ws.AttachPluginService(pluginSvc);

        int selectionEvents = 0;
        using var selSub = pluginSvc.EventBus.CreateScope("com.example.uictx")
            .Subscribe<SelectionChangedEvent>((_, _) =>
            {
                Interlocked.Increment(ref selectionEvents);
                return ValueTask.CompletedTask;
            });

        var bridge = new TrackingHostBridge(() =>
        {
            Assert.Equal(pump.ThreadId, Environment.CurrentManagedThreadId);
            Assert.Same(pump.Context, SynchronizationContext.Current);
        });
        ws.HostBridge = bridge;
        ws.UiThreadMarshaler = pump.InvokeAsync;

        int changedEventsOnUi = 0;
        ws.Changed += (_, _) =>
        {
            Assert.Equal(pump.ThreadId, Environment.CurrentManagedThreadId);
            Assert.Same(pump.Context, SynchronizationContext.Current);
            Interlocked.Increment(ref changedEventsOnUi);
        };

        string pmxPath = WriteTestPmx("uictx.pmx");
        var api = ws.CreateScopedWorkspaceService(MakeScope("com.example.uictx", PluginCapabilities.All));

        // Contend editGate from background thread while running EditAsync with AddModelAsync
        var blocker = Task.Run(() => api.EditAsync("Contender", async tx =>
        {
            Assert.Equal(pump.ThreadId, Environment.CurrentManagedThreadId);
            Assert.Same(pump.Context, SynchronizationContext.Current);
            await Task.Delay(30, Token);
            Assert.Equal(pump.ThreadId, Environment.CurrentManagedThreadId);
            Assert.Same(pump.Context, SynchronizationContext.Current);
        }, Token), Token);

        var addAndSelect = Task.Run(() => api.EditAsync("Add on UI", async tx =>
        {
            Assert.Equal(pump.ThreadId, Environment.CurrentManagedThreadId);
            Assert.Same(pump.Context, SynchronizationContext.Current);
            var added = await tx.AddModelAsync(new WorkspaceAddModelRequest(pmxPath, Role: WorkspaceModelRole.Character), Token);
            Assert.Equal(pump.ThreadId, Environment.CurrentManagedThreadId);
            Assert.Same(pump.Context, SynchronizationContext.Current);
            tx.SetSelection(new SelectionUpdate(SelectedObjectId: added.ObjectId));
        }, Token), Token);

        await blocker;
        var addResult = await addAndSelect;
        Assert.True(addResult.Succeeded);
        Assert.Equal(1, changedEventsOnUi);

        await Task.Run(() => api.SeekAsync(4.5, runPhysicsPreRoll: false, Token), Token);
        Assert.Equal(1, bridge.SeekCalls);
        Assert.False(bridge.LastRunPhysicsPreRoll);

        // Give async EventBus a brief window to deliver
        await Task.Delay(50, Token);
        Assert.Equal(1, Volatile.Read(ref selectionEvents));
    }

    [Fact]
    public async Task EditAsync_InvalidMaterialBindings_RollsBackSession_AndRemoveModelPlusDraftSucceeds()
    {
        using var ws = CreateHeadlessWorkspace();
        string pmxPath = WriteTestPmx("f11c2.pmx");
        var asset = EditorProjectWorkspace.LoadModelAssetWithLimits(pmxPath, ws.Preferences.PmxMaxBytes, Token);
        Guid modelId = ws.AddModel(pmxPath, asset, ModelRole.Character);

        var api = ws.CreateScopedWorkspaceService(MakeScope("com.example.f11c2", PluginCapabilities.All));

        var badResult = await api.EditAsync("Rename plus invalid binding", tx =>
        {
            tx.RenameModel(modelId, "LeakedRename");
            tx.SetMaterialBindings(modelId, 0,
            [
                new StyleMaterialBindingData("mmd", "default", TextureSlots: new Dictionary<string, int> { ["bad"] = 999 })
            ]);
            return ValueTask.CompletedTask;
        }, Token);

        Assert.False(badResult.Succeeded);
        Assert.Equal("f11c2", ws.Session!.Objects[0].Name);

        // Staging a bone draft then removing the model in the same EditAsync must prune the draft and succeed
        var bridge = new TrackingHostBridge();
        ws.HostBridge = bridge;
        var pruneResult = await api.EditAsync("Draft then remove", tx =>
        {
            tx.SetBonePoseDraft(modelId, 0, new Vector3(1, 0, 0), Quaternion.Identity);
            tx.RemoveModel(modelId);
            return ValueTask.CompletedTask;
        }, Token);
        Assert.True(pruneResult.Succeeded);
        Assert.Null(ws.Session);
        Assert.Equal(0, bridge.ApplyBoneDraftCalls);
    }

    [Fact]
    public async Task EditAsync_SoleModelRemoveAndReplace_DoesNotResurrectOrThrow_AndSupportsUndoRedo()
    {
        using var ws = CreateHeadlessWorkspace();
        string pmxA = WriteTestPmx("ModelA.pmx");
        string pmxB = WriteTestPmx("ModelB.pmx");
        var assetA = EditorProjectWorkspace.LoadModelAssetWithLimits(pmxA, ws.Preferences.PmxMaxBytes, Token);
        Guid idA = ws.AddModel(pmxA, assetA, ModelRole.Character);

        var api = ws.CreateScopedWorkspaceService(MakeScope("com.example.f11c3", PluginCapabilities.All));

        // 1. After removing sole model, subsequent mutation of removed model must throw
        var postRemoveThrow = await api.EditAsync("Mutate after remove all", tx =>
        {
            tx.RemoveModel(idA);
            Assert.Empty(tx.Snapshot.Scene.Models);
            Assert.Throws<InvalidOperationException>(() => tx.RenameModel(idA, "Ghost"));
            return ValueTask.CompletedTask;
        }, Token);
        Assert.True(postRemoveThrow.Succeeded);
        Assert.Null(ws.Session);

        Assert.True(ws.Undo());
        Assert.Single(ws.Session!.Objects);
        Assert.Equal("ModelA", ws.Session.Objects[0].Name);

        // 2. Replace sole model in one EditAsync (RemoveModel + AddModelAsync)
        var replaceResult = await api.EditAsync("Replace sole model", async tx =>
        {
            tx.RemoveModel(idA);
            var addedB = await tx.AddModelAsync(new WorkspaceAddModelRequest(pmxB, Role: WorkspaceModelRole.Character), Token);
            Assert.Equal("ModelB", addedB.Name);
            Assert.Single(tx.Snapshot.Scene.Models);
        }, Token);
        Assert.True(replaceResult.Succeeded, replaceResult.ErrorMessage);
        Assert.Single(ws.Session!.Objects);
        Assert.Equal("ModelB", ws.Session.Objects[0].Name);

        Assert.True(ws.Undo());
        Assert.Single(ws.Session!.Objects);
        Assert.Equal("ModelA", ws.Session.Objects[0].Name);

        Assert.True(ws.Redo());
        Assert.Single(ws.Session!.Objects);
        Assert.Equal("ModelB", ws.Session.Objects[0].Name);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CharacterImportPublishesLightIdOnlyWhenAuthorizedAndCreated(bool canLight, bool atLimit)
    {
        using var ws = CreateHeadlessWorkspace();
        string path = WriteTestPmx("actor.pmx");
        if (atLimit)
        {
            var asset = EditorProjectWorkspace.LoadModelAssetWithLimits(path, ws.Preferences.PmxMaxBytes, Token);
            ws.AddModel(path, asset, ModelRole.Prop);
            var existing = Enumerable.Range(0, SceneLightingSnapshot.MaxLights)
                .Select(i => EditorRecoveryNativeLightingTests.Light($"existing {i}") with { Enabled = false });
            ws.EditLighting(new(new SceneLightingSnapshot(existing)));
        }

        string dir = Path.Combine(_directory, "plugins");
        await using var plugins = new EditorPluginService(dir, Path.Combine(dir, "enabled.json"),
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"), workspace: ws);
        ws.AttachPluginService(plugins);
        var notifications = new List<LightingChangedEvent>();
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub = plugins.EventBus.CreateScope("com.example.observer").Subscribe<PluginEvent>((ev, _) =>
        {
            if (ev is LightingChangedEvent light) notifications.Add(light);
            if (ev is SceneChangedEvent { ChangeKind: "end-test" }) delivered.TrySetResult();
            return ValueTask.CompletedTask;
        });

        var caps = canLight ? new[] { PluginCapabilities.WorkspaceScene, PluginCapabilities.WorkspaceLighting }
            : [PluginCapabilities.WorkspaceScene];
        var api = ws.CreateScopedWorkspaceService(MakeScope("com.example.writer", caps));
        Guid actor = Guid.Empty;
        var result = await api.EditAsync("Import character", async tx =>
        {
            var added = await tx.AddModelAsync(new WorkspaceAddModelRequest(path), Token);
            actor = added.ObjectId;
            Assert.Throws<UnauthorizedAccessException>(() => tx.Snapshot);
        }, Token);
        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Contains(ws.Session!.Objects, item => item.Id == actor);
        plugins.EventBus.Publish(new SceneChangedEvent(DateTimeOffset.UtcNow, ws.DocumentId, "end-test"));
        await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        if (canLight && !atLimit)
        {
            var fill = Assert.Single(ws.Session.Lighting.Lights);
            Assert.Equal(fill.Id, Assert.Single(notifications).LightId);
        }
        else
        {
            Assert.Empty(notifications);
            Assert.Equal(atLimit ? SceneLightingSnapshot.MaxLights : 0, ws.Session.Lighting.Lights.Count);
        }
    }

    [Fact]
    public async Task AddModel_SecondModel_PublishesSceneChangedEvent_AndEmptyModelNameRegistersMotion()
    {
        using var ws = CreateHeadlessWorkspace();
        string installDir = Path.Combine(_directory, "Minor2And4Plugins");
        await using var pluginSvc = new EditorPluginService(
            installDir,
            Path.Combine(installDir, "enabled.json"),
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            workspace: ws);
        ws.AttachPluginService(pluginSvc);

        var sceneEvents = new List<SceneChangedEvent>();
        var secondModelSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub = pluginSvc.EventBus.CreateScope("com.example.events")
            .Subscribe<SceneChangedEvent>((ev, _) =>
            {
                lock (sceneEvents)
                {
                    sceneEvents.Add(ev);
                    if (sceneEvents.Count(e => e.ChangeKind == "add-model") >= 2)
                        secondModelSeen.TrySetResult();
                }
                return ValueTask.CompletedTask;
            });

        string pmx1 = WriteTestPmx("first.pmx");
        string pmxNameless = WriteTestPmx("nameless.pmx", modelNameOverride: "");
        var asset1 = EditorProjectWorkspace.LoadModelAssetWithLimits(pmx1, ws.Preferences.PmxMaxBytes, Token);
        var asset2 = EditorProjectWorkspace.LoadModelAssetWithLimits(pmxNameless, ws.Preferences.PmxMaxBytes, Token);

        ws.AddModel(pmx1, asset1, ModelRole.Character);
        Guid namelessId = ws.AddModel(pmxNameless, asset2, ModelRole.Character);

        await secondModelSeen.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal(2, sceneEvents.Count(e => e.ChangeKind == "add-model"));

        var api = ws.CreateScopedWorkspaceService(MakeScope("com.example.nameless", PluginCapabilities.All));
        var regResult = await api.EditAsync("Register on nameless model", tx =>
        {
            tx.RegisterBoneKeyframes(namelessId, [new BoneKeyframeData("root", 2, new Vector3(0, 1, 0), Quaternion.Identity)]);
            tx.RegisterMorphKeyframes(namelessId, [new MorphKeyframeData("smile", 2, 0.5f)]);
            return ValueTask.CompletedTask;
        }, Token);
        Assert.True(regResult.Succeeded, regResult.ErrorMessage);

        var motionCommit = await EditorPluginInterchangeService.ImportWithPluginAsync(
            ws,
            new TestMotionImporter(),
            "dance.motion",
            ImportedAssetKind.Motion,
            targetObjectId: namelessId,
            cancellationToken: Token);
        Assert.Equal(ImportedAssetKind.Motion, motionCommit.Kind);
        Assert.Equal(namelessId, motionCommit.ObjectId);
    }

    [Fact]
    public async Task HeadlessWorkspace_ConcurrentSnapshotReadersDuring25MultiDomainWrites_AreThreadSafe_AndRejectReentrantSnapshot()
    {
        using var ws = CreateHeadlessWorkspace();
        Assert.Null(Avalonia.Application.Current);
        Assert.Null(ws.UiThreadMarshaler);

        string pmxPath = WriteRiggedTestPmx("concurrent_rigged.pmx");
        var asset = EditorProjectWorkspace.LoadModelAssetWithLimits(pmxPath, ws.Preferences.PmxMaxBytes, Token);
        Guid modelId = ws.AddModel(pmxPath, asset, ModelRole.Character);

        var api = ws.CreateScopedWorkspaceService(MakeScope("com.example.concurrent", PluginCapabilities.All));

        // Re-entrant read calls inside an active EditAsync transaction must reject cleanly without deadlocking
        var reentrantResult = await api.EditAsync("Verify reentrant read rejection", async tx =>
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => api.GetSnapshotAsync(Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => api.GetActorMotionAsync(modelId, Token));
            await Assert.ThrowsAsync<InvalidOperationException>(() => api.GetSceneTracksAsync(Token));
            Assert.Single(tx.Snapshot.Scene.Models);
        }, Token);
        Assert.True(reentrantResult.Succeeded, reentrantResult.ErrorMessage);

        int initialLightCount = ws.Session!.Lighting.Lights.Count;
        const int readerCount = 8;
        const int writeIterations = 25;
        var readersReady = new CountdownEvent(readerCount);
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int writerDone = 0;
        int totalReads = 0;

        var readers = Enumerable.Range(0, readerCount).Select(readerIndex => Task.Run(async () =>
        {
            _ = readerIndex;
            readersReady.Signal();
            await startGate.Task;
            int localReads = 0;
            while (Volatile.Read(ref writerDone) == 0 || localReads < 10)
            {
                var snap = await api.GetSnapshotAsync(Token);
                var model = Assert.Single(snap.Scene.Models);
                int boneCount = 0;
                foreach (var bone in model.Bones)
                {
                    _ = bone.Name;
                    boneCount++;
                }
                Assert.Equal(4, boneCount);

                int morphCount = 0;
                foreach (var morph in model.Morphs)
                {
                    _ = morph.CurrentWeight;
                    morphCount++;
                }
                Assert.Equal(1, morphCount);

                int matCount = 0;
                foreach (var mat in model.Materials)
                {
                    _ = mat.Name;
                    matCount++;
                }
                Assert.Equal(1, matCount);

                int lightCount = 0;
                foreach (var light in snap.Scene.NativeLights)
                {
                    _ = light.Name;
                    lightCount++;
                }
                Assert.InRange(lightCount, initialLightCount, initialLightCount + writeIterations);

                localReads++;
                Interlocked.Increment(ref totalReads);
            }
        }, Token)).ToArray();

        var writer = Task.Run(async () =>
        {
            readersReady.Wait(Token);
            startGate.TrySetResult();
            try
            {
                for (int i = 1; i <= writeIterations; i++)
                {
                    int step = i;
                    var editResult = await api.EditAsync($"Concurrent write {step}", async tx =>
                    {
                        tx.RenameModel(modelId, $"concurrent-{step}");
                        tx.SetModelTransform(modelId, new Vector3(step, 0f, 0f), Quaternion.Identity, 1f);
                        tx.AddNativeLight(new NativeLightSnapshot(
                            Guid.Empty, $"Light-{step}", NativeLightKind.Point, new Vector3(0f, step, 0f), Quaternion.Identity, Vector3.One));
                        tx.SetStyleGlobalParameters("style.concurrent", new StyleMaterialBindingData(
                            "style.concurrent", "global", NumberValues: new Dictionary<string, double> { ["step"] = step }));
                        tx.SetPostProcessStack([new PostProcessEntryConfig($"fx.step{step}", step % 2 == 0)]);
                        tx.SetSkyEnvironment(new SkyEnvironmentConfig(step % 2 == 1, $"sky.{step}"));
                        tx.RegisterBoneKeyframes(modelId, [new BoneKeyframeData("root", (uint)step, new Vector3(step * 0.1f, 0f, 0f), Quaternion.Identity)]);
                        tx.RegisterMorphKeyframes(modelId, [new MorphKeyframeData("smile", (uint)step, Math.Clamp(step / 25f, 0f, 1f))]);
                        tx.SetMaterialBindings(modelId, 0, [new StyleMaterialBindingData(
                            "mmd", "default", NumberValues: new Dictionary<string, double> { ["val"] = step })]);
                        await Task.Yield();
                    }, Token);
                    Assert.True(editResult.Succeeded, editResult.ErrorMessage);
                }
            }
            finally
            {
                Volatile.Write(ref writerDone, 1);
            }
        }, Token);

        await Task.WhenAll([writer, .. readers]);
        Assert.True(Volatile.Read(ref totalReads) >= readerCount * 10);

        var finalSnap = await api.GetSnapshotAsync(Token);
        Assert.Equal($"concurrent-{writeIterations}", finalSnap.Scene.Models[0].Name);
        Assert.Equal(initialLightCount + writeIterations, finalSnap.Scene.NativeLights.Count);
    }

    private EditorProjectWorkspace CreateHeadlessWorkspace(IProjectPhysicsBackendProvider? physicsProvider = null)
    {
        var ws = new EditorProjectWorkspace(EditorModernRenderEngine.Instance)
        {
            PackageCacheDirectory = Path.Combine(_directory, "cache-" + Guid.NewGuid().ToString("N")),
            PhysicsProviderFactory = () => physicsProvider ?? new NoPhysicsProvider()
        };
        return ws;
    }

    private string WriteTestPmx(string fileName, string? modelNameOverride = null, IReadOnlyList<string>? extraBoneNames = null)
    {
        var bones = new List<PmxBone>
        {
            new() { Name = "root", EnglishName = "", Position = Vector3.Zero, ParentIndex = -1, DeformDepth = 0, Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate }
        };
        if (extraBoneNames is not null)
        {
            foreach (var boneName in extraBoneNames)
                bones.Add(new() { Name = boneName, EnglishName = "", Position = Vector3.Zero, ParentIndex = 0, DeformDepth = 0, Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate });
        }
        var model = new PmxModel
        {
            Header = new()
            {
                Version = 2, HeaderDataSize = 8, TextEncoding = PmxTextEncoding.Utf8, AdditionalUvCount = 0,
                VertexIndexSize = 1, TextureIndexSize = 1, MaterialIndexSize = 1, BoneIndexSize = 1, MorphIndexSize = 1, RigidBodyIndexSize = 1
            },
            Name = modelNameOverride ?? Path.GetFileNameWithoutExtension(fileName), EnglishName = "", Comment = "", EnglishComment = "",
            Textures = [], Faces = [new(0, 1, 2)],
            Materials = [new()
            {
                Name = "mat", EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1,
                Ambient = Vector3.Zero, DrawMode = PmxDrawModeFlags.None, EdgeColor = Vector4.Zero, EdgeSize = 1,
                TextureIndex = -1, SphereTextureIndex = -1, SphereMode = PmxSphereMode.None, ToonMode = PmxToonMode.Separate, ToonTextureIndex = -1, Memo = "", FaceVertexCount = 3
            }],
            Bones = bones.ToArray(),
            Morphs = [new() { Name = "smile", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Position, PositionOffsets = [new PmxMorph.PositionOffset(0, new Vector3(0, 0.1f, 0))] }],
            DisplayFrames = [], RigidBodies = [], Joints = [], SoftBodies = [],
            Vertices = new[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitY }.Select(position => new PmxVertex
            {
                Position = position, Normal = Vector3.UnitZ, Uv = Vector2.Zero, AdditionalUvs = [], WeightType = PmxVertexWeightType.Bdef1,
                BoneIndices = [0, -1, -1, -1], BoneWeights = [1, 0, 0, 0], EdgeScale = 1
            }).ToArray()
        };
        string path = Path.Combine(_directory, fileName);
        File.WriteAllBytes(path, PmxWriter.ToBytes(model));
        return path;
    }

    private string WriteRiggedTestPmx(string fileName)
    {
        var model = new PmxModel
        {
            Header = new()
            {
                Version = 2, HeaderDataSize = 8, TextEncoding = PmxTextEncoding.Utf8, AdditionalUvCount = 0,
                VertexIndexSize = 1, TextureIndexSize = 1, MaterialIndexSize = 1, BoneIndexSize = 1, MorphIndexSize = 1, RigidBodyIndexSize = 1
            },
            Name = Path.GetFileNameWithoutExtension(fileName), EnglishName = "", Comment = "", EnglishComment = "",
            Textures = [], Faces = [new(0, 1, 2)],
            Materials = [new()
            {
                Name = "mat", EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1,
                Ambient = Vector3.Zero, DrawMode = PmxDrawModeFlags.None, EdgeColor = Vector4.Zero, EdgeSize = 1,
                TextureIndex = -1, SphereTextureIndex = -1, SphereMode = PmxSphereMode.None, ToonMode = PmxToonMode.Separate, ToonTextureIndex = -1, Memo = "", FaceVertexCount = 3
            }],
            Bones =
            [
                new() { Name = "root", EnglishName = "", Position = Vector3.Zero, ParentIndex = -1, DeformDepth = 0, Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate | PmxBoneFlags.Visible },
                new() { Name = "leg", EnglishName = "", Position = new Vector3(0, 1, 0), ParentIndex = 0, DeformDepth = 0, Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.Visible },
                new() { Name = "ankle", EnglishName = "", Position = new Vector3(0, 2, 0), ParentIndex = 1, DeformDepth = 0, Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.Visible },
                new()
                {
                    Name = "ik_leg", EnglishName = "", Position = new Vector3(0, 2, 0), ParentIndex = 0, DeformDepth = 0,
                    Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate | PmxBoneFlags.Ik | PmxBoneFlags.Visible,
                    IkTargetBoneIndex = 2, IkIterationCount = 10, IkLimit = 1f,
                    IkLinks = [new PmxIkLink { BoneIndex = 1, EnableLimit = false }]
                }
            ],
            Morphs = [new() { Name = "smile", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Position, PositionOffsets = [new PmxMorph.PositionOffset(0, new Vector3(0, 0.1f, 0))] }],
            DisplayFrames = [], RigidBodies = [], Joints = [], SoftBodies = [],
            Vertices = new[] { Vector3.Zero, Vector3.UnitX, Vector3.UnitY }.Select(position => new PmxVertex
            {
                Position = position, Normal = Vector3.UnitZ, Uv = Vector2.Zero, AdditionalUvs = [], WeightType = PmxVertexWeightType.Bdef1,
                BoneIndices = [0, -1, -1, -1], BoneWeights = [1, 0, 0, 0], EdgeScale = 1
            }).ToArray()
        };
        string path = Path.Combine(_directory, fileName);
        File.WriteAllBytes(path, PmxWriter.ToBytes(model));
        return path;
    }

    private static void AssertEmptyRequiredExtensions(string pmaPath)
    {
        using var zip = ZipFile.OpenRead(pmaPath);
        using var stream = zip.GetEntry("manifest.json")!.Open();
        using var doc = JsonDocument.Parse(stream);
        var req = doc.RootElement.GetProperty("requiredExtensions");
        Assert.Equal(JsonValueKind.Array, req.ValueKind);
        Assert.Equal(0, req.GetArrayLength());
    }

    private sealed class NoPhysicsProvider : IProjectPhysicsBackendProvider
    {
        public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject actor) => new StubPhysics();
        public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings) => throw new NotSupportedException();
    }

    private sealed class CountingPhysicsProvider : IProjectPhysicsBackendProvider
    {
        public int CreateCount { get; private set; }
        public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject actor)
        {
            CreateCount++;
            return new StubPhysics();
        }
        public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings) => throw new NotSupportedException();
    }

    private sealed class StubPhysics : ICharacterPhysicsBackend
    {
        public string Name => "Stub";
        public IReadOnlyList<string> Diagnostics => Array.Empty<string>();
        public bool SupportsConcurrentIndependentWorlds => true;
        public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> bodyWorldTransforms) { }
        public void SetKinematicTarget(int bodyIndex, Matrix4x4 worldTransform, float stepSeconds) { }
        public Matrix4x4 GetBodyWorldTransform(int bodyIndex) => Matrix4x4.Identity;
        public void Step(float stepSeconds) { }
        public void Dispose() { }
    }

    private sealed class TrackingHostBridge(Action? verifyUiThread = null) : IWorkspaceHostBridge
    {
        public double CurrentFrame { get; private set; }
        public bool IsPlaying => false;
        public SelectionSnapshot Selection { get; private set; } = new(null, Array.Empty<int>(), null, null, Array.Empty<Guid>(), Array.Empty<Guid>(), "Style");
        public CameraSnapshot? CameraDraft { get; private set; }
        public LightSnapshot? MainLightDraft { get; private set; }
        public SelfShadowSnapshot? SelfShadowDraft { get; private set; }
        public int ApplyBoneDraftCalls { get; private set; }
        public int ApplyCameraDraftCalls { get; private set; }
        public int ApplyMainLightDraftCalls { get; private set; }
        public int ApplySelfShadowDraftCalls { get; private set; }
        public int SeekCalls { get; private set; }
        public bool LastRunPhysicsPreRoll { get; private set; } = true;

        public SelectionSnapshot CaptureSelection() => Selection;

        public void ApplySelection(SelectionUpdate update, bool publishEvent = false)
        {
            verifyUiThread?.Invoke();
            Selection = EditorProjectWorkspace.ApplySelectionUpdate(Selection, update);
        }

        public IReadOnlyList<PoseDraftSnapshot> CapturePoseDrafts(IReadOnlyList<SceneActorMotion> actors, int frame)
            => Array.Empty<PoseDraftSnapshot>();

        public Action<bool> ApplyBonePoseDraft(Guid objectId, int boneIndex, Vector3 translation, Quaternion rotation)
        {
            verifyUiThread?.Invoke();
            ApplyBoneDraftCalls++;
            return _ => { };
        }

        public Action<bool> ClearBonePoseDraft(Guid objectId, int boneIndex) => _ => { };
        public Action<bool> ApplyMorphPoseDraft(Guid objectId, int morphIndex, float weight) => _ => { };
        public Action<bool> ClearMorphPoseDraft(Guid objectId, int morphIndex) => _ => { };

        public CameraSnapshot? CaptureCameraDraft() => CameraDraft;
        public LightSnapshot? CaptureMainLightDraft() => MainLightDraft;
        public SelfShadowSnapshot? CaptureSelfShadowDraft() => SelfShadowDraft;

        public Action<bool> ApplyCameraDraft(CameraSnapshot pose, bool clearDraft)
        {
            verifyUiThread?.Invoke();
            ApplyCameraDraftCalls++;
            var before = CameraDraft;
            var after = clearDraft ? null : pose;
            CameraDraft = after;
            return undoing => CameraDraft = undoing ? before : after;
        }

        public Action<bool> ApplyMainLightDraft(LightSnapshot pose, bool clearDraft)
        {
            verifyUiThread?.Invoke();
            ApplyMainLightDraftCalls++;
            var before = MainLightDraft;
            var after = clearDraft ? null : pose;
            MainLightDraft = after;
            return undoing => MainLightDraft = undoing ? before : after;
        }

        public Action<bool> ApplySelfShadowDraft(SelfShadowSnapshot pose, bool clearDraft)
        {
            verifyUiThread?.Invoke();
            ApplySelfShadowDraftCalls++;
            var before = SelfShadowDraft;
            var after = clearDraft ? null : pose;
            SelfShadowDraft = after;
            return undoing => SelfShadowDraft = undoing ? before : after;
        }

        public Task SeekAsync(double frame, bool runPhysicsPreRoll, CancellationToken cancellationToken)
        {
            verifyUiThread?.Invoke();
            SeekCalls++;
            LastRunPhysicsPreRoll = runPhysicsPreRoll;
            CurrentFrame = Math.Floor(frame);
            return Task.CompletedTask;
        }
    }

    private sealed class SingleThreadSyncContextPump : IDisposable
    {
        private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Callback, object? State)> queue = new();
        private readonly Thread thread;
        private readonly ManualResetEventSlim ready = new(false);

        public SynchronizationContext Context { get; private set; } = null!;
        public int ThreadId => thread.ManagedThreadId;

        public SingleThreadSyncContextPump()
        {
            thread = new Thread(() =>
            {
                Context = new PumpContext(queue);
                SynchronizationContext.SetSynchronizationContext(Context);
                ready.Set();
                foreach (var (cb, state) in queue.GetConsumingEnumerable())
                    cb(state);
            }) { IsBackground = true };
            thread.Start();
            ready.Wait();
        }

        public Task InvokeAsync(Func<Task> work)
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Context.Post(async _ =>
            {
                try
                {
                    await work();
                    tcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }, null);
            return tcs.Task;
        }

        public void Dispose()
        {
            queue.CompleteAdding();
            thread.Join(TimeSpan.FromSeconds(2));
            queue.Dispose();
            ready.Dispose();
        }

        private sealed class PumpContext(System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Callback, object? State)> q) : SynchronizationContext
        {
            public override void Post(SendOrPostCallback d, object? state) => q.Add((d, state));
        }
    }

    private sealed class TestMotionImporter : IPluginAssetImporter
    {
        public string ImporterId => "test.motion";
        public LocalizedText DisplayName => LocalizedText.From("Test Motion");
        public IReadOnlyList<string> FileExtensions => [".motion"];
        public ImportedAssetKind SupportedKinds => ImportedAssetKind.Motion;

        public Task<ImportedAssetData> ImportAsync(PluginAssetImportRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult<ImportedAssetData>(new ImportedMotionAsset(
                "Dance",
                [new BoneKeyframeData("root", 4, new Vector3(0, 2, 0), Quaternion.Identity)],
                []));
    }

    private sealed class TestFullMotionImporter : IPluginAssetImporter
    {
        public string ImporterId => "test.full-motion";
        public LocalizedText DisplayName => LocalizedText.From("Test Full Motion");
        public IReadOnlyList<string> FileExtensions => [".motion"];
        public ImportedAssetKind SupportedKinds => ImportedAssetKind.Motion;

        public Task<ImportedAssetData> ImportAsync(PluginAssetImportRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult<ImportedAssetData>(new ImportedMotionAsset(
                "imported-motion",
                [
                    new BoneKeyframeData("root", 0, Vector3.Zero, Quaternion.Identity),
                    new BoneKeyframeData("root", 15, new Vector3(0f, 1.5f, 0f), Quaternion.Identity)
                ],
                [new MorphKeyframeData("smile", 15, 0.75f)]));
    }

    private sealed class TestMeshImporter : IPluginAssetImporter
    {
        public string ImporterId => "test.mesh";
        public LocalizedText DisplayName => LocalizedText.From("Test Mesh");
        public IReadOnlyList<string> FileExtensions => [".obj"];
        public ImportedAssetKind SupportedKinds => ImportedAssetKind.Mesh;

        public Task<ImportedAssetData> ImportAsync(PluginAssetImportRequest request, CancellationToken cancellationToken = default)
        {
            byte[] tex = [255, 255, 255, 255];
            return Task.FromResult<ImportedAssetData>(new ImportedMeshAsset(
                "MeshFromPlugin",
                [
                    new ImportedMeshVertex(Vector3.Zero, Vector3.UnitZ, Vector2.Zero),
                    new ImportedMeshVertex(Vector3.UnitX, Vector3.UnitZ, Vector2.UnitX),
                    new ImportedMeshVertex(Vector3.UnitY, Vector3.UnitZ, Vector2.UnitY)
                ],
                [0, 1, 2],
                [new ImportedMeshMaterial("Mat0", Vector4.One, Vector3.Zero, 5f, Vector3.One, DiffuseTextureIndex: 0)],
                [new ImportedInlineTexture("white", 1, 1, StyleTexturePixelFormat.Rgba8Unorm, tex)],
                [new ImportedBone("root", -1, Vector3.Zero, CanRotate: true, CanTranslate: true)]));
        }
    }

    private sealed class TestPoseImporter : IPluginAssetImporter
    {
        public string ImporterId => "test.pose";
        public LocalizedText DisplayName => LocalizedText.From("Test Pose");
        public IReadOnlyList<string> FileExtensions => [".pose"];
        public ImportedAssetKind SupportedKinds => ImportedAssetKind.Pose;

        public Task<ImportedAssetData> ImportAsync(PluginAssetImportRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult<ImportedAssetData>(new ImportedPoseAsset(
                "Wave",
                [new ImportedBonePose("root", new Vector3(0, 1, 0), Quaternion.Identity)],
                []));
    }

    private sealed class TestLightPackImporter : IPluginAssetImporter
    {
        public string ImporterId => "test.lightpack";
        public LocalizedText DisplayName => LocalizedText.From("Test Light Pack");
        public IReadOnlyList<string> FileExtensions => [".lpk"];
        public ImportedAssetKind SupportedKinds => ImportedAssetKind.LightPack;

        public Task<ImportedAssetData> ImportAsync(PluginAssetImportRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult<ImportedAssetData>(new ImportedLightPackAsset(
                "Studio",
                [new NativeLightSnapshot(Guid.NewGuid(), "Key", NativeLightKind.Directional, Vector3.Zero, Quaternion.Identity, Vector3.One)],
                []));
    }

    private sealed class RecordingExporter : IPluginAssetExporter
    {
        public string ExporterId => "test.exporter";
        public LocalizedText DisplayName => LocalizedText.From("Test Exporter");
        public IReadOnlyList<string> FileExtensions => [".scene"];
        public IReadOnlyList<StyleParameterDescriptor> Options => Array.Empty<StyleParameterDescriptor>();
        public PluginAssetExportRequest? LastRequest { get; private set; }

        public Task ExportAsync(PluginAssetExportRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingFrameProcessor : IPluginExportFrameProcessor
    {
        public string ProcessorId => "proc.test";
        public LocalizedText DisplayName => LocalizedText.From("Recording Processor");
        public int Order => 10;
        public IReadOnlyList<StyleParameterDescriptor> Parameters => Array.Empty<StyleParameterDescriptor>();
        public ExportFrameProcessorContext? LastContext { get; private set; }

        public ValueTask ProcessFrameAsync(ExportFrameProcessorContext context, CancellationToken cancellationToken = default)
        {
            LastContext = context;
            context.RgbaPixels.Span[0] = 255;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingPluginExportSink : IPluginExportSink
    {
        public int BeginCount { get; private set; }
        public int WriteCount { get; private set; }
        public int AbortCount { get; private set; }

        public Task BeginAsync(ExportSinkBeginContext context, CancellationToken cancellationToken = default)
        {
            BeginCount++;
            return Task.CompletedTask;
        }

        public Task WriteFrameAsync(ExportSinkFrame frame, CancellationToken cancellationToken = default)
        {
            WriteCount++;
            return Task.CompletedTask;
        }

        public Task CompleteAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task AbortAsync(Exception? error, CancellationToken cancellationToken = default)
        {
            AbortCount++;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task OutsideParents_FallbackEvaluation_MatchesLive_IncludingPmmTrackWindowsAndGroundParents()
    {
        // Part 1: Static SceneOutsideParentBinding with ChildActor ordered BEFORE ParentActor
        using (var ws = CreateHeadlessWorkspace())
        {
            string childPath = WriteRiggedTestPmx("op_child.pmx");
            string parentPath = WriteRiggedTestPmx("op_parent.pmx");
            var childAsset = EditorProjectWorkspace.LoadModelAssetWithLimits(childPath, ws.Preferences.PmxMaxBytes, Token);
            var parentAsset = EditorProjectWorkspace.LoadModelAssetWithLimits(parentPath, ws.Preferences.PmxMaxBytes, Token);

            Guid childId = ws.AddModel(childPath, childAsset, ModelRole.Character);
            Guid parentId = ws.AddModel(parentPath, parentAsset, ModelRole.Character);

            var api = ws.CreateScopedWorkspaceService(MakeScope("com.example.op.static", PluginCapabilities.All));
            var animRes = await api.EditAsync("Animate parent root", tx =>
            {
                tx.RegisterBoneKeyframes(parentId,
                [
                    new BoneKeyframeData("root", 0, Vector3.Zero, Quaternion.Identity),
                    new BoneKeyframeData("root", 10, new Vector3(10f, 0f, 0f), Quaternion.Identity)
                ]);
                return ValueTask.CompletedTask;
            }, Token);
            Assert.True(animRes.Succeeded, animRes.ErrorMessage);

            // Attach child's ik_leg (3) to parent's leg (1)
            ws.Session!.Edit(edit => edit.OutsideParents.Add(new SceneOutsideParentBinding(childId, 3, parentId, 1, Matrix4x4.Identity)), Token);

            var bridge = new TrackingHostBridge();
            ws.HostBridge = bridge;

            // Live frame 0
            var live0 = await api.GetSnapshotAsync(Token);
            Assert.Equal(childId, live0.Scene.Models[0].ObjectId);
            Assert.Equal(parentId, live0.Scene.Models[1].ObjectId);
            Assert.True(Vector3.Distance(Vector3.Zero, live0.Scene.Models[0].Bones[3].CurrentTranslation) < 1e-4f);

            // Fallback frame 5: bridge.CurrentFrame = 5 while Session.CurrentFrame remains 0
            await api.SeekAsync(5.0, runPhysicsPreRoll: false, Token);
            Assert.Equal(0.0, ws.Session!.CurrentFrame);
            var fallback5 = await api.GetSnapshotAsync(Token);

            // Live frame 5: seek Session to 5 and verify fallback matches live
            ws.Session!.Seek(5.0, Token);
            var live5 = await api.GetSnapshotAsync(Token);
            Assert.True(Vector3.Distance(live5.Scene.Models[0].Bones[3].CurrentTranslation, fallback5.Scene.Models[0].Bones[3].CurrentTranslation) < 1e-4f);
            Assert.True(Vector3.Distance(live5.Scene.Models[0].Bones[1].CurrentTranslation, fallback5.Scene.Models[0].Bones[1].CurrentTranslation) < 1e-4f);
            Assert.True(MathF.Abs(Quaternion.Dot(live5.Scene.Models[0].Bones[1].CurrentRotation, fallback5.Scene.Models[0].Bones[1].CurrentRotation)) > 0.9999f);

            // Active EditAsync tx.Snapshot (stagedEdit != null): stage Parent transform + bone keyframe and verify tx.Snapshot matches committed live
            WorkspaceSnapshot? stagedSnap = null;
            var stageEditRes = await api.EditAsync("Stage parent transform", tx =>
            {
                tx.SetModelTransform(parentId, new Vector3(0f, 2f, 0f), Quaternion.Identity, 1f);
                tx.RegisterBoneKeyframes(parentId, [new BoneKeyframeData("root", 5, new Vector3(7f, 0f, 0f), Quaternion.Identity)]);
                stagedSnap = tx.Snapshot;
                return ValueTask.CompletedTask;
            }, Token);
            Assert.True(stageEditRes.Succeeded, stageEditRes.ErrorMessage);
            Assert.NotNull(stagedSnap);

            var committedLive = await api.GetSnapshotAsync(Token);
            Assert.True(Vector3.Distance(committedLive.Scene.Models[0].Bones[3].CurrentTranslation, stagedSnap!.Scene.Models[0].Bones[3].CurrentTranslation) < 1e-4f);
            Assert.True(Vector3.Distance(committedLive.Scene.Models[0].Bones[1].CurrentTranslation, stagedSnap.Scene.Models[0].Bones[1].CurrentTranslation) < 1e-4f);
            Assert.True(MathF.Abs(Quaternion.Dot(committedLive.Scene.Models[0].Bones[1].CurrentRotation, stagedSnap.Scene.Models[0].Bones[1].CurrentRotation)) > 0.9999f);
        }

        // Part 2: ScenePmmControlState with OutsideParents, GroundOutsideParent (-2), and OutsideParentTrackWindow
        string pmaPath = Path.Combine(_directory, "op_pmm_controls.pma");
        byte[] boneCurve = Enumerable.Repeat(new byte[] { 20, 20, 107, 107 }, 4).SelectMany(b => b).ToArray();
        byte[] camCurve = Enumerable.Repeat(new byte[] { 20, 20, 107, 107 }, 6).SelectMany(b => b).ToArray();
        string childPmxPath = WriteRiggedTestPmx("pmm_child.pmx");
        string parentPmxPath = WriteRiggedTestPmx("pmm_parent.pmx");
        PmxModel childPmx;
        PmxModel parentPmx;
        using (var cs = File.OpenRead(childPmxPath)) childPmx = PmxReader.Read(cs);
        using (var ps = File.OpenRead(parentPmxPath)) parentPmx = PmxReader.Read(ps);
        var childSource = EditorProjectWorkspace.LoadModelAssetWithLimits(childPmxPath, 64 * 1024 * 1024, Token);
        var parentSource = EditorProjectWorkspace.LoadModelAssetWithLimits(parentPmxPath, 64 * 1024 * 1024, Token);

        var composition = new SceneCompositionEditor();
        var childObj = composition.Add("pmm_child", childPmxPath, ModelRole.Character, childSource.Source);
        var parentObj = composition.Add("pmm_parent", parentPmxPath, ModelRole.Character, parentSource.Source);

        var pmmChild = new PmmModel
        {
            Index = 0, DrawOrderIndex = 0, TransformOrderIndex = 0, Visible = true,
            Name = new(0, "pmm_child", []), Path = new(0, childPmxPath, []),
            BoneNames = childPmx.Bones.Select(b => new PmmString(0, b.Name, [])).ToArray(),
            SelectedMorphIndices = [-1, -1, -1, -1],
            InitialBoneKeyframes = childPmx.Bones.Select((_, i) => new PmmBoneKeyframe
            {
                RecordIndex = i, ObjectIndex = i, NextIndex = i == 3 ? 4 : 0, Rotation = Quaternion.Identity, Interpolation = boneCurve,
            }).ToArray(),
            BoneKeyframes =
            [
                // Bone 3 ("ik_leg") has keyframe at frame 10 -> OutsideParentTrackWindow at frame 5 prevents cross-boundary interpolation
                new() { RecordIndex = 4, ObjectIndex = 4, PreviousIndex = 3, NextIndex = 0, Frame = 10, Translation = new Vector3(0f, 0f, 4f), Rotation = Quaternion.Identity, Interpolation = boneCurve }
            ],
            BoneStates = childPmx.Bones.Select((_, i) => new PmmBoneState(i, Vector3.Zero, Quaternion.Identity, false, false, 0)).ToArray(),
            OutsideParentSubjectBoneIndices = [3],
            InitialModelKeyframe = new()
            {
                Visible = true,
                OutsideParents = [new(0, 1, 1)], // frame 0..4: attached to Parent model 1 bone 1 ("leg")
                NextIndex = 1,
            },
            ModelKeyframes =
            [
                // frame 5+: attached to Ground (-2)
                new() { RecordIndex = 1, ObjectIndex = 1, PreviousIndex = 0, NextIndex = 0, Frame = 5, Visible = true, OutsideParents = [new(0, -2, -1)] }
            ],
            OutsideParentStates = [new PmmOutsideParentState(0, 0, int.MaxValue, new(0, -2, -1))],
        };
        var pmmParent = new PmmModel
        {
            Index = 1, DrawOrderIndex = 1, TransformOrderIndex = 1, Visible = true,
            Name = new(0, "pmm_parent", []), Path = new(0, parentPmxPath, []),
            BoneNames = parentPmx.Bones.Select(b => new PmmString(0, b.Name, [])).ToArray(),
            SelectedMorphIndices = [-1, -1, -1, -1],
            InitialBoneKeyframes = parentPmx.Bones.Select((_, i) => new PmmBoneKeyframe
            {
                RecordIndex = i, ObjectIndex = i, NextIndex = i == 0 ? 4 : 0, Rotation = Quaternion.Identity, Interpolation = boneCurve,
            }).ToArray(),
            BoneKeyframes =
            [
                new() { RecordIndex = 4, ObjectIndex = 4, PreviousIndex = 0, NextIndex = 0, Frame = 10, Translation = new Vector3(6f, 0f, 0f), Rotation = Quaternion.Identity, Interpolation = boneCurve }
            ],
            BoneStates = parentPmx.Bones.Select((_, i) => new PmmBoneState(i, Vector3.Zero, Quaternion.Identity, false, false, 0)).ToArray(),
            OutsideParentSubjectBoneIndices = [],
            InitialModelKeyframe = new() { Visible = true, OutsideParents = [], NextIndex = 0 },
            ModelKeyframes = [],
            OutsideParentStates = [],
        };
        var pmmDoc = new PmmDocument
        {
            Version = 2, AnsiCodePage = 932, PanelStates = new byte[7], Models = [pmmChild, pmmParent], Accessories = [],
            OutputWidth = 96, OutputHeight = 72, CameraFov = 45, CurrentFrame = 0,
            Light = new() { Color = Vector3.One, Direction = -Vector3.UnitY, InitialKeyframe = new() { Color = Vector3.One, Direction = -Vector3.UnitY } },
            Settings = new() { CameraLookAtModelIndex = -1, CameraLookAtBoneIndex = -1, EdgeColorRgb = new int[3], UnknownMatrix = new byte[64], PreferredFps = 30 },
            Camera = new()
            {
                Position = new(0, 0, -4), Perspective = true,
                InitialKeyframe = new() { Distance = -4, Fov = 45, Perspective = true, ParentModelIndex = -1, ParentBoneIndex = -1, Interpolation = camCurve },
            },
        };
        var pmmControls = ScenePmmControlState.Create(pmmDoc, [new(childObj.Id, 0, childPmx), new(parentObj.Id, 1, parentPmx)]);
        var childVmd = PmmMotionAdapter.Convert(pmmChild, childPmx);
        var parentVmd = PmmMotionAdapter.Convert(pmmParent, parentPmx);
        var childMotionAsset = SceneMotionAsset.FromMotion(childVmd, "child.vmd");
        var parentMotionAsset = SceneMotionAsset.FromMotion(parentVmd, "parent.vmd");
        var childMotion = new SceneActorMotion(childObj.Id, childPmx, childMotionAsset.Motion, PhysicsEnabled: false, Asset: childMotionAsset);
        var parentMotion = new SceneActorMotion(parentObj.Id, parentPmx, parentMotionAsset.Motion, PhysicsEnabled: false, Asset: parentMotionAsset);
        var sceneMotion = SceneMotionAsset.FromMotion(new VmdMotion
        {
            CameraKeyframes = [new() { Frame = 0, Interest = new(0, 10, 0), Distance = -45, ViewAngle = 30 }]
        }, "scene.vmd");
        using (var buildSession = new SceneProjectSession(
            composition,
            new SceneLightingEditor(),
            [childMotion, parentMotion],
            new NoPhysicsProvider(),
            new ProjectSettings(),
            [],
            sceneMotion,
            [],
            0,
            Token,
            pmmControls))
        {
            PmaProjectStore.Save(pmaPath, buildSession, cancellationToken: Token);
        }

        using var pmmWs = CreateHeadlessWorkspace();
        pmmWs.Open(pmaPath, Token);
        var pmmBridge = new TrackingHostBridge();
        pmmWs.HostBridge = pmmBridge;
        var pmmApi = pmmWs.CreateScopedWorkspaceService(MakeScope("com.example.op.pmm", PluginCapabilities.All));

        // Frame 3: fallback vs live (active PMM dynamic outside-parent to parent bone 1 + OutsideParentTrackWindow [0..5))
        await pmmApi.SeekAsync(3.0, runPhysicsPreRoll: false, Token);
        var pmmFallback3 = await pmmApi.GetSnapshotAsync(Token);
        pmmWs.Session!.Seek(3.0, Token);
        var pmmLive3 = await pmmApi.GetSnapshotAsync(Token);
        Assert.True(Vector3.Distance(pmmLive3.Scene.Models[0].Bones[3].CurrentTranslation, pmmFallback3.Scene.Models[0].Bones[3].CurrentTranslation) < 1e-4f);
        Assert.True(Vector3.Distance(pmmLive3.Scene.Models[0].Bones[1].CurrentTranslation, pmmFallback3.Scene.Models[0].Bones[1].CurrentTranslation) < 1e-4f);

        // Frame 5: fallback vs live (GroundOutsideParent + OutsideParentTrackWindow BeginFrame=5)
        await pmmApi.SeekAsync(5.0, runPhysicsPreRoll: false, Token);
        var pmmFallback5 = await pmmApi.GetSnapshotAsync(Token);
        pmmWs.Session.Seek(5.0, Token);
        var pmmLive5 = await pmmApi.GetSnapshotAsync(Token);
        Assert.True(Vector3.Distance(pmmLive5.Scene.Models[0].Bones[3].CurrentTranslation, pmmFallback5.Scene.Models[0].Bones[3].CurrentTranslation) < 1e-4f);
        Assert.True(Vector3.Distance(pmmLive5.Scene.Models[0].Bones[1].CurrentTranslation, pmmFallback5.Scene.Models[0].Bones[1].CurrentTranslation) < 1e-4f);

        // Active EditAsync tx.Snapshot at frame 5 under GroundOutsideParent + OutsideParentTrackWindow
        WorkspaceSnapshot? pmmStaged5 = null;
        var pmmEditRes = await pmmApi.EditAsync("Stage child transform at frame 5", tx =>
        {
            tx.SetModelTransform(childObj.Id, new Vector3(1f, 0f, 0f), Quaternion.Identity, 1f);
            pmmStaged5 = tx.Snapshot;
            return ValueTask.CompletedTask;
        }, Token);
        Assert.True(pmmEditRes.Succeeded, pmmEditRes.ErrorMessage);
        var pmmCommitted5 = await pmmApi.GetSnapshotAsync(Token);
        Assert.True(Vector3.Distance(pmmCommitted5.Scene.Models[0].Bones[3].CurrentTranslation, pmmStaged5!.Scene.Models[0].Bones[3].CurrentTranslation) < 1e-4f);
        Assert.True(Vector3.Distance(pmmCommitted5.Scene.Models[0].Bones[1].CurrentTranslation, pmmStaged5.Scene.Models[0].Bones[1].CurrentTranslation) < 1e-4f);
    }

    [Fact]
    public async Task PluginInterchange_ImportMotion_SavesAndReloadsWithoutPluginDependency_AndPublishesEvent()
    {
        using var ws = CreateHeadlessWorkspace();
        string installDir = Path.Combine(_directory, "ImportMotionPlugins");
        await using var pluginSvc = new EditorPluginService(
            installDir,
            Path.Combine(installDir, "enabled.json"),
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            workspace: ws);
        ws.AttachPluginService(pluginSvc);

        var animEventTcs = new TaskCompletionSource<AnimationChangedEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub = pluginSvc.EventBus.CreateScope("com.example.import-motion")
            .Subscribe<AnimationChangedEvent>((ev, _) =>
            {
                if (ev.ChangeKind == "import-motion")
                    animEventTcs.TrySetResult(ev);
                return ValueTask.CompletedTask;
            });

        string pmxPath = WriteRiggedTestPmx("actor_motion_import.pmx");
        var asset = EditorProjectWorkspace.LoadModelAssetWithLimits(pmxPath, ws.Preferences.PmxMaxBytes, Token);
        Guid actorId = ws.AddModel(pmxPath, asset, ModelRole.Character);

        var commit = await EditorPluginInterchangeService.ImportWithPluginAsync(
            ws,
            new TestFullMotionImporter(),
            "dance.motion",
            ImportedAssetKind.Motion,
            targetObjectId: actorId,
            cancellationToken: Token);

        Assert.Equal(ImportedAssetKind.Motion, commit.Kind);
        Assert.Equal(actorId, commit.ObjectId);
        var bound = Assert.Single(ws.Motions);
        Assert.NotNull(bound.Asset);
        Assert.True(ReferenceEquals(bound.Motion, bound.Asset!.Motion));

        var animEv = await animEventTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.Equal(actorId, animEv.ObjectId);

        string pmaPath = Path.Combine(_directory, "imported-motion.pma");
        ws.Save(pmaPath, Token);
        AssertEmptyRequiredExtensions(pmaPath);

        using var freshWs = CreateHeadlessWorkspace();
        freshWs.Open(pmaPath, Token);
        var reloaded = Assert.Single(freshWs.Motions);
        Assert.NotNull(reloaded.Asset);
        Assert.Equal(2, reloaded.Motion.BoneKeyframes.Count);
        Assert.Contains(reloaded.Motion.BoneKeyframes, k => k.BoneName == "root" && k.Frame == 15 && k.Translation == new Vector3(0f, 1.5f, 0f));
        var morphKey = Assert.Single(reloaded.Motion.MorphKeyframes);
        Assert.Equal("smile", morphKey.MorphName);
        Assert.Equal((uint)15, morphKey.Frame);
        Assert.Equal(0.75f, morphKey.Weight, 3);
    }

    [Fact]
    public async Task WorkspaceService_EditAsync_AddModelAndAllMotionMutations_SaveReloadAndUndoRedo()
    {
        using var ws = CreateHeadlessWorkspace();
        string pmxPath = WriteRiggedTestPmx("plugin_rigged.pmx");
        var api = ws.CreateScopedWorkspaceService(MakeScope("com.example.motion-edits", PluginCapabilities.All));

        Guid modelId = Guid.Empty;
        var addAndRegister = await api.EditAsync("Add model and author keyframes", async tx =>
        {
            var added = await tx.AddModelAsync(new WorkspaceAddModelRequest(pmxPath, Role: WorkspaceModelRole.Character), Token);
            modelId = added.ObjectId;
            tx.RegisterBoneKeyframes(modelId,
            [
                new BoneKeyframeData("root", 0, Vector3.Zero, Quaternion.Identity),
                new BoneKeyframeData("root", 10, new Vector3(1f, 2f, 3f), Quaternion.Identity)
            ]);
            tx.RegisterMorphKeyframes(modelId,
            [
                new MorphKeyframeData("smile", 0, 0f),
                new MorphKeyframeData("smile", 10, 0.9f)
            ]);
            tx.RegisterIkKeyframe(modelId, new IkKeyframeData(10, true, new Dictionary<string, bool> { ["ik_leg"] = false }));
            tx.SetModelVisibility(modelId, false);
        }, Token);
        Assert.True(addAndRegister.Succeeded, addAndRegister.ErrorMessage);

        var actorAfterAdd = Assert.Single(ws.Motions);
        Assert.NotNull(actorAfterAdd.Asset);
        Assert.True(ReferenceEquals(actorAfterAdd.Motion, actorAfterAdd.Asset!.Motion));

        string pma1 = Path.Combine(_directory, "plugin-motion-1.pma");
        ws.Save(pma1, Token);
        AssertEmptyRequiredExtensions(pma1);

        using (var reload1 = CreateHeadlessWorkspace())
        {
            reload1.Open(pma1, Token);
            var m = Assert.Single(reload1.Motions);
            Assert.Contains(m.Motion.BoneKeyframes, k => k.BoneName == "root" && k.Frame == 10);
            Assert.Contains(m.Motion.MorphKeyframes, k => k.MorphName == "smile" && k.Frame == 10);
            Assert.Contains(m.Motion.IkKeyframes, k => k.Frame == 0 && !k.Visible);
            Assert.Contains(m.Motion.IkKeyframes, k => k.Frame == 10 && k.Switches.Any(s => s.BoneName == "ik_leg" && !s.Enabled));
        }

        var removeResult = await api.EditAsync("Remove bone and morph keyframes and show model", tx =>
        {
            tx.RemoveBoneKeyframes(modelId, "root", [10]);
            tx.RemoveMorphKeyframes(modelId, "smile", [10]);
            tx.SetModelVisibility(modelId, true);
            return ValueTask.CompletedTask;
        }, Token);
        Assert.True(removeResult.Succeeded, removeResult.ErrorMessage);

        string pma2 = Path.Combine(_directory, "plugin-motion-2.pma");
        ws.Save(pma2, Token);

        using (var reload2 = CreateHeadlessWorkspace())
        {
            reload2.Open(pma2, Token);
            var m = Assert.Single(reload2.Motions);
            Assert.DoesNotContain(m.Motion.BoneKeyframes, k => k.BoneName == "root" && k.Frame == 10);
            Assert.DoesNotContain(m.Motion.MorphKeyframes, k => k.MorphName == "smile" && k.Frame == 10);
            Assert.Contains(m.Motion.IkKeyframes, k => k.Frame == 0 && k.Visible);
        }

        // Single-step Undo reverts removal and restores visibility=false, and stays saveable
        Assert.True(ws.Undo());
        string pmaUndo = Path.Combine(_directory, "plugin-motion-undo.pma");
        ws.Save(pmaUndo, Token);
        using (var reloadUndo = CreateHeadlessWorkspace())
        {
            reloadUndo.Open(pmaUndo, Token);
            var m = Assert.Single(reloadUndo.Motions);
            Assert.Contains(m.Motion.BoneKeyframes, k => k.BoneName == "root" && k.Frame == 10);
            Assert.Contains(m.Motion.MorphKeyframes, k => k.MorphName == "smile" && k.Frame == 10);
            Assert.Contains(m.Motion.IkKeyframes, k => k.Frame == 0 && !k.Visible);
        }

        // Single-step Redo re-applies removal and visibility=true, and stays saveable
        Assert.True(ws.Redo());
        string pmaRedo = Path.Combine(_directory, "plugin-motion-redo.pma");
        ws.Save(pmaRedo, Token);
        using (var reloadRedo = CreateHeadlessWorkspace())
        {
            reloadRedo.Open(pmaRedo, Token);
            var m = Assert.Single(reloadRedo.Motions);
            Assert.DoesNotContain(m.Motion.BoneKeyframes, k => k.BoneName == "root" && k.Frame == 10);
            Assert.DoesNotContain(m.Motion.MorphKeyframes, k => k.MorphName == "smile" && k.Frame == 10);
            Assert.Contains(m.Motion.IkKeyframes, k => k.Frame == 0 && k.Visible);
        }
    }

    [Fact]
    public async Task WorkspaceAnimationEditsAndMotionImport_PreserveAnsiCodePageAndModelNameOverride()
    {
        using var ws = CreateHeadlessWorkspace();
        string longModelName = new('x', 22);
        string pmxPath = WriteTestPmx("long_header.pmx", modelNameOverride: longModelName);
        var api = ws.CreateScopedWorkspaceService(MakeScope("com.example.cp936", PluginCapabilities.All));

        var addResult = await api.EditAsync("Add long-named model", async tx =>
        {
            await tx.AddModelAsync(new WorkspaceAddModelRequest(pmxPath, Role: WorkspaceModelRole.Character), Token);
        }, Token);
        Assert.True(addResult.Succeeded, addResult.ErrorMessage);

        Guid actorId = Assert.Single(ws.Motions).ObjectId;
        // Long model name (>20 bytes) intentionally leaves Asset null until SetMotionHeader / BindMotion provides a short header.
        Assert.Null(Assert.Single(ws.Motions).Asset);
        Assert.Single(ws.GetMotionHeaderRequirements());

        var gbkAsset = SceneMotionAsset.FromMotion(
            new VmdMotion { ModelName = "short-936" },
            "custom-936.vmd",
            new VmdWriteOptions { AnsiCodePage = 936 });
        ws.BindMotion(actorId, gbkAsset);

        var editResult = await api.EditAsync("Register keyframe with preserved CP936 header", tx =>
        {
            tx.RegisterBoneKeyframes(actorId, [new BoneKeyframeData("root", 5, new Vector3(0f, 1f, 0f), Quaternion.Identity)]);
            return ValueTask.CompletedTask;
        }, Token);
        Assert.True(editResult.Succeeded, editResult.ErrorMessage);

        var afterEdit = Assert.Single(ws.Motions);
        Assert.NotNull(afterEdit.Asset);
        Assert.Equal(936, afterEdit.Asset!.AnsiCodePage);
        Assert.Equal("custom-936.vmd", afterEdit.Asset.Name);
        Assert.Equal("short-936", afterEdit.Asset.Motion.ModelName);

        // Import motion whose converter sets ModelName to the 22-byte Model.Name:
        // CaptureActorMotion must keep ModelNameOverride ("short-936"), AnsiCodePage (936), and asset name.
        await EditorPluginInterchangeService.ImportWithPluginAsync(
            ws,
            new TestFullMotionImporter(),
            "gbk-dance.motion",
            ImportedAssetKind.Motion,
            targetObjectId: actorId,
            cancellationToken: Token);

        var afterImport = Assert.Single(ws.Motions);
        Assert.NotNull(afterImport.Asset);
        Assert.Equal(936, afterImport.Asset!.AnsiCodePage);
        Assert.Equal("custom-936.vmd", afterImport.Asset.Name);
        Assert.Equal("short-936", afterImport.Asset.Motion.ModelName);

        string pmaPath = Path.Combine(_directory, "preserved-936.pma");
        ws.Save(pmaPath, Token);
        using var reloadedWs = CreateHeadlessWorkspace();
        reloadedWs.Open(pmaPath, Token);
        var reloaded = Assert.Single(reloadedWs.Motions);
        Assert.Equal(936, reloaded.Asset!.AnsiCodePage);
        Assert.Equal("custom-936.vmd", reloaded.Asset.Name);
        Assert.Equal("short-936", reloaded.Motion.ModelName);
        Assert.Contains(reloaded.Motion.MorphKeyframes, k => k.MorphName == "smile" && k.Frame == 15);
    }

    [Fact]
    public async Task TransientNullAsset_PreservesAnsiCodePageAssetNameAndConfirmedHeader_AcrossRecoveryUndoRedoAndSetMotionHeader()
    {
        using var ws = CreateHeadlessWorkspace();
        string longModelName = new('x', 22);
        string pmxPath = WriteTestPmx("transient_null.pmx", modelNameOverride: longModelName, extraBoneNames: ["VeryLongBoneName_16B"]);
        var api = ws.CreateScopedWorkspaceService(MakeScope("com.example.p2", PluginCapabilities.All));

        var addResult = await api.EditAsync("Add long-named model", async tx =>
        {
            await tx.AddModelAsync(new WorkspaceAddModelRequest(pmxPath, Role: WorkspaceModelRole.Character), Token);
        }, Token);
        Assert.True(addResult.Succeeded, addResult.ErrorMessage);

        Guid actorId = Assert.Single(ws.Motions).ObjectId;
        var gbkAsset = SceneMotionAsset.FromMotion(
            new VmdMotion { ModelName = "简体中文" },
            "custom-936.vmd",
            new VmdWriteOptions { AnsiCodePage = 936 });
        ws.BindMotion(actorId, gbkAsset);

        // P2: introduce a >15-byte bone name so CaptureMotion returns null -> Asset becomes null
        var overlongBoneResult = await api.EditAsync("Register >15B bone", tx =>
        {
            tx.RegisterBoneKeyframes(actorId, [new BoneKeyframeData("VeryLongBoneName_16B", 1, new Vector3(0f, 1f, 0f), Quaternion.Identity)]);
            return ValueTask.CompletedTask;
        }, Token);
        Assert.True(overlongBoneResult.Succeeded, overlongBoneResult.ErrorMessage);

        var transientActor = Assert.Single(ws.Motions);
        Assert.Null(transientActor.Asset);
        Assert.NotNull(transientActor.BindingMetadata);
        Assert.Equal(936, transientActor.BindingMetadata!.AnsiCodePage);
        Assert.Equal("custom-936.vmd", transientActor.BindingMetadata.AssetName);
        Assert.Equal("简体中文", transientActor.BindingMetadata.ConfirmedModelName);
        Assert.Empty(ws.GetMotionHeaderRequirements());
        Assert.NotEmpty(ws.GetMotionPersistenceErrors());

        // P2 / P2C: removing the >15-byte bone recovers CP936, custom-936.vmd, and "简体中文" without CP932 fallback overrides
        var removeBoneResult = await api.EditAsync("Remove >15B bone", tx =>
        {
            tx.RemoveBoneKeyframes(actorId, "VeryLongBoneName_16B", [1]);
            return ValueTask.CompletedTask;
        }, Token);
        Assert.True(removeBoneResult.Succeeded, removeBoneResult.ErrorMessage);

        var recovered = Assert.Single(ws.Motions);
        Assert.NotNull(recovered.Asset);
        Assert.Null(recovered.BindingMetadata);
        Assert.Equal(936, recovered.Asset!.AnsiCodePage);
        Assert.Equal("custom-936.vmd", recovered.Asset.Name);
        Assert.Equal("简体中文", recovered.Asset.Motion.ModelName);
        Assert.Empty(recovered.Asset.NameOverrides);

        // Undo back to transient Asset = null, then Redo back to recovered Asset != null
        Assert.True(ws.Undo());
        var undoneTransient = Assert.Single(ws.Motions);
        Assert.Null(undoneTransient.Asset);
        Assert.NotNull(undoneTransient.BindingMetadata);
        Assert.Equal(936, undoneTransient.BindingMetadata!.AnsiCodePage);
        Assert.Equal("custom-936.vmd", undoneTransient.BindingMetadata.AssetName);
        Assert.Equal("简体中文", undoneTransient.BindingMetadata.ConfirmedModelName);

        Assert.True(ws.Redo());
        var redoneRecovered = Assert.Single(ws.Motions);
        Assert.NotNull(redoneRecovered.Asset);
        Assert.Null(redoneRecovered.BindingMetadata);
        Assert.Equal(936, redoneRecovered.Asset!.AnsiCodePage);
        Assert.Equal("custom-936.vmd", redoneRecovered.Asset.Name);
        Assert.Equal("简体中文", redoneRecovered.Asset.Motion.ModelName);

        // Undo back to Asset = null: SetMotionHeader still uses preserved CP936 (fails on >15B bone under CP936, leaving state untouched),
        // then P2D: ImportWithPluginAsync(Motion) replaces tracks and recovers confirmed header, custom-936.vmd & CP936
        Assert.True(ws.Undo());
        Assert.Null(Assert.Single(ws.Motions).Asset);
        var setHeaderEx = Assert.Throws<ArgumentException>(() => ws.SetMotionHeader(actorId, "新短936"));
        Assert.Equal("bones[0].name", setHeaderEx.ParamName);
        Assert.Contains("CP936", setHeaderEx.Message);
        Assert.Null(Assert.Single(ws.Motions).Asset);

        await EditorPluginInterchangeService.ImportWithPluginAsync(
            ws,
            new TestFullMotionImporter(),
            "p2d-dance.motion",
            ImportedAssetKind.Motion,
            targetObjectId: actorId,
            cancellationToken: Token);

        var afterImport = Assert.Single(ws.Motions);
        Assert.NotNull(afterImport.Asset);
        Assert.Null(afterImport.BindingMetadata);
        Assert.Equal(936, afterImport.Asset!.AnsiCodePage);
        Assert.Equal("custom-936.vmd", afterImport.Asset.Name);
        Assert.Equal("简体中文", afterImport.Asset.Motion.ModelName);

        ws.SetMotionHeader(actorId, "新短936");
        var afterSetHeader = Assert.Single(ws.Motions);
        Assert.NotNull(afterSetHeader.Asset);
        Assert.Null(afterSetHeader.BindingMetadata);
        Assert.Equal(936, afterSetHeader.Asset!.AnsiCodePage);
        Assert.Equal("custom-936.vmd", afterSetHeader.Asset.Name);
        Assert.Equal("新短936", afterSetHeader.Asset.Motion.ModelName);

        string pmaPath = Path.Combine(_directory, "transient-recovered.pma");
        ws.Save(pmaPath, Token);
        using var reloadedWs = CreateHeadlessWorkspace();
        reloadedWs.Open(pmaPath, Token);
        var reloaded = Assert.Single(reloadedWs.Motions);
        Assert.Equal(936, reloaded.Asset!.AnsiCodePage);
        Assert.Equal("custom-936.vmd", reloaded.Asset.Name);
        Assert.Equal("新短936", reloaded.Motion.ModelName);
    }

    [Fact]
    public async Task MixedEncodingOriginalModelName_PreservedAcrossAllCapturePaths_PmaRoundTrip_AndSetMotionHeader()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var cp932 = Encoding.GetEncoding(932);
        var cp932ModelName = new VmdEncodedName("ﾓﾃﾞﾙ", cp932.GetBytes("ﾓﾃﾞﾙ"), 932);
        var cp932BoneName = new VmdEncodedName("ﾎﾞｰﾝ", cp932.GetBytes("ﾎﾞｰﾝ"), 932);

        using var ws = CreateHeadlessWorkspace();
        string pmxDiffPath = WriteTestPmx("DifferentModelName.pmx", modelNameOverride: "DifferentModelName", extraBoneNames: ["ﾎﾞｰﾝ"]);
        string pmxSamePath = WriteTestPmx("SameModelName.pmx", modelNameOverride: "ﾓﾃﾞﾙ", extraBoneNames: ["ﾎﾞｰﾝ"]);

        var assetDiff = EditorProjectWorkspace.LoadModelAssetWithLimits(pmxDiffPath, ws.Preferences.PmxMaxBytes, Token);
        var assetSame = EditorProjectWorkspace.LoadModelAssetWithLimits(pmxSamePath, ws.Preferences.PmxMaxBytes, Token);
        Guid actorDiffId = ws.AddModel(pmxDiffPath, assetDiff, ModelRole.Character);
        Guid actorSameId = ws.AddModel(pmxSamePath, assetSame, ModelRole.Character);

        SceneMotionAsset CreateMixedAsset() => SceneMotionAsset.FromMotion(
            new VmdMotion
            {
                ModelName = "ﾓﾃﾞﾙ",
                OriginalModelName = cp932ModelName,
                BoneKeyframes = [new VmdBoneKeyframe { BoneName = "ﾎﾞｰﾝ", OriginalName = cp932BoneName, Frame = 0 }]
            },
            "mixed-936.vmd",
            new VmdWriteOptions { AnsiCodePage = 936, PreserveOriginalNames = true });

        ws.BindMotion(actorDiffId, CreateMixedAsset());
        ws.BindMotion(actorSameId, CreateMixedAsset());

        // 1a. ImportWithPluginAsync(Motion) with Model.Name != "ﾓﾃﾞﾙ"
        await EditorPluginInterchangeService.ImportWithPluginAsync(
            ws,
            new TestFullMotionImporter(),
            "mixed-diff.motion",
            ImportedAssetKind.Motion,
            targetObjectId: actorDiffId,
            cancellationToken: Token);

        var diffAfterImport = ws.Motions.Single(m => m.ObjectId == actorDiffId);
        Assert.NotNull(diffAfterImport.Asset);
        Assert.Equal(936, diffAfterImport.Asset!.AnsiCodePage);
        Assert.Equal("ﾓﾃﾞﾙ", diffAfterImport.Motion.ModelName);
        Assert.Equal(932, diffAfterImport.Motion.OriginalModelName?.AnsiCodePage);
        Assert.Contains(diffAfterImport.Asset.NameOverrides, o => o.Kind == VmdNameKind.Model && o.Name.Value == "ﾓﾃﾞﾙ");

        // 1b. ImportWithPluginAsync(Motion) with Model.Name == "ﾓﾃﾞﾙ" (must copy OriginalModelName even when ModelName matches!)
        await EditorPluginInterchangeService.ImportWithPluginAsync(
            ws,
            new TestFullMotionImporter(),
            "mixed-same.motion",
            ImportedAssetKind.Motion,
            targetObjectId: actorSameId,
            cancellationToken: Token);

        var sameAfterImport = ws.Motions.Single(m => m.ObjectId == actorSameId);
        Assert.NotNull(sameAfterImport.Asset);
        Assert.Equal(936, sameAfterImport.Asset!.AnsiCodePage);
        Assert.Equal("ﾓﾃﾞﾙ", sameAfterImport.Motion.ModelName);
        Assert.Equal(932, sameAfterImport.Motion.OriginalModelName?.AnsiCodePage);
        Assert.Contains(sameAfterImport.Asset.NameOverrides, o => o.Kind == VmdNameKind.Model && o.Name.Value == "ﾓﾃﾞﾙ");

        // 2. CommitDraftMotions
        ws.CommitDraftMotions(
            new Dictionary<Guid, VmdMotion>
            {
                [actorDiffId] = new VmdMotion
                {
                    ModelName = "DifferentModelName",
                    BoneKeyframes = [new VmdBoneKeyframe { BoneName = "root", Frame = 2 }]
                }
            },
            null);
        var diffAfterDrafts = ws.Motions.Single(m => m.ObjectId == actorDiffId);
        Assert.NotNull(diffAfterDrafts.Asset);
        Assert.Equal("ﾓﾃﾞﾙ", diffAfterDrafts.Motion.ModelName);
        Assert.Equal(932, diffAfterDrafts.Motion.OriginalModelName?.AnsiCodePage);
        Assert.Contains(diffAfterDrafts.Asset!.NameOverrides, o => o.Kind == VmdNameKind.Model);

        // 3. ApplyRigSettings with draft.Motion != null
        ws.ApplyRigSettings(new EditorRigSettingsDraft(
            actorDiffId,
            [],
            new VmdMotion
            {
                ModelName = "DifferentModelName",
                IkKeyframes = [new VmdIkKeyframe { Frame = 3, Visible = true }]
            }));
        var diffAfterRig = ws.Motions.Single(m => m.ObjectId == actorDiffId);
        Assert.NotNull(diffAfterRig.Asset);
        Assert.Equal("ﾓﾃﾞﾙ", diffAfterRig.Motion.ModelName);
        Assert.Equal(932, diffAfterRig.Motion.OriginalModelName?.AnsiCodePage);
        Assert.Contains(diffAfterRig.Asset!.NameOverrides, o => o.Kind == VmdNameKind.Model);

        // 4. CommitMotion preserving both Model and Bone NameOverrides
        ws.CommitMotion(actorDiffId, new VmdMotion
        {
            ModelName = "DifferentModelName",
            BoneKeyframes = [new VmdBoneKeyframe { BoneName = "ﾎﾞｰﾝ", OriginalName = cp932BoneName, Frame = 4 }]
        });
        var diffAfterCommit = ws.Motions.Single(m => m.ObjectId == actorDiffId);
        Assert.NotNull(diffAfterCommit.Asset);
        Assert.Equal(936, diffAfterCommit.Asset!.AnsiCodePage);
        Assert.Equal("ﾓﾃﾞﾙ", diffAfterCommit.Motion.ModelName);
        Assert.Equal(932, diffAfterCommit.Motion.OriginalModelName?.AnsiCodePage);
        Assert.Contains(diffAfterCommit.Asset.NameOverrides, o => o.Kind == VmdNameKind.Model && o.Name.Value == "ﾓﾃﾞﾙ");
        Assert.Contains(diffAfterCommit.Asset.NameOverrides, o => o.Kind == VmdNameKind.Bone && o.Name.Value == "ﾎﾞｰﾝ");

        // 5. .pma round-trip preserves mixed-encoding NameOverrides
        string pmaPath = Path.Combine(_directory, "mixed-encoding.pma");
        ws.Save(pmaPath, Token);
        using (var reopened = CreateHeadlessWorkspace())
        {
            reopened.Open(pmaPath, Token);
            var reloadedDiff = reopened.Motions.Single(m => m.ObjectId == actorDiffId);
            Assert.NotNull(reloadedDiff.Asset);
            Assert.Equal(936, reloadedDiff.Asset!.AnsiCodePage);
            Assert.Equal("ﾓﾃﾞﾙ", reloadedDiff.Motion.ModelName);
            Assert.Equal(932, reloadedDiff.Motion.OriginalModelName?.AnsiCodePage);
            Assert.Contains(reloadedDiff.Asset.NameOverrides, o => o.Kind == VmdNameKind.Model && o.Name.Value == "ﾓﾃﾞﾙ");
            Assert.Contains(reloadedDiff.Asset.NameOverrides, o => o.Kind == VmdNameKind.Bone && o.Name.Value == "ﾎﾞｰﾝ");
        }

        // 6. SetMotionHeader supersedes Model override while retaining Bone NameOverrides
        ws.SetMotionHeader(actorDiffId, "新短936");
        var diffAfterSetHeader = ws.Motions.Single(m => m.ObjectId == actorDiffId);
        Assert.NotNull(diffAfterSetHeader.Asset);
        Assert.Equal(936, diffAfterSetHeader.Asset!.AnsiCodePage);
        Assert.Equal("新短936", diffAfterSetHeader.Motion.ModelName);
        Assert.Equal(936, diffAfterSetHeader.Motion.OriginalModelName?.AnsiCodePage);
        Assert.DoesNotContain(diffAfterSetHeader.Asset.NameOverrides, o => o.Kind == VmdNameKind.Model);
        Assert.Contains(diffAfterSetHeader.Asset.NameOverrides, o => o.Kind == VmdNameKind.Bone && o.Name.Value == "ﾎﾞｰﾝ");
    }

    [Fact]
    public async Task EditAsync_HostBridgeFailureRollback_PreservesPriorSessionRedo_ActorDrafts_AndSuppressesSelectionEvent()
    {
        using var ws = CreateHeadlessWorkspace();
        string installDir = Path.Combine(_directory, "RollbackHostBridgePlugins");
        await using var pluginSvc = new EditorPluginService(
            installDir,
            Path.Combine(installDir, "enabled.json"),
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            workspace: ws);
        ws.AttachPluginService(pluginSvc);

        var bridge = new RollbackVerifyingHostBridge();
        ws.HostBridge = bridge;
        ws.Changed += (_, args) =>
        {
            bridge.SynchronizeDraftActors(ws.Motions);
            if (args is not EditorWorkspaceChangedEventArgs { SuppressSelectionEvent: true })
                pluginSvc.EventBus.Publish(new SelectionChangedEvent(DateTimeOffset.UtcNow, ws.CaptureSelectionSummary()));
        };

        string pmx1 = WriteTestPmx("model1.pmx");
        string pmx2 = WriteTestPmx("model2.pmx");
        Guid model1 = ws.AddModel(pmx1, EditorProjectWorkspace.LoadModelAssetWithLimits(pmx1, ws.Preferences.PmxMaxBytes, Token), ModelRole.Character);
        Guid model2 = ws.AddModel(pmx2, EditorProjectWorkspace.LoadModelAssetWithLimits(pmx2, ws.Preferences.PmxMaxBytes, Token), ModelRole.Character);

        var api = ws.CreateScopedWorkspaceService(MakeScope("com.example.rollback", PluginCapabilities.All));

        // Create a prior SessionEdit, then Undo it so both workspace.CanRedo and Session.CanRedo are true
        var priorEdit = await api.EditAsync("Prior rename", tx =>
        {
            tx.RenameModel(model1, "Model1Renamed");
            return ValueTask.CompletedTask;
        }, Token);
        Assert.True(priorEdit.Succeeded, priorEdit.ErrorMessage);
        Assert.True(ws.Undo());
        Assert.Equal("model1", ws.Session!.Objects.Single(o => o.Id == model1).Name);
        Assert.True(ws.CanRedo);
        Assert.True(ws.Session.CanRedo);

        // Stage an unregistered pose draft on model1
        bridge.ActorDrafts[model1] = new Vector3(0.5f, 0.25f, 0f);

        // Subscribe after synchronous setup completes so prior setup events never enter this worker queue.
        // Use a single FIFO subscriber for both SelectionChangedEvent and the drain sentinel.
        int selectionEvents = 0;
        Guid drainBarrierId = Guid.NewGuid();
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var selSub = pluginSvc.EventBus.CreateScope("com.example.rollback")
            .Subscribe<PluginEvent>((evt, _) =>
            {
                switch (evt)
                {
                    case SelectionChangedEvent:
                        Interlocked.Increment(ref selectionEvents);
                        break;
                    case SelectionEventDrainSentinel sentinel when sentinel.BarrierId == drainBarrierId:
                        drained.TrySetResult();
                        break;
                }
                return ValueTask.CompletedTask;
            });

        // Failing EditAsync: removes model1, mutates model2 keyframes, executes 1st HostDraftActions item, throws on 2nd
        bridge.ThrowOnMainLightApply = true;
        var failed = await api.EditAsync("Failing host bridge commit", tx =>
        {
            tx.RemoveModel(model1);
            tx.RegisterBoneKeyframes(model2, [new BoneKeyframeData("root", 5, new Vector3(0f, 3f, 0f), Quaternion.Identity)]);
            tx.SetBonePoseDraft(model2, 0, new Vector3(1f, 2f, 3f), Quaternion.Identity);
            tx.SetMainLightPose(new LightSnapshot(Vector3.One, -Vector3.UnitY), registerKeyframe: false);
            return ValueTask.CompletedTask;
        }, Token);

        Assert.False(failed.Succeeded);
        pluginSvc.EventBus.Publish(new SelectionEventDrainSentinel(DateTimeOffset.UtcNow, drainBarrierId));
        await drained.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);

        // Verify Motions, actorDrafts, partial executedDraftReplay, and SelectionChangedEvent
        Assert.Equal(2, ws.Motions.Count);
        Assert.Empty(ws.Motions.Single(m => m.ObjectId == model2).Motion.BoneKeyframes);
        Assert.True(bridge.ActorDrafts.ContainsKey(model1));
        Assert.Equal(new Vector3(0.5f, 0.25f, 0f), bridge.ActorDrafts[model1]);
        Assert.False(bridge.ActorDrafts.ContainsKey(model2));
        Assert.Equal(0, Volatile.Read(ref selectionEvents));

        // Verify Session.redo stayed synchronized with workspace.redo: Redo restores prior undone SessionEdit, NOT the failed EditAsync
        Assert.True(ws.CanRedo);
        Assert.True(ws.Session.CanRedo);
        Assert.True(ws.Redo());
        Assert.Equal("Model1Renamed", ws.Session.Objects.Single(o => o.Id == model1).Name);
        Assert.Empty(ws.Motions.Single(m => m.ObjectId == model2).Motion.BoneKeyframes);
    }

    [Fact]
    public void CreatePmmCandidate_WithModelHeaderOverrideAndOverlongTrackName_ReportsPersistenceErrorNotMissingHeader()
    {
        const string overlongModelName = "OverlongPmmModel_12345678";
        const string overlongBoneName = "VeryLongBoneName_16B";
        string pmxPath = WriteTestPmx("a_adv_model.pmx", modelNameOverride: overlongModelName, extraBoneNames: [overlongBoneName]);
        var pmx = PmxReader.Read(pmxPath);

        byte[] boneCurve = Enumerable.Repeat(new byte[] { 20, 20, 107, 107 }, 4).SelectMany(b => b).ToArray();
        byte[] camCurve = Enumerable.Repeat(new byte[] { 20, 20, 107, 107 }, 6).SelectMany(b => b).ToArray();
        var pmmModel = new PmmModel
        {
            Index = 0, DrawOrderIndex = 0, TransformOrderIndex = 0, Visible = true,
            Name = new(936, overlongModelName, []), Path = new(936, pmxPath, []),
            BoneNames = pmx.Bones.Select(b => new PmmString(936, b.Name, [])).ToArray(),
            SelectedMorphIndices = [-1, -1, -1, -1],
            InitialBoneKeyframes = pmx.Bones.Select((_, i) => new PmmBoneKeyframe
            {
                RecordIndex = i, ObjectIndex = i, NextIndex = i == 1 ? 2 : 0, Rotation = Quaternion.Identity, Interpolation = boneCurve,
            }).ToArray(),
            BoneKeyframes =
            [
                new() { RecordIndex = 2, ObjectIndex = 2, PreviousIndex = 1, NextIndex = 0, Frame = 5, Translation = new Vector3(1f, 0f, 0f), Rotation = Quaternion.Identity, Interpolation = boneCurve }
            ],
            BoneStates = pmx.Bones.Select((_, i) => new PmmBoneState(i, Vector3.Zero, Quaternion.Identity, false, false, 0)).ToArray(),
            OutsideParentSubjectBoneIndices = [],
            InitialModelKeyframe = new() { Visible = true, OutsideParents = [], NextIndex = 0 },
            ModelKeyframes = [],
            OutsideParentStates = [],
        };
        var pmmDoc = new PmmDocument
        {
            Version = 2, AnsiCodePage = 936, PanelStates = new byte[7], Models = [pmmModel], Accessories = [],
            OutputWidth = 96, OutputHeight = 72, CameraFov = 45, CurrentFrame = 0,
            Light = new() { Color = Vector3.One, Direction = -Vector3.UnitY, InitialKeyframe = new() { Color = Vector3.One, Direction = -Vector3.UnitY } },
            Settings = new() { CameraLookAtModelIndex = -1, CameraLookAtBoneIndex = -1, EdgeColorRgb = new int[3], UnknownMatrix = new byte[64], PreferredFps = 30 },
            Camera = new()
            {
                Position = new(0, 0, -4), Perspective = true,
                InitialKeyframe = new() { Distance = -4, Fov = 45, Perspective = true, ParentModelIndex = -1, ParentBoneIndex = -1, Interpolation = camCurve },
            },
        };

        string pmmPath = Path.Combine(_directory, "a_adv_cp936.pmm");
        File.WriteAllBytes(pmmPath, PmmWriter.ToBytes(pmmDoc, new() { AnsiCodePage = 936, PreserveOriginalStringBytes = false }));

        var plan = PmmProjectReader.Prepare(
            pmmPath,
            new PmmImportOptions { ModelPurposes = new Dictionary<int, ModelPurpose> { [0] = new(ModelRole.Character) } },
            new PmmReadOptions { AnsiCodePage = 936 },
            Token);

        using var cand = EditorProjectInterchange.CreatePmmCandidate(
            plan,
            (model, token) => EditorProjectWorkspace.CreateModelAsset(model.Model, model.Path, token),
            new NoPhysicsProvider(),
            token: Token,
            modelHeaderOverrides: new Dictionary<int, string> { [0] = "短936" });

        Assert.Empty(cand.ModelHeaderOverridesRequired);

        using var ws = CreateHeadlessWorkspace();
        ws.Adopt(cand);

        var actor = Assert.Single(ws.Motions);
        Assert.Null(actor.Asset);
        Assert.NotNull(actor.BindingMetadata);
        Assert.Equal(936, actor.BindingMetadata!.AnsiCodePage);
        Assert.Equal("短936", actor.BindingMetadata.ConfirmedModelName);
        Assert.Equal("短936", actor.Motion.ModelName);

        Assert.Empty(ws.GetMotionHeaderRequirements());
        var persistenceErrors = ws.GetMotionPersistenceErrors();
        Assert.NotEmpty(persistenceErrors);
        Assert.Contains(persistenceErrors, err => err.Contains("CP936", StringComparison.Ordinal) || err.Contains("15", StringComparison.Ordinal));
        Assert.Throws<NotSupportedException>(() => ws.Save(Path.Combine(_directory, "a_adv_should_fail.pma"), Token));
    }

    private sealed record SelectionEventDrainSentinel(DateTimeOffset TimestampUtc, Guid BarrierId) : PluginEvent(TimestampUtc);

    private sealed class RollbackVerifyingHostBridge : IWorkspaceHostBridge
    {
        public Dictionary<Guid, Vector3> ActorDrafts { get; } = [];
        public bool ThrowOnMainLightApply { get; set; }
        public Action? OnBeforeThrowOnMainLightApply { get; set; }
        public bool ThrowOnApplySelection { get; set; }
        public Action? OnBeforeThrowOnApplySelection { get; set; }
        public double CurrentFrame => 0;
        public bool IsPlaying => false;
        private SelectionSnapshot selection = new(null, Array.Empty<int>(), null, null, Array.Empty<Guid>(), Array.Empty<Guid>(), "Style");

        public void SynchronizeDraftActors(IReadOnlyList<SceneActorMotion> actors)
        {
            var valid = actors.Select(a => a.ObjectId).ToHashSet();
            foreach (var key in ActorDrafts.Keys.Where(id => !valid.Contains(id)).ToArray())
                ActorDrafts.Remove(key);
        }

        public SelectionSnapshot CaptureSelection() => selection;
        public void ApplySelection(SelectionUpdate update, bool publishEvent = false)
        {
            if (ThrowOnApplySelection)
            {
                OnBeforeThrowOnApplySelection?.Invoke();
                throw new InvalidOperationException("Simulated selection failure.");
            }
            selection = EditorProjectWorkspace.ApplySelectionUpdate(selection, update);
        }
        public IReadOnlyList<PoseDraftSnapshot> CapturePoseDrafts(IReadOnlyList<SceneActorMotion> actors, int frame)
            => Array.Empty<PoseDraftSnapshot>();

        public Action<bool> ApplyBonePoseDraft(Guid objectId, int boneIndex, Vector3 translation, Quaternion rotation)
        {
            bool hadBefore = ActorDrafts.TryGetValue(objectId, out var before);
            ActorDrafts[objectId] = translation;
            return undoing =>
            {
                if (undoing)
                {
                    if (hadBefore) ActorDrafts[objectId] = before;
                    else ActorDrafts.Remove(objectId);
                }
                else
                {
                    ActorDrafts[objectId] = translation;
                }
            };
        }

        public Action<bool> ClearBonePoseDraft(Guid objectId, int boneIndex) => _ => { };
        public Action<bool> ApplyMorphPoseDraft(Guid objectId, int morphIndex, float weight) => _ => { };
        public Action<bool> ClearMorphPoseDraft(Guid objectId, int morphIndex) => _ => { };
        public CameraSnapshot? CaptureCameraDraft() => null;
        public LightSnapshot? CaptureMainLightDraft() => null;
        public SelfShadowSnapshot? CaptureSelfShadowDraft() => null;
        public Action<bool> ApplyCameraDraft(CameraSnapshot pose, bool clearDraft) => _ => { };
        public Action<bool> ApplyMainLightDraft(LightSnapshot pose, bool clearDraft)
        {
            if (ThrowOnMainLightApply)
            {
                OnBeforeThrowOnMainLightApply?.Invoke();
                throw new InvalidOperationException("Simulated HostBridge failure.");
            }
            return _ => { };
        }
        public Action<bool> ApplySelfShadowDraft(SelfShadowSnapshot pose, bool clearDraft) => _ => { };
        public Task SeekAsync(double frame, bool runPhysicsPreRoll, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class ToggleFailingPhysicsProvider : IProjectPhysicsBackendProvider
    {
        public bool ThrowOnCreate { get; set; }
        public int PoseInitializationSubsteps => ThrowOnCreate
            ? throw new InvalidOperationException("Simulated physics backend failure during rollback.")
            : 0;
        public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject actor)
        {
            if (ThrowOnCreate)
                throw new InvalidOperationException("Simulated physics backend failure during rollback.");
            return new StubPhysics();
        }
        public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings) => throw new NotSupportedException();
    }

    private sealed class DraftClearingVerifyingHostBridge : IWorkspaceHostBridge
    {
        public bool HasCameraDraft { get; set; } = true;
        public bool HasSelfShadowDraft { get; set; } = true;
        public double CurrentFrame => 0;
        public bool IsPlaying => false;
        private readonly SelectionSnapshot selection = new(null, Array.Empty<int>(), null, null, Array.Empty<Guid>(), Array.Empty<Guid>(), "Style");

        public SelectionSnapshot CaptureSelection() => selection;
        public void ApplySelection(SelectionUpdate update, bool publishEvent = false) { }
        public IReadOnlyList<PoseDraftSnapshot> CapturePoseDrafts(IReadOnlyList<SceneActorMotion> actors, int frame) => Array.Empty<PoseDraftSnapshot>();
        public Action<bool> ApplyBonePoseDraft(Guid objectId, int boneIndex, Vector3 translation, Quaternion rotation) => _ => { };
        public Action<bool> ClearBonePoseDraft(Guid objectId, int boneIndex) => _ => { };
        public Action<bool> ApplyMorphPoseDraft(Guid objectId, int morphIndex, float weight) => _ => { };
        public Action<bool> ClearMorphPoseDraft(Guid objectId, int morphIndex) => _ => { };
        public CameraSnapshot? CaptureCameraDraft() => HasCameraDraft ? new(Vector3.Zero, Vector3.Zero, -45f, 30f, true) : null;
        public LightSnapshot? CaptureMainLightDraft() => null;
        public SelfShadowSnapshot? CaptureSelfShadowDraft() => HasSelfShadowDraft ? new(1, 50f) : null;
        public Func<Action<bool>> PrepareClearSceneDrafts(bool clearCamera, bool clearLight)
        {
            bool beforeCam = HasCameraDraft;
            return () =>
            {
                if (clearCamera) HasCameraDraft = false;
                return undoing =>
                {
                    if (clearCamera) HasCameraDraft = undoing ? beforeCam : false;
                };
            };
        }
        public Func<Action<bool>> PrepareSelfShadowDraft(SelfShadowSnapshot pose, bool clearDraft)
        {
            bool beforeShadow = HasSelfShadowDraft;
            return () =>
            {
                HasSelfShadowDraft = !clearDraft;
                return undoing => HasSelfShadowDraft = undoing ? beforeShadow : !clearDraft;
            };
        }
        public Action<bool> ApplyCameraDraft(CameraSnapshot pose, bool clearDraft) => _ => { };
        public Action<bool> ApplyMainLightDraft(LightSnapshot pose, bool clearDraft) => _ => { };
        public Action<bool> ApplySelfShadowDraft(SelfShadowSnapshot pose, bool clearDraft) => _ => { };
        public Task SeekAsync(double frame, bool runPhysicsPreRoll, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task EditAsync_DoubleFailureRollback_ReportsRollbackError_ForcesDirty_AndKeepsSessionAndHistorySynchronized()
    {
        // Case 1: Failure before RecordHistory/MarkChanged (ApplyMainLightDraft throws + RollbackLastEdit throws)
        {
            var physics = new ToggleFailingPhysicsProvider();
            using var ws = CreateHeadlessWorkspace(physics);
            string pmxPath = WriteTestPmx("df_pre.pmx");
            Guid modelId = ws.AddModel(pmxPath, EditorProjectWorkspace.LoadModelAssetWithLimits(pmxPath, ws.Preferences.PmxMaxBytes, Token), ModelRole.Character);

            var api = ws.CreateScopedWorkspaceService(MakeScope("com.example.doublefail.pre", PluginCapabilities.All));
            var prior = await api.EditAsync("Prior rename", tx =>
            {
                tx.RenameModel(modelId, "PriorName");
                return ValueTask.CompletedTask;
            }, Token);
            Assert.True(prior.Succeeded, prior.ErrorMessage);
            Assert.True(ws.Undo());
            Assert.True(ws.CanRedo);
            Assert.True(ws.Session!.CanRedo);

            ws.Save(Path.Combine(_directory, "double-fail-pre.pma"), Token);
            Assert.False(ws.IsDirty);

            var bridge = new RollbackVerifyingHostBridge
            {
                ThrowOnMainLightApply = true,
                OnBeforeThrowOnMainLightApply = () => physics.ThrowOnCreate = true
            };
            ws.HostBridge = bridge;

            var failed = await api.EditAsync("Failing host draft and rollback", tx =>
            {
                tx.RenameModel(modelId, "CommittedPreHistory");
                tx.SetMainLightPose(new LightSnapshot(Vector3.One, -Vector3.UnitY), registerKeyframe: false);
                return ValueTask.CompletedTask;
            }, Token);

            Assert.False(failed.Succeeded);
            Assert.NotNull(failed.ErrorMessage);
            Assert.Contains("Rollback", failed.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Simulated HostBridge failure", failed.ErrorMessage, StringComparison.Ordinal);
            Assert.Contains("Simulated physics backend failure during rollback", failed.ErrorMessage, StringComparison.Ordinal);
            Assert.True(ws.IsDirty);
            Assert.Equal("CommittedPreHistory", ws.Session!.Objects.Single(o => o.Id == modelId).Name);
            Assert.Equal(ws.Session.CanRedo, ws.CanRedo);
            Assert.False(ws.CanRedo);
            Assert.Equal(ws.Session.CanUndo, ws.CanUndo);
            Assert.True(ws.CanUndo);

            physics.ThrowOnCreate = false;
            Assert.True(ws.Undo());
            Assert.Equal("df_pre", ws.Session.Objects.Single(o => o.Id == modelId).Name);
        }

        // Case 2: Failure after RecordHistory/MarkChanged (ApplySelection throws + RollbackLastEdit throws)
        {
            var physics = new ToggleFailingPhysicsProvider();
            using var ws = CreateHeadlessWorkspace(physics);
            string pmxPath = WriteTestPmx("df_post.pmx");
            Guid modelId = ws.AddModel(pmxPath, EditorProjectWorkspace.LoadModelAssetWithLimits(pmxPath, ws.Preferences.PmxMaxBytes, Token), ModelRole.Character);

            var api = ws.CreateScopedWorkspaceService(MakeScope("com.example.doublefail.post", PluginCapabilities.All));
            ws.Save(Path.Combine(_directory, "double-fail-post.pma"), Token);
            Assert.False(ws.IsDirty);

            var bridge = new RollbackVerifyingHostBridge
            {
                ThrowOnApplySelection = true,
                OnBeforeThrowOnApplySelection = () => physics.ThrowOnCreate = true
            };
            ws.HostBridge = bridge;

            var failed = await api.EditAsync("Failing selection and rollback", tx =>
            {
                tx.RenameModel(modelId, "CommittedPostHistory");
                tx.SetSelection(new SelectionUpdate(SelectedObjectId: modelId));
                return ValueTask.CompletedTask;
            }, Token);

            Assert.False(failed.Succeeded);
            Assert.NotNull(failed.ErrorMessage);
            Assert.Contains("Rollback", failed.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Simulated selection failure", failed.ErrorMessage, StringComparison.Ordinal);
            Assert.Contains("Simulated physics backend failure during rollback", failed.ErrorMessage, StringComparison.Ordinal);
            Assert.True(ws.IsDirty);
            Assert.Equal("CommittedPostHistory", ws.Session!.Objects.Single(o => o.Id == modelId).Name);
            Assert.Equal(ws.Session.CanUndo, ws.CanUndo);
            Assert.True(ws.CanUndo);

            physics.ThrowOnCreate = false;
            bridge.ThrowOnApplySelection = false;
            Assert.True(ws.Undo());
            Assert.Equal("df_post", ws.Session.Objects.Single(o => o.Id == modelId).Name);
        }
    }

    [Fact]
    public async Task EditAsync_WhileAwaiting_RejectsConcurrentSyncWorkspaceMutations_ThenCommitsCleanly()
    {
        using var pump = new SingleThreadSyncContextPump();
        using var ws = CreateHeadlessWorkspace();
        ws.UiThreadMarshaler = pump.InvokeAsync;

        string pmxPath = WriteTestPmx("sync_guard.pmx");
        var asset = EditorProjectWorkspace.LoadModelAssetWithLimits(pmxPath, ws.Preferences.PmxMaxBytes, Token);
        Guid modelId = ws.AddModel(pmxPath, asset, ModelRole.Character);

        var api = ws.CreateScopedWorkspaceService(MakeScope("com.example.syncguard", PluginCapabilities.All));
        var enteredTx = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTx = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var editTask = api.EditAsync("Async paused edit", async tx =>
        {
            tx.RenameModel(modelId, "AsyncRenamed");
            enteredTx.TrySetResult();
            await releaseTx.Task;
        }, Token);

        await enteredTx.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);

        // Concurrent sync mutations on UI thread while EditAsync is awaiting must fail with InvalidOperationException
        await pump.InvokeAsync(() =>
        {
            Assert.Throws<InvalidOperationException>(() => ws.Edit(e => e.Composition.SetObjectMetadata(modelId, "Race", ModelRole.Character)));
            Assert.Throws<InvalidOperationException>(() => ws.Undo());
            Assert.Throws<InvalidOperationException>(() => ws.Redo());
            Assert.Throws<InvalidOperationException>(() => ws.Save(Path.Combine(_directory, "blocked-ui.pma"), Token));
            Assert.Throws<InvalidOperationException>(() => ws.AddModel(pmxPath, asset, ModelRole.Prop));
            Assert.Throws<InvalidOperationException>(() => ws.RemoveModel(modelId));
            Assert.Throws<InvalidOperationException>(() => ws.SetDefaultRenderingStyle(RenderingPresetReference.BuiltIn(RenderingStyleId.StarRail)));
            Assert.Throws<InvalidOperationException>(() => ws.SetModelStyle(modelId, RenderingPresetReference.BuiltIn(RenderingStyleId.StarRail)));
            Assert.Throws<InvalidOperationException>(() => ws.SetGuessMaterialRoles(false));
            Assert.Throws<InvalidOperationException>(() => ws.CommitMotion(modelId, new VmdMotion { ModelName = "sync_guard" }));
            Assert.Throws<InvalidOperationException>(() => ws.CommitDraftMotions(new Dictionary<Guid, VmdMotion>(), new VmdMotion()));
            Assert.Throws<InvalidOperationException>(() => ws.CommitSceneMotion(new VmdMotion()));
            Assert.Throws<InvalidOperationException>(() => ws.New());
            return Task.CompletedTask;
        }).WaitAsync(TimeSpan.FromSeconds(5), Token);

        // Concurrent sync mutations from outside thread are also rejected
        Assert.Throws<InvalidOperationException>(() => ws.Edit(e => e.Composition.SetObjectMetadata(modelId, "RaceExternal", ModelRole.Character)));
        Assert.Throws<InvalidOperationException>(() => ws.Undo());
        Assert.Throws<InvalidOperationException>(() => ws.Save(Path.Combine(_directory, "blocked-ext.pma"), Token));

        releaseTx.TrySetResult();
        var editResult = await editTask.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.True(editResult.Succeeded, editResult.ErrorMessage);
        Assert.Equal("AsyncRenamed", ws.Session!.Objects.Single(o => o.Id == modelId).Name);

        // After EditAsync completes, synchronous mutations work normally
        Assert.True(ws.Undo());
        Assert.Equal("sync_guard", ws.Session.Objects.Single(o => o.Id == modelId).Name);
        Assert.True(ws.Redo());
        Assert.Equal("AsyncRenamed", ws.Session.Objects.Single(o => o.Id == modelId).Name);
        string pmaPath = Path.Combine(_directory, "after-sync-guard.pma");
        ws.Save(pmaPath, Token);
        Assert.False(ws.IsDirty);
    }

    [Fact]
    public void CommitDraftMotions_ClearsHostDraftsAndAssignsPostRefreshBeforeChangedEvent()
    {
        using var ws = CreateHeadlessWorkspace();
        string pmxPath = WriteTestPmx("draft_order.pmx");
        ws.AddModel(pmxPath, EditorProjectWorkspace.LoadModelAssetWithLimits(pmxPath, ws.Preferences.PmxMaxBytes, Token), ModelRole.Character);

        var bridge = new DraftClearingVerifyingHostBridge();
        ws.HostBridge = bridge;

        bool observedCameraDraftDuringChanged = true;
        bool observedShadowDraftDuringChanged = true;
        ws.Changed += (_, _) =>
        {
            observedCameraDraftDuringChanged = bridge.HasCameraDraft;
            observedShadowDraftDuringChanged = bridge.HasSelfShadowDraft;
        };

        var sceneMotion = new VmdMotion
        {
            CameraKeyframes = [new VmdCameraKeyframe { Frame = 1, Interest = new(1, 2, 3), Distance = -40, ViewAngle = 35, Perspective = true }],
            SelfShadowKeyframes = [new VmdSelfShadowKeyframe { Frame = 1, Mode = 1, Distance = 50f }]
        };
        ws.CommitDraftMotions(new Dictionary<Guid, VmdMotion>(), sceneMotion, 1, null, registerSelfShadowDraft: true);

        Assert.False(observedCameraDraftDuringChanged);
        Assert.False(observedShadowDraftDuringChanged);
        Assert.False(bridge.HasCameraDraft);
        Assert.False(bridge.HasSelfShadowDraft);

        Assert.True(ws.Undo());
        Assert.True(bridge.HasCameraDraft);
        Assert.True(bridge.HasSelfShadowDraft);

        Assert.True(ws.Redo());
        Assert.False(bridge.HasCameraDraft);
        Assert.False(bridge.HasSelfShadowDraft);
    }

    [Fact]
    public async Task EditorNumberDraft_WhileEditAsyncAwaits_BlocksWriteBeforeMutating_AndResumesAfterCompletion()
    {
        using var ws = CreateHeadlessWorkspace();
        string pmxPath = WriteTestPmx("number_draft_guard.pmx");
        Guid modelId = ws.AddModel(pmxPath, EditorProjectWorkspace.LoadModelAssetWithLimits(pmxPath, ws.Preferences.PmxMaxBytes, Token), ModelRole.Character);

        decimal draftValue = 0.25m;
        EditorNumberDraft CaptureDraft() => EditorNumberDraft.Capture(
            ws,
            selected: () => true,
            valid: () => true,
            read: () => draftValue,
            restore: v => draftValue = v);

        var capturedBefore = CaptureDraft();
        Assert.True(capturedBefore.CanWrite());
        Assert.False(ws.HasActivePluginTransaction);

        var api = ws.CreateScopedWorkspaceService(MakeScope("com.example.numberguard", PluginCapabilities.All));
        var enteredTx = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseTx = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var editTask = api.EditAsync("Paused edit during number draft", async tx =>
        {
            tx.RenameModel(modelId, "NumberGuardRenamed");
            enteredTx.TrySetResult();
            await releaseTx.Task;
        }, Token);

        await enteredTx.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);

        Assert.True(ws.HasActivePluginTransaction);
        Assert.False(capturedBefore.CanWrite());

        var capturedDuring = CaptureDraft();
        Assert.False(capturedDuring.CanWrite());

        bool writeCallbackInvoked = false;
        capturedBefore.Write(() => { writeCallbackInvoked = true; draftValue = 0.99m; });
        capturedDuring.Write(() => { writeCallbackInvoked = true; draftValue = 0.88m; });
        Assert.False(writeCallbackInvoked);
        Assert.Equal(0.25m, draftValue);

        releaseTx.TrySetResult();
        var result = await editTask.WaitAsync(TimeSpan.FromSeconds(5), Token);
        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.False(ws.HasActivePluginTransaction);

        Assert.True(capturedBefore.CanWrite());
        capturedBefore.Write(() => { writeCallbackInvoked = true; draftValue = 0.75m; });
        Assert.True(writeCallbackInvoked);
        Assert.Equal(0.75m, draftValue);

        Assert.True(ws.Undo());
        Assert.Equal(0.25m, draftValue);
        Assert.True(ws.Redo());
        Assert.Equal(0.75m, draftValue);
    }

    [Fact]
    public async Task PreFirstKeyframeVisibility_StagedFallbackAndLiveSnapshotsMatchTimelineAndRealtime()
    {
        using var ws = CreateHeadlessWorkspace();
        string pmxPath = WriteRiggedTestPmx("pre_first_key_vis.pmx");
        var api = ws.CreateScopedWorkspaceService(MakeScope("com.example.pre-first-vis", PluginCapabilities.All));

        Guid modelId = Guid.Empty;
        WorkspaceSnapshot? stagedFrame0 = null;
        var res = await api.EditAsync("Add model and visibility keys after frame 0", async tx =>
        {
            var added = await tx.AddModelAsync(new WorkspaceAddModelRequest(pmxPath, Role: WorkspaceModelRole.Character), Token);
            modelId = added.ObjectId;
            tx.RegisterIkKeyframe(modelId, new IkKeyframeData(5, false));
            tx.RegisterIkKeyframe(modelId, new IkKeyframeData(10, true));
            stagedFrame0 = tx.Snapshot;
        }, Token);
        Assert.True(res.Succeeded, res.ErrorMessage);
        Assert.NotNull(stagedFrame0);

        // First visibility key is frame 5 (Visible=false). Frame 0 must clamp to false in staged tx.Snapshot,
        // matching MmdModelVisibilityTrack and committed live evaluation.
        var stagedModel = Assert.Single(stagedFrame0!.Scene.Models);
        Assert.Equal(modelId, stagedModel.ObjectId);
        Assert.False(stagedModel.Visible);

        var liveFrame0 = await api.GetSnapshotAsync(Token);
        Assert.False(Assert.Single(liveFrame0.Scene.Models).Visible);
        Assert.False(ws.Session!.Actors[0].Visible);

        // Fallback evaluation when HostBridge frame differs from Session.CurrentFrame must evaluate visibility
        // at HostBridge's requested frame rather than returning stale Session.Actors[i].Visible.
        var bridge = new TrackingHostBridge();
        ws.HostBridge = bridge;

        ws.Session!.Seek(10.0, Token);
        Assert.True(ws.Session.Actors[0].Visible);
        await api.SeekAsync(0.0, runPhysicsPreRoll: false, Token);
        Assert.Equal(10.0, ws.Session.CurrentFrame);
        var fallbackFrame0 = await api.GetSnapshotAsync(Token);
        Assert.False(Assert.Single(fallbackFrame0.Scene.Models).Visible);

        ws.Session.Seek(0.0, Token);
        Assert.False(ws.Session.Actors[0].Visible);
        await api.SeekAsync(10.0, runPhysicsPreRoll: false, Token);
        Assert.Equal(0.0, ws.Session.CurrentFrame);
        var fallbackFrame10 = await api.GetSnapshotAsync(Token);
        Assert.True(Assert.Single(fallbackFrame10.Scene.Models).Visible);

        // Verify same-frame duplicate records at the earliest keyframe (frame 5: true then false -> last-wins false)
        // in staged snapshot at frame 0.
        ws.HostBridge = null;
        var actorMotion = Assert.Single(ws.Motions);
        var duplicateMotion = new VmdMotion
        {
            ModelName = actorMotion.Motion.ModelName,
            IkKeyframes =
            [
                new() { Frame = 5, Visible = true },
                new() { Frame = 5, Visible = false },
                new() { Frame = 10, Visible = true }
            ]
        };
        var dupAsset = SceneMotionAsset.FromMotion(duplicateMotion, "dup-vis.vmd");
        ws.Session.Edit(edit =>
        {
            edit.Motions[0] = edit.Motions[0] with
            {
                Motion = dupAsset.Motion,
                Asset = dupAsset
            };
        }, Token);
        Assert.False(ws.Session.Actors[0].Visible);

        WorkspaceSnapshot? stagedDupFrame0 = null;
        var dupRes = await api.EditAsync("Touch transform to observe staged snapshot with duplicate first key", tx =>
        {
            tx.SetModelTransform(modelId, new Vector3(1f, 0f, 0f), Quaternion.Identity, 1f);
            stagedDupFrame0 = tx.Snapshot;
            return ValueTask.CompletedTask;
        }, Token);
        Assert.True(dupRes.Succeeded, dupRes.ErrorMessage);
        Assert.False(Assert.Single(stagedDupFrame0!.Scene.Models).Visible);
    }

    public void Dispose()
    {
        if (!Directory.Exists(_directory)) return;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Directory.Delete(_directory, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }
        }
        try { Directory.Delete(_directory, recursive: true); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { }
    }
}
