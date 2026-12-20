// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Formats;
using Yukiori.Physics;
using Xunit;
using static Mda.Integration.Tests.RealtimeRosterTests;

namespace Mda.Integration.Tests;

public sealed class RealtimeRosterMultiActorTests
{
    private const double H = CharacterPhysicsSession.FixedStepSeconds;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MiddleSlotLeavePreservesBackSlotMomentumHalfStepRemainderAndMemberOrder(bool split)
    {
        var a = CreateNeutralBall("a", 0f, group: 2, mask: 0, mass: 1f);
        var b = CreateNeutralBall("b", 240f * (float)H, group: 5, mask: 0, mass: 1f);
        var c = CreateNeutralBall("c", 480f * (float)H, group: 6, mask: 0, mass: 1f);
        var d = CreateNeutralBall("d", 720f * (float)H, group: 7, mask: 0, mass: 1f);
        int verts = a.Model.Vertices.Count;

        var world = new TraceWorld();
        using var host = new RealtimeRosterSession(a, () => world, Vector3.Zero, 0, Token);
        var soloMembers = host.Members;
        Assert.Same(host.Resident, Assert.Single(soloMembers));
        Assert.Null(host.Guest);

        var memberB = host.Join(host.Current, b, Token);
        var pairMembers = host.Members;
        Assert.Equal([host.Resident, memberB], pairMembers);
        Assert.Same(memberB, host.Guest);
        Assert.Single(soloMembers);

        var memberC = host.Join(host.Current, c, Token);
        var trioMembers = host.Members;
        Assert.Equal([host.Resident, memberB, memberC], trioMembers);
        Assert.Equal([a.Id, b.Id, c.Id], host.Actors.Select(s => s.ObjectId));
        Assert.Throws<InvalidOperationException>(() => host.Guest);
        Assert.Equal(2, pairMembers.Count);
        Assert.Equal(verts * 3, host.Frame.Surface.Snapshot.VertexCount);

        // Verify HasActorClocks protects Join/Leave and other actors' clocks when slot index >= 2 holds a clock.
        host.SetActorClock(host.Current, memberC, 0, cancellationToken: Token);
        var clockedRev = host.Current;
        Assert.Throws<InvalidOperationException>(() => host.SetActorClock(clockedRev, host.Resident, 0, cancellationToken: Token));
        Assert.Throws<InvalidOperationException>(() => host.SetActorClock(clockedRev, memberB, 0, cancellationToken: Token));
        Assert.Throws<InvalidOperationException>(() => host.SetActorLoop(clockedRev, memberB, 0, 2, 1, cancellationToken: Token));
        Assert.Throws<InvalidOperationException>(() => host.Leave(clockedRev, memberB, Token));
        Assert.Throws<InvalidOperationException>(() => host.Join(clockedRev, d, Token));
        Assert.True(host.IsCurrent(clockedRev));
        host.ClearActorClock(clockedRev, memberC, Token);

        // Verify SetActorLoop also works on slot index >= 2 and blocks membership edits until cleared.
        host.SetActorLoop(host.Current, memberC, 0, 2, 1, cancellationToken: Token);
        Assert.Throws<InvalidOperationException>(() => host.Leave(host.Current, memberB, Token));
        Assert.Throws<InvalidOperationException>(() => host.Join(host.Current, d, Token));
        host.ClearActorClock(host.Current, memberC, Token);

        // Apply distinct world impulses (m=1): vA=+2, vB=-3, vC=+5.
        host.ApplyImpulse(host.Current, host.Resident, 0, new(2f, 0, 0), Vector3.Zero, Token);
        host.ApplyImpulse(host.Current, memberB, 0, new(-3f, 0, 0), Vector3.Zero, Token);
        host.ApplyImpulse(host.Current, memberC, 0, new(5f, 0, 0), Vector3.Zero, Token);

        // Advance 1.5H: pays tick 1 (participants [A,B,C]) and retains 0.5H remainder.
        host.Advance(host.Current, 1.5 * H, Token);
        Assert.Equal(1, host.SharedPhysicsStepCount);
        Assert.Equal(0.375, host.CurrentFrame);
        int slotA = world.Added[0], slotB = world.Added[1], slotC = world.Added[2];
        Assert.Equal([slotA, slotB, slotC], world.Ticks[0]);
        Near(2 * H, BoneX(host, host.Resident, 0));
        Near(237 * H, BoneX(host, memberB, verts));
        Near(485 * H, BoneX(host, memberC, verts * 2));

        var savedBeforeLeaveB = Capture(host, memberB);
        var savedBeforeLeaveC = Capture(host, memberC);

        // Remove middle slot B; order [A, C] and Guest == C must be restored without stepping.
        host.Leave(host.Current, memberB, Token);
        Assert.Equal([host.Resident, memberC], host.Members);
        Assert.Equal([a.Id, c.Id], host.Actors.Select(s => s.ObjectId));
        Assert.Same(memberC, host.Guest);
        Assert.Equal(3, trioMembers.Count);
        Assert.Equal(1, host.SharedPhysicsStepCount);
        Assert.Equal(0.375, host.CurrentFrame);
        Assert.Equal(verts * 2, host.Frame.Surface.Snapshot.VertexCount);
        Assert.Equal(slotB, Assert.Single(world.Removed));
        Assert.Throws<InvalidOperationException>(() => host.GetBoneWorldMatrices(memberB));
        savedBeforeLeaveB();
        savedBeforeLeaveC();

        // Advance remaining 0.5H (split 0.25H + 0.25H or whole 0.5H): triggers tick 2 with [A, C] only.
        if (split)
        {
            host.Advance(host.Current, 0.25 * H, Token);
            Assert.Equal(1, host.SharedPhysicsStepCount);
            Near(485 * H, BoneX(host, memberC, verts));
            host.Advance(host.Current, 0.25 * H, Token);
        }
        else
        {
            host.Advance(host.Current, 0.5 * H, Token);
        }

        Assert.Equal(2, host.SharedPhysicsStepCount);
        Assert.Equal(0.5, host.CurrentFrame);
        Assert.Equal([slotA, slotC], world.Ticks[1]);
        Near(4 * H, BoneX(host, host.Resident, 0));
        Near(490 * H, BoneX(host, memberC, verts));

        host.Advance(host.Current, H, Token);
        Assert.Equal(3, host.SharedPhysicsStepCount);
        Assert.Equal(0.75, host.CurrentFrame);
        Assert.Equal([slotA, slotC], world.Ticks[2]);
        Near(6 * H, BoneX(host, host.Resident, 0));
        Near(495 * H, BoneX(host, memberC, verts));

        host.Dispose();
        Assert.Equal(world.Added.Order(), world.Removed.Order());
        Assert.Equal(1, world.Disposals);
        savedBeforeLeaveB();
        savedBeforeLeaveC();
    }

    [Fact]
    public void SameIdReentryInMultiActorRosterRejectsOldGenerationAndForeignHandles()
    {
        var a = CreateNeutralBall("a", 0f, group: 2, mask: 0, mass: 1f);
        var b = CreateNeutralBall("b", 240f * (float)H, group: 5, mask: 0, mass: 1f);
        var c = CreateNeutralBall("c", 480f * (float)H, group: 6, mask: 0, mass: 1f);
        int verts = a.Model.Vertices.Count;

        var world = new TraceWorld();
        using var host = new RealtimeRosterSession(a, () => world, Vector3.Zero, 0, Token);
        using var other = new RealtimeRosterSession(a, () => new TraceWorld(), Vector3.Zero, 0, Token);
        var foreignB = other.Join(other.Current, b, Token);

        var bGen1 = host.Join(host.Current, b, Token);
        var memberC = host.Join(host.Current, c, Token);
        var beforeLeaveRev = host.Current;
        host.Leave(beforeLeaveRev, guest: bGen1, cancellationToken: Token);

        // Rejoin same ObjectId B at a new position: appends after C, creating a distinct Member generation.
        float b2Start = 300f * (float)H;
        var bGen2 = host.Join(host.Current, b with { Position = new(b2Start, 0, 0) }, Token);
        Assert.NotSame(bGen1, bGen2);
        Assert.Equal(bGen1.ObjectId, bGen2.ObjectId);
        Assert.Equal([host.Resident, memberC, bGen2], host.Members);
        Assert.Equal([a.Id, c.Id, b.Id], host.Actors.Select(s => s.ObjectId));
        Assert.Throws<InvalidOperationException>(() => host.Guest);

        var liveRev = host.Current;
        var liveFrame = host.Frame;
        Assert.False(host.IsCurrent(beforeLeaveRev));

        // Reject stale generation, foreign-world member, resident leave, stale revision, and pre-cancelled edits.
        Assert.Throws<InvalidOperationException>(() => host.Leave(liveRev, bGen1, Token));
        Assert.Throws<InvalidOperationException>(() => host.Leave(liveRev, foreignB, Token));
        Assert.Throws<InvalidOperationException>(() => host.Leave(liveRev, host.Resident, Token));
        Assert.Throws<InvalidOperationException>(() => host.ApplyImpulse(liveRev, bGen1, 0, new(4f, 0, 0), Vector3.Zero, Token));
        Assert.Throws<InvalidOperationException>(() => host.ApplyImpulse(liveRev, foreignB, 0, new(4f, 0, 0), Vector3.Zero, Token));
        Assert.Throws<InvalidOperationException>(() => host.ApplyImpulse(beforeLeaveRev, bGen2, 0, new(4f, 0, 0), Vector3.Zero, Token));
        Assert.Throws<InvalidOperationException>(() => host.ApplyImpulse(other.Current, bGen2, 0, new(4f, 0, 0), Vector3.Zero, Token));
        Assert.Throws<InvalidOperationException>(() => host.SetActorClock(liveRev, bGen1, 0, cancellationToken: Token));
        Assert.Throws<InvalidOperationException>(() => host.SetActorClock(liveRev, foreignB, 0, cancellationToken: Token));
        Assert.Throws<InvalidOperationException>(() => host.SetActorLoop(liveRev, bGen1, 0, 2, 1, cancellationToken: Token));
        Assert.Throws<InvalidOperationException>(() => host.ClearActorClock(liveRev, bGen1, Token));
        Assert.Throws<InvalidOperationException>(() => host.ClearActorClock(liveRev, foreignB, Token));
        Assert.Throws<InvalidOperationException>(() => host.ClearActorClock(liveRev, null!, Token));
        Assert.Throws<InvalidOperationException>(() => host.GetBoneWorldMatrices(bGen1));
        Assert.Throws<InvalidOperationException>(() => host.GetBoneWorldMatrices(foreignB));
        Assert.Throws<OperationCanceledException>(() => host.Leave(liveRev, bGen2, new(true)));
        Assert.Same(liveFrame, host.Frame);
        Assert.True(host.IsCurrent(liveRev));
        Assert.Empty(world.Kicks);

        // An active clock on the live second generation cannot be cleared by stale, foreign, or null handles.
        host.SetActorClock(liveRev, bGen2, 0, cancellationToken: Token);
        var clockedRev = host.Current;
        Assert.Throws<InvalidOperationException>(() => host.ClearActorClock(clockedRev, bGen1, Token));
        Assert.Throws<InvalidOperationException>(() => host.ClearActorClock(clockedRev, foreignB, Token));
        Assert.Throws<InvalidOperationException>(() => host.ClearActorClock(clockedRev, null!, Token));
        Assert.Throws<InvalidOperationException>(() => host.Leave(clockedRev, memberC, Token));
        Assert.True(host.IsCurrent(clockedRev));
        host.ClearActorClock(clockedRev, bGen2, Token);

        // Live second-generation handle accepts impulse and advances in the next tick.
        var impulseRev = host.Current;
        host.ApplyImpulse(impulseRev, bGen2, 0, new(4f, 0, 0), Vector3.Zero, Token);
        Assert.False(host.IsCurrent(impulseRev));
        Assert.Throws<InvalidOperationException>(() => host.ApplyImpulse(impulseRev, bGen2, 0, new(4f, 0, 0), Vector3.Zero, Token));

        host.Advance(host.Current, H, Token);
        int slotA = world.Added[0], slotB1 = world.Added[1], slotC = world.Added[2], slotB2 = world.Added[3];
        Assert.NotEqual(slotB1, slotB2);
        Assert.Equal([slotA, slotC, slotB2], Assert.Single(world.Ticks));
        Assert.Equal([(1, slotB2, 4f)], world.Kicks);
        Near(304 * H, BoneX(host, bGen2, verts * 2));

        host.Dispose();
        Assert.Equal(world.Added.Order(), world.Removed.Order());
        Assert.Equal(1, world.Disposals);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ThreeBodyElasticCollisionTransfersMomentumAndMatchesParallelAndSerialExecution(bool collide)
    {
        using var serialCts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var parallel = RunThreeBodyCradle(collide, CancellationToken.None);
        var serial = RunThreeBodyCradle(collide, serialCts.Token);

        Assert.Equal(parallel.Steps, serial.Steps);
        Assert.Equal(parallel.CurrentFrame, serial.CurrentFrame);
        Assert.Equal(parallel.Kicks, serial.Kicks);
        Assert.Equal(parallel.Ticks.Length, serial.Ticks.Length);
        for (int i = 0; i < parallel.Ticks.Length; i++)
            Assert.Equal(parallel.Ticks[i], serial.Ticks[i]);
        Assert.Equal(parallel.Vertices, serial.Vertices);
        Assert.Equal(parallel.Positions, serial.Positions);
        Assert.Equal(parallel.BonesA, serial.BonesA);
        Assert.Equal(parallel.BonesB, serial.BonesB);
        Assert.Equal(parallel.BonesC, serial.BonesC);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RebuildAfterReentryPreservesTheFirstContactWhenStepFailsBeforePublication(bool collide)
    {
        const byte groupB = 5, groupC = 6;
        var a = CreateNeutralBall("a", -4, 2, 0, 1);
        var b = CreateNeutralBall("b", 0, groupB, collide ? (ushort)(1 << groupC) : (ushort)0, 1);
        var c = CreateNeutralBall("c", .5f, groupC, 1 << groupB, 1);
        int stride = a.Model.Vertices.Count;
        var history = new List<Action<RealtimeRosterSession>>();
        var failed = new TraceWorld();
        using var live = new RealtimeRosterSession(a, () => failed, Vector3.Zero, cancellationToken: Token);

        void Record(Action<RealtimeRosterSession> command)
        {
            command(live);
            history.Add(command);
        }

        RunReentryPrefix(live, b, c, Record);
        CheckPose(live, 0);
        var frame = live.Frame;
        var vertices = frame.Surface.Snapshot.Vertices.ToArray();
        var actors = live.Actors;
        var members = live.Members;
        var revision = live.Current;
        var error = new IOException("After the first reentry step");
        failed.AfterStep = () =>
        {
            // The solver has already moved the balls. The last published pose cannot prove rollback.
            float xA = failed.GetBodyWorldTransform(failed.Added[0]).M41;
            float xC = failed.GetBodyWorldTransform(failed.Added[2]).M41;
            float xB = failed.GetBodyWorldTransform(failed.Added[3]).M41;
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"Step {failed.Ticks.Count}, slots [{string.Join(",", failed.Ticks[^1])}], X*64 [{xA * 64},{xC * 64},{xB * 64}]");
            Near(-255d / 64, xA);
            Near((collide ? 32 : 30) / 64d, xC);
            Near((collide ? -2 : 0) / 64d, xB);
            throw error;
        };
        Assert.Same(error, Assert.Throws<IOException>(() => Record(FinishTick)));
        Assert.Equal(10, history.Count);
        Assert.True(live.IsFaulted);
        Assert.Same(error, live.FaultCause);
        Assert.False(live.IsCurrent(revision));
        Assert.Same(error, Assert.Throws<InvalidOperationException>(() => FinishTick(live)).InnerException);
        Assert.Same(revision, live.Current);
        Assert.Same(frame, live.Frame);
        Assert.Same(actors, live.Actors);
        Assert.Same(members, live.Members);
        Assert.Equal(vertices, frame.Surface.Snapshot.Vertices.ToArray());
        Assert.Equal(.125, live.CurrentFrame);
        Assert.Equal(1, live.SharedPhysicsStepCount);
        CloseReentryWorld(live, failed, 2);

        var fresh = new TraceWorld();
        using var rebuilt = new RealtimeRosterSession(a, () => fresh, Vector3.Zero, cancellationToken: Token);
        foreach (var command in history) command(rebuilt);
        var current = rebuilt.Current;
        Assert.NotSame(members[2], rebuilt.Members[2]);
        Assert.Throws<InvalidOperationException>(() => rebuilt.ApplyImpulse(current, members[2], 0, Vector3.UnitX, default, Token));
        Assert.Throws<InvalidOperationException>(() => rebuilt.Advance(revision, H, Token));
        Assert.True(rebuilt.IsCurrent(current));

        var uninterrupted = new TraceWorld();
        using var control = new RealtimeRosterSession(a, () => uninterrupted, Vector3.Zero, cancellationToken: Token);
        RunReentryPrefix(control, b, c, command => command(control));
        Compare(0);
        FinishTick(control);
        FinishTick(rebuilt);
        Compare(1);
        control.Advance(control.Current, H, Token);
        rebuilt.Advance(rebuilt.Current, H, Token);
        Compare(2);
        CloseReentryWorld(control, uninterrupted, 3);
        CloseReentryWorld(rebuilt, fresh, 3);
        Assert.Equal(vertices, frame.Surface.Snapshot.Vertices.ToArray());

        // With contact masked, a missing or repeated kick first changes C's position at the next tick.
        if (!collide)
        {
            foreach (int kicks in new[] { 0, 2 })
            {
                using var other = new RealtimeRosterSession(a, () => new TraceWorld(), Vector3.Zero, cancellationToken: Token);
                RunReentryPrefix(other, b, c, command => command(other), kicks);
                Assert.Equal(vertices, other.Frame.Surface.Snapshot.Vertices.ToArray());
                FinishTick(other);
                Near((kicks == 0 ? 32 : 28) / 64d, BoneX(other, other.Members[1], stride));
            }
        }

        static void FinishTick(RealtimeRosterSession s) => s.Advance(s.Current, H / 2, Token);

        void Compare(int ticks)
        {
            CheckPose(control, ticks);
            CheckPose(rebuilt, ticks);
            Assert.Equal(control.Frame.Surface.Snapshot.Vertices.ToArray(), rebuilt.Frame.Surface.Snapshot.Vertices.ToArray());
        }

        void CheckPose(RealtimeRosterSession s, int ticks)
        {
            Assert.Equal([a.Id, c.Id, b.Id], s.Members.Select(m => m.ObjectId));
            Assert.Equal([a.Id, c.Id, b.Id], s.Actors.Select(actor => actor.ObjectId));
            Assert.Equal(1 + ticks, s.SharedPhysicsStepCount);
            Assert.Equal(ticks == 0 ? .125 : ticks * .25, s.CurrentFrame);
            Assert.Equal([s.CurrentFrame, s.CurrentFrame, 1.5], s.Actors.Select(actor => actor.LocalFrame));
            // Unit masses: A travels 1/64 per tick. C transfers its -2/64 to the paused new B on contact.
            Near((-256 + ticks) / 64d, BoneX(s, s.Resident, 0));
            Near((collide ? 32 : 32 - 2 * ticks) / 64d, BoneX(s, s.Members[1], stride));
            Near((collide ? -2 * ticks : 0) / 64d, BoneX(s, s.Members[2], 2 * stride));
        }
    }

    private static void RunReentryPrefix(RealtimeRosterSession host, RealtimeRosterActor b,
        RealtimeRosterActor c, Action<Action<RealtimeRosterSession>> run, int kicks = 1)
    {
        run(s => s.Join(s.Current, b, Token));
        run(s => s.Join(s.Current, c, Token));
        run(s => s.StabilizePhysicsAtCurrentFrame(s.Current, 1, Token));
        run(s => s.Advance(s.Current, H / 2, Token));
        var retired = host.Members[1];
        run(s => s.ApplyImpulse(s.Current, s.Members[1], 0, new(7.5f, 0, 0), default, Token));
        run(s => s.Leave(s.Current, s.Members[1], Token));
        run(s => s.Join(s.Current, b, Token));
        Assert.NotSame(retired, host.Members[2]);
        var joined = host.Current;
        Assert.Throws<InvalidOperationException>(() => host.ApplyImpulse(joined, retired, 0, Vector3.UnitX, default, Token));
        Assert.True(host.IsCurrent(joined));
        run(s => s.SetActorClock(s.Current, s.Members[2], 0, 1.5, Token));
        var paused = host.Current;
        Assert.Throws<InvalidOperationException>(() => host.Leave(paused, host.Members[2], Token));
        Assert.True(host.IsCurrent(paused));
        run(s => s.ApplyImpulse(s.Current, s.Resident, 0, new(1.875f, 0, 0), default, Token));
        for (int i = 0; i < kicks; i++)
            run(s => s.ApplyImpulse(s.Current, s.Members[1], 0, new(-3.75f, 0, 0), default, Token));
    }

    private static void CloseReentryWorld(RealtimeRosterSession host, TraceWorld world, int steps)
    {
        host.Dispose();
        Assert.Equal(4, world.Added.Count);
        int slotA = world.Added[0], retired = world.Added[1], slotC = world.Added[2], freshB = world.Added[3];
        Assert.Equal([(2, retired, 7.5f), (2, slotA, 1.875f), (2, slotC, -3.75f)], world.Kicks);
        Assert.Equal(steps, world.Ticks.Count);
        Assert.Equal([slotA, retired, slotC], world.Ticks[0]);
        Assert.All(world.Ticks.Skip(1), tick => Assert.Equal([slotA, slotC, freshB], tick));
        Assert.Equal(world.Added.Order(), world.Removed.Order());
        Assert.Equal(1, world.Disposals);
    }

    [Fact]
    public void MultiActorJoinAndMiddleLeaveFaultsPreserveLastPublicationAndAllowCleanReplayRecovery()
    {
        var a = CreateNeutralBall("a", 0f, group: 2, mask: 0, mass: 1f);
        var b = CreateNeutralBall("b", 240f * (float)H, group: 5, mask: 0, mass: 1f);
        var c = CreateNeutralBall("c", 480f * (float)H, group: 6, mask: 0, mass: 1f);

        // 1) Fault while adding 3rd actor C locks session, keeps [A, B], and disposes once.
        var joinFaultWorld = new TraceWorld();
        using (var host = new RealtimeRosterSession(a, () => joinFaultWorld, Vector3.Zero, 0, Token))
        {
            var memberB = host.Join(host.Current, b, Token);
            var heldFrame = host.Frame;
            var heldActors = host.Actors;
            var heldMembers = host.Members;
            var rev = host.Current;
            var failure = new InvalidOperationException("3rd actor AddBody fault");
            joinFaultWorld.Failure = failure;

            var caught = Assert.Throws<InvalidOperationException>(() => host.Join(rev, c, Token));
            Assert.Same(failure, caught);
            Assert.Same(failure, host.FaultCause);
            Assert.True(host.IsFaulted);
            Assert.False(host.IsCurrent(rev));
            Assert.Same(heldFrame, host.Frame);
            Assert.Same(heldActors, host.Actors);
            Assert.Same(heldMembers, host.Members);
            Assert.Same(memberB, host.Guest);
            Assert.Throws<InvalidOperationException>(() => host.Advance(host.Current, H, Token));
            Assert.Empty(joinFaultWorld.Ticks);
        }
        Assert.Equal(1, joinFaultWorld.Disposals);

        // 2) Fault while removing middle actor B locks session, keeps [A, B, C], reports cleanup failure, and disposes once.
        var leaveFaultWorld = new TraceWorld();
        var leaveFailure = new InvalidOperationException("middle actor RemoveBody fault");
        RealtimeRosterSession? faultedLeaveHost = null;
        try
        {
            faultedLeaveHost = new RealtimeRosterSession(a, () => leaveFaultWorld, Vector3.Zero, 0, Token);
            var memberB = faultedLeaveHost.Join(faultedLeaveHost.Current, b, Token);
            var memberC = faultedLeaveHost.Join(faultedLeaveHost.Current, c, Token);
            faultedLeaveHost.ApplyImpulse(faultedLeaveHost.Current, memberC, 0, new(5f, 0, 0), Vector3.Zero, Token);
            faultedLeaveHost.Advance(faultedLeaveHost.Current, H, Token);

            var heldFrame = faultedLeaveHost.Frame;
            var heldActors = faultedLeaveHost.Actors;
            var heldMembers = faultedLeaveHost.Members;
            var rev = faultedLeaveHost.Current;
            leaveFaultWorld.Failure = leaveFailure;

            var caught = Assert.Throws<InvalidOperationException>(() => faultedLeaveHost.Leave(rev, memberB, Token));
            Assert.Same(leaveFailure, caught);
            Assert.Same(leaveFailure, faultedLeaveHost.FaultCause);
            Assert.True(faultedLeaveHost.IsFaulted);
            Assert.False(faultedLeaveHost.IsCurrent(rev));
            Assert.Same(heldFrame, faultedLeaveHost.Frame);
            Assert.Same(heldActors, faultedLeaveHost.Actors);
            Assert.Same(heldMembers, faultedLeaveHost.Members);
            Assert.Equal([faultedLeaveHost.Resident, memberB, memberC], faultedLeaveHost.Members);
            Assert.Throws<InvalidOperationException>(() => faultedLeaveHost.Advance(faultedLeaveHost.Current, H, Token));
            faultedLeaveHost.Dispose();
            Assert.Equal(1, leaveFaultWorld.Disposals);
            Assert.Same(leaveFailure, Assert.Single(faultedLeaveHost.WorldCleanupFailures));
        }
        finally
        {
            faultedLeaveHost?.Dispose();
        }

        // 3) Clean replay recovery of accepted commands + middle leave matches an uninterrupted session and symmetrically releases all slots.
        var recoveredWorld = new TraceWorld();
        var controlWorld = new TraceWorld();
        using var recovered = new RealtimeRosterSession(a, () => recoveredWorld, Vector3.Zero, 0, Token);
        using var control = new RealtimeRosterSession(a, () => controlWorld, Vector3.Zero, 0, Token);
        foreach (var session in new[] { recovered, control })
        {
            var mB = session.Join(session.Current, b, Token);
            var mC = session.Join(session.Current, c, Token);
            session.ApplyImpulse(session.Current, mC, 0, new(5f, 0, 0), Vector3.Zero, Token);
            session.Advance(session.Current, H, Token);
            session.Leave(session.Current, mB, Token);
            session.Advance(session.Current, H, Token);
        }

        Assert.Equal(control.CurrentFrame, recovered.CurrentFrame);
        Assert.Equal(control.SharedPhysicsStepCount, recovered.SharedPhysicsStepCount);
        Near(490 * H, recovered.GetBoneWorldMatrices(recovered.Guest!)[0].M41);
        Assert.Equal(control.Frame.Surface.Snapshot.Vertices.ToArray(), recovered.Frame.Surface.Snapshot.Vertices.ToArray());

        recovered.Dispose();
        control.Dispose();
        Assert.Equal(recoveredWorld.Added.Order(), recoveredWorld.Removed.Order());
        Assert.Equal(1, recoveredWorld.Disposals);
        Assert.Equal(controlWorld.Added.Order(), controlWorld.Removed.Order());
        Assert.Equal(1, controlWorld.Disposals);
    }

    [Fact]
    public void PairedClockRemainsTwoActorOnlyWhileSingleSharedClockSupportsThreeActors()
    {
        var a = CreateNeutralBall("a", 0f, group: 2, mask: 0, mass: 1f);
        var b = CreateNeutralBall("b", 240f * (float)H, group: 5, mask: 0, mass: 1f);
        var c = CreateNeutralBall("c", 480f * (float)H, group: 6, mask: 0, mass: 1f);
        var (aObj, aMotion) = ToEditable(a);
        var (bObj, bMotion) = ToEditable(b);
        var (cObj, cMotion) = ToEditable(c);

        var world = new TraceWorld();
        using var scene = new SceneAnimationSession(
            [aObj, bObj, cObj],
            [aMotion, bMotion, cMotion],
            _ => throw new InvalidOperationException("Unexpected independent physics allocation."),
            cancellationToken: Token,
            initialFrame: 0,
            sharedPhysicsFactory: () => world,
            sharedWorldGravity: Vector3.Zero)
        {
            ContinueAfterMotionEnd = true,
            EnableSharedActorClocks = true
        };

        scene.SetActorClock(cObj.Id, 0, 1.5, Token);
        Assert.Equal(1.5, scene.Actors[2].LocalFrame);
        Assert.Throws<InvalidOperationException>(() => scene.SetActorClock(aObj.Id, 0, 1, Token));
        Assert.Throws<InvalidOperationException>(() => scene.SetActorClock(bObj.Id, 0, 1, Token));
        Assert.Throws<InvalidOperationException>(() => scene.SetPairedActorClock(aObj.Id, 2, cancellationToken: Token));
        Assert.Throws<InvalidOperationException>(() => scene.SetPairedActorClock(bObj.Id, 2, cancellationToken: Token));
        Assert.Throws<InvalidOperationException>(() => scene.ClearMotion(aObj.Id));
        scene.ClearActorClock(cObj.Id, Token);
        Assert.Equal(0, scene.Actors[2].LocalFrame);

        scene.Dispose();
        Assert.Equal(world.Added.Order(), world.Removed.Order());
        Assert.Equal(1, world.Disposals);
    }

    [Fact]
    public void SharedReplaySessionRejectsThreeRigidActorsAndRetiresBackendCleanly()
    {
        var a = CreateNeutralBall("a", 0f, group: 2, mask: 0, mass: 1f);
        var b = CreateNeutralBall("b", 240f * (float)H, group: 5, mask: 0, mass: 1f);
        var c = CreateNeutralBall("c", 480f * (float)H, group: 6, mask: 0, mass: 1f);
        var (aObj, aMotion) = ToEditable(a);
        var (bObj, bMotion) = ToEditable(b);
        var (cObj, cMotion) = ToEditable(c);

        // Editable-compatibility overload checks the pair size after world creation.
        var editableWorld = new TraceWorld();
        Assert.Throws<InvalidOperationException>(() => new SharedReplaySession(
            [aObj, bObj, cObj],
            [aMotion, bMotion, cMotion],
            () => editableWorld,
            Vector3.Zero,
            0,
            Token));
        Assert.Equal(3, editableWorld.Added.Count);
        Assert.Equal(editableWorld.Added.Order(), editableWorld.Removed.Order());
        Assert.Equal(1, editableWorld.Disposals);

        // Runtime-neutral collection overload rejects >2 actors before allocating a backend.
        int neutralFactoryCalls = 0;
        Assert.Throws<ArgumentException>(() => new SharedReplaySession(
            [a, b, c],
            () =>
            {
                neutralFactoryCalls++;
                return new TraceWorld();
            },
            Vector3.Zero,
            0,
            Token));
        Assert.Equal(0, neutralFactoryCalls);
    }

    [Fact]
    public void FourActorMiddleSlotLeavePreservesThreeActorOrderGuestAmbiguityAndMomentum()
    {
        var a = CreateNeutralBall("a", 0f, group: 2, mask: 0, mass: 1f);
        var b = CreateNeutralBall("b", 240f * (float)H, group: 5, mask: 0, mass: 1f);
        var c = CreateNeutralBall("c", 480f * (float)H, group: 6, mask: 0, mass: 1f);
        var d = CreateNeutralBall("d", 720f * (float)H, group: 7, mask: 0, mass: 1f);
        int verts = a.Model.Vertices.Count;

        var world = new TraceWorld();
        using var host = new RealtimeRosterSession(a, () => world, Vector3.Zero, 0, Token);
        var memberB = host.Join(host.Current, b, Token);
        var memberC = host.Join(host.Current, c, Token);
        var memberD = host.Join(host.Current, d, Token);
        var quadMembers = host.Members;
        Assert.Equal([host.Resident, memberB, memberC, memberD], quadMembers);
        Assert.Equal([a.Id, b.Id, c.Id, d.Id], host.Actors.Select(s => s.ObjectId));
        Assert.Throws<InvalidOperationException>(() => host.Guest);

        // Apply distinct world impulses (m=1): vA=+1, vB=-2, vC=+3, vD=+4.
        host.ApplyImpulse(host.Current, host.Resident, 0, new(1f, 0, 0), Vector3.Zero, Token);
        host.ApplyImpulse(host.Current, memberB, 0, new(-2f, 0, 0), Vector3.Zero, Token);
        host.ApplyImpulse(host.Current, memberC, 0, new(3f, 0, 0), Vector3.Zero, Token);
        host.ApplyImpulse(host.Current, memberD, 0, new(4f, 0, 0), Vector3.Zero, Token);

        // Advance 1.5H: pays tick 1 ([A,B,C,D]) and retains 0.5H remainder.
        host.Advance(host.Current, 1.5 * H, Token);
        Assert.Equal(1, host.SharedPhysicsStepCount);
        Assert.Equal(0.375, host.CurrentFrame);
        int slotA = world.Added[0], slotB = world.Added[1], slotC = world.Added[2], slotD = world.Added[3];
        Assert.Equal([slotA, slotB, slotC, slotD], world.Ticks[0]);
        Near(1 * H, BoneX(host, host.Resident, 0));
        Near(238 * H, BoneX(host, memberB, verts));
        Near(483 * H, BoneX(host, memberC, verts * 2));
        Near(724 * H, BoneX(host, memberD, verts * 3));

        // Middle-slot leave of B leaves 3 active members [A, C, D]; Guest must remain ambiguous.
        host.Leave(host.Current, memberB, Token);
        Assert.Equal([host.Resident, memberC, memberD], host.Members);
        Assert.Equal([a.Id, c.Id, d.Id], host.Actors.Select(s => s.ObjectId));
        Assert.Throws<InvalidOperationException>(() => host.Guest);
        Assert.Equal(4, quadMembers.Count);
        Assert.Equal(1, host.SharedPhysicsStepCount);
        Assert.Equal(0.375, host.CurrentFrame);
        Assert.Equal(verts * 3, host.Frame.Surface.Snapshot.VertexCount);
        Assert.Equal([slotB], world.Removed);
        Assert.Throws<InvalidOperationException>(() => host.GetBoneWorldMatrices(memberB));

        // Advance remaining 0.5H: triggers tick 2 with [A, C, D] and preserves C/D momentum.
        host.Advance(host.Current, 0.5 * H, Token);
        Assert.Equal(2, host.SharedPhysicsStepCount);
        Assert.Equal(0.5, host.CurrentFrame);
        Assert.Equal([slotA, slotC, slotD], world.Ticks[1]);
        Near(2 * H, BoneX(host, host.Resident, 0));
        Near(486 * H, BoneX(host, memberC, verts));
        Near(728 * H, BoneX(host, memberD, verts * 2));

        // Removing middle slot C collapses to [A, D], restoring Guest == D without stepping.
        host.Leave(host.Current, memberC, Token);
        Assert.Equal([host.Resident, memberD], host.Members);
        Assert.Equal([a.Id, d.Id], host.Actors.Select(s => s.ObjectId));
        Assert.Same(memberD, host.Guest);
        Assert.Equal([slotB, slotC], world.Removed);

        host.Advance(host.Current, H, Token);
        Assert.Equal(3, host.SharedPhysicsStepCount);
        Assert.Equal(0.75, host.CurrentFrame);
        Assert.Equal([slotA, slotD], world.Ticks[2]);
        Near(3 * H, BoneX(host, host.Resident, 0));
        Near(732 * H, BoneX(host, memberD, verts));

        host.Dispose();
        Assert.Equal(world.Added.Order(), world.Removed.Order());
        Assert.Equal(1, world.Disposals);
    }

    private sealed record ThreeBodySummary(
        long Steps,
        double CurrentFrame,
        (int Step, int Slot, float X)[] Kicks,
        int[][] Ticks,
        Yukiori.Core.SceneVertex[] Vertices,
        (float Ax, float Bx, float Cx)[] Positions,
        Matrix4x4[] BonesA,
        Matrix4x4[] BonesB,
        Matrix4x4[] BonesC);

    private static ThreeBodySummary RunThreeBodyCradle(bool collide, CancellationToken token)
    {
        const byte groupA = 2, groupB = 5, groupC = 6;
        ushort maskA = collide ? (ushort)((1 << groupB) | (1 << groupC)) : (ushort)0;
        ushort maskB = collide ? (ushort)((1 << groupA) | (1 << groupC)) : (ushort)0;
        ushort maskC = collide ? (ushort)((1 << groupA) | (1 << groupB)) : (ushort)0;

        // Equal mass (m=1), radius R=0.25 (8/32), contact distance 2R=0.5 (16/32).
        // With J=+3.75 (v=3.75), each tick moves 3.75*H = 1/32 = 0.03125 (exact dyadic).
        // Initial positions: A=0, B=19/32=0.59375 (gap 3/32), C=38/32=1.1875 (gap 3/32).
        const double step = 1d / 32;
        var a = CreateNeutralBall("a", 0f, groupA, maskA, mass: 1f);
        var b = CreateNeutralBall("b", 0.59375f, groupB, maskB, mass: 1f);
        var c = CreateNeutralBall("c", 1.1875f, groupC, maskC, mass: 1f);
        int verts = a.Model.Vertices.Count;

        var world = new TraceWorld();
        using var host = new RealtimeRosterSession(a, () => world, Vector3.Zero, 0, token);
        var memberB = host.Join(host.Current, b, token);
        var memberC = host.Join(host.Current, c, token);

        // Kick A with J=+3.75 (vA=+3.75, +1/32 per tick). Analytical elastic cradle positions (in 1/32 units):
        // k=1..3: A closes the 3/32 gap to B (1, 2, 3); B=19, C=38.
        // k=4: elastic (1,1) hit exchanges (3.75,0) -> (0,3.75): A=3, B=20, C=38.
        // k=5..6: B closes the 3/32 gap to C (21, 22); A=3, C=38.
        // k=7: elastic (1,1) hit exchanges (3.75,0) -> (0,3.75): A=3, B=22, C=39.
        // k=8: C continues at v=+3.75: A=3, B=22, C=40.
        host.ApplyImpulse(host.Current, host.Resident, 0, new(3.75f, 0, 0), Vector3.Zero, token);

        (int A, int B, int C)[] expected = collide
            ? [
                (1, 19, 38), (2, 19, 38), (3, 19, 38), (3, 20, 38),
                (3, 21, 38), (3, 22, 38), (3, 22, 39), (3, 22, 40)
            ]
            : [
                (1, 19, 38), (2, 19, 38), (3, 19, 38), (4, 19, 38),
                (5, 19, 38), (6, 19, 38), (7, 19, 38), (8, 19, 38)
            ];

        var recorded = new (float Ax, float Bx, float Cx)[expected.Length];
        for (int k = 1; k <= expected.Length; k++)
        {
            host.Advance(host.Current, H, token);
            Assert.Equal(k, host.SharedPhysicsStepCount);
            float ax = BoneX(host, host.Resident, 0);
            float bx = BoneX(host, memberB, verts);
            float cx = BoneX(host, memberC, verts * 2);
            recorded[k - 1] = (ax, bx, cx);

            Near(expected[k - 1].A * step, ax);
            Near(expected[k - 1].B * step, bx);
            Near(expected[k - 1].C * step, cx);
            // Total center-of-mass / momentum invariant: sum(x_i) == (57 + k) / 32.
            Near((57 + k) * step, ax + bx + cx);
        }

        if (collide)
            Assert.True(recorded[^1].Cx > 1.1875f);

        int slotA = world.Added[0], slotB = world.Added[1], slotC = world.Added[2];
        Assert.Equal(expected.Length, world.Ticks.Count);
        Assert.All(world.Ticks, tick => Assert.Equal([slotA, slotB, slotC], tick));

        var summary = new ThreeBodySummary(
            host.SharedPhysicsStepCount,
            host.CurrentFrame,
            world.Kicks.ToArray(),
            world.Ticks.ToArray(),
            host.Frame.Surface.Snapshot.Vertices.ToArray(),
            recorded,
            host.GetBoneWorldMatrices(host.Resident).ToArray(),
            host.GetBoneWorldMatrices(memberB).ToArray(),
            host.GetBoneWorldMatrices(memberC).ToArray());

        host.Dispose();
        Assert.Equal(world.Added.Order(), world.Removed.Order());
        Assert.Equal(1, world.Disposals);
        return summary;
    }

    private static float BoneX(RealtimeRosterSession host, RealtimeRosterSession.Member member, int vertexIndex)
    {
        float x = host.GetBoneWorldMatrices(member)[0].M41;
        Assert.Equal(x, host.Frame.Surface.Snapshot.GetVertex(vertexIndex).Position.X);
        return x;
    }

    private static RealtimeRosterActor CreateNeutralBall(string name, float x, byte group, ushort mask, float mass)
    {
        var source = BepuWorkflowFixture.Model();
        var model = new PmxModel
        {
            Header = source.Header, Name = name, EnglishName = "", Comment = "", EnglishComment = "",
            Faces = source.Faces, Materials = source.Materials, Textures = [], DisplayFrames = [], SoftBodies = [], Joints = [],
            Bones = [source.Bones[0]], Vertices = source.Vertices,
            Morphs = [],
            RigidBodies =
            [
                new()
                {
                    Name = name, EnglishName = "", BoneIndex = 0, Group = group, CollisionGroup = mask,
                    Shape = PmxRigidBodyShape.Sphere, ShapeSize = new(0.25f), Translation = default, Rotation = default,
                    Mass = mass, TranslationDamping = 0, RotationDamping = 0, Repulsion = 1, Friction = 0,
                    Operation = PmxRigidBodyOperation.Dynamic
                }
            ]
        };
        var motion = new VmdMotion
        {
            BoneKeyframes = [new() { BoneName = "root", Frame = 30 }]
        };
        return new RealtimeRosterActor(Guid.NewGuid(), model, motion, position: new(x, 0, 0), name: name);
    }

    private static (EditableSceneObject Item, SceneActorMotion Motion) ToEditable(RealtimeRosterActor actor)
    {
        var item = new SceneCompositionEditor().Add(actor.Name, actor.Name + ".pmx", ModelRole.Character,
            RealtimeMotionBoundaryTests.Rest(actor.Model)) with { Position = actor.Position };
        return (item, new(item.Id, actor.Model, actor.Motion));
    }
}
