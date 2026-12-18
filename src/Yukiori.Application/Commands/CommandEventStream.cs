// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Collections.ObjectModel;

namespace Yukiori.Application.Commands;

/// <summary>
/// Immutable event published after a command receipt is committed to the ledger.
/// </summary>
public sealed record CommandEvent(
    long Sequence,
    string CommandId,
    string CommandName,
    ProjectRevision Revision,
    RevisionMutationKind MutationKind,
    string? PayloadJson,
    DateTimeOffset OccurredAtUtc);

/// <summary>
/// Result of replaying buffered command events after a caller's last observed sequence number.
/// </summary>
public sealed class CommandEventReplayResult
{
    private static readonly ReadOnlyCollection<CommandEvent> EmptyEvents = Array.AsReadOnly(Array.Empty<CommandEvent>());

    public IReadOnlyList<CommandEvent> Events { get; }
    public long LatestSequence { get; }
    public long OldestRetainedSequence { get; }
    public bool RequiresSnapshotResync { get; }
    public CommandError? Error { get; }

    private CommandEventReplayResult(
        IReadOnlyList<CommandEvent> events,
        long latestSequence,
        long oldestRetainedSequence,
        bool requiresSnapshotResync,
        CommandError? error)
    {
        Events = events;
        LatestSequence = latestSequence;
        OldestRetainedSequence = oldestRetainedSequence;
        RequiresSnapshotResync = requiresSnapshotResync;
        Error = error;
    }

    internal static CommandEventReplayResult Success(
        IReadOnlyList<CommandEvent> events,
        long latestSequence,
        long oldestRetainedSequence) =>
        new(events, latestSequence, oldestRetainedSequence, requiresSnapshotResync: false, error: null);

    internal static CommandEventReplayResult Empty(long latestSequence, long oldestRetainedSequence) =>
        new(EmptyEvents, latestSequence, oldestRetainedSequence, requiresSnapshotResync: false, error: null);

    internal static CommandEventReplayResult ResyncRequired(
        long latestSequence,
        long oldestRetainedSequence,
        string reason) =>
        new(
            EmptyEvents,
            latestSequence,
            oldestRetainedSequence,
            requiresSnapshotResync: true,
            new CommandError(CommandErrorCode.SnapshotResyncRequired, reason));
}

/// <summary>
/// Monotonic-sequence command event stream with bounded ring-buffer replay,
/// <see cref="CommandErrorCode.SnapshotResyncRequired"/> gap detection,
/// zero late callbacks after unsubscribe, and per-subscriber exception isolation.
/// </summary>
public sealed class CommandEventStream
{
    public const int DefaultRingBufferCapacity = 256;

    private readonly Lock _stateLock = new();
    private readonly object _publishGate = new();
    private readonly CommandEvent?[] _ringBuffer;
    private readonly List<Subscription> _subscriptions = [];
    private readonly Queue<PendingDelivery> _pendingDeliveries = new();
    private readonly Action<CommandEvent, Exception>? _onSubscriberError;
    private long _latestSequence;
    private int _retainedCount;
    private int _writeIndex;
    private long _subscriberFaultCount;
    private bool _isDelivering;

    public CommandEventStream(
        int ringBufferCapacity = DefaultRingBufferCapacity,
        Action<CommandEvent, Exception>? onSubscriberError = null)
    {
        if (ringBufferCapacity < 1)
            throw new ArgumentOutOfRangeException(nameof(ringBufferCapacity), ringBufferCapacity, "RingBufferCapacity must be at least 1.");

        _ringBuffer = new CommandEvent?[ringBufferCapacity];
        _onSubscriberError = onSubscriberError;
    }

    public int RingBufferCapacity => _ringBuffer.Length;

    public long LatestSequence
    {
        get
        {
            lock (_stateLock)
            {
                return _latestSequence;
            }
        }
    }

    public long OldestRetainedSequence
    {
        get
        {
            lock (_stateLock)
            {
                return GetOldestRetainedSequenceLocked();
            }
        }
    }

    public int ActiveSubscriberCount
    {
        get
        {
            lock (_stateLock)
            {
                return _subscriptions.Count;
            }
        }
    }

    public long SubscriberFaultCount => Interlocked.Read(ref _subscriberFaultCount);

    public IDisposable Subscribe(Action<CommandEvent> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        var subscription = new Subscription(this, handler);
        lock (_stateLock)
        {
            _subscriptions.Add(subscription);
        }

        return subscription;
    }

    public CommandEvent Publish(
        string commandId,
        string commandName,
        ProjectRevision revision,
        RevisionMutationKind mutationKind,
        string? payloadJson,
        DateTimeOffset occurredAtUtc)
    {
        if (string.IsNullOrWhiteSpace(commandId))
            throw new ArgumentException("CommandId must not be empty.", nameof(commandId));
        if (string.IsNullOrWhiteSpace(commandName))
            throw new ArgumentException("CommandName must not be empty.", nameof(commandName));

        lock (_publishGate)
        {
            CommandEvent publishedEvent;
            bool shouldDrain;

            lock (_stateLock)
            {
                long nextSequence = checked(_latestSequence + 1);
                _latestSequence = nextSequence;
                publishedEvent = new CommandEvent(
                    nextSequence,
                    commandId,
                    commandName,
                    revision,
                    mutationKind,
                    payloadJson,
                    occurredAtUtc);

                _ringBuffer[_writeIndex] = publishedEvent;
                _writeIndex = (_writeIndex + 1) % _ringBuffer.Length;
                if (_retainedCount < _ringBuffer.Length)
                    _retainedCount++;

                Subscription[] snapshot = _subscriptions.Count == 0 ? [] : _subscriptions.ToArray();
                _pendingDeliveries.Enqueue(new PendingDelivery(publishedEvent, snapshot));

                shouldDrain = !_isDelivering;
                if (shouldDrain)
                    _isDelivering = true;
            }

            if (shouldDrain)
                DrainPendingDeliveries();

            return publishedEvent;
        }
    }

    private void DrainPendingDeliveries()
    {
        bool clearedDeliveringFlag = false;
        try
        {
            while (true)
            {
                PendingDelivery delivery;
                lock (_stateLock)
                {
                    if (_pendingDeliveries.Count == 0)
                    {
                        _isDelivering = false;
                        clearedDeliveringFlag = true;
                        return;
                    }

                    delivery = _pendingDeliveries.Dequeue();
                }

                foreach (Subscription subscription in delivery.Snapshot)
                    subscription.TryDeliver(delivery.Event);
            }
        }
        finally
        {
            if (!clearedDeliveringFlag)
            {
                lock (_stateLock)
                {
                    _isDelivering = false;
                }
            }
        }
    }

    public CommandEventReplayResult ReadSince(long lastSeenSequence)
    {
        if (lastSeenSequence < 0)
            throw new ArgumentOutOfRangeException(nameof(lastSeenSequence), lastSeenSequence, "LastSeenSequence cannot be negative.");

        lock (_stateLock)
        {
            long latest = _latestSequence;
            long oldest = GetOldestRetainedSequenceLocked();

            if (lastSeenSequence > latest)
            {
                return CommandEventReplayResult.ResyncRequired(
                    latest,
                    oldest,
                    $"Requested sequence {lastSeenSequence} is ahead of stream head {latest}.");
            }

            if (lastSeenSequence == latest)
                return CommandEventReplayResult.Empty(latest, oldest);

            if (_retainedCount == 0 || lastSeenSequence + 1 < oldest)
            {
                return CommandEventReplayResult.ResyncRequired(
                    latest,
                    oldest,
                    $"Events after sequence {lastSeenSequence} were evicted; oldest retained sequence is {oldest}.");
            }

            int countToRead = checked((int)(latest - lastSeenSequence));
            var replay = new CommandEvent[countToRead];
            int oldestSlot = (_writeIndex - _retainedCount + _ringBuffer.Length) % _ringBuffer.Length;
            long skip = (lastSeenSequence + 1) - oldest;
            int startSlot = (int)((oldestSlot + skip) % _ringBuffer.Length);

            for (int i = 0; i < countToRead; i++)
            {
                int slot = (startSlot + i) % _ringBuffer.Length;
                replay[i] = _ringBuffer[slot]!;
            }

            return CommandEventReplayResult.Success(Array.AsReadOnly(replay), latest, oldest);
        }
    }

    private long GetOldestRetainedSequenceLocked() =>
        _retainedCount == 0 ? 0 : _latestSequence - _retainedCount + 1;

    private void RemoveSubscription(Subscription subscription)
    {
        lock (_stateLock)
        {
            _subscriptions.Remove(subscription);
        }
    }

    private void RecordSubscriberFault(CommandEvent evt, Exception exception)
    {
        Interlocked.Increment(ref _subscriberFaultCount);
        if (_onSubscriberError is null)
            return;

        try
        {
            _onSubscriberError(evt, exception);
        }
        catch
        {
            // Isolate diagnostic hook errors so event delivery cannot break callers or other subscribers.
        }
    }

    private readonly record struct PendingDelivery(CommandEvent Event, Subscription[] Snapshot);

    private sealed class Subscription : IDisposable
    {
        private readonly CommandEventStream _owner;
        private readonly Action<CommandEvent> _handler;
        private readonly object _callbackGate = new();
        private volatile bool _disposed;

        public Subscription(CommandEventStream owner, Action<CommandEvent> handler)
        {
            _owner = owner;
            _handler = handler;
        }

        public void TryDeliver(CommandEvent evt)
        {
            if (_disposed)
                return;

            lock (_callbackGate)
            {
                if (_disposed)
                    return;

                try
                {
                    _handler(evt);
                }
                catch (Exception ex)
                {
                    _owner.RecordSubscriberFault(evt, ex);
                }
            }
        }

        public void Dispose()
        {
            _owner.RemoveSubscription(this);

            lock (_callbackGate)
            {
                _disposed = true;
            }
        }
    }
}
