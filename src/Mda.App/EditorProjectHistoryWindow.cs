// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Yukiori.Application.History;

namespace Mda.App;

internal enum VersionAction { Record, Fork, Switch, Open, OpenMotion, Merge, Repair }

internal sealed record VersionRequest(VersionAction Action, string Branch, CheckpointId? Source,
    HistoryEntryKey? Motion, string Label);

internal sealed class EditorProjectHistoryWindow : Window
{
    private readonly EditorProjectVersions versions;
    private readonly ComboBox branches = new() { Name = "HistoryBranches", MinWidth = 230 };
    private readonly ListBox copies = new() { Name = "HistoryVersions", MinHeight = 155 };
    private readonly ComboBox motions = new() { Name = "HistoryMotions", HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly TextBox label = new() { Name = "HistoryLabel", MaxLength = 128, MinWidth = 210 };
    private readonly TextBlock details = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button merge = ActionButton("Merge");
    private readonly Button openMotion = ActionButton("OpenMotion");
    private readonly Button open = ActionButton("Open");
    private readonly Button fork = ActionButton("Fork");
    private CheckpointId? Selected => (copies.SelectedItem as ListBoxItem)?.Tag is CheckpointId id ? id : null;

    internal EditorProjectHistoryWindow(Window owner, EditorProjectVersions versions, bool canRecord)
    {
        this.versions = versions;
        Title = Caption("Title");
        Width = 730;
        Height = 610;
        MinWidth = 560;
        MinHeight = 520;
        FontFamily = owner.FontFamily;
        FontSize = 14;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        EditorDialogTheme.Apply(this, owner);

        PopulateVersions();
        Content = CreatePanel(canRecord);
    }

    private void PopulateVersions()
    {
        var head = versions.Head;
        foreach (var checkpoint in versions.Versions)
        {
            var title = $"{checkpoint.Sequence} · {checkpoint.BranchName} · {checkpoint.Id.ShortId} · " +
                $"{checkpoint.CreatedUtc.ToLocalTime():g} · {checkpoint.Message}";
            copies.Items.Add(new ListBoxItem { Content = title, Tag = checkpoint.Id });
            if (checkpoint.Id == head) copies.SelectedIndex = copies.ItemCount - 1;
        }
    }

    private DockPanel CreatePanel(bool canRecord)
    {
        var record = ActionButton("Record");
        var change = ActionButton("Switch");
        var close = new Button { Content = EditorLocalization.Text("取消"), IsCancel = true };
        branches.ItemsSource = versions.Branches.Select(b => b.Name).ToArray();
        branches.SelectedItem = versions.ActiveBranch;
        change.IsEnabled = false;
        branches.SelectionChanged += (_, _) => change.IsEnabled =
            branches.SelectedItem is string name && name != versions.ActiveBranch && versions.CanWrite;

        label.Watermark = Caption("Label");
        void UpdateActions()
        {
            bool named = !string.IsNullOrWhiteSpace(label.Text) && versions.CanWrite;
            record.IsEnabled = named && canRecord;
            fork.IsEnabled = named && Selected.HasValue;
            open.IsEnabled = Selected.HasValue;
        }
        label.TextChanged += (_, _) => UpdateActions();
        copies.SelectionChanged += (_, _) => { UpdateActions(); UpdateMotions(); };
        motions.SelectionChanged += (_, _) => UpdateMotionActions();
        UpdateActions();
        UpdateMotions();

        void Bind(Button button, VersionAction action) => button.Click += (_, _) =>
            Close(new VersionRequest(action, action == VersionAction.Switch ? (string)branches.SelectedItem! : versions.ActiveBranch,
                Selected, (motions.SelectedItem as ComboBoxItem)?.Tag as HistoryEntryKey?, label.Text?.Trim() ?? ""));
        Bind(record, VersionAction.Record);
        Bind(fork, VersionAction.Fork);
        Bind(open, VersionAction.Open);
        Bind(openMotion, VersionAction.OpenMotion);
        Bind(merge, VersionAction.Merge);
        Bind(change, VersionAction.Switch);
        close.Click += (_, _) => Close();

        var panel = new DockPanel { Margin = new Thickness(20), LastChildFill = true };
        var top = new StackPanel { Spacing = 10, Margin = new Thickness(0, 0, 0, 10) };
        top.Children.Add(new TextBlock { Text = EditorLocalization.Format("Mda.Text.Versions.Target",
            versions.ActiveBranch, versions.Head?.ShortId ?? "—"), TextWrapping = TextWrapping.Wrap });
        top.Children.Add(Row(branches, change));
        top.Children.Add(Row(label, record, fork));
        if (versions.Incomplete)
        {
            top.Children.Add(new TextBlock { Text = Caption("Incomplete"), TextWrapping = TextWrapping.Wrap });
        }
        else if (versions.UsedFallback)
        {
            var repair = ActionButton("Repair");
            Bind(repair, VersionAction.Repair);
            top.Children.Add(Row(new TextBlock { Text = Caption("Recovered"), TextWrapping = TextWrapping.Wrap, MaxWidth = 360 }, repair));
        }
        var bottom = new StackPanel { Spacing = 10, Margin = new Thickness(0, 10, 0, 0) };
        bottom.Children.Add(details);
        bottom.Children.Add(motions);
        bottom.Children.Add(Row(merge, openMotion, open, close));
        DockPanel.SetDock(top, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        panel.Children.Add(top);
        panel.Children.Add(bottom);
        panel.Children.Add(copies);
        return panel;
    }

    private void UpdateMotions()
    {
        motions.Items.Clear();
        openMotion.IsEnabled = merge.IsEnabled = false;
        details.Text = Caption("Guide");
        if (Selected is not { } source || versions.Head is not { } target || target == source) return;
        foreach (var diff in versions.MotionChanges(target, source))
        {
            string title = $"{diff.Key[..8]} · {diff.Left!.Attributes["name"]} ({diff.Left.BlobSha256[..8]}) → " +
                $"{diff.Right!.Attributes["name"]} ({diff.Right.BlobSha256[..8]})";
            motions.Items.Add(new ComboBoxItem { Content = title, Tag = diff.EntryKey });
        }
        details.Text = Caption(motions.ItemCount == 0 ? "NoChanges" : "Difference");
        if (motions.ItemCount > 0) motions.SelectedIndex = 0;
    }

    private void UpdateMotionActions()
    {
        openMotion.IsEnabled = merge.IsEnabled = false;
        if ((motions.SelectedItem as ComboBoxItem)?.Tag is not HistoryEntryKey key
            || Selected is not { } source || versions.Head is not { } target) return;
        openMotion.IsEnabled = true;
        merge.IsEnabled = versions.CanOfferMerge(target, source, key);
    }

    private static WrapPanel Row(params Control[] controls)
    {
        var row = new WrapPanel();
        foreach (var control in controls)
        {
            control.Margin = new Thickness(0, 0, 8, 4);
            row.Children.Add(control);
        }
        return row;
    }

    private static string Caption(string key) => EditorLocalization.Text("Mda.Text.Versions." + key);
    private static Button ActionButton(string key) => new() { Name = "History" + key, Content = Caption(key) };
}
