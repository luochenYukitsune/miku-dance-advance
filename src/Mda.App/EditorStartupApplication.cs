// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;

namespace Mda.App;

internal interface IEditorStartupLifetime
{
    string[]? Args { get; }
    ShutdownMode ShutdownMode { get; set; }
    Window? MainWindow { get; set; }
    event EventHandler<ControlledApplicationLifetimeExitEventArgs>? Exit;
    void Shutdown(int exitCode = 0);
}

internal enum EditorStartupPhase
{
    WaitingForStartupFrame,
    LoadingPreferences,
    ChoosingRenderEngine,
    CreatingEditor,
    CreatingWorkspace,
    AttachingWorkspace,
    InitializingViewport,
    Ready,
    Failed,
    Cancelled
}

/// <summary>
/// Owns only startup. The desktop takes ownership of the editor after its first real GPU present.
/// Each UI construction stage yields to the startup window's render loop; GPU creation already
/// runs on EditorViewportHost's serialized worker. No animation duration gates editor readiness.
/// </summary>
internal sealed partial class EditorStartupApplication
{
    private readonly IEditorStartupLifetime desktop;
    private readonly ShutdownMode originalShutdownMode;
    private readonly CancellationTokenSource cancellation = new();
    private readonly CancellationToken token;
    private readonly EditorStartupWindow startup;
    private readonly EditorStartupConfiguration? configuration;
    private readonly EditorUserDataPaths? productionPaths;
    private readonly IOException? startupPathError;
    private readonly TimeProvider clock;
    private readonly EditorStartupMetricsRecorder metrics;
    private readonly TaskCompletionSource lifetimeExitedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private EditorWindow? editor;
    private EditorWindow? observedEditor;
    private EditorViewportHost? observedViewport;
    private EditorShellViewModel? workspace;
    private bool workspaceAttached, completed, closed;
    private volatile bool lifetimeExited;
    private int metricsExported, shutdownScheduled, shutdownInvoked;
    private volatile Task metricsExportTask = Task.CompletedTask;
    private volatile Task shutdownTask = Task.CompletedTask;

    private EditorStartupApplication(IEditorStartupLifetime desktop, EditorStartupConfiguration? configuration,
        EditorUserDataPaths? paths = null)
    {
        ArgumentNullException.ThrowIfNull(desktop);
        configuration?.Validate();
        this.configuration = configuration;
        this.desktop = desktop;
        clock = configuration?.Clock ?? TimeProvider.System;
        token = cancellation.Token;
        originalShutdownMode = desktop.ShutdownMode;
        startup = new EditorStartupWindow(clock);
        var initialPreferences = configuration?.Preferences;
        if (configuration is null)
        {
            try
            {
                productionPaths = paths ?? EditorUserDataPaths.ResolveProduction();
                initialPreferences = productionPaths.ReadStartupPreferences();
            }
            catch (Exception error) when (EditorLocalJsonStorage.IsStorageFailure(error) || error is System.Security.SecurityException)
            {
                // Use the normal startup failure surface, not an exception before Show.
                startupPathError = new IOException(EditorLocalization.Text("Mda.Text.UserData.Unavailable"), error);
            }
        }
        if (initialPreferences is not null) startup.ApplyPreferences(initialPreferences);
        metrics = new EditorStartupMetricsRecorder(clock, startup.RenderScaling);
        startup.FirstPaintCommitted += OnStartupFirstPaintCommitted;
        startup.ScalingChanged += OnStartupScalingChanged;
        startup.ReducedMotionChanged += OnStartupReducedMotionChanged;
        startup.BrandMotion.Started += OnBrandMotionStarted;
        startup.BrandMotion.Finished += OnBrandMotionFinished;
        startup.Opened += OnStartupOpened;
        startup.Closed += OnStartupClosed;
        desktop.Exit += OnLifetimeExit;
        // A closed startup window must never strand the prepared editor off screen.
        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        desktop.MainWindow = startup;
    }

    internal static readonly TimeSpan DefaultMetricsExportShutdownTimeout = TimeSpan.FromSeconds(2);
    internal static EditorStartupApplication? Current { get; private set; }
    internal EditorStartupPhase Phase { get; private set; } = EditorStartupPhase.WaitingForStartupFrame;
    internal Exception? LastError { get; private set; }
    internal EditorStartupWindow StartupWindow => startup;
    internal EditorWindow? EditorWindow => editor;
    internal EditorStartupMetricsSnapshot Metrics => metrics.Snapshot();
    internal Task MetricsExportTask => metricsExportTask;
    internal Task ShutdownCoordinationTask => shutdownTask;
    internal Func<string, EditorStartupMetricsSnapshot, bool>? MetricsWriterForTesting { get; set; }
    internal TimeSpan MetricsExportShutdownTimeoutForTesting { get; set; } = DefaultMetricsExportShutdownTimeout;
    internal event EventHandler? Changed;

    internal static void Start(IClassicDesktopStyleApplicationLifetime desktop, EditorStartupConfiguration? configuration = null) =>
        Start(new ClassicDesktopLifetimeAdapter(desktop), configuration);

    internal static void Start(IEditorStartupLifetime desktop, EditorStartupConfiguration? configuration = null,
        EditorUserDataPaths? paths = null) =>
        Current = new EditorStartupApplication(desktop, configuration, paths);

    private async void OnStartupOpened(object? sender, EventArgs args)
    {
        startup.Opened -= OnStartupOpened;
        EditorPluginService? preparedPlugins = null;
        EditorWindow? handedOffEditor = null;
        EditorFileOpenRequest? handedOffOpenRequest = null;
        bool handedOffEditorClosed = false;
        void OnHandedOffEditorClosed(object? _, EventArgs __) => handedOffEditorClosed = true;

        try
        {
            metrics.RecordReducedMotion(startup.IsReducedMotionActive);
            await YieldToStartupFrameAsync();
            // Controlled hosts/tests supply their own storage and never initialize real user data.
            if (startupPathError is not null) throw startupPathError;
            if (productionPaths is not null) await Task.Run(productionPaths.InitializeProduction, token);
            SetPhase(EditorStartupPhase.LoadingPreferences);
            token.ThrowIfCancellationRequested();
            var preferences = configuration?.Preferences ?? await Task.Run(EditorPreferences.Load, token);
            token.ThrowIfCancellationRequested();
            startup.ApplyPreferences(preferences);
            await YieldToStartupFrameAsync();

            if (!await ReviewStartupUpdateAsync(preferences)) return;

            // Explicit test/embedding configurations never scan the user's plugin folders.
            // Ownership transfers only after the editor and its first frame are ready.
            preparedPlugins = configuration?.Plugins ?? (configuration is null ? EditorPluginService.CreateDefault() : null);
            if (preparedPlugins is not null) await preparedPlugins.InitializeAsync(token);

            var openRequest = await Task.Run(() => EditorFileOpenRequest.Prepare(desktop.Args ?? [], preferences, token), token);

            SetPhase(EditorStartupPhase.ChoosingRenderEngine);
            Func<IReadOnlyList<EditorRenderEngineChoice>, CancellationToken, Task<string?>> selectEngine =
                configuration?.RenderEngineSelector is { } customSelector
                    ? async (choices, ct) =>
                    {
                        startup.StopAnimation();
                        var selectionTask = customSelector(choices, ct);
                        if (!selectionTask.IsCompleted)
                        {
                            ObserveCustomInputInteractiveAsync(
                                EditorStartupInteractiveSource.RenderEngineSelection,
                                ct,
                                () => !selectionTask.IsCompleted && !closed && !lifetimeExited);
                        }
                        string? selected = await selectionTask;
                        if (!ct.IsCancellationRequested && !closed && !lifetimeExited)
                            metrics.RecordFirstInteractive(EditorStartupInteractiveSource.RenderEngineSelection);
                        return selected;
                    }
                    : ShowRenderEngineSelectionAsync;
            var renderEngine = await ChooseRenderEngineAsync(configuration, selectEngine, token,
                selectClassicResources: cancellation => EditorClassicToonResourcePicker.ChooseForStartupAsync(startup, cancellation),
                requiredProjectFormat: openRequest?.ProjectFormat);
            if (renderEngine is null) { startup.Close(); return; }

            SetPhase(EditorStartupPhase.CreatingEditor);
            token.ThrowIfCancellationRequested();
            editor = new EditorWindow(configuration?.PersistPreferences ?? true, preferences);
            AttachViewportMetricsHook(editor);
            configuration?.PrepareEditorForHost?.Invoke(editor);
            editor.ShowActivated = false;
            editor.ShowInTaskbar = false;
            editor.WindowStartupLocation = WindowStartupLocation.Manual;
            editor.Position = new PixelPoint(-20000, -20000);
            editor.Closed += OnPreparedEditorClosed;
            await YieldToStartupFrameAsync();

            SetPhase(EditorStartupPhase.CreatingWorkspace);
            token.ThrowIfCancellationRequested();
            var camera = new Yukiori.Application.PmmCameraPose(new(0, 10, 0), System.Numerics.Vector3.Zero, -45, 30, true);
            workspace = new EditorShellViewModel(camera, renderEngine);
            workspace.AttachPluginService(preparedPlugins);
            if (configuration is not null) workspace.Workspace.PackageCacheDirectory = configuration.PackageCacheDirectory;
            await YieldToStartupFrameAsync();

            SetPhase(EditorStartupPhase.AttachingWorkspace);
            token.ThrowIfCancellationRequested();
            // AttachShell takes ownership before it applies preferences and viewport bindings.
            workspaceAttached = true;
            editor.DataContext = workspace;
            await YieldToStartupFrameAsync();

            var viewport = editor.FindControl<EditorViewportHost>("SceneViewport")
                ?? throw new InvalidOperationException("The editor viewport is unavailable.");
            if (configuration is null) viewport.LogFailure = (error, lights) => EditorFailureLog.Write("viewport", error, lights);
            SetPhase(EditorStartupPhase.InitializingViewport);
            token.ThrowIfCancellationRequested();
            await AwaitFirstPresentationAsync(viewport);
            metrics.RecordViewportFirstPresentation();
            token.ThrowIfCancellationRequested();

            if (preparedPlugins is not null)
            {
                editor.AttachPlugins(preparedPlugins);
                preparedPlugins = null;
            }

            PositionOnStartupScreen();
            desktop.MainWindow = editor;
            desktop.ShutdownMode = originalShutdownMode;
            editor.ShowInTaskbar = true;
            editor.ShowActivated = true;
            editor.Closed -= OnPreparedEditorClosed;
            editor.Closed += OnHandedOffEditorClosed;
            startup.Closed -= OnStartupClosed;
            completed = true;
            startup.StopAnimation();
            if (!editor.IsVisible) editor.Show();
            if (!handedOffEditorClosed) editor.Activate();
            handedOffEditor = editor;
            handedOffOpenRequest = openRequest;
            try { startup.Close(); }
            catch (Exception closeError) { Trace.TraceWarning("MDA startup window close after handoff failed: {0}", closeError.GetType().Name); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (lifetimeExited && !closed)
                FinalizeStartupMetrics(EditorStartupPhase.Cancelled);
        }
        catch (Exception error)
        {
            await HandleStartupFailureAsync(error);
        }
        finally
        {
            if (handedOffEditor is null && editor is not null)
                editor.Closed -= OnHandedOffEditorClosed;
            if (preparedPlugins is not null)
            {
                try { await preparedPlugins.DisposeAsync(); }
                catch (Exception error) { LastError ??= error; }
            }
        }

        if (handedOffEditor is not null)
        {
            await CompleteHandedOffEditorAsync(
                handedOffEditor,
                handedOffOpenRequest,
                () => handedOffEditorClosed,
                OnHandedOffEditorClosed);
        }
    }

    private async Task CompleteHandedOffEditorAsync(
        EditorWindow handedOffEditor,
        EditorFileOpenRequest? openRequest,
        Func<bool> isEditorClosed,
        EventHandler onHandedOffEditorClosed)
    {
        try
        {
            if (!isEditorClosed() && !lifetimeExited)
            {
                try
                {
                    _ = await EditorStartupSurfaceReadiness.AwaitInteractiveAsync(
                        handedOffEditor,
                        token,
                        () => !isEditorClosed() && !lifetimeExited);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested || lifetimeExited || isEditorClosed()) { }
                catch (Exception error)
                {
                    Trace.TraceWarning("MDA startup editor interactive observation degraded: {0}", error.GetType().Name);
                }
            }

            if (isEditorClosed() || lifetimeExited)
            {
                FinalizeStartupMetrics(EditorStartupPhase.Cancelled);
                return;
            }

            FinalizeStartupMetrics(EditorStartupPhase.Ready);
            // Recovery choices and associated file opening belong to the visible, handed-off editor.
            // Errors here retain the editor rather than re-entering startup failure cleanup.
            await handedOffEditor.ReviewRecoveryAsync();
            if (!isEditorClosed() && !lifetimeExited && openRequest is not null)
                await handedOffEditor.OpenAssociatedFileAsync(openRequest);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || lifetimeExited || isEditorClosed())
        {
            FinalizeStartupMetrics(EditorStartupPhase.Cancelled);
        }
        catch (Exception error)
        {
            Trace.TraceWarning("MDA post-handoff startup continuation failed: {0}", error.GetType().Name);
            FinalizeStartupMetrics(isEditorClosed() || lifetimeExited ? EditorStartupPhase.Cancelled : EditorStartupPhase.Ready);
        }
        finally
        {
            handedOffEditor.Closed -= onHandedOffEditorClosed;
        }
    }

    private async Task HandleStartupFailureAsync(Exception error)
    {
        if (closed || lifetimeExited)
        {
            FinalizeStartupMetrics(EditorStartupPhase.Cancelled);
            return;
        }

        try
        {
            LastError = error;
            try { ClosePreparedEditor(); }
            catch (Exception cleanupError) { error.Data["StartupCleanupError"] = cleanupError; }

            startup.StopAnimation();
            if (!closed && !lifetimeExited)
            {
                startup.ShowFailure(error);
                if (!startup.IsVisible) startup.Show();
                startup.Activate();
            }

            if (closed || lifetimeExited)
            {
                FinalizeStartupMetrics(EditorStartupPhase.Cancelled);
                return;
            }

            try
            {
                _ = await EditorStartupSurfaceReadiness.AwaitInteractiveAsync(
                    startup,
                    token,
                    () => !closed && !lifetimeExited);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested || closed || lifetimeExited) { }
            catch (Exception observationError)
            {
                Trace.TraceWarning("MDA startup failure interactive observation degraded: {0}", observationError.GetType().Name);
            }

            FinalizeStartupMetrics(closed || lifetimeExited ? EditorStartupPhase.Cancelled : EditorStartupPhase.Failed);
        }
        catch (Exception failureHandlingError)
        {
            Trace.TraceWarning("MDA startup failure presentation degraded: {0}", failureHandlingError.GetType().Name);
            FinalizeStartupMetrics(closed || lifetimeExited ? EditorStartupPhase.Cancelled : EditorStartupPhase.Failed);
        }
    }

    private void FinalizeStartupMetrics(EditorStartupPhase fallbackTerminalPhase)
    {
        if (!EditorStartupMetricsRecorder.IsTerminalPhase(Phase))
            SetPhase(fallbackTerminalPhase);
        DetachMetricsHooks();
        TryExportMetrics();
    }

    private async Task YieldToStartupFrameAsync()
    {
        token.ThrowIfCancellationRequested();
        var frame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = token.Register(() => frame.TrySetCanceled(token));
        startup.RequestAnimationFrame(_ => frame.TrySetResult());
        await frame.Task;
        // The animation callback precedes painting. Run the next construction stage below
        // render priority so the already-visible startup surface can be committed first.
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        token.ThrowIfCancellationRequested();
    }

    private Task AwaitFirstPresentationAsync(EditorViewportHost viewport)
    {
        Action requestPresentation = () =>
        {
            // NativeControlHost needs a shown HWND. Preparing beyond the desktop avoids
            // exposing the white native child before the renderer has supplied its first frame.
            editor!.Show();
            viewport.RequestRender();
        };
        return configuration?.ViewportPresentationAwaiter is { } awaiter
            ? awaiter(viewport, requestPresentation, token)
            : AwaitFirstPresentationAsync(viewport, requestPresentation, token);
    }

    internal static async Task AwaitFirstPresentationAsync(EditorViewportHost viewport, Action requestPresentation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(viewport);
        ArgumentNullException.ThrowIfNull(requestPresentation);
        cancellationToken.ThrowIfCancellationRequested();
        var presented = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnPresented(EditorViewportPresentationStatistics _) => presented.TrySetResult();
        void OnError(Exception error) => presented.TrySetException(error);
        viewport.FramePresented += OnPresented;
        viewport.Error += OnError;
        try
        {
            using var registration = cancellationToken.Register(() => presented.TrySetCanceled(cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            requestPresentation();
            await presented.Task;
        }
        finally
        {
            viewport.FramePresented -= OnPresented;
            viewport.Error -= OnError;
        }
    }

    private void PositionOnStartupScreen()
    {
        var screen = startup.Screens.ScreenFromWindow(startup) ?? startup.Screens.Primary;
        if (screen is null || editor is null) return;
        editor.Position = ComputeCenteredPosition(screen.WorkingArea, editor.FrameSize ?? editor.ClientSize, screen.Scaling);
        editor.WindowStartupLocation = WindowStartupLocation.CenterScreen;
    }

    internal static PixelPoint ComputeCenteredPosition(PixelRect workingArea, Size logicalSize, double scaling)
    {
        double normalizedScaling = scaling > 0 && double.IsFinite(scaling) ? scaling : 1d;
        double logicalWidth = double.IsFinite(logicalSize.Width) ? Math.Max(0d, logicalSize.Width) : 0d;
        double logicalHeight = double.IsFinite(logicalSize.Height) ? Math.Max(0d, logicalSize.Height) : 0d;
        double scaledWidth = logicalWidth * normalizedScaling;
        double scaledHeight = logicalHeight * normalizedScaling;
        int width = double.IsFinite(scaledWidth) ? (int)Math.Min(int.MaxValue, Math.Round(scaledWidth)) : int.MaxValue;
        int height = double.IsFinite(scaledHeight) ? (int)Math.Min(int.MaxValue, Math.Round(scaledHeight)) : int.MaxValue;
        int offsetX = (int)Math.Max(0L, ((long)workingArea.Width - width) / 2L);
        int offsetY = (int)Math.Max(0L, ((long)workingArea.Height - height) / 2L);
        return new PixelPoint(workingArea.X + offsetX, workingArea.Y + offsetY);
    }

    private void OnPreparedEditorClosed(object? sender, EventArgs args)
    {
        workspace = null;
        editor = null;
        if (!closed && !completed && !lifetimeExited) startup.Close();
    }

    private void OnStartupClosed(object? sender, EventArgs args)
    {
        if (completed || closed) return;
        closed = true;
        cancellation.Cancel();
        startup.StopAnimation();
        if (Phase != EditorStartupPhase.Failed)
        {
            SetPhase(EditorStartupPhase.Cancelled);
        }
        DetachMetricsHooks();
        TryExportMetrics();
        try { ClosePreparedEditor(); }
        catch (Exception error) { LastError ??= error; }
        finally
        {
            ScheduleShutdownAfterMetricsExport();
        }
    }

    private void ScheduleShutdownAfterMetricsExport()
    {
        if (lifetimeExited) return;
        if (Interlocked.Exchange(ref shutdownScheduled, 1) != 0) return;

        var exportTask = metricsExportTask;
        var timeout = MetricsExportShutdownTimeoutForTesting;
        if (exportTask.IsCompleted || timeout <= TimeSpan.Zero)
        {
            PostShutdown();
            return;
        }

        shutdownTask = WaitForMetricsExportThenShutdownAsync(exportTask, timeout);
    }

    private async Task WaitForMetricsExportThenShutdownAsync(Task exportTask, TimeSpan timeout)
    {
        using var timeoutCts = new CancellationTokenSource();
        try
        {
            var delayTask = Task.Delay(timeout, timeoutCts.Token);
            var completedTask = await Task.WhenAny(exportTask, lifetimeExitedSignal.Task, delayTask).ConfigureAwait(false);
            if (completedTask.IsFaulted) _ = completedTask.Exception;
        }
        catch (Exception error)
        {
            Trace.TraceWarning("MDA startup shutdown wait skipped: {0}", error.GetType().Name);
        }
        finally
        {
            timeoutCts.Cancel();
        }

        if (lifetimeExited) return;
        try
        {
            PostShutdown();
        }
        catch (Exception error)
        {
            Trace.TraceWarning("MDA startup shutdown dispatch skipped: {0}", error.GetType().Name);
        }
    }

    private void PostShutdown()
    {
        // If a platform shutdown is already closing windows, Exit runs before this
        // queued callback. Avoid recursively shutting down an exiting lifetime.
        Dispatcher.UIThread.Post(() =>
        {
            if (lifetimeExited) return;
            if (Interlocked.Exchange(ref shutdownInvoked, 1) != 0) return;
            desktop.Shutdown(LastError is null ? 0 : 1);
        }, DispatcherPriority.Background);
    }

    private void ClosePreparedEditor()
    {
        var prepared = editor;
        editor = null;
        if (prepared is not null)
        {
            prepared.Closed -= OnPreparedEditorClosed;
            prepared.Close(); // EditorWindow releases its attached workspace and native renderer.
        }
        if (!workspaceAttached) workspace?.Dispose();
        workspace = null;
    }

    private void OnLifetimeExit(object? sender, ControlledApplicationLifetimeExitEventArgs args)
    {
        lifetimeExited = true;
        lifetimeExitedSignal.TrySetResult();
        cancellation.Cancel();
        desktop.Exit -= OnLifetimeExit;
        startup.Opened -= OnStartupOpened;
        startup.Closed -= OnStartupClosed;
        DetachMetricsHooks();
        cancellation.Dispose();
        if (ReferenceEquals(Current, this)) Current = null;
    }

    private async void ObserveSurfaceInteractiveAsync(
        Window surface,
        EditorStartupInteractiveSource source,
        CancellationToken cancellationToken,
        Func<bool> isStillRelevant)
    {
        try
        {
            if (await EditorStartupSurfaceReadiness.AwaitInteractiveAsync(surface, cancellationToken, isStillRelevant))
                metrics.RecordFirstInteractive(source);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error)
        {
            Trace.TraceWarning("MDA startup surface interactive observation failed: {0}", error.GetType().Name);
        }
    }

    private async void ObserveCustomInputInteractiveAsync(
        EditorStartupInteractiveSource source,
        CancellationToken cancellationToken,
        Func<bool> isStillRelevant)
    {
        try
        {
            if (await EditorStartupSurfaceReadiness.AwaitInputReadinessAsync(cancellationToken, isStillRelevant))
                metrics.RecordFirstInteractive(source);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception error)
        {
            Trace.TraceWarning("MDA startup custom input interactive observation failed: {0}", error.GetType().Name);
        }
    }

    private void OnStartupFirstPaintCommitted() => metrics.RecordFirstPaint();
    private void OnStartupScalingChanged(object? sender, EventArgs args) => metrics.RecordScalingChanged(startup.RenderScaling);
    private void OnStartupReducedMotionChanged(bool active) => metrics.RecordReducedMotion(active);
    private void OnBrandMotionStarted() => metrics.RecordBrandAnimationStarted();
    private void OnBrandMotionFinished(bool interruptedBeforeEntranceComplete) =>
        metrics.RecordBrandAnimationFinished(interruptedBeforeEntranceComplete);
    private void OnViewportRendererInitializationStarted() => metrics.RecordGpuInitializationTrigger();

    private void OnPreparedEditorOpened(object? sender, EventArgs args)
    {
        if (observedViewport is not { IsSuspended: false } viewport) return;
        if (viewport.HasCaptureSurface) return;
        if (sender is TopLevel topLevel && topLevel.TryGetPlatformHandle()?.HandleDescriptor == "HWND") return;
        metrics.RecordGpuInitializationTrigger();
    }

    private void AttachViewportMetricsHook(EditorWindow preparedEditor)
    {
        DetachViewportMetricsHook();
        observedEditor = preparedEditor;
        observedViewport = preparedEditor.FindControl<EditorViewportHost>("SceneViewport");
        observedEditor.Opened += OnPreparedEditorOpened;
        if (observedViewport is not null)
            observedViewport.RendererInitializationStarted += OnViewportRendererInitializationStarted;
    }

    private void DetachViewportMetricsHook()
    {
        if (observedEditor is not null)
        {
            observedEditor.Opened -= OnPreparedEditorOpened;
            observedEditor = null;
        }
        if (observedViewport is not null)
        {
            observedViewport.RendererInitializationStarted -= OnViewportRendererInitializationStarted;
            observedViewport = null;
        }
    }

    private void DetachMetricsHooks()
    {
        startup.FirstPaintCommitted -= OnStartupFirstPaintCommitted;
        startup.ScalingChanged -= OnStartupScalingChanged;
        startup.ReducedMotionChanged -= OnStartupReducedMotionChanged;
        startup.BrandMotion.Started -= OnBrandMotionStarted;
        startup.BrandMotion.Finished -= OnBrandMotionFinished;
        DetachViewportMetricsHook();
    }

    internal static string? ResolveMetricsOutputPath(EditorStartupConfiguration? configuration) =>
        configuration is not null
            ? configuration.MetricsOutputPath
            : Environment.GetEnvironmentVariable(EditorStartupMetricsRecorder.EnvironmentOutputPathVariable);

    private void TryExportMetrics()
    {
        if (Interlocked.Exchange(ref metricsExported, 1) != 0) return;
        string? destination = ResolveMetricsOutputPath(configuration);
        if (string.IsNullOrWhiteSpace(destination)) return;
        var snapshot = metrics.Snapshot();
        var writer = MetricsWriterForTesting ?? EditorStartupMetricsRecorder.TryWriteDiagnosticJson;
        metricsExportTask = Task.Run(() => WriteMetricsOffUiThread(destination, snapshot, writer));
    }

    private static bool WriteMetricsOffUiThread(
        string destination,
        EditorStartupMetricsSnapshot snapshot,
        Func<string, EditorStartupMetricsSnapshot, bool> writer)
    {
        try
        {
            return writer(destination, snapshot);
        }
        catch (Exception error)
        {
            Trace.TraceWarning("MDA startup metrics export skipped: {0}", error.GetType().Name);
            return false;
        }
    }

    private void SetPhase(EditorStartupPhase phase)
    {
        Phase = phase;
        metrics.RecordPhase(phase);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private sealed class ClassicDesktopLifetimeAdapter(IClassicDesktopStyleApplicationLifetime desktop) : IEditorStartupLifetime
    {
        public string[]? Args => desktop.Args;
        public ShutdownMode ShutdownMode { get => desktop.ShutdownMode; set => desktop.ShutdownMode = value; }
        public Window? MainWindow { get => desktop.MainWindow; set => desktop.MainWindow = value; }
        public event EventHandler<ControlledApplicationLifetimeExitEventArgs>? Exit
        {
            add => desktop.Exit += value;
            remove => desktop.Exit -= value;
        }
        public void Shutdown(int exitCode = 0) => desktop.Shutdown(exitCode);
    }
}
