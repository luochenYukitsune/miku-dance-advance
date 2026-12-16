// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.ViewOutput.FFmpeg;

namespace Mda.App;

public static partial class EditorExportService
{
    /// <summary>Background playback uses the same bundled executable resolver as export.
    /// It never searches PATH, installs codecs, or reads a mutable workspace preference.</summary>
    internal static FfmpegToolchain ResolveBundledMediaTools()
        => new(RequireToolPath(null, "FFmpeg"), RequireToolPath(null, "FFprobe"));
}
