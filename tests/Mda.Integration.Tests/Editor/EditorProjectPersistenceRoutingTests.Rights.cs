// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Mda.App;
using Mda.App.Controls;
using Yukiori.Application;
using Yukiori.Application.Rights;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Formats.Pmx.Editing;
using Yukiori.Formats.Rights;
using Xunit;

namespace Mda.Integration.Tests;

public sealed partial class EditorProjectPersistenceRoutingTests
{
    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en")]
    [InlineData("ja")]
    public async Task RightsFileMenuOpensIndependentReviewAndCancellationLeavesProjectUnchanged(string language)
        => await dispatcher.Dispatch(() =>
        {
            using var files = new Fixture();
            using var shell = new EditorShellViewModel();
            var workspace = shell.Workspace;
            workspace.PackageCacheDirectory = files.Path("cache");
            files.AddModel(workspace);
            string original = files.Path("original.pma");
            workspace.Save(original, Token);
            byte[] bytes = File.ReadAllBytes(original);
            var previous = EditorLocalization.CurrentLanguage;
            var window = new EditorWindow(false, new EditorPreferences { Language = language }) { DataContext = shell };
            var viewport = window.FindControl<EditorViewportHost>("SceneViewport")!;
            viewport.IsSuspended = true;
            viewport.IsVisible = false;
            try
            {
                window.Show();
                var review = OpenRights(window);
                using var frame = HeadlessTestHost.CaptureLayoutFrame(review);
                Assert.Equal(language, EditorLocalization.CurrentLanguage);
                Assert.Equal(EditorLocalization.Text("Mda.Text.Rights.Title"), review.Title);
                Assert.DoesNotContain("Mda.Text.", review.Title);
                Assert.Equal(EditorLocalization.Text("Mda.Text.Rights.Title"),
                    window.FindControl<MenuItem>("AssetRightsMenuItem")!.Header);
                Assert.All(review.GetLogicalDescendants().OfType<TextBlock>(),
                    block => Assert.DoesNotContain("Mda.Text.Rights.", block.Text ?? ""));
                Field<TextBox>(review, "Authors").Text = "Discarded";
                Click(review, "Cancel");
                Assert.Empty(window.OwnedWindows);
                Assert.False(workspace.IsDirty);
                Assert.Equal(original, workspace.ProjectPath);
                Assert.Equal(bytes, File.ReadAllBytes(original));
                var second = OpenRights(window);
                Assert.DoesNotContain("Discarded", Field<TextBox>(second, "Authors").Text);
                second.Close();
            }
            finally
            {
                foreach (var child in window.OwnedWindows.ToArray()) child.Close();
                window.DataContext = null;
                viewport.Dispose();
                window.Close();
                EditorLocalization.SetLanguage(previous);
            }
        }, Token);

    [Fact]
    public async Task RightsSameNameCreditsSurviveNormalSaveBothCopiesAndReopen()
        => await dispatcher.Dispatch(async () =>
        {
            using var files = new Fixture();
            using var shell = new EditorShellViewModel();
            var workspace = shell.Workspace;
            workspace.PackageCacheDirectory = files.Path("cache");
            Guid first = files.AddModel(workspace);
            File.WriteAllText(files.Path("readme.txt"), "Author: Original\n再配布禁止\n");
            string other = files.Path("other");
            Directory.CreateDirectory(other);
            string source = Path.Combine(other, "same.pmx");
            var model = PmxModelCloner.CloneWith(EditorRecoveryPmaIntegrationTests.Model(), englishName: "other");
            File.WriteAllBytes(source, PmxWriter.ToBytes(model));
            Guid second = workspace.AddModel(source, EditorProjectWorkspace.CreateModelAsset(model, source, Token), ModelRole.Prop);
            string original = files.Path("ordinary.pma");
            workspace.Save(original, Token);
            var keys = SceneProjectRightsInspector.Inspect(workspace.Session!).ModelKeys;
            Assert.NotEqual(keys[first], keys[second]);
            var window = new EditorWindow(false) { DataContext = shell };
            var viewport = window.FindControl<EditorViewportHost>("SceneViewport")!;
            viewport.IsSuspended = true;
            viewport.IsVisible = false;
            try
            {
                window.Show();
                var review = OpenRights(window);
                Click(review, "Scan");
                var firstItem = Select(review, first);
                Assert.Contains(EditorLocalization.Text("Mda.Text.Rights.Restricted"), firstItem);
                Assert.Equal((int)TermPolicyState.Prohibited, Field<ComboBox>(review, "Redistribution").SelectedIndex);
                Field<TextBox>(review, "Authors").Text = "OnlyFirst";
                Field<TextBox>(review, "Sources").Text = "https://example.org/first";
                Assert.False(Field<CheckBox>(review, "Reviewed").IsChecked);
                string secondItem = Select(review, second);
                Assert.Contains(EditorLocalization.Text("Mda.Text.Rights.Unknown"), secondItem);
                Assert.Equal(firstItem.Split('·')[0], secondItem.Split('·')[0]);
                Field<TextBox>(review, "Authors").Text = "OnlySecond";
                Field<TextBox>(review, "License").Text = "With attribution";
                Field<TextBox>(review, "Note").Text = "private-only";
                Field<ComboBox>(review, "Redistribution").SelectedIndex = (int)TermPolicyState.Conditional;
                Field<CheckBox>(review, "Reviewed").IsChecked = true;
                Click(review, "Apply");
                Assert.Empty(window.OwnedWindows);
                Assert.True(workspace.IsDirty);
                await window.SaveProjectAsync(false);
                Assert.False(workspace.IsDirty);
                workspace.New();
                workspace.Open(original, Token);
                byte[] saved = File.ReadAllBytes(original);
                CheckFull();
                string? target = null;
                window.SaveFilePickerOverride = _ => Task.FromResult(target);
                review = OpenRights(window);
                Select(review, first);
                Assert.Equal("OnlyFirst", Field<TextBox>(review, "Authors").Text);
                Field<CheckBox>(review, "Exclude").IsChecked = true;
                Click(review, "Credits");
                Assert.Contains("OnlySecond", Field<TextBox>(review, "Preview").Text);
                Click(review, "Share");
                Assert.Empty(Field<TextBlock>(review, "Status").Text!);
                target = original;
                Click(review, "Share");
                Assert.Contains(EditorLocalization.Text("Mda.Text.Rights.Failed"), Field<TextBlock>(review, "Status").Text);
                string full = target = files.Path("private.pma");
                Click(review, "Private");
                Assert.Equal(EditorLocalization.Text("Mda.Text.Rights.Saved"), Field<TextBlock>(review, "Status").Text);
                string shared = target = files.Path("share.pma");
                Click(review, "Share");
                Assert.Equal(EditorLocalization.Text("Mda.Text.Rights.Saved"), Field<TextBlock>(review, "Status").Text);
                Click(review, "Cancel");
                Assert.Equal(saved, File.ReadAllBytes(original));
                Assert.Equal(original, workspace.ProjectPath);
                Assert.False(workspace.IsDirty);
                workspace.New();
                workspace.Open(full, Token);
                CheckFull();
                workspace.New();
                workspace.Open(shared, Token);
                Assert.Equal(second, Assert.Single(workspace.Session!.Objects).Id);
                var share = workspace.ReadRightsArchive()!;
                var missing = Assert.Single(share.SharePackagePlan!.MissingAssetManifest);
                Assert.Equal(keys[first], missing.AssetKey);
                Assert.Contains("OnlyFirst", missing.Authors);
                var kept = Assert.Single(share.Assets, a => a.Authors.Contains("OnlySecond"));
                Assert.Null(kept.UserNote);
                Assert.DoesNotContain(keys[first], workspace.InspectRights().ModelKeys.Values);
                using (var zip = ZipFile.OpenRead(shared))
                    Assert.Null(zip.GetEntry("blobs/" + keys[first]["sha256:".Length..]));
                var reopened = OpenRights(window);
                Assert.Contains(keys[first], Field<TextBox>(reopened, "Preview").Text);
                var remaining = workspace.InspectRights().ModelKeys[second];
                var list = Field<ListBox>(reopened, "Assets");
                list.SelectedItem = list.Items.OfType<ListBoxItem>().Single(item => Equals(item.Tag, remaining));
                Assert.True(Field<CheckBox>(reopened, "Reviewed").IsChecked);
                Field<TextBox>(reopened, "Note").Text = "recipient-only";
                Assert.True(Field<CheckBox>(reopened, "Reviewed").IsChecked);
                Field<TextBox>(reopened, "Authors").Text = "Revised";
                Assert.False(Field<CheckBox>(reopened, "Reviewed").IsChecked);
                Click(reopened, "Apply");
                await window.SaveProjectAsync(false);
                Assert.False(workspace.IsDirty);
                workspace.New();
                workspace.Open(shared, Token);
                var resaved = workspace.ReadRightsArchive()!;
                Assert.Equal(keys[first], Assert.Single(resaved.SharePackagePlan!.MissingAssetManifest).AssetKey);
                var revised = Assert.Single(resaved.Assets, a => a.Authors.Contains("Revised"));
                Assert.False(revised.ReviewedByUser);
                Assert.Equal("recipient-only", revised.UserNote);
                Assert.Equal(TermPolicyState.Conditional, revised.Terms.Redistribution);
            }
            finally
            {
                foreach (var child in window.OwnedWindows.ToArray()) child.Close();
                window.DataContext = null;
                viewport.Dispose();
                window.Close();
            }
            return true;

            string Select(Window review, Guid id)
            {
                var list = Field<ListBox>(review, "Assets");
                var item = Assert.Single(list.Items.OfType<ListBoxItem>(), i => Equals(i.Tag, keys[id]));
                list.SelectedItem = item;
                var text = Assert.IsType<TextBlock>(item.Content).Text!;
                Assert.Contains(keys[id], text);
                return text;
            }

            void CheckFull()
            {
                var credits = SceneProjectRightsInspector.Inspect(workspace.Session!);
                Assert.Equal(2, credits.ModelKeys.Count);
                var a = Assert.Single(credits.Records, item => item.AssetKey == keys[first]);
                Assert.Equal("OnlyFirst", Assert.Single(a.Authors));
                Assert.Equal("https://example.org/first", Assert.Single(a.SourceUrls));
                Assert.False(a.ReviewedByUser);
                Assert.Equal(RightsExtractionOrigin.CompanionReadme, a.Origin);
                Assert.Equal(TermPolicyState.Prohibited, a.Terms.Redistribution);
                var b = Assert.Single(credits.Records, item => item.AssetKey == keys[second]);
                Assert.Equal("OnlySecond", Assert.Single(b.Authors));
                Assert.Equal("With attribution", b.LicenseSummary);
                Assert.Equal("private-only", b.UserNote);
                Assert.True(b.ReviewedByUser);
                Assert.Equal(RightsExtractionOrigin.ManualOverride, b.Origin);
                Assert.Equal(TermPolicyState.Conditional, b.Terms.Redistribution);
            }
        }, Token);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RightsRequireProtectedUpgradeBeforeBothExports(bool replaced)
        => await dispatcher.Dispatch(async () =>
        {
            using var files = new Fixture();
            using var other = new Fixture();
            using var shell = new EditorShellViewModel();
            var workspace = shell.Workspace;
            workspace.PackageCacheDirectory = files.Path("cache");
            string source = Legacy(files, classic: false);
            byte[] original = File.ReadAllBytes(source);
            workspace.Open(source, Token);
            var doc = workspace.DocumentId;
            var window = new EditorWindow(false) { DataContext = shell };
            var viewport = window.FindControl<EditorViewportHost>("SceneViewport")!;
            viewport.IsSuspended = true;
            viewport.IsVisible = false;
            string output = Directory.CreateDirectory(files.Path("exports")).FullName;
            string active = Path.Combine(output, "active.pma");
            string? target = active;
            int picks = 0;
            string claimed = Path.Combine(output, "claimed.pma");
            window.SaveFilePickerOverride = _ =>
            {
                picks++;
                if (target == claimed && !File.Exists(claimed)) File.WriteAllBytes(claimed, original);
                return Task.FromResult<string?>(target);
            };
            try
            {
                window.Show();
                var dialog = OpenRights(window);
                Field<TextBox>(dialog, "Authors").Text = "Revision";
                if (replaced) File.Copy(Legacy(other, classic: false), source, overwrite: true);
                byte[] current = File.ReadAllBytes(source);
                Assert.Equal(replaced, !original.SequenceEqual(current));
                string message = EditorLocalization.Text("Mda.Text.Rights.UpgradeFirst");
                foreach (string operation in new[] { "Private", "Share" })
                {
                    Click(dialog, operation);
                    Assert.Equal(message, Field<TextBlock>(dialog, "Status").Text);
                    Assert.Equal("Revision", Field<TextBox>(dialog, "Authors").Text);
                }
                Assert.Equal(0, picks);
                Assert.Empty(Directory.EnumerateFileSystemEntries(output));
                Assert.Equal(current, File.ReadAllBytes(source));
                Assert.Equal(doc, workspace.DocumentId);
                Assert.True(workspace.NeedsUpgradeCopy);
                Assert.True(workspace.IsDirty);
                Assert.Null(workspace.ProjectPath);
                Click(dialog, "Apply");
                Assert.Empty(window.OwnedWindows);
                var review = workspace.InspectRights(token: Token);
                Assert.Contains(review.Records, item => item.Authors.Contains("Revision"));
                foreach (var mode in new[] { SaveAudienceMode.PrivateComplete, SaveAudienceMode.PublicSharePackage })
                {
                    var error = Assert.Throws<InvalidOperationException>(() =>
                        workspace.SaveRightsCopy(active, review, mode, new HashSet<string>()));
                    Assert.Equal(message, error.Message);
                }
                Assert.Empty(Directory.EnumerateFileSystemEntries(output));
                if (replaced)
                {
                    var error = Assert.Throws<IOException>(() => workspace.Save(active, Token));
                    Assert.Equal(EditorLocalization.Text("Mda.Text.Project.UpgradeSourceChanged"), error.Message);
                    Assert.Empty(Directory.EnumerateFileSystemEntries(output));
                    Assert.Null(workspace.ProjectPath);
                    Assert.True(workspace.NeedsUpgradeCopy);
                    Assert.True(workspace.IsDirty);
                    Assert.Equal(current, File.ReadAllBytes(source));
                    Assert.Equal(doc, workspace.DocumentId);
                    Assert.Contains(workspace.InspectRights(token: Token).Records, item => item.Authors.Contains("Revision"));
                    return true;
                }

                await window.SaveProjectAsync(false);
                Assert.Equal(1, picks);
                Assert.False(workspace.NeedsUpgradeCopy);
                Assert.Equal(active, workspace.ProjectPath);
                Assert.False(workspace.IsDirty);
                CheckUpgrade(active);
                byte[] baseline = File.ReadAllBytes(active);
                dialog = OpenRights(window);
                Assert.Equal("Revision", Field<TextBox>(dialog, "Authors").Text);
                foreach (string operation in new[] { "Private", "Share" })
                {
                    target = null;
                    Click(dialog, operation);
                    Assert.Empty(Field<TextBlock>(dialog, "Status").Text!);
                    foreach (var occupied in new[] { source, active, claimed })
                    {
                        target = occupied;
                        Click(dialog, operation);
                        Assert.Contains(EditorLocalization.Text("Mda.Text.Rights.Failed"), Field<TextBlock>(dialog, "Status").Text);
                    }
                    Assert.Equal(original, File.ReadAllBytes(claimed));
                    target = Path.Combine(output, operation + ".pma");
                    Click(dialog, operation);
                    Assert.Equal(EditorLocalization.Text("Mda.Text.Rights.Saved"), Field<TextBlock>(dialog, "Status").Text);
                    if (operation == "Private") CheckUpgrade(target);
                    using var opened = new EditorProjectWorkspace { PackageCacheDirectory = files.Path(operation) };
                    opened.Open(target, Token);
                    Assert.False(opened.NeedsUpgradeCopy);
                    Assert.Contains(opened.InspectRights(token: Token).Records, item => item.Authors.Contains("Revision"));
                    Assert.Single(opened.Session!.Media);
                    Assert.Equal(original, File.ReadAllBytes(source));
                    Assert.Equal(baseline, File.ReadAllBytes(active));
                    Assert.Equal(doc, workspace.DocumentId);
                    Assert.Equal(active, workspace.ProjectPath);
                    Assert.False(workspace.IsDirty);
                }
                Assert.Equal(11, picks);
                Assert.Equal(new[] { "active.pma", "claimed.pma", "Private.pma", "Share.pma" },
                    Directory.EnumerateFileSystemEntries(output).Select(Path.GetFileName).Order(StringComparer.OrdinalIgnoreCase));
                Click(dialog, "Cancel");
                workspace.New();
                workspace.Open(active, Token);
                Assert.Contains(workspace.InspectRights(token: Token).Records, item => item.Authors.Contains("Revision"));
                return true;
            }
            finally
            {
                foreach (var child in window.OwnedWindows.ToArray()) child.Close();
                window.DataContext = null;
                viewport.Dispose();
                window.Close();
            }
        }, Token);

    [Theory]
    [InlineData("Private", "save")]
    [InlineData("Share", "save")]
    [InlineData("Private", "edit")]
    [InlineData("Share", "edit")]
    [InlineData("Private", "open")]
    [InlineData("Share", "open")]
    [InlineData("Private", "close")]
    [InlineData("Share", "close")]
    public async Task RightsRecheckDocumentWhenPickerReturns(string operation, string change)
        => await dispatcher.Dispatch(() =>
        {
            using var files = new Fixture();
            using var shell = new EditorShellViewModel();
            var workspace = shell.Workspace;
            workspace.PackageCacheDirectory = files.Path("cache");
            files.AddModel(workspace);
            string active = files.Path("active.pma");
            workspace.Save(active, Token);
            var before = File.ReadAllBytes(active);
            string moved = files.Path("other.pma");
            string source = Legacy(files, classic: false);
            var original = File.ReadAllBytes(source);
            var doc = workspace.DocumentId;
            string output = Directory.CreateDirectory(files.Path("exports")).FullName;
            var window = new EditorWindow(false) { DataContext = shell };
            var viewport = window.FindControl<EditorViewportHost>("SceneViewport")!;
            viewport.IsSuspended = true;
            viewport.IsVisible = false;
            try
            {
                window.Show();
                Window? dialog = null;
                int picks = 0;
                window.SaveFilePickerOverride = _ =>
                {
                    picks++;
                    switch (change)
                    {
                        case "save": workspace.Save(moved, Token); break;
                        case "edit": workspace.Edit(e => e.Settings = e.Settings with { Height = 900 }); break;
                        case "open": workspace.Open(source, Token); break;
                        case "close": dialog!.Close(); break;
                    }
                    return Task.FromResult<string?>(Path.Combine(output, "late.pma"));
                };
                dialog = OpenRights(window);
                Field<TextBox>(dialog, "Authors").Text = "Stale";
                Click(dialog, operation);
                Assert.Equal(1, picks);
                Assert.Empty(Directory.EnumerateFileSystemEntries(output));
                Assert.Equal(before, File.ReadAllBytes(active));
                Assert.Equal(original, File.ReadAllBytes(source));
                Assert.Equal(change != "open", doc == workspace.DocumentId);
                Assert.Equal(change == "open", workspace.NeedsUpgradeCopy);
                Assert.Equal(change switch { "open" => null, "save" => moved, _ => active }, workspace.ProjectPath);
                Assert.Equal(change is "open" or "edit", workspace.IsDirty);
                if (change == "edit") Assert.Equal(900, workspace.Session!.Settings.Height);
                if (change == "close") Assert.Empty(window.OwnedWindows);
                else Assert.Contains(EditorLocalization.Text("Mda.Text.Rights.Stale"), Field<TextBlock>(dialog, "Status").Text);
                Assert.DoesNotContain(workspace.InspectRights(token: Token).Records, item => item.Authors.Contains("Stale"));
            }
            finally
            {
                foreach (var child in window.OwnedWindows.ToArray()) child.Close();
                window.DataContext = null;
                viewport.Dispose();
                window.Close();
            }
        }, Token);

    private static Window OpenRights(EditorWindow window)
    {
        var menu = window.FindControl<MenuItem>("FileMenuItem")!;
        var entry = Assert.Single(menu.Items.OfType<MenuItem>(), item => item.Name == "AssetRightsMenuItem");
        Assert.True(entry.IsEnabled);
        entry.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        return Assert.Single(window.OwnedWindows);
    }

    private static T Field<T>(Window window, string name) where T : Control
        => Assert.Single(window.GetLogicalDescendants().OfType<T>(), item => item.Name == name);

    private static void Click(Window window, string name)
        => Field<Button>(window, name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
}
