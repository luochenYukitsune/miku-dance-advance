using System.Numerics;
using Mmd.Modern.Application;
using Mmd.Modern.Core;
using Mmd.Modern.Formats;
using Mmd.Modern.Physics;
using Mmd.Modern.Physics.Runtime;
using Xunit;

namespace Mmd.Modern.Tests;

public sealed class RealtimeMotionBoundaryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    public void ContactAndSkinnedVertexMatchAcrossTheClipBoundary(ProjectPhysicsBackend backend, bool push)
    {
        // At 30 fps the sphere moves 0.1 per tick for four ticks, then holds for four.
        // The second sphere is free, initially out of contact and driven by no bone track.
        var split = Play(backend, false, push, 0, [4, 4], 8);
        Assert.True(split.BodyX > .6f);
        Assert.Equal(split, Play(backend, true, push, 0, [4, 4], 8));
        foreach (bool shared in new[] { false, true })
        {
            Assert.Equal(split, Play(backend, shared, push, 0, [8], 8));
            Assert.Equal(split, Play(backend, shared, push, 0, [.5, 7.5], 8));
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    public void EndTargetsRespectTheStartingPoseAndOneCatchUpBudget(ProjectPhysicsBackend backend, bool shared)
    {
        // Two motion ticks remain, including a half tick already pending at the crossing.
        Assert.Equal(Play(backend, shared, true, .5, [2, 4], 6), Play(backend, shared, true, .5, [.5, 5.5], 6));
        // No complete motion tick remains. The first target must be the end pose, without an impulse.
        Assert.Equal(Play(backend, shared, true, .875, [.5, 3.5], 4), Play(backend, shared, true, .875, [4], 4));
        // Discard 110 whole ticks, retain half a tick, then combine it with the next half tick.
        Assert.Equal(Play(backend, shared, true, 0, [4, 7], 11), Play(backend, shared, true, 0, [120.5, .5], 11));
        Play(backend, shared, false, 0, [8, 4], 4, realtime: false);
    }

    [Fact]
    public void SuppressingImpulsesDoesNotShortenTheMotionOrChangeDiscardedTime()
    {
        var model = ContactPair();
        var (surface, outline) = PmxCharacterLoader.PrepareRestPose(model);
        using var actor = new CharacterAnimationController(model, Motion(true), surface, outline);
        var world = new ObservedWorld(ProjectPhysicsRuntime.CreateRigid(ProjectPhysicsBackend.BepuMmd, Vector3.Zero, null));
        actor.EnablePhysics(world, 0);
        actor.Advance(1, 120.5 / 120, applyImpulses: false);
        Assert.Equal(10, actor.PhysicsLastStepCount);
        Assert.Equal(110d / 120, actor.PhysicsDiscardedSeconds);
        Assert.All(world.Steps, (step, i) =>
        {
            Assert.InRange(Math.Abs(.04 * (i + 1) - step.Target), 0, 1e-6);
            Assert.Equal(0, step.Impulse);
        });
        actor.Advance(1, .5 / 120, applyImpulses: false);
        Assert.Equal(1, actor.PhysicsLastStepCount);
        Assert.Equal(110d / 120, actor.PhysicsDiscardedSeconds);
    }

    private static VmdMotion Motion(bool push) => new()
    {
        BoneKeyframes = [new() { BoneName = "root" }, new() { BoneName = "root", Frame = 1, Translation = new(.4f, 0, 0) }],
        MorphKeyframes = push ? [new() { MorphName = "push", Weight = 1 }] : []
    };

    private static (float BodyX, float VertexX) Play(ProjectPhysicsBackend backend, bool shared, bool push,
        double start, double[] ticks, int expectedSteps, bool realtime = true)
    {
        var model = ContactPair();
        var motion = Motion(push);
        var layout = new SceneCompositionEditor();
        var (surface, outline) = PmxCharacterLoader.PrepareRestPose(model);
        var rest = new OriginalFrameScene(surface, outline, new(Vector4.Zero, Matrix4x4.Identity, new(0, 0, 10), 30, 1));
        var actor = layout.Add(model.Name, "pair.pmx", ModelRole.Character, rest);
        var world = new ObservedWorld(ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null));
        using var scene = new SceneAnimationSession(layout.Objects, [new(actor.Id, model, motion)], _ => world,
            sharedPhysicsFactory: shared ? () => world : null, initialFrame: start, cancellationToken: Token)
            { ContinueAfterMotionEnd = realtime };
        foreach (double duration in ticks) scene.Advance(duration / 120, Token);

        Assert.Equal(expectedSteps, world.Steps.Count);
        for (int i = 0; i < expectedSteps; i++)
        {
            double boundary = start + (i + 1) / 4d;
            Assert.InRange(Math.Abs(.4 * Math.Min(boundary, 1) - world.Steps[i].Target), 0, 1e-6);
            Assert.Equal(push && boundary <= 1 ? .01f : 0, world.Steps[i].Impulse);
        }
        Assert.Equal(1, Assert.Single(scene.Actors).LocalFrame);
        Assert.Equal(realtime ? start + ticks.Sum() / 4 : 1, scene.CurrentFrame);
        Assert.Equal(.4f, scene.GetBoneWorldMatrices(actor.Id)[0].M41);
        Assert.Equal(backend == ProjectPhysicsBackend.Bullet, world.UsedBatch);
        float body = world.GetBodyWorldTransform(1).M41;
        float vertex = scene.Frame.Surface.Snapshot.GetVertex(0).Position.X;
        Assert.InRange(MathF.Abs(body - vertex), 0, 1e-6f);
        return (body, vertex);
    }

    private static PmxModel ContactPair()
    {
        var source = BepuWorkflowFixture.Model();
        var center = new Vector3(.45f, 2, 0);
        return new()
        {
            Header = source.Header, Name = "pair", EnglishName = "", Comment = "", EnglishComment = "",
            Faces = source.Faces, Materials = source.Materials, Textures = [], DisplayFrames = [], SoftBodies = [], Joints = [],
            Bones = [source.Bones[0], new() { Name = "free", EnglishName = "", Position = center, ParentIndex = -1,
                DeformDepth = 0, Flags = PmxBoneFlags.None }],
            Vertices = new[] { center, center + Vector3.UnitX, center + Vector3.UnitZ }.Select(p => new PmxVertex
            {
                Position = p, Normal = Vector3.UnitY, Uv = Vector2.Zero, AdditionalUvs = [], WeightType = PmxVertexWeightType.Bdef1,
                BoneIndices = [1, -1, -1, -1], BoneWeights = [1, 0, 0, 0], EdgeScale = 1
            }).ToArray(),
            Morphs = [new() { Name = "push", EnglishName = "", ControlPanel = 0, Type = PmxMorphType.Impulse,
                ImpulseOffsets = [new(1, false, new(.01f, 0, 0), Vector3.Zero)] }],
            RigidBodies = [Ball(0, new(0, 2, 0), PmxRigidBodyOperation.Static), Ball(1, center, PmxRigidBodyOperation.Dynamic)]
        };

        static PmxRigidBody Ball(int bone, Vector3 position, PmxRigidBodyOperation operation) => new()
        {
            Name = "ball", EnglishName = "", BoneIndex = bone, Group = 0, CollisionGroup = ushort.MaxValue,
            Shape = PmxRigidBodyShape.Sphere, ShapeSize = new(.1f), Translation = position, Rotation = Vector3.Zero,
            Mass = 1, TranslationDamping = 0, RotationDamping = 0, Repulsion = 0, Friction = 0, Operation = operation
        };
    }

    private sealed class ObservedWorld(ICharacterPhysicsMutableBackend world) : ICharacterPhysicsBatchedBackend
    {
        private float target, impulse;
        internal List<(float Target, float Impulse)> Steps { get; } = [];
        internal bool UsedBatch { get; private set; }
        public bool SupportsBatchedExecution => world is ICharacterPhysicsBatchedBackend { SupportsBatchedExecution: true };
        public string Name => world.Name;
        public IReadOnlyList<string> Diagnostics => world.Diagnostics;
        public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> poses) => world.Initialize(definition, poses);
        public int AddBody(PhysicsBodyDefinition body, Matrix4x4 pose) => world.AddBody(body, pose);
        public int AddJoint(PhysicsJointDefinition joint, Matrix4x4 a, Matrix4x4 b) => world.AddJoint(joint, a, b);
        public void RemoveJoint(int index) => world.RemoveJoint(index);
        public void RemoveBody(int index) => world.RemoveBody(index);
        public void ResetBody(int index, Matrix4x4 pose) => world.ResetBody(index, pose);
        public void SetBodyKinematic(int index, bool kinematic) => world.SetBodyKinematic(index, kinematic);
        public void SetGravity(Vector3 value) => world.SetGravity(value);
        public Matrix4x4 GetBodyWorldTransform(int index) => world.GetBodyWorldTransform(index);
        public void SetKinematicTarget(int index, Matrix4x4 pose, float seconds)
        {
            if (index == 0) target = pose.M41;
            world.SetKinematicTarget(index, pose, seconds);
        }
        public void ApplyKinematicTargetsBatch(ReadOnlySpan<PhysicsKinematicTargetBatchItem> targets, float seconds)
        {
            UsedBatch = true;
            foreach (var item in targets)
                if (item.BodyIndex == 0) target = item.WorldTransform.M41;
            ((ICharacterPhysicsBatchedBackend)world).ApplyKinematicTargetsBatch(targets, seconds);
        }
        public void CorrectJointsAndGetBodyTransforms(ReadOnlySpan<PhysicsJointPullBatchItem> joints, ReadOnlySpan<int> ids, Span<Matrix4x4> poses)
            => ((ICharacterPhysicsBatchedBackend)world).CorrectJointsAndGetBodyTransforms(joints, ids, poses);
        public void ApplyImpulse(int index, Vector3 linear, Vector3 angular)
        {
            impulse += linear.X;
            world.ApplyImpulse(index, linear, angular);
        }
        public void Step(float seconds)
        {
            Steps.Add((target, impulse));
            target = float.NaN;
            impulse = 0;
            world.Step(seconds);
        }
        public void Dispose() => world.Dispose();
    }
}
