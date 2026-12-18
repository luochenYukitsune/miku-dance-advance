// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Mda.App;
using Mda.App.Controls;
using Yukiori.Application;
using Yukiori.Application.MotionEditing;
using Yukiori.Formats;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class EditorSceneTrackEditingTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task CameraAndMainLightDeleteCopyPasteConflictAndUndoRedo() => await session.Dispatch(async () =>
    {
        using var shell = new EditorShellViewModel();
        AddModel(shell);
        var scene = shell.SceneInspector;

        // Initial project seeds camera keyframe at frame 0 and no light keyframes.
        Assert.Equal(0, shell.CurrentFrame);
        Assert.True(scene.HasCameraKeyframeAtCurrentFrame);
        Assert.True(scene.CanDeleteCameraKeyframe);
        Assert.True(scene.CanCopyCameraKeyframe);
        Assert.False(scene.HasCameraClipboard);
        Assert.False(scene.CanPasteCameraKeyframe);
        Assert.False(scene.HasLightKeyframeAtCurrentFrame);
        Assert.False(scene.CanDeleteLightKeyframe);
        Assert.False(scene.CanCopyLightKeyframe);
        Assert.False(scene.HasLightClipboard);
        Assert.False(scene.CanPasteLightKeyframe);

        // Register a distinct camera keyframe at frame 5 with a custom curve.
        shell.SceneSelectionIndex = 1;
        shell.CurrentFrame = 5;
        Assert.False(scene.HasCameraKeyframeAtCurrentFrame);
        Assert.False(scene.CanDeleteCameraKeyframe);
        scene.CameraCenterX = 12m;
        scene.CameraFov = 45m;
        await scene.RegisterCameraKeyframeAsync();
        Assert.True(scene.HasCameraKeyframeAtCurrentFrame);
        Assert.True(scene.CanDeleteCameraKeyframe);

        var customCurve = new VmdBezierControl(15, 25, 95, 110);
        var stagedCurve = new SceneTrackEditor(SceneMotion(shell));
        stagedCurve.Apply(stagedCurve.PrepareSetCameraInterpolation([5u], SceneCameraChannel.X, customCurve));
        shell.Workspace.CommitSceneMotion(stagedCurve.ExportMotion());
        byte[] expectedInterpolation = SceneMotion(shell).CameraKeyframes.Single(key => key.Frame == 5).Interpolation.ToArray();

        // Copy camera keyframe at frame 5; clipboard must remain isolated from light track.
        scene.CopyCameraKeyframeCommand.Execute(null);
        Assert.True(scene.HasCameraClipboard);
        Assert.True(scene.CanPasteCameraKeyframe);
        Assert.False(scene.HasLightClipboard);
        Assert.False(scene.CanPasteLightKeyframe);

        // Paste camera keyframe to empty frame 15 without overwrite prompt.
        int confirmCalls = 0;
        SceneTrackEditPlan? lastPlan = null;
        bool confirmResult = false;
        scene.ConfirmSceneOverwriteAsync = plan =>
        {
            confirmCalls++;
            lastPlan = plan;
            return Task.FromResult(confirmResult);
        };
        shell.CurrentFrame = 15;
        Assert.False(scene.HasCameraKeyframeAtCurrentFrame);
        await scene.PasteCameraKeyframeAsync();
        Assert.Equal(0, confirmCalls);
        Assert.True(scene.HasCameraKeyframeAtCurrentFrame);
        var pastedCamera = Assert.Single(SceneMotion(shell).CameraKeyframes, key => key.Frame == 15);
        Assert.Equal(12f, pastedCamera.Interest.X);
        Assert.Equal(45u, pastedCamera.ViewAngle);
        Assert.Equal(expectedInterpolation, pastedCamera.Interpolation);

        // Register a different camera keyframe at frame 20, then test conflict cancel and overwrite.
        shell.CurrentFrame = 20;
        scene.CameraCenterX = -8m;
        scene.CameraFov = 28m;
        await scene.RegisterCameraKeyframeAsync();
        Assert.Equal(-8f, SceneMotion(shell).CameraKeyframes.Single(key => key.Frame == 20).Interest.X);

        confirmResult = false;
        await scene.PasteCameraKeyframeAsync();
        Assert.Equal(1, confirmCalls);
        Assert.NotNull(lastPlan);
        Assert.Equal(new SceneKeyframeAddress(SceneTrackKind.Camera, 20), Assert.Single(lastPlan!.Conflicts).Address);
        Assert.Equal(-8f, SceneMotion(shell).CameraKeyframes.Single(key => key.Frame == 20).Interest.X);

        confirmResult = true;
        await scene.PasteCameraKeyframeAsync();
        Assert.Equal(2, confirmCalls);
        Assert.Equal(12f, SceneMotion(shell).CameraKeyframes.Single(key => key.Frame == 20).Interest.X);
        Assert.Equal(45u, SceneMotion(shell).CameraKeyframes.Single(key => key.Frame == 20).ViewAngle);

        // Undo / Redo overwrite paste.
        Assert.True(shell.Workspace.Undo());
        Assert.Equal(-8f, SceneMotion(shell).CameraKeyframes.Single(key => key.Frame == 20).Interest.X);
        Assert.True(shell.Workspace.Redo());
        Assert.Equal(12f, SceneMotion(shell).CameraKeyframes.Single(key => key.Frame == 20).Interest.X);

        // Delete frame 20 and verify Undo / Redo.
        await scene.DeleteCameraKeyframeAsync();
        Assert.False(scene.HasCameraKeyframeAtCurrentFrame);
        Assert.False(scene.CanDeleteCameraKeyframe);
        Assert.DoesNotContain(SceneMotion(shell).CameraKeyframes, key => key.Frame == 20);
        Assert.Contains(SceneMotion(shell).CameraKeyframes, key => key.Frame == 15);
        Assert.True(shell.Workspace.Undo());
        Assert.True(scene.HasCameraKeyframeAtCurrentFrame);
        Assert.Contains(SceneMotion(shell).CameraKeyframes, key => key.Frame == 20);
        Assert.True(shell.Workspace.Redo());
        Assert.DoesNotContain(SceneMotion(shell).CameraKeyframes, key => key.Frame == 20);

        // Main light track: register, copy, paste, conflict cancel/confirm, delete, Undo/Redo.
        shell.SceneSelectionIndex = 2;
        shell.CurrentFrame = 8;
        scene.LightColorR = 0.25m;
        scene.LightColorG = 0.5m;
        scene.LightColorB = 0.75m;
        scene.LightDirectionX = 0.8m;
        await scene.RegisterLightKeyframeAsync();
        Assert.True(scene.HasLightKeyframeAtCurrentFrame);
        Assert.True(scene.CanDeleteLightKeyframe);
        Assert.True(scene.CanCopyLightKeyframe);

        scene.CopyLightKeyframeCommand.Execute(null);
        Assert.True(scene.HasLightClipboard);
        Assert.True(scene.CanPasteLightKeyframe);

        shell.CurrentFrame = 16;
        confirmCalls = 0;
        await scene.PasteLightKeyframeAsync();
        Assert.Equal(0, confirmCalls);
        var pastedLight = Assert.Single(SceneMotion(shell).LightKeyframes, key => key.Frame == 16);
        Assert.Equal(new Vector3(0.25f, 0.5f, 0.75f), pastedLight.Color);
        Assert.Equal(0.8f, pastedLight.Direction.X);

        shell.CurrentFrame = 24;
        scene.LightColorR = 0.9m;
        await scene.RegisterLightKeyframeAsync();
        Assert.Equal(0.9f, SceneMotion(shell).LightKeyframes.Single(key => key.Frame == 24).Color.X);

        confirmResult = false;
        await scene.PasteLightKeyframeAsync();
        Assert.Equal(1, confirmCalls);
        Assert.Equal(new SceneKeyframeAddress(SceneTrackKind.Light, 24), Assert.Single(lastPlan!.Conflicts).Address);
        Assert.Equal(0.9f, SceneMotion(shell).LightKeyframes.Single(key => key.Frame == 24).Color.X);

        confirmResult = true;
        await scene.PasteLightKeyframeAsync();
        Assert.Equal(2, confirmCalls);
        Assert.Equal(0.25f, SceneMotion(shell).LightKeyframes.Single(key => key.Frame == 24).Color.X);
        Assert.True(shell.Workspace.Undo());
        Assert.Equal(0.9f, SceneMotion(shell).LightKeyframes.Single(key => key.Frame == 24).Color.X);
        Assert.True(shell.Workspace.Redo());
        Assert.Equal(0.25f, SceneMotion(shell).LightKeyframes.Single(key => key.Frame == 24).Color.X);

        await scene.DeleteLightKeyframeAsync();
        Assert.False(scene.HasLightKeyframeAtCurrentFrame);
        Assert.DoesNotContain(SceneMotion(shell).LightKeyframes, key => key.Frame == 24);
        Assert.True(shell.Workspace.Undo());
        Assert.Contains(SceneMotion(shell).LightKeyframes, key => key.Frame == 24);
        Assert.True(shell.Workspace.Redo());
        Assert.DoesNotContain(SceneMotion(shell).LightKeyframes, key => key.Frame == 24);

        // Camera keyframes remained intact throughout all light edits.
        Assert.Contains(SceneMotion(shell).CameraKeyframes, key => key.Frame == 5);
        Assert.Contains(SceneMotion(shell).CameraKeyframes, key => key.Frame == 15);
        return true;
    }, Token);

    [Fact]
    public async Task SceneTrackContextMenuToolbarAndShortcutsFollowContextAndFocus() => await session.Dispatch(() =>
    {
        using var shell = new EditorShellViewModel();
        var window = ShowEditor(shell);
        try
        {
            AddModel(shell);
            shell.SceneSelectionIndex = 1;
            Flush(window);

            var timeline = window.FindControl<EditorTimeline>("SceneFrameTimeline")!;
            var deleteCamera = window.FindControl<Button>("TimelineDeleteCamera")!;
            var deleteLight = window.FindControl<Button>("TimelineDeleteMainLight")!;
            Assert.True(deleteCamera.IsEffectivelyVisible);
            Assert.False(deleteLight.IsEffectivelyVisible);
            Assert.True(deleteCamera.IsEffectivelyEnabled);

            shell.CurrentFrame = 10;
            Flush(window);
            Assert.False(deleteCamera.IsEffectivelyEnabled);
            shell.SceneInspector.CameraCenterX = 7m;
            shell.SceneInspector.RegisterCameraKeyframeCommand.Execute(null);
            Flush(window);
            Assert.True(deleteCamera.IsEffectivelyEnabled);

            // Context menu on Camera track at frame 10 (while playhead is at 0) enables Copy, Delete, and Curve.
            shell.CurrentFrame = 0;
            Flush(window);
            var keyMenu = BuildSceneMenu(window, shell, timeline, 10);
            Assert.True(FindItem(keyMenu, "Mda.Text.c61bade89d5a").IsEnabled);
            Assert.False(FindItem(keyMenu, "Mda.Text.c2449cd74350").IsEnabled);
            Assert.True(FindItem(keyMenu, "Mda.Text.2f9daa828907").IsEnabled);
            Assert.True(FindItem(keyMenu, "Mda.Text.d20383c88bb0").IsEnabled);

            // Context menu on empty frame 25 disables Copy, Delete, and Curve.
            var emptyMenu = BuildSceneMenu(window, shell, timeline, 25);
            Assert.False(FindItem(emptyMenu, "Mda.Text.c61bade89d5a").IsEnabled);
            Assert.False(FindItem(emptyMenu, "Mda.Text.2f9daa828907").IsEnabled);
            Assert.False(FindItem(emptyMenu, "Mda.Text.d20383c88bb0").IsEnabled);

            // Trigger Copy at frame 10 -> seeks to 10 and fills camera clipboard.
            InvokeItem(FindItem(keyMenu, "Mda.Text.c61bade89d5a"));
            Flush(window);
            Assert.Equal(10, shell.CurrentFrame);
            Assert.True(shell.SceneInspector.HasCameraClipboard);

            // Trigger Paste at frame 25 -> seeks to 25 and pastes copied camera pose.
            var pasteMenu = BuildSceneMenu(window, shell, timeline, 25);
            var pasteItem = FindItem(pasteMenu, "Mda.Text.c2449cd74350");
            Assert.True(pasteItem.IsEnabled);
            InvokeItem(pasteItem);
            Flush(window);
            Assert.Equal(25, shell.CurrentFrame);
            Assert.Equal(7f, SceneMotion(shell).CameraKeyframes.Single(key => key.Frame == 25).Interest.X);

            // Trigger Interpolation Curve entry at frame 25 (from playhead 0) -> seeks to 25 and opens camera curve dialog.
            shell.CurrentFrame = 0;
            Flush(window);
            var curveMenu = BuildSceneMenu(window, shell, timeline, 25);
            InvokeItem(FindItem(curveMenu, "Mda.Text.d20383c88bb0"));
            Flush(window);
            Assert.Equal(25, shell.CurrentFrame);
            var curveDialog = Assert.Single(window.OwnedWindows.OfType<EditorInterpolationWindow>());
            var curveVm = Assert.IsType<EditorInterpolationViewModel>(curveDialog.DataContext);
            Assert.True(curveVm.IsCamera);
            curveDialog.Close(null);
            Flush(window);

            // Trigger Delete at frame 25 from context menu -> deletes frame 25, Undo restores.
            var deleteMenu = BuildSceneMenu(window, shell, timeline, 25);
            InvokeItem(FindItem(deleteMenu, "Mda.Text.2f9daa828907"));
            Flush(window);
            Assert.DoesNotContain(SceneMotion(shell).CameraKeyframes, key => key.Frame == 25);
            Assert.True(shell.Workspace.Undo());
            Assert.Contains(SceneMotion(shell).CameraKeyframes, key => key.Frame == 25);

            // Keyboard shortcuts on Camera timeline (Ctrl+C / Ctrl+V / Delete) + viewport Delete safety + text focus guard.
            shell.CurrentFrame = 10;
            Assert.True(timeline.Focus());
            Assert.True(PressEditorKey(window, Key.C, false, KeyModifiers.Control));
            shell.CurrentFrame = 30;
            Assert.True(PressEditorKey(window, Key.V, false, KeyModifiers.Control));
            Flush(window);
            Assert.Contains(SceneMotion(shell).CameraKeyframes, key => key.Frame == 30);
            Assert.False(PressEditorKey(window, Key.Delete, true));
            Assert.Contains(SceneMotion(shell).CameraKeyframes, key => key.Frame == 30);
            Assert.True(PressEditorKey(window, Key.Delete, false));
            Flush(window);
            Assert.DoesNotContain(SceneMotion(shell).CameraKeyframes, key => key.Frame == 30);

            shell.CurrentFrame = 10;
            var cameraNumeric = window.FindControl<EditorSceneInspector>("SceneInspectorView")!.FindControl<EditorNumericUpDown>("CameraCenterX")!;
            Assert.True(cameraNumeric.Focus());
            Assert.False(PressEditorKey(window, Key.C, false, KeyModifiers.Control));
            Assert.False(PressEditorKey(window, Key.V, false, KeyModifiers.Control));
            Assert.False(PressEditorKey(window, Key.Delete, false));
            Assert.Contains(SceneMotion(shell).CameraKeyframes, key => key.Frame == 10);

            // Main light toolbar, context menu (no interpolation entry), and shortcuts.
            shell.SceneSelectionIndex = 2;
            shell.CurrentFrame = 12;
            Flush(window);
            Assert.False(deleteCamera.IsEffectivelyVisible);
            Assert.True(deleteLight.IsEffectivelyVisible);
            Assert.False(deleteLight.IsEffectivelyEnabled);
            shell.SceneInspector.LightColorR = 0.4m;
            shell.SceneInspector.RegisterLightKeyframeCommand.Execute(null);
            Flush(window);
            Assert.True(deleteLight.IsEffectivelyEnabled);

            var lightMenu = BuildSceneMenu(window, shell, timeline, 12);
            Assert.True(FindItem(lightMenu, "Mda.Text.c61bade89d5a").IsEnabled);
            Assert.True(FindItem(lightMenu, "Mda.Text.2f9daa828907").IsEnabled);
            Assert.DoesNotContain(lightMenu.OfType<MenuItem>(), item => Equals(item.Header, EditorLocalization.Text("Mda.Text.d20383c88bb0")));

            Assert.True(timeline.Focus());
            Assert.True(PressEditorKey(window, Key.C, false, KeyModifiers.Control));
            shell.CurrentFrame = 18;
            Assert.True(PressEditorKey(window, Key.V, false, KeyModifiers.Control));
            Flush(window);
            Assert.Equal(0.4f, SceneMotion(shell).LightKeyframes.Single(key => key.Frame == 18).Color.X);
            deleteLight.Command!.Execute(null);
            Flush(window);
            Assert.DoesNotContain(SceneMotion(shell).LightKeyframes, key => key.Frame == 18);
            Assert.True(shell.Workspace.Undo());
            Assert.Contains(SceneMotion(shell).LightKeyframes, key => key.Frame == 18);
            Assert.True(PressEditorKey(window, Key.Delete, false));
            Flush(window);
            Assert.DoesNotContain(SceneMotion(shell).LightKeyframes, key => key.Frame == 18);

            // Native light context (primary track inactive) and World context reject scene track shortcuts.
            shell.CurrentFrame = 12;
            shell.SceneInspector.SetPrimaryLightTrackActive(false);
            Assert.False(PressEditorKey(window, Key.C, false, KeyModifiers.Control));
            Assert.False(PressEditorKey(window, Key.V, false, KeyModifiers.Control));
            Assert.False(PressEditorKey(window, Key.Delete, false));
            shell.SceneInspector.SetPrimaryLightTrackActive(true);
            shell.SceneSelectionIndex = 0;
            Assert.False(PressEditorKey(window, Key.C, false, KeyModifiers.Control));
            Assert.False(PressEditorKey(window, Key.V, false, KeyModifiers.Control));
            Assert.False(PressEditorKey(window, Key.Delete, false));
            return true;
        }
        finally { CloseEditor(window); }
    }, Token);

    [Fact]
    public async Task StatusBarActiveFrameSummaryFollowsAnimationCameraAndMainLightDrafts() => await session.Dispatch(() =>
    {
        using var shell = new EditorShellViewModel();
        var window = ShowEditor(shell);
        try
        {
            var actor = AddModel(shell);
            shell.Browser.SelectedBoneIndex = 0;
            Flush(window);

            var statusBarFrame = window.FindControl<TextBlock>("StatusBarFrameSummary")!;
            string unregistered = EditorLocalization.Text(" · 未登记");
            string frameZero = EditorLocalization.Format("第 {0} 帧", 0);

            Assert.Equal(frameZero, shell.ActiveFrameSummary);
            Assert.Equal(frameZero, statusBarFrame.Text);

            // Animation draft shows in status bar only while animation context is active.
            ((IWorkspaceHostBridge)shell).ApplyBonePoseDraft(actor, 0, Vector3.One, Quaternion.Identity);
            Flush(window);
            Assert.Equal(frameZero + unregistered, shell.ActiveFrameSummary);
            Assert.Equal(frameZero + unregistered, statusBarFrame.Text);

            // Switching to Camera with no camera draft clears the indicator for the camera context.
            shell.SceneSelectionIndex = 1;
            Flush(window);
            Assert.Equal(frameZero, shell.ActiveFrameSummary);
            Assert.Equal(frameZero, statusBarFrame.Text);

            // Editing camera creates an unregistered draft reflected in the bottom status bar.
            shell.SceneInspector.CameraCenterX = 5m;
            Flush(window);
            Assert.True(shell.SceneInspector.HasCameraDraft);
            Assert.Equal(frameZero + unregistered, shell.ActiveFrameSummary);
            Assert.Equal(frameZero + unregistered, statusBarFrame.Text);

            // Switching to Main Light with no light draft clears it; editing main light shows it.
            shell.SceneSelectionIndex = 2;
            Flush(window);
            Assert.Equal(frameZero, shell.ActiveFrameSummary);
            Assert.Equal(frameZero, statusBarFrame.Text);

            shell.SceneInspector.LightIntensity = 1.5m;
            Flush(window);
            Assert.True(shell.SceneInspector.HasLightDraft);
            Assert.Equal(frameZero + unregistered, shell.ActiveFrameSummary);
            Assert.Equal(frameZero + unregistered, statusBarFrame.Text);

            // Registering main light clears the main light draft indicator.
            shell.SceneInspector.RegisterLightKeyframeCommand.Execute(null);
            Flush(window);
            Assert.False(shell.SceneInspector.HasLightDraft);
            Assert.Equal(frameZero, shell.ActiveFrameSummary);
            Assert.Equal(frameZero, statusBarFrame.Text);

            // Switching back to Camera still surfaces its retained unregistered draft until reverted.
            shell.SceneSelectionIndex = 1;
            Flush(window);
            Assert.Equal(frameZero + unregistered, statusBarFrame.Text);
            shell.SceneInspector.RevertDraftCommand.Execute(null);
            Flush(window);
            Assert.Equal(frameZero, statusBarFrame.Text);

            // World context shows current frame without draft tag and tracks frame changes.
            shell.SceneSelectionIndex = 0;
            shell.CurrentFrame = 12;
            Flush(window);
            string frameTwelve = EditorLocalization.Format("第 {0} 帧", 12);
            Assert.Equal(frameTwelve, shell.ActiveFrameSummary);
            Assert.Equal(frameTwelve, statusBarFrame.Text);
            return true;
        }
        finally { CloseEditor(window); }
    }, Token);

    private static VmdMotion SceneMotion(EditorShellViewModel shell)
        => shell.Workspace.Session!.CaptureAuthoredContent().SceneMotion!.Motion;

    private static Guid AddModel(EditorShellViewModel shell)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "scene-track-editing-test.pmx");
        var id = shell.Workspace.AddModel(path, EditorProjectWorkspace.CreateModelAsset(MorphApplicationTests.Model([]), path), ModelRole.Character);
        shell.RefreshWorkspace(id);
        return id;
    }

    private static Control[] BuildSceneMenu(EditorWindow window, EditorShellViewModel shell, EditorTimeline timeline, uint frame)
    {
        var method = typeof(EditorWindow).GetMethod("BuildTimelineHostItems", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var target = new TimelineContextTarget(TimelineContextArea.SceneTrack, frame);
        return (Control[])method.Invoke(window, [shell, timeline, target])!;
    }

    private static MenuItem FindItem(Control[] items, string key) =>
        Assert.Single(items.OfType<MenuItem>(), item => Equals(item.Header, EditorLocalization.Text(key)));

    private static void InvokeItem(MenuItem item) => item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

    private static bool PressEditorKey(EditorWindow window, Key key, bool native, KeyModifiers modifiers = KeyModifiers.None) =>
        (bool)typeof(EditorWindow).GetMethod("ExecuteEditorKey", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(window, [key, modifiers, native])!;

    private static EditorWindow ShowEditor(EditorShellViewModel shell)
    {
        var window = new EditorWindow(false) { Width = 1480, Height = 940 };
        var viewport = window.FindControl<EditorViewportHost>("SceneViewport")!;
        viewport.IsSuspended = true;
        viewport.IsVisible = false;
        window.DataContext = shell;
        window.Show();
        Flush(window);
        return window;
    }

    private static void Flush(Window window) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }

    private static void CloseEditor(EditorWindow window)
    {
        foreach (var dialog in window.OwnedWindows.ToArray()) dialog.Close();
        typeof(EditorWindow).GetField("_closingConfirmed", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(window, true);
        window.DataContext = null;
        window.Close();
        Dispatcher.UIThread.RunJobs();
    }

    public async ValueTask DisposeAsync() => await Task.Run(session.Dispose).ConfigureAwait(false);
}
