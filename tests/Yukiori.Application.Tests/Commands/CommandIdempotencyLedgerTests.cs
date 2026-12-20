// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Xunit;
using Yukiori.Application.Commands;

namespace Yukiori.Application.Tests.Commands;

public sealed class CommandIdempotencyLedgerTests
{
    private static readonly DateTimeOffset FixedUtc = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void DuplicateSubmissionReplaysFrozenReceiptWithReplayFlag()
    {
        var ledger = new CommandIdempotencyLedger(maxCompletedEntries: 16);
        var scopes = CommandScopeSet.Of("scene.write", "timeline.write");

        CommandLedgerAcquisition first = ledger.Acquire("cmd-1", "hash-a", "caller-a", scopes);
        Assert.Equal(CommandLedgerAcquisitionKind.AcquiredAsLeader, first.Kind);

        var original = CommandResultEnvelope.Success(
            CommandProtocolVersion.V1,
            "cmd-1",
            new ProjectRevision("doc-1", 1),
            "{\"ok\":true}",
            FixedUtc);
        ledger.Complete("cmd-1", first.LeaseId, original);

        CommandLedgerAcquisition duplicate = ledger.Acquire("cmd-1", "hash-a", "caller-a", scopes);
        Assert.Equal(CommandLedgerAcquisitionKind.ReplayedCompleted, duplicate.Kind);
        Assert.NotNull(duplicate.FrozenResult);
        Assert.True(duplicate.FrozenResult.ReplayedFromLedger);
        Assert.True(original.HasSameReceiptPayload(duplicate.FrozenResult));
    }

    [Fact]
    public async Task ConcurrentSingleFlightCoalescesAndIsolatesJoinerCancellation()
    {
        var ledger = new CommandIdempotencyLedger(maxCompletedEntries: 16);
        var scopes = CommandScopeSet.Of("scene.write");

        CommandLedgerAcquisition leader = ledger.Acquire("cmd-sf", "hash-sf", "caller-a", scopes);
        Assert.Equal(CommandLedgerAcquisitionKind.AcquiredAsLeader, leader.Kind);

        CommandLedgerAcquisition joiner1 = ledger.Acquire("cmd-sf", "hash-sf", "caller-a", scopes);
        CommandLedgerAcquisition joiner2 = ledger.Acquire("cmd-sf", "hash-sf", "caller-a", scopes);
        Assert.Equal(CommandLedgerAcquisitionKind.JoinedInFlight, joiner1.Kind);
        Assert.Equal(CommandLedgerAcquisitionKind.JoinedInFlight, joiner2.Kind);
        Assert.Same(joiner1.InFlightTask, joiner2.InFlightTask);

        using var cancelJoiner1 = new CancellationTokenSource();
        cancelJoiner1.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => joiner1.InFlightTask!.WaitAsync(cancelJoiner1.Token));

        Assert.Equal(1, ledger.InFlightCount);

        var committed = CommandResultEnvelope.Success(
            CommandProtocolVersion.V1,
            "cmd-sf",
            new ProjectRevision("doc-1", 2),
            "{\"joined\":true}",
            FixedUtc);
        ledger.Complete("cmd-sf", leader.LeaseId, committed);

        CommandResultEnvelope joiner2Result = await joiner2.InFlightTask!;
        Assert.True(joiner2Result.ReplayedFromLedger);
        Assert.True(committed.HasSameReceiptPayload(joiner2Result));
    }

    [Fact]
    public void RetryAuthorizationRequiresMatchingCallerIdAndCoveringScopes()
    {
        var ledger = new CommandIdempotencyLedger(maxCompletedEntries: 16);
        var originalScopes = CommandScopeSet.Of("scene.write", "motion.write");
        var supersetScopes = CommandScopeSet.Of("scene.write", "motion.write", "export.run");
        var insufficientScopes = CommandScopeSet.Of("scene.write");

        CommandLedgerAcquisition leader = ledger.Acquire("cmd-auth", "hash-1", "caller-a", originalScopes);
        Assert.Equal(CommandLedgerAcquisitionKind.AcquiredAsLeader, leader.Kind);

        CommandLedgerAcquisition wrongCallerInFlight = ledger.Acquire("cmd-auth", "hash-1", "caller-b", originalScopes);
        Assert.Equal(CommandLedgerAcquisitionKind.RejectedUnauthorized, wrongCallerInFlight.Kind);
        Assert.Equal(CommandErrorCode.Unauthorized, wrongCallerInFlight.Error?.Code);

        CommandLedgerAcquisition narrowScopeInFlight = ledger.Acquire("cmd-auth", "hash-1", "caller-a", insufficientScopes);
        Assert.Equal(CommandLedgerAcquisitionKind.RejectedUnauthorized, narrowScopeInFlight.Kind);
        Assert.Equal(CommandErrorCode.Unauthorized, narrowScopeInFlight.Error?.Code);

        var committed = CommandResultEnvelope.Success(
            CommandProtocolVersion.V1,
            "cmd-auth",
            new ProjectRevision("doc-1", 1),
            "{\"secret\":42}",
            FixedUtc);
        ledger.Complete("cmd-auth", leader.LeaseId, committed);

        Assert.False(ledger.TryGetReceipt("cmd-auth", "caller-b", originalScopes, out CommandResultEnvelope? leakedA, out CommandError? errA));
        Assert.Null(leakedA);
        Assert.Equal(CommandErrorCode.Unauthorized, errA?.Code);

        Assert.False(ledger.TryGetReceipt("cmd-auth", "caller-a", insufficientScopes, out CommandResultEnvelope? leakedB, out CommandError? errB));
        Assert.Null(leakedB);
        Assert.Equal(CommandErrorCode.Unauthorized, errB?.Code);

        Assert.True(ledger.TryGetReceipt("cmd-auth", "caller-a", supersetScopes, out CommandResultEnvelope? receipt, out CommandError? okErr));
        Assert.Null(okErr);
        Assert.NotNull(receipt);
        Assert.True(receipt.ReplayedFromLedger);
        Assert.True(committed.HasSameReceiptPayload(receipt));
    }

    [Fact]
    public void SameCommandIdWithDifferentHashRejectsIdempotencyConflictInBothStates()
    {
        var ledger = new CommandIdempotencyLedger(maxCompletedEntries: 16);
        var scopes = CommandScopeSet.Of("scene.write");

        CommandLedgerAcquisition leader = ledger.Acquire("cmd-conflict", "hash-original", "caller-a", scopes);
        Assert.Equal(CommandLedgerAcquisitionKind.AcquiredAsLeader, leader.Kind);

        CommandLedgerAcquisition conflictInFlight = ledger.Acquire("cmd-conflict", "hash-modified", "caller-a", scopes);
        Assert.Equal(CommandLedgerAcquisitionKind.RejectedConflict, conflictInFlight.Kind);
        Assert.Equal(CommandErrorCode.IdempotencyConflict, conflictInFlight.Error?.Code);

        ledger.Complete(
            "cmd-conflict",
            leader.LeaseId,
            CommandResultEnvelope.Success(CommandProtocolVersion.V1, "cmd-conflict", new ProjectRevision("doc-1", 1), "{}", FixedUtc));

        CommandLedgerAcquisition conflictCompleted = ledger.Acquire("cmd-conflict", "hash-modified", "caller-a", scopes);
        Assert.Equal(CommandLedgerAcquisitionKind.RejectedConflict, conflictCompleted.Kind);
        Assert.Equal(CommandErrorCode.IdempotencyConflict, conflictCompleted.Error?.Code);
    }

    [Fact]
    public void EvictedCommandCannotReacquireLeaseOrReplaceACompletedCommand()
    {
        var ledger = new CommandIdempotencyLedger(maxCompletedEntries: 1);
        var scopes = CommandScopeSet.Of("scene.write");
        foreach (string id in new[] { "first", "second" })
        {
            var lease = ledger.Acquire(id, "original", "caller", scopes);
            ledger.Complete(id, lease.LeaseId,
                CommandResultEnvelope.Success(CommandProtocolVersion.V1, id, new ProjectRevision(id, 0), "{}", FixedUtc));
        }

        foreach (string hash in new[] { "original", "changed" })
        {
            var retired = ledger.Acquire("first", hash, "caller", scopes);
            Assert.Equal(CommandLedgerAcquisitionKind.RejectedConflict, retired.Kind);
            Assert.Equal(CommandErrorCode.IdempotencyConflict, retired.Error!.Code);
        }

        Assert.Equal(CommandLedgerAcquisitionKind.ReplayedCompleted,
            ledger.Acquire("second", "original", "caller", scopes).Kind);
        Assert.Equal(1, ledger.CompletedCount);
        Assert.Equal(0, ledger.InFlightCount);
    }

    [Fact]
    public void BoundedEvictionOnlyEvictsOldestCompletedAndNeverEvictsInFlight()
    {
        var ledger = new CommandIdempotencyLedger(maxCompletedEntries: 2);
        var scopes = CommandScopeSet.Of("scene.write");

        CommandLedgerAcquisition inFlight1 = ledger.Acquire("inflight-1", "h-if1", "caller-a", scopes);
        CommandLedgerAcquisition inFlight2 = ledger.Acquire("inflight-2", "h-if2", "caller-a", scopes);
        CommandLedgerAcquisition inFlight3 = ledger.Acquire("inflight-3", "h-if3", "caller-a", scopes);
        Assert.Equal(3, ledger.InFlightCount);

        for (int i = 1; i <= 6; i++)
        {
            string id = $"done-{i}";
            CommandLedgerAcquisition acq = ledger.Acquire(id, $"h-{i}", "caller-a", scopes);
            Assert.Equal(CommandLedgerAcquisitionKind.AcquiredAsLeader, acq.Kind);
            ledger.Complete(
                id,
                acq.LeaseId,
                CommandResultEnvelope.Success(CommandProtocolVersion.V1, id, new ProjectRevision("doc-1", i), "{}", FixedUtc));
        }

        Assert.Equal(3, ledger.InFlightCount);
        Assert.Equal(2, ledger.CompletedCount);
        Assert.Equal(5, ledger.TotalCount);

        Assert.True(ledger.TryGetState("inflight-1", out CommandLedgerEntryState s1) && s1 == CommandLedgerEntryState.InFlight);
        Assert.True(ledger.TryGetState("inflight-2", out CommandLedgerEntryState s2) && s2 == CommandLedgerEntryState.InFlight);
        Assert.True(ledger.TryGetState("inflight-3", out CommandLedgerEntryState s3) && s3 == CommandLedgerEntryState.InFlight);

        Assert.False(ledger.TryGetState("done-1", out _));
        Assert.False(ledger.TryGetState("done-4", out _));
        Assert.True(ledger.TryGetState("done-5", out CommandLedgerEntryState s5) && s5 == CommandLedgerEntryState.Completed);
        Assert.True(ledger.TryGetState("done-6", out CommandLedgerEntryState s6) && s6 == CommandLedgerEntryState.Completed);

        ledger.Complete(
            "inflight-1",
            inFlight1.LeaseId,
            CommandResultEnvelope.Success(CommandProtocolVersion.V1, "inflight-1", new ProjectRevision("doc-1", 7), "{}", FixedUtc));
        ledger.Complete(
            "inflight-2",
            inFlight2.LeaseId,
            CommandResultEnvelope.Success(CommandProtocolVersion.V1, "inflight-2", new ProjectRevision("doc-1", 8), "{}", FixedUtc));
        ledger.Complete(
            "inflight-3",
            inFlight3.LeaseId,
            CommandResultEnvelope.Success(CommandProtocolVersion.V1, "inflight-3", new ProjectRevision("doc-1", 9), "{}", FixedUtc));

        Assert.Equal(0, ledger.InFlightCount);
        Assert.Equal(2, ledger.CompletedCount);
        Assert.True(ledger.TryGetState("inflight-2", out _));
        Assert.True(ledger.TryGetState("inflight-3", out _));
    }
}
