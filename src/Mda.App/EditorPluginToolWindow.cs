// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Yukiori.Plugins.Contracts;

namespace Mda.App;

/// <summary>
/// Non-modal floating host window for a popped-out <see cref="IPluginPanelDefinition"/>.
/// Automatically tracks owner Dark/Light theme and 3-language localization changes.
/// </summary>
internal sealed class EditorPluginToolWindow : Window
{
    private readonly EditorPluginPanelEntry entry;
    private readonly EditorPluginPanelsViewModel manager;
    private readonly Window owner;
    private readonly Func<EditorShellViewModel?> shellProvider;
    private readonly Func<EditorPluginService?> pluginServiceProvider;
    private readonly TextBlock titleText = new() { FontSize = 15, FontWeight = Avalonia.Media.FontWeight.SemiBold, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock descriptionText = new() { FontSize = 12, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly Button redockButton = new() { Name = "PluginToolRedockButton", MinWidth = 76 };
    private readonly ContentControl contentHost = new() { Name = "PluginToolContentHost" };
    private bool closedByHost;

    internal EditorPluginToolWindow(
        EditorPluginPanelEntry entry,
        EditorPluginPanelsViewModel manager,
        Window owner,
        Func<EditorShellViewModel?> shellProvider,
        Func<EditorPluginService?> pluginServiceProvider)
    {
        this.entry = entry ?? throw new ArgumentNullException(nameof(entry));
        this.manager = manager ?? throw new ArgumentNullException(nameof(manager));
        this.owner = owner ?? throw new ArgumentNullException(nameof(owner));
        this.shellProvider = shellProvider ?? throw new ArgumentNullException(nameof(shellProvider));
        this.pluginServiceProvider = pluginServiceProvider ?? throw new ArgumentNullException(nameof(pluginServiceProvider));

        Name = "EditorPluginToolWindow";
        Width = 380;
        Height = 520;
        MinWidth = 300;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontFamily = owner.FontFamily;
        FontSize = 14;
        UseLayoutRounding = true;
        EditorDialogTheme.Apply(this, owner);

        descriptionText.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("EditorMuted"));

        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8
        };
        header.Children.Add(titleText);
        header.Children.Add(redockButton);
        Grid.SetColumn(redockButton, 1);

        var headerCard = new Border
        {
            Padding = new Thickness(12, 10),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = new StackPanel { Spacing = 4, Children = { header, descriptionText } }
        };
        headerCard.Bind(Border.BackgroundProperty, this.GetResourceObservable("EditorChrome"));
        headerCard.Bind(Border.BorderBrushProperty, this.GetResourceObservable("EditorBorder"));

        var scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(12, 10, 12, 14),
            Content = contentHost
        };

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*")
        };
        root.Children.Add(headerCard);
        root.Children.Add(scroller);
        Grid.SetRow(scroller, 1);
        Content = root;

        redockButton.Click += (_, _) =>
        {
            if (closedByHost) return;
            manager.Redock(entry, selectPluginsTab: true);
        };

        owner.ActualThemeVariantChanged += OnOwnerThemeChanged;
        entry.Definition.StateChanged += OnPanelStateChanged;
        if (shellProvider() is { } shell)
            shell.Workspace.Changed += OnWorkspaceChanged;
        EditorLocalization.Observe(this, static w => w.RefreshAll());
        Closed += OnWindowClosed;

        RefreshAll();
    }

    internal void CloseFromHost()
    {
        closedByHost = true;
        if (Dispatcher.UIThread.CheckAccess())
            Close();
        else
            Dispatcher.UIThread.Post(Close);
    }

    private void OnOwnerThemeChanged(object? sender, EventArgs e)
        => RequestedThemeVariant = owner.ActualThemeVariant;

    private void OnPanelStateChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.UIThread.CheckAccess())
            RebuildContent();
        else
            Dispatcher.UIThread.Post(RebuildContent);
    }

    private void OnWorkspaceChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.UIThread.CheckAccess())
            RebuildContent();
        else
            Dispatcher.UIThread.Post(RebuildContent);
    }

    private void RefreshAll()
    {
        entry.RefreshLocalization();
        Title = entry.Title;
        titleText.Text = entry.Title;
        descriptionText.Text = entry.Description;
        descriptionText.IsVisible = entry.HasDescription;
        redockButton.Content = EditorLocalization.Text("Mda.Text.Plugins.Panels.Redock");
        RebuildContent();
    }

    private void RebuildContent()
    {
        if (closedByHost) return;
        var shell = shellProvider();
        var context = manager.BuildPanelContext(entry.PluginId);
        try
        {
            var unloadToken = pluginServiceProvider()?.GetPluginUnloadToken(entry.PluginId) ?? CancellationToken.None;
            contentHost.Content = EditorPluginUiRenderer.BuildPanel(
                entry.Definition,
                context,
                shell?.Workspace,
                action => entry.Definition.OnActionAsync(action, unloadToken).AsTask(),
                error =>
                {
                    if (shell is not null)
                        shell.ReportActivityFailure(error);
                });
        }
        catch (Exception error)
        {
            contentHost.Content = new TextBlock
            {
                Text = error.Message,
                TextWrapping = TextWrapping.Wrap
            };
        }
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        owner.ActualThemeVariantChanged -= OnOwnerThemeChanged;
        entry.Definition.StateChanged -= OnPanelStateChanged;
        if (shellProvider() is { } shell)
            shell.Workspace.Changed -= OnWorkspaceChanged;
        if (!closedByHost)
            manager.OnFloatingWindowClosed(entry);
    }
}
