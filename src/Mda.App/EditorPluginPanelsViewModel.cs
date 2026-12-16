// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Threading;
using Yukiori.Plugins.Contracts;

namespace Mda.App;

/// <summary>Represents one live declarative <see cref="IPluginPanelDefinition"/> entry.</summary>
public sealed class EditorPluginPanelEntry : INotifyPropertyChanged
{
    private string title = "";
    private string description = "";
    private bool isPoppedOut;

    internal EditorPluginPanelEntry(
        string pluginId,
        string registrationId,
        IPluginPanelDefinition definition)
    {
        PluginId = pluginId;
        RegistrationId = registrationId;
        Definition = definition;
        Key = $"{pluginId}::{registrationId}::{definition.PanelId}";
        RefreshLocalization();
    }

    public string Key { get; }
    public string PluginId { get; }
    public string RegistrationId { get; }
    public IPluginPanelDefinition Definition { get; }
    public string PanelId => Definition.PanelId;
    public int PreferredOrder => Definition.PreferredOrder;
    public bool CanPopOut => Definition.CanPopOut;

    public string Title
    {
        get => title;
        private set
        {
            if (string.Equals(title, value, StringComparison.Ordinal)) return;
            title = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Title)));
        }
    }

    public string Description
    {
        get => description;
        private set
        {
            if (string.Equals(description, value, StringComparison.Ordinal)) return;
            description = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Description)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasDescription)));
        }
    }

    public bool HasDescription => !string.IsNullOrWhiteSpace(Description);

    public bool IsPoppedOut
    {
        get => isPoppedOut;
        internal set
        {
            if (isPoppedOut == value) return;
            isPoppedOut = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPoppedOut)));
        }
    }

    internal EditorPluginToolWindow? FloatingWindow { get; set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    internal void RefreshLocalization()
    {
        string lang = EditorLocalization.CurrentLanguage;
        string? resolvedTitle = Definition.Title?.Resolve(lang);
        Title = string.IsNullOrWhiteSpace(resolvedTitle) ? Definition.PanelId : resolvedTitle;
        Description = Definition.Description?.Resolve(lang) ?? "";
    }

    public override string ToString() => Title;
}

/// <summary>Coordinates dual-mode plugin tool panels (right-rail docked tab + floating non-modal windows).</summary>
public sealed class EditorPluginPanelsViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly List<EditorPluginPanelEntry> allPanels = [];
    private readonly ObservableCollection<EditorPluginPanelEntry> dockedPanels = [];
    private EditorPluginService? pluginService;
    private EditorShellViewModel? shell;
    private EditorPluginPanelEntry? selectedDockedPanel;
    private bool disposed;

    public EditorPluginPanelsViewModel()
        => EditorLocalization.Observe(this, static vm => vm.RefreshLocalization());

    public event PropertyChangedEventHandler? PropertyChanged;
    internal event EventHandler? ActiveDockedPanelContentInvalidated;

    public ObservableCollection<EditorPluginPanelEntry> DockedPanels => dockedPanels;
    public bool HasDockedPluginPanels => dockedPanels.Count > 0;
    public bool HasMultipleDockedPanels => dockedPanels.Count > 1;
    public bool CanPopOutSelected => selectedDockedPanel?.CanPopOut == true;
    public bool HasSelectedDescription => selectedDockedPanel?.HasDescription == true;
    public string SelectedPanelDescription => selectedDockedPanel?.Description ?? "";
    internal IReadOnlyList<EditorPluginPanelEntry> AllPanels => allPanels;

    public EditorPluginPanelEntry? SelectedDockedPanel
    {
        get => selectedDockedPanel;
        set
        {
            if (ReferenceEquals(selectedDockedPanel, value)) return;
            if (selectedDockedPanel is not null)
                selectedDockedPanel.Definition.StateChanged -= OnSelectedPanelStateChanged;
            selectedDockedPanel = value;
            if (selectedDockedPanel is not null)
                selectedDockedPanel.Definition.StateChanged += OnSelectedPanelStateChanged;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanPopOutSelected));
            OnPropertyChanged(nameof(HasSelectedDescription));
            OnPropertyChanged(nameof(SelectedPanelDescription));
            ActiveDockedPanelContentInvalidated?.Invoke(this, EventArgs.Empty);
        }
    }

    internal void AttachShell(EditorShellViewModel? owner) => shell = owner;

    internal void SyncWithPluginService(EditorPluginService? service)
    {
        pluginService = service;
        var discovered = new List<(string PluginId, string RegId, IPluginPanelDefinition Def)>();
        if (service is not null)
        {
            foreach (var ext in service.PanelProviders)
            {
                IReadOnlyList<IPluginPanelDefinition>? panels;
                try { panels = ext.Value.GetPanels(); }
                catch { continue; }
                if (panels is null) continue;
                foreach (var def in panels)
                {
                    if (def is not null && !string.IsNullOrWhiteSpace(def.PanelId))
                        discovered.Add((ext.PluginId, ext.RegistrationId, def));
                }
            }
        }

        var existingByKey = allPanels.ToDictionary(static p => p.Key, StringComparer.Ordinal);
        var nextKeys = new HashSet<string>(StringComparer.Ordinal);
        var nextAll = new List<EditorPluginPanelEntry>(discovered.Count);

        foreach (var (pluginId, regId, def) in discovered)
        {
            string key = $"{pluginId}::{regId}::{def.PanelId}";
            if (!nextKeys.Add(key))
                continue;
            if (existingByKey.TryGetValue(key, out var existing) && ReferenceEquals(existing.Definition, def))
            {
                existing.RefreshLocalization();
                nextAll.Add(existing);
            }
            else
            {
                nextAll.Add(new EditorPluginPanelEntry(pluginId, regId, def));
            }
        }

        // Close any floating windows whose panels were unloaded or disabled.
        foreach (var old in allPanels)
        {
            if (nextKeys.Contains(old.Key) && nextAll.Any(n => ReferenceEquals(n, old)))
                continue;
            if (old.FloatingWindow is { } win)
            {
                old.FloatingWindow = null;
                win.CloseFromHost();
            }
        }

        allPanels.Clear();
        allPanels.AddRange(nextAll
            .OrderBy(static p => p.PreferredOrder)
            .ThenBy(static p => p.PluginId, StringComparer.Ordinal)
            .ThenBy(static p => p.PanelId, StringComparer.Ordinal));

        RebuildDockedList(preferredKey: selectedDockedPanel?.Key);
    }

    internal EditorPluginToolWindow? PopOut(EditorPluginPanelEntry entry, Window owner)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(owner);
        if (!entry.CanPopOut || !allPanels.Contains(entry))
            return null;

        if (entry.FloatingWindow is { } existing)
        {
            if (existing.IsVisible)
                existing.Activate();
            return existing;
        }

        entry.IsPoppedOut = true;
        RebuildDockedList(preferredKey: selectedDockedPanel?.Key);

        var toolWindow = new EditorPluginToolWindow(entry, this, owner, () => shell, () => pluginService);
        entry.FloatingWindow = toolWindow;
        if (owner.IsVisible)
            toolWindow.Show(owner);
        else
            toolWindow.Show();
        return toolWindow;
    }

    internal void Redock(EditorPluginPanelEntry entry, bool selectPluginsTab = true)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.FloatingWindow is { } win)
        {
            entry.FloatingWindow = null;
            win.CloseFromHost();
        }
        if (!allPanels.Contains(entry))
            return;
        entry.IsPoppedOut = false;
        RebuildDockedList(preferredKey: entry.Key);
        if (selectPluginsTab && HasDockedPluginPanels)
            shell?.ShowInspectorPage(EditorInspectorPage.Plugins);
    }

    internal void OnFloatingWindowClosed(EditorPluginPanelEntry entry)
    {
        entry.FloatingWindow = null;
        if (disposed || !allPanels.Contains(entry))
            return;
        if (entry.IsPoppedOut)
        {
            entry.IsPoppedOut = false;
            RebuildDockedList(preferredKey: entry.Key);
        }
    }

    internal void CloseAllFloatingWindows()
    {
        foreach (var entry in allPanels)
        {
            if (entry.FloatingWindow is { } win)
            {
                entry.FloatingWindow = null;
                win.CloseFromHost();
            }
        }
    }

    internal PluginPanelContext BuildPanelContext(string pluginId)
    {
        var selection = shell?.Workspace.CaptureSelectionSummary() ?? WorkspaceSelectionSummary.Empty;
        var ui = pluginService?.CreateUiServiceForPlugin(pluginId);
        return new PluginPanelContext(EditorLocalization.CurrentLanguage, selection, ui);
    }

    private void RebuildDockedList(string? preferredKey)
    {
        var desired = allPanels.Where(static p => !p.IsPoppedOut).ToArray();
        dockedPanels.Clear();
        foreach (var entry in desired)
            dockedPanels.Add(entry);

        var nextSelected = (!string.IsNullOrEmpty(preferredKey)
                ? dockedPanels.FirstOrDefault(p => string.Equals(p.Key, preferredKey, StringComparison.Ordinal))
                : null)
            ?? dockedPanels.FirstOrDefault();

        if (ReferenceEquals(selectedDockedPanel, nextSelected))
            ActiveDockedPanelContentInvalidated?.Invoke(this, EventArgs.Empty);
        else
            SelectedDockedPanel = nextSelected;

        OnPropertyChanged(nameof(HasDockedPluginPanels));
        OnPropertyChanged(nameof(HasMultipleDockedPanels));
        OnPropertyChanged(nameof(CanPopOutSelected));
        OnPropertyChanged(nameof(HasSelectedDescription));
        OnPropertyChanged(nameof(SelectedPanelDescription));

        if (!HasDockedPluginPanels && shell?.InspectorPage == EditorInspectorPage.Plugins)
            shell.ShowInspectorPage(EditorInspectorPage.Style);
    }

    private void OnSelectedPanelStateChanged(object? sender, EventArgs e)
    {
        void Notify() => ActiveDockedPanelContentInvalidated?.Invoke(this, EventArgs.Empty);
        if (Dispatcher.UIThread.CheckAccess())
            Notify();
        else
            Dispatcher.UIThread.Post(Notify);
    }

    private void RefreshLocalization()
    {
        foreach (var entry in allPanels)
            entry.RefreshLocalization();
        OnPropertyChanged(nameof(SelectedPanelDescription));
        ActiveDockedPanelContentInvalidated?.Invoke(this, EventArgs.Empty);
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (selectedDockedPanel is not null)
            selectedDockedPanel.Definition.StateChanged -= OnSelectedPanelStateChanged;
        CloseAllFloatingWindows();
        allPanels.Clear();
        dockedPanels.Clear();
    }
}
