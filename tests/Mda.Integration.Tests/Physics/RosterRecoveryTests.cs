// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Physics;
using Xunit;
using static Mda.Integration.Tests.RealtimeRosterTests;

namespace Mda.Integration.Tests;

public sealed class RosterRecoveryTests
{
    private const double H = CharacterPhysicsSession.FixedStepSeconds;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void FailedRebuildsCannotConsumeOrPublishTheReturningGuestsImpulse()
    {
        var (a, b) = Pair(collide: false);
        var history = Prefix(b);
        var original = new TraceWorld();
        using var live = Open(a, original);
        foreach (var call in history) call(live, Token);
        Assert.Equal(11, history.Length);
        var frame = live.Frame;
        var states = live.Actors;
        var source = live.Current;
        var guest = live.Guest!;
        var checkSnapshot = Capture(live, guest);
        Near(69 * H, live.GetBoneWorldMatrices(guest)[0].M41);
        var first = new InvalidOperationException("read returning guest");
        original.AfterRead = (slot, pose) =>
        {
            if (original.Ticks.Count != 5 || slot != original.Added[2]) return;
            Near(65 * H, pose.M41);
            throw first;
        };
        Assert.Same(first, Assert.Throws<InvalidOperationException>(() => live.Advance(source, 3 * H, Token)));
        Assert.Same(first, live.FaultCause);
        Assert.Same(frame, live.Frame);
        Assert.Same(states, live.Actors);
        Assert.Equal(.625, live.CurrentFrame);
        Assert.Equal(5, live.SharedPhysicsStepCount);
        Assert.False(live.IsCurrent(source));
        Assert.Same(source, live.Current);
        CheckWorld(original, 5, true);
        live.Dispose();
        Assert.Equal(1, original.Disposals);

        // A closed world cannot authorize a swap. The host owns only the snapshot
        // and the complete calls above, never the two ticks from the failed advance.
        RealtimeRosterSession? active = null;
        var join = new InvalidOperationException("slot");
        var cleanup = new InvalidOperationException("slot");
        var partial = new TraceWorld();
        partial.AfterAdd = () =>
        {
            if (partial.Added.Count != 3) return;
            partial.Failure = cleanup; // Next removal, during retirement.
            throw join; // The inner slot exists but its handle has not returned.
        };
        Assert.Same(join, Restore(partial, 8, Token, cleanup));
        Assert.Equal([partial.Added[1], partial.Added[0]], partial.Removed);
        Assert.Null(active);

        var paid = new TraceWorld();
        var kick = new InvalidOperationException("after payment");
        paid.AfterImpulse = () => { if (paid.Added.Count == 3) throw kick; };
        Assert.Same(kick, Restore(paid, 10, Token));
        Assert.Null(active);

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var ready = new TraceWorld();
        ready.AfterImpulse = () => { if (ready.Added.Count == 3) cancel.Cancel(); };
        var interrupted = Assert.IsType<OperationCanceledException>(Restore(ready, 11, cancel.Token));
        Assert.Equal(cancel.Token, interrupted.CancellationToken);
        Assert.Null(active);

        var rebuilt = new TraceWorld();
        Assert.Null(Restore(rebuilt, 11, Token));
        using var restored = Assert.IsType<RealtimeRosterSession>(active);
        var current = restored.Current;
        Assert.NotSame(guest, restored.Guest);
        Assert.Equal(guest.ObjectId, restored.Guest!.ObjectId);
        Assert.Throws<InvalidOperationException>(() => restored.Leave(source, restored.Guest!, Token));
        Assert.Throws<InvalidOperationException>(() => restored.Leave(current, guest, Token));
        Assert.True(restored.IsCurrent(current));

        var direct = new TraceWorld();
        using var control = Open(a, direct);
        foreach (var call in history) call(control, Token);
        Check(3, .625, 5.5, 6, 69);
        foreach (var session in new[] { restored, control }) session.Advance(session.Current, 3 * H, Token);
        Check(6, 1.375, 6.5, 15, 60);
        // Losing the half tick leaves the preceding six-tick pose unchanged.
        foreach (var session in new[] { restored, control }) session.Advance(session.Current, H / 2, Token);
        Check(7, 1.5, 5, 18, 55);
        restored.Dispose();
        control.Dispose();
        Assert.Equal(1, rebuilt.Disposals);
        Assert.Equal(1, direct.Disposals);
        checkSnapshot();
        Assert.Same(first, live.FaultCause);

        Exception? Restore(TraceWorld world, int expected, CancellationToken token, Exception? cleanupError = null)
        {
            var candidate = Open(a, world);
            var revision = candidate.Current;
            int completed = 0;
            var failure = Record.Exception(() =>
            {
                foreach (var call in history)
                {
                    call(candidate, token);
                    completed++;
                    Assert.NotSame(revision, candidate.Current);
                    revision = candidate.Current;
                }
                token.ThrowIfCancellationRequested();
                Assert.True(candidate.IsCurrent(revision));
                Assert.Null(active);
            });
            if (failure is null) active = candidate;
            else
            {
                var writable = candidate.IsCurrent(revision);
                var error = Record.Exception(candidate.Dispose);
                Assert.Same(revision, candidate.Current);
                Assert.Equal(failure is OperationCanceledException, writable);
                Assert.Same(writable ? null : failure, candidate.FaultCause);
                Assert.Same(cleanupError, error);
                if (cleanupError is null) Assert.Empty(candidate.WorldCleanupFailures);
                else Assert.Same(cleanupError, Assert.Single(candidate.WorldCleanupFailures));
                Assert.Equal(1, world.Disposals);
                Assert.Same(first, live.FaultCause);
                checkSnapshot();
            }
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"Returned {completed}, slots [{string.Join(",", world.Added)}], ticks {world.Ticks.Count}, " +
                $"paid [{string.Join(",", world.Kicks)}], disposals {world.Disposals}");
            Assert.Equal(expected, completed);
            CheckWorld(world, 3, expected >= 10);
            return failure;
        }

        void Check(int steps, double scene, double local, int ax, int bx)
        {
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"Active {restored.CurrentFrame:R}, steps {restored.SharedPhysicsStepCount}, " +
                $"X={restored.GetBoneWorldMatrices(restored.Resident)[0].M41:R}/{restored.GetBoneWorldMatrices(restored.Guest!)[0].M41:R}");
            foreach (var session in new[] { restored, control })
            {
                Assert.Equal(steps, session.SharedPhysicsStepCount);
                Assert.Equal(scene, session.CurrentFrame);
                Assert.Equal(scene, session.Actors.Single(x => x.ObjectId == a.Item.Id).LocalFrame);
                Assert.Equal(local, session.Actors.Single(x => x.ObjectId == b.Item.Id).LocalFrame);
                Near(ax * H, session.GetBoneWorldMatrices(session.Resident)[0].M41);
                Near(bx * H, session.GetBoneWorldMatrices(session.Guest!)[0].M41);
            }
            Assert.Equal(control.Frame.Surface.Snapshot.Vertices.ToArray(), restored.Frame.Surface.Snapshot.Vertices.ToArray());
            CheckWorld(rebuilt, steps, true);
            CheckWorld(direct, steps, true);
        }
    }

    private static Action<RealtimeRosterSession, CancellationToken>[] Prefix(Ball guest) =>
    [
        (s, t) => s.Join(s.Current, guest.Item, guest.Motion, t),
        (s, t) => s.StabilizePhysicsAtCurrentFrame(s.Current, 1, t),
        (s, t) => s.SetActorClock(s.Current, s.Resident, 4, 6, t),
        (s, t) => s.ApplyImpulse(s.Current, s.Guest!, 0, new(-2, 0, 0), default, t),
        (s, t) => s.Advance(s.Current, 1.5 * H, t),
        (s, t) => s.ClearActorClock(s.Current, s.Resident, t),
        (s, t) => s.Leave(s.Current, s.Guest!, t),
        (s, t) => s.Advance(s.Current, H, t),
        (s, t) => s.Join(s.Current, guest.Item, guest.Motion, t),
        (s, t) => s.SetActorLoop(s.Current, s.Guest!, 5, 7, 4, 5.5, t),
        (s, t) => s.ApplyImpulse(s.Current, s.Guest!, 0, Vector3.UnitX, default, t)
    ];

    private static void CheckWorld(TraceWorld world, int steps, bool paid)
    {
        Assert.Equal(3, world.Added.Count);
        int a = world.Added[0], old = world.Added[1], next = world.Added[2];
        Assert.Equal(steps, world.Ticks.Count);
        Assert.Equal([a, old], world.Ticks[0]);
        Assert.Equal([a, old], world.Ticks[1]);
        Assert.Equal([a], world.Ticks[2]);
        Assert.All(world.Ticks.Skip(3), tick => Assert.Equal([a, next], tick));
        List<(int, int, float)> kicks = [(2, old, -2), (2, a, 6)];
        if (paid) kicks.Add((4, next, 1));
        if (steps >= 4) kicks.Add((4, next, -3));
        if (steps >= 6) kicks.Add((6, next, -3));
        Assert.Equal(kicks, world.Kicks);
    }
}
