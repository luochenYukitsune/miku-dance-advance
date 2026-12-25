// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.IO.Compression;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Mda.App;
using Mda.App.Controls;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Formats.Pmx.Editing;
using Yukiori.Rendering.D3D12;
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.D3D12;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class EditorCharacterAssetTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private readonly DirectoryInfo scratch = Directory.CreateTempSubdirectory();
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private SyntheticCreatorCorpus.CreatorCorpusBundle CreateActors() =>
        SyntheticCreatorCorpus.MaterializeCorpus(Path.Combine(scratch.FullName, "actors"));

    private static Guid Add(EditorProjectWorkspace workspace, string path, ModelRole role = ModelRole.Character) =>
        workspace.AddModel(path, EditorProjectWorkspace.LoadModelAsset(path, Token), role);

    private static EditorModelItem Current(EditorProjectWorkspace workspace, Guid id)
    {
        var item = workspace.Session!.Objects.Single(obj => obj.Id == id);
        return new(id, item.Name, item.SourcePath, item.Role, workspace.Motions.Single(m => m.ObjectId == id).Model);
    }

    [Fact]
    public async Task DockAppliesToSelectedActorAndRefreshesAfterProjectUndo() => await session.Dispatch(async () =>
    {
        var actors = CreateActors();
        using var shell = new EditorShellViewModel();
        var workspace = shell.Workspace;
        workspace.PackageCacheDirectory = Path.Combine(scratch.FullName, "cache");
        Guid lead = Add(workspace, actors.LeadPmxPath);
        Guid partner = Add(workspace, actors.PartnerPmxPath);
        Guid stage = Add(workspace, actors.StagePmxPath, ModelRole.Environment);
        shell.RefreshWorkspace(lead);
        var window = new EditorWindow(false, new EditorPreferences(), Path.Combine(scratch.FullName, "layout.json"));
        var viewport = window.FindControl<EditorViewportHost>("SceneViewport")!;
        viewport.IsVisible = false;
        try
        {
            window.DataContext = shell;
            window.Show();
            shell.Browser.HierarchyTab = 0;
            shell.Browser.SelectedBoneIndex = 0;
            shell.Animation.PositionX = 2.5m;
            var pose = Assert.Single(shell.Animation.SnapshotDrafts());
            Assert.Equal(2.5f, pose.Translation.X);
            shell.RequestWorkspaceMode(EditorWorkspaceMode.ModelEditing);
            Dispatcher.UIThread.RunJobs();
            var dock = Assert.IsType<EditorCharacterAssetDock>(window.FindControl<ContentControl>("ModelEditingDockSlot")!.Content);
            Assert.True(dock.IsEffectivelyVisible);
            var field = dock.FindControl<ComboBox>("Field")!;
            var element = dock.FindControl<ComboBox>("Element")!;
            var visible = dock.FindControl<CheckBox>("BoneVisible")!;
            var panel = dock.FindControl<ComboBox>("MorphPanel")!;
            var mass = dock.FindControl<TextBox>("Mass")!;
            void Apply()
            {
                var button = dock.FindControl<Button>("ApplyEdit")!;
                Assert.True(button.IsEffectivelyEnabled);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
            }

            var controller = new EditorBoneViewportController(shell, () => { });
            int SquareMarkers()
            {
                var snapshot = workspace.Session!.CaptureRenderSnapshot(controller.SnapshotRequests([]));
                var frame = new PreviewFrame(800, 600, snapshot.SourceFrame, snapshot.Scene, snapshot.Camera,
                    snapshot.Light, snapshot.SelfShadow)
                {
                    ResolvedCamera = new SceneCamera(new(0, 10, -40), new(0, 10, 0), Vector3.UnitY, 45, 0.1f, 100),
                    SceneInputs = snapshot.SceneInputs
                };
                var preview = controller.DecorateFrame(frame);
                Assert.Null(snapshot.Scene.EditorOverlay);
                return preview.Scene.EditorOverlay!.Lines.Count(line => line.Shape == ViewportOverlayShape.Square);
            }

            shell.Browser.SelectedBoneIndex = 0;
            element.SelectedIndex = 1;
            Assert.True(visible.IsChecked);
            int beforeHide = SquareMarkers();
            visible.IsChecked = false;
            Apply();
            Assert.False(Current(workspace, lead).PmxModel.Bones[1].Flags.HasFlag(PmxBoneFlags.Visible));
            Assert.Equal(beforeHide - 1, SquareMarkers());
            Assert.Equal(pose, Assert.Single(shell.Animation.SnapshotDrafts()));
            Assert.Equal(2.5m, shell.Animation.PositionX);
            Assert.True(workspace.Undo());
            Assert.Equal(beforeHide, SquareMarkers());
            Assert.Equal(pose, Assert.Single(shell.Animation.SnapshotDrafts()));
            Assert.Equal(2.5m, shell.Animation.PositionX);
            Assert.True(visible.IsChecked);
            Apply();
            Assert.True(workspace.Redo());
            Assert.False(visible.IsChecked);
            Assert.Equal(pose, Assert.Single(shell.Animation.SnapshotDrafts()));
            Assert.Equal(2.5m, shell.Animation.PositionX);
            field.SelectedIndex = 1;
            Assert.Equal(2, panel.SelectedIndex);
            var beforePanel = Current(workspace, lead).PmxModel;
            panel.SelectedIndex = 4;
            Apply();
            Assert.Equal(4, Current(workspace, lead).PmxModel.Morphs[0].ControlPanel);
            field.SelectedIndex = 2;
            element.SelectedIndex = 3;
            var before = Current(workspace, lead).PmxModel;
            mass.Text = "NaN";
            Apply();
            Assert.Same(before, Current(workspace, lead).PmxModel);
            Assert.Equal(EditorLocalization.Text("Mda.Text.CharEdit.Number"), dock.FindControl<TextBlock>("Feedback")!.Text);
            mass.Text = "2";
            Apply();
            Assert.Equal(2f, Current(workspace, lead).PmxModel.RigidBodies[3].Mass);
            Assert.Equal(3, element.SelectedIndex);
            var beforeSpring = Current(workspace, lead).PmxModel;
            field.SelectedIndex = 3;
            dock.FindControl<TextBox>("SpringX")!.Text = "1";
            dock.FindControl<TextBox>("SpringY")!.Text = "2";
            dock.FindControl<TextBox>("SpringZ")!.Text = "3";
            Apply();
            Assert.Equal(new Vector3(1, 2, 3), Current(workspace, lead).PmxModel.Joints[0].SpringTranslationFactor);

            // Each panel edit owns one project history step. Changing fields and invalid input own none.
            var afterSpring = Current(workspace, lead).PmxModel;
            foreach (var expected in new[] { beforeSpring, before, beforePanel })
            {
                Assert.True(workspace.Undo());
                Assert.Same(expected, Current(workspace, lead).PmxModel);
                Assert.Equal(pose, Assert.Single(shell.Animation.SnapshotDrafts()));
            }
            Assert.Equal(2, Current(workspace, lead).PmxModel.Morphs[0].ControlPanel);
            foreach (var expected in new[] { before, beforeSpring, afterSpring })
            {
                Assert.True(workspace.Redo());
                Assert.Same(expected, Current(workspace, lead).PmxModel);
                Assert.Equal(pose, Assert.Single(shell.Animation.SnapshotDrafts()));
            }
            shell.Browser.SelectedModel = shell.Browser.Models.Single(m => m.ObjectId == partner);
            Assert.Equal("0", dock.FindControl<TextBox>("SpringX")!.Text);
            Assert.Equal(0.35f, Current(workspace, partner).PmxModel.RigidBodies[3].Mass);
            shell.Browser.SelectedModel = shell.Browser.Models.Single(m => m.ObjectId == stage);
            Assert.False(dock.IsVisible);

            string project = Path.Combine(scratch.FullName, "duo.pma");
            workspace.Save(project, Token);
            workspace.Open(project, Token);
            shell.RefreshWorkspace(lead);
            Assert.True(dock.IsVisible);
            var selected = Assert.IsType<EditorModelItem>(dock.Character);
            Assert.Equal(lead, selected.ObjectId);
            string destination = Path.Combine(scratch.FullName, "duo", "lead.pmx");
            window.SaveFilePickerOverride = _ =>
            {
                shell.Browser.SelectedModel = shell.Browser.Models.Single(m => m.ObjectId == partner);
                return Task.FromResult<string?>(destination);
            };
            await Assert.ThrowsAsync<InvalidOperationException>(() => window.ExportCharacterAsync(selected));
            Assert.False(File.Exists(destination));
            shell.Browser.SelectedModel = selected;
            window.SaveFilePickerOverride = options =>
            {
                Assert.Equal("pmx", options.DefaultExtension);
                return Task.FromResult<string?>(destination);
            };
            await window.ExportCharacterAsync(selected);
            var exported = PmxReader.Read(destination);
            Assert.False(exported.Bones[1].Flags.HasFlag(PmxBoneFlags.Visible));
            Assert.Equal(4, exported.Morphs[0].ControlPanel);
            Assert.Equal(2f, exported.RigidBodies[3].Mass);
            Assert.Equal(new Vector3(1, 2, 3), exported.Joints[0].SpringTranslationFactor);
            Assert.Equal(0.35f, Current(workspace, partner).PmxModel.RigidBodies[3].Mass);
            Assert.False(workspace.IsDirty);
        }
        finally
        {
            typeof(EditorWindow).GetField("_closingConfirmed", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(window, true);
            viewport.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
        return true;
    }, Token);

    [Fact]
    public async Task LiveDraftsFollowOnlyTheEditedInstanceAcrossHistoryAndNeverFollowReplacement() =>
        await session.Dispatch(() =>
        {
            var actors = CreateActors();
            using var shell = new EditorShellViewModel();
            var workspace = shell.Workspace;
            var shared = EditorProjectWorkspace.LoadModelAsset(actors.LeadPmxPath, Token);
            Guid first = workspace.AddModel(actors.LeadPmxPath, shared, ModelRole.Character);
            Guid second = workspace.AddModel(actors.LeadPmxPath, shared, ModelRole.Character);
            shell.RefreshWorkspace(second);
            shell.Browser.SelectedBoneIndex = 0;
            shell.Animation.PositionX = -2m;
            shell.RefreshWorkspace(first);
            shell.Browser.SelectedBoneIndex = 0;
            shell.Animation.PositionX = 3m;
            shell.CurrentFrame = 8;
            shell.Browser.HierarchyTab = 1;
            shell.Browser.SelectedMorphIndex = 0;
            shell.Animation.MorphWeight = 0.25m;
            Assert.True(workspace.SetMorphPanel(Current(workspace, first), 0, 4));
            Assert.Equal(0.25f, Assert.Single(shell.Animation.SnapshotDrafts()).MorphWeight);

            // A history replay must follow live drafts, not restore the pre-edit snapshot.
            shell.Animation.MorphWeight = 0.75m;
            shell.CurrentFrame = 12;
            shell.Animation.MorphWeight = 0.5m;
            Assert.True(workspace.Undo());
            CheckLiveDrafts();
            Assert.True(workspace.Redo());
            CheckLiveDrafts();

            var replacement = EditorProjectWorkspace.LoadModelAsset(actors.PartnerPmxPath, Token);
            var plan = workspace.Session!.PrepareModelReplacement(first, actors.PartnerPmxPath, replacement, Token);
            workspace.ApplyModelReplacement(plan, false, false, Token);
            Assert.Equal(second, Assert.Single(shell.Animation.SnapshotDrafts()).ObjectId);
            shell.CurrentFrame = 8;
            Assert.Empty(shell.Animation.SnapshotDrafts());
            return true;

            void CheckLiveDrafts()
            {
                shell.CurrentFrame = 12;
                Assert.Equal(0.5f, Assert.Single(shell.Animation.SnapshotDrafts()).MorphWeight);
                shell.CurrentFrame = 8;
                Assert.Equal(0.75f, Assert.Single(shell.Animation.SnapshotDrafts()).MorphWeight);
                shell.CurrentFrame = 0;
                var poses = shell.Animation.SnapshotDrafts().ToDictionary(pose => pose.ObjectId);
                Assert.Equal(3f, poses[first].Translation.X);
                Assert.Equal(-2f, poses[second].Translation.X);
            }
        }, Token);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CharacterExportBlanksIdleSlotWithoutCopyingItsBytes(bool reopen)
    {
        var actors = CreateActors();
        const string idle = "unused.png";
        string original = actors.LeadPmxPath;
        var model = PmxModelCloner.CloneWith(actors.LeadModel, textures: [.. actors.LeadModel.Textures, idle]);
        File.WriteAllBytes(original, PmxWriter.ToBytes(model));
        File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(original)!, idle), [1, 2, 3]);
        using var workspace = new EditorProjectWorkspace { PackageCacheDirectory = Path.Combine(scratch.FullName, "cache") };
        Guid id = Add(workspace, original);
        Assert.True(workspace.SetMorphPanel(Current(workspace, id), 0, 4));
        if (reopen)
        {
            string path = Path.Combine(scratch.FullName, "idle.pma");
            workspace.Save(path, Token);
            workspace.Open(path, Token);
        }
        var item = Current(workspace, id);
        string output = Path.Combine(scratch.FullName, "out");
        var result = await workspace.ExportCharacterAsync(item, Path.Combine(output, "edited.pmx"), Token);
        Assert.False(File.Exists(Path.Combine(output, idle)));
        Assert.Equal(reopen ? "" : idle, item.PmxModel.Textures[^1]);
        var copy = PmxReader.Read(result.OutputPath);
        Assert.Equal(4, copy.Morphs[0].ControlPanel);
        Assert.Equal(model.Textures.Count, copy.Textures.Count);
        Assert.Equal("", copy.Textures[^1]);
        Assert.Equal(model.Materials.Select(m => m.TextureIndex), copy.Materials.Select(m => m.TextureIndex));
    }

    [Fact]
    public async Task PmaRetainsOriginalAndExportsEditedPmxWithTexturesWithoutSourceDirectory()
    {
        var actors = CreateActors();
        string project = Path.Combine(scratch.FullName, "edited.pma");
        string destination = Path.Combine(scratch.FullName, "export", "actor.pmx");
        var original = File.ReadAllBytes(actors.LeadPmxPath);
        var textures = actors.LeadModel.Textures.Select(name =>
            File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(actors.LeadPmxPath)!, name))).ToArray();
        Guid id;
        using (var workspace = new EditorProjectWorkspace())
        {
            id = Add(workspace, actors.LeadPmxPath);
            workspace.CommitMotion(id, new VmdMotion
            {
                MorphKeyframes = [MorphApplicationTests.Key("まばたき", 0, 0), MorphApplicationTests.Key("まばたき", 5, 1)]
            });
            var scene = workspace.Session!;
            int eye = actors.LeadModel.Morphs[0].PositionOffsets[0].VertexIndex;
            var neutral = scene.Seek(0, Token).Surface.Snapshot.Vertices[eye].Position;
            var frame = scene.Seek(5, Token);
            var blink = frame.Surface.Snapshot.Vertices[eye].Position;
            Assert.True(blink.Y < neutral.Y);
            var before = Current(workspace, id);
            Assert.True(workspace.SetBoneVisibility(before, 0, false));
            Assert.NotSame(frame, scene.Frame);
            Assert.Equal(5d, scene.CurrentFrame);
            Assert.Equal(blink, scene.Frame.Surface.Snapshot.Vertices[eye].Position);
            Assert.Throws<InvalidOperationException>(() => workspace.SetMorphPanel(before, 0, 4));
            Assert.True(workspace.SetMorphPanel(Current(workspace, id), 0, 4));
            Assert.True(workspace.SetRigidBodyMass(Current(workspace, id), 3, 2f));
            Assert.True(workspace.SetJointSpring(Current(workspace, id), 0, new(1, 2, 3)));
            Assert.True(workspace.Undo());
            Assert.Equal(Vector3.Zero, Current(workspace, id).PmxModel.Joints[0].SpringTranslationFactor);
            Assert.Equal(2f, Current(workspace, id).PmxModel.RigidBodies[3].Mass);
            Assert.True(workspace.Redo());
            AssertEdited(Current(workspace, id).PmxModel);
            workspace.Save(project, Token);
            Assert.False(workspace.IsDirty);
        }
        Assert.Equal(original, File.ReadAllBytes(actors.LeadPmxPath));
        using (var zip = ZipFile.OpenRead(project))
        {
            using var stream = zip.GetEntry("manifest.json")!.Open();
            using var header = JsonDocument.Parse(stream);
            var version = header.RootElement.GetProperty("models")[0];
            Assert.NotEqual(version.GetProperty("originalModelPath").GetString(), version.GetProperty("editedModelPath").GetString());
            var source = version.GetProperty("originalSourcePath").GetString();
            var row = header.RootElement.GetProperty("files").EnumerateArray().Single(r => r.GetProperty("path").GetString() == source);
            using var raw = zip.GetEntry("blobs/" + row.GetProperty("sha256").GetString())!.Open();
            using var bytes = new MemoryStream();
            raw.CopyTo(bytes);
            Assert.Equal(original, bytes.ToArray());
        }
        Directory.Move(actors.RootDirectory, Path.Combine(scratch.FullName, "moved"));
        using var reopened = new EditorProjectWorkspace { PackageCacheDirectory = Path.Combine(scratch.FullName, "cache") };
        reopened.Open(project, Token);
        var selected = Current(reopened, id);
        AssertEdited(selected.PmxModel);
        var keys = Assert.Single(reopened.Motions).Motion.MorphKeyframes;
        Assert.Equal(2, keys.Count);
        Assert.All(keys, key => Assert.Equal("まばたき", key.MorphName));
        Assert.Equal(5u, keys[1].Frame);
        Assert.Equal(1f, keys[1].Weight);
        var result = await reopened.ExportCharacterAsync(selected, destination, Token);
        Assert.True(result.ReadBackVerified);
        var exported = PmxReader.Read(destination);
        AssertEdited(exported);
        Assert.Equal(textures.Length, exported.Textures.Count);
        for (int i = 0; i < textures.Length; i++)
            Assert.Equal(textures[i], File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(destination)!, exported.Textures[i])));
        Assert.False(reopened.IsDirty);
    }

    private static void AssertEdited(PmxModel model)
    {
        Assert.Equal(PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate | PmxBoneFlags.AllowControl, model.Bones[0].Flags);
        Assert.Equal(4, model.Morphs[0].ControlPanel);
        Assert.Equal(2f, model.RigidBodies[3].Mass);
        Assert.Equal(new Vector3(1, 2, 3), model.Joints[0].SpringTranslationFactor);
    }

    [Fact]
    public async Task InvalidEditsAndMissingTexturesLeaveHistoryAndOriginalIntact()
    {
        var actors = CreateActors();
        using var workspace = new EditorProjectWorkspace();
        Guid id = Add(workspace, actors.LeadPmxPath);
        var target = Current(workspace, id);
        var original = File.ReadAllBytes(target.SourcePath);
        Assert.True(workspace.SetBoneVisibility(target, 0, false));
        Assert.True(workspace.Undo());
        var current = Current(workspace, id);
        Assert.Throws<ArgumentException>(() => workspace.SetRigidBodyMass(current, 3, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => workspace.SetMorphPanel(current, 0, 5));
        Assert.Throws<ArgumentException>(() => workspace.SetJointSpring(current, 0, new(float.NaN, 0, 0)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => workspace.ExportCharacterAsync(current, target.SourcePath, Token));
        string cancelled = Path.Combine(scratch.FullName, "cancelled.pmx");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            workspace.ExportCharacterAsync(current, cancelled, new CancellationToken(canceled: true)));
        Assert.False(File.Exists(cancelled));
        string texture = Path.Combine(Path.GetDirectoryName(target.SourcePath)!, target.PmxModel.Textures[0]);
        File.Move(texture, texture + ".moved");
        string destination = Path.Combine(scratch.FullName, "export", "actor.pmx");
        await Assert.ThrowsAsync<InvalidOperationException>(() => workspace.ExportCharacterAsync(current, destination, Token));
        Assert.False(File.Exists(destination));
        Assert.Equal(original, File.ReadAllBytes(target.SourcePath));
        Assert.Same(current.PmxModel, Current(workspace, id).PmxModel);
        Assert.True(workspace.Redo());
        Assert.False(Current(workspace, id).PmxModel.Bones[0].Flags.HasFlag(PmxBoneFlags.Visible));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReloadChecksOnlyItsTargetModelAtCommit(bool sameActor)
    {
        string path = Path.Combine(scratch.FullName, "shared.pmx");
        var model = EditorRecoveryPmaIntegrationTests.Model();
        File.WriteAllBytes(path, PmxWriter.ToBytes(model));
        using var workspace = new EditorProjectWorkspace();
        var asset = EditorProjectWorkspace.LoadModelAsset(path, Token);
        var a = workspace.AddModel(path, asset, ModelRole.Character);
        var b = workspace.AddModel(path, asset, ModelRole.Character);
        var edited = Current(workspace, sameActor ? a : b);
        Assert.Same(Current(workspace, a).PmxModel, Current(workspace, b).PmxModel);
        var disk = new PmxMaterialEditPatch { MaterialChanges = [new() { MaterialIndex = 0, Alpha = .5f }] }.Apply(model);
        File.WriteAllBytes(path, PmxWriter.ToBytes(disk));
        workspace.BeforeMaterialReloadCommitHook = () =>
        {
            Assert.True(workspace.SetBoneVisibility(edited, 0, true));
            return Task.CompletedTask;
        };
        var reload = workspace.ReloadModelMaterialsAsync(a, Token);
        if (sameActor)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => reload);
            Assert.Equal(EditorLocalization.Text("Mda.Text.Materials.ReloadStale"), error.Message);
        }
        else
        {
            await reload;
            Assert.Equal(.5f, Current(workspace, a).PmxModel.Materials[0].Diffuse.W);
            Assert.True(workspace.Undo());
        }
        Assert.Equal(1f, Current(workspace, a).PmxModel.Materials[0].Diffuse.W);
        Assert.True(Current(workspace, edited.ObjectId).PmxModel.Bones[0].Flags.HasFlag(PmxBoneFlags.Visible));
        Assert.True(workspace.Undo());
        Assert.Same(edited.PmxModel, Current(workspace, edited.ObjectId).PmxModel);
    }

    private static void VerifyPreview(EditorProjectWorkspace workspace, Guid a, Guid b, D3D12MaterialBindingLayout layout)
    {
        var snapshot = workspace.Session!.CaptureRenderSnapshot(
            [new(a, includeMaterialInputs: true), new(b, includeMaterialInputs: true)]);
        foreach (var id in new[] { a, b })
        {
            var frame = snapshot.ObjectMaterialInputs[id];
            var material = frame.Materials[0];
            Assert.Equal(id == a ? .5f : 1f, material.Diffuse.W);
            Assert.Equal(id == a ? new byte[] { 0, 0, 255, 255 } : new byte[] { 255, 0, 0, 255 },
                frame.Textures[material.DiffuseTexture].Rgba.ToArray());
        }
        var row = Assert.Single(workspace.MaterialBindings[a].Materials);
        Assert.Equal(D3D12CharacterMaterialRole.Hair, row.Role);
        var guard = Assert.Single(row.TextureGuards);
        Assert.Equal(0, guard.SourceSceneTextureOrdinal);
        Assert.Equal(layout.CaptureTexture(1).RgbaSha256, guard.RgbaSha256);
        Assert.False(workspace.MaterialBindings.ContainsKey(b));
    }

    private static void VerifySkin(EditorProjectWorkspace workspace, Guid a, Guid b, float x)
    {
        var current = workspace.Session!;
        Assert.Equal(8d, current.CurrentFrame);
        var snapshot = current.CaptureRenderSnapshot(
            [new(a, includeSourceGeometry: true), new(b, includeSourceGeometry: true)]);
        var geometry = snapshot.SceneInputs[a].SourceGeometry!;
        Assert.Equal(new Vector3(x, 0, 0), geometry.Vertices[0].Position);
        Assert.Equal(Vector3.UnitX, geometry.Vertices[1].Position);
        Assert.Equal(Vector3.Zero, snapshot.SceneInputs[b].SourceGeometry!.Vertices[0].Position);
        Assert.Equal(Vector3.Zero, current.Objects.Single(o => o.Id == a).Source.Surface.Snapshot.Vertices[0].Position);
    }

    private string SharedCharacter()
    {
        string root = Directory.CreateDirectory(Path.Combine(scratch.FullName, "source")).FullName;
        string path = Path.Combine(root, "actor.pmx");
        var model = EditorMaterialReloadTests.TwoMaterialModel(["red.bmp", "blue.bmp"], 0, 1, -1);
        model = new PmxBoneEditPatch
        {
            AddedBones = [new() { Name = "move", EnglishName = "", Position = Vector3.Zero, DeformDepth = 0,
                ParentIndex = -1, Flags = PmxBoneFlags.AllowTranslate | PmxBoneFlags.AllowRotate }]
        }.Apply(model);
        File.WriteAllBytes(path, PmxWriter.ToBytes(model));
        File.WriteAllBytes(Path.Combine(root, "red.bmp"), EditorMaterialReloadTests.Bmp24(0, 0, 255));
        File.WriteAllBytes(Path.Combine(root, "blue.bmp"), EditorMaterialReloadTests.Bmp24(255, 0, 0));
        return path;
    }

    [Fact]
    public async Task MaterialEditRejectsMissingImagesAndOrphanedManualSlots()
    {
        string path = SharedCharacter();
        using var workspace = new EditorProjectWorkspace();
        var id = Add(workspace, path);
        var item = Current(workspace, id);
        var source = workspace.Session!.Objects.Single().Source;
        var layout = D3D12MaterialBindingLayout.Capture(source);
        var profile = new D3D12MaterialBindingProfile("manual", "Manual", layout.Fingerprint,
            [new(0, D3D12CharacterMaterialRole.Hair, textureGuards: [layout.CaptureTexture(0)])], layout.Version);
        workspace.MaterialBindings[id] = profile;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        workspace.BeforeMaterialReloadCommitHook = () => cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => workspace.SetMaterialAlphaAsync(item, 0, .5f, () => true, cancel.Token));
        workspace.BeforeMaterialReloadCommitHook = null;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => workspace.SetDiffuseTextureAsync(item, 0, 1, () => true, Token));
        Assert.Equal(EditorLocalization.Format("Mda.Text.Materials.ReloadProfileTextureConflict", item.Name), error.Message);
        File.Move(Path.Combine(Path.GetDirectoryName(path)!, "blue.bmp"), Path.Combine(scratch.FullName, "removed.bmp"));
        await Assert.ThrowsAsync<FileNotFoundException>(() => workspace.SetDiffuseTextureAsync(item, 0, 1, () => true, Token));
        Assert.Same(item.PmxModel, Current(workspace, id).PmxModel);
        Assert.Same(source, workspace.Session.Objects.Single().Source);
        Assert.Same(profile, workspace.MaterialBindings[id]);
        Assert.True(workspace.Undo());
        Assert.Null(workspace.Session);
    }

    [Fact]
    public async Task DockEditsSelectedInstanceAndReopensWithoutOriginals() => await session.Dispatch(async () =>
    {
        string path = SharedCharacter();
        string project = Path.Combine(scratch.FullName, "edited.pma");
        var original = File.ReadAllBytes(path);
        using var shell = new EditorShellViewModel();
        var workspace = shell.Workspace;
        workspace.PackageCacheDirectory = Path.Combine(scratch.FullName, "cache");
        var asset = EditorProjectWorkspace.LoadModelAsset(path, Token);
        var a = workspace.AddModel(path, asset, ModelRole.Character);
        var b = workspace.AddModel(path, asset, ModelRole.Character);
        var scene = workspace.Session!;
        var motion = new VmdMotion
        {
            ModelName = asset.Model.Name,
            BoneKeyframes = [new() { BoneName = "move", Frame = 0 },
                new() { BoneName = "move", Frame = 8, Translation = new(2, 0, 0) }]
        };
        workspace.CommitMotion(a, motion);
        workspace.CommitMotion(b, motion);
        var initial = scene.Objects[0].Source;
        var layout = D3D12MaterialBindingLayout.Capture(initial);
        var profile = new D3D12MaterialBindingProfile("manual", "Manual", layout.Fingerprint,
            [new(1, D3D12CharacterMaterialRole.Hair, textureGuards: [layout.CaptureTexture(1)])], layout.Version);
        workspace.MaterialBindings[a] = profile;
        shell.RefreshWorkspace(a);
        var window = new EditorWindow(false, new EditorPreferences(), Path.Combine(scratch.FullName, "layout.json"));
        window.FindControl<EditorViewportHost>("SceneViewport")!.IsVisible = false;
        try
        {
            window.DataContext = shell;
            window.Show();
            shell.RequestWorkspaceMode(EditorWorkspaceMode.ModelEditing);
            Dispatcher.UIThread.RunJobs();
            var dock = Assert.IsType<EditorCharacterAssetDock>(window.FindControl<ContentControl>("ModelEditingDockSlot")!.Content);
            var field = dock.FindControl<ComboBox>("Field")!;
            var apply = dock.FindControl<Button>("ApplyEdit")!;
            async Task Click(string expected)
            {
                Assert.True(apply.IsEffectivelyEnabled);
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnChange(object? sender, Avalonia.AvaloniaPropertyChangedEventArgs args)
                {
                    if (args.Property == Button.IsEnabledProperty && apply.IsEnabled) done.TrySetResult();
                }
                apply.PropertyChanged += OnChange;
                try
                {
                    apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await done.Task.WaitAsync(Token);
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal(EditorLocalization.Text("Mda.Text." + expected), dock.FindControl<TextBlock>("Feedback")!.Text);
                }
                finally { apply.PropertyChanged -= OnChange; }
            }
            field.SelectedIndex = 4;
            var alpha = dock.FindControl<TextBox>("Alpha")!;
            alpha.Text = .5f.ToString(System.Globalization.CultureInfo.CurrentCulture);
            workspace.BeforeMaterialReloadCommitHook = () =>
            {
                shell.Browser.SelectedModel = shell.Browser.Models.Single(m => m.ObjectId == b);
                return Task.CompletedTask;
            };
            await Click("Materials.ReloadStale");
            workspace.BeforeMaterialReloadCommitHook = null;
            Assert.Same(asset.Model, Current(workspace, a).PmxModel);
            Assert.Same(asset.Model, Current(workspace, b).PmxModel);
            shell.Browser.SelectedModel = shell.Browser.Models.Single(m => m.ObjectId == a);
            alpha.Text = .5f.ToString(System.Globalization.CultureInfo.CurrentCulture);
            await Click("CharEdit.Applied");
            await Click("CharEdit.Unchanged");
            field.SelectedIndex = 5;
            var texture = dock.FindControl<ComboBox>("DiffuseTexture")!;
            texture.SelectedIndex = 1;
            await Click("CharEdit.Applied");
            await Click("CharEdit.Unchanged");

            VerifyPreview(workspace, a, b, layout);
            Assert.True(workspace.Undo());
            Assert.Equal(0, Current(workspace, a).PmxModel.Materials[0].TextureIndex);
            Assert.Equal(.5f, Current(workspace, a).PmxModel.Materials[0].Diffuse.W);
            Assert.True(workspace.Undo());
            Assert.Same(profile, workspace.MaterialBindings[a]);
            Assert.Same(asset.Model, Current(workspace, a).PmxModel);
            Assert.True(workspace.Redo());
            Assert.True(workspace.Redo());
            VerifyPreview(workspace, a, b, layout);

            field.SelectedIndex = 6;
            var vertex = dock.FindControl<TextBox>("VertexNumber")!;
            var primaryWeight = dock.FindControl<TextBox>("PrimaryWeight")!;
            var secondary = dock.FindControl<ComboBox>("SecondaryBone")!;
            vertex.Text = "0";
            Assert.False(apply.IsEnabled);
            vertex.Text = "1";
            scene.DeferVertexSkinningToRenderer = false;
            scene.Seek(8, Token);
            var beforeWeight = Current(workspace, a).PmxModel;
            var beforeSource = scene.Objects.Single(o => o.Id == a).Source;

            VerifySkin(workspace, a, b, 0);
            await Click("CharEdit.Unchanged");
            Assert.Same(beforeWeight, Current(workspace, a).PmxModel);
            primaryWeight.Text = .25f.ToString(System.Globalization.CultureInfo.CurrentCulture);
            secondary.SelectedIndex = 1;
            await Click("CharEdit.OtherBone");
            Assert.Same(beforeWeight, Current(workspace, a).PmxModel);
            secondary.SelectedIndex = 2;
            await Click("CharEdit.Applied");
            Assert.Same(beforeSource, scene.Objects.Single(o => o.Id == a).Source);
            VerifySkin(workspace, a, b, 1.5f);
            await Click("CharEdit.Unchanged");
            Assert.True(workspace.Undo());
            Assert.Same(beforeWeight, Current(workspace, a).PmxModel);
            VerifySkin(workspace, a, b, 0);
            Assert.True(workspace.Redo());
            VerifySkin(workspace, a, b, 1.5f);
            workspace.Save(project, Token);
            Assert.Equal(original, File.ReadAllBytes(path));
            Directory.Move(Path.GetDirectoryName(path)!, Path.Combine(scratch.FullName, "away"));
            workspace.Open(project, Token);
            shell.RefreshWorkspace(a);
            workspace.Session!.DeferVertexSkinningToRenderer = false;
            workspace.Session.Seek(8, Token);
            VerifySkin(workspace, a, b, 1.5f);
            VerifyPreview(workspace, a, b, layout);
            string destination = Path.Combine(scratch.FullName, "out", "edited.pmx");
            window.SaveFilePickerOverride = _ => Task.FromResult<string?>(destination);
            await window.ExportCharacterAsync(dock.Character!);
            var exported = PmxReader.Read(destination);
            Assert.Equal(PmxVertexWeightType.Bdef2, exported.Vertices[0].WeightType);
            Assert.Equal(new[] { 0, 1, -1, -1 }, exported.Vertices[0].BoneIndices);
            Assert.Equal(new[] { .25f, .75f, 0, 0 }, exported.Vertices[0].BoneWeights);
            Assert.Equal(.5f, exported.Materials[0].Diffuse.W);
            Assert.Equal(1, exported.Materials[0].TextureIndex);
            Assert.Empty(exported.Textures[0]);
            var image = Path.Combine(Path.GetDirectoryName(destination)!, exported.Textures[1]);
            Assert.Equal(EditorMaterialReloadTests.Bmp24(255, 0, 0), File.ReadAllBytes(image));
        }
        finally
        {
            typeof(EditorWindow).GetField("_closingConfirmed", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(window, true);
            window.FindControl<EditorViewportHost>("SceneViewport")!.Dispose();
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
        return true;
    }, Token);

    public async ValueTask DisposeAsync()
    {
        await Task.Run(session.Dispose).ConfigureAwait(false);
        scratch.Delete(recursive: true);
    }
}
