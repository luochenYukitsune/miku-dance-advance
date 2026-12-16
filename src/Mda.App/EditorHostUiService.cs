// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Mda.App.Controls;
using Yukiori.Plugins;
using Yukiori.Plugins.Contracts;

namespace Mda.App;

/// <summary>
/// Live Avalonia implementation of <see cref="IEditorUiService"/> (<see cref="PluginCapabilities.EditorUi"/>).
/// Every method marshals onto <see cref="Dispatcher.UIThread"/> so background plugin commands and async
/// callbacks can safely present forms, pickers, cancellable progress, and status notifications.
/// </summary>
internal sealed class EditorHostUiService : IEditorUiService
{
    private readonly Window owner;
    private readonly Func<EditorShellViewModel?> shellProvider;
    private readonly PluginServiceScope? scope;
    private readonly Func<CancellationToken>? unloadTokenProvider;

    internal EditorHostUiService(Window owner, EditorShellViewModel? shell, PluginServiceScope? scope = null, Func<CancellationToken>? unloadTokenProvider = null)
        : this(owner, () => shell, scope, unloadTokenProvider)
    {
    }

    internal EditorHostUiService(Window owner, Func<EditorShellViewModel?> shellProvider, PluginServiceScope? scope = null, Func<CancellationToken>? unloadTokenProvider = null)
    {
        this.owner = owner ?? throw new ArgumentNullException(nameof(owner));
        this.shellProvider = shellProvider ?? throw new ArgumentNullException(nameof(shellProvider));
        this.scope = scope;
        this.unloadTokenProvider = unloadTokenProvider;
    }

    private CancellationToken ResolveUnloadToken()
        => unloadTokenProvider?.Invoke() ?? CancellationToken.None;

    private async Task<T> RunWithUnloadTokenAsync<T>(
        CancellationToken callerToken,
        Func<CancellationToken, Task<T>> action)
    {
        var unloadToken = ResolveUnloadToken();
        if (!unloadToken.CanBeCanceled)
        {
            callerToken.ThrowIfCancellationRequested();
            return await action(callerToken);
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken, unloadToken);
        linkedCts.Token.ThrowIfCancellationRequested();
        return await action(linkedCts.Token);
    }

    public Task<PluginFormResult?> ShowFormAsync(PluginFormRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<PluginFormResult?>(cancellationToken);
        return RunWithUnloadTokenAsync(cancellationToken, token => OnUiThreadAsync(() => ShowFormOnUiAsync(request, token)));
    }

    public Task<IReadOnlyList<string>?> PickOpenFilesAsync(PluginFilePickerOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<IReadOnlyList<string>?>(cancellationToken);
        return RunWithUnloadTokenAsync(cancellationToken, token => OnUiThreadAsync(() => PickOpenFilesOnUiAsync(options, token)));
    }

    public Task<string?> PickSaveFileAsync(PluginSaveFilePickerOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<string?>(cancellationToken);
        return RunWithUnloadTokenAsync(cancellationToken, token => OnUiThreadAsync(() => PickSaveFileOnUiAsync(options, token)));
    }

    public Task<string?> PickFolderAsync(PluginFolderPickerOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<string?>(cancellationToken);
        return RunWithUnloadTokenAsync(cancellationToken, token => OnUiThreadAsync(() => PickFolderOnUiAsync(options, token)));
    }

    public Task<T> RunWithProgressAsync<T>(
        LocalizedText title,
        Func<IPluginProgressReporter, CancellationToken, Task<T>> work,
        bool isCancellable = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(work);
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<T>(cancellationToken);
        return RunWithUnloadTokenAsync(cancellationToken, token => RunWithProgressCoreAsync(title, work, isCancellable, token));
    }

    public void NotifyStatus(LocalizedText message, PluginNotificationSeverity severity = PluginNotificationSeverity.Info)
    {
        ArgumentNullException.ThrowIfNull(message);
        void Apply()
        {
            string resolved = message.Resolve(EditorLocalization.CurrentLanguage);
            if (shellProvider() is { } shell)
                shell.SetPluginStatus(resolved, severity);
        }

        if (Dispatcher.UIThread.CheckAccess())
            Apply();
        else
            Dispatcher.UIThread.Post(Apply);
    }

    private async Task<PluginFormResult?> ShowFormOnUiAsync(PluginFormRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var shell = shellProvider();
        var workspace = shell?.Workspace;
        string lang = EditorLocalization.CurrentLanguage;

        var dialog = new Window
        {
            Name = "PluginFormDialog",
            Title = request.Title.Resolve(lang),
            Width = 480,
            MinWidth = 360,
            MaxHeight = 680,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            FontFamily = owner.FontFamily,
            FontSize = 14,
            UseLayoutRounding = true
        };
        EditorDialogTheme.Apply(dialog, owner);

        var heading = new TextBlock
        {
            Text = request.Title.Resolve(lang),
            FontSize = 18,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        var desc = new TextBlock
        {
            Text = request.Description?.Resolve(lang) ?? "",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = request.Description is not null
        };
        desc.Bind(TextBlock.ForegroundProperty, dialog.GetResourceObservable("EditorMuted"));

        var formBody = EditorPluginUiRenderer.BuildForm(request.Fields ?? [], workspace, out var values, null, lang);
        var scroller = new ScrollViewer
        {
            MaxHeight = 440,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = formBody
        };

        var validationText = new TextBlock
        {
            Name = "PluginFormValidationMessage",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false
        };
        validationText.Bind(TextBlock.ForegroundProperty, dialog.GetResourceObservable("MdaDanger"));

        string ResolveConfirm(string l)
            => request.ConfirmLabel?.Resolve(l) is { Length: > 0 } c ? c : EditorLocalization.Text("Mda.Text.Plugins.Form.Confirm");
        string ResolveCancel(string l)
            => request.CancelLabel?.Resolve(l) is { Length: > 0 } c ? c : EditorLocalization.Text("Mda.Text.Plugins.Form.Cancel");

        var cancelButton = new Button
        {
            Name = "PluginFormCancelButton",
            Content = ResolveCancel(lang),
            MinWidth = 80,
            IsCancel = true
        };
        var confirmButton = new Button
        {
            Name = "PluginFormConfirmButton",
            Content = ResolveConfirm(lang),
            MinWidth = 80,
            IsDefault = true
        };
        confirmButton.Classes.Add("primary");

        PluginFormResult? result = null;
        bool cancelledByToken = false;
        bool dialogClosed = false;
        dialog.Closed += (_, _) => dialogClosed = true;

        confirmButton.Click += (_, _) =>
        {
            if (EditorNumericUpDown.HasInvalidInputs(dialog))
            {
                validationText.Text = EditorLocalization.Text("Mda.Text.Plugins.Form.InvalidInput");
                validationText.IsVisible = true;
                return;
            }
            validationText.IsVisible = false;
            result = new PluginFormResult(true, SnapshotValues(values));
            dialog.Close(result);
        };
        cancelButton.Click += (_, _) =>
        {
            result = new PluginFormResult(false, SnapshotValues(values));
            dialog.Close(result);
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Children = { cancelButton, confirmButton }
        };

        var root = new StackPanel
        {
            Margin = new Thickness(20, 16),
            Spacing = 12,
            Children = { heading, desc, scroller, validationText, buttons }
        };
        dialog.Content = root;

        void OnOwnerThemeChanged(object? s, EventArgs e)
            => dialog.RequestedThemeVariant = owner.ActualThemeVariant;
        owner.ActualThemeVariantChanged += OnOwnerThemeChanged;

        EditorLocalization.Observe(dialog, static d => { }); // Keep subscription anchored while alive.
        void RefreshLanguage(object? s, EventArgs e)
        {
            if (Dispatcher.UIThread.CheckAccess())
                dSet(EditorLocalization.CurrentLanguage);
            else
                Dispatcher.UIThread.Post(() => dSet(EditorLocalization.CurrentLanguage));
        }
        void dSet(string l)
        {
            dialog.Title = request.Title.Resolve(l);
            heading.Text = request.Title.Resolve(l);
            if (request.Description is { } d) desc.Text = d.Resolve(l);
            confirmButton.Content = ResolveConfirm(l);
            cancelButton.Content = ResolveCancel(l);
            if (validationText.IsVisible)
                validationText.Text = EditorLocalization.Text("Mda.Text.Plugins.Form.InvalidInput");
        }
        EditorLocalization.Changed += RefreshLanguage;

        using var tokenReg = cancellationToken.Register(() => Dispatcher.UIThread.Post(() =>
        {
            cancelledByToken = true;
            if (!dialogClosed)
                dialog.Close(null);
        }));

        try
        {
            if (cancellationToken.IsCancellationRequested)
            {
                cancelledByToken = true;
                throw new OperationCanceledException(cancellationToken);
            }
            if (owner.IsVisible)
                await dialog.ShowDialog<PluginFormResult?>(owner);
            else
            {
                var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                dialog.Closed += (_, _) => closed.TrySetResult();
                dialog.Show();
                await closed.Task;
            }
        }
        finally
        {
            owner.ActualThemeVariantChanged -= OnOwnerThemeChanged;
            EditorLocalization.Changed -= RefreshLanguage;
        }

        if (cancelledByToken || cancellationToken.IsCancellationRequested)
            throw new OperationCanceledException(cancellationToken);

        return result ?? new PluginFormResult(false, SnapshotValues(values));
    }

    private async Task<IReadOnlyList<string>?> PickOpenFilesOnUiAsync(PluginFilePickerOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var provider = owner.StorageProvider;
        if (!provider.CanOpen)
            return null;

        string lang = EditorLocalization.CurrentLanguage;
        var suggestedStart = await TryResolveFolderAsync(provider, options.SuggestedStartDirectory);
        var pickerOptions = new FilePickerOpenOptions
        {
            Title = options.Title?.Resolve(lang) ?? EditorLocalization.Text("Mda.Text.Plugins.Picker.OpenTitle"),
            AllowMultiple = options.AllowMultiple,
            SuggestedStartLocation = suggestedStart,
            FileTypeFilter = BuildFilters(options.Filters, lang)
        };
        var files = await provider.OpenFilePickerAsync(pickerOptions);
        if (files.Count == 0)
            return null;
        try
        {
            var paths = files.Select(static f => f.TryGetLocalPath()).Where(static p => !string.IsNullOrWhiteSpace(p)).Cast<string>().ToArray();
            return paths.Length == 0 ? null : paths;
        }
        finally
        {
            foreach (var f in files)
                f.Dispose();
        }
    }

    private async Task<string?> PickSaveFileOnUiAsync(PluginSaveFilePickerOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var provider = owner.StorageProvider;
        if (!provider.CanSave)
            return null;

        string lang = EditorLocalization.CurrentLanguage;
        var suggestedStart = await TryResolveFolderAsync(provider, options.SuggestedStartDirectory);
        var pickerOptions = new FilePickerSaveOptions
        {
            Title = options.Title?.Resolve(lang) ?? EditorLocalization.Text("Mda.Text.Plugins.Picker.SaveTitle"),
            SuggestedFileName = options.SuggestedFileName,
            DefaultExtension = options.DefaultExtension?.TrimStart('.'),
            ShowOverwritePrompt = true,
            SuggestedStartLocation = suggestedStart,
            FileTypeChoices = BuildFilters(options.Filters, lang)
        };
        using var file = await provider.SaveFilePickerAsync(pickerOptions);
        return file?.TryGetLocalPath();
    }

    private async Task<string?> PickFolderOnUiAsync(PluginFolderPickerOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var provider = owner.StorageProvider;
        if (!provider.CanPickFolder)
            return null;

        string lang = EditorLocalization.CurrentLanguage;
        var suggestedStart = await TryResolveFolderAsync(provider, options.SuggestedStartDirectory);
        var folders = await provider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = options.Title?.Resolve(lang) ?? EditorLocalization.Text("Mda.Text.Plugins.Picker.FolderTitle"),
            AllowMultiple = false,
            SuggestedStartLocation = suggestedStart
        });
        if (folders.Count == 0)
            return null;
        try
        {
            return folders[0].TryGetLocalPath();
        }
        finally
        {
            foreach (var folder in folders)
                folder.Dispose();
        }
    }

    private async Task<T> RunWithProgressCoreAsync<T>(
        LocalizedText title,
        Func<IPluginProgressReporter, CancellationToken, Task<T>> work,
        bool isCancellable,
        CancellationToken cancellationToken)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var shell = shellProvider();

        ProgressWindowHandle? handle = await OnUiThreadAsync(() =>
        {
            string lang = EditorLocalization.CurrentLanguage;
            var dialog = new Window
            {
                Name = "PluginProgressDialog",
                Title = title.Resolve(lang),
                Width = 420,
                SizeToContent = SizeToContent.Height,
                CanResize = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ShowInTaskbar = false,
                FontFamily = owner.FontFamily,
                FontSize = 14,
                UseLayoutRounding = true
            };
            EditorDialogTheme.Apply(dialog, owner);

            var titleBlock = new TextBlock
            {
                Text = title.Resolve(lang),
                FontSize = 15,
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap
            };
            var statusBlock = new TextBlock
            {
                Name = "PluginProgressStatus",
                Text = EditorLocalization.Text("Mda.Text.Plugins.Working"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            };
            statusBlock.Bind(TextBlock.ForegroundProperty, dialog.GetResourceObservable("EditorMuted"));

            var bar = new ProgressBar
            {
                Name = "PluginProgressBar",
                Minimum = 0,
                Maximum = 100,
                Height = 8,
                IsIndeterminate = true
            };

            var cancelButton = new Button
            {
                Name = "PluginProgressCancelButton",
                Content = EditorLocalization.Text("Mda.Text.Plugins.Form.Cancel"),
                MinWidth = 80,
                IsEnabled = isCancellable,
                IsVisible = isCancellable,
                HorizontalAlignment = HorizontalAlignment.Right
            };

            bool allowClose = false;
            bool isCancelling = false;
            LocalizedText? lastStatusMessage = null;
            void TriggerCancel()
            {
                if (!isCancellable || linkedCts.IsCancellationRequested) return;
                isCancelling = true;
                cancelButton.IsEnabled = false;
                statusBlock.Text = EditorLocalization.Text("Mda.Text.Plugins.ProgressCancelling");
                linkedCts.Cancel();
            }
            cancelButton.Click += (_, _) => TriggerCancel();
            dialog.Closing += (_, args) =>
            {
                if (!allowClose)
                {
                    args.Cancel = true;
                    TriggerCancel();
                }
            };

            dialog.Content = new StackPanel
            {
                Margin = new Thickness(20, 16),
                Spacing = 12,
                Children = { titleBlock, statusBlock, bar, cancelButton }
            };

            void OnThemeChanged(object? s, EventArgs e)
                => dialog.RequestedThemeVariant = owner.ActualThemeVariant;
            owner.ActualThemeVariantChanged += OnThemeChanged;

            void ApplyProgressLanguage(string l)
            {
                dialog.Title = title.Resolve(l);
                titleBlock.Text = title.Resolve(l);
                cancelButton.Content = EditorLocalization.Text("Mda.Text.Plugins.Form.Cancel");
                if (isCancelling)
                    statusBlock.Text = EditorLocalization.Text("Mda.Text.Plugins.ProgressCancelling");
                else if (lastStatusMessage is not null)
                    statusBlock.Text = lastStatusMessage.Resolve(l);
                else
                    statusBlock.Text = EditorLocalization.Text("Mda.Text.Plugins.Working");
            }
            void OnProgressLanguageChanged(object? s, EventArgs e)
            {
                if (Dispatcher.UIThread.CheckAccess())
                    ApplyProgressLanguage(EditorLocalization.CurrentLanguage);
                else
                    Dispatcher.UIThread.Post(() => ApplyProgressLanguage(EditorLocalization.CurrentLanguage));
            }
            EditorLocalization.Changed += OnProgressLanguageChanged;

            if (owner.IsVisible)
                dialog.Show(owner);
            else
                dialog.Show();

            return Task.FromResult(new ProgressWindowHandle(
                dialog,
                bar,
                statusBlock,
                msg => lastStatusMessage = msg,
                () =>
                {
                    allowClose = true;
                    owner.ActualThemeVariantChanged -= OnThemeChanged;
                    EditorLocalization.Changed -= OnProgressLanguageChanged;
                    dialog.Close();
                }));
        });

        var reporter = new UiProgressReporter(handle, shell);
        try
        {
            return await Task.Run(() => work(reporter, linkedCts.Token), linkedCts.Token).ConfigureAwait(false);
        }
        finally
        {
            await OnUiThreadAsync(() =>
            {
                handle.Close();
                return Task.FromResult(true);
            });
        }
    }

    private static async Task<IStorageFolder?> TryResolveFolderAsync(IStorageProvider provider, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try { return await provider.TryGetFolderFromPathAsync(Path.GetFullPath(path)); }
        catch { return null; }
    }

    private static IReadOnlyList<FilePickerFileType>? BuildFilters(IReadOnlyList<PluginFileFilter>? filters, string lang)
    {
        if (filters is null || filters.Count == 0)
            return null;
        var list = new List<FilePickerFileType>(filters.Count);
        foreach (var filter in filters)
        {
            if (filter is null || filter.Extensions.Count == 0) continue;
            var patterns = filter.Extensions
                .Where(static e => !string.IsNullOrWhiteSpace(e))
                .Select(static e => e.StartsWith("*.", StringComparison.Ordinal)
                    ? e
                    : e.StartsWith('.') ? "*" + e : "*." + e)
                .ToArray();
            if (patterns.Length == 0) continue;
            list.Add(new FilePickerFileType(filter.Name.Resolve(lang)) { Patterns = patterns });
        }
        return list.Count == 0 ? null : list;
    }

    private static IReadOnlyDictionary<string, object?> SnapshotValues(Dictionary<string, object?> values)
        => new ReadOnlyDictionary<string, object?>(new Dictionary<string, object?>(values, StringComparer.Ordinal));

    private static Task<T> OnUiThreadAsync<T>(Func<Task<T>> action)
    {
        if (Dispatcher.UIThread.CheckAccess())
            return action();
        return Dispatcher.UIThread.InvokeAsync(action);
    }

    private sealed class ProgressWindowHandle(
        Window window,
        ProgressBar bar,
        TextBlock statusBlock,
        Action<LocalizedText> setLastStatusMessage,
        Action closeAction)
    {
        public Window Window { get; } = window;
        public ProgressBar Bar { get; } = bar;
        public TextBlock StatusBlock { get; } = statusBlock;
        public void SetLastStatusMessage(LocalizedText message) => setLastStatusMessage(message);
        public void Close() => closeAction();
    }

    private sealed class UiProgressReporter(ProgressWindowHandle handle, EditorShellViewModel? shell) : IPluginProgressReporter
    {
        public void Report(double? progress, LocalizedText? statusMessage = null)
        {
            void Apply()
            {
                if (progress is double value && double.IsFinite(value))
                {
                    handle.Bar.IsIndeterminate = false;
                    handle.Bar.Value = Math.Clamp(value, 0d, 1d) * 100.0;
                }
                else
                {
                    handle.Bar.IsIndeterminate = true;
                }

                if (statusMessage is not null)
                {
                    handle.SetLastStatusMessage(statusMessage);
                    string text = statusMessage.Resolve(EditorLocalization.CurrentLanguage);
                    handle.StatusBlock.Text = text;
                    if (shell is not null)
                        shell.OperationStatus = text;
                }
            }

            if (Dispatcher.UIThread.CheckAccess())
                Apply();
            else
                Dispatcher.UIThread.Post(Apply);
        }
    }
}
