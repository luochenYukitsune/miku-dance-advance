// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Core;

namespace Yukiori.ViewOutput;

/// <summary>Per-view self-shadow map resolution and sampling override. Resolution 0 disables self-shadow.</summary>
public sealed record ViewShadowOptions(int Resolution = 2048, OriginalTextureSampling Sampling = OriginalTextureSampling.LinearClamp)
{
    public static ViewShadowOptions Default { get; } = new();

    public static bool IsSupportedResolution(int resolution) => resolution is 0 or 512 or 1024 or 2048 or 4096;

    public static bool IsSupportedSampling(OriginalTextureSampling sampling)
        => sampling is OriginalTextureSampling.LinearClamp or OriginalTextureSampling.PointClamp;

    public void Validate()
    {
        if (!IsSupportedResolution(Resolution))
            throw new ArgumentOutOfRangeException(nameof(Resolution), "Shadow resolution must be 0, 512, 1024, 2048, or 4096.");
        if (!IsSupportedSampling(Sampling))
            throw new ArgumentOutOfRangeException(nameof(Sampling), "Shadow sampling must be LinearClamp or PointClamp.");
    }
}
