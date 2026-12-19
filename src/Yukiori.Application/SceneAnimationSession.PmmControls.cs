// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Application;

public sealed partial class SceneAnimationSession
{
    private sealed record ControlSampleCache(double Frame, ScenePmmControlSample Sample);
    private ControlSampleCache? controlSampleCache;

    public ScenePmmControlState? PmmControls => controlTrackProvider as ScenePmmControlState;

    private ScenePmmControlSample ControlSample(double frame)
    {
        var cached = Volatile.Read(ref controlSampleCache);
        if (cached is not null && cached.Frame == frame) return cached.Sample;
        var sampled = PmmControls!.Sample(frame);
        Volatile.Write(ref controlSampleCache, new(frame, sampled));
        return sampled;
    }
}
