// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;

namespace Yukiori.Animation;

/// <summary>Experimental immutable selection of local bone tracks for one override or additive layer.</summary>
/// <remarks>Names match the rig exactly. The selection is copied, and the original clip is unchanged.
/// Empty tracks and missing names leave the base motion intact. Descendants and IK chains may still move.</remarks>
public sealed class BoneMotionLayer
{
    private readonly Dictionary<string, BoneTrack> tracks;
    private readonly Dictionary<BoneTrack, BoneLocalTransform>? references;
    internal SegmentCurveOwnership CurveOwnership { get; }
    internal uint DurationFrames { get; }

    /// <summary>Creates an override layer. At full weight each selected track replaces the base value.</summary>
    public BoneMotionLayer(MotionClip motion, IEnumerable<string> boneMask)
        : this(motion ?? throw new ArgumentNullException(nameof(motion)),
            new HashSet<string>(boneMask ?? throw new ArgumentNullException(nameof(boneMask)), StringComparer.Ordinal)) { }

    /// <summary>Creates an experimental additive layer for the same single layer slot.</summary>
    /// <remarks>Null uses zero translation and identity rotation. Otherwise the reference is the
    /// raw local pose at a finite frame in [0, motion.DurationFrames], including fractional frames.
    /// The layer adds translation differences in parent space and right-multiplies the base rotation
    /// by the weighted local rotation difference. It does not sample morphs, constraints or physics.</remarks>
    public static BoneMotionLayer CreateAdditive(MotionClip motion, IEnumerable<string> boneMask, double? referenceFrame = null)
    {
        ArgumentNullException.ThrowIfNull(motion);
        if (referenceFrame is double frame && (!double.IsFinite(frame) || frame < 0 || frame > motion.DurationFrames))
            throw new ArgumentOutOfRangeException(nameof(referenceFrame));
        return new(motion, boneMask, referenceFrame);
    }

    private BoneMotionLayer(MotionClip motion, IEnumerable<string> boneMask, double? referenceFrame)
        : this(motion, boneMask)
    {
        references = new(tracks.Count);
        foreach (var track in tracks.Values)
        {
            var (translation, rotation) = referenceFrame is double frame
                ? CharacterAnimator.EvaluateTrack(track, frame, CurveOwnership, null, additive: true)
                : (Vector3.Zero, Quaternion.Identity);
            references.Add(track, new(translation, rotation));
        }
    }

    internal BoneLocalTransform? Reference(BoneTrack track) => references?[track];

    // A full-body transition selects the entire clip, including its absence of tracks.
    internal BoneMotionLayer(MotionClip motion) : this(motion, null) { }

    private BoneMotionLayer(MotionClip motion, HashSet<string>? selected)
    {
        CurveOwnership = motion.CurveOwnership;
        DurationFrames = motion.DurationFrames;
        tracks = motion.Tracks.Where(t => t.Keys.Count != 0 && (selected is null || selected.Contains(t.BoneName)))
            .ToDictionary(t => t.BoneName, StringComparer.Ordinal);
    }

    internal BoneTrack? Track(string name) => tracks.GetValueOrDefault(name);
}
