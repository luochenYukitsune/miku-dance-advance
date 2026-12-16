// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.ViewOutput;

namespace Mda.App;

/// <summary>Displays the last completed preview's admitted quality without changing authored settings.</summary>
internal static class EditorPreviewFeedback
{
    internal static bool IsAdjusted(EditorViewportPresentationStatistics? statistics) => statistics is
        { EffectiveSpatialSamples: > 0 } && statistics.EffectiveSpatialSamples < statistics.RequestedSpatialSamples;

    internal static string SamplingSummary(EditorViewportPresentationStatistics statistics) => IsAdjusted(statistics)
        ? EditorLocalization.Format("Mda.Text.Preview.SamplingAdjusted", statistics.EffectiveSpatialSamples, statistics.RequestedSpatialSamples)
        : EditorLocalization.Format("Mda.Text.Preview.SamplingActual", statistics.EffectiveSpatialSamples);

    internal static string BudgetSummary(ViewMemoryBudgetFailure failure) => EditorLocalization.Format(
        "Mda.Text.Preview.GiBudgetExceeded", failure.RequiredBytes / (1024d * 1024), failure.AvailableBytes / (1024d * 1024));
}

public sealed partial class EditorShellViewModel
{
    private EditorViewportPresentationStatistics? previewStatistics;
    private EditorPreviewFrameRateSnapshot previewFrameRate;
    public bool HasPreviewSamplingAdjustment => EditorPreviewFeedback.IsAdjusted(previewStatistics);
    public string PreviewSamplingSummary => previewStatistics is { } statistics
        ? EditorPreviewFeedback.SamplingSummary(statistics) : "";
    public string PreviewSamplingHint => EditorLocalization.Text("Mda.Text.Preview.SamplingAdjustedHint");
    public bool HasPreviewFrameRate => previewFrameRate.IsMeasuring;
    public string PreviewFrameRateSummary => previewFrameRate.FramesPerSecond is { } fps
        ? EditorLocalization.Format("Mda.Text.Preview.FrameRate", fps)
        : EditorLocalization.Text("Mda.Text.Preview.FrameRateMeasuring");
    public string PreviewFrameRateHint => EditorLocalization.Text("Mda.Text.Preview.FrameRateHint");
    public bool HasLowPreviewFrameRateWarning => previewFrameRate.IsLowFrameRateWarningVisible;

    internal void SetPreviewFrameRate(EditorPreviewFrameRateSnapshot value)
    {
        if (previewFrameRate == value) return;
        previewFrameRate = value;
        OnPropertyChanged(nameof(HasPreviewFrameRate));
        OnPropertyChanged(nameof(PreviewFrameRateSummary));
        OnPropertyChanged(nameof(HasLowPreviewFrameRateWarning));
    }

    internal void SetPreviewStatistics(EditorViewportPresentationStatistics? statistics)
    {
        if (previewStatistics == statistics) return;
        previewStatistics = statistics;
        OnPropertyChanged(nameof(HasPreviewSamplingAdjustment));
        OnPropertyChanged(nameof(PreviewSamplingSummary));
    }
}
