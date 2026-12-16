// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;

namespace Mda.App;

/// <summary>Output defaults derived from the committed project, independently of the timeline cursor.</summary>
public static class EditorExportRange
{
    /// <summary>
    /// Reuses the application's authored-track maximum: all actors' bone, morph and IK/model
    /// visibility keys, scene camera/light/self-shadow keys and retained PMM controls.
    /// An empty editor or a project without later keys ends at frame zero.
    /// Read this when opening a new or automatic output range; a manual range remains the draft's own value.
    /// </summary>
    public static uint GetLastKeyframe(SceneProjectSession? project) => project?.DurationFrames ?? 0u;
}
