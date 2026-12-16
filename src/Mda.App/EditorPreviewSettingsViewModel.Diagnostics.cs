// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Core;
using Yukiori.ViewOutput;
using static Mda.App.EditorLocalization;

namespace Mda.App;

public sealed partial class EditorPreviewSettingsViewModel
{
    // Right Sidebar: Upper Help Section
    public string HelpCardHeader => Text("Mda.Text.Preview.Help.Header");
    public string ActiveHelpTopicId => activeHelpTopicId;
    public string ActiveHelpTitle => Text(activeHelpTopicId + ".Title");
    public string ActiveHelpBody => Text(activeHelpTopicId + ".Body");

    public void SelectHelpTopic(string? topicOrControlKey)
    {
        if (string.IsNullOrWhiteSpace(topicOrControlKey))
        {
            SetActiveHelpTopicInternal(CategoryHelpTopic(selectedCategoryIndex));
            return;
        }
        SetActiveHelpTopicInternal(ResolveDynamicHelpTopic(topicOrControlKey));
    }

    public void ResetHelpToCategoryDefault() => SetActiveHelpTopicInternal(CategoryHelpTopic(selectedCategoryIndex));

    private void SetActiveHelpTopicInternal(string topicId)
    {
        if (topicId.StartsWith("help.", StringComparison.Ordinal))
            topicId = "Mda.Text.Preview.Help." + topicId["help.".Length..];
        if (StringComparer.Ordinal.Equals(activeHelpTopicId, topicId)) return;
        activeHelpTopicId = topicId;
        Changed(nameof(ActiveHelpTopicId));
        Changed(nameof(ActiveHelpTitle));
        Changed(nameof(ActiveHelpBody));
    }

    private static string CategoryHelpTopic(int categoryIndex) => categoryIndex switch
    {
        1 => "Mda.Text.Preview.Help.Cat.Antialiasing",
        2 => "Mda.Text.Preview.Help.Cat.Shadows",
        3 => "Mda.Text.Preview.Help.Cat.Gi",
        4 => "Mda.Text.Preview.Help.Cat.Post",
        5 => "Mda.Text.Preview.Help.Cat.Diagnostics",
        _ => "Mda.Text.Preview.Help.Cat.Overview"
    };

    private string ResolveDynamicHelpTopic(string key) => key switch
    {
        "aa.mode" => CurrentAntialiasing switch
        {
            null => "Mda.Text.Preview.Help.Aa.FollowScene",
            FrameAntialiasing.Off => "Mda.Text.Preview.Help.Aa.Off",
            FrameAntialiasing.Fxaa => "Mda.Text.Preview.Help.Aa.Fxaa",
            FrameAntialiasing.Smaa1X => "Mda.Text.Preview.Help.Aa.Smaa",
            FrameAntialiasing.Taa => "Mda.Text.Preview.Help.Aa.Taa",
            FrameAntialiasing.Msaa2X => "Mda.Text.Preview.Help.Aa.Msaa2x",
            FrameAntialiasing.Msaa4X => "Mda.Text.Preview.Help.Aa.Msaa4x",
            FrameAntialiasing.Msaa8X => "Mda.Text.Preview.Help.Aa.Msaa8x",
            _ => "Mda.Text.Preview.Help.Aa.Smaa"
        },
        "temporal.mode" => CurrentTemporalMode switch
        {
            ViewTemporalUpscalingMode.Fsr => "Mda.Text.Preview.Help.Temporal.Fsr",
            ViewTemporalUpscalingMode.XeSs => "Mda.Text.Preview.Help.Temporal.XeSs",
            ViewTemporalUpscalingMode.Dlss => "Mda.Text.Preview.Help.Temporal.Dlss",
            _ => "Mda.Text.Preview.Help.Temporal.Off"
        },
        "fsr1.mode" => upscalingIndex == 1 ? "Mda.Text.Preview.Help.Fsr1.On" : "Mda.Text.Preview.Help.Fsr1.Off",
        "surface.order" => SurfaceOrderIndex == 1 ? "Mda.Text.Preview.Help.SurfaceOrder.Original" : "Mda.Text.Preview.Help.SurfaceOrder.OpaqueFirst",
        "shadow.filter" => CurrentShadowFilter switch
        {
            ShadowFilterMode.Point => "Mda.Text.Preview.Help.ShadowFilter.Point",
            ShadowFilterMode.PcfSoft => "Mda.Text.Preview.Help.ShadowFilter.PcfSoft",
            _ => "Mda.Text.Preview.Help.ShadowFilter.Linear"
        },
        "aniso" => CurrentAnisotropicFiltering > 1 ? "Mda.Text.Preview.Help.Aniso.On" : "Mda.Text.Preview.Help.Aniso.Off",
        "pipeline.mode" => CurrentPipelineMode switch
        {
            RenderPipelineMode.PathTracing => "Mda.Text.Preview.Help.Pipeline.PathTracing",
            _ => "Mda.Text.Preview.Help.Pipeline.ModernV2"
        },
        "v2.toneMapping" => CurrentV2ToneMapping switch
        {
            ModernV2ToneMappingMode.PbrNeutral => "Mda.Text.Preview.Help.V2ToneMapping.PbrNeutral",
            ModernV2ToneMappingMode.AgX => "Mda.Text.Preview.Help.V2ToneMapping.AgX",
            ModernV2ToneMappingMode.None => "Mda.Text.Preview.Help.V2ToneMapping.None",
            _ => "Mda.Text.Preview.Help.V2ToneMapping.Gt"
        },
        "pt.shading" => CurrentPtShadingMode switch
        {
            PathTracingShadingMode.Physical => "Mda.Text.Preview.Help.Pt.ShadingPhysical",
            PathTracingShadingMode.PhysicalWithStyledCharacters => "Mda.Text.Preview.Help.Pt.ShadingPhysicalWithStyledCharacters",
            _ => "Mda.Text.Preview.Help.Pt.ShadingToonHybrid"
        },
        "pt.denoiser" => (RayGiDenoiser)Math.Clamp(ptDenoiserIndex, 0, 2) switch
        {
            RayGiDenoiser.Spatial => "Mda.Text.Preview.Help.Pt.DenoiserSpatial",
            RayGiDenoiser.TemporalSpatial => "Mda.Text.Preview.Help.Pt.DenoiserTemporalSpatial",
            _ => "Mda.Text.Preview.Help.Pt.DenoiserOff"
        },
        "gi.mode" => CurrentGiMode switch
        {
            LightingMode.SoftwareRayTracing => "Mda.Text.Preview.Help.Gi.Software",
            LightingMode.HardwareRayTracing => "Mda.Text.Preview.Help.Gi.Hardware",
            _ => "Mda.Text.Preview.Help.Gi.Off"
        },
        "gi.comp" => GiCompositionIndex == (int)RayGiComposition.ToonPalette
            ? "Mda.Text.Preview.Help.Gi.CompToonPalette"
            : "Mda.Text.Preview.Help.Gi.CompAdditive",
        _ when key.StartsWith("help.", StringComparison.Ordinal) => "Mda.Text.Preview.Help." + key["help.".Length..],
        _ when key.StartsWith("Mda.Text.", StringComparison.Ordinal) => key,
        _ => CategoryHelpTopic(selectedCategoryIndex)
    };

    // Right Sidebar: Lower VRAM & Resource Estimate Section
    public string EstimateHeader => Text("Mda.Text.Preview.Estimate.Header");
    public string EstimateAdapterLabel => Text("Mda.Text.Preview.Estimate.AdapterLabel");
    public string EstimateViewportLabel => Text("Mda.Text.Preview.Estimate.ViewportLabel");
    public string EstimateInternalResolutionLabel => Text("Mda.Text.Preview.Estimate.InternalResolutionLabel");
    public string EstimateVramLabel => Text("Mda.Text.Preview.Estimate.VramLabel");
    public string EstimateLoadLabel => Text("Mda.Text.Preview.Estimate.LoadLabel");
    public string EstimateDisclaimer => Text("Mda.Text.Preview.Estimate.Disclaimer");

    public PreviewQualityResourceEstimate ResourceEstimate
    {
        get
        {
            var draft = TryBuildDraft(out var built, validateCompatibility: false) && built is not null ? built : baseline;
            int vw = runtime?.Statistics?.Width ?? runtime?.Width ?? 1280;
            int vh = runtime?.Statistics?.Height ?? runtime?.Height ?? 720;
            bool useRuntimeAdapter = !string.IsNullOrWhiteSpace(runtime?.AdapterName);
            bool capabilitiesMatchDisplayedAdapter = !useRuntimeAdapter
                || (!string.IsNullOrWhiteSpace(capabilities.AdapterName)
                    && string.Equals(runtime!.AdapterName!.Trim(), capabilities.AdapterName.Trim(), StringComparison.OrdinalIgnoreCase));
            ulong? budget = runtime?.IsWarp == true
                ? null
                : useRuntimeAdapter
                    ? runtime!.LocalVideoMemoryBudgetBytes
                        ?? (capabilitiesMatchDisplayedAdapter ? capabilities.LocalVideoMemoryBudgetBytes : null)
                    : capabilities.LocalVideoMemoryBudgetBytes;
            return PreviewQualityResourceEstimator.Estimate(draft, vw, vh, budget, IsClassicEngine);
        }
    }

    public string EstimateAdapterText
    {
        get
        {
            string? name = !string.IsNullOrWhiteSpace(runtime?.AdapterName) ? runtime.AdapterName : capabilities.AdapterName;
            if (string.IsNullOrWhiteSpace(name))
                return Text("Mda.Text.Preview.Estimate.AdapterUnavailable");
            return runtime?.IsWarp == true ? Format("{0} (WARP)", name) : name;
        }
    }

    public string EstimateViewportText
    {
        get
        {
            var est = ResourceEstimate;
            return $"{est.ViewportWidth} × {est.ViewportHeight}";
        }
    }

    public string EstimateInternalResolutionText
    {
        get
        {
            var est = ResourceEstimate;
            if (IsClassicEngine)
                return $"{est.RenderWidth} × {est.RenderHeight}";
            int scalePct = (int)Math.Round(est.RenderWidth * 100.0 / Math.Max(1, est.ViewportWidth));
            return $"{est.RenderWidth} × {est.RenderHeight} ({scalePct}%)";
        }
    }

    public string EstimateVramText
    {
        get
        {
            var est = ResourceEstimate;
            if (est.AdapterBudgetMiB is { } budgetMiB && budgetMiB > 0)
            {
                double pct = Math.Min(999.9, (est.BudgetUsageRatio ?? 0) * 100.0);
                return Format("Mda.Text.Preview.Estimate.VramWithBudget", est.EstimatedRenderBufferMiB, budgetMiB, pct);
            }
            return Format("Mda.Text.Preview.Estimate.VramOnly", est.EstimatedRenderBufferMiB);
        }
    }

    public double EstimateVramProgressPercent
    {
        get
        {
            var est = ResourceEstimate;
            double ratio = est.BudgetUsageRatio ?? (est.EstimatedRenderBufferMiB / 2048.0);
            return Math.Clamp(ratio * 100.0, 0.0, 100.0);
        }
    }

    public bool IsOverVramBudget => !IsClassicEngine && ResourceEstimate.IsOverBudget;
    public string VramOverBudgetWarning => Text("Mda.Text.Preview.Estimate.OverBudgetWarning");
    public string EstimateBudgetSourceNote => ResourceEstimate.AdapterBudgetMiB is not null
        ? ""
        : Text("Mda.Text.Preview.Estimate.BudgetUnavailable");
    public bool HasEstimateBudgetUnavailableNote => IsModernEngine && ResourceEstimate.AdapterBudgetMiB is null;
    public string EstimateClassicNotice => Text("Mda.Text.Preview.Estimate.ClassicNotice");

    public PreviewPerformanceLoadTier PerformanceLoadTier => ResourceEstimate.LoadTier;
    public string PerformanceLoadBadgeText => PerformanceLoadTier switch
    {
        PreviewPerformanceLoadTier.Light => Text("Mda.Text.Preview.Estimate.LoadLight"),
        PreviewPerformanceLoadTier.Moderate => Text("Mda.Text.Preview.Estimate.LoadModerate"),
        PreviewPerformanceLoadTier.High => Text("Mda.Text.Preview.Estimate.LoadHigh"),
        _ => Text("Mda.Text.Preview.Estimate.LoadHeavy")
    };
    public bool IsLoadLight => PerformanceLoadTier == PreviewPerformanceLoadTier.Light;
    public bool IsLoadModerate => PerformanceLoadTier == PreviewPerformanceLoadTier.Moderate;
    public bool IsLoadHigh => PerformanceLoadTier == PreviewPerformanceLoadTier.High;
    public bool IsLoadHeavy => PerformanceLoadTier == PreviewPerformanceLoadTier.Heavy;
}
