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

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    public void FractionalEndsKeepTheLastPartialMotionTick(ProjectPhysicsBackend backend, bool push)
    {
        foreach (bool shared in new[] { false, true })
        {
            // Starting at .125 leaves 3.5 ticks of motion. Only three can fire impulses.
            var single = Play(backend, shared, push, .125, [1, 1, 1, 1, 1, 1, 1, 1], 8);
            Assert.Equal(single, Play(backend, shared, push, .125, [8], 8));
            Assert.Equal(single, Play(backend, shared, push, .125, [.5, 7.5], 8));
            Assert.Equal(single, Play(backend, shared, push, .125, [1.5, 6.5], 8));
            Assert.Equal(single, Play(backend, shared, push, .125, [3, .5, 4.5], 8));
            var late = Play(backend, shared, push, .625, [1, .5, 2.5], 4);
            Assert.Equal(late, Play(backend, shared, push, .625, [4], 4));
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true)]
    public void AttachedContactUsesBothMotionClocks(ProjectPhysicsBackend backend, bool push)
    {
        Check(1, new(0, 1, 0), new(1, 2, .4), 4);
        Check(0, new(0, 1, 0), new(0, 2, .4), 8);
        Check(.125, new(0, 1, .2), new(0, 2, .2), 8);
        Check(.125, new(0, 2, .2), new(0, 1, .2), 8);

        void Check(double start, Travel local, Travel parent, int count)
        {
            foreach (bool shared in new[] { false, true })
            {
                (float Body, float Vertex) Run(params double[] durations)
                    => PlayPair(backend, shared, push, start, durations, count, true, local, parent);
                var single = Run(Enumerable.Repeat(1d, count).ToArray());
                Assert.True(single.Body > .45f);
                Assert.Equal(single, Run(count));
                Assert.Equal(single, Run(.5, count - .5));
                Assert.Equal(single, Run(count / 2, count / 2));
            }
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd)]
    [InlineData(ProjectPhysicsBackend.Bullet)]
    public void ChangingImpulseWeightsFollowTheSameBoundaryAsTheTarget(ProjectPhysicsBackend backend)
    {
        // The first four ticks see 1/4, 1/2, 3/4, 1. The remaining ticks must coast.
        foreach (bool shared in new[] { false, true })
        {
            (float Body, float Vertex) Run(params double[] durations)
                => PlayPair(backend, shared, true, 0, durations, 8, true, new(0, 1, .4, Ramp: true), null);
            var single = Run(1, 1, 1, 1, 1, 1, 1, 1);
            Assert.Equal(single, Run(8));
            Assert.Equal(single, Run(.5, 7.5));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FractionalHostUpdatesDoNotDropTheLastImpulse(bool shared)
    {
        // Fifteen 144 Hz updates cover 12.5 ticks. The twelfth tick is exactly source frame 3.
        PlayPair(ProjectPhysicsBackend.BepuMmd, shared, true, 0, Enumerable.Repeat(120d / 144, 15).ToArray(),
            12, true, new(0, 3, .4), null);
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, false, true)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true, false)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, true, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, false, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, false, true)]
    [InlineData(ProjectPhysicsBackend.Bullet, true, false)]
    [InlineData(ProjectPhysicsBackend.Bullet, true, true)]
    public void RebindingKeepsTheLastImpulseAtEquivalentHostTimes(ProjectPhysicsBackend backend, bool shared, bool attached)
    {
        var model = FreeBall();
        var rest = Rest(model);
        var layout = new SceneCompositionEditor();
        var actor = layout.Add(model.Name, "free.pmx", ModelRole.Character, rest);
        List<SceneActorMotion> motions = [new(actor.Id, model, new())];
        List<SceneOutsideParentBinding> bindings = [];
        if (attached)
        {
            var parent = layout.Add("parent", "parent.pmx", ModelRole.Character, rest);
            motions.Add(new(parent.Id, model, new(), PhysicsEnabled: false));
            bindings.Add(new(actor.Id, 0, parent.Id, 0, Matrix4x4.Identity));
        }

        foreach (double offset in new[] { .125, .00001, 0 })
        {
            Check(30, 2, 2, offset);
            Check(90, 6, 2, offset);
            Check(144, 48, 10, offset);
            Check(300, 30, 3, offset);
            Check(144, 48, 32778, offset, initial: 32768);
        }
        // A restored clock may already be one ULP late. Seeking must clear any earlier roundoff.
        Check(30, 0, 2, 0, initial: Math.BitIncrement(2d));
        Check(144, 48, 2, 0, initial: 16384, seek: true);

        void Check(int rate, int updates, uint bindFrame, double offset, double initial = 0, bool seek = false)
        {
            ObservedWorld current = null!;
            ObservedWorld Create() => current = new(ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null));
            using var scene = new SceneAnimationSession(layout.Objects, motions, _ => Create(), outsideParents: bindings,
                sharedPhysicsFactory: shared ? Create : null, initialFrame: initial, cancellationToken: Token)
                { ContinueAfterMotionEnd = true };
            for (int i = 0; i < updates; i++) scene.Advance(1d / rate, Token);
            if (seek) scene.Seek(bindFrame, Token);
            if (offset > 0) scene.Advance(offset / 30, Token);
            double start = scene.CurrentFrame;
            Assert.InRange(Math.Abs(start - (bindFrame + offset)), 0, 1e-9);
            scene.BindMotion(new(actor.Id, model, UnitPush(bindFrame + 1)), Token);
            Assert.Equal(start, scene.CurrentFrame);

            // Only an unattached shared world retains the old tick grid across a rebind.
            AssertReboundTravel(scene, current, hitsEnd: offset == 0 || (shared && !attached));
        }
    }

    [Theory]
    [InlineData(ProjectPhysicsBackend.BepuMmd, 16385)]
    [InlineData(ProjectPhysicsBackend.Bullet, 16385)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, 32769)]
    [InlineData(ProjectPhysicsBackend.Bullet, 32769)]
    [InlineData(ProjectPhysicsBackend.BepuMmd, 65537)]
    [InlineData(ProjectPhysicsBackend.Bullet, 65537)]
    public void SharedRebindPreservesTheTickGridAcrossDiscardedTime(ProjectPhysicsBackend backend, int seconds)
    {
        var model = FreeBall();
        var layout = new SceneCompositionEditor();
        var actor = layout.Add(model.Name, "free.pmx", ModelRole.Character, Rest(model));
        uint frame = (uint)seconds * 30;
        foreach (int segments in new[] { 1, 2 })
        foreach (var (origin, carry) in new[] { (.00001, false), (.125, false), (0d, false), (0d, true) })
        {
            var world = new ObservedWorld(ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null));
            using var scene = new SceneAnimationSession(layout.Objects,
                [new(actor.Id, model, new Travel(0, frame + 2, 0).Motion(false))],
                _ => throw new InvalidOperationException(), sharedPhysicsFactory: () => world,
                initialFrame: origin, cancellationToken: Token) { ContinueAfterMotionEnd = true };
            for (int i = 0; i < segments; i++) scene.Advance((double)seconds / segments, Token);
            Assert.Equal(10 * segments, world.Steps.Count);
            Assert.InRange(Math.Abs(scene.CurrentFrame - (frame + origin)), 0, 1e-9);

            // A carried half-step changes the displayed clock, not the grid. A shifted origin changes both.
            if (carry) scene.Advance(1d / 240, Token);
            scene.BindMotion(new(actor.Id, model, UnitPush(frame + 1)), Token);
            Assert.Equal(10 * segments, world.Steps.Count);
            AssertReboundTravel(scene, world, hitsEnd: origin == 0);
            scene.Advance(1d / 240, Token);
            Assert.Equal(carry ? 9 : 8, world.Steps.Count);
            Assert.Equal(0, world.Steps[^1].Impulse);
        }
    }

    private static VmdMotion UnitPush(uint end) => new()
    {
        BoneKeyframes = [new() { BoneName = "root" }, new() { BoneName = "root", Frame = end }],
        MorphKeyframes = [new() { MorphName = "push", Weight = 1 }, new() { MorphName = "push", Frame = end, Weight = 1 }]
    };

    private static void AssertReboundTravel(SceneAnimationSession scene, ObservedWorld current, bool hitsEnd)
    {
        current.Steps.Clear();
        int pushes = hitsEnd ? 4 : 3;
        scene.Advance(1d / 30, Token);
        Assert.Equal(4, current.Steps.Count);
        Assert.Equal(pushes, current.ImpulseCount);
        // Unit mass at rest. The four velocities are 1, 2, 3, then either 4 or 3.
        AssertPosition(hitsEnd ? 10 : 9);
        scene.Advance(1d / 30, Token);
        Assert.Equal(8, current.Steps.Count);
        Assert.Equal(pushes, current.ImpulseCount);
        Assert.All(current.Steps, (step, i) => Assert.Equal(i < pushes ? 1f : 0f, step.Impulse));
        AssertPosition(hitsEnd ? 26 : 21);

        void AssertPosition(int distanceInTicks)
        {
            double expected = distanceInTicks / 120d;
            Assert.InRange(Math.Abs(current.GetBodyWorldTransform(current.ImpulseBody).M41 - expected), 0, 1e-6);
            Assert.InRange(Math.Abs(scene.Frame.Surface.Snapshot.GetVertex(0).Position.X - expected), 0, 1e-6);
        }
    }

    [Fact]
    public void SuppressingImpulsesDoesNotShortenTheMotionOrChangeDiscardedTime()
    {
        var model = ContactPair();
        var (surface, outline) = PmxCharacterLoader.PrepareRestPose(model);
        using var actor = new CharacterAnimationController(model, new Travel(0, 1, .4).Motion(true), surface, outline);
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

    private readonly record struct Travel(uint Start, uint End, double Distance, bool Ramp = false)
    {
        internal double At(double frame) => Distance * Math.Clamp((frame - Start) / (End - Start), 0, 1);
        internal VmdMotion Motion(bool push) => new()
        {
            BoneKeyframes = [new() { BoneName = "root", Frame = Start },
                new() { BoneName = "root", Frame = End, Translation = new((float)Distance, 0, 0) }],
            MorphKeyframes = !push ? [] : Ramp
                ? [new() { MorphName = "push", Frame = Start, Weight = 0 }, new() { MorphName = "push", Frame = End, Weight = 1 }]
                : [new() { MorphName = "push", Weight = 1 }]
        };
    }

    private static (float BodyX, float VertexX) Play(ProjectPhysicsBackend backend, bool shared, bool push,
        double start, double[] ticks, int expectedSteps, bool realtime = true)
        => PlayPair(backend, shared, push, start, ticks, expectedSteps, realtime, new(0, 1, .4), null);

    private static (float BodyX, float VertexX) PlayPair(ProjectPhysicsBackend backend, bool shared, bool push,
        double start, double[] ticks, int expectedSteps, bool realtime, Travel local, Travel? parent)
    {
        var model = ContactPair();
        var layout = new SceneCompositionEditor();
        var rest = Rest(model);
        var actor = layout.Add(model.Name, "pair.pmx", ModelRole.Character, rest);
        List<SceneActorMotion> motions = [new(actor.Id, model, local.Motion(push))];
        List<SceneOutsideParentBinding> bindings = [];
        if (parent is { } travel)
        {
            var target = layout.Add("parent", "parent.pmx", ModelRole.Character, rest);
            motions.Add(new(target.Id, model, travel.Motion(false), PhysicsEnabled: false));
            bindings.Add(new(actor.Id, 0, target.Id, 0, Matrix4x4.Identity));
        }
        var world = new ObservedWorld(ProjectPhysicsRuntime.CreateRigid(backend, Vector3.Zero, null));
        using var scene = new SceneAnimationSession(layout.Objects, motions, _ => world, outsideParents: bindings,
            sharedPhysicsFactory: shared ? () => world : null, initialFrame: start, cancellationToken: Token)
            { ContinueAfterMotionEnd = realtime };
        foreach (double duration in ticks) scene.Advance(duration / 120, Token);

        Assert.Equal(expectedSteps, world.Steps.Count);
        for (int i = 0; i < expectedSteps; i++)
        {
            double boundary = start + (i + 1) / 4d;
            double expected = local.At(boundary) + (parent?.At(boundary) ?? 0);
            Assert.InRange(Math.Abs(expected - world.Steps[i].Target), 0, 1e-6);
            float weight = local.Ramp ? (float)((boundary - local.Start) / (local.End - local.Start)) : 1;
            Assert.Equal(push && boundary <= local.End ? .01f * weight : 0, world.Steps[i].Impulse);
        }
        Assert.Equal(motions.Count, scene.Actors.Count);
        Assert.Equal(local.End, scene.Actors.Single(item => item.ObjectId == actor.Id).LocalFrame);
        Assert.Equal(realtime ? start + ticks.Sum() / 4 : 1, scene.CurrentFrame);
        Assert.Equal(.4f, scene.GetBoneWorldMatrices(actor.Id)[0].M41);
        Assert.Equal(backend == ProjectPhysicsBackend.Bullet, world.UsedBatch);
        float body = world.GetBodyWorldTransform(1).M41;
        float vertex = scene.Frame.Surface.Snapshot.GetVertex(0).Position.X;
        Assert.InRange(MathF.Abs(body - vertex), 0, 1e-6f);
        return (body, vertex);
    }

    private static OriginalFrameScene Rest(PmxModel model)
    {
        var (surface, outline) = PmxCharacterLoader.PrepareRestPose(model);
        return new OriginalFrameScene(surface, outline, new(Vector4.Zero, Matrix4x4.Identity, new(0, 0, 10), 30, 1));
    }

    private static PmxModel FreeBall()
    {
        var source = BepuWorkflowFixture.Model();
        return new PmxModel
        {
            Header = source.Header, Name = "free", EnglishName = "", Comment = "", EnglishComment = "",
            Faces = source.Faces, Materials = source.Materials, Textures = [], DisplayFrames = [], SoftBodies = [], Joints = [],
            Bones = [source.Bones[0]], Vertices = source.Vertices,
            Morphs = [new() { Name = "push", EnglishName = "", ControlPanel = 0, Type = PmxMorphType.Impulse,
                ImpulseOffsets = [new(0, false, Vector3.UnitX, Vector3.Zero)] }],
            RigidBodies = [Ball(0, new(0, 2, 0), PmxRigidBodyOperation.Dynamic)]
        };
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
    }

    private static PmxRigidBody Ball(int bone, Vector3 position, PmxRigidBodyOperation operation) => new()
    {
        Name = "ball", EnglishName = "", BoneIndex = bone, Group = 0, CollisionGroup = ushort.MaxValue,
        Shape = PmxRigidBodyShape.Sphere, ShapeSize = new(.1f), Translation = position, Rotation = Vector3.Zero,
        Mass = 1, TranslationDamping = 0, RotationDamping = 0, Repulsion = 0, Friction = 0, Operation = operation
    };

    private sealed class ObservedWorld(ICharacterPhysicsMutableBackend world) : ICharacterPhysicsBatchedBackend
    {
        private float target, impulse;
        internal List<(float Target, float Impulse)> Steps { get; } = [];
        internal int ImpulseCount { get; private set; }
        internal int ImpulseBody { get; private set; }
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
            ImpulseBody = index;
            ImpulseCount++;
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
