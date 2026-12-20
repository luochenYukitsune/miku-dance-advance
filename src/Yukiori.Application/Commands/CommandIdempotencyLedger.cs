// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Application.Commands;

/// <summary>
/// Lifecycle state of an entry tracked by <see cref="CommandIdempotencyLedger"/>.
/// </summary>
public enum CommandLedgerEntryState
{
    InFlight = 0,
    Completed = 1
}

/// <summary>
/// Outcome of attempting to acquire or look up a command id in <see cref="CommandIdempotencyLedger"/>.
/// </summary>
public enum CommandLedgerAcquisitionKind
{
    AcquiredAsLeader = 0,
    JoinedInFlight = 1,
    ReplayedCompleted = 2,
    RejectedUnauthorized = 3,
    RejectedConflict = 4
}

/// <summary>
/// Result returned by <see cref="CommandIdempotencyLedger.Acquire"/>.
/// </summary>
public sealed class CommandLedgerAcquisition
{
    public CommandLedgerAcquisitionKind Kind { get; }
    public long LeaseId { get; }
    public Task<CommandResultEnvelope>? InFlightTask { get; }
    public CommandResultEnvelope? FrozenResult { get; }
    public CommandError? Error { get; }

    private CommandLedgerAcquisition(
        CommandLedgerAcquisitionKind kind,
        long leaseId,
        Task<CommandResultEnvelope>? inFlightTask,
        CommandResultEnvelope? frozenResult,
        CommandError? error)
    {
        Kind = kind;
        LeaseId = leaseId;
        InFlightTask = inFlightTask;
        FrozenResult = frozenResult;
        Error = error;
    }

    internal static CommandLedgerAcquisition Leader(long leaseId) =>
        new(CommandLedgerAcquisitionKind.AcquiredAsLeader, leaseId, null, null, null);

    internal static CommandLedgerAcquisition Joined(Task<CommandResultEnvelope> inFlightTask) =>
        new(CommandLedgerAcquisitionKind.JoinedInFlight, 0, inFlightTask, null, null);

    internal static CommandLedgerAcquisition Replayed(CommandResultEnvelope frozenResult) =>
        new(CommandLedgerAcquisitionKind.ReplayedCompleted, 0, null, frozenResult, null);

    internal static CommandLedgerAcquisition Unauthorized(CommandError error) =>
        new(CommandLedgerAcquisitionKind.RejectedUnauthorized, 0, null, null, error);

    internal static CommandLedgerAcquisition Conflict(CommandError error) =>
        new(CommandLedgerAcquisitionKind.RejectedConflict, 0, null, null, error);
}

/// <summary>
/// Bounded idempotency ledger that never evicts in-flight commands, enforces caller and scope authorization
/// before replaying frozen receipts, coalesces concurrent single-flight submissions, and rejects
/// same-CommandId payload mismatches with <see cref="CommandErrorCode.IdempotencyConflict"/>.
/// </summary>
public sealed class CommandIdempotencyLedger
{
    public const int DefaultMaxCompletedEntries = 1024;

    private readonly Lock _gate = new();
    private readonly int _maxCompletedEntries;
    private readonly Dictionary<string, LedgerEntry> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _completedEvictionOrder = new();
    // Keep only identity, never a second copy of a discarded receipt. Admission and
    // eviction share _gate, including submissions made outside the IPC server.
    private readonly Dictionary<string, string> _retired = new(StringComparer.Ordinal);
    private readonly Queue<string> _retirementOrder = new();
    private int _retirementCapacity = CommandTransportProtocol.DefaultTrackedCompletedIds;
    private string _recoveryWindow = Guid.NewGuid().ToString("N");
    internal string RecoveryWindow { get { lock (_gate) return _recoveryWindow; } }
    // A retry may overlap more evictions while its payload is being validated.
    // Keep a guard only for the lifetime of active retries, never a second receipt.
    private readonly Dictionary<string, (string Window, int Count)> _retries = new(StringComparer.Ordinal);
    private long _nextLeaseId;
    private int _inFlightCount;
    private int _completedCount;

    public CommandIdempotencyLedger(int maxCompletedEntries = DefaultMaxCompletedEntries)
    {
        if (maxCompletedEntries < 1)
            throw new ArgumentOutOfRangeException(nameof(maxCompletedEntries), maxCompletedEntries, "MaxCompletedEntries must be at least 1.");

        _maxCompletedEntries = maxCompletedEntries;
    }

    internal void ConfigureRetirementWindow(int capacity)
    {
        lock (_gate)
        {
            if (_retired.Count == 0)
                _retirementCapacity = capacity;
            else
                _retirementCapacity = Math.Max(_retirementCapacity, capacity);
        }
    }

    internal void BeginRetry(string commandId, string window)
    {
        lock (_gate)
        {
            _retries.TryGetValue(commandId, out var active);
            // For overlapping retries, any uncertainty forbids a new execution.
            _retries[commandId] = (active.Count > 0 && active.Window != _recoveryWindow
                ? active.Window : window, active.Count + 1);
        }
    }

    internal void EndRetry(string commandId)
    {
        lock (_gate)
        {
            var active = _retries[commandId];
            if (active.Count == 1)
                _retries.Remove(commandId);
            else
                _retries[commandId] = (active.Window, active.Count - 1);
        }
    }

    internal bool WasPruned(string callerId, string commandId)
    {
        lock (_gate)
            return _retired.TryGetValue(commandId, out string? owner) && owner == callerId;
    }

    public int MaxCompletedEntries => _maxCompletedEntries;

    public int InFlightCount
    {
        get
        {
            lock (_gate)
            {
                return _inFlightCount;
            }
        }
    }

    public int CompletedCount
    {
        get
        {
            lock (_gate)
            {
                return _completedCount;
            }
        }
    }

    public int TotalCount
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    public CommandLedgerAcquisition Acquire(
        string commandId,
        string requestHash,
        string callerId,
        CommandScopeSet callerScopes)
    {
        if (string.IsNullOrWhiteSpace(commandId))
            throw new ArgumentException("CommandId must not be empty.", nameof(commandId));
        if (string.IsNullOrWhiteSpace(requestHash))
            throw new ArgumentException("RequestHash must not be empty.", nameof(requestHash));
        if (string.IsNullOrWhiteSpace(callerId))
            throw new ArgumentException("CallerId must not be empty.", nameof(callerId));
        ArgumentNullException.ThrowIfNull(callerScopes);

        lock (_gate)
        {
            if (!_entries.TryGetValue(commandId, out LedgerEntry? existing))
            {
                if (_retired.TryGetValue(commandId, out string? owner))
                {
                    if (owner != callerId)
                        return CommandLedgerAcquisition.Unauthorized(new CommandError(
                            CommandErrorCode.Unauthorized, "Command belongs to another caller."));
                    return CommandLedgerAcquisition.Conflict(new CommandError(
                        CommandErrorCode.IdempotencyConflict,
                        "Command receipt was pruned. Reconcile the current snapshot before issuing a new command."));
                }

                if (_retries.TryGetValue(commandId, out var retry) && retry.Window != _recoveryWindow)
                    return CommandLedgerAcquisition.Conflict(new CommandError(
                        CommandErrorCode.SnapshotResyncRequired,
                        "Retry window expired. Check the receipt and current snapshot before resubmitting."));

                long leaseId = ++_nextLeaseId;
                var entry = new LedgerEntry(commandId, requestHash, callerId, callerScopes, leaseId);
                _entries.Add(commandId, entry);
                _inFlightCount++;
                return CommandLedgerAcquisition.Leader(leaseId);
            }

            if (!IsAuthorized(existing, callerId, callerScopes))
            {
                return CommandLedgerAcquisition.Unauthorized(new CommandError(
                    CommandErrorCode.Unauthorized,
                    $"Caller '{callerId}' is not authorized to access receipt for command '{commandId}'."));
            }

            if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
            {
                return CommandLedgerAcquisition.Conflict(new CommandError(
                    CommandErrorCode.IdempotencyConflict,
                    $"Command '{commandId}' was previously submitted with a different canonical request payload."));
            }

            if (existing.State == CommandLedgerEntryState.Completed)
                return CommandLedgerAcquisition.Replayed(existing.FrozenResult!.WithReplayFlag());

            return CommandLedgerAcquisition.Joined(existing.CompletionSource!.Task);
        }
    }

    public void Complete(string commandId, long leaseId, CommandResultEnvelope frozenResult)
    {
        if (string.IsNullOrWhiteSpace(commandId))
            throw new ArgumentException("CommandId must not be empty.", nameof(commandId));
        ArgumentNullException.ThrowIfNull(frozenResult);

        TaskCompletionSource<CommandResultEnvelope> completionSource;
        CommandResultEnvelope replayReceipt = frozenResult.WithReplayFlag();

        lock (_gate)
        {
            if (!_entries.TryGetValue(commandId, out LedgerEntry? entry) ||
                entry.State != CommandLedgerEntryState.InFlight ||
                entry.LeaseId != leaseId)
            {
                throw new InvalidOperationException($"Command '{commandId}' does not hold an active in-flight lease ({leaseId}).");
            }

            completionSource = entry.CompletionSource!;
            entry.MarkCompleted(frozenResult);
            _inFlightCount--;
            _completedCount++;
            _completedEvictionOrder.AddLast(commandId);

            EvictExcessCompletedEntriesLocked();
        }

        completionSource.TrySetResult(replayReceipt);
    }

    public void AbandonInFlight(string commandId, long leaseId, CommandResultEnvelope failureResult)
    {
        if (string.IsNullOrWhiteSpace(commandId))
            throw new ArgumentException("CommandId must not be empty.", nameof(commandId));
        ArgumentNullException.ThrowIfNull(failureResult);

        TaskCompletionSource<CommandResultEnvelope>? completionSource = null;

        lock (_gate)
        {
            if (_entries.TryGetValue(commandId, out LedgerEntry? entry) &&
                entry.State == CommandLedgerEntryState.InFlight &&
                entry.LeaseId == leaseId)
            {
                completionSource = entry.CompletionSource;
                _entries.Remove(commandId);
                _inFlightCount--;
            }
        }

        completionSource?.TrySetResult(failureResult);
    }

    public bool TryGetReceipt(
        string commandId,
        string callerId,
        CommandScopeSet callerScopes,
        out CommandResultEnvelope? receipt,
        out CommandError? error)
    {
        if (string.IsNullOrWhiteSpace(commandId))
            throw new ArgumentException("CommandId must not be empty.", nameof(commandId));
        if (string.IsNullOrWhiteSpace(callerId))
            throw new ArgumentException("CallerId must not be empty.", nameof(callerId));
        ArgumentNullException.ThrowIfNull(callerScopes);

        lock (_gate)
        {
            if (!_entries.TryGetValue(commandId, out LedgerEntry? entry))
            {
                receipt = null;
                error = null;
                return false;
            }

            if (!IsAuthorized(entry, callerId, callerScopes))
            {
                receipt = null;
                error = new CommandError(
                    CommandErrorCode.Unauthorized,
                    $"Caller '{callerId}' is not authorized to read receipt for command '{commandId}'.");
                return false;
            }

            if (entry.State != CommandLedgerEntryState.Completed)
            {
                receipt = null;
                error = null;
                return false;
            }

            receipt = entry.FrozenResult!.WithReplayFlag();
            error = null;
            return true;
        }
    }

    public bool TryGetState(string commandId, out CommandLedgerEntryState state)
    {
        if (string.IsNullOrWhiteSpace(commandId))
        {
            state = default;
            return false;
        }

        lock (_gate)
        {
            if (_entries.TryGetValue(commandId, out LedgerEntry? entry))
            {
                state = entry.State;
                return true;
            }

            state = default;
            return false;
        }
    }

    private static bool IsAuthorized(LedgerEntry entry, string callerId, CommandScopeSet callerScopes) =>
        string.Equals(entry.CallerId, callerId, StringComparison.Ordinal) &&
        callerScopes.Covers(entry.Scopes);

    private void EvictExcessCompletedEntriesLocked()
    {
        while (_completedCount > _maxCompletedEntries && _completedEvictionOrder.First is { } oldestNode)
        {
            string oldestCommandId = oldestNode.Value;
            _completedEvictionOrder.RemoveFirst();

            if (_entries.TryGetValue(oldestCommandId, out LedgerEntry? candidate) &&
                candidate.State == CommandLedgerEntryState.Completed)
            {
                _retired.Add(oldestCommandId, candidate.CallerId);
                _retirementOrder.Enqueue(oldestCommandId);
                if (_retired.Count > _retirementCapacity)
                {
                    _retired.Remove(_retirementOrder.Dequeue());
                    // A disconnected SDK can no longer prove that an unknown id was never sent.
                    _recoveryWindow = Guid.NewGuid().ToString("N");
                }
                _entries.Remove(oldestCommandId);
                _completedCount--;
            }
        }
    }

    private sealed class LedgerEntry
    {
        public string CommandId { get; }
        public string RequestHash { get; }
        public string CallerId { get; }
        public CommandScopeSet Scopes { get; }
        public long LeaseId { get; }
        public CommandLedgerEntryState State { get; private set; }
        public TaskCompletionSource<CommandResultEnvelope>? CompletionSource { get; private set; }
        public CommandResultEnvelope? FrozenResult { get; private set; }

        public LedgerEntry(
            string commandId,
            string requestHash,
            string callerId,
            CommandScopeSet scopes,
            long leaseId)
        {
            CommandId = commandId;
            RequestHash = requestHash;
            CallerId = callerId;
            Scopes = scopes;
            LeaseId = leaseId;
            State = CommandLedgerEntryState.InFlight;
            CompletionSource = new TaskCompletionSource<CommandResultEnvelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public void MarkCompleted(CommandResultEnvelope frozenResult)
        {
            FrozenResult = frozenResult;
            State = CommandLedgerEntryState.Completed;
            CompletionSource = null;
        }
    }
}
