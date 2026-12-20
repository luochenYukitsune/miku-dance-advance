// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

// Camera interpolation algorithm in RuntimeSceneTrackSampler is adapted from Saba
// VMDCameraAnimation.cpp @ 29b8efa8b31c8e746f9a88020fb0ad9dcdcf3332.
// Copyright (c) 2016-2019 benikabocha; MIT. Full license: third_party/saba/LICENCE.txt.

using System.Numerics;
using Yukiori.Animation;
using Yukiori.Core;
using Yukiori.Formats;

namespace Yukiori.Application;

/// <summary>A resolved camera target. PMM ordinals retain provenance; BoneIndex is matched by native name in PMX.</summary>
public sealed record ScenePmmCameraParent(Guid ObjectId, int BoneIndex, int PmmModelIndex, int PmmBoneIndex);

/// <summary>Neutral runtime camera channel sample decoupled from timeline-layer PMM pose wrappers.</summary>
internal readonly record struct RuntimeCameraPoseData(
    Vector3 LookAt,
    Vector3 Angle,
    float Distance,
    float Fov,
    bool Perspective,
    int ParentModelIndex = -1,
    int ParentBoneIndex = 0,
    bool IgnoreParentRotation = false,
    Vector2 ViewOffset = default)
{
    // Inverse of native Ry * Rx * Rz, using row vectors.
    private Matrix4x4 Rotation => Matrix4x4.CreateRotationZ(-Angle.Z)
        * Matrix4x4.CreateRotationX(-Angle.X) * Matrix4x4.CreateRotationY(-Angle.Y);

    internal float CameraDepth => ParentModelIndex >= 0 ? LookAt.Z : Distance;

    internal Vector3 KeyframeLookAt => ParentModelIndex >= 0 ? LookAt
        : LookAt + Vector3.TransformNormal(new Vector3(ViewOffset, 0), Rotation);

    internal SceneCamera CreateCamera(Matrix4x4? parent)
    {
        var rotation = Rotation;
        var eye = ParentModelIndex >= 0
            ? Vector3.TransformNormal(LookAt, rotation)
            : LookAt + Vector3.TransformNormal(new Vector3(ViewOffset, Distance), rotation);
        var forward = Vector3.TransformNormal(Vector3.UnitZ, rotation);
        var up = Vector3.TransformNormal(Vector3.UnitY, rotation);
        if (parent is { } matrix)
        {
            if (IgnoreParentRotation) eye += matrix.Translation;
            else
            {
                eye = Vector3.Transform(eye, matrix);
                forward = Vector3.TransformNormal(forward, matrix);
                up = Vector3.TransformNormal(up, matrix);
            }
        }
        float distance = MathF.Max(.01f, MathF.Abs(CameraDepth));
        return new(eye, eye + forward, up, 2 * distance * MathF.Tan(Fov * MathF.PI / 360),
            .1f, 10000, Perspective ? Fov : null, LeftHanded: true);
    }
}

/// <summary>Neutral runtime light channel sample decoupled from timeline-layer PMM pose wrappers.</summary>
internal readonly record struct RuntimeLightPoseData(Vector3 Color, Vector3 Direction);

/// <summary>Neutral runtime self-shadow channel sample decoupled from timeline-layer VMD pose wrappers.</summary>
internal readonly record struct RuntimeSelfShadowPoseData(byte Mode, float Distance);

/// <summary>Neutral runtime factory contract implemented by authored control-track containers
/// so Runtime can sample per-frame control data without depending on Timeline or Editing.</summary>
internal interface IRuntimeSceneControlTrackProvider
{
    IRuntimeSceneControlTrackSession CreateRuntimeControlSession();
}

/// <summary>Session-scoped neutral runtime view over authored per-frame control tracks
/// (outside-parent intervals, disabled physics bones, gravity curve/noise, and camera parent provenance).</summary>
internal interface IRuntimeSceneControlTrackSession
{
    uint DurationFrames { get; }
    IReadOnlyList<int> BoundaryFrames { get; }
    int ParentIntervalCount { get; }
    bool HasOutsideParentTrack(Guid objectId);
    void ValidateActors(IReadOnlyDictionary<Guid, PmxModel> models);
    int ParentIntervalIndexAt(double frame);
    SceneOutsideParentBinding[] OutsideParentsArrayAtInterval(int intervalIndex);
    IReadOnlyList<ScenePmmGroundOutsideParent> GroundOutsideParentsAtInterval(int intervalIndex);
    ScenePmmGroundOutsideParent[] GroundParentsForActorAtInterval(Guid objectId, int intervalIndex);
    IReadOnlyDictionary<int, OutsideParentTrackWindow>? TrackWindowsForActorAtInterval(Guid objectId, int intervalIndex);
    int DisabledIntervalIndexAt(double frame);
    IReadOnlySet<int>? DisabledBoneSetForActorAtInterval(Guid objectId, int intervalIndex);
    Vector3 ResetGravity(double frame);
    Vector3 AdvanceGravity(double frame, double deltaSeconds);
    Vector3 HoldGravity(double frame);
    RuntimeCameraPoseData CameraDataAt(double frame);
    ScenePmmCameraParent? CameraParentAt(double frame);
    ScenePmmCameraParent? ResolveCameraParent(int parentModelIndex, int parentBoneIndex);
}

/// <summary>Single-owner runtime evaluator for VMD scene tracks (camera, light, self-shadow).
/// Timeline's <c>VmdSceneTracks</c> wraps this evaluator without duplicating validation or Bezier math.</summary>
internal sealed class RuntimeSceneTrackSampler
{
    private readonly VmdCameraKeyframe[] cameras;
    private readonly VmdLightKeyframe[] lights;
    private readonly VmdSelfShadowKeyframe[] shadows;

    public uint DurationFrames { get; }

    public RuntimeSceneTrackSampler(VmdMotion motion)
    {
        ArgumentNullException.ThrowIfNull(motion);
        ValidateMotion(motion);
        cameras = Sorted(motion.CameraKeyframes, k => k.Frame);
        lights = Sorted(motion.LightKeyframes, k => k.Frame);
        shadows = Sorted(motion.SelfShadowKeyframes, k => k.Frame);
        DurationFrames = cameras.Select(k => k.Frame)
            .Concat(lights.Select(k => k.Frame))
            .Concat(shadows.Select(k => k.Frame))
            .DefaultIfEmpty(0u)
            .Max();
    }

    internal static void ValidateMotion(VmdMotion motion)
    {
        ArgumentNullException.ThrowIfNull(motion);
        if (motion.CameraKeyframes is null || motion.LightKeyframes is null || motion.SelfShadowKeyframes is null)
            throw new ArgumentException("Scene track lists cannot be null.", nameof(motion));
        static bool Finite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
        foreach (var k in motion.CameraKeyframes)
            if (k is null || !float.IsFinite(k.Distance) || !Finite(k.Interest) || !Finite(k.Rotation)
                || k.Interpolation.Count != 24 || k.Interpolation.Any(b => b > 127))
                throw new ArgumentException("Camera keys require finite values and 24 curve bytes in [0,127].", nameof(motion));
        foreach (var k in motion.LightKeyframes)
            if (k is null || !Finite(k.Color) || !Finite(k.Direction))
                throw new ArgumentException("Light keys require finite color and direction values.", nameof(motion));
        foreach (var k in motion.SelfShadowKeyframes)
            if (k is null || k.Mode > 2 || !float.IsFinite(k.Distance))
                throw new ArgumentException("Shadow keys require finite distance and mode 0, 1 or 2.", nameof(motion));
    }

    internal static RuntimeSceneTrackSampler? Prepare(SceneMotionAsset? asset, double frame)
    {
        if (asset is null) return null;
        if (asset.Motion.CameraKeyframes.Count == 0 && asset.Motion.LightKeyframes.Count == 0 && asset.Motion.SelfShadowKeyframes.Count == 0)
            throw new NotSupportedException("A scene VMD must contain camera, light or self-shadow keyframes; character-only VMD belongs to an actor.");
        var sampler = new RuntimeSceneTrackSampler(asset.Motion);
        _ = sampler.CameraAt(frame);
        _ = sampler.LightAt(frame);
        _ = sampler.SelfShadowAt(frame);
        return sampler;
    }

    private static T[] Sorted<T>(IEnumerable<T> keys, Func<T, uint> frame)
        => keys.GroupBy(frame).Select(g => g.Last()).OrderBy(frame).ToArray();

    public RuntimeCameraPoseData? CameraAt(double frame)
    {
        var indices = Segment(cameras, k => k.Frame, frame);
        if (indices is not { } s) return null;
        var a = cameras[s.A];
        var b = cameras[s.B];
        double t = b.Frame - a.Frame <= 1 ? 0 : s.T;
        float Curve(int channel)
        {
            int i = channel * 4;
            var c = b.Interpolation;
            // VMD order is x1,x2,y1,y2, unlike PMM's x1,y1,x2,y2.
            return (float)new BezierCurve(c[i] / 127f, c[i + 2] / 127f, c[i + 1] / 127f, c[i + 3] / 127f).Evaluate(t);
        }
        static float L(float x, float y, float t) => x * (1 - t) + y * t;
        return new RuntimeCameraPoseData(
            new(L(a.Interest.X, b.Interest.X, Curve(0)), L(a.Interest.Y, b.Interest.Y, Curve(1)), L(a.Interest.Z, b.Interest.Z, Curve(2))),
            Vector3.Lerp(a.Rotation, b.Rotation, Curve(3)),
            L(a.Distance, b.Distance, Curve(4)),
            L(a.ViewAngle, b.ViewAngle, Curve(5)),
            a.Perspective);
    }

    public RuntimeLightPoseData? LightAt(double frame)
    {
        var indices = Segment(lights, k => k.Frame, frame);
        if (indices is not { } s) return null;
        var a = lights[s.A];
        var b = lights[s.B];
        return new RuntimeLightPoseData(Vector3.Lerp(a.Color, b.Color, (float)s.T), Vector3.Lerp(a.Direction, b.Direction, (float)s.T));
    }

    public RuntimeSelfShadowPoseData? SelfShadowAt(double frame)
    {
        var indices = Segment(shadows, k => k.Frame, frame);
        if (indices is not { } s) return null;
        var a = shadows[s.A];
        return new RuntimeSelfShadowPoseData(a.Mode, a.Distance);
    }

    private static (int A, int B, double T)? Segment<T>(T[] keys, Func<T, uint> keyFrame, double frame)
    {
        if (!double.IsFinite(frame) || frame < 0) throw new ArgumentOutOfRangeException(nameof(frame));
        if (keys.Length == 0) return null;
        if (frame <= keyFrame(keys[0])) return (0, 0, 0);
        int low = 0, high = keys.Length;
        while (low < high)
        {
            int mid = low + (high - low) / 2;
            if (keyFrame(keys[mid]) <= frame) low = mid + 1; else high = mid;
        }
        if (low == keys.Length) return (low - 1, low - 1, 0);
        uint a = keyFrame(keys[low - 1]), b = keyFrame(keys[low]);
        return (low - 1, low, (frame - a) / (b - a));
    }
}
