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

internal sealed class CharacterMarkerTracker
{
    private readonly CharacterMotionMixer mixer;

    // The display cache can be invalidated by layer edits without moving the playback cursor.
    private double markerFrame;
    private List<MotionMarker>? motionMarkers;

    public CharacterMarkerTracker(CharacterMotionMixer mixer)
    {
        this.mixer = mixer;
    }

    public double CursorFrame => markerFrame;

    public void SetCursor(double frame)
    {
        markerFrame = frame;
    }

    public void RetireSource(MotionMarkerSource source)
    {
        motionMarkers?.RemoveAll(m => m.Source == source);
    }

    public void Clear()
    {
        motionMarkers = null;
    }

    public void SetMarkers(IEnumerable<MotionMarker>? markers)
    {
        if (markers is null)
        {
            motionMarkers = null;
            return;
        }

        var copy = markers.ToList();
        var seen = new HashSet<(MotionMarkerSource, string)>();
        foreach (var marker in copy)
        {
            if (!mixer.TryGetMarkerSourceDuration(marker.Source, out uint end))
            {
                throw new ArgumentException("A marker must belong to an active motion source.", nameof(markers));
            }

            if (!double.IsFinite(marker.Frame) || marker.Frame < 0 || marker.Frame > end)
            {
                throw new ArgumentOutOfRangeException(nameof(markers), "Marker frame is outside its motion.");
            }

            if (string.IsNullOrWhiteSpace(marker.Id) || !seen.Add((marker.Source, marker.Id)))
            {
                throw new ArgumentException("Marker ids must be nonempty and unique per source.", nameof(markers));
            }
        }

        // A target enters silently at Phase and only takes ownership at the midpoint.
        // The original is filtered at playback instead: it survives schedule replacement.
        copy.RemoveAll(m => m.Source == MotionMarkerSource.Target && mixer.ShouldSkipTargetMarker(m.Frame));
        motionMarkers = copy.OrderBy(m => m, Comparer<MotionMarker>.Create(CompareMarkers)).ToList();
    }

    public IReadOnlyList<MotionMarker> CollectCrossed(double previous, double end)
    {
        if (end <= previous || motionMarkers is not { Count: > 0 } markers)
        {
            return Array.Empty<MotionMarker>();
        }

        List<MotionMarker>? batch = null;
        for (int i = FirstAfter(markers, previous); i < markers.Count && CompareFrame(end, markers[i]) >= 0; i++)
        {
            var marker = markers[i];
            if (marker.Source == MotionMarkerSource.Original && mixer.IsOriginalMarkerSuppressed(marker.Frame))
            {
                continue;
            }

            (batch ??= []).Add(marker);
        }

        return batch is null ? Array.Empty<MotionMarker>() : batch.AsReadOnly();
    }

    private int FirstAfter(List<MotionMarker> markers, double time)
    {
        int low = 0;
        int high = markers.Count;
        while (low < high)
        {
            int mid = low + (high - low) / 2;
            if (CompareFrame(time, markers[mid]) >= 0)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        return low;
    }

    // Original and layer frames are already on the actor clock. For target markers compare
    // against the exact splice plus offset, even if their rounded sum lands on another marker.
    private int CompareFrame(double frame, MotionMarker marker)
        => marker.Source == MotionMarkerSource.Target
            ? mixer.CompareTargetMarkerBoundary(frame, marker.Frame)
            : frame.CompareTo(marker.Frame);

    private int CompareMarkers(MotionMarker a, MotionMarker b)
    {
        if (a.Source == b.Source)
        {
            return a.Frame.CompareTo(b.Frame);
        }

        return a.Source == MotionMarkerSource.Target ? -CompareFrame(b.Frame, a) : CompareFrame(a.Frame, b);
    }
}
