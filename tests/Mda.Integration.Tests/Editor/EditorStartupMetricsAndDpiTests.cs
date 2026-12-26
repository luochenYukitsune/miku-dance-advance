// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mda.App;
using Mda.App.Controls;
using Mda.App.Updates;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.ViewOutput;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class EditorStartupMetricsAndDpiTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly TimeSpan PumpTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task InvalidInstallationMarkerUsesTheStartupFailureSurfaceWithoutPublishingOrMigrating() =>
        await session.Dispatch(async () =>
        {
            string root = CreateTempDirectory("invalid-marker");
            var paths = new EditorUserDataPaths(root, root);
            var current = EditorUserDataPaths.Current;
            var desktop = new TestDesktopLifetime();
            EditorStartupApplication? app = null;
            try
            {
                File.WriteAllText(paths.MarkerPath, "invalid");
                EditorStartupApplication.Start(desktop, paths: paths);
                app = EditorStartupApplication.Current!;
                Assert.Null(app.LastError);
                Assert.False(app.StartupWindow.IsVisible);
                app.StartupWindow.Show();
                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.Failed, app.StartupWindow);
                var error = Assert.IsType<IOException>(app.LastError);
                Assert.Equal(EditorLocalization.Format("Mda.Text.UserData.InvalidMarker", root), error.InnerException?.Message);
                Assert.True(app.StartupWindow.FindControl<StackPanel>("FailureContent")!.IsEffectivelyVisible);
                Assert.Equal(EditorStartupInteractiveSource.StartupFailure, app.Metrics.FirstInteractiveSource);
                Assert.Null(app.EditorWindow);
                Assert.Equal(0, app.Metrics.GpuInitializationTriggerCount);
                Assert.Same(current, EditorUserDataPaths.Current);
                Assert.Equal("invalid", File.ReadAllText(paths.MarkerPath));
                Assert.False(Directory.Exists(paths.ConfigDirectory));

                app.StartupWindow.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
                await PumpUntilAsync(() => desktop.ShutdownCount == 1, app.StartupWindow);
                Assert.False(app.StartupWindow.IsVisible);
                Assert.Equal(EditorStartupPhase.Failed, app.Phase);
            }
            finally
            {
                CleanupStartup(app, desktop);
                DeleteTempDirectory(root);
            }
            return true;
        }, Token);

    [Fact]
    public async Task FastStartupRecordsAllMilestonesAndHandsOffWithoutWaitingForBrandEntrance() =>
        await session.Dispatch(async () =>
        {
            string tempRoot = CreateTempDirectory("fast");
            string metricsPath = Path.Combine(tempRoot, "startup-metrics.json");
            var clock = new StartupFrameClock();
            var desktop = new TestDesktopLifetime();
            var presentGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int viewportAwaitCount = 0;
            bool gpuCleanBeforeViewport = false;
            EditorStartupApplication? app = null;

            try
            {
                var preferences = new EditorPreferences
                {
                    Language = "zh-CN",
                    ThemeIndex = 0,
                    AutoCheckUpdates = false,
                    RecoveryDirectory = Path.Combine(tempRoot, "recovery")
                };
                var configuration = new EditorStartupConfiguration(preferences, Path.Combine(tempRoot, "cache"))
                {
                    Clock = clock,
                    MetricsOutputPath = metricsPath,
                    PrepareEditorForHost = preparedEditor =>
                    {
                        var host = preparedEditor.FindControl<EditorViewportHost>("SceneViewport")!;
                        host.IsSuspended = true;
                        var snap = app!.Metrics;
                        gpuCleanBeforeViewport = snap.GpuInitializationTriggerCount == 0
                            && !snap.GpuInitializedBeforeViewportPhase
                            && (host.Statistics is null || host.Statistics.PresentCount == 0);
                    },
                    ViewportPresentationAwaiter = async (viewport, _, cancellationToken) =>
                    {
                        viewportAwaitCount++;
                        Assert.True(viewport.IsSuspended);
                        Assert.Equal(EditorStartupPhase.InitializingViewport, app!.Phase);
                        clock.Milliseconds = 180;
                        await presentGate.Task.WaitAsync(cancellationToken);
                    }
                };

                EditorStartupApplication.Start(desktop, configuration);
                app = EditorStartupApplication.Current!;
                Assert.NotNull(app);
                Assert.Same(app.StartupWindow, desktop.MainWindow);

                app.StartupWindow.Show();
                clock.Milliseconds = 45;
                PumpFrames(app.StartupWindow);

                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.InitializingViewport, app.StartupWindow);
                Assert.True(gpuCleanBeforeViewport);
                Assert.Equal(1, viewportAwaitCount);
                Assert.True(app.StartupWindow.BrandMotion.IsPlaying);

                // Viewport presents well before the 3.2 s brand entrance completes: handoff must be immediate.
                clock.Milliseconds = 180;
                presentGate.TrySetResult();
                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.Ready, app.StartupWindow);

                var metrics = app.Metrics;
                Assert.Equal(EditorStartupPhase.Ready, metrics.FinalPhase);
                Assert.NotNull(metrics.FirstPaintMilliseconds);
                Assert.NotNull(metrics.FirstInteractiveMilliseconds);
                Assert.NotNull(metrics.ViewportFirstPresentationMilliseconds);
                Assert.NotNull(metrics.EditorReadyMilliseconds);
                Assert.Equal(EditorStartupInteractiveSource.EditorReady, metrics.FirstInteractiveSource);
                Assert.InRange(metrics.FirstPaintMilliseconds.Value, 0d, metrics.ViewportFirstPresentationMilliseconds.Value);
                Assert.InRange(metrics.ViewportFirstPresentationMilliseconds.Value, metrics.FirstPaintMilliseconds.Value, metrics.EditorReadyMilliseconds.Value);
                Assert.Equal(metrics.EditorReadyMilliseconds.Value, metrics.FirstInteractiveMilliseconds.Value);

                // Must not delay readiness to wait for the 3.2 s brand entrance.
                Assert.True(metrics.EditorReadyMilliseconds.Value < StartupBrandMotion.EntranceDurationSeconds * 1000d);
                Assert.Equal(180d, metrics.EditorReadyMilliseconds.Value, 3);
                Assert.True(metrics.BrandAnimationStarted);
                Assert.True(metrics.BrandAnimationInterruptedBeforeEntranceComplete);
                Assert.False(app.StartupWindow.BrandMotion.IsPlaying);
                Assert.False(app.StartupWindow.IsVisible);
                Assert.Same(app.EditorWindow, desktop.MainWindow);

                // Headless suspended test did not invoke requestPresentation or initialize a GPU renderer.
                Assert.Equal(0, metrics.GpuInitializationTriggerCount);
                Assert.False(metrics.GpuInitializedBeforeViewportPhase);

                var recordedPhases = metrics.Phases.Select(p => p.Phase).ToList();
                Assert.Contains(EditorStartupPhase.WaitingForStartupFrame, recordedPhases);
                Assert.Contains(EditorStartupPhase.LoadingPreferences, recordedPhases);
                Assert.Contains(EditorStartupPhase.ChoosingRenderEngine, recordedPhases);
                Assert.Contains(EditorStartupPhase.CreatingEditor, recordedPhases);
                Assert.Contains(EditorStartupPhase.CreatingWorkspace, recordedPhases);
                Assert.Contains(EditorStartupPhase.AttachingWorkspace, recordedPhases);
                Assert.Contains(EditorStartupPhase.InitializingViewport, recordedPhases);
                Assert.Contains(EditorStartupPhase.Ready, recordedPhases);

                // InitializingViewport exit, Ready entry, EditorReady, and TotalElapsed share one monotonic timestamp.
                var viewportPhase = Assert.Single(metrics.Phases, p => p.Phase == EditorStartupPhase.InitializingViewport);
                var readyPhase = Assert.Single(metrics.Phases, p => p.Phase == EditorStartupPhase.Ready);
                Assert.Equal(viewportPhase.EnteredAtMilliseconds + viewportPhase.DurationMilliseconds, readyPhase.EnteredAtMilliseconds, 6);
                Assert.Equal(0d, readyPhase.DurationMilliseconds, 6);
                Assert.Equal(metrics.EditorReadyMilliseconds.Value, readyPhase.EnteredAtMilliseconds, 6);
                Assert.Equal(metrics.EditorReadyMilliseconds.Value, metrics.TotalElapsedMilliseconds, 6);

                // Terminal Ready phase freezes TotalElapsedMilliseconds and phase durations with zero clock drift.
                int clockReadsAfterReady = clock.Reads;
                clock.Milliseconds = 60_000;
                var laterMetrics = app.Metrics;
                Assert.Equal(clockReadsAfterReady, clock.Reads);
                Assert.Equal(metrics.TotalElapsedMilliseconds, laterMetrics.TotalElapsedMilliseconds);
                Assert.Equal(metrics.Phases, laterMetrics.Phases);

                // Verify sanitized diagnostic JSON output against strict allow-list schema (no paths/usernames/hardcoded fields).
                await app.MetricsExportTask.WaitAsync(PumpTimeout, Token);
                Assert.True(File.Exists(metricsPath));
                string jsonText = File.ReadAllText(metricsPath);
                using var doc = AssertSanitizedDiagnosticJson(jsonText, tempRoot);
                Assert.Equal("Ready", doc.RootElement.GetProperty("finalPhase").GetString());
                Assert.Equal(0, doc.RootElement.GetProperty("gpuInitializationTriggerCount").GetInt32());
                Assert.False(doc.RootElement.GetProperty("gpuInitializedBeforeViewportPhase").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("brandAnimationInterruptedBeforeEntranceComplete").GetBoolean());
                Assert.False(doc.RootElement.TryGetProperty("startupWindowCreatedGpuRenderer", out _));
                return true;
            }
            finally
            {
                if (app is not null) await app.MetricsExportTask.WaitAsync(PumpTimeout, Token);
                CleanupStartup(app, desktop);
                DeleteTempDirectory(tempRoot);
            }
        }, Token);

    [Fact]
    public async Task InteractiveRenderEnginePromptRecordsFirstInteractiveBeforeGpuAndCancelsCleanly() =>
        await session.Dispatch(async () =>
        {
            string tempRoot = CreateTempDirectory("prompt");
            var clock = new StartupFrameClock();
            var desktop = new TestDesktopLifetime();
            var selectorShown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var selectorDecision = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            EditorStartupApplication? app = null;

            try
            {
                var preferences = new EditorPreferences
                {
                    Language = "en",
                    ThemeIndex = 0,
                    AutoCheckUpdates = false,
                    RecoveryDirectory = Path.Combine(tempRoot, "recovery")
                };
                var configuration = new EditorStartupConfiguration(preferences, Path.Combine(tempRoot, "cache"))
                {
                    Clock = clock,
                    PromptForRenderEngine = true,
                    RenderEngineSelector = (_, ct) =>
                    {
                        selectorShown.TrySetResult();
                        return selectorDecision.Task.WaitAsync(ct);
                    },
                    ViewportPresentationAwaiter = (_, _, _) => throw new InvalidOperationException("Cancelled selection must never initialize GPU.")
                };

                EditorStartupApplication.Start(desktop, configuration);
                app = EditorStartupApplication.Current!;
                app.StartupWindow.Show();
                clock.Milliseconds = 90;
                PumpFrames(app.StartupWindow);

                await PumpUntilAsync(() => selectorShown.Task.IsCompleted, app.StartupWindow);

                var whilePrompting = app.Metrics;
                Assert.Equal(EditorStartupPhase.ChoosingRenderEngine, app.Phase);
                Assert.NotNull(whilePrompting.FirstInteractiveMilliseconds);
                Assert.Equal(EditorStartupInteractiveSource.RenderEngineSelection, whilePrompting.FirstInteractiveSource);
                Assert.Equal(0, whilePrompting.GpuInitializationTriggerCount);
                Assert.False(whilePrompting.GpuInitializedBeforeViewportPhase);
                Assert.False(app.StartupWindow.BrandMotion.IsPlaying);
                Assert.False(app.StartupWindow.FindControl<LoadingDots>("StartupDots")!.IsActive);

                // Cancelling render engine selection exits cleanly with zero GPU initialization.
                clock.Milliseconds = 240;
                selectorDecision.TrySetResult(null);
                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.Cancelled, app.StartupWindow);

                var cancelled = app.Metrics;
                Assert.Equal(EditorStartupPhase.Cancelled, cancelled.FinalPhase);
                Assert.Equal(0, cancelled.GpuInitializationTriggerCount);
                Assert.Null(cancelled.ViewportFirstPresentationMilliseconds);
                Assert.Null(cancelled.EditorReadyMilliseconds);
                Assert.Equal(0d, Assert.Single(cancelled.Phases, p => p.Phase == EditorStartupPhase.Cancelled).DurationMilliseconds, 6);

                // Cancelled terminal state must freeze snapshot with zero clock reads or drift.
                int readsAfterCancel = clock.Reads;
                clock.Milliseconds = 15_000;
                var laterCancelled = app.Metrics;
                Assert.Equal(readsAfterCancel, clock.Reads);
                Assert.Equal(cancelled.TotalElapsedMilliseconds, laterCancelled.TotalElapsedMilliseconds);
                Assert.Equal(cancelled.Phases, laterCancelled.Phases);
                return true;
            }
            finally
            {
                CleanupStartup(app, desktop);
                DeleteTempDirectory(tempRoot);
            }
        }, Token);

    [Fact]
    public async Task SlowStartupRetainsRealLoadingStatePastEntranceWithoutReplayUntilViewportPresents() =>
        await session.Dispatch(async () =>
        {
            string tempRoot = CreateTempDirectory("slow");
            var clock = new StartupFrameClock();
            var desktop = new TestDesktopLifetime();
            var presentGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EditorStartupApplication? app = null;

            try
            {
                var preferences = new EditorPreferences
                {
                    Language = "zh-CN",
                    ThemeIndex = 0,
                    AutoCheckUpdates = false,
                    RecoveryDirectory = Path.Combine(tempRoot, "recovery")
                };
                var configuration = new EditorStartupConfiguration(preferences, Path.Combine(tempRoot, "cache"))
                {
                    Clock = clock,
                    PrepareEditorForHost = preparedEditor =>
                        preparedEditor.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true,
                    ViewportPresentationAwaiter = (_, _, cancellationToken) =>
                        presentGate.Task.WaitAsync(cancellationToken)
                };

                EditorStartupApplication.Start(desktop, configuration);
                app = EditorStartupApplication.Current!;
                app.StartupWindow.Show();
                clock.Milliseconds = 80;
                PumpFrames(app.StartupWindow);

                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.InitializingViewport, app.StartupWindow);

                var dots = app.StartupWindow.FindControl<LoadingDots>("StartupDots")!;
                var signature = app.StartupWindow.FindControl<StackPanel>("BrandSignature")!;

                // Simulate slow startup extending well beyond the 3.2 s brand entrance (up to 12 s).
                foreach (int ms in new[] { 1500, 3200, 4400, 7600, 12000 })
                {
                    clock.Milliseconds = ms;
                    using var frame = HeadlessTestHost.CaptureLayoutFrame(app.StartupWindow);
                    Assert.Equal(EditorStartupPhase.InitializingViewport, app.Phase);
                    Assert.True(app.StartupWindow.IsVisible);
                    Assert.True(dots.IsActive);
                    Assert.True(app.StartupWindow.BrandMotion.IsPlaying);
                    if (ms >= 3200) Assert.Equal(1d, signature.Opacity, 6);
                }

                // Real viewport presentation finishes at 12.5 s -> immediate handoff without replay.
                clock.Milliseconds = 12500;
                presentGate.TrySetResult();
                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.Ready, app.StartupWindow);

                var metrics = app.Metrics;
                Assert.Equal(EditorStartupPhase.Ready, metrics.FinalPhase);
                Assert.Equal(12500d, metrics.EditorReadyMilliseconds!.Value, 3);
                Assert.False(metrics.BrandAnimationInterruptedBeforeEntranceComplete);
                Assert.False(app.StartupWindow.BrandMotion.IsPlaying);
                Assert.False(dots.IsActive);
                Assert.False(app.StartupWindow.IsVisible);

                int readsAfterHandoff = clock.Reads;
                clock.Milliseconds = 20000;
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(readsAfterHandoff, clock.Reads);
                return true;
            }
            finally
            {
                CleanupStartup(app, desktop);
                DeleteTempDirectory(tempRoot);
            }
        }, Token);

    [Fact]
    public async Task SlowStartupCanBeCancelledImmediatelyByEscapeWithoutReplaying() =>
        await session.Dispatch(async () =>
        {
            string tempRoot = CreateTempDirectory("slow-cancel");
            var clock = new StartupFrameClock();
            var desktop = new TestDesktopLifetime();
            var presentGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EditorStartupApplication? app = null;

            try
            {
                var preferences = new EditorPreferences
                {
                    Language = "zh-CN",
                    ThemeIndex = 0,
                    AutoCheckUpdates = false,
                    RecoveryDirectory = Path.Combine(tempRoot, "recovery")
                };
                var configuration = new EditorStartupConfiguration(preferences, Path.Combine(tempRoot, "cache"))
                {
                    Clock = clock,
                    PrepareEditorForHost = preparedEditor =>
                        preparedEditor.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true,
                    ViewportPresentationAwaiter = (_, _, cancellationToken) =>
                        presentGate.Task.WaitAsync(cancellationToken)
                };

                EditorStartupApplication.Start(desktop, configuration);
                app = EditorStartupApplication.Current!;
                app.StartupWindow.Show();
                clock.Milliseconds = 60;
                PumpFrames(app.StartupWindow);

                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.InitializingViewport, app.StartupWindow);
                clock.Milliseconds = 950;
                using (var frame = HeadlessTestHost.CaptureLayoutFrame(app.StartupWindow)) { }

                app.StartupWindow.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.Cancelled, app.StartupWindow);

                var cancelled = app.Metrics;
                Assert.False(app.StartupWindow.IsVisible);
                Assert.False(app.StartupWindow.BrandMotion.IsPlaying);
                Assert.False(app.StartupWindow.FindControl<LoadingDots>("StartupDots")!.IsActive);
                Assert.Equal(EditorStartupInteractiveSource.Cancelled, cancelled.FirstInteractiveSource);
                Assert.NotNull(cancelled.BrandAnimationFinishedAtMilliseconds);
                Assert.True(cancelled.BrandAnimationInterruptedBeforeEntranceComplete);

                int readsAfterCancel = clock.Reads;
                clock.Milliseconds = 5000;
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
                var laterCancelled = app.Metrics;
                Assert.Equal(readsAfterCancel, clock.Reads);
                Assert.Equal(cancelled.TotalElapsedMilliseconds, laterCancelled.TotalElapsedMilliseconds);
                Assert.Equal(cancelled.Phases, laterCancelled.Phases);
                return true;
            }
            finally
            {
                CleanupStartup(app, desktop);
                DeleteTempDirectory(tempRoot);
            }
        }, Token);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DynamicDpiScalingSwitchPreservesStartupLayoutSharpnessAndNeverReplaysEntrance(bool light) =>
        await session.Dispatch(() =>
        {
            var clock = new StartupFrameClock();
            var window = new EditorStartupWindow(clock)
            {
                RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark
            };
            var logo = window.FindControl<Border>("BrandLogo")!;
            var signature = window.FindControl<StackPanel>("BrandSignature")!;
            var dots = window.FindControl<LoadingDots>("StartupDots")!;
            var close = window.FindControl<Button>("CloseStartup")!;
            int scalingEvents = 0;
            window.ScalingChanged += (_, _) => scalingEvents++;

            window.Show();
            try
            {
                double[] scaleSequence = [1.0, 1.25, 1.5, 2.0, 1.5, 1.25, 1.0];

                // Phase A: dynamic DPI changes during entrance (1.15 s -> 2.35 s) must advance continuously without restart.
                int timeMs = 1150;
                double previousElapsed = 0;
                foreach (double scale in scaleSequence)
                {
                    HeadlessScalingDriver.SetRenderScaling(window, scale);
                    Assert.Equal(scale, window.RenderScaling, 4);
                    timeMs += 150;
                    clock.Milliseconds = timeMs;
                    PumpFrames(window);

                    Assert.True(window.BrandMotion.IsPlaying);
                    Assert.True(window.BrandMotion.ElapsedSeconds >= previousElapsed);
                    previousElapsed = window.BrandMotion.ElapsedSeconds;
                    AssertGeometryInsideClientArea(window, logo, signature, dots, close);
                }
                Assert.True(scalingEvents >= scaleSequence.Length - 1);

                // Phase B: settled + active sweep across 100%/125%/150%/200% must preserve transparent pixels and never replay entrance.
                clock.Milliseconds = 3200;
                PumpFrames(window);
                Assert.Equal(1d, signature.Opacity, 6);

                foreach (double scale in new[] { 1.0, 1.25, 1.5, 2.0 })
                {
                    HeadlessScalingDriver.SetRenderScaling(window, scale);
                    Assert.Equal(scale, window.RenderScaling, 4);

                    clock.Milliseconds = 3200;
                    PumpFrames(window);
                    Assert.Equal(1d, signature.Opacity, 6);
                    var still = RenderLogoAtScale(logo, scale);
                    Assert.Contains(0, still);

                    clock.Milliseconds = 4400;
                    PumpFrames(window);
                    Assert.Equal(1d, signature.Opacity, 6);
                    var sweep = RenderLogoAtScale(logo, scale);
                    Assert.NotEqual(still, sweep);
                    for (int i = 0; i < still.Length; i++)
                        if (still[i] != sweep[i]) Assert.NotEqual(0, still[i]);

                    AssertGeometryInsideClientArea(window, logo, signature, dots, close);
                }
                return true;
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }, Token);

    [Fact]
    public async Task DynamicDpiSwitchInUpdateAndFailureSurfacesPreservesContainedLayout() =>
        await session.Dispatch(async () =>
        {
            var clock = new StartupFrameClock();
            var window = new EditorStartupWindow(clock);
            window.Show();
            try
            {
                // Update review surface (560 x 420) across 100% -> 125% -> 150% -> 200% -> 100%.
                var reviewTask = window.ReviewUpdateAsync(new("0.2.0", "Plain release notes\nSecond line"), canUpgrade: true, Token);
                var updateTitle = window.FindControl<TextBlock>("StartupUpdateTitle")!;
                var updateNotes = window.FindControl<ScrollViewer>("StartupUpdateNotesScroll")!;
                var updateContinue = window.FindControl<Button>("StartupUpdateContinue")!;
                var updateUpgrade = window.FindControl<Button>("StartupUpdateUpgrade")!;

                foreach (double scale in new[] { 1.0, 1.25, 1.5, 2.0, 1.0 })
                {
                    HeadlessScalingDriver.SetRenderScaling(window, scale);
                    Assert.Equal(scale, window.RenderScaling, 4);
                    Assert.Equal(560d, window.ClientSize.Width, 2);
                    Assert.Equal(420d, window.ClientSize.Height, 2);
                    Assert.False(window.BrandMotion.IsPlaying);
                    AssertControlsContained(window, updateTitle, updateNotes, updateContinue, updateUpgrade);
                }

                // Failure surface (440 x 284) across 100% -> 125% -> 150% -> 200% -> 100%.
                window.ShowFailure(new InvalidOperationException("Simulated startup failure"));
                await reviewTask.WaitAsync(PumpTimeout, Token);
                var failureTitle = window.FindControl<TextBlock>("FailureTitle")!;
                var failureClose = window.FindControl<Button>("FailureClose")!;
                var copyDetails = window.FindControl<Button>("CopyFailureDetails")!;

                foreach (double scale in new[] { 1.0, 1.25, 1.5, 2.0, 1.0 })
                {
                    HeadlessScalingDriver.SetRenderScaling(window, scale);
                    Assert.Equal(scale, window.RenderScaling, 4);
                    Assert.Equal(440d, window.ClientSize.Width, 2);
                    Assert.Equal(284d, window.ClientSize.Height, 2);
                    Assert.False(window.BrandMotion.IsPlaying);
                    AssertControlsContained(window, failureTitle, failureClose, copyDetails);
                }
                return true;
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }, Token);

    [Fact]
    public async Task StartupMetricsTracksRuntimeScalingChangesAcrossDisplays() =>
        await session.Dispatch(async () =>
        {
            string tempRoot = CreateTempDirectory("dpi-metrics");
            var clock = new StartupFrameClock();
            var desktop = new TestDesktopLifetime();
            var presentGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EditorStartupApplication? app = null;

            try
            {
                var preferences = new EditorPreferences
                {
                    Language = "zh-CN",
                    ThemeIndex = 0,
                    AutoCheckUpdates = false,
                    RecoveryDirectory = Path.Combine(tempRoot, "recovery")
                };
                var configuration = new EditorStartupConfiguration(preferences, Path.Combine(tempRoot, "cache"))
                {
                    Clock = clock,
                    PrepareEditorForHost = preparedEditor =>
                        preparedEditor.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true,
                    ViewportPresentationAwaiter = (_, _, cancellationToken) =>
                        presentGate.Task.WaitAsync(cancellationToken)
                };

                EditorStartupApplication.Start(desktop, configuration);
                app = EditorStartupApplication.Current!;
                app.StartupWindow.Show();
                clock.Milliseconds = 50;
                PumpFrames(app.StartupWindow);

                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.InitializingViewport, app.StartupWindow);

                // Move across 125% -> 150% -> 200% displays while startup waits for viewport.
                HeadlessScalingDriver.SetRenderScaling(app.StartupWindow, 1.25);
                HeadlessScalingDriver.SetRenderScaling(app.StartupWindow, 1.5);
                HeadlessScalingDriver.SetRenderScaling(app.StartupWindow, 2.0);
                Assert.True(app.StartupWindow.BrandMotion.IsPlaying);

                clock.Milliseconds = 420;
                presentGate.TrySetResult();
                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.Ready, app.StartupWindow);

                var metrics = app.Metrics;
                Assert.Equal(1.0, metrics.InitialScaling, 3);
                Assert.Equal(2.0, metrics.FinalScaling, 3);
                Assert.Equal(3, metrics.ScalingChangeCount);
                return true;
            }
            finally
            {
                CleanupStartup(app, desktop);
                DeleteTempDirectory(tempRoot);
            }
        }, Token);

    [Theory]
    [InlineData(0, 0, 1920, 1040, 1280, 760, 1.0, 320, 140)]
    [InlineData(1920, 0, 2560, 1400, 1280, 760, 1.25, 2400, 225)]
    [InlineData(-3840, 0, 3840, 2100, 1280, 760, 1.5, -2880, 480)]
    [InlineData(0, -2160, 3840, 2100, 1280, 760, 2.0, 640, -1870)]
    [InlineData(1920, 0, 1366, 728, 1280, 760, 1.5, 1920, 0)]
    public void MultiMonitorMixedDpiPositioningCentersEditorAccuratelyAcrossDisplays(
        int areaX, int areaY, int areaW, int areaH,
        double logicalW, double logicalH, double scaling,
        int expectedX, int expectedY)
    {
        var position = EditorStartupApplication.ComputeCenteredPosition(
            new PixelRect(areaX, areaY, areaW, areaH),
            new Size(logicalW, logicalH),
            scaling);

        Assert.Equal(new PixelPoint(expectedX, expectedY), position);
        Assert.True(position.X >= areaX);
        Assert.True(position.Y >= areaY);
    }

    [Theory]
    [InlineData(0, 0, 1920, 1040, 1280, 760, 0.0, 320, 140)]
    [InlineData(0, 0, 1920, 1040, 1280, 760, -1.5, 320, 140)]
    [InlineData(0, 0, 1920, 1040, 1280, 760, double.NaN, 320, 140)]
    [InlineData(0, 0, 1920, 1040, 1280, 760, double.PositiveInfinity, 320, 140)]
    [InlineData(0, 0, 1920, 1040, 1280, 760, double.NegativeInfinity, 320, 140)]
    [InlineData(100, 50, 1920, 1040, double.NaN, double.PositiveInfinity, 1.25, 1060, 570)]
    [InlineData(100, 50, 1920, 1040, double.NegativeInfinity, -200d, 1.5, 1060, 570)]
    [InlineData(-1920, 0, 1920, 1080, double.MaxValue, double.MaxValue, 2.0, -1920, 0)]
    public void MultiMonitorMixedDpiPositioningHandlesNonFiniteSizeAndInvalidScalingSafely(
        int areaX, int areaY, int areaW, int areaH,
        double logicalW, double logicalH, double scaling,
        int expectedX, int expectedY)
    {
        var position = EditorStartupApplication.ComputeCenteredPosition(
            new PixelRect(areaX, areaY, areaW, areaH),
            new Size(logicalW, logicalH),
            scaling);

        Assert.Equal(new PixelPoint(expectedX, expectedY), position);
        Assert.InRange(position.X, areaX, areaX + areaW);
        Assert.InRange(position.Y, areaY, areaY + areaH);
    }

    [Theory]
    [InlineData("Ready")]
    [InlineData("Failed")]
    [InlineData("Cancelled")]
    public async Task TerminalPhasesFreezeMetricsUnderRealMonotonicClock(string terminalPhaseName)
    {
        var terminalPhase = Enum.Parse<EditorStartupPhase>(terminalPhaseName);
        var recorder = new EditorStartupMetricsRecorder(TimeProvider.System, 1.25);
        recorder.RecordFirstPaint();
        recorder.RecordPhase(EditorStartupPhase.InitializingViewport);
        if (terminalPhase == EditorStartupPhase.Ready)
            recorder.RecordViewportFirstPresentation();
        recorder.RecordPhase(terminalPhase);

        var immediatelyAfter = recorder.Snapshot();
        await Task.Delay(25, Token);

        // Late events after terminal freeze must be ignored and elapsed times must remain identical.
        recorder.RecordPhase(EditorStartupPhase.CreatingEditor);
        recorder.RecordScalingChanged(2.0);
        recorder.RecordGpuInitializationTrigger();
        var afterDelay = recorder.Snapshot();

        Assert.Equal(terminalPhase, immediatelyAfter.FinalPhase);
        Assert.Equal(terminalPhase, afterDelay.FinalPhase);
        Assert.Equal(immediatelyAfter.TotalElapsedMilliseconds, afterDelay.TotalElapsedMilliseconds);
        Assert.Equal(immediatelyAfter.EditorReadyMilliseconds, afterDelay.EditorReadyMilliseconds);
        Assert.Equal(immediatelyAfter.Phases, afterDelay.Phases);
        Assert.Equal(0d, Assert.Single(afterDelay.Phases, p => p.Phase == terminalPhase).DurationMilliseconds);
        Assert.Equal(0, afterDelay.GpuInitializationTriggerCount);
        Assert.Equal(1.25, afterDelay.FinalScaling, 4);
    }

    [Fact]
    public async Task StartupFailureShowsFailureSurfaceBeforeDeferredExportAndCapturesBrandStopAndFreezesMetrics() =>
        await session.Dispatch(async () =>
        {
            string tempRoot = CreateTempDirectory("failure");
            string metricsPath = Path.Combine(tempRoot, "failure-metrics.json");
            var clock = new StartupFrameClock();
            var desktop = new TestDesktopLifetime();
            var failGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EditorStartupApplication? app = null;

            try
            {
                var preferences = new EditorPreferences
                {
                    Language = "zh-CN",
                    ThemeIndex = 0,
                    AutoCheckUpdates = false,
                    RecoveryDirectory = Path.Combine(tempRoot, "recovery")
                };
                var configuration = new EditorStartupConfiguration(preferences, Path.Combine(tempRoot, "cache"))
                {
                    Clock = clock,
                    MetricsOutputPath = metricsPath,
                    PrepareEditorForHost = preparedEditor =>
                        preparedEditor.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true,
                    ViewportPresentationAwaiter = async (_, _, cancellationToken) =>
                    {
                        await failGate.Task.WaitAsync(cancellationToken);
                        throw new InvalidOperationException("Simulated viewport failure");
                    }
                };

                EditorStartupApplication.Start(desktop, configuration);
                app = EditorStartupApplication.Current!;
                app.StartupWindow.Show();
                clock.Milliseconds = 70;
                PumpFrames(app.StartupWindow);

                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.InitializingViewport, app.StartupWindow);
                Assert.True(app.StartupWindow.BrandMotion.IsPlaying);

                // Trigger failure mid-entrance (< 3.2 s).
                clock.Milliseconds = 620;
                failGate.TrySetResult();
                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.Failed, app.StartupWindow);

                Assert.True(app.StartupWindow.FindControl<StackPanel>("FailureContent")!.IsVisible);
                Assert.False(app.StartupWindow.FindControl<StackPanel>("BrandContent")!.IsVisible);
                Assert.False(app.StartupWindow.BrandMotion.IsPlaying);
                Assert.False(app.StartupWindow.FindControl<LoadingDots>("StartupDots")!.IsActive);

                var failedMetrics = app.Metrics;
                Assert.Equal(EditorStartupPhase.Failed, failedMetrics.FinalPhase);
                Assert.Equal(EditorStartupInteractiveSource.StartupFailure, failedMetrics.FirstInteractiveSource);
                Assert.NotNull(failedMetrics.FirstInteractiveMilliseconds);
                Assert.True(failedMetrics.BrandAnimationStarted);
                Assert.NotNull(failedMetrics.BrandAnimationFinishedAtMilliseconds);
                Assert.True(failedMetrics.BrandAnimationInterruptedBeforeEntranceComplete);
                Assert.Null(failedMetrics.EditorReadyMilliseconds);
                Assert.Equal(0d, Assert.Single(failedMetrics.Phases, p => p.Phase == EditorStartupPhase.Failed).DurationMilliseconds, 6);

                // Off-UI-thread export completes after failure UI presentation and includes brand stop milestones.
                await app.MetricsExportTask.WaitAsync(PumpTimeout, Token);
                Assert.True(File.Exists(metricsPath));
                string jsonText = File.ReadAllText(metricsPath);
                using var doc = AssertSanitizedDiagnosticJson(jsonText, tempRoot);
                Assert.Equal("Failed", doc.RootElement.GetProperty("finalPhase").GetString());
                Assert.Equal("StartupFailure", doc.RootElement.GetProperty("firstInteractiveSource").GetString());
                Assert.Equal(JsonValueKind.Number, doc.RootElement.GetProperty("brandAnimationFinishedAtMilliseconds").ValueKind);
                Assert.True(doc.RootElement.GetProperty("brandAnimationInterruptedBeforeEntranceComplete").GetBoolean());

                // Terminal Failed state freezes snapshot with zero clock reads or drift.
                int readsAfterFail = clock.Reads;
                clock.Milliseconds = 30_000;
                var laterMetrics = app.Metrics;
                Assert.Equal(readsAfterFail, clock.Reads);
                Assert.Equal(failedMetrics.TotalElapsedMilliseconds, laterMetrics.TotalElapsedMilliseconds);
                Assert.Equal(failedMetrics.Phases, laterMetrics.Phases);

                // Closing the failure dialog afterward must preserve Failed state and metrics.
                app.StartupWindow.Close();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(EditorStartupPhase.Failed, app.Phase);
                Assert.Equal(EditorStartupPhase.Failed, app.Metrics.FinalPhase);
                return true;
            }
            finally
            {
                if (app is not null) await app.MetricsExportTask.WaitAsync(PumpTimeout, Token);
                CleanupStartup(app, desktop);
                DeleteTempDirectory(tempRoot);
            }
        }, Token);

    [Fact]
    public async Task NonSuspendedViewportPresentationRecordsSingleGpuTriggerAndDetectsEarlyPhaseTrigger() =>
        await session.Dispatch(async () =>
        {
            // Case 1: Non-suspended headless startup invokes requestPresentation inside InitializingViewport -> count=1, early=false.
            string tempRoot1 = CreateTempDirectory("gpu-viewport-phase");
            var desktop1 = new TestDesktopLifetime();
            EditorStartupApplication? app1 = null;
            try
            {
                var clock1 = new StartupFrameClock();
                var preferences = new EditorPreferences
                {
                    Language = "zh-CN",
                    ThemeIndex = 0,
                    AutoCheckUpdates = false,
                    RecoveryDirectory = Path.Combine(tempRoot1, "recovery")
                };
                var configuration = new EditorStartupConfiguration(preferences, Path.Combine(tempRoot1, "cache"))
                {
                    Clock = clock1,
                    ViewportPresentationAwaiter = (viewport, requestPresentation, _) =>
                    {
                        Assert.False(viewport.IsSuspended);
                        Assert.Equal(EditorStartupPhase.InitializingViewport, app1!.Phase);
                        clock1.Milliseconds = 150;
                        requestPresentation();
                        return Task.CompletedTask;
                    }
                };

                EditorStartupApplication.Start(desktop1, configuration);
                app1 = EditorStartupApplication.Current!;
                app1.StartupWindow.Show();
                clock1.Milliseconds = 40;
                PumpFrames(app1.StartupWindow);
                await PumpUntilAsync(() => app1.Phase == EditorStartupPhase.Ready, app1.StartupWindow);

                var metrics1 = app1.Metrics;
                Assert.Equal(1, metrics1.GpuInitializationTriggerCount);
                Assert.False(metrics1.GpuInitializedBeforeViewportPhase);
            }
            finally
            {
                CleanupStartup(app1, desktop1);
                DeleteTempDirectory(tempRoot1);
            }

            // Case 2: Premature non-suspended editor Show() during CreatingEditor must flag GpuInitializedBeforeViewportPhase=true.
            string tempRoot2 = CreateTempDirectory("gpu-early-phase");
            var desktop2 = new TestDesktopLifetime();
            EditorStartupApplication? app2 = null;
            try
            {
                var clock2 = new StartupFrameClock();
                var preferences = new EditorPreferences
                {
                    Language = "zh-CN",
                    ThemeIndex = 0,
                    AutoCheckUpdates = false,
                    RecoveryDirectory = Path.Combine(tempRoot2, "recovery")
                };
                var configuration = new EditorStartupConfiguration(preferences, Path.Combine(tempRoot2, "cache"))
                {
                    Clock = clock2,
                    PrepareEditorForHost = preparedEditor =>
                    {
                        Assert.Equal(EditorStartupPhase.CreatingEditor, app2!.Phase);
                        preparedEditor.Show();
                    },
                    ViewportPresentationAwaiter = (_, _, _) => Task.CompletedTask
                };

                EditorStartupApplication.Start(desktop2, configuration);
                app2 = EditorStartupApplication.Current!;
                app2.StartupWindow.Show();
                clock2.Milliseconds = 40;
                PumpFrames(app2.StartupWindow);
                await PumpUntilAsync(() => app2.Phase == EditorStartupPhase.Ready, app2.StartupWindow);

                var metrics2 = app2.Metrics;
                Assert.Equal(1, metrics2.GpuInitializationTriggerCount);
                Assert.True(metrics2.GpuInitializedBeforeViewportPhase);
            }
            finally
            {
                CleanupStartup(app2, desktop2);
                DeleteTempDirectory(tempRoot2);
            }

            // Case 3: Direct EditorViewportHost.RendererInitializationStarted observation catches both early and in-phase renderer creation.
            foreach (EditorStartupPhase phase in new[] { EditorStartupPhase.CreatingEditor, EditorStartupPhase.InitializingViewport })
            {
                var clock = new StartupFrameClock();
                var recorder = new EditorStartupMetricsRecorder(clock, 1.0);
                recorder.RecordPhase(phase);
                var initialized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var host = new EditorViewportHost(() => (128, 128), _ => new MinimalViewportRenderer());
                host.RendererInitializationStarted += () =>
                {
                    recorder.RecordGpuInitializationTrigger();
                    initialized.TrySetResult();
                };
                host.RequestRender();
                await PumpUntilAsync(() => initialized.Task.IsCompleted, new Window());

                var snapshot = recorder.Snapshot();
                Assert.Equal(1, snapshot.GpuInitializationTriggerCount);
                Assert.Equal(phase != EditorStartupPhase.InitializingViewport, snapshot.GpuInitializedBeforeViewportPhase);
            }
            return true;
        }, Token);

    [Fact]
    public void ControlledConfigurationIgnoresMetricsEnvironmentVariableAndExportAbsorbsWriteFailures()
    {
        string tempRoot = CreateTempDirectory("env-isolation");
        string envPath = Path.Combine(tempRoot, "env-metrics.json");
        string? previousEnv = Environment.GetEnvironmentVariable(EditorStartupMetricsRecorder.EnvironmentOutputPathVariable);
        try
        {
            Environment.SetEnvironmentVariable(EditorStartupMetricsRecorder.EnvironmentOutputPathVariable, envPath);

            var preferences = new EditorPreferences
            {
                AutoCheckUpdates = false,
                RecoveryDirectory = Path.Combine(tempRoot, "recovery")
            };
            var controlledWithoutPath = new EditorStartupConfiguration(preferences, Path.Combine(tempRoot, "cache"));
            Assert.Null(EditorStartupApplication.ResolveMetricsOutputPath(controlledWithoutPath));

            string explicitPath = Path.Combine(tempRoot, "explicit.json");
            var controlledWithPath = controlledWithoutPath with { MetricsOutputPath = explicitPath };
            Assert.Equal(explicitPath, EditorStartupApplication.ResolveMetricsOutputPath(controlledWithPath));

            Assert.Equal(envPath, EditorStartupApplication.ResolveMetricsOutputPath(configuration: null));

            // Writing to an existing directory path must be absorbed cleanly without throwing.
            var snapshot = new EditorStartupMetricsRecorder(new StartupFrameClock(), 1.0).Snapshot();
            Assert.False(EditorStartupMetricsRecorder.TryWriteDiagnosticJson(tempRoot, snapshot));
            Assert.False(EditorStartupMetricsRecorder.TryWriteDiagnosticJson("   ", snapshot));
            Assert.False(File.Exists(envPath));
        }
        finally
        {
            Environment.SetEnvironmentVariable(EditorStartupMetricsRecorder.EnvironmentOutputPathVariable, previousEnv);
            DeleteTempDirectory(tempRoot);
        }
    }

    [Theory]
    [InlineData("Ready")]
    [InlineData("Failed")]
    [InlineData("Cancelled")]
    public async Task DiagnosticMetricsExportRunsOffUiThreadAcrossReadyFailedAndCancelledPaths(string terminalPhaseName) =>
        await session.Dispatch(async () =>
        {
            var expectedPhase = Enum.Parse<EditorStartupPhase>(terminalPhaseName);
            string tempRoot = CreateTempDirectory($"off-ui-export-{terminalPhaseName.ToLowerInvariant()}");
            string metricsPath = Path.Combine(tempRoot, "nested", "startup-metrics.json");
            int uiThreadId = Environment.CurrentManagedThreadId;
            var clock = new StartupFrameClock();
            var desktop = new TestDesktopLifetime();
            var viewportGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var writerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowWriteFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int writeCallCount = 0;
            int writerThreadId = -1;
            bool writerHadUiAccess = true;
            EditorStartupApplication? app = null;

            try
            {
                var preferences = new EditorPreferences
                {
                    Language = "zh-CN",
                    ThemeIndex = 0,
                    AutoCheckUpdates = false,
                    RecoveryDirectory = Path.Combine(tempRoot, "recovery")
                };
                var configuration = new EditorStartupConfiguration(preferences, Path.Combine(tempRoot, "cache"))
                {
                    Clock = clock,
                    MetricsOutputPath = metricsPath,
                    PrepareEditorForHost = preparedEditor =>
                        preparedEditor.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true,
                    ViewportPresentationAwaiter = async (_, _, cancellationToken) =>
                    {
                        await viewportGate.Task.WaitAsync(cancellationToken);
                        if (expectedPhase == EditorStartupPhase.Failed)
                            throw new InvalidOperationException("Simulated viewport failure for off-UI export test.");
                    }
                };

                EditorStartupApplication.Start(desktop, configuration);
                app = EditorStartupApplication.Current!;
                Assert.Equal(EditorStartupApplication.DefaultMetricsExportShutdownTimeout, app.MetricsExportShutdownTimeoutForTesting);
                app.MetricsExportShutdownTimeoutForTesting = PumpTimeout;
                bool shutdownOnUiThread = false;
                bool exportCompletedAtShutdown = false;
                bool metricsFileExistedAtShutdown = false;
                string? metricsJsonAtShutdown = null;
                desktop.OnShutdown = _ =>
                {
                    shutdownOnUiThread = Dispatcher.UIThread.CheckAccess();
                    exportCompletedAtShutdown = app.MetricsExportTask.IsCompletedSuccessfully;
                    metricsFileExistedAtShutdown = File.Exists(metricsPath);
                    if (metricsFileExistedAtShutdown)
                        metricsJsonAtShutdown = File.ReadAllText(metricsPath);
                };
                app.MetricsWriterForTesting = (destination, snapshot) =>
                {
                    Interlocked.Increment(ref writeCallCount);
                    Volatile.Write(ref writerThreadId, Environment.CurrentManagedThreadId);
                    Volatile.Write(ref writerHadUiAccess, Dispatcher.UIThread.CheckAccess());
                    writerStarted.TrySetResult();
                    Assert.True(allowWriteFinish.Task.Wait(PumpTimeout), "Timed out waiting for test export release gate.");
                    return EditorStartupMetricsRecorder.TryWriteDiagnosticJson(destination, snapshot);
                };

                app.StartupWindow.Show();
                clock.Milliseconds = 60;
                PumpFrames(app.StartupWindow);

                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.InitializingViewport, app.StartupWindow);
                clock.Milliseconds = 240;

                if (expectedPhase == EditorStartupPhase.Cancelled)
                    app.StartupWindow.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
                else
                    viewportGate.TrySetResult();

                await PumpUntilAsync(() => app.Phase == expectedPhase, app.StartupWindow);
                await writerStarted.Task.WaitAsync(PumpTimeout, Token);

                // While simulated disk I/O is blocked on the background worker, the UI thread stays responsive.
                Assert.False(app.MetricsExportTask.IsCompleted);
                bool uiResponsiveWhileExportBlocked = false;
                await Dispatcher.UIThread.InvokeAsync(() => uiResponsiveWhileExportBlocked = true);
                Assert.True(uiResponsiveWhileExportBlocked);

                if (expectedPhase == EditorStartupPhase.Ready)
                {
                    Assert.Same(app.EditorWindow, desktop.MainWindow);
                    Assert.False(app.StartupWindow.IsVisible);
                    Assert.Equal(0, desktop.ShutdownCount);
                }
                else if (expectedPhase == EditorStartupPhase.Failed)
                {
                    Assert.True(app.StartupWindow.FindControl<StackPanel>("FailureContent")!.IsVisible);
                    // Closing the failure dialog while export is still running must stay responsive,
                    // never export twice, and defer shutdown until the in-flight export completes.
                    app.StartupWindow.Close();
                    Dispatcher.UIThread.RunJobs();
                    bool uiResponsiveAfterFailureClose = false;
                    await Dispatcher.UIThread.InvokeAsync(() => uiResponsiveAfterFailureClose = true);
                    Assert.True(uiResponsiveAfterFailureClose);
                    Assert.Equal(0, desktop.ShutdownCount);
                }
                else
                {
                    Assert.False(app.StartupWindow.IsVisible);
                    Dispatcher.UIThread.RunJobs();
                    bool uiResponsiveAfterCancel = false;
                    await Dispatcher.UIThread.InvokeAsync(() => uiResponsiveAfterCancel = true);
                    Assert.True(uiResponsiveAfterCancel);
                    Assert.Equal(0, desktop.ShutdownCount);
                }

                allowWriteFinish.TrySetResult();
                await app.MetricsExportTask.WaitAsync(PumpTimeout, Token);
                if (expectedPhase != EditorStartupPhase.Ready)
                {
                    await PumpUntilAsync(() => desktop.ShutdownCount == 1, app.StartupWindow);
                    await app.ShutdownCoordinationTask.WaitAsync(PumpTimeout, Token);
                    Assert.Equal(1, desktop.ShutdownCount);
                    Assert.Equal(expectedPhase == EditorStartupPhase.Failed ? 1 : 0, desktop.LastExitCode);
                    Assert.True(shutdownOnUiThread);
                    Assert.True(exportCompletedAtShutdown);
                    Assert.True(metricsFileExistedAtShutdown);
                    Assert.NotNull(metricsJsonAtShutdown);
                    using var docAtShutdown = AssertSanitizedDiagnosticJson(metricsJsonAtShutdown!, tempRoot);
                    Assert.Equal(terminalPhaseName, docAtShutdown.RootElement.GetProperty("finalPhase").GetString());
                }

                Assert.Equal(TaskStatus.RanToCompletion, app.MetricsExportTask.Status);
                Assert.Equal(1, Volatile.Read(ref writeCallCount));
                Assert.NotEqual(uiThreadId, Volatile.Read(ref writerThreadId));
                Assert.False(Volatile.Read(ref writerHadUiAccess));
                Assert.True(File.Exists(metricsPath));

                string jsonText = File.ReadAllText(metricsPath);
                using var doc = AssertSanitizedDiagnosticJson(jsonText, tempRoot);
                Assert.Equal(terminalPhaseName, doc.RootElement.GetProperty("finalPhase").GetString());
                return true;
            }
            finally
            {
                allowWriteFinish.TrySetResult();
                if (app is not null)
                {
                    await app.MetricsExportTask.WaitAsync(PumpTimeout, Token);
                    await app.ShutdownCoordinationTask.WaitAsync(PumpTimeout, Token);
                }
                CleanupStartup(app, desktop);
                DeleteTempDirectory(tempRoot);
            }
        }, Token);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DiagnosticMetricsExportFailuresDoNotBlockUiOrSurfaceUnobservedExceptions(bool throwFromWriter) =>
        await session.Dispatch(async () =>
        {
            string tempRoot = CreateTempDirectory(throwFromWriter ? "export-throw" : "export-dir-fail");
            // Pointing at an existing directory guarantees a real file-write failure without spawning external processes.
            string destinationPath = throwFromWriter ? Path.Combine(tempRoot, "throws.json") : tempRoot;
            int uiThreadId = Environment.CurrentManagedThreadId;
            var clock = new StartupFrameClock();
            var desktop = new TestDesktopLifetime();
            int writeCallCount = 0;
            int writerThreadId = -1;
            bool writerHadUiAccess = true;
            var unobservedErrors = new List<Exception>();
            void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
            {
                lock (unobservedErrors) unobservedErrors.Add(args.Exception);
                args.SetObserved();
            }

            TaskScheduler.UnobservedTaskException += OnUnobserved;
            EditorStartupApplication? app = null;
            try
            {
                var preferences = new EditorPreferences
                {
                    Language = "zh-CN",
                    ThemeIndex = 0,
                    AutoCheckUpdates = false,
                    RecoveryDirectory = Path.Combine(tempRoot, "recovery")
                };
                var configuration = new EditorStartupConfiguration(preferences, Path.Combine(tempRoot, "cache"))
                {
                    Clock = clock,
                    MetricsOutputPath = destinationPath,
                    PrepareEditorForHost = preparedEditor =>
                        preparedEditor.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true,
                    ViewportPresentationAwaiter = (_, _, _) =>
                    {
                        clock.Milliseconds = 160;
                        return Task.CompletedTask;
                    }
                };

                EditorStartupApplication.Start(desktop, configuration);
                app = EditorStartupApplication.Current!;
                app.MetricsWriterForTesting = (path, snapshot) =>
                {
                    Interlocked.Increment(ref writeCallCount);
                    Volatile.Write(ref writerThreadId, Environment.CurrentManagedThreadId);
                    Volatile.Write(ref writerHadUiAccess, Dispatcher.UIThread.CheckAccess());
                    if (throwFromWriter) throw new IOException("Simulated diagnostic metrics write failure.");
                    return EditorStartupMetricsRecorder.TryWriteDiagnosticJson(path, snapshot);
                };

                app.StartupWindow.Show();
                clock.Milliseconds = 50;
                PumpFrames(app.StartupWindow);

                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.Ready, app.StartupWindow);
                await app.MetricsExportTask.WaitAsync(PumpTimeout, Token);

                Assert.Same(app.EditorWindow, desktop.MainWindow);
                Assert.False(app.StartupWindow.IsVisible);
                Assert.Equal(TaskStatus.RanToCompletion, app.MetricsExportTask.Status);
                Assert.False(app.MetricsExportTask.IsFaulted);
                Assert.Equal(1, Volatile.Read(ref writeCallCount));
                Assert.NotEqual(uiThreadId, Volatile.Read(ref writerThreadId));
                Assert.False(Volatile.Read(ref writerHadUiAccess));

                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                lock (unobservedErrors)
                    Assert.DoesNotContain(unobservedErrors, e => e.ToString().Contains("Simulated diagnostic metrics write failure.", StringComparison.Ordinal));
                return true;
            }
            finally
            {
                if (app is not null) await app.MetricsExportTask.WaitAsync(PumpTimeout, Token);
                TaskScheduler.UnobservedTaskException -= OnUnobserved;
                CleanupStartup(app, desktop);
                DeleteTempDirectory(tempRoot);
            }
        }, Token);

    [Theory]
    [InlineData("Cancelled")]
    [InlineData("Failed")]
    public async Task SlowMetricsExportHitsBoundedTimeoutAndShutsDownWithoutBlockingUi(string terminalPhaseName) =>
        await session.Dispatch(async () =>
        {
            Assert.InRange(
                EditorStartupApplication.DefaultMetricsExportShutdownTimeout,
                TimeSpan.FromMilliseconds(250),
                TimeSpan.FromSeconds(5));

            var expectedPhase = Enum.Parse<EditorStartupPhase>(terminalPhaseName);
            string tempRoot = CreateTempDirectory($"slow-export-timeout-{terminalPhaseName.ToLowerInvariant()}");
            string metricsPath = Path.Combine(tempRoot, "slow-metrics.json");
            var clock = new StartupFrameClock();
            var desktop = new TestDesktopLifetime();
            var viewportGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var writerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowWriteFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int writeCallCount = 0;
            bool shutdownOnUiThread = false;
            var unobservedErrors = new List<Exception>();
            void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
            {
                lock (unobservedErrors) unobservedErrors.Add(args.Exception);
                args.SetObserved();
            }

            TaskScheduler.UnobservedTaskException += OnUnobserved;
            EditorStartupApplication? app = null;
            try
            {
                var preferences = new EditorPreferences
                {
                    Language = "zh-CN",
                    ThemeIndex = 0,
                    AutoCheckUpdates = false,
                    RecoveryDirectory = Path.Combine(tempRoot, "recovery")
                };
                var configuration = new EditorStartupConfiguration(preferences, Path.Combine(tempRoot, "cache"))
                {
                    Clock = clock,
                    MetricsOutputPath = metricsPath,
                    PrepareEditorForHost = preparedEditor =>
                        preparedEditor.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true,
                    ViewportPresentationAwaiter = async (_, _, cancellationToken) =>
                    {
                        await viewportGate.Task.WaitAsync(cancellationToken);
                        if (expectedPhase == EditorStartupPhase.Failed)
                            throw new InvalidOperationException("Simulated viewport failure for slow export timeout test.");
                    }
                };

                EditorStartupApplication.Start(desktop, configuration);
                app = EditorStartupApplication.Current!;
                app.MetricsExportShutdownTimeoutForTesting = TimeSpan.FromMilliseconds(100);
                desktop.OnShutdown = _ => shutdownOnUiThread = Dispatcher.UIThread.CheckAccess();
                app.MetricsWriterForTesting = (destination, snapshot) =>
                {
                    Interlocked.Increment(ref writeCallCount);
                    writerStarted.TrySetResult();
                    Assert.True(allowWriteFinish.Task.Wait(PumpTimeout), "Timed out waiting to release blocked slow writer.");
                    return EditorStartupMetricsRecorder.TryWriteDiagnosticJson(destination, snapshot);
                };

                app.StartupWindow.Show();
                clock.Milliseconds = 60;
                PumpFrames(app.StartupWindow);

                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.InitializingViewport, app.StartupWindow);
                clock.Milliseconds = 240;

                if (expectedPhase == EditorStartupPhase.Cancelled)
                {
                    app.StartupWindow.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
                    await PumpUntilAsync(() => app.Phase == EditorStartupPhase.Cancelled, app.StartupWindow);
                    await writerStarted.Task.WaitAsync(PumpTimeout, Token);
                }
                else
                {
                    viewportGate.TrySetResult();
                    await PumpUntilAsync(() => app.Phase == EditorStartupPhase.Failed, app.StartupWindow);
                    await writerStarted.Task.WaitAsync(PumpTimeout, Token);
                    app.StartupWindow.Close();
                    Dispatcher.UIThread.RunJobs();
                }

                // UI thread stays responsive and shutdown proceeds after the bounded timeout without waiting forever.
                bool uiResponsive = false;
                await Dispatcher.UIThread.InvokeAsync(() => uiResponsive = true);
                Assert.True(uiResponsive);

                await PumpUntilAsync(() => desktop.ShutdownCount == 1, app.StartupWindow);
                await app.ShutdownCoordinationTask.WaitAsync(PumpTimeout, Token);

                Assert.False(app.MetricsExportTask.IsCompleted);
                Assert.Equal(1, desktop.ShutdownCount);
                Assert.Equal(expectedPhase == EditorStartupPhase.Failed ? 1 : 0, desktop.LastExitCode);
                Assert.True(shutdownOnUiThread);
                Assert.Equal(TaskStatus.RanToCompletion, app.ShutdownCoordinationTask.Status);

                // Completing the slow writer after timeout must never trigger a second shutdown or unobserved errors.
                allowWriteFinish.TrySetResult();
                await app.MetricsExportTask.WaitAsync(PumpTimeout, Token);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1, desktop.ShutdownCount);
                Assert.Equal(1, Volatile.Read(ref writeCallCount));

                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                lock (unobservedErrors) Assert.Empty(unobservedErrors);
                return true;
            }
            finally
            {
                allowWriteFinish.TrySetResult();
                if (app is not null)
                {
                    await app.MetricsExportTask.WaitAsync(PumpTimeout, Token);
                    await app.ShutdownCoordinationTask.WaitAsync(PumpTimeout, Token);
                }
                TaskScheduler.UnobservedTaskException -= OnUnobserved;
                CleanupStartup(app, desktop);
                DeleteTempDirectory(tempRoot);
            }
        }, Token);

    [Fact]
    public async Task ExternalLifetimeExitCancelsPendingMetricsExportShutdownWaitWithoutDuplicateShutdown() =>
        await session.Dispatch(async () =>
        {
            string tempRoot = CreateTempDirectory("external-exit-wait");
            string metricsPath = Path.Combine(tempRoot, "external-exit.json");
            var clock = new StartupFrameClock();
            var desktop = new TestDesktopLifetime();
            var viewportGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var writerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowWriteFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int writeCallCount = 0;
            EditorStartupApplication? app = null;

            try
            {
                var preferences = new EditorPreferences
                {
                    Language = "zh-CN",
                    ThemeIndex = 0,
                    AutoCheckUpdates = false,
                    RecoveryDirectory = Path.Combine(tempRoot, "recovery")
                };
                var configuration = new EditorStartupConfiguration(preferences, Path.Combine(tempRoot, "cache"))
                {
                    Clock = clock,
                    MetricsOutputPath = metricsPath,
                    PrepareEditorForHost = preparedEditor =>
                        preparedEditor.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true,
                    ViewportPresentationAwaiter = (_, _, cancellationToken) =>
                        viewportGate.Task.WaitAsync(cancellationToken)
                };

                EditorStartupApplication.Start(desktop, configuration);
                app = EditorStartupApplication.Current!;
                app.MetricsExportShutdownTimeoutForTesting = PumpTimeout;
                app.MetricsWriterForTesting = (destination, snapshot) =>
                {
                    Interlocked.Increment(ref writeCallCount);
                    writerStarted.TrySetResult();
                    Assert.True(allowWriteFinish.Task.Wait(PumpTimeout), "Timed out waiting to release blocked writer.");
                    return EditorStartupMetricsRecorder.TryWriteDiagnosticJson(destination, snapshot);
                };

                app.StartupWindow.Show();
                clock.Milliseconds = 50;
                PumpFrames(app.StartupWindow);

                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.InitializingViewport, app.StartupWindow);
                app.StartupWindow.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.None, null);
                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.Cancelled, app.StartupWindow);
                await writerStarted.Task.WaitAsync(PumpTimeout, Token);

                Assert.Equal(0, desktop.ShutdownCount);
                Assert.False(app.ShutdownCoordinationTask.IsCompleted);

                // Platform exit terminates the pending wait promptly and prevents a redundant Shutdown call.
                desktop.RaiseExternalExit(0);
                await app.ShutdownCoordinationTask.WaitAsync(TimeSpan.FromSeconds(2), Token);
                Assert.Equal(TaskStatus.RanToCompletion, app.ShutdownCoordinationTask.Status);

                allowWriteFinish.TrySetResult();
                await app.MetricsExportTask.WaitAsync(PumpTimeout, Token);
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(0, desktop.ShutdownCount);
                Assert.Equal(1, Volatile.Read(ref writeCallCount));
                return true;
            }
            finally
            {
                allowWriteFinish.TrySetResult();
                if (app is not null)
                {
                    await app.MetricsExportTask.WaitAsync(PumpTimeout, Token);
                    await app.ShutdownCoordinationTask.WaitAsync(PumpTimeout, Token);
                }
                CleanupStartup(app, desktop);
                DeleteTempDirectory(tempRoot);
            }
        }, Token);

    [Fact]
    public async Task LiveReducedMotionToggleDuringStartupUpdatesMetricsSnapshot() =>
        await session.Dispatch(async () =>
        {
            string tempRoot = CreateTempDirectory("live-reduced-motion");
            var clock = new StartupFrameClock();
            var desktop = new TestDesktopLifetime();
            var presentGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EditorStartupApplication? app = null;

            try
            {
                var preferences = new EditorPreferences
                {
                    Language = "zh-CN",
                    ThemeIndex = 0,
                    AutoCheckUpdates = false,
                    RecoveryDirectory = Path.Combine(tempRoot, "recovery")
                };
                var configuration = new EditorStartupConfiguration(preferences, Path.Combine(tempRoot, "cache"))
                {
                    Clock = clock,
                    PrepareEditorForHost = preparedEditor =>
                        preparedEditor.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true,
                    ViewportPresentationAwaiter = (_, _, cancellationToken) =>
                        presentGate.Task.WaitAsync(cancellationToken)
                };

                EditorStartupApplication.Start(desktop, configuration);
                app = EditorStartupApplication.Current!;
                bool clientAnimationsAllowed = true;
                using var overrideScope = EditorMotionPreferences.OverrideClientAnimationsForTesting(
                    app.StartupWindow, _ => clientAnimationsAllowed);

                app.StartupWindow.Show();
                clock.Milliseconds = 60;
                PumpFrames(app.StartupWindow);

                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.InitializingViewport, app.StartupWindow);
                Assert.False(app.Metrics.ReducedMotionActive);
                Assert.True(app.StartupWindow.BrandMotion.IsPlaying);

                // Toggle reduced motion on mid-startup -> metrics reflect active reduced motion immediately.
                clock.Milliseconds = 240;
                clientAnimationsAllowed = false;
                EditorMotionPreferences.NotifySettingsChangedForTesting(app.StartupWindow);

                Assert.True(app.StartupWindow.IsReducedMotionActive);
                Assert.False(app.StartupWindow.BrandMotion.IsPlaying);
                Assert.True(app.Metrics.ReducedMotionActive);

                clock.Milliseconds = 400;
                presentGate.TrySetResult();
                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.Ready, app.StartupWindow);
                Assert.True(app.Metrics.ReducedMotionActive);
                return true;
            }
            finally
            {
                CleanupStartup(app, desktop);
                DeleteTempDirectory(tempRoot);
            }
        }, Token);

    [Fact]
    public async Task StartupUpdateReviewRecordsFirstInteractiveBeforeEditorReady() =>
        await session.Dispatch(async () =>
        {
            string tempRoot = CreateTempDirectory("update-review");
            var clock = new StartupFrameClock();
            var desktop = new TestDesktopLifetime();
            EditorStartupApplication? app = null;

            try
            {
                var preferences = new EditorPreferences
                {
                    Language = "zh-CN",
                    ThemeIndex = 0,
                    AutoCheckUpdates = true,
                    RecoveryDirectory = Path.Combine(tempRoot, "recovery")
                };
                var configuration = new EditorStartupConfiguration(preferences, Path.Combine(tempRoot, "cache"))
                {
                    Clock = clock,
                    PrepareEditorForHost = preparedEditor =>
                        preparedEditor.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true,
                    ViewportPresentationAwaiter = (_, _, _) =>
                    {
                        clock.Milliseconds = 320;
                        return Task.CompletedTask;
                    }
                };
                var updates = new StartupUpdateService(
                    new StartupUpdateOptions { Endpoint = new Uri("https://updates.test.invalid/feed.json") },
                    "0.1.8",
                    () => new StubUpdateMetadataSource(new StartupUpdateRelease("0.2.0", "Release notes")));

                EditorStartupApplication.StartWithUpdates(desktop, updates, configuration);
                app = EditorStartupApplication.Current!;
                app.StartupWindow.Show();
                clock.Milliseconds = 110;
                PumpFrames(app.StartupWindow);

                var continueButton = app.StartupWindow.FindControl<Button>("StartupUpdateContinue")!;
                var updateContent = app.StartupWindow.FindControl<Grid>("StartupUpdateContent")!;
                await PumpUntilAsync(
                    () => updateContent.IsVisible && updateContent.Bounds.Width > 0 && app.Metrics.FirstInteractiveMilliseconds is not null,
                    app.StartupWindow);

                var duringReview = app.Metrics;
                Assert.Equal(EditorStartupInteractiveSource.StartupUpdateReview, duringReview.FirstInteractiveSource);
                Assert.NotNull(duringReview.FirstInteractiveMilliseconds);
                Assert.Equal(0, duringReview.GpuInitializationTriggerCount);

                continueButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.Ready, app.StartupWindow);

                var finalMetrics = app.Metrics;
                Assert.Equal(EditorStartupPhase.Ready, finalMetrics.FinalPhase);
                Assert.Equal(EditorStartupInteractiveSource.StartupUpdateReview, finalMetrics.FirstInteractiveSource);
                Assert.Equal(duringReview.FirstInteractiveMilliseconds, finalMetrics.FirstInteractiveMilliseconds);
                Assert.True(finalMetrics.FirstInteractiveMilliseconds!.Value < finalMetrics.EditorReadyMilliseconds!.Value);
                return true;
            }
            finally
            {
                CleanupStartup(app, desktop);
                DeleteTempDirectory(tempRoot);
            }
        }, Token);

    [Fact]
    public async Task SystemReducedMotionPreferenceStartsStaticAndLiveToggleInterruptsMotionWithoutReplay() =>
        await session.Dispatch(() =>
        {
            // Case 1: system reduced motion already enabled at launch.
            bool clientAnimationsAllowed = false;
            using (EditorMotionPreferences.OverrideClientAnimationsForTesting(_ => clientAnimationsAllowed))
            {
                var clock = new StartupFrameClock();
                var window = new EditorStartupWindow(clock);
                var logo = window.FindControl<Border>("BrandLogo")!;
                var signature = window.FindControl<StackPanel>("BrandSignature")!;
                var dots = window.FindControl<LoadingDots>("StartupDots")!;
                window.Show();
                try
                {
                    Assert.True(window.IsReducedMotionActive);
                    Assert.False(window.BrandMotion.IsPlaying);
                    Assert.Null(logo.Child);
                    Assert.NotNull(Assert.IsType<ImageBrush>(logo.Background).Source);
                    Assert.Equal(1d, signature.Opacity, 6);
                    LoadingClockTestDriver.AssertStopped(dots);

                    // Re-enabling system animations later must never replay entrance.
                    clientAnimationsAllowed = true;
                    EditorMotionPreferences.NotifySettingsChangedForTesting(window);
                    clock.Milliseconds = 1200;
                    using var frame = HeadlessTestHost.CaptureLayoutFrame(window);
                    Assert.False(window.BrandMotion.IsPlaying);
                    Assert.Null(logo.Child);
                    Assert.Equal(1d, signature.Opacity, 6);
                }
                finally
                {
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            }

            // Case 2: system animations initially enabled, then turned off mid-entrance.
            clientAnimationsAllowed = true;
            using (EditorMotionPreferences.OverrideClientAnimationsForTesting(_ => clientAnimationsAllowed))
            {
                var clock = new StartupFrameClock();
                var window = new EditorStartupWindow(clock);
                var logo = window.FindControl<Border>("BrandLogo")!;
                var signature = window.FindControl<StackPanel>("BrandSignature")!;
                var dots = window.FindControl<LoadingDots>("StartupDots")!;
                window.Show();
                try
                {
                    clock.Milliseconds = 1150;
                    using (var playingFrame = HeadlessTestHost.CaptureLayoutFrame(window)) { }
                    Assert.True(window.BrandMotion.IsPlaying);

                    int readsBeforeToggle = clock.Reads;
                    clientAnimationsAllowed = false;
                    EditorMotionPreferences.NotifySettingsChangedForTesting(window);

                    Assert.True(window.IsReducedMotionActive);
                    Assert.False(window.BrandMotion.IsPlaying);
                    Assert.Null(logo.Child);
                    Assert.Equal(1d, signature.Opacity, 6);
                    Assert.Equal(readsBeforeToggle, clock.Reads);
                    LoadingClockTestDriver.AssertStopped(dots);

                    clock.Milliseconds = 6400;
                    using var afterToggle = HeadlessTestHost.CaptureLayoutFrame(window);
                    Assert.False(window.BrandMotion.IsPlaying);
                    Assert.Equal(readsBeforeToggle, clock.Reads);
                }
                finally
                {
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            }
            return true;
        }, Token);

    [Fact]
    public async Task FirstPaintIsNotRecordedBeforeChildVisualRenderAndCompositorCommit() =>
        await session.Dispatch(async () =>
        {
            string tempRoot = CreateTempDirectory("first-paint-commit");
            var clock = new StartupFrameClock();
            var desktop = new TestDesktopLifetime();
            var presentGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EditorStartupApplication? app = null;

            try
            {
                var preferences = new EditorPreferences
                {
                    Language = "zh-CN",
                    ThemeIndex = 0,
                    AutoCheckUpdates = false,
                    RecoveryDirectory = Path.Combine(tempRoot, "recovery")
                };
                var configuration = new EditorStartupConfiguration(preferences, Path.Combine(tempRoot, "cache"))
                {
                    Clock = clock,
                    PrepareEditorForHost = preparedEditor =>
                        preparedEditor.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true,
                    ViewportPresentationAwaiter = (_, _, cancellationToken) =>
                        presentGate.Task.WaitAsync(cancellationToken)
                };

                EditorStartupApplication.Start(desktop, configuration);
                app = EditorStartupApplication.Current!;

                bool probeRendered = false;
                bool? committedDuringChildRender = null;
                double? firstPaintDuringChildRender = null;
                var probe = new RenderOrderProbeControl(() =>
                {
                    if (probeRendered) return;
                    probeRendered = true;
                    committedDuringChildRender = app.StartupWindow.IsFirstPaintCommitted;
                    firstPaintDuringChildRender = app.Metrics.FirstPaintMilliseconds;
                    clock.Milliseconds = 75;
                });
                app.StartupWindow.FindControl<StackPanel>("BrandContent")!.Children.Add(probe);

                app.StartupWindow.Show();
                clock.Milliseconds = 25;

                // Immediately after Show()/Opened (before any render pass), FirstPaint must not be recorded.
                Assert.False(probeRendered);
                Assert.False(app.StartupWindow.IsFirstPaintCommitted);
                Assert.Null(app.Metrics.FirstPaintMilliseconds);

                // Run UI-thread Render pass: Window.Render -> child Render records draw commands,
                // before the compositor renders and commits the frame.
                clock.Milliseconds = 45;
                Dispatcher.UIThread.RunJobs();

                Assert.True(probeRendered);
                Assert.Equal(false, committedDuringChildRender);
                Assert.Null(firstPaintDuringChildRender);

                // Complete compositor batch render commit -> FirstPaint is now recorded at the commit timestamp.
                await PumpUntilAsync(() => app.StartupWindow.IsFirstPaintCommitted, app.StartupWindow);

                Assert.True(app.StartupWindow.IsFirstPaintCommitted);
                Assert.Equal(75d, app.Metrics.FirstPaintMilliseconds!.Value, 3);
                return true;
            }
            finally
            {
                CleanupStartup(app, desktop);
                DeleteTempDirectory(tempRoot);
            }
        }, Token);

    [Fact]
    public async Task FirstPaintRemainsNullWhenStartupWindowNeverPaints() =>
        await session.Dispatch(async () =>
        {
            string tempRoot = CreateTempDirectory("first-paint-unpainted");
            var clock = new StartupFrameClock();
            var desktop = new TestDesktopLifetime();
            var presentGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EditorStartupApplication? app = null;

            try
            {
                var preferences = new EditorPreferences
                {
                    Language = "zh-CN",
                    ThemeIndex = 0,
                    AutoCheckUpdates = false,
                    RecoveryDirectory = Path.Combine(tempRoot, "recovery")
                };
                var configuration = new EditorStartupConfiguration(preferences, Path.Combine(tempRoot, "cache"))
                {
                    Clock = clock,
                    PrepareEditorForHost = preparedEditor =>
                        preparedEditor.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true,
                    ViewportPresentationAwaiter = (_, _, cancellationToken) =>
                        presentGate.Task.WaitAsync(cancellationToken)
                };

                EditorStartupApplication.Start(desktop, configuration);
                app = EditorStartupApplication.Current!;
                app.StartupWindow.Opened += (_, _) => app.StartupWindow.Hide();

                app.StartupWindow.Show();
                clock.Milliseconds = 60;
                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.InitializingViewport, app.StartupWindow);

                // YieldToStartupFrameAsync must never fabricate FirstPaint when the startup window never rendered.
                Assert.False(app.StartupWindow.IsFirstPaintCommitted);
                Assert.Null(app.Metrics.FirstPaintMilliseconds);
                return true;
            }
            finally
            {
                CleanupStartup(app, desktop);
                DeleteTempDirectory(tempRoot);
            }
        }, Token);

    [Fact]
    public async Task EditorReadyAndFirstInteractiveWaitForSplashCloseVisibleEditorCommitAndUiInputReadiness() =>
        await session.Dispatch(async () =>
        {
            string tempRoot = CreateTempDirectory("ready-interactive-timing");
            var clock = new StartupFrameClock();
            var desktop = new TestDesktopLifetime();
            var presentGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EditorStartupApplication? app = null;

            try
            {
                var preferences = new EditorPreferences
                {
                    Language = "zh-CN",
                    ThemeIndex = 0,
                    AutoCheckUpdates = false,
                    RecoveryDirectory = Path.Combine(tempRoot, "recovery")
                };
                var configuration = new EditorStartupConfiguration(preferences, Path.Combine(tempRoot, "cache"))
                {
                    Clock = clock,
                    PrepareEditorForHost = preparedEditor =>
                        preparedEditor.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true,
                    ViewportPresentationAwaiter = (_, _, cancellationToken) =>
                        presentGate.Task.WaitAsync(cancellationToken)
                };

                EditorStartupApplication.Start(desktop, configuration);
                app = EditorStartupApplication.Current!;

                bool renderWorkExecuted = false;
                bool? splashVisibleAtReady = null;
                bool? editorVisibleAtReady = null;
                bool? renderWorkDoneAtReady = null;
                EditorStartupMetricsSnapshot? snapshotAtReady = null;

                app.Changed += (_, _) =>
                {
                    if (app.Phase != EditorStartupPhase.Ready) return;
                    splashVisibleAtReady = app.StartupWindow.IsVisible;
                    editorVisibleAtReady = app.EditorWindow?.IsVisible ?? false;
                    renderWorkDoneAtReady = renderWorkExecuted;
                    snapshotAtReady = app.Metrics;
                };

                app.StartupWindow.Show();
                clock.Milliseconds = 40;
                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.InitializingViewport, app.StartupWindow);
                Assert.Equal(40d, app.Metrics.FirstPaintMilliseconds!.Value, 3);
                Assert.Null(app.Metrics.FirstInteractiveMilliseconds);
                Assert.Null(app.Metrics.EditorReadyMilliseconds);

                // Queue higher-priority render work on the UI thread when editor activates/renders;
                // FirstInteractive/EditorReady must not be stamped until splash closes, editor is visible & committed,
                // and UI thread reaches DispatcherPriority.Input readiness.
                app.EditorWindow!.Opened += (_, _) =>
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        renderWorkExecuted = true;
                        clock.Milliseconds = 240;
                    }, DispatcherPriority.Render);
                };

                clock.Milliseconds = 180;
                presentGate.TrySetResult();
                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.Ready, app.StartupWindow);

                Assert.Equal(false, splashVisibleAtReady);
                Assert.Equal(true, editorVisibleAtReady);
                Assert.Equal(true, renderWorkDoneAtReady);
                Assert.NotNull(snapshotAtReady);
                Assert.Equal(40d, snapshotAtReady!.FirstPaintMilliseconds!.Value, 3);
                Assert.Equal(180d, snapshotAtReady.ViewportFirstPresentationMilliseconds!.Value, 3);
                Assert.Equal(EditorStartupInteractiveSource.EditorReady, snapshotAtReady.FirstInteractiveSource);
                Assert.Equal(240d, snapshotAtReady.FirstInteractiveMilliseconds!.Value, 3);
                Assert.Equal(240d, snapshotAtReady.EditorReadyMilliseconds!.Value, 3);
                Assert.Equal(240d, snapshotAtReady.TotalElapsedMilliseconds, 3);
                Assert.True(snapshotAtReady.FirstPaintMilliseconds.Value < snapshotAtReady.ViewportFirstPresentationMilliseconds.Value);
                Assert.True(snapshotAtReady.ViewportFirstPresentationMilliseconds.Value < snapshotAtReady.FirstInteractiveMilliseconds.Value);

                // Confirm the visible editor actually accepts UI input after Ready.
                bool editorKeyDelivered = false;
                app.EditorWindow!.AddHandler(InputElement.KeyDownEvent, (_, args) =>
                {
                    if (args.Key == Key.F12) editorKeyDelivered = true;
                }, RoutingStrategies.Tunnel);
                app.EditorWindow.KeyPress(Key.F12, RawInputModifiers.None, PhysicalKey.None, null);
                Assert.True(editorKeyDelivered);
                return true;
            }
            finally
            {
                CleanupStartup(app, desktop);
                DeleteTempDirectory(tempRoot);
            }
        }, Token);

    [Fact]
    public async Task RenderEngineSelectionDialogRecordsFirstInteractiveOnlyAfterOpenRenderAndInputReadiness() =>
        await session.Dispatch(async () =>
        {
            string tempRoot = CreateTempDirectory("selection-dialog-timing");
            var clock = new StartupFrameClock();
            var desktop = new TestDesktopLifetime();
            EditorStartupApplication? app = null;

            try
            {
                var preferences = new EditorPreferences
                {
                    Language = "zh-CN",
                    ThemeIndex = 0,
                    AutoCheckUpdates = false,
                    RecoveryDirectory = Path.Combine(tempRoot, "recovery")
                };
                var configuration = new EditorStartupConfiguration(preferences, Path.Combine(tempRoot, "cache"))
                {
                    Clock = clock,
                    PromptForRenderEngine = true,
                    PrepareEditorForHost = preparedEditor =>
                        preparedEditor.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true,
                    ViewportPresentationAwaiter = (_, _, _) =>
                    {
                        clock.Milliseconds = 260;
                        return Task.CompletedTask;
                    }
                };

                EditorStartupApplication.Start(desktop, configuration);
                app = EditorStartupApplication.Current!;

                double? interactiveWhenPhaseEntered = double.NaN;
                app.Changed += (_, _) =>
                {
                    if (app.Phase == EditorStartupPhase.ChoosingRenderEngine)
                    {
                        clock.Milliseconds = 120;
                        interactiveWhenPhaseEntered = app.Metrics.FirstInteractiveMilliseconds;
                    }
                };

                app.StartupWindow.Show();
                clock.Milliseconds = 45;

                // Wait until the real EditorRenderEngineSelectionWindow is owned by StartupWindow,
                // without prematurely recording FirstInteractive before the dialog renders and reaches input readiness.
                EditorRenderEngineSelectionWindow? selectionDialog = null;
                double? interactiveBeforeDialogRender = double.NaN;
                bool dialogOpenedObserved = false;
                var deadline = DateTime.UtcNow + PumpTimeout;
                while (selectionDialog is null)
                {
                    if (DateTime.UtcNow > deadline)
                        throw new TimeoutException("Timed out waiting for render engine selection dialog.");
                    if (app.StartupWindow.IsVisible) app.StartupWindow.UpdateLayout();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    Dispatcher.UIThread.RunJobs(DispatcherPriority.Render);
                    selectionDialog = app.StartupWindow.OwnedWindows.OfType<EditorRenderEngineSelectionWindow>().FirstOrDefault();
                    if (selectionDialog is null)
                    {
                        Dispatcher.UIThread.RunJobs();
                        selectionDialog = app.StartupWindow.OwnedWindows.OfType<EditorRenderEngineSelectionWindow>().FirstOrDefault();
                    }
                    if (selectionDialog is not null)
                    {
                        dialogOpenedObserved = true;
                        interactiveBeforeDialogRender = app.Metrics.FirstInteractiveMilliseconds;
                        clock.Milliseconds = 165;
                        break;
                    }
                    await Task.Delay(5, Token);
                }

                Assert.Null(interactiveWhenPhaseEntered);
                Assert.True(dialogOpenedObserved);
                Assert.Null(interactiveBeforeDialogRender);

                await PumpUntilAsync(() => app.Metrics.FirstInteractiveMilliseconds is not null, selectionDialog);

                var duringDialog = app.Metrics;
                Assert.Equal(EditorStartupInteractiveSource.RenderEngineSelection, duringDialog.FirstInteractiveSource);
                Assert.Equal(165d, duringDialog.FirstInteractiveMilliseconds!.Value, 3);
                Assert.True(duringDialog.FirstPaintMilliseconds!.Value < duringDialog.FirstInteractiveMilliseconds.Value);

                var confirm = selectionDialog.FindControl<Button>("ConfirmRenderEngineButton")!;
                Assert.True(confirm.IsEffectivelyEnabled);
                confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.Ready, app.StartupWindow);

                var finalMetrics = app.Metrics;
                Assert.Equal(EditorStartupPhase.Ready, finalMetrics.FinalPhase);
                Assert.Equal(EditorStartupInteractiveSource.RenderEngineSelection, finalMetrics.FirstInteractiveSource);
                Assert.Equal(165d, finalMetrics.FirstInteractiveMilliseconds!.Value, 3);
                Assert.True(finalMetrics.FirstPaintMilliseconds!.Value < finalMetrics.FirstInteractiveMilliseconds.Value);
                Assert.True(finalMetrics.FirstInteractiveMilliseconds.Value < finalMetrics.ViewportFirstPresentationMilliseconds!.Value);
                Assert.True(finalMetrics.ViewportFirstPresentationMilliseconds.Value <= finalMetrics.EditorReadyMilliseconds!.Value);
                return true;
            }
            finally
            {
                CleanupStartup(app, desktop);
                DeleteTempDirectory(tempRoot);
            }
        }, Token);

    [Fact]
    public async Task StartupUpdateReviewRecordsFirstInteractiveOnlyAfterUpdateSurfaceRendersAndReachesInputReadiness() =>
        await session.Dispatch(async () =>
        {
            string tempRoot = CreateTempDirectory("update-review-timing");
            var clock = new StartupFrameClock();
            var desktop = new TestDesktopLifetime();
            EditorStartupApplication? app = null;

            try
            {
                var preferences = new EditorPreferences
                {
                    Language = "zh-CN",
                    ThemeIndex = 0,
                    AutoCheckUpdates = true,
                    RecoveryDirectory = Path.Combine(tempRoot, "recovery")
                };
                var configuration = new EditorStartupConfiguration(preferences, Path.Combine(tempRoot, "cache"))
                {
                    Clock = clock,
                    PrepareEditorForHost = preparedEditor =>
                        preparedEditor.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true,
                    ViewportPresentationAwaiter = (_, _, _) =>
                    {
                        clock.Milliseconds = 320;
                        return Task.CompletedTask;
                    }
                };
                var response = new TaskCompletionSource<StartupUpdateRelease?>(TaskCreationOptions.RunContinuationsAsynchronously);
                var updates = new StartupUpdateService(
                    new StartupUpdateOptions { Endpoint = new Uri("https://updates.test.invalid/feed.json") },
                    "0.1.8",
                    () => new StubUpdateMetadataSource(response.Task));

                EditorStartupApplication.StartWithUpdates(desktop, updates, configuration);
                app = EditorStartupApplication.Current!;

                var updateContent = app.StartupWindow.FindControl<Grid>("StartupUpdateContent")!;
                bool updateBecameVisible = false;
                double? interactiveWhenVisibleFlipped = double.NaN;
                EditorStartupInteractiveSource sourceWhenVisibleFlipped = EditorStartupInteractiveSource.Cancelled;
                updateContent.PropertyChanged += (_, args) =>
                {
                    if (args.Property == Visual.IsVisibleProperty && args.GetNewValue<bool>() && !updateBecameVisible)
                    {
                        updateBecameVisible = true;
                        interactiveWhenVisibleFlipped = app.Metrics.FirstInteractiveMilliseconds;
                        sourceWhenVisibleFlipped = app.Metrics.FirstInteractiveSource;
                        clock.Milliseconds = 165;
                    }
                };

                app.StartupWindow.Show();
                clock.Milliseconds = 45;
                PumpFrames(app.StartupWindow);

                // A fast response can show the update before the first paint callback. This test
                // measures two distinct surfaces, so release the response only after that commit.
                await PumpUntilAsync(() => app.StartupWindow.IsFirstPaintCommitted, app.StartupWindow);
                Assert.False(updateBecameVisible);
                Assert.Null(app.Metrics.FirstInteractiveMilliseconds);
                response.SetResult(new StartupUpdateRelease("0.2.0", "Release notes"));

                await PumpUntilAsync(() => app.Metrics.FirstInteractiveMilliseconds is not null, app.StartupWindow);

                Assert.True(updateBecameVisible);
                Assert.Null(interactiveWhenVisibleFlipped);
                Assert.Equal(EditorStartupInteractiveSource.None, sourceWhenVisibleFlipped);

                var duringReview = app.Metrics;
                Assert.Equal(EditorStartupInteractiveSource.StartupUpdateReview, duringReview.FirstInteractiveSource);
                Assert.Equal(165d, duringReview.FirstInteractiveMilliseconds!.Value, 3);
                Assert.True(duringReview.FirstPaintMilliseconds!.Value < duringReview.FirstInteractiveMilliseconds.Value);

                var continueButton = app.StartupWindow.FindControl<Button>("StartupUpdateContinue")!;
                continueButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.Ready, app.StartupWindow);

                var finalMetrics = app.Metrics;
                Assert.Equal(EditorStartupPhase.Ready, finalMetrics.FinalPhase);
                Assert.Equal(EditorStartupInteractiveSource.StartupUpdateReview, finalMetrics.FirstInteractiveSource);
                Assert.Equal(165d, finalMetrics.FirstInteractiveMilliseconds!.Value, 3);
                Assert.True(finalMetrics.FirstInteractiveMilliseconds.Value < finalMetrics.ViewportFirstPresentationMilliseconds!.Value);
                Assert.True(finalMetrics.ViewportFirstPresentationMilliseconds.Value <= finalMetrics.EditorReadyMilliseconds!.Value);
                return true;
            }
            finally
            {
                CleanupStartup(app, desktop);
                DeleteTempDirectory(tempRoot);
            }
        }, Token);

    [Fact]
    public async Task StartupFailureRecordsFirstInteractiveOnlyAfterFailureSurfaceRendersAndReachesInputReadiness() =>
        await session.Dispatch(async () =>
        {
            string tempRoot = CreateTempDirectory("failure-timing");
            var clock = new StartupFrameClock();
            var desktop = new TestDesktopLifetime();
            var failGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EditorStartupApplication? app = null;

            try
            {
                var preferences = new EditorPreferences
                {
                    Language = "zh-CN",
                    ThemeIndex = 0,
                    AutoCheckUpdates = false,
                    RecoveryDirectory = Path.Combine(tempRoot, "recovery")
                };
                var configuration = new EditorStartupConfiguration(preferences, Path.Combine(tempRoot, "cache"))
                {
                    Clock = clock,
                    PrepareEditorForHost = preparedEditor =>
                        preparedEditor.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true,
                    ViewportPresentationAwaiter = async (_, _, cancellationToken) =>
                    {
                        await failGate.Task.WaitAsync(cancellationToken);
                        throw new InvalidOperationException("Simulated viewport failure for timing verification");
                    }
                };

                EditorStartupApplication.Start(desktop, configuration);
                app = EditorStartupApplication.Current!;

                var failureContent = app.StartupWindow.FindControl<StackPanel>("FailureContent")!;
                bool failureBecameVisible = false;
                bool failureRenderWorkDone = false;
                bool? failureRenderWorkDoneAtFailed = null;
                EditorStartupPhase phaseWhenFailureFlipped = EditorStartupPhase.Ready;
                double? interactiveWhenFailureFlipped = double.NaN;
                failureContent.PropertyChanged += (_, args) =>
                {
                    if (args.Property == Visual.IsVisibleProperty && args.GetNewValue<bool>() && !failureBecameVisible)
                    {
                        failureBecameVisible = true;
                        phaseWhenFailureFlipped = app.Phase;
                        interactiveWhenFailureFlipped = app.Metrics.FirstInteractiveMilliseconds;
                        Dispatcher.UIThread.Post(() =>
                        {
                            failureRenderWorkDone = true;
                            clock.Milliseconds = 545;
                        }, DispatcherPriority.Render);
                    }
                };
                app.Changed += (_, _) =>
                {
                    if (app.Phase == EditorStartupPhase.Failed)
                        failureRenderWorkDoneAtFailed = failureRenderWorkDone;
                };

                app.StartupWindow.Show();
                clock.Milliseconds = 50;
                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.InitializingViewport, app.StartupWindow);

                clock.Milliseconds = 500;
                failGate.TrySetResult();
                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.Failed, app.StartupWindow);

                Assert.True(failureBecameVisible);
                Assert.NotEqual(EditorStartupPhase.Failed, phaseWhenFailureFlipped);
                Assert.Null(interactiveWhenFailureFlipped);
                Assert.Equal(true, failureRenderWorkDoneAtFailed);

                var failedMetrics = app.Metrics;
                Assert.Equal(EditorStartupPhase.Failed, failedMetrics.FinalPhase);
                Assert.Equal(EditorStartupInteractiveSource.StartupFailure, failedMetrics.FirstInteractiveSource);
                Assert.Equal(545d, failedMetrics.FirstInteractiveMilliseconds!.Value, 3);
                Assert.True(failedMetrics.FirstPaintMilliseconds!.Value < failedMetrics.FirstInteractiveMilliseconds.Value);
                return true;
            }
            finally
            {
                CleanupStartup(app, desktop);
                DeleteTempDirectory(tempRoot);
            }
        }, Token);

    [Fact]
    public void MetricsRecorderEnforcesMonotonicOrderingAcrossAllMilestonesWithoutFabricatingFirstPaint()
    {
        var clock = new StartupFrameClock { Milliseconds = 0 };
        var recorder = new EditorStartupMetricsRecorder(clock, 1.0);

        // Without RecordFirstPaint, FirstPaint must remain null even as phases progress.
        clock.Milliseconds = 30;
        recorder.RecordPhase(EditorStartupPhase.LoadingPreferences);
        Assert.Null(recorder.Snapshot().FirstPaintMilliseconds);

        // Even if the clock steps backward between milestones, recorded timestamps stay strictly monotonic.
        clock.Milliseconds = 50;
        recorder.RecordFirstPaint();
        clock.Milliseconds = 35;
        var nonTerminalSnap = recorder.Snapshot();
        Assert.Equal(50d, nonTerminalSnap.FirstPaintMilliseconds!.Value, 6);
        Assert.Equal(50d, nonTerminalSnap.TotalElapsedMilliseconds, 6);

        clock.Milliseconds = 40;
        recorder.RecordPhase(EditorStartupPhase.InitializingViewport);
        clock.Milliseconds = 35;
        recorder.RecordViewportFirstPresentation();
        clock.Milliseconds = 20;
        recorder.RecordFirstInteractive(EditorStartupInteractiveSource.EditorReady);
        clock.Milliseconds = 10;
        recorder.RecordPhase(EditorStartupPhase.Ready);

        var snap = recorder.Snapshot();
        Assert.Equal(50d, snap.FirstPaintMilliseconds!.Value, 6);
        Assert.Equal(50d, snap.ViewportFirstPresentationMilliseconds!.Value, 6);
        Assert.Equal(50d, snap.FirstInteractiveMilliseconds!.Value, 6);
        Assert.Equal(50d, snap.EditorReadyMilliseconds!.Value, 6);
        Assert.Equal(50d, snap.TotalElapsedMilliseconds, 6);
        for (int i = 1; i < snap.Phases.Count; i++)
        {
            Assert.True(snap.Phases[i].EnteredAtMilliseconds >= snap.Phases[i - 1].EnteredAtMilliseconds);
            Assert.True(snap.Phases[i - 1].DurationMilliseconds >= 0d);
        }
    }

    [Fact]
    public async Task AwaitInteractiveAndInputReadinessAbsorbUnexpectedCompositorAndDispatcherExceptions() =>
        await session.Dispatch(async () =>
        {
            var window = new Window { Width = 320, Height = 200 };
            window.Show();
            PumpFrames(window);
            try
            {
                using (EditorStartupSurfaceReadiness.OverrideProbesForTesting(
                    awaitCompositionBatch: (_, _) => Task.FromException(new InvalidOperationException("Simulated compositor fault"))))
                {
                    bool interactive = await EditorStartupSurfaceReadiness.AwaitInteractiveAsync(window, CancellationToken.None);
                    Assert.False(interactive);
                }

                using (EditorStartupSurfaceReadiness.OverrideProbesForTesting(
                    awaitCompositionBatch: (_, _) => Task.FromCanceled(new CancellationToken(canceled: true))))
                {
                    bool interactive = await EditorStartupSurfaceReadiness.AwaitInteractiveAsync(window, CancellationToken.None);
                    Assert.False(interactive);
                }

                using (EditorStartupSurfaceReadiness.OverrideProbesForTesting(
                    awaitInputReadiness: _ => Task.FromCanceled(new CancellationToken(canceled: true))))
                {
                    bool interactive = await EditorStartupSurfaceReadiness.AwaitInteractiveAsync(window, CancellationToken.None);
                    Assert.False(interactive);

                    bool inputReady = await EditorStartupSurfaceReadiness.AwaitInputReadinessAsync(CancellationToken.None);
                    Assert.False(inputReady);
                }

                using (EditorStartupSurfaceReadiness.OverrideProbesForTesting(
                    awaitInputReadiness: _ => Task.FromException(new InvalidOperationException("Simulated dispatcher exit"))))
                {
                    bool inputReady = await EditorStartupSurfaceReadiness.AwaitInputReadinessAsync(CancellationToken.None);
                    Assert.False(inputReady);
                }

                return true;
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }, Token);

    [Fact]
    public async Task EditorReadySurvivesCompositorFailureWithoutDestroyingEditorAndRunsRecoveryAndFileOpen() =>
        await session.Dispatch(async () =>
        {
            string tempRoot = CreateTempDirectory("ready-compositor-degraded");
            string recoveryDir = Path.Combine(tempRoot, "recovery");
            string cacheDir = Path.Combine(tempRoot, "cache");
            string packagePath = CreateSamplePmaPackage(tempRoot, cacheDir);
            await CreateInterruptedRecoverySessionAsync(recoveryDir, "interrupted-before-degraded-batch");

            var clock = new StartupFrameClock();
            var desktop = new TestDesktopLifetime { Args = ["--open", packagePath] };
            var unhandled = new List<Exception>();
            void OnUnhandled(object? _, DispatcherUnhandledExceptionEventArgs args)
            {
                unhandled.Add(args.Exception);
                args.Handled = true;
            }
            Dispatcher.UIThread.UnhandledException += OnUnhandled;
            EditorStartupApplication? app = null;

            try
            {
                var preferences = new EditorPreferences
                {
                    Language = "zh-CN",
                    ThemeIndex = 0,
                    AutoCheckUpdates = false,
                    AutoSaveEnabled = false,
                    RecoveryDirectory = recoveryDir
                };
                var configuration = new EditorStartupConfiguration(preferences, cacheDir)
                {
                    Clock = clock,
                    PrepareEditorForHost = preparedEditor =>
                        preparedEditor.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true,
                    ViewportPresentationAwaiter = (_, _, _) =>
                    {
                        clock.Milliseconds = 180;
                        return Task.CompletedTask;
                    }
                };

                using var probeOverride = EditorStartupSurfaceReadiness.OverrideProbesForTesting(
                    awaitCompositionBatch: (target, _) => target is EditorWindow
                        ? Task.FromException(new InvalidOperationException("Simulated editor compositor fault"))
                        : Task.CompletedTask);

                EditorStartupApplication.Start(desktop, configuration);
                app = EditorStartupApplication.Current!;
                app.StartupWindow.Show();
                clock.Milliseconds = 45;

                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.Ready, app.StartupWindow);

                Assert.Empty(unhandled);
                Assert.Null(app.LastError);
                Assert.NotNull(app.EditorWindow);
                Assert.True(app.EditorWindow!.IsVisible);
                Assert.Same(app.EditorWindow, desktop.MainWindow);
                Assert.False(app.StartupWindow.IsVisible);
                Assert.Equal(EditorStartupPhase.Ready, app.Metrics.FinalPhase);

                // Verify ReviewRecoveryAsync actually executed and opened the real EditorRecoveryWindow.
                EditorRecoveryWindow? recoveryWindow = null;
                await PumpUntilAsync(() =>
                {
                    recoveryWindow = app.EditorWindow.OwnedWindows.OfType<EditorRecoveryWindow>().FirstOrDefault();
                    return recoveryWindow is not null;
                }, app.EditorWindow);
                Assert.NotNull(recoveryWindow);
                recoveryWindow!.GetVisualDescendants()
                    .OfType<Button>()
                    .Single(button => button.Name == "DeferRecoveryButton")
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                // Verify OpenAssociatedFileAsync actually opened the real .pma project after recovery review.
                var shell = Assert.IsType<EditorShellViewModel>(app.EditorWindow.DataContext);
                await PumpUntilAsync(
                    () => string.Equals(shell.Workspace.ProjectPath, Path.GetFullPath(packagePath), StringComparison.OrdinalIgnoreCase),
                    app.EditorWindow);

                Assert.Empty(unhandled);
                Assert.Equal(Path.GetFullPath(packagePath), shell.Workspace.ProjectPath);
                Assert.Single(shell.Workspace.Motions);
                Assert.True(app.EditorWindow.IsVisible);
                return true;
            }
            finally
            {
                Dispatcher.UIThread.UnhandledException -= OnUnhandled;
                CleanupStartup(app, desktop);
                DeleteTempDirectory(tempRoot);
            }
        }, Token);

    [Fact]
    public async Task EditorReadyHandoffIsolationPreservesEditorAndOpensFileEvenIfInteractiveObserverThrows() =>
        await session.Dispatch(async () =>
        {
            string tempRoot = CreateTempDirectory("ready-handoff-isolation");
            string cacheDir = Path.Combine(tempRoot, "cache");
            string packagePath = CreateSamplePmaPackage(tempRoot, cacheDir);

            var clock = new StartupFrameClock();
            var desktop = new TestDesktopLifetime { Args = ["--open", packagePath] };
            var unhandled = new List<Exception>();
            void OnUnhandled(object? _, DispatcherUnhandledExceptionEventArgs args)
            {
                unhandled.Add(args.Exception);
                args.Handled = true;
            }
            Dispatcher.UIThread.UnhandledException += OnUnhandled;
            EditorStartupApplication? app = null;

            try
            {
                var preferences = new EditorPreferences
                {
                    Language = "zh-CN",
                    ThemeIndex = 0,
                    AutoCheckUpdates = false,
                    AutoSaveEnabled = false,
                    RecoveryDirectory = Path.Combine(tempRoot, "recovery")
                };
                var configuration = new EditorStartupConfiguration(preferences, cacheDir)
                {
                    Clock = clock,
                    PrepareEditorForHost = preparedEditor =>
                        preparedEditor.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true,
                    ViewportPresentationAwaiter = (_, _, _) =>
                    {
                        clock.Milliseconds = 160;
                        return Task.CompletedTask;
                    }
                };

                using var probeOverride = EditorStartupSurfaceReadiness.OverrideProbesForTesting(
                    awaitInteractive: (target, _, _) => target is EditorWindow
                        ? Task.FromException<bool>(new TaskCanceledException("Simulated unexpected observer cancellation"))
                        : Task.FromResult(true));

                EditorStartupApplication.Start(desktop, configuration);
                app = EditorStartupApplication.Current!;
                app.StartupWindow.Show();
                clock.Milliseconds = 40;

                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.Ready, app.StartupWindow);

                Assert.Empty(unhandled);
                Assert.Null(app.LastError);
                Assert.NotNull(app.EditorWindow);
                Assert.True(app.EditorWindow!.IsVisible);
                Assert.Same(app.EditorWindow, desktop.MainWindow);
                Assert.False(app.StartupWindow.IsVisible);

                var shell = Assert.IsType<EditorShellViewModel>(app.EditorWindow.DataContext);
                await PumpUntilAsync(
                    () => string.Equals(shell.Workspace.ProjectPath, Path.GetFullPath(packagePath), StringComparison.OrdinalIgnoreCase),
                    app.EditorWindow);

                Assert.Empty(unhandled);
                Assert.Equal(Path.GetFullPath(packagePath), shell.Workspace.ProjectPath);
                Assert.True(app.EditorWindow.IsVisible);
                return true;
            }
            finally
            {
                Dispatcher.UIThread.UnhandledException -= OnUnhandled;
                CleanupStartup(app, desktop);
                DeleteTempDirectory(tempRoot);
            }
        }, Token);

    [Fact]
    public async Task EditorReadyTransitionsToCancelledWhenHandedOffEditorClosesDuringInteractiveWait() =>
        await session.Dispatch(async () =>
        {
            string tempRoot = CreateTempDirectory("ready-closed-during-wait");
            string metricsPath = Path.Combine(tempRoot, "cancelled-after-handoff.json");
            var clock = new StartupFrameClock();
            var desktop = new TestDesktopLifetime();
            var presentGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var unhandled = new List<Exception>();
            void OnUnhandled(object? _, DispatcherUnhandledExceptionEventArgs args)
            {
                unhandled.Add(args.Exception);
                args.Handled = true;
            }
            Dispatcher.UIThread.UnhandledException += OnUnhandled;
            EditorStartupApplication? app = null;

            try
            {
                var preferences = new EditorPreferences
                {
                    Language = "zh-CN",
                    ThemeIndex = 0,
                    AutoCheckUpdates = false,
                    RecoveryDirectory = Path.Combine(tempRoot, "recovery")
                };
                var configuration = new EditorStartupConfiguration(preferences, Path.Combine(tempRoot, "cache"))
                {
                    Clock = clock,
                    MetricsOutputPath = metricsPath,
                    PrepareEditorForHost = preparedEditor =>
                        preparedEditor.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true,
                    ViewportPresentationAwaiter = (_, _, cancellationToken) =>
                        presentGate.Task.WaitAsync(cancellationToken)
                };

                EditorStartupApplication.Start(desktop, configuration);
                app = EditorStartupApplication.Current!;
                app.StartupWindow.Show();
                clock.Milliseconds = 40;
                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.InitializingViewport, app.StartupWindow);

                // Close the handed-off editor right after Show/Opened while AwaitInteractiveAsync is pending.
                app.EditorWindow!.Opened += (_, _) =>
                {
                    typeof(EditorWindow).GetField("_closingConfirmed", BindingFlags.NonPublic | BindingFlags.Instance)
                        ?.SetValue(app.EditorWindow, true);
                    Dispatcher.UIThread.Post(() =>
                    {
                        clock.Milliseconds = 210;
                        app.EditorWindow.Close();
                    }, DispatcherPriority.Render);
                };

                clock.Milliseconds = 170;
                presentGate.TrySetResult();
                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.Cancelled, app.StartupWindow);
                await app.MetricsExportTask.WaitAsync(TimeSpan.FromSeconds(5), Token);

                Assert.Empty(unhandled);
                Assert.Equal(EditorStartupPhase.Cancelled, app.Phase);
                Assert.Equal(EditorStartupPhase.Cancelled, app.Metrics.FinalPhase);
                Assert.Equal(EditorStartupInteractiveSource.Cancelled, app.Metrics.FirstInteractiveSource);
                Assert.True(File.Exists(metricsPath));
                using var doc = AssertSanitizedDiagnosticJson(await File.ReadAllTextAsync(metricsPath, Token), tempRoot);
                Assert.Equal("Cancelled", doc.RootElement.GetProperty("finalPhase").GetString());
                return true;
            }
            finally
            {
                Dispatcher.UIThread.UnhandledException -= OnUnhandled;
                CleanupStartup(app, desktop);
                DeleteTempDirectory(tempRoot);
            }
        }, Token);

    [Fact]
    public async Task StartupFailureReshowsHiddenStartupWindowReachesFailedPhaseAndShutsDownOnClose() =>
        await session.Dispatch(async () =>
        {
            string tempRoot = CreateTempDirectory("failure-hidden-window");
            var clock = new StartupFrameClock();
            var desktop = new TestDesktopLifetime();
            var failGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var unhandled = new List<Exception>();
            void OnUnhandled(object? _, DispatcherUnhandledExceptionEventArgs args)
            {
                unhandled.Add(args.Exception);
                args.Handled = true;
            }
            Dispatcher.UIThread.UnhandledException += OnUnhandled;
            EditorStartupApplication? app = null;

            try
            {
                var preferences = new EditorPreferences
                {
                    Language = "zh-CN",
                    ThemeIndex = 0,
                    AutoCheckUpdates = false,
                    RecoveryDirectory = Path.Combine(tempRoot, "recovery")
                };
                var configuration = new EditorStartupConfiguration(preferences, Path.Combine(tempRoot, "cache"))
                {
                    Clock = clock,
                    PrepareEditorForHost = preparedEditor =>
                        preparedEditor.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true,
                    ViewportPresentationAwaiter = async (_, _, cancellationToken) =>
                    {
                        await failGate.Task.WaitAsync(cancellationToken);
                        throw new InvalidOperationException("Simulated failure while startup window was hidden");
                    }
                };

                EditorStartupApplication.Start(desktop, configuration);
                app = EditorStartupApplication.Current!;
                bool hidInitialWindow = false;
                app.StartupWindow.Opened += (_, _) =>
                {
                    if (hidInitialWindow) return;
                    hidInitialWindow = true;
                    app.StartupWindow.Hide();
                };

                app.StartupWindow.Show();
                clock.Milliseconds = 60;
                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.InitializingViewport, app.StartupWindow);
                Assert.False(app.StartupWindow.IsVisible);

                clock.Milliseconds = 240;
                failGate.TrySetResult();
                await PumpUntilAsync(() => app.Phase == EditorStartupPhase.Failed, app.StartupWindow);

                Assert.Empty(unhandled);
                Assert.True(app.StartupWindow.IsVisible);
                Assert.False(app.StartupWindow.BrandMotion.IsPlaying);
                Assert.True(app.StartupWindow.FindControl<StackPanel>("FailureContent")!.IsVisible);
                Assert.Equal(EditorStartupPhase.Failed, app.Metrics.FinalPhase);
                Assert.Equal(EditorStartupInteractiveSource.StartupFailure, app.Metrics.FirstInteractiveSource);

                // Closing the re-shown failure window must cleanly invoke desktop.Shutdown(1) without hanging.
                app.StartupWindow.FindControl<Button>("FailureClose")!
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await PumpUntilAsync(() => desktop.ShutdownCount == 1, app.StartupWindow);

                Assert.Empty(unhandled);
                Assert.False(app.StartupWindow.IsVisible);
                Assert.Equal(1, desktop.ShutdownCount);
                Assert.Equal(1, desktop.LastExitCode);
                return true;
            }
            finally
            {
                Dispatcher.UIThread.UnhandledException -= OnUnhandled;
                CleanupStartup(app, desktop);
                DeleteTempDirectory(tempRoot);
            }
        }, Token);

    [Fact]
    public async Task StartupFailureSurvivesCompositorFailureAndExternalExitReachesTerminalPhase() =>
        await session.Dispatch(async () =>
        {
            // Case A: compositor batch unexpectedly cancels during StartupFailure observation.
            {
                string tempRoot = CreateTempDirectory("failure-compositor-cancel");
                var clock = new StartupFrameClock();
                var desktop = new TestDesktopLifetime();
                var unhandled = new List<Exception>();
                void OnUnhandled(object? _, DispatcherUnhandledExceptionEventArgs args)
                {
                    unhandled.Add(args.Exception);
                    args.Handled = true;
                }
                Dispatcher.UIThread.UnhandledException += OnUnhandled;
                EditorStartupApplication? app = null;

                try
                {
                    var preferences = new EditorPreferences
                    {
                        Language = "zh-CN",
                        ThemeIndex = 0,
                        AutoCheckUpdates = false,
                        RecoveryDirectory = Path.Combine(tempRoot, "recovery")
                    };
                    var configuration = new EditorStartupConfiguration(preferences, Path.Combine(tempRoot, "cache"))
                    {
                        Clock = clock,
                        PrepareEditorForHost = preparedEditor =>
                            preparedEditor.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true,
                        ViewportPresentationAwaiter = (_, _, _) =>
                            Task.FromException(new InvalidOperationException("Simulated viewport startup error"))
                    };

                    using var probeOverride = EditorStartupSurfaceReadiness.OverrideProbesForTesting(
                        awaitCompositionBatch: (_, _) => Task.FromCanceled(new CancellationToken(canceled: true)));

                    EditorStartupApplication.Start(desktop, configuration);
                    app = EditorStartupApplication.Current!;
                    app.StartupWindow.Show();
                    clock.Milliseconds = 150;

                    await PumpUntilAsync(() => app.Phase == EditorStartupPhase.Failed, app.StartupWindow);

                    Assert.Empty(unhandled);
                    Assert.True(app.StartupWindow.IsVisible);
                    Assert.True(app.StartupWindow.FindControl<StackPanel>("FailureContent")!.IsVisible);
                    Assert.Equal(EditorStartupPhase.Failed, app.Metrics.FinalPhase);

                    app.StartupWindow.FindControl<Button>("FailureClose")!
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await PumpUntilAsync(() => desktop.ShutdownCount == 1, app.StartupWindow);

                    Assert.Empty(unhandled);
                    Assert.Equal(1, desktop.LastExitCode);
                }
                finally
                {
                    Dispatcher.UIThread.UnhandledException -= OnUnhandled;
                    CleanupStartup(app, desktop);
                    DeleteTempDirectory(tempRoot);
                }
            }

            // Case B: external desktop lifetime exit fires while StartupFailure is awaiting readiness.
            {
                string tempRoot = CreateTempDirectory("failure-external-exit");
                var clock = new StartupFrameClock();
                var desktop = new TestDesktopLifetime();
                var batchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var batchGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var unhandled = new List<Exception>();
                void OnUnhandled(object? _, DispatcherUnhandledExceptionEventArgs args)
                {
                    unhandled.Add(args.Exception);
                    args.Handled = true;
                }
                Dispatcher.UIThread.UnhandledException += OnUnhandled;
                EditorStartupApplication? app = null;

                try
                {
                    var preferences = new EditorPreferences
                    {
                        Language = "zh-CN",
                        ThemeIndex = 0,
                        AutoCheckUpdates = false,
                        RecoveryDirectory = Path.Combine(tempRoot, "recovery")
                    };
                    var configuration = new EditorStartupConfiguration(preferences, Path.Combine(tempRoot, "cache"))
                    {
                        Clock = clock,
                        PrepareEditorForHost = preparedEditor =>
                            preparedEditor.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true,
                        ViewportPresentationAwaiter = (_, _, _) =>
                            Task.FromException(new InvalidOperationException("Simulated viewport error before external exit"))
                    };

                    using var probeOverride = EditorStartupSurfaceReadiness.OverrideProbesForTesting(
                        awaitCompositionBatch: async (_, ct) =>
                        {
                            batchStarted.TrySetResult();
                            await batchGate.Task.WaitAsync(ct);
                        });

                    EditorStartupApplication.Start(desktop, configuration);
                    app = EditorStartupApplication.Current!;
                    app.StartupWindow.Show();
                    clock.Milliseconds = 120;

                    await PumpUntilAsync(() => batchStarted.Task.IsCompleted, app.StartupWindow);
                    clock.Milliseconds = 220;
                    desktop.RaiseExternalExit(0);
                    batchGate.TrySetResult();

                    await PumpUntilAsync(() => EditorStartupMetricsRecorder.IsTerminalPhase(app.Phase), app.StartupWindow);

                    Assert.Empty(unhandled);
                    Assert.Equal(EditorStartupPhase.Cancelled, app.Phase);
                    Assert.Equal(EditorStartupPhase.Cancelled, app.Metrics.FinalPhase);
                }
                finally
                {
                    Dispatcher.UIThread.UnhandledException -= OnUnhandled;
                    CleanupStartup(app, desktop);
                    DeleteTempDirectory(tempRoot);
                }
            }

            return true;
        }, Token);

    [Fact]
    public async Task AsyncVoidInteractiveObserversAbsorbExceptionsAndCustomRenderEngineSelectorRecordsAfterInputReadiness() =>
        await session.Dispatch(async () =>
        {
            // Case A: async custom RenderEngineSelector records FirstInteractive only after DispatcherPriority.Input.
            {
                string tempRoot = CreateTempDirectory("custom-selector-timing");
                var clock = new StartupFrameClock();
                var desktop = new TestDesktopLifetime();
                var selectorGate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                double? interactiveWhenSelectorInvoked = double.NaN;
                bool renderWorkExecuted = false;
                EditorStartupApplication? app = null;

                try
                {
                    var preferences = new EditorPreferences
                    {
                        Language = "zh-CN",
                        ThemeIndex = 0,
                        AutoCheckUpdates = false,
                        RecoveryDirectory = Path.Combine(tempRoot, "recovery")
                    };
                    var configuration = new EditorStartupConfiguration(preferences, Path.Combine(tempRoot, "cache"))
                    {
                        Clock = clock,
                        PromptForRenderEngine = true,
                        RenderEngineSelector = (_, _) =>
                        {
                            interactiveWhenSelectorInvoked = app!.Metrics.FirstInteractiveMilliseconds;
                            Dispatcher.UIThread.Post(() =>
                            {
                                renderWorkExecuted = true;
                                clock.Milliseconds = 175;
                            }, DispatcherPriority.Render);
                            return selectorGate.Task;
                        },
                        PrepareEditorForHost = preparedEditor =>
                            preparedEditor.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true,
                        ViewportPresentationAwaiter = (_, _, _) =>
                        {
                            clock.Milliseconds = 260;
                            return Task.CompletedTask;
                        }
                    };

                    EditorStartupApplication.Start(desktop, configuration);
                    app = EditorStartupApplication.Current!;
                    app.StartupWindow.Show();
                    clock.Milliseconds = 45;

                    await PumpUntilAsync(() => app.Metrics.FirstInteractiveMilliseconds is not null, app.StartupWindow);

                    Assert.Null(interactiveWhenSelectorInvoked);
                    Assert.True(renderWorkExecuted);
                    Assert.Equal(EditorStartupInteractiveSource.RenderEngineSelection, app.Metrics.FirstInteractiveSource);
                    Assert.Equal(175d, app.Metrics.FirstInteractiveMilliseconds!.Value, 3);

                    selectorGate.TrySetResult("modern");
                    await PumpUntilAsync(() => app.Phase == EditorStartupPhase.Ready, app.StartupWindow);
                    Assert.Equal(EditorStartupPhase.Ready, app.Metrics.FinalPhase);
                }
                finally
                {
                    CleanupStartup(app, desktop);
                    DeleteTempDirectory(tempRoot);
                }
            }

            // Case B: both async void interactive observers (ObserveCustomInputInteractiveAsync & ObserveSurfaceInteractiveAsync)
            // absorb unexpected exceptions without crashing the UI thread or blocking startup completion.
            {
                string tempRoot = CreateTempDirectory("async-void-observer-faults");
                var clock = new StartupFrameClock();
                var desktop = new TestDesktopLifetime();
                var selectorGate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                var selectorStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var unhandled = new List<Exception>();
                void OnUnhandled(object? _, DispatcherUnhandledExceptionEventArgs args)
                {
                    unhandled.Add(args.Exception);
                    args.Handled = true;
                }
                Dispatcher.UIThread.UnhandledException += OnUnhandled;
                EditorStartupApplication? app = null;

                try
                {
                    var preferences = new EditorPreferences
                    {
                        Language = "zh-CN",
                        ThemeIndex = 0,
                        AutoCheckUpdates = true,
                        RecoveryDirectory = Path.Combine(tempRoot, "recovery")
                    };
                    var configuration = new EditorStartupConfiguration(preferences, Path.Combine(tempRoot, "cache"))
                    {
                        Clock = clock,
                        PromptForRenderEngine = true,
                        RenderEngineSelector = (_, _) =>
                        {
                            selectorStarted.TrySetResult();
                            return selectorGate.Task;
                        },
                        PrepareEditorForHost = preparedEditor =>
                            preparedEditor.FindControl<EditorViewportHost>("SceneViewport")!.IsSuspended = true,
                        ViewportPresentationAwaiter = (_, _, _) =>
                        {
                            clock.Milliseconds = 320;
                            return Task.CompletedTask;
                        }
                    };
                    var updates = new StartupUpdateService(
                        new StartupUpdateOptions { Endpoint = new Uri("https://updates.test.invalid/feed.json") },
                        "0.1.8",
                        () => new StubUpdateMetadataSource(new StartupUpdateRelease("0.2.0", "Release notes")));

                    using var probeOverride = EditorStartupSurfaceReadiness.OverrideProbesForTesting(
                        awaitInputReadiness: _ => Task.FromException(new TaskCanceledException("Simulated dispatcher exit")),
                        awaitInteractive: (target, _, _) => target is EditorStartupWindow
                            ? Task.FromException<bool>(new InvalidOperationException("Simulated surface observer failure"))
                            : Task.FromResult(true));

                    EditorStartupApplication.StartWithUpdates(desktop, updates, configuration);
                    app = EditorStartupApplication.Current!;
                    app.StartupWindow.Show();
                    clock.Milliseconds = 55;

                    var updateContent = app.StartupWindow.FindControl<Grid>("StartupUpdateContent")!;
                    await PumpUntilAsync(() => updateContent.IsVisible, app.StartupWindow);
                    PumpFrames(app.StartupWindow);
                    Assert.Empty(unhandled);

                    app.StartupWindow.FindControl<Button>("StartupUpdateContinue")!
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                    await PumpUntilAsync(() => selectorStarted.Task.IsCompleted, app.StartupWindow);
                    PumpFrames(app.StartupWindow);
                    Assert.Empty(unhandled);

                    selectorGate.TrySetResult("modern");
                    await PumpUntilAsync(() => app.Phase == EditorStartupPhase.Ready, app.StartupWindow);

                    Assert.Empty(unhandled);
                    Assert.Equal(EditorStartupPhase.Ready, app.Metrics.FinalPhase);
                    Assert.Equal(EditorStartupInteractiveSource.StartupUpdateReview, app.Metrics.FirstInteractiveSource);
                }
                finally
                {
                    Dispatcher.UIThread.UnhandledException -= OnUnhandled;
                    CleanupStartup(app, desktop);
                    DeleteTempDirectory(tempRoot);
                }
            }

            return true;
        }, Token);

    [Fact]
    public void StartupSurfaceAndBrandMotionDoNotReferenceGpuRenderingTypes()
    {
        string[] forbiddenTypeFragments =
        [
            "EditorViewportHost",
            "IEditorViewportRenderer",
            "Yukiori.Rendering.D3D12",
            "Yukiori.ViewOutput.D3D12",
            "Mda.Rendering.D3D9",
            "Mda.ViewOutput.D3D9"
        ];
        const BindingFlags AllDeclared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        foreach (var type in new[] { typeof(EditorStartupWindow), typeof(StartupBrandMotion) })
        {
            foreach (var field in type.GetFields(AllDeclared))
                AssertNotGpuType(field.FieldType, $"{type.Name}.{field.Name}", forbiddenTypeFragments);
            foreach (var ctor in type.GetConstructors(AllDeclared))
                foreach (var param in ctor.GetParameters())
                    AssertNotGpuType(param.ParameterType, $"{type.Name}.ctor({param.Name})", forbiddenTypeFragments);
            foreach (var method in type.GetMethods(AllDeclared))
            {
                AssertNotGpuType(method.ReturnType, $"{type.Name}.{method.Name}()", forbiddenTypeFragments);
                foreach (var param in method.GetParameters())
                    AssertNotGpuType(param.ParameterType, $"{type.Name}.{method.Name}({param.Name})", forbiddenTypeFragments);
            }
        }
    }

    private static void AssertNotGpuType(Type type, string member, string[] forbidden)
    {
        string fullName = type.FullName ?? type.Name;
        foreach (string fragment in forbidden)
            Assert.False(fullName.Contains(fragment, StringComparison.Ordinal),
                $"{member} unexpectedly referenced GPU type {fullName} (matched '{fragment}').");
    }

    private static JsonDocument AssertSanitizedDiagnosticJson(string jsonText, string forbiddenPath)
    {
        Assert.DoesNotContain(forbiddenPath, jsonText, StringComparison.OrdinalIgnoreCase);
        var doc = JsonDocument.Parse(jsonText);
        var allowedRootProperties = new HashSet<string>(StringComparer.Ordinal)
        {
            "firstPaintMilliseconds",
            "firstInteractiveMilliseconds",
            "firstInteractiveSource",
            "viewportFirstPresentationMilliseconds",
            "editorReadyMilliseconds",
            "totalElapsedMilliseconds",
            "finalPhase",
            "brandAnimationStarted",
            "brandAnimationFinishedAtMilliseconds",
            "brandAnimationInterruptedBeforeEntranceComplete",
            "gpuInitializationTriggerCount",
            "gpuInitializedBeforeViewportPhase",
            "reducedMotionActive",
            "initialScaling",
            "finalScaling",
            "scalingChangeCount",
            "phases"
        };
        var allowedPhaseProperties = new HashSet<string>(StringComparer.Ordinal)
        {
            "phase",
            "enteredAtMilliseconds",
            "durationMilliseconds"
        };

        var root = doc.RootElement;
        Assert.Equal(JsonValueKind.Object, root.ValueKind);
        var seenRoot = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prop in root.EnumerateObject())
        {
            Assert.Contains(prop.Name, allowedRootProperties);
            seenRoot.Add(prop.Name);
            switch (prop.Name)
            {
                case "finalPhase":
                    Assert.True(Enum.TryParse<EditorStartupPhase>(prop.Value.GetString(), out _));
                    break;
                case "firstInteractiveSource":
                    Assert.True(Enum.TryParse<EditorStartupInteractiveSource>(prop.Value.GetString(), out _));
                    break;
                case "phases":
                    Assert.Equal(JsonValueKind.Array, prop.Value.ValueKind);
                    foreach (var phaseElement in prop.Value.EnumerateArray())
                    {
                        Assert.Equal(JsonValueKind.Object, phaseElement.ValueKind);
                        var seenPhase = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var phaseProp in phaseElement.EnumerateObject())
                        {
                            Assert.Contains(phaseProp.Name, allowedPhaseProperties);
                            seenPhase.Add(phaseProp.Name);
                            if (phaseProp.Name == "phase")
                                Assert.True(Enum.TryParse<EditorStartupPhase>(phaseProp.Value.GetString(), out _));
                            else
                                Assert.Equal(JsonValueKind.Number, phaseProp.Value.ValueKind);
                        }
                        Assert.Equal(allowedPhaseProperties.Count, seenPhase.Count);
                    }
                    break;
                default:
                    Assert.True(
                        prop.Value.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null,
                        $"Unexpected non-scalar/string value for '{prop.Name}': {prop.Value.ValueKind}");
                    break;
            }
        }
        Assert.Equal(allowedRootProperties.Count, seenRoot.Count);
        return doc;
    }

    private static void AssertGeometryInsideClientArea(
        EditorStartupWindow window, Border logo, StackPanel signature, LoadingDots dots, Button close)
    {
        Assert.Equal(440d, window.ClientSize.Width, 2);
        Assert.Equal(284d, window.ClientSize.Height, 2);
        AssertControlsContained(window, logo, signature, dots, close);

        var logoCenterX = logo.TranslatePoint(new Point(logo.Bounds.Width / 2, 0), window)!.Value.X;
        var sigCenterX = signature.TranslatePoint(new Point(signature.Bounds.Width / 2, 0), window)!.Value.X;
        double halfPixelInDip = 0.5 / window.RenderScaling + 1e-3;
        Assert.InRange(Math.Abs(logoCenterX - 220d), 0d, halfPixelInDip);
        Assert.InRange(Math.Abs(sigCenterX - 220d), 0d, halfPixelInDip);
    }

    private static void AssertControlsContained(Window window, params Control[] controls)
    {
        var client = new Rect(0, 0, window.ClientSize.Width, window.ClientSize.Height);
        foreach (Control control in controls)
        {
            var topLeft = control.TranslatePoint(default, window);
            Assert.NotNull(topLeft);
            var rect = new Rect(topLeft.Value, control.Bounds.Size);
            Assert.True(rect.Width > 0 && rect.Height > 0, $"{control.Name} had empty bounds.");
            Assert.True(rect.Left >= client.Left - 0.5 && rect.Top >= client.Top - 0.5
                && rect.Right <= client.Right + 0.5 && rect.Bottom <= client.Bottom + 0.5,
                $"{control.Name} rect {rect} escaped client area {client} at scaling {window.RenderScaling}.");
        }
    }

    private static int[] RenderLogoAtScale(Border logo, double scale)
    {
        var size = PixelSize.FromSize(logo.Bounds.Size, scale);
        using var target = new RenderTargetBitmap(size, new Vector(96 * scale, 96 * scale));
        target.Render(logo);
        using var stream = new MemoryStream();
        target.Save(stream);
        stream.Position = 0;
        using var bitmap = WriteableBitmap.Decode(stream);
        using var pixels = bitmap.Lock();
        Assert.Equal(size, pixels.Size);
        Assert.Equal(32, pixels.Format.BitsPerPixel);
        int width = pixels.Size.Width;
        int height = pixels.Size.Height;
        var result = new int[width * height];
        for (int y = 0; y < height; y++)
            Marshal.Copy(pixels.Address + y * pixels.RowBytes, result, y * width, width);
        return result;
    }

    private static void PumpFrames(Window window)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task PumpUntilAsync(Func<bool> condition, Window window)
    {
        var deadline = DateTime.UtcNow + PumpTimeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Timed out waiting for startup condition in headless session.");
            Token.ThrowIfCancellationRequested();
            if (window.IsVisible) window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5, Token);
        }
    }

    private static void CleanupStartup(EditorStartupApplication? app, TestDesktopLifetime desktop)
    {
        if (app?.EditorWindow is { } editor)
        {
            typeof(EditorWindow).GetField("_closingConfirmed", BindingFlags.NonPublic | BindingFlags.Instance)
                ?.SetValue(editor, true);
            editor.FindControl<EditorViewportHost>("SceneViewport")?.Dispose();
            if (editor.IsVisible) editor.Close();
        }
        if (app?.StartupWindow is { IsVisible: true } startup)
            startup.Close();
        desktop.Shutdown(0);
        Dispatcher.UIThread.RunJobs();
    }

    private static string CreateTempDirectory(string suffix)
    {
        string path = Path.Combine(EditorUserDataPaths.Current.RootDirectory, "startup-metrics-tests", $"{suffix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string CreateSamplePmaPackage(string tempRoot, string cacheDirectory)
    {
        Directory.CreateDirectory(tempRoot);
        string source = Path.Combine(tempRoot, "startup-model.pmx");
        var model = EditorRecoveryPmaIntegrationTests.Model();
        File.WriteAllBytes(source, PmxWriter.ToBytes(model));
        using var shell = new EditorShellViewModel();
        shell.Workspace.PackageCacheDirectory = cacheDirectory;
        shell.Workspace.AddModel(source, EditorProjectWorkspace.CreateModelAsset(model, source, Token), ModelRole.Prop);
        string packagePath = Path.Combine(tempRoot, "startup-associated.pma");
        shell.Workspace.Save(packagePath, Token);
        return packagePath;
    }

    private static async Task CreateInterruptedRecoverySessionAsync(string recoveryDirectory, string title)
    {
        var store = new EditorRecoveryStore(recoveryDirectory);
        using var json = JsonDocument.Parse("{}");
        using var lease = await store.CreateSessionAsync(null, title, Token);
        await store.WriteCheckpointAsync(
            lease,
            new(null, title, 1, json.RootElement),
            (path, ct) => File.WriteAllTextAsync(path, title, ct),
            Token);
    }

    public async ValueTask DisposeAsync() => await Task.Run(session.Dispose).ConfigureAwait(false);

    private sealed class RenderOrderProbeControl(Action onRender) : Control
    {
        public RenderOrderProbeControl() : this(static () => { }) { }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            onRender();
        }
    }

    private sealed class MinimalViewportRenderer : IEditorViewportRenderer
    {
        public string AdapterName => "Headless observation stub";
        public bool IsWarp => false;
        public EditorViewportPresentationStatistics Statistics => new(0, 0, 0, 0, 128, 128, 1, null);
        public IReadOnlyList<SceneObjectRenderRequest> SceneInputRequests => [];
        public ViewRendererCapabilities Capabilities => new("test.startup-metrics", 4096, 4096, false, true);
        public ValueTask PresentAsync(PreviewFrame frame, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask ResizeAsync(int width, int height, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask UpdateQualityAsync(ViewQualityOptions quality, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubUpdateMetadataSource(Task<StartupUpdateRelease?> response) : IStartupUpdateMetadataSource
    {
        public StubUpdateMetadataSource(StartupUpdateRelease? release) : this(Task.FromResult(release)) { }

        public Task<StartupUpdateRelease?> GetLatestAsync(Uri endpoint, CancellationToken cancellationToken) =>
            response.WaitAsync(cancellationToken);
    }

    private sealed class TestDesktopLifetime : IEditorStartupLifetime
    {
        public string[]? Args { get; set; } = [];
        public ShutdownMode ShutdownMode { get; set; } = ShutdownMode.OnLastWindowClose;
        public Window? MainWindow { get; set; }
        public event EventHandler<ControlledApplicationLifetimeExitEventArgs>? Exit;
        internal int ShutdownCount { get; private set; }
        internal int LastExitCode { get; private set; }
        internal Action<int>? OnShutdown { get; set; }

        public void Shutdown(int exitCode = 0)
        {
            ShutdownCount++;
            LastExitCode = exitCode;
            OnShutdown?.Invoke(exitCode);
            Exit?.Invoke(this, new ControlledApplicationLifetimeExitEventArgs(exitCode));
        }

        internal void RaiseExternalExit(int exitCode = 0) =>
            Exit?.Invoke(this, new ControlledApplicationLifetimeExitEventArgs(exitCode));
    }
}
