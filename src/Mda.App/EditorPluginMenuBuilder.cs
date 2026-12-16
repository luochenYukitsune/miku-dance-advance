// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;

namespace Mda.App;

/// <summary>
/// Builds and synchronizes Domain 2 (<see cref="PluginCapabilities.EditorMenus"/> /
/// <see cref="PluginCapabilities.EditorCommands"/>) menu contributions across the 8 top-bar menus
/// and 5 right-click context menus.
/// </summary>
internal static class EditorPluginMenuBuilder
{
    private sealed class InjectedMenuMarker;
    private static readonly InjectedMenuMarker Marker = new();

    private sealed record ResolvedContribution(
        string PluginId,
        PluginMenuContribution Contribution);

    internal static void SyncTopBarMenus(
        EditorWindow window,
        EditorPluginService? pluginService,
        EditorShellViewModel? shell,
        Func<Exception, Task> showErrorAsync)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(showErrorAsync);

        var targets = new (string Name, PluginMenuLocation Location)[]
        {
            ("PluginsTopMenuItem", PluginMenuLocation.PluginsMainMenu),
            ("FileMenuItem", PluginMenuLocation.FileMenu),
            ("EditMenuItem", PluginMenuLocation.EditMenu),
            ("ModelMenuItem", PluginMenuLocation.ModelMenu),
            ("MotionMenuItem", PluginMenuLocation.MotionMenu),
            ("ViewMenuItem", PluginMenuLocation.ViewMenu),
            ("ExportMenuItem", PluginMenuLocation.ExportMenu),
            ("HelpMenuItem", PluginMenuLocation.HelpMenu)
        };

        foreach (var (name, location) in targets)
        {
            if (window.FindControl<MenuItem>(name) is not { } menu)
                continue;
            SyncSingleTopMenu(menu, location, window, pluginService, shell, showErrorAsync);
        }

        if (window.FindControl<MenuItem>("PluginsTopMenuItem") is { } pluginsTop)
            pluginsTop.IsEnabled = pluginService is not null || window.FindControl<MenuItem>("PluginsMenuItem")?.IsEnabled == true;
    }

    internal static void SyncSingleTopMenu(
        MenuItem menu,
        PluginMenuLocation location,
        EditorWindow window,
        EditorPluginService? pluginService,
        EditorShellViewModel? shell,
        Func<Exception, Task> showErrorAsync)
    {
        RemoveInjectedItems(menu);
        if (pluginService is null)
            return;

        var controls = NormalizeSeparators(BuildLocationControls(
            location,
            pluginService,
            shell,
            targetMetadata: null,
            showErrorAsync,
            tagWithMarker: true));
        if (controls.Count == 0)
            return;

        bool hasVisibleHost = false;
        bool lastVisibleIsSeparator = false;
        foreach (var item in menu.Items)
        {
            if (item is Control control && control.IsVisible)
            {
                hasVisibleHost = true;
                lastVisibleIsSeparator = control is Separator;
            }
        }
        if (hasVisibleHost && !lastVisibleIsSeparator)
        {
            var sep = new Separator { Tag = Marker };
            menu.Items.Add(sep);
        }
        foreach (var control in controls)
            menu.Items.Add(control);
    }

    internal static Control[] AppendContextMenuItems(
        IEnumerable<Control> hostItems,
        PluginMenuLocation location,
        EditorPluginService? pluginService,
        EditorShellViewModel? shell,
        IReadOnlyDictionary<string, string>? targetMetadata,
        Func<Exception, Task> showErrorAsync)
    {
        var list = new List<Control>(hostItems);
        if (pluginService is not null)
        {
            var contributed = NormalizeSeparators(BuildLocationControls(
                location,
                pluginService,
                shell,
                targetMetadata,
                showErrorAsync,
                tagWithMarker: false));
            if (contributed.Count > 0)
            {
                if (list.Count > 0)
                    list.Add(new Separator());
                list.AddRange(contributed);
            }
        }
        return EditorContextMenu.VisibleItems(list);
    }

    private static List<Control> BuildLocationControls(
        PluginMenuLocation location,
        EditorPluginService pluginService,
        EditorShellViewModel? shell,
        IReadOnlyDictionary<string, string>? targetMetadata,
        Func<Exception, Task> showErrorAsync,
        bool tagWithMarker)
    {
        var selection = shell?.Workspace.CaptureSelectionSummary() ?? WorkspaceSelectionSummary.Empty;
        string lang = EditorLocalization.CurrentLanguage;
        var activeCommands = pluginService.Commands
            .Select(static c => (c.PluginId, c.RegistrationId))
            .ToHashSet();

        var collected = new List<ResolvedContribution>();
        foreach (var contributor in pluginService.MenuContributors)
        {
            IReadOnlyList<PluginMenuContribution>? items;
            try { items = contributor.Value.GetMenuContributions(); }
            catch { continue; }
            if (items is null) continue;

            foreach (var item in items)
            {
                if (item is null || item.Location != location || string.IsNullOrWhiteSpace(item.ContributionId))
                    continue;
                if (!HasValidTarget(contributor.PluginId, item, activeCommands))
                    continue;
                if (!EvaluatePredicate(item.IsVisible, selection, defaultValue: true))
                    continue;
                collected.Add(new ResolvedContribution(contributor.PluginId, item));
            }
        }

        if (collected.Count == 0)
            return [];

        var groups = collected
            .GroupBy(static c => c.Contribution.GroupId ?? "", StringComparer.Ordinal)
            .Select(g => (
                GroupId: g.Key,
                MinOrder: g.Min(static x => x.Contribution.Order),
                Items: g.OrderBy(static x => x.Contribution.Order)
                        .ThenBy(static x => x.Contribution.ContributionId, StringComparer.Ordinal)
                        .ToList()))
            .OrderBy(static g => g.MinOrder)
            .ThenBy(static g => g.GroupId, StringComparer.Ordinal)
            .ToList();

        var result = new List<Control>();
        foreach (var group in groups)
        {
            var groupControls = new List<Control>();
            foreach (var entry in group.Items)
            {
                if (BuildMenuItem(entry.PluginId, entry.Contribution, activeCommands, selection, lang, pluginService, shell, targetMetadata, showErrorAsync, tagWithMarker) is { } mi)
                    groupControls.Add(mi);
            }
            if (groupControls.Count == 0)
                continue;
            if (result.Count > 0)
            {
                var sep = new Separator();
                if (tagWithMarker) sep.Tag = Marker;
                result.Add(sep);
            }
            result.AddRange(groupControls);
        }
        return NormalizeSeparators(result);
    }

    private static MenuItem? BuildMenuItem(
        string pluginId,
        PluginMenuContribution contribution,
        HashSet<(string PluginId, string RegistrationId)> activeCommands,
        WorkspaceSelectionSummary selection,
        string language,
        EditorPluginService pluginService,
        EditorShellViewModel? shell,
        IReadOnlyDictionary<string, string>? targetMetadata,
        Func<Exception, Task> showErrorAsync,
        bool tagWithMarker)
    {
        if (!EvaluatePredicate(contribution.IsVisible, selection, defaultValue: true))
            return null;

        bool hasCommand = !string.IsNullOrWhiteSpace(contribution.CommandRegistrationId)
            && activeCommands.Contains((pluginId, contribution.CommandRegistrationId));
        var childControls = new List<Control>();
        if (contribution.SubItems is { Count: > 0 } subItems)
        {
            var subGroups = subItems
                .Where(static s => s is not null && !string.IsNullOrWhiteSpace(s.ContributionId))
                .Where(s => HasValidTarget(pluginId, s, activeCommands))
                .GroupBy(static s => s.GroupId ?? "", StringComparer.Ordinal)
                .Select(g => (
                    GroupId: g.Key,
                    MinOrder: g.Min(static x => x.Order),
                    Items: g.OrderBy(static x => x.Order)
                            .ThenBy(static x => x.ContributionId, StringComparer.Ordinal)
                            .ToList()))
                .OrderBy(static g => g.MinOrder)
                .ThenBy(static g => g.GroupId, StringComparer.Ordinal);

            foreach (var subGroup in subGroups)
            {
                var groupControls = new List<Control>();
                foreach (var child in subGroup.Items)
                {
                    if (BuildMenuItem(pluginId, child, activeCommands, selection, language, pluginService, shell, targetMetadata, showErrorAsync, tagWithMarker: false) is { } childMenu)
                        groupControls.Add(childMenu);
                }
                if (groupControls.Count == 0)
                    continue;
                if (childControls.Count > 0)
                    childControls.Add(new Separator());
                childControls.AddRange(groupControls);
            }
            childControls = NormalizeSeparators(childControls);
        }

        if (!hasCommand && childControls.Count == 0)
            return null;

        string headerText = contribution.Label?.Resolve(language) is { Length: > 0 } resolved
            ? resolved
            : contribution.ContributionId;

        var menuItem = new MenuItem
        {
            Header = headerText,
            IsEnabled = EvaluatePredicate(contribution.IsEnabled, selection, defaultValue: true)
        };
        if (tagWithMarker)
            menuItem.Tag = Marker;

        if (!string.IsNullOrWhiteSpace(contribution.InputGesture))
        {
            try { menuItem.InputGesture = KeyGesture.Parse(contribution.InputGesture); }
            catch { /* Ignore invalid gesture strings from plugins. */ }
        }

        if (childControls.Count > 0)
            menuItem.ItemsSource = childControls;

        if (hasCommand)
        {
            string regId = contribution.CommandRegistrationId;
            menuItem.Click += async (_, _) =>
            {
                await ExecuteCommandAsync(pluginService, shell, pluginId, regId, targetMetadata, showErrorAsync);
            };
        }

        return menuItem;
    }

    internal static async Task ExecuteCommandAsync(
        EditorPluginService pluginService,
        EditorShellViewModel? shell,
        string pluginId,
        string registrationId,
        IReadOnlyDictionary<string, string>? targetMetadata,
        Func<Exception, Task> showErrorAsync)
    {
        try
        {
            var context = pluginService.CreateCommandContext(pluginId, shell?.Workspace, targetMetadata);
            var outcome = await pluginService.RunCommandAsync(pluginId, registrationId, context);
            if (shell is not null && !string.IsNullOrWhiteSpace(outcome.Message))
                shell.OperationStatus = outcome.Message;
        }
        catch (OperationCanceledException)
        {
            if (shell is not null)
                shell.MarkOperationCancelled();
        }
        catch (Exception error)
        {
            await showErrorAsync(error);
        }
    }

    private static bool HasValidTarget(
        string pluginId,
        PluginMenuContribution item,
        HashSet<(string PluginId, string RegistrationId)> activeCommands)
    {
        if (!string.IsNullOrWhiteSpace(item.CommandRegistrationId)
            && activeCommands.Contains((pluginId, item.CommandRegistrationId)))
            return true;

        if (item.SubItems is { Count: > 0 } sub)
        {
            foreach (var child in sub)
            {
                if (child is not null && HasValidTarget(pluginId, child, activeCommands))
                    return true;
            }
        }
        return false;
    }

    private static bool EvaluatePredicate(
        Func<WorkspaceSelectionSummary, bool>? predicate,
        WorkspaceSelectionSummary selection,
        bool defaultValue)
    {
        if (predicate is null)
            return defaultValue;
        try { return predicate(selection); }
        catch { return false; }
    }

    private static List<Control> NormalizeSeparators(IReadOnlyList<Control> items)
    {
        var result = new List<Control>(items.Count);
        Separator? pending = null;
        foreach (var item in items)
        {
            if (item is Separator separator)
            {
                pending = separator;
                continue;
            }
            if (pending is not null && result.Count > 0)
                result.Add(pending);
            result.Add(item);
            pending = null;
        }
        return result;
    }

    private static void RemoveInjectedItems(MenuItem menu)
    {
        for (int i = menu.Items.Count - 1; i >= 0; i--)
        {
            if (menu.Items[i] is Control control && ReferenceEquals(control.Tag, Marker))
                menu.Items.RemoveAt(i);
        }
    }
}
