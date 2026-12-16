// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Mda.App;
using Yukiori.Application;
using Yukiori.Formats;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class EditorSceneVmdDraftTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);

    [Fact]
    public async Task ShadowDraftRegistrationAndOverwriteFollowSceneHistory() => await session.Dispatch(async () =>
    {
        using var shell = new EditorShellViewModel();
        var window = OpenEditor(shell);
        try
        {
            var actor = Assert.Single(shell.Workspace.Motions);
            var initial = shell.Workspace.Session!.CaptureAuthoredContent().SceneMotion!;
            ((IWorkspaceHostBridge)shell).ApplyBonePoseDraft(actor.ObjectId, 0, Vector3.One, Quaternion.Identity);
            var shadow = new VmdSelfShadowPose(2, 37.5f);
            shell.SceneInspector.SetSelfShadowDraft(shadow);
            var uninvolved = window.CheckPoseDraftsAsync(preserveModelDrafts: true);
            Assert.True(uninvolved.IsCompletedSuccessfully);
            Assert.True(await uninvolved);

            var register = window.CheckPoseDraftsAsync(preserveModelDrafts: true, includeSelfShadowDraft: true);
            Answer(window, "未登记姿态", 2);
            Assert.True(await register.WaitAsync(TestContext.Current.CancellationToken));
            var authored = shell.Workspace.Session!.CaptureAuthoredContent().SceneMotion;
            var key = Assert.Single(authored!.Motion.SelfShadowKeyframes);
            Assert.Equal((0u, shadow.Mode, shadow.Distance), (key.Frame, key.Mode, key.Distance));
            Assert.Empty(authored.Motion.LightKeyframes);
            Assert.True(EditorSceneInspectorViewModel.CameraTracksEqual(initial.Motion.CameraKeyframes, authored.Motion.CameraKeyframes));
            Assert.False(shell.SceneInspector.HasSelfShadowDraft);
            Assert.True(shell.Animation.HasAnyDraft);

            Assert.True(shell.Workspace.Undo());
            Assert.Same(initial, shell.Workspace.Session.CaptureAuthoredContent().SceneMotion);
            Assert.True(shell.SceneInspector.HasSelfShadowDraft);
            Assert.Equal(shadow, shell.SceneInspector.SelfShadowPose);
            Assert.True(shell.Animation.HasAnyDraft);
            Assert.True(shell.Workspace.Redo());
            Assert.False(shell.SceneInspector.HasSelfShadowDraft);
            Assert.Equal(shadow, shell.SceneInspector.SelfShadowPose);

            var other = new VmdSelfShadowPose(1, -0.25f);
            shell.SceneInspector.SetSelfShadowDraft(other);
            var overwrite = window.CheckPoseDraftsAsync(preserveModelDrafts: true, includeSelfShadowDraft: true);
            Answer(window, "未登记姿态", 2);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Answer(window, "覆盖关键帧", 0);
            Assert.False(await overwrite.WaitAsync(TestContext.Current.CancellationToken));
            Assert.Same(authored, shell.Workspace.Session.CaptureAuthoredContent().SceneMotion);
            Assert.True(shell.SceneInspector.HasSelfShadowDraft);
            Assert.Equal(other, shell.SceneInspector.SelfShadowPose);
        }
        finally { CloseEditor(window); }
        return true;
    }, TestContext.Current.CancellationToken);

    [Fact]
    public async Task DiscardOnlyClearsShadowWhenIncludedAndCancelKeepsDrafts() => await session.Dispatch(async () =>
    {
        using var shell = new EditorShellViewModel();
        var window = OpenEditor(shell);
        try
        {
            var shadow = new VmdSelfShadowPose(1, 8.25f);
            var initial = shell.Workspace.Session!.CaptureAuthoredContent().SceneMotion;
            shell.SceneInspector.SetSelfShadowDraft(shadow);
            shell.SceneInspector.CameraCenterX = 10m;
            var discardCamera = window.CheckPoseDraftsAsync(preserveModelDrafts: true);
            Answer(window, "未登记姿态", 1);
            Assert.True(await discardCamera.WaitAsync(TestContext.Current.CancellationToken));
            Assert.False(shell.SceneInspector.HasCameraDraft);
            Assert.True(shell.SceneInspector.HasSelfShadowDraft);

            var cancel = window.CheckPoseDraftsAsync(preserveModelDrafts: true, includeSelfShadowDraft: true);
            Answer(window, "未登记姿态", 0);
            Assert.False(await cancel.WaitAsync(TestContext.Current.CancellationToken));
            Assert.True(shell.SceneInspector.HasSelfShadowDraft);
            Assert.Equal(shadow, shell.SceneInspector.SelfShadowPose);

            var discard = window.CheckPoseDraftsAsync(preserveModelDrafts: true, includeSelfShadowDraft: true);
            Answer(window, "未登记姿态", 1);
            Assert.True(await discard.WaitAsync(TestContext.Current.CancellationToken));
            Assert.False(shell.SceneInspector.HasSelfShadowDraft);
            Assert.Same(initial, shell.Workspace.Session.CaptureAuthoredContent().SceneMotion);
        }
        finally { CloseEditor(window); }
        return true;
    }, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ShadowRegistrationHistoryPreservesDraftOnAnotherFrame(bool hasSceneMotion) => await session.Dispatch(async () =>
    {
        using var shell = new EditorShellViewModel();
        var window = OpenEditor(shell);
        try
        {
            if (!hasSceneMotion) shell.Workspace.Edit(edit => edit.SceneMotion = null);
            var original = shell.Workspace.Session!.CaptureAuthoredContent().SceneMotion;
            shell.SceneInspector.SetSelfShadowDraft(new(2, 37.5f));
            var register = window.CheckPoseDraftsAsync(preserveModelDrafts: true, includeSelfShadowDraft: true);
            Answer(window, "未登记姿态", 2);
            Assert.True(await register.WaitAsync(TestContext.Current.CancellationToken));
            var registered = shell.Workspace.Session.CaptureAuthoredContent().SceneMotion;
            shell.CurrentFrame = 10;
            Assert.True(shell.Workspace.Undo());
            Assert.Same(original, shell.Workspace.Session.CaptureAuthoredContent().SceneMotion);
            Assert.False(shell.SceneInspector.HasSelfShadowDraft);

            var local = new VmdSelfShadowPose(1, 12f);
            shell.SceneInspector.SetSelfShadowDraft(local);
            Assert.True(shell.Workspace.Redo());
            Assert.Same(registered, shell.Workspace.Session.CaptureAuthoredContent().SceneMotion);
            Assert.True(shell.SceneInspector.HasSelfShadowDraft);
            Assert.Equal(local, shell.SceneInspector.SelfShadowPose);
            Assert.True(shell.Workspace.Undo());
            Assert.True(shell.SceneInspector.HasSelfShadowDraft);
            Assert.Equal(local, shell.SceneInspector.SelfShadowPose);
        }
        finally { CloseEditor(window); }
        return true;
    }, TestContext.Current.CancellationToken);

    [Fact]
    public async Task CancelAfterDecodingBeforeUiResumesStopsImport() => await session.Dispatch(async () =>
    {
        using var shell = new EditorShellViewModel();
        var window = new DelayedDecodeWindow();
        OpenEditor(shell, window);
        try
        {
            var original = shell.Workspace.Session!.CaptureAuthoredContent().SceneMotion;
            var decoded = SceneMotionAsset.FromMotion(new VmdMotion { LightKeyframes = [new() { Frame = 10 }] });
            var import = window.OpenAssociatedFileAsync(new("motion.vmd", EditorFileOpenKind.Motion, null));
            await window.Started.Task.WaitAsync(TestContext.Current.CancellationToken);
            window.Result.SetResult(decoded);
            window.FindControl<Button>("CancelOperationButton")!.RaiseEvent(new(Button.ClickEvent));
            Assert.False(await import.WaitAsync(TestContext.Current.CancellationToken));
            Assert.Same(original, shell.Workspace.Session.CaptureAuthoredContent().SceneMotion);
            Assert.Equal(EditorActivityState.Cancelled, shell.ActivityState);
        }
        finally { CloseEditor(window); }
        return true;
    }, TestContext.Current.CancellationToken);

    private sealed class DelayedDecodeWindow() : EditorWindow(false)
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<SceneMotionAsset> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal override Task<SceneMotionAsset> DecodeMotionAsync(string path, PmxModel? targetModel, int codePage, CancellationToken token)
        {
            Started.SetResult();
            return Result.Task;
        }
    }

    private static EditorWindow OpenEditor(EditorShellViewModel shell, EditorWindow? window = null)
    {
        window ??= new EditorWindow(false);
        window.FindControl<EditorViewportHost>("SceneViewport")!.IsVisible = false;
        window.DataContext = shell;
        window.Show();
        string path = Path.Combine(AppContext.BaseDirectory, "scene-vmd-draft.pmx");
        shell.Workspace.AddModel(path, EditorProjectWorkspace.CreateModelAsset(MorphApplicationTests.Model([]), path), ModelRole.Character);
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private static void Answer(EditorWindow owner, string title, int choice)
    {
        var dialog = Assert.Single(owner.OwnedWindows, window => window.IsVisible);
        Assert.Equal(EditorLocalization.Text(title), dialog.Title);
        dialog.Close(choice);
    }

    private static void CloseEditor(EditorWindow window)
    {
        foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
        window.DataContext = null;
        window.Close();
        Dispatcher.UIThread.RunJobs();
    }

    public async ValueTask DisposeAsync() => await Task.Run(session.Dispose).ConfigureAwait(false);
}
