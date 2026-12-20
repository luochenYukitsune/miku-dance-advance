// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

namespace Yukiori.Application.Commands;

/// <summary>
/// Context passed to <see cref="ICommandExecutionTarget"/> inside the serialized command execution gate.
/// </summary>
public sealed record CommandExecutionContext(
    CommandEnvelope Envelope,
    string CanonicalPayloadJson,
    ProjectRevision CurrentRevision);

/// <summary>
/// Target execution output returned before the coordinator commits the revision, ledger receipt, and event.
/// </summary>
public sealed record CommandTargetOutcome(
    string? ResultJson,
    RevisionMutationKind MutationKind = RevisionMutationKind.Apply,
    string? EventPayloadJson = null,
    bool AdvancesRevision = true,
    bool EmitEvent = true,
    string? NewDocumentId = null,
    long NewDocumentInitialRevision = 0,
    bool IrreversibleCommit = false)
{
    /// <summary>Revision paired with a read-only result while its snapshot was captured.</summary>
    public ProjectRevision? CapturedRevision { get; init; }
}

/// <summary>
/// Checked exception thrown by an <see cref="ICommandExecutionTarget"/> to reject a command with a specific
/// protocol <see cref="CommandError"/> without advancing the document revision or emitting any event.
/// </summary>
public sealed class CommandRejectedException : Exception
{
    public CommandError Error { get; }

    public CommandRejectedException(CommandError error, Exception? innerException = null)
        : base((error ?? throw new ArgumentNullException(nameof(error))).Message, innerException)
    {
        Error = error;
    }
}

/// <summary>
/// Single-owner execution target invoked serially by <see cref="UnifiedCommandCoordinator"/>.
/// </summary>
public interface ICommandExecutionTarget
{
    ValueTask<CommandTargetOutcome> ExecuteAsync(
        CommandExecutionContext context,
        CancellationToken cancellationToken);

    ValueTask RollbackAsync(
        CommandExecutionContext context,
        Exception? failure,
        CancellationToken cancellationToken);
}

/// <summary>
/// Serialized cross-language command coordinator that validates envelopes and canonical JSON,
/// enforces idempotency/single-flight semantics, executes targets under a single serial gate,
/// commits <see cref="CommandLedgerEntryState.Completed"/> receipts strictly before publishing events,
/// and rolls back state with zero emitted events on exceptions or cancellation.
/// </summary>
public sealed class UnifiedCommandCoordinator : IDisposable
{
    private readonly ICommandExecutionTarget _target;
    private readonly ProjectRevisionState _revisionState;
    private readonly CommandIdempotencyLedger _ledger;
    private readonly CommandEventStream _eventStream;
    private readonly CanonicalJsonOptions _jsonOptions;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _executionGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Lock _lifecycleLock = new();
    private readonly Lock _hostMutationGate = new();
    private Queue<HostMutation>? _afterCommand;
    private int _activeCount;
    private bool _disposing;
    private bool _resourcesDisposed;

    public UnifiedCommandCoordinator(
        ICommandExecutionTarget target,
        ProjectRevisionState revisionState,
        CommandIdempotencyLedger? ledger = null,
        CommandEventStream? eventStream = null,
        CanonicalJsonOptions? jsonOptions = null,
        TimeProvider? timeProvider = null)
    {
        _target = target ?? throw new ArgumentNullException(nameof(target));
        _revisionState = revisionState ?? throw new ArgumentNullException(nameof(revisionState));
        _ledger = ledger ?? new CommandIdempotencyLedger();
        _eventStream = eventStream ?? new CommandEventStream();
        _jsonOptions = jsonOptions ?? CanonicalJsonOptions.Default;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public ProjectRevisionState RevisionState => _revisionState;
    public CommandIdempotencyLedger Ledger => _ledger;
    public CommandEventStream EventStream => _eventStream;

    private readonly record struct HostMutation(string DocumentId, string Name, RevisionMutationKind Kind);

    // Local edits before the command reaches its owner must immediately invalidate stale writes.
    // Once the owner applies the command, preserve its place in history until its receipt is final.
    internal void ObserveHostMutation(string documentId, string name, RevisionMutationKind kind, bool fromCommand)
    {
        var change = new HostMutation(documentId, name, kind);
        lock (_hostMutationGate)
        {
            if (fromCommand)
            {
                if (_executionGate.CurrentCount == 0)
                    _afterCommand ??= new();
                return;
            }

            if (_afterCommand is not null)
            {
                _afterCommand.Enqueue(change);
                return;
            }
        }
        PublishHostMutation(change);
    }

    private void PublishHostMutation(HostMutation change)
    {
        if (_revisionState.TryAdvanceIfExpected(change.DocumentId, null, change.Kind, out var revision))
            _eventStream.Publish(Guid.NewGuid().ToString("N"), change.Name, revision, change.Kind, null, ReceiptTime());
    }

    private void FlushHostMutations()
    {
        while (true)
        {
            HostMutation next;
            lock (_hostMutationGate)
            {
                if (_afterCommand is null || !_afterCommand.TryDequeue(out next))
                {
                    _afterCommand = null;
                    return;
                }
            }
            // Subscribers may cause further edits. Never invoke them under the queue lock.
            PublishHostMutation(next);
        }
    }

    public async Task<CommandResultEnvelope> SubmitAsync(
        CommandEnvelope envelope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        EnterSubmission();

        try
        {
            if (!envelope.TryValidate(out CommandError? validationError))
            {
                return CommandResultEnvelope.Failure(
                    envelope.ProtocolVersion,
                    envelope.CommandId,
                    validationError!,
                    _revisionState.Current,
                    ReceiptTime());
            }

            if (!CanonicalJsonHasher.TryCanonicalizeAndHash(
                envelope.PayloadJson,
                out CanonicalJsonDigest payloadDigest,
                out CommandError? payloadError,
                _jsonOptions))
            {
                return CommandResultEnvelope.Failure(
                    envelope.ProtocolVersion,
                    envelope.CommandId,
                    payloadError!,
                    _revisionState.Current,
                    ReceiptTime());
            }

            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposing), this);

            string requestHash = CanonicalJsonHasher.ComputeCommandRequestHash(envelope, payloadDigest.CanonicalJson);
            CommandLedgerAcquisition acquisition = _ledger.Acquire(
                envelope.CommandId,
                requestHash,
                envelope.CallerId,
                envelope.Scopes);

            switch (acquisition.Kind)
            {
                case CommandLedgerAcquisitionKind.ReplayedCompleted:
                    return acquisition.FrozenResult!;

                case CommandLedgerAcquisitionKind.RejectedUnauthorized:
                case CommandLedgerAcquisitionKind.RejectedConflict:
                    return CommandResultEnvelope.Failure(
                        envelope.ProtocolVersion,
                        envelope.CommandId,
                        acquisition.Error!,
                        _revisionState.Current,
                        ReceiptTime());

                case CommandLedgerAcquisitionKind.JoinedInFlight:
                    return await WaitForJoinedInFlightAsync(envelope, acquisition.InFlightTask!, cancellationToken)
                        .ConfigureAwait(false);

                case CommandLedgerAcquisitionKind.AcquiredAsLeader:
                    return await ExecuteAsLeaderAsync(
                        envelope,
                        payloadDigest.CanonicalJson,
                        acquisition.LeaseId,
                        cancellationToken).ConfigureAwait(false);

                default:
                    throw new InvalidOperationException($"Unsupported ledger acquisition kind '{acquisition.Kind}'.");
            }
        }
        finally
        {
            ReleaseLifecycleRef();
        }
    }

    public bool TryGetCompletedReceipt(
        string commandId,
        string callerId,
        CommandScopeSet callerScopes,
        out CommandResultEnvelope? receipt,
        out CommandError? error) =>
        _ledger.TryGetReceipt(commandId, callerId, callerScopes, out receipt, out error);

    public void Dispose()
    {
        bool firstDispose = false;
        lock (_lifecycleLock)
        {
            if (!_disposing)
            {
                _disposing = true;
                _activeCount++;
                firstDispose = true;
            }
        }

        if (!firstDispose)
            return;

        try
        {
            _disposeCts.Cancel();
        }
        finally
        {
            ReleaseLifecycleRef();
        }
    }

    private void EnterSubmission()
    {
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposing, this);
            _activeCount++;
        }
    }

    private void ReleaseLifecycleRef()
    {
        bool shouldDisposeResources = false;
        lock (_lifecycleLock)
        {
            _activeCount--;
            if (_disposing && _activeCount == 0 && !_resourcesDisposed)
            {
                _resourcesDisposed = true;
                shouldDisposeResources = true;
            }
        }

        if (shouldDisposeResources)
        {
            _disposeCts.Dispose();
            _executionGate.Dispose();
        }
    }

    private async Task<CommandResultEnvelope> WaitForJoinedInFlightAsync(
        CommandEnvelope envelope,
        Task<CommandResultEnvelope> inFlightTask,
        CancellationToken cancellationToken)
    {
        try
        {
            return await inFlightTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return CommandResultEnvelope.Failure(
                envelope.ProtocolVersion,
                envelope.CommandId,
                new CommandError(CommandErrorCode.Cancelled, "Caller cancelled while waiting for in-flight command."),
                _revisionState.Current,
                ReceiptTime());
        }
    }

    private async Task<CommandResultEnvelope> ExecuteAsLeaderAsync(
        CommandEnvelope envelope,
        string canonicalPayloadJson,
        long leaseId,
        CancellationToken cancellationToken)
    {
        bool gateAcquired = false;
        CommandExecutionContext? context = null;
        bool targetInvoked = false;
        bool committed = false;
        bool effectIsFinal = false;
        bool abandonedForDisposal = false;

        try
        {
            if (Volatile.Read(ref _disposing))
            {
                abandonedForDisposal = true;
                throw AbandonForDisposal(envelope, leaseId);
            }

            try
            {
                using CancellationTokenSource waitCts = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken,
                    _disposeCts.Token);
                await _executionGate.WaitAsync(waitCts.Token).ConfigureAwait(false);
                gateAcquired = true;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && _disposeCts.IsCancellationRequested)
            {
                abandonedForDisposal = true;
                throw AbandonForDisposal(envelope, leaseId);
            }

            if (Volatile.Read(ref _disposing))
            {
                abandonedForDisposal = true;
                throw AbandonForDisposal(envelope, leaseId);
            }

            ProjectRevision currentRevision = _revisionState.Current;
            if (!_revisionState.MatchesExpected(envelope.DocumentId, envelope.ExpectedRevision))
            {
                var conflictReceipt = CommandResultEnvelope.Failure(
                    envelope.ProtocolVersion,
                    envelope.CommandId,
                    new CommandError(
                        CommandErrorCode.RevisionConflict,
                        $"Expected document/revision ({envelope.DocumentId ?? "*"}@{envelope.ExpectedRevision?.ToString() ?? "*"}) does not match current state ({currentRevision})."),
                    currentRevision,
                    ReceiptTime());

                _ledger.Complete(envelope.CommandId, leaseId, conflictReceipt);
                return conflictReceipt;
            }

            cancellationToken.ThrowIfCancellationRequested();

            context = new CommandExecutionContext(envelope, canonicalPayloadJson, currentRevision);
            targetInvoked = true;
            CommandTargetOutcome outcome = await _target.ExecuteAsync(context, cancellationToken).ConfigureAwait(false);

            effectIsFinal = outcome.IrreversibleCommit;
            // Once a target crosses an irreversible commit boundary (such as scene.new resetting
            // the live workspace document), commit the coordinator transition atomically even if
            // cancellation arrived after the irreversible host mutation took effect.
            // For reversible outcomes, attempt rollback on post-execute cancellation; only report
            // Cancelled and abandon the in-flight lease if rollback actually succeeds. If rollback
            // fails, the mutation remains in effect on the target, so commit the outcome atomically
            // rather than falsely reporting rollback and permitting duplicate retry execution.
            if (!outcome.IrreversibleCommit && cancellationToken.IsCancellationRequested)
            {
                string? rollbackNote = await SafeRollbackAsync(
                    context,
                    new OperationCanceledException("Command execution was cancelled after target applied.", cancellationToken))
                    .ConfigureAwait(false);

                if (rollbackNote is null)
                {
                    var cancelledReceipt = CommandResultEnvelope.Failure(
                        envelope.ProtocolVersion,
                        envelope.CommandId,
                        new CommandError(CommandErrorCode.Cancelled, "Command execution was cancelled and rolled back."),
                        _revisionState.Current,
                        ReceiptTime());

                    _ledger.AbandonInFlight(envelope.CommandId, leaseId, cancelledReceipt);
                    return cancelledReceipt;
                }
                effectIsFinal = true;
            }

            DateTimeOffset completedAtUtc = ReceiptTime();
            ProjectRevision updatedRevision = ApplyRevisionTransition(outcome, currentRevision);
            CommandResultEnvelope frozenReceipt = CommandResultEnvelope.Success(
                envelope.ProtocolVersion,
                envelope.CommandId,
                updatedRevision,
                outcome.ResultJson,
                completedAtUtc);

            // Commit Completed receipt strictly before publishing any event so subscribers observe
            // the completed receipt immediately upon receiving the notification.
            _ledger.Complete(envelope.CommandId, leaseId, frozenReceipt);
            committed = true;

            if (outcome.EmitEvent)
            {
                _eventStream.Publish(
                    envelope.CommandId,
                    envelope.CommandName,
                    updatedRevision,
                    outcome.MutationKind,
                    outcome.EventPayloadJson ?? outcome.ResultJson,
                    completedAtUtc);
            }

            return frozenReceipt;
        }
        catch (ObjectDisposedException) when (abandonedForDisposal)
        {
            throw;
        }
        catch (Exception ex) when (!committed && effectIsFinal)
        {
            // The host effect is already durable. A failed revision transition must not authorize a retry.
            var receipt = CommandResultEnvelope.Failure(
                envelope.ProtocolVersion, envelope.CommandId,
                new CommandError(CommandErrorCode.ExecutionFailed,
                    "The command took effect, but coordinator finalization failed.", ex.Message),
                _revisionState.Current, ReceiptTime());
            _ledger.Complete(envelope.CommandId, leaseId, receipt);
            return receipt;
        }
        catch (OperationCanceledException ex) when (!committed)
        {
            string? rollbackNote = targetInvoked && context is not null
                ? await SafeRollbackAsync(context, ex).ConfigureAwait(false)
                : null;

            string message = rollbackNote is null
                ? "Command execution was cancelled and rolled back."
                : "Command execution was cancelled, but rollback failed.";

            var cancelledReceipt = CommandResultEnvelope.Failure(
                envelope.ProtocolVersion,
                envelope.CommandId,
                new CommandError(CommandErrorCode.Cancelled, message, rollbackNote),
                _revisionState.Current,
                ReceiptTime());

            FinishFailure(cancelledReceipt, leaseId, rollbackNote);
            return cancelledReceipt;
        }
        catch (CommandRejectedException ex) when (!committed)
        {
            string? rollbackNote = targetInvoked && context is not null
                ? await SafeRollbackAsync(context, ex).ConfigureAwait(false)
                : null;

            CommandError error = rollbackNote is null
                ? ex.Error
                : new CommandError(
                    ex.Error.Code,
                    ex.Error.Message,
                    ex.Error.Details is null
                        ? $"rollback error: {rollbackNote}"
                        : $"{ex.Error.Details}; rollback error: {rollbackNote}");

            var rejectedReceipt = CommandResultEnvelope.Failure(
                envelope.ProtocolVersion,
                envelope.CommandId,
                error,
                _revisionState.Current,
                ReceiptTime());

            FinishFailure(rejectedReceipt, leaseId, rollbackNote);
            return rejectedReceipt;
        }
        catch (Exception ex) when (!committed)
        {
            string? rollbackNote = targetInvoked && context is not null
                ? await SafeRollbackAsync(context, ex).ConfigureAwait(false)
                : null;

            string message = rollbackNote is null
                ? "Command execution failed and was rolled back."
                : "Command execution failed and rollback failed.";
            string details = rollbackNote is null ? ex.Message : $"{ex.Message}; rollback error: {rollbackNote}";
            var failedReceipt = CommandResultEnvelope.Failure(
                envelope.ProtocolVersion,
                envelope.CommandId,
                new CommandError(CommandErrorCode.ExecutionFailed, message, details),
                _revisionState.Current,
                ReceiptTime());

            FinishFailure(failedReceipt, leaseId, rollbackNote);
            return failedReceipt;
        }
        finally
        {
            if (gateAcquired)
            {
                try { FlushHostMutations(); }
                finally { _executionGate.Release(); }
            }
        }
    }

    private void FinishFailure(CommandResultEnvelope receipt, long leaseId, string? rollbackError)
    {
        // A rejection is retryable only when the target was untouched or successfully restored.
        if (rollbackError is null)
            _ledger.AbandonInFlight(receipt.CommandId, leaseId, receipt);
        else
            _ledger.Complete(receipt.CommandId, leaseId, receipt);
    }

    private DateTimeOffset ReceiptTime()
    {
        // Receipt metadata must not strand a lease or invalidate an already published result.
        try { return _timeProvider.GetUtcNow(); }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("Command receipt clock failed ({0}), using UTC.", error.GetType().Name);
            return DateTimeOffset.UtcNow;
        }
    }

    private ObjectDisposedException AbandonForDisposal(CommandEnvelope envelope, long leaseId)
    {
        var disposedReceipt = CommandResultEnvelope.Failure(
            envelope.ProtocolVersion,
            envelope.CommandId,
            new CommandError(
                CommandErrorCode.Cancelled,
                "Command coordinator was disposed before command execution started."),
            _revisionState.Current,
            ReceiptTime());

        _ledger.AbandonInFlight(envelope.CommandId, leaseId, disposedReceipt);
        return new ObjectDisposedException(GetType().FullName, "Command coordinator was disposed before command execution started.");
    }

    private ProjectRevision ApplyRevisionTransition(CommandTargetOutcome outcome, ProjectRevision currentRevision)
    {
        if (outcome.NewDocumentId is not null)
            return _revisionState.SwitchDocument(outcome.NewDocumentId, outcome.NewDocumentInitialRevision);

        if (!outcome.AdvancesRevision)
            return outcome.CapturedRevision ?? currentRevision;

        return _revisionState.Advance(outcome.MutationKind);
    }

    private async ValueTask<string?> SafeRollbackAsync(CommandExecutionContext context, Exception failure)
    {
        try
        {
            await _target.RollbackAsync(context, failure, CancellationToken.None).ConfigureAwait(false);
            return null;
        }
        catch (Exception rollbackEx)
        {
            return rollbackEx.Message;
        }
    }
}
