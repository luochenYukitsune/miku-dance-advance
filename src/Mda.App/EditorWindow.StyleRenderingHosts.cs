// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using static Mda.App.EditorLocalization;

namespace Mda.App;

public partial class EditorWindow
{
    private void OnStyleRenderingSectionsInvalidated(object? sender, EventArgs args)
        => RefreshStyleRenderingHosts();

    private void ResetStyleGlobalParameters(object? sender, RoutedEventArgs args)
    {
        if (_shell is not { IsBusy: false, HasProject: true } shell) return;
        shell.StopPlayback();
        shell.SynchronizePendingScrub();
        shell.StyleInspector.ResetStyleGlobalParameters();
    }

    private void AddPostProcessEffect(object? sender, RoutedEventArgs args)
    {
        if (_shell is not { IsBusy: false, HasProject: true } shell) return;
        shell.StopPlayback();
        shell.SynchronizePendingScrub();
        shell.StyleInspector.AddPostProcessEffect();
    }

    internal void RefreshStyleRenderingHosts()
    {
        RefreshStyleGlobalParametersHost();
        RefreshPostProcessStackHost();
        RefreshSkyEnvironmentHost();
    }

    private void RefreshStyleGlobalParametersHost()
    {
        var host = this.FindControl<ContentControl>("StyleGlobalParametersHost");
        if (host is null) return;
        if (_shell is not { } shell || !shell.StyleInspector.HasStyleGlobalParameters)
        {
            host.Content = null;
            return;
        }
        var styleInspector = shell.StyleInspector;
        string styleId = styleInspector.ActiveDefaultStylePipelineId;
        host.Content = EditorPluginUiRenderer.BuildStyleParametersEditor(
            styleInspector.ActiveStyleParameterDescriptors,
            styleInspector.CurrentStyleGlobalParameters,
            styleId,
            "global",
            shell.Workspace,
            updated => styleInspector.UpdateStyleGlobalParametersFromInline(updated),
            isEnabled: styleInspector.CanEditStyleGlobalParameters);
    }

    private void RefreshPostProcessStackHost()
    {
        var host = this.FindControl<StackPanel>("PostProcessStackHost");
        if (host is null) return;
        host.Children.Clear();
        if (_shell is not { } shell) return;

        var styleInspector = shell.StyleInspector;
        var entries = styleInspector.PostProcessEntries;
        for (int i = 0; i < entries.Count; i++)
        {
            int entryIndex = i;
            var entry = entries[i];

            var toggle = new CheckBox
            {
                IsChecked = entry.Enabled,
                IsEnabled = styleInspector.CanEditPostProcessStack,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                Content = new TextBlock
                {
                    Text = entry.DisplayName,
                    FontWeight = Avalonia.Media.FontWeight.SemiBold,
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    Opacity = entry.IsPluginMissing ? 0.55 : 1.0
                }
            };
            toggle.IsCheckedChanged += (_, _) =>
            {
                if (_shell?.StyleInspector is { } si)
                    si.SetPostProcessEntryEnabled(entryIndex, toggle.IsChecked == true);
            };

            var badge = new Border
            {
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(5, 1),
                BorderThickness = new Thickness(1),
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                Child = new TextBlock { Text = entry.HookPointLabel, FontSize = 10 }
            };
            badge.Bind(Border.BackgroundProperty, this.GetResourceObservable("EditorPanelSurface"));
            badge.Bind(Border.BorderBrushProperty, this.GetResourceObservable(entry.IsPluginMissing ? "MdaDanger" : "EditorBorder"));

            var upBtn = new Button
            {
                Content = "↑",
                Width = 26,
                Height = 24,
                Padding = new Thickness(0),
                IsEnabled = styleInspector.CanEditPostProcessStack && entry.CanMoveUp
            };
            upBtn.Classes.Add("action");
            ToolTip.SetTip(upBtn, Text("Mda.Text.Plugins.Stack.MoveUp"));
            upBtn.Click += (_, _) => _shell?.StyleInspector.MovePostProcessEntry(entryIndex, -1);

            var downBtn = new Button
            {
                Content = "↓",
                Width = 26,
                Height = 24,
                Padding = new Thickness(0),
                IsEnabled = styleInspector.CanEditPostProcessStack && entry.CanMoveDown
            };
            downBtn.Classes.Add("action");
            ToolTip.SetTip(downBtn, Text("Mda.Text.Plugins.Stack.MoveDown"));
            downBtn.Click += (_, _) => _shell?.StyleInspector.MovePostProcessEntry(entryIndex, +1);

            var removeBtn = new Button
            {
                Content = "×",
                Width = 26,
                Height = 24,
                Padding = new Thickness(0),
                IsEnabled = styleInspector.CanEditPostProcessStack
            };
            removeBtn.Classes.Add("action");
            ToolTip.SetTip(removeBtn, Text("Mda.Text.Plugins.Stack.Remove"));
            removeBtn.Click += (_, _) => _shell?.StyleInspector.RemovePostProcessEntry(entryIndex);

            var headerGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto,Auto"),
                ColumnSpacing = 4
            };
            headerGrid.Children.Add(toggle);
            headerGrid.Children.Add(badge); Grid.SetColumn(badge, 1);
            headerGrid.Children.Add(upBtn); Grid.SetColumn(upBtn, 2);
            headerGrid.Children.Add(downBtn); Grid.SetColumn(downBtn, 3);
            headerGrid.Children.Add(removeBtn); Grid.SetColumn(removeBtn, 4);

            var cardBody = new StackPanel { Spacing = 8 };
            cardBody.Children.Add(headerGrid);

            if (entry.IsPluginMissing)
            {
                var missingNotice = new TextBlock
                {
                    Text = Format("Mda.Text.Context.Inspector.Style.PostProcessMissingNotice", entry.EffectId),
                    FontSize = 11,
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    Opacity = 0.75
                };
                missingNotice.Classes.Add("caption");
                cardBody.Children.Add(missingNotice);
            }
            else if (entry.HasParameters)
            {
                var paramEditor = EditorPluginUiRenderer.BuildStyleParametersEditor(
                    entry.Parameters,
                    entry.ParameterData,
                    entry.EffectId,
                    "postprocess",
                    shell.Workspace,
                    updated => styleInspector.UpdatePostProcessEntryParametersFromInline(entryIndex, updated),
                    isEnabled: styleInspector.CanEditPostProcessStack && entry.Enabled);
                cardBody.Children.Add(paramEditor);
            }

            var card = new Border
            {
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8),
                BorderThickness = new Thickness(1),
                Opacity = entry.IsPluginMissing ? 0.7 : 1.0,
                Child = cardBody
            };
            card.Bind(Border.BackgroundProperty, this.GetResourceObservable("EditorInputSurface"));
            card.Bind(Border.BorderBrushProperty, this.GetResourceObservable(entry.IsPluginMissing ? "MdaDanger" : "EditorBorder"));
            host.Children.Add(card);
        }
    }

    private void RefreshSkyEnvironmentHost()
    {
        var host = this.FindControl<ContentControl>("SkyEnvironmentParametersHost");
        if (host is null) return;
        if (_shell is not { } shell || !shell.StyleInspector.HasSkyParameters || shell.StyleInspector.ActiveSkyDefinition is not { } def)
        {
            host.Content = null;
            return;
        }
        var styleInspector = shell.StyleInspector;
        host.Content = EditorPluginUiRenderer.BuildStyleParametersEditor(
            def.Parameters,
            shell.Workspace.SkyEnvironment.Parameters,
            def.EnvironmentId,
            "sky",
            shell.Workspace,
            updated => styleInspector.UpdateSkyParametersFromInline(updated),
            isEnabled: styleInspector.CanEditSky && styleInspector.SkyEnabled);
    }
}