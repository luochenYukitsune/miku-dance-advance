// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Core;
using Yukiori.ViewOutput;

namespace Mda.App;

/// <summary>Initial per-view choices for the selected engine. Explicit user requests are never coerced.</summary>
internal static class EditorRenderEngineOptions
{
    private static readonly ViewQualityOptions ClassicQuality = new(
        Antialiasing: FrameAntialiasing.Off, SpatialSamples: 1, SurfaceOrder: SurfaceDrawOrder.Original);

    internal static bool UsesModernQualityPreferences(IEditorRenderEngine engine)
        => engine is not EditorClassicRenderEngine;

    internal static ViewQualityOptions DefaultPreviewQuality(IEditorRenderEngine engine)
        => UsesModernQualityPreferences(engine) ? EditorPreferences.DefaultPreviewQuality : ClassicQuality;

    internal static ViewQualityOptions DefaultExportQuality(IEditorRenderEngine engine)
        => UsesModernQualityPreferences(engine)
            ? new(Antialiasing: FrameAntialiasing.Off, SpatialSamples: 1, PipelineMode: RenderPipelineMode.ModernV2)
            {
                ModernV2 = ViewModernV2Options.Default
            }
            : ClassicQuality;
}
