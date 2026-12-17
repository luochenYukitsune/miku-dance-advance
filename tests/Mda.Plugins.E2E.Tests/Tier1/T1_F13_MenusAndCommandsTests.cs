// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Reflection;
using System.Text.Json;
using Avalonia.Controls;
using Mda.App;
using Mda.App.Controls;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier1;

[Trait("Tier", "Tier1")]
[Trait("Feature", "F13")]
[Collection(E2EUiCollection.Name)]
public sealed class T1_F13_MenusAndCommandsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T1_F13_01_TopLevelPluginsMenuRendersItemAndPassesCommandContext()
    {
        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                using var scope = new E2ETempScope();
                string logPath = scope.FilePath("cmd-log.jsonl");
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor();
                try
                {
                    await using var pluginSvc = await CreateUiPluginServiceAsync(scope, logPath, PluginMenuLocation.PluginsMainMenu);
                    window.AttachPlugins(pluginSvc);
                    HeadlessUiHarness.PumpUi();

                    var pluginsMenu = HeadlessUiHarness.FindNamed<MenuItem>(window, "PluginsTopMenuItem");
                    var item = Assert.Single(pluginsMenu.Items.OfType<MenuItem>(), m => string.Equals(m.Header?.ToString(), "E2E Action", StringComparison.Ordinal));
                    HeadlessUiHarness.Click(item);

                    var records = await WaitForLogLinesAsync(logPath, 1);
                    using var doc = JsonDocument.Parse(records[0]);
                    Assert.True(doc.RootElement.GetProperty("hasUi").GetBoolean());
                    Assert.False(string.IsNullOrWhiteSpace(doc.RootElement.GetProperty("language").GetString()));
                    Assert.NotNull(shell);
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
    public async Task T1_F13_02_PluginMenuItemMountsIntoExistingHostMenuAndExecutes()
    {
        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                using var scope = new E2ETempScope();
                string logPath = scope.FilePath("cmd-log.jsonl");
                var (window, _, _) = HeadlessUiHarness.CreateIsolatedEditor();
                try
                {
                    await using var pluginSvc = await CreateUiPluginServiceAsync(
                        scope,
                        logPath,
                        PluginMenuLocation.ViewMenu);
                    window.AttachPlugins(pluginSvc);
                    HeadlessUiHarness.PumpUi();

                    var viewMenu = HeadlessUiHarness.FindNamed<MenuItem>(window, "ViewMenuItem");
                    var item = Assert.Single(viewMenu.Items.OfType<MenuItem>(), m => string.Equals(m.Header?.ToString(), "E2E Action", StringComparison.Ordinal));
                    HeadlessUiHarness.Click(item);

                    var records = await WaitForLogLinesAsync(logPath, 1);
                    Assert.Single(records);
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
    public async Task T1_F13_03_AllFiveContextMenusExposeRegisteredItemsWithSelectionSummary()
    {
        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                using var scope = new E2ETempScope();
                string logPath = scope.FilePath("cmd-log.jsonl");
                var (window, shell, _) = HeadlessUiHarness.CreateIsolatedEditor();
                try
                {
                    shell.Workspace.PackageCacheDirectory = scope.Subdir("ws-cache");
                    shell.Workspace.PhysicsProviderFactory = () => new NoPhysicsProvider();

                    var pmxModel = SyntheticAssetBuilders.CreateMinimalPmxModel("ctx-actor", ["root", "spine"]);
                    string pmxDir = scope.Subdir("model");
                    string pmxPath = Path.Combine(pmxDir, "ctx-actor.pmx");
                    File.WriteAllBytes(pmxPath, PmxWriter.ToBytes(pmxModel));
                    File.WriteAllBytes(Path.Combine(pmxDir, "texture.png"), SyntheticAssetBuilders.CreateSolidPng2x2(200, 200, 200));
                    var asset = EditorProjectWorkspace.CreateModelAsset(pmxModel, pmxPath, Token);
                    Guid modelId = shell.Workspace.AddModel(pmxPath, asset, ModelRole.Character);

                    var wsApi = HeadlessUiHarness.CreateScopedWorkspaceService(shell.Workspace, PluginCapabilities.All.ToArray());
                    await wsApi.EditAsync("SeedLightAndSelection", tx =>
                    {
                        Guid lightId = tx.AddNativeLight(new NativeLightSnapshot(
                            Guid.Empty, "CtxKeyLight", NativeLightKind.Point, System.Numerics.Vector3.UnitY, System.Numerics.Quaternion.Identity, System.Numerics.Vector3.One));
                        tx.SetSelection(new SelectionUpdate(SelectedObjectId: modelId, SelectedBoneIndices: [0], SelectedLightIds: [lightId]));
                        return ValueTask.CompletedTask;
                    }, Token);

                    await using var pluginSvc = await CreateUiPluginServiceAsync(
                        scope,
                        logPath,
                        PluginMenuLocation.ModelContextMenu,
                        PluginMenuLocation.BoneContextMenu,
                        PluginMenuLocation.LightContextMenu,
                        PluginMenuLocation.ViewportContextMenu,
                        PluginMenuLocation.TimelineContextMenu);
                    window.AttachPlugins(pluginSvc);
                    HeadlessUiHarness.PumpUi();

                    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                    var modelItem = shell.Browser.Models.First();
                    var boneNode = shell.Browser.BoneGroups.SelectMany(static g => g.Children).First();
                    var timeline = HeadlessUiHarness.FindAll<EditorTimeline>(window).First();

                    var contextMenuControlSets = new[]
                    {
                        (Control[])typeof(EditorWindow).GetMethod("ModelContextItems", flags)!.Invoke(window, [modelItem])!,
                        (Control[])typeof(EditorWindow).GetMethod("TreeContextItems", flags)!.Invoke(window, [boneNode, true])!,
                        (Control[])typeof(EditorWindow).GetMethod("LightRowContextItems", flags)!.Invoke(window, [null])!,
                        window.ViewportMenuItems(),
                        (Control[])typeof(EditorWindow).GetMethod("TimelineMenuItems", flags)!.Invoke(
                            window, [shell, timeline, new TimelineContextTarget(TimelineContextArea.Ruler, 12u)])!
                    };

                    foreach (var controls in contextMenuControlSets)
                    {
                        var item = Assert.Single(controls.OfType<MenuItem>(), m => string.Equals(m.Header?.ToString(), "E2E Action", StringComparison.Ordinal));
                        HeadlessUiHarness.Click(item);
                    }

                    var records = await WaitForLogLinesAsync(logPath, 5);
                    Assert.Equal(5, records.Count);
                    foreach (string line in records)
                    {
                        using var doc = JsonDocument.Parse(line);
                        Assert.True(doc.RootElement.GetProperty("hasSelection").GetBoolean());
                    }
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
    public async Task T1_F13_04_DisablingPluginImmediatelyRemovesTopLevelAndContextMenuItems()
    {
        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                using var scope = new E2ETempScope();
                string logPath = scope.FilePath("cmd-log.jsonl");
                var (window, _, _) = HeadlessUiHarness.CreateIsolatedEditor();
                try
                {
                    await using var pluginSvc = await CreateUiPluginServiceAsync(
                        scope,
                        logPath,
                        PluginMenuLocation.PluginsMainMenu,
                        PluginMenuLocation.ViewportContextMenu);
                    window.AttachPlugins(pluginSvc);
                    HeadlessUiHarness.PumpUi();

                    var pluginsMenu = HeadlessUiHarness.FindNamed<MenuItem>(window, "PluginsTopMenuItem");
                    Assert.Contains(pluginsMenu.Items.OfType<MenuItem>(), m => string.Equals(m.Header?.ToString(), "E2E Action", StringComparison.Ordinal));
                    Assert.Contains(window.ViewportMenuItems().OfType<MenuItem>(), m => string.Equals(m.Header?.ToString(), "E2E Action", StringComparison.Ordinal));

                    Assert.True((await pluginSvc.DisablePluginAsync("e2e.ui-menus", Token)).Succeeded);
                    HeadlessUiHarness.PumpUi();

                    Assert.DoesNotContain(pluginsMenu.Items.OfType<MenuItem>(), m => string.Equals(m.Header?.ToString(), "E2E Action", StringComparison.Ordinal));
                    Assert.DoesNotContain(window.ViewportMenuItems().OfType<MenuItem>(), m => string.Equals(m.Header?.ToString(), "E2E Action", StringComparison.Ordinal));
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
    public async Task T1_F13_05_HierarchicalSubmenuSeparatorAndLocalizedLabelsSwitchLanguagesCleanly()
    {
        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                string prevLang = EditorLocalization.CurrentLanguage;
                using var scope = new E2ETempScope();
                string logPath = scope.FilePath("cmd-log.jsonl");
                var (window, _, _) = HeadlessUiHarness.CreateIsolatedEditor();
                try
                {
                    HeadlessUiHarness.SetLanguage("en");
                    await using var pluginSvc = await CreateUiPluginServiceAsync(scope, logPath, includeSubmenu: true, PluginMenuLocation.PluginsMainMenu);
                    window.AttachPlugins(pluginSvc);
                    HeadlessUiHarness.PumpUi();

                    var pluginsMenu = HeadlessUiHarness.FindNamed<MenuItem>(window, "PluginsTopMenuItem");
                    var groupEn = Assert.Single(pluginsMenu.Items.OfType<MenuItem>(), m => string.Equals(m.Header?.ToString(), "E2E Group", StringComparison.Ordinal));
                    Assert.Contains(groupEn.Items.OfType<Separator>(), _ => true);
                    Assert.True(groupEn.Items.OfType<MenuItem>().Count() >= 2);

                    HeadlessUiHarness.SetLanguage("ja");
                    var groupJa = Assert.Single(pluginsMenu.Items.OfType<MenuItem>(), m => string.Equals(m.Header?.ToString(), "E2E グループ", StringComparison.Ordinal));
                    Assert.Contains(groupJa.Items.OfType<MenuItem>(), m => string.Equals(m.Header?.ToString(), "E2E アクション", StringComparison.Ordinal));
                }
                finally
                {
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

    private static async Task<IReadOnlyList<string>> WaitForLogLinesAsync(string logPath, int expectedCount)
    {
        for (int i = 0; i < 80; i++)
        {
            if (File.Exists(logPath))
            {
                string[] lines = File.ReadAllLines(logPath);
                if (lines.Length >= expectedCount)
                    return lines;
            }
            await Task.Delay(25, Token);
            HeadlessUiHarness.PumpUi();
        }
        return File.Exists(logPath) ? File.ReadAllLines(logPath) : [];
    }

    private static async Task<EditorPluginService> CreateUiPluginServiceAsync(
        E2ETempScope scope,
        string logPath,
        params PluginMenuLocation[] locations)
        => await CreateUiPluginServiceAsync(scope, logPath, includeSubmenu: false, locations);

    private static async Task<EditorPluginService> CreateUiPluginServiceAsync(
        E2ETempScope scope,
        string logPath,
        bool includeSubmenu,
        params PluginMenuLocation[] locations)
    {
        string pluginsRoot = scope.Subdir("plugins");
        string pluginDir = Path.Combine(pluginsRoot, "e2e.ui-menus");
        string escapedLogPath = logPath.Replace("\\", "\\\\");
        string locationsArray = string.Join(", ", locations.Select(l => $"PluginMenuLocation.{l}"));

        string submenuBlock = includeSubmenu
            ? """
                list.Add(new PluginMenuContribution(
                    "e2e.group",
                    PluginMenuLocation.PluginsMainMenu,
                    LocalizedText.From("E2E Group", zhCn: "E2E 分组", en: "E2E Group", ja: "E2E グループ"),
                    "",
                    GroupId: "grp-hier",
                    Order: 1,
                    SubItems:
                    [
                        new PluginMenuContribution(
                            "e2e.sub1",
                            PluginMenuLocation.PluginsMainMenu,
                            LocalizedText.From("E2E Action", zhCn: "E2E 动作", en: "E2E Action", ja: "E2E アクション"),
                            "e2e.cmd",
                            GroupId: "sub-a",
                            Order: 1),
                        new PluginMenuContribution(
                            "e2e.sub2",
                            PluginMenuLocation.PluginsMainMenu,
                            LocalizedText.From("E2E Second", zhCn: "E2E 次级动作", en: "E2E Second", ja: "E2E セカンド"),
                            "e2e.cmd",
                            GroupId: "sub-b",
                            Order: 2)
                    ]));
            """
            : "";

        string source = $$"""
            using System;
            using System.Collections.Generic;
            using System.IO;
            using System.Text.Json;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2E.UiMenus;

            public sealed class UiMenusPlugin : IMdaPlugin, IPluginMenuContributor, IPluginCommand
            {
                private static readonly object Sync = new();
                public LocalizedText Title => LocalizedText.From("E2E Action", zhCn: "E2E 动作", en: "E2E Action", ja: "E2E アクション");
                public LocalizedText? Description => null;

                public ValueTask StartAsync(IPluginContext context, CancellationToken cancellationToken)
                {
                    context.RegisterExtension(PluginCapabilities.EditorCommands, "e2e.cmd", this);
                    context.RegisterExtension(PluginCapabilities.EditorMenus, "e2e.menus", this);
                    return ValueTask.CompletedTask;
                }

                public ValueTask StopAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;

                public IReadOnlyList<PluginMenuContribution> GetMenuContributions()
                {
                    var list = new List<PluginMenuContribution>();
                    int idx = 0;
                    foreach (var loc in new PluginMenuLocation[] { {{locationsArray}} })
                    {
                        list.Add(new PluginMenuContribution(
                            $"e2e.item.{idx++}",
                            loc,
                            LocalizedText.From("E2E Action", zhCn: "E2E 动作", en: "E2E Action", ja: "E2E アクション"),
                            "e2e.cmd",
                            GroupId: "e2e-group",
                            Order: idx));
                    }
                    {{submenuBlock}}
                    return list;
                }

                public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
                {
                    string json = JsonSerializer.Serialize(new
                    {
                        language = context.Language,
                        hasUi = context.Ui is not null,
                        hasSelection = context.Selection is not null,
                        selectedObjectId = context.Selection?.SelectedObjectId
                    });
                    lock (Sync)
                    {
                        File.AppendAllText("{{escapedLogPath}}", json + Environment.NewLine);
                    }
                    return ValueTask.FromResult(new PluginCommandResult("e2e-ok"));
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "e2e.ui-menus",
                Name = "E2E UI Menus",
                EntryAssembly = "E2E.UiMenus.dll",
                EntryType = "E2E.UiMenus.UiMenusPlugin",
                Capabilities =
                [
                    PluginCapabilities.EditorCommands,
                    PluginCapabilities.EditorMenus,
                    PluginCapabilities.EditorUi
                ]
            },
            source,
            cancellationToken: Token);

        var service = new EditorPluginService(
            pluginsRoot,
            scope.FilePath("plugins/enabled.json"),
            new PluginHostInfo(new Version(0, 2, 0), 3, EditorLocalization.CurrentLanguage),
            tracksAppLanguage: true);
        await service.InitializeAsync(Token);
        var enable = await service.EnablePluginAsync("e2e.ui-menus", Token);
        Assert.True(enable.Succeeded, enable.Diagnostic);
        return service;
    }
}
