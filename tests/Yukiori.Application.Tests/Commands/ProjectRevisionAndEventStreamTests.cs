// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Xunit;
using Yukiori.Application.Commands;

namespace Yukiori.Application.Tests.Commands;

public sealed class ProjectRevisionAndEventStreamTests
{
    private static readonly DateTimeOffset FixedUtc = new(2026, 12, 17, 13, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ProjectRevisionAdvancesMonotonicallyAcrossApplyUndoAndRedo()
    {
        var state = new ProjectRevisionState("doc-alpha", initialRevision: 0);
        Assert.Equal(new ProjectRevision("doc-alpha", 0), state.Current);

        ProjectRevision r1 = state.Advance(RevisionMutationKind.Apply);
        ProjectRevision r2 = state.AdvanceUndo();
        ProjectRevision r3 = state.AdvanceRedo();

        Assert.Equal(new ProjectRevision("doc-alpha", 1), r1);
        Assert.Equal(new ProjectRevision("doc-alpha", 2), r2);
        Assert.Equal(new ProjectRevision("doc-alpha", 3), r3);
        Assert.Equal(RevisionMutationKind.Redo, state.LastMutationKind);

        Assert.Throws<ArgumentException>(() => state.SwitchDocument("doc-alpha", 0));

        ProjectRevision rNewDoc = state.SwitchDocument("doc-beta", 0);
        Assert.Equal(new ProjectRevision("doc-beta", 0), rNewDoc);
        Assert.Equal(new ProjectRevision("doc-beta", 1), state.Advance());
    }

    [Fact]
    public void LateResponseGuardRejectsStaleDuplicateAndCrossDocumentOverwrites()
    {
        var guard = new LateResponseGuard();

        Assert.Equal(LateResponseDecision.Accepted, guard.TryAccept(new ProjectRevision("doc-1", 5)));
        Assert.Equal(LateResponseDecision.RejectedStaleRevision, guard.TryAccept(new ProjectRevision("doc-1", 4)));
        Assert.Equal(LateResponseDecision.RejectedDuplicateRevision, guard.TryAccept(new ProjectRevision("doc-1", 5)));
        Assert.Equal(LateResponseDecision.Accepted, guard.TryAccept(new ProjectRevision("doc-1", 5), allowEqualRevision: true));
        Assert.Equal(LateResponseDecision.RejectedDocumentMismatch, guard.TryAccept(new ProjectRevision("doc-2", 99)));
        Assert.Equal(new ProjectRevision("doc-1", 5), guard.LastApplied);

        Assert.Equal(LateResponseDecision.Accepted, guard.TryAccept(new ProjectRevision("doc-1", 6)));
        Assert.Equal(new ProjectRevision("doc-1", 6), guard.LastApplied);

        guard.ResetForDocument("doc-2", initialRevision: 0);
        Assert.Equal(LateResponseDecision.RejectedDocumentMismatch, guard.TryAccept(new ProjectRevision("doc-1", 100)));
        Assert.Equal(LateResponseDecision.Accepted, guard.TryAccept(new ProjectRevision("doc-2", 1)));
    }

    [Fact]
    public void EventStreamRingBufferSupportsExactReplayAndSignalsSnapshotResyncOnGapOrAhead()
    {
        var stream = new CommandEventStream(ringBufferCapacity: 3);

        for (int i = 1; i <= 5; i++)
        {
            CommandEvent evt = stream.Publish(
                $"cmd-{i}",
                "scene.edit",
                new ProjectRevision("doc-1", i),
                RevisionMutationKind.Apply,
                $"{{\"step\":{i}}}",
                FixedUtc.AddSeconds(i));
            Assert.Equal(i, evt.Sequence);
        }

        Assert.Equal(5, stream.LatestSequence);
        Assert.Equal(3, stream.OldestRetainedSequence);

        CommandEventReplayResult exactBoundary = stream.ReadSince(2);
        Assert.False(exactBoundary.RequiresSnapshotResync);
        Assert.Null(exactBoundary.Error);
        Assert.Equal([3L, 4L, 5L], exactBoundary.Events.Select(e => e.Sequence).ToArray());

        CommandEventReplayResult caughtUp = stream.ReadSince(5);
        Assert.False(caughtUp.RequiresSnapshotResync);
        Assert.Empty(caughtUp.Events);

        CommandEventReplayResult evictedGap = stream.ReadSince(1);
        Assert.True(evictedGap.RequiresSnapshotResync);
        Assert.Empty(evictedGap.Events);
        Assert.Equal(CommandErrorCode.SnapshotResyncRequired, evictedGap.Error?.Code);

        CommandEventReplayResult aheadOfStream = stream.ReadSince(6);
        Assert.True(aheadOfStream.RequiresSnapshotResync);
        Assert.Equal(CommandErrorCode.SnapshotResyncRequired, aheadOfStream.Error?.Code);
    }

    [Fact]
    public async Task UnsubscribeWaitsForInProgressCallbackAndGuaranteesZeroLateCallbacks()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var stream = new CommandEventStream(ringBufferCapacity: 16);
        using var enteredCallback = new ManualResetEventSlim(false);
        using var allowCallbackExit = new ManualResetEventSlim(false);
        int callbackCount = 0;
        int lateCallbacksAfterDispose = 0;
        int disposedFlag = 0;

        IDisposable subscription = stream.Subscribe(_ =>
        {
            if (Volatile.Read(ref disposedFlag) != 0)
                Interlocked.Increment(ref lateCallbacksAfterDispose);

            int count = Interlocked.Increment(ref callbackCount);
            if (count == 1)
            {
                enteredCallback.Set();
                allowCallbackExit.Wait();
            }
        });

        Task publishFirst = Task.Run(() => stream.Publish(
            "cmd-1",
            "scene.edit",
            new ProjectRevision("doc-1", 1),
            RevisionMutationKind.Apply,
            "{}",
            FixedUtc), ct);

        Assert.True(enteredCallback.Wait(TimeSpan.FromSeconds(5), ct));

        Task disposeTask = Task.Run(() =>
        {
            subscription.Dispose();
            Volatile.Write(ref disposedFlag, 1);
        }, ct);

        Task winner = await Task.WhenAny(disposeTask, Task.Delay(TimeSpan.FromMilliseconds(50), ct));
        Assert.NotSame(disposeTask, winner);
        Assert.False(disposeTask.IsCompleted);
        allowCallbackExit.Set();

        await Task.WhenAll(publishFirst, disposeTask);

        stream.Publish("cmd-2", "scene.edit", new ProjectRevision("doc-1", 2), RevisionMutationKind.Apply, "{}", FixedUtc);
        stream.Publish("cmd-3", "scene.edit", new ProjectRevision("doc-1", 3), RevisionMutationKind.Apply, "{}", FixedUtc);

        Assert.Equal(1, Volatile.Read(ref callbackCount));
        Assert.Equal(0, Volatile.Read(ref lateCallbacksAfterDispose));
        Assert.Equal(0, stream.ActiveSubscriberCount);
    }

    [Fact]
    public void ReentrantUnsubscribeInsideCallbackDoesNotDeadlock()
    {
        var stream = new CommandEventStream(ringBufferCapacity: 8);
        IDisposable? subscription = null;
        int invocations = 0;

        subscription = stream.Subscribe(_ =>
        {
            invocations++;
            subscription?.Dispose();
        });

        stream.Publish("cmd-1", "scene.edit", new ProjectRevision("doc-1", 1), RevisionMutationKind.Apply, "{}", FixedUtc);
        stream.Publish("cmd-2", "scene.edit", new ProjectRevision("doc-1", 2), RevisionMutationKind.Apply, "{}", FixedUtc);

        Assert.Equal(1, invocations);
        Assert.Equal(0, stream.ActiveSubscriberCount);
    }

    [Fact]
    public void FaultingSubscriberIsIsolatedFromHealthySubscribers()
    {
        var reportedErrors = new List<Exception>();
        var stream = new CommandEventStream(
            ringBufferCapacity: 8,
            onSubscriberError: (_, ex) => reportedErrors.Add(ex));

        var receivedFirst = new List<long>();
        var receivedThird = new List<long>();

        using IDisposable s1 = stream.Subscribe(e => receivedFirst.Add(e.Sequence));
        using IDisposable s2 = stream.Subscribe(_ => throw new InvalidOperationException("subscriber boom"));
        using IDisposable s3 = stream.Subscribe(e => receivedThird.Add(e.Sequence));

        stream.Publish("cmd-1", "scene.edit", new ProjectRevision("doc-1", 1), RevisionMutationKind.Apply, "{}", FixedUtc);
        stream.Publish("cmd-2", "scene.edit", new ProjectRevision("doc-1", 2), RevisionMutationKind.Apply, "{}", FixedUtc);

        Assert.Equal([1L, 2L], receivedFirst);
        Assert.Equal([1L, 2L], receivedThird);
        Assert.Equal(2, stream.SubscriberFaultCount);
        Assert.Equal(2, reportedErrors.Count);
    }
}
