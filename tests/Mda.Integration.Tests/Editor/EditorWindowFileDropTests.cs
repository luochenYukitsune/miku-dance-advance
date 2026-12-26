// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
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
using Yukiori.ViewOutput;
using Yukiori.ViewOutput.FFmpeg;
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
    public Task AnimationWorkspaceImportsPlaysKeysReopensAndPublishesTheEditedFrame()
        => PublishAnimationAsync(null);

    [Fact]
    public Task AnimationWorkspacePublishesMotionToDecodableVideo()
    {
        string? ffmpeg = Environment.GetEnvironmentVariable("MMD_FFMPEG_PATH");
        string? probe = Environment.GetEnvironmentVariable("MMD_FFPROBE_PATH");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(ffmpeg) || string.IsNullOrWhiteSpace(probe),
            "Set MMD_FFMPEG_PATH and MMD_FFPROBE_PATH to exercise the editor's video output.");
        return PublishAnimationAsync(new FfmpegToolchain(ffmpeg, probe));
    }

    private async Task PublishAnimationAsync(FfmpegToolchain? tools)
        => await session.Dispatch(async () =>
        {
            var engine = new PoseCaptureEngine();
            var (window, shell) = CreateEditor(engine, tools);
            using (shell)
            try
            {
                window.ExportDiagnosticLogRoot = Path.Combine(directory, "diagnostics");
                window.ExportPowerPlatform = new RecordingPowerPlatform();
                Assert.True(shell.IsAnimationWorkspace);
                var model = MorphApplicationTests.Model([new PmxMorph
                {
                    Name = "blink", EnglishName = "", ControlPanel = 2, Type = PmxMorphType.Position,
                    PositionOffsets = [new(0, Vector3.UnitY)]
                }]);
                string pmx = Path.Combine(directory, "actor.pmx");
                string vmd = Path.Combine(directory, "actor.vmd");
                var source = PmxWriter.ToBytes(model);
                File.WriteAllBytes(pmx, source);
                File.WriteAllBytes(vmd, VmdWriter.ToBytes(new()
                {
                    ModelName = model.Name,
                    // The editor exports a half-open interval. Hold the keyed pose for its final sample.
                    BoneKeyframes =
                    [
                        new() { BoneName = "root" },
                        new() { BoneName = "root", Frame = 30, Translation = new(3, 0, 0) },
                        new() { BoneName = "root", Frame = 31, Translation = new(3, 0, 0) }
                    ]
                }));

                // Substitute OS file pickers and drive the editor buttons and import dialog.
                window.OpenFilePickerOverride = _ => Task.FromResult(new[] { pmx });
                var browser = window.FindControl<EditorModelBrowser>("ModelBrowserSurface")!;
                Press(browser.FindControl<Button>("LoadModelButton")!);
                var purpose = await WaitForDialogAsync(window);
                var character = Assert.Single(purpose.GetVisualDescendants().OfType<RadioButton>(),
                    button => AutomationProperties.GetName(button) == EditorLocalization.Text("角色"));
                character.IsChecked = true;
                var import = Assert.Single(purpose.GetVisualDescendants().OfType<Button>(), b => b.Name == "ImportModelPurposeButton");
                Assert.True(import.IsEffectivelyEnabled);
                import.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await UntilAsync(() => !shell.IsBusy && shell.Browser.SelectedModel is not null);
                Guid actor = shell.Browser.SelectedModel!.ObjectId;
                Assert.Equal(ModelRole.Character, shell.Workspace.Session!.GetModelPurpose(actor).Role);

                window.OpenFilePickerOverride = _ => Task.FromResult(new[] { vmd });
                Press(window.FindControl<Button>("LoadMotionButton")!);
                await UntilAsync(() => !shell.IsBusy && shell.Workspace.Motions.Single().Motion.BoneKeyframes.Count == 3);
                var play = window.FindControl<Button>("PlayAnimationButton")!;
                long now = 0;
                shell.PlaybackClock = () => now;
                Press(play);
                Assert.True(shell.IsPlaying);
                now += System.Diagnostics.Stopwatch.Frequency / 2;
                shell.AdvancePlaybackForFrame();
                Assert.Equal(15, shell.CurrentFrame);
                Press(play);
                Assert.False(shell.IsPlaying);

                shell.CurrentFrame = 30;
                Dispatcher.UIThread.RunJobs();
                var dock = window.FindControl<EditorMorphDock>("MorphDockPanel")!;
                var eyes = dock.Groups.Single(group => group.Selected?.Name == "blink");
                var slider = dock.GetVisualDescendants().OfType<EditorValueSlider>().Single(control => control.DataContext == eyes);
                slider.SetCurrentValue(EditorValueSlider.NumberProperty, .5m);
                Dispatcher.UIThread.RunJobs();
                Assert.True(eyes.HasDraft);
                CheckWorkspaceRoundTrip(window, shell, actor, Press);
                Assert.True(eyes.HasDraft);
                Press(dock.FindControl<Button>("MorphDockRegisterNonZeroButton")!);
                Assert.True(eyes.HasKeyframeAtCurrentFrame);
                string package = Path.GetFullPath(Path.Combine(directory, "animation.pma"));
                window.SaveFilePickerOverride = _ => Task.FromResult<string?>(package);
                Press(window.FindControl<Button>("SaveProjectButton")!);
                await UntilAsync(() => !shell.IsBusy && (shell.Workspace.ProjectPath is not null || window.OwnedWindows.Any()));
                Assert.Equal(package, shell.Workspace.ProjectPath);
                Assert.False(shell.Workspace.IsDirty);
                var original = shell.Workspace.Session;
                Assert.True(await window.ImportDroppedFilesAsync([package]).WaitAsync(Timeout, Token));
                Assert.NotSame(original, shell.Workspace.Session);
                var motion = Assert.Single(shell.Workspace.Motions).Motion;
                Assert.Equal(3f, motion.BoneKeyframes.Single(key => key.Frame == 30).Translation.X);
                var morph = Assert.Single(motion.MorphKeyframes);
                Assert.Equal(("blink", 30u, .5f), (morph.MorphName, morph.Frame, morph.Weight));

                Assert.True(Assert.Single(shell.Workspace.Motions).Model.Bones[0].Flags.HasFlag(PmxBoneFlags.Visible));
                string output = Path.GetFullPath(Path.Combine(directory, tools is null ? "edited.png" : "edited.mp4"));
                Press(window.FindControl<Button>("OutputSettingsButton")!);
                var dialog = Assert.IsType<OutputSettingsWindow>(await WaitForDialogAsync(window));
                var kind = tools is null ? OutputMediaKind.PngImage : OutputMediaKind.Video;
                dialog.FindControl<ComboBox>("MediaKindBox")!.SelectedIndex = (int)kind;
                if (tools is not null)
                {
                    dialog.FindControl<ComboBox>("EncoderBox")!.SelectedIndex = (int)VideoEncoder.H264Software;
                    dialog.FindControl<EditorNumericUpDown>("FrameRateBox")!.Value = 30;
                    dialog.FindControl<EditorNumericUpDown>("EndFrameBox")!.Value = 31;
                }
                dialog.FindControl<TextBox>("DestinationBox")!.Text = output;
                dialog.FindControl<EditorNumericUpDown>("OutputWidthBox")!.Value = 64;
                dialog.FindControl<EditorNumericUpDown>("OutputHeightBox")!.Value = 64;
                dialog.FindControl<EditorNumericUpDown>("StartFrameBox")!.Value = tools is null ? 30 : 0;
                dialog.FindControl<Button>("StartExportButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await UntilAsync(() => window.OwnedWindows.OfType<ExportRenderStatusWindow>().Any());
                var status = Assert.Single(window.OwnedWindows.OfType<ExportRenderStatusWindow>());
                await UntilAsync(() => status.ViewModel.CanClose);
                Assert.True(status.ViewModel.State == ExportTaskState.Completed, status.ViewModel.ErrorText);
                if (tools is null)
                {
                    Assert.Equal(1, status.ViewModel.CompletedFrames);
                    // Vertex zero starts at (1,0,0). Motion adds (3,0,0), and blink adds (0,.5,0).
                    Assert.Equal(new Vector3(4, .5f, 0), Assert.Single(engine.CapturedPositions));
                    using var bitmap = new Avalonia.Media.Imaging.Bitmap(output);
                    Assert.Equal(new PixelSize(64, 64), bitmap.PixelSize);
                }
                else
                {
                    Assert.Equal(31, status.ViewModel.CompletedFrames);
                    Assert.Equal(31, engine.CapturedPositions.Count);
                    Assert.Equal(1f, engine.CapturedPositions[0].X);
                    Assert.Equal(new Vector3(4, .5f, 0), engine.CapturedPositions[^1]);
                    await VerifyVideoAsync(tools, output);
                }
                Assert.Equal(source, File.ReadAllBytes(pmx));
                status.Close();
            }
            finally { CloseEditor(window); }
            return true;

            void Press(Control button)
            {
                window.UpdateLayout();
                Assert.True(button.IsEffectivelyVisible && button.IsEffectivelyEnabled, button.Name);
                var center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                var target = window.InputHitTest(center) as Visual;
                Assert.True(target == button || target?.GetVisualAncestors().Contains(button) == true,
                    $"Expected {button.Name} at {center}, got {target}.");
                window.MouseDown(center, MouseButton.Left);
                window.MouseUp(center, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
            }
        }, Token);

    private static void CheckWorkspaceRoundTrip(EditorWindow window, EditorShellViewModel shell, Guid actor, Action<Control> press)
    {
        var workspace = shell.Workspace;
        var document = workspace.DocumentId;
        shell.Browser.SelectedBoneIndex = 0;
        var morph = shell.Animation.SelectedMorphIndex;
        var unchanged = Assert.Single(workspace.Motions).Model;
        Assert.False(unchanged.Bones[0].Flags.HasFlag(PmxBoneFlags.Visible));
        press(window.FindControl<ToggleButton>("WorkspaceModelEditingButton")!);
        Assert.Equal(EditorWorkspaceMode.ModelEditing, shell.ActiveWorkspaceMode);
        var dock = Assert.IsType<EditorCharacterAssetDock>(window.FindControl<ContentControl>("ModelEditingDockSlot")!.Content);
        Assert.Equal(actor, dock.Character!.ObjectId);
        window.UpdateLayout();
        var inspector = window.FindControl<ScrollViewer>("ModelEditingWorkspaceHost")!;
        inspector.Offset = new(0, inspector.Extent.Height);
        // Let headless input see the newly scrolled visual tree before clicking.
        using (var frame = HeadlessTestHost.CaptureLayoutFrame(window))
        {
            if (Environment.GetEnvironmentVariable("MDA_ANIMATION_EXPORT_EVIDENCE") is { Length: > 0 } evidence)
                frame.Save(Path.Combine(Directory.CreateDirectory(evidence).FullName, actor + ".png"));
        }
        var visible = dock.FindControl<CheckBox>("BoneVisible")!;
        press(visible);
        Assert.True(visible.IsChecked);
        press(dock.FindControl<Button>("ApplyEdit")!);
        var edited = Assert.Single(workspace.Motions).Model;
        Assert.True(edited.Bones[0].Flags.HasFlag(PmxBoneFlags.Visible), dock.FindControl<TextBlock>("Feedback")!.Text);
        press(window.FindControl<ToggleButton>("WorkspaceSceneRenderingButton")!);
        Assert.Equal(EditorWorkspaceMode.SceneAndRendering, shell.ActiveWorkspaceMode);
        press(window.FindControl<ToggleButton>("WorkspaceAnimationButton")!);
        Assert.Equal(EditorWorkspaceMode.Animation, shell.ActiveWorkspaceMode);
        press(window.FindControl<Button>("ToolbarUndoButton")!);
        Assert.Same(unchanged, Assert.Single(workspace.Motions).Model);
        press(window.FindControl<Button>("ToolbarRedoButton")!);
        Assert.Same(edited, Assert.Single(workspace.Motions).Model);
        Assert.Equal(document, workspace.DocumentId);
        Assert.Equal(actor, shell.Browser.SelectedModel!.ObjectId);
        Assert.True(workspace.IsDirty);
        Assert.Equal(30, shell.CurrentFrame);
        Assert.Equal(0, shell.Browser.SelectedBoneIndex);
        Assert.Equal(morph, shell.Animation.SelectedMorphIndex);
        Assert.Equal(.5m, shell.Animation.MorphWeight);
    }

    private async Task VerifyVideoAsync(FfmpegToolchain tools, string path)
    {
        var result = await tools.ValidateAsync(path, new(64, 64, new(30), 0, 31, includeEndFrame: false),
            new(path, VideoEncoder.H264Software), Token);
        Assert.True(result.Decoded);
        Assert.Equal(31, result.Frames);
        var asset = SceneMediaAsset.FromBytes(await File.ReadAllBytesAsync(path, Token), "edited.mp4");
        await using var decoder = await new FfmpegSceneVideoDecoder(tools).OpenAsync(asset, directory, Token);
        using var first = await decoder.DecodeAsync(0, Token);
        using var last = await decoder.DecodeAsync(TimeSpan.TicksPerSecond, Token);
        // Sample well inside the projected triangle and in the empty half of the decoded image.
        static bool Lit(SceneVideoFrame frame, int x) => frame.Pixels.Span[32 * frame.Stride + x * 4] > 127;
        Assert.True(Lit(first, 14));
        Assert.False(Lit(first, 50));
        Assert.False(Lit(last, 14));
        Assert.True(Lit(last, 50));
        if (Environment.GetEnvironmentVariable("MDA_ANIMATION_EXPORT_EVIDENCE") is { Length: > 0 } evidence)
            File.Copy(path, Path.Combine(Directory.CreateDirectory(evidence).FullName, "edited.mp4"));
    }

    // Project the three evaluated fixture vertices on the CPU, leaving output, encoding and publication intact.
    private sealed class PoseCaptureEngine : IEditorRenderEngine, IEditorRenderBinding, IViewRenderer
    {
        public string Id => "test.animation-workspace";
        public IEditorProjectPersistence Persistence => new EditorModernProjectPersistence(this);
        public IEditorRenderEngine Engine => this;
        public IEditorRenderBinding EmptyBinding => this;
        public IEditorRenderBinding Bind(EditorProjectWorkspace workspace) => this;
        public ExportRequest PrepareExport(ExportRequest request) => request;
        public IViewRenderer CreateCapture(ViewRenderRequest request, Vector4 background) => this;
        public IEditorViewportRenderer CreatePreview(nint window, ViewRenderRequest request) =>
            throw new InvalidOperationException("The headless viewport must stay suspended.");
        public ViewRendererCapabilities Capabilities => new(Id, 4096, 4096, true, false);
        public List<Vector3> CapturedPositions { get; } = [];

        public ValueTask<FrameBufferLease> CaptureAsync(OfflineFrame frame, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var vertices = frame.Scene.Surface.Snapshot.Vertices;
            CapturedPositions.Add(vertices[0].Position);
            var a = vertices[0].Position;
            var b = vertices[1].Position;
            var c = vertices[2].Position;
            byte[] pixels = new byte[checked(frame.Width * frame.Height * 4)];
            for (int y = 0; y < frame.Height; y++)
            for (int x = 0; x < frame.Width; x++)
            {
                var point = new Vector3((x + .5f - 8) / 12, (44 - y - .5f) / 24, 0);
                int offset = (y * frame.Width + x) * 4;
                if (Vector3.Cross(b - a, point - a).Z >= 0 && Vector3.Cross(c - b, point - b).Z >= 0
                    && Vector3.Cross(a - c, point - c).Z >= 0)
                    pixels.AsSpan(offset, 3).Fill(255);
                pixels[offset + 3] = 255;
            }
            return ValueTask.FromResult(new FrameBufferLease(frame.Width, frame.Height, frame.Width * 4, pixels));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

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

    private (EditorWindow Window, EditorShellViewModel Shell) CreateEditor(IEditorRenderEngine? engine = null, FfmpegToolchain? tools = null)
    {
        Directory.CreateDirectory(directory);
        var preferences = new EditorPreferences
        {
            AutoSaveEnabled = false,
            FfmpegPath = tools?.FfmpegPath ?? "",
            FfprobePath = tools?.FfprobePath ?? "",
            RecoveryDirectory = Path.Combine(directory, "recovery")
        };
        var window = new EditorWindow(false, preferences);
        var viewport = window.FindControl<EditorViewportHost>("SceneViewport")!;
        viewport.IsVisible = false;
        viewport.IsSuspended = true;
        var shell = engine is null ? new EditorShellViewModel() : new EditorShellViewModel(
            new PmmCameraPose(new(0, 10, 0), Vector3.Zero, -45, 30, true), engine);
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
