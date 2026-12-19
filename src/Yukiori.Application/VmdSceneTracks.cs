// Camera algorithm adapted from Saba VMDCameraAnimation.cpp @ 29b8efa8b31c8e746f9a88020fb0ad9dcdcf3332.
// Copyright (c) 2016-2019 benikabocha; MIT. Full license: third_party/saba/LICENCE.txt.
// -----------------------------------------------------------------------------
// Local MDA/Yukiori original additions and adaptations:
// Copyright (c) 2026 luochen Yukitsune. SPDX-License-Identifier: MPL-2.0
// (Subject to the retained upstream license and copyright terms above.)
using System.Numerics;
using Yukiori.Animation;
using Yukiori.Formats;

namespace Yukiori.Application;

/// <summary>Raw VMD shadow distance; renderer adapters own the file-to-world distance conversion.</summary>
public readonly record struct VmdSelfShadowPose(byte Mode, float Distance);

/// <summary>Immutable, GPU-independent scene tracks. Missing tracks return null rather than overwrite saved scene state.</summary>
public sealed class VmdSceneTracks
{
    readonly RuntimeSceneTrackSampler sampler;
    public uint DurationFrames => sampler.DurationFrames;

    public VmdSceneTracks(VmdMotion motion)
    {
        sampler = new RuntimeSceneTrackSampler(motion);
    }

    public PmmCameraPose? CameraAt(double frame)
        => sampler.CameraAt(frame) is { } pose
            ? new PmmCameraPose(pose.LookAt, pose.Angle, pose.Distance, pose.Fov, pose.Perspective,
                pose.ParentModelIndex, pose.ParentBoneIndex, pose.IgnoreParentRotation, pose.ViewOffset)
            : null;

    public PmmLightPose? LightAt(double frame)
        => sampler.LightAt(frame) is { } light ? new PmmLightPose(light.Color, light.Direction) : null;

    /// <summary>Step/hold policy for the uninterpolated shadow track; exact MMD distance-transition parity remains an oracle check.</summary>
    public VmdSelfShadowPose? SelfShadowAt(double frame)
        => sampler.SelfShadowAt(frame) is { } shadow ? new VmdSelfShadowPose(shadow.Mode, shadow.Distance) : null;
}

internal static class SceneTrackRecords
{
    internal static void Validate(VmdMotion motion) => RuntimeSceneTrackSampler.ValidateMotion(motion);

    internal static IEnumerable<object> Keys(VmdMotion motion) => motion.CameraKeyframes.Cast<object>()
        .Concat(motion.LightKeyframes).Concat(motion.SelfShadowKeyframes);

    internal static object Copy(object key, uint frame) => key switch
    {
        VmdCameraKeyframe k => VmdMotionSnapshot.Copy(k, frame),
        VmdLightKeyframe k => VmdMotionSnapshot.Copy(k, frame),
        VmdSelfShadowKeyframe k => VmdMotionSnapshot.Copy(k, frame),
        _ => throw new ArgumentException("Unknown scene track record.", nameof(key))
    };

    internal static VmdMotion WithKeys(VmdMotion original, IEnumerable<object> records)
    {
        object[] keys = records.ToArray();
        return new VmdMotion
        {
            ModelName = original.ModelName, OriginalModelName = original.OriginalModelName,
            BoneKeyframes = original.BoneKeyframes, MorphKeyframes = original.MorphKeyframes, IkKeyframes = original.IkKeyframes,
            CameraKeyframes = Array.AsReadOnly(keys.OfType<VmdCameraKeyframe>().ToArray()),
            LightKeyframes = Array.AsReadOnly(keys.OfType<VmdLightKeyframe>().ToArray()),
            SelfShadowKeyframes = Array.AsReadOnly(keys.OfType<VmdSelfShadowKeyframe>().ToArray()), Diagnostics = original.Diagnostics
        };
    }

    internal static VmdMotion Snapshot(VmdMotion source) => VmdMotionSnapshot.Clone(source);
}
