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

public sealed class RealtimeRosterTests
{
    private const double H = CharacterPhysicsSession.FixedStepSeconds;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MembershipChangesAtTheCallAndTheNextPaidTickUsesTheNewPair(bool collide)
    {
        Assert.Equal(Play(collide, split: true), Play(collide, split: false));
    }

    private static (float, float) Play(bool collide, bool split)
    {
        var (a, b) = Pair(collide);
        var world = new TraceWorld();
        using var host = Open(a, world);
        var resident = host.Resident;
        int vertices = a.Motion.Model.Vertices.Count;
        Assert.Single(host.Actors);
        Assert.Equal(vertices, host.Frame.Surface.Snapshot.VertexCount);
        var first = host.Join(host.Current, b.Item, b.Motion, Token);
        Assert.Equal(0, host.SharedPhysicsStepCount);
        host.StabilizePhysicsAtCurrentFrame(host.Current, 3, Token);
        host.SetActorClock(host.Current, resident, 4, 6, Token);
        Advance(2.5);
        host.ClearActorClock(host.Current, resident, Token);
        host.SetActorClock(host.Current, first, 0, cancellationToken: Token);
        Advance(1.5);
        Assert.Equal(.625, host.Actors[1].LocalFrame);
        // At k=4, the first three ticks cover the gap. An elastic (2,1) pair
        // exchanges (3,0) for (1,4). The next tick also charges B's -3 key.
        Near((collide ? 73 : 69) * H, X(first, vertices));
        host.SetActorClock(host.Current, first, 4, 5, Token);
        Advance(1.5);
        Assert.Equal(6.5, host.Actors[1].LocalFrame);
        var held = host.Current;
        Assert.Throws<InvalidOperationException>(() => host.Leave(held, first, Token));
        Assert.True(host.IsCurrent(held));
        host.ClearActorClock(held, first, Token);
        Assert.Equal(1.375, host.Actors[1].LocalFrame);
        Near((collide ? 74 : 66) * H, X(first, vertices));
        Near((collide ? 11 : 15) * H, X(resident, 0));
        var saved = Capture(host, first);
        int original = world.Added[0], retired = world.Added[1];
        Assert.Equal([(4, original, 6f), (8, retired, -3f)], world.Kicks);

        Assert.Equal([a.Item.Id, b.Item.Id], host.Actors.Select(state => state.ObjectId));
        host.Leave(host.Current, first, Token);
        Assert.Equal(a.Item.Id, Assert.Single(host.Actors).ObjectId);
        Assert.Null(host.Guest);
        Assert.Equal(vertices, host.Frame.Surface.Snapshot.VertexCount);
        Assert.Equal(8, host.SharedPhysicsStepCount);
        Assert.Equal(1.375, host.CurrentFrame);
        Assert.Equal(retired, Assert.Single(world.Removed));
        Assert.Throws<InvalidOperationException>(() => host.GetBoneWorldMatrices(first));
        saved();
        Advance(0);
        if (split) { Advance(.25); Assert.Equal(8, host.SharedPhysicsStepCount); Advance(.25); Advance(.5); }
        else Advance(1);
        Assert.Equal([original], world.Ticks[8]);
        Assert.Equal(9, host.SharedPhysicsStepCount);
        Assert.Equal(1.625, host.CurrentFrame);
        Near((collide ? 12 : 18) * H, X(resident, 0));

        const float start = 71f / 120;
        var idle = new VmdMotion { BoneKeyframes = [new() { BoneName = "root", Frame = 30 }] };
        var next = host.Join(host.Current, b.Item with { Position = new(start, 0, 0) },
            b.Motion with { Motion = idle }, Token);
        Assert.NotSame(first, next);
        Assert.Same(resident, host.Resident);
        Assert.Equal(9, host.SharedPhysicsStepCount);
        Assert.Equal(1.625, host.Actors[1].LocalFrame);
        Assert.Equal(b.Item.Id, host.Actors[1].ObjectId);
        Assert.True(host.Actors[1].PhysicsEnabled);
        Assert.Equal(vertices * 2, host.Frame.Surface.Snapshot.VertexCount);
        Assert.Equal(start, X(next, vertices));
        int fresh = world.Added[2];
        Assert.NotEqual(retired, fresh);
        Assert.Throws<ArgumentOutOfRangeException>(() => world.GetBodyWorldTransform(retired));
        saved();
        Advance(0);
        if (split) { Advance(.25); Assert.Equal(9, host.SharedPhysicsStepCount); Advance(.25); }
        else Advance(.5);
        CheckPair(7);
        if (split) { Advance(.5); Advance(.5); CheckPair(8); Advance(1); }
        else Advance(2);
        CheckPair(9);
        Assert.Equal(2, world.Kicks.Count);
        Assert.Equal(12, world.Ticks.Count);
        foreach (var tick in world.Ticks.Skip(9)) Assert.Equal([original, fresh], tick);
        var result = (X(resident, 0), X(next, vertices));
        host.Dispose();
        Assert.Throws<ObjectDisposedException>(() => host.Frame);
        Assert.Throws<ObjectDisposedException>(() => host.Actors);
        Assert.Equal(world.Added.Order(), world.Removed.Order());
        Assert.Equal(1, world.Disposals);
        saved();
        return result;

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
            float ax = X(resident, 0), bx = X(next, vertices);
            if (collide)
            {
                // At k=6 the overlap is 1/120. Only A brings momentum to the new pair.
                Assert.True(bx > start);
                Near((95 + 2 * (k - 6)) * H, 2 * ax + bx);
            }
            else
            {
                Near(3 * k * H, ax);
                Assert.Equal(start, bx);
            }
        }
    }

    internal static Action Capture(RealtimeRosterSession host, RealtimeRosterSession.Member guest)
    {
        var frame = host.Frame;
        var vertices = frame.Surface.Snapshot.Vertices.ToArray();
        var actors = host.Actors;
        var states = actors.ToArray();
        var bones = host.GetBoneWorldMatrices(guest);
        var matrices = bones.ToArray();
        return () =>
        {
            Assert.Equal(vertices, frame.Surface.Snapshot.Vertices.ToArray());
            Assert.Equal(states, actors.ToArray());
            Assert.Equal(matrices, bones.ToArray());
        };
    }

    [Fact]
    public void SameFrameReentryCannotReviveAHandleOrPublishAnOldCommand()
    {
        var (a, b) = Pair(false);
        var world = new TraceWorld();
        using var host = Open(a, world);
        using var other = Open(a, new TraceWorld());
        var foreign = other.Join(other.Current, b.Item, b.Motion, Token);
        var first = host.Join(host.Current, b.Item, b.Motion, Token);
        var old = host.Current;
        host.Leave(old, first, Token);
        var second = host.Join(host.Current, b.Item, b.Motion, Token);
        Assert.Equal(first.ObjectId, second.ObjectId);
        Assert.False(host.IsCurrent(old));
        var source = host.Current;
        var frame = host.Frame;
        Assert.Throws<InvalidOperationException>(() => host.Leave(source, first, Token));
        Assert.Throws<InvalidOperationException>(() => host.Leave(source, host.Resident, Token));
        Assert.Throws<InvalidOperationException>(() => Push(old, second));
        Assert.Throws<InvalidOperationException>(() => Push(other.Current, second));
        Assert.Throws<InvalidOperationException>(() => Push(source, first));
        Assert.Throws<InvalidOperationException>(() => Push(source, foreign));
        Assert.Throws<InvalidOperationException>(() => host.SetActorClock(source, first, 0, cancellationToken: Token));
        Assert.Throws<OperationCanceledException>(() => host.Leave(source, second, new(true)));
        Assert.Same(frame, host.Frame);
        Assert.True(host.IsCurrent(source));
        Assert.Empty(world.Kicks);
        Push(source, second);
        Assert.Throws<InvalidOperationException>(() => Push(source, second));
        host.Advance(host.Current, 2 * H, Token);
        Near(73 * H, host.GetBoneWorldMatrices(second)[0].M41);
        Assert.Single(world.Kicks);

        void Push(RealtimeRosterSession.Revision revision, RealtimeRosterSession.Member target) =>
            host.ApplyImpulse(revision, target, 0, new(2, 0, 0), default, Token);
    }

    [Fact]
    public void RejectedEntryKeepsTheSoloWorldAndLateEntryClampsWithoutReplayingKicks()
    {
        var (a, b) = Pair(true);
        var world = new TraceWorld();
        using var host = Open(a, world, 31);
        host.Advance(host.Current, H / 2, Token);
        var source = host.Current;
        var frame = host.Frame;
        Assert.Throws<OperationCanceledException>(() => host.Join(source, b.Item, b.Motion, new(true)));
        Assert.Throws<ArgumentException>(() => host.Join(source, a.Item, a.Motion, Token));
        Assert.Throws<ArgumentException>(() => host.Join(source, b.Item, a.Motion, Token));
        Assert.Throws<ArgumentException>(() => host.Join(source, b.Item, b.Motion with { PhysicsEnabled = false }, Token));
        Assert.Throws<InvalidOperationException>(() => host.SetActorClock(source, host.Resident, 0, cancellationToken: Token));
        Assert.True(host.IsCurrent(source));
        Assert.Same(frame, host.Frame);
        Assert.Single(world.Added);
        var guest = host.Join(source, b.Item, b.Motion, Token);
        Assert.Equal(30, host.Actors[1].LocalFrame);
        Assert.Equal(31.125, host.CurrentFrame);
        // Multi-actor rosters allow additional guests; re-joining a live ID is rejected by layout validation.
        Assert.Throws<ArgumentException>(() => host.Join(host.Current, b.Item, b.Motion, Token));
        host.Advance(host.Current, H / 2, Token);
        Assert.Single(world.Ticks);
        Assert.Empty(world.Kicks);
        Near(.575, host.GetBoneWorldMatrices(guest)[0].M41);
    }

    [Fact]
    public void CommitConsumesTheRevisionEvenIfCancellationArrivesInsideAddBody()
    {
        var (a, b) = Pair(false);
        var world = new TraceWorld();
        using var host = Open(a, world);
        using var late = new CancellationTokenSource();
        var source = host.Current;
        world.AfterAdd = () =>
        {
            late.Cancel();
            Assert.Throws<InvalidOperationException>(() => host.Advance(source, H, Token));
        };
        var guest = host.Join(source, b.Item, b.Motion, late.Token);
        Assert.True(late.IsCancellationRequested);
        Assert.False(host.IsCurrent(source));
        Assert.Same(guest, host.Guest);
        Assert.Empty(world.Ticks);
        host.SetActorClock(host.Current, host.Resident, 0, cancellationToken: Token);
        var paused = host.Current;
        Assert.Throws<InvalidOperationException>(() => host.Leave(paused, guest, Token));
        Assert.True(host.IsCurrent(paused));
        host.ClearActorClock(paused, host.Resident, Token);
        host.Leave(host.Current, guest, Token);
        Assert.Single(host.Actors);
        Assert.Single(world.Removed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UncertainBackendWriteBlocksContinuationAndKeepsLastPublication(bool joining)
    {
        var (a, b) = Pair(true);
        var world = new TraceWorld();
        using var host = Open(a, world);
        if (!joining) host.Join(host.Current, b.Item, b.Motion, Token);
        var frame = host.Frame;
        var actors = host.Actors;
        var revision = host.Current;
        var failure = new InvalidOperationException("after slot mutation");
        world.Failure = failure;
        var error = Assert.Throws<InvalidOperationException>(() =>
        {
            if (joining) host.Join(revision, b.Item, b.Motion, Token);
            else host.Leave(revision, host.Guest!, Token);
        });
        Assert.Same(failure, error);
        Assert.Same(error, host.FaultCause);
        Assert.True(host.IsFaulted);
        Assert.False(host.IsCurrent(revision));
        Assert.Same(frame, host.Frame);
        Assert.Same(actors, host.Actors);
        Assert.Throws<InvalidOperationException>(() => host.Advance(host.Current, H, Token));
        Assert.Empty(world.Ticks);
        host.Dispose();
        Assert.Equal(1, world.Disposals);
        if (!joining) Assert.Same(failure, Assert.Single(host.WorldCleanupFailures));
    }

    internal static void Near(double expected, float actual) => Assert.InRange(Math.Abs(expected - actual), 0, 1e-6);

    internal static RealtimeRosterSession Open(Ball a, TraceWorld world, double frame = 0) =>
        new(a.Item, a.Motion, () => world, Vector3.Zero, frame, Token);

    internal sealed record Ball(EditableSceneObject Item, SceneActorMotion Motion);

    internal static (Ball, Ball) Pair(bool collide)
    {
        const byte groupA = 2, groupB = 5;
        return (Create("a", 0, groupA, collide ? (ushort)(1 << groupB) : (ushort)0, 2, 6, 7),
            Create("b", .575f, groupB, 1 << groupA, 1, -3, 6));
    }

    private static Ball Create(string name, float x, byte group, ushort mask, float mass, float kick, uint key)
    {
        var source = BepuWorkflowFixture.Model();
        var model = new PmxModel
        {
            Header = source.Header, Name = name, EnglishName = "", Comment = "", EnglishComment = "",
            Faces = source.Faces, Materials = source.Materials, Textures = [], DisplayFrames = [], SoftBodies = [], Joints = [],
            Bones = [source.Bones[0]], Vertices = source.Vertices,
            Morphs = [new() { Name = "push", EnglishName = "", ControlPanel = 0, Type = PmxMorphType.Impulse,
                ImpulseOffsets = [new(0, false, new(kick, 0, 0), Vector3.Zero)] }],
            RigidBodies = [new() { Name = name, EnglishName = "", BoneIndex = 0, Group = group, CollisionGroup = mask,
                Shape = PmxRigidBodyShape.Sphere, ShapeSize = new(.25f), Translation = default, Rotation = default,
                Mass = mass, TranslationDamping = 0, RotationDamping = 0, Repulsion = 1, Friction = 0,
                Operation = PmxRigidBodyOperation.Dynamic }]
        };
        var item = new SceneCompositionEditor().Add(name, name + ".pmx", ModelRole.Character,
            RealtimeMotionBoundaryTests.Rest(model)) with { Position = new(x, 0, 0) };
        return new(item, new(item.Id, model, new VmdMotion
        {
            BoneKeyframes = [new() { BoneName = "root", Frame = 30 }],
            MorphKeyframes = [new() { MorphName = "push", Frame = key - 1 },
                new() { MorphName = "push", Frame = key, Weight = 1 }, new() { MorphName = "push", Frame = key + 1 }]
        }));
    }

    internal sealed class TraceWorld : ICharacterPhysicsMutableBackend
    {
        private readonly ICharacterPhysicsMutableBackend inner =
            ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.BepuMmd, Vector3.Zero, null);
        private readonly List<int> active = [];
        public List<int> Added { get; } = [];
        public List<int> Removed { get; } = [];
        public List<int[]> Ticks { get; } = [];
        public List<(int Step, int Slot, float X)> Kicks { get; } = [];
        public int Disposals { get; private set; }
        public Exception? Failure { get; set; }
        public Action? AfterAdd { get; set; }
        public Action? AfterImpulse { get; set; }
        public Action? AfterStep { get; set; }
        public Action<int, Matrix4x4>? AfterRead { get; set; }
        public string Name => inner.Name;
        public IReadOnlyList<string> Diagnostics => inner.Diagnostics;
        public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> poses)
        {
            Assert.Empty(Added);
            inner.Initialize(definition, poses);
        }
        public int AddBody(PhysicsBodyDefinition body, Matrix4x4 pose)
        {
            int slot = inner.AddBody(body, pose);
            Added.Add(slot);
            active.Add(slot);
            AfterAdd?.Invoke();
            CheckFailure();
            return slot;
        }
        public void RemoveBody(int slot)
        {
            inner.RemoveBody(slot);
            Removed.Add(slot);
            Assert.True(active.Remove(slot));
            CheckFailure();
        }
        private void CheckFailure()
        {
            if (Failure is not { } error) return;
            Failure = null;
            throw error;
        }
        public void ApplyImpulse(int slot, Vector3 linear, Vector3 angular)
        {
            inner.ApplyImpulse(slot, linear, angular);
            Kicks.Add((Ticks.Count + 1, slot, linear.X));
            AfterImpulse?.Invoke();
        }
        public void Step(float seconds)
        {
            inner.Step(seconds);
            Ticks.Add(active.ToArray());
            AfterStep?.Invoke();
        }
        public void Dispose() { Disposals++; inner.Dispose(); }
        public void SetGravity(Vector3 gravity) => inner.SetGravity(gravity);
        public void SetBodyKinematic(int slot, bool kinematic) => inner.SetBodyKinematic(slot, kinematic);
        public void SetKinematicTarget(int slot, Matrix4x4 pose, float seconds) => inner.SetKinematicTarget(slot, pose, seconds);
        public Matrix4x4 GetBodyWorldTransform(int slot)
        {
            var pose = inner.GetBodyWorldTransform(slot);
            AfterRead?.Invoke(slot, pose);
            return pose;
        }
        public void ResetBody(int slot, Matrix4x4 pose) => inner.ResetBody(slot, pose);
        public int AddJoint(PhysicsJointDefinition joint, Matrix4x4 a, Matrix4x4 b) => inner.AddJoint(joint, a, b);
        public void RemoveJoint(int slot) => inner.RemoveJoint(slot);
    }
}
