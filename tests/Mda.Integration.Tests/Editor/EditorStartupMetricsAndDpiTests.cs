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
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Mda.App;
using Mda.App.Controls;
using Xunit;

namespace Mda.Integration.Tests;

[Collection(QualityLoadingCollection.Name)]
public sealed class EditorStartupMetricsAndDpiTests : IAsyncDisposable
{
    private readonly HeadlessUnitTestSession session = HeadlessTestHost.Start(QualityLoadingAppBuilder.BuildAvaloniaApp);
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly TimeSpan PumpTimeout = TimeSpan.FromSeconds(10);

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
                            && !snap.StartupWindowCreatedGpuRenderer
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

                // GPU initialization triggered strictly once, only inside InitializingViewport.
                Assert.False(metrics.StartupWindowCreatedGpuRenderer);
                Assert.Equal(1, metrics.GpuInitializationTriggerCount);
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

                // Verify sanitized diagnostic JSON output (no local paths or usernames).
                Assert.True(File.Exists(metricsPath));
                string jsonText = File.ReadAllText(metricsPath);
                Assert.DoesNotContain(tempRoot, jsonText, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(Environment.UserName, jsonText, StringComparison.OrdinalIgnoreCase);
                using var doc = JsonDocument.Parse(jsonText);
                Assert.Equal("Ready", doc.RootElement.GetProperty("finalPhase").GetString());
                Assert.Equal(1, doc.RootElement.GetProperty("gpuInitializationTriggerCount").GetInt32());
                Assert.False(doc.RootElement.GetProperty("gpuInitializedBeforeViewportPhase").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("brandAnimationInterruptedBeforeEntranceComplete").GetBoolean());
                return true;
            }
            finally
            {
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

                Assert.False(app.StartupWindow.IsVisible);
                Assert.False(app.StartupWindow.BrandMotion.IsPlaying);
                Assert.False(app.StartupWindow.FindControl<LoadingDots>("StartupDots")!.IsActive);
                Assert.Equal(EditorStartupInteractiveSource.Cancelled, app.Metrics.FirstInteractiveSource);

                int readsAfterCancel = clock.Reads;
                clock.Milliseconds = 5000;
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(readsAfterCancel, clock.Reads);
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
            Assert.DoesNotContain(fragment, fullName, StringComparison.Ordinal);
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

    public async ValueTask DisposeAsync() => await Task.Run(session.Dispose).ConfigureAwait(false);

    private static class HeadlessScalingDriver
    {
        internal static void SetRenderScaling(Window window, double scale)
        {
            var impl = window.PlatformImpl ?? throw new InvalidOperationException("Window PlatformImpl is unavailable.");
            var field = impl.GetType().GetField("<RenderScaling>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException($"RenderScaling backing field not found on {impl.GetType().FullName}.");
            field.SetValue(impl, scale);
            var scalingChanged = impl.GetType()
                .GetProperty("ScalingChanged", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                ?.GetValue(impl) as Action<double>
                ?? impl.GetType()
                    .GetField("<ScalingChanged>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                    ?.GetValue(impl) as Action<double>;
            Assert.NotNull(scalingChanged);
            scalingChanged.Invoke(scale);
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private sealed class TestDesktopLifetime : IEditorStartupLifetime
    {
        public string[]? Args { get; set; } = [];
        public ShutdownMode ShutdownMode { get; set; } = ShutdownMode.OnLastWindowClose;
        public Window? MainWindow { get; set; }
        public event EventHandler<ControlledApplicationLifetimeExitEventArgs>? Exit;
        internal int ShutdownCount { get; private set; }
        internal int LastExitCode { get; private set; }

        public void Shutdown(int exitCode = 0)
        {
            ShutdownCount++;
            LastExitCode = exitCode;
            Exit?.Invoke(this, new ControlledApplicationLifetimeExitEventArgs(exitCode));
        }
    }
}
