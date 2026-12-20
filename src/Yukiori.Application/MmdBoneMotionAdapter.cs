// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Animation;
using Yukiori.Formats;

namespace Yukiori.Application;

/// <summary>MMD import policy, kept separate from the format-neutral animation evaluator.</summary>
public static class MmdBoneMotionAdapter
{
    public static MotionClip Convert(VmdMotion motion)
    {
        ArgumentNullException.ThrowIfNull(motion);
        BoneTrack Track(IGrouping<string,VmdBoneKeyframe> group)
        {
            // Original import overwrites an existing frame in file order. Every bone starts at rest on frame zero.
            var keys=new Dictionary<uint,BoneKeyframe> { [0]=new(0,Vector3.Zero,Quaternion.Identity,BoneCurves.Linear) };
            foreach(var key in group)
            {
                keys[key.Frame]=new(key.Frame,key.Translation,key.Rotation,DecodeBoneCurves(key.Interpolation));
            }
            return new(group.Key,keys.Values);
        }
        return new(motion.BoneKeyframes.GroupBy(k=>k.BoneName,StringComparer.Ordinal).Select(Track),SegmentCurveOwnership.Next);
    }

    // VmdBoneKeyframe snapshots the table on assignment. Keep the shared default read-only.
    internal static IReadOnlyList<byte> LinearInterpolation { get; } = Array.AsReadOnly(EncodeBoneCurves(
        [20, 20, 107, 107, 20, 20, 107, 107, 20, 20, 107, 107, 20, 20, 107, 107]));

    // Pack four validated (x1, y1, x2, y2) channels in X, Y, Z, rotation order.
    internal static byte[] EncodeBoneCurves(IReadOnlyList<byte> controls)
    {
        var table = new byte[64];
        for (int channel = 0; channel < 4; channel++)
            for (int coordinate = 0; coordinate < 4; coordinate++)
                table[4 * coordinate + channel] = controls[4 * channel + coordinate];

        // Each redundant slice starts one channel later and ends in zero padding.
        for (int slice = 1; slice < 4; slice++)
            table.AsSpan(slice, 16 - slice).CopyTo(table.AsSpan(16 * slice));
        return table;
    }

    // Public VMD 64-byte bone interpolation layout: four 16-byte slices where slice c (0=X, 1=Y, 2=Z, 3=Rotation)
    // begins on channel c, placing its cubic Bezier controls (x1, y1, x2, y2) at offsets 16*c + {0, 4, 8, 12} in [0, 127].
    private static BoneCurves DecodeBoneCurves(IReadOnlyList<byte> interpolation)
    {
        const float ControlScale = 127f;
        BezierCurve ReadChannel(int channel)
        {
            int sliceStart = channel * 16;
            return new(
                interpolation[sliceStart] / ControlScale,
                interpolation[sliceStart + 4] / ControlScale,
                interpolation[sliceStart + 8] / ControlScale,
                interpolation[sliceStart + 12] / ControlScale);
        }
        return new(ReadChannel(0), ReadChannel(1), ReadChannel(2), ReadChannel(3));
    }
}
