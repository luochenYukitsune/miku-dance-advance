// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Yukiori.Application;
using Yukiori.Application.Rights;
using Yukiori.Formats.Rights;

namespace Mda.App;

/// <summary>All edits and exclusions remain in the dialog until an explicit apply or copy.</summary>
internal sealed class EditorRightsWindow : Window
{
    private readonly EditorProjectWorkspace workspace;
    private readonly EditorProjectWorkspace.RightsRevision revision;
    private ProjectRightsInspection review;
    private readonly HashSet<string> excluded = new(StringComparer.Ordinal);
    private readonly ListBox assets = new() { Name = "Assets" };
    private readonly TextBox authors = Lines("Authors");
    private readonly TextBox sources = Lines("Sources");
    private readonly TextBox license = new() { Name = "License" };
    private readonly TextBox note = new() { Name = "Note" };
    private readonly TextBlock origin = Label("");
    private readonly TextBlock status = Label("");
    private readonly CheckBox reviewed = Check("Reviewed");
    private readonly CheckBox exclude = Check("Exclude");
    private readonly Dictionary<UsageTermDimension, ComboBox> terms = [];
    private readonly TextBox preview = new() { Name = "Preview", IsReadOnly = true, AcceptsReturn = true,
        TextWrapping = TextWrapping.Wrap, MinHeight = 120, MaxHeight = 250 };
    private AssetRightsRecord? current;
    private bool edited;

    internal Func<FilePickerSaveOptions, Task<string?>>? PickDestination { get; set; }

    internal EditorRightsWindow(EditorProjectWorkspace workspace)
    {
        this.workspace = workspace;
        revision = workspace.CaptureRightsRevision();
        review = workspace.InspectRights();
        Title = Text("Title");
        Width = 980;
        Height = 730;
        MinWidth = 760;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var root = new Grid { Margin = new Thickness(18), RowDefinitions = new("Auto,*,Auto"), RowSpacing = 12 };
        var header = new StackPanel { Spacing = 4, Children = { Label(Text("Disclaimer")), Label(Text("Scope")) } };
        root.Children.Add(header);

        var body = new Grid { ColumnDefinitions = new("2*,3*"), ColumnSpacing = 16 };
        Grid.SetRow(body, 1);
        root.Children.Add(body);
        body.Children.Add(BuildAssetList());
        var form = BuildForm();
        Grid.SetColumn(form, 1);
        body.Children.Add(form);
        var footer = BuildActions();
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);
        Content = root;

        foreach (var record in review.Records)
            assets.Items.Add(new ListBoxItem { Tag = record.AssetKey, Content = Describe(record) });
        assets.SelectionChanged += (_, _) =>
        {
            if (assets.SelectedItem is not ListBoxItem { Tag: string key }) return;
            Capture();
            Load(review.Records.Single(record => record.AssetKey == key));
        };
        if (assets.ItemCount > 0) assets.SelectedIndex = 0;
    }

    private Grid BuildAssetList()
    {
        var left = new Grid { RowDefinitions = new("Auto,*,Auto,Auto"), RowSpacing = 8 };
        left.Children.Add(Label(Text("Assets")));
        Grid.SetRow(assets, 1);
        left.Children.Add(assets);
        var showCredits = ActionButton("Credits", ShowCredits);
        Grid.SetRow(showCredits, 2);
        left.Children.Add(showCredits);
        Grid.SetRow(preview, 3);
        left.Children.Add(preview);
        var missing = workspace.ReadRightsArchive()?.SharePackagePlan?.MissingAssetManifest;
        if (missing is { Count: > 0 })
            preview.Text = Text("Missing") + Environment.NewLine + string.Join(Environment.NewLine,
                missing.Select(entry => entry.DisplayName + " · " + entry.AssetKey));

        return left;
    }

    private ScrollViewer BuildForm()
    {
        var panel = new StackPanel { Spacing = 7, Margin = new Thickness(0, 0, 12, 0) };
        panel.Children.Add(exclude);
        panel.Children.Add(origin);
        foreach (var field in new[] { authors, sources, license, note })
        {
            panel.Children.Add(Label(Text(field.Name!)));
            if (field != note)
                field.PropertyChanged += (_, change) =>
                {
                    if (change.Property == TextBox.TextProperty) reviewed.IsChecked = false;
                };
            panel.Children.Add(field);
        }
        foreach (var dimension in AssetUsageTerms.AllDimensions)
        {
            var row = new Grid { ColumnDefinitions = new("*,*") };
            row.Children.Add(Label(Text(dimension.ToString())));
            var choices = Enum.GetValues<TermPolicyState>().Select(state =>
                Text(dimension == UsageTermDimension.CreditRequired && state == TermPolicyState.Conditional
                    ? "Required" : state.ToString())).ToArray();
            var combo = new ComboBox { Name = dimension.ToString(), ItemsSource = choices,
                HorizontalAlignment = HorizontalAlignment.Stretch };
            combo.SelectionChanged += (_, _) => reviewed.IsChecked = false;
            terms.Add(dimension, combo);
            Grid.SetColumn(combo, 1);
            row.Children.Add(combo);
            panel.Children.Add(row);
        }
        panel.Children.Add(reviewed);

        return new ScrollViewer { Content = panel };
    }

    private StackPanel BuildActions()
    {
        var actions = new WrapPanel { Orientation = Orientation.Horizontal };
        if (workspace.CanScanReadmes)
            actions.Children.Add(ActionButton("Scan", Scan));
        actions.Children.Add(CopyButton("Private", SaveAudienceMode.PrivateComplete));
        actions.Children.Add(CopyButton("Share", SaveAudienceMode.PublicSharePackage));
        var apply = ActionButton("Apply", Apply);
        apply.Classes.Add("primary");
        actions.Children.Add(apply);
        actions.Children.Add(ActionButton("Cancel", Close));
        status.Name = "Status";
        status.Text = workspace.RightsCopyRestriction;
        return new StackPanel { Spacing = 5, Children = { status, actions } };
    }

    private static string Text(string key) => EditorLocalization.Text("Mda.Text.Rights." + key);
    private static TextBlock Label(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap,
        VerticalAlignment = VerticalAlignment.Center };
    private static TextBox Lines(string name) => new() { Name = name, AcceptsReturn = true, MinHeight = 48, MaxHeight = 96 };
    private static CheckBox Check(string name) => new() { Name = name, Content = Text(name) };

    private TextBlock Describe(AssetRightsRecord record)
    {
        string warning = record.Terms.HasAnyRestrictionReminder ? Text("Restricted") : Text("Unverified");
        if (terms.Keys.Any(d => record.Terms.GetState(d) == TermPolicyState.Unknown))
            warning += " · " + Text("Unknown");
        return Label($"{(excluded.Contains(record.AssetKey) ? "− " : "")}{record.DisplayName} · {warning}\n{record.AssetKey}");
    }

    private static string OriginText(AssetRightsRecord record)
        => Text(record.Origin == RightsExtractionOrigin.ManualOverride ? "Manual" : "Automatic");

    private void Load(AssetRightsRecord record)
    {
        current = record;
        authors.Text = string.Join(Environment.NewLine, record.Authors);
        sources.Text = string.Join(Environment.NewLine, record.SourceUrls);
        license.Text = record.LicenseSummary;
        note.Text = record.UserNote;
        exclude.IsChecked = excluded.Contains(record.AssetKey);
        origin.Text = OriginText(record);
        foreach (var (dimension, combo) in terms)
            combo.SelectedIndex = (int)record.Terms.GetState(dimension);
        reviewed.IsChecked = record.ReviewedByUser;
    }

    private void Capture()
    {
        if (current is not { } record) return;
        string key = record.AssetKey;
        if (exclude.IsChecked == true) excluded.Add(key);
        else excluded.Remove(key);
        var changes = terms.Where(pair => pair.Value.SelectedIndex != (int)record.Terms.GetState(pair.Key))
            .ToDictionary(pair => pair.Key, pair => (TermPolicyState)pair.Value.SelectedIndex);
        var names = Values(authors);
        var urls = Values(sources);
        bool confirmed = reviewed.IsChecked == true;
        bool reviewChanged = confirmed != record.ReviewedByUser;
        bool namesChanged = !names.SequenceEqual(record.Authors);
        bool urlsChanged = !urls.SequenceEqual(record.SourceUrls);
        bool summaryChanged = (license.Text ?? "") != (record.LicenseSummary ?? "");
        bool noteChanged = (note.Text ?? "") != (record.UserNote ?? "");
        if (namesChanged || urlsChanged || summaryChanged || noteChanged || reviewChanged || changes.Count > 0)
        {
            // A note alone must not confirm any metadata. Explicit review also covers the displayed authors.
            review = review.Revise(new AssetRightsOverride(key,
                Authors: reviewChanged || namesChanged ? names : null,
                SourceUrls: urlsChanged ? urls : null,
                LicenseSummary: summaryChanged ? license.Text ?? "" : null,
                UserNote: noteChanged ? note.Text ?? "" : null,
                TermOverrides: changes, ReviewedByUser: confirmed));
            edited = true;
            current = review.Records.Single(item => item.AssetKey == key);
            origin.Text = OriginText(current);
        }
        assets.Items.OfType<ListBoxItem>().Single(i => Equals(i.Tag, key)).Content = Describe(current);

        static string[] Values(TextBox box) => (box.Text ?? "").Split(['\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private void Apply()
    {
        EnsureCurrent();
        Capture();
        workspace.ApplyRights(review);
        Close();
    }

    private void Scan()
    {
        EnsureCurrent();
        Capture();
        if (edited) throw new InvalidOperationException(Text("ScanFirst"));
        review.RequireCurrent(workspace.Session!, default);
        review = workspace.InspectRights(readCompanions: true);
        foreach (var item in assets.Items.OfType<ListBoxItem>())
        {
            var record = review.Records.Single(r => Equals(item.Tag, r.AssetKey));
            item.Content = Describe(record);
            if (item == assets.SelectedItem) Load(record);
        }
    }

    private void ShowCredits()
    {
        Capture();
        var language = EditorProjectWorkspace.RightsLanguage;
        preview.Text = RightsExportFormatter.ExportCredits(review.Records, new(Language: language),
            review.PlanShare(excluded, language)).Content;
    }

    private void EnsureCurrent()
    {
        if (!IsVisible || workspace.CaptureRightsRevision() != revision)
            throw new InvalidOperationException(Text("Stale"));
    }

    private Button ActionButton(string name, Action perform)
    {
        var button = MakeButton(name);
        button.Click += (_, _) =>
        {
            try { perform(); }
            catch (Exception error) { Report(error); }
        };
        return button;
    }

    private static Button MakeButton(string name)
        => new() { Name = name, Content = Text(name), Margin = new Thickness(0, 3, 8, 3) };

    private Button CopyButton(string name, SaveAudienceMode mode)
    {
        var button = MakeButton(name);
        button.Click += async (_, _) =>
        {
            try
            {
                EnsureCurrent();
                if (workspace.RightsCopyRestriction is { } reason)
                {
                    status.Text = reason;
                    return;
                }
                IsEnabled = false;
                status.Text = "";
                var options = new FilePickerSaveOptions
                {
                    Title = Text(name),
                    DefaultExtension = "pma",
                    ShowOverwritePrompt = false,
                    FileTypeChoices = [new("PMA") { Patterns = ["*.pma"] }]
                };
                string? path;
                if (PickDestination is { } picker) path = await picker(options);
                else
                {
                    using var file = await StorageProvider.SaveFilePickerAsync(options);
                    path = file?.TryGetLocalPath();
                }
                if (path is null) return;
                EnsureCurrent();
                Capture();
                workspace.SaveRightsCopy(path, review, mode, excluded);
                status.Text = Text("Saved");
            }
            catch (Exception error) { Report(error); }
            finally { IsEnabled = true; }
        };
        return button;
    }

    private void Report(Exception error) => status.Text = error is PmaSaveCommittedException
        ? Text("Committed") : Text("Failed") + " " + error.Message;
}
