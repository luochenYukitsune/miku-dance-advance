// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Yukiori.Plugins.Contracts;
using static Mda.App.EditorLocalization;

namespace Mda.App;

public partial class OutputSettingsWindow : Window
{
    private readonly bool canExport;
    private readonly Func<CancellationToken, Task<EditorPreviewCapabilities>> queryGiCapabilities;
    private readonly CancellationTokenSource giQueryCancellation = new();
    private Task<bool>? giCapabilityQuery;
    private bool closed;
    public OutputSettingsWindow() : this(new OutputSettingsViewModel()) { }

    public OutputSettingsWindow(OutputSettingsViewModel viewModel, bool canExport = false,
        Func<CancellationToken, Task<EditorPreviewCapabilities>>? queryGiCapabilities = null)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        DataContext = viewModel;
        this.canExport = canExport;
        this.queryGiCapabilities = queryGiCapabilities
            ?? (token => Task.Run(() => EditorOutputCapabilities.QueryInstalledGi(token), token));
        var startButton = this.FindControl<Button>("StartExportButton")!;
        var applyButton = this.FindControl<Button>("ApplyOutputSettingsButton")!;
        startButton.IsEnabled = canExport;
        if (canExport)
        {
            applyButton.Classes.Remove("primary");
            applyButton.IsDefault = false;
            if (!startButton.Classes.Contains("primary")) startButton.Classes.Add("primary");
            startButton.IsDefault = true;
        }
        else
        {
            if (!applyButton.Classes.Contains("primary")) applyButton.Classes.Add("primary");
            applyButton.IsDefault = true;
            startButton.Classes.Remove("primary");
            startButton.IsDefault = false;
        }
        RefreshLocalization();
        RefreshPluginExportHosts();
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.FrameProcessors.CollectionChanged += OnFrameProcessorsChanged;
        Observe(this, static window =>
        {
            window.RefreshLocalization();
            window.RefreshPluginExportHosts();
        });
        Opened += async (_, _) =>
        {
            RequestedThemeVariant = Owner?.ActualThemeVariant ?? ThemeVariant.Dark;
            if (this.FindControl<TabControl>("OutputTabs")!.SelectedIndex == 1) await EnsureGiCapabilitiesAsync();
        };
        this.FindControl<TabControl>("OutputTabs")!.SelectionChanged += async (_, _) =>
        {
            if (IsVisible && this.FindControl<TabControl>("OutputTabs")!.SelectedIndex == 1) await EnsureGiCapabilitiesAsync();
        };
        Closed += (_, _) =>
        {
            closed = true;
            viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            viewModel.FrameProcessors.CollectionChanged -= OnFrameProcessorsChanged;
            giQueryCancellation.Cancel();
            giQueryCancellation.Dispose();
        };
        KeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape) return;
            Close(null); args.Handled = true;
        };
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(OutputSettingsViewModel.SelectedSinkIndex))
            RefreshSinkOptionsHost();
    }

    private void OnFrameProcessorsChanged(object? sender, NotifyCollectionChangedEventArgs args)
        => RefreshFrameProcessorsHost();

    private void RefreshPluginExportHosts()
    {
        RefreshSinkOptionsHost();
        RefreshFrameProcessorsHost();
    }

    private void RefreshSinkOptionsHost()
    {
        var host = this.FindControl<ContentControl>("PluginSinkOptionsHost");
        if (host is null) return;
        if (ViewModel.SelectedPluginSink is not { Metadata: { Options: { Count: > 0 } opts } meta })
        {
            host.Content = null;
            return;
        }
        host.Content = EditorPluginUiRenderer.BuildStyleParametersEditor(
            opts,
            ViewModel.SinkOptionsData,
            meta.SinkId,
            "sink-options",
            null,
            updated => ViewModel.SinkOptionsData = updated);
    }

    private void RefreshFrameProcessorsHost()
    {
        var host = this.FindControl<StackPanel>("FrameProcessorsHost");
        if (host is null) return;
        host.Children.Clear();
        var items = ViewModel.FrameProcessors;
        for (int i = 0; i < items.Count; i++)
        {
            int idx = i;
            var item = items[i];
            var toggle = new CheckBox
            {
                IsChecked = item.IsEnabled,
                VerticalAlignment = VerticalAlignment.Center,
                Content = new TextBlock { Text = item.DisplayName, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap }
            };
            toggle.IsCheckedChanged += (_, _) => item.IsEnabled = toggle.IsChecked == true;

            var upBtn = new Button
            {
                Content = "↑",
                Width = 26,
                Height = 24,
                Padding = new Thickness(0),
                IsEnabled = idx > 0
            };
            upBtn.Classes.Add("action");
            ToolTip.SetTip(upBtn, Text("Mda.Text.Plugins.Stack.MoveUp"));
            upBtn.Click += (_, _) => ViewModel.MoveFrameProcessor(idx, -1);

            var downBtn = new Button
            {
                Content = "↓",
                Width = 26,
                Height = 24,
                Padding = new Thickness(0),
                IsEnabled = idx + 1 < items.Count
            };
            downBtn.Classes.Add("action");
            ToolTip.SetTip(downBtn, Text("Mda.Text.Plugins.Stack.MoveDown"));
            downBtn.Click += (_, _) => ViewModel.MoveFrameProcessor(idx, +1);

            var header = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
                ColumnSpacing = 6
            };
            header.Children.Add(toggle);
            header.Children.Add(upBtn); Grid.SetColumn(upBtn, 1);
            header.Children.Add(downBtn); Grid.SetColumn(downBtn, 2);

            var cardBody = new StackPanel { Spacing = 8 };
            cardBody.Children.Add(header);
            if (item.Processor.Parameters is { Count: > 0 } procParams)
            {
                var editor = EditorPluginUiRenderer.BuildStyleParametersEditor(
                    procParams,
                    item.ParametersData,
                    item.Processor.ProcessorId,
                    "frame-processor",
                    null,
                    updated => item.ParametersData = updated,
                    isEnabled: item.IsEnabled);
                toggle.IsCheckedChanged += (_, _) => editor.IsEnabled = toggle.IsChecked == true;
                cardBody.Children.Add(editor);
            }

            var card = new Border
            {
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(10),
                BorderThickness = new Thickness(1),
                Child = cardBody
            };
            card.Bind(Border.BackgroundProperty, this.GetResourceObservable("EditorInputSurface"));
            card.Bind(Border.BorderBrushProperty, this.GetResourceObservable("EditorBorder"));
            host.Children.Add(card);
        }
    }

    public OutputSettingsViewModel ViewModel => (OutputSettingsViewModel)DataContext!;
    public bool ExportRequested { get; private set; }

    private void RefreshLocalization()
    {
        string availability = Text(canExport ? "使用当前工程快照导出" : "载入模型后可导出");
        this.FindControl<TextBlock>("ExportAvailability")!.Text = availability;
        // A disabled export button explains itself on hover instead of looking merely broken.
        var start = this.FindControl<Button>("StartExportButton")!;
        ToolTip.SetTip(start, availability); ToolTip.SetShowOnDisabled(start, true);
    }

    private Task<bool> EnsureGiCapabilitiesAsync() => ViewModel.GiCapabilitiesReady
        ? Task.FromResult(true) : giCapabilityQuery ??= LoadGiCapabilitiesAsync();

    private async Task<bool> LoadGiCapabilitiesAsync()
    {
        try
        {
            var capabilities = await queryGiCapabilities(giQueryCancellation.Token);
            if (closed || giQueryCancellation.IsCancellationRequested) return false;
            ViewModel.ApplyGiCapabilities(capabilities); return true;
        }
        catch (OperationCanceledException) when (closed || giQueryCancellation.IsCancellationRequested) { return false; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (closed) return false;
            ViewModel.ApplyGiCapabilities(new() { GiUnavailableReason = "GI：设备查询未完成，当前未开放。" });
            return true;
        }
    }

    private async void StartExport(object? sender, RoutedEventArgs args)
    {
        if (this.GetVisualDescendants().OfType<Control>()
            .Any(control => control.IsEffectivelyEnabled && DataValidationErrors.GetHasErrors(control)))
        { ViewModel.SetValidationMessage("请先修正标出的输入值，再导出。"); return; }
        if (ViewModel.IsGiEnabled && !await EnsureGiCapabilitiesAsync()) return;
        if (closed) return;
        if (!ViewModel.TryCreate(out var draft)) return;
        ExportRequested = true;
        Close(draft);
    }

    private async void ApplyConfiguration(object? sender, RoutedEventArgs args)
    {
        if (this.GetVisualDescendants().OfType<Control>()
            .Any(control => control.IsEffectivelyEnabled && DataValidationErrors.GetHasErrors(control)))
        {
            ViewModel.SetValidationMessage("请先修正标出的输入值，再应用配置。");
            return;
        }
        if (ViewModel.IsGiEnabled && !await EnsureGiCapabilitiesAsync()) return;
        if (closed) return;
        if (ViewModel.TryCreate(out var draft)) Close(draft);
    }

    private void CancelConfiguration(object? sender, RoutedEventArgs args) => Close(null);

    private void ResolveOutputPhysicalStageConflictClick(object? sender, RoutedEventArgs args)
        => ViewModel.ResolvePhysicalStageConflict();

    private async void BrowseDestination(object? sender, RoutedEventArgs args)
    {
        if (sender is not Button button) return;
        button.IsEnabled = false;
        try
        {
            if (ViewModel.IsSequence)
            {
                if (!StorageProvider.CanPickFolder) { ViewModel.SetValidationMessage("请在路径栏填写新序列文件夹。"); return; }
                var folders = await StorageProvider.OpenFolderPickerAsync(new()
                { Title = Text("选择序列的上级文件夹"), AllowMultiple = false });
                if (folders.FirstOrDefault()?.TryGetLocalPath() is { } parent)
                    ViewModel.Destination = Path.Combine(parent, "MDA-frames");
            }
            else
            {
                if (!StorageProvider.CanSave) { ViewModel.SetValidationMessage("请在路径栏填写输出文件。"); return; }
                string extension = ViewModel.RequiredExtension;
                string fileTypeLabel = ViewModel.SelectedPluginSink?.Metadata is { } sinkMeta
                    ? (sinkMeta.FileTypeDescription?.Resolve(CurrentLanguage) ?? sinkMeta.DisplayName.Resolve(CurrentLanguage))
                    : Text(ViewModel.IsVideo ? "视频" : "PNG 图片");
                var file = await StorageProvider.SaveFilePickerAsync(new()
                {
                    Title = Text("选择输出文件"), SuggestedFileName = Path.GetFileName(ViewModel.Destination),
                    DefaultExtension = extension.TrimStart('.'), ShowOverwritePrompt = true,
                    FileTypeChoices = [new FilePickerFileType(fileTypeLabel)
                    { Patterns = ["*" + extension] }]
                });
                if (file?.TryGetLocalPath() is { } path) ViewModel.Destination = path;
            }
        }
        catch (Exception error) when (error is IOException or ArgumentException or NotSupportedException)
        { ViewModel.SetValidationMessage("暂时无法打开文件选择器，请直接填写输出路径。"); }
        finally { button.IsEnabled = true; }
    }
}
