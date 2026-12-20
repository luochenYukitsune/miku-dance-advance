// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.


using System.Numerics;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mda.App.Controls;
using Mda.App;
using Yukiori.Application;
using Yukiori.Application.AssetCatalog;
using Yukiori.Core;
using Yukiori.Formats;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class EditorAssetLibraryTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("mda-library-");

    [Fact]
    public async Task IndexOnceAndReuseModelAndPreviewAcrossTwoDocuments() => await session.Dispatch(async () =>
    {
        var source = temp.CreateSubdirectory("source").FullName;
        var path = Path.Combine(source, "actor.pmx");
        var texture = Path.Combine(source, "diffuse.bmp");
        var bytes = PmxWriter.ToBytes(EditorMaterialReloadTests.ModelWithDiffuseAndToon(Vector4.One, 1));
        File.WriteAllBytes(path, bytes);
        File.WriteAllBytes(texture, EditorClassicToonPackageTests.Bitmap());
        var previews = new EditorAssetThumbnail();
        var owner = new Window();
        owner.Show();
        try
        {
            using var first = new EditorProjectWorkspace();
            using var second = new EditorProjectWorkspace();
            Assert.NotEqual(first.DocumentId, second.DocumentId);
            var original = await Import(first, true);
            Assert.Null(second.Session);
            var reused = await Import(second, false);
            Assert.Same(original, reused);
            Assert.NotSame(first.Session, second.Session);
            Assert.Equal(bytes, File.ReadAllBytes(path));
            var changed = EditorClassicToonPackageTests.Bitmap();
            changed[54]++;
            File.WriteAllBytes(texture, changed);
            var catalog = OpenCatalog();
            var old = catalog.LoadSnapshot().Assets.Single(a => a.Kind == LocalAssetKind.Texture);
            Assert.Throws<InvalidDataException>(() => previews.Read(old, Token));
            var model = catalog.LoadSnapshot().Assets.Single(a => a.FullPath == path);
            Assert.False(catalog.VerifySelection(model.AssetId, Token).Verification.IsHealthy);
        }
        finally { owner.Close(); }
        return true;

        async Task<SceneTexture> Import(EditorProjectWorkspace project, bool index)
        {
            var catalog = OpenCatalog();
            var dialog = new Library(catalog, previews) { Folder = source };
            var result = dialog.ShowDialog<EditorLibraryModel?>(owner);
            await dialog.CurrentOperation;
            if (index) await dialog.Click("Index");
            var model = dialog.Assets.Items.Cast<AssetRecord>().Single(a => a.FullPath == path);
            Assert.Equal(AssetStorageMode.InPlace, model.StorageMode);
            dialog.Assets.SelectedItem = model;
            await dialog.CurrentOperation;
            Assert.NotNull(dialog.GetVisualDescendants().OfType<Image>().Single().Source);
            var preview = Assert.IsType<SceneTexture>(previews.Read(catalog.VerifySelection(model.AssetId, Token).Asset, Token));
            Assert.Equal(new byte[] { 17, 34, 51, 255 }, preview.Rgba.ToArray());
            if (index) await dialog.Click("Star");
            else Assert.True(model.IsFavorite);
            await dialog.Click("Use");
            Assert.False(dialog.IsVisible);
            var selection = Assert.IsType<EditorLibraryModel>(await result.WaitAsync(Token));
            Assert.Equal(path, selection.Asset.FullPath);
            selection.Verify(Token);
            project.AddModel(path, EditorProjectWorkspace.LoadModelAsset(path, Token), ModelRole.Character);
            Assert.NotNull(project.Session);
            return preview;
        }
    }, Token);

    [Fact]
    public async Task MissingModelRequiresConfirmedExactMatchAndUndoPreservesNewerEdits() => await session.Dispatch(async () =>
    {
        var source = temp.CreateSubdirectory("original").FullName;
        var destination = temp.CreateSubdirectory("destination").FullName;
        var path = Path.Combine(source, "actor.pmx");
        var moved = Path.Combine(destination, "actor.pmx");
        var bytes = PmxWriter.ToBytes(MorphApplicationTests.Model([]));
        File.WriteAllBytes(path, bytes);
        var catalog = OpenCatalog();
        var dialog = new Library(catalog, new EditorAssetThumbnail()) { Folder = source };
        dialog.Show();
        try
        {
            await dialog.CurrentOperation;
            await dialog.Click("Index");
            var selected = new EditorLibraryModel(catalog, Current());
            var originalRevision = catalog.LoadSnapshot().Revision;
            File.Move(path, moved);
            Assert.False(catalog.VerifySelection(Current().AssetId, Token).Verification.IsHealthy);
            await dialog.Click("Find");
            Assert.False(dialog.ButtonFor("Use").IsEnabled);
            dialog.Folder = destination;
            await dialog.Click("Locate");
            Assert.Equal((path, moved), dialog.Proposal);
            Assert.Equal(originalRevision, catalog.LoadSnapshot().Revision);

            var altered = bytes.ToArray();
            altered[^1] ^= 1;
            dialog.Confirm = () => { File.WriteAllBytes(moved, altered); return true; };
            await dialog.Click("Locate", typeof(InvalidOperationException));
            Assert.Equal(originalRevision, catalog.LoadSnapshot().Revision);
            Assert.Equal(path, Current().FullPath);
            Assert.False(dialog.ButtonFor("Undo").IsEnabled);

            File.WriteAllBytes(moved, bytes);
            dialog.Confirm = () => true;
            await dialog.Click("Locate");
            Assert.Equal(moved, Current().FullPath);
            Assert.True(dialog.ButtonFor("Use").IsEnabled);
            Assert.Throws<InvalidDataException>(() => selected.Verify(Token));
            await dialog.Click("Undo");
            Assert.Equal(path, Current().FullPath);
            Assert.False(dialog.ButtonFor("Use").IsEnabled);
            Assert.False(File.Exists(path));
            Assert.Equal(bytes, File.ReadAllBytes(moved));

            await dialog.Click("Locate");
            OpenCatalog().SetFavorite(Current().AssetId, true, Token);
            var latest = catalog.LoadSnapshot().Revision;
            await dialog.Click("Undo", typeof(AssetCatalogIntegrityException));
            Assert.True(Current().IsFavorite);
            Assert.Equal(latest, catalog.LoadSnapshot().Revision);
            Assert.Equal(moved, Current().FullPath);
        }
        finally { dialog.Close(); }
        return true;

        AssetRecord Current() => Assert.Single(catalog.LoadSnapshot().Assets);
    }, Token);

    [Theory]
    [InlineData("confirm")]
    [InlineData("selected")]
    [InlineData("purpose")]
    public async Task RelocatedTextureIsCheckedBeforeEachCommit(string phase) => await session.Dispatch(async () =>
    {
        var source = temp.CreateSubdirectory("source").FullName;
        var folder = temp.CreateSubdirectory("destination").FullName;
        var model = Path.Combine(source, "actor.pmx");
        var original = Path.Combine(source, "diffuse.bmp");
        var target = Path.Combine(folder, "diffuse.bmp");
        File.WriteAllBytes(model, PmxWriter.ToBytes(EditorMaterialReloadTests.ModelWithDiffuseAndToon(Vector4.One, 1)));
        File.WriteAllBytes(original, EditorClassicToonPackageTests.Bitmap());
        var catalog = OpenCatalog();
        var root = catalog.AddLocalRoot(source, cancellationToken: Token);
        catalog.ScanLocalRoot(root.RootId, cancellationToken: Token);
        var snapshot = catalog.LoadSnapshot();
        var texture = snapshot.Assets.Single(a => a.FullPath == original);
        File.Move(model, Path.Combine(folder, "actor.pmx"));
        File.Move(original, target);
        var owner = new Window();
        owner.Show();
        try
        {
            var dialog = new Library(catalog, new EditorAssetThumbnail()) { Folder = folder };
            var pending = dialog.ShowDialog<EditorLibraryModel?>(owner);
            await dialog.CurrentOperation;
            dialog.Assets.SelectedItem = dialog.Assets.Items.Cast<AssetRecord>().Single(a => a.FullPath == model);
            await dialog.CurrentOperation;
            dialog.Confirm = () =>
            {
                if (phase == "confirm") Replace();
                return true;
            };
            if (phase == "confirm")
            {
                await dialog.Click("Locate", typeof(InvalidOperationException));
                Assert.Equal(snapshot.Revision, catalog.LoadSnapshot().Revision);
                Assert.False(dialog.ButtonFor("Use").IsEnabled);
                Assert.False(dialog.ButtonFor("Undo").IsEnabled);
                Assert.False(pending.IsCompleted);
            }
            else
            {
                await dialog.Click("Locate");
                Assert.NotNull(dialog.GetVisualDescendants().OfType<Image>().Single().Source);
                if (phase == "selected")
                {
                    Replace();
                    await dialog.Click("Use", typeof(InvalidDataException));
                    Assert.False(pending.IsCompleted);
                }
                else
                {
                    await dialog.Click("Use");
                    Assert.False(dialog.IsVisible);
                    var picked = Assert.IsType<EditorLibraryModel>(await pending.WaitAsync(Token));
                    Assert.Equal(texture.Digest, Assert.Single(picked.Asset.Dependencies).ExpectedDigest);
                    picked.Verify(Token);
                    _ = EditorProjectWorkspace.LoadModelAsset(picked.Asset.FullPath, Token);
                    Replace();
                    Assert.Throws<InvalidDataException>(() => picked.Verify(Token));
                }
            }
        }
        finally { owner.Close(); }
        return true;

        void Replace()
        {
            var stamp = File.GetLastWriteTimeUtc(target);
            var changed = EditorClassicToonPackageTests.Bitmap();
            changed[54] ^= 1;
            File.WriteAllBytes(target, changed);
            File.SetLastWriteTimeUtc(target, stamp);
        }
    }, Token);

    [Fact]
    public async Task ManagedCopySupportsPreviewAndFilteringButPreservesLayoutBoundary() => await session.Dispatch(async () =>
    {
        var source = temp.CreateSubdirectory("copy").FullName;
        var path = Path.Combine(source, "actor.pmx");
        var model = PmxWriter.ToBytes(EditorMaterialReloadTests.ModelWithDiffuseAndToon(Vector4.One, 1));
        File.WriteAllBytes(path, model);
        File.WriteAllBytes(Path.Combine(source, "diffuse.bmp"), EditorClassicToonPackageTests.Bitmap());
        var engine = OpenCatalog();
        var dialog = new Library(engine, new EditorAssetThumbnail()) { Folder = source, FilePath = path };
        dialog.Show();
        try
        {
            await dialog.CurrentOperation;
            await dialog.Click("Managed");
            var copy = Assert.Single(engine.LoadSnapshot().Assets);
            Assert.Equal(AssetStorageMode.ManagedVault, copy.StorageMode);
            Assert.NotEqual(path, copy.FullPath);
            Assert.Equal(model, File.ReadAllBytes(copy.FullPath));
            Assert.Equal(model, File.ReadAllBytes(path));
            Assert.NotNull(dialog.GetVisualDescendants().OfType<Image>().Single().Source);
            Assert.False(dialog.ButtonFor("Use").IsEnabled);
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(),
                block => block.Text?.Contains(EditorLocalization.Text("Mda.Text.Library.Layout")) == true);

            var inputs = dialog.GetVisualDescendants().OfType<TextBox>().ToList();
            inputs.Single(box => box.Watermark == EditorLocalization.Text("Mda.Text.Library.Tags")).Text = "winter, hero";
            await dialog.Click("SaveTags");
            Assert.Contains("winter", Assert.Single(engine.LoadSnapshot().Assets).Tags);
            var search = inputs.Single(box => box.Watermark == EditorLocalization.Text("Mda.Text.Library.Search"));
            search.Text = "absent";
            await dialog.Click("Find");
            Assert.Empty(dialog.Assets.Items);
            search.Text = "winter";
            await dialog.Click("Find");
            Assert.Single(dialog.Assets.Items);
            var categories = dialog.GetVisualDescendants().OfType<ComboBox>().Single();
            categories.SelectedItem = categories.Items.OfType<ComboBoxItem>().Single(c => c.Tag is AssetCategory.Motion);
            await dialog.CurrentOperation;
            Assert.Null(dialog.LastError);
            Assert.Empty(dialog.Assets.Items);
        }
        finally { dialog.Close(); }
        return true;
    }, Token);

    [Fact]
    public async Task FileMenuUsesModelPurposeAndRejectsReplacementBeforeCommit() => await session.Dispatch(async () =>
    {
        var root = temp.CreateSubdirectory("models").FullName;
        var path = Path.Combine(root, "actor.pmx");
        byte[] bytes = PmxWriter.ToBytes(MorphApplicationTests.Model([]));
        File.WriteAllBytes(path, bytes);
        var catalog = OpenCatalog();
        var registered = catalog.AddLocalRoot(root, cancellationToken: Token);
        catalog.ScanLocalRoot(registered.RootId, cancellationToken: Token);

        using var shell = new EditorShellViewModel();
        var owner = new Editor(catalog);
        var viewport = owner.FindControl<EditorViewportHost>("SceneViewport")!;
        viewport.IsVisible = false;
        viewport.IsSuspended = true;
        owner.DataContext = shell;
        owner.Show();
        try
        {
            var document = shell.Workspace.DocumentId;
            await ChooseModel(replace: true);
            Assert.Null(shell.Workspace.Session);
            Assert.Equal(EditorActivityState.Failed, shell.ActivityState);
            File.WriteAllBytes(path, bytes);
            await ChooseModel(replace: false);
            var actor = Assert.Single(shell.Workspace.Motions);
            Assert.Equal(ModelRole.Character, shell.Workspace.Session!.GetModelPurpose(actor.ObjectId).Role);
            Assert.Equal(document, shell.Workspace.DocumentId);
        }
        finally
        {
            owner.DataContext = null;
            foreach (var child in owner.OwnedWindows.ToArray()) child.Close();
            owner.Close();
            Dispatcher.UIThread.RunJobs();
        }

        return true;

        async Task ChooseModel(bool replace)
        {
            Dispatcher.UIThread.RunJobs();
            var menu = owner.FindControl<MenuItem>("AssetLibraryMenuItem")!;
            menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            var library = Assert.IsType<EditorAssetLibraryWindow>(Assert.Single(owner.OwnedWindows));
            await library.CurrentOperation;
            var use = library.GetVisualDescendants().OfType<Button>()
                .Single(b => Equals(b.Content, EditorLocalization.Text("Mda.Text.Library.Use")));
            Assert.True(use.IsEffectivelyEnabled);
            use.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await library.CurrentOperation;
            await UntilAsync(() => owner.OwnedWindows.Any(w => w.IsVisible && w != library));
            var purpose = Assert.Single(owner.OwnedWindows);
            var controls = purpose.GetVisualDescendants().OfType<Control>().ToList();
            Assert.Single(controls.OfType<RadioButton>(), b => b.Name == "ModelImportPurpose0").IsChecked = true;
            if (replace)
            {
                var changed = bytes.ToArray();
                changed[^1] ^= 1;
                File.WriteAllBytes(path, changed);
            }
            var apply = Assert.Single(controls.OfType<Button>(), b => b.Name == "ImportModelPurposeButton");
            Assert.True(apply.IsEffectivelyEnabled);
            apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (replace)
            {
                await UntilAsync(() => owner.OwnedWindows.Any(w => w.Title == EditorLocalization.Text("操作失败")));
                Assert.Single(owner.OwnedWindows).Close();
            }
            await UntilAsync(() => !shell.IsBusy && !owner.OwnedWindows.Any() &&
                (replace ? shell.ActivityState == EditorActivityState.Failed : shell.Workspace.Session is not null));
        }
    }, Token);

    private static async Task UntilAsync(Func<bool> ready)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        while (!ready())
        {
            await Task.Delay(10, timeout.Token);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private sealed class Editor(LocalAssetCatalogEngine catalog)
        : EditorWindow(false, new EditorPreferences { AutoSaveEnabled = false })
    {
        internal override LocalAssetCatalogEngine OpenCatalog() => catalog;
    }

    private LocalAssetCatalogEngine OpenCatalog() => new(Path.Combine(temp.FullName, "library"));

    private sealed class Library(LocalAssetCatalogEngine catalog, EditorAssetThumbnail previews)
        : EditorAssetLibraryWindow(catalog, previews)
    {
        internal required string Folder { get; set; }
        internal string? FilePath { get; init; }
        internal override Task<string?> SelectFileAsync() => Task.FromResult(FilePath);
        internal Func<bool> Confirm { get; set; } = () => false;
        internal (string, string) Proposal { get; private set; }
        internal ListBox Assets => this.GetVisualDescendants().OfType<ListBox>().Single();
        internal override Task<string?> SelectFolderAsync(string title) => Task.FromResult<string?>(Folder);

        internal override Task<bool> ConfirmAsync(string source, string target)
        {
            Proposal = (source, target);
            return Task.FromResult(Confirm());
        }

        internal Button ButtonFor(string key) => this.GetVisualDescendants().OfType<Button>()
            .Single(button => Equals(button.Content, EditorLocalization.Text("Mda.Text.Library." + key)));

        internal async Task Click(string key, Type? expectedError = null)
        {
            var button = ButtonFor(key);
            Assert.True(button.IsEffectivelyEnabled, key);
            var previous = CurrentOperation;
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.NotSame(previous, CurrentOperation);
            await CurrentOperation;
            if (expectedError is null) Assert.Null(LastError);
            else Assert.IsType(expectedError, LastError);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await Task.Run(session.Dispose).ConfigureAwait(false);
        temp.Delete(recursive: true);
    }
}
