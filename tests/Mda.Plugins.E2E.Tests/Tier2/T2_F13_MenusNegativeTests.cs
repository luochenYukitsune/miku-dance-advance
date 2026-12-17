// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Text.Json;
using Avalonia.Controls;
using Mda.App;
using Mda.Plugins.E2E.Tests.Harness;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;
using Xunit;

namespace Mda.Plugins.E2E.Tests.Tier2;

[Trait("Tier", "Tier2")]
[Trait("Feature", "F13")]
[Collection(E2EUiCollection.Name)]
public sealed class T2_F13_MenusNegativeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task T2_F13_01_DuplicateMenuIdsAndUnknownMenuAnchorsDegradeWithoutCrashingMenuBar()
    {
        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                using var scope = new E2ETempScope();
                var (window, _, _) = HeadlessUiHarness.CreateIsolatedEditor();
                try
                {
                    await using var svc = await CreateMenuTestServiceAsync(scope, duplicateIds: true);
                    window.AttachPlugins(svc);
                    HeadlessUiHarness.PumpUi();
                    var pluginsMenu = HeadlessUiHarness.FindNamed<MenuItem>(window, "PluginsTopMenuItem");
                    var headers = pluginsMenu.Items.OfType<MenuItem>()
                        .Select(static m => m.Header?.ToString() ?? string.Empty)
                        .ToArray();
                    Assert.DoesNotContain("Unknown Anchor", headers);
                    var dupItems = pluginsMenu.Items.OfType<MenuItem>()
                        .Where(static m => m.Header?.ToString() is "E2E Action" or "E2E Action Dup")
                        .ToArray();
                    Assert.InRange(dupItems.Length, 1, 2);
                    var actionItem = Assert.Single(dupItems, static m => m.Header?.ToString() == "E2E Action");
                    HeadlessUiHarness.Click(actionItem);
                    Assert.True(window.IsVisible);
                    Assert.DoesNotContain(window.OwnedWindows, static w => w.IsVisible);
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
    public async Task T2_F13_02_ControlCharsEmptyOrOversizeMenuTitlesAreRejectedOrSanitizedSafely()
    {
        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                using var scope = new E2ETempScope();
                var (window, _, _) = HeadlessUiHarness.CreateIsolatedEditor();
                try
                {
                    await using var svc = await CreateMenuTestServiceAsync(scope, badTitles: true);
                    window.AttachPlugins(svc);
                    HeadlessUiHarness.PumpUi();

                    // Manifest with control chars/oversize name is rejected cleanly during discovery.
                    var badManifestPlugin = svc.Manager.Plugins.SingleOrDefault(p => p.Id == "e2e.bad-manifest-title");
                    Assert.True(badManifestPlugin is null || badManifestPlugin.State == PluginState.Incompatible);

                    var pluginsMenu = HeadlessUiHarness.FindNamed<MenuItem>(window, "PluginsTopMenuItem");
                    foreach (var item in pluginsMenu.Items.OfType<MenuItem>())
                    {
                        string header = item.Header?.ToString() ?? string.Empty;
                        Assert.False(string.IsNullOrEmpty(header));
                        Assert.DoesNotContain('\n', header);
                        Assert.DoesNotContain('\0', header);
                        Assert.True(header.Length <= 200);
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
    public async Task T2_F13_03_ZeroSelectionViewportAndTimelineContextMenusProvideNonNullEmptySummary()
    {
        var session = HeadlessUiHarness.StartSession();
        try
        {
            await session.Dispatch(async () =>
            {
                using var scope = new E2ETempScope();
                string logPath = scope.FilePath("selection.json");
                var (window, _, _) = HeadlessUiHarness.CreateIsolatedEditor();
                try
                {
                    await using var svc = await CreateMenuTestServiceAsync(scope, logPath: logPath);
                    window.AttachPlugins(svc);
                    HeadlessUiHarness.PumpUi();

                    var viewportItems = window.ViewportMenuItems();
                    var item = Assert.Single(viewportItems.OfType<MenuItem>(), m => string.Equals(m.Header?.ToString(), "E2E Action", StringComparison.Ordinal));
                    HeadlessUiHarness.Click(item);

                    for (int i = 0; i < 60 && !File.Exists(logPath); i++)
                    {
                        await Task.Delay(25, Token);
                        HeadlessUiHarness.PumpUi();
                    }
                    Assert.True(File.Exists(logPath));
                    using var doc = JsonDocument.Parse(File.ReadAllText(logPath));
                    Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("selectedObjectId").ValueKind);
                    Assert.Equal(0, doc.RootElement.GetProperty("boneCount").GetInt32());
                    Assert.Equal(0, doc.RootElement.GetProperty("lightCount").GetInt32());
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
    public async Task T2_F13_04_ThrowingMenuCommandShowsErrorFeedbackWithoutCrashingUiShell()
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
                    await using var svc = await CreateMenuTestServiceAsync(scope, throwOnCommand: true);
                    window.AttachPlugins(svc);
                    HeadlessUiHarness.PumpUi();

                    var pluginsMenu = HeadlessUiHarness.FindNamed<MenuItem>(window, "PluginsTopMenuItem");
                    var item = Assert.Single(pluginsMenu.Items.OfType<MenuItem>(), m => string.Equals(m.Header?.ToString(), "E2E Action", StringComparison.Ordinal));
                    HeadlessUiHarness.Click(item);

                    for (int i = 0; i < 40 && !window.OwnedWindows.Any(static w => w.IsVisible); i++)
                    {
                        await Task.Delay(25, Token);
                        HeadlessUiHarness.PumpUi();
                    }

                    var errorDialog = Assert.Single(window.OwnedWindows, static w => w.IsVisible);
                    var detailsBox = HeadlessUiHarness.FindNamed<TextBox>(errorDialog, "OperationErrorDetails");
                    Assert.Contains("Boom command", detailsBox.Text, StringComparison.Ordinal);
                    Assert.Equal(EditorActivityState.Failed, shell.ActivityState);
                    Assert.False(string.IsNullOrWhiteSpace(shell.OperationStatus));
                    Assert.False(string.IsNullOrWhiteSpace(shell.ActivityFailureSummary));
                    Assert.True(window.IsVisible);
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
    public async Task T2_F13_05_CommandOnlyPluginWithoutEditorMenusCapabilityDeniedMenuRegistration()
    {
        using var scope = new E2ETempScope();
        string root = scope.Subdir("plugins");
        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            Path.Combine(root, "e2e.cmd-no-menu"),
            new PluginManifestSpec
            {
                Id = "e2e.cmd-no-menu",
                Name = "Cmd No Menu",
                EntryAssembly = "E2E.CmdNoMenu.dll",
                EntryType = "E2E.CmdNoMenu.RogueMenuPlugin",
                Capabilities = [PluginCapabilities.EditorCommands]
            },
            """
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2E.CmdNoMenu;
            public sealed class RogueMenu : IPluginMenuContributor
            {
                public IReadOnlyList<PluginMenuContribution> GetMenuContributions() => [];
            }
            public sealed class RogueMenuPlugin : IMdaPlugin
            {
                public ValueTask StartAsync(IPluginContext c, CancellationToken ct)
                {
                    c.RegisterExtension(PluginCapabilities.EditorMenus, "rogue", new RogueMenu());
                    return ValueTask.CompletedTask;
                }
                public ValueTask StopAsync(CancellationToken ct) => ValueTask.CompletedTask;
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
            """,
            cancellationToken: Token);

        await using var manager = new PluginManager(
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"),
            [new(PluginCapabilities.EditorCommands, typeof(IPluginCommand)), new(PluginCapabilities.EditorMenus, typeof(IPluginMenuContributor))]);
        Assert.True((await manager.RefreshAsync([root], Token)).Succeeded);
        var enable = await manager.EnableAsync("e2e.cmd-no-menu", Token);
        Assert.False(enable.Succeeded);
        Assert.Empty(manager.Extensions.GetExtensions<IPluginMenuContributor>(PluginCapabilities.EditorMenus));
    }

    private static async Task<EditorPluginService> CreateMenuTestServiceAsync(
        E2ETempScope scope,
        bool duplicateIds = false,
        bool badTitles = false,
        bool throwOnCommand = false,
        string? logPath = null)
    {
        string pluginsRoot = scope.Subdir("plugins");
        string pluginDir = Path.Combine(pluginsRoot, "e2e.menu-neg");
        string escapedLog = (logPath ?? "").Replace("\\", "\\\\");

        string contribBody = duplicateIds
            ? """
                return
                [
                    new PluginMenuContribution("dup-id", PluginMenuLocation.PluginsMainMenu, LocalizedText.From("E2E Action"), "e2e.cmd"),
                    new PluginMenuContribution("dup-id", PluginMenuLocation.PluginsMainMenu, LocalizedText.From("E2E Action Dup"), "e2e.cmd"),
                    new PluginMenuContribution("unknown-loc", (PluginMenuLocation)999, LocalizedText.From("Unknown Anchor"), "e2e.cmd")
                ];
            """
            : badTitles
                ? """
                    return
                    [
                        new PluginMenuContribution("fallback-empty-label", PluginMenuLocation.PluginsMainMenu, LocalizedText.From(""), "e2e.cmd")
                    ];
                """
                : """
                    return
                    [
                        new PluginMenuContribution("vp-action", PluginMenuLocation.ViewportContextMenu, LocalizedText.From("E2E Action"), "e2e.cmd"),
                        new PluginMenuContribution("top-action", PluginMenuLocation.PluginsMainMenu, LocalizedText.From("E2E Action"), "e2e.cmd")
                    ];
                """;

        string execBody = throwOnCommand
            ? """throw new InvalidOperationException("Boom command");"""
            : string.IsNullOrEmpty(logPath)
                ? """return ValueTask.FromResult(new PluginCommandResult("ok"));"""
                : $$"""
                    string json = JsonSerializer.Serialize(new
                    {
                        selectedObjectId = context.Selection.SelectedObjectId,
                        boneCount = context.Selection.SelectedBoneIndices.Count,
                        lightCount = context.Selection.SelectedLightIds.Count
                    });
                    File.WriteAllText("{{escapedLog}}", json);
                    return ValueTask.FromResult(new PluginCommandResult("ok"));
                """;

        string source = $$"""
            using System;
            using System.Collections.Generic;
            using System.IO;
            using System.Text.Json;
            using System.Threading;
            using System.Threading.Tasks;
            using Yukiori.Plugins.Contracts;

            namespace E2E.MenuNeg;

            public sealed class MenuNegPlugin : IMdaPlugin, IPluginMenuContributor, IPluginCommand
            {
                public LocalizedText Title => LocalizedText.From("E2E Action");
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
                    {{contribBody}}
                }

                public ValueTask<PluginCommandResult> ExecuteAsync(PluginCommandContext context, CancellationToken cancellationToken)
                {
                    {{execBody}}
                }
            }
            """;

        await PluginPackageBuilder.BuildCompiledPluginDirectoryAsync(
            pluginDir,
            new PluginManifestSpec
            {
                Id = "e2e.menu-neg",
                Name = "E2E Menu Negative",
                EntryAssembly = "E2E.MenuNeg.dll",
                EntryType = "E2E.MenuNeg.MenuNegPlugin",
                Capabilities = [PluginCapabilities.EditorCommands, PluginCapabilities.EditorMenus]
            },
            source,
            cancellationToken: Token);

        if (badTitles)
        {
            PluginPackageBuilder.WriteManifest(
                Path.Combine(pluginsRoot, "e2e.bad-manifest-title"),
                new PluginManifestSpec
                {
                    Id = "e2e.bad-manifest-title",
                    Name = "Bad\nTitle\0" + new string('X', 220),
                    EntryAssembly = "E2E.MenuNeg.dll",
                    EntryType = "E2E.MenuNeg.MenuNegPlugin",
                    Capabilities = [PluginCapabilities.EditorCommands]
                });
        }

        var service = new EditorPluginService(
            pluginsRoot,
            scope.FilePath("plugins/enabled.json"),
            new PluginHostInfo(new Version(0, 2, 0), 3, "en"));
        await service.InitializeAsync(Token);
        var res = await service.EnablePluginAsync("e2e.menu-neg", Token);
        Assert.True(res.Succeeded, res.Diagnostic);
        return service;
    }
}
