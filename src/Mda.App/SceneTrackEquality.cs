// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Formats;

namespace Mda.App;

/// <summary>
/// Single-owner equality comparisons for authored VMD scene tracks (camera, light, self-shadow).
/// Uses <c>.Equals(...)</c> (never <c>==</c>) on floating-point scalars and vectors so NaN tracks
/// compare consistently with <see cref="float.Equals(float)"/>.
/// </summary>
internal static class SceneTrackEquality
{
    internal static bool CameraTracksEqual(IReadOnlyList<VmdCameraKeyframe> left, IReadOnlyList<VmdCameraKeyframe> right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left.Count != right.Count) return false;
        for (int i = 0; i < left.Count; i++)
        {
            var x = left[i];
            var y = right[i];
            if (x.Frame != y.Frame
                || !x.Distance.Equals(y.Distance)
                || !x.Interest.Equals(y.Interest)
                || !x.Rotation.Equals(y.Rotation)
                || x.ViewAngle != y.ViewAngle
                || x.Perspective != y.Perspective
                || !x.Interpolation.SequenceEqual(y.Interpolation))
                return false;
        }
        return true;
    }

    internal static bool LightTracksEqual(IReadOnlyList<VmdLightKeyframe> left, IReadOnlyList<VmdLightKeyframe> right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left.Count != right.Count) return false;
        for (int i = 0; i < left.Count; i++)
        {
            var x = left[i];
            var y = right[i];
            if (x.Frame != y.Frame
                || !x.Color.Equals(y.Color)
                || !x.Direction.Equals(y.Direction))
                return false;
        }
        return true;
    }

    internal static bool SelfShadowTracksEqual(IReadOnlyList<VmdSelfShadowKeyframe> left, IReadOnlyList<VmdSelfShadowKeyframe> right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left.Count != right.Count) return false;
        for (int i = 0; i < left.Count; i++)
        {
            var x = left[i];
            var y = right[i];
            if (x.Frame != y.Frame
                || x.Mode != y.Mode
                || !x.Distance.Equals(y.Distance))
                return false;
        }
        return true;
    }
}
