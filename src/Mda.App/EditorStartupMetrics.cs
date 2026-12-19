// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mda.App;

internal enum EditorStartupInteractiveSource
{
    None,
    StartupUpdateReview,
    RenderEngineSelection,
    EditorReady,
    StartupFailure,
    Cancelled
}

internal sealed record EditorStartupPhaseTiming(
    EditorStartupPhase Phase,
    double EnteredAtMilliseconds,
    double DurationMilliseconds);

/// <summary>
/// Sanitized, monotonic startup milestone snapshot for headless verification and real-machine timing logs.
/// Contains only elapsed durations, scaling factors, phase names, and boolean invariants.
/// </summary>
internal sealed record EditorStartupMetricsSnapshot(
    double? FirstPaintMilliseconds,
    double? FirstInteractiveMilliseconds,
    EditorStartupInteractiveSource FirstInteractiveSource,
    double? ViewportFirstPresentationMilliseconds,
    double? EditorReadyMilliseconds,
    double TotalElapsedMilliseconds,
    EditorStartupPhase FinalPhase,
    bool BrandAnimationStarted,
    double? BrandAnimationFinishedAtMilliseconds,
    bool BrandAnimationInterruptedBeforeEntranceComplete,
    int GpuInitializationTriggerCount,
    bool GpuInitializedBeforeViewportPhase,
    bool ReducedMotionActive,
    double InitialScaling,
    double FinalScaling,
    int ScalingChangeCount,
    IReadOnlyList<EditorStartupPhaseTiming> Phases);

/// <summary>
/// Single-owner monotonic collector for startup milestones. Records timestamps in memory only;
/// optional JSON export runs strictly after startup handoff and never gates UI or rendering.
/// </summary>
internal sealed class EditorStartupMetricsRecorder
{
    internal const string EnvironmentOutputPathVariable = "MDA_STARTUP_METRICS_PATH";

    private static readonly JsonSerializerOptions DiagnosticJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object gate = new();
    private readonly TimeProvider clock;
    private readonly long startedTimestamp;
    private readonly List<PhaseEntry> phases = [];

    private double? firstPaintMs;
    private double? firstInteractiveMs;
    private EditorStartupInteractiveSource firstInteractiveSource;
    private double? viewportFirstPresentationMs;
    private double? editorReadyMs;
    private double? terminalElapsedMs;
    private bool brandAnimationStarted;
    private double? brandAnimationFinishedAtMs;
    private bool brandAnimationInterruptedBeforeEntranceComplete;
    private int gpuInitializationTriggerCount;
    private bool gpuInitializedBeforeViewportPhase;
    private bool reducedMotionActive;
    private readonly double initialScaling;
    private double finalScaling;
    private int scalingChangeCount;
    private EditorStartupPhase currentPhase = EditorStartupPhase.WaitingForStartupFrame;

    internal EditorStartupMetricsRecorder(TimeProvider clock, double initialScaling)
    {
        ArgumentNullException.ThrowIfNull(clock);
        this.clock = clock;
        startedTimestamp = clock.GetTimestamp();
        double normalized = NormalizeScaling(initialScaling);
        this.initialScaling = normalized;
        finalScaling = normalized;
        phases.Add(new PhaseEntry(EditorStartupPhase.WaitingForStartupFrame, 0d));
    }

    internal static bool IsTerminalPhase(EditorStartupPhase phase) =>
        phase is EditorStartupPhase.Ready or EditorStartupPhase.Failed or EditorStartupPhase.Cancelled;

    internal void RecordPhase(EditorStartupPhase phase)
    {
        lock (gate)
        {
            if (terminalElapsedMs is not null) return;
            double nowMs = MonotonicElapsedMillisecondsLocked();
            if (IsTerminalPhase(phase))
            {
                double terminalMs = nowMs;
                CloseCurrentPhaseLocked(terminalMs);
                currentPhase = phase;
                if (phase == EditorStartupPhase.Ready)
                {
                    editorReadyMs ??= terminalMs;
                    if (firstInteractiveMs is null)
                    {
                        firstInteractiveMs = terminalMs;
                        firstInteractiveSource = EditorStartupInteractiveSource.EditorReady;
                    }
                }
                else if (phase == EditorStartupPhase.Failed)
                {
                    if (firstInteractiveMs is null)
                    {
                        firstInteractiveMs = terminalMs;
                        firstInteractiveSource = EditorStartupInteractiveSource.StartupFailure;
                    }
                }
                else if (phase == EditorStartupPhase.Cancelled)
                {
                    if (firstInteractiveMs is null)
                    {
                        firstInteractiveMs = terminalMs;
                        firstInteractiveSource = EditorStartupInteractiveSource.Cancelled;
                    }
                }

                phases.Add(new PhaseEntry(phase, terminalMs, terminalMs));
                terminalElapsedMs = terminalMs;
                return;
            }

            CloseCurrentPhaseLocked(nowMs);
            currentPhase = phase;
            phases.Add(new PhaseEntry(phase, nowMs));
        }
    }

    internal void RecordFirstPaint()
    {
        lock (gate)
        {
            if (terminalElapsedMs is not null) return;
            firstPaintMs ??= MonotonicElapsedMillisecondsLocked();
        }
    }

    internal void RecordFirstInteractive(EditorStartupInteractiveSource source)
    {
        if (source == EditorStartupInteractiveSource.None) return;
        lock (gate)
        {
            if (terminalElapsedMs is not null || firstInteractiveMs is not null) return;
            firstInteractiveMs = MonotonicElapsedMillisecondsLocked();
            firstInteractiveSource = source;
        }
    }

    internal void RecordBrandAnimationStarted()
    {
        lock (gate)
        {
            if (terminalElapsedMs is not null) return;
            brandAnimationStarted = true;
        }
    }

    internal void RecordBrandAnimationFinished(bool interruptedBeforeEntranceComplete)
    {
        lock (gate)
        {
            if (terminalElapsedMs is not null || brandAnimationFinishedAtMs is not null) return;
            brandAnimationFinishedAtMs = MonotonicElapsedMillisecondsLocked();
            brandAnimationInterruptedBeforeEntranceComplete = interruptedBeforeEntranceComplete;
        }
    }

    internal void RecordReducedMotion(bool active)
    {
        lock (gate)
        {
            if (terminalElapsedMs is not null) return;
            if (active) reducedMotionActive = true;
        }
    }

    internal void RecordScalingChanged(double scaling)
    {
        double normalized = NormalizeScaling(scaling);
        lock (gate)
        {
            if (terminalElapsedMs is not null || Math.Abs(normalized - finalScaling) <= 0.0001) return;
            finalScaling = normalized;
            scalingChangeCount++;
        }
    }

    internal void RecordGpuInitializationTrigger()
    {
        lock (gate)
        {
            if (terminalElapsedMs is not null) return;
            gpuInitializationTriggerCount++;
            if (currentPhase != EditorStartupPhase.InitializingViewport)
                gpuInitializedBeforeViewportPhase = true;
        }
    }

    internal void RecordViewportFirstPresentation()
    {
        lock (gate)
        {
            if (terminalElapsedMs is not null) return;
            viewportFirstPresentationMs ??= MonotonicElapsedMillisecondsLocked();
        }
    }

    internal EditorStartupMetricsSnapshot Snapshot()
    {
        lock (gate)
        {
            double effectiveNowMs = terminalElapsedMs ?? MonotonicElapsedMillisecondsLocked();
            var phaseTimings = new EditorStartupPhaseTiming[phases.Count];
            for (int i = 0; i < phases.Count; i++)
            {
                var entry = phases[i];
                double endMs = entry.ExitedAtMs ?? effectiveNowMs;
                phaseTimings[i] = new EditorStartupPhaseTiming(
                    entry.Phase,
                    entry.EnteredAtMs,
                    Math.Max(0d, endMs - entry.EnteredAtMs));
            }

            return new EditorStartupMetricsSnapshot(
                FirstPaintMilliseconds: firstPaintMs,
                FirstInteractiveMilliseconds: firstInteractiveMs,
                FirstInteractiveSource: firstInteractiveSource,
                ViewportFirstPresentationMilliseconds: viewportFirstPresentationMs,
                EditorReadyMilliseconds: editorReadyMs,
                TotalElapsedMilliseconds: Math.Max(effectiveNowMs, editorReadyMs ?? 0d),
                FinalPhase: currentPhase,
                BrandAnimationStarted: brandAnimationStarted,
                BrandAnimationFinishedAtMilliseconds: brandAnimationFinishedAtMs,
                BrandAnimationInterruptedBeforeEntranceComplete: brandAnimationInterruptedBeforeEntranceComplete,
                GpuInitializationTriggerCount: gpuInitializationTriggerCount,
                GpuInitializedBeforeViewportPhase: gpuInitializedBeforeViewportPhase,
                ReducedMotionActive: reducedMotionActive,
                InitialScaling: initialScaling,
                FinalScaling: finalScaling,
                ScalingChangeCount: scalingChangeCount,
                Phases: Array.AsReadOnly(phaseTimings));
        }
    }

    internal static bool TryWriteDiagnosticJson(string? destinationPath, EditorStartupMetricsSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (string.IsNullOrWhiteSpace(destinationPath)) return false;
        try
        {
            string fullPath = Path.GetFullPath(destinationPath);
            if (Path.GetDirectoryName(fullPath) is { Length: > 0 } directory)
                Directory.CreateDirectory(directory);
            string json = JsonSerializer.Serialize(snapshot, DiagnosticJsonOptions) + "\n";
            File.WriteAllText(fullPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return true;
        }
        catch (Exception error)
        {
            Trace.TraceWarning("MDA startup metrics export skipped: {0}", error.GetType().Name);
            return false;
        }
    }

    private double ElapsedMillisecondsLocked() =>
        Math.Max(0d, clock.GetElapsedTime(startedTimestamp).TotalMilliseconds);

    private double MonotonicElapsedMillisecondsLocked() =>
        Math.Max(ElapsedMillisecondsLocked(), MaxRecordedTimestampLocked());

    private double MaxRecordedTimestampLocked()
    {
        double max = 0d;
        if (firstPaintMs is { } fp) max = Math.Max(max, fp);
        if (firstInteractiveMs is { } fi) max = Math.Max(max, fi);
        if (viewportFirstPresentationMs is { } vp) max = Math.Max(max, vp);
        if (editorReadyMs is { } er) max = Math.Max(max, er);
        if (brandAnimationFinishedAtMs is { } bf) max = Math.Max(max, bf);
        if (phases.Count > 0)
        {
            var last = phases[^1];
            max = Math.Max(max, last.ExitedAtMs ?? last.EnteredAtMs);
        }
        return max;
    }

    private void CloseCurrentPhaseLocked(double nowMs)
    {
        if (phases.Count == 0) return;
        var last = phases[^1];
        if (last.ExitedAtMs is null)
            phases[^1] = last with { ExitedAtMs = Math.Max(last.EnteredAtMs, nowMs) };
    }

    private static double NormalizeScaling(double scaling) =>
        scaling > 0 && double.IsFinite(scaling) ? scaling : 1d;

    private readonly record struct PhaseEntry(EditorStartupPhase Phase, double EnteredAtMs, double? ExitedAtMs = null);
}
