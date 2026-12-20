// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Reflection;
using System.Text;
using Xunit;
using Yukiori.Application.Commands;

namespace Yukiori.Application.Tests.Commands;

public sealed class UnifiedCommandCoordinatorTests
{
    [Fact]
    public async Task CommitsCompletedReceiptStrictlyBeforePublishingEventInsideSerialGate()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var target = new RecordingTarget();
        var revisions = new ProjectRevisionState("doc-1", 0);
        var ledger = new CommandIdempotencyLedger();
        var stream = new CommandEventStream();
        using var coordinator = new UnifiedCommandCoordinator(target, revisions, ledger, stream);

        bool ledgerWasCompletedDuringEvent = false;
        CommandResultEnvelope? receiptObservedInEvent = null;
        var scopes = CommandScopeSet.Of("scene.write");

        using IDisposable sub = stream.Subscribe(evt =>
        {
            ledgerWasCompletedDuringEvent =
                ledger.TryGetState(evt.CommandId, out CommandLedgerEntryState state) &&
                state == CommandLedgerEntryState.Completed;

            ledger.TryGetReceipt(evt.CommandId, "caller-1", scopes, out receiptObservedInEvent, out _);
        });

        var envelope = new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-order-1",
            "scene.move",
            "caller-1",
            scopes,
            documentId: "doc-1",
            expectedRevision: 0,
            payloadJson: "{\"x\": 1.0, \"a\": 2}");

        CommandResultEnvelope result = await coordinator.SubmitAsync(envelope, ct);

        Assert.True(result.Succeeded);
        Assert.False(result.ReplayedFromLedger);
        Assert.Equal(new ProjectRevision("doc-1", 1), result.Revision);
        Assert.True(ledgerWasCompletedDuringEvent);
        Assert.NotNull(receiptObservedInEvent);
        Assert.True(receiptObservedInEvent.ReplayedFromLedger);
        Assert.True(result.HasSameReceiptPayload(receiptObservedInEvent));
        Assert.Equal("{\"a\":2,\"x\":1}", target.LastCanonicalPayload);
    }

    [Fact]
    public async Task SerializesDistinctCommandsAndCoalescesConcurrentSingleFlight()
    {
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int activeExecutions = 0;
        int maxConcurrentExecutions = 0;
        int executionCount = 0;

        var target = new DelegateTarget(
            executeAsync: async (ctx, ct) =>
            {
                int current = Interlocked.Increment(ref activeExecutions);
                int observedMax;
                do
                {
                    observedMax = Volatile.Read(ref maxConcurrentExecutions);
                    if (current <= observedMax)
                        break;
                }
                while (Interlocked.CompareExchange(ref maxConcurrentExecutions, current, observedMax) != observedMax);

                try
                {
                    Interlocked.Increment(ref executionCount);
                    if (ctx.Envelope.CommandId == "cmd-a")
                    {
                        enteredFirst.TrySetResult();
                        await releaseFirst.Task.WaitAsync(ct);
                    }

                    return new CommandTargetOutcome($"{{\"cmd\":\"{ctx.Envelope.CommandId}\"}}");
                }
                finally
                {
                    Interlocked.Decrement(ref activeExecutions);
                }
            },
            rollbackAsync: (_, _, _) => ValueTask.CompletedTask);

        CancellationToken testCt = TestContext.Current.CancellationToken;
        using var coordinator = new UnifiedCommandCoordinator(target, new ProjectRevisionState("doc-1", 0));
        var scopes = CommandScopeSet.Of("scene.write");

        var cmdA1 = new CommandEnvelope(CommandProtocolVersion.V1, "cmd-a", "scene.edit", "caller-1", scopes, "doc-1", payloadJson: "{\"b\":1.0,\"a\":2}");
        var cmdA2Equivalent = new CommandEnvelope(CommandProtocolVersion.V1, "cmd-a", "scene.edit", "caller-1", scopes, "doc-1", payloadJson: "{\"a\":2,\"b\":1}");
        var cmdB = new CommandEnvelope(CommandProtocolVersion.V1, "cmd-b", "scene.edit", "caller-1", scopes, "doc-1", payloadJson: "{\"c\":3}");

        Task<CommandResultEnvelope> taskA1 = coordinator.SubmitAsync(cmdA1, testCt);
        await enteredFirst.Task.WaitAsync(TimeSpan.FromSeconds(5), testCt);

        Task<CommandResultEnvelope> taskA2 = coordinator.SubmitAsync(cmdA2Equivalent, testCt);
        Task<CommandResultEnvelope> taskB = coordinator.SubmitAsync(cmdB, testCt);

        releaseFirst.TrySetResult();
        CommandResultEnvelope[] results = await Task.WhenAll(taskA1, taskA2, taskB);

        Assert.Equal(1, maxConcurrentExecutions);
        Assert.Equal(2, executionCount);
        Assert.True(results[0].Succeeded);
        Assert.False(results[0].ReplayedFromLedger);
        Assert.True(results[1].Succeeded);
        Assert.True(results[1].ReplayedFromLedger);
        Assert.True(results[0].HasSameReceiptPayload(results[1]));
        Assert.True(results[2].Succeeded);
        Assert.Equal(new ProjectRevision("doc-1", 2), coordinator.RevisionState.Current);
        Assert.Equal(2, coordinator.EventStream.LatestSequence);
    }

    [Fact]
    public async Task TargetExceptionRollsBackStateEmitsZeroEventsAndAllowsCleanRetry()
    {
        int committedValue = 10;
        int workingValue = 10;
        int rollbackCalls = 0;
        bool shouldThrow = true;

        var target = new DelegateTarget(
            executeAsync: (_, _) =>
            {
                workingValue = 99;
                if (shouldThrow)
                    throw new InvalidOperationException("simulated target fault");

                committedValue = workingValue;
                return ValueTask.FromResult(new CommandTargetOutcome("{\"value\":99}"));
            },
            rollbackAsync: (_, _, _) =>
            {
                rollbackCalls++;
                workingValue = committedValue;
                return ValueTask.CompletedTask;
            });

        CancellationToken ct = TestContext.Current.CancellationToken;
        using var coordinator = new UnifiedCommandCoordinator(target, new ProjectRevisionState("doc-1", 0));
        var scopes = CommandScopeSet.Of("scene.write");
        var envelope = new CommandEnvelope(CommandProtocolVersion.V1, "cmd-rollback", "scene.set", "caller-1", scopes, "doc-1", 0, "{\"value\":99}");

        CommandResultEnvelope failed = await coordinator.SubmitAsync(envelope, ct);

        Assert.False(failed.Succeeded);
        Assert.Equal(CommandErrorCode.ExecutionFailed, failed.Error?.Code);
        Assert.Equal(1, rollbackCalls);
        Assert.Equal(10, workingValue);
        Assert.Equal(10, committedValue);
        Assert.Equal(new ProjectRevision("doc-1", 0), coordinator.RevisionState.Current);
        Assert.Equal(0, coordinator.EventStream.LatestSequence);
        Assert.Equal(0, coordinator.Ledger.InFlightCount);
        Assert.False(coordinator.Ledger.TryGetState("cmd-rollback", out _));

        shouldThrow = false;
        CommandResultEnvelope retried = await coordinator.SubmitAsync(envelope, ct);

        Assert.True(retried.Succeeded);
        Assert.Equal(99, committedValue);
        Assert.Equal(new ProjectRevision("doc-1", 1), retried.Revision);
        Assert.Equal(1, coordinator.EventStream.LatestSequence);
    }

    [Fact]
    public async Task CancellationRollsBackStateEmitsZeroEventsAndClearsInFlight()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int rollbackCalls = 0;
        string state = "clean";

        var target = new DelegateTarget(
            executeAsync: async (_, ct) =>
            {
                state = "dirty";
                entered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return new CommandTargetOutcome("{}");
            },
            rollbackAsync: (_, _, _) =>
            {
                rollbackCalls++;
                state = "clean";
                return ValueTask.CompletedTask;
            });

        using var coordinator = new UnifiedCommandCoordinator(target, new ProjectRevisionState("doc-1", 3));
        var envelope = new CommandEnvelope(CommandProtocolVersion.V1, "cmd-cancel", "scene.edit", "caller-1", CommandScopeSet.Of("scene.write"), "doc-1", 3, "{}");

        CancellationToken testCt = TestContext.Current.CancellationToken;
        using var cts = new CancellationTokenSource();
        Task<CommandResultEnvelope> submitTask = coordinator.SubmitAsync(envelope, cts.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), testCt);
        cts.Cancel();

        CommandResultEnvelope cancelled = await submitTask;

        Assert.False(cancelled.Succeeded);
        Assert.Equal(CommandErrorCode.Cancelled, cancelled.Error?.Code);
        Assert.Equal(1, rollbackCalls);
        Assert.Equal("clean", state);
        Assert.Equal(new ProjectRevision("doc-1", 3), coordinator.RevisionState.Current);
        Assert.Equal(0, coordinator.EventStream.LatestSequence);
        Assert.Equal(0, coordinator.Ledger.InFlightCount);
    }

    [Fact]
    public async Task RejectsDuplicateKeysUnsupportedVersionRevisionConflictAndIdempotencyConflictWithZeroSideEffects()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var target = new RecordingTarget();
        using var coordinator = new UnifiedCommandCoordinator(target, new ProjectRevisionState("doc-1", 2));
        var scopes = CommandScopeSet.Of("scene.write");

        CommandResultEnvelope badVersion = await coordinator.SubmitAsync(new CommandEnvelope(
            new CommandProtocolVersion(2, 0), "cmd-v2", "scene.edit", "caller-1", scopes, "doc-1", 2, "{}"), ct);
        Assert.False(badVersion.Succeeded);
        Assert.Equal(CommandErrorCode.UnsupportedProtocolVersion, badVersion.Error?.Code);

        CommandResultEnvelope dupKey = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1, "cmd-dup", "scene.edit", "caller-1", scopes, "doc-1", 2, "{\"a\":1,\"a\":2}"), ct);
        Assert.False(dupKey.Succeeded);
        Assert.Equal(CommandErrorCode.DuplicateJsonKey, dupKey.Error?.Code);

        CommandResultEnvelope revConflict = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1, "cmd-rev", "scene.edit", "caller-1", scopes, "doc-1", 1, "{}"), ct);
        Assert.False(revConflict.Succeeded);
        Assert.Equal(CommandErrorCode.RevisionConflict, revConflict.Error?.Code);

        Assert.Equal(0, target.ExecutionCount);
        Assert.Equal(0, coordinator.EventStream.LatestSequence);
        Assert.Equal(new ProjectRevision("doc-1", 2), coordinator.RevisionState.Current);

        CommandResultEnvelope first = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1, "cmd-ok", "scene.edit", "caller-1", scopes, "doc-1", 2, "{\"x\":1}"), ct);
        Assert.True(first.Succeeded);
        Assert.Equal(1, target.ExecutionCount);

        CommandResultEnvelope conflict = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1, "cmd-ok", "scene.edit", "caller-1", scopes, "doc-1", 2, "{\"x\":2}"), ct);
        Assert.False(conflict.Succeeded);
        Assert.Equal(CommandErrorCode.IdempotencyConflict, conflict.Error?.Code);
        Assert.Equal(1, target.ExecutionCount);
        Assert.Equal(1, coordinator.EventStream.LatestSequence);
    }

    [Fact]
    public async Task DisconnectedRetryEnforcesCallerAndScopeAuthorizationWithoutReExecuting()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var target = new RecordingTarget();
        using var coordinator = new UnifiedCommandCoordinator(target, new ProjectRevisionState("doc-1", 0));
        var writeScopes = CommandScopeSet.Of("scene.write", "timeline.write");
        var supersetScopes = CommandScopeSet.Of("scene.write", "timeline.write", "export.run");
        var narrowerScopes = CommandScopeSet.Of("scene.write");

        CommandResultEnvelope initial = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1, "cmd-retry-auth", "scene.edit", "caller-a", writeScopes, "doc-1", 0, "{\"v\":1}"), ct);
        Assert.True(initial.Succeeded);
        Assert.Equal(1, target.ExecutionCount);

        CommandResultEnvelope wrongCaller = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1, "cmd-retry-auth", "scene.edit", "caller-b", writeScopes, "doc-1", 0, "{\"v\":1}"), ct);
        Assert.False(wrongCaller.Succeeded);
        Assert.Equal(CommandErrorCode.Unauthorized, wrongCaller.Error?.Code);

        CommandResultEnvelope narrowScope = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1, "cmd-retry-auth", "scene.edit", "caller-a", narrowerScopes, "doc-1", 0, "{\"v\":1}"), ct);
        Assert.False(narrowScope.Succeeded);
        Assert.Equal(CommandErrorCode.Unauthorized, narrowScope.Error?.Code);

        CommandResultEnvelope authorizedRetry = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1, "cmd-retry-auth", "scene.edit", "caller-a", supersetScopes, "doc-1", 0, "{\"v\":1.0}"), ct);
        Assert.True(authorizedRetry.Succeeded);
        Assert.True(authorizedRetry.ReplayedFromLedger);
        Assert.True(initial.HasSameReceiptPayload(authorizedRetry));
        Assert.Equal(1, target.ExecutionCount);

        Assert.False(coordinator.TryGetCompletedReceipt("cmd-retry-auth", "caller-b", writeScopes, out _, out CommandError? err));
        Assert.Equal(CommandErrorCode.Unauthorized, err?.Code);

        Assert.True(coordinator.TryGetCompletedReceipt("cmd-retry-auth", "caller-a", supersetScopes, out CommandResultEnvelope? lookedUp, out CommandError? okErr));
        Assert.Null(okErr);
        Assert.NotNull(lookedUp);
        Assert.True(initial.HasSameReceiptPayload(lookedUp));
    }

    [Fact]
    public async Task UndoRedoAdvanceMonotonicallyAndReplayViaEventStream()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var target = new DelegateTarget(
            executeAsync: (ctx, _) =>
            {
                RevisionMutationKind kind = ctx.Envelope.CommandName switch
                {
                    "history.undo" => RevisionMutationKind.Undo,
                    "history.redo" => RevisionMutationKind.Redo,
                    _ => RevisionMutationKind.Apply
                };
                return ValueTask.FromResult(new CommandTargetOutcome(ctx.CanonicalPayloadJson, MutationKind: kind));
            },
            rollbackAsync: (_, _, _) => ValueTask.CompletedTask);

        using var coordinator = new UnifiedCommandCoordinator(
            target,
            new ProjectRevisionState("doc-1", 0),
            eventStream: new CommandEventStream(ringBufferCapacity: 2));
        var scopes = CommandScopeSet.Of("scene.write");

        CommandResultEnvelope r1 = await coordinator.SubmitAsync(new CommandEnvelope(CommandProtocolVersion.V1, "c1", "scene.edit", "u1", scopes, "doc-1", 0, "{}"), ct);
        CommandResultEnvelope r2 = await coordinator.SubmitAsync(new CommandEnvelope(CommandProtocolVersion.V1, "c2", "history.undo", "u1", scopes, "doc-1", 1, "{}"), ct);
        CommandResultEnvelope r3 = await coordinator.SubmitAsync(new CommandEnvelope(CommandProtocolVersion.V1, "c3", "history.redo", "u1", scopes, "doc-1", 2, "{}"), ct);

        Assert.Equal(new ProjectRevision("doc-1", 1), r1.Revision);
        Assert.Equal(new ProjectRevision("doc-1", 2), r2.Revision);
        Assert.Equal(new ProjectRevision("doc-1", 3), r3.Revision);

        CommandEventReplayResult delta = coordinator.EventStream.ReadSince(1);
        Assert.False(delta.RequiresSnapshotResync);
        Assert.Equal([2L, 3L], delta.Events.Select(e => e.Sequence).ToArray());
        Assert.Equal([RevisionMutationKind.Undo, RevisionMutationKind.Redo], delta.Events.Select(e => e.MutationKind).ToArray());

        CommandEventReplayResult gap = coordinator.EventStream.ReadSince(0);
        Assert.True(gap.RequiresSnapshotResync);
        Assert.Equal(CommandErrorCode.SnapshotResyncRequired, gap.Error?.Code);
    }

    [Fact]
    public void CommandProtocolBoundaryHasZeroAvaloniaAndPluginsDependencies()
    {
        Assembly assembly = typeof(UnifiedCommandCoordinator).Assembly;
        string[] referencedAssemblyNames = assembly.GetReferencedAssemblies()
            .Select(name => name.Name ?? string.Empty)
            .ToArray();

        Assert.DoesNotContain(referencedAssemblyNames, n => n.StartsWith("Avalonia", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referencedAssemblyNames, n => n.StartsWith("Yukiori.Plugins", StringComparison.OrdinalIgnoreCase));

        Type[] commandTypes = assembly.GetTypes()
            .Where(t => string.Equals(t.Namespace, "Yukiori.Application.Commands", StringComparison.Ordinal))
            .ToArray();

        Assert.NotEmpty(commandTypes);
        foreach (Type type in commandTypes)
        {
            foreach (MemberInfo member in type.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                string? signature = member.ToString();
                if (signature is null)
                    continue;

                Assert.DoesNotContain("Avalonia", signature, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Yukiori.Plugins", signature, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public async Task RejectsDefaultDepthOverflowUnpairedSurrogatesAndMalformedEnvelopeWithoutThrowing()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var target = new RecordingTarget();
        using var coordinator = new UnifiedCommandCoordinator(target, new ProjectRevisionState("doc-1", 0));
        var scopes = CommandScopeSet.Of("scene.write");

        string depth65Array = BuildNestedArray(CanonicalJsonOptions.DefaultMaxDepth + 1);
        CommandResultEnvelope depthErr = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1, "cmd-depth-65", "scene.edit", "caller-1", scopes, "doc-1", 0, depth65Array), ct);
        Assert.False(depthErr.Succeeded);
        Assert.Equal(CommandErrorCode.PayloadDepthLimitExceeded, depthErr.Error?.Code);

        string[] surrogatePayloads =
        [
            "{\"a\":\"\\uD800\"}",
            "{\"a\":\"\\uDC00\"}",
            "{\"\\uD800\":1}"
        ];
        for (int i = 0; i < surrogatePayloads.Length; i++)
        {
            CommandResultEnvelope badPayload = await coordinator.SubmitAsync(new CommandEnvelope(
                CommandProtocolVersion.V1, $"cmd-surrogate-{i}", "scene.edit", "caller-1", scopes, "doc-1", 0, surrogatePayloads[i]), ct);
            Assert.False(badPayload.Succeeded);
            Assert.Equal(CommandErrorCode.InvalidPayload, badPayload.Error?.Code);
        }

        CommandResultEnvelope badEnvelope = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1, "cmd-bad-name", "scene." + '\uD800', "caller-1", scopes, "doc-1", 0, "{}"), ct);
        Assert.False(badEnvelope.Succeeded);
        Assert.Equal(CommandErrorCode.InvalidEnvelope, badEnvelope.Error?.Code);

        Assert.Equal(0, target.ExecutionCount);
        Assert.Equal(0, coordinator.EventStream.LatestSequence);
        Assert.Equal(0, coordinator.Ledger.InFlightCount);
        Assert.Equal(new ProjectRevision("doc-1", 0), coordinator.RevisionState.Current);
    }

    [Fact]
    public async Task SupportsCustomMaxDepthAbove64ThroughCoordinator()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var target = new RecordingTarget();
        using var coordinator = new UnifiedCommandCoordinator(
            target,
            new ProjectRevisionState("doc-1", 0),
            jsonOptions: new CanonicalJsonOptions(maxDepth: 70));
        var scopes = CommandScopeSet.Of("scene.write");

        CommandResultEnvelope ok68 = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1, "cmd-d68", "scene.edit", "caller-1", scopes, "doc-1", 0, BuildNestedArray(68)), ct);
        Assert.True(ok68.Succeeded);
        Assert.Equal(new ProjectRevision("doc-1", 1), ok68.Revision);

        CommandResultEnvelope ok70 = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1, "cmd-d70", "scene.edit", "caller-1", scopes, "doc-1", 1, BuildNestedArray(70)), ct);
        Assert.True(ok70.Succeeded);
        Assert.Equal(new ProjectRevision("doc-1", 2), ok70.Revision);

        CommandResultEnvelope over71 = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1, "cmd-d71", "scene.edit", "caller-1", scopes, "doc-1", 2, BuildNestedArray(71)), ct);
        Assert.False(over71.Succeeded);
        Assert.Equal(CommandErrorCode.PayloadDepthLimitExceeded, over71.Error?.Code);
        Assert.Equal(2, target.ExecutionCount);
        Assert.Equal(new ProjectRevision("doc-1", 2), coordinator.RevisionState.Current);
    }

    [Fact]
    public async Task SwitchDocumentTransitionsRevisionEmitsEventAndRejectsStaleDocumentCommands()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var target = new DelegateTarget(
            executeAsync: (ctx, _) =>
            {
                if (ctx.Envelope.CommandName == "project.open")
                {
                    return ValueTask.FromResult(new CommandTargetOutcome(
                        ResultJson: "{\"documentId\":\"doc-2\"}",
                        MutationKind: RevisionMutationKind.SwitchDocument,
                        NewDocumentId: "doc-2",
                        NewDocumentInitialRevision: 0));
                }

                return ValueTask.FromResult(new CommandTargetOutcome(ctx.CanonicalPayloadJson));
            },
            rollbackAsync: (_, _, _) => ValueTask.CompletedTask);

        using var coordinator = new UnifiedCommandCoordinator(target, new ProjectRevisionState("doc-1", 1));
        var scopes = CommandScopeSet.Of("project.write");
        var observedEvents = new List<CommandEvent>();
        using IDisposable sub = coordinator.EventStream.Subscribe(observedEvents.Add);

        CommandResultEnvelope switched = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1, "cmd-open-doc2", "project.open", "caller-1", scopes, "doc-1", 1, "{\"path\":\"doc-2\"}"), ct);

        Assert.True(switched.Succeeded);
        Assert.Equal(new ProjectRevision("doc-2", 0), switched.Revision);
        Assert.Equal(new ProjectRevision("doc-2", 0), coordinator.RevisionState.Current);
        Assert.Single(observedEvents);
        Assert.Equal(RevisionMutationKind.SwitchDocument, observedEvents[0].MutationKind);
        Assert.Equal(new ProjectRevision("doc-2", 0), observedEvents[0].Revision);

        CommandResultEnvelope staleDoc = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1, "cmd-stale-doc1", "scene.edit", "caller-1", scopes, "doc-1", 1, "{}"), ct);
        Assert.False(staleDoc.Succeeded);
        Assert.Equal(CommandErrorCode.RevisionConflict, staleDoc.Error?.Code);

        CommandResultEnvelope editDoc2 = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1, "cmd-edit-doc2", "scene.edit", "caller-1", scopes, "doc-2", 0, "{\"v\":1}"), ct);
        Assert.True(editDoc2.Succeeded);
        Assert.Equal(new ProjectRevision("doc-2", 1), editDoc2.Revision);

        var guard = new LateResponseGuard(new ProjectRevision("doc-1", 1));
        guard.ResetForDocument("doc-2", 0);
        Assert.Equal(LateResponseDecision.RejectedDocumentMismatch, guard.TryAccept(new ProjectRevision("doc-1", 99)));
        Assert.Equal(LateResponseDecision.Accepted, guard.TryAccept(editDoc2.Revision!.Value));
    }

    [Fact]
    public async Task LeaderFailureAndCancellationWakeConcurrentSingleFlightJoiners()
    {
        CancellationToken testCt = TestContext.Current.CancellationToken;
        var scopes = CommandScopeSet.Of("scene.write");

        // Case 1: Leader fails with exception while a concurrent joiner waits on the same CommandId.
        var failEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int failRollbacks = 0;
        bool shouldThrow = true;

        var failingTarget = new DelegateTarget(
            executeAsync: async (_, ct) =>
            {
                if (shouldThrow)
                {
                    failEntered.TrySetResult();
                    await failRelease.Task.WaitAsync(ct);
                    throw new InvalidOperationException("leader boom");
                }

                return new CommandTargetOutcome("{\"ok\":true}");
            },
            rollbackAsync: (_, _, _) =>
            {
                Interlocked.Increment(ref failRollbacks);
                return ValueTask.CompletedTask;
            });

        using (var coordinator = new UnifiedCommandCoordinator(failingTarget, new ProjectRevisionState("doc-1", 0)))
        {
            var leaderEnv = new CommandEnvelope(CommandProtocolVersion.V1, "cmd-sf-fail", "scene.edit", "caller-1", scopes, "doc-1", 0, "{\"a\":1.0}");
            var joinerEnv = new CommandEnvelope(CommandProtocolVersion.V1, "cmd-sf-fail", "scene.edit", "caller-1", scopes, "doc-1", 0, "{\"a\":1}");

            Task<CommandResultEnvelope> leaderTask = coordinator.SubmitAsync(leaderEnv, testCt);
            await failEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), testCt);

            Task<CommandResultEnvelope> joinerTask = coordinator.SubmitAsync(joinerEnv, testCt);
            failRelease.TrySetResult();

            CommandResultEnvelope[] results = await Task.WhenAll(leaderTask, joinerTask).WaitAsync(TimeSpan.FromSeconds(5), testCt);

            Assert.False(results[0].Succeeded);
            Assert.Equal(CommandErrorCode.ExecutionFailed, results[0].Error?.Code);
            Assert.False(results[1].Succeeded);
            Assert.Equal(CommandErrorCode.ExecutionFailed, results[1].Error?.Code);
            Assert.True(results[0].HasSameReceiptPayload(results[1]));
            Assert.Equal(1, failRollbacks);
            Assert.Equal(0, coordinator.Ledger.InFlightCount);
            Assert.Equal(0, coordinator.EventStream.LatestSequence);
            Assert.Equal(new ProjectRevision("doc-1", 0), coordinator.RevisionState.Current);

            shouldThrow = false;
            CommandResultEnvelope retry = await coordinator.SubmitAsync(leaderEnv, testCt);
            Assert.True(retry.Succeeded);
            Assert.Equal(new ProjectRevision("doc-1", 1), retry.Revision);
        }

        // Case 2: Leader is cancelled while a concurrent joiner waits on the same CommandId.
        var cancelEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int cancelRollbacks = 0;

        var cancellingTarget = new DelegateTarget(
            executeAsync: async (_, ct) =>
            {
                cancelEntered.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return new CommandTargetOutcome("{}");
            },
            rollbackAsync: (_, _, _) =>
            {
                Interlocked.Increment(ref cancelRollbacks);
                return ValueTask.CompletedTask;
            });

        using (var coordinator = new UnifiedCommandCoordinator(cancellingTarget, new ProjectRevisionState("doc-1", 5)))
        {
            var leaderEnv = new CommandEnvelope(CommandProtocolVersion.V1, "cmd-sf-cancel", "scene.edit", "caller-1", scopes, "doc-1", 5, "{\"b\":2}");
            var joinerEnv = new CommandEnvelope(CommandProtocolVersion.V1, "cmd-sf-cancel", "scene.edit", "caller-1", scopes, "doc-1", 5, "{\"b\":2.0}");

            using var leaderCts = new CancellationTokenSource();
            Task<CommandResultEnvelope> leaderTask = coordinator.SubmitAsync(leaderEnv, leaderCts.Token);
            await cancelEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), testCt);

            Task<CommandResultEnvelope> joinerTask = coordinator.SubmitAsync(joinerEnv, testCt);
            leaderCts.Cancel();

            CommandResultEnvelope[] results = await Task.WhenAll(leaderTask, joinerTask).WaitAsync(TimeSpan.FromSeconds(5), testCt);

            Assert.False(results[0].Succeeded);
            Assert.Equal(CommandErrorCode.Cancelled, results[0].Error?.Code);
            Assert.False(results[1].Succeeded);
            Assert.Equal(CommandErrorCode.Cancelled, results[1].Error?.Code);
            Assert.True(results[0].HasSameReceiptPayload(results[1]));
            Assert.Equal(1, cancelRollbacks);
            Assert.Equal(0, coordinator.Ledger.InFlightCount);
            Assert.Equal(0, coordinator.EventStream.LatestSequence);
            Assert.Equal(new ProjectRevision("doc-1", 5), coordinator.RevisionState.Current);
        }
    }

    [Fact]
    public async Task DisposeWhileActiveQueuedAndSingleFlightJoinersArePendingDrainsSafelyWithZeroHangs()
    {
        CancellationToken testCt = TestContext.Current.CancellationToken;
        var activeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseActive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int executionCount = 0;

        var target = new DelegateTarget(
            executeAsync: async (ctx, ct) =>
            {
                Interlocked.Increment(ref executionCount);
                if (ctx.Envelope.CommandId == "cmd-active")
                {
                    activeEntered.TrySetResult();
                    await releaseActive.Task.WaitAsync(ct);
                }

                return new CommandTargetOutcome($"{{\"executed\":\"{ctx.Envelope.CommandId}\"}}");
            },
            rollbackAsync: (_, _, _) => ValueTask.CompletedTask);

        var coordinator = new UnifiedCommandCoordinator(target, new ProjectRevisionState("doc-1", 0));
        var scopes = CommandScopeSet.Of("scene.write");

        var cmdActive = new CommandEnvelope(CommandProtocolVersion.V1, "cmd-active", "scene.edit", "caller-1", scopes, "doc-1", 0, "{\"a\":1.0}");
        var cmdActiveJoiner = new CommandEnvelope(CommandProtocolVersion.V1, "cmd-active", "scene.edit", "caller-1", scopes, "doc-1", 0, "{\"a\":1}");
        var cmdQueued = new CommandEnvelope(CommandProtocolVersion.V1, "cmd-queued", "scene.edit", "caller-1", scopes, "doc-1", payloadJson: "{\"b\":2.0}");
        var cmdQueuedJoiner = new CommandEnvelope(CommandProtocolVersion.V1, "cmd-queued", "scene.edit", "caller-1", scopes, "doc-1", payloadJson: "{\"b\":2}");
        var cmdAfterDispose = new CommandEnvelope(CommandProtocolVersion.V1, "cmd-after-dispose", "scene.edit", "caller-1", scopes, "doc-1", payloadJson: "{\"c\":3}");

        // 1. Start active leader and wait until it holds the serial execution gate.
        Task<CommandResultEnvelope> activeLeaderTask = coordinator.SubmitAsync(cmdActive, testCt);
        await activeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), testCt);

        // 2. Attach a single-flight joiner to the active leader.
        Task<CommandResultEnvelope> activeJoinerTask = coordinator.SubmitAsync(cmdActiveJoiner, testCt);

        // 3. Enqueue a second distinct leader waiting on the execution gate, plus its single-flight joiner.
        Task<CommandResultEnvelope> queuedLeaderTask = coordinator.SubmitAsync(cmdQueued, testCt);
        Assert.True(coordinator.Ledger.TryGetState("cmd-queued", out CommandLedgerEntryState queuedState));
        Assert.Equal(CommandLedgerEntryState.InFlight, queuedState);

        Task<CommandResultEnvelope> queuedJoinerTask = coordinator.SubmitAsync(cmdQueuedJoiner, testCt);
        Assert.Equal(2, coordinator.Ledger.InFlightCount);

        // 4. Concurrently dispose the coordinator (also verify idempotent repeated Dispose()).
        coordinator.Dispose();
        coordinator.Dispose();

        // 5. Queued leader must wake immediately with ObjectDisposedException and release its single-flight joiner.
        await Assert.ThrowsAsync<ObjectDisposedException>(() => queuedLeaderTask.WaitAsync(TimeSpan.FromSeconds(5), testCt));

        CommandResultEnvelope queuedJoinerResult = await queuedJoinerTask.WaitAsync(TimeSpan.FromSeconds(5), testCt);
        Assert.False(queuedJoinerResult.Succeeded);
        Assert.Equal(CommandErrorCode.Cancelled, queuedJoinerResult.Error?.Code);
        Assert.False(coordinator.Ledger.TryGetState("cmd-queued", out _));

        // 6. Any new submission after Dispose() must immediately throw ObjectDisposedException.
        await Assert.ThrowsAsync<ObjectDisposedException>(() => coordinator.SubmitAsync(cmdAfterDispose, testCt));
        Assert.False(coordinator.Ledger.TryGetState("cmd-after-dispose", out _));

        // 7. Release the active leader; it must commit, publish, and release the gate WITHOUT throwing ObjectDisposedException.
        releaseActive.TrySetResult();

        CommandResultEnvelope[] activeResults = await Task.WhenAll(activeLeaderTask, activeJoinerTask)
            .WaitAsync(TimeSpan.FromSeconds(5), testCt);

        Assert.True(activeResults[0].Succeeded);
        Assert.False(activeResults[0].ReplayedFromLedger);
        Assert.Equal(new ProjectRevision("doc-1", 1), activeResults[0].Revision);

        Assert.True(activeResults[1].Succeeded);
        Assert.True(activeResults[1].ReplayedFromLedger);
        Assert.True(activeResults[0].HasSameReceiptPayload(activeResults[1]));

        Assert.Equal(1, Volatile.Read(ref executionCount));
        Assert.Equal(1, coordinator.EventStream.LatestSequence);
        Assert.Equal(0, coordinator.Ledger.InFlightCount);
        Assert.Equal(1, coordinator.Ledger.CompletedCount);
        Assert.True(coordinator.TryGetCompletedReceipt("cmd-active", "caller-1", scopes, out CommandResultEnvelope? storedReceipt, out CommandError? lookupError));
        Assert.Null(lookupError);
        Assert.NotNull(storedReceipt);
        Assert.True(activeResults[0].HasSameReceiptPayload(storedReceipt));
    }

    [Fact]
    public async Task DisposeInvokedFromEventCallbackAndAfterIdleRejectsNewSubmissionsWithoutDeadlock()
    {
        CancellationToken testCt = TestContext.Current.CancellationToken;
        var activeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseActive = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int executionCount = 0;

        var target = new DelegateTarget(
            executeAsync: async (ctx, ct) =>
            {
                Interlocked.Increment(ref executionCount);
                if (ctx.Envelope.CommandId == "cmd-cb-1")
                {
                    activeEntered.TrySetResult();
                    await releaseActive.Task.WaitAsync(ct);
                }

                return new CommandTargetOutcome("{}");
            },
            rollbackAsync: (_, _, _) => ValueTask.CompletedTask);

        var coordinator = new UnifiedCommandCoordinator(target, new ProjectRevisionState("doc-1", 0));
        var scopes = CommandScopeSet.Of("scene.write");
        bool callbackDisposed = false;

        using IDisposable sub = coordinator.EventStream.Subscribe(_ =>
        {
            coordinator.Dispose();
            callbackDisposed = true;
        });

        var cmd1 = new CommandEnvelope(CommandProtocolVersion.V1, "cmd-cb-1", "scene.edit", "caller-1", scopes, "doc-1", 0, "{}");
        var cmd2 = new CommandEnvelope(CommandProtocolVersion.V1, "cmd-cb-2", "scene.edit", "caller-1", scopes, "doc-1", payloadJson: "{}");
        var cmd3 = new CommandEnvelope(CommandProtocolVersion.V1, "cmd-cb-3", "scene.edit", "caller-1", scopes, "doc-1", payloadJson: "{}");

        Task<CommandResultEnvelope> firstTask = coordinator.SubmitAsync(cmd1, testCt);
        await activeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5), testCt);

        Task<CommandResultEnvelope> queuedTask = coordinator.SubmitAsync(cmd2, testCt);
        releaseActive.TrySetResult();

        CommandResultEnvelope firstResult = await firstTask.WaitAsync(TimeSpan.FromSeconds(5), testCt);
        Assert.True(firstResult.Succeeded);
        Assert.True(callbackDisposed);

        await Assert.ThrowsAsync<ObjectDisposedException>(() => queuedTask.WaitAsync(TimeSpan.FromSeconds(5), testCt));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => coordinator.SubmitAsync(cmd3, testCt));
        Assert.Equal(1, Volatile.Read(ref executionCount));
        Assert.Equal(0, coordinator.Ledger.InFlightCount);

        // Fresh idle coordinator immediately rejects submissions after Dispose().
        var idleCoordinator = new UnifiedCommandCoordinator(new RecordingTarget(), new ProjectRevisionState("doc-2", 0));
        idleCoordinator.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => idleCoordinator.SubmitAsync(cmd3, testCt));
    }

    [Theory]
    [InlineData(CommandErrorCode.CommandNotFound, "Unknown command 'foo.bar'.")]
    [InlineData(CommandErrorCode.Unauthorized, "Caller lacks required scope 'scene.write'.")]
    [InlineData(CommandErrorCode.InvalidPayload, "Payload contains unmapped field 'bogus'.")]
    public async Task TargetCommandRejectedException_PreservesErrorCodeWithoutAdvancingRevisionOrEmittingEvent(
        CommandErrorCode errorCode,
        string errorMessage)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int rollbackCalls = 0;
        Exception? observedFailure = null;

        var target = new DelegateTarget(
            executeAsync: (_, _) => throw new CommandRejectedException(new CommandError(errorCode, errorMessage, "target-detail")),
            rollbackAsync: (_, failure, _) =>
            {
                rollbackCalls++;
                observedFailure = failure;
                return ValueTask.CompletedTask;
            });

        var revisions = new ProjectRevisionState("doc-reject", 3);
        var ledger = new CommandIdempotencyLedger();
        var stream = new CommandEventStream();
        using var coordinator = new UnifiedCommandCoordinator(target, revisions, ledger, stream);

        int publishedEvents = 0;
        using IDisposable sub = stream.Subscribe(_ => publishedEvents++);

        var envelope = new CommandEnvelope(
            CommandProtocolVersion.V1,
            $"cmd-reject-{errorCode}",
            "host.reject",
            "caller-1",
            CommandScopeSet.Of("scene.write"),
            documentId: "doc-reject",
            expectedRevision: 3,
            payloadJson: "{}");

        CommandResultEnvelope result = await coordinator.SubmitAsync(envelope, ct);

        Assert.False(result.Succeeded);
        Assert.NotNull(result.Error);
        Assert.Equal(errorCode, result.Error.Code);
        Assert.Equal(errorMessage, result.Error.Message);
        Assert.Equal("target-detail", result.Error.Details);
        Assert.Equal(new ProjectRevision("doc-reject", 3), result.Revision);
        Assert.Equal(new ProjectRevision("doc-reject", 3), revisions.Current);
        Assert.Equal(0, publishedEvents);
        Assert.Equal(0, stream.LatestSequence);
        Assert.Equal(1, rollbackCalls);
        Assert.IsType<CommandRejectedException>(observedFailure);
        Assert.Equal(0, ledger.InFlightCount);
        Assert.Equal(0, ledger.CompletedCount);
    }

    [Fact]
    public void CommandRejectedException_NullError_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new CommandRejectedException(null!));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("existing-detail")]
    public async Task TargetCommandRejectedException_WhenRollbackThrows_AppendsRollbackErrorToDetails(string? initialDetails)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int effects = 0;
        var target = new DelegateTarget(
            executeAsync: (_, _) =>
            {
                effects++;
                throw new CommandRejectedException(
                    new CommandError(CommandErrorCode.InvalidPayload, "Rejected payload.", initialDetails));
            },
            rollbackAsync: (_, _, _) => throw new InvalidOperationException("undo stack broken"));

        var revisions = new ProjectRevisionState("doc-rb-err", 4);
        var ledger = new CommandIdempotencyLedger();
        var stream = new CommandEventStream();
        using var coordinator = new UnifiedCommandCoordinator(target, revisions, ledger, stream);

        var command = new CommandEnvelope(
            CommandProtocolVersion.V1,
            $"cmd-reject-rb-{(initialDetails is null ? "null" : "nonnull")}",
            "host.reject",
            "caller-1",
            CommandScopeSet.Of("scene.write"),
            documentId: "doc-rb-err",
            expectedRevision: 4,
            payloadJson: "{}");
        var result = await coordinator.SubmitAsync(command, ct);

        Assert.False(result.Succeeded);
        Assert.NotNull(result.Error);
        Assert.Equal(CommandErrorCode.InvalidPayload, result.Error.Code);
        Assert.Equal("Rejected payload.", result.Error.Message);
        Assert.NotNull(result.Error.Details);
        Assert.Contains("rollback error", result.Error.Details, StringComparison.Ordinal);
        Assert.Contains("undo stack broken", result.Error.Details, StringComparison.Ordinal);
        if (initialDetails is not null)
            Assert.Contains(initialDetails, result.Error.Details, StringComparison.Ordinal);
        Assert.Equal(new ProjectRevision("doc-rb-err", 4), revisions.Current);
        Assert.Equal(0, stream.LatestSequence);
        Assert.Equal(0, ledger.InFlightCount);
        var retry = await coordinator.SubmitAsync(command, ct);
        Assert.True(retry.ReplayedFromLedger);
        Assert.True(result.HasSameReceiptPayload(retry));
        Assert.Equal(1, effects);
        Assert.Equal(1, ledger.CompletedCount);
    }

    [Fact]
    public async Task TargetCommandRejectedException_WakesSingleFlightJoinerAndAllowsSubsequentRetry()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempt = 0;

        var target = new DelegateTarget(
            executeAsync: async (_, _) =>
            {
                int current = Interlocked.Increment(ref attempt);
                if (current == 1)
                {
                    started.TrySetResult();
                    await release.Task;
                    throw new CommandRejectedException(new CommandError(CommandErrorCode.Unauthorized, "Scope missing."));
                }

                return new CommandTargetOutcome("{\"ok\":true}");
            },
            rollbackAsync: (_, _, _) => ValueTask.CompletedTask);

        var revisions = new ProjectRevisionState("doc-sf-reject", 1);
        var ledger = new CommandIdempotencyLedger();
        var stream = new CommandEventStream();
        using var coordinator = new UnifiedCommandCoordinator(target, revisions, ledger, stream);

        var envelope = new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-sf-reject",
            "host.op",
            "caller-1",
            CommandScopeSet.Of("scene.write"),
            documentId: "doc-sf-reject",
            payloadJson: "{}");

        Task<CommandResultEnvelope> first = coordinator.SubmitAsync(envelope, ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Task<CommandResultEnvelope> joiner = coordinator.SubmitAsync(envelope, ct);
        release.TrySetResult();

        CommandResultEnvelope[] results = await Task.WhenAll(first, joiner).WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.All(results, r =>
        {
            Assert.False(r.Succeeded);
            Assert.Equal(CommandErrorCode.Unauthorized, r.Error!.Code);
        });
        Assert.Equal(1, Volatile.Read(ref attempt));
        Assert.Equal(0, ledger.InFlightCount);
        Assert.Equal(0, ledger.CompletedCount);
        Assert.Equal(1, revisions.Revision);

        // Because the rejected execution was abandoned (not cached as completed), retrying succeeds cleanly.
        CommandResultEnvelope retry = await coordinator.SubmitAsync(envelope, ct);
        Assert.True(retry.Succeeded, retry.Error?.ToString());
        Assert.False(retry.ReplayedFromLedger);
        Assert.Equal(2, revisions.Revision);
        Assert.Equal(1, stream.LatestSequence);
    }

    [Fact]
    public async Task IrreversibleCommitOutcome_CommitsSwitchDocumentEvenWhenCancelledAfterTargetApplies()
    {
        using var cts = new CancellationTokenSource();
        int rollbackCalls = 0;

        var target = new DelegateTarget(
            executeAsync: (_, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                // Simulate cancellation arriving after an irreversible document reset already occurred.
                cts.Cancel();
                return ValueTask.FromResult(new CommandTargetOutcome(
                    ResultJson: "{\"documentId\":\"doc-2\"}",
                    MutationKind: RevisionMutationKind.SwitchDocument,
                    AdvancesRevision: true,
                    EmitEvent: true,
                    NewDocumentId: "doc-2",
                    NewDocumentInitialRevision: 0,
                    IrreversibleCommit: true));
            },
            rollbackAsync: (_, _, _) =>
            {
                rollbackCalls++;
                return ValueTask.CompletedTask;
            });

        var revisions = new ProjectRevisionState("doc-1", 4);
        var ledger = new CommandIdempotencyLedger();
        var stream = new CommandEventStream();
        using var coordinator = new UnifiedCommandCoordinator(target, revisions, ledger, stream);

        CommandResultEnvelope result = await coordinator.SubmitAsync(new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-irreversible-switch",
            "scene.new",
            "caller-1",
            CommandScopeSet.Of("scene.write"),
            documentId: "doc-1",
            expectedRevision: 4,
            payloadJson: "{}"), cts.Token);

        Assert.True(result.Succeeded, result.Error?.ToString());
        Assert.Equal(new ProjectRevision("doc-2", 0), result.Revision);
        Assert.Equal(new ProjectRevision("doc-2", 0), coordinator.RevisionState.Current);
        Assert.Equal(0, rollbackCalls);
        Assert.Equal(1, stream.LatestSequence);
        Assert.Equal(1, ledger.CompletedCount);
    }

    [Fact]
    public async Task PostExecuteCancellation_WhenRollbackFails_CommitsAppliedOutcomeAndPreventsDuplicateRetry()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var cancelCts = new CancellationTokenSource();
        var liveItems = new List<string>();
        int executeCalls = 0;
        int rollbackCalls = 0;

        var target = new DelegateTarget(
            executeAsync: (_, token) =>
            {
                token.ThrowIfCancellationRequested();
                executeCalls++;
                liveItems.Add($"item-{executeCalls}");
                // Cancellation arrives right after target mutation already succeeded.
                cancelCts.Cancel();
                return ValueTask.FromResult(new CommandTargetOutcome(
                    ResultJson: $"{{\"item\":\"item-{executeCalls}\"}}",
                    IrreversibleCommit: false));
            },
            rollbackAsync: (_, _, _) =>
            {
                rollbackCalls++;
                throw new InvalidOperationException("host rollback failed; mutation remains live");
            });

        var revisions = new ProjectRevisionState("doc-1", 0);
        var ledger = new CommandIdempotencyLedger();
        var stream = new CommandEventStream();
        using var coordinator = new UnifiedCommandCoordinator(target, revisions, ledger, stream);

        var envelope = new CommandEnvelope(
            CommandProtocolVersion.V1,
            "cmd-no-false-rollback",
            "character.add",
            "caller-1",
            CommandScopeSet.Of("character.write"),
            documentId: "doc-1",
            expectedRevision: 0,
            payloadJson: "{\"name\":\"Miku\"}");

        CommandResultEnvelope first = await coordinator.SubmitAsync(envelope, cancelCts.Token);

        // Because the target mutation took effect and rollback failed, the coordinator MUST NOT
        // falsely claim rollback or abandon the idempotency lease.
        Assert.Equal(1, rollbackCalls);
        Assert.True(first.Succeeded, first.Error?.ToString());
        Assert.Equal(new ProjectRevision("doc-1", 1), first.Revision);
        Assert.Equal(new ProjectRevision("doc-1", 1), revisions.Current);
        Assert.Equal(1, stream.LatestSequence);
        Assert.Equal(1, ledger.CompletedCount);
        Assert.Equal(["item-1"], liveItems);

        // Retrying the same CommandId MUST replay the frozen receipt with zero duplicate execution.
        CommandResultEnvelope retry = await coordinator.SubmitAsync(envelope, ct);
        Assert.True(retry.Succeeded);
        Assert.True(retry.ReplayedFromLedger);
        Assert.True(first.HasSameReceiptPayload(retry));
        Assert.Equal(1, executeCalls);
        Assert.Equal(["item-1"], liveItems);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TargetFailureOrCancellation_WhenRollbackFails_ReportsRollbackFailureHonestlyAndPreventsDuplicateRetry(bool throwCancel)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        int sideEffects = 0;
        int rollbackCalls = 0;

        var target = new DelegateTarget(
            executeAsync: (_, token) =>
            {
                sideEffects++;
                if (throwCancel)
                    throw new OperationCanceledException("cancelled mid-mutation", token);
                throw new InvalidOperationException("mid-mutation fault");
            },
            rollbackAsync: (_, _, _) =>
            {
                rollbackCalls++;
                throw new InvalidOperationException("rollback stack corrupted");
            });

        var revisions = new ProjectRevisionState("doc-rb-broken", 2);
        var ledger = new CommandIdempotencyLedger();
        var stream = new CommandEventStream();
        using var coordinator = new UnifiedCommandCoordinator(target, revisions, ledger, stream);

        var envelope = new CommandEnvelope(
            CommandProtocolVersion.V1,
            $"cmd-mid-fail-rb-broken-{throwCancel}",
            "scene.edit",
            "caller-1",
            CommandScopeSet.Of("scene.write"),
            documentId: "doc-rb-broken",
            expectedRevision: 2,
            payloadJson: "{\"step\":1}");

        CommandResultEnvelope first = await coordinator.SubmitAsync(envelope, ct);

        Assert.False(first.Succeeded);
        Assert.NotNull(first.Error);
        Assert.Equal(throwCancel ? CommandErrorCode.Cancelled : CommandErrorCode.ExecutionFailed, first.Error.Code);
        Assert.DoesNotContain("and rolled back", first.Error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("and was rolled back", first.Error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("rollback failed", first.Error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(first.Error.Details);
        Assert.Contains("rollback stack corrupted", first.Error.Details, StringComparison.Ordinal);
        Assert.Equal(1, rollbackCalls);
        Assert.Equal(0, stream.LatestSequence);
        Assert.Equal(1, ledger.CompletedCount);

        // Retrying the same CommandId MUST replay the frozen failure receipt without re-applying side effects.
        CommandResultEnvelope retry = await coordinator.SubmitAsync(envelope, ct);
        Assert.False(retry.Succeeded);
        Assert.True(retry.ReplayedFromLedger);
        Assert.True(first.HasSameReceiptPayload(retry));
        Assert.Equal(1, sideEffects);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReceiptClockFailureDoesNotStrandOrReplayAnAppliedMutation(bool targetThrows)
    {
        int writes = 0, rollbacks = 0;
        var target = new DelegateTarget((_, _) =>
        {
            writes++;
            if (targetThrows) throw new IOException("failed after write");
            return ValueTask.FromResult(new CommandTargetOutcome("{}", AdvancesRevision: false, IrreversibleCommit: true));
        }, (_, _, _) =>
        {
            rollbacks++;
            if (targetThrows) throw new IOException("undo failed");
            return ValueTask.CompletedTask;
        });
        using var coordinator = new UnifiedCommandCoordinator(target, new ProjectRevisionState("doc", 0),
            timeProvider: new BrokenClock());
        var command = new CommandEnvelope(CommandProtocolVersion.V1, "clock", "export.run", "caller",
            CommandScopeSet.Of("export.run"), "doc", 0);
        var first = await coordinator.SubmitAsync(command, TestContext.Current.CancellationToken);
        Assert.Equal(!targetThrows, first.Succeeded);
        Assert.Equal(0, coordinator.Ledger.InFlightCount);
        var next = await coordinator.SubmitAsync(command, TestContext.Current.CancellationToken);
        Assert.True(next.ReplayedFromLedger);
        Assert.True(first.HasSameReceiptPayload(next));
        Assert.Equal(1, writes);
        Assert.Equal(targetThrows ? 1 : 0, rollbacks);
        Assert.Equal(targetThrows ? 0 : 1, coordinator.EventStream.LatestSequence);
    }

    [Fact]
    public async Task IrreversibleTargetAtRevisionLimitDoesNotRollBackOrRepeat()
    {
        int writes = 0, rollbacks = 0;
        var target = new DelegateTarget((_, _) =>
        {
            writes++;
            return ValueTask.FromResult(new CommandTargetOutcome("{}", IrreversibleCommit: true));
        }, (_, _, _) => { rollbacks++; return ValueTask.CompletedTask; });
        using var coordinator = new UnifiedCommandCoordinator(target, new ProjectRevisionState("doc", long.MaxValue));
        var command = new CommandEnvelope(CommandProtocolVersion.V1, "limit", "scene.edit", "caller",
            CommandScopeSet.Of("scene.write"), "doc", long.MaxValue);
        var first = await coordinator.SubmitAsync(command, TestContext.Current.CancellationToken);
        Assert.False(first.Succeeded);
        Assert.DoesNotContain("rolled back", first.Error!.Message, StringComparison.Ordinal);
        var next = await coordinator.SubmitAsync(command, TestContext.Current.CancellationToken);
        Assert.True(next.ReplayedFromLedger);
        Assert.True(first.HasSameReceiptPayload(next));
        Assert.Equal(0, rollbacks);
        Assert.Equal(1, writes);
    }

    private sealed class BrokenClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => throw new IOException("clock unavailable");
    }

    private static string BuildNestedArray(int depth)
    {
        var sb = new StringBuilder(depth * 2 + 1);
        sb.Append('[', depth);
        sb.Append('1');
        sb.Append(']', depth);
        return sb.ToString();
    }

    private sealed class RecordingTarget : ICommandExecutionTarget
    {
        public int ExecutionCount { get; private set; }
        public string? LastCanonicalPayload { get; private set; }

        public ValueTask<CommandTargetOutcome> ExecuteAsync(CommandExecutionContext context, CancellationToken cancellationToken)
        {
            ExecutionCount++;
            LastCanonicalPayload = context.CanonicalPayloadJson;
            return ValueTask.FromResult(new CommandTargetOutcome(context.CanonicalPayloadJson));
        }

        public ValueTask RollbackAsync(CommandExecutionContext context, Exception? failure, CancellationToken cancellationToken) =>
            ValueTask.CompletedTask;
    }

    private sealed class DelegateTarget(
        Func<CommandExecutionContext, CancellationToken, ValueTask<CommandTargetOutcome>> executeAsync,
        Func<CommandExecutionContext, Exception?, CancellationToken, ValueTask> rollbackAsync)
        : ICommandExecutionTarget
    {
        public ValueTask<CommandTargetOutcome> ExecuteAsync(CommandExecutionContext context, CancellationToken cancellationToken) =>
            executeAsync(context, cancellationToken);

        public ValueTask RollbackAsync(CommandExecutionContext context, Exception? failure, CancellationToken cancellationToken) =>
            rollbackAsync(context, failure, cancellationToken);
    }
}
