// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Xunit;
using static Yukiori.Application.Tests.SharedPhysicsFixture;

namespace Yukiori.Application.Tests;

public sealed class SharedReplayTests
{
    private const double Tick = 1d / 120;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static SharedReplaySession Create(Func<TrackingSharedBackend> factory, double start = 0)
    {
        var model = Model();
        var (layout, a, b) = Layout(model);
        return new(layout.Objects, [new(a.Id, model, Motion(8)), new(b.Id, model, Motion(8))],
            factory, Vector3.Zero, start, Token);
    }

    public static TheoryData<int, bool, bool> ConstructionFailures
    {
        get
        {
            var cases = new TheoryData<int, bool, bool>();
            foreach (bool cleanup in new[] { false, true })
            {
                foreach (int bodies in new[] { 0, 1 })
                {
                    cases.Add(bodies, false, cleanup);
                    cases.Add(bodies, true, cleanup);
                }
                cases.Add(2, true, cleanup); // Cancellation observed by the scene after ownership transfer.
            }
            return cases;
        }
    }

    [Theory]
    [MemberData(nameof(ConstructionFailures))]
    public void SceneConstructionPreservesFirstFailure(int bodies, bool cancel, bool cleanup)
    {
        var model = Model();
        var (layout, a, b) = Layout(model);
        CheckConstruction(bodies, cancel, cleanup, (world, token) =>
        {
            using var scene = new SceneAnimationSession(layout.Objects,
                [new(a.Id, model, Motion(8)), new(b.Id, model, Motion(8))],
                _ => throw new InvalidOperationException(), cancellationToken: token,
                sharedPhysicsFactory: () => world, sharedWorldGravity: Vector3.Zero);
        });
    }

    [Theory]
    [MemberData(nameof(ConstructionFailures))]
    public void FailedReplayConstructionPreservesLiveWorldAndAllowsRetry(int bodies, bool cancel, bool cleanup)
    {
        var current = new TrackingSharedBackend();
        var retry = new TrackingSharedBackend();
        var worlds = new Queue<TrackingSharedBackend>([current]);
        using var host = Create(worlds.Dequeue);
        host.ApplyImpulse(host.Actors[0].ObjectId, 0, Vector3.UnitX, default, Token);
        host.Advance(Tick, Token);
        var frame = host.Frame;
        var actors = host.Actors;
        CheckConstruction(bodies, cancel, cleanup, (world, token) =>
        {
            worlds.Enqueue(world);
            using var attempt = host.PrepareReplay(2, token);
        });
        if (cleanup) Assert.Contains("secondary", Assert.Single(host.CleanupDiagnostics));
        else Assert.Empty(host.CleanupDiagnostics);
        Assert.False(host.IsFaulted);
        Assert.Same(frame, host.Frame);
        Assert.Same(actors, host.Actors);
        Assert.Equal(2, host.CommandCount);
        Assert.Equal(1, host.SharedPhysicsStepCount);
        Assert.Equal(0, current.Disposals);
        host.Advance(Tick, Token);
        Assert.Equal(2 * (float)Tick, current.Bodies[0].Transform.M41);
        worlds.Enqueue(retry);
        using var ready = host.PrepareReplay(3, Token);
        Assert.True(ready.TryPublish(Token));
        Assert.Equal(1, current.Disposals);
        Assert.Equal(current.Bodies[0].Transform, retry.Bodies[0].Transform);
        host.Advance(Tick, Token);
        Assert.Equal(3 * (float)Tick, retry.Bodies[0].Transform.M41);
        host.Dispose();
        Assert.Equal(1, retry.Disposals);
    }

    private static void CheckConstruction(int bodies, bool cancel, bool cleanup,
        Action<TrackingSharedBackend, CancellationToken> construct)
    {
        using var stop = new CancellationTokenSource();
        Exception primary = cancel ? new OperationCanceledException(stop.Token) : new InvalidOperationException("primary");
        var secondary = new InvalidOperationException("secondary");
        int gravityCalls = 0;
        var world = new TrackingSharedBackend
        {
            OnAccess = operation =>
            {
                if (operation == nameof(TrackingSharedBackend.Dispose) && cleanup) throw secondary;
                if (operation == nameof(TrackingSharedBackend.SetGravity)) gravityCalls++;
                else if (operation != nameof(TrackingSharedBackend.Initialize)) return;
                if (gravityCalls != bodies) return;
                stop.Cancel(); // Even a signalled token must not replace a backend exception.
                if (bodies < 2) throw primary;
            }
        };
        var error = Record.Exception(() => construct(world, stop.Token));
        Assert.NotNull(error);
        Assert.Equal(1, world.Initializations);
        Assert.Equal(bodies, world.Bodies.Count);
        Assert.Equal(0, world.Steps);
        Assert.Equal(1, world.Disposals);
        if (bodies < 2)
        {
            Assert.Same(primary, error);
            Assert.Contains(nameof(CheckConstruction), error.StackTrace);
        }
        else Assert.Contains(nameof(SceneAnimationSession), error.StackTrace);
        if (cancel) Assert.Equal(stop.Token, Assert.IsType<OperationCanceledException>(error).CancellationToken);
        Assert.Same(cleanup ? secondary : null, error.Data["Physics.CleanupException"]);
        Assert.False(error.Data.Contains("Physics.CleanupException.1"));
    }

    [Fact]
    public void PrefixIncludesWarmupPartialTicksAndOrderedCommandsButNotTheAbandonedSuffix()
    {
        var worlds = new List<TrackingSharedBackend>();
        using var host = Create(() => { worlds.Add(new()); return worlds[^1]; });
        var a = host.Actors[0].ObjectId;
        var b = host.Actors[1].ObjectId;
        host.StabilizePhysicsAtCurrentFrame(3, Token);
        host.Advance(Tick / 2, Token);
        host.SetActorClock(b, 0, 2, Token);
        host.ApplyImpulse(b, 0, new(3, 0, 0), Vector3.Zero, Token);
        host.Advance(0, Token);
        var prefix = host.CommandCount;
        Assert.Equal(5, prefix);
        host.ClearActorClock(b, Token);
        host.SetActorClock(a, 2, cancellationToken: Token);
        host.Advance(Tick, Token);
        var old = host.Frame;
        using var prepared = host.PrepareReplay(prefix, Token);
        Assert.Same(old, host.Frame);
        Assert.True(prepared.TryPublish(Token));
        Assert.False(prepared.TryPublish(Token));
        Assert.Equal(prefix, host.CommandCount);
        Assert.Equal(.125, host.CurrentFrame);
        Assert.Equal(3, host.SharedPhysicsStepCount);
        Assert.Equal(2, host.Actors[1].LocalFrame);
        Assert.Equal(1, worlds[0].Disposals);
        Assert.Equal(0, worlds[1].Disposals);
        Assert.Equal(3, worlds[1].Bodies[1].Velocity.X);
        Assert.Equal(0, worlds[1].Bodies[0].Velocity.X);
        host.Advance(Tick / 2, Token);
        Assert.Equal(4, host.SharedPhysicsStepCount);
        Assert.Equal(.25, host.Actors[0].LocalFrame);
        Assert.Equal(2, host.Actors[1].LocalFrame);
        Assert.Equal(20 + 3 * (float)Tick, worlds[1].Bodies[1].Transform.M41);
        host.Dispose();
        Assert.All(worlds, w => Assert.Equal(1, w.Disposals));
    }

    [Fact]
    public void ReplayPreservesCappedCallsAndSubUlpRemainders()
    {
        using var host = Create(() => new(), 1L << 31);
        host.Advance(12 * Tick, Token);
        Assert.Equal(10, host.SharedPhysicsStepCount);
        double start = host.CurrentFrame;
        double quarter = (Math.BitIncrement(start) - start) / 120;
        host.Advance(quarter, Token);
        var b = host.Actors[1].ObjectId;
        host.SetActorClock(b, 0, 1, Token);
        host.ClearActorClock(b, Token);
        using var replay = host.PrepareReplay(host.CommandCount, Token);
        Assert.True(replay.TryPublish(Token));
        Assert.Equal(10, host.SharedPhysicsStepCount);
        Assert.Equal(start, host.CurrentFrame);
        for (int i = 0; i < 3; i++) host.Advance(quarter, Token);
        Assert.Equal(Math.BitIncrement(start), host.CurrentFrame);
        host.Advance(Tick, Token);
        Assert.Equal(11, host.SharedPhysicsStepCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InterruptedReplayRetiresOnlyItsOwnWorldAndCanRetry(bool cancel)
    {
        using var stop = new CancellationTokenSource();
        var original = new TrackingSharedBackend();
        var retry = new TrackingSharedBackend();
        var broken = new TrackingSharedBackend
        {
            OnAccess = operation =>
            {
                if (operation != nameof(TrackingSharedBackend.Step)) return;
                if (cancel) stop.Cancel();
                else throw new InvalidOperationException("interrupted step");
            }
        };
        var queue = new Queue<TrackingSharedBackend>([original, broken, retry]);
        using var host = Create(queue.Dequeue);
        host.ApplyImpulse(host.Actors[0].ObjectId, 0, Vector3.UnitX, default, Token);
        host.Advance(2 * Tick, Token);
        var frame = host.Frame;
        var actors = host.Actors;
        if (cancel) Assert.ThrowsAny<OperationCanceledException>(() => host.PrepareReplay(2, stop.Token));
        else Assert.Throws<InvalidOperationException>(() => host.PrepareReplay(2, Token));
        Assert.Equal(1, broken.Steps);
        Assert.Equal(1, broken.Disposals);
        Assert.Same(frame, host.Frame);
        Assert.Same(actors, host.Actors);
        Assert.False(host.IsFaulted);
        Assert.Equal(0, original.Disposals);
        host.Advance(Tick, Token);
        Assert.Equal(3 * (float)Tick, original.Bodies[0].Transform.M41);
        using var ready = host.PrepareReplay(3, Token);
        Assert.True(ready.TryPublish(Token));
        Assert.Equal(original.Bodies[0].Transform, retry.Bodies[0].Transform);
        host.Advance(Tick, Token);
        Assert.Equal(4 * (float)Tick, retry.Bodies[0].Transform.M41);
    }

    [Fact]
    public void FailedLiveAdvanceRecoversFromLastCompleteCallBeforeRetirement()
    {
        SharedReplaySession? owner = null;
        double? seen = null;
        bool? faulted = null;
        var initial = new TrackingSharedBackend
        {
            OnAccess = operation =>
            {
                if (operation == nameof(TrackingSharedBackend.Step)) throw new InvalidOperationException("live step");
                if (operation != nameof(TrackingSharedBackend.Dispose)) return;
                seen = owner!.CurrentFrame;
                faulted = owner.IsFaulted;
                throw new InvalidOperationException("retire");
            }
        };
        var next = new TrackingSharedBackend();
        using var host = Create(() => owner is null ? initial : next, .375);
        owner = host;
        host.ApplyImpulse(host.Actors[0].ObjectId, 0, Vector3.UnitX, default, Token);
        Assert.Throws<InvalidOperationException>(() => host.Advance(Tick, Token));
        Assert.True(host.IsFaulted);
        Assert.Equal(1, initial.Steps);
        Assert.Equal(1, host.CommandCount);
        using var ready = host.PrepareReplay(1, Token);
        Assert.True(ready.TryPublish(Token));
        Assert.Equal(.375, seen);
        Assert.False(faulted);
        Assert.Contains("retire", Assert.Single(host.CleanupDiagnostics));
        Assert.Equal(0, host.SharedPhysicsStepCount);
        host.Advance(Tick, Token);
        Assert.Equal(.625, host.CurrentFrame);
        Assert.Equal((float)Tick, next.Bodies[0].Transform.M41);
    }

    [Fact]
    public void MidpointTailSurvivesReplayAndClockEdits()
    {
        double start = Math.BitDecrement(2d);
        using var host = Create(() => new(), start);
        var id = host.Actors[0].ObjectId;
        host.Advance(Math.ScaleB(1d, -53) / 30, Token);
        host.SetActorClock(id, 1, cancellationToken: Token);
        host.ClearActorClock(id, Token);
        Assert.Equal(start, host.CurrentFrame);
        using var ready = host.PrepareReplay(3, Token);
        Assert.True(ready.TryPublish(Token));
        Assert.Equal(start, host.CurrentFrame);
        // The exact increment is 2^-109 frames short of the midpoint. This crosses it.
        host.Advance(Math.ScaleB(1d, -108) / 30, Token);
        Assert.Equal(2, host.CurrentFrame);
        Assert.Equal(0, host.SharedPhysicsStepCount);
    }

    [Fact]
    public void PublicationCancellationAndAbandonmentReleaseEachUnpublishedCandidate()
    {
        var worlds = new List<TrackingSharedBackend>();
        using var host = Create(() => { worlds.Add(new()); return worlds[^1]; });
        var frame = host.Frame;
        using var cancelled = host.PrepareReplay(0, Token);
        Assert.Throws<OperationCanceledException>(() => cancelled.TryPublish(new CancellationToken(true)));
        Assert.False(cancelled.TryPublish(Token));
        using var abandoned = host.PrepareReplay(0, Token);
        abandoned.Dispose();
        Assert.False(abandoned.TryPublish(Token));
        Assert.Same(frame, host.Frame);
        Assert.Equal(0, worlds[0].Disposals);
        Assert.Equal(1, worlds[1].Disposals);
        Assert.Equal(1, worlds[2].Disposals);
    }

    [Fact]
    public void IncompletePairCannotStartReplay()
    {
        var model = Model();
        var (layout, a, b) = Layout(model);
        var world = new TrackingSharedBackend();
        Assert.Throws<InvalidOperationException>(() => new SharedReplaySession(layout.Objects,
            [new(a.Id, model, Motion(4)), new(b.Id, model, Motion(4), PhysicsEnabled: false)],
            () => world, Vector3.Zero, cancellationToken: Token));
        Assert.Equal(1, world.Disposals);
    }

    [Fact]
    public void RejectionAndPreCancellationCannotEnterTheHistory()
    {
        var world = new TrackingSharedBackend();
        using var host = Create(() => world);
        var id = host.Actors[1].ObjectId;
        var frame = host.Frame;
        Assert.Throws<ArgumentOutOfRangeException>(() => host.PrepareReplay(1, Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => host.PrepareReplay(-1, Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => host.ApplyImpulse(id, 1, Vector3.One, default, Token));
        Assert.Throws<ArgumentException>(() => host.ApplyImpulse(id, 0, new(float.NaN), default, Token));
        Assert.Throws<OperationCanceledException>(() => host.Advance(Tick, new CancellationToken(true)));
        Assert.Throws<OperationCanceledException>(() => host.PrepareReplay(0, new CancellationToken(true)));
        Assert.Equal(0, host.CommandCount);
        Assert.Same(frame, host.Frame);
        host.SetActorClock(id, 0, cancellationToken: Token);
        Assert.Throws<InvalidOperationException>(() => host.SetActorClock(host.Actors[0].ObjectId, 1, cancellationToken: Token));
        Assert.Equal(1, host.CommandCount);
        Assert.Throws<InvalidOperationException>(() => host.PrepareReplay(1, Token));
        Assert.Equal(1, world.Initializations);
        Assert.Equal(0, world.Disposals);
        host.Advance(Tick, Token);
        Assert.Equal(1, world.Steps);
    }

    [Fact]
    public void CancelledAndSupersededPreparationsCannotPublishOrChargeTwice()
    {
        using var stop = new CancellationTokenSource();
        var worlds = new List<TrackingSharedBackend>();
        using var host = Create(() => { worlds.Add(new()); return worlds[^1]; });
        host.ApplyImpulse(host.Actors[0].ObjectId, 0, Vector3.UnitX, default, Token);
        host.Advance(Tick, Token);
        var frame = host.Frame;
        using var cancelled = host.PrepareReplay(2, stop.Token);
        stop.Cancel();
        Assert.Throws<OperationCanceledException>(() => cancelled.TryPublish(Token));
        Assert.Same(frame, host.Frame);
        using var superseded = host.PrepareReplay(0, Token);
        using var stale = host.PrepareReplay(2, Token);
        Assert.False(superseded.TryPublish(Token));
        host.Advance(Tick / 2, Token);
        Assert.False(stale.TryPublish(Token));
        host.Advance(Tick / 2, Token);
        Assert.Equal(2 * (float)Tick, worlds[0].Bodies[0].Transform.M41);
        using var retry = host.PrepareReplay(host.CommandCount, Token);
        Assert.True(retry.TryPublish(Token));
        host.Advance(Tick, Token);
        Assert.Equal(3 * (float)Tick, worlds[^1].Bodies[0].Transform.M41);
        using var pending = host.PrepareReplay(0, Token);
        host.Dispose();
        Assert.False(pending.TryPublish(Token));
        Assert.All(worlds, w => Assert.Equal(1, w.Disposals));
    }
}
