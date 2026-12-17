// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Yukiori.Physics.Runtime;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class RealtimeRosterNeutralInputTests
{
    private const double H = CharacterPhysicsSession.FixedStepSeconds;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NeutralRealtimeAndEditableCompatPathsMatchExactPhysicsTrajectory(bool collide)
    {
        var neutralAuto = RunSequence(collide, InputMode.NeutralAutoSource);
        var neutralExplicit = RunSequence(collide, InputMode.NeutralExplicitSource);
        var editableCompat = RunSequence(collide, InputMode.EditableCompat);

        Assert.Equal(editableCompat.Steps, neutralAuto.Steps);
        Assert.Equal(editableCompat.Steps, neutralExplicit.Steps);
        Assert.Equal(editableCompat.Kicks, neutralAuto.Kicks);
        Assert.Equal(editableCompat.Kicks, neutralExplicit.Kicks);
        Assert.Equal(editableCompat.TickCount, neutralAuto.TickCount);
        Assert.Equal(editableCompat.TickCount, neutralExplicit.TickCount);
        Assert.Equal(editableCompat.ParticipantsPerStep.Length, neutralAuto.ParticipantsPerStep.Length);
        for (int i = 0; i < editableCompat.ParticipantsPerStep.Length; i++)
        {
            Assert.Equal(editableCompat.ParticipantsPerStep[i], neutralAuto.ParticipantsPerStep[i]);
            Assert.Equal(editableCompat.ParticipantsPerStep[i], neutralExplicit.ParticipantsPerStep[i]);
        }

        RealtimeRosterTests.Near(editableCompat.MidAx, neutralAuto.MidAx);
        RealtimeRosterTests.Near(editableCompat.MidBx, neutralAuto.MidBx);
        RealtimeRosterTests.Near(editableCompat.AfterLeaveAx, neutralAuto.AfterLeaveAx);
        RealtimeRosterTests.Near(editableCompat.FinalAx, neutralAuto.FinalAx);
        RealtimeRosterTests.Near(editableCompat.FinalBx, neutralAuto.FinalBx);

        RealtimeRosterTests.Near(editableCompat.MidAx, neutralExplicit.MidAx);
        RealtimeRosterTests.Near(editableCompat.MidBx, neutralExplicit.MidBx);
        RealtimeRosterTests.Near(editableCompat.AfterLeaveAx, neutralExplicit.AfterLeaveAx);
        RealtimeRosterTests.Near(editableCompat.FinalAx, neutralExplicit.FinalAx);
        RealtimeRosterTests.Near(editableCompat.FinalBx, neutralExplicit.FinalBx);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TimelineFixedPairAndHeadlessRealtimeMatchBeforeMembershipChange(bool collide)
    {
        // Fixed pair setup: A(mass=2, x=0, group=2, kick=+6@7), B(mass=1, x=0.575, group=5, kick=-3@6),
        // zero gravity, start frame 0, 3 stabilization steps, then identical advance sequence 2.5H + 1.5H + 1.5H.
        var (aEditable, bEditable) = RealtimeRosterTests.Pair(collide);
        var (aNeutral, bNeutral) = NeutralPair(collide, aEditable.Item.Id, bEditable.Item.Id, prepareSource: false);

        var timelineWorld = new SeekableTraceWorld();
        using var timeline = new SceneAnimationSession(
            [aEditable.Item, bEditable.Item],
            [aEditable.Motion, bEditable.Motion],
            _ => throw new InvalidOperationException("Unexpected independent physics allocation."),
            cancellationToken: Token,
            initialFrame: 0,
            sharedPhysicsFactory: () => timelineWorld,
            sharedWorldGravity: Vector3.Zero)
        {
            ContinueAfterMotionEnd = true,
            EnableSharedActorClocks = true
        };

        var realtimeWorld = new SeekableTraceWorld();
        using var realtime = new RealtimeRosterSession(aNeutral, () => realtimeWorld, Vector3.Zero, 0, Token);
        var guest = realtime.Join(realtime.Current, bNeutral, Token);

        // Both hosts stabilize 3 steps at frame 0 before any clocks advance.
        timeline.StabilizePhysicsAtCurrentFrame(3, Token);
        realtime.StabilizePhysicsAtCurrentFrame(realtime.Current, 3, Token);
        Assert.Equal(timeline.SharedPhysicsStepCount, realtime.SharedPhysicsStepCount);

        // Drive identical clock edits and step intervals before any membership change.
        timeline.SetActorClock(aEditable.Item.Id, 4, 6, Token);
        realtime.SetActorClock(realtime.Current, realtime.Resident, 4, 6, Token);
        timeline.Advance(2.5 * H, Token);
        realtime.Advance(realtime.Current, 2.5 * H, Token);
        AssertSamePairPose();

        timeline.ClearActorClock(aEditable.Item.Id, Token);
        realtime.ClearActorClock(realtime.Current, realtime.Resident, Token);
        timeline.SetActorClock(bEditable.Item.Id, 0, cancellationToken: Token);
        realtime.SetActorClock(realtime.Current, guest, 0, cancellationToken: Token);
        timeline.Advance(1.5 * H, Token);
        realtime.Advance(realtime.Current, 1.5 * H, Token);
        AssertSamePairPose();

        timeline.SetActorClock(bEditable.Item.Id, 4, 5, Token);
        realtime.SetActorClock(realtime.Current, guest, 4, 5, Token);
        timeline.Advance(1.5 * H, Token);
        realtime.Advance(realtime.Current, 1.5 * H, Token);
        timeline.ClearActorClock(bEditable.Item.Id, Token);
        realtime.ClearActorClock(realtime.Current, guest, Token);
        AssertSamePairPose();

        Assert.Equal(timelineWorld.Kicks, realtimeWorld.Kicks);
        Assert.Equal(timelineWorld.Ticks.Count, realtimeWorld.Ticks.Count);

        // Driver semantics divergence after parity window:
        // Timeline Seek(0) resets physics history to the initial placement, while Realtime retains momentum.
        float beforeSeekAx = realtime.GetBoneWorldMatrices(realtime.Resident)[0].M41;
        timeline.Seek(0, Token);
        RealtimeRosterTests.Near(0.0, timeline.GetBoneWorldMatrices(aEditable.Item.Id)[0].M41);
        RealtimeRosterTests.Near(0.575, timeline.GetBoneWorldMatrices(bEditable.Item.Id)[0].M41);

        realtime.Advance(realtime.Current, 2 * H, Token);
        float afterAdvanceAx = realtime.GetBoneWorldMatrices(realtime.Resident)[0].M41;
        Assert.True(afterAdvanceAx > beforeSeekAx);

        void AssertSamePairPose()
        {
            Assert.Equal(timeline.SharedPhysicsStepCount, realtime.SharedPhysicsStepCount);
            Assert.Equal(timeline.CurrentFrame, realtime.CurrentFrame);
            RealtimeRosterTests.Near(
                timeline.GetBoneWorldMatrices(aEditable.Item.Id)[0].M41,
                realtime.GetBoneWorldMatrices(realtime.Resident)[0].M41);
            RealtimeRosterTests.Near(
                timeline.GetBoneWorldMatrices(bEditable.Item.Id)[0].M41,
                realtime.GetBoneWorldMatrices(guest)[0].M41);
            int vertexCountA = aNeutral.Model.Vertices.Count;
            RealtimeRosterTests.Near(
                timeline.Frame.Surface.Snapshot.GetVertex(0).Position.X,
                realtime.Frame.Surface.Snapshot.GetVertex(0).Position.X);
            RealtimeRosterTests.Near(
                timeline.Frame.Surface.Snapshot.GetVertex(vertexCountA).Position.X,
                realtime.Frame.Surface.Snapshot.GetVertex(vertexCountA).Position.X);
        }
    }

    [Fact]
    public void NeutralReentryIsolatesGenerationsRejectsLateCommandsAndRecoversFromFaults()
    {
        var (a, b) = NeutralPair(collide: false, Guid.NewGuid(), Guid.NewGuid(), prepareSource: false);

        // 1) Generation isolation, stale revision rejection, and pre-entry cancellation on pure neutral actors.
        var world = new RealtimeRosterTests.TraceWorld();
        using (var host = new RealtimeRosterSession(a, () => world, Vector3.Zero, 0, Token))
        using (var other = new RealtimeRosterSession(a, () => new RealtimeRosterTests.TraceWorld(), Vector3.Zero, 0, Token))
        {
            var foreign = other.Join(other.Current, b, Token);
            var preJoinRev = host.Current;
            var preJoinFrame = host.Frame;

            Assert.Throws<OperationCanceledException>(() => host.Join(preJoinRev, b, new(true)));
            Assert.Throws<ArgumentException>(() => host.Join(preJoinRev, a, Token));
            Assert.True(host.IsCurrent(preJoinRev));
            Assert.Same(preJoinFrame, host.Frame);
            Assert.Single(world.Added);

            var first = host.Join(preJoinRev, b, Token);
            var leaveRev = host.Current;
            host.Leave(leaveRev, first, Token);
            var second = host.Join(host.Current, b, Token);

            Assert.NotSame(first, second);
            Assert.Equal(first.ObjectId, second.ObjectId);
            Assert.False(host.IsCurrent(leaveRev));
            var liveRev = host.Current;
            var liveFrame = host.Frame;

            Assert.Throws<InvalidOperationException>(() => host.Leave(liveRev, first, Token));
            Assert.Throws<InvalidOperationException>(() => host.Leave(liveRev, host.Resident, Token));
            Assert.Throws<InvalidOperationException>(() => host.ApplyImpulse(leaveRev, second, 0, new(2, 0, 0), default, Token));
            Assert.Throws<InvalidOperationException>(() => host.ApplyImpulse(other.Current, second, 0, new(2, 0, 0), default, Token));
            Assert.Throws<InvalidOperationException>(() => host.ApplyImpulse(liveRev, first, 0, new(2, 0, 0), default, Token));
            Assert.Throws<InvalidOperationException>(() => host.ApplyImpulse(liveRev, foreign, 0, new(2, 0, 0), default, Token));
            Assert.Throws<InvalidOperationException>(() => host.SetActorClock(liveRev, first, 0, cancellationToken: Token));
            Assert.Throws<InvalidOperationException>(() => host.GetBoneWorldMatrices(first));
            Assert.Same(liveFrame, host.Frame);
            Assert.True(host.IsCurrent(liveRev));
            Assert.Empty(world.Kicks);

            host.ApplyImpulse(liveRev, second, 0, new(2, 0, 0), default, Token);
            Assert.False(host.IsCurrent(liveRev));
            host.Advance(host.Current, 2 * H, Token);
            RealtimeRosterTests.Near(73 * H, host.GetBoneWorldMatrices(second)[0].M41);
            Assert.Single(world.Kicks);
        }
        Assert.Equal(1, world.Disposals);
        Assert.Equal(world.Added.Order(), world.Removed.Order());

        // 2) Cancellation arriving inside AddBody still commits and consumes revision.
        var lateWorld = new RealtimeRosterTests.TraceWorld();
        using (var host = new RealtimeRosterSession(a, () => lateWorld, Vector3.Zero, 0, Token))
        using (var cts = new CancellationTokenSource())
        {
            var rev = host.Current;
            lateWorld.AfterAdd = () =>
            {
                cts.Cancel();
                Assert.Throws<InvalidOperationException>(() => host.Advance(rev, H, Token));
            };
            var guest = host.Join(rev, b, cts.Token);
            Assert.True(cts.IsCancellationRequested);
            Assert.False(host.IsCurrent(rev));
            Assert.Same(guest, host.Guest);
        }
        Assert.Equal(1, lateWorld.Disposals);

        // 3) Backend write fault on both Join and Leave locks session, preserves last publication, and disposes once.
        foreach (bool faultOnJoin in new[] { true, false })
        {
            var faultWorld = new RealtimeRosterTests.TraceWorld();
            using var host = new RealtimeRosterSession(a, () => faultWorld, Vector3.Zero, 0, Token);
            if (!faultOnJoin) host.Join(host.Current, b, Token);
            var lastFrame = host.Frame;
            var lastActors = host.Actors;
            var rev = host.Current;
            var failure = new InvalidOperationException("simulated backend fault");
            faultWorld.Failure = failure;

            var caught = Assert.Throws<InvalidOperationException>(() =>
            {
                if (faultOnJoin) host.Join(rev, b, Token);
                else host.Leave(rev, host.Guest!, Token);
            });
            Assert.Same(failure, caught);
            Assert.Same(failure, host.FaultCause);
            Assert.True(host.IsFaulted);
            Assert.False(host.IsCurrent(rev));
            Assert.Same(lastFrame, host.Frame);
            Assert.Same(lastActors, host.Actors);
            Assert.Throws<InvalidOperationException>(() => host.Advance(host.Current, H, Token));
            host.Dispose();
            Assert.Equal(1, faultWorld.Disposals);
            if (!faultOnJoin) Assert.Same(failure, Assert.Single(host.WorldCleanupFailures));
        }
    }

    private enum InputMode { NeutralAutoSource, NeutralExplicitSource, EditableCompat }

    private sealed record TrajectorySummary(
        long Steps,
        int TickCount,
        (int Step, int Slot, float X)[] Kicks,
        int[][] ParticipantsPerStep,
        float MidAx,
        float MidBx,
        float AfterLeaveAx,
        float FinalAx,
        float FinalBx);

    private static TrajectorySummary RunSequence(bool collide, InputMode mode)
    {
        var (aEditable, bEditable) = RealtimeRosterTests.Pair(collide);
        var (aNeutral, bNeutral) = NeutralPair(collide, aEditable.Item.Id, bEditable.Item.Id,
            prepareSource: mode == InputMode.NeutralExplicitSource);

        var world = new RealtimeRosterTests.TraceWorld();
        using var host = mode == InputMode.EditableCompat
            ? new RealtimeRosterSession(aEditable.Item, aEditable.Motion, () => world, Vector3.Zero, 0, Token)
            : new RealtimeRosterSession(aNeutral, () => world, Vector3.Zero, 0, Token);

        var resident = host.Resident;
        int vertices = aNeutral.Model.Vertices.Count;
        Assert.Single(host.Actors);
        Assert.Equal(vertices, host.Frame.Surface.Snapshot.VertexCount);

        var first = mode == InputMode.EditableCompat
            ? host.Join(host.Current, bEditable.Item, bEditable.Motion, Token)
            : host.Join(host.Current, bNeutral, Token);

        Assert.Equal(0, host.SharedPhysicsStepCount);
        host.StabilizePhysicsAtCurrentFrame(host.Current, 3, Token);
        host.SetActorClock(host.Current, resident, 4, 6, Token);
        Advance(2.5);
        host.ClearActorClock(host.Current, resident, Token);
        host.SetActorClock(host.Current, first, 0, cancellationToken: Token);
        Advance(1.5);
        Assert.Equal(0.625, host.Actors[1].LocalFrame);
        RealtimeRosterTests.Near((collide ? 73 : 69) * H, X(first, vertices));

        host.SetActorClock(host.Current, first, 4, 5, Token);
        Advance(1.5);
        Assert.Equal(6.5, host.Actors[1].LocalFrame);
        host.ClearActorClock(host.Current, first, Token);
        Assert.Equal(1.375, host.Actors[1].LocalFrame);

        float midAx = X(resident, 0);
        float midBx = X(first, vertices);
        RealtimeRosterTests.Near((collide ? 11 : 15) * H, midAx);
        RealtimeRosterTests.Near((collide ? 74 : 66) * H, midBx);

        var savedSnapshotCheck = RealtimeRosterTests.Capture(host, first);
        int original = world.Added[0], retired = world.Added[1];
        Assert.Equal([(4, original, 6f), (8, retired, -3f)], world.Kicks);

        host.Leave(host.Current, first, Token);
        Assert.Null(host.Guest);
        Assert.Equal(8, host.SharedPhysicsStepCount);
        Assert.Equal(retired, Assert.Single(world.Removed));
        savedSnapshotCheck();

        // Preserve half-step remainder across Leave (carried 0.5H + 0.25H stays at 8 steps; +0.25H fires step 9; +0.5H carries 0.5H into reentry).
        Advance(0.25);
        Assert.Equal(8, host.SharedPhysicsStepCount);
        Advance(0.25);
        Assert.Equal(9, host.SharedPhysicsStepCount);
        Advance(0.5);
        Assert.Equal([original], world.Ticks[8]);
        Assert.Equal(9, host.SharedPhysicsStepCount);
        Assert.Equal(1.625, host.CurrentFrame);
        float afterLeaveAx = X(resident, 0);
        RealtimeRosterTests.Near((collide ? 12 : 18) * H, afterLeaveAx);

        // Same-ID reentry with idle motion at x = 71/120.
        const float start = 71f / 120;
        var idle = new VmdMotion { BoneKeyframes = [new() { BoneName = "root", Frame = 30 }] };
        var second = mode switch
        {
            InputMode.EditableCompat => host.Join(host.Current,
                bEditable.Item with { Position = new(start, 0, 0) },
                bEditable.Motion with { Motion = idle }, Token),
            InputMode.NeutralExplicitSource => host.Join(host.Current,
                bNeutral with { Position = new(start, 0, 0), Motion = idle }, Token),
            _ => host.Join(host.Current,
                bNeutral with { Position = new(start, 0, 0), Motion = idle, Source = null }, Token)
        };
        Assert.NotSame(first, second);
        Assert.Equal(first.ObjectId, second.ObjectId);
        Assert.Equal(start, X(second, vertices));
        int fresh = world.Added[2];
        Assert.NotEqual(retired, fresh);
        savedSnapshotCheck();

        // Half-step remainder + 2 full ticks verify momentum conservation (collide=true) or straight inertia (collide=false).
        Advance(0.5);
        CheckPair(7);
        Advance(2.0);
        CheckPair(9);

        foreach (var tick in world.Ticks.Skip(9))
            Assert.Equal([original, fresh], tick);

        var summary = new TrajectorySummary(
            host.SharedPhysicsStepCount,
            world.Ticks.Count,
            world.Kicks.ToArray(),
            world.Ticks.ToArray(),
            midAx,
            midBx,
            afterLeaveAx,
            X(resident, 0),
            X(second, vertices));

        host.Dispose();
        Assert.Equal(1, world.Disposals);
        Assert.Equal(world.Added.Order(), world.Removed.Order());
        savedSnapshotCheck();
        return summary;

        void Advance(double ticks) => host.Advance(host.Current, ticks * H, Token);

        float X(RealtimeRosterSession.Member member, int vertex)
        {
            float x = host.GetBoneWorldMatrices(member)[0].M41;
            Assert.Equal(x, host.Frame.Surface.Snapshot.GetVertex(vertex).Position.X);
            return x;
        }

        void CheckPair(int k)
        {
            Assert.Equal(k + 3, host.SharedPhysicsStepCount);
            Assert.Equal(k / 4d, host.CurrentFrame);
            float ax = X(resident, 0), bx = X(second, vertices);
            if (collide)
            {
                Assert.True(bx > start);
                RealtimeRosterTests.Near((95 + 2 * (k - 6)) * H, 2 * ax + bx);
            }
            else
            {
                RealtimeRosterTests.Near(3 * k * H, ax);
                Assert.Equal(start, bx);
            }
        }
    }

    private static (RealtimeRosterActor A, RealtimeRosterActor B) NeutralPair(bool collide, Guid idA, Guid idB, bool prepareSource)
    {
        const byte groupA = 2, groupB = 5;
        return (
            CreateNeutralActor(idA, "a", 0, groupA, collide ? (ushort)(1 << groupB) : (ushort)0, 2, 6, 7, prepareSource),
            CreateNeutralActor(idB, "b", 0.575f, groupB, 1 << groupA, 1, -3, 6, prepareSource)
        );
    }

    private static RealtimeRosterActor CreateNeutralActor(
        Guid id, string name, float x, byte group, ushort mask, float mass, float kick, uint key, bool prepareSource)
    {
        var source = BepuWorkflowFixture.Model();
        var model = new PmxModel
        {
            Header = source.Header, Name = name, EnglishName = "", Comment = "", EnglishComment = "",
            Faces = source.Faces, Materials = source.Materials, Textures = [], DisplayFrames = [], SoftBodies = [], Joints = [],
            Bones = [source.Bones[0]], Vertices = source.Vertices,
            Morphs = [new()
            {
                Name = "push", EnglishName = "", ControlPanel = 0, Type = PmxMorphType.Impulse,
                ImpulseOffsets = [new(0, false, new(kick, 0, 0), Vector3.Zero)]
            }],
            RigidBodies = [new()
            {
                Name = name, EnglishName = "", BoneIndex = 0, Group = group, CollisionGroup = mask,
                Shape = PmxRigidBodyShape.Sphere, ShapeSize = new(0.25f), Translation = default, Rotation = default,
                Mass = mass, TranslationDamping = 0, RotationDamping = 0, Repulsion = 1, Friction = 0,
                Operation = PmxRigidBodyOperation.Dynamic
            }]
        };
        var motion = new VmdMotion
        {
            BoneKeyframes = [new() { BoneName = "root", Frame = 30 }],
            MorphKeyframes =
            [
                new() { MorphName = "push", Frame = key - 1 },
                new() { MorphName = "push", Frame = key, Weight = 1 },
                new() { MorphName = "push", Frame = key + 1 }
            ]
        };
        OriginalFrameScene? prepared = prepareSource ? RealtimeRosterActor.PrepareRestSource(model) : null;
        return new RealtimeRosterActor(id, model, motion, source: prepared, position: new(x, 0, 0), name: name);
    }

    private sealed class SeekableTraceWorld : ICharacterPhysicsMutableBackend
    {
        private readonly ICharacterPhysicsMutableBackend inner =
            ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.BepuMmd, Vector3.Zero, null);
        private readonly List<int> active = [];
        public List<int[]> Ticks { get; } = [];
        public List<(int Step, int Slot, float X)> Kicks { get; } = [];
        public string Name => inner.Name;
        public IReadOnlyList<string> Diagnostics => inner.Diagnostics;
        public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> poses)
        {
            active.Clear();
            inner.Initialize(definition, poses);
            for (int i = 0; i < definition.Bodies.Count; i++) active.Add(i);
        }
        public int AddBody(PhysicsBodyDefinition body, Matrix4x4 pose)
        {
            int slot = inner.AddBody(body, pose);
            active.Add(slot);
            return slot;
        }
        public void RemoveBody(int slot)
        {
            inner.RemoveBody(slot);
            active.Remove(slot);
        }
        public void ApplyImpulse(int slot, Vector3 linear, Vector3 angular)
        {
            inner.ApplyImpulse(slot, linear, angular);
            Kicks.Add((Ticks.Count + 1, slot, linear.X));
        }
        public void Step(float seconds)
        {
            inner.Step(seconds);
            Ticks.Add(active.ToArray());
        }
        public void Dispose() => inner.Dispose();
        public void SetGravity(Vector3 gravity) => inner.SetGravity(gravity);
        public void SetBodyKinematic(int slot, bool kinematic) => inner.SetBodyKinematic(slot, kinematic);
        public void SetKinematicTarget(int slot, Matrix4x4 pose, float seconds) => inner.SetKinematicTarget(slot, pose, seconds);
        public Matrix4x4 GetBodyWorldTransform(int slot) => inner.GetBodyWorldTransform(slot);
        public void ResetBody(int slot, Matrix4x4 pose) => inner.ResetBody(slot, pose);
        public int AddJoint(PhysicsJointDefinition joint, Matrix4x4 a, Matrix4x4 b) => inner.AddJoint(joint, a, b);
        public void RemoveJoint(int slot) => inner.RemoveJoint(slot);
    }
}
