// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Mda.App;
using Mda.App.Controls;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier1;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F14")]
[Collection(E2EUiCollection.Name)]
public sealed class T1_F14_DeclarativeUiAndPanelsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T1_F14_01_DeclarativePanelMaterializesAllControlKindsAndRelaysInteractions()
    {
        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                using var scope = new E2ETempScope();
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor();
                try
                {
                    await using var svc = await CreateFullControlsPanelServiceAsync(scope, "e2e.full-panel", "e2e.p1");
                    window.AttachPlugins(svc);
                    Assert.True((await svc.EnablePluginAsync("e2e.p1", Token)).Succeeded);
                    shell.ShowInspectorPage(EditorInspectorPage.Plugins);
                    HeadlessUiHarness.PumpUi();

                    var dockedHost = HeadlessUiHarness.FindNamed<ContentControl>(window, "DockedPluginPanelHost");
                    Assert.NotNull(dockedHost.Content);

                    var visualNames = dockedHost.GetVisualDescendants()
                        .Select(static v => (v as Control)?.Name)
                        .Where(static n => !string.IsNullOrEmpty(n))
                        .ToHashSet(StringComparer.Ordinal);
                    foreach (string nodeId in new[]
                    {
                        "root", "row", "sec", "hdr", "sep", "sld", "num", "tog", "drp",
                        "clr", "vec", "txt", "mtx", "tex", "mdl", "mat", "bon", "btn", "lst", "crd"
                    })
                    {
                        Assert.Contains(nodeId, visualNames);
                    }

                    Assert.NotEmpty(HeadlessUiHarness.FindAll<Slider>(dockedHost));
                    var runButton = HeadlessUiHarness.FindNamed<Button>(dockedHost, "btn");
                    HeadlessUiHarness.Click(runButton);

                    for (int i = 0; i < 40; i++)
                    {
                        await Task.Delay(25, Token);
                        HeadlessUiHarness.PumpUi();
                        var card = dockedHost.GetVisualDescendants().OfType<Border>().FirstOrDefault(static b => b.Name == "crd");
                        if (card is not null && card.GetVisualDescendants().OfType<TextBlock>().Any(static t => t.Text?.Contains("btn:run-action") == true))
                            break;
                    }

                    var statusCard = HeadlessUiHarness.FindNamed<Border>(dockedHost, "crd");
                    Assert.Contains(statusCard.GetVisualDescendants().OfType<TextBlock>(), static t => t.Text?.Contains("btn:run-action") == true);
                }
                finally
                {
                    await window.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window);
                }
            }, Token);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }

    [Fact]
    public async Task T1_F14_02_RightRailPluginsAggregateTabHidesAtZeroAndShowsMultiplePanels()
    {
        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                using var scope = new E2ETempScope();
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor();
                try
                {
                    string pluginsRoot = scope.Subdir("plugins");
                    await BuildPanelPluginAsync(Path.Combine(pluginsRoot, "e2e.p1"), "e2e.p1", "e2e.panel.one", "Panel One");
                    await BuildPanelPluginAsync(Path.Combine(pluginsRoot, "e2e.p2"), "e2e.p2", "e2e.panel.two", "Panel Two");

                    await using var svc = new EditorPluginService(
                        pluginsRoot,
                        scope.FilePath("plugins/enabled.json"),
                        new PluginHostInfo(new Version(0, 2, 0), 3, EditorLocalization.CurrentLanguage),
                        tracksAppLanguage: true);
                    await svc.InitializeAsync(Token);
                    window.AttachPlugins(svc);
                    HeadlessUiHarness.PumpUi();

                    var pluginsTab = HeadlessUiHarness.FindNamed<TabItem>(window, "PluginsTab");
                    Assert.False(pluginsTab.IsVisible);

                    Assert.True((await svc.EnablePluginAsync("e2e.p1", Token)).Succeeded);
                    HeadlessUiHarness.PumpUi();
                    Assert.True(pluginsTab.IsVisible);
                    Assert.Single(shell.PluginPanels.DockedPanels);

                    Assert.True((await svc.EnablePluginAsync("e2e.p2", Token)).Succeeded);
                    HeadlessUiHarness.PumpUi();
                    Assert.Equal(2, shell.PluginPanels.DockedPanels.Count);
                    Assert.True(shell.PluginPanels.HasMultipleDockedPanels);
                }
                finally
                {
                    await window.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window);
                }
            }, Token);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }

    [Fact]
    public async Task T1_F14_03_PanelPopsOutToNonModalToolWindowPreservesStateAndDocksBack()
    {
        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                using var scope = new E2ETempScope();
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor();
                try
                {
                    await using var svc = await CreateFullControlsPanelServiceAsync(scope, "e2e.pop-panel", "e2e.pop");
                    window.AttachPlugins(svc);
                    Assert.True((await svc.EnablePluginAsync("e2e.pop", Token)).Succeeded);
                    shell.ShowInspectorPage(EditorInspectorPage.Plugins);
                    HeadlessUiHarness.PumpUi();

                    var dockedHost = HeadlessUiHarness.FindNamed<ContentControl>(window, "DockedPluginPanelHost");
                    var dockedSlider = dockedHost.GetVisualDescendants().OfType<EditorValueSlider>().First();
                    dockedSlider.Number = 0.85m;
                    HeadlessUiHarness.PumpUi();
                    await Task.Delay(50, Token);
                    HeadlessUiHarness.PumpUi();

                    var popOutBtn = HeadlessUiHarness.FindNamed<Button>(window, "PopOutPluginPanelButton");
                    HeadlessUiHarness.Click(popOutBtn);

                    var toolWindow = Assert.Single(window.OwnedWindows, static w => w is EditorPluginToolWindow && w.IsVisible);
                    Assert.True(window.IsEnabled);
                    var floatingSlider = toolWindow.GetVisualDescendants().OfType<EditorValueSlider>().First();
                    Assert.Equal(0.85m, floatingSlider.Number);

                    var dockBtn = HeadlessUiHarness.FindNamed<Button>(toolWindow, "PluginToolRedockButton");
                    HeadlessUiHarness.Click(dockBtn);
                    Assert.DoesNotContain(window.OwnedWindows, static w => w.IsVisible);
                    Assert.True(HeadlessUiHarness.FindNamed<TabItem>(window, "PluginsTab").IsVisible);
                }
                finally
                {
                    await window.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window);
                }
            }, Token);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }

    [Fact]
    public async Task T1_F14_04_ParameterModalAndFileFolderPickersResolveUserSelections()
    {
        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor();
                try
                {
                    var uiService = new EditorHostUiService(window, () => shell);
                    var formTask = uiService.ShowFormAsync(new PluginFormRequest(
                        LocalizedText.From("Parameters"),
                        [new PluginUiTextInput("tag", LocalizedText.From("Tag"), "init")]), Token);

                    var dialog = await HeadlessUiHarness.WaitForOwnedDialogAsync(window, Token);
                    var okBtn = HeadlessUiHarness.FindNamed<Button>(dialog, "PluginFormConfirmButton");
                    HeadlessUiHarness.Click(okBtn);

                    var result = await formTask;
                    Assert.NotNull(result);
                    Assert.True(result!.Confirmed);
                    Assert.Equal("init", result.Values["tag"]);

                    // Headless storage provider returns null safely without throwing or hanging.
                    Assert.Null(await uiService.PickOpenFilesAsync(new PluginFilePickerOptions(LocalizedText.From("Open")), Token));
                    Assert.Null(await uiService.PickFolderAsync(new PluginFolderPickerOptions(LocalizedText.From("Folder")), Token));
                }
                finally
                {
                    HeadlessUiHarness.CloseEditor(window);
                }
            }, Token);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }

    [Fact]
    public async Task T1_F14_05_CancellableProgressDialogAndStatusNotificationCompleteCleanly()
    {
        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor();
                try
                {
                    var uiService = new EditorHostUiService(window, () => shell);
                    uiService.NotifyStatus(LocalizedText.From("Task started"), PluginNotificationSeverity.Info);
                    HeadlessUiHarness.PumpUi();
                    Assert.Equal("Task started", shell.OperationStatus);

                    int result = await uiService.RunWithProgressAsync(
                        LocalizedText.From("Processing"),
                        async (progress, ct) =>
                        {
                            progress.Report(0.5, LocalizedText.From("Halfway"));
                            await Task.Delay(20, ct);
                            progress.Report(1.0, LocalizedText.From("Done"));
                            return 42;
                        },
                        isCancellable: true,
                        cancellationToken: Token);

                    Assert.Equal(42, result);
                    HeadlessUiHarness.PumpUi();
                    Assert.DoesNotContain(window.OwnedWindows, static w => w.IsVisible);
                }
                finally
                {
                    HeadlessUiHarness.CloseEditor(window);
                }
            }, Token);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }

    [Fact]
    public async Task T1_F14_06_DeclarativePanelSwitchesDarkLightThemeAndThreeLanguagesLive()
    {
        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                string prevLang = EditorLocalization.CurrentLanguage;
                using var scope = new E2ETempScope();
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor();
                try
                {
                    HeadlessUiHarness.SetLanguage("zh-CN");
                    HeadlessUiHarness.SetTheme(window, ThemeVariant.Dark);

                    await using var svc = await CreateFullControlsPanelServiceAsync(scope, "e2e.i18n-panel", "e2e.i18n");
                    window.AttachPlugins(svc);
                    Assert.True((await svc.EnablePluginAsync("e2e.i18n", Token)).Succeeded);
                    shell.ShowInspectorPage(EditorInspectorPage.Plugins);
                    HeadlessUiHarness.PumpUi();
                    Assert.Contains(HeadlessUiHarness.FindAll<TextBlock>(window), static t => t.Text == "标题");
                    var dockedHost = HeadlessUiHarness.FindNamed<ContentControl>(window, "DockedPluginPanelHost");
                    var darkSurface = (window.Background as ISolidColorBrush)?.Color;
                    var darkText = (window.Foreground as ISolidColorBrush)?.Color;
                    var darkPanelText = (HeadlessUiHarness.FindNamed<TextBlock>(dockedHost, "hdr").Foreground as ISolidColorBrush)?.Color;
                    Assert.NotNull(darkSurface);
                    Assert.NotNull(darkText);
                    Assert.NotNull(darkPanelText);

                    HeadlessUiHarness.SetLanguage("en");
                    HeadlessUiHarness.SetTheme(window, ThemeVariant.Light);
                    HeadlessUiHarness.PumpUi();
                    Assert.Contains(HeadlessUiHarness.FindAll<TextBlock>(window), static t => t.Text == "Header");
                    var lightSurface = (window.Background as ISolidColorBrush)?.Color;
                    var lightText = (window.Foreground as ISolidColorBrush)?.Color;
                    var lightPanelText = (HeadlessUiHarness.FindNamed<TextBlock>(dockedHost, "hdr").Foreground as ISolidColorBrush)?.Color;
                    Assert.NotNull(lightSurface);
                    Assert.NotNull(lightText);
                    Assert.NotNull(lightPanelText);
                    Assert.NotEqual(darkSurface, lightSurface);
                    Assert.NotEqual(darkText, lightText);
                    Assert.NotEqual(darkPanelText, lightPanelText);

                    HeadlessUiHarness.SetLanguage("ja");
                    HeadlessUiHarness.PumpUi();
                    Assert.Contains(HeadlessUiHarness.FindAll<TextBlock>(window), static t => t.Text == "見出し");
                }
                finally
                {
                    HeadlessUiHarness.SetTheme(window, ThemeVariant.Dark);
                    EditorLocalization.SetLanguage(prevLang);
                    await window.ReleasePluginsAsync();
                    HeadlessUiHarness.CloseEditor(window);
                }
            }, Token);
        }
        finally
        {
            await HeadlessUiHarness.DisposeSessionAsync(session);
        }
    }

    private static async Task<EditorPluginService> CreateFullControlsPanelServiceAsync(
        E2ETempScope scope,
        string panelId,
        string pluginId)
    {
        string pluginsRoot = scope.Subdir("plugins");
        await BuildPanelPluginAsync(Path.Combine(pluginsRoot, pluginId), pluginId, panelId, "Full Panel");
        var service = new EditorPluginService(
            pluginsRoot,
            scope.FilePath("plugins/enabled.json"),
            new PluginHostInfo(new Version(0, 2, 0), 3, EditorLocalization.CurrentLanguage),
            tracksAppLanguage: true);
        await service.InitializeAsync(Token);
        return service;
    }

    private static async Task BuildPanelPluginAsync(string pluginDir, string pluginId, string panelId, string titleText)
    {
        string source = $$"""
            using System;
            using System.Collections.Generic;
            using System.Numerics;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2E.Panels;

            public sealed class FullControlsPlugin : IMdaPlugin, IPluginPanelProvider, IPluginPanelDefinition
            {
                private double _sliderValue = 0.5;
                private string _statusMessage = "Ready";
                public string PanelId => "{{panelId}}";
                public LocalizedText Title => LocalizedText.From("{{titleText}}", zhCn: "全控件面板", en: "{{titleText}}", ja: "全コントロールパネル");
                public LocalizedText? Description => null;
                public int PreferredOrder => 0;
                public bool CanPopOut => true;
                public event EventHandler? StateChanged;

                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.EditorPanels, "{{panelId}}", this);
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
                public IReadOnlyList<IPluginPanelDefinition> GetPanels() => [this];

                public PluginUiNode BuildContent(PluginPanelContext context) => new PluginUiColumn("root",
                [
                    new PluginUiText("hdr", LocalizedText.From("Header", zhCn: "标题", en: "Header", ja: "見出し"), PluginUiTextStyle.Heading),
                    new PluginUiSeparator("sep"),
                    new PluginUiRow("row",
                    [
                        new PluginUiButton("btn", LocalizedText.From("Run", zhCn: "执行", en: "Run", ja: "実行"), "run-action", PluginUiButtonVariant.Primary),
                        new PluginUiToggle("tog", LocalizedText.From("Toggle"), true)
                    ]),
                    new PluginUiSection("sec", LocalizedText.From("Controls", zhCn: "控件", en: "Controls", ja: "コントロール"),
                    [
                        new PluginUiSlider("sld", LocalizedText.From("Slider", zhCn: "滑块", en: "Slider", ja: "スライダー"), _sliderValue, 0, 1, 0.05),
                        new PluginUiNumberBox("num", LocalizedText.From("Number"), 10, 0, 100),
                        new PluginUiDropdown("drp", LocalizedText.From("Dropdown"), [new("a", LocalizedText.From("Alpha")), new("b", LocalizedText.From("Beta"))], "a"),
                        new PluginUiColorPicker("clr", LocalizedText.From("Color"), Vector4.One),
                        new PluginUiVectorInput("vec", LocalizedText.From("Vector"), [1f, 2f, 3f], 3),
                        new PluginUiTextInput("txt", LocalizedText.From("SingleLine"), "hello"),
                        new PluginUiTextInput("mtx", LocalizedText.From("MultiLine"), "line1\nline2", IsMultiline: true),
                        new PluginUiTextureSlotPicker("tex", LocalizedText.From("TextureSlot"), null, null),
                        new PluginUiModelPicker("mdl", LocalizedText.From("ModelPicker"), null),
                        new PluginUiMaterialPicker("mat", LocalizedText.From("MaterialPicker"), null, null),
                        new PluginUiBonePicker("bon", LocalizedText.From("BonePicker"), null, null),
                        new PluginUiList("lst", LocalizedText.From("Items"), [new("i1", LocalizedText.From("Item 1"))], "i1")
                    ]),
                    new PluginUiStatusCard("crd", LocalizedText.From("Status"), LocalizedText.From(_statusMessage, zhCn: _statusMessage == "Ready" ? "就绪" : _statusMessage, en: _statusMessage, ja: _statusMessage == "Ready" ? "準備完了" : _statusMessage), PluginNotificationSeverity.Success)
                ]);

                public ValueTask OnActionAsync(PluginUiActionEvent action, CancellationToken cancellationToken)
                {
                    if (action.NodeId == "sld" && action.Value is double d)
                        _sliderValue = d;
                    _statusMessage = $"{action.NodeId}:{action.ActionId}";
                    StateChanged?.Invoke(this, EventArgs.Empty);
                    return ValueTask.CompletedTask;
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = pluginId,
                Name = titleText,
                EntryAssembly = pluginId.Replace('.', '_') + ".dll",
                EntryType = "E2E.Panels.FullControlsPlugin",
                Capabilities = [PluginCapabilities.EditorPanels]
            },
            source,
            cancellationToken: Token);
    }
}
