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
using Yukiori.Physics;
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

            shell.SceneInspector.SetPrimaryLightTrackActive(false);
            Flush(window);
            Assert.True(shell.SceneInspector.HasLightDraft);
            Assert.Equal(frameZero, shell.ActiveFrameSummary);
            Assert.Equal(frameZero, statusBarFrame.Text);
            shell.SceneInspector.SetPrimaryLightTrackActive(true);
            Flush(window);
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

    [Fact]
    public async Task PmmCameraParentDeleteOverwritePasteDeleteThenPasteAndCurvePreservationWithUndoRedo() => await session.Dispatch(async () =>
    {
        using var shell = new EditorShellViewModel();
        var window = ShowEditor(shell);
        try
        {
            using var candidate = CreatePmmCameraParentCandidate();
            shell.Workspace.Adopt(candidate);
            Flush(window);
            var scene = shell.SceneInspector;
            var timeline = window.FindControl<EditorTimeline>("SceneFrameTimeline")!;
            shell.SceneSelectionIndex = 1;
            Flush(window);

            // Initial PMM camera parents: frame 0 -> bone 0 ("root"), frame 5 -> bone 1 ("head"), frame 10 -> detached (-1).
            var initialControls = shell.Workspace.Session!.PmmControls!;
            Assert.True(initialControls.HasRegisteredCameraParent);
            Assert.Equal(0, initialControls.CameraParentAt(0)!.BoneIndex);
            Assert.Equal(1, initialControls.CameraParentAt(5)!.BoneIndex);
            Assert.Null(initialControls.CameraParentAt(10));
            Assert.True(scene.HasCameraParent);
            Assert.Equal("root", scene.CameraParentBone);

            shell.CurrentFrame = 5;
            Flush(window);
            Assert.True(scene.HasCameraParent);
            Assert.Equal("head", scene.CameraParentBone);
            var originalFrame5Vmd = SceneMotion(shell).CameraKeyframes.Single(key => key.Frame == 5);
            var originalFrame5Pmm = shell.Workspace.Session.PmmControls!.CameraAt(5);

            // Editing camera interpolation curve via OpenInterpolation must preserve the PMM camera parent.
            var curveMenu = BuildSceneMenu(window, shell, timeline, 5);
            InvokeItem(FindItem(curveMenu, "Mda.Text.d20383c88bb0"));
            Flush(window);
            var curveDialog = Assert.Single(window.OwnedWindows.OfType<EditorInterpolationWindow>());
            var curveVm = Assert.IsType<EditorInterpolationViewModel>(curveDialog.DataContext);
            curveVm.SelectedChannel.SetCurve(15, 25, 95, 110);
            Assert.True(curveVm.TryCreateDraft(out var curveDraft));
            curveDialog.Close(curveDraft);
            Flush(window);
            var curvedFrame5 = SceneMotion(shell).CameraKeyframes.Single(key => key.Frame == 5);
            Assert.Equal(15, curvedFrame5.Interpolation[0]);
            Assert.Equal(95, curvedFrame5.Interpolation[1]);
            Assert.Equal(25, curvedFrame5.Interpolation[2]);
            Assert.Equal(110, curvedFrame5.Interpolation[3]);
            Assert.Equal(1, shell.Workspace.Session.PmmControls!.CameraParentAt(5)!.BoneIndex);
            Assert.True(scene.HasCameraParent);
            Assert.Equal("head", scene.CameraParentBone);
            Assert.True(shell.Workspace.Undo());
            Assert.Equal(originalFrame5Vmd.Interpolation, SceneMotion(shell).CameraKeyframes.Single(key => key.Frame == 5).Interpolation);
            Assert.Equal(1, shell.Workspace.Session.PmmControls!.CameraParentAt(5)!.BoneIndex);

            // Copy detached camera keyframe at frame 10 (LookAt=(12,3,1), Fov=32, custom curve).
            shell.CurrentFrame = 10;
            Flush(window);
            Assert.False(scene.HasCameraParent);
            byte[] copiedCurve = SceneMotion(shell).CameraKeyframes.Single(key => key.Frame == 10).Interpolation.ToArray();
            scene.CopyCameraKeyframe();
            Assert.True(scene.HasCameraClipboard);

            // 1) Overwrite paste onto parented frame 5 clears PMM parent and syncs PmmControls local pose with VMD.
            scene.ConfirmSceneOverwriteAsync = _ => Task.FromResult(true);
            shell.CurrentFrame = 5;
            Flush(window);
            await scene.PasteCameraKeyframeAsync();
            Flush(window);
            var overwritten5 = SceneMotion(shell).CameraKeyframes.Single(key => key.Frame == 5);
            Assert.Equal(new Vector3(12, 3, 1), overwritten5.Interest);
            Assert.Equal(32u, overwritten5.ViewAngle);
            Assert.Equal(copiedCurve, overwritten5.Interpolation);
            Assert.Null(shell.Workspace.Session.PmmControls!.CameraParentAt(5));
            Assert.Equal(-1, shell.Workspace.Session.PmmControls.CameraAt(5).ParentModelIndex);
            Assert.Equal(overwritten5.Interest, shell.Workspace.Session.PmmControls.CameraAt(5).LookAt);
            Assert.Equal(32f, shell.Workspace.Session.PmmControls.CameraAt(5).Fov);
            Assert.False(scene.HasCameraParent);
            Assert.Null(shell.Workspace.Session.CameraParent);
            Assert.Equal(0, shell.Workspace.Session.PmmControls.CameraParentAt(0)!.BoneIndex);

            // Atomic Undo / Redo for overwrite paste restores and re-clears both VMD key and PMM parent in one step.
            Assert.True(shell.Workspace.Undo());
            Flush(window);
            Assert.Equal(originalFrame5Vmd.Interest, SceneMotion(shell).CameraKeyframes.Single(key => key.Frame == 5).Interest);
            Assert.Equal(1, shell.Workspace.Session.PmmControls!.CameraParentAt(5)!.BoneIndex);
            Assert.Equal(originalFrame5Pmm.LookAt, shell.Workspace.Session.PmmControls.CameraAt(5).LookAt);
            Assert.True(scene.HasCameraParent);
            Assert.Equal("head", scene.CameraParentBone);
            Assert.True(shell.Workspace.Redo());
            Flush(window);
            Assert.Null(shell.Workspace.Session.PmmControls!.CameraParentAt(5));
            Assert.False(scene.HasCameraParent);
            Assert.True(shell.Workspace.Undo());
            Flush(window);
            Assert.Equal(1, shell.Workspace.Session.PmmControls!.CameraParentAt(5)!.BoneIndex);

            // 2) Delete parented frame 5 removes PmmControls record (no stale parent & ExportPmm succeeds),
            //    then pasting to frame 5 stays detached (neither old bone 1 nor frame 0's bone 0 resurrects).
            await scene.DeleteCameraKeyframeAsync();
            Flush(window);
            Assert.DoesNotContain(SceneMotion(shell).CameraKeyframes, key => key.Frame == 5);
            Assert.DoesNotContain(shell.Workspace.Session.PmmControls!.ExportDocument().Camera.Keyframes, key => key.Frame == 5);
            var exportedAfterDelete = PmmSceneMotionExporter.ReplaceSceneMotion(
                shell.Workspace.Session.PmmControls.ExportDocument(), SceneMotion(shell), preserveCameraParents: true);
            Assert.DoesNotContain(exportedAfterDelete.Camera.Keyframes, key => key.Frame == 5);

            await scene.PasteCameraKeyframeAsync();
            Flush(window);
            var repasted5 = SceneMotion(shell).CameraKeyframes.Single(key => key.Frame == 5);
            Assert.Equal(new Vector3(12, 3, 1), repasted5.Interest);
            Assert.Equal(32u, repasted5.ViewAngle);
            Assert.Null(shell.Workspace.Session.PmmControls!.CameraParentAt(5));
            Assert.Equal(-1, shell.Workspace.Session.PmmControls.CameraAt(5).ParentModelIndex);
            Assert.Equal(repasted5.Interest, shell.Workspace.Session.PmmControls.CameraAt(5).LookAt);
            Assert.False(scene.HasCameraParent);

            // Undo paste -> frame 5 deleted again; Undo delete -> frame 5 + bone 1 parent restored atomically.
            Assert.True(shell.Workspace.Undo());
            Flush(window);
            Assert.DoesNotContain(SceneMotion(shell).CameraKeyframes, key => key.Frame == 5);
            Assert.DoesNotContain(shell.Workspace.Session.PmmControls!.ExportDocument().Camera.Keyframes, key => key.Frame == 5);
            Assert.True(shell.Workspace.Undo());
            Flush(window);
            Assert.Equal(originalFrame5Vmd.Interest, SceneMotion(shell).CameraKeyframes.Single(key => key.Frame == 5).Interest);
            Assert.Equal(1, shell.Workspace.Session.PmmControls!.CameraParentAt(5)!.BoneIndex);
            Assert.True(scene.HasCameraParent);
            Assert.True(shell.Workspace.Redo());
            Assert.True(shell.Workspace.Redo());
            Flush(window);
            Assert.Null(shell.Workspace.Session.PmmControls!.CameraParentAt(5));
            Assert.False(scene.HasCameraParent);

            // 3) Frame 0 (mandatory PMM InitialKeyframe): delete clears parent to (-1, -1) and Undo/Redo restores;
            //    overwrite paste on frame 0 also clears parent and syncs InitialKeyframe pose atomically.
            shell.CurrentFrame = 0;
            Flush(window);
            Assert.Equal(0, shell.Workspace.Session.PmmControls!.CameraParentAt(0)!.BoneIndex);
            Assert.True(scene.HasCameraParent);
            await scene.DeleteCameraKeyframeAsync();
            Flush(window);
            Assert.DoesNotContain(SceneMotion(shell).CameraKeyframes, key => key.Frame == 0);
            Assert.Null(shell.Workspace.Session.PmmControls!.CameraParentAt(0));
            Assert.Equal(-1, shell.Workspace.Session.PmmControls.CameraAt(0).ParentModelIndex);
            Assert.False(scene.HasCameraParent);
            Assert.True(shell.Workspace.Undo());
            Flush(window);
            Assert.Contains(SceneMotion(shell).CameraKeyframes, key => key.Frame == 0);
            Assert.Equal(0, shell.Workspace.Session.PmmControls!.CameraParentAt(0)!.BoneIndex);
            Assert.True(scene.HasCameraParent);
            Assert.True(shell.Workspace.Redo());
            Flush(window);
            Assert.Null(shell.Workspace.Session.PmmControls!.CameraParentAt(0));
            Assert.True(shell.Workspace.Undo());
            Flush(window);

            await scene.PasteCameraKeyframeAsync();
            Flush(window);
            var overwritten0 = SceneMotion(shell).CameraKeyframes.Single(key => key.Frame == 0);
            Assert.Equal(new Vector3(12, 3, 1), overwritten0.Interest);
            Assert.Null(shell.Workspace.Session.PmmControls!.CameraParentAt(0));
            Assert.Equal(overwritten0.Interest, shell.Workspace.Session.PmmControls.CameraAt(0).LookAt);
            Assert.False(scene.HasCameraParent);
            Assert.False(shell.Workspace.Session.PmmControls.HasRegisteredCameraParent);
            Assert.True(shell.Workspace.Undo());
            Flush(window);
            Assert.Equal(0, shell.Workspace.Session.PmmControls!.CameraParentAt(0)!.BoneIndex);
            Assert.True(scene.HasCameraParent);
            Assert.True(shell.Workspace.Redo());
            Flush(window);
            Assert.Null(shell.Workspace.Session.PmmControls!.CameraParentAt(0));
            Assert.False(scene.HasCameraParent);
            return true;
        }
        finally { CloseEditor(window); }
    }, Token);

    [Fact]
    public async Task SceneTrackOverwriteGuardsCrossTrackDraftsEmptyDeleteAndParentOnlyRegister() => await session.Dispatch(async () =>
    {
        using var shell = new EditorShellViewModel();
        AddModel(shell);
        var scene = shell.SceneInspector;
        shell.SceneSelectionIndex = 1;

        // Seed camera keyframes at frames 0, 5, and 10.
        shell.CurrentFrame = 5;
        scene.CameraCenterX = 9m;
        await scene.RegisterCameraKeyframeAsync();
        shell.CurrentFrame = 10;
        scene.CameraCenterX = -4m;
        await scene.RegisterCameraKeyframeAsync();

        // Copy frame 5 and attempt overwrite on frame 10 with ConfirmSceneOverwriteAsync == null -> must reject.
        shell.CurrentFrame = 5;
        scene.CopyCameraKeyframe();
        shell.CurrentFrame = 10;
        scene.ConfirmSceneOverwriteAsync = null;
        await scene.PasteCameraKeyframeAsync();
        Assert.Equal(-4f, SceneMotion(shell).CameraKeyframes.Single(key => key.Frame == 10).Interest.X);
        Assert.Equal(EditorLocalization.Text("已取消覆盖关键帧"), scene.Status);

        // Pending ConfirmSceneOverwriteAsync while CurrentFrame changes -> contextRevision staleness guard aborts commit.
        var confirmGate = new TaskCompletionSource<bool>();
        scene.ConfirmSceneOverwriteAsync = _ => confirmGate.Task;
        var pendingPaste = scene.PasteCameraKeyframeAsync();
        Assert.True(scene.IsBusy);
        shell.CurrentFrame = 15;
        confirmGate.SetResult(true);
        await pendingPaste;
        Assert.False(scene.IsBusy);
        Assert.Equal(-4f, SceneMotion(shell).CameraKeyframes.Single(key => key.Frame == 10).Interest.X);
        Assert.DoesNotContain(SceneMotion(shell).CameraKeyframes, key => key.Frame == 15);
        Assert.Equal(EditorLocalization.Text("编辑对象已变化，请重新操作"), scene.Status);

        // Deleting/pasting a camera keyframe must preserve an unregistered main light draft (and vice versa).
        shell.CurrentFrame = 10;
        scene.ConfirmSceneOverwriteAsync = _ => Task.FromResult(true);
        shell.SceneSelectionIndex = 2;
        scene.LightColorR = 0.77m;
        Assert.True(scene.HasLightDraft);
        shell.SceneSelectionIndex = 1;
        await scene.DeleteCameraKeyframeAsync();
        Assert.True(scene.HasLightDraft);
        Assert.Equal(0.77m, scene.LightColorR);
        await scene.PasteCameraKeyframeAsync();
        Assert.True(scene.HasLightDraft);
        Assert.Equal(0.77m, scene.LightColorR);

        // Deleting the last remaining scene keyframe succeeds cleanly (SceneMotion becomes null) and Undo restores it.
        using var singleKeyShell = new EditorShellViewModel();
        AddModel(singleKeyShell);
        Assert.Single(SceneMotion(singleKeyShell).CameraKeyframes);
        await singleKeyShell.SceneInspector.DeleteCameraKeyframeAsync();
        Assert.Null(singleKeyShell.Workspace.Session!.CaptureAuthoredContent().SceneMotion);
        Assert.False(singleKeyShell.SceneInspector.HasCameraKeyframeAtCurrentFrame);
        Assert.True(singleKeyShell.Workspace.Undo());
        Assert.Single(SceneMotion(singleKeyShell).CameraKeyframes);
        Assert.True(singleKeyShell.SceneInspector.HasCameraKeyframeAtCurrentFrame);

        // Registering a camera keyframe when only PMM parent changes (same VMD pose / rounded FOV) is never skipped.
        using var pmmShell = new EditorShellViewModel();
        using var pmmCandidate = CreatePmmCameraParentCandidate();
        pmmShell.Workspace.Adopt(pmmCandidate);
        pmmShell.SceneSelectionIndex = 1;
        pmmShell.CurrentFrame = 0;
        pmmShell.SceneInspector.ConfirmSceneOverwriteAsync = _ => Task.FromResult(true);
        var originalPose = pmmShell.SceneInspector.CameraPose;
        Assert.Equal(0, originalPose.ParentModelIndex);
        pmmShell.SceneInspector.SetCameraDraft(originalPose with { ParentModelIndex = -1, ParentBoneIndex = -1, Fov = originalPose.Fov + 0.2f });
        await pmmShell.SceneInspector.RegisterCameraKeyframeAsync();
        Assert.Null(pmmShell.Workspace.Session!.PmmControls!.CameraParentAt(0));
        Assert.False(pmmShell.SceneInspector.HasCameraParent);
        Assert.True(pmmShell.Workspace.Undo());
        Assert.Equal(0, pmmShell.Workspace.Session.PmmControls!.CameraParentAt(0)!.BoneIndex);
        return true;
    }, Token);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmptySceneHistoryPreservesDraftOnOtherTrack(bool editCamera) => await session.Dispatch(async () =>
    {
        using var shell = new EditorShellViewModel();
        AddModel(shell);
        var scene = shell.SceneInspector;
        if (editCamera)
        {
            shell.SceneSelectionIndex = 2;
            scene.LightColorR = 0.77m;
            shell.SceneSelectionIndex = 1;
            scene.CopyCameraKeyframe();
        }
        else
        {
            shell.SceneSelectionIndex = 1;
            await scene.DeleteCameraKeyframeAsync();
            shell.SceneSelectionIndex = 2;
            await scene.RegisterLightKeyframeAsync();
            shell.SceneSelectionIndex = 1;
            scene.CameraFov = 53m;
            shell.SceneSelectionIndex = 2;
            scene.CopyLightKeyframe();
        }

        void Check(bool hasKey)
        {
            Assert.Equal(hasKey, shell.Workspace.Session!.CaptureAuthoredContent().SceneMotion is not null);
            Assert.Equal(hasKey, editCamera ? scene.HasCameraKeyframeAtCurrentFrame : scene.HasLightKeyframeAtCurrentFrame);
            Assert.True(editCamera ? scene.HasLightDraft : scene.HasCameraDraft);
            Assert.Equal(editCamera ? 0.77m : 53m, editCamera ? scene.LightColorR : scene.CameraFov);
        }

        Check(true);
        if (editCamera) await scene.DeleteCameraKeyframeAsync();
        else await scene.DeleteLightKeyframeAsync();
        Check(false);
        Assert.True(shell.Workspace.Undo());
        Check(true);
        Assert.True(shell.Workspace.Redo());
        Check(false);
        if (editCamera) await scene.PasteCameraKeyframeAsync();
        else await scene.PasteLightKeyframeAsync();
        Check(true);
        Assert.True(shell.Workspace.Undo());
        Check(false);
        Assert.True(shell.Workspace.Redo());
        Check(true);
        return true;
    }, Token);

    [Fact]
    public async Task DeletingLastSceneKeyframeFromMixedVmdClearsSceneMotionAndUndoRedoRestoresCharacterRecords() => await session.Dispatch(async () =>
    {
        using var shell = new EditorShellViewModel();
        AddModel(shell);
        var scene = shell.SceneInspector;

        // Mixed VMD containing residual character tracks (Bone/Morph/Ik) alongside a single camera keyframe.
        var mixedCameraVmd = new VmdMotion
        {
            ModelName = "mixed-scene",
            BoneKeyframes = [new() { BoneName = "root", Frame = 4, Translation = new(1, 2, 3), Rotation = Quaternion.Identity }],
            MorphKeyframes = [new() { MorphName = "blink", Frame = 7, Weight = 0.75f }],
            IkKeyframes = [new() { Frame = 9, Visible = true, Switches = [new("leg_ik", false)] }],
            CameraKeyframes = [new() { Frame = 0, Interest = new(3, 5, 1), Distance = -35, ViewAngle = 42, Perspective = true }]
        };
        shell.Workspace.CommitSceneMotion(mixedCameraVmd);
        shell.SceneSelectionIndex = 1;
        shell.CurrentFrame = 0;
        Assert.True(scene.HasCameraKeyframeAtCurrentFrame);
        Assert.True(scene.CanDeleteCameraKeyframe);

        // Deleting the last remaining scene keyframe must not throw from PrepareSceneMotion; SceneMotion becomes null.
        await scene.DeleteCameraKeyframeAsync();
        Assert.Null(shell.Workspace.Session!.CaptureAuthoredContent().SceneMotion);
        Assert.False(scene.HasCameraKeyframeAtCurrentFrame);
        Assert.Equal(EditorLocalization.Text("Mda.Text.SceneTrack.DeletedCamera"), scene.Status);

        // Undo restores the complete original mixed asset including residual Bone/Morph/Ik records; Redo clears again.
        Assert.True(shell.Workspace.Undo());
        var restoredCamera = SceneMotion(shell);
        Assert.Equal(3f, Assert.Single(restoredCamera.CameraKeyframes).Interest.X);
        Assert.Equal("root", Assert.Single(restoredCamera.BoneKeyframes).BoneName);
        Assert.Equal(4u, restoredCamera.BoneKeyframes[0].Frame);
        Assert.Equal("blink", Assert.Single(restoredCamera.MorphKeyframes).MorphName);
        Assert.Equal(0.75f, restoredCamera.MorphKeyframes[0].Weight);
        Assert.Equal(9u, Assert.Single(restoredCamera.IkKeyframes).Frame);
        Assert.True(shell.Workspace.Redo());
        Assert.Null(shell.Workspace.Session.CaptureAuthoredContent().SceneMotion);

        // Mixed VMD with residual Bone/Morph/Ik alongside a single light keyframe behaves identically.
        var mixedLightVmd = new VmdMotion
        {
            ModelName = "mixed-light",
            BoneKeyframes = [new() { BoneName = "root", Frame = 2, Translation = Vector3.UnitY, Rotation = Quaternion.Identity }],
            MorphKeyframes = [new() { MorphName = "smile", Frame = 6, Weight = 0.5f }],
            IkKeyframes = [new() { Frame = 12, Visible = false, Switches = [] }],
            LightKeyframes = [new() { Frame = 0, Color = new(0.8f, 0.3f, 0.2f), Direction = new(0.2f, -1f, 0.4f) }]
        };
        shell.Workspace.CommitSceneMotion(mixedLightVmd);
        shell.SceneSelectionIndex = 2;
        shell.CurrentFrame = 0;
        Assert.True(scene.HasLightKeyframeAtCurrentFrame);
        await scene.DeleteLightKeyframeAsync();
        Assert.Null(shell.Workspace.Session.CaptureAuthoredContent().SceneMotion);
        Assert.False(scene.HasLightKeyframeAtCurrentFrame);
        Assert.Equal(EditorLocalization.Text("Mda.Text.SceneTrack.DeletedLight"), scene.Status);

        Assert.True(shell.Workspace.Undo());
        var restoredLight = SceneMotion(shell);
        Assert.Equal(new Vector3(0.8f, 0.3f, 0.2f), Assert.Single(restoredLight.LightKeyframes).Color);
        Assert.Single(restoredLight.BoneKeyframes);
        Assert.Single(restoredLight.MorphKeyframes);
        Assert.Single(restoredLight.IkKeyframes);
        Assert.True(shell.Workspace.Redo());
        Assert.Null(shell.Workspace.Session.CaptureAuthoredContent().SceneMotion);
        return true;
    }, Token);

    [Fact]
    public async Task DeletingAllPmmLightKeyframesClearsPmmControlsLightForExportReopenAndAtomicUndoRedo() => await session.Dispatch(async () =>
    {
        var frame0Color = new Vector3(0.9f, 0.2f, 0.1f);
        var frame0Dir = new Vector3(0.8f, -0.4f, 0.2f);
        var frame10Color = new Vector3(0.1f, 0.8f, 0.3f);
        var frame10Dir = new Vector3(-0.7f, -0.5f, 0.4f);
        var neutralLight = new PmmLightPose(new(0.6f), new(-0.5f, -1f, 0.5f));
        var animatedLight = new PmmLight
        {
            Color = frame0Color,
            Direction = frame0Dir,
            InitialKeyframe = new() { ObjectIndex = 0, RecordIndex = 0, PreviousIndex = 0, NextIndex = 1, Frame = 0, Color = frame0Color, Direction = frame0Dir },
            Keyframes = [new() { ObjectIndex = 1, RecordIndex = 1, PreviousIndex = 0, NextIndex = 0, Frame = 10, Color = frame10Color, Direction = frame10Dir }]
        };

        using var shell = new EditorShellViewModel();
        using var candidate = CreatePmmCameraParentCandidate(animatedLight);
        shell.Workspace.Adopt(candidate);
        var scene = shell.SceneInspector;

        // Sanity check: imported PMM carries both frame 0 and frame 10 light keyframes plus camera parents.
        Assert.Equal(new uint[] { 0, 10 }, SceneMotion(shell).LightKeyframes.Select(k => k.Frame));
        Assert.Equal(0, shell.Workspace.Session!.PmmControls!.CameraParentAt(0)!.BoneIndex);
        Assert.Equal(1, shell.Workspace.Session.PmmControls.CameraParentAt(5)!.BoneIndex);

        // Step 1: delete non-zero light keyframe at frame 10 (frame 0 still remains -> normal PMM export writes frame 0).
        shell.SceneSelectionIndex = 2;
        shell.CurrentFrame = 10;
        await scene.DeleteLightKeyframeAsync();
        Assert.Equal(new uint[] { 0 }, SceneMotion(shell).LightKeyframes.Select(k => k.Frame));
        var partialExport = shell.Workspace.Session.ExportPmm();
        Assert.Empty(partialExport.Light.Keyframes);
        Assert.Equal(frame0Color, partialExport.Light.InitialKeyframe.Color);
        Assert.Equal(frame0Dir, partialExport.Light.InitialKeyframe.Direction);

        // Keep an unrelated unregistered camera draft at frame 0 to verify clearing PmmControls light never discards it.
        shell.CurrentFrame = 0;
        shell.SceneSelectionIndex = 1;
        scene.CameraCenterX = 77m;
        Assert.True(scene.HasCameraDraft);

        // Step 2: delete final light keyframe at frame 0 -> PmmControls light is atomically cleared in the same Edit.
        shell.SceneSelectionIndex = 2;
        await scene.DeleteLightKeyframeAsync();
        Assert.Empty(SceneMotion(shell).LightKeyframes);
        Assert.True(scene.HasCameraDraft);
        Assert.Equal(77m, scene.CameraCenterX);
        Assert.Equal(0, shell.Workspace.Session.PmmControls!.CameraParentAt(0)!.BoneIndex);
        Assert.Equal(1, shell.Workspace.Session.PmmControls.CameraParentAt(5)!.BoneIndex);

        // Export via PmmSessionExporter (Session.ExportPmm), round-trip through PMM binary bytes, and reopen.
        var exportedAfterClear = shell.Workspace.Session.ExportPmm();
        byte[] exportedBytes = PmmWriter.ToBytes(exportedAfterClear);
        var reread = PmmReader.Read(new MemoryStream(exportedBytes), new() { AnsiCodePage = exportedAfterClear.AnsiCodePage });
        Assert.Empty(reread.Light.Keyframes);
        Assert.Equal(neutralLight.Color, reread.Light.InitialKeyframe.Color);
        Assert.Equal(neutralLight.Direction, reread.Light.InitialKeyframe.Direction);
        Assert.Equal(neutralLight.Color, reread.Light.Color);
        Assert.Equal(neutralLight.Direction, reread.Light.Direction);

        using var reopenedShell = new EditorShellViewModel();
        using var reopenedCandidate = CreatePmmCandidateFromDocument(reread);
        reopenedShell.Workspace.Adopt(reopenedCandidate);
        var reopenedTracks = new PmmSceneTracks(reopenedShell.Workspace.Session!.PmmControls!.ExportDocument());
        Assert.Equal(neutralLight, reopenedTracks.LightAt(0));
        Assert.Equal(neutralLight, reopenedTracks.LightAt(10));
        var reopenedLightKey = Assert.Single(SceneMotion(reopenedShell).LightKeyframes);
        Assert.Equal(0u, reopenedLightKey.Frame);
        Assert.Equal(neutralLight.Color, reopenedLightKey.Color);
        Assert.Equal(neutralLight.Direction, reopenedLightKey.Direction);
        Assert.Equal(0, reopenedShell.Workspace.Session.PmmControls.CameraParentAt(0)!.BoneIndex);
        Assert.Equal(1, reopenedShell.Workspace.Session.PmmControls.CameraParentAt(5)!.BoneIndex);

        // Step 3: single-step Undo restores frame 0 light keyframe and PMM export consistency in one step.
        Assert.True(shell.Workspace.Undo());
        var afterUndo1Key = Assert.Single(SceneMotion(shell).LightKeyframes);
        Assert.Equal(0u, afterUndo1Key.Frame);
        Assert.Equal(frame0Color, afterUndo1Key.Color);
        var exportedAfterUndo1 = shell.Workspace.Session.ExportPmm();
        Assert.Empty(exportedAfterUndo1.Light.Keyframes);
        Assert.Equal(frame0Color, exportedAfterUndo1.Light.InitialKeyframe.Color);
        Assert.Equal(frame0Dir, exportedAfterUndo1.Light.InitialKeyframe.Direction);

        // Second Undo restores frame 10 light keyframe as well; PMM export again matches both frame 0 and frame 10.
        Assert.True(shell.Workspace.Undo());
        Assert.Equal(new uint[] { 0, 10 }, SceneMotion(shell).LightKeyframes.Select(k => k.Frame));
        var exportedAfterUndo2 = shell.Workspace.Session.ExportPmm();
        Assert.Equal(frame0Color, exportedAfterUndo2.Light.InitialKeyframe.Color);
        var exportedFrame10 = Assert.Single(exportedAfterUndo2.Light.Keyframes);
        Assert.Equal(10, exportedFrame10.Frame);
        Assert.Equal(frame10Color, exportedFrame10.Color);
        Assert.Equal(frame10Dir, exportedFrame10.Direction);

        // Redo twice re-clears the light track and PmmControls light cleanly.
        Assert.True(shell.Workspace.Redo());
        Assert.True(shell.Workspace.Redo());
        Assert.Empty(SceneMotion(shell).LightKeyframes);
        var exportedAfterRedo = shell.Workspace.Session.ExportPmm();
        Assert.Empty(exportedAfterRedo.Light.Keyframes);
        Assert.Equal(neutralLight.Color, exportedAfterRedo.Light.InitialKeyframe.Color);

        // Step 4: clearing all scene tracks (including multi-keyframe light track) in one atomic commit -> SceneMotion == null,
        // PMM export still does not resurrect old light keyframes, and single-step Undo restores both frame 0 and frame 10.
        using var batchShell = new EditorShellViewModel();
        using var batchCandidate = CreatePmmCameraParentCandidate(animatedLight);
        batchShell.Workspace.Adopt(batchCandidate);
        batchShell.Workspace.CommitSceneMotion(new VmdMotion());
        Assert.Null(batchShell.Workspace.Session!.CaptureAuthoredContent().SceneMotion);
        var batchExport = batchShell.Workspace.Session.ExportPmm();
        Assert.Empty(batchExport.Light.Keyframes);
        Assert.Equal(neutralLight.Color, batchExport.Light.InitialKeyframe.Color);
        Assert.Equal(neutralLight.Direction, batchExport.Light.InitialKeyframe.Direction);

        Assert.True(batchShell.Workspace.Undo());
        Assert.Equal(new uint[] { 0, 10 }, SceneMotion(batchShell).LightKeyframes.Select(k => k.Frame));
        var batchUndoExport = batchShell.Workspace.Session.ExportPmm();
        Assert.Equal(frame0Color, batchUndoExport.Light.InitialKeyframe.Color);
        Assert.Equal(10, Assert.Single(batchUndoExport.Light.Keyframes).Frame);
        Assert.Equal(frame10Color, batchUndoExport.Light.Keyframes[0].Color);
        return true;
    }, Token);

    [Fact]
    public async Task DeletingAllPmmCameraKeyframesClearsSavedCameraParentForExportReopenAndAtomicUndoRedo() => await session.Dispatch(async () =>
    {
        // Step 1: single-keyframe PMM with camera parent at frame 0 and Settings.CameraLookAtModelIndex/BoneIndex = (0, 0).
        using var shell = new EditorShellViewModel();
        using var candidate = CreatePmmCameraParentCandidate(singleCameraKey: true);
        shell.Workspace.Adopt(candidate);
        var scene = shell.SceneInspector;

        Assert.Equal(new uint[] { 0 }, SceneMotion(shell).CameraKeyframes.Select(k => k.Frame));
        Assert.Equal(0, shell.Workspace.Session!.PmmControls!.CameraParentAt(0)!.BoneIndex);
        Assert.Equal(0, shell.Workspace.Session.PmmControls.CameraParentAt(0, saved: true)!.BoneIndex);
        Assert.Equal(0, shell.Workspace.Session.PmmControls.ExportDocument().Settings.CameraLookAtModelIndex);
        Assert.Equal(0, shell.Workspace.Session.PmmControls.ExportDocument().Settings.CameraLookAtBoneIndex);

        // Retain an unrelated unregistered main light draft to ensure deleting the final camera key never discards it.
        shell.SceneSelectionIndex = 2;
        scene.LightColorR = 0.77m;
        Assert.True(scene.HasLightDraft);

        // Delete the final camera keyframe at frame 0 -> camera track empties and SavedCamera parent is cleared atomically.
        shell.SceneSelectionIndex = 1;
        shell.CurrentFrame = 0;
        await scene.DeleteCameraKeyframeAsync();
        Assert.Empty(SceneMotion(shell).CameraKeyframes);
        Assert.True(scene.HasLightDraft);
        Assert.Equal(0.77m, scene.LightColorR);
        Assert.False(scene.HasCameraParent);
        Assert.Null(shell.Workspace.Session.PmmControls.CameraParentAt(0));
        Assert.Null(shell.Workspace.Session.PmmControls.CameraParentAt(0, saved: true));

        var detached = shell.Workspace.Session.CameraPose!.Value;
        Assert.Equal(new Vector3(0, 0, -4), detached.LookAt);
        Assert.Equal(-4f, detached.Distance);
        Assert.Equal(45f, detached.Fov);
        Assert.Equal(detached, scene.CameraPose);

        // Export via Session.ExportPmm(), round-trip PMM binary bytes, and reopen through candidate.SavedCamera.
        var exported = shell.Workspace.Session.ExportPmm();
        var reread = PmmReader.Read(new MemoryStream(PmmWriter.ToBytes(exported)), new() { AnsiCodePage = exported.AnsiCodePage });
        Assert.Empty(reread.Camera.Keyframes);
        Assert.Equal(-1, reread.Camera.InitialKeyframe.ParentModelIndex);
        Assert.Equal(-1, reread.Camera.InitialKeyframe.ParentBoneIndex);
        Assert.Equal(-1, reread.Settings.CameraLookAtModelIndex);
        Assert.Equal(-1, reread.Settings.CameraLookAtBoneIndex);

        using var reopenedShell = new EditorShellViewModel();
        using var reopenedCandidate = CreatePmmCandidateFromDocument(reread);
        Assert.Equal(-1, reopenedCandidate.SavedCamera.ParentModelIndex);
        Assert.Equal(-1, reopenedCandidate.SavedCamera.ParentBoneIndex);
        reopenedShell.Workspace.Adopt(reopenedCandidate);
        Assert.Equal(detached, reopenedShell.Workspace.Session!.CameraPose);
        Assert.Equal(detached, reopenedShell.SceneInspector.CameraPose);
        reopenedShell.SceneInspector.SetCameraDraft(reopenedCandidate.SavedCamera);
        Assert.False(reopenedShell.SceneInspector.HasCameraParent);
        Assert.False(reopenedShell.Workspace.Session!.PmmControls!.HasRegisteredCameraParent);
        Assert.Null(reopenedShell.Workspace.Session.PmmControls.CameraParentAt(0));
        Assert.Null(reopenedShell.Workspace.Session.PmmControls.CameraParentAt(0, saved: true));

        // Single-step Undo restores both the camera keyframe and SavedCamera parent binding atomically.
        Assert.True(shell.Workspace.Undo());
        Assert.Equal(new uint[] { 0 }, SceneMotion(shell).CameraKeyframes.Select(k => k.Frame));
        Assert.Equal(0, shell.Workspace.Session.PmmControls.CameraParentAt(0)!.BoneIndex);
        Assert.Equal(0, shell.Workspace.Session.PmmControls.CameraParentAt(0, saved: true)!.BoneIndex);
        var exportedAfterUndo = shell.Workspace.Session.ExportPmm();
        var rereadAfterUndo = PmmReader.Read(new MemoryStream(PmmWriter.ToBytes(exportedAfterUndo)), new() { AnsiCodePage = exportedAfterUndo.AnsiCodePage });
        Assert.Equal(0, rereadAfterUndo.Camera.InitialKeyframe.ParentModelIndex);
        Assert.Equal(0, rereadAfterUndo.Camera.InitialKeyframe.ParentBoneIndex);
        Assert.Equal(0, rereadAfterUndo.Settings.CameraLookAtModelIndex);
        Assert.Equal(0, rereadAfterUndo.Settings.CameraLookAtBoneIndex);
        using var reopenedUndoCandidate = CreatePmmCandidateFromDocument(rereadAfterUndo);
        Assert.Equal(0, reopenedUndoCandidate.SavedCamera.ParentModelIndex);
        Assert.Equal(0, reopenedUndoCandidate.SavedCamera.ParentBoneIndex);

        // Single-step Redo clears both camera keyframe and SavedCamera parent again.
        Assert.True(shell.Workspace.Redo());
        Assert.Empty(SceneMotion(shell).CameraKeyframes);
        Assert.Null(shell.Workspace.Session.PmmControls.CameraParentAt(0, saved: true));
        var exportedAfterRedo = shell.Workspace.Session.ExportPmm();
        Assert.Equal(-1, exportedAfterRedo.Settings.CameraLookAtModelIndex);
        Assert.Equal(-1, exportedAfterRedo.Settings.CameraLookAtBoneIndex);
        Assert.Equal(detached, scene.CameraPose);
        await scene.RegisterCameraKeyframeAsync();
        var registered = Assert.Single(SceneMotion(shell).CameraKeyframes);
        Assert.Equal(detached.LookAt, registered.Interest);
        Assert.Equal(-4f, registered.Distance);
        Assert.Equal(45u, registered.ViewAngle);
        Assert.False(scene.HasCameraParent);

        // Step 2: multi-frame PMM — deleting a single frame preserves remaining parented frames on export;
        // deleting the final remaining non-zero frame clears SavedCamera parent and single-step Undo restores it.
        using var multiShell = new EditorShellViewModel();
        using var multiCandidate = CreatePmmCameraParentCandidate();
        multiShell.Workspace.Adopt(multiCandidate);
        multiShell.SceneSelectionIndex = 1;
        multiShell.CurrentFrame = 10;
        await multiShell.SceneInspector.DeleteCameraKeyframeAsync();
        multiShell.CurrentFrame = 0;
        await multiShell.SceneInspector.DeleteCameraKeyframeAsync();
        Assert.Equal(new uint[] { 5 }, SceneMotion(multiShell).CameraKeyframes.Select(k => k.Frame));
        multiShell.CurrentFrame = 5;
        var partialMultiExport = multiShell.Workspace.Session!.ExportPmm();
        Assert.Equal(0, partialMultiExport.Settings.CameraLookAtModelIndex);
        Assert.Equal(1, partialMultiExport.Settings.CameraLookAtBoneIndex);
        Assert.Equal(1, Assert.Single(partialMultiExport.Camera.Keyframes).ParentBoneIndex);

        await multiShell.SceneInspector.DeleteCameraKeyframeAsync();
        Assert.Empty(SceneMotion(multiShell).CameraKeyframes);
        var emptiedMultiExport = multiShell.Workspace.Session.ExportPmm();
        Assert.Empty(emptiedMultiExport.Camera.Keyframes);
        Assert.Equal(-1, emptiedMultiExport.Camera.InitialKeyframe.ParentModelIndex);
        Assert.Equal(-1, emptiedMultiExport.Settings.CameraLookAtModelIndex);
        Assert.Equal(-1, emptiedMultiExport.Settings.CameraLookAtBoneIndex);
        using var reopenedMultiCandidate = CreatePmmCandidateFromDocument(
            PmmReader.Read(new MemoryStream(PmmWriter.ToBytes(emptiedMultiExport)), new() { AnsiCodePage = emptiedMultiExport.AnsiCodePage }));
        Assert.Equal(-1, reopenedMultiCandidate.SavedCamera.ParentModelIndex);
        Assert.Equal(-1, reopenedMultiCandidate.SavedCamera.ParentBoneIndex);

        Assert.True(multiShell.Workspace.Undo());
        Assert.Equal(new uint[] { 5 }, SceneMotion(multiShell).CameraKeyframes.Select(k => k.Frame));
        Assert.Equal(1, multiShell.Workspace.Session.PmmControls!.CameraParentAt(5)!.BoneIndex);
        Assert.Equal(0, multiShell.Workspace.Session.PmmControls.ExportDocument().Settings.CameraLookAtModelIndex);
        Assert.Equal(0, multiShell.Workspace.Session.PmmControls.ExportDocument().Settings.CameraLookAtBoneIndex);

        // Step 3: batch clearing all scene tracks in one CommitSceneMotion(new VmdMotion()) clears all camera parents
        // and SavedCamera settings, and single-step Undo restores them completely.
        using var batchShell = new EditorShellViewModel();
        using var batchCandidate = CreatePmmCameraParentCandidate();
        batchShell.Workspace.Adopt(batchCandidate);
        batchShell.Workspace.CommitSceneMotion(new VmdMotion());
        Assert.Null(batchShell.Workspace.Session!.CaptureAuthoredContent().SceneMotion);
        var batchExport = batchShell.Workspace.Session.ExportPmm();
        Assert.Empty(batchExport.Camera.Keyframes);
        Assert.Equal(-1, batchExport.Camera.InitialKeyframe.ParentModelIndex);
        Assert.Equal(-1, batchExport.Settings.CameraLookAtModelIndex);
        Assert.Equal(-1, batchExport.Settings.CameraLookAtBoneIndex);
        using var reopenedBatchCandidate = CreatePmmCandidateFromDocument(
            PmmReader.Read(new MemoryStream(PmmWriter.ToBytes(batchExport)), new() { AnsiCodePage = batchExport.AnsiCodePage }));
        Assert.Equal(-1, reopenedBatchCandidate.SavedCamera.ParentModelIndex);
        Assert.Equal(-1, reopenedBatchCandidate.SavedCamera.ParentBoneIndex);

        Assert.True(batchShell.Workspace.Undo());
        Assert.Equal(new uint[] { 0, 5, 10 }, SceneMotion(batchShell).CameraKeyframes.Select(k => k.Frame));
        Assert.Equal(0, batchShell.Workspace.Session.PmmControls!.CameraParentAt(0)!.BoneIndex);
        Assert.Equal(1, batchShell.Workspace.Session.PmmControls.CameraParentAt(5)!.BoneIndex);
        Assert.Equal(0, batchShell.Workspace.Session.PmmControls.ExportDocument().Settings.CameraLookAtModelIndex);
        Assert.Equal(0, batchShell.Workspace.Session.PmmControls.ExportDocument().Settings.CameraLookAtBoneIndex);
        return true;
    }, Token);

    private static EditorPmmCandidate CreatePmmCameraParentCandidate(PmmLight? light = null, bool singleCameraKey = false)
    {
        byte[] boneCurve = Enumerable.Repeat(new byte[] { 20, 20, 107, 107 }, 4).SelectMany(x => x).ToArray();
        byte[] linearCamera = Enumerable.Repeat(new byte[] { 20, 20, 107, 107 }, 6).SelectMany(x => x).ToArray();
        byte[] customCamera = [15, 25, 95, 110, 20, 20, 107, 107, 20, 20, 107, 107, 20, 20, 107, 107, 20, 20, 107, 107, 20, 20, 107, 107];
        var source = new PmmModel
        {
            Index = 0, Visible = true, SelectedMorphIndices = new int[4],
            BoneNames = [new(0, "root", []), new(0, "head", [])],
            InitialBoneKeyframes =
            [
                new() { ObjectIndex = 0, RecordIndex = 0, NextIndex = 2, Rotation = Quaternion.Identity, Interpolation = boneCurve },
                new() { ObjectIndex = 1, RecordIndex = 1, NextIndex = 3, Rotation = Quaternion.Identity, Interpolation = boneCurve }
            ],
            BoneKeyframes =
            [
                new() { ObjectIndex = 2, RecordIndex = 2, PreviousIndex = 0, Frame = 10, Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, .4f), Translation = new(.4f, .2f, 0), Interpolation = boneCurve },
                new() { ObjectIndex = 3, RecordIndex = 3, PreviousIndex = 1, Frame = 10, Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, .2f), Translation = new(0, 1.5f, 0), Interpolation = boneCurve }
            ],
            BoneStates =
            [
                new(0, Vector3.Zero, Quaternion.Identity, false, false, 0),
                new(0, Vector3.Zero, Quaternion.Identity, false, false, 0)
            ],
            InitialModelKeyframe = new() { Visible = true }
        };
        var rawDoc = new PmmDocument
        {
            AnsiCodePage = 932, PanelStates = new byte[7], Models = [source], OutputWidth = 96, OutputHeight = 72, CameraFov = 45,
            Light = light ?? new() { Color = Vector3.One, Direction = -Vector3.UnitY, InitialKeyframe = new() { Color = Vector3.One, Direction = -Vector3.UnitY } },
            Settings = new() { CameraLookAtModelIndex = 0, CameraLookAtBoneIndex = 0, EdgeColorRgb = new int[3], UnknownMatrix = new byte[64], PreferredFps = 30, GroundShadowShown = true },
            Camera = new()
            {
                Position = new(0, 0, -4), LookAt = new(0, 0, -4), Perspective = true,
                InitialKeyframe = new() { ObjectIndex = 0, RecordIndex = 0, NextIndex = singleCameraKey ? 0 : 1, Frame = 0, LookAt = new(0, 0, -4), Distance = -4, Fov = 45, Perspective = true, ParentModelIndex = 0, ParentBoneIndex = 0, Interpolation = linearCamera },
                Keyframes = singleCameraKey
                    ? []
                    : [
                        new() { ObjectIndex = 1, RecordIndex = 1, PreviousIndex = 0, NextIndex = 2, Frame = 5, LookAt = new(1, 2, -6), Distance = -6, Fov = 40, Perspective = true, ParentModelIndex = 0, ParentBoneIndex = 1, Interpolation = linearCamera },
                        new() { ObjectIndex = 2, RecordIndex = 2, PreviousIndex = 1, NextIndex = 0, Frame = 10, LookAt = new(12, 3, 1), Distance = -20, Fov = 32, Perspective = true, ParentModelIndex = -1, ParentBoneIndex = -1, Interpolation = customCamera }
                    ]
            }
        };
        var document = PmmReader.Read(new MemoryStream(PmmWriter.ToBytes(rawDoc)), new() { AnsiCodePage = rawDoc.AnsiCodePage });
        return CreatePmmCandidateFromDocument(document);
    }

    private static EditorPmmCandidate CreatePmmCandidateFromDocument(PmmDocument document)
    {
        var parsedSource = document.Models[0];
        var model = new PmxModel
        {
            Header = new() { Version = 2, HeaderDataSize = 8, TextEncoding = PmxTextEncoding.Utf8, AdditionalUvCount = 0,
                VertexIndexSize = 1, TextureIndexSize = 1, MaterialIndexSize = 1, BoneIndexSize = 1, MorphIndexSize = 1, RigidBodyIndexSize = 1 },
            Name = "camera-parent-test", EnglishName = "", Comment = "", EnglishComment = "", Textures = [], Faces = [new(0, 2, 1)],
            Materials = [new() { Name = "triangle", EnglishName = "", Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1,
                Ambient = Vector3.Zero, DrawMode = PmxDrawModeFlags.BothFaces, EdgeColor = Vector4.Zero, EdgeSize = 0, TextureIndex = -1,
                SphereTextureIndex = -1, SphereMode = PmxSphereMode.None, ToonMode = PmxToonMode.Separate, ToonTextureIndex = -1, Memo = "", FaceVertexCount = 3 }],
            Bones =
            [
                new() { Name = "root", EnglishName = "", Position = Vector3.Zero, ParentIndex = -1, DeformDepth = 0, Flags = PmxBoneFlags.None },
                new() { Name = "head", EnglishName = "", Position = new(0, 10, 0), ParentIndex = 0, DeformDepth = 0, Flags = PmxBoneFlags.None }
            ],
            Morphs = [], DisplayFrames = [], RigidBodies = [], Joints = [], SoftBodies = [],
            Vertices = new[] { new Vector3(-.7f, -.6f, 0), new Vector3(.7f, -.6f, 0), new Vector3(0, .7f, 0) }.Select(position => new PmxVertex
            { Position = position, Normal = -Vector3.UnitZ, Uv = Vector2.Zero, AdditionalUvs = [], WeightType = PmxVertexWeightType.Bdef1,
                BoneIndices = [0, -1, -1, -1], BoneWeights = [1, 0, 0, 0], EdgeScale = 1 }).ToArray()
        };
        string modelPath = Path.Combine(AppContext.BaseDirectory, "scene-track-pmm-parent-test.pmx");
        var prepared = new PreparedPmmModel(parsedSource, modelPath, model,
            PmmMotionAdapter.Convert(parsedSource, model), PmmMotionAdapter.ConvertSavedPose(parsedSource, model));
        var plan = (PmmProjectImportPlan)Activator.CreateInstance(typeof(PmmProjectImportPlan), BindingFlags.Instance | BindingFlags.NonPublic,
            null, [document, Path.Combine(AppContext.BaseDirectory, "scene-track-pmm-parent-test.pmm"), new List<PreparedPmmModel> { prepared }, new List<PmmUnresolvedAsset>(), new List<string>()], null)!;
        var confirmed = plan.ConfirmRoles(new Dictionary<int, ModelPurpose> { [0] = new(ModelRole.Character) });
        return EditorProjectInterchange.CreatePmmCandidate(confirmed,
            (item, token) => EditorProjectWorkspace.CreateModelAsset(item.Model, item.Path, token), new NoPhysics(), token: Token);
    }

    private sealed class NoPhysics : IProjectPhysicsBackendProvider
    {
        public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject item)
            => throw new InvalidOperationException("The camera fixture has no physics bodies.");
        public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings)
            => throw new InvalidOperationException("The camera fixture has no physics bodies.");
    }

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
