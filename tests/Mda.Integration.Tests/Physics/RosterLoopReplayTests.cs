// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Physics;
using Yukiori.Physics.Runtime;
using Xunit;
using static Mda.Integration.Tests.RealtimeRosterTests;

namespace Mda.Integration.Tests;

public sealed class RosterLoopReplayTests
{
    private const double H = CharacterPhysicsSession.FixedStepSeconds;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void LoopEditsConsumeOnlyTheCurrentPairAndSuccessfulRevision()
    {
        var (a, b) = Pair(false);
        using var host = Open(a, new TraceWorld());
        var solo = host.Current;
        Assert.Throws<InvalidOperationException>(() => host.SetActorLoop(solo, host.Resident, 6, 8, 1, cancellationToken: Token));
        var first = host.Join(solo, b.Item, b.Motion, Token);
        var removed = host.Current;
        host.Leave(removed, first, Token);
        var next = host.Join(host.Current, b.Item, b.Motion, Token);
        var source = host.Current;
        var frame = host.Frame;
        Assert.Throws<InvalidOperationException>(() => host.SetActorLoop(removed, next, 6, 8, 1, cancellationToken: Token));
        Assert.Throws<InvalidOperationException>(() => host.SetActorLoop(source, first, 6, 8, 1, cancellationToken: Token));
        Assert.Throws<ArgumentOutOfRangeException>(() => host.SetActorLoop(source, next, 6, 8, 1, 8, Token));
        Assert.Throws<OperationCanceledException>(() => host.SetActorLoop(source, next, 6, 8, 1, 7, new(true)));
        Assert.Same(frame, host.Frame);
        Assert.True(host.IsCurrent(source));
        host.SetActorLoop(source, next, 6, 8, 4, cancellationToken: Token);
        Assert.False(host.IsCurrent(source));
        Assert.Equal(6, host.Actors[1].LocalFrame);
        var held = host.Current;
        Assert.Throws<InvalidOperationException>(() => host.SetActorLoop(held, host.Resident, 0, 1, 1, cancellationToken: Token));
        Assert.Throws<InvalidOperationException>(() => host.Leave(held, next, Token));
        host.ClearActorClock(held, next, Token);
        host.Leave(host.Current, next, Token);
        Assert.Equal(0, host.SharedPhysicsStepCount);
    }

    // The caller owns the successful commands. Resolve members in the receiving world
    // at the original command position, never by carrying slots or handles across worlds.
    private sealed class Playback : IDisposable
    {
        private readonly Ball resident;
        private readonly List<Action<RealtimeRosterSession>> history = [];
        private readonly List<TraceWorld> worlds = [];

        public RealtimeRosterSession Live { get; private set; }
        public TraceWorld World { get; private set; }

        public Playback(Ball resident)
        {
            this.resident = resident;
            World = new TraceWorld();
            worlds.Add(World);
            Live = Open(resident, World);
        }

        public void Run(Action<RealtimeRosterSession> command)
        {
            command(Live);
            history.Add(command);
        }

        public void Restore(Action<TraceWorld>? beforeCommit = null, Exception? joinFailure = null)
        {
            var source = Live.Current;
            var world = new TraceWorld();
            worlds.Add(world);
            var candidate = Open(resident, world);
            try
            {
                world.Failure = joinFailure;
                foreach (var command in history) command(candidate);
                beforeCommit?.Invoke(world);
                if (!Live.IsCurrent(source)) throw new InvalidOperationException("Stale replay");
            }
            catch
            {
                candidate.Dispose();
                throw;
            }
            var old = Live;
            Live = candidate;
            World = world;
            old.Dispose();
        }

        public void Dispose()
        {
            Live.Dispose();
            Assert.All(worlds, world => Assert.Equal(1, world.Disposals));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RebuildAcrossBothSeamsAndReentryPreservesTheNextContact(bool collide)
    {
        var (a, b) = Pair(collide);
        using var continuous = new Playback(a);
        using var replay = new Playback(a);
        Run(s => s.Join(s.Current, b.Item, b.Motion, Token));
        Run(s => s.StabilizePhysicsAtCurrentFrame(s.Current, 3, Token));
        Run(s => s.SetActorLoop(s.Current, s.Resident, 7, 9, 4, 8, Token));
        Advance(.5);
        Rebuild();
        Advance(1);
        Assert.Equal(7.5, replay.Live.Actors[0].LocalFrame);
        Run(s => s.SetActorLoop(s.Current, s.Resident, 7, 9, 0, cancellationToken: Token));
        Rebuild();
        Advance(1);
        Assert.Equal(7.5, replay.Live.Actors[0].LocalFrame);
        Run(s => s.ClearActorClock(s.Current, s.Resident, Token));
        Advance(1.5);
        Run(s => s.SetActorLoop(s.Current, s.Guest!, 6, 8, 4, 7, Token));
        Advance(1.5);
        Assert.Equal(6.5, replay.Live.Actors[1].LocalFrame);
        Near((collide ? 74 : 66) * H, X(replay.Live.Guest!));
        var saved = Capture(replay.Live, replay.Live.Guest!);
        Assert.Throws<InvalidOperationException>(() => replay.Run(s => s.Leave(s.Current, s.Guest!, Token)));
        Run(s => s.ClearActorClock(s.Current, s.Guest!, Token));
        Run(s => s.Leave(s.Current, s.Guest!, Token));
        Rebuild();
        Advance(0);
        Advance(1);
        Near((collide ? 12 : 18) * H, X(replay.Live.Resident));
        Run(s => s.Join(s.Current, b.Item with { Position = new(71f / 120, 0, 0) }, b.Motion, Token));
        Run(s => s.SetActorLoop(s.Current, s.Guest!, 0, 1, 8, cancellationToken: Token));
        Rebuild();
        Assert.Equal(9, replay.Live.SharedPhysicsStepCount);
        Near(71 * H, X(replay.Live.Guest!));
        Advance(.5);
        CheckPair(7);
        Run(s => s.ApplyImpulse(s.Current, s.Guest!, 0, Vector3.UnitX, default, Token));
        Rebuild();
        Advance(1);
        CheckPair(8);
        Rebuild();
        Advance(1);
        CheckPair(9);
        saved();

        var world = replay.World;
        int original = world.Added[0], retired = world.Added[1], fresh = world.Added[2];
        Assert.Equal([(4, original, 6f), (8, retired, -3f), (11, fresh, 1f)], world.Kicks);
        Assert.Equal([original], world.Ticks[8]);
        Assert.All(world.Ticks.Skip(9), tick => Assert.Equal([original, fresh], tick));

        float X(RealtimeRosterSession.Member member) => replay.Live.GetBoneWorldMatrices(member)[0].M41;

        void CheckPair(int k)
        {
            Assert.Equal(k + 3, replay.Live.SharedPhysicsStepCount);
            float ax = X(replay.Live.Resident), bx = X(replay.Live.Guest!);
            // At k=6 the new pair overlaps by H with contact enabled. Total momentum
            // is 2 (masked: 6) until the one manual push just after k=7.
            if (collide) Assert.True(bx > 71 * H);
            else Near((71 + k - 7) * H, bx);
            Near((collide ? 97 + 3 * (k - 7) : 113 + 7 * (k - 7)) * H, 2 * ax + bx);
        }

        void Advance(double ticks) => Run(s => s.Advance(s.Current, ticks * H, Token));

        void Run(Action<RealtimeRosterSession> command)
        {
            continuous.Run(command);
            replay.Run(command);
            Compare();
        }

        void Rebuild()
        {
            var old = replay.Live;
            var revision = old.Current;
            var world = replay.World;
            replay.Restore();
            Assert.Equal(1, world.Disposals);
            Assert.False(old.IsCurrent(revision));
            Assert.NotSame(old.Resident, replay.Live.Resident);
            if (old.Guest is { } guest)
                Assert.Throws<InvalidOperationException>(() => replay.Live.GetBoneWorldMatrices(guest));
            Compare();
        }

        void Compare()
        {
            var expected = continuous.Live;
            var actual = replay.Live;
            Assert.Equal(expected.CurrentFrame, actual.CurrentFrame);
            Assert.Equal(expected.SharedPhysicsStepCount, actual.SharedPhysicsStepCount);
            Assert.Equivalent(expected.Actors, actual.Actors, strict: true);
            Assert.Equal(expected.Frame.Surface.Snapshot.Vertices.ToArray(), actual.Frame.Surface.Snapshot.Vertices.ToArray());
            Assert.Equal(expected.GetBoneWorldMatrices(expected.Resident).ToArray(),
                actual.GetBoneWorldMatrices(actual.Resident).ToArray());
            if (expected.Guest is { } guest)
                Assert.Equal(expected.GetBoneWorldMatrices(guest).ToArray(), actual.GetBoneWorldMatrices(actual.Guest!).ToArray());
        }
    }

    [Fact]
    public void InterruptedOrSupersededReplayCannotPublishOrPayAgain()
    {
        var (a, b) = Pair(false);
        using var host = new Playback(a);
        host.Run(s => s.Join(s.Current, b.Item, b.Motion, Token));
        host.Run(s => s.SetActorLoop(s.Current, s.Resident, 7, 9, 4, 8, Token));
        host.Run(s => s.Advance(s.Current, H, Token));
        var source = host.Live.Current;
        var held = host.Live.Frame;
        var failure = new InvalidOperationException("join after mutation");
        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => host.Restore(joinFailure: failure)));
        Assert.True(host.Live.IsCurrent(source));
        Assert.Same(held, host.Live.Frame);
        Assert.Throws<OperationCanceledException>(() => host.Restore(world =>
        {
            Assert.Single(world.Kicks);
            new CancellationToken(true).ThrowIfCancellationRequested();
        }));
        Assert.True(host.Live.IsCurrent(source));
        Assert.Same(held, host.Live.Frame);
        Assert.Single(host.World.Kicks);

        // This branch has the same command count, IDs and scene time but no active kick.
        using var fork = new Playback(a);
        fork.Run(s => s.Join(s.Current, b.Item, b.Motion, Token));
        fork.Run(s => s.SetActorLoop(s.Current, s.Resident, 7, 9, 0, 8, Token));
        fork.Run(s => s.Advance(s.Current, H, Token));
        Assert.Equal(host.Live.CurrentFrame, fork.Live.CurrentFrame);
        Assert.Empty(fork.World.Kicks);
        Assert.Throws<InvalidOperationException>(() =>
            host.Live.SetActorLoop(fork.Live.Current, host.Live.Resident, 7, 9, 0, cancellationToken: Token));
        Assert.True(host.Live.IsCurrent(source));

        // A different rebuild has already published the same length at the same frame.
        var stale = Assert.Throws<InvalidOperationException>(() => host.Restore(_ => host.Restore()));
        Assert.Equal("Stale replay", stale.Message);
        Assert.False(host.Live.IsCurrent(source));
        Assert.Single(host.World.Kicks);
        host.Run(s => s.Advance(s.Current, H, Token));
        Near(6 * H, host.Live.GetBoneWorldMatrices(host.Live.Resident)[0].M41);
        Assert.Single(host.World.Kicks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReplayUsesTheResumeAnchorEvenWhenBothDisplaysHoldTheSamePhase(bool exact)
    {
        var (a, b) = Pair(false);
        using var host = new Playback(a);
        double held = Math.BitDecrement(9);
        double seconds = exact ? 1d / 30 : Math.BitDecrement(1d / 30);
        host.Run(s => s.Join(s.Current, b.Item, b.Motion, Token));
        host.Run(s => s.SetActorLoop(s.Current, s.Resident, 7, 9, 0, held, Token));
        host.Run(s => s.Advance(s.Current, seconds, Token));
        host.Run(s => s.Advance(s.Current, H, Token));
        host.Run(s => s.SetActorLoop(s.Current, s.Resident, 7, 9, 8, cancellationToken: Token));
        host.Restore();
        Assert.Equal(exact ? 1.25 : Math.BitDecrement(1.25), host.Live.CurrentFrame);
        Assert.Equal(held, host.Live.Actors[0].LocalFrame);
        Assert.Empty(host.World.Kicks);
        host.Run(s => s.Advance(s.Current, H, Token));
        Assert.Equal(held, host.Live.Actors[0].LocalFrame);
        Assert.Equal(6, host.Live.SharedPhysicsStepCount);
        // At tick 6 (1.5), the earlier anchor adds 8 * 2^-52, exactly the gap
        // from held to 9. Only this history wraps to the kick at 7.
        if (exact) Assert.Empty(host.World.Kicks);
        else Assert.Equal((6, host.World.Added[0], 6f), Assert.Single(host.World.Kicks));
        Near(exact ? 0 : 3 * H, host.Live.GetBoneWorldMatrices(host.Live.Resident)[0].M41);
    }

    [Fact]
    public void ColdSeekAndReplayedHistoryAtTheSameFrameHaveDifferentSuccessors()
    {
        var (a, b) = Pair(false);
        using var replay = new Playback(a);
        replay.Run(s => s.Join(s.Current, b.Item, b.Motion, Token));
        replay.Run(s => s.SetActorLoop(s.Current, s.Resident, 7, 9, 4, 8, Token));
        replay.Run(s => s.Advance(s.Current, 4 * H, Token));
        replay.Restore();

        using var cold = new SceneAnimationSession([a.Item, b.Item], [a.Motion, b.Motion],
            _ => throw new InvalidOperationException(),
            sharedPhysicsFactory: () => ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.BepuMmd, Vector3.Zero, null),
            sharedWorldGravity: Vector3.Zero, cancellationToken: Token)
            { ContinueAfterMotionEnd = true, EnableSharedActorClocks = true };
        cold.SetActorLoop(a.Item.Id, 7, 9, 4, 8, Token);
        cold.Seek(1, Token);
        Assert.Equal(replay.Live.CurrentFrame, cold.CurrentFrame);
        Assert.Equal(replay.Live.Actors[0].LocalFrame, cold.Actors[0].LocalFrame);
        cold.Advance(H, Token);
        replay.Run(s => s.Advance(s.Current, H, Token));
        // Kicks at 1, 3, 5 give velocities 3, 3, 6, 6, 9. Seek only pays tick 5.
        Near(27 * H, replay.Live.GetBoneWorldMatrices(replay.Live.Resident)[0].M41);
        Near(3 * H, cold.GetBoneWorldMatrices(a.Item.Id)[0].M41);
    }
}
