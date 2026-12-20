// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mda.App;
using Yukiori.Application;
using Mda.App.Controls;
using Yukiori.Core;
using Yukiori.Formats;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class EditorWindowFileDropTests : IAsyncDisposable
{
    private static readonly string Root = MdaWorkRoot.Path("editor/20261113/drop688");
    private readonly string directory = Path.Combine(Root, "ui-" + Guid.NewGuid().ToString("N"));
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(12);

    [Fact]
    public async Task RawFileDropActuallyOpensANativeProjectThroughTheExistingEditorFlow()
        => await session.Dispatch(async () =>
        {
            string package = CreatePackage();
            var (window, shell) = CreateEditor();
            using (shell)
            try
            {
                Guid emptyDocument = shell.Workspace.DocumentId;
                using var file = await window.StorageProvider.TryGetFileFromPathAsync(new Uri(package));
                Assert.NotNull(file);
                var data = new DataTransfer();
                data.Add(DataTransferItem.Create(DataFormat.File, file));
                SendRawDrop(window, data);
                await UntilAsync(() => shell.Workspace.ProjectPath == Path.GetFullPath(package)
                    && !window.IsFileDropInProgress);

                Assert.NotEqual(emptyDocument, shell.Workspace.DocumentId);
                var actor = Assert.Single(shell.Workspace.Motions);
                Assert.Equal(23u, Assert.Single(actor.Motion.BoneKeyframes).Frame);
                Assert.False(shell.Workspace.IsDirty);
                Assert.False(shell.IsBusy);
                Assert.Empty(window.OwnedWindows);
                Assert.True(window.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended);
            }
            finally { CloseEditor(window); }
            return true;
        }, Token).WaitAsync(TimeSpan.FromSeconds(25), Token);

    [Fact]
    public async Task CancelingTheFirstModelPurposeStopsAReorderedModelAndMotionBatch()
        => await session.Dispatch(async () =>
        {
            var (window, shell) = CreateEditor();
            using (shell)
            try
            {
                Guid id = AddModel(shell, "existing.pmx");
                shell.Workspace.CommitMotion(id, new()
                {
                    ModelName = "existing",
                    BoneKeyframes = [new() { BoneName = "root", Frame = 17 }]
                });
                shell.RefreshWorkspace(id);
                string model = WriteModel("new-model.pmx");
                string motion = Path.Combine(directory, "must-not-be-read.vmd");
                File.WriteAllText(motion, "An invalid VMD proves cancellation never reaches the next importer.");
                var beforeSession = shell.Workspace.Session;
                Guid beforeDocument = shell.Workspace.DocumentId;
                byte[] beforeMotion = VmdWriter.ToBytes(Assert.Single(shell.Workspace.Motions).Motion);
                long beforeRevision = shell.ContentRevision;

                // Explorer can supply the motion before its model. A model must be
                // offered first, without overwriting the currently selected actor.
                Task<bool> import = window.ImportDroppedFilesAsync([motion, model]);
                var purpose = await WaitForDialogAsync(window);
                Assert.NotNull(purpose.GetVisualDescendants().OfType<Button>()
                    .SingleOrDefault(button => button.Name == "ImportModelPurposeButton"));
                Assert.Contains(purpose.GetVisualDescendants().OfType<TextBlock>(),
                    text => text.Text == Path.GetFileName(model));
                Assert.True(window.IsFileDropInProgress);
                Assert.False(await window.ImportDroppedFilesAsync([model]).WaitAsync(Timeout, Token));
                window.Close();
                Assert.True(window.IsVisible);
                Assert.True(purpose.IsVisible);
                Assert.Same(purpose, Assert.Single(window.OwnedWindows));

                ClickCancel(purpose);
                Assert.False(await import.WaitAsync(Timeout, Token));
                Dispatcher.UIThread.RunJobs();

                Assert.False(window.IsFileDropInProgress);
                Assert.Same(beforeSession, shell.Workspace.Session);
                Assert.Equal(beforeDocument, shell.Workspace.DocumentId);
                Assert.Equal(beforeRevision, shell.ContentRevision);
                var actor = Assert.Single(shell.Workspace.Motions);
                Assert.Equal(id, actor.ObjectId);
                Assert.Equal(beforeMotion, VmdWriter.ToBytes(actor.Motion));
                Assert.Equal(id, shell.Browser.SelectedModel!.ObjectId);
                Assert.Empty(window.OwnedWindows);
                Assert.False(shell.IsBusy);
            }
            finally { CloseEditor(window); }
            return true;
        }, Token).WaitAsync(TimeSpan.FromSeconds(25), Token);

    [Theory]
    [InlineData("道具", ModelRole.Prop, null, false)]
    [InlineData("Mda.Text.Context.Room.MmdEnvironmentChoice", ModelRole.Environment, false, false)]
    [InlineData("Mda.Text.Context.Room.IndoorChoice", ModelRole.Environment, true, false)]
    [InlineData("Mda.Text.Context.Room.PhysicalStageChoice", ModelRole.Environment, null, true)]
    public async Task ReorderedModelAndMotionBatchCommitsToTheNewlySelectedActor(
        string roleLabel, ModelRole role, bool? indoor, bool physicalStage)
        => await session.Dispatch(async () =>
        {
            var (window, shell) = CreateEditor();
            using (shell)
            try
            {
                Guid existingId = AddModel(shell, "existing.pmx");
                shell.Workspace.CommitMotion(existingId, new()
                {
                    ModelName = "existing",
                    BoneKeyframes = [new() { BoneName = "root", Frame = 17 }]
                });
                shell.RefreshWorkspace(existingId);
                byte[] existingMotion = VmdWriter.ToBytes(Assert.Single(shell.Workspace.Motions).Motion);
                Guid document = shell.Workspace.DocumentId;
                string model = WriteModel("new-model.pmx");
                string motion = Path.Combine(directory, "new-model-motion.vmd");
                File.WriteAllBytes(motion, VmdWriter.ToBytes(new()
                {
                    ModelName = EditorRecoveryPmaIntegrationTests.Model().Name,
                    BoneKeyframes = [new() { BoneName = "root", Frame = 31, Translation = new(2, 3, 4) }]
                }));

                Task<bool> import = window.ImportDroppedFilesAsync([motion, model]);
                var purpose = await WaitForDialogAsync(window);
                Assert.Contains(purpose.GetVisualDescendants().OfType<TextBlock>(),
                    text => text.Text == Path.GetFileName(model));
                var choice = Assert.Single(purpose.GetVisualDescendants().OfType<RadioButton>(),
                    button => AutomationProperties.GetName(button) == EditorLocalization.Text(roleLabel));
                choice.IsChecked = true;
                var apply = Assert.Single(purpose.GetVisualDescendants().OfType<Button>(),
                    button => button.Name == "ImportModelPurposeButton");
                Assert.True(apply.IsEffectivelyEnabled);
                apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(await import.WaitAsync(Timeout, Token));
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(document, shell.Workspace.DocumentId);
                Assert.Equal(2, shell.Workspace.Motions.Count);
                var original = Assert.Single(shell.Workspace.Motions, actor => actor.ObjectId == existingId);
                Assert.Equal(existingMotion, VmdWriter.ToBytes(original.Motion));
                var added = Assert.Single(shell.Workspace.Motions, actor => actor.ObjectId != existingId);
                Assert.Equal(added.ObjectId, shell.Browser.SelectedModel!.ObjectId);
                Assert.Equal(new ModelPurpose(role, indoor, physicalStage), shell.Workspace.Session!.GetModelPurpose(added.ObjectId));
                Assert.DoesNotContain(shell.Workspace.Session.Lighting.Lights, light => light.Kind == SceneLightKind.Directional);
                var keyframe = Assert.Single(added.Motion.BoneKeyframes);
                Assert.Equal("root", keyframe.BoneName);
                Assert.Equal(31u, keyframe.Frame);
                Assert.Equal(2, keyframe.Translation.X);
                Assert.Equal(3, keyframe.Translation.Y);
                Assert.Equal(4, keyframe.Translation.Z);
                Assert.True(shell.Workspace.IsDirty);
                Assert.False(window.IsFileDropInProgress);
                Assert.False(shell.IsBusy);
                Assert.Empty(window.OwnedWindows);
            }
            finally { CloseEditor(window); }
            return true;
        }, Token).WaitAsync(TimeSpan.FromSeconds(25), Token);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(SceneLightingSnapshot.MaxActiveLights)]
    [InlineData(SceneLightingSnapshot.MaxLights)]
    public async Task DroppedCharacterAutomaticallyGetsItsOwnDirectionalLightWhenThereIsRoom(int existingCount)
        => await session.Dispatch(async () =>
        {
            var (window, shell) = CreateEditor();
            using (shell)
            try
            {
                Guid existingModel = AddModel(shell, "existing.pmx");
                var workspace = shell.Workspace;
                var existingLights = Enumerable.Range(0, existingCount).Select(i => new NativeSceneLight(Guid.NewGuid(),
                    $"Light {i}", SceneLightKind.Point, Vector3.Zero, Quaternion.Identity, Vector3.One,
                    Enabled: i < SceneLightingSnapshot.MaxActiveLights)).ToArray();
                workspace.EditLighting(new EditorLightingDraft(new SceneLightingSnapshot(existingLights)));

                Task<bool> import = window.ImportDroppedFilesAsync([WriteModel("character.pmx")]);
                var dialog = await WaitForDialogAsync(window);
                var controls = dialog.GetVisualDescendants().ToArray();
                var character = Assert.Single(controls.OfType<RadioButton>(), b =>
                    AutomationProperties.GetName(b) == EditorLocalization.Text("角色"));
                character.IsChecked = true;
                var apply = Assert.Single(controls.OfType<Button>(), b => b.Name == "ImportModelPurposeButton");
                Assert.True(apply.IsEffectivelyEnabled);
                apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(await import.WaitAsync(Timeout, Token));

                var added = Assert.Single(workspace.Motions, actor => actor.ObjectId != existingModel);
                var project = workspace.Session!;
                Assert.Equal(ModelRole.Character, project.GetModelPurpose(added.ObjectId).Role);
                var lights = project.Lighting.Lights.ToArray();
                Assert.Equal(existingLights, lights.Take(existingCount).ToArray());
                if (existingCount == SceneLightingSnapshot.MaxLights)
                    Assert.Equal(existingCount, lights.Length);
                else
                {
                    var fill = Assert.Single(lights.Skip(existingCount));
                    Assert.Equal(SceneLightKind.Directional, fill.Kind);
                    Assert.Equal(existingCount < SceneLightingSnapshot.MaxActiveLights, fill.Enabled);
                    Assert.Equal(SceneLightReceiverMode.Include, fill.Receivers!.Mode);
                    Assert.Equal(added.ObjectId, Assert.Single(fill.Receivers.ObjectIds));
                }

                Assert.True(workspace.Undo());
                Assert.Equal(existingModel, Assert.Single(workspace.Motions).ObjectId);
                Assert.Equal(existingLights, workspace.Session!.Lighting.Lights.ToArray());
                Assert.True(workspace.Redo());
                Assert.Contains(workspace.Motions, actor => actor.ObjectId == added.ObjectId);
                Assert.Equal(lights, workspace.Session!.Lighting.Lights.ToArray());
            }
            finally { CloseEditor(window); }
            return true;
        }, Token).WaitAsync(TimeSpan.FromSeconds(25), Token);

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(SceneLightingSnapshot.MaxActiveLights, false)]
    public async Task DroppedPhysicalStageUsesAutomaticLightsByDefault(int existingCount, bool existingLightsAffectStage)
        => await session.Dispatch(async () =>
        {
            var (window, shell) = CreateEditor();
            using (shell)
            try
            {
                if (existingCount > 0)
                {
                    Guid id = AddModel(shell, "existing.pmx");
                    var lights = Enumerable.Range(0, existingCount).Select(i => new NativeSceneLight(Guid.NewGuid(),
                        $"Light {i}", SceneLightKind.Point, Vector3.Zero, Quaternion.Identity, Vector3.One,
                        Receivers: existingLightsAffectStage ? null : new(SceneLightReceiverMode.Include, [id])));
                    shell.Workspace.EditLighting(new EditorLightingDraft(new SceneLightingSnapshot(lights)));
                }
                var before = shell.Workspace.Session?.Lighting ?? SceneLightingSnapshot.Empty;
                Task<bool> import = window.ImportDroppedFilesAsync([WriteModel("auto-stage.pmx")]);
                var dialog = await WaitForDialogAsync(window);
                var controls = dialog.GetVisualDescendants().ToArray();
                var stage = Assert.Single(controls.OfType<RadioButton>(), b => AutomationProperties.GetName(b)
                    == EditorLocalization.Text("Mda.Text.Context.Room.PhysicalStageChoice"));
                stage.IsChecked = true;
                var autoLighting = Assert.Single(controls.OfType<RadioButton>(), b =>
                    Equals(b.Content, EditorLocalization.Text("Mda.Text.Context.Room.AutomaticOverheadLights")));
                Assert.True(autoLighting.IsChecked);
                Assert.Equal(EditorLocalization.Text("Mda.Text.Context.Room.AutomaticOverheadLightsHelp"), AutomationProperties.GetHelpText(autoLighting));
                Assert.DoesNotContain(controls.OfType<EditorNumericUpDown>(), field => field.IsEffectivelyVisible);
                if (existingCount == 1 && !existingLightsAffectStage)
                {
                    // Returning to automatic mode must ignore even an explicit manual choice of zero.
                    var manualLighting = Assert.Single(controls.OfType<RadioButton>(), b =>
                        Equals(b.Content, EditorLocalization.Text("Mda.Text.Context.Room.ManualOverheadLights")));
                    manualLighting.IsChecked = true;
                    var count = Assert.Single(controls.OfType<EditorNumericUpDown>(), field => field.Name == "PhysicalStageLightCount");
                    count.Text = "0";
                    autoLighting.IsChecked = true;
                }
                var apply = Assert.Single(controls.OfType<Button>(), b => b.Name == "ImportModelPurposeButton");
                Assert.True(apply.IsEnabled);
                apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(await import.WaitAsync(Timeout, Token));

                var lightsAfter = shell.Workspace.Session!.Lighting.Lights;
                Assert.Equal(before.Lights.ToArray(), lightsAfter.Take(existingCount).ToArray());
                var added = lightsAfter.Skip(existingCount).ToArray();
                if (!existingLightsAffectStage && existingCount < SceneLightingSnapshot.MaxActiveLights)
                {
                    Assert.NotEmpty(added);
                    Assert.All(added, light =>
                    {
                        Assert.Equal(shell.Browser.SelectedModel!.ObjectId, light.Parent!.ObjectId);
                        Assert.Equal(SceneLightReceiverMode.StageAndCharacters, light.Receivers!.Mode);
                        Assert.Equal(light.Parent.ObjectId, Assert.Single(light.Receivers.ObjectIds));
                        Assert.True(float.IsFinite(light.Intensity) && light.Intensity > 0);
                    });
                }
                else Assert.Empty(added);
                Assert.Equal(EditorLocalization.Format("Mda.Text.Context.Room.ImportedPhysicalStage", added.Length), shell.OperationStatus);
            }
            finally { CloseEditor(window); }
            return true;
        }, Token).WaitAsync(TimeSpan.FromSeconds(25), Token);

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 2)]
    [InlineData(SceneLightingSnapshot.MaxActiveLights, 0)]
    public async Task DroppedPhysicalStageUsesTheChosenLightCountAndIntensity(int existingCount, int requestedCount)
        => await session.Dispatch(async () =>
        {
            var (window, shell) = CreateEditor();
            using (shell)
            try
            {
                if (existingCount > 0)
                {
                    AddModel(shell, "existing.pmx");
                    var lights = Enumerable.Range(0, existingCount).Select(i => new NativeSceneLight(Guid.NewGuid(),
                        $"Light {i}", SceneLightKind.Point, Vector3.Zero, Quaternion.Identity, Vector3.One));
                    shell.Workspace.EditLighting(new EditorLightingDraft(new SceneLightingSnapshot(lights)));
                }
                Task<bool> import = window.ImportDroppedFilesAsync([WriteModel("stage.pmx")]);
                var dialog = await WaitForDialogAsync(window);
                var controls = dialog.GetVisualDescendants().ToArray();
                var count = Assert.Single(controls.OfType<EditorNumericUpDown>(), c => c.Name == "PhysicalStageLightCount");
                var intensity = Assert.Single(controls.OfType<EditorNumericUpDown>(), c => c.Name == "PhysicalStageLightIntensity");
                var apply = Assert.Single(controls.OfType<Button>(), b => b.Name == "ImportModelPurposeButton");
                var stage = Assert.Single(controls.OfType<RadioButton>(), b => AutomationProperties.GetName(b)
                    == EditorLocalization.Text("Mda.Text.Context.Room.PhysicalStageChoice"));
                var prop = Assert.Single(controls.OfType<RadioButton>(), b => AutomationProperties.GetName(b) == EditorLocalization.Text("道具"));
                var manualLighting = Assert.Single(controls.OfType<RadioButton>(), b =>
                    Equals(b.Content, EditorLocalization.Text("Mda.Text.Context.Room.ManualOverheadLights")));
                var autoLighting = Assert.Single(controls.OfType<RadioButton>(), b =>
                    Equals(b.Content, EditorLocalization.Text("Mda.Text.Context.Room.AutomaticOverheadLights")));
                Assert.False(count.IsEffectivelyVisible);
                stage.IsChecked = true;
                manualLighting.IsChecked = true;
                Assert.True(count.IsEffectivelyVisible);
                Assert.True(intensity.IsEffectivelyVisible);
                Assert.Equal(SceneLightingSnapshot.MaxActiveLights - existingCount, count.Maximum);
                Assert.Equal(EditorLocalization.Format("Mda.Text.Context.Room.PhysicalStageLightCount", (int)count.Maximum), AutomationProperties.GetName(count));
                Assert.Equal(EditorLocalization.Text("Mda.Text.Context.Room.PhysicalStageLightIntensity"), AutomationProperties.GetName(intensity));
                Assert.Equal(existingCount == 0 ? 1m : 0m, count.Value);
                Assert.Equal(3.2m, intensity.Value);
                Assert.True(apply.IsEnabled);

                count.Text = "";
                Assert.False(apply.IsEnabled);
                count.Text = "1.5";
                Assert.False(apply.IsEnabled);
                autoLighting.IsChecked = true;
                Assert.False(count.IsEffectivelyVisible);
                Assert.True(apply.IsEnabled);
                manualLighting.IsChecked = true;
                Assert.False(apply.IsEnabled);
                prop.IsChecked = true;
                Assert.False(count.IsEffectivelyVisible);
                Assert.True(apply.IsEnabled);
                stage.IsChecked = true;
                Assert.False(apply.IsEnabled);
                count.Text = (count.Maximum + 1).ToString(count.NumberFormat);
                Assert.False(apply.IsEnabled);
                count.Text = requestedCount.ToString(count.NumberFormat);
                Assert.Equal(requestedCount > 0, intensity.IsEffectivelyEnabled);
                if (requestedCount > 0)
                {
                    intensity.Text = "";
                    Assert.False(apply.IsEnabled);
                    intensity.Text = 6.25m.ToString(intensity.NumberFormat);
                }
                Assert.True(apply.IsEnabled);
                apply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.True(await import.WaitAsync(Timeout, Token));
                var lighting = shell.Workspace.Session!.Lighting;
                Assert.Equal(existingCount + requestedCount, lighting.Lights.Count);
                Assert.All(lighting.Lights.Skip(existingCount), light =>
                {
                    Assert.Equal(6.25f, light.Intensity);
                    Assert.Equal(SceneLightReceiverMode.StageAndCharacters, light.Receivers!.Mode);
                    Assert.Equal(shell.Browser.SelectedModel!.ObjectId, light.Parent!.ObjectId);
                });
                if (requestedCount > 1)
                {
                    var group = Assert.Single(lighting.Groups);
                    Assert.All(lighting.Lights.Skip(existingCount), light => Assert.Equal(group.Id, light.GroupId));
                    Assert.True(shell.Workspace.Undo());
                    Assert.Equal(existingCount, shell.Workspace.Session!.Lighting.Lights.Count);
                    Assert.Empty(shell.Workspace.Session.Lighting.Groups);
                    Assert.True(shell.Workspace.Redo());
                    Assert.Equal(lighting.Lights, shell.Workspace.Session!.Lighting.Lights);
                    Assert.Equal(group, Assert.Single(shell.Workspace.Session.Lighting.Groups));

                    string project = Path.Combine(directory, "stage-lights.pma");
                    shell.Workspace.Save(project, Token);
                    using var reopened = new EditorProjectWorkspace { PackageCacheDirectory = Path.Combine(directory, "reopened-cache") };
                    reopened.Open(project, Token);
                    Assert.Equal(group, Assert.Single(reopened.Session!.Lighting.Groups));
                    Assert.Equal(lighting.Lights.Count, reopened.Session.Lighting.Lights.Count);
                    foreach (var expected in lighting.Lights)
                    {
                        var actual = Assert.Single(reopened.Session.Lighting.Lights, light => light.Id == expected.Id);
                        Assert.Equal(expected.Parent, actual.Parent);
                        Assert.Equal(expected.GroupId, actual.GroupId);
                        Assert.Equal(expected.Intensity, actual.Intensity);
                    }
                }
            }
            finally { CloseEditor(window); }
            return true;
        }, Token).WaitAsync(TimeSpan.FromSeconds(25), Token);

    [Fact]
    public async Task PhysicalStageSurvivesPropertyEditsAndChangingToCharacterClearsIt()
        => await session.Dispatch(() =>
        {
            var (window, shell) = CreateEditor();
            using (shell)
            try
            {
                string path = WriteModel("stage.pmx");
                var asset = EditorProjectWorkspace.CreateModelAsset(EditorRecoveryPmaIntegrationTests.Model(), path, Token);
                var workspace = shell.Workspace;
                var stage = new ModelPurpose(ModelRole.Environment, PhysicalStage: true);
                var id = workspace.AddModel(path, asset, new EditorModelImportOptions(stage));
                var properties = new EditorModelPropertiesViewModel(workspace, id);
                Assert.Equal(1, properties.RoleIndex);
                Assert.DoesNotContain(EditorLocalization.Text("Mda.Text.Context.Room.PhysicalStageChoice"), properties.RoleChoices);
                properties.Name = "renamed stage";
                Assert.True(properties.TryCreate(out var rename), properties.ValidationMessage);
                workspace.ApplyModelProperties(rename!);
                Assert.Equal(stage, workspace.Session!.GetModelPurpose(id));

                properties = new EditorModelPropertiesViewModel(workspace, id) { RoleIndex = 0 };
                Assert.True(properties.TryCreate(out var change), properties.ValidationMessage);
                workspace.ApplyModelProperties(change!);
                Assert.Equal(new ModelPurpose(ModelRole.Character), workspace.Session.GetModelPurpose(id));
                Assert.All(workspace.Session.Frame.Materials, flags => Assert.False(flags.PhysicalStage));
                Assert.True(workspace.Undo());
                Assert.Equal(stage, workspace.Session.GetModelPurpose(id));
            }
            finally { CloseEditor(window); }
            return true;
        }, Token).WaitAsync(TimeSpan.FromSeconds(25), Token);

    [Fact]
    public async Task CancelingUnsavedChangesAfterARawProjectDropKeepsTheCurrentDocument()
        => await session.Dispatch(async () =>
        {
            string package = CreatePackage();
            var (window, shell) = CreateEditor();
            using (shell)
            try
            {
                Guid id = AddModel(shell, "unsaved.pmx");
                var beforeSession = shell.Workspace.Session;
                Guid beforeDocument = shell.Workspace.DocumentId;
                Assert.True(shell.Workspace.IsDirty);
                Assert.Null(shell.Workspace.ProjectPath);
                using var file = await window.StorageProvider.TryGetFileFromPathAsync(new Uri(package));
                Assert.NotNull(file);
                var data = new DataTransfer();
                data.Add(DataTransferItem.Create(DataFormat.File, file));
                SendRawDrop(window, data);

                var unsaved = await WaitForDialogAsync(window);
                Assert.Equal(3, unsaved.GetVisualDescendants().OfType<Button>().Count());
                Assert.True(window.IsFileDropInProgress);
                ClickCancel(unsaved);
                await UntilAsync(() => !window.IsFileDropInProgress);

                Assert.Same(beforeSession, shell.Workspace.Session);
                Assert.Equal(beforeDocument, shell.Workspace.DocumentId);
                Assert.Equal(id, Assert.Single(shell.Workspace.Motions).ObjectId);
                Assert.Null(shell.Workspace.ProjectPath);
                Assert.True(shell.Workspace.IsDirty);
                Assert.False(shell.IsBusy);
                Assert.Empty(window.OwnedWindows);
            }
            finally { CloseEditor(window); }
            return true;
        }, Token).WaitAsync(TimeSpan.FromSeconds(25), Token);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectedDropPreservesFailureOrRelocalizesHint(bool failed)
        => await session.Dispatch(async () =>
        {
            var (window, shell) = CreateEditor();
            string previous = EditorLocalization.CurrentLanguage;
            using (shell)
            try
            {
                EditorLocalization.SetLanguage("en");
                string path = Path.Combine(directory, "rejected.txt");
                File.WriteAllText(path, "unsupported");
                using var file = await window.StorageProvider.TryGetFileFromPathAsync(new Uri(path));
                Assert.NotNull(file);
                var data = new DataTransfer();
                data.Add(DataTransferItem.Create(DataFormat.File, file));
                if (failed) shell.ReportActivityFailure(new InvalidOperationException("preview detail"), previewUnavailable: true);
                SendRawDrop(window, data);
                if (failed)
                {
                    Assert.Equal(EditorActivityState.Failed, shell.ActivityState);
                    Assert.Contains("preview detail", shell.ActivityDetails);
                    Assert.True(window.FindControl<Button>("OperationDetailsButton")!.IsVisible);
                }
                else
                {
                    var status = window.FindControl<TextBlock>("OperationStatusText")!;
                    Assert.Equal(EditorLocalization.Format("Mda.Text.FileDrop.UnsupportedExtension", ".txt"), status.Text);
                    EditorLocalization.SetLanguage("ja");
                    window.UpdateLayout();
                    Assert.Equal(EditorLocalization.Format("Mda.Text.FileDrop.UnsupportedExtension", ".txt"), status.Text);
                }
            }
            finally
            {
                EditorLocalization.SetLanguage(previous);
                CloseEditor(window);
            }
            return true;
        }, Token).WaitAsync(TimeSpan.FromSeconds(25), Token);

    [Fact]
    public async Task DragHoverBannerShowsAndClearsOnDragLeaveAndRejectedDropsEchoStatus()
        => await session.Dispatch(async () =>
        {
            var (window, shell) = CreateEditor();
            using (shell)
            try
            {
                var banner = window.FindControl<Border>("FileDropHintBanner")!;
                var acceptIcon = window.FindControl<PathIcon>("FileDropHintAcceptIcon")!;
                var rejectIcon = window.FindControl<PathIcon>("FileDropHintRejectIcon")!;
                var hintText = window.FindControl<TextBlock>("FileDropHintText")!;
                Assert.False(banner.IsHitTestVisible);
                Assert.False(banner.IsVisible);

                Color acceptedBackground = ResolveThemeBrushColor(window, "EditorSelectedSurface");
                Color acceptedBorder = ResolveThemeBrushColor(window, "EditorSelection");
                Color rejectedBackground = ResolveThemeBrushColor(window, "EditorPanelSurface");
                Color rejectedBorder = ResolveThemeBrushColor(window, "EditorErrorAccent");
                Assert.NotEqual(acceptedBackground, rejectedBackground);
                Assert.NotEqual(acceptedBorder, rejectedBorder);

                string modelPath = WriteModel("hover.pmx");
                string textPath = Path.Combine(directory, "notes.txt");
                File.WriteAllText(textPath, "unsupported");
                string projectPath = CreatePackage();
                string folderPath = Path.Combine(directory, "sub-folder");
                Directory.CreateDirectory(folderPath);

                using var modelFile = await window.StorageProvider.TryGetFileFromPathAsync(new Uri(modelPath));
                using var textFile = await window.StorageProvider.TryGetFileFromPathAsync(new Uri(textPath));
                using var projectFile = await window.StorageProvider.TryGetFileFromPathAsync(new Uri(projectPath));
                using var folder = await window.StorageProvider.TryGetFolderFromPathAsync(new Uri(folderPath));
                Assert.NotNull(modelFile);
                Assert.NotNull(textFile);
                Assert.NotNull(projectFile);
                Assert.NotNull(folder);

                // Valid hover shows accent banner, DragLeave clears it.
                var validData = new DataTransfer();
                validData.Add(DataTransferItem.Create(DataFormat.File, modelFile));
                Point point = DropTargetPoint(window);
                window.DragDrop(point, RawDragEventType.DragEnter, validData, DragDropEffects.Copy);
                window.UpdateLayout();
                Assert.True(banner.IsVisible);
                Assert.DoesNotContain("rejected", banner.Classes);
                Assert.True(acceptIcon.IsVisible);
                Assert.False(rejectIcon.IsVisible);
                Assert.Equal(acceptedBackground, Assert.IsAssignableFrom<ISolidColorBrush>(banner.Background).Color);
                Assert.Equal(acceptedBorder, Assert.IsAssignableFrom<ISolidColorBrush>(banner.BorderBrush).Color);
                Assert.Equal(EditorLocalization.Format("Mda.Text.FileDrop.Hint.ImportModels", 1), hintText.Text);
                window.DragDrop(point, RawDragEventType.DragLeave, validData, DragDropEffects.Copy);
                Assert.False(banner.IsVisible);

                // Unsupported extension: rejected hover banner switches brushes + status echo on drop.
                var badExtData = new DataTransfer();
                badExtData.Add(DataTransferItem.Create(DataFormat.File, textFile));
                window.DragDrop(point, RawDragEventType.DragEnter, badExtData, DragDropEffects.Copy);
                window.UpdateLayout();
                Assert.True(banner.IsVisible);
                Assert.Contains("rejected", banner.Classes);
                Assert.False(acceptIcon.IsVisible);
                Assert.True(rejectIcon.IsVisible);
                Assert.Equal(rejectedBackground, Assert.IsAssignableFrom<ISolidColorBrush>(banner.Background).Color);
                Assert.Equal(rejectedBorder, Assert.IsAssignableFrom<ISolidColorBrush>(banner.BorderBrush).Color);
                Assert.Equal(EditorLocalization.Format("Mda.Text.FileDrop.UnsupportedExtension", ".txt"), hintText.Text);
                window.DragDrop(point, RawDragEventType.Drop, badExtData, DragDropEffects.Copy);
                Assert.False(banner.IsVisible);
                Assert.Equal(EditorLocalization.Format("Mda.Text.FileDrop.UnsupportedExtension", ".txt"), shell.OperationStatus);

                // Returning to a valid hover restores the default accepted brushes.
                window.DragDrop(point, RawDragEventType.DragEnter, validData, DragDropEffects.Copy);
                window.UpdateLayout();
                Assert.True(banner.IsVisible);
                Assert.DoesNotContain("rejected", banner.Classes);
                Assert.Equal(acceptedBackground, Assert.IsAssignableFrom<ISolidColorBrush>(banner.Background).Color);
                Assert.Equal(acceptedBorder, Assert.IsAssignableFrom<ISolidColorBrush>(banner.BorderBrush).Color);
                window.DragDrop(point, RawDragEventType.DragLeave, validData, DragDropEffects.Copy);
                Assert.False(banner.IsVisible);

                // Folder drop echoes folder rejection.
                var folderData = new DataTransfer();
                folderData.Add(DataTransferItem.Create(DataFormat.File, folder));
                SendRawDrop(window, folderData);
                Assert.False(banner.IsVisible);
                Assert.Equal(EditorLocalization.Text("Mda.Text.FileDrop.FolderNotSupported"), shell.OperationStatus);

                // Project combined with model echoes ProjectAlone.
                var comboData = new DataTransfer();
                comboData.Add(DataTransferItem.Create(DataFormat.File, projectFile));
                comboData.Add(DataTransferItem.Create(DataFormat.File, modelFile));
                SendRawDrop(window, comboData);
                Assert.False(banner.IsVisible);
                Assert.Equal(EditorLocalization.Text("Mda.Text.FileDrop.ProjectAlone"), shell.OperationStatus);

                // Over 32 files echoes TooManyFiles.
                var tooManyData = new DataTransfer();
                for (int i = 0; i < 33; i++)
                    tooManyData.Add(DataTransferItem.Create(DataFormat.File, modelFile));
                SendRawDrop(window, tooManyData);
                Assert.False(banner.IsVisible);
                Assert.Equal(EditorLocalization.Text("Mda.Text.FileDrop.TooManyFiles"), shell.OperationStatus);

                // Modal owned dialog open blocks drop and echoes BlockedByDialog.
                var modal = new Window { Width = 200, Height = 120 };
                modal.Show(window);
                Dispatcher.UIThread.RunJobs();
                try
                {
                    window.DragDrop(point, RawDragEventType.DragEnter, validData, DragDropEffects.Copy);
                    Assert.True(banner.IsVisible);
                    Assert.Contains("rejected", banner.Classes);
                    Assert.Equal(EditorLocalization.Text("Mda.Text.FileDrop.BlockedByDialog"), hintText.Text);
                    window.DragDrop(point, RawDragEventType.Drop, validData, DragDropEffects.Copy);
                    Assert.False(banner.IsVisible);
                    Assert.Equal(EditorLocalization.Text("Mda.Text.FileDrop.BlockedByDialog"), shell.OperationStatus);
                }
                finally { modal.Close(); Dispatcher.UIThread.RunJobs(); }
            }
            finally { CloseEditor(window); }
            return true;
        }, Token).WaitAsync(TimeSpan.FromSeconds(25), Token);

    [Fact]
    public async Task FileDropHintBannerWrapsLongTextWithinMaxWidthWithoutOverflow()
        => await session.Dispatch(async () =>
        {
            var (window, shell) = CreateEditor();
            using (shell)
            try
            {
                var banner = window.FindControl<Border>("FileDropHintBanner")!;
                var hintText = window.FindControl<TextBlock>("FileDropHintText")!;
                Point point = DropTargetPoint(window);

                string shortModelPath = WriteModel("short.pmx");
                string longUnsupportedPath = Path.Combine(directory,
                    "very long unsupported drop filename sample that must wrap across multiple lines inside the banner without overflowing the right border");
                File.WriteAllText(longUnsupportedPath, "unsupported");

                using var shortModelFile = await window.StorageProvider.TryGetFileFromPathAsync(new Uri(shortModelPath));
                using var longUnsupportedFile = await window.StorageProvider.TryGetFileFromPathAsync(new Uri(longUnsupportedPath));
                Assert.NotNull(shortModelFile);
                Assert.NotNull(longUnsupportedFile);

                var shortData = new DataTransfer();
                shortData.Add(DataTransferItem.Create(DataFormat.File, shortModelFile));
                window.DragDrop(point, RawDragEventType.DragEnter, shortData, DragDropEffects.Copy);
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                double singleLineHeight = hintText.Bounds.Height;
                Assert.True(singleLineHeight > 0);
                Assert.True(banner.Bounds.Width <= 620.5);

                var longData = new DataTransfer();
                longData.Add(DataTransferItem.Create(DataFormat.File, longUnsupportedFile));
                window.DragDrop(point, RawDragEventType.DragEnter, longData, DragDropEffects.Copy);
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                Assert.True(banner.IsVisible);
                Assert.Contains("rejected", banner.Classes);
                Assert.Equal(620, banner.MaxWidth);
                Assert.True(banner.Bounds.Width > 0 && banner.Bounds.Width <= 620.5,
                    $"Expected banner width <= 620, got {banner.Bounds.Width:F2}.");
                Assert.True(hintText.Bounds.Height > singleLineHeight * 1.5,
                    $"Expected long hint text to wrap (single-line={singleLineHeight:F2}, actual={hintText.Bounds.Height:F2}).");
                Point? textRightEdge = hintText.TranslatePoint(new Point(hintText.Bounds.Width, 0), banner);
                Assert.NotNull(textRightEdge);
                double bannerInnerRight = banner.Bounds.Width - banner.Padding.Right - banner.BorderThickness.Right;
                Assert.True(textRightEdge.Value.X <= bannerInnerRight + 0.5,
                    $"Expected hint text right edge ({textRightEdge.Value.X:F2}) <= banner inner right ({bannerInnerRight:F2}).");
            }
            finally { CloseEditor(window); }
            return true;
        }, Token).WaitAsync(TimeSpan.FromSeconds(25), Token);

    [Fact]
    public async Task RejectedDropWhileBusyPreservesOperationStatusAndDeactivatedHidesBanner()
        => await session.Dispatch(async () =>
        {
            var (window, shell) = CreateEditor();
            using (shell)
            try
            {
                var banner = window.FindControl<Border>("FileDropHintBanner")!;
                var hintText = window.FindControl<TextBlock>("FileDropHintText")!;
                Point point = DropTargetPoint(window);

                string modelPath = WriteModel("busy.pmx");
                string textPath = Path.Combine(directory, "busy-notes.txt");
                File.WriteAllText(textPath, "unsupported");
                using var modelFile = await window.StorageProvider.TryGetFileFromPathAsync(new Uri(modelPath));
                using var textFile = await window.StorageProvider.TryGetFileFromPathAsync(new Uri(textPath));
                Assert.NotNull(modelFile);
                Assert.NotNull(textFile);

                var validData = new DataTransfer();
                validData.Add(DataTransferItem.Create(DataFormat.File, modelFile));
                var badExtData = new DataTransfer();
                badExtData.Add(DataTransferItem.Create(DataFormat.File, textFile));

                // Window Deactivated must hide an active hover banner.
                window.Activate();
                Dispatcher.UIThread.RunJobs();
                Assert.True(window.IsActive);
                bool deactivatedFired = false;
                window.Deactivated += (_, _) => deactivatedFired = true;
                window.DragDrop(point, RawDragEventType.DragEnter, validData, DragDropEffects.Copy);
                Assert.True(banner.IsVisible);
                window.Hide();
                Dispatcher.UIThread.RunJobs();
                Assert.True(deactivatedFired);
                Assert.False(window.IsActive);
                Assert.False(banner.IsVisible);
                window.Show();
                Dispatcher.UIThread.RunJobs();
                Assert.False(banner.IsVisible);

                // While shell.IsBusy is true, rejected drops must not overwrite OperationStatus.
                const string inFlightStatus = "Busy export in progress...";
                var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Task busyOperation = shell.RunOperationAsync(inFlightStatus, () => gate.Task);
                try
                {
                    Assert.True(shell.IsBusy);
                    Assert.Equal(inFlightStatus, shell.OperationStatus);

                    window.DragDrop(point, RawDragEventType.DragEnter, validData, DragDropEffects.Copy);
                    window.UpdateLayout();
                    Assert.True(banner.IsVisible);
                    Assert.Contains("rejected", banner.Classes);
                    Assert.Equal(EditorLocalization.Text("Mda.Text.FileDrop.BlockedByDialog"), hintText.Text);
                    Assert.Equal(ResolveThemeBrushColor(window, "EditorPanelSurface"),
                        Assert.IsAssignableFrom<ISolidColorBrush>(banner.Background).Color);
                    Assert.Equal(ResolveThemeBrushColor(window, "EditorErrorAccent"),
                        Assert.IsAssignableFrom<ISolidColorBrush>(banner.BorderBrush).Color);

                    window.DragDrop(point, RawDragEventType.Drop, validData, DragDropEffects.Copy);
                    Assert.False(banner.IsVisible);
                    Assert.Equal(inFlightStatus, shell.OperationStatus);

                    SendRawDrop(window, badExtData);
                    Assert.False(banner.IsVisible);
                    Assert.Equal(inFlightStatus, shell.OperationStatus);
                }
                finally
                {
                    gate.TrySetResult();
                    await busyOperation.WaitAsync(Timeout, Token);
                    Dispatcher.UIThread.RunJobs();
                }
                Assert.False(shell.IsBusy);
            }
            finally { CloseEditor(window); }
            return true;
        }, Token).WaitAsync(TimeSpan.FromSeconds(25), Token);

    private static Color ResolveThemeBrushColor(EditorWindow window, string resourceKey)
    {
        Assert.True(window.TryFindResource(resourceKey, window.ActualThemeVariant, out object? resource),
            $"Resource '{resourceKey}' was not found for theme '{window.ActualThemeVariant}'.");
        return Assert.IsAssignableFrom<ISolidColorBrush>(resource).Color;
    }

    private static Point DropTargetPoint(EditorWindow window)
    {
        window.UpdateLayout();
        var surface = window.FindControl<Button>("SettingsButton")!;
        return surface.TranslatePoint(new Point(surface.Bounds.Width / 2, surface.Bounds.Height / 2), window)!.Value;
    }

    private (EditorWindow Window, EditorShellViewModel Shell) CreateEditor()
    {
        Directory.CreateDirectory(directory);
        var preferences = new EditorPreferences
        {
            AutoSaveEnabled = false,
            RecoveryDirectory = Path.Combine(directory, "recovery")
        };
        var window = new EditorWindow(false, preferences);
        var viewport = window.FindControl<EditorViewportHost>("SceneViewport")!;
        viewport.IsVisible = false;
        viewport.IsSuspended = true;
        var shell = new EditorShellViewModel();
        shell.Workspace.PackageCacheDirectory = Path.Combine(directory, "editor-cache");
        window.DataContext = shell;
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, shell);
    }

    private string CreatePackage()
    {
        using var workspace = new EditorProjectWorkspace
        {
            PackageCacheDirectory = Path.Combine(directory, "package-cache")
        };
        string source = WriteModel("packaged-model.pmx");
        var model = EditorRecoveryPmaIntegrationTests.Model();
        Guid id = workspace.AddModel(source, EditorProjectWorkspace.CreateModelAsset(model, source, Token), ModelRole.Prop);
        workspace.CommitMotion(id, new()
        {
            ModelName = "packaged",
            BoneKeyframes = [new() { BoneName = "root", Frame = 23 }]
        });
        string package = Path.Combine(directory, "dropped project.pma");
        workspace.Save(package, Token);
        return package;
    }

    private Guid AddModel(EditorShellViewModel shell, string name)
    {
        string path = WriteModel(name);
        Guid id = shell.Workspace.AddModel(path,
            EditorProjectWorkspace.CreateModelAsset(EditorRecoveryPmaIntegrationTests.Model(), path, Token), ModelRole.Prop);
        shell.RefreshWorkspace(id);
        return id;
    }

    private string WriteModel(string name)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, name);
        File.WriteAllBytes(path, PmxWriter.ToBytes(EditorRecoveryPmaIntegrationTests.Model()));
        return path;
    }

    private static void SendRawDrop(EditorWindow window, DataTransfer data)
    {
        window.UpdateLayout();
        var surface = window.FindControl<Button>("SettingsButton")!;
        Point point = surface.TranslatePoint(new Point(surface.Bounds.Width / 2, surface.Bounds.Height / 2), window)!.Value;
        window.DragDrop(point, RawDragEventType.DragEnter, data, DragDropEffects.Copy);
        window.DragDrop(point, RawDragEventType.DragOver, data, DragDropEffects.Copy);
        window.DragDrop(point, RawDragEventType.Drop, data, DragDropEffects.Copy);
    }

    private static async Task<Window> WaitForDialogAsync(EditorWindow owner)
    {
        await UntilAsync(() => owner.OwnedWindows.Any(window => window.IsVisible));
        return Assert.Single(owner.OwnedWindows, window => window.IsVisible);
    }

    private static void ClickCancel(Window dialog)
    {
        var cancel = Assert.Single(dialog.GetVisualDescendants().OfType<Button>(), button => button.IsCancel);
        Assert.True(cancel.IsEffectivelyEnabled);
        cancel.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task UntilAsync(Func<bool> ready)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(Timeout);
        while (!ready())
        {
            await Task.Delay(10, timeout.Token);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void CloseEditor(EditorWindow window)
    {
        window.DataContext = null;
        foreach (var child in window.OwnedWindows.ToArray()) child.Close();
        window.Close();
        Dispatcher.UIThread.RunJobs();
    }

    public async ValueTask DisposeAsync()
    {
        try { await Task.Run(session.Dispose).ConfigureAwait(false); }
        finally
        {
            string fullRoot = Path.GetFullPath(Root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string fullDirectory = Path.GetFullPath(directory);
            if (!fullDirectory.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("File-drop test cleanup escaped its owned evidence directory.");
            if (Directory.Exists(fullDirectory)) Directory.Delete(fullDirectory, recursive: true);
        }
    }
}
