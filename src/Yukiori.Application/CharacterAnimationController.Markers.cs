// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Application;

/// <summary>Experimental. The original motion, the current transition target or the active local bone layer.</summary>
public enum MotionMarkerSource { Original, Target, BoneLayer }

/// <summary>Experimental host marker. Frame is local to its source. Id is unique within that source.</summary>
public readonly record struct MotionMarker(double Frame, string Id, MotionMarkerSource Source = MotionMarkerSource.Original);

public sealed partial class CharacterAnimationController
{
    // The display cache can be invalidated by layer edits without moving the playback cursor.
    private double markerFrame;
    private List<MotionMarker>? motionMarkers;

    /// <summary>Experimental. Replace the single actor's in-memory marker table. Null clears it.</summary>
    /// <remarks>
    /// Supply only the selected markers for each source, for example original footsteps and
    /// bone-layer gestures. Ids are case sensitive. Ties retain input order.
    /// A target skips markers at or before its entry phase and takes ownership at the midpoint.
    /// Bind after configuring the sources. Replacing a transition retires its target markers.
    /// Removing or replacing the bone layer retires its markers, including removal by zero weight.
    /// Changing a positive weight on the same layer keeps them. No configuration change emits markers.
    /// </remarks>
    public void SetMotionMarkers(IEnumerable<MotionMarker>? markers)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (markers is null)
        {
            motionMarkers = null;
            return;
        }

        var copy = markers.ToList();
        var seen = new HashSet<(MotionMarkerSource, string)>();
        foreach (var marker in copy)
        {
            uint end = marker.Source switch
            {
                MotionMarkerSource.Original => baseMotion.Duration,
                MotionMarkerSource.Target when transition is not null => transition.Target.Duration,
                MotionMarkerSource.BoneLayer when boneLayer is { } layer => layer.Layer.DurationFrames,
                _ => throw new ArgumentException("A marker must belong to an active motion source.", nameof(markers))
            };
            if (!double.IsFinite(marker.Frame) || marker.Frame < 0 || marker.Frame > end)
                throw new ArgumentOutOfRangeException(nameof(markers), "Marker frame is outside its motion.");
            if (string.IsNullOrWhiteSpace(marker.Id) || !seen.Add((marker.Source, marker.Id)))
                throw new ArgumentException("Marker ids must be nonempty and unique per source.", nameof(markers));
        }

        // A target enters silently at Phase and only takes ownership at the midpoint.
        // The original is filtered at playback instead: it survives schedule replacement.
        if (transition is { } change)
            copy.RemoveAll(m => m.Source == MotionMarkerSource.Target &&
                (m.Frame <= change.Phase || m.Frame - change.Phase < change.Duration * 0.5));
        motionMarkers = copy.OrderBy(m => m, Comparer<MotionMarker>.Create(CompareMarkers)).ToList();
    }

    /// <summary>Experimental. Advance this actor and return only markers crossed by this successful call.
    /// Read the resulting pose via CurrentSample.</summary>
    /// <remarks>
    /// The interval is (previous frame, frame], starting at zero. Source frames, not solver steps,
    /// determine crossings. A stationary frame emits nothing. SampleAt, reset and ordinary Advance
    /// move the cursor silently. Absolute seeks anchor at the clamped pose, continuous advances
    /// retain the requested frame even past the end. Seek before wrapping. Advance to a command boundary
    /// before changing sources. Frozen transition poses never emit markers.
    /// </remarks>
    public IReadOnlyList<MotionMarker> AdvanceWithMarkers(double frame, double elapsedSeconds,
        bool enableIk = true, bool enableMorphs = true, bool applyImpulses = true)
    {
        double previous = markerFrame;
        Advance(frame, elapsedSeconds, enableIk, enableMorphs, applyImpulses);
        double end = Math.Min(frame, DurationFrames);
        if (end <= previous || motionMarkers is not { Count: > 0 } markers) return [];

        List<MotionMarker>? batch = null;
        for (int i = FirstAfter(previous); i < markers.Count && CompareFrame(end, markers[i]) >= 0; i++)
        {
            var marker = markers[i];
            if (marker.Source == MotionMarkerSource.Original && transition is { } change &&
                (change.UsesTarget(marker.Frame) || change.HeldAt(marker.Frame) is not null)) continue;
            (batch ??= []).Add(marker);
        }
        return batch is null ? Array.Empty<MotionMarker>() : batch.AsReadOnly();

        int FirstAfter(double time)
        {
            int low = 0, high = markers.Count;
            while (low < high)
            {
                int mid = low + (high - low) / 2;
                if (CompareFrame(time, markers[mid]) >= 0) low = mid + 1;
                else high = mid;
            }
            return low;
        }
    }

    // Original and layer frames are already on the actor clock. For target markers compare
    // against the exact splice plus offset, even if their rounded sum lands on another marker.
    private int CompareFrame(double frame, MotionMarker marker)
        => marker.Source == MotionMarkerSource.Target
            ? transition!.CompareBoundary(frame, marker.Frame - transition.Phase)
            : frame.CompareTo(marker.Frame);

    private int CompareMarkers(MotionMarker a, MotionMarker b)
    {
        if (a.Source == b.Source) return a.Frame.CompareTo(b.Frame);
        return a.Source == MotionMarkerSource.Target ? -CompareFrame(b.Frame, a) : CompareFrame(a.Frame, b);
    }
}
