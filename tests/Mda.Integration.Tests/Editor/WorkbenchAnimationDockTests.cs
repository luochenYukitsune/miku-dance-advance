// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mda.App;
using Mda.App.Controls;
using Yukiori.Application;
using Yukiori.Application.MotionEditing;
using Yukiori.Core;
using Yukiori.Formats;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class WorkbenchAnimationDockTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TimelineStopsAtTransportBarBottomToolsSpanLeftAndCenterAndRightRailSpansFullHeight() => await session.Dispatch(() =>
    {
        var (window, shell, _) = Editor();
        try
        {
            var timeline = window.FindControl<Border>("TimelinePanel")!;
            var viewportPanel = window.FindControl<Border>("ViewportPanel")!;
            var viewport = window.FindControl<EditorViewportHost>("SceneViewport")!;
            var transport = window.FindControl<Border>("TransportAndToolsBar")!;
            var boneBar = window.FindControl<Border>("BoneToolsBar")!;
            var rail = window.FindControl<Border>("RightRailPanel")!;
            var view = window.FindControl<Grid>("WorkbenchGrid")!;
            var dock = window.FindControl<Grid>("AnimationDock")!;
            var tabs = window.FindControl<TabControl>("AnimationDockTabs")!;

            Assert.InRange(timeline.Bounds.Width, 280, 320);
            Assert.True(timeline.Bounds.Height < view.Bounds.Height - 100);
            Assert.Equal(viewportPanel.Bounds.Height, timeline.Bounds.Height, 1);
            Assert.Equal(view.Bounds.Height, rail.Bounds.Height, 1);
            Assert.InRange(dock.Bounds.Height, 150, 175);

            var timelineBottom = timeline.TranslatePoint(new Point(0, timeline.Bounds.Height), window)!.Value;
            var transportTop = transport.TranslatePoint(default, window)!.Value;
            var transportRight = transport.TranslatePoint(new Point(transport.Bounds.Width, transport.Bounds.Height), window)!.Value;
            var viewportBottom = viewport.TranslatePoint(new Point(0, viewport.Bounds.Height), window)!.Value;
            var boneTop = boneBar.TranslatePoint(default, window)!.Value;
            var dockTop = dock.TranslatePoint(default, window)!.Value;
            var dockRight = dock.TranslatePoint(new Point(dock.Bounds.Width, dock.Bounds.Height), window)!.Value;
            Assert.True(timelineBottom.Y <= transportTop.Y + 1);
            Assert.True(boneTop.Y >= viewportBottom.Y - 1);
            Assert.InRange(boneTop.Y, transportTop.Y - 1, transportRight.Y);
            Assert.True(dockTop.X <= timeline.TranslatePoint(default, window)!.Value.X + 1);
            Assert.InRange(dockRight.X, rail.TranslatePoint(default, window)!.Value.X - 6, rail.TranslatePoint(default, window)!.Value.X + 1);

            Assert.False(tabs.IsEffectivelyVisible);
            Assert.True(window.FindControl<Grid>("CurveDockPanel")!.IsEffectivelyVisible);
            Assert.True(window.FindControl<EditorMorphDock>("MorphDockPanel")!.IsEffectivelyVisible);
            Assert.True(window.FindControl<Grid>("StandardSelectionInspector")!.IsEffectivelyVisible);

            int page = shell.RightInspectorPageIndex;
            var filter = window.FindControl<ComboBox>("OutlineFilter")!;
            filter.SelectedIndex = 2;
            Assert.False(window.FindControl<EditorModelBrowser>("ModelBrowserSurface")!.IsVisible);
            Assert.False(window.FindControl<ListBoxItem>("OutlineCamera")!.IsVisible);
            Assert.True(window.FindControl<ListBoxItem>("OutlineTrackLight")!.IsEffectivelyVisible);
            filter.SelectedIndex = 1;
            Assert.True(window.FindControl<EditorModelBrowser>("ModelBrowserSurface")!.IsVisible);
            Assert.False(window.FindControl<ListBox>("SceneObjects")!.IsVisible);
            Assert.Equal(page, shell.RightInspectorPageIndex);

            Click(window, window.FindControl<ToggleButton>("OutlineToggle")!);
            Assert.False(window.FindControl<ScrollViewer>("OutlineScroll")!.IsVisible);
            Click(window, window.FindControl<ToggleButton>("OutlineToggle")!);
            Assert.True(window.FindControl<ScrollViewer>("OutlineScroll")!.IsVisible);

            double heightWithDock = timeline.Bounds.Height;
            Click(window, window.FindControl<ToggleButton>("AnimationDockToggle")!);
            Assert.False(dock.IsVisible);
            Assert.True(window.FindControl<Button>("PlayAnimationButton")!.IsEffectivelyVisible);
            Assert.True(boneBar.IsEffectivelyVisible);
            Assert.True(timeline.Bounds.Height > heightWithDock + 120);
            Click(window, window.FindControl<ToggleButton>("AnimationDockToggle")!);

            // Narrow 1100 x 720 still keeps Curve, Morphs, and Pose simultaneously visible without tabs.
            window.Width = 1100; window.Height = 720; Flush(window);
            Assert.False(tabs.IsEffectivelyVisible);
            Assert.True(window.FindControl<Grid>("CurveDockPanel")!.IsEffectivelyVisible);
            Assert.True(window.FindControl<EditorMorphDock>("MorphDockPanel")!.IsEffectivelyVisible);
            Assert.True(window.FindControl<Grid>("StandardSelectionInspector")!.IsEffectivelyVisible);

            // Extreme narrow dock fallback keeps dock usable via tabs without clipping.
            window.FindControl<Grid>("WorkspaceColumnsGrid")!.ColumnDefinitions[2].Width = new GridLength(460); Flush(window);
            Assert.True(tabs.IsEffectivelyVisible);
            tabs.SelectedIndex = 1;
            Assert.True(window.FindControl<EditorMorphDock>("MorphDockPanel")!.IsEffectivelyVisible);
            Assert.False(window.FindControl<Grid>("CurveDockPanel")!.IsVisible);
            shell.SceneSelectionIndex = 1; Flush(window);
            Assert.False(window.FindControl<TabItem>("MorphDockTab")!.IsVisible);
            Assert.True(window.FindControl<Grid>("StandardSelectionInspector")!.IsEffectivelyVisible);

            // View menu rail toggles and layout reset operate on the updated split grids.
            shell.SceneSelectionIndex = -1; window.FindControl<MenuItem>("ResetPanelLayoutMenuItem")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            window.Width = 1480; window.Height = 940; Flush(window);
            Assert.False(tabs.IsEffectivelyVisible);
            window.FindControl<MenuItem>("ShowTimelineMenuItem")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); Flush(window);
            Assert.False(timeline.IsEffectivelyVisible);
            window.FindControl<MenuItem>("ShowRightRailMenuItem")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); Flush(window);
            Assert.False(rail.IsEffectivelyVisible);
            window.FindControl<MenuItem>("ResetPanelLayoutMenuItem")!.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); Flush(window);
            Assert.True(timeline.IsEffectivelyVisible && rail.IsEffectivelyVisible && dock.IsEffectivelyVisible);
        }
        finally { Close(window, shell); }
        return true;
    }, Token);

    [Theory]
    [InlineData("zh-CN")] [InlineData("en")] [InlineData("ja")]
    public async Task MorphSelectorsTransportAndBoneToolsFitSimultaneouslyInBothWindowSizes(string language) => await session.Dispatch(() =>
    {
        var (window, shell, _) = Editor();
        string previous = EditorLocalization.CurrentLanguage;
        try
        {
            EditorLocalization.SetLanguage(language);
            shell.Animation.SelectTimelineKeys([KeyframeAddress.Bone("root", 3)]);
            var dock = window.FindControl<EditorMorphDock>("MorphDockPanel")!;
            var tabs = window.FindControl<TabControl>("AnimationDockTabs")!;
            var transport = window.FindControl<Border>("TransportAndToolsBar")!;
            foreach (int width in new[] { 1480, 1100 })
            {
                window.Width = width; window.Height = width == 1480 ? 940 : 720; Flush(window);
                Assert.Equal(width, window.ClientSize.Width);
                Assert.False(tabs.IsEffectivelyVisible);
                Assert.True(window.FindControl<Grid>("CurveDockPanel")!.IsEffectivelyVisible);
                Assert.True(dock.IsEffectivelyVisible);
                Assert.True(window.FindControl<Grid>("StandardSelectionInspector")!.IsEffectivelyVisible);

                var rail = window.FindControl<Border>("RightRailPanel")!;
                var railEdge = rail.TranslatePoint(new Point(rail.Bounds.Width, rail.Bounds.Height), window)!.Value;
                var play = window.FindControl<Button>("PlayAnimationButton")!;
                var playEdge = play.TranslatePoint(new Point(play.Bounds.Width, play.Bounds.Height), window)!.Value;
                Assert.InRange(railEdge.X, window.ClientSize.Width - 1, window.ClientSize.Width + 1);
                Assert.InRange(railEdge.Y, 0, window.ClientSize.Height + 1);
                Assert.InRange(playEdge.Y, 0, window.ClientSize.Height + 1);

                var add = window.FindControl<Button>("AddViewportLightButton")!;
                var guides = window.FindControl<ToggleButton>("WorldGuidesToggle")!;
                var addBounds = new Rect(add.TranslatePoint(default, window)!.Value, add.Bounds.Size);
                var guideBounds = new Rect(guides.TranslatePoint(default, window)!.Value, guides.Bounds.Size);
                Assert.False(addBounds.Intersects(guideBounds));
                Assert.Equal(addBounds.Center.Y, guideBounds.Center.Y, 6);

                var boneRotate = window.FindControl<ToggleButton>("BoneRotateMode")!;
                var dockToggle = window.FindControl<ToggleButton>("AnimationDockToggle")!;
                var frameInput = window.FindControl<EditorNumericUpDown>("CurrentFrameInput")!;
                AssertFitIn(transport, frameInput, window.FindControl<ToggleButton>("BoneGuidesToggle")!, boneRotate, dockToggle);
                AssertFitIn(transport, window.FindControl<ToggleButton>("BoneSpaceToggle")!);
                AssertFitIn(dock, dock.FindControl<TextBox>("MorphDockSearchBox")!,
                    dock.FindControl<ToggleButton>("MorphDockPinnedOnly")!,
                    dock.FindControl<Button>("MorphDockRegisterNonZeroButton")!,
                    dock.FindControl<Button>("MorphDockResetNonZeroButton")!,
                    dock.FindControl<Button>("MorphDockClearDraftsButton")!);
                var frameRect = new Rect(frameInput.TranslatePoint(default, window)!.Value, frameInput.Bounds.Size);
                var rotateRect = new Rect(boneRotate.TranslatePoint(default, window)!.Value, boneRotate.Bounds.Size);
                var toggleRect = new Rect(dockToggle.TranslatePoint(default, window)!.Value, dockToggle.Bounds.Size);
                Assert.False(frameRect.Intersects(rotateRect));
                Assert.False(rotateRect.Intersects(toggleRect));

                var combos = dock.GetVisualDescendants().OfType<ComboBox>().ToArray();
                Assert.Equal(4, combos.Length);
                foreach (var selector in combos)
                {
                    var button = dock.GetVisualDescendants().OfType<Button>().Single(item =>
                        item.DataContext == selector.DataContext && item.Classes.Contains("action"));
                    Assert.True(button.IsEffectivelyVisible);
                    Assert.True(selector.Bounds.Width > 35);
                    var top = selector.TranslatePoint(default, dock)!.Value;
                    var bottom = button.TranslatePoint(new Point(button.Bounds.Width, button.Bounds.Height), dock)!.Value;
                    Assert.True(top.X >= 0 && bottom.X <= dock.Bounds.Width + 1 && bottom.Y <= dock.Bounds.Height + 1,
                        $"{language} at {width}: {top} to {bottom} within {dock.Bounds.Size}");
                }
                if (Environment.GetEnvironmentVariable("MDA_WORKBENCH_LAYOUT_EVIDENCE") is { Length: > 0 } directory)
                {
                    Directory.CreateDirectory(directory);
                    using var frame = HeadlessTestHost.CaptureLayoutFrame(window);
                    Assert.NotNull(frame); frame.Save(Path.Combine(directory, $"animation-{language}-{width}.png"));
                }
            }
        }
        finally { EditorLocalization.SetLanguage(previous); Close(window, shell); }
        return true;
    }, Token);

    [Theory]
    [InlineData("zh-CN")] [InlineData("en")] [InlineData("ja")]
    public async Task BoneAndCameraFieldsFitTheValuesDockWithoutScrolling(string language) => await session.Dispatch(() =>
    {
        var (window, shell, _) = Editor();
        string previous = EditorLocalization.CurrentLanguage;
        try
        {
            EditorLocalization.SetLanguage(language);
            var dock = window.FindControl<Grid>("StandardSelectionInspector")!;
            var tabs = window.FindControl<TabControl>("AnimationDockTabs")!;
            foreach (int width in new[] { 1480, 1100 })
            {
                shell.SceneSelectionIndex = -1;
                shell.Animation.SelectTimelineKeys([KeyframeAddress.Bone("root", 3)]);
                window.Width = width; window.Height = width == 1480 ? 940 : 720; Flush(window);
                Assert.False(tabs.IsEffectivelyVisible);
                CheckControls("BonePositionX", "BonePositionZ", "BoneRotationZ", "CopyPoseButton", "MirrorPoseButton",
                    "RegisterKeyframeButton", "ResetAnimationPoseButton");
                var keyTools = dock.GetVisualDescendants().OfType<ToggleButton>().Single(control => control.Name == "SelectedKeyToolsToggle");
                Click(window, keyTools);
                CheckControls("MoveAnimationKeysFrame", "MoveAnimationKeysButton");
                Click(window, keyTools);
                Capture("pose");

                shell.SceneSelectionIndex = 1; Flush(window);
                Assert.False(tabs.IsEffectivelyVisible);
                CheckControls("CameraCenterX", "CameraCenterZ", "CameraRotationZ", "CameraDistance", "CameraFov",
                    "CameraProjection", "CameraFovSlider", "RegisterCameraKeyframeButton");
                var projection = dock.GetVisualDescendants().OfType<ComboBox>().Single(control => control.Name == "CameraProjection");
                Assert.Equal(shell.SceneInspector.CameraProjectionIndex, projection.SelectedIndex);
                Assert.Equal(EditorLocalization.Text("Mda.Text.17e14283a497"), Assert.IsType<ComboBoxItem>(projection.SelectedItem).Content);
                projection.SelectedIndex = 1; Flush(window);
                Assert.Equal(1, shell.SceneInspector.CameraProjectionIndex);
                Assert.True(shell.SceneInspector.HasCameraDraft);
                Assert.Equal(EditorLocalization.Text("Mda.Text.3759f1efa160"), Assert.IsType<ComboBoxItem>(projection.SelectedItem).Content);
                Capture("camera");
                shell.SceneInspector.RevertDraftCommand.Execute(null);

                void CheckControls(params string[] names)
                {
                    foreach (string name in names)
                    {
                        var control = dock.GetVisualDescendants().OfType<Control>().Single(child => child.Name == name);
                        Assert.True(control.IsEffectivelyVisible, name);
                        var first = control.TranslatePoint(default, dock)!.Value;
                        var last = control.TranslatePoint(new(control.Bounds.Width, control.Bounds.Height), dock)!.Value;
                        Assert.True(first.X >= -1 && first.Y >= -1 && last.X <= dock.Bounds.Width + 1 && last.Y <= dock.Bounds.Height + 1,
                            $"{name}, {language} at {width}: {first} to {last} within {dock.Bounds.Size}");
                    }
                }
                void Capture(string context)
                {
                    if (Environment.GetEnvironmentVariable("MDA_WORKBENCH_LAYOUT_EVIDENCE") is not { Length: > 0 } directory) return;
                    Directory.CreateDirectory(directory);
                    using var bitmap = HeadlessTestHost.CaptureLayoutFrame(window);
                    bitmap.Save(Path.Combine(directory, $"{context}-{language}-{width}.png"));
                }
            }
        }
        finally { EditorLocalization.SetLanguage(previous); Close(window, shell); }
        return true;
    }, Token);

    [Fact]
    public async Task OutlineFilterFollowsLanguageAndOnlyTheTrackedLightHasAnimationControls() => await session.Dispatch(() =>
    {
        var (window, shell, _) = Editor();
        string previous = EditorLocalization.CurrentLanguage;
        try
        {
            var filter = window.FindControl<ComboBox>("OutlineFilter")!;
            filter.SelectedIndex = 1;
            foreach (var language in new[] { "en", "ja", "zh-CN" })
            {
                EditorLocalization.SetLanguage(language); Flush(window);
                Assert.Equal(1, filter.SelectedIndex);
                Assert.Equal(EditorLocalization.Text("Mda.Text.Layout.Models"), filter.SelectionBoxItem);
                Assert.Equal(EditorLocalization.Text("Mda.Text.Layout.All"), filter.Items[0]);
            }
            shell.SceneSelectionIndex = 2;
            shell.SceneInspector.SetPrimaryLightTrackActive(false); Flush(window);
            Assert.False(window.FindControl<Grid>("AnimationDock")!.IsVisible);
            Assert.True(window.FindControl<Button>("PlayAnimationButton")!.IsEffectivelyVisible);
            shell.SceneInspector.SetPrimaryLightTrackActive(true); Flush(window);
            Assert.True(window.FindControl<Grid>("StandardSelectionInspector")!.IsEffectivelyVisible);
            Assert.False(window.FindControl<Grid>("CurveDockPanel")!.IsVisible);
            Assert.False(window.FindControl<EditorMorphDock>("MorphDockPanel")!.IsVisible);
        }
        finally { EditorLocalization.SetLanguage(previous); Close(window, shell); }
        return true;
    }, Token);

    [Theory]
    [InlineData("MorphDockRegisterNonZeroButton", .2f)]
    [InlineData("MorphDockResetNonZeroButton", 0f)]
    public async Task MorphGestureDoesNotFollowActorAcrossRefresh(string name, float expected) => await session.Dispatch(() =>
    {
        var (window, shell, actor) = Editor();
        try
        {
            var first = shell.Workspace.Motions.Single();
            var path = Path.Combine(Path.GetTempPath(), "other-dock-fixture.pmx");
            var other = shell.Workspace.AddModel(path, EditorProjectWorkspace.CreateModelAsset(first.Model, path, Token), ModelRole.Prop);
            shell.Workspace.CommitMotion(other, new VmdMotion { MorphKeyframes =
                [MorphApplicationTests.Key("eyes", 0, 0), MorphApplicationTests.Key("eyes", 10, .5f)] });
            shell.RefreshWorkspace(actor);
            shell.CurrentFrame = 4;
            Flush(window);
            var dock = window.FindControl<EditorMorphDock>("MorphDockPanel")!;
            var button = dock.FindControl<Button>(name)!;
            var point = Center(window, button);
            var before = shell.Workspace.Motions.Single(m => m.ObjectId == other).Motion;
            Assert.Equal(actor, shell.MorphDock.ActiveActorId);
            var previousSlot = shell.MorphDock.FindSlot(1)!;
            Assert.Equal(.4m, previousSlot.Weight);
            window.MouseDown(point, MouseButton.Left);
            Assert.True(button.IsPressed);

            shell.Browser.SelectedModel = shell.Browser.Models.Single(m => m.ObjectId == other);
            Flush(window);
            Assert.Equal(other, shell.MorphDock.ActiveActorId);
            Assert.Equal(.2m, shell.MorphDock.FindSlot(1)!.Weight);
            window.MouseUp(point, MouseButton.Left);
            Flush(window);
            Assert.Same(first.Motion, shell.Workspace.Motions.Single(m => m.ObjectId == actor).Motion);
            Assert.Same(before, shell.Workspace.Motions.Single(m => m.ObjectId == other).Motion);
            Assert.False(previousSlot.RegisterCommand.CanExecute(null));
            previousSlot.Weight = .8m;
            Assert.False(shell.MorphDock.FindSlot(1)!.HasDraft);

            Click(window, button);
            var key = Assert.Single(shell.Workspace.Motions.Single(m => m.ObjectId == other).Motion.MorphKeyframes, k => k.Frame == 4);
            Assert.Equal("eyes", key.MorphName);
            Assert.Equal(expected, key.Weight);
        }
        finally { Close(window, shell); }
        return true;
    }, Token);

    [Fact]
    public async Task MorphGestureRejectsCommandsBeforeQueuedFrameRefresh() => await session.Dispatch(() =>
    {
        var (window, shell, _) = Editor();
        try
        {
            shell.CurrentFrame = 4;
            Flush(window);
            var dock = shell.MorphDock;
            var commands = new[] { dock.ZeroNonZeroMorphsCommand, dock.RegisterNonZeroMorphsCommand };
            Assert.All(commands, command => Assert.True(command.CanExecute(null)));
            var motion = shell.Workspace.Motions.Single().Motion;
            shell.CurrentFrame = 6;
            Assert.Equal(6, shell.Animation.CurrentFrame);
            Assert.Equal(.4m, dock.FindSlot(1)!.Weight);
            foreach (var command in commands)
            {
                Assert.False(command.CanExecute(null));
                command.Execute(null);
            }
            Assert.Same(motion, shell.Workspace.Motions.Single().Motion);
            Flush(window);
            Assert.All(commands, command => Assert.True(command.CanExecute(null)));
            Assert.Equal(.6m, dock.FindSlot(1)!.Weight);
        }
        finally { Close(window, shell); }
        return true;
    }, Token);

    [Fact]
    public async Task MorphGestureSpaceReleaseCannotClearAnotherFramesDraft() => await session.Dispatch(() =>
    {
        var (window, shell, _) = Editor();
        try
        {
            var button = window.FindControl<EditorMorphDock>("MorphDockPanel")!.FindControl<Button>("MorphDockClearDraftsButton")!;
            void SetFrame(int frame) { shell.CurrentFrame = frame; Flush(window); }
            SetFrame(6);
            shell.MorphDock.FindSlot(1)!.Weight = .75m;
            SetFrame(4);
            shell.MorphDock.FindSlot(1)!.Weight = .25m;
            Flush(window);
            Assert.True(button.Focus());
            window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.None, null);
            Assert.True(button.IsPressed);
            SetFrame(6);
            window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.None, null);
            Flush(window);
            Assert.Equal(.75m, shell.MorphDock.FindSlot(1)!.Weight);
            Assert.True(button.Focus());
            window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.None, null);
            window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.None, null);
            Flush(window);
            Assert.False(shell.MorphDock.FindSlot(1)!.HasDraft);
            SetFrame(4);
            Assert.Equal(.25m, shell.MorphDock.FindSlot(1)!.Weight);
        }
        finally { Close(window, shell); }
        return true;
    }, Token);

    [Fact]
    public async Task MorphGestureDragCannotWriteToAnotherFrame() => await session.Dispatch(() =>
    {
        var (window, shell, _) = Editor();
        try
        {
            var dock = window.FindControl<EditorMorphDock>("MorphDockPanel")!;
            shell.CurrentFrame = 5;
            Flush(window);
            var eyes = dock.Groups[1];
            var slider = dock.GetVisualDescendants().OfType<EditorValueSlider>().Single(control => control.DataContext == eyes);
            Point At(double fraction) => slider.TranslatePoint(new Point(slider.Bounds.Width * fraction, slider.Bounds.Height / 2), window)!.Value;
            window.MouseDown(At(.5), MouseButton.Left);
            window.MouseMove(At(0));
            Flush(window);
            Assert.True(eyes.HasDraft);
            Assert.Equal(0m, eyes.Weight);
            shell.CurrentFrame = 6;
            Flush(window);
            Assert.Null(shell.MorphDock.EditingMorphIndex);
            Assert.False(eyes.HasDraft);
            window.MouseMove(At(.9));
            window.MouseUp(At(.9), MouseButton.Left);
            Flush(window);
            Assert.False(eyes.HasDraft);
            Assert.Equal(.6m, eyes.Weight);
            shell.CurrentFrame = 5;
            Flush(window);
            Assert.True(eyes.HasDraft);
            Assert.Equal(0m, eyes.Weight);
        }
        finally { Close(window, shell); }
        return true;
    }, Token);

    [Fact]
    public async Task MorphGestureLostCaptureAllowsNextClick() => await session.Dispatch(() =>
    {
        var (window, shell, _) = Editor();
        try
        {
            shell.CurrentFrame = 4;
            Flush(window);
            var button = window.FindControl<EditorMorphDock>("MorphDockPanel")!.FindControl<Button>("MorphDockResetNonZeroButton")!;
            var point = Center(window, button);
            IPointer? pointer = null;
            button.AddHandler(InputElement.PointerPressedEvent, (_, e) => pointer = e.Pointer, handledEventsToo: true);
            var before = shell.Workspace.Motions.Single().Motion;
            window.MouseDown(point, MouseButton.Left);
            Assert.True(button.IsPressed);
            Assert.NotNull(pointer);
            pointer.Capture(null);
            Assert.False(button.IsPressed);
            window.MouseUp(point, MouseButton.Left);
            Flush(window);
            Assert.Same(before, shell.Workspace.Motions.Single().Motion);
            shell.CurrentFrame = 6;
            Flush(window);
            Click(window, button);
            Assert.Equal(0f, Assert.Single(shell.Workspace.Motions.Single().Motion.MorphKeyframes, k => k.Frame == 6).Weight);
        }
        finally { Close(window, shell); }
        return true;
    }, Token);

    [Fact]
    public async Task MorphDockSearchLocateAndBatchKeepSelectionAcrossWorkspaces() => await session.Dispatch(() =>
    {
        var (window, shell, actor) = Editor();
        try
        {
            var dock = window.FindControl<EditorMorphDock>("MorphDockPanel")!;
            var browser = window.FindControl<EditorModelBrowser>("ModelBrowserSurface")!;
            var search = Assert.IsType<TextBox>(dock.FindControl<TextBox>("MorphDockSearchBox"));
            shell.CurrentFrame = 5;
            shell.Browser.IsHierarchyExpanded = true;
            shell.Browser.SelectedBoneIndex = 0;
            Flush(window);
            var eyes = dock.GetVisualDescendants().OfType<ComboBox>().ElementAt(1);
            eyes.SelectedIndex = 1;
            Flush(window);
            Assert.Equal(5, shell.Animation.SelectedMorphIndex);
            var weight = dock.GetVisualDescendants().OfType<EditorValueSlider>().ElementAt(1);
            Assert.True(weight.Focus());
            window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.None, null);
            window.KeyRelease(Key.Right, RawInputModifiers.None, PhysicalKey.None, null);
            Flush(window);
            Assert.Equal(.01m, shell.Animation.MorphWeight);
            Assert.True(shell.Browser.SelectedMorphNode!.HasDraft);
            search.Text = "BLINK";
            Flush(window);
            Assert.Equal("blink", Assert.Single(dock.Groups[1].Choices).Name);
            var treeSearch = browser.FindControl<TextBox>("MorphSearchBox")!;
            treeSearch.Text = "missing";
            Flush(window);
            Assert.Null(shell.Browser.SelectedMorphNode);
            Click(window, browser.FindControl<Button>("LocateMorphButton")!);
            Assert.Equal("", treeSearch.Text);
            Assert.Equal("blink", shell.Browser.SelectedMorphNode!.DisplayName);
            Assert.Same(shell.Browser.SelectedMorphNode, browser.FindControl<TreeView>("MorphTree")!.SelectedItem);

            var before = shell.Workspace.Motions.Single(m => m.ObjectId == actor).Motion;
            foreach (string name in new[] { "WorkspaceModelEditingButton", "WorkspaceSceneRenderingButton", "WorkspaceAnimationButton" })
                Click(window, window.FindControl<ToggleButton>(name)!);
            Assert.Equal(EditorWorkspaceMode.Animation, shell.ActiveWorkspaceMode);
            Assert.Equal("BLINK", search.Text);
            Assert.Equal(5, shell.CurrentFrame);
            Assert.Equal(5, shell.Animation.SelectedMorphIndex);
            Assert.Equal(0, shell.Browser.SelectedBoneIndex);
            Assert.True(shell.Browser.SelectedMorphNode!.HasDraft);
            Assert.Same(before, shell.Workspace.Motions.Single(m => m.ObjectId == actor).Motion);

            // The search filters the display, never the batch. Include the hidden sampled weight.
            Click(window, dock.FindControl<Button>("MorphDockRegisterNonZeroButton")!);
            var keys = shell.Workspace.Motions.Single(m => m.ObjectId == actor).Motion.MorphKeyframes;
            Assert.Equal(2, keys.Count(key => key.Frame == 5));
            Assert.Equal(.5f, Assert.Single(keys, key => key.Frame == 5 && key.MorphName == "eyes").Weight);
            Assert.Equal(.01f, Assert.Single(keys, key => key.Frame == 5 && key.MorphName == "blink").Weight);
            Assert.True(shell.Browser.SelectedMorphNode!.HasKeyframeAtCurrentFrame);
            Assert.False(shell.Browser.SelectedMorphNode!.HasDraft);
            Assert.True(shell.Workspace.Undo());
            Flush(window);
            Assert.DoesNotContain(shell.Workspace.Motions.Single().Motion.MorphKeyframes, key => key.Frame == 5);
            Assert.True(shell.Browser.SelectedMorphNode!.HasDraft);
            Click(window, dock.FindControl<Button>("MorphDockClearDraftsButton")!);
            Assert.False(shell.Browser.SelectedMorphNode!.HasDraft);
            Assert.Equal(0m, shell.Animation.MorphWeight);
            Click(window, dock.FindControl<Button>("MorphDockResetNonZeroButton")!);
            var zero = Assert.Single(shell.Workspace.Motions.Single().Motion.MorphKeyframes, key => key.Frame == 5);
            Assert.Equal("eyes", zero.MorphName);
            Assert.Equal(0f, zero.Weight);
        }
        finally { Close(window, shell); }
        return true;
    }, Token);

    [Fact]
    public async Task PinnedMorphListEditsTheRightSlotAndFallsBackToFourSelectors() => await session.Dispatch(() =>
    {
        var (window, shell, _) = Editor();
        try
        {
            var dock = window.FindControl<EditorMorphDock>("MorphDockPanel")!;
            var pin = dock.GetVisualDescendants().OfType<ToggleButton>()
                .Single(item => item.Name == "PinSlotButton" && item.DataContext == dock.Groups[1]);
            Click(window, pin);
            Click(window, dock.FindControl<ToggleButton>("MorphDockPinnedOnly")!);
            Assert.True(dock.Groups[1].IsPinned);
            Assert.Equal("eyes", Assert.Single(dock.Groups[1].Choices).Name);
            Assert.Empty(dock.Groups[0].Choices);
            Click(window, dock.FindControl<ToggleButton>("MorphDockExpandButton")!);
            var slots = dock.FindControl<ListBox>("MorphDockSlots")!;
            Assert.True(slots.IsEffectivelyVisible);
            var slider = Assert.Single(slots.GetVisualDescendants().OfType<EditorValueSlider>());
            slider.SetCurrentValue(EditorValueSlider.NumberProperty, .25m);
            Flush(window);
            Assert.Equal(1, shell.Animation.SelectedMorphIndex);
            Assert.True(shell.Animation.SelectedHasDraft);
            Assert.Equal(.25m, dock.Groups[1].Weight);
            var numeric = Assert.Single(slots.GetVisualDescendants().OfType<EditorNumericUpDown>());
            Assert.Equal(.25m, numeric.Value);
            numeric.Text = "unfinished";
            Flush(window);
            Assert.False(dock.FindControl<Button>("MorphDockRegisterNonZeroButton")!.IsEffectivelyEnabled);
            numeric.Text = .25m.ToString(numeric.NumberFormat);
            Flush(window);
            Assert.True(dock.FindControl<Button>("MorphDockRegisterNonZeroButton")!.IsEffectivelyEnabled);

            window.Width = 1100;
            window.Height = 720;
            Flush(window);
            Assert.True(shell.MorphDock.IsNarrowFallback);
            Assert.False(slots.IsEffectivelyVisible);
            Assert.Equal(4, dock.GetVisualDescendants().OfType<ComboBox>().Count(item => item.IsEffectivelyVisible));
            Assert.True(pin.IsChecked);
            Assert.Equal(.25m, dock.Groups[1].Weight);
            Click(window, pin);
            Assert.Empty(dock.Groups[1].Choices);
            Click(window, dock.FindControl<ToggleButton>("MorphDockPinnedOnly")!);
            Assert.Equal(2, dock.Groups[1].Choices.Count);
            Assert.Equal(.25m, shell.Animation.MorphWeight);
        }
        finally { Close(window, shell); }
        return true;
    }, Token);

    [Fact]
    public async Task BoneSpaceAndLocateFollowActiveBoneWithoutEditingMotion() => await session.Dispatch(() =>
    {
        var (window, shell, actor) = Editor();
        try
        {
            var browser = window.FindControl<EditorModelBrowser>("ModelBrowserSurface")!;
            var space = Assert.IsType<ToggleButton>(window.FindControl<ToggleButton>("BoneSpaceToggle"));
            var controller = window.FindControl<EditorViewportHost>("SceneViewport")!.BoneController!;
            shell.Browser.IsHierarchyExpanded = true;
            shell.Browser.HierarchyTab = 0;
            shell.Browser.SelectedBoneIndex = 0;
            shell.CurrentFrame = 3;
            Flush(window);
            var before = shell.Workspace.Motions.Single(m => m.ObjectId == actor).Motion;
            Assert.Equal(BoneEditingSpace.Local, controller.EditingSpace);
            Click(window, space);
            Assert.Equal(BoneEditingSpace.Global, controller.EditingSpace);
            Assert.True(shell.Browser.SelectedBoneNode!.HasKeyframeAtCurrentFrame);
            var search = browser.FindControl<TextBox>("BoneSearchBox")!;
            search.Text = "missing";
            Flush(window);
            Assert.Null(shell.Browser.SelectedBoneNode);
            Click(window, browser.FindControl<Button>("LocateBoneButton")!);
            Assert.Equal("", search.Text);
            Assert.Equal(0, shell.Animation.SelectedBoneIndex);
            Assert.Same(shell.Browser.SelectedBoneNode, browser.FindControl<TreeView>("BoneTree")!.SelectedItem);
            Click(window, window.FindControl<ToggleButton>("WorkspaceModelEditingButton")!);
            Assert.True(shell.IsModelEditingWorkspace);
            Click(window, window.FindControl<ToggleButton>("WorkspaceAnimationButton")!);
            Assert.True(space.IsChecked);
            Assert.Equal(3, shell.CurrentFrame);
            Assert.Equal(0, shell.Animation.SelectedBoneIndex);
            Click(window, space);
            Assert.Equal(BoneEditingSpace.Local, controller.EditingSpace);
            shell.CurrentFrame = 4;
            Flush(window);
            Assert.False(shell.Browser.SelectedBoneNode!.HasKeyframeAtCurrentFrame);
            Assert.Same(before, shell.Workspace.Motions.Single(m => m.ObjectId == actor).Motion);
        }
        finally { Close(window, shell); }
        return true;
    }, Token);

    [Fact]
    public async Task FourMorphGroupsUseSampledAndDraftWeightsAndRegisterOnlyTheirSelectedMorph() => await session.Dispatch(() =>
    {
        var (window, shell, actor) = Editor();
        try
        {
            var dock = window.FindControl<EditorMorphDock>("MorphDockPanel")!;
            shell.CurrentFrame = 5; Flush(window);
            Assert.Equal(new[] { "brow", "eyes", "mouth", "other" }, dock.Groups.Select(group => group.Selected?.Name));
            Assert.Equal(.5m, dock.Groups[1].Weight);
            var only = dock.FindControl<CheckBox>("NonzeroMorphs")!;
            Click(window, only);
            Assert.Empty(dock.Groups[0].Choices);
            Assert.Equal("eyes", Assert.Single(dock.Groups[1].Choices).Name);
            Click(window, only);
            var sliders = dock.GetVisualDescendants().OfType<EditorValueSlider>().ToArray();
            Assert.Equal(4, sliders.Length); Assert.True(sliders[2].Focus());
            window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.None, null);
            window.KeyRelease(Key.Right, RawInputModifiers.None, PhysicalKey.None, null); Flush(window);
            Assert.Equal("mouth", shell.Animation.SelectionName);
            Assert.True(shell.Animation.SelectedHasDraft);
            Assert.DoesNotContain(shell.Workspace.Motions.Single(m => m.ObjectId == actor).Motion.MorphKeyframes, key => key.MorphName == "mouth");
            Click(window, only);
            Assert.Equal("mouth", Assert.Single(dock.Groups[2].Choices).Name);
            var register = dock.GetVisualDescendants().OfType<Button>().Single(button => button.DataContext == dock.Groups[2] && button.Classes.Contains("action"));
            Click(window, register);
            var keys = shell.Workspace.Motions.Single(m => m.ObjectId == actor).Motion.MorphKeyframes;
            Assert.Equal(.01f, Assert.Single(keys, key => key.Frame == 5 && key.MorphName == "mouth").Weight);
            Assert.DoesNotContain(keys, key => key.Frame == 5 && key.MorphName != "mouth");
            shell.CurrentFrame = 0; Flush(window);
            Assert.Empty(dock.Groups[1].Choices);
            shell.CurrentFrame = 10; Flush(window);
            Assert.Equal(1m, dock.Groups[1].Weight);
        }
        finally { Close(window, shell); }
        return true;
    }, Token);

    [Fact]
    public async Task MorphRegisterButtonsFollowInvalidNumericInputsAcrossTheWindow() => await session.Dispatch(() =>
    {
        var (window, shell, _) = Editor();
        try
        {
            var dock = window.FindControl<EditorMorphDock>("MorphDockPanel")!;
            var register = dock.GetVisualDescendants().OfType<Button>().Where(button => button.Classes.Contains("action")).ToArray();
            Assert.Equal(4, register.Length);
            Assert.All(register, button => Assert.True(button.IsEffectivelyEnabled));
            var frame = window.FindControl<EditorNumericUpDown>("CurrentFrameInput")!;
            frame.Text = "unfinished";
            Flush(window);
            Assert.False(frame.IsInputValid);
            Assert.All(register, button => Assert.False(button.IsEffectivelyEnabled));
            frame.Text = "0";
            Flush(window);
            Assert.All(register, button => Assert.True(button.IsEffectivelyEnabled));
        }
        finally { Close(window, shell); }
        return true;
    }, Token);

    [Fact]
    public async Task FilteringDoesNotRetargetAnActiveMorphDragWhenItCrossesZero() => await session.Dispatch(() =>
    {
        var (window, shell, _) = Editor();
        try
        {
            var dock = window.FindControl<EditorMorphDock>("MorphDockPanel")!;
            shell.CurrentFrame = 5; Flush(window);
            var eyes = dock.Groups[1];
            var other = eyes.Choices.Single(choice => choice.Name == "blink");
            eyes.Selected = other; eyes.Weight = .25m;
            eyes.Selected = eyes.Choices.Single(choice => choice.Name == "eyes");
            Click(window, dock.FindControl<CheckBox>("NonzeroMorphs")!);
            Assert.Equal(2, eyes.Choices.Count);
            var slider = dock.GetVisualDescendants().OfType<EditorValueSlider>().Single(control => control.DataContext == eyes);
            Point At(double fraction) => slider.TranslatePoint(new Point(slider.Bounds.Width * fraction, slider.Bounds.Height / 2), window)!.Value;
            window.MouseDown(At(.5), MouseButton.Left);
            window.MouseMove(At(0)); Flush(window);
            Assert.Equal(0m, eyes.Weight);
            Assert.Equal("eyes", eyes.Selected?.Name);
            window.MouseMove(At(.8)); window.MouseUp(At(.8), MouseButton.Left); Flush(window);
            Assert.True(eyes.Weight > .5m);
            eyes.Selected = other;
            Assert.Equal(.25m, eyes.Weight);
        }
        finally { Close(window, shell); }
        return true;
    }, Token);

    [Fact]
    public async Task InlineCurveKeyboardEditCommitsToSelectedKeyAndUndoRestoresOriginal() => await session.Dispatch(() =>
    {
        var (window, shell, actor) = Editor();
        try
        {
            shell.Animation.SelectTimelineKeys([KeyframeAddress.Bone("root", 3)]); Flush(window);
            var graph = window.FindControl<EditorInterpolationCurve>("InlineCurveGraph")!;
            Assert.NotNull(graph.Channel);
            int originalX = graph.Channel!.GetCurve().X1;
            Assert.True(graph.Focus());
            window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.None, null);
            window.KeyRelease(Key.Right, RawInputModifiers.None, PhysicalKey.None, null); Flush(window);
            var motion = shell.Workspace.Motions.Single(m => m.ObjectId == actor).Motion;
            Assert.Equal(originalX + 1, new EditorInterpolationViewModel(motion, [KeyframeAddress.Bone("root", 3)]).SelectedChannel.GetCurve().X1);
            Assert.True(shell.Workspace.Undo()); Flush(window);
            Assert.Equal(originalX, graph.Channel!.GetCurve().X1);
            shell.SceneSelectionIndex = 1; Flush(window);
            Assert.Null(graph.Channel);
        }
        finally { Close(window, shell); }
        return true;
    }, Token);

    [Fact]
    public async Task InlineCurveDragIgnoresSpaceAndArrowKeysWithoutBubblingAndRestoresOnEscape() => await session.Dispatch(() =>
    {
        var (window, shell, actor) = Editor();
        try
        {
            shell.CurrentFrame = 3;
            shell.Animation.SelectTimelineKeys([KeyframeAddress.Bone("root", 3)]);
            Flush(window);
            var graph = window.FindControl<EditorInterpolationCurve>("InlineCurveGraph")!;
            Assert.NotNull(graph.Channel);
            var originalCurve = graph.Channel!.GetCurve();
            var authoredBefore = new EditorInterpolationViewModel(
                shell.Workspace.Motions.Single(m => m.ObjectId == actor).Motion,
                [KeyframeAddress.Bone("root", 3)]).SelectedChannel.GetCurve();

            var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
            var startPoint = graph.TranslatePoint(graph.PointOnGraph(originalCurve.X1, originalCurve.Y1), window)!.Value;
            var movePoint = graph.TranslatePoint(graph.PointOnGraph(90, 90), window)!.Value;
            graph.RaiseEvent(new PointerPressedEventArgs(graph, pointer, window, startPoint, 1,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed), KeyModifiers.None));
            graph.RaiseEvent(new PointerEventArgs(InputElement.PointerMovedEvent, graph, pointer, window, movePoint, 2,
                new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.Other), KeyModifiers.None));
            Flush(window);
            Assert.Equal(1, graph.SelectedHandle);
            Assert.NotEqual(originalCurve, graph.Channel.GetCurve());

            window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.None, null);
            window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.None, null);
            Flush(window);
            Assert.Equal(1, graph.SelectedHandle);
            Assert.False(shell.IsPlaying);

            window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.None, null);
            window.KeyRelease(Key.Right, RawInputModifiers.None, PhysicalKey.None, null);
            Flush(window);
            Assert.Equal(3, shell.CurrentFrame);
            var authoredDuringDrag = new EditorInterpolationViewModel(
                shell.Workspace.Motions.Single(m => m.ObjectId == actor).Motion,
                [KeyframeAddress.Bone("root", 3)]).SelectedChannel.GetCurve();
            Assert.Equal(authoredBefore, authoredDuringDrag);

            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
            window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
            Flush(window);
            Assert.Equal(originalCurve, graph.Channel.GetCurve());

            window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.None, null);
            window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.None, null);
            Flush(window);
            Assert.Equal(2, graph.SelectedHandle);
        }
        finally { Close(window, shell); }
        return true;
    }, Token);

    private static (EditorWindow, EditorShellViewModel, Guid) Editor()
    {
        var model = MorphApplicationTests.Model(new[] { "brow", "eyes", "mouth", "other", "base", "blink" }.Select((name, index) =>
            new PmxMorph { Name = name, EnglishName = "", Type = PmxMorphType.Position, ControlPanel = index == 5 ? (byte)2 : (byte)((index + 1) % 5),
                PositionOffsets = [new(0, Vector3.UnitY)] }).ToArray());
        var shell = new EditorShellViewModel();
        var path = Path.Combine(Path.GetTempPath(), "dock-fixture.pmx");
        var id = shell.Workspace.AddModel(path, EditorProjectWorkspace.CreateModelAsset(model, path, Token), ModelRole.Prop);
        shell.Workspace.CommitMotion(id, new VmdMotion { BoneKeyframes = [new() { BoneName = "root", Frame = 3 }],
            MorphKeyframes = [MorphApplicationTests.Key("eyes", 0, 0), MorphApplicationTests.Key("eyes", 10, 1)] });
        shell.RefreshWorkspace(id);
        var window = new EditorWindow(false) { Width = 1480, Height = 940 };
        window.FindControl<EditorViewportHost>("SceneViewport")!.IsVisible = false;
        window.DataContext = shell; window.Show(); Flush(window);
        return (window, shell, id);
    }

    private static void AssertFitIn(Control container, params Control[] children)
    {
        foreach (var control in children)
        {
            Assert.True(control.IsEffectivelyVisible, control.Name);
            var first = control.TranslatePoint(default, container)!.Value;
            var last = control.TranslatePoint(new(control.Bounds.Width, control.Bounds.Height), container)!.Value;
            Assert.True(first.X >= -1 && first.Y >= -1 && last.X <= container.Bounds.Width + 1 && last.Y <= container.Bounds.Height + 1,
                $"{control.Name}: {first} to {last} within {container.Bounds.Size}");
        }
    }

    private static Point Center(Window window, Control control) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;

    private static void Click(Window window, Control control)
    {
        Assert.True(control.IsEffectivelyEnabled);
        var point = Center(window, control);
        window.MouseDown(point, MouseButton.Left); window.MouseUp(point, MouseButton.Left); Flush(window);
    }

    private static void Flush(Window window) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
    private static void Close(EditorWindow window, EditorShellViewModel shell)
    { window.DataContext = null; window.Close(); shell.Dispose(); Dispatcher.UIThread.RunJobs(); }
    public async ValueTask DisposeAsync() => await Task.Run(session.Dispose).ConfigureAwait(false);
}
