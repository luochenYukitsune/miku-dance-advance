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
using Yukiori.Physics.Bepu;
using Xunit;
using static Mda.Integration.Tests.RealtimeMotionBoundaryTests;

namespace Mda.Integration.Tests;

public sealed class CoupledActiveFaultTests
{
    private const double Tick = 1d / 120;
    private const float Radius = .2f, Margin = .01f, Offset = .21f;
    private const byte FaceGroup = 1, BallGroup = 2;
    private static readonly Guid Cloth = new("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Ball = new("00000000-0000-0000-0000-000000000002");
    private static readonly Vector3[] Points = [new(0, 3, -2), new(0, 0, 4), new(0, -3, -2)];
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void FaultAfterCoupledStepKeepsLastPublicationAndFirstCauseUntilColdSeekSucceeds()
    {
        var owners = new List<World>();
        using var scene = Open(.75, owners, ("active", true), ("rejected", false), ("recovered", true));
        var active = Assert.Single(owners);
        var controls = new List<World>();
        using var history = Open(.75, controls, ("replay", true));
        var repeat = Assert.Single(controls);
        var last = ReachContact(scene, active, history, repeat);
        var published = scene.Frame;
        var actors = scene.Actors;
        var fault = new IOException("Injected after the ball pose was read.");
        active.FailNextReflection = fault;
        Assert.Same(fault, Assert.Throws<IOException>(() => scene.Advance(Tick / 2, Token)));
        Assert.Null(active.FailNextReflection);
        Assert.Equal(1, active.Injections);
        Assert.Equal(4, active.Centers.Count);
        Assert.InRange(Math.Abs(active.Centers[3] - (Offset - 3 * Tick)), 0, 1e-6);
        Assert.Single(owners);
        CheckBlocked();

        Assert.Throws<NotSupportedException>(() => scene.Seek(1, Token));
        Assert.Equal(2, owners.Count);
        Assert.False(owners[1].Backend.SupportsCoupledSoftBodies);
        Assert.Equal(1, owners[1].BindingAttempts);
        Assert.Empty(owners[1].Centers);
        Assert.Equal(0, owners[1].Solved);
        owners[1].AssertRetired();
        CheckBlocked();

        history.Advance(Tick / 2, Token);
        var moving = Read(history, repeat, 1.5, 4, true);
        AssertContact(last, moving);
        Assert.Equal(repeat.Centers, active.Centers);
        Assert.Equal(2, owners.Count);

        var resumed = scene.Seek(1, Token);
        Assert.Same(resumed, scene.Frame);
        Assert.NotSame(published, resumed);
        Assert.Equal(3, owners.Count);
        active.AssertRetired();
        CheckColdRestart(scene, owners[2], moving);
        Close(scene, owners);
        Close(history, controls);
        AssertOldSnapshot();

        void AssertOldSnapshot()
        {
            Assert.Equal(last.Vertices, published.Surface.Snapshot.Vertices.ToArray());
            Assert.Equal(1.375, Assert.Single(actors, a => a.ObjectId == Cloth).LocalFrame);
            Assert.Equal(1, Assert.Single(actors, a => a.ObjectId == Ball).LocalFrame);
        }

        void CheckBlocked()
        {
            CheckLastGood();
            Assert.Same(fault, Assert.Throws<InvalidOperationException>(() => scene.Advance(0, Token)).InnerException);
            Assert.Same(fault, Assert.Throws<InvalidOperationException>(() => scene.Advance(Tick / 2, Token)).InnerException);
            Assert.Same(fault, Assert.Throws<InvalidOperationException>(() => scene.StabilizePhysicsAtCurrentFrame(1, Token)).InnerException);
            Assert.Same(fault, Assert.Throws<InvalidOperationException>(() => scene.GetBoneWorldMatrices(Ball)).InnerException);
            CheckLastGood();
        }

        void CheckLastGood()
        {
            Assert.True(scene.IsFaulted);
            Assert.Same(fault, scene.FaultCause);
            Assert.Same(published, scene.Frame);
            Assert.Same(actors, scene.Actors);
            AssertOldSnapshot();
            AssertState(scene, active, 1.375, 4, true);
        }
    }

    private static Pose ReachContact(SceneAnimationSession scene, World active, SceneAnimationSession history, World repeat)
    {
        scene.StabilizePhysicsAtCurrentFrame(1, Token);
        history.StabilizePhysicsAtCurrentFrame(1, Token);

        Pose Sample(int half)
        {
            if (half > 0)
            {
                scene.Advance(Tick / 2, Token);
                history.Advance(Tick / 2, Token);
            }
            double frame = .75 + half / 8d;
            int steps = 1 + half / 2;
            var pose = Read(scene, active, frame, steps, half >= 2);
            AssertSamePose(pose, Read(history, repeat, frame, steps, half >= 2));
            return pose;
        }

        AssertRest(Sample(0));
        AssertRest(Sample(1));
        var hit = Sample(2);
        AssertHeld(hit, Sample(3));
        var next = Sample(4);
        AssertContact(hit, next);
        var last = Sample(5);
        AssertHeld(next, last);
        return last;
    }

    private static void CheckColdRestart(SceneAnimationSession scene, World recovered, Pose moving)
    {
        var fresh = new List<World>();
        using var cold = Open(1, fresh, ("cold", true));
        var reference = Assert.Single(fresh);
        for (int half = 0; half <= 4; half++)
        {
            if (half > 0)
            {
                scene.Advance(Tick / 2, Token);
                cold.Advance(Tick / 2, Token);
            }
            double frame = 1 + half / 8d;
            var pose = Read(scene, recovered, frame, half / 2, false);
            AssertSamePose(pose, Read(cold, reference, frame, half / 2, false));
            AssertRest(pose);
            if (half == 4)
            {
                Assert.Equal(moving.Frame, pose.Frame);
                Assert.True(moving.Root.M41 < pose.Root.M41);
                Assert.True(moving.Vertices[0].Position.X < pose.Vertices[0].Position.X);
            }
        }
        Close(cold, fresh);
    }

    private static void Close(SceneAnimationSession scene, List<World> owners)
    {
        scene.Dispose();
        Assert.Empty(scene.CleanupDiagnostics);
        Assert.Throws<ObjectDisposedException>(() => scene.Frame);
        Assert.Throws<ObjectDisposedException>(() => scene.Actors);
        foreach (var owner in owners) owner.AssertRetired();
    }

    private sealed record Pose(double Frame, Matrix4x4 Root, SceneVertex[] Vertices);

    private static void AssertState(SceneAnimationSession scene, World world, double frame, int steps, bool pushed)
    {
        var cloth = Assert.Single(scene.Actors, a => a.ObjectId == Cloth);
        var ball = Assert.Single(scene.Actors, a => a.ObjectId == Ball);
        Assert.Equal(2, scene.Actors.Count);
        Assert.True(scene.UsesSharedPhysicsWorld && cloth.PhysicsEnabled && ball.PhysicsEnabled);
        Assert.Empty(scene.CleanupDiagnostics);
        world.Backend.ValidateJointPullSupport();
        TestContext.Current.TestOutputHelper?.WriteLine(FormattableString.Invariant(
            $"{world.Role} frame={scene.CurrentFrame:R} cloth={cloth.LocalFrame:R} ball={ball.LocalFrame:R} solved={world.Solved} reflected={world.Centers.Count} public={scene.SharedPhysicsStepCount} fault={scene.IsFaulted}"));
        Assert.Equal(frame, scene.CurrentFrame);
        Assert.Equal(frame, cloth.LocalFrame);
        Assert.Equal(Math.Min(frame, 1), ball.LocalFrame);
        Assert.Equal(steps, world.Solved);
        Assert.Equal(steps, world.Centers.Count);
        Assert.Equal(steps, scene.SharedPhysicsStepCount);
        Assert.Equal(pushed ? -4 * Vector3.UnitX : Vector3.Zero, world.Momentum);
    }

    private static Pose Read(SceneAnimationSession scene, World world, double frame, int steps, bool pushed)
    {
        Assert.False(scene.IsFaulted);
        Assert.Null(scene.FaultCause);
        AssertState(scene, world, frame, steps, pushed);
        Assert.Equal(Matrix4x4.Identity, Assert.Single(scene.GetBoneWorldMatrices(Cloth)));
        var root = Assert.Single(scene.GetBoneWorldMatrices(Ball));
        var vertices = scene.Frame.Surface.Snapshot.Vertices.ToArray();
        Assert.Equal(6, vertices.Length);
        Assert.InRange(Math.Abs(root.M41 - vertices[3].Position.X), 0, 1e-6f);
        if (steps > 0)
            Assert.InRange(Math.Abs(Vector3.Transform(Offset * Vector3.UnitX, root).X - world.Centers[^1]), 0, 1e-6f);
        TestContext.Current.TestOutputHelper?.WriteLine(FormattableString.Invariant(
            $"{world.Role} root={root.M41:R} skin={vertices[3].Position.X:R} face={vertices[0].Position.X:R},{vertices[1].Position.X:R},{vertices[2].Position.X:R}"));
        return new(scene.CurrentFrame, root, vertices);
    }

    private static void AssertSamePose(Pose a, Pose b)
    {
        Assert.Equal(a.Frame, b.Frame);
        AssertHeld(a, b);
    }

    private static void AssertHeld(Pose a, Pose b)
    {
        Assert.Equal(a.Root, b.Root);
        Assert.Equal(a.Vertices, b.Vertices);
    }

    private static void AssertRest(Pose pose)
    {
        Assert.InRange(pose.Root.Translation.Length(), 0, 1e-6f);
        for (int i = 0; i < Points.Length; i++)
            Assert.InRange(Vector3.Distance(Points[i], pose.Vertices[i].Position), 0, 1e-6f);
    }

    private static void AssertContact(Pose a, Pose b)
    {
        // Unit sphere mass and three unit nodes at equal barycentric weights share the -4 push.
        double speed = (b.Root.M41 - a.Root.M41) / Tick;
        Assert.InRange(speed, -1.005, -.995);
        Assert.InRange((b.Vertices[3].Position.X - a.Vertices[3].Position.X) / Tick, -1.005, -.995);
        double face = 0;
        for (int i = 0; i < Points.Length; i++)
        {
            float prior = a.Vertices[i].Position.X, current = b.Vertices[i].Position.X;
            Assert.True(current < prior && prior < 0);
            face += (current - prior) / Tick;
        }
        Assert.InRange(face, -3.01, -2.99);
        Assert.InRange(Math.Abs(speed + face + 4), 0, .01);
        foreach (var pose in new[] { a, b })
        {
            float plane = pose.Vertices.Take(Points.Length).Average(v => v.Position.X);
            float center = Vector3.Transform(Offset * Vector3.UnitX, pose.Root).X;
            Assert.InRange(Math.Abs(center - plane - (Radius + Margin)), 0, 1e-6f);
        }
    }

    // The only body in this fixture is the driven ball. Witness each returned Step
    // at its first scalar reflection, independently of the inner and scene counters.
    private sealed class World(string role, bool coupled) : ICharacterPhysicsMutableBackend,
        ICharacterPhysicsJointPullBackend, ICharacterSoftBodyProvider
    {
        public string Role { get; } = role;
        public int BindingAttempts { get; private set; }
        public MmdBepuPhysicsBackend Backend { get; } = new(Vector3.Zero, groundY: null, coupledSoftBodies: coupled);
        public string Name => Backend.Name;
        public IReadOnlyList<string> Diagnostics => Backend.Diagnostics;
        public bool SupportsConcurrentIndependentWorlds => Backend.SupportsConcurrentIndependentWorlds;
        public int Solved { get; private set; }
        public List<float> Centers { get; } = [];
        public Vector3 Momentum { get; private set; }
        public IOException? FailNextReflection { get; set; }
        public int Injections { get; private set; }
        private bool awaitingReflection;
        private int? ballSlot;
        private int disposals;

        public int AddBody(PhysicsBodyDefinition body, Matrix4x4 worldTransform)
        {
            Assert.Null(ballSlot);
            Assert.Equal(PhysicsBodyMode.Dynamic, body.Mode);
            ballSlot = Backend.AddBody(body, worldTransform);
            return ballSlot.Value;
        }

        public void Step(float stepSeconds)
        {
            Assert.False(awaitingReflection);
            Backend.Step(stepSeconds);
            Solved++;
            awaitingReflection = true;
        }

        public Matrix4x4 GetBodyWorldTransform(int bodyIndex)
        {
            Assert.Equal(ballSlot, bodyIndex);
            var transform = Backend.GetBodyWorldTransform(bodyIndex);
            if (!awaitingReflection) return transform;
            awaitingReflection = false;
            Centers.Add(transform.M41);
            TestContext.Current.TestOutputHelper?.WriteLine(FormattableString.Invariant(
                $"{Role} slot={bodyIndex} center={transform.M41:R} applied={Momentum.X:R} inject={FailNextReflection != null}"));
            if (FailNextReflection is { } fault)
            {
                FailNextReflection = null;
                Injections++;
                throw fault;
            }
            return transform;
        }

        public void ApplyImpulse(int index, Vector3 linear, Vector3 angular)
        {
            Assert.Equal(ballSlot, index);
            Backend.ApplyImpulse(index, linear, angular);
            Momentum += linear;
        }

        public void Dispose()
        {
            disposals++;
            Backend.Dispose();
        }

        public void AssertRetired()
        {
            TestContext.Current.TestOutputHelper?.WriteLine($"{Role} bindings={BindingAttempts} disposals={disposals}");
            Assert.Equal(1, disposals);
            Assert.Equal(1, BindingAttempts);
            Assert.Throws<ObjectDisposedException>(Backend.ValidateJointPullSupport);
        }

        public void Initialize(CharacterPhysicsDefinition def, ReadOnlySpan<Matrix4x4> poses) => Backend.Initialize(def, poses);
        public ICharacterSoftBodyBinding CreateSoftBodyBinding(IReadOnlyList<int> slots)
        {
            BindingAttempts++;
            return Backend.CreateSoftBodyBinding(slots);
        }
        public void ValidateJointPullSupport() => Backend.ValidateJointPullSupport();
        public void CorrectJointOverextension(int a, int b, float limit) => Backend.CorrectJointOverextension(a, b, limit);
        public int AddJoint(PhysicsJointDefinition joint, Matrix4x4 a, Matrix4x4 b) => Backend.AddJoint(joint, a, b);
        public void RemoveJoint(int index) => Backend.RemoveJoint(index);
        public void RemoveBody(int index) => Backend.RemoveBody(index);
        public void ResetBody(int index, Matrix4x4 pose) => Backend.ResetBody(index, pose);
        public void SetBodyKinematic(int index, bool value) => Backend.SetBodyKinematic(index, value);
        public void SetKinematicTarget(int index, Matrix4x4 pose, float seconds) => Backend.SetKinematicTarget(index, pose, seconds);
        public void SetGravity(Vector3 gravity) => Backend.SetGravity(gravity);
    }

    private static SceneAnimationSession Open(double start, List<World> owners, params (string Name, bool Coupled)[] roles)
    {
        var cloth = ClothModel();
        var sphere = new PmxRigidBody
        {
            Name = "sphere", EnglishName = "", BoneIndex = 0, Group = BallGroup, CollisionGroup = 1 << FaceGroup,
            Shape = PmxRigidBodyShape.Sphere, ShapeSize = new(Radius), Translation = Offset * Vector3.UnitX,
            Rotation = default, Operation = PmxRigidBodyOperation.Dynamic, Mass = 1,
            TranslationDamping = 0, RotationDamping = 0, Friction = 0, Repulsion = 0
        };
        var ball = FreeBall(sphere, -4);
        var idle = new VmdMotion { BoneKeyframes = [new() { BoneName = "root", Frame = 4 }] };
        var push = new VmdMotion { MorphKeyframes = [
            new() { MorphName = "push" }, new() { MorphName = "push", Frame = 1, Weight = 1 }] };
        static EditableSceneObject Actor(Guid id, PmxModel model) =>
            new(id, model.Name, model.Name + ".pmx", ModelRole.Character, Rest(model), Vector3.Zero, Quaternion.Identity, 1);
        World CreateWorld()
        {
            var (name, coupled) = roles[owners.Count];
            var world = new World(name, coupled);
            owners.Add(world);
            return world;
        }

        return new SceneAnimationSession([Actor(Cloth, cloth), Actor(Ball, ball)],
            [new(Cloth, cloth, idle), new(Ball, ball, push)], _ => throw new InvalidOperationException(),
            cancellationToken: Token, initialFrame: start, sharedPhysicsFactory: CreateWorld, coupledSoftBodies: true)
            { ContinueAfterMotionEnd = true };
    }

    private static PmxModel ClothModel()
    {
        var template = BepuWorkflowFixture.Model();
        return new()
        {
            Header = template.Header, Name = "cloth", EnglishName = "", Comment = "", EnglishComment = "",
            Bones = [template.Bones[0]], Materials = template.Materials, Faces = [new(0, 1, 2)],
            RigidBodies = [], Joints = [], DisplayFrames = [], Textures = [], Morphs = [],
            Vertices = Points.Select(point => new PmxVertex
            {
                Position = point, Normal = Vector3.UnitX, EdgeScale = 1, Uv = default, AdditionalUvs = [],
                WeightType = PmxVertexWeightType.Bdef1, BoneIndices = [0, -1, -1, -1], BoneWeights = [1, 0, 0, 0]
            }).ToArray(),
            SoftBodies = [new()
            {
                Name = "triangle", EnglishName = "", Type = PmxSoftBodyType.TriMesh, MaterialIndex = 0,
                Group = FaceGroup, CollisionGroup = 1 << BallGroup, TotalMass = 3, CollisionMargin = Margin,
                Flags = PmxSoftBodyFlags.None, BLinkLength = 2, ClusterCount = 0, AeroModel = 0,
                Config = new(1, 0, 0, 0, 0, 0, .5f, 0, 1, 1, 1, 1), ClusterConfig = new(1, .1f, .5f, .5f, .5f, .5f),
                Iterations = new(0, 1, 0, 0), MaterialConfig = new(0, 0, 0), Anchors = [], PinVertexIndices = []
            }]
        };
    }
}
