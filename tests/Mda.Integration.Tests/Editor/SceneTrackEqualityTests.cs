// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Mda.App;
using Yukiori.Formats;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class SceneTrackEqualityTests
{
    [Fact]
    public void CameraTracksEqual_HandlesEmptyReferenceLengthOrderAndFields()
    {
        var key0 = new VmdCameraKeyframe
        {
            Frame = 0,
            Distance = -45f,
            Interest = new Vector3(1, 2, 3),
            Rotation = new Vector3(0.1f, 0.2f, 0.3f),
            ViewAngle = 30,
            Perspective = true
        };
        var key1 = new VmdCameraKeyframe
        {
            Frame = 10,
            Distance = -20f,
            Interest = new Vector3(4, 5, 6),
            Rotation = new Vector3(-0.1f, 0.4f, 0.5f),
            ViewAngle = 45,
            Perspective = false
        };

        VmdCameraKeyframe[] emptyA = [];
        VmdCameraKeyframe[] emptyB = [];
        Assert.True(SceneTrackEquality.CameraTracksEqual(emptyA, emptyA));
        Assert.True(SceneTrackEquality.CameraTracksEqual(emptyA, emptyB));
        Assert.False(SceneTrackEquality.CameraTracksEqual([key0], [key0, key1]));
        Assert.True(SceneTrackEquality.CameraTracksEqual([key0, key1], [key0, key1]));
        Assert.False(SceneTrackEquality.CameraTracksEqual([key0, key1], [key1, key0]));

        Assert.False(SceneTrackEquality.CameraTracksEqual([key0], [new VmdCameraKeyframe
        {
            Frame = 1, Distance = key0.Distance, Interest = key0.Interest, Rotation = key0.Rotation,
            ViewAngle = key0.ViewAngle, Perspective = key0.Perspective, Interpolation = key0.Interpolation
        }]));
        Assert.False(SceneTrackEquality.CameraTracksEqual([key0], [new VmdCameraKeyframe
        {
            Frame = key0.Frame, Distance = key0.Distance, Interest = key0.Interest, Rotation = key0.Rotation,
            ViewAngle = 35, Perspective = key0.Perspective, Interpolation = key0.Interpolation
        }]));
        Assert.False(SceneTrackEquality.CameraTracksEqual([key0], [new VmdCameraKeyframe
        {
            Frame = key0.Frame, Distance = key0.Distance, Interest = key0.Interest, Rotation = key0.Rotation,
            ViewAngle = key0.ViewAngle, Perspective = !key0.Perspective, Interpolation = key0.Interpolation
        }]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(11)]
    [InlineData(23)]
    public void CameraTracksEqual_DetectsSingleByteInterpolationDifference(int mutatedByteIndex)
    {
        var leftCurve = Enumerable.Repeat((byte)20, 24).ToArray();
        var rightCurve = leftCurve.ToArray();
        rightCurve[mutatedByteIndex] = 21;

        var left = new VmdCameraKeyframe { Frame = 0, Distance = -45f, ViewAngle = 30, Perspective = true, Interpolation = leftCurve };
        var right = new VmdCameraKeyframe { Frame = 0, Distance = -45f, ViewAngle = 30, Perspective = true, Interpolation = rightCurve };

        Assert.False(SceneTrackEquality.CameraTracksEqual([left], [right]));
        Assert.False(EditorSceneInspectorViewModel.CameraTracksEqual([left], [right]));
    }

    [Fact]
    public void TracksEqual_UsesDotEqualsSemantics_ForNanAndSignedZero()
    {
        // float.Equals(NaN, NaN) == true (whereas == returns false); (-0f).Equals(+0f) == true.
        var nanCamA = new VmdCameraKeyframe
        {
            Frame = 5,
            Distance = float.NaN,
            Interest = new Vector3(float.NaN, 1f, -0f),
            Rotation = new Vector3(0f, float.NaN, 2f),
            ViewAngle = 30,
            Perspective = true
        };
        var nanCamB = new VmdCameraKeyframe
        {
            Frame = 5,
            Distance = float.NaN,
            Interest = new Vector3(float.NaN, 1f, +0f),
            Rotation = new Vector3(-0f, float.NaN, 2f),
            ViewAngle = 30,
            Perspective = true
        };
        Assert.True(SceneTrackEquality.CameraTracksEqual([nanCamA], [nanCamB]));
        Assert.True(EditorSceneInspectorViewModel.CameraTracksEqual([nanCamA], [nanCamB]));

        var nanLightA = new VmdLightKeyframe { Frame = 3, Color = new Vector3(float.NaN, -0f, 1f), Direction = new Vector3(0f, float.NaN, -1f) };
        var nanLightB = new VmdLightKeyframe { Frame = 3, Color = new Vector3(float.NaN, +0f, 1f), Direction = new Vector3(-0f, float.NaN, -1f) };
        Assert.True(SceneTrackEquality.LightTracksEqual([nanLightA], [nanLightB]));
        Assert.True(EditorSceneInspectorViewModel.LightTracksEqual([nanLightA], [nanLightB]));

        var nanShadowA = new VmdSelfShadowKeyframe { Frame = 2, Mode = 1, Distance = float.NaN };
        var nanShadowB = new VmdSelfShadowKeyframe { Frame = 2, Mode = 1, Distance = float.NaN };
        Assert.True(SceneTrackEquality.SelfShadowTracksEqual([nanShadowA], [nanShadowB]));
        Assert.True(EditorSceneInspectorViewModel.SelfShadowTracksEqual([nanShadowA], [nanShadowB]));
    }

    [Fact]
    public void LightAndSelfShadowTracksEqual_MatchViewModelForwarding()
    {
        var light0 = new VmdLightKeyframe { Frame = 0, Color = new Vector3(0.6f, 0.6f, 0.6f), Direction = new Vector3(-0.5f, -1f, 0.5f) };
        var light1 = new VmdLightKeyframe { Frame = 12, Color = new Vector3(0.8f, 0.7f, 0.6f), Direction = new Vector3(0.5f, -1f, 0.5f) };

        Assert.True(SceneTrackEquality.LightTracksEqual([light0, light1], [light0, light1]));
        Assert.True(EditorSceneInspectorViewModel.LightTracksEqual([light0, light1], [light0, light1]));
        Assert.False(SceneTrackEquality.LightTracksEqual([light0], [light1]));
        Assert.False(EditorSceneInspectorViewModel.LightTracksEqual([light0], [light1]));
        Assert.False(SceneTrackEquality.LightTracksEqual([light0], [light0, light1]));
        Assert.False(EditorSceneInspectorViewModel.LightTracksEqual([light0], [light0, light1]));

        var shadow0 = new VmdSelfShadowKeyframe { Frame = 0, Mode = 1, Distance = 88.5f };
        var shadow1 = new VmdSelfShadowKeyframe { Frame = 0, Mode = 2, Distance = 88.5f };
        var shadow2 = new VmdSelfShadowKeyframe { Frame = 0, Mode = 1, Distance = 40.0f };

        Assert.True(SceneTrackEquality.SelfShadowTracksEqual([shadow0], [shadow0]));
        Assert.True(EditorSceneInspectorViewModel.SelfShadowTracksEqual([shadow0], [shadow0]));
        Assert.False(SceneTrackEquality.SelfShadowTracksEqual([shadow0], [shadow1]));
        Assert.False(EditorSceneInspectorViewModel.SelfShadowTracksEqual([shadow0], [shadow1]));
        Assert.False(SceneTrackEquality.SelfShadowTracksEqual([shadow0], [shadow2]));
        Assert.False(EditorSceneInspectorViewModel.SelfShadowTracksEqual([shadow0], [shadow2]));
        Assert.False(SceneTrackEquality.SelfShadowTracksEqual([shadow0], [shadow0, shadow1]));
        Assert.False(EditorSceneInspectorViewModel.SelfShadowTracksEqual([shadow0], [shadow0, shadow1]));
    }
}
