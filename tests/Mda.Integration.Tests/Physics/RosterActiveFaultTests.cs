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
using Member = Yukiori.Application.RealtimeRosterSession.Member;

namespace Mda.Integration.Tests;

public sealed class RosterActiveFaultTests
{
    private const double H = CharacterPhysicsSession.FixedStepSeconds;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void RebuildCompletedRosterHistoryWhenGuestReadFailsAfterTheSecondReentryTick()
    {
        var (a, b) = Pair(collide: false);
        var failed = new ReadFault();
        using var live = new RealtimeRosterSession(a.Item, a.Motion, () => failed, Vector3.Zero, cancellationToken: Token);
        var history = new List<Action<RealtimeRosterSession>>();
        void Run(Action<RealtimeRosterSession> command)
        {
            command(live);
            history.Add(command);
        }

        Prefix(a, b, live, Run);
        CheckPrefix(live, failed.Trace, a, b);
        var guest = live.Guest!;
        var source = live.Current;
        var held = live.Frame;
        var actors = live.Actors;
        var saved = Capture(live, guest);
        var resident = Capture(live, live.Resident);
        var error = new InvalidOperationException("guest read after step");
        failed.Arm(error);
        Assert.Same(error, Assert.Throws<InvalidOperationException>(() => Run(ThreeTicks)));
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Fault at scene {live.CurrentFrame:R}, completed calls {history.Count}, steps " +
            $"{failed.Trace.Ticks.Count}/{failed.Returned}/{live.SharedPhysicsStepCount}, " +
            $"added [{string.Join(",", failed.Trace.Added)}], read {failed.ReadSlot} X={failed.ReadX:R}");
        Assert.Equal(11, history.Count);
        Assert.True(live.IsFaulted);
        Assert.Same(error, live.FaultCause);
        Assert.Same(source, live.Current);
        Assert.False(live.IsCurrent(source));
        Assert.Same(guest, live.Guest);
        Assert.Same(held, live.Frame);
        Assert.Same(actors, live.Actors);
        Assert.Equal(.625, live.CurrentFrame);
        Assert.Equal(5.5, actors.Single(x => x.ObjectId == guest.ObjectId).LocalFrame);
        saved();
        resident();

        Assert.Same(error, Assert.Throws<InvalidOperationException>(() => live.GetBoneWorldMatrices(guest)).InnerException);
        Assert.Same(error, Assert.Throws<InvalidOperationException>(() => live.Advance(source, H, Token)).InnerException);
        Assert.Same(error, live.FaultCause);
        Assert.Same(held, live.Frame);
        Assert.Same(actors, live.Actors);
        Assert.Same(source, live.Current);
        Assert.Equal(5, live.SharedPhysicsStepCount);
        Assert.Equal(5, failed.Returned);
        CheckTicks(failed.Trace, 5);
        Assert.Equal(failed.Trace.Added[2], failed.ReadSlot);
        Near(65 * H, failed.ReadX);
        Close(live, failed.Trace);
        Assert.Throws<ObjectDisposedException>(() => live.Frame);
        Assert.Throws<ObjectDisposedException>(() => live.Actors);
        saved();
        resident();

        // A faulted owner cannot authorize a replacement. Start a new owner and
        // resolve every command against that world's current revision and members.
        var rebuilt = new TraceWorld();
        using var restored = Open(a, rebuilt);
        foreach (var command in history) command(restored);
        CheckPrefix(restored, rebuilt, a, b);
        var revision = restored.Current;
        var replacement = restored.Guest!;
        Assert.NotSame(live.Resident, restored.Resident);
        Assert.NotSame(guest, replacement);
        Assert.Equal(guest.ObjectId, replacement.ObjectId);
        Assert.NotSame(source, revision);
        var restoredFrame = restored.Frame;
        Assert.Throws<InvalidOperationException>(() => Kick(restored, source, replacement));
        Assert.Throws<InvalidOperationException>(() => Kick(restored, revision, guest));
        Assert.True(restored.IsCurrent(revision));
        Assert.Same(restoredFrame, restored.Frame);
        CheckTicks(rebuilt, 3);

        var uninterrupted = new TraceWorld();
        using var control = Open(a, uninterrupted);
        Prefix(a, b, control, command => command(control));
        CheckPrefix(control, uninterrupted, a, b);
        Compare();

        // The failed Advance is issued afresh, once. The manual +1 is already paid.
        ThreeTicks(control);
        ThreeTicks(restored);
        CheckSuccessors(6, 1.375, 6.5, 15, 60);
        // Losing the half tick in the prefix would still pass the preceding check.
        control.Advance(control.Current, H / 2, Token);
        restored.Advance(restored.Current, H / 2, Token);
        CheckSuccessors(7, 1.5, 5, 18, 55);
        Close(restored, rebuilt);
        Close(control, uninterrupted);
        saved();
        resident();

        void CheckSuccessors(int steps, double frame, double local, int ax, int bx)
        {
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"Restored scene {restored.CurrentFrame:R}, steps {restored.SharedPhysicsStepCount}, " +
                $"X={restored.GetBoneWorldMatrices(restored.Resident)[0].M41:R}/{restored.GetBoneWorldMatrices(replacement)[0].M41:R}, " +
                $"kicks [{string.Join(",", rebuilt.Kicks)}]");
            CheckTicks(uninterrupted, steps);
            CheckTicks(rebuilt, steps);
            foreach (var session in new[] { control, restored })
            {
                Assert.Equal(steps, session.SharedPhysicsStepCount);
                Assert.Equal(frame, session.CurrentFrame);
                CheckActor(session, session.Resident, frame, ax, 0);
                CheckActor(session, session.Guest!, local, bx, a.Motion.Model.Vertices.Count);
            }
            Compare();
        }

        void Compare()
        {
            Assert.Equivalent(control.Actors, restored.Actors, strict: true);
            Assert.Equal(control.Frame.Surface.Snapshot.Vertices.ToArray(), restored.Frame.Surface.Snapshot.Vertices.ToArray());
            Assert.Equal(control.GetBoneWorldMatrices(control.Resident).ToArray(),
                restored.GetBoneWorldMatrices(restored.Resident).ToArray());
            Assert.Equal(control.GetBoneWorldMatrices(control.Guest!).ToArray(),
                restored.GetBoneWorldMatrices(restored.Guest!).ToArray());
        }
    }

    private static void Prefix(Ball a, Ball b, RealtimeRosterSession host, Action<Action<RealtimeRosterSession>> run)
    {
        run(s => s.Join(s.Current, b.Item, b.Motion, Token));
        var first = host.Guest!;
        run(s => s.StabilizePhysicsAtCurrentFrame(s.Current, 1, Token));
        run(s => s.SetActorClock(s.Current, s.Resident, 4, 6, Token));
        run(s => s.ApplyImpulse(s.Current, s.Guest!, 0, new(-2, 0, 0), default, Token));
        run(s => s.Advance(s.Current, 1.5 * H, Token));
        CheckActor(host, host.Resident, 7.5, 3, 0);
        CheckActor(host, first, .375, 67, a.Motion.Model.Vertices.Count);
        run(s => s.ClearActorClock(s.Current, s.Resident, Token));
        CheckActor(host, host.Resident, .375, 3, 0);
        run(s => s.Leave(s.Current, s.Guest!, Token));
        run(s => s.Advance(s.Current, H, Token));
        Assert.Null(host.Guest);
        CheckActor(host, host.Resident, .625, 6, 0);
        run(s => s.Join(s.Current, b.Item, b.Motion, Token));
        Assert.NotSame(first, host.Guest);
        CheckActor(host, host.Guest!, .625, 69, a.Motion.Model.Vertices.Count);
        Assert.Throws<InvalidOperationException>(() => Kick(host, host.Current, first));
        run(s => s.SetActorLoop(s.Current, s.Guest!, 5, 7, 4, 5.5, Token));
        run(s => Kick(s, s.Current, s.Guest!));
    }

    private static void Kick(RealtimeRosterSession host, RealtimeRosterSession.Revision source, Member guest) =>
        host.ApplyImpulse(source, guest, 0, Vector3.UnitX, default, Token);

    private static void ThreeTicks(RealtimeRosterSession host) => host.Advance(host.Current, 3 * H, Token);

    private static void CheckPrefix(RealtimeRosterSession host, TraceWorld world, Ball a, Ball b)
    {
        Assert.True(host.IsCurrent(host.Current));
        Assert.Equal(3, host.SharedPhysicsStepCount);
        Assert.Equal(.625, host.CurrentFrame);
        Assert.Equal(a.Item.Id, host.Resident.ObjectId);
        Assert.Equal(b.Item.Id, host.Guest!.ObjectId);
        CheckActor(host, host.Resident, .625, 6, 0);
        CheckActor(host, host.Guest, 5.5, 69, a.Motion.Model.Vertices.Count);
        CheckTicks(world, 3);
    }

    private static void CheckActor(RealtimeRosterSession host, Member member, double local, int units, int vertex)
    {
        Assert.Equal(local, host.Actors.Single(x => x.ObjectId == member.ObjectId).LocalFrame);
        float x = host.GetBoneWorldMatrices(member)[0].M41;
        Near(units * H, x);
        Assert.Equal(x, host.Frame.Surface.Snapshot.GetVertex(vertex).Position.X);
    }

    private static void CheckTicks(TraceWorld world, int steps)
    {
        Assert.Equal(0, world.Disposals);
        Assert.Equal(3, world.Added.Count);
        int a = world.Added[0], first = world.Added[1], next = world.Added[2];
        Assert.Equal(first, Assert.Single(world.Removed));
        Assert.Equal(steps, world.Ticks.Count);
        Assert.Equal([a, first], world.Ticks[0]);
        Assert.Equal([a, first], world.Ticks[1]);
        Assert.Equal([a], world.Ticks[2]);
        Assert.All(world.Ticks.Skip(3), tick => Assert.Equal([a, next], tick));

        // Kicks are labeled by the next tick. In particular, the +1 precedes
        // the first tick of the returning guest even at the end of the prefix.
        List<(int, int, float)> kicks = [(2, first, -2), (2, a, 6), (4, next, 1)];
        if (steps >= 4) kicks.Add((4, next, -3));
        if (steps >= 6) kicks.Add((6, next, -3));
        Assert.Equal(kicks, world.Kicks);
    }

    private static void Close(RealtimeRosterSession host, TraceWorld world)
    {
        host.Dispose();
        Assert.Equal(1, world.Disposals);
        Assert.Equal(world.Added.Order(), world.Removed.Order());
        Assert.Empty(host.WorldCleanupFailures);
        Assert.Empty(host.CleanupDiagnostics);
    }

    private sealed class ReadFault : ICharacterPhysicsMutableBackend
    {
        public TraceWorld Trace { get; } = new();
        private Exception? failure;
        private int returningSlot;
        public int Returned { get; private set; }
        public int ReadSlot { get; private set; } = -1;
        public float ReadX { get; private set; } = float.NaN;

        public void Arm(Exception error)
        {
            returningSlot = Trace.Added[2];
            failure = error;
        }

        public void Step(float seconds)
        {
            Trace.Step(seconds);
            Returned++;
        }

        public Matrix4x4 GetBodyWorldTransform(int slot)
        {
            var pose = Trace.GetBodyWorldTransform(slot);
            if (failure is { } error && Returned == 5 && slot == returningSlot)
            {
                failure = null;
                ReadSlot = slot;
                ReadX = pose.M41;
                throw error;
            }
            return pose;
        }

        public string Name => Trace.Name;
        public IReadOnlyList<string> Diagnostics => Trace.Diagnostics;
        public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> poses) => Trace.Initialize(definition, poses);
        public int AddBody(PhysicsBodyDefinition body, Matrix4x4 pose) => Trace.AddBody(body, pose);
        public void RemoveBody(int slot) => Trace.RemoveBody(slot);
        public int AddJoint(PhysicsJointDefinition joint, Matrix4x4 a, Matrix4x4 b) => Trace.AddJoint(joint, a, b);
        public void RemoveJoint(int slot) => Trace.RemoveJoint(slot);
        public void ApplyImpulse(int slot, Vector3 linear, Vector3 angular) => Trace.ApplyImpulse(slot, linear, angular);
        public void SetGravity(Vector3 value) => Trace.SetGravity(value);
        public void SetBodyKinematic(int slot, bool kinematic) => Trace.SetBodyKinematic(slot, kinematic);
        public void SetKinematicTarget(int slot, Matrix4x4 pose, float seconds) => Trace.SetKinematicTarget(slot, pose, seconds);
        public void ResetBody(int slot, Matrix4x4 pose) => Trace.ResetBody(slot, pose);
        public void Dispose() => Trace.Dispose();
    }
}
