// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Mda.App;
using Mda.App.Controls;
using Yukiori.Application;
using Yukiori.Core;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Mda.Rendering.D3D9.Compatibility;
using Yukiori.ViewOutput;
using Mda.ViewOutput.D3D9.Compatibility;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier4;

[Trait("Tier", "Tier4")]
[Collection("E2E.Ui")]
public sealed class T4_NonGpuUiWorkflowScenarios
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T4_01_ThirdPartyPluginDeveloperEndToEndJourney()
    {
        // F1, F2, F3, F13, F14, F15, F16:
        // Build/publish Mda.ShowcasePlugin -> zip -> install -> EditorPluginsWindow badges -> enable ->
        // Plugins main menu -> modal -> panel + pop out -> settings persist -> disable -> restart host.
        using var scope = new E2ETempScope();
        string repoRoot = RepoGateRunner.FindRepoRoot();
        string showcaseProj = Path.Combine(repoRoot, "examples", "Mda.ShowcasePlugin", "Mda.ShowcasePlugin.csproj");
        Assert.True(File.Exists(showcaseProj), $"Expected showcase project '{showcaseProj}'.");

        string publishDir = scope.Subdir("publish/showcase");
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"publish \"{showcaseProj}\" -c Release -o \"{publishDir}\" --no-restore -p:RestoreLockedMode=false -p:CopyOutputSymbolsToPublishDirectory=false",
            WorkingDirectory = repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using (var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start dotnet publish."))
        {
            string stdout = await proc.StandardOutput.ReadToEndAsync(Token);
            string stderr = await proc.StandardError.ReadToEndAsync(Token);
            await proc.WaitForExitAsync(Token);
            Assert.True(proc.ExitCode == 0, $"dotnet publish failed:\n{stdout}\n{stderr}");
        }

        // Verify published output omits Contracts.dll and PDBs.
        Assert.Empty(Directory.EnumerateFiles(publishDir, "*.pdb", SearchOption.AllDirectories));
        Assert.False(File.Exists(Path.Combine(publishDir, "Yukiori.Plugins.Contracts.dll")));
        Assert.True(File.Exists(Path.Combine(publishDir, "mda-plugin.json")));

        string zipPath = PluginPackageBuilder.CreateZipFromDirectory(publishDir, scope.FilePath("dist/showcase.zip"));
        string pluginsRoot = scope.Subdir("Host/Plugins");
        string prefsPath = scope.FilePath("Host/settings/plugins-prefs.json");
        string settingsRoot = scope.Subdir("Host/Plugins/settings");

        var installResult = await PluginPackageInstaller.InstallAsync(zipPath, pluginsRoot, Token);
        Assert.True(installResult.Succeeded, installResult.Diagnostic);
        string pluginId = installResult.PluginId!;

        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                string prevLang = EditorLocalization.CurrentLanguage;
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor(
                    show: true,
                    preferences: HeadlessUiHarness.CreateIsolatedPreferences(scope.Subdir("Editor"), language: "en"),
                    recoveryDirectory: scope.Subdir("Editor"));
                HeadlessUiHarness.SetLanguage("en");
                var pmxModel = SyntheticAssetBuilders.CreateMinimalPmxModel();
                string pmxPath = scope.FilePath("in/actor.pmx");
                Directory.CreateDirectory(Path.GetDirectoryName(pmxPath)!);
                File.WriteAllBytes(pmxPath, SyntheticAssetBuilders.CreateMinimalPmxBytes());
                var asset = EditorProjectWorkspace.CreateModelAsset(pmxModel, pmxPath, Token);
                shell.Workspace.AddModel(pmxPath, asset, ModelRole.Character);

                await using var pluginService = new EditorPluginService(
                    pluginsRoot,
                    prefsPath,
                    new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                    isDefaultPlugin: null,
                    tracksAppLanguage: true,
                    workspace: shell.Workspace,
                    settingsDirectory: settingsRoot);
                window.AttachPlugins(pluginService);
                try
                {
                    await pluginService.InitializeAsync(Token);
                    HeadlessUiHarness.PumpUi();

                    var info = Assert.Single(pluginService.Manager.Plugins, p => p.Id == pluginId);
                    Assert.Equal(PluginState.Disabled, info.State);

                    // Inspect exact localized capability badges in EditorPluginsWindow and enable plugin.
                    var pluginsWin = new EditorPluginsWindow(window, pluginService, shell.Workspace);
                    pluginsWin.Show(window);
                    HeadlessUiHarness.PumpUi();
                    try
                    {
                        var pluginsList = HeadlessUiHarness.FindNamed<ListBox>(pluginsWin, "InstalledPlugins");
                        pluginsList.SelectedItem = info;
                        HeadlessUiHarness.PumpUi();

                        var badgeTexts = HeadlessUiHarness.FindAll<TextBlock>(pluginsWin)
                            .Where(static t => Math.Abs(t.FontSize - 11.0) < 0.01)
                            .Select(static t => t.Text ?? string.Empty)
                            .ToHashSet(StringComparer.Ordinal);
                        string[] expectedBadges =
                        [
                            "User Imported",
                            "Read Workspace",
                            "Scene Editing",
                            "Materials & Styles",
                            "Lighting & Camera",
                            "Workspace Settings",
                            "Editor Commands",
                            "Menu Contributions",
                            "Tool Panels",
                            "Host UI Service",
                            "Post-Process Stack",
                            "Sky & IBL",
                            "Asset Importer",
                            "Asset Exporter",
                            "Frame Processor",
                            "Export Sink",
                            "Event Bus",
                            "Plugin Settings",
                            "Project Extensions"
                        ];
                        foreach (string expectedBadge in expectedBadges)
                            Assert.Contains(expectedBadge, badgeTexts);

                        await pluginService.EnablePluginAsync(pluginId, Token);
                        HeadlessUiHarness.PumpUi();
                    }
                    finally
                    {
                        pluginsWin.Close();
                    }

                    // Click MenuItem inside PluginsTopMenuItem -> confirm modal -> panel -> save settings -> pop out -> disable.
                    var pluginsMenu = HeadlessUiHarness.FindNamed<MenuItem>(window, "PluginsTopMenuItem");
                    var moodRigItem = pluginsMenu.Items.OfType<MenuItem>()
                        .First(m => string.Equals(m.Header?.ToString(), "Apply Showcase Mood Rig", StringComparison.Ordinal));

                    var dialogTask = HeadlessUiHarness.WaitForOwnedDialogAsync(window, Token);
                    HeadlessUiHarness.Click(moodRigItem);
                    var modal = await dialogTask;
                    HeadlessUiHarness.Click(HeadlessUiHarness.FindNamed<Button>(modal, "PluginFormConfirmButton"));

                    for (int i = 0; i < 60; i++)
                    {
                        await Task.Delay(25, Token);
                        HeadlessUiHarness.PumpUi();
                        if (shell.Workspace.Session?.Lighting.Groups.Any(g => g.Name == "API2 Showcase Rig") == true)
                            break;
                    }
                    Assert.Contains(shell.Workspace.Session!.Lighting.Groups, g => g.Name == "API2 Showcase Rig");

                    shell.ShowInspectorPage(EditorInspectorPage.Plugins);
                    HeadlessUiHarness.PumpUi();
                    var pluginsTab = HeadlessUiHarness.FindNamed<TabItem>(window, "PluginsTab");
                    Assert.True(pluginsTab.IsVisible);

                    var dockedHost = HeadlessUiHarness.FindNamed<Control>(window, "DockedPluginPanelHost");
                    var slider = Assert.Single(HeadlessUiHarness.FindAll<EditorValueSlider>(dockedHost));
                    slider.Number = 0.85m;
                    var skyToggle = Assert.Single(HeadlessUiHarness.FindAll<CheckBox>(dockedHost));
                    skyToggle.IsChecked = true;
                    var noteBox = Assert.Single(
                        HeadlessUiHarness.FindAll<TextBox>(dockedHost),
                        static t => string.Equals(t.Watermark, "Optional note...", StringComparison.Ordinal));
                    noteBox.Text = "T4-01 persisted note";
                    HeadlessUiHarness.PumpUi();

                    var saveSettingsBtn = HeadlessUiHarness.FindAll<Button>(dockedHost)
                        .First(b => string.Equals(b.Content?.ToString(), "Save Settings", StringComparison.Ordinal));
                    HeadlessUiHarness.Click(saveSettingsBtn);

                    string settingsFile = Path.Combine(settingsRoot, $"{pluginId}.json");
                    for (int i = 0; i < 40; i++)
                    {
                        await Task.Delay(25, Token);
                        HeadlessUiHarness.PumpUi();
                        if (File.Exists(settingsFile) && (await File.ReadAllTextAsync(settingsFile, Token)).Contains("T4-01 persisted note", StringComparison.Ordinal))
                            break;
                    }
                    Assert.True(File.Exists(settingsFile));
                    string savedSettingsJson = await File.ReadAllTextAsync(settingsFile, Token);
                    Assert.Contains("T4-01 persisted note", savedSettingsJson, StringComparison.Ordinal);
                    Assert.Contains("0.85", savedSettingsJson, StringComparison.Ordinal);

                    var popOutBtn = HeadlessUiHarness.FindNamed<Button>(window, "PopOutPluginPanelButton");
                    HeadlessUiHarness.Click(popOutBtn);
                    HeadlessUiHarness.PumpUi();
                    var poppedWindow = Assert.Single(window.OwnedWindows, static w => w.IsVisible);
                    poppedWindow.Close();
                    HeadlessUiHarness.PumpUi();

                    await pluginService.DisablePluginAsync(pluginId, Token);
                    HeadlessUiHarness.PumpUi();
                    Assert.Empty(pluginService.MenuContributors);
                    Assert.False(pluginsTab.IsVisible);
                }
                finally
                {
                    HeadlessUiHarness.SetLanguage(prevLang);
                    await window.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window);
                }
                return true;
            }, Token).WaitAsync(TimeSpan.FromSeconds(60), Token);

            // Simulated host restart confirms disabled preference & settings durability across restart.
            using var restartWs = new EditorProjectWorkspace();
            restartWs.PackageCacheDirectory = scope.Subdir("RestartCache");
            restartWs.PhysicsProviderFactory = static () => new NoPhysicsProvider();
            await using var restartedHost = new EditorPluginService(
                pluginsRoot,
                prefsPath,
                new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                isDefaultPlugin: null,
                workspace: restartWs,
                settingsDirectory: settingsRoot);
            await restartedHost.InitializeAsync(Token);
            var restartedInfo = Assert.Single(restartedHost.Manager.Plugins, p => p.Id == pluginId);
            Assert.Equal(PluginState.Disabled, restartedInfo.State);

            string persistedSettingsPath = Path.Combine(settingsRoot, $"{pluginId}.json");
            Assert.True(File.Exists(persistedSettingsPath));
            string persistedJson = await File.ReadAllTextAsync(persistedSettingsPath, Token);
            Assert.Contains("T4-01 persisted note", persistedJson, StringComparison.Ordinal);
            Assert.Contains("0.85", persistedJson, StringComparison.Ordinal);

            await restartedHost.EnablePluginAsync(pluginId, Token);
            var panelNode = Assert.IsType<PluginUiColumn>(
                restartedHost.PanelProviders[0].Value.GetPanels()[0].BuildContent(new PluginPanelContext("en", WorkspaceSelectionSummary.Empty, Ui: null)));
            var sliderNode = Assert.IsType<PluginUiSlider>(panelNode.Children[0]);
            Assert.Equal(0.85, sliderNode.Value, 2);
            var sectionNode = Assert.IsType<PluginUiSection>(panelNode.Children[2]);
            var toggleNode = Assert.IsType<PluginUiToggle>(sectionNode.Children[0]);
            Assert.True(toggleNode.Value);
            var textNode = Assert.IsType<PluginUiTextInput>(sectionNode.Children[2]);
            Assert.Equal("T4-01 persisted note", textNode.Value);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }

    [Fact]
    public async Task T4_02_CharacterAnimatorWorkflowContextMenuModalEditAsyncCoalescedEventsAndUndo()
    {
        // F4, F11, F13, F14:
        // Select bone -> BoneContextMenu -> modal -> EditAsync (bone/morph keys, pose draft, IK/physics, Seek(30)) ->
        // coalesced events notify panel -> 1 atomic Undo reverts all -> 1 Redo restores all.
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("Plugins");
        string pluginDir = scope.Subdir("Plugins/com.e2e.t402");

        const string animatorSource = """
            using System;
            using System.Collections.Generic;
            using System.Numerics;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace T402Fixture;

            public sealed class AnimatorPlugin : IMdaPlugin, IPluginMenuContributor, IPluginPanelProvider, IPluginPanelDefinition
            {
                private int _animEvents;
                private int _frameEvents;
                private double _lastFrame = -1;
                public string PanelId => "t402.animator";
                public LocalizedText Title => LocalizedText.From("Animator Helper");
                public LocalizedText? Description => null;
                public int PreferredOrder => 0;
                public bool CanPopOut => true;
                public event EventHandler? StateChanged;

                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    var ws = context.Services.GetService<IWorkspaceService>();
                    var bus = context.Services.GetService<IPluginEventBus>();
                    bus.Subscribe<AnimationChangedEvent>(_ => { Interlocked.Increment(ref _animEvents); StateChanged?.Invoke(this, EventArgs.Empty); });
                    bus.Subscribe<FrameChangedEvent>(evt => { Interlocked.Increment(ref _frameEvents); _lastFrame = evt.CurrentFrame; StateChanged?.Invoke(this, EventArgs.Empty); });
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "anim-modal", new AnimModalCommand(ws));
                    context.RegisterExtension(PluginCapabilities.EditorMenus, "anim-menu", this);
                    context.RegisterExtension(PluginCapabilities.EditorPanels, "anim-panel", this);
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                public IReadOnlyList<PluginMenuContribution> GetMenuContributions() =>
                    [new PluginMenuContribution("bone-anim", PluginMenuLocation.BoneContextMenu, LocalizedText.From("Apply Anim Batch"), "anim-modal")];

                public IReadOnlyList<IPluginPanelDefinition> GetPanels() => [this];

                public PluginUiNode BuildContent(PluginPanelContext context) =>
                    new PluginUiColumn("root", [new PluginUiText("status", LocalizedText.From($"Anim={Volatile.Read(ref _animEvents)};Frame={_lastFrame};FrameEvents={Volatile.Read(ref _frameEvents)}"))]);

                public ValueTask OnActionAsync(PluginUiActionEvent action, CancellationToken cancellationToken) => ValueTask.CompletedTask;

                private sealed class AnimModalCommand(IWorkspaceService ws) : IPluginCommand
                {
                    public LocalizedText Title => LocalizedText.From("Apply Anim Batch");
                    public LocalizedText? Description => null;

                    public async ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
                    {
                        var form = await context.Ui!.ShowFormAsync(new PluginFormRequest(
                            LocalizedText.From("Animator Batch"),
                            [new PluginUiNumberBox("frame", LocalizedText.From("Target Frame"), 30, 0, 300)]), cancellationToken);
                        if (form is not { Confirmed: true })
                            return new PluginCommandResult("canceled");

                        var snap = await ws.GetSnapshotAsync(cancellationToken);
                        var model = snap.Scene.Models[0];
                        await ws.EditAsync("AnimatorBatch", tx =>
                        {
                            tx.RegisterBoneKeyframes(model.ObjectId, [new BoneKeyframeData(model.Bones[0].Name, 30, new Vector3(0.5f, 1.2f, 0f), Quaternion.Identity)]);
                            if (model.Morphs.Count > 0)
                                tx.RegisterMorphKeyframes(model.ObjectId, [new MorphKeyframeData(model.Morphs[0].Name, 30, 0.8f)]);
                            tx.SetBonePoseDraft(model.ObjectId, 0, new Vector3(0.1f, 0.2f, 0f), Quaternion.Identity);
                            tx.SetModelAnimationFlags(model.ObjectId, ikEnabled: false, physicsEnabled: false);
                            return ValueTask.CompletedTask;
                        }, cancellationToken);

                        for (int f = 0; f <= 30; f++)
                            await ws.SeekAsync(f, runPhysicsPreRoll: false, cancellationToken);

                        return new PluginCommandResult("applied");
                    }
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "com.e2e.t402",
                Name = "T4-02 Animator",
                EntryAssembly = "T402Fixture.dll",
                EntryType = "T402Fixture.AnimatorPlugin",
                Capabilities =
                [
                    PluginCapabilities.EditorCommands,
                    PluginCapabilities.EditorMenus,
                    PluginCapabilities.EditorPanels,
                    PluginCapabilities.EditorUi,
                    PluginCapabilities.EditorEvents,
                    PluginCapabilities.WorkspaceRead,
                    PluginCapabilities.WorkspaceAnimation
                ]
            },
            animatorSource,
            cancellationToken: Token);

        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor(show: true, recoveryDirectory: scope.Subdir("Editor"));
                var pmxModel = SyntheticAssetBuilders.CreateMinimalPmxModel(morphNames: ["blink"]);
                string pmxPath = scope.FilePath("in/actor.pmx");
                Directory.CreateDirectory(Path.GetDirectoryName(pmxPath)!);
                File.WriteAllBytes(pmxPath, SyntheticAssetBuilders.CreateMinimalPmxBytes(morphNames: ["blink"]));
                var asset = EditorProjectWorkspace.CreateModelAsset(pmxModel, pmxPath, Token);
                Guid actorId = shell.Workspace.AddModel(pmxPath, asset, ModelRole.Character);

                await using var pluginService = new EditorPluginService(
                    pluginsRoot,
                    scope.FilePath("settings/plugins.json"),
                    new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                    isDefaultPlugin: plugin => plugin.Id is "com.e2e.t402",
                    workspace: shell.Workspace,
                    settingsDirectory: scope.Subdir("PluginSettings"));
                window.AttachPlugins(pluginService);
                try
                {
                    await pluginService.InitializeAsync(Token);
                    var wsSvc = HeadlessUiHarness.CreateScopedWorkspaceService(shell.Workspace, PluginCapabilities.All.ToArray());

                    await wsSvc.EditAsync("SelectBone", tx =>
                    {
                        tx.SetSelection(new SelectionUpdate(SelectedObjectId: actorId, SelectedBoneIndices: [0]));
                        return ValueTask.CompletedTask;
                    }, Token);
                    HeadlessUiHarness.PumpUi();

                    var boneNode = shell.Browser.BoneGroups.SelectMany(static g => g.Children).First();
                    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                    var items = (Control[])typeof(EditorWindow).GetMethod("TreeContextItems", flags)!.Invoke(window, [boneNode, true])!;
                    var boneMenuItem = items.OfType<MenuItem>().First(m => m.Header?.ToString()?.Contains("Apply Anim Batch", StringComparison.Ordinal) == true);

                    var dialogTask = HeadlessUiHarness.WaitForOwnedDialogAsync(window, Token);
                    HeadlessUiHarness.Click(boneMenuItem);
                    var modal = await dialogTask;
                    HeadlessUiHarness.Click(HeadlessUiHarness.FindNamed<Button>(modal, "PluginFormConfirmButton"));

                    shell.ShowInspectorPage(EditorInspectorPage.Plugins);
                    HeadlessUiHarness.PumpUi();
                    var dockedHost = HeadlessUiHarness.FindNamed<Control>(window, "DockedPluginPanelHost");

                    WorkspaceSnapshot? snapAfter = null;
                    string? panelStatus = null;
                    for (int i = 0; i < 60; i++)
                    {
                        await Task.Delay(25, Token);
                        HeadlessUiHarness.PumpUi();
                        snapAfter = await wsSvc.GetSnapshotAsync(Token);
                        panelStatus = HeadlessUiHarness.FindAll<TextBlock>(dockedHost)
                            .Select(static t => t.Text)
                            .FirstOrDefault(static text => text is not null
                                && text.Contains("Anim=", StringComparison.Ordinal)
                                && text.Contains(";Frame=30;", StringComparison.Ordinal)
                                && !text.Contains("Anim=0;", StringComparison.Ordinal));
                        if (Math.Abs(snapAfter.Playback.CurrentFrame - 30.0) < 0.01
                            && !snapAfter.Scene.Models[0].IkEnabled
                            && !snapAfter.Scene.Models[0].PhysicsEnabled
                            && snapAfter.Scene.Models[0].PoseDrafts.Count > 0
                            && panelStatus is not null)
                            break;
                    }

                    Assert.NotNull(snapAfter);
                    Assert.Equal(30.0, snapAfter!.Playback.CurrentFrame, 3);
                    Assert.False(snapAfter.Scene.Models[0].IkEnabled);
                    Assert.False(snapAfter.Scene.Models[0].PhysicsEnabled);
                    Assert.NotEmpty(snapAfter.Scene.Models[0].PoseDrafts);
                    Assert.NotNull(panelStatus);

                    var motionAfter = await wsSvc.GetActorMotionAsync(actorId, Token);
                    Assert.Contains(motionAfter.BoneKeyframes, k => k.BoneName == "root" && k.Frame == 30);
                    Assert.Contains(motionAfter.MorphKeyframes, k => k.MorphName == "blink" && k.Frame == 30);

                    // Single Undo reverts entire AnimatorBatch atomically; single Redo reapplies it.
                    Assert.True(shell.Workspace.Undo());
                    var snapUndone = await wsSvc.GetSnapshotAsync(Token);
                    Assert.True(snapUndone.Scene.Models[0].IkEnabled);
                    Assert.True(snapUndone.Scene.Models[0].PhysicsEnabled);
                    Assert.Empty(snapUndone.Scene.Models[0].PoseDrafts);
                    var motionUndone = await wsSvc.GetActorMotionAsync(actorId, Token);
                    Assert.Empty(motionUndone.BoneKeyframes);
                    Assert.Empty(motionUndone.MorphKeyframes);

                    Assert.True(shell.Workspace.Redo());
                    var snapRedone = await wsSvc.GetSnapshotAsync(Token);
                    Assert.False(snapRedone.Scene.Models[0].IkEnabled);
                    Assert.False(snapRedone.Scene.Models[0].PhysicsEnabled);
                    Assert.NotEmpty(snapRedone.Scene.Models[0].PoseDrafts);
                    var motionRedone = await wsSvc.GetActorMotionAsync(actorId, Token);
                    var redoneBoneKey = Assert.Single(motionRedone.BoneKeyframes);
                    Assert.Equal(30u, redoneBoneKey.Frame);
                    var redoneMorphKey = Assert.Single(motionRedone.MorphKeyframes);
                    Assert.Equal("blink", redoneMorphKey.MorphName);
                    Assert.Equal(30u, redoneMorphKey.Frame);
                }
                finally
                {
                    await window.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window);
                }
                return true;
            }, Token).WaitAsync(TimeSpan.FromSeconds(45), Token);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }

    [Fact]
    public async Task T4_04_ZeroDependencyCollaborationAndPmaPmcRoundTrip()
    {
        // F3, F8, F12, F15:
        // Author lookdev.pma with compiled plugin (style + PP + sky + modern/shared extensions & resource) ->
        // open on plugin-free EditorWindow -> baseline render fallback + ActivityState != Failed + HasMissingStyle +
        // grayed missing entries -> rename model & save -> .pma -> .pmc -> .pma ->
        // reopen with plugins installed & verify full restoration.
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("Plugins");
        string pluginDir = scope.Subdir("Plugins/com.e2e.lookdev");
        string lookdevPma = scope.FilePath("collab/lookdev.pma");
        string editedPma = scope.FilePath("collab/edited.pma");
        string compatPmc = scope.FilePath("collab/compat.pmc");
        string restoredPma = scope.FilePath("collab/restored.pma");
        Directory.CreateDirectory(Path.GetDirectoryName(lookdevPma)!);

        const string lookdevSource = """
            using System;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace T404Fixture;

            public sealed class LookDevPlugin : IMdaPlugin, IRenderingStyleProvider, IPostProcessEffectProvider, ISkyEnvironmentProvider
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.RenderingStyles, "lookdev-style", this);
                    context.RegisterExtension(PluginCapabilities.RenderingPostProcess, "lookdev-fx", this);
                    context.RegisterExtension(PluginCapabilities.RenderingEnvironment, "lookdev-sky", this);
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
                public IReadOnlyList<IRenderingStyleDefinition> GetStyles() => [new LookDevStyle()];
                public IReadOnlyList<IPostProcessEffectDefinition> GetEffects() => [new LookDevPostProcess()];
                public IReadOnlyList<ISkyEnvironmentDefinition> GetEnvironments() => [new LookDevSky()];

                private sealed class LookDevStyle : RenderingStyleDefinitionBase, IModernV2RenderingStyleDefinition
                {
                    public override string StyleId => "com.e2e.lookdev.style";
                    public override LocalizedText DisplayName => LocalizedText.From("LookDev Style");
                    public StyleShaderAbiVersion SupportedShaderAbi => StyleShaderAbiVersion.V2;
                    public override IReadOnlyList<StyleParameterDescriptor> StyleParameters =>
                        [new("ShadowStrength", LocalizedText.From("Shadow Strength"), StyleParameterKind.Float, DefaultNumber: 0.5, MinNumber: 0.0, MaxNumber: 1.0)];
                    public IReadOnlyList<StyleV2ShaderModule> GetV2ShaderModules() =>
                    [
                        new StyleV2ShaderModule(
                            "default",
                            "MdaV2SurfaceOutput MdaV2EvaluateSurface(MdaV2SurfaceInput input, DrawConstantsData drawData) { return EvaluateBuiltInModernV2Surface(input); }",
                            StyleV2ShaderAbi.DefaultSurfaceEntryPoint,
                            StyleV2SurfaceFeatures.CustomSurfaceEval)
                    ];
                    public StyleV2DrawData? BuildV2MaterialDrawData(StyleDrawContext context, StyleV2SemanticRole semanticRole)
                        => new("default", new StyleV2MaterialSurfaceContract(semanticRole));
                }

                private sealed class LookDevPostProcess : IPostProcessEffectDefinition
                {
                    public string EffectId => "com.e2e.lookdev.fx";
                    public LocalizedText DisplayName => LocalizedText.From("LookDev FX");
                    public LocalizedText? Description => null;
                    public string? Author => "E2E";
                    public Version Version => new(1, 0, 0);
                    public PostProcessHookPoint HookPoint => PostProcessHookPoint.AfterToneCurve;
                    public bool NeedsSceneDepth => false;
                    public IReadOnlyList<StyleParameterDescriptor> Parameters =>
                        [new("Gain", LocalizedText.From("Gain"), StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: 0.0, MaxNumber: 4.0)];
                    public IReadOnlyList<PostProcessSubPassDefinition> GetSubPasses() =>
                        [new("p0", "float4 PSMain(MdaPostProcessVSOut v) : SV_Target { return MdaSampleSceneColor(v.Uv); }")];
                    public PostProcessRenderData BuildRenderData(PostProcessBuildContext context) => new([new PostProcessSubPassDrawData("p0")]);
                }

                private sealed class LookDevSky : ISkyEnvironmentDefinition
                {
                    public string EnvironmentId => "com.e2e.lookdev.sky";
                    public LocalizedText DisplayName => LocalizedText.From("LookDev Sky");
                    public LocalizedText? Description => null;
                    public string? Author => "E2E";
                    public Version Version => new(1, 0, 0);
                    public SkyEnvironmentSourceKind SourceKind => SkyEnvironmentSourceKind.Procedural;
                    public IReadOnlyList<StyleParameterDescriptor> Parameters =>
                        [new("Exposure", LocalizedText.From("Exposure"), StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: 0.0, MaxNumber: 4.0)];
                    public SkyEnvironmentBuildResult BuildEnvironment(SkyEnvironmentBuildContext context) =>
                        new(SkyEnvironmentSourceKind.Procedural, ProceduralHlslSource: "float3 MdaSampleProceduralSky(float3 d) { return float3(0.2, 0.4, 0.7); }");
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "com.e2e.lookdev",
                Name = "T4-04 LookDev",
                EntryAssembly = "T404LookDev.dll",
                EntryType = "T404Fixture.LookDevPlugin",
                Capabilities =
                [
                    PluginCapabilities.RenderingStyles,
                    PluginCapabilities.RenderingPostProcess,
                    PluginCapabilities.RenderingEnvironment
                ]
            },
            lookdevSource,
            cancellationToken: Token);

        // Build lookdev.pma containing plugin default style, global params, post-process stack, sky config, and extension/resource data.
        using (var wsAuthor = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token))
        {
            await using var psAuthor = new EditorPluginService(
                pluginsRoot,
                scope.FilePath("settings/author.json"),
                new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                isDefaultPlugin: plugin => plugin.Id is "com.e2e.lookdev",
                workspace: wsAuthor,
                settingsDirectory: scope.Subdir("SettingsAuthor"));
            await psAuthor.InitializeAsync(Token);
            wsAuthor.AttachPluginService(psAuthor);
            try
            {
                var wsSvcAuthor = HeadlessUiHarness.CreateScopedWorkspaceService(wsAuthor, PluginCapabilities.All.ToArray());

                var editRes = await wsSvcAuthor.EditAsync("AuthorLookDev", tx =>
                {
                    tx.SetDefaultStyle("com.e2e.lookdev.style");
                    tx.SetStyleGlobalParameters("com.e2e.lookdev.style", new StyleMaterialBindingData(
                        "com.e2e.lookdev.style",
                        "default",
                        NumberValues: new Dictionary<string, double> { ["ShadowStrength"] = 0.72 }));
                    tx.SetPostProcessStack([new PostProcessEntryConfig(
                        "com.e2e.lookdev.fx",
                        true,
                        new StyleMaterialBindingData("com.e2e.lookdev.fx", "com.e2e.lookdev.fx", NumberValues: new Dictionary<string, double> { ["Gain"] = 1.35 }))]);
                    tx.SetSkyEnvironment(new SkyEnvironmentConfig(
                        true,
                        "com.e2e.lookdev.sky",
                        new StyleMaterialBindingData("com.e2e.lookdev.sky", "com.e2e.lookdev.sky", NumberValues: new Dictionary<string, double> { ["Exposure"] = 1.8 })));
                    return ValueTask.CompletedTask;
                }, Token);
                Assert.True(editRes.Succeeded, editRes.ErrorMessage);

                using var storage = new ScopedPluginProjectStorage(wsAuthor.PluginStorageBackend, "com.e2e.lookdev");
                await storage.WriteExtensionJsonAsync("notes", "{\"artist\":\"studio\",\"rev\":4}", isModernExclusive: false, Token);
                await storage.WriteExtensionJsonAsync("modern_notes", "{\"modernOnly\":true,\"pass\":2}", isModernExclusive: true, Token);
                await storage.WriteResourceAsync("modern_lut.bin", new byte[] { 10, 20, 30, 40 }, isModernExclusive: true, Token);

                wsAuthor.Save(lookdevPma, Token);
            }
            finally
            {
                wsAuthor.AttachPluginService(null);
            }
        }

        Assert.Empty(SyntheticAssetBuilders.GetRequiredExtensions(lookdevPma));

        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                // Open lookdev.pma on plugin-free host -> baseline render fallback + non-fatal missing-style banner -> rename & save.
                var (windowClean, shellClean, _) = HeadlessUiHarness.CreateIsolatedEditor(show: true, recoveryDirectory: scope.Subdir("EditorClean"));
                await using var psClean = new EditorPluginService(
                    scope.Subdir("EmptyPlugins"),
                    scope.FilePath("settings/clean.json"),
                    new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                    workspace: shellClean.Workspace,
                    settingsDirectory: scope.Subdir("SettingsClean"));
                windowClean.AttachPlugins(psClean);
                try
                {
                    await psClean.InitializeAsync(Token);
                    Assert.Empty(psClean.Manager.Plugins);

                    shellClean.Workspace.Open(lookdevPma, Token);
                    shellClean.ShowInspectorPage(EditorInspectorPage.Style);
                    shellClean.RefreshInspectorPages();
                    HeadlessUiHarness.PumpUi();

                    Assert.NotEqual(EditorActivityState.Failed, shellClean.ActivityState);
                    Assert.True(shellClean.StyleInspector.HasMissingStyle);
                    Assert.Equal("com.e2e.lookdev.style", shellClean.StyleInspector.MissingStyleId);

                    var cleanBinding = shellClean.Workspace.CaptureRenderBinding();
                    Assert.NotSame(shellClean.Workspace.RenderEngine.EmptyBinding, cleanBinding);

                    var wsSvcClean = HeadlessUiHarness.CreateScopedWorkspaceService(shellClean.Workspace, PluginCapabilities.All.ToArray());
                    var snap = await wsSvcClean.GetSnapshotAsync(Token);
                    Assert.True(snap.Scene.PostProcessStack[0].IsPluginMissing);
                    Assert.True(snap.Scene.SkyEnvironment.IsPluginMissing);

                    var ppExpander = HeadlessUiHarness.FindNamed<Expander>(windowClean, "PostProcessStackExpander");
                    ppExpander.IsExpanded = true;
                    var skyExpander = HeadlessUiHarness.FindNamed<Expander>(windowClean, "SkyEnvironmentExpander");
                    skyExpander.IsExpanded = true;
                    HeadlessUiHarness.PumpUi();

                    var stackHost = HeadlessUiHarness.FindNamed<Control>(windowClean, "PostProcessStackHost");
                    Assert.Contains(HeadlessUiHarness.FindAll<TextBlock>(stackHost), static t => t.Opacity < 0.99);
                    Assert.True(HeadlessUiHarness.FindNamed<Border>(windowClean, "SkyMissingPluginBanner").IsVisible);

                    Guid actorId = snap.Scene.Models[0].ObjectId;
                    await wsSvcClean.EditAsync("CollaboratorRename", tx =>
                    {
                        tx.RenameModel(actorId, "collab-edited-actor");
                        return ValueTask.CompletedTask;
                    }, Token);
                    shellClean.Workspace.Save(editedPma, Token);
                }
                finally
                {
                    await windowClean.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(windowClean);
                }
                return true;
            }, Token).WaitAsync(TimeSpan.FromSeconds(30), Token);

            // .pma -> .pmc -> .pma round-trip.
            PmaProjectStore.ConvertPackage(editedPma, compatPmc, scope.Subdir("conv-to-pmc"), Token);
            Assert.Empty(SyntheticAssetBuilders.GetRequiredExtensions(compatPmc));
            string[] pmcKeys = SyntheticAssetBuilders.GetOptionalExtensionKeys(compatPmc);
            Assert.Contains(PluginProjectNamespace.FormatExtensionKey("com.e2e.lookdev", "notes"), pmcKeys);
            Assert.Contains("org.mda.project-conversion", pmcKeys);
            Assert.DoesNotContain(PluginProjectNamespace.FormatExtensionKey("com.e2e.lookdev", "modern_notes"), pmcKeys);
            Assert.DoesNotContain("org.mda.postprocess-stack", pmcKeys);
            Assert.DoesNotContain("org.mda.sky-environment", pmcKeys);
            Assert.DoesNotContain("org.mda.style-global-parameters", pmcKeys);

            PmaProjectStore.ConvertPackage(compatPmc, restoredPma, scope.Subdir("conv-to-pma"), Token);

            Assert.Empty(SyntheticAssetBuilders.GetRequiredExtensions(restoredPma));
            string[] restoredKeys = SyntheticAssetBuilders.GetOptionalExtensionKeys(restoredPma);
            Assert.Contains("org.mda.style-global-parameters", restoredKeys);
            Assert.Contains("org.mda.postprocess-stack", restoredKeys);
            Assert.Contains("org.mda.sky-environment", restoredKeys);
            Assert.Contains(PluginProjectNamespace.FormatExtensionKey("com.e2e.lookdev", "notes"), restoredKeys);
            Assert.Contains(PluginProjectNamespace.FormatExtensionKey("com.e2e.lookdev", "modern_notes"), restoredKeys);

            // Reopen restored.pma in EditorWindow WITH com.e2e.lookdev installed & enabled and verify full restoration.
            await session.Dispatch(async () =>
            {
                var (windowRestored, shellRestored, _) = HeadlessUiHarness.CreateIsolatedEditor(show: true, recoveryDirectory: scope.Subdir("EditorRestored"));
                await using var psRestored = new EditorPluginService(
                    pluginsRoot,
                    scope.FilePath("settings/restored.json"),
                    new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                    isDefaultPlugin: plugin => plugin.Id is "com.e2e.lookdev",
                    workspace: shellRestored.Workspace,
                    settingsDirectory: scope.Subdir("SettingsRestored"));
                windowRestored.AttachPlugins(psRestored);
                try
                {
                    await psRestored.InitializeAsync(Token);
                    shellRestored.Workspace.Open(restoredPma, Token);
                    shellRestored.ShowInspectorPage(EditorInspectorPage.Style);
                    shellRestored.RefreshInspectorPages();
                    HeadlessUiHarness.PumpUi();

                    Assert.NotEqual(EditorActivityState.Failed, shellRestored.ActivityState);
                    Assert.False(shellRestored.StyleInspector.HasMissingStyle);
                    Assert.False(shellRestored.StyleInspector.IsSkyPluginMissing);

                    var restoredBinding = shellRestored.Workspace.CaptureRenderBinding();
                    Assert.NotSame(shellRestored.Workspace.RenderEngine.EmptyBinding, restoredBinding);

                    var wsSvcRestored = HeadlessUiHarness.CreateScopedWorkspaceService(shellRestored.Workspace, PluginCapabilities.All.ToArray());
                    var restoredSnap = await wsSvcRestored.GetSnapshotAsync(Token);
                    Assert.Equal("collab-edited-actor", restoredSnap.Scene.Models[0].Name);
                    Assert.Equal("com.e2e.lookdev.style", restoredSnap.Scene.Styles.DefaultStyleId);
                    Assert.Equal(0.72, restoredSnap.Scene.Styles.StyleGlobalParameters["com.e2e.lookdev.style"].NumberValues!["ShadowStrength"], 3);

                    var ppEntry = Assert.Single(restoredSnap.Scene.PostProcessStack);
                    Assert.Equal("com.e2e.lookdev.fx", ppEntry.EffectId);
                    Assert.True(ppEntry.Enabled);
                    Assert.False(ppEntry.IsPluginMissing);
                    Assert.Equal(1.35, ppEntry.Parameters!.NumberValues!["Gain"], 3);

                    Assert.True(restoredSnap.Scene.SkyEnvironment.Enabled);
                    Assert.Equal("com.e2e.lookdev.sky", restoredSnap.Scene.SkyEnvironment.EnvironmentId);
                    Assert.False(restoredSnap.Scene.SkyEnvironment.IsPluginMissing);
                    Assert.Equal(1.8, restoredSnap.Scene.SkyEnvironment.Parameters!.NumberValues!["Exposure"], 3);

                    using var storage = new ScopedPluginProjectStorage(shellRestored.Workspace.PluginStorageBackend, "com.e2e.lookdev");
                    Assert.Equal("{\"artist\":\"studio\",\"rev\":4}", await storage.ReadExtensionJsonAsync("notes", Token));
                    Assert.Equal("{\"modernOnly\":true,\"pass\":2}", await storage.ReadExtensionJsonAsync("modern_notes", Token));
                    Assert.Equal(new byte[] { 10, 20, 30, 40 }, await storage.ReadResourceAsync("modern_lut.bin", Token));
                }
                finally
                {
                    await windowRestored.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(windowRestored);
                }
                return true;
            }, Token).WaitAsync(TimeSpan.FromSeconds(30), Token);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }

    [Fact]
    public async Task T4_08_PolyglotAndMultiThemeLiveStudioSession()
    {
        // F13, F14, F15, F16:
        // Cycle zh-CN -> en -> ja and Dark <-> Light across panel, StyleInspector, EditorPluginsWindow, and menus + check-localization.py.
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("Plugins");
        PluginPackageBuilder.CopyStagedPlugin("ExampleShowcasePlugins", "mda.examples.api2-showcase", pluginsRoot);

        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                string prevLang = EditorLocalization.CurrentLanguage;
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor(show: true, recoveryDirectory: scope.Subdir("Editor"));
                await using var pluginService = new EditorPluginService(
                    pluginsRoot,
                    scope.FilePath("settings/plugins.json"),
                    new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                    isDefaultPlugin: plugin => plugin.Id is "mda.examples.api2-showcase",
                    tracksAppLanguage: true,
                    workspace: shell.Workspace,
                    settingsDirectory: scope.Subdir("PluginSettings"));
                window.AttachPlugins(pluginService);
                await pluginService.InitializeAsync(Token);
                shell.ShowInspectorPage(EditorInspectorPage.Plugins);
                HeadlessUiHarness.PumpUi();

                var pluginsWin = new EditorPluginsWindow(window, pluginService, shell.Workspace);
                pluginsWin.Show(window);
                try
                {
                    var inspectorHost = HeadlessUiHarness.FindNamed<Control>(window, "StyleInspectorPage");
                    var dockedHost = HeadlessUiHarness.FindNamed<Control>(window, "DockedPluginPanelHost");
                    var pluginsMenu = HeadlessUiHarness.FindNamed<MenuItem>(window, "PluginsTopMenuItem");
                    var seenBackgrounds = new Dictionary<ThemeVariant, Color>();
                    var seenForegrounds = new Dictionary<ThemeVariant, Color>();
                    var seenPanelForegrounds = new Dictionary<ThemeVariant, Color>();
                    var seenLanguageTexts = new Dictionary<string, string>(StringComparer.Ordinal);

                    foreach (var (lang, theme) in new[]
                    {
                        ("zh-CN", ThemeVariant.Dark),
                        ("en", ThemeVariant.Light),
                        ("ja", ThemeVariant.Dark)
                    })
                    {
                        HeadlessUiHarness.SetLanguage(lang);
                        HeadlessUiHarness.SetTheme(window, theme);
                        HeadlessUiHarness.PumpUi();

                        var bg = (window.Background as ISolidColorBrush)?.Color;
                        var fg = (window.Foreground as ISolidColorBrush)?.Color;
                        var panelFg = HeadlessUiHarness.FindAll<TextBlock>(dockedHost)
                            .Select(static t => (t.Foreground as ISolidColorBrush)?.Color)
                            .FirstOrDefault(static c => c.HasValue);
                        Assert.NotNull(bg);
                        Assert.NotNull(fg);
                        Assert.NotNull(panelFg);
                        seenBackgrounds[theme] = bg.Value;
                        seenForegrounds[theme] = fg.Value;
                        seenPanelForegrounds[theme] = panelFg.Value;

                        string menuHeaders = string.Join("|", pluginsMenu.Items.OfType<MenuItem>().Select(static m => m.Header?.ToString() ?? string.Empty));
                        string panelTexts = string.Join("|", HeadlessUiHarness.FindAll<TextBlock>(dockedHost).Select(static t => t.Text ?? string.Empty));
                        seenLanguageTexts[lang] = $"{menuHeaders}::{panelTexts}";
                        Assert.False(string.IsNullOrWhiteSpace(panelTexts));

                        foreach (var surface in new Control[] { window, inspectorHost, dockedHost, pluginsWin })
                        {
                            var missing = HeadlessUiHarness.FindAll<TextBlock>(surface)
                                .Where(static t => t.Text?.Contains("Mda.Text.", StringComparison.Ordinal) == true)
                                .ToArray();
                            Assert.Empty(missing);
                        }
                    }
                    Assert.Equal(3, seenLanguageTexts.Values.Distinct(StringComparer.Ordinal).Count());
                    Assert.NotEqual(seenBackgrounds[ThemeVariant.Dark], seenBackgrounds[ThemeVariant.Light]);
                    Assert.NotEqual(seenForegrounds[ThemeVariant.Dark], seenForegrounds[ThemeVariant.Light]);
                    Assert.NotEqual(seenPanelForegrounds[ThemeVariant.Dark], seenPanelForegrounds[ThemeVariant.Light]);
                }
                finally
                {
                    pluginsWin.Close();
                    HeadlessUiHarness.SetTheme(window, ThemeVariant.Dark);
                    HeadlessUiHarness.SetLanguage(prevLang);
                    await window.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window);
                }
                return true;
            }, Token).WaitAsync(TimeSpan.FromSeconds(45), Token);

            var (exitCode, stdOut, stdErr) = await RepoGateRunner.RunCheckLocalizationAsync(Token);
            Assert.True(exitCode == 0, $"check-localization.py failed ({exitCode}):\n{stdOut}\n{stdErr}");
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }
}

[Trait("Tier", "Tier4")]
public sealed class T4_NonGpuHeadlessWorkflowScenarios
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T4_05_ClassicD3D9EngineImmunityUnderApi2ProjectAndPlugins()
    {
        // F7, F8, F12: Classic validator rejects modern sky/PP/GI; .pmc stays free of modern settings; Classic assemblies decoupled.
        using var scope = new E2ETempScope();
        RepoGateRunner.VerifyClassicIsolation();

        // Plant hostile/broken API 2 plugin directory alongside modern extensions.
        File.WriteAllText(Path.Combine(scope.Subdir("Plugins/bad.plugin"), "mda-plugin.json"), "{ invalid json");

        foreach (var quality in new[]
        {
            new ViewQualityOptions(Gi: new(Mode: LightingMode.HardwareRayTracing)),
            new ViewQualityOptions(Antialiasing: FrameAntialiasing.Smaa1X),
            new ViewQualityOptions(Diffusion: new(true))
        })
        {
            await Assert.ThrowsAsync<NotSupportedException>(() => ExperimentalD3D9SurfaceViewRenderer.CreateAsync(
                new ViewRenderRequest(64, 64, quality),
                scope.FilePath("missing-d3d9.dll"),
                [],
                Vector4.One,
                D3D9SurfaceIsolation.NoConfiguredMmeOrEmm,
                Token));
        }

        string classicDirectPmc = scope.FilePath("out/classic-direct.pmc");
        string pmaPath = scope.FilePath("out/modern-full.pma");
        string pmcPath = scope.FilePath("out/classic.pmc");
        Directory.CreateDirectory(Path.GetDirectoryName(pmaPath)!);

        string classicPluginsRoot = scope.Subdir("ClassicPlugins");
        PluginPackageBuilder.CopyStagedPlugin("plugins", "mda.style.star-rail", classicPluginsRoot);
        using (var wsClassic = SyntheticAssetBuilders.CreateClassicEditorWorkspace(out _, scope, disablePhysics: true, Token))
        {
            Assert.Equal(EditorProjectFormat.Classic, wsClassic.ProjectFormat);
            await using var psClassic = new EditorPluginService(
                classicPluginsRoot,
                scope.FilePath("settings/classic-plugins.json"),
                new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                isDefaultPlugin: plugin => plugin.Id is "mda.style.star-rail",
                workspace: wsClassic,
                settingsDirectory: scope.Subdir("ClassicPluginSettings"));
            await psClassic.InitializeAsync(Token);
            wsClassic.AttachPluginService(psClassic);
            try
            {
                wsClassic.Save(classicDirectPmc, Token);
            }
            finally
            {
                wsClassic.AttachPluginService(null);
            }
        }
        string[] classicDirectKeys = SyntheticAssetBuilders.GetOptionalExtensionKeys(classicDirectPmc);
        Assert.DoesNotContain("org.mda.postprocess-stack", classicDirectKeys);
        Assert.DoesNotContain("org.mda.sky-environment", classicDirectKeys);
        Assert.DoesNotContain("org.mda.style-global-parameters", classicDirectKeys);

        using (var ws = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token))
        {
            await using var ps = new EditorPluginService(
                scope.Subdir("Plugins"),
                scope.FilePath("settings/plugins.json"),
                new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                workspace: ws,
                settingsDirectory: scope.Subdir("PluginSettings"));
            await ps.InitializeAsync(Token);
            var wsSvc = HeadlessUiHarness.CreateScopedWorkspaceService(ws, PluginCapabilities.All.ToArray());

            await wsSvc.EditAsync("ModernFeatures", tx =>
            {
                tx.SetPostProcessStack([new PostProcessEntryConfig("fx.modern", true)]);
                tx.SetSkyEnvironment(new SkyEnvironmentConfig(true, "sky.modern"));
                tx.AddNativeLight(new NativeLightSnapshot(Guid.NewGuid(), "modern-pt", NativeLightKind.Point, Vector3.UnitY, Quaternion.Identity, Vector3.One));
                return ValueTask.CompletedTask;
            }, Token);
            using var storage = new ScopedPluginProjectStorage(ws.PluginStorageBackend, "com.e2e.t405");
            await storage.WriteExtensionJsonAsync("shared_meta", "{\"shared\":1}", isModernExclusive: false, Token);
            await storage.WriteExtensionJsonAsync("modern_only", "{\"modern\":true}", isModernExclusive: true, Token);
            await storage.WriteResourceAsync("modern_blob.bin", new byte[] { 1, 2, 3 }, isModernExclusive: true, Token);
            ws.Save(pmaPath, Token);
        }

        PmaProjectStore.ConvertPackage(pmaPath, pmcPath, scope.Subdir("conv-cache"), Token);
        string[] pmcKeys = SyntheticAssetBuilders.GetOptionalExtensionKeys(pmcPath);
        Assert.Contains(PluginProjectNamespace.FormatExtensionKey("com.e2e.t405", "shared_meta"), pmcKeys);
        Assert.Contains("org.mda.project-conversion", pmcKeys);
        Assert.DoesNotContain(PluginProjectNamespace.FormatExtensionKey("com.e2e.t405", "modern_only"), pmcKeys);
        Assert.DoesNotContain("org.mda.postprocess-stack", pmcKeys);
        Assert.DoesNotContain("org.mda.sky-environment", pmcKeys);
        Assert.DoesNotContain("org.mda.style-global-parameters", pmcKeys);

        using var loadedClassic = D3D9ClassicProjectStore.Load(
            pmcPath,
            scope.Subdir("load-pmc"),
            SyntheticAssetBuilders.LoadModelAsset,
            new NoPhysicsProvider(),
            cancellationToken: Token);
        Assert.Empty(loadedClassic.Session.Lighting.Lights);
    }

    [Fact]
    public async Task T4_07_AssetInterchangeWithoutLockInImporterUninstallAndExporter()
    {
        // F2, F10, F11, F12: Import neutral mesh/motion/light -> Undo/Redo -> uninstall importer -> export snapshot -> reopen .pma.
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("Plugins");
        string importerDir = scope.Subdir("Plugins/com.e2e.t407.imp");
        string exporterDir = scope.Subdir("Plugins/com.e2e.t407.exp");

        const string importerSource = """
            using System.Collections.Generic;
            using System.Numerics;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace T407Fixture;

            public sealed class PackImporterPlugin : IMdaPlugin, IPluginAssetImporter
            {
                public string ImporterId => "t407-importer";
                public LocalizedText DisplayName => LocalizedText.From("T4-07 Importer");
                public IReadOnlyList<string> FileExtensions => [".t407"];
                public ImportedAssetKind SupportedKinds => ImportedAssetKind.Mesh | ImportedAssetKind.Motion | ImportedAssetKind.LightPack;

                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.IoImporters, ImporterId, this);
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                public Task<ImportedAssetData> ImportAsync(PluginAssetImportRequest request, CancellationToken cancellationToken = default)
                    => Task.FromResult<ImportedAssetData>(new ImportedMeshAsset(
                        "interchange-mesh",
                        [
                            new ImportedMeshVertex(new Vector3(-1, 0, 0), Vector3.UnitZ, Vector2.Zero),
                            new ImportedMeshVertex(new Vector3(0, 1, 0), Vector3.UnitZ, new Vector2(0.5f, 1f)),
                            new ImportedMeshVertex(new Vector3(1, 0, 0), Vector3.UnitZ, Vector2.UnitX)
                        ],
                        [0, 1, 2],
                        [new ImportedMeshMaterial("mat0", Vector4.One, Vector3.One * 0.2f, 8f, Vector3.One * 0.3f)],
                        [],
                        [new ImportedBone("root", -1, Vector3.Zero)]));
            }
            """;

        const string exporterSource = """
            using System.Collections.Generic;
            using System.IO;
            using System.Text.Json;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace T407Fixture;

            public sealed class PackExporterPlugin : IMdaPlugin, IPluginAssetExporter
            {
                public string ExporterId => "t407-exporter";
                public LocalizedText DisplayName => LocalizedText.From("T4-07 Exporter");
                public IReadOnlyList<string> FileExtensions => [".json"];
                public IReadOnlyList<StyleParameterDescriptor> Options => [];

                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.IoExporters, ExporterId, this);
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                public async Task ExportAsync(PluginAssetExportRequest request, CancellationToken cancellationToken = default)
                {
                    string json = JsonSerializer.Serialize(new { modelCount = request.Snapshot.Scene.Models.Count });
                    await File.WriteAllTextAsync(request.DestinationPath, json, cancellationToken);
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            importerDir,
            new PluginManifestSpec
            {
                Id = "com.e2e.t407.imp",
                Name = "T4-07 Importer",
                EntryAssembly = "T407Imp.dll",
                EntryType = "T407Fixture.PackImporterPlugin",
                Capabilities = [PluginCapabilities.IoImporters]
            },
            importerSource,
            cancellationToken: Token);

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            exporterDir,
            new PluginManifestSpec
            {
                Id = "com.e2e.t407.exp",
                Name = "T4-07 Exporter",
                EntryAssembly = "T407Exp.dll",
                EntryType = "T407Fixture.PackExporterPlugin",
                Capabilities = [PluginCapabilities.IoExporters]
            },
            exporterSource,
            cancellationToken: Token);

        string inputFile = scope.FilePath("in/asset.t407");
        Directory.CreateDirectory(Path.GetDirectoryName(inputFile)!);
        File.WriteAllText(inputFile, "mesh");
        string exportOut = scope.FilePath("out/snapshot.json");
        Directory.CreateDirectory(Path.GetDirectoryName(exportOut)!);
        string pmaPath = scope.FilePath("out/interchange.pma");

        using (var ws = new EditorProjectWorkspace())
        {
            ws.PackageCacheDirectory = scope.Subdir("WsCache");
            ws.PhysicsProviderFactory = static () => new NoPhysicsProvider();

            await using var ps = new EditorPluginService(
                pluginsRoot,
                scope.FilePath("settings/s1.json"),
                new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                isDefaultPlugin: plugin => plugin.Id is "com.e2e.t407.imp" or "com.e2e.t407.exp",
                workspace: ws,
                settingsDirectory: scope.Subdir("PluginSettings1"));
            await ps.InitializeAsync(Token);

            await ImportWithFirstImporterAsync(ws, ps, inputFile, Token);
            Assert.Single(ws.Session!.Objects);

            Assert.True(ws.Undo());
            Assert.True(ws.Session is null || ws.Session.Objects.Count == 0);
            Assert.True(ws.Redo());
            Assert.Single(ws.Session!.Objects);

            // Uninstall importer before exporting and saving .pma.
            await ps.DisablePluginAsync("com.e2e.t407.imp", Token);
            for (int attempt = 0; attempt < 10; attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                try
                {
                    Directory.Delete(importerDir, recursive: true);
                    break;
                }
                catch (UnauthorizedAccessException) when (attempt < 9)
                {
                    await Task.Delay(50, Token);
                }
                catch (IOException) when (attempt < 9)
                {
                    await Task.Delay(50, Token);
                }
            }
            Assert.False(Directory.Exists(importerDir));

            var exporter = Assert.Single(ps.Exporters).Value;
            await EditorPluginInterchangeService.ExportWithPluginAsync(ws, exporter, exportOut, cancellationToken: Token);
            Assert.Contains("\"modelCount\":1", await File.ReadAllTextAsync(exportOut, Token), StringComparison.Ordinal);

            ws.Save(pmaPath, Token);
        }

        Assert.Empty(SyntheticAssetBuilders.GetRequiredExtensions(pmaPath));
        using var wsClean = new EditorProjectWorkspace();
        wsClean.PackageCacheDirectory = scope.Subdir("CleanCache");
        wsClean.PhysicsProviderFactory = static () => new NoPhysicsProvider();
        wsClean.Open(pmaPath, Token);
        Assert.Single(wsClean.Session!.Objects);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ImportWithFirstImporterAsync(
        EditorProjectWorkspace workspace,
        EditorPluginService pluginService,
        string inputFile,
        CancellationToken cancellationToken)
    {
        var importer = Assert.Single(pluginService.Importers).Value;
        await EditorPluginInterchangeService.ImportWithPluginAsync(workspace, importer, inputFile, cancellationToken: cancellationToken);
    }

    [Fact]
    public async Task T4_09_AdversarialAndFaultyPluginContainment()
    {
        // F2, F3, F4, F11, F14:
        // 4 concurrent plugins: healthy P_OK, throwing-event P_EvtErr, oversize/unauthorized P_BadCap, throwing-EditAsync P_TxErr.
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("Plugins");
        string settingsDir = scope.Subdir("Plugins/settings");

        await BuildPluginAsync(scope.Subdir("Plugins/com.e2e.t409.ok"), "com.e2e.t409.ok", "P_OK",
            [PluginCapabilities.EditorEvents, PluginCapabilities.EditorCommands, PluginCapabilities.WorkspaceRead, PluginCapabilities.WorkspaceScene],
            """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;
            namespace T409Ok;
            public sealed class OkPlugin : IMdaPlugin
            {
                private int _events;
                public ValueTask StartAsync(IPluginContext context, CancellationToken ct)
                {
                    var bus = context.Services.GetService<IPluginEventBus>();
                    bus.Subscribe<SceneChangedEvent>(_ => Interlocked.Increment(ref _events));
                    var ws = context.Services.GetService<IWorkspaceService>();
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "ok-cmd", new OkCmd(ws, () => Volatile.Read(ref _events)));
                    return ValueTask.CompletedTask;
                }
                public ValueTask StopAsync(CancellationToken ct) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
                private sealed class OkCmd(IWorkspaceService ws, Func<int> count) : IPluginCommand
                {
                    public LocalizedText Title => LocalizedText.From("OK");
                    public LocalizedText? Description => null;
                    public async ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext c, CancellationToken ct)
                    {
                        var snap = await ws.GetSnapshotAsync(ct);
                        var id = snap.Scene.Models[0].ObjectId;
                        await ws.EditAsync("HealthyEdit", tx => { tx.RenameModel(id, "healthy-renamed"); return ValueTask.CompletedTask; }, ct);
                        return new PluginCommandResult($"events={count()}");
                    }
                }
            }
            """, "T409Ok.OkPlugin");

        await BuildPluginAsync(scope.Subdir("Plugins/com.e2e.t409.evterr"), "com.e2e.t409.evterr", "P_EvtErr",
            [PluginCapabilities.EditorEvents],
            """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;
            namespace T409Evt;
            public sealed class ErrEventPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken ct)
                {
                    context.Services.GetService<IPluginEventBus>().Subscribe<SceneChangedEvent>(_ => throw new InvalidOperationException("faulty event handler"));
                    return ValueTask.CompletedTask;
                }
                public ValueTask StopAsync(CancellationToken ct) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
            """, "T409Evt.ErrEventPlugin");

        await BuildPluginAsync(scope.Subdir("Plugins/com.e2e.t409.badcap"), "com.e2e.t409.badcap", "P_BadCap",
            [PluginCapabilities.EditorCommands, PluginCapabilities.StorageSettings],
            """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;
            namespace T409Bad;
            public sealed class BadCapPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken ct)
                {
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "bad-cmd", new BadCmd(context));
                    return ValueTask.CompletedTask;
                }
                public ValueTask StopAsync(CancellationToken ct) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
                private sealed class BadCmd(IPluginContext ctx) : IPluginCommand
                {
                    public LocalizedText Title => LocalizedText.From("Bad");
                    public LocalizedText? Description => null;
                    public async ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext c, CancellationToken ct)
                    {
                        var settings = ctx.Services.GetService<IPluginSettingsStorage>();
                        await settings.WriteRawJsonAsync("{\"valid\":1}", ct);
                        bool unauth = false;
                        try { _ = ctx.Services.GetService<IWorkspaceService>(); }
                        catch (UnauthorizedAccessException) { unauth = true; }
                        bool oversizeRejected = false;
                        try { await settings.WriteRawJsonAsync("{\"blob\":\"" + new string('A', settings.MaxBytes + 64) + "\"}", ct); }
                        catch (Exception) { oversizeRejected = true; }
                        return new PluginCommandResult($"unauth={unauth};oversize={oversizeRejected}");
                    }
                }
            }
            """, "T409Bad.BadCapPlugin");

        await BuildPluginAsync(scope.Subdir("Plugins/com.e2e.t409.txerr"), "com.e2e.t409.txerr", "P_TxErr",
            [PluginCapabilities.EditorCommands, PluginCapabilities.WorkspaceRead, PluginCapabilities.WorkspaceScene],
            """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;
            namespace T409Tx;
            public sealed class TxErrPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken ct)
                {
                    var ws = context.Services.GetService<IWorkspaceService>();
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "txerr-cmd", new TxErrCmd(ws));
                    return ValueTask.CompletedTask;
                }
                public ValueTask StopAsync(CancellationToken ct) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
                private sealed class TxErrCmd(IWorkspaceService ws) : IPluginCommand
                {
                    public LocalizedText Title => LocalizedText.From("TxErr");
                    public LocalizedText? Description => null;
                    public async ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext c, CancellationToken ct)
                    {
                        var snap = await ws.GetSnapshotAsync(ct);
                        var id = snap.Scene.Models[0].ObjectId;
                        var res = await ws.EditAsync("RollbackBoom", tx =>
                        {
                            tx.RenameModel(id, "corrupted-name");
                            throw new InvalidOperationException("mid-tx fault");
                        }, ct);
                        if (!res.Succeeded)
                            throw new InvalidOperationException(res.ErrorMessage);
                        return new PluginCommandResult("unreachable");
                    }
                }
            }
            """, "T409Tx.TxErrPlugin");

        using var workspace = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token);
        await using var host = new EditorPluginService(
            pluginsRoot,
            scope.FilePath("settings/plugins.json"),
            new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
            isDefaultPlugin: plugin => plugin.Id is "com.e2e.t409.ok" or "com.e2e.t409.evterr" or "com.e2e.t409.badcap" or "com.e2e.t409.txerr",
            workspace: workspace,
            settingsDirectory: settingsDir);
        await host.InitializeAsync(Token);

        string initialName = workspace.Session!.Objects[0].Name;
        var cmds = host.Commands.ToDictionary(static e => e.PluginId, static e => e.Value);

        // 1. P_BadCap denied unauthorized service and oversize settings while preserving valid settings.
        var badCapResult = await cmds["com.e2e.t409.badcap"].ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null), Token);
        Assert.Equal("unauth=True;oversize=True", badCapResult.Message);
        Assert.Contains("\"valid\":1", await File.ReadAllTextAsync(Path.Combine(settingsDir, "com.e2e.t409.badcap.json"), Token), StringComparison.Ordinal);

        // 2. P_TxErr rolls back 100% atomically on throw.
        await Assert.ThrowsAnyAsync<Exception>(async () =>
            await cmds["com.e2e.t409.txerr"].ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null), Token));
        Assert.Equal(initialName, workspace.Session.Objects[0].Name);

        // 3. Event burst isolates P_EvtErr while P_OK keeps receiving events and completes EditAsync + .pma save.
        host.EventBus.Publish(new SceneChangedEvent(DateTimeOffset.UtcNow, Guid.NewGuid(), "burst-1"));
        await Task.Delay(80, Token);

        var okResult = await cmds["com.e2e.t409.ok"].ExecuteAsync(new PluginCommandContext("en", WorkspaceSelectionSummary.Empty, null), Token);
        Assert.Contains("events=", okResult.Message, StringComparison.Ordinal);
        Assert.NotEqual("events=0", okResult.Message);
        Assert.Equal("healthy-renamed", workspace.Session.Objects[0].Name);

        string savedPma = scope.FilePath("out/healthy.pma");
        Directory.CreateDirectory(Path.GetDirectoryName(savedPma)!);
        workspace.Save(savedPma, Token);
        Assert.Empty(SyntheticAssetBuilders.GetRequiredExtensions(savedPma));
    }

    private static Task BuildPluginAsync(string dir, string id, string name, string[] capabilities, string csharp, string entryType)
        => PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            dir,
            new PluginManifestSpec
            {
                Id = id,
                Name = name,
                EntryAssembly = id.Replace('.', '_') + ".dll",
                EntryType = entryType,
                Capabilities = capabilities
            },
            csharp);
}
