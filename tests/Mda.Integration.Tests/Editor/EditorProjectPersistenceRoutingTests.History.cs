// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mda.App;
using Mda.App.Controls;
using Yukiori.Application;
using Yukiori.Application.History;
using Yukiori.Formats;
using Xunit;

namespace Mda.Integration.Tests;

public sealed partial class EditorProjectPersistenceRoutingTests
{
    private static VmdMotion VersionMotion(float x, byte control = 16)
    {
        byte[] curve = new byte[64];
        curve[48] = control;
        curve[52] = 92;
        curve[56] = 104;
        curve[60] = 119;
        return new VmdMotion
        {
            ModelName = "version",
            BoneKeyframes = [new() { BoneName = "root", Frame = 10, Translation = new Vector3(x, 0, 0), Interpolation = curve }]
        };
    }

    private static void OpenVersion(EditorProjectVersions versions, CheckpointId source)
    {
        using var prepared = versions.Prepare(source, Token);
        prepared.Adopt(Token, recovered: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProjectHistoryReopensChosenVersionWithMissingPluginAndSourceRemoved(bool classic)
    {
        using var files = new Fixture();
        EditorProjectWorkspace Create() => classic ? files.Workspace()
            : new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        string original = files.Path(classic ? "source.pmc" : "source.pma");
        CheckpointManifest chosen;
        byte[] saved;
        const string data = "{\"counter\":19,\"unknown\":[true,null]}";
        using (var workspace = Create())
        {
            var id = files.AddModel(workspace);
            workspace.CommitMotion(id, VersionMotion(14));
            await workspace.PluginStorageBackend.WriteOptionalExtensionJsonAsync(Note, data, Token);
            await workspace.PluginStorageBackend.WriteAdditionalResourceAsync(Standard, Payload, Token);
            workspace.Save(original, Token);
            saved = File.ReadAllBytes(original);
            var versions = new EditorProjectVersions(workspace, files.DirectoryPath);
            chosen = await versions.RecordAsync("first", Token);
            Assert.False(workspace.IsDirty);
            workspace.CommitMotion(id, VersionMotion(28));
            await workspace.PluginStorageBackend.WriteAdditionalResourceAsync(Standard, new byte[] { 8 }, Token);
            var latest = await versions.RecordAsync("second", Token);
            Assert.True(workspace.IsDirty);
            Assert.Equal(original, workspace.ProjectPath);
            Assert.Equal(latest.Id, versions.Head);
            Assert.Contains(chosen.Entries, e => e.Key.StartsWith("blobs/", StringComparison.Ordinal) &&
                latest.Entries.Any(other => e.BlobSha256 == other.BlobSha256));
        }

        File.Delete(files.Path("model.pmx"));
        using var reopened = Create();
        var history = new EditorProjectVersions(reopened, files.DirectoryPath);
        Assert.Equal(2, history.Versions.Count);
        OpenVersion(history, chosen.Id);
        Assert.True(reopened.IsDirty);
        Assert.Null(reopened.ProjectPath);
        Assert.False(reopened.CanUndo);
        Assert.Equal(14, Assert.Single(Assert.Single(reopened.Motions).Motion.BoneKeyframes).Translation.X);
        Assert.Equal(data, await reopened.PluginStorageBackend.ReadOptionalExtensionJsonAsync(Note, Token));
        Assert.Equal(Payload, await reopened.PluginStorageBackend.ReadAdditionalResourceAsync(Standard, Token));
        Assert.Equal(saved, File.ReadAllBytes(original));
    }

    [Theory]
    [InlineData(MergeResolutionChoice.TakeSource, 68)]
    [InlineData(MergeResolutionChoice.KeepTarget, 25)]
    public async Task ProjectHistoryConflictRequiresDecisionAndPreservesOtherActor(MergeResolutionChoice choice, int expected)
    {
        using var files = new Fixture();
        using var w = new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        Guid a = files.AddModel(w);
        Guid b = files.AddModel(w);
        w.CommitMotion(a, VersionMotion(15));
        w.CommitMotion(b, VersionMotion(20));
        var versions = new EditorProjectVersions(w, files.DirectoryPath);
        var root = await versions.RecordAsync("base", Token);
        versions.Fork("other", root.Id, Token);
        w.CommitMotion(a, VersionMotion(15, 25));
        w.CommitMotion(b, VersionMotion(21));
        var target = await versions.RecordAsync("local", Token);
        versions.Switch("other", Token);
        w.CommitMotion(a, VersionMotion(15, 68));
        w.CommitMotion(b, VersionMotion(22));
        var source = await versions.RecordAsync("incoming", Token);
        versions.Switch("main", Token);
        var changes = versions.MotionChanges(target.Id, source.Id);
        Assert.Equal(2, changes.Count);
        var key = changes.Single(c => c.Key == a.ToString("N")).EntryKey;
        var conflict = Assert.Single(versions.Plan(target.Id, source.Id, key).UnresolvedConflicts);
        Assert.Equal(MergeConflictKind.ModifyModify, conflict.Kind);
        var before = w.DocumentId;
        var index = files.Path(".mda-history.pma/index.json");
        var bytes = File.ReadAllBytes(index);
        Assert.Throws<HistoryMergeConflictException>(() =>
            versions.Merge("main", target.Id, source.Id, key, null, "blocked", Token));
        Assert.Equal(bytes, File.ReadAllBytes(index));
        Assert.Equal(target.Id, versions.Head);
        var merged = versions.Merge("main", target.Id, source.Id, key, choice, "chosen", Token);
        Assert.Equal(new[] { target.Id, source.Id }, merged.ParentIds);
        Assert.Equal(before, w.DocumentId);
        Assert.Equal(22, w.Motions.Single(m => m.ObjectId == b).Motion.BoneKeyframes.Single().Translation.X);
        Assert.Throws<InvalidOperationException>(() =>
            versions.Merge("main", target.Id, source.Id, key, choice, "stale", Token));
        Assert.Equal(merged.Id, versions.Head);

        using var reopened = new EditorProjectWorkspace { PackageCacheDirectory = files.Path("second") };
        OpenVersion(new EditorProjectVersions(reopened, files.DirectoryPath), merged.Id);
        void CheckSelection()
        {
            var actor = reopened.Motions.Single(m => m.ObjectId == a);
            Assert.Equal(15, Assert.Single(actor.Motion.BoneKeyframes).Translation.X);
            Assert.Equal(expected, actor.Motion.BoneKeyframes[0].Interpolation[48]);
            Assert.Equal(21, reopened.Motions.Single(m => m.ObjectId == b).Motion.BoneKeyframes.Single().Translation.X);
        }
        CheckSelection();
        string copy = files.Path("merged.pma");
        reopened.Save(copy, Token);
        reopened.New();
        reopened.Open(copy, Token);
        CheckSelection();
        var afterSave = new EditorProjectVersions(reopened, files.DirectoryPath);
        using var restored = afterSave.PrepareMotionCopy(merged.Id, root.Id, key, Token);
        restored.Adopt(Token, recovered: true);
        Assert.Equal(16, reopened.Motions.Single(m => m.ObjectId == a).Motion.BoneKeyframes.Single().Interpolation[48]);
        Assert.Equal(21, reopened.Motions.Single(m => m.ObjectId == b).Motion.BoneKeyframes.Single().Translation.X);
        Assert.Equal(merged.Id, new EditorProjectVersions(reopened, files.DirectoryPath).Head);
        Assert.Null(reopened.ProjectPath);
        Assert.True(reopened.IsDirty);
    }

    [Fact]
    public async Task ProjectHistoryUncontestedMergeRejectsAnotherProjectInSameDirectory()
    {
        using var files = new Fixture();
        using var w = new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        Guid actor = files.AddModel(w);
        w.CommitMotion(actor, VersionMotion(11));
        var versions = new EditorProjectVersions(w, files.DirectoryPath);
        var target = await versions.RecordAsync("first", Token);
        versions.Fork("solo", target.Id, Token);
        versions.Switch("solo", Token);
        w.CommitMotion(actor, VersionMotion(23));
        var source = await versions.RecordAsync("next", Token);
        versions.Switch("main", Token);
        var key = Assert.Single(versions.MotionChanges(target.Id, source.Id)).EntryKey;
        var plan = versions.Plan(target.Id, source.Id, key);
        Assert.False(plan.HasConflicts);
        Assert.Single(plan.AppliedSourceChanges);
        var merged = versions.Merge("main", target.Id, source.Id, key, null, "apply", Token);

        w.New();
        files.AddModel(w);
        var mismatch = await Assert.ThrowsAsync<EditorLocalizedInvalidOperationException>(
            () => versions.RecordAsync("different", Token));
        Assert.Equal(EditorLocalization.Text("Mda.Text.Versions.Mismatch"), mismatch.Message);
        var reopened = new EditorProjectVersions(w, files.DirectoryPath);
        Assert.Equal(merged.Id, reopened.Head);
        Assert.Equal(3, reopened.Versions.Count);
        OpenVersion(reopened, merged.Id);
        Assert.Equal(23, Assert.Single(w.Motions).Motion.BoneKeyframes.Single().Translation.X);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProjectHistoryRecordRequiresTheDisplayedParentWithoutImportingStaleData(bool differentProject)
    {
        using var files = new Fixture();
        using var second = new Fixture();
        using var a = new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        using var b = new EditorProjectWorkspace { PackageCacheDirectory = second.Path("cache") };
        var actor = files.AddModel(a);
        a.CommitMotion(actor, VersionMotion(14));
        b.CommitMotion(second.AddModel(b), VersionMotion(28));
        var first = new EditorProjectVersions(a, files.DirectoryPath);
        var stale = new EditorProjectVersions(differentProject ? b : a, files.DirectoryPath);
        Assert.Null(stale.Head);
        var one = await first.RecordAsync("one", Token);
        if (!differentProject) stale = new EditorProjectVersions(a, files.DirectoryPath);
        a.CommitMotion(actor, VersionMotion(19));
        var two = await first.RecordAsync("two", Token);
        Assert.Equal(one.Id, Assert.Single(two.ParentIds));
        a.CommitMotion(actor, VersionMotion(37));
        var root = files.Path(".mda-history.pma");
        string[] Artifacts() => Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();
        var paths = Artifacts();
        byte[] index = File.ReadAllBytes(Path.Combine(root, "index.json"));
        await Assert.ThrowsAsync<HistoryViewChangedException>(() => stale.RecordAsync("blocked", Token));
        await Assert.ThrowsAsync<HistoryViewChangedException>(() => stale.RecordAsync("still blocked", Token));
        Assert.Equal(index, File.ReadAllBytes(Path.Combine(root, "index.json")));
        Assert.Equal(paths, Artifacts());
        var fresh = new EditorProjectVersions(a, files.DirectoryPath);
        Assert.Equal(two.Id, fresh.Head);
        Assert.Equal(2, fresh.Versions.Count);
        Assert.Equal(two.Id, Assert.Single((await fresh.RecordAsync("three", Token)).ParentIds));
    }

    private static string MotionObjectPath(Fixture files, CheckpointManifest version)
    {
        var sha = version.Entries.Single(e => e.Domain == ProjectHistoryDomain.Motion).BlobSha256;
        return files.Path(Path.Combine(".mda-history.pma", "objects", "sha256", sha[..2], sha));
    }

    [Fact]
    public async Task ProjectHistoryMissingAncestorKeepsVerifiedHeadReadableAndRejectsWritesUntilReopened()
    {
        using var files = new Fixture();
        using var w = new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        var actor = files.AddModel(w);
        var writer = new EditorProjectVersions(w, files.DirectoryPath);
        w.CommitMotion(actor, VersionMotion(14));
        var first = await writer.RecordAsync("first", Token);
        w.CommitMotion(actor, VersionMotion(28));
        var latest = await writer.RecordAsync("intact", Token);
        string path = MotionObjectPath(files, first);
        var original = File.ReadAllBytes(path);
        File.WriteAllBytes(path, [0, 1]);
        string root = files.Path(".mda-history.pma");
        string[] Artifacts() => Directory.GetFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).ToArray();
        var paths = Artifacts();
        var index = File.ReadAllBytes(Path.Combine(root, "index.json"));
        var reader = new EditorProjectVersions(w, files.DirectoryPath);
        Assert.True(reader.Incomplete);
        Assert.False(reader.UsedFallback);
        Assert.Equal(latest.Id, Assert.Single(reader.Versions).Id);
        Assert.Throws<KeyNotFoundException>(() => OpenVersion(reader, first.Id));
        w.CommitMotion(actor, VersionMotion(42));
        await Assert.ThrowsAsync<HistoryViewChangedException>(() => writer.RecordAsync("late", Token));
        await Assert.ThrowsAsync<HistoryViewChangedException>(() => reader.RecordAsync("blocked", Token));
        var reopened = new EditorProjectVersions(w, files.DirectoryPath);
        Assert.Equal(latest.Id, reopened.Head);
        OpenVersion(reopened, latest.Id);
        Assert.Equal(28, Assert.Single(w.Motions).Motion.BoneKeyframes.Single().Translation.X);
        Assert.True(w.IsDirty);
        Assert.Null(w.ProjectPath);
        Assert.Equal(paths, Artifacts());
        Assert.Equal(index, File.ReadAllBytes(Path.Combine(root, "index.json")));

        File.WriteAllBytes(path, original);
        await Assert.ThrowsAsync<HistoryViewChangedException>(() => reader.RecordAsync("still blocked", Token));
        var restored = new EditorProjectVersions(w, files.DirectoryPath);
        Assert.Equal([latest.Id, first.Id], restored.Versions.Select(v => v.Id).ToArray());
        OpenVersion(restored, first.Id);
        Assert.Equal(14, Assert.Single(w.Motions).Motion.BoneKeyframes.Single().Translation.X);
        Assert.Equal(latest.Id, Assert.Single((await restored.RecordAsync("after repair", Token)).ParentIds));
    }

    [Fact]
    public async Task ProjectHistoryRecordRejectsARecoveryThatStartedAfterOpen()
    {
        using var files = new Fixture();
        using var w = new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        var actor = files.AddModel(w);
        w.CommitMotion(actor, VersionMotion(17));
        var writer = new EditorProjectVersions(w, files.DirectoryPath);
        var first = await writer.RecordAsync("base", Token);
        w.CommitMotion(actor, VersionMotion(23));
        var latest = await writer.RecordAsync("new", Token);
        string primary = files.Path(".mda-history.pma/index.json");
        byte[] validIndex = File.ReadAllBytes(primary);
        File.WriteAllText(primary, "{");
        await Assert.ThrowsAsync<HistoryViewChangedException>(() => writer.RecordAsync("stale", Token));
        Assert.Equal("{", File.ReadAllText(primary));
        var recovery = new EditorProjectVersions(w, files.DirectoryPath);
        Assert.True(recovery.UsedFallback);
        Assert.Equal(first.Id, recovery.Head);
        await Assert.ThrowsAsync<HistoryViewChangedException>(() => recovery.RecordAsync("unconfirmed", Token));
        File.WriteAllBytes(primary, validIndex);
        Assert.Throws<HistoryViewChangedException>(() => recovery.RepairIndex(Token));
        Assert.Equal(validIndex, File.ReadAllBytes(primary));
        var reopened = new EditorProjectVersions(w, files.DirectoryPath);
        Assert.Equal(latest.Id, reopened.Head);
        OpenVersion(reopened, latest.Id);
        Assert.Equal(23, Assert.Single(w.Motions).Motion.BoneKeyframes.Single().Translation.X);
    }

    [Fact]
    public async Task ProjectHistoryTruncatedIndexRecoversAndDamagedBlobNeverReplacesDocument()
    {
        using var files = new Fixture();
        using var w = new EditorProjectWorkspace { PackageCacheDirectory = files.Path("cache") };
        var id = files.AddModel(w);
        w.CommitMotion(id, VersionMotion(17));
        var history = new EditorProjectVersions(w, files.DirectoryPath);
        var previous = await history.RecordAsync("safe", Token);
        w.CommitMotion(id, VersionMotion(31));
        await history.RecordAsync("new", Token);
        var root = files.Path(".mda-history.pma");
        File.WriteAllText(Path.Combine(root, "index.json"), "{\"schemaVersion\":");
        File.WriteAllText(Path.Combine(root, "index.json.tmp.interrupted"), "not committed");
        var recovered = new EditorProjectVersions(w, files.DirectoryPath);
        Assert.True(recovered.UsedFallback);
        Assert.Equal(previous.Id, recovered.Head);
        OpenVersion(recovered, previous.Id);
        Assert.Equal(17, Assert.Single(w.Motions).Motion.BoneKeyframes.Single().Translation.X);
        recovered.RepairIndex(Token);
        var repaired = new EditorProjectVersions(w, files.DirectoryPath);
        Assert.False(repaired.UsedFallback);
        Assert.Equal(previous.Id, repaired.Head);
        var session = w.Session;
        var document = w.DocumentId;
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => repaired.RecordAsync("cancel", cancelled.Token));
        Assert.Equal(previous.Id, repaired.Head);
        string hash = previous.Entries.Single(e => e.Domain == ProjectHistoryDomain.Motion).BlobSha256;
        File.WriteAllBytes(Path.Combine(root, "objects", "sha256", hash[..2], hash), [0, 1]);
        Assert.Throws<InvalidDataException>(() => OpenVersion(repaired, previous.Id));
        Assert.Same(session, w.Session);
        Assert.Equal(document, w.DocumentId);
        Assert.True(w.IsDirty);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    public Task ProjectHistoryWindowOpensChosenCopyThroughEditor(bool conflict, bool repair, bool interrupted) =>
        ReviewVersionsAsync(conflict, repair, interrupted, damageAncestor: false);

    [Fact]
    public Task ProjectHistoryWindowRejectsMergeAfterAncestorDamageAndOpensIntactCopy() =>
        ReviewVersionsAsync(conflict: true, repair: false, interrupted: false, damageAncestor: true);

    private async Task ReviewVersionsAsync(bool conflict, bool repair, bool interrupted, bool damageAncestor) =>
        await dispatcher.Dispatch(async () =>
    {
        using var files = new Fixture();
        using var shell = new EditorShellViewModel();
        var w = shell.Workspace;
        w.PackageCacheDirectory = files.Path("cache");
        var id = files.AddModel(w);
        w.CommitMotion(id, VersionMotion(13));
        var history = new EditorProjectVersions(w, files.DirectoryPath);
        var earlier = await history.RecordAsync("earlier", Token);
        if (conflict) history.Fork("other", earlier.Id, Token);
        w.CommitMotion(id, VersionMotion(27));
        var later = await history.RecordAsync("later", Token);
        if (conflict)
        {
            history.Switch("other", Token);
            w.CommitMotion(id, VersionMotion(39));
            await history.RecordAsync("incoming", Token);
            history.Switch("main", Token);
            w.CommitMotion(id, VersionMotion(27));
        }
        if (repair && !interrupted) File.WriteAllText(files.Path(".mda-history.pma/index.json"), "{");
        w.Save(files.Path("original.pma"), Token);
        shell.RefreshWorkspace(id);
        var window = new EditorWindow(false, new EditorPreferences { AutoSaveEnabled = false }) { DataContext = shell };
        var viewport = window.FindControl<EditorViewportHost>("SceneViewport")!;
        viewport.IsSuspended = true;
        viewport.IsVisible = false;
        try
        {
            window.Show();
            Assert.NotNull(window.FindControl<MenuItem>("ProjectHistoryMenu"));
            var review = window.ReviewProjectHistoryAsync(files.DirectoryPath);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            async Task<Window> NextDialog()
            {
                while (!window.OwnedWindows.Any() && !review.IsCompleted)
                    await Task.Delay(20, timeout.Token);
                if (review.IsCompleted) await review;
                return Assert.Single(window.OwnedWindows);
            }
            static T Control<T>(Window owner, string name) where T : Control =>
                owner.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);
            static void Click(Button button)
            {
                Assert.True(button.IsVisible && button.IsEnabled);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            EditorProjectVersions Reopen() => new(w, files.DirectoryPath);
            var dialog = Assert.IsType<EditorProjectHistoryWindow>(await NextDialog());
            if (interrupted)
            {
                Assert.Equal(2, Control<ListBox>(dialog, "HistoryVersions").ItemCount);
                File.WriteAllText(files.Path(".mda-history.pma/index.json"), "{");
                Control<TextBox>(dialog, "HistoryLabel").Text = "not saved";
                Dispatcher.UIThread.RunJobs();
                Click(Control<Button>(dialog, "HistoryRecord"));
                var failure = await NextDialog();
                Assert.Contains(failure.GetVisualDescendants().OfType<TextBlock>(),
                    text => text.Text == EditorLocalization.Text("Mda.Text.Versions.Changed"));
                Click(failure.GetVisualDescendants().OfType<Button>().Single(b => b.IsCancel));
                dialog = Assert.IsType<EditorProjectHistoryWindow>(await NextDialog());
                Assert.Equal("{", File.ReadAllText(files.Path(".mda-history.pma/index.json")));
            }
            var list = Control<ListBox>(dialog, "HistoryVersions");
            if (damageAncestor)
            {
                list.SelectedIndex = 0;
                File.WriteAllBytes(MotionObjectPath(files, earlier), [0, 1]);
                Click(Control<Button>(dialog, "HistoryMerge"));
                var failure = await NextDialog();
                Assert.Contains(failure.GetVisualDescendants().OfType<TextBlock>(),
                    text => text.Text == EditorLocalization.Text("Mda.Text.Versions.Changed"));
                Click(failure.GetVisualDescendants().OfType<Button>().Single(b => b.IsCancel));
                dialog = Assert.IsType<EditorProjectHistoryWindow>(await NextDialog());
                Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(),
                    text => text.Text == EditorLocalization.Text("Mda.Text.Versions.Incomplete"));
                Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<Button>(), b => b.Name == "HistoryRepair");
                list = Control<ListBox>(dialog, "HistoryVersions");
                Assert.Equal(2, list.ItemCount);
                list.SelectedIndex = 0;
                Control<TextBox>(dialog, "HistoryLabel").Text = "blocked";
                Control<ComboBox>(dialog, "HistoryBranches").SelectedItem = "other";
                Dispatcher.UIThread.RunJobs();
                foreach (string name in new[] { "HistoryRecord", "HistoryFork", "HistorySwitch", "HistoryMerge" })
                    Assert.False(Control<Button>(dialog, name).IsEnabled);
                Assert.Equal(later.Id, Reopen().Head);
            }
            else if (repair)
            {
                Assert.Equal(1, list.ItemCount);
                Assert.True(Reopen().UsedFallback);
                Click(Control<Button>(dialog, "HistoryRepair"));
                dialog = Assert.IsType<EditorProjectHistoryWindow>(await NextDialog());
                Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<Button>(), b => b.Name == "HistoryRepair");
                Assert.False(Reopen().UsedFallback);
                Assert.Equal(earlier.Id, Reopen().Head);
                Control<TextBox>(dialog, "HistoryLabel").Text = "after repair";
                Dispatcher.UIThread.RunJobs();
                Click(Control<Button>(dialog, "HistoryRecord"));
                dialog = Assert.IsType<EditorProjectHistoryWindow>(await NextDialog());
                var latest = Reopen().Versions.First();
                Assert.Equal("after repair", latest.Message);
                Assert.Equal(earlier.Id, Assert.Single(latest.ParentIds));
                Control<ListBox>(dialog, "HistoryVersions").SelectedIndex = 1;
            }
            else if (conflict)
            {
                Assert.Equal(3, list.ItemCount);
                foreach (bool cancel in new[] { true, false })
                {
                    Control<ListBox>(dialog, "HistoryVersions").SelectedIndex = 0;
                    Click(Control<Button>(dialog, "HistoryMerge"));
                    var prompt = await NextDialog();
                    var actions = prompt.GetVisualDescendants().OfType<Button>().ToArray();
                    Assert.Equal(3, actions.Length);
                    Click(cancel ? actions.Single(b => b.IsCancel) : actions.Single(b =>
                        Equals(b.Content, EditorLocalization.Text("Mda.Text.Versions.Take"))));
                    dialog = Assert.IsType<EditorProjectHistoryWindow>(await NextDialog());
                    if (cancel) Assert.Equal(later.Id, Reopen().Head);
                    Assert.Equal(cancel ? 3 : 4, Reopen().Versions.Count);
                }
            }
            else
            {
                Assert.Equal(2, list.ItemCount);
                list.SelectedIndex = 1;
                Assert.False(Control<Button>(dialog, "HistoryMerge").IsEnabled);
                Assert.True(Control<Button>(dialog, "HistoryOpenMotion").IsEnabled);
            }
            Assert.False(w.IsDirty);
            Assert.Equal(27, Assert.Single(w.Motions).Motion.BoneKeyframes.Single().Translation.X);
            Click(Control<Button>(dialog, repair ? "HistoryOpenMotion" : "HistoryOpen"));
            await review.WaitAsync(timeout.Token);
            Assert.True(w.IsDirty);
            Assert.Null(w.ProjectPath);
            Assert.Equal(conflict ? 39 : 13, Assert.Single(w.Motions).Motion.BoneKeyframes.Single().Translation.X);
        }
        finally
        {
            window.DataContext = null;
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
        return true;
    }, Token);
}
