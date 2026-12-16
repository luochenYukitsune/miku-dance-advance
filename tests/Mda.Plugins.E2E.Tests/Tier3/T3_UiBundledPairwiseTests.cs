// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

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
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier3;

[Trait("Tier", "Tier3")]
[Collection("E2E.Ui")]
public sealed class T3_UiBundledPairwiseTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T3_06_MissingPostProcessPreservedAndGrayedInStyleInspectorAndReboundOnReinstall()
    {
        // F6 + F12: Reopen .pma with E1 uninstalled -> E1 grayed while E2 active -> save .pma2 -> reinstall E1 -> full stack active.
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("Plugins");
        string fx1Dir = scope.Subdir("Plugins/com.e2e.t306.fx1");
        string fx2Dir = scope.Subdir("Plugins/com.e2e.t306.fx2");

        await BuildPostFxPluginAsync(fx1Dir, "com.e2e.t306.fx1", "fx1-missing-test");
        await BuildPostFxPluginAsync(fx2Dir, "com.e2e.t306.fx2", "fx2-active-test");

        string pma1 = scope.FilePath("out/stack1.pma");
        string pma2 = scope.FilePath("out/stack2.pma");
        string fx1BackupDir = scope.Subdir("backup-fx1");
        Directory.CreateDirectory(Path.GetDirectoryName(pma1)!);

        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                // 1. Save .pma with [E1, E2] active.
                await SavePostProcessStackPmaAsync(pluginsRoot, scope, pma1, Token);

                // 2. Move E1 out of Plugins/, reopen .pma1 -> E1 grayed/missing in StyleInspector UI, E2 active, save .pma2.
                string fx1BackupPath = Path.Combine(fx1BackupDir, "com.e2e.t306.fx1");
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    try
                    {
                        Directory.Move(fx1Dir, fx1BackupPath);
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
                var (window2, shell2, _) = HeadlessUiHarness.CreateIsolatedEditor(show: true, recoveryDirectory: scope.Subdir("Editor2"));
                await using (var ps2 = new EditorPluginService(
                    pluginsRoot,
                    scope.FilePath("settings/s2.json"),
                    new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                    isDefaultPlugin: plugin => plugin.Id is "com.e2e.t306.fx2",
                    workspace: shell2.Workspace,
                    settingsDirectory: scope.Subdir("PluginSettings2")))
                {
                    window2.AttachPlugins(ps2);
                    try
                    {
                        await ps2.InitializeAsync(Token);
                        shell2.Workspace.Open(pma1, Token);
                        shell2.ShowInspectorPage(EditorInspectorPage.Style);
                        shell2.RefreshInspectorPages();
                        HeadlessUiHarness.PumpUi();

                        var wsSvc2 = HeadlessUiHarness.CreateScopedWorkspaceService(shell2.Workspace, PluginCapabilities.All.ToArray());
                        var snapshot2 = await wsSvc2.GetSnapshotAsync(Token);
                        Assert.Equal(2, snapshot2.Scene.PostProcessStack.Count);
                        Assert.True(snapshot2.Scene.PostProcessStack[0].IsPluginMissing);
                        Assert.False(snapshot2.Scene.PostProcessStack[1].IsPluginMissing);

                        var ppExpander = HeadlessUiHarness.FindNamed<Expander>(window2, "PostProcessStackExpander");
                        ppExpander.IsExpanded = true;
                        HeadlessUiHarness.PumpUi();

                        var stackHost = HeadlessUiHarness.FindNamed<Control>(window2, "PostProcessStackHost");
                        var grayedMissingText = HeadlessUiHarness.FindAll<TextBlock>(stackHost)
                            .Where(static t => t.Opacity < 0.99 && (t.Text?.Contains("fx1", StringComparison.OrdinalIgnoreCase) ?? false))
                            .ToArray();
                        Assert.NotEmpty(grayedMissingText);

                        shell2.Workspace.Save(pma2, Token);
                    }
                    finally
                    {
                        await window2.ReleasePluginsAsync();
                        HeadlessUiHarness.CloseEditor(window2);
                    }
                }

                // 3. Reinstall E1, reopen .pma2 -> both effects bind cleanly with original parameter 0.77.
                Directory.Move(Path.Combine(fx1BackupDir, "com.e2e.t306.fx1"), fx1Dir);
                using (var ws3 = new EditorProjectWorkspace())
                {
                    ws3.PackageCacheDirectory = scope.Subdir("Cache3");
                    ws3.PhysicsProviderFactory = static () => new NoPhysicsProvider();
                    await using var ps3 = new EditorPluginService(
                        pluginsRoot,
                        scope.FilePath("settings/s3.json"),
                        new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                        isDefaultPlugin: plugin => plugin.Id is "com.e2e.t306.fx1" or "com.e2e.t306.fx2",
                        workspace: ws3,
                        settingsDirectory: scope.Subdir("PluginSettings3"));
                    await ps3.InitializeAsync(Token);
                    ws3.AttachPluginService(ps3);
                    try
                    {
                        ws3.Open(pma2, Token);
                        var wsSvc3 = HeadlessUiHarness.CreateScopedWorkspaceService(ws3, PluginCapabilities.All.ToArray());
                        var snapshot3 = await wsSvc3.GetSnapshotAsync(Token);
                        Assert.Equal(2, snapshot3.Scene.PostProcessStack.Count);
                        Assert.False(snapshot3.Scene.PostProcessStack[0].IsPluginMissing);
                        Assert.Equal(0.77, snapshot3.Scene.PostProcessStack[0].Parameters!.NumberValues!["Gain"], 4);
                    }
                    finally
                    {
                        ws3.AttachPluginService(null);
                    }
                }
                return true;
            }, Token).WaitAsync(TimeSpan.FromSeconds(30), Token);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task SavePostProcessStackPmaAsync(
        string pluginsRoot,
        E2ETempScope scope,
        string pmaPath,
        CancellationToken cancellationToken)
    {
        using var ws1 = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, cancellationToken);
        await using var ps1 = new EditorPluginService(
            pluginsRoot,
            scope.FilePath("settings/s1.json"),
            new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
            isDefaultPlugin: plugin => plugin.Id is "com.e2e.t306.fx1" or "com.e2e.t306.fx2",
            workspace: ws1,
            settingsDirectory: scope.Subdir("PluginSettings1"));
        await ps1.InitializeAsync(cancellationToken);
        var wsSvc1 = HeadlessUiHarness.CreateScopedWorkspaceService(ws1, PluginCapabilities.All.ToArray());

        await wsSvc1.EditAsync("SaveStack", tx =>
        {
            tx.SetPostProcessStack(
            [
                new PostProcessEntryConfig("fx1-missing-test", true, new StyleMaterialBindingData("fx1", "default", NumberValues: new Dictionary<string, double> { ["Gain"] = 0.77 })),
                new PostProcessEntryConfig("fx2-active-test", true)
            ]);
            return ValueTask.CompletedTask;
        }, cancellationToken);
        ws1.Save(pmaPath, cancellationToken);
    }

    [Fact]
    public async Task T3_13_MenuToParameterModalToDockedAndPoppedOutPanelFlow()
    {
        // F13 + F14: Click top-level "插件" menu item -> opens parameter modal -> OK updates docked right-rail "插件" panel -> pops out to non-modal window.
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("Plugins");
        string pluginDir = scope.Subdir("Plugins/com.e2e.t313");

        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace T313Fixture;

            public sealed class MenuModalPanelPlugin : IMdaPlugin, IPluginMenuContributor, IPluginPanelProvider, IPluginPanelDefinition
            {
                private string _submittedValue = "initial";
                public string PanelId => "t313.panel";
                public LocalizedText Title => LocalizedText.From("T3-13 Panel");
                public LocalizedText? Description => null;
                public int PreferredOrder => 0;
                public bool CanPopOut => true;
                public event EventHandler? StateChanged;

                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "open-modal", new OpenModalCommand(this));
                    context.RegisterExtension(PluginCapabilities.EditorMenus, "menu", this);
                    context.RegisterExtension(PluginCapabilities.EditorPanels, "panel", this);
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                public IReadOnlyList<PluginMenuContribution> GetMenuContributions() =>
                    [new PluginMenuContribution("m1", PluginMenuLocation.PluginsMainMenu, LocalizedText.From("Configure T3-13"), "open-modal")];

                public IReadOnlyList<IPluginPanelDefinition> GetPanels() => [this];

                public PluginUiNode BuildContent(PluginPanelContext context) =>
                    new PluginUiColumn("col", [new PluginUiText("lbl", LocalizedText.From($"Submitted:{_submittedValue}"))]);

                public ValueTask OnActionAsync(PluginUiActionEvent action, CancellationToken cancellationToken) => ValueTask.CompletedTask;

                private sealed class OpenModalCommand(MenuModalPanelPlugin owner) : IPluginCommand
                {
                    public LocalizedText Title => LocalizedText.From("Configure T3-13");
                    public LocalizedText? Description => null;

                    public async ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
                    {
                        var form = await context.Ui!.ShowFormAsync(new PluginFormRequest(
                            LocalizedText.From("Modal Params"),
                            [new PluginUiTextInput("tag", LocalizedText.From("Tag"), "default")]), cancellationToken);
                        if (form is { Confirmed: true } && form.Values.TryGetValue("tag", out var v) && v is string s)
                        {
                            owner._submittedValue = s;
                            owner.StateChanged?.Invoke(owner, EventArgs.Empty);
                        }
                        return new PluginCommandResult(owner._submittedValue);
                    }
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "com.e2e.t313",
                Name = "T3-13 UI Flow",
                EntryAssembly = "T313Fixture.dll",
                EntryType = "T313Fixture.MenuModalPanelPlugin",
                Capabilities =
                [
                    PluginCapabilities.EditorCommands,
                    PluginCapabilities.EditorMenus,
                    PluginCapabilities.EditorPanels,
                    PluginCapabilities.EditorUi
                ]
            },
            source,
            cancellationToken: Token);

        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor(show: true, recoveryDirectory: scope.Subdir("Editor"));
                await using var pluginService = new EditorPluginService(
                    pluginsRoot,
                    scope.FilePath("settings/plugins.json"),
                    new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                    isDefaultPlugin: plugin => plugin.Id is "com.e2e.t313",
                    workspace: shell.Workspace,
                    settingsDirectory: scope.Subdir("PluginSettings"));
                window.AttachPlugins(pluginService);
                try
                {
                    await pluginService.InitializeAsync(Token);
                    HeadlessUiHarness.PumpUi();

                    var pluginsMenu = HeadlessUiHarness.FindNamed<MenuItem>(window, "PluginsTopMenuItem");
                    var menuItem = pluginsMenu.Items.OfType<MenuItem>()
                        .First(m => (m.Header?.ToString()?.Contains("Configure T3-13", StringComparison.Ordinal)) ?? false);

                    var dialogTask = HeadlessUiHarness.WaitForOwnedDialogAsync(window, Token);
                    HeadlessUiHarness.Click(menuItem);
                    var modal = await dialogTask;

                    var input = HeadlessUiHarness.FindAll<TextBox>(modal).First();
                    input.Text = "modal-confirmed";
                    HeadlessUiHarness.PumpUi();
                    var okBtn = HeadlessUiHarness.FindNamed<Button>(modal, "PluginFormConfirmButton");
                    HeadlessUiHarness.Click(okBtn);
                    for (int i = 0; i < 20; i++)
                    {
                        await Task.Delay(25, Token);
                        HeadlessUiHarness.PumpUi();
                        if (!modal.IsVisible)
                            break;
                    }

                    // Verify panel inside right-rail "插件" tab reflects updated modal value.
                    shell.ShowInspectorPage(EditorInspectorPage.Plugins);
                    HeadlessUiHarness.PumpUi();
                    var dockedHost = HeadlessUiHarness.FindNamed<Control>(window, "DockedPluginPanelHost");
                    for (int i = 0; i < 20; i++)
                    {
                        if (HeadlessUiHarness.FindAll<TextBlock>(dockedHost).Any(static t => t.Text == "Submitted:modal-confirmed"))
                            break;
                        await Task.Delay(25, Token);
                        HeadlessUiHarness.PumpUi();
                    }
                    Assert.Contains(HeadlessUiHarness.FindAll<TextBlock>(dockedHost), t => t.Text == "Submitted:modal-confirmed");

                    // Pop out panel into independent non-modal window.
                    var popOutBtn = HeadlessUiHarness.FindNamed<Button>(window, "PopOutPluginPanelButton");
                    HeadlessUiHarness.Click(popOutBtn);
                    HeadlessUiHarness.PumpUi();

                    var poppedWindow = window.OwnedWindows.FirstOrDefault(static w => w.IsVisible && w.Title?.Contains("T3-13", StringComparison.Ordinal) == true);
                    Assert.NotNull(poppedWindow);
                    Assert.Contains(HeadlessUiHarness.FindAll<TextBlock>(poppedWindow!), t => t.Text == "Submitted:modal-confirmed");
                    poppedWindow!.Close();
                    HeadlessUiHarness.PumpUi();
                }
                finally
                {
                    await window.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window);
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
    public async Task T3_14_ThemeAndThreeLanguageLiveSwitchAcrossPanelStyleInspectorAndPluginsWindow()
    {
        // F14 + F15: Switch theme Dark<->Light and language zh-CN->en->ja across panel, StyleInspector, and EditorPluginsWindow.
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
                    var seenBackgrounds = new Dictionary<ThemeVariant, Color>();
                    var seenForegrounds = new Dictionary<ThemeVariant, Color>();
                    var seenPanelForegrounds = new Dictionary<ThemeVariant, Color>();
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

                        foreach (var surface in new Control[] { window, inspectorHost, dockedHost, pluginsWin })
                        {
                            var unresolved = HeadlessUiHarness.FindAll<TextBlock>(surface)
                                .Where(static t => t.Text?.Contains("Mda.Text.", StringComparison.Ordinal) == true)
                                .ToArray();
                            Assert.Empty(unresolved);
                        }
                    }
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
            }, Token).WaitAsync(TimeSpan.FromSeconds(30), Token);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }

    [Fact]
    public async Task T3_23_BoneContextMenuCommandInsertsKeyframeWithSingleStepUndo()
    {
        // F11 + F13: Bone context menu command runs EditAsync bone keyframe insertion; single Undo restores original pose.
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("Plugins");
        string pluginDir = scope.Subdir("Plugins/com.e2e.t323");

        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Numerics;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace T323Fixture;

            public sealed class BoneKeyframePlugin : IMdaPlugin, IPluginMenuContributor
            {
                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    var ws = context.Services.GetService<IWorkspaceService>();
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "insert-bone-key", new InsertBoneKeyCommand(ws));
                    context.RegisterExtension(PluginCapabilities.EditorMenus, "bone-menu", this);
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                public IReadOnlyList<PluginMenuContribution> GetMenuContributions() =>
                    [new PluginMenuContribution("bone-kf", PluginMenuLocation.BoneContextMenu, LocalizedText.From("Insert E2E Key"), "insert-bone-key")];

                private sealed class InsertBoneKeyCommand(IWorkspaceService ws) : IPluginCommand
                {
                    public LocalizedText Title => LocalizedText.From("Insert E2E Key");
                    public LocalizedText? Description => null;

                    public async ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
                    {
                        var snap = await ws.GetSnapshotAsync(cancellationToken);
                        var model = snap.Scene.Models[0];
                        int boneIdx = context.Selection.SelectedBoneIndices.Count > 0 ? context.Selection.SelectedBoneIndices[0] : 0;
                        string boneName = model.Bones[boneIdx].Name;
                        await ws.EditAsync("BoneMenuInsertKey", tx =>
                        {
                            tx.RegisterBoneKeyframes(model.ObjectId,
                                [new BoneKeyframeData(boneName, context.Selection.CurrentFrame, new Vector3(0.5f, 1.0f, 0f), Quaternion.Identity)]);
                            return ValueTask.CompletedTask;
                        }, cancellationToken);
                        return new PluginCommandResult("inserted");
                    }
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "com.e2e.t323",
                Name = "T3-23 Bone Ctx",
                EntryAssembly = "T323Fixture.dll",
                EntryType = "T323Fixture.BoneKeyframePlugin",
                Capabilities =
                [
                    PluginCapabilities.EditorCommands,
                    PluginCapabilities.EditorMenus,
                    PluginCapabilities.WorkspaceRead,
                    PluginCapabilities.WorkspaceAnimation
                ]
            },
            source,
            cancellationToken: Token);

        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor(show: true, recoveryDirectory: scope.Subdir("Editor"));
                var pmxModel = SyntheticAssetBuilders.CreateMinimalPmxModel();
                string pmxPath = scope.FilePath("in/actor.pmx");
                Directory.CreateDirectory(Path.GetDirectoryName(pmxPath)!);
                File.WriteAllBytes(pmxPath, SyntheticAssetBuilders.CreateMinimalPmxBytes());
                var asset = EditorProjectWorkspace.CreateModelAsset(pmxModel, pmxPath, Token);
                Guid actorId = shell.Workspace.AddModel(pmxPath, asset, ModelRole.Character);

                await using var pluginService = new EditorPluginService(
                    pluginsRoot,
                    scope.FilePath("settings/plugins.json"),
                    new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                    isDefaultPlugin: plugin => plugin.Id is "com.e2e.t323",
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
                    var menuItem = items.OfType<MenuItem>().First(m => m.Header?.ToString()?.Contains("Insert E2E Key", StringComparison.Ordinal) == true);
                    HeadlessUiHarness.Click(menuItem);

                    ActorMotionSnapshot? motionAfter = null;
                    for (int i = 0; i < 30; i++)
                    {
                        await Task.Delay(25, Token);
                        HeadlessUiHarness.PumpUi();
                        motionAfter = await wsSvc.GetActorMotionAsync(actorId, Token);
                        if (motionAfter.BoneKeyframes.Count > 0)
                            break;
                    }
                    Assert.NotNull(motionAfter);
                    Assert.NotEmpty(motionAfter!.BoneKeyframes);

                    Assert.True(shell.Workspace.Undo());
                    var motionUndone = await wsSvc.GetActorMotionAsync(actorId, Token);
                    Assert.Empty(motionUndone.BoneKeyframes);
                }
                finally
                {
                    await window.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window);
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
    public async Task T3_25_StyleInspectorDeletesOneMissingEntryAndPreservesAnotherOnPmaSave()
    {
        // F12 + F15: Remove missing post-process entry in StyleInspector while keeping missing sky entry; save .pma.
        using var scope = new E2ETempScope();
        string sourcePma = scope.FilePath("in/missing-pair.pma");
        string savedPma = scope.FilePath("out/cleaned-pair.pma");
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePma)!);
        Directory.CreateDirectory(Path.GetDirectoryName(savedPma)!);

        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                using (var ws1 = SyntheticAssetBuilders.CreateModernEditorWorkspace(out _, scope, Token))
                {
                    await using var ps1 = new EditorPluginService(
                        scope.Subdir("Plugins1"),
                        scope.FilePath("settings/s1.json"),
                        new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                        workspace: ws1,
                        settingsDirectory: scope.Subdir("PluginSettings1"));
                    await ps1.InitializeAsync(Token);
                    var wsSvc1 = HeadlessUiHarness.CreateScopedWorkspaceService(ws1, PluginCapabilities.All.ToArray());
                    await wsSvc1.EditAsync("SeedMissing", tx =>
                    {
                        tx.SetPostProcessStack([new PostProcessEntryConfig("missing.fx.remove", true)]);
                        tx.SetSkyEnvironment(new SkyEnvironmentConfig(true, "missing.sky.keep"));
                        return ValueTask.CompletedTask;
                    }, Token);
                    ws1.Save(sourcePma, Token);
                }

                var (window2, shell2, _) = HeadlessUiHarness.CreateIsolatedEditor(show: true, recoveryDirectory: scope.Subdir("Editor2"));
                await using (var ps2 = new EditorPluginService(
                    scope.Subdir("Plugins2"),
                    scope.FilePath("settings/s2.json"),
                    new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                    workspace: shell2.Workspace,
                    settingsDirectory: scope.Subdir("PluginSettings2")))
                {
                    window2.AttachPlugins(ps2);
                    try
                    {
                        await ps2.InitializeAsync(Token);
                        shell2.Workspace.Open(sourcePma, Token);
                        shell2.ShowInspectorPage(EditorInspectorPage.Style);
                        shell2.RefreshInspectorPages();
                        HeadlessUiHarness.PumpUi();

                        var ppExpander = HeadlessUiHarness.FindNamed<Expander>(window2, "PostProcessStackExpander");
                        ppExpander.IsExpanded = true;
                        HeadlessUiHarness.PumpUi();

                        var stackHost = HeadlessUiHarness.FindNamed<Control>(window2, "PostProcessStackHost");
                        var removeBtn = HeadlessUiHarness.FindAll<Button>(stackHost)
                            .First(static b => b.Content?.ToString() == "×");
                        HeadlessUiHarness.Click(removeBtn);
                        HeadlessUiHarness.PumpUi();

                        shell2.Workspace.Save(savedPma, Token);
                    }
                    finally
                    {
                        await window2.ReleasePluginsAsync();
                        HeadlessUiHarness.CloseEditor(window2);
                    }
                }
                return true;
            }, Token).WaitAsync(TimeSpan.FromSeconds(30), Token);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }

        var ppJson = SyntheticAssetBuilders.TryGetOptionalExtension(savedPma, "org.mda.postprocess-stack");
        Assert.Null(ppJson);

        var skyJson = SyntheticAssetBuilders.TryGetOptionalExtension(savedPma, "org.mda.sky-environment");
        Assert.NotNull(skyJson);
        Assert.Contains("missing.sky.keep", skyJson!.Value.ToString(), StringComparison.Ordinal);

        using var verifyWs = new EditorProjectWorkspace();
        verifyWs.PackageCacheDirectory = scope.Subdir("verify-cache");
        verifyWs.PhysicsProviderFactory = () => new NoPhysicsProvider();
        verifyWs.Open(savedPma, Token);
        Assert.Empty(verifyWs.PostProcessStack);
        Assert.Equal("missing.sky.keep", verifyWs.SkyEnvironment.EnvironmentId);
    }

    [Fact]
    public async Task T3_26_HelloPluginAndShowcasePluginMenusAndCommandsInHeadlessShell()
    {
        // F13 + F16: Published Mda.HelloPlugin & Mda.ShowcasePlugin menus/commands execute cleanly with localized notifications.
        using var scope = new E2ETempScope();
        string repoRoot = RepoGateRunner.FindRepoRoot();
        Assert.True(Directory.Exists(Path.Combine(repoRoot, "examples", "Mda.HelloPlugin")));
        Assert.True(Directory.Exists(Path.Combine(repoRoot, "examples", "Mda.ShowcasePlugin")));

        string pluginsRoot = scope.Subdir("Plugins");
        PluginPackageBuilder.CopyStagedPlugin("ExampleHelloPlugins", "mda.hello", pluginsRoot);
        PluginPackageBuilder.CopyStagedPlugin("ExampleShowcasePlugins", "mda.examples.api2-showcase", pluginsRoot);

        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor(show: true, recoveryDirectory: scope.Subdir("Editor"));
                var pmxModel = SyntheticAssetBuilders.CreateMinimalPmxModel();
                string pmxPath = scope.FilePath("in/actor.pmx");
                Directory.CreateDirectory(Path.GetDirectoryName(pmxPath)!);
                File.WriteAllBytes(pmxPath, SyntheticAssetBuilders.CreateMinimalPmxBytes());
                var asset = EditorProjectWorkspace.CreateModelAsset(pmxModel, pmxPath, Token);
                shell.Workspace.AddModel(pmxPath, asset, ModelRole.Character);

                await using var pluginService = new EditorPluginService(
                    pluginsRoot,
                    scope.FilePath("settings/plugins.json"),
                    new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                    isDefaultPlugin: plugin => plugin.Id is "mda.hello" or "mda.examples.api2-showcase",
                    workspace: shell.Workspace,
                    settingsDirectory: scope.Subdir("PluginSettings"));
                window.AttachPlugins(pluginService);
                try
                {
                    await pluginService.InitializeAsync(Token);
                    HeadlessUiHarness.PumpUi();

                    var pluginsMenu = HeadlessUiHarness.FindNamed<MenuItem>(window, "PluginsTopMenuItem");
                    var menuItems = pluginsMenu.Items.OfType<MenuItem>().ToList();
                    Assert.True(menuItems.Count >= 3);

                    var mainMenus = pluginService.MenuContributors
                        .SelectMany(c => c.Value.GetMenuContributions()
                            .Where(static m => m.Location == PluginMenuLocation.PluginsMainMenu)
                            .Select(m => (c.PluginId, Contribution: m)))
                        .ToList();
                    Assert.Equal(2, mainMenus.Count);

                    var helloCmd = Assert.Single(pluginService.Commands, static c => c.PluginId == "mda.hello");
                    var helloRes = await pluginService.RunCommandAsync(
                        helloCmd.PluginId,
                        helloCmd.RegistrationId,
                        pluginService.CreateCommandContext(helloCmd.PluginId),
                        Token);
                    Assert.False(string.IsNullOrWhiteSpace(helloRes.Message));

                    foreach (var (pluginId, contrib) in mainMenus)
                    {
                        var ctx = pluginService.CreateCommandContext(pluginId);
                        if (contrib.CommandRegistrationId == "showcase.apply-mood-rig")
                        {
                            var dialogTask = HeadlessUiHarness.WaitForOwnedDialogAsync(window, Token);
                            var execTask = pluginService.RunCommandAsync(pluginId, contrib.CommandRegistrationId, ctx, Token);
                            var modal = await dialogTask;
                            HeadlessUiHarness.Click(HeadlessUiHarness.FindNamed<Button>(modal, "PluginFormConfirmButton"));
                            var result = await execTask;
                            Assert.False(string.IsNullOrWhiteSpace(result.Message));
                        }
                        else
                        {
                            var result = await pluginService.RunCommandAsync(pluginId, contrib.CommandRegistrationId, ctx, Token);
                            Assert.False(string.IsNullOrWhiteSpace(result.Message));
                        }
                        HeadlessUiHarness.PumpUi();
                    }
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
    public async Task T3_27_ShowcasePluginPanelControlsWorkDockedAndPoppedOut()
    {
        // F14 + F16: Mda.ShowcasePlugin declarative panel works in docked right-rail "插件" tab and popped-out non-modal window.
        using var scope = new E2ETempScope();
        string pluginsRoot = scope.Subdir("Plugins");
        PluginPackageBuilder.CopyStagedPlugin("ExampleShowcasePlugins", "mda.examples.api2-showcase", pluginsRoot);

        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor(show: true, recoveryDirectory: scope.Subdir("Editor"));
                await using var pluginService = new EditorPluginService(
                    pluginsRoot,
                    scope.FilePath("settings/plugins.json"),
                    new PluginHostInfo(new Version(1, 0, 0), 3, "en"),
                    isDefaultPlugin: plugin => plugin.Id is "mda.examples.api2-showcase",
                    workspace: shell.Workspace,
                    settingsDirectory: scope.Subdir("PluginSettings"));
                window.AttachPlugins(pluginService);
                try
                {
                    await pluginService.InitializeAsync(Token);
                    shell.ShowInspectorPage(EditorInspectorPage.Plugins);
                    HeadlessUiHarness.PumpUi();

                    var pluginsTab = HeadlessUiHarness.FindNamed<TabItem>(window, "PluginsTab");
                    Assert.True(pluginsTab.IsVisible);

                    var dockedHost = HeadlessUiHarness.FindNamed<Control>(window, "DockedPluginPanelHost");
                    var dockedSlider = HeadlessUiHarness.FindAll<EditorValueSlider>(dockedHost).First();
                    dockedSlider.Number = (decimal)dockedSlider.Maximum;
                    HeadlessUiHarness.PumpUi();

                    var popOutBtn = HeadlessUiHarness.FindNamed<Button>(window, "PopOutPluginPanelButton");
                    HeadlessUiHarness.Click(popOutBtn);
                    HeadlessUiHarness.PumpUi();

                    var poppedWindow = Assert.Single(window.OwnedWindows, static w => w.IsVisible);
                    var poppedSlider = HeadlessUiHarness.FindAll<EditorValueSlider>(poppedWindow).First();
                    Assert.Equal((decimal)dockedSlider.Maximum, poppedSlider.Number!.Value);
                    poppedWindow.Close();
                    HeadlessUiHarness.PumpUi();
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

    private static async Task BuildPostFxPluginAsync(string pluginDir, string id, string effectId)
    {
        string source = $$"""
            using System;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace T306Fixture;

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
                    [new StyleParameterDescriptor("Gain", LocalizedText.From("Gain"), StyleParameterKind.Float, DefaultNumber: 1.0, MinNumber: 0.0, MaxNumber: 2.0)];

                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.RenderingPostProcess, EffectId, this);
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
                public IReadOnlyList<IPostProcessEffectDefinition> GetEffects() => [this];
                public IReadOnlyList<PostProcessSubPassDefinition> GetSubPasses() =>
                    [new PostProcessSubPassDefinition("p0", "float4 PSMain(MdaPostProcessVSOut v) : SV_Target { return MdaSampleSceneColor(v.Uv); }")];
                public PostProcessRenderData BuildRenderData(PostProcessBuildContext context) => new([new PostProcessSubPassDrawData("p0")]);
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = id,
                Name = id,
                EntryAssembly = id.Replace('.', '_') + ".dll",
                EntryType = "T306Fixture.FxPlugin",
                Capabilities = [PluginCapabilities.RenderingPostProcess]
            },
            source);
    }
}
