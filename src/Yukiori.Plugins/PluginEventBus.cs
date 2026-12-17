// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Plugins.Contracts;

namespace Yukiori.Plugins;

/// <summary>Text-only error record emitted when an event subscriber throws or overflows its queue.</summary>
public sealed record PluginEventError(
    string PluginId,
    string EventType,
    string ExceptionType,
    string Message,
    DateTimeOffset TimestampUtc);

/// <summary>
/// Non-blocking, per-subscriber ordered async event bus with latest-frame coalescing for
/// <see cref="FrameChangedEvent"/> and full subscriber exception isolation.
/// </summary>
public sealed class PluginEventBus : IPluginEventBus, IAsyncDisposable
{
    private const int MaxQueuedEvents = 4096;
    private const int MaxRecordedErrors = 512;

    private readonly object _sync = new();
    private readonly List<SubscriptionWorker> _subscribers = [];
    private readonly Queue<PluginEventError> _errors = new();
    private readonly Action<PluginEventError>? _errorSink;
    private bool _disposed;

    public PluginEventBus(Action<PluginEventError>? errorSink = null)
    {
        _errorSink = errorSink;
    }

    public IPluginEventBus CreateScope(string pluginId)
    {
        PluginManifest.RequireIdentifier(pluginId, "plugin id");
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        return new ScopedPluginEventBus(this, pluginId);
    }

    public IDisposable Subscribe<TEvent>(Func<TEvent, CancellationToken, ValueTask> handler) where TEvent : PluginEvent
    {
        ArgumentNullException.ThrowIfNull(handler);
        return SubscribeCore("<host>", handler);
    }

    public IDisposable Subscribe<TEvent>(Action<TEvent> handler) where TEvent : PluginEvent
    {
        ArgumentNullException.ThrowIfNull(handler);
        return SubscribeCore<TEvent>("<host>", (evt, _) =>
        {
            handler(evt);
            return ValueTask.CompletedTask;
        });
    }

    public void Publish(PluginEvent pluginEvent)
    {
        ArgumentNullException.ThrowIfNull(pluginEvent);
        SubscriptionWorker[] snapshot;
        lock (_sync)
        {
            if (_disposed)
                return;
            snapshot = _subscribers.ToArray();
        }

        foreach (var worker in snapshot)
        {
            if (worker.Matches(pluginEvent))
                worker.Enqueue(pluginEvent);
        }
    }

    public IReadOnlyList<PluginEventError> GetErrors()
    {
        lock (_sync)
            return Array.AsReadOnly(_errors.ToArray());
    }

    public async ValueTask DisposeAsync()
    {
        SubscriptionWorker[] toDispose;
        lock (_sync)
        {
            if (_disposed)
                return;
            Volatile.Write(ref _disposed, true);
            toDispose = _subscribers.ToArray();
            _subscribers.Clear();
        }

        foreach (var worker in toDispose)
            await worker.DisposeAsync().ConfigureAwait(false);
    }

    private SubscriptionWorker SubscribeCore<TEvent>(
        string pluginId,
        Func<TEvent, CancellationToken, ValueTask> handler) where TEvent : PluginEvent
    {
        SubscriptionWorker worker;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            worker = new SubscriptionWorker(
                this,
                pluginId,
                evt => evt is TEvent,
                (evt, ct) => handler((TEvent)evt, ct));
            _subscribers.Add(worker);
        }
        return worker;
    }

    private void RemoveWorker(SubscriptionWorker worker)
    {
        lock (_sync)
            _subscribers.Remove(worker);
    }

    internal void RecordError(string pluginId, string eventType, string exceptionType, string message)
    {
        var boundedMessage = message.Length <= 2048 ? message : message[..2048];
        var error = new PluginEventError(pluginId, eventType, exceptionType, boundedMessage, DateTimeOffset.UtcNow);
        lock (_sync)
        {
            if (_errors.Count >= MaxRecordedErrors)
                _errors.Dequeue();
            _errors.Enqueue(error);
        }
        _errorSink?.Invoke(error);
    }

    private sealed class ScopedPluginEventBus(PluginEventBus inner, string pluginId) : IPluginEventBus, IAsyncDisposable
    {
        private readonly object _scopeSync = new();
        private readonly List<SubscriptionWorker> _owned = [];
        private bool _scopeDisposed;

        public IDisposable Subscribe<TEvent>(Func<TEvent, CancellationToken, ValueTask> handler) where TEvent : PluginEvent
        {
            ArgumentNullException.ThrowIfNull(handler);
            lock (_scopeSync)
            {
                ObjectDisposedException.ThrowIf(_scopeDisposed, this);
                var worker = inner.SubscribeCore(pluginId, handler);
                _owned.Add(worker);
                return new ScopedSubscriptionHandle(this, worker);
            }
        }

        public IDisposable Subscribe<TEvent>(Action<TEvent> handler) where TEvent : PluginEvent
        {
            ArgumentNullException.ThrowIfNull(handler);
            return Subscribe<TEvent>((evt, _) =>
            {
                handler(evt);
                return ValueTask.CompletedTask;
            });
        }

        public async ValueTask DisposeAsync()
        {
            SubscriptionWorker[] toDispose;
            lock (_scopeSync)
            {
                if (_scopeDisposed)
                    return;
                _scopeDisposed = true;
                toDispose = _owned.ToArray();
                _owned.Clear();
            }

            foreach (var worker in toDispose)
                await worker.DisposeAsync().ConfigureAwait(false);
        }

        private void RemoveOwned(SubscriptionWorker worker)
        {
            lock (_scopeSync)
                _owned.Remove(worker);
        }

        private sealed class ScopedSubscriptionHandle(ScopedPluginEventBus scope, SubscriptionWorker worker) : IDisposable
        {
            public void Dispose()
            {
                scope.RemoveOwned(worker);
                worker.Dispose();
            }
        }
    }

    private sealed class SubscriptionWorker : IDisposable, IAsyncDisposable
    {
        private readonly PluginEventBus _bus;
        private readonly string _pluginId;
        private readonly Func<PluginEvent, bool> _predicate;
        private readonly Func<PluginEvent, CancellationToken, ValueTask> _handler;
        private readonly object _queueSync = new();
        private readonly LinkedList<PluginEvent> _queue = new();
        private readonly SemaphoreSlim _signal = new(0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _pumpTask;
        private LinkedListNode<PluginEvent>? _pendingFrameNode;
        private bool _disposed;

        internal SubscriptionWorker(
            PluginEventBus bus,
            string pluginId,
            Func<PluginEvent, bool> predicate,
            Func<PluginEvent, CancellationToken, ValueTask> handler)
        {
            _bus = bus;
            _pluginId = pluginId;
            _predicate = predicate;
            _handler = handler;
            _pumpTask = Task.Run(RunAsync);
        }

        internal bool Matches(PluginEvent evt) => _predicate(evt);

        internal void Enqueue(PluginEvent evt)
        {
            lock (_queueSync)
            {
                if (_disposed)
                    return;

                if (evt is FrameChangedEvent)
                {
                    if (_pendingFrameNode is not null)
                    {
                        // Move to tail so causal order relative to intervening non-frame events
                        // is preserved while coalescing unconsumed frames to the latest frame.
                        _queue.Remove(_pendingFrameNode);
                        _pendingFrameNode = _queue.AddLast(evt);
                        return;
                    }
                    _pendingFrameNode = _queue.AddLast(evt);
                    _signal.Release();
                    return;
                }

                if (_queue.Count >= MaxQueuedEvents)
                {
                    _bus.RecordError(_pluginId, evt.GetType().Name, "QueueOverflow",
                        "Subscriber queue limit reached; dropping event.");
                    return;
                }

                _queue.AddLast(evt);
                _signal.Release();
            }
        }

        private async Task RunAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    await _signal.WaitAsync(_cts.Token).ConfigureAwait(false);
                    PluginEvent? next;
                    lock (_queueSync)
                    {
                        if (_disposed || _queue.First is null)
                            continue;
                        var node = _queue.First;
                        next = node.Value;
                        if (ReferenceEquals(node, _pendingFrameNode))
                            _pendingFrameNode = null;
                        _queue.RemoveFirst();
                    }

                    try
                    {
                        await _handler(next, _cts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        var actual = ex.GetBaseException();
                        _bus.RecordError(_pluginId, next.GetType().Name, actual.GetType().Name, actual.Message);
                    }
                }
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
            }
        }

        public void Dispose()
        {
            lock (_queueSync)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _queue.Clear();
                _pendingFrameNode = null;
            }
            _bus.RemoveWorker(this);
            _cts.Cancel();
        }

        public async ValueTask DisposeAsync()
        {
            Dispose();
            try
            {
                await _pumpTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            _cts.Dispose();
            _signal.Dispose();
        }
    }
}
