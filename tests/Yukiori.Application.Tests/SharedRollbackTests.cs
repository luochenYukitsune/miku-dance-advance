// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Xunit;
using Yukiori.Formats;
using Yukiori.Physics;
using static Yukiori.Application.Tests.SharedPhysicsFixture;

namespace Yukiori.Application.Tests;

public sealed class SharedRollbackTests
{
    private const double Tick = 1d / 120;
    private const string Key = "Physics.CleanupException";
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // A binding can fail after changing the solver. Handles need not match local ordinals.
    private sealed class World : ICharacterPhysicsMutableBackend
    {
        private readonly TrackingSharedBackend solver = new();
        private readonly HashSet<int> joints = [];
        private int nextJoint = 20;
        public Action<string>? Inject;
        public readonly List<string> Releases = [];
        public int Impulses;
        public string Name => solver.Name;
        public IReadOnlyList<string> Diagnostics => [];
        public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> pose)
            => solver.Initialize(definition, pose);
        public int AddBody(PhysicsBodyDefinition body, Matrix4x4 transform)
        {
            int slot = solver.AddBody(body, transform) + 10;
            Inject?.Invoke($"add-body-{slot}");
            return slot;
        }
        public int AddJoint(PhysicsJointDefinition joint, Matrix4x4 a, Matrix4x4 b)
        {
            int slot = nextJoint++;
            joints.Add(slot);
            Inject?.Invoke($"add-joint-{slot}");
            return slot;
        }
        public void RemoveJoint(int index)
        {
            Releases.Add($"j{index}");
            Inject?.Invoke($"before-j{index}");
            if (!joints.Remove(index)) throw new InvalidOperationException("unknown joint");
            Inject?.Invoke($"j{index}");
        }
        public void RemoveBody(int index)
        {
            Releases.Add($"b{index}");
            solver.RemoveBody(index - 10);
            Inject?.Invoke($"b{index}");
        }
        public void Dispose()
        {
            Releases.Add("close");
            solver.Dispose();
            Inject?.Invoke("close");
        }
        public void SetGravity(Vector3 gravity) => solver.SetGravity(gravity);
        public void SetBodyKinematic(int index, bool kinematic) => solver.SetBodyKinematic(index - 10, kinematic);
        public void SetKinematicTarget(int index, Matrix4x4 pose, float seconds) => solver.SetKinematicTarget(index - 10, pose, seconds);
        public void ResetBody(int index, Matrix4x4 pose) => solver.ResetBody(index - 10, pose);
        public Matrix4x4 GetBodyWorldTransform(int index) => solver.GetBodyWorldTransform(index - 10);
        public void Step(float seconds) => solver.Step(seconds);
        public void ApplyImpulse(int index, Vector3 linear, Vector3 angular)
        {
            Impulses++;
            solver.ApplyImpulse(index - 10, linear, angular);
        }
    }

    private static PmxJoint Joint(int a, int b) => new()
    {
        Name = "joint", EnglishName = "", Type = PmxJointType.Hinge, RigidBodyAIndex = a, RigidBodyBIndex = b,
        Translation = default, Rotation = default, TranslationLowerLimit = default, TranslationUpperLimit = default,
        RotationLowerLimit = default, RotationUpperLimit = default, SpringTranslationFactor = default, SpringRotationFactor = default
    };

    private static (SceneCompositionEditor Layout, SceneActorMotion[] Tracks) Pair()
    {
        var source = Model();
        var model = new PmxModel
        {
            Header = source.Header, Name = source.Name, EnglishName = "", Comment = "", EnglishComment = "",
            Vertices = source.Vertices, Faces = source.Faces, Textures = source.Textures, Materials = source.Materials,
            Bones = source.Bones, Morphs = [], DisplayFrames = [], SoftBodies = [],
            RigidBodies = Enumerable.Repeat(source.RigidBodies[0], 6).ToArray(),
            Joints = [Joint(0, 1), Joint(2, 3), Joint(4, 5)]
        };
        var (layout, a, b) = Layout(model);
        return (layout, [new(a.Id, model, Motion(8)), new(b.Id, model, Motion(8))]);
    }

    private static SceneAnimationSession Scene(SceneCompositionEditor layout, SceneActorMotion[] tracks, World world, CancellationToken token)
        => new(layout.Objects, tracks, _ => throw new InvalidOperationException(),
            sharedPhysicsFactory: () => world, sharedWorldGravity: Vector3.Zero, cancellationToken: token);

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public void PartialJointRollbackProtectsUncertainEndpointsAndRetiresOtherActor(bool replay, bool cancel, bool after)
    {
        var (layout, tracks) = Pair();
        using var stop = new CancellationTokenSource();
        Exception cause = cancel ? new OperationCanceledException(stop.Token) : new InvalidOperationException("add");
        var joint = new InvalidOperationException("remove joint");
        var body = new InvalidOperationException("remove body");
        var other = new InvalidOperationException("other actor");
        var close = new InvalidOperationException("backend");
        var broken = new World
        {
            Inject = operation =>
            {
                if (operation == "add-joint-25") { stop.Cancel(); throw cause; }
                if (operation == (after ? "j24" : "before-j24")) throw joint;
                if (operation == "b17") throw body;
                if (operation == "b10") throw other;
                if (operation == "close") throw close;
            }
        };
        void Check(Exception? error)
        {
            Assert.Same(cause, error);
            Assert.Contains(nameof(World.AddJoint), cause.StackTrace);
            if (cancel) Assert.Equal(stop.Token, Assert.IsType<OperationCanceledException>(cause).CancellationToken);
            // j25 did not return, j24 removal was uncertain. Only j23's endpoints are safe.
            Assert.Equal(["j24", "j23", "b17", "b16", "j20", "j21", "j22",
                "b10", "b11", "b12", "b13", "b14", "b15", "close"], broken.Releases);
            Assert.Same(joint, cause.Data[Key]);
            Assert.Same(body, cause.Data[Key + ".1"]);
            Assert.Same(other, cause.Data[Key + ".2"]);
            Assert.Same(close, other.Data[Key]);
        }
        if (!replay)
        {
            Check(Record.Exception(() => Scene(layout, tracks, broken, stop.Token)));
            return;
        }
        var live = new World();
        var retry = new World();
        var worlds = new Queue<World>([live, broken, retry]);
        using var host = new SharedReplaySession(layout.Objects, tracks, worlds.Dequeue, Vector3.Zero, cancellationToken: Token);
        host.ApplyImpulse(tracks[0].ObjectId, 0, Vector3.UnitX, default, Token);
        host.Advance(Tick, Token);
        var frame = host.Frame;
        Check(Record.Exception(() => host.PrepareReplay(2, stop.Token)));
        Assert.Same(frame, host.Frame);
        Assert.False(host.IsFaulted);
        Assert.Equal(2, host.CommandCount);
        Assert.Empty(live.Releases);
        Assert.Equal(0, broken.Impulses);
        Assert.Equal(new[] { joint, body, other, close }.Select(Diagnostic), host.CleanupDiagnostics);
        host.Advance(Tick, Token);
        using var ready = host.PrepareReplay(3, Token);
        Assert.True(ready.TryPublish(Token));
        host.Advance(Tick, Token);
        Assert.Equal(3, host.SharedPhysicsStepCount);
        Assert.Equal(1, live.Impulses);
        Assert.Equal(1, retry.Impulses);
    }

    private static string Diagnostic(Exception error) => "Replay world cleanup failed: " + error.Message;

    [Fact]
    public void ReusedFailureReportsOnlyThisAttemptsBodyRollback()
    {
        var (layout, tracks) = Pair();
        var primary = new InvalidOperationException("add");
        var removal = new InvalidOperationException("same");
        var duplicateText = new InvalidOperationException("same");
        var worlds = new Queue<World>([new()]);
        using var host = new SharedReplaySession(layout.Objects, tracks, worlds.Dequeue, Vector3.Zero, cancellationToken: Token);
        var expected = new List<string>();
        foreach (var failure in new[] { removal, null, removal, duplicateText })
        {
            var broken = new World
            {
                Inject = operation =>
                {
                    if (operation == "add-body-18") throw primary;
                    if (operation == "b17" && failure is not null) throw failure;
                }
            };
            worlds.Enqueue(broken);
            Assert.Same(primary, Record.Exception(() => host.PrepareReplay(0, Token)));
            Assert.Equal(["b17", "b16", "j20", "j21", "j22", "b10", "b11", "b12", "b13", "b14", "b15", "close"], broken.Releases);
            if (failure is not null) expected.Add(Diagnostic(failure));
            Assert.Equal(expected, host.CleanupDiagnostics);
        }
        Assert.Same(removal, primary.Data[Key]);
        Assert.Same(removal, primary.Data[Key + ".1"]);
        Assert.Same(duplicateText, primary.Data[Key + ".2"]);
        Assert.False(primary.Data.Contains(Key + ".3"));
    }

    private static World FailingClose(string name) => new()
    {
        Inject = operation =>
        {
            if (operation is "before-j20" or "b16" or "close") throw new InvalidOperationException(name + operation);
        }
    };

    private static void CheckClosed(World world) =>
        Assert.Equal(["j20", "j21", "j22", "b12", "b13", "b14", "b15", "j23", "j24", "j25",
            "b16", "b17", "b18", "b19", "b20", "b21", "close"], world.Releases);

    [Fact]
    public void ExplicitSceneCloseRethrowsFirstAfterEverySafeRelease()
    {
        var (layout, tracks) = Pair();
        var world = FailingClose("");
        var scene = Scene(layout, tracks, world, Token);
        var error = Assert.Throws<InvalidOperationException>(scene.Dispose);
        scene.Dispose();
        CheckClosed(world);
        Assert.Equal("before-j20", error.Message);
        Assert.Contains(nameof(World.RemoveJoint), error.StackTrace);
        Assert.Equal("b16", Assert.IsType<InvalidOperationException>(error.Data[Key]).Message);
        Assert.Equal("close", Assert.IsType<InvalidOperationException>(error.Data[Key + ".1"]).Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RetirementReportsEveryFailureInOrderWithoutChangingPublication(bool publish)
    {
        var (layout, tracks) = Pair();
        var live = FailingClose("A");
        var next = FailingClose("B");
        var worlds = new Queue<World>([live, next]);
        using var host = new SharedReplaySession(layout.Objects, tracks, worlds.Dequeue, Vector3.Zero, cancellationToken: Token);
        host.Advance(Tick, Token);
        using var pending = host.PrepareReplay(0, Token);
        if (publish)
        {
            Assert.True(pending.TryPublish(Token));
            Assert.Equal(0, host.CommandCount);
            Assert.Equal(3, host.CleanupDiagnostics.Count);
            host.Advance(Tick, Token);
            Assert.Equal(1, host.SharedPhysicsStepCount);
        }
        host.Dispose();
        host.Dispose();
        Assert.False(pending.TryPublish(Token));
        CheckClosed(live);
        CheckClosed(next);
        var order = publish ? "AB" : "BA";
        Assert.Equal(order.SelectMany(id => new[] { "before-j20", "b16", "close" }
            .Select(operation => "Replay world cleanup failed: " + id + operation)), host.CleanupDiagnostics);
    }
}
