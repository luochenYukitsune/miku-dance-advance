// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia.Controls;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier2;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F14")]
[Collection(E2EUiCollection.Name)]
public sealed class T2_F14_DeclarativeUiNegativeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T2_F14_01_InvalidBoundsEmptyListAndEmptyDropdownDegradeWithoutVisualTreeCrash()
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
                    await using var svc = await CreatePanelServiceAsync(
                        scope,
                        "e2e.edge-panel-owner",
                        """
                        new PluginUiColumn("root",
                        [
                            new PluginUiSlider("bad-slider", LocalizedText.From("BadSlider"), 5, Min: 10, Max: 10),
                            new PluginUiDropdown("empty-drop", LocalizedText.From("EmptyDrop"), [], null),
                            new PluginUiList("empty-list", LocalizedText.From("EmptyList"), [], null),
                            new PluginUiColumn("empty-col", [])
                        ])
                        """);
                    window.AttachPlugins(svc);
                    Assert.True((await svc.EnablePluginAsync("e2e.edge-panel-owner", Token)).Succeeded);
                    shell.ShowInspectorPage(EditorInspectorPage.Plugins);
                    HeadlessUiHarness.PumpUi();
                    Assert.NotEmpty(HeadlessUiHarness.FindAll<Slider>(window));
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
    public async Task T2_F14_02_ClosingPoppedOutToolWindowReDocksPanelWithZeroOrphanedWindows()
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
                    await using var svc = await CreatePanelServiceAsync(
                        scope,
                        "e2e.redock-owner",
                        """new PluginUiColumn("c", [new PluginUiText("t", LocalizedText.From("Hi"))])""");
                    window.AttachPlugins(svc);
                    Assert.True((await svc.EnablePluginAsync("e2e.redock-owner", Token)).Succeeded);
                    shell.ShowInspectorPage(EditorInspectorPage.Plugins);
                    HeadlessUiHarness.PumpUi();

                    HeadlessUiHarness.Click(HeadlessUiHarness.FindNamed<Button>(window, "PopOutPluginPanelButton"));
                    var toolWindow = Assert.Single(window.OwnedWindows, static w => w is EditorPluginToolWindow && w.IsVisible);
                    toolWindow.Close();
                    HeadlessUiHarness.PumpUi();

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
    public async Task T2_F14_03_CancelingProgressDialogSignalsPluginCancellationTokenAndCloses()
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
                    bool tokenWasCanceled = false;

                    var progressTask = uiService.RunWithProgressAsync<int>(
                        LocalizedText.From("Long Work"),
                        async (_, ct) =>
                        {
                            try { await Task.Delay(TimeSpan.FromSeconds(30), ct); }
                            catch (OperationCanceledException) { tokenWasCanceled = true; throw; }
                            return 0;
                        },
                        isCancellable: true,
                        cancellationToken: Token);

                    var dialog = await HeadlessUiHarness.WaitForOwnedDialogAsync(window, Token);
                    var cancelBtn = HeadlessUiHarness.FindNamed<Button>(dialog, "PluginProgressCancelButton");
                    HeadlessUiHarness.Click(cancelBtn);

                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => progressTask);
                    Assert.True(tokenWasCanceled);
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
    public async Task T2_F14_04_CancelingParameterModalReturnsNullOrUnconfirmedWithZeroWorkspaceEdits()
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
                    shell.Workspace.PackageCacheDirectory = scope.Subdir("ws-cache");
                    shell.Workspace.PhysicsProviderFactory = () => new NoPhysicsProvider();

                    var model = SyntheticAssetBuilders.CreateMinimalPmxModel();
                    string modelDir = scope.Subdir("model");
                    string pmxPath = Path.Combine(modelDir, "actor.pmx");
                    File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(model));
                    File.WriteAllBytes(Path.Combine(modelDir, "texture.png"), SyntheticAssetBuilders.CreateSolidPng2x2(180, 180, 220));
                    var asset = EditorProjectWorkspace.CreateModelAsset(model, pmxPath, Token);
                    shell.Workspace.AddModel(pmxPath, asset, ModelRole.Character);
                    shell.Workspace.Save(scope.FilePath("seed.pma"), Token);
                    Assert.False(shell.Workspace.IsDirty);

                    var uiService = new EditorHostUiService(window, () => shell);
                    var formTask = uiService.ShowFormAsync(new PluginFormRequest(
                        LocalizedText.From("CancelTest"),
                        [new PluginUiTextInput("name", LocalizedText.From("Name"), "Initial")]), Token);

                    var dialog = await HeadlessUiHarness.WaitForOwnedDialogAsync(window, Token);
                    var cancelBtn = HeadlessUiHarness.FindNamed<Button>(dialog, "PluginFormCancelButton");
                    HeadlessUiHarness.Click(cancelBtn);

                    var res = await formTask;
                    Assert.True(res is null || !res.Confirmed);
                    Assert.False(shell.Workspace.IsDirty);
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
    public async Task T2_F14_05_DisablingPluginClosesItsPoppedOutWindowModalAndHidesEmptyTab()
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
                    await using var svc = await CreatePanelServiceAsync(
                        scope,
                        "e2e.panel-owner",
                        """new PluginUiColumn("c", [new PluginUiText("t", LocalizedText.From("P"))])""");
                    window.AttachPlugins(svc);
                    Assert.True((await svc.EnablePluginAsync("e2e.panel-owner", Token)).Succeeded);
                    shell.ShowInspectorPage(EditorInspectorPage.Plugins);
                    HeadlessUiHarness.PumpUi();

                    HeadlessUiHarness.Click(HeadlessUiHarness.FindNamed<Button>(window, "PopOutPluginPanelButton"));
                    Assert.Single(window.OwnedWindows, static w => w is EditorPluginToolWindow && w.IsVisible);

                    Assert.True((await svc.DisablePluginAsync("e2e.panel-owner", Token)).Succeeded);
                    HeadlessUiHarness.PumpUi();

                    Assert.DoesNotContain(window.OwnedWindows, static w => w.IsVisible);
                    Assert.False(HeadlessUiHarness.FindNamed<TabItem>(window, "PluginsTab").IsVisible);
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

    private static async Task<EditorPluginService> CreatePanelServiceAsync(E2ETempScope scope, string pluginId, string contentExpr)
    {
        string pluginsRoot = scope.Subdir("plugins");
        string pluginDir = Path.Combine(pluginsRoot, pluginId);
        string source = $$"""
            using System;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2E.EdgePanel;

            public sealed class EdgePanelPlugin : IMdaPlugin, IPluginPanelProvider, IPluginPanelDefinition
            {
                public string PanelId => "{{pluginId}}.panel";
                public LocalizedText Title => LocalizedText.From("Edge Panel");
                public LocalizedText? Description => null;
                public int PreferredOrder => 0;
                public bool CanPopOut => true;
                public event EventHandler? StateChanged { add { } remove { } }

                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.EditorPanels, PanelId, this);
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
                public IReadOnlyList<IPluginPanelDefinition> GetPanels() => [this];
                public PluginUiNode BuildContent(PluginPanelContext context) => {{contentExpr}};
                public ValueTask OnActionAsync(PluginUiActionEvent action, CancellationToken cancellationToken) => ValueTask.CompletedTask;
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = pluginId,
                Name = pluginId,
                EntryAssembly = pluginId.Replace('.', '_') + ".dll",
                EntryType = "E2E.EdgePanel.EdgePanelPlugin",
                Capabilities = [PluginCapabilities.EditorPanels]
            },
            source,
            cancellationToken: Token);

        var svc = new EditorPluginService(
            pluginsRoot,
            scope.FilePath("plugins/enabled.json"),
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"));
        await svc.InitializeAsync(Token);
        return svc;
    }
}
