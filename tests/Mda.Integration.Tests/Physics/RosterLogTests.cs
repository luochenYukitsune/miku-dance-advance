// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Yukiori.Examples.RosterRecovery;
using Xunit;
using static Mda.Integration.Tests.RealtimeRosterTests;
using static Yukiori.Examples.RosterRecovery.RosterLog;

namespace Mda.Integration.Tests;

public sealed class RosterLogTests
{
    private const double H = 1d / 120;

    [Fact]
    public void RetryReplaysOnlyReturnedCallsAndRetainsThePartialTick()
    {
        var (a, b) = Pair(collide: false);
        var original = new TraceWorld();
        var failed = new TraceWorld();
        var cancelled = new TraceWorld();
        var winner = new TraceWorld();
        TraceWorld[] worlds = [original, failed, cancelled, winner];
        int opened = 0;
        using var log = new RosterLog(a.Item with { Position = new(-8, 0, 0) }, a.Motion,
            b.Item with { Position = default }, b.Motion, () => worlds[opened++], capacity: 12);
        using var input = new CancellationTokenSource();
        var token = TestContext.Current.CancellationToken;
        var accepted = new List<Call>();
        void Send(Call call)
        {
            log.Send(log.Current, call, input.Token);
            accepted.Add(call);
        }

        Send(new(Op.Join, 1));
        Send(new(Op.Warm));
        Send(new(Op.Kick, 1, X: -3));
        Send(new(Op.Advance, Seconds: H));
        Send(new(Op.Leave, 1));
        Send(new(Op.Advance, Seconds: -0.0));
        Send(new(Op.Advance, Seconds: H / 2));
        Send(new(Op.Join, 2));
        var stale = log.Current;
        foreach (float x in new[] { 1.5f, .25f, -.25f }) Send(new(Op.Kick, 2, X: x));

        var source = log.Current;
        Assert.Equal(11, log.Count);
        Assert.Equal(long.MinValue, BitConverter.DoubleToInt64Bits(log[5].Seconds));
        var held = log.Frame;
        var vertices = held.Surface.Snapshot.Vertices.ToArray();
        var extra = new Call(Op.Kick, 2, X: 11);
        Assert.Throws<InvalidOperationException>(() => log.Send(stale, extra, token));
        Assert.Throws<ArgumentException>(() => log.Send(source, new(Op.Kick, 1, X: 11), token));
        Assert.Throws<OperationCanceledException>(() => log.Send(source, extra, new(true)));
        Assert.Same(source, log.Current);
        Assert.Same(held, log.Frame);
        Assert.False(log.NeedsRecovery);

        var primary = new InvalidOperationException("injected");
        var replay = new InvalidOperationException("injected");
        var cleanup = new InvalidOperationException("injected");
        original.AfterImpulse = () =>
        {
            Assert.Throws<InvalidOperationException>(() => log.Send(source, extra, token));
            throw primary;
        };
        Assert.Same(primary, Assert.Throws<InvalidOperationException>(() => log.Send(source, extra, token)));
        input.Cancel();
        CheckRetired(original, 1.5f, .25f, -.25f, 11);
        Assert.Throws<InvalidOperationException>(() => log.Send(source, extra, token));

        failed.AfterImpulse = () =>
        {
            if (failed.Kicks[^1].X != .25f) return;
            failed.Failure = cleanup; // Next removal, after the real payment.
            throw replay;
        };
        Assert.Same(replay, Assert.Throws<InvalidOperationException>(() => log.Recover(token)));
        Assert.Equal(9, log.ReplayedCount);
        Assert.Same(cleanup, Assert.Single(log.CleanupFailures));
        CheckRetired(failed, 1.5f, .25f);

        using var late = new CancellationTokenSource();
        cancelled.AfterImpulse = () =>
        {
            if (cancelled.Kicks[^1].X == -.25f) late.Cancel();
        };
        Assert.Equal(late.Token, Assert.Throws<OperationCanceledException>(() => log.Recover(late.Token)).CancellationToken);
        Assert.Equal(11, log.ReplayedCount);
        CheckRetired(cancelled, 1.5f, .25f, -.25f);

        winner.AfterAdd = () =>
        {
            Assert.True(log.NeedsRecovery);
            Assert.Same(held, log.Frame);
            Assert.Throws<InvalidOperationException>(() => log.Recover(token));
            Assert.Throws<InvalidOperationException>(() => log.Dispose());
        };
        log.Recover(token);
        Assert.False(log.NeedsRecovery);
        Assert.Equal(4, opened);
        Assert.Equal(11, log.ReplayedCount);
        CheckHistory(log, accepted);
        Assert.Equal(0, winner.Disposals);
        CheckPayments(winner, 1.5f, .25f, -.25f);
        Assert.Equal(vertices, log.Frame.Surface.Snapshot.Vertices.ToArray());
        var fresh = log.Current;
        Assert.Throws<InvalidOperationException>(() => log.Send(source, extra, token));
        Assert.Throws<InvalidOperationException>(() => log.Recover(token));
        Assert.Same(fresh, log.Current);

        // The two cancelling payments are indistinguishable by position alone.
        log.Send(fresh, new(Op.Advance, Seconds: H / 2), token);
        Assert.Equal(3, winner.Ticks.Count);
        Assert.Equal([winner.Added[0], winner.Added[2]], winner.Ticks[2]);
        Near(1.5 * H, log.Frame.Surface.Snapshot.GetVertex(a.Motion.Model.Vertices.Count).Position.X);
        var full = log.Current;
        Assert.Throws<InvalidOperationException>(() => log.Send(full, extra, token));
        Assert.Same(full, log.Current);
        Assert.Equal(12, log.Count);
        Assert.Equal(4, winner.Kicks.Count);
        Assert.Equal(new Call(Op.Advance, Seconds: H / 2), log[11]);
        log.Dispose();
        Assert.All(worlds, world => Assert.Equal(1, world.Disposals));
        Assert.Same(primary, log.FaultCause);
        Assert.Same(cleanup, Assert.Single(log.CleanupFailures));
        Assert.Equal(vertices, held.Surface.Snapshot.Vertices.ToArray());

        void CheckRetired(TraceWorld world, params float[] impulses)
        {
            Assert.True(log.NeedsRecovery);
            Assert.Same(primary, log.FaultCause);
            Assert.Same(held, log.Frame);
            Assert.Equal(vertices, held.Surface.Snapshot.Vertices.ToArray());
            Assert.Equal(1, world.Disposals);
            CheckPayments(world, impulses);
            CheckHistory(log, accepted);
        }
    }

    private static void CheckHistory(RosterLog log, List<Call> accepted)
    {
        Assert.Equal(accepted.Count, log.Count);
        for (int i = 0; i < accepted.Count; i++)
        {
            var call = log[i];
            Assert.Equal(accepted[i], call);
            Assert.Equal(BitConverter.DoubleToInt64Bits(accepted[i].Seconds), BitConverter.DoubleToInt64Bits(call.Seconds));
            Assert.Equal(BitConverter.SingleToInt32Bits(accepted[i].X), BitConverter.SingleToInt32Bits(call.X));
        }
    }

    private static void CheckPayments(TraceWorld world, params float[] impulses)
    {
        Assert.Equal(3, world.Added.Count);
        Assert.Equal(2, world.Ticks.Count);
        Assert.Equal((2, world.Added[1], -3f), world.Kicks[0]);
        Assert.Equal(impulses.Select(x => (3, world.Added[2], x)), world.Kicks.Skip(1));
    }
}
