// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Formats;

namespace Yukiori.Application;

/// <summary>Single source of truth for detached deep-copy snapshots of VMD tracks and keyframes.</summary>
internal static class VmdMotionSnapshot
{
    internal static VmdBoneKeyframe Copy(VmdBoneKeyframe key, uint frame) => new()
    {
        BoneName = key.BoneName,
        OriginalName = key.OriginalName,
        Frame = frame,
        Translation = key.Translation,
        Rotation = key.Rotation,
        Interpolation = key.Interpolation
    };

    internal static VmdMorphKeyframe Copy(VmdMorphKeyframe key, uint frame) => new()
    {
        MorphName = key.MorphName,
        OriginalName = key.OriginalName,
        Frame = frame,
        Weight = key.Weight
    };

    internal static VmdIkKeyframe Copy(VmdIkKeyframe key, uint frame) => new()
    {
        Frame = frame,
        Visible = key.Visible,
        Switches = key.Switches
    };

    internal static VmdCameraKeyframe Copy(VmdCameraKeyframe key, uint frame) => new()
    {
        Frame = frame,
        Distance = key.Distance,
        Interest = key.Interest,
        Rotation = key.Rotation,
        Interpolation = key.Interpolation,
        ViewAngle = key.ViewAngle,
        Perspective = key.Perspective
    };

    internal static VmdLightKeyframe Copy(VmdLightKeyframe key, uint frame) => new()
    {
        Frame = frame,
        Color = key.Color,
        Direction = key.Direction
    };

    internal static VmdSelfShadowKeyframe Copy(VmdSelfShadowKeyframe key, uint frame) => new()
    {
        Frame = frame,
        Mode = key.Mode,
        Distance = key.Distance
    };

    internal static VmdMotion Clone(VmdMotion motion)
    {
        ArgumentNullException.ThrowIfNull(motion);
        return new()
        {
            ModelName = motion.ModelName,
            OriginalModelName = motion.OriginalModelName,
            BoneKeyframes = Array.AsReadOnly(motion.BoneKeyframes.Select(k => Copy(k, k.Frame)).ToArray()),
            MorphKeyframes = Array.AsReadOnly(motion.MorphKeyframes.Select(k => Copy(k, k.Frame)).ToArray()),
            IkKeyframes = Array.AsReadOnly(motion.IkKeyframes.Select(k => Copy(k, k.Frame)).ToArray()),
            CameraKeyframes = Array.AsReadOnly(motion.CameraKeyframes.Select(k => Copy(k, k.Frame)).ToArray()),
            LightKeyframes = Array.AsReadOnly(motion.LightKeyframes.Select(k => Copy(k, k.Frame)).ToArray()),
            SelfShadowKeyframes = Array.AsReadOnly(motion.SelfShadowKeyframes.Select(k => Copy(k, k.Frame)).ToArray()),
            Diagnostics = Array.AsReadOnly(motion.Diagnostics.ToArray())
        };
    }
}
