// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Animation;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Xunit;
using static Yukiori.Application.MotionMarkerSource;
using static Yukiori.Application.Tests.WalkAndWaveFixture;

namespace Yukiori.Application.Tests;

public sealed partial class MotionTransitionTests
{
    private static PmxModel RigidKinematicAndDynamicModel(bool withSoftBody = false)
    {
        var baseModel = SharedPhysicsFixture.Model(physics: false);
        PmxBone Bone(string name, Vector3 pos, int parent) => new()
        {
            Name = name,
            EnglishName = "",
            Position = pos,
            ParentIndex = parent,
            DeformDepth = 0,
            Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate
        };

        PmxVertex Vertex(int bone, Vector3 pos) => new()
        {
            Position = pos,
            Normal = Vector3.UnitZ,
            Uv = Vector2.Zero,
            AdditionalUvs = [],
            WeightType = PmxVertexWeightType.Bdef1,
            BoneIndices = [bone, -1, -1, -1],
            BoneWeights = [1, 0, 0, 0],
            EdgeScale = 1
        };

        PmxRigidBody Body(string name, int boneIndex, Vector3 translation, PmxRigidBodyOperation op) => new()
        {
            Name = name,
            EnglishName = "",
            BoneIndex = boneIndex,
            Group = 0,
            CollisionGroup = ushort.MaxValue,
            Shape = PmxRigidBodyShape.Sphere,
            ShapeSize = new(.2f),
            Translation = translation,
            Rotation = Vector3.Zero,
            Mass = 1,
            TranslationDamping = 0,
            RotationDamping = 0,
            Repulsion = 0,
            Friction = 0,
            Operation = op
        };

        PmxSoftBody[] softBodies = withSoftBody
            ? [new()
            {
                Name = "cloth",
                EnglishName = "",
                Type = PmxSoftBodyType.TriMesh,
                MaterialIndex = 0,
                Group = 0,
                CollisionGroup = ushort.MaxValue,
                Flags = PmxSoftBodyFlags.None,
                BLinkLength = 2,
                ClusterCount = 0,
                TotalMass = 1,
                CollisionMargin = 0.02f,
                AeroModel = 0,
                Config = new(1, 0.01f, 0, 0, 0, 0, 0.2f, 0, 1, 0.1f, 1, 0.7f),
                ClusterConfig = new(1, 0.1f, 0.5f, 0.5f, 0.5f, 0.5f),
                Iterations = new(0, 4, 0, 4),
                MaterialConfig = new(1, 1, 1),
                Anchors = [],
                PinVertexIndices = [0]
            }]
            : [];

        return new PmxModel
        {
            Header = new()
            {
                Version = 2.1f,
                HeaderDataSize = 8,
                TextEncoding = PmxTextEncoding.Utf8,
                AdditionalUvCount = 0,
                VertexIndexSize = 1,
                TextureIndexSize = 1,
                MaterialIndexSize = 1,
                BoneIndexSize = 1,
                MorphIndexSize = 1,
                RigidBodyIndexSize = 1
            },
            Name = "transition-physics",
            EnglishName = "",
            Comment = "",
            EnglishComment = "",
            Textures = [],
            Faces = [new(0, 1, 2)],
            Materials = baseModel.Materials,
            Bones =
            [
                Bone("root", Vector3.Zero, -1),
                Bone("dangle", new(0, 10, 0), -1)
            ],
            Morphs = [],
            DisplayFrames = [],
            RigidBodies =
            [
                Body("kinematic-root", 0, Vector3.Zero, PmxRigidBodyOperation.Static),
                Body("dynamic-dangle", 1, new(0, 10, 0), PmxRigidBodyOperation.Dynamic)
            ],
            Joints = [],
            SoftBodies = softBodies,
            Vertices =
            [
                Vertex(0, Vector3.Zero),
                Vertex(1, new(0, 10, 0)),
                Vertex(0, Vector3.UnitX)
            ]
        };
    }

    private static VmdMotion RootRamp(uint endFrame, float endX, float startX = 0) => new()
    {
        BoneKeyframes =
        [
            Key("root", 0, new(startX, 0, 0)),
            Key("root", endFrame, new(endX, 0, 0))
        ]
    };

    private static float ExpectedEulerY(float initialY, float gravityY, int steps)
    {
        float h = (float)CharacterPhysicsSession.FixedStepSeconds;
        float v = 0;
        float y = initialY;
        for (int i = 0; i < steps; i++)
        {
            v += gravityY * h;
            y += v * h;
        }
        return y;
    }

    private static void AssertFiniteRigidPose(CharacterAnimationController actor)
    {
        Assert.False(actor.PhysicsFaulted);
        foreach (var m in actor.BoneWorldMatrices)
        {
            Assert.True(float.IsFinite(m.M11) && float.IsFinite(m.M22) && float.IsFinite(m.M33));
            Assert.True(float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43));
        }
        var snapshot = actor.CurrentSample.Surface.Snapshot;
        for (int i = 0; i < snapshot.VertexCount; i++)
        {
            var p = snapshot.GetVertex(i).Position;
            Assert.True(float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z));
        }
    }

    [Fact]
    public void CancelingTransitionPastBaseDurationContinuesMultiFrameRigidPlaybackWithoutResettingMomentum()
    {
        using var actor = Load(RootRamp(8, 8), RigidKinematicAndDynamicModel());
        var backend = new TrackingSharedBackend { Gravity = new(0, -10, 0) };
        actor.EnablePhysicsAt(backend, 0);
        int initsAfterEnable = backend.Initializations;

        // Transition extends DurationFrames from 8 to 14 (start 6 + target duration 8).
        actor.SetMotionTransition(RootRamp(8, 20, startX: 20), startFrame: 6, durationFrames: 4);
        Assert.Equal(14u, actor.DurationFrames);

        for (int f = 1; f <= 10; f++)
        {
            actor.Advance(f, 1d / 30);
        }

        Assert.Equal(initsAfterEnable, backend.Initializations);
        Assert.Equal(40, backend.Steps);
        Assert.Equal(20f, actor.BoneWorldMatrices[0].Translation.X, 4);
        float yAt10 = actor.BoneWorldMatrices[1].Translation.Y;
        Assert.Equal(ExpectedEulerY(10f, -10f, 40), yAt10, 4);

        // Cancel transition while source time (10) is already past base motion duration (8).
        actor.SetMotionTransition(null);
        Assert.Equal(8u, actor.DurationFrames);

        float previousY = yAt10;
        for (int f = 11; f <= 14; f++)
        {
            var pose = actor.Advance(f, 1d / 30);
            AssertFiniteRigidPose(actor);

            // Physics history is preserved (no re-initialization) and every frame advances 4 fixed 120Hz steps.
            Assert.Equal(initsAfterEnable, backend.Initializations);
            int expectedSteps = f * 4;
            Assert.Equal(expectedSteps, backend.Steps);

            // Animated root bone returns cleanly to base motion A's clamped end (x = 8) and matches vertex 0.
            Assert.Equal(8f, actor.BoneWorldMatrices[0].Translation.X, 4);
            Assert.Equal(8f, backend.Bodies[0].Transform.Translation.X, 4);
            Assert.Equal(8f, pose.Surface.Snapshot.GetVertex(0).Position.X, 4);

            // Dynamic dangle body continues falling smoothly with preserved velocity and matches vertex 1.
            float expectedY = ExpectedEulerY(10f, -10f, expectedSteps);
            float actualY = actor.BoneWorldMatrices[1].Translation.Y;
            Assert.True(actualY < previousY - 0.05f, $"Frame {f}: dynamic body must continue falling (prev={previousY}, actual={actualY}).");
            Assert.Equal(expectedY, actualY, 4);
            Assert.Equal(expectedY, pose.Surface.Snapshot.GetVertex(1).Position.Y, 4);
            previousY = actualY;
        }

        // Zero-elapsed pause at current source frame succeeds without stepping or resetting.
        int stepsAt14 = backend.Steps;
        actor.Advance(14, 0);
        Assert.Equal(stepsAt14, backend.Steps);
        Assert.Equal(initsAfterEnable, backend.Initializations);

        // True backward source time is still rejected.
        Assert.Throws<ArgumentOutOfRangeException>(() => actor.Advance(13, 1d / 30));
    }

    [Fact]
    public void ReplacingOrInterruptingTransitionWithShorterScheduleContinuesMultiFramePhysics()
    {
        // Case A: Replace transition with a shorter SetMotionTransition (DurationFrames 14 -> 4).
        using (var actor = Load(RootRamp(8, 8), RigidKinematicAndDynamicModel()))
        {
            var backend = new TrackingSharedBackend { Gravity = new(0, -10, 0) };
            actor.EnablePhysicsAt(backend, 0);
            int initsAfterEnable = backend.Initializations;
            actor.SetMotionTransition(RootRamp(8, 20, startX: 20), startFrame: 6, durationFrames: 4);
            for (int f = 1; f <= 10; f++) actor.Advance(f, 1d / 30);

            actor.SetMotionTransition(RootRamp(4, 15, startX: 15), startFrame: 0, durationFrames: 0);
            Assert.Equal(4u, actor.DurationFrames);

            float prevY = actor.BoneWorldMatrices[1].Translation.Y;
            for (int f = 11; f <= 13; f++)
            {
                var pose = actor.Advance(f, 1d / 30);
                AssertFiniteRigidPose(actor);
                Assert.Equal(initsAfterEnable, backend.Initializations);
                Assert.Equal(f * 4, backend.Steps);
                Assert.Equal(15f, actor.BoneWorldMatrices[0].Translation.X, 4);
                Assert.Equal(15f, pose.Surface.Snapshot.GetVertex(0).Position.X, 4);
                float actualY = actor.BoneWorldMatrices[1].Translation.Y;
                Assert.True(actualY < prevY - 0.05f);
                Assert.Equal(ExpectedEulerY(10f, -10f, f * 4), actualY, 4);
                prevY = actualY;
            }
        }

        // Case B: InterruptMotionTransition at an earlier valid splice that yields a shorter EndFrame (12 -> 7).
        using (var actor = Load(RootRamp(8, 8), RigidKinematicAndDynamicModel()))
        {
            var backend = new TrackingSharedBackend { Gravity = new(0, -10, 0) };
            actor.EnablePhysicsAt(backend, 0);
            int initsAfterEnable = backend.Initializations;
            actor.SetMotionTransition(RootRamp(8, 20, startX: 20), startFrame: 4, durationFrames: 4);
            Assert.Equal(12u, actor.DurationFrames);
            for (int f = 1; f <= 10; f++) actor.Advance(f, 1d / 30);

            actor.InterruptMotionTransition(RootRamp(2, 12, startX: 12), startFrame: 5, durationFrames: 1);
            Assert.Equal(7u, actor.DurationFrames);

            float prevY = actor.BoneWorldMatrices[1].Translation.Y;
            for (int f = 11; f <= 13; f++)
            {
                var pose = actor.Advance(f, 1d / 30);
                AssertFiniteRigidPose(actor);
                Assert.Equal(initsAfterEnable, backend.Initializations);
                Assert.Equal(f * 4, backend.Steps);
                Assert.Equal(12f, actor.BoneWorldMatrices[0].Translation.X, 4);
                Assert.Equal(12f, pose.Surface.Snapshot.GetVertex(0).Position.X, 4);
                float actualY = actor.BoneWorldMatrices[1].Translation.Y;
                Assert.True(actualY < prevY - 0.05f);
                Assert.Equal(ExpectedEulerY(10f, -10f, f * 4), actualY, 4);
                prevY = actualY;
            }
        }
    }

    [Fact]
    public void TimelineSeekDuringTransitionFollowedByCancelAllowsForwardAdvanceWithClampedBoneLayer()
    {
        using var actor = Load(RootRamp(8, 8), RigidKinematicAndDynamicModel());
        // Bone layer extends to frame 14: clamping to DurationFrames (8) vs unclamped (10) is directly observable in X.
        var layerMotion = RootRamp(14, 14);
        actor.SetBoneLayer(new BoneMotionLayer(MmdBoneMotionAdapter.Convert(layerMotion), ["root"]), weight: 1f);

        var backend = new TrackingSharedBackend { Gravity = new(0, -10, 0) };
        actor.EnablePhysicsAt(backend, 0);
        actor.SetMotionTransition(RootRamp(8, 20, startX: 20), startFrame: 6, durationFrames: 4);
        Assert.Equal(14u, actor.DurationFrames);

        // Timeline seek to frame 10 during extended transition, then cancel transition.
        actor.SampleAt(10);
        Assert.Equal(10f, actor.BoneWorldMatrices[0].Translation.X, 4);
        int initsAfterSeek = backend.Initializations;

        actor.SetMotionTransition(null);
        Assert.Equal(8u, actor.DurationFrames);

        // Zero-elapsed advance at frame 10 and forward multi-frame advance (11..13) continue smoothly
        // without resetting physics, and evaluate the bone layer at clamped DurationFrames (8).
        var held = actor.Advance(10, 0);
        AssertFiniteRigidPose(actor);
        Assert.Equal(initsAfterSeek, backend.Initializations);
        Assert.Equal(0, backend.Steps);
        Assert.Equal(8f, actor.BoneWorldMatrices[0].Translation.X, 4);
        Assert.Equal(8f, held.Surface.Snapshot.GetVertex(0).Position.X, 4);

        float prevY = actor.BoneWorldMatrices[1].Translation.Y;
        for (int f = 11; f <= 13; f++)
        {
            var pose = actor.Advance(f, 1d / 30);
            AssertFiniteRigidPose(actor);
            Assert.Equal(initsAfterSeek, backend.Initializations);
            int expectedSteps = (f - 10) * 4;
            Assert.Equal(expectedSteps, backend.Steps);
            Assert.Equal(8f, actor.BoneWorldMatrices[0].Translation.X, 4);
            Assert.Equal(8f, pose.Surface.Snapshot.GetVertex(0).Position.X, 4);
            float expectedY = ExpectedEulerY(10f, -10f, expectedSteps);
            float actualY = actor.BoneWorldMatrices[1].Translation.Y;
            Assert.True(actualY < prevY);
            Assert.Equal(expectedY, actualY, 4);
            Assert.Equal(expectedY, pose.Surface.Snapshot.GetVertex(1).Position.Y, 4);
            prevY = actualY;
        }

        // Backward source frame is rejected.
        Assert.Throws<ArgumentOutOfRangeException>(() => actor.Advance(12, 1d / 30));
    }

    [Fact]
    public void RealtimeCancelTransitionWithMarkersAndSoftBodiesPreservesSourceClock()
    {
        using var actor = Load(RootRamp(8, 8), RigidKinematicAndDynamicModel(withSoftBody: true));
        var backend = new TrackingSharedBackend { Gravity = new(0, -10, 0) };
        actor.EnablePhysicsAt(backend, 0);
        int initsAfterEnable = backend.Initializations;
        actor.SetMotionTransition(RootRamp(8, 20, startX: 20), startFrame: 6, durationFrames: 4);
        actor.SetMotionMarkers([new(4, "A4"), new(8, "A8"), new(3, "B3", Target), new(6, "B6", Target)]);

        Assert.Equal(["A4", "B3"], Cross(actor, 10));
        actor.SetMotionTransition(null);

        // Multi-frame AdvanceWithMarkers past cancelled transition must continue without error or spurious markers.
        Assert.Empty(Cross(actor, 11));
        Assert.Empty(Cross(actor, 12));
        AssertFiniteRigidPose(actor);
        Assert.Equal(initsAfterEnable, backend.Initializations);
        Assert.Equal(12, backend.Steps);
        Assert.Equal(8f, actor.BoneWorldMatrices[0].Translation.X, 4);

        // Attaching standalone soft bodies at current source frame 12 succeeds; mismatched frames reject.
        var rejectedSoft = new ManagedSoftProbe();
        Assert.Throws<InvalidOperationException>(() => actor.EnableSoftBodies(rejectedSoft, 8));
        Assert.True(rejectedSoft.Disposed);

        var soft = new ManagedSoftProbe();
        actor.EnableSoftBodies(soft, 12);
        Assert.True(actor.SoftBodiesEnabled);
        Assert.Equal(1, soft.ResetCount);
        Assert.Empty(Cross(actor, 13));
        AssertFiniteRigidPose(actor);
        Assert.Equal(16, backend.Steps);
        Assert.Equal(4, soft.StepCount);
    }

    [Fact]
    public void CoupledPhysicsTransitionCancelContinuesMultiFramePlaybackWithoutReset()
    {
        var model = RigidKinematicAndDynamicModel(withSoftBody: true);
        using var actor = Load(RootRamp(8, 8), model);
        var backend = new ManagedCoupledProbe { Gravity = new(0, -10, 0) };
        actor.EnableCoupledPhysicsAt(backend, 0);
        int initsAfterEnable = backend.Initializations;
        actor.SetMotionTransition(RootRamp(8, 20, startX: 20), startFrame: 6, durationFrames: 4);

        for (int f = 1; f <= 10; f++)
        {
            actor.Advance(f, 1d / 30);
        }

        Assert.True(actor.UsesCoupledSoftBodies);
        Assert.Equal(initsAfterEnable, backend.Initializations);
        Assert.Equal(40, backend.Steps);
        Assert.Equal(20f, actor.BoneWorldMatrices[0].Translation.X, 4);
        float yAt10 = actor.BoneWorldMatrices[1].Translation.Y;
        Assert.Equal(ExpectedEulerY(10f, -10f, 40), yAt10, 4);

        actor.SetMotionTransition(null);
        Assert.Equal(8u, actor.DurationFrames);

        float prevY = yAt10;
        for (int f = 11; f <= 14; f++)
        {
            actor.Advance(f, 1d / 30);
            AssertFiniteRigidPose(actor);
            Assert.Equal(initsAfterEnable, backend.Initializations);
            Assert.Equal(f * 4, backend.Steps);
            Assert.Equal(8f, actor.BoneWorldMatrices[0].Translation.X, 4);
            float actualY = actor.BoneWorldMatrices[1].Translation.Y;
            Assert.True(actualY < prevY - 0.05f, $"Coupled frame {f}: dynamic body must continue falling (prev={prevY}, actual={actualY}).");
            Assert.Equal(ExpectedEulerY(10f, -10f, f * 4), actualY, 4);
            prevY = actualY;
        }
    }

    private sealed class ManagedSoftProbe : ISoftBodyBackend
    {
        private int[] ids = [];
        private Vector3[] positions = [];
        public int ResetCount, StepCount;
        public bool Disposed;
        public IReadOnlyList<string> Diagnostics => [];
        public void Initialize(IReadOnlyList<SoftBodyDefinition> definitions, IReadOnlyList<PhysicsBodyDefinition> colliders)
            => ids = definitions.SelectMany(d => d.VertexIndices).ToArray();
        public void Reset(ReadOnlySpan<Vector3> targets, ReadOnlySpan<Matrix4x4> rigids)
        {
            positions = targets.ToArray();
            ResetCount++;
        }
        public void Step(float seconds, ReadOnlySpan<Vector3> targets, ReadOnlySpan<Matrix4x4> rigids)
        {
            StepCount++;
            foreach (int id in ids) positions[id] -= new Vector3(0, seconds, 0);
        }
        public IReadOnlyList<SoftBodySample> Sample()
            => [new(ids, ids.Select(id => positions[id]).ToArray(), ids.Select(_ => Vector3.UnitZ).ToArray())];
        public void SetGravity(Vector3 gravity) { }
        public void Dispose() => Disposed = true;
    }

    private sealed class ManagedCoupledProbe : ICharacterPhysicsBackend, ICharacterSoftBodyProvider
    {
        private readonly TrackingSharedBackend inner = new();
        public Vector3 Gravity { get => inner.Gravity; set => inner.Gravity = value; }
        public int Initializations => inner.Initializations;
        public int Steps => inner.Steps;
        public string Name => "managed coupled probe";
        public IReadOnlyList<string> Diagnostics => [];
        public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> bodyWorldTransforms)
            => inner.Initialize(definition, bodyWorldTransforms);
        public void SetKinematicTarget(int bodyIndex, Matrix4x4 worldTransform, float stepSeconds)
            => inner.SetKinematicTarget(bodyIndex, worldTransform, stepSeconds);
        public Matrix4x4 GetBodyWorldTransform(int bodyIndex) => inner.GetBodyWorldTransform(bodyIndex);
        public void Step(float stepSeconds) => inner.Step(stepSeconds);
        public ICharacterSoftBodyBinding CreateSoftBodyBinding(IReadOnlyList<int> rigidBodySlots) => new Binding();
        public void Dispose() => inner.Dispose();

        private sealed class Binding : ICharacterSoftBodyBinding
        {
            private int[] ids = [];
            private Vector3[] current = [];
            public IReadOnlyList<string> Diagnostics => [];
            public void Initialize(IReadOnlyList<SoftBodyDefinition> definitions, ReadOnlySpan<Vector3> worldSkinnedPositions)
            {
                ids = definitions.SelectMany(d => d.VertexIndices).ToArray();
                current = worldSkinnedPositions.ToArray();
            }
            public void SetTargets(ReadOnlySpan<Vector3> worldSkinnedPositions) => current = worldSkinnedPositions.ToArray();
            public IReadOnlyList<SoftBodySample> Sample()
                => [new(ids, ids.Select(id => current[id]).ToArray(), ids.Select(_ => Vector3.UnitZ).ToArray())];
            public void SetFrozen(bool frozen) { }
            public void Rebase(Matrix4x4 worldDelta) { }
            public void Dispose() { }
        }
    }

    [Fact]
    public void AdvancingPastClipEndAndExtendingTransitionStillRejectsBackwardSourceTimeAndPreservesMarkers()
    {
        using var actor = Load(RootRamp(8, 8), RigidKinematicAndDynamicModel());
        var backend = new TrackingSharedBackend { Gravity = new(0, -10, 0) };
        actor.EnablePhysicsAt(backend, 0);
        actor.SetMotionMarkers([new(8, "A8")]);

        Assert.Equal(["A8"], Cross(actor, 12));
        int stepsAt12 = backend.Steps;

        // Backward source frame past clip end must be rejected even though both 12 and 10 clamp to 8.
        Assert.Throws<ArgumentOutOfRangeException>(() => actor.Advance(10, 1d / 30));
        Assert.Equal(stepsAt12, backend.Steps);

        // Extending the schedule must not allow rewinding behind source frame 12 or re-emitting markers.
        actor.SetMotionTransition(RootRamp(8, 20, startX: 20), startFrame: 8);
        actor.SetMotionMarkers([new(1, "B1", Target), new(3, "B3", Target), new(4, "B4", Target), new(5, "B5", Target)]);

        Assert.Throws<ArgumentOutOfRangeException>(() => actor.AdvanceWithMarkers(10, 1d / 30));
        Assert.Equal(stepsAt12, backend.Steps);
        Assert.Empty(Cross(actor, 12, 0));
        Assert.Equal(["B5"], Cross(actor, 13));
        Assert.Equal(stepsAt12 + 4, backend.Steps);
    }

    [Fact]
    public void SceneAnimationSessionRealtimeAdvancePastEndSupportsStabilizeAndContinuedPlayback()
    {
        var model = RigidKinematicAndDynamicModel();
        var motion = RootRamp(4, 4);
        var layout = new SceneCompositionEditor();
        var parentObj = layout.Add("parent", "parent.pmx", ModelRole.Character, SharedPhysicsFixture.Rest(model));
        var childObj = layout.Add("child", "child.pmx", ModelRole.Character, SharedPhysicsFixture.Rest(model));
        var backends = new Dictionary<Guid, TrackingSharedBackend>
        {
            [parentObj.Id] = new() { Gravity = new(0, -10, 0) },
            [childObj.Id] = new() { Gravity = new(0, -10, 0) }
        };

        // Case A: Unattached realtime actor advances past end, stabilizes, then continues advancing.
        using (var singleLayout = new SceneAnimationSession(
            [parentObj],
            [new SceneActorMotion(parentObj.Id, model, motion)],
            _ => new TrackingSharedBackend { Gravity = new(0, -10, 0) },
            cancellationToken: TestContext.Current.CancellationToken)
        {
            ContinueAfterMotionEnd = true
        })
        {
            for (int i = 0; i < 8; i++) singleLayout.Advance(1d / 30, TestContext.Current.CancellationToken);
            Assert.Equal(8d, singleLayout.CurrentFrame, 6);
            float yBefore = singleLayout.GetBoneWorldMatrices(parentObj.Id)[1].Translation.Y;

            singleLayout.StabilizePhysicsAtCurrentFrame(4, TestContext.Current.CancellationToken);
            float yAfter = singleLayout.GetBoneWorldMatrices(parentObj.Id)[1].Translation.Y;
            Assert.True(yAfter < yBefore - 0.05f);

            singleLayout.Advance(1d / 30, TestContext.Current.CancellationToken);
            Assert.Equal(9d, singleLayout.CurrentFrame, 6);
            Assert.Equal(4f, singleLayout.GetBoneWorldMatrices(parentObj.Id)[0].Translation.X, 4);
            Assert.True(singleLayout.GetBoneWorldMatrices(parentObj.Id)[1].Translation.Y < yAfter - 0.05f);
        }

        // Case B: Attached outside-parent realtime actors advance past end, stabilize, then continue advancing.
        using var attached = new SceneAnimationSession(
            layout.Objects,
            [new SceneActorMotion(parentObj.Id, model, motion), new SceneActorMotion(childObj.Id, model, motion)],
            obj => backends[obj.Id],
            outsideParents: [new SceneOutsideParentBinding(childObj.Id, -1, parentObj.Id, 0, Matrix4x4.Identity)],
            cancellationToken: TestContext.Current.CancellationToken)
        {
            ContinueAfterMotionEnd = true
        };

        for (int i = 0; i < 8; i++)
        {
            attached.Advance(1d / 30, TestContext.Current.CancellationToken);
        }

        Assert.Equal(8d, attached.CurrentFrame, 6);
        int parentStepsBefore = backends[parentObj.Id].Steps;
        float childYBefore = attached.GetBoneWorldMatrices(childObj.Id)[1].Translation.Y;

        attached.StabilizePhysicsAtCurrentFrame(4, TestContext.Current.CancellationToken);
        Assert.Equal(parentStepsBefore + 4, backends[parentObj.Id].Steps);
        float childYAfter = attached.GetBoneWorldMatrices(childObj.Id)[1].Translation.Y;
        Assert.True(childYAfter < childYBefore - 0.05f);

        attached.Advance(1d / 30, TestContext.Current.CancellationToken);
        Assert.Equal(9d, attached.CurrentFrame, 6);
        Assert.Equal(parentStepsBefore + 8, backends[parentObj.Id].Steps);
        Assert.True(attached.GetBoneWorldMatrices(childObj.Id)[1].Translation.Y < childYAfter - 0.05f);
    }
}
