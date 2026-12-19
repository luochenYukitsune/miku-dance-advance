// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Rendering.Composition;
using Avalonia.Rendering.Composition.Transport;
using Avalonia.Threading;

namespace Mda.App;

/// <summary>
/// Single-owner UI readiness observer for startup surfaces. Defers FirstPaint until the Avalonia
/// compositor renders and commits the surface batch, and defers FirstInteractive until the target
/// window is visible, laid out, compositor-rendered, and the UI thread reaches input readiness.
/// </summary>
internal static class EditorStartupSurfaceReadiness
{
    private static Func<Window, CancellationToken, Task>? compositionBatchAwaiterForTesting;
    private static Func<CancellationToken, Task>? inputReadinessAwaiterForTesting;
    private static Func<Window, CancellationToken, Func<bool>?, Task<bool>>? interactiveAwaiterOverrideForTesting;

    internal static IDisposable OverrideProbesForTesting(
        Func<Window, CancellationToken, Task>? awaitCompositionBatch = null,
        Func<CancellationToken, Task>? awaitInputReadiness = null,
        Func<Window, CancellationToken, Func<bool>?, Task<bool>>? awaitInteractive = null)
    {
        var previousBatch = Interlocked.Exchange(ref compositionBatchAwaiterForTesting, awaitCompositionBatch);
        var previousInput = Interlocked.Exchange(ref inputReadinessAwaiterForTesting, awaitInputReadiness);
        var previousInteractive = Interlocked.Exchange(ref interactiveAwaiterOverrideForTesting, awaitInteractive);
        return new ProbeOverrideScope(previousBatch, previousInput, previousInteractive);
    }

    internal static void ObserveFirstRenderCommit(Window window, Action onCommitted, Action? onFailed = null)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(onCommitted);

        var compositor = ElementComposition.GetElementVisual(window)?.Compositor;
        if (compositor is not null)
        {
            try
            {
                ObserveCompositionBatchRenderedAsync(compositor.RequestCompositionBatchCommitAsync(), onCommitted, onFailed);
            }
            catch (Exception error)
            {
                Trace.TraceWarning("MDA startup first paint batch request failed: {0}", error.GetType().Name);
                onFailed?.Invoke();
            }
            return;
        }

        // Fallback only when Render ran without an attached compositor visual: defer below
        // Render/UiThreadRender priority so the full visual tree finishes recording first.
        Dispatcher.UIThread.Post(onCommitted, DispatcherPriority.Loaded);
    }

    internal static async Task<bool> AwaitInteractiveAsync(
        Window window,
        CancellationToken cancellationToken,
        Func<bool>? isStillRelevant = null)
    {
        Dispatcher.UIThread.VerifyAccess();
        ArgumentNullException.ThrowIfNull(window);

        if (Volatile.Read(ref interactiveAwaiterOverrideForTesting) is { } overrideAwaiter)
            return await overrideAwaiter(window, cancellationToken, isStillRelevant);

        bool IsReadyCandidate() =>
            !cancellationToken.IsCancellationRequested
            && window.IsVisible
            && (isStillRelevant is null || isStillRelevant());

        if (!IsReadyCandidate()) return false;

        CancellationTokenSource closedCts;
        try { closedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); }
        catch (ObjectDisposedException) { return false; }

        using (closedCts)
        {
            bool disposed = false;
            void OnWindowClosed(object? sender, EventArgs args)
            {
                if (Volatile.Read(ref disposed)) return;
                try { closedCts.Cancel(); }
                catch (ObjectDisposedException) { }
            }
            window.Closed += OnWindowClosed;
            try
            {
                var linkedToken = closedCts.Token;

                if (window.Bounds.Width <= 0 || window.Bounds.Height <= 0)
                {
                    var layoutReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    void OnLayoutUpdated(object? sender, EventArgs args)
                    {
                        if (window.Bounds.Width > 0 && window.Bounds.Height > 0)
                            layoutReady.TrySetResult();
                    }

                    window.LayoutUpdated += OnLayoutUpdated;
                    try
                    {
                        using var layoutCancel = linkedToken.Register(() => layoutReady.TrySetCanceled(linkedToken));
                        if (window.Bounds.Width > 0 && window.Bounds.Height > 0)
                            layoutReady.TrySetResult();
                        else
                            window.InvalidateMeasure();
                        await layoutReady.Task;
                    }
                    finally
                    {
                        window.LayoutUpdated -= OnLayoutUpdated;
                    }
                }

                if (!IsReadyCandidate()) return false;

                window.InvalidateVisual();
                await AwaitCompositionBatchRenderedAsync(window, linkedToken);

                if (!IsReadyCandidate()) return false;

                await AwaitUiInputReadinessAsync(linkedToken);

                return IsReadyCandidate() && window.Bounds.Width > 0 && window.Bounds.Height > 0;
            }
            catch (OperationCanceledException) when (closedCts.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception error)
            {
                Trace.TraceWarning("MDA startup interactive readiness observation degraded: {0}", error.GetType().Name);
                return false;
            }
            finally
            {
                Volatile.Write(ref disposed, true);
                window.Closed -= OnWindowClosed;
            }
        }
    }

    internal static async Task<bool> AwaitInputReadinessAsync(
        CancellationToken cancellationToken,
        Func<bool>? isStillRelevant = null)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (cancellationToken.IsCancellationRequested || (isStillRelevant is not null && !isStillRelevant()))
            return false;
        try
        {
            await AwaitUiInputReadinessAsync(cancellationToken);
            return !cancellationToken.IsCancellationRequested && (isStillRelevant is null || isStillRelevant());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception error)
        {
            Trace.TraceWarning("MDA startup input readiness observation degraded: {0}", error.GetType().Name);
            return false;
        }
    }

    private static async Task AwaitCompositionBatchRenderedAsync(Window window, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref compositionBatchAwaiterForTesting) is { } batchOverride)
        {
            await batchOverride(window, cancellationToken);
            return;
        }

        var compositor = ElementComposition.GetElementVisual(window)?.Compositor;
        if (compositor is not null)
        {
            var batch = compositor.RequestCompositionBatchCommitAsync();
            await batch.Rendered.WaitAsync(cancellationToken);
        }
    }

    private static async Task AwaitUiInputReadinessAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref inputReadinessAwaiterForTesting) is { } inputOverride)
        {
            await inputOverride(cancellationToken);
            return;
        }

        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Input, cancellationToken);
    }

    private static async void ObserveCompositionBatchRenderedAsync(
        CompositionBatch batch,
        Action onCommitted,
        Action? onFailed)
    {
        try
        {
            await batch.Rendered.ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Trace.TraceWarning("MDA startup first paint composition batch failed: {0}", error.GetType().Name);
            DispatchCallbackSafely(onFailed);
            return;
        }

        DispatchCallbackSafely(onCommitted);
    }

    private static void DispatchCallbackSafely(Action? callback)
    {
        if (callback is null) return;
        try
        {
            if (Dispatcher.UIThread.CheckAccess()) callback();
            else Dispatcher.UIThread.Post(callback, DispatcherPriority.Send);
        }
        catch (Exception error)
        {
            Trace.TraceWarning("MDA startup readiness callback dispatch skipped: {0}", error.GetType().Name);
        }
    }

    private sealed class ProbeOverrideScope(
        Func<Window, CancellationToken, Task>? previousBatch,
        Func<CancellationToken, Task>? previousInput,
        Func<Window, CancellationToken, Func<bool>?, Task<bool>>? previousInteractive) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            Interlocked.Exchange(ref compositionBatchAwaiterForTesting, previousBatch);
            Interlocked.Exchange(ref inputReadinessAwaiterForTesting, previousInput);
            Interlocked.Exchange(ref interactiveAwaiterOverrideForTesting, previousInteractive);
        }
    }
}
