// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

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
    internal static void ObserveFirstRenderCommit(Window window, Action onCommitted, Action? onFailed = null)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(onCommitted);

        var compositor = ElementComposition.GetElementVisual(window)?.Compositor;
        if (compositor is not null)
        {
            ObserveCompositionBatchRenderedAsync(compositor.RequestCompositionBatchCommitAsync(), onCommitted, onFailed);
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

        bool IsReadyCandidate() =>
            !cancellationToken.IsCancellationRequested
            && window.IsVisible
            && (isStillRelevant is null || isStillRelevant());

        if (!IsReadyCandidate()) return false;

        using var closedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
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
            var compositor = ElementComposition.GetElementVisual(window)?.Compositor;
            if (compositor is not null)
            {
                var batch = compositor.RequestCompositionBatchCommitAsync();
                await batch.Rendered.WaitAsync(linkedToken);
            }

            if (!IsReadyCandidate()) return false;

            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Input, linkedToken);

            return IsReadyCandidate() && window.Bounds.Width > 0 && window.Bounds.Height > 0;
        }
        catch (OperationCanceledException) when (closedCts.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            Volatile.Write(ref disposed, true);
            window.Closed -= OnWindowClosed;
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
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Input, cancellationToken);
            return !cancellationToken.IsCancellationRequested && (isStillRelevant is null || isStillRelevant());
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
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
        catch (Exception)
        {
            if (onFailed is not null)
            {
                if (Dispatcher.UIThread.CheckAccess()) onFailed();
                else Dispatcher.UIThread.Post(onFailed, DispatcherPriority.Send);
            }
            return;
        }

        if (Dispatcher.UIThread.CheckAccess()) onCommitted();
        else Dispatcher.UIThread.Post(onCommitted, DispatcherPriority.Send);
    }
}
