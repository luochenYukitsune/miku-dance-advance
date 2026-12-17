// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Mda.App;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.ViewOutput;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class EditorMainLightViewportTests
{
    private static readonly SceneCamera Camera = SceneCamera.Default;
    private static readonly PreviewFrame Frame = new(800, 600, 0,
        new(new(SceneSnapshot.CreateEmpty(Camera), [])), null, null, null);
    private static Vector2 Source(PreviewFrame frame) =>
        frame.Scene.EditorOverlay!.Lines.First(line => line.Shape == ViewportOverlayShape.Circle).Start * new Vector2(800, 600);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GrabBodyOrArrowPreviewsAndRegistersOnlyTheReleasedPose(bool grabArrow)
    {
        var model = new EditorSceneInspectorViewModel { CurrentFrame = 17 };
        var original = model.LightPose;
        VmdMotion? registered = null;
        model.CommitSceneMotion = motion => registered = motion;
        var controller = new EditorMainLightViewport(model, () => true, () => { });
        var image = controller.Decorate(Frame, Camera);
        var source = Source(image);
        var tip = image.Scene.EditorOverlay!.Lines[0].End * new Vector2(Frame.Width, Frame.Height);
        var grab = grabArrow ? Vector2.Lerp(source, tip, .55f) : source;
        Assert.False(controller.TryBegin(grab, Camera, 800, 600));
        controller.FramePresented(image);
        Assert.True(controller.TryBegin(grab, Camera, 800, 600));
        controller.Move(grab + new Vector2(20, -12));
        var preview = controller.Decorate(Frame, Camera).Light!.Value;
        Assert.NotEqual(original.Direction, preview.Direction);
        Assert.Equal(original, model.LightPose);
        Assert.False(model.HasLightDraft);

        controller.End(grab + new Vector2(60, 18));
        Assert.False(controller.IsDragging);
        Assert.True(model.HasLightDraft);
        Assert.Null(registered);
        Assert.NotEqual(preview.Direction, model.LightPose.Direction);
        Assert.Equal(original.Color, model.LightPose.Color);
        Assert.InRange(MathF.Abs(original.Direction.Length() - model.LightPose.Direction.Length()), 0, .00001f);
        await model.RegisterLightKeyframeAsync();
        var key = Assert.Single(registered!.LightKeyframes);
        Assert.Equal(17u, key.Frame);
        Assert.Equal(model.LightPose.Direction, key.Direction);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CameraPanOrbitAndZoomProjectTheSameWorldLight(bool perspective)
    {
        var model = new EditorSceneInspectorViewModel();
        var controller = new EditorMainLightViewport(model, () => true, () => { });
        var pose = model.LightPose;
        var frame = Frame with { Light = pose };
        var panned = new Vector3(7, 3, 0);
        var cameras = new[] {
            Camera,
            Camera with { Eye = Camera.Eye + panned, Target = Camera.Target + panned },
            Camera with { Eye = new(15, 20, -18), OrthographicHeight = 15 }
        };
        var worldSource = EditorLightPlacement.DefaultCamera.LookAt - Vector3.Normalize(pose.Direction) * 6f;
        foreach (var view in cameras)
        {
            var camera = view with { VerticalFovDegrees = perspective ? 45f : null, LeftHanded = perspective };
            var image = controller.Decorate(frame, camera);
            Assert.True(LightViewportInteraction.TryProject(worldSource, camera, frame.Width, frame.Height, out var expected));
            Assert.InRange(Vector2.Distance(Source(image), expected), 0, .001f);
            Assert.Equal(pose, image.Light);
            controller.FramePresented(image);
            Assert.True(controller.TryBegin(expected, camera, frame.Width, frame.Height));
            controller.End(expected);
        }
        Assert.Equal(pose, model.LightPose);
        Assert.False(model.HasLightDraft);
    }

    [Fact]
    public void OrthographicDragKeepsTheOriginalAngularResponse()
    {
        var center = EditorLightPlacement.DefaultCamera.LookAt;
        var camera = new SceneCamera(center - Vector3.UnitZ * 10, center, Vector3.UnitY, 20, .1f, 100, LeftHanded: true);
        var (controller, model, source) = Grab(camera, new(-1, 0, .1f));
        var original = model.LightPose.Direction;
        controller.Move(source + new Vector2(18, -9));
        var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -.1f) * Quaternion.CreateFromAxisAngle(Vector3.UnitX, .05f);
        Assert.InRange(Vector3.Distance(Vector3.Transform(original, rotation), controller.PreviewDirection!.Value), 0, 1e-5f);
        controller.End(source);
        Assert.Equal(original, model.LightPose.Direction);
        Assert.False(model.HasLightDraft);
    }

    [Theory]
    [InlineData(10f, .1f, true)]
    [InlineData(10f, .1f, false)]
    [InlineData(10f, 1.5f, true)]
    [InlineData(3f, -1f, true)]
    public void PerspectiveDragTracksTheCursorOnEitherSideAndReturnsExactlyToTheGrab(float eyeDistance, float lightZ, bool leftHanded)
    {
        var eye = EditorLightPlacement.DefaultCamera.LookAt - Vector3.UnitZ * eyeDistance;
        var camera = new SceneCamera(eye, eye + Vector3.UnitZ, Vector3.UnitY, 20, .1f, 100, 90, leftHanded);
        var (controller, model, source) = Grab(camera, new(-1, 0, lightZ));
        var original = model.LightPose.Direction;
        foreach (var delta in new[] { new Vector2(10, -4), new Vector2(-10, 4) })
        {
            controller.Move(source + delta);
            var preview = controller.Decorate(Frame, camera);
            Assert.InRange(Vector2.Distance(source + delta, Source(preview)), 0, .002f);
            Assert.InRange(MathF.Abs(preview.Light!.Value.Direction.Length() - original.Length()), 0, 1e-5f);
        }
        controller.End(source);
        Assert.Equal(original, model.LightPose.Direction);
        Assert.False(model.HasLightDraft);
    }

    [Theory]
    [InlineData(.1f, 625f)] // Tangent to the six-unit sphere.
    [InlineData(8f, 612.132f)] // The grabbed sheet reaches the near plane before the silhouette.
    public void PerspectiveDragStopsAtTheProjectedBoundaryAndCanBePulledBack(float near, float boundaryX)
    {
        var center = EditorLightPlacement.DefaultCamera.LookAt;
        var camera = new SceneCamera(center - Vector3.UnitZ * 10, center, Vector3.UnitY, 20, near, 100, 90, true);
        var (controller, _, source) = Grab(camera, new(-1, 0, .1f));
        controller.Move(source + new Vector2(200, 0));
        Assert.InRange(MathF.Abs(Source(controller.Decorate(Frame, camera)).X - boundaryX), 0, .01f);
        controller.Move(source - new Vector2(5, 0));
        Assert.InRange(MathF.Abs(Source(controller.Decorate(Frame, camera)).X - (source.X - 5)), 0, .002f);
    }

    private static (EditorMainLightViewport Controller, EditorSceneInspectorViewModel Model, Vector2 Source)
        Grab(SceneCamera camera, Vector3 direction)
    {
        var model = new EditorSceneInspectorViewModel();
        model.SetBasePoses(EditorLightPlacement.DefaultCamera, new(Vector3.One, direction));
        var controller = new EditorMainLightViewport(model, () => true, () => { });
        var frame = controller.Decorate(Frame, camera);
        controller.FramePresented(frame);
        var source = Source(frame);
        Assert.True(controller.TryBegin(source, camera, Frame.Width, Frame.Height));
        return (controller, model, source);
    }

    [Fact]
    public void MovingCameraDuringDragDiscardsPreviewAndInvalidatesPicking()
    {
        var model = new EditorSceneInspectorViewModel();
        var original = model.LightPose;
        var controller = new EditorMainLightViewport(model, () => true, () => { });
        var frame = Frame with { Light = original };
        var image = controller.Decorate(frame, Camera);
        var source = Source(image);
        controller.FramePresented(image);
        Assert.True(controller.TryBegin(source, Camera, Frame.Width, Frame.Height));
        controller.Move(source + new Vector2(24, 15));
        Assert.NotEqual(original.Direction, controller.PreviewDirection);

        var away = Camera with { Target = Camera.Eye + Camera.Eye - Camera.Target };
        var moved = controller.Decorate(frame, away);
        Assert.False(controller.IsDragging);
        Assert.Null(moved.Scene.EditorOverlay);
        Assert.Equal(original, moved.Light);
        controller.FramePresented(moved);
        Assert.False(controller.TryBegin(source, away, Frame.Width, Frame.Height));
        controller.End(source);
        Assert.False(model.HasLightDraft);
    }

    [Fact]
    public void EscapeRestoresExistingDraftAndFrameChangesRejectStaleRelease()
    {
        var model = new EditorSceneInspectorViewModel();
        model.AimLight("left");
        var original = model.LightPose;
        var controller = new EditorMainLightViewport(model, () => true, () => { });
        var frame = controller.Decorate(Frame with { Light = original }, Camera);
        var source = Source(frame);
        controller.FramePresented(frame);
        Assert.True(controller.TryBegin(source, Camera, 800, 600));
        controller.Move(source + new Vector2(23, -42));
        controller.Cancel();
        Assert.True(model.HasLightDraft);
        Assert.Equal(original, model.LightPose);
        Assert.True(controller.TryBegin(source, Camera, 800, 600));
        model.CurrentFrame++;
        var newPose = model.LightPose;
        controller.End(source + new Vector2(56, 12));
        Assert.Equal(newPose, model.LightPose);
        Assert.False(model.HasLightDraft);
        Assert.False(controller.TryBegin(source, Camera, 800, 600));
    }

    [Fact]
    public void EmptySpaceAndObsoleteGeometryLeaveOtherViewportToolsAvailable()
    {
        var model = new EditorSceneInspectorViewModel();
        var controller = new EditorMainLightViewport(model, () => true, () => { });
        var frame = controller.Decorate(Frame, Camera);
        controller.FramePresented(frame);
        var source = Source(frame);
        Assert.False(controller.TryBegin(new(0, 0), Camera, 800, 600));
        Assert.False(controller.TryBegin(source, Camera, 1600, 1200));
        Assert.False(controller.TryBegin(source, Camera with { Eye = Camera.Eye + Vector3.UnitX }, 800, 600));
        Assert.True(controller.TryBegin(source, Camera, 800, 600));
        controller.End(source);
        Assert.False(model.HasLightDraft);
        controller.ClearPresentation();
        controller.FramePresented(frame);
        Assert.False(controller.TryBegin(source, Camera, 800, 600));
    }
}
