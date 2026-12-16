// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Core;

namespace Yukiori.Rendering.D3D12;

/// <summary>PMX front faces use opposite projected winding under left- and right-handed
/// cameras. World reflections still reverse which faces are front-facing.
/// Light-space shadow passes use their own projection contract and must not inherit this camera bit.</summary>
internal static class D3D12RasterWinding
{
    internal static bool FrontCounterClockwise(OriginalFrameScene frame)
    {
        var scene = frame.Surface.Snapshot;
        var camera = frame.Options?.CameraOverride ?? scene.Camera;
        return !camera.LeftHanded;
    }
}
