// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Application;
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

    // Null means that the engine has no automatic choice. Off is the compatible Modern default.
    internal static FrameAntialiasing? AutomaticExportAa(EditorProjectWorkspace workspace)
    {
        if (workspace.RenderEngine is not EditorModernRenderEngine) return null;
        if (!workspace.UsesAutomaticExportAaDefaults || workspace.Session is not { IsFaulted: false } session)
            return FrameAntialiasing.Off;

        // A hidden physical stage may become visible later in a sequence and promote it to path tracing.
        bool hasCharacter = false;
        foreach (var item in session.Objects)
        {
            var purpose = session.GetModelPurpose(item.Id);
            if (purpose.PhysicalStage) return FrameAntialiasing.Off;
            hasCharacter |= purpose.Role == ModelRole.Character;
        }
        return hasCharacter ? FrameAntialiasing.Msaa4X : FrameAntialiasing.Off;
    }

    internal static ViewQualityOptions ResolveExportAa(EditorProjectWorkspace workspace,
        OutputSettingsDraft? draft, ViewQualityOptions quality)
    {
        if (draft is { AutomaticAntialiasing: false } || AutomaticExportAa(workspace) is not { } preferred)
            return quality;
        return WithAutomaticExportAa(quality, preferred, draft?.Request.CaptureMemory ?? ViewCaptureMemoryMode.Auto,
            EditorWindow.CaptureInheritedSceneQuality(workspace.Session).SpatialSamples);
    }

    internal static ViewQualityOptions WithAutomaticExportAa(ViewQualityOptions quality, FrameAntialiasing preferred,
        ViewCaptureMemoryMode memory, int? inheritedSpatialSamples)
    {
        bool compatible = quality.PipelineMode == RenderPipelineMode.ModernV2
            && memory != ViewCaptureMemoryMode.LowMemory
            && (quality.SpatialSamples ?? inheritedSpatialSamples ?? 1) == 1
            && quality.EffectiveUpscaling.Mode == ViewUpscalingMode.Off
            && quality.EffectiveTemporalUpscaling.Mode == ViewTemporalUpscalingMode.Off;
        return quality with { Antialiasing = compatible ? preferred : FrameAntialiasing.Off };
    }

    internal static ViewQualityOptions DefaultExportQuality(IEditorRenderEngine engine)
        => UsesModernQualityPreferences(engine)
            ? new(Antialiasing: FrameAntialiasing.Off, SpatialSamples: 1, PipelineMode: RenderPipelineMode.ModernV2)
            {
                ModernV2 = ViewModernV2Options.Default
            }
            : ClassicQuality;
}
