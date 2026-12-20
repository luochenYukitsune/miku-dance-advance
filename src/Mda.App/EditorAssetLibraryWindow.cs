// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Yukiori.Application.AssetCatalog;
using Yukiori.Application.Assets;
using static Mda.App.EditorLocalization;

namespace Mda.App;

/// <summary>The catalog belongs to the user. The owner alone imports into the current document.</summary>
internal class EditorAssetLibraryWindow : Window
{
    private readonly LocalAssetCatalogEngine catalog;
    private readonly EditorAssetThumbnail thumbnails;
    private readonly CancellationTokenSource lifetime = new();
    private readonly TextBox search = new() { Width = 225, Watermark = Text("Mda.Text.Library.Search") };
    private readonly CheckBox favorites = new() { Content = Text("Mda.Text.Library.Favorites") };
    private readonly ComboBox category = new() { MinWidth = 125 };
    private readonly TextBlock count = new();
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock detail = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBox tags = new() { Watermark = Text("Mda.Text.Library.Tags") };
    private readonly Image preview = new() { Height = 160, Stretch = Stretch.Uniform };
    private readonly ListBox list = new();
    private readonly Button previous, next, use, relocate, undo, star, saveTags;
    private readonly Grid panel;
    private Bitmap? bitmap;
    private EditorLibraryModel? selection;
    private CatalogRelocationCommitResult? relocation;
    private int page;
    private bool refreshing;
    private bool busy;
    private AssetRecord? Selected => list.SelectedItem as AssetRecord;

    internal EditorAssetLibraryWindow(LocalAssetCatalogEngine catalog, EditorAssetThumbnail thumbnails)
    {
        this.catalog = catalog;
        this.thumbnails = thumbnails;
        Title = Text("Mda.Text.Library.Title");
        Width = 880;
        Height = 580;
        MinWidth = 780;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var index = ActionButton(Text("Mda.Text.Library.Index"), ChooseRootAsync);
        var managed = ActionButton(Text("Mda.Text.Library.Managed"), ChooseFileAsync);
        var find = ActionButton(Text("Mda.Text.Library.Find"), () => ReloadAsync(0));
        previous = ActionButton(Text("Mda.Text.Library.Previous"), () => ReloadAsync(page - 1));
        next = ActionButton(Text("Mda.Text.Library.Next"), () => ReloadAsync(page + 1));
        use = ActionButton(Text("Mda.Text.Library.Use"), UseAsync);
        relocate = ActionButton(Text("Mda.Text.Library.Locate"), LocateAsync);
        undo = ActionButton(Text("Mda.Text.Library.Undo"), UndoAsync);
        star = ActionButton(Text("Mda.Text.Library.Star"), StarAsync);
        saveTags = ActionButton(Text("Mda.Text.Library.SaveTags"), SaveTagsAsync);

        category.Items.Add(new ComboBoxItem { Content = Text("Mda.Text.Library.All") });
        foreach (var value in Enum.GetValues<AssetCategory>())
            category.Items.Add(new ComboBoxItem { Content = Text("Mda.Text.Library." + value), Tag = value });
        category.SelectedIndex = 0;
        category.SelectionChanged += (_, _) => Run(() => ReloadAsync(0));

        list.ItemTemplate = new FuncDataTemplate<AssetRecord>((asset, _) => asset is null ? null : new TextBlock
        {
            Text = $"{(asset.IsFavorite ? "★ " : "")}{asset.DisplayName}  ·  {asset.RelativePath}",
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        list.SelectionChanged += (_, _) => { if (!refreshing) Run(InspectAsync); };
        favorites.IsCheckedChanged += (_, _) => Run(() => ReloadAsync(0));
        search.KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter) { e.Handled = true; Run(() => ReloadAsync(0)); }
        };

        panel = new Grid { ColumnDefinitions = new("*,320"), RowDefinitions = new("Auto,*,Auto,Auto"),
            Margin = new Thickness(18), ColumnSpacing = 16, RowSpacing = 12 };
        Add(new StackPanel { Spacing = 8, Children =
            { Row(index, managed), Row(search, find, category, favorites) } }, 0, 0, 2);
        Add(list, 1, 0);
        Add(new ScrollViewer { Content = new StackPanel { Spacing = 10, Children =
            { preview, detail, tags, Row(saveTags, star), Row(relocate, undo) } } }, 1, 1);
        Add(Row(previous, next, count), 2, 0);
        Add(use, 2, 1);
        Add(status, 3, 0, 2);
        Content = panel;
        Opened += (_, _) => Run(() => ReloadAsync(0));
        Closed += (_, _) =>
        {
            lifetime.Cancel();
            ClearPreview();
            lifetime.Dispose();
        };
    }

    private static StackPanel Row(params Control[] controls)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var control in controls) row.Children.Add(control);
        return row;
    }

    private void Add(Control control, int row, int column, int span = 1)
    {
        Grid.SetRow(control, row);
        Grid.SetColumn(control, column);
        Grid.SetColumnSpan(control, span);
        panel.Children.Add(control);
    }

    private Button ActionButton(string label, Func<Task> action)
    {
        var button = new Button { Content = label };
        button.Click += (_, _) => Run(action);
        return button;
    }

    internal Exception? LastError { get; private set; }
    internal Task CurrentOperation { get; private set; } = Task.CompletedTask;

    private void Run(Func<Task> work)
    {
        if (!busy && !lifetime.IsCancellationRequested) CurrentOperation = ExecuteAsync(work);
    }

    private async Task ExecuteAsync(Func<Task> work)
    {
        busy = true;
        LastError = null;
        panel.IsEnabled = false;
        status.Text = Text("Mda.Text.Library.Working");
        try
        {
            await work();
            if (!lifetime.IsCancellationRequested) status.Text = null;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            LastError = error;
            status.Text = error is AssetCatalogIntegrityException ? Text("Mda.Text.Library.Stale") : error.Message;
        }
        finally
        {
            busy = false;
            panel.IsEnabled = true;
            undo.IsEnabled = relocation is not null;
        }
    }

    private async Task<T> ReadAsync<T>(Func<CancellationToken, T> work)
    {
        var token = lifetime.Token;
        var result = await Task.Run(() => work(token), token);
        token.ThrowIfCancellationRequested();
        return result;
    }

    private async Task ReloadAsync(int index, string? selectedId = null)
    {
        var query = new AssetCatalogQuery
        {
            SearchText = search.Text,
            FavoritesOnly = favorites.IsChecked == true,
            Categories = category.SelectedItem is ComboBoxItem { Tag: AssetCategory value } ? [value] : null,
            PageIndex = index
        };
        var result = await ReadAsync(_ => catalog.Query(query));
        if (index > 0 && result.Items.Count == 0)
        {
            await ReloadAsync(0, selectedId);
            return;
        }
        page = index;
        previous.IsEnabled = page > 0;
        next.IsEnabled = page + 1 < result.TotalPages;
        count.Text = Format("Mda.Text.Library.Count", result.TotalCount, page + 1, Math.Max(1, result.TotalPages));
        refreshing = true;
        try
        {
            list.SelectedIndex = -1;
            list.ItemsSource = result.Items;
            list.SelectedItem = result.Items.FirstOrDefault(a => a.AssetId == selectedId) ?? result.Items.FirstOrDefault();
        }
        finally { refreshing = false; }
        await InspectAsync();
    }

    private void ClearPreview()
    {
        preview.Source = null;
        bitmap?.Dispose();
        bitmap = null;
    }

    private async Task InspectAsync()
    {
        ClearPreview();
        selection = null;
        var asset = Selected;
        use.IsEnabled = relocate.IsEnabled = false;
        star.IsEnabled = tags.IsEnabled = saveTags.IsEnabled = asset is not null;
        tags.Text = asset is null ? "" : string.Join(", ", asset.Tags);
        detail.Text = asset?.FullPath ?? Text("Mda.Text.Library.Empty");
        if (asset is null) return;
        star.Content = Text(asset.IsFavorite ? "Mda.Text.Library.Unstar" : "Mda.Text.Library.Star");
        var (verified, check) = await ReadAsync(token => catalog.VerifySelection(asset.AssetId, token));
        if (verified.FullPath != asset.FullPath || !verified.Digest.Matches(asset.Digest))
            throw new InvalidOperationException(Text("Mda.Text.Library.Stale"));
        asset = verified;
        bool missing = check.IsRootOffline || check.PrimaryResult?.State == AssetChangeState.Missing;
        bool healthy = check.IsHealthy && EditorLibraryModel.IsUsable(asset);
        string state = missing ? Text("Mda.Text.Library.Missing") :
            healthy ? Text("Mda.Text.Library.Ready") : Text("Mda.Text.Library.Changed");
        detail.Text = Format("Mda.Text.Library.Details", asset.FullPath, state, asset.Dependencies.Count);
        if (healthy && EditorLibraryModel.RequiresLayout(asset))
            detail.Text += "\n" + Text("Mda.Text.Library.Layout");
        use.IsEnabled = healthy && EditorLibraryModel.IsModel(asset) && !EditorLibraryModel.RequiresLayout(asset);
        relocate.IsEnabled = missing && asset.StorageMode == AssetStorageMode.InPlace;
        if (!healthy) return;
        if (use.IsEnabled) selection = new EditorLibraryModel(catalog, asset);
        var image = await ReadAsync(token => thumbnails.Read(asset, token));
        if (image is not null) preview.Source = bitmap = EditorAssetThumbnail.CreateBitmap(image);
    }

    internal virtual async Task<string?> SelectFolderAsync(string title)
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new() { Title = title, AllowMultiple = false });
        using var folder = folders.FirstOrDefault();
        return folder?.TryGetLocalPath();
    }

    private async Task ChooseRootAsync()
    {
        if (await SelectFolderAsync(Text("Mda.Text.Library.Index")) is not { } path) return;
        await ReadAsync(token =>
        {
            var root = catalog.AddLocalRoot(path, cancellationToken: token);
            return catalog.ScanLocalRoot(root.RootId, forceRehash: true, cancellationToken: token);
        });
        relocation = null;
        await ReloadAsync(0);
    }

    internal virtual async Task<string?> SelectFileAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new() { Title = Text("Mda.Text.Library.Managed"), AllowMultiple = false });
        using var file = files.FirstOrDefault();
        return file?.TryGetLocalPath();
    }

    private async Task ChooseFileAsync()
    {
        if (await SelectFileAsync() is not { } path) return;
        var imported = await ReadAsync(token => catalog.ImportToManagedVault(path, cancellationToken: token));
        relocation = null;
        await ReloadAsync(0, imported.Asset.AssetId);
    }

    private async Task SaveTagsAsync()
    {
        if (Selected is not { } asset) return;
        var values = (tags.Text ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        await ReadAsync(token => catalog.UpdateAssetTags(asset.AssetId, values, token));
        relocation = null;
        await ReloadAsync(page, asset.AssetId);
    }

    private async Task StarAsync()
    {
        if (Selected is not { } asset) return;
        await ReadAsync(token => catalog.SetFavorite(asset.AssetId, !asset.IsFavorite, token));
        relocation = null;
        await ReloadAsync(page, asset.AssetId);
    }

    private async Task UseAsync()
    {
        if (selection is not { } model || model.Asset.AssetId != Selected?.AssetId) return;
        await ReadAsync(token => { model.Verify(token); return model; });
        Close(model);
    }

    private async Task LocateAsync()
    {
        if (Selected is not { } asset || await SelectFolderAsync(Text("Mda.Text.Library.Locate")) is not { } folder) return;
        var plan = await ReadAsync(token => catalog.PlanAssetRelocation([asset.AssetId],
            new AssetRelocationScanOptions { SearchRoots = [folder] }, token));
        var original = plan.Plan.OriginalManifest.Bindings.Single();
        if (asset.FullPath != original.SourcePath || !asset.Digest.Matches(original.ExpectedFingerprint))
            throw new InvalidOperationException(Text("Mda.Text.Library.Stale"));
        var entry = plan.Plan.Entries.Single();
        if (entry.Status != AssetRelocationEntryStatus.Proposed || entry.ProposedPath is not { } path)
            throw new InvalidOperationException(Text("Mda.Text.Library.NoMatch"));
        if (!await ConfirmAsync(asset.FullPath, path)) return;
        var decision = AssetRelocationConfirmation.ConfirmProposed(plan.Plan, [plan.StableIdsByAssetId[asset.AssetId]]);
        var result = await ReadAsync(token => catalog.CommitAssetRelocation(plan, decision, cancellationToken: token));
        if (!result.CommitResult.Committed)
            throw new InvalidOperationException(Text("Mda.Text.Library.Stale"));
        relocation = result;
        await ReloadAsync(page, asset.AssetId);
    }

    internal virtual Task<bool> ConfirmAsync(string source, string target) =>
        EditorDialogs.ConfirmAsync(this, Text("Mda.Text.Library.Locate"), Format("Mda.Text.Library.Confirm", source, target));

    private async Task UndoAsync()
    {
        if (relocation is not { } last) return;
        await ReadAsync(token => catalog.UndoAssetRelocation(last, token));
        relocation = null;
        await ReloadAsync(page);
    }
}
