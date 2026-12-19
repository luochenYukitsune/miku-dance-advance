// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Formats;

namespace Yukiori.Application;

/// <summary>Discrete model visibility, independent of bone IK switches. An existing track clamps to
/// its first/last key; no track means visible. Same-frame records use source-order last-wins.</summary>
public sealed class MmdModelVisibilityTrack
{
    private readonly (uint Frame, bool Visible)[] keys;
    public bool HasTrack => keys.Length != 0;
    public MmdModelVisibilityTrack(VmdMotion motion)
    {
        ArgumentNullException.ThrowIfNull(motion);
        keys = motion.IkKeyframes.GroupBy(key => key.Frame).Select(group => group.Last())
            .OrderBy(key => key.Frame).Select(key => (key.Frame, key.Visible)).ToArray();
    }
    public bool Evaluate(double frame)
    {
        ValidateFrame(frame);
        if (keys.Length == 0) return true;
        int low = 0, high = keys.Length;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            if (keys[middle].Frame <= frame) low = middle + 1; else high = middle;
        }
        return keys[Math.Max(0, low - 1)].Visible;
    }

    /// <summary>Stateless single-owner visibility evaluation matching <see cref="Evaluate(double)"/>:
    /// clamps to the first key before the earliest record, holds the preceding key thereafter,
    /// returns visible when the track is empty, and uses source-order last-wins on duplicate frames.</summary>
    public static bool Evaluate(VmdMotion motion, double frame)
    {
        ArgumentNullException.ThrowIfNull(motion);
        ValidateFrame(frame);
        var source = motion.IkKeyframes;
        if (source.Count == 0) return true;
        uint earliestFrame = uint.MaxValue;
        bool earliestVisible = true;
        uint bestFrame = 0;
        bool bestVisible = true;
        bool hasLe = false;
        for (int i = 0; i < source.Count; i++)
        {
            var key = source[i];
            if (key.Frame <= earliestFrame)
            {
                earliestFrame = key.Frame;
                earliestVisible = key.Visible;
            }
            if (key.Frame <= frame && (!hasLe || key.Frame >= bestFrame))
            {
                bestFrame = key.Frame;
                bestVisible = key.Visible;
                hasLe = true;
            }
        }
        return hasLe ? bestVisible : earliestVisible;
    }

    private static void ValidateFrame(double frame)
    {
        if (!double.IsFinite(frame) || frame < 0 || frame > uint.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(frame));
    }
}
