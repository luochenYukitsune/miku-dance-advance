// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Yukiori.Plugins.Contracts;

namespace Mda.App;

public partial class EditorWindow
{
    private void RefreshPluginInterchangeMenus()
    {
        var importItem = this.FindControl<MenuItem>("PluginImportMenuItem");
        var exportItem = this.FindControl<MenuItem>("PluginExportMenuItem");
        var separator = this.FindControl<Separator>("PluginInterchangeSeparator");
        if (importItem is null || exportItem is null || separator is null)
            return;

        if (Plugins is not { } service)
        {
            importItem.Items.Clear();
            exportItem.Items.Clear();
            importItem.IsVisible = false;
            exportItem.IsVisible = false;
            separator.IsVisible = false;
            return;
        }

        string lang = EditorLocalization.CurrentLanguage;

        importItem.Items.Clear();
        foreach (var ext in service.Importers)
        {
            var importer = ext.Value;
            string exts = importer.FileExtensions.Count > 0 ? $" ({string.Join(", ", importer.FileExtensions)})" : "";
            var menu = new MenuItem
            {
                Header = importer.DisplayName.Resolve(lang) + exts,
                Tag = ext
            };
            menu.Click += async (_, _) => await RunPluginImportAsync(importer);
            importItem.Items.Add(menu);
        }
        importItem.IsVisible = importItem.Items.Count > 0;

        exportItem.Items.Clear();
        foreach (var ext in service.Exporters)
        {
            var exporter = ext.Value;
            string exts = exporter.FileExtensions.Count > 0 ? $" ({string.Join(", ", exporter.FileExtensions)})" : "";
            var menu = new MenuItem
            {
                Header = exporter.DisplayName.Resolve(lang) + exts,
                Tag = ext
            };
            menu.Click += async (_, _) => await RunPluginExportAsync(exporter);
            exportItem.Items.Add(menu);
        }
        exportItem.IsVisible = exportItem.Items.Count > 0;

        separator.IsVisible = importItem.IsVisible || exportItem.IsVisible;
    }

    private async Task RunPluginImportAsync(IPluginAssetImporter importer)
    {
        if (_shell is not { IsBusy: false } shell)
            return;
        shell.StopPlayback();
        try
        {
            StyleMaterialBindingData? optionsData = null;
            if (importer.Options is { Count: > 0 } optionDefs)
            {
                var ui = new EditorHostUiService(this, shell);
                var fields = EditorPluginUiRenderer.ToPluginUiNodes(optionDefs, null, shell.Workspace);
                var form = await ui.ShowFormAsync(new PluginFormRequest(importer.DisplayName, fields));
                if (form is not { Confirmed: true })
                    return;
                optionsData = EditorPluginUiRenderer.BuildBindingDataFromValues(
                    importer.ImporterId, "options", optionDefs, form.Values);
            }

            if (!StorageProvider.CanOpen)
                return;
            var patterns = NormalizePluginFileExtensions(importer.FileExtensions);
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = importer.DisplayName.Resolve(EditorLocalization.CurrentLanguage),
                AllowMultiple = false,
                FileTypeFilter = patterns.Length > 0
                    ? [new FilePickerFileType(importer.DisplayName.Resolve(EditorLocalization.CurrentLanguage)) { Patterns = patterns }]
                    : null
            });
            string? sourcePath = null;
            try { sourcePath = files.FirstOrDefault()?.TryGetLocalPath(); }
            finally
            {
                foreach (var f in files)
                    f.Dispose();
            }
            if (string.IsNullOrWhiteSpace(sourcePath))
                return;

            await ExecuteAsync(EditorLocalization.Text("Mda.Text.Plugins.Working"), async token =>
            {
                var committed = await EditorPluginInterchangeService.ImportWithPluginAsync(
                    shell.Workspace,
                    importer,
                    sourcePath,
                    options: optionsData,
                    targetObjectId: shell.Browser.SelectedModel?.ObjectId,
                    targetPoseFrame: (uint)Math.Max(0, shell.CurrentFrame),
                    cancellationToken: token);
                shell.OperationStatus = EditorLocalization.Format(
                    "Mda.Text.Plugins.Io.ImportCompleted",
                    committed.AssetName ?? Path.GetFileName(sourcePath));
            });
        }
        catch (Exception error)
        {
            await ShowErrorAsync(error);
        }
    }

    private async Task RunPluginExportAsync(IPluginAssetExporter exporter)
    {
        if (_shell is not { IsBusy: false } shell)
            return;
        shell.StopPlayback();
        try
        {
            StyleMaterialBindingData? optionsData = null;
            if (exporter.Options is { Count: > 0 } optionDefs)
            {
                var ui = new EditorHostUiService(this, shell);
                var fields = EditorPluginUiRenderer.ToPluginUiNodes(optionDefs, null, shell.Workspace);
                var form = await ui.ShowFormAsync(new PluginFormRequest(exporter.DisplayName, fields));
                if (form is not { Confirmed: true })
                    return;
                optionsData = EditorPluginUiRenderer.BuildBindingDataFromValues(
                    exporter.ExporterId, "options", optionDefs, form.Values);
            }

            if (!StorageProvider.CanSave)
                return;
            var patterns = NormalizePluginFileExtensions(exporter.FileExtensions);
            string? defaultExt = exporter.FileExtensions.FirstOrDefault()?.TrimStart('.');
            using var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = exporter.DisplayName.Resolve(EditorLocalization.CurrentLanguage),
                DefaultExtension = string.IsNullOrWhiteSpace(defaultExt) ? null : defaultExt,
                ShowOverwritePrompt = true,
                FileTypeChoices = patterns.Length > 0
                    ? [new FilePickerFileType(exporter.DisplayName.Resolve(EditorLocalization.CurrentLanguage)) { Patterns = patterns }]
                    : null
            });
            string? destPath = file?.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(destPath))
                return;

            await ExecuteAsync(EditorLocalization.Text("Mda.Text.Plugins.Working"), async token =>
            {
                await EditorPluginInterchangeService.ExportWithPluginAsync(
                    shell.Workspace,
                    exporter,
                    destPath,
                    actorObjectId: shell.Browser.SelectedModel?.ObjectId,
                    options: optionsData,
                    cancellationToken: token);
                shell.OperationStatus = EditorLocalization.Format(
                    "Mda.Text.Plugins.Io.ExportCompleted",
                    Path.GetFileName(destPath));
            });
        }
        catch (Exception error)
        {
            await ShowErrorAsync(error);
        }
    }

    private static string[] NormalizePluginFileExtensions(IReadOnlyList<string>? extensions)
    {
        if (extensions is null || extensions.Count == 0)
            return [];
        return extensions
            .Where(static e => !string.IsNullOrWhiteSpace(e))
            .Select(static e => e.StartsWith("*.", StringComparison.Ordinal)
                ? e
                : e.StartsWith('.') ? "*" + e : "*." + e)
            .ToArray();
    }
}
