// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Xunit;

namespace Yukiori.Application.Tests;

public sealed class RuntimeSceneActorParityTests
{
    private const double H = CharacterPhysicsSession.FixedStepSeconds;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void NeutralRealtimeInputAndTimelineSessionMatchHandComputedPoseAndMorphs()
    {
        AssertDriverParity(ModelWithKinematicBody(), SharedPhysicsFixture.Motion(4, new(8, 0, 0)).BoneKeyframes,
        [
            new() { MorphName = "lift", Weight = 0 }, new() { MorphName = "lift", Frame = 4, Weight = 1 },
            new() { MorphName = "tint", Weight = 1 }, new() { MorphName = "tint", Frame = 4, Weight = 0 }
        ]);
    }

    [Fact]
    public void VpdKeysFollowTheSameLinearPoseAndMorphTrajectoryOnBothDrivers()
    {
        var model = ModelWithKinematicBody();
        VmdMotion Key(uint frame, float x, float lift) => VpdMotionAdapter.Convert(new VpdPose
        {
            Bones = [new() { BoneName = "root", Translation = new(x, 0, 0) }],
            Morphs =
            [
                new() { Index = 0, MorphName = "lift", Weight = lift },
                new() { Index = 1, MorphName = "tint", Weight = 1 - lift }
            ]
        }, model, frame);

        var start = Key(0, 0, 0);
        var end = Key(4, 8, 1);
        AssertDriverParity(model, [.. start.BoneKeyframes, .. end.BoneKeyframes],
            [.. start.MorphKeyframes, .. end.MorphKeyframes]);
    }

    private static void AssertDriverParity(
        PmxModel model, IReadOnlyList<VmdBoneKeyframe> bones, IReadOnlyList<VmdMorphKeyframe> morphs)
    {
        var motion = new VmdMotion
        {
            BoneKeyframes = bones,
            MorphKeyframes = morphs,
            IkKeyframes = [new() { Visible = true }, new() { Frame = 1, Visible = false }, new() { Frame = 3, Visible = true }],
            CameraKeyframes = [new() { Frame = 40, ViewAngle = 30 }]
        };

        // Path A: Timeline SceneAnimationSession via EditableSceneObject.
        var layout = new SceneCompositionEditor();
        var editable = layout.Add("actor", "actor.pmx", ModelRole.Character, EditedMotionProjectTests.Rest(model));
        var timelineWorld = new KinematicTraceBackend();
        using var timeline = new SceneAnimationSession(
            layout.Objects,
            [new(editable.Id, model, motion, PhysicsEnabled: true)],
            _ => throw new InvalidOperationException("Unexpected independent physics allocation."),
            cancellationToken: Token,
            sharedPhysicsFactory: () => timelineWorld,
            sharedWorldGravity: Vector3.Zero);

        // Path B: Headless 2C single-character CharacterAnimationController (no editor types).
        var restSource = RealtimeRosterActor.PrepareRestSource(model);
        using var character = new CharacterAnimationController(model, motion, restSource.Surface, restSource.Outline!);

        // Path C: Headless RealtimeRosterSession via RealtimeRosterActor (zero EditableSceneObject / SourcePath).
        var realtimeWorld = new KinematicTraceBackend();
        var realtimeActor = new RealtimeRosterActor(Guid.NewGuid(), model, motion);
        using var realtime = new RealtimeRosterSession(realtimeActor, () => realtimeWorld, Vector3.Zero, 0, Token);

        Assert.Equal(4u, timeline.DurationFrames);
        Assert.Equal(4u, character.DurationFrames);
        Assert.Equal(4u, realtime.DurationFrames);

        CheckAll(0);
        AdvanceBoth(1d / 60);
        CheckAll(0.5);
        AdvanceBoth(1d / 30);
        CheckAll(1.5, visible: false);
        AdvanceBoth(2d / 30);
        CheckAll(3.5);
        AdvanceBoth(0.5 / 30);
        CheckAll(4.0);

        // Verify driver boundary: advancing past motion end freezes Timeline at frame 4,
        // while Realtime keeps advancing scene clock & physics steps while holding last local pose.
        long stepsAtEnd = realtime.SharedPhysicsStepCount;
        AdvanceBoth(1d / 30);
        Assert.Equal(4.0, timeline.CurrentFrame);
        Assert.Equal(4.0, Assert.Single(timeline.Actors).LocalFrame);
        Assert.Equal(5.0, realtime.CurrentFrame);
        Assert.Equal(4.0, Assert.Single(realtime.Actors).LocalFrame);
        Assert.True(realtime.SharedPhysicsStepCount > stepsAtEnd);
        Assert.Equal(Matrix4x4.CreateTranslation(8, 0, 0), Assert.Single(realtime.GetBoneWorldMatrices(realtime.Resident)));
        Assert.Equal(new Vector3(8, 4, 0), realtime.Frame.Surface.Snapshot.Vertices[0].Position);

        // Timeline supports integer Seek back to frame 0.
        timeline.Seek(0, Token);
        Assert.Equal(0.0, timeline.CurrentFrame);
        Assert.Equal(Matrix4x4.Identity, Assert.Single(timeline.GetBoneWorldMatrices(editable.Id)));
        Assert.Equal(Vector3.Zero, timeline.Frame.Surface.Snapshot.Vertices[0].Position);

        void AdvanceBoth(double seconds)
        {
            timeline.Advance(seconds, Token);
            realtime.Advance(realtime.Current, seconds, Token);
        }

        void CheckAll(double frame, bool visible = true)
        {
            var charPose = character.SampleAt(frame);
            var tlState = Assert.Single(timeline.Actors);
            var rtState = Assert.Single(realtime.Actors);
            Assert.Equal(frame, timeline.CurrentFrame);
            Assert.Equal(frame, tlState.LocalFrame);
            Assert.Equal(frame, realtime.CurrentFrame);
            Assert.Equal(frame, rtState.LocalFrame);
            Assert.Equal(visible, tlState.Visible);
            Assert.Equal(visible, rtState.Visible);
            Assert.Equal(visible, character.IsVisible);
            Assert.Equal(timeline.SharedPhysicsStepCount, realtime.SharedPhysicsStepCount);

            // Hand-computed analytical expectations over [0, 4]:
            // root moves +2*t along X, vertex 0 rises +t along Y, tint diffuse add fades 1 - t/4.
            float t = (float)frame;
            var expectedRoot = Matrix4x4.CreateTranslation(2 * t, 0, 0);
            var expectedVertex = new Vector3(2 * t, t, 0);
            var expectedTint = new Vector4(1 - t / 4);

            Assert.Equal(expectedRoot, Assert.Single(character.BoneWorldMatrices));
            Assert.Equal(expectedRoot, Assert.Single(timeline.GetBoneWorldMatrices(editable.Id)));
            Assert.Equal(expectedRoot, Assert.Single(realtime.GetBoneWorldMatrices(realtime.Resident)));
            Assert.Equal(expectedTint, character.MorphChannels.TextureFactors[0].Diffuse.Add);
            Assert.Equal(expectedTint, timeline.GetMorphChannels(editable.Id).TextureFactors[0].Diffuse.Add);
            Assert.Equal(expectedVertex, charPose.Surface.Snapshot.Vertices[0].Position);

            var tlSnapshot = timeline.Frame.Surface.Snapshot;
            var rtSnapshot = realtime.Frame.Surface.Snapshot;
            if (visible)
            {
                Assert.Equal(expectedVertex, tlSnapshot.Vertices[0].Position);
                Assert.Equal(expectedVertex, rtSnapshot.Vertices[0].Position);
                Assert.Equal(charPose.Surface.Snapshot.Vertices, tlSnapshot.Vertices);
                Assert.Equal(tlSnapshot.Vertices, rtSnapshot.Vertices);
            }
            else
            {
                Assert.True(tlSnapshot.IsEmpty);
                Assert.True(rtSnapshot.IsEmpty);
            }
        }
    }

    [Fact]
    public void PrepareRestSourceMatchesLegacyRestHelperFieldByField()
    {
        var model = ModelWithKinematicBody();
        var neutral = RealtimeRosterActor.PrepareRestSource(model);
        var legacy = EditedMotionProjectTests.Rest(model);

        Assert.False(neutral.Surface.Snapshot.HasDynamicVertices);
        Assert.Equal(legacy.Surface.Snapshot.Vertices, neutral.Surface.Snapshot.Vertices);
        Assert.Equal(legacy.Surface.Snapshot.Indices, neutral.Surface.Snapshot.Indices);
        Assert.Equal(legacy.Surface.Snapshot.Materials, neutral.Surface.Snapshot.Materials);
        Assert.Equal(legacy.Surface.Snapshot.World, neutral.Surface.Snapshot.World);
        Assert.Equal(legacy.Surface.Snapshot.LightDirection, neutral.Surface.Snapshot.LightDirection);
        Assert.NotNull(neutral.Outline);
        Assert.NotNull(legacy.Outline);
        Assert.Equal(legacy.Outline!.Vertices, neutral.Outline!.Vertices);
        Assert.Equal(legacy.Outline.Materials, neutral.Outline.Materials);
        Assert.Equal(legacy.OutlineOptions, neutral.OutlineOptions);
        Assert.Equal(legacy.Materials, neutral.Materials);

        var appliedNeutral = SceneModelShadingPolicy.Apply(neutral, ModelRole.Character);
        var appliedLegacy = SceneModelShadingPolicy.Apply(legacy, ModelRole.Character);
        Assert.Equal(appliedLegacy.Materials, appliedNeutral.Materials);
    }

    [Fact]
    public void EditableSceneObjectMappingReusesOriginalSourceReference()
    {
        var model = ModelWithKinematicBody();
        var motion = SharedPhysicsFixture.Motion(4, new(8, 0, 0));
        var rest = EditedMotionProjectTests.Rest(model);
        var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2f);
        var position = new Vector3(1.5f, -0.5f, 2.25f);
        var editable = new EditableSceneObject(Guid.NewGuid(), "Miku", "miku.pmx", ModelRole.Character, rest, position, rotation, 1f);
        var detachment = new SceneMotionDetachment([], ["lift"], [], []);
        var binding = new SceneActorMotion(editable.Id, model, motion, IkEnabled: false, MorphsEnabled: false, PhysicsEnabled: true)
        {
            Detachment = detachment
        };

        var actor = editable.ToRealtimeActor(binding);

        Assert.Same(editable.Source, actor.Source);
        Assert.Equal(editable.Id, actor.Id);
        Assert.Equal(editable.Name, actor.Name);
        Assert.Equal(position, actor.Position);
        Assert.Equal(rotation, actor.Rotation);
        Assert.Equal(1f, actor.Scale);
        Assert.False(actor.IkEnabled);
        Assert.False(actor.MorphsEnabled);
        Assert.Same(detachment, actor.Detachment);
        Assert.Equal(editable.World, actor.World);
    }

    [Fact]
    public void NeutralRealtimeActorRejectsInvalidInputsWithConsistentExceptions()
    {
        var validModel = ModelWithKinematicBody();
        var validMotion = SharedPhysicsFixture.Motion(2, new(2, 0, 0));
        int factoryCalls = 0;
        Func<ICharacterPhysicsMutableBackend> countingFactory = () =>
        {
            factoryCalls++;
            return new KinematicTraceBackend();
        };

        // Guid.Empty rejected before backend allocation.
        var emptyId = new RealtimeRosterActor(Guid.Empty, validModel, validMotion);
        Assert.Throws<ArgumentException>(() => new RealtimeRosterSession(emptyId, countingFactory, Vector3.Zero, 0, Token));
        Assert.Equal(0, factoryCalls);

        // Model without rigid bodies rejected.
        var noRigidModel = EditedMotionProjectTests.Model();
        var noRigidActor = new RealtimeRosterActor(Guid.NewGuid(), noRigidModel, validMotion);
        Assert.Throws<ArgumentException>(() => new RealtimeRosterSession(noRigidActor, countingFactory, Vector3.Zero, 0, Token));
        Assert.Equal(0, factoryCalls);

        // Model with soft bodies rejected.
        var softModel = new PmxModel
        {
            Header = validModel.Header, Name = "soft", EnglishName = "", Comment = "", EnglishComment = "",
            Faces = validModel.Faces, Materials = validModel.Materials, Textures = [], DisplayFrames = [],
            Bones = validModel.Bones, Vertices = validModel.Vertices, Morphs = [], Joints = [],
            RigidBodies = validModel.RigidBodies,
            SoftBodies = [new()
            {
                Name = "cloth", EnglishName = "", Type = PmxSoftBodyType.TriMesh, MaterialIndex = 0,
                Group = 0, CollisionGroup = 0, Flags = PmxSoftBodyFlags.None, BLinkLength = 0, ClusterCount = 0,
                TotalMass = 1f, CollisionMargin = 0.05f, AeroModel = 0,
                Config = default, ClusterConfig = default, Iterations = default, MaterialConfig = default,
                Anchors = [], PinVertexIndices = []
            }]
        };
        var softActor = new RealtimeRosterActor(Guid.NewGuid(), softModel, validMotion);
        Assert.Throws<ArgumentException>(() => new RealtimeRosterSession(softActor, countingFactory, Vector3.Zero, 0, Token));
        Assert.Equal(0, factoryCalls);

        // Non-rigid scale (scale = 2) rejected by rigid matrix validation.
        var scaledActor = new RealtimeRosterActor(Guid.NewGuid(), validModel, validMotion, scale: 2f);
        Assert.Throws<ArgumentException>(() => new RealtimeRosterSession(scaledActor, countingFactory, Vector3.Zero, 0, Token));
        Assert.Equal(0, factoryCalls);

        // Non-positive scale and non-unit quaternion rejected by transform validation.
        var zeroScale = new RealtimeRosterActor(Guid.NewGuid(), validModel, validMotion, scale: 0f);
        Assert.Throws<ArgumentOutOfRangeException>(() => new RealtimeRosterSession(zeroScale, countingFactory, Vector3.Zero, 0, Token));
        var badQuat = new RealtimeRosterActor(Guid.NewGuid(), validModel, validMotion, rotation: new Quaternion(2, 0, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RealtimeRosterSession(badQuat, countingFactory, Vector3.Zero, 0, Token));
        Assert.Equal(0, factoryCalls);

        // Dynamic source vertices rejected before backend allocation.
        var baseSource = RealtimeRosterActor.PrepareRestSource(validModel);
        var dynamicSnapshot = baseSource.Surface.Snapshot.WithDeformedVertices(baseSource.Surface.Snapshot.Vertices.ToArray());
        var dynamicSource = new OriginalFrameScene(
            new(dynamicSnapshot, baseSource.Surface.Materials, baseSource.Surface.Profile),
            baseSource.Outline, baseSource.OutlineOptions, materials: baseSource.Materials);
        var dynamicActor = new RealtimeRosterActor(Guid.NewGuid(), validModel, validMotion, source: dynamicSource);
        Assert.Throws<ArgumentException>(() => new RealtimeRosterSession(dynamicActor, countingFactory, Vector3.Zero, 0, Token));
        Assert.Equal(0, factoryCalls);

        // Nameless model + Source == null auto-prepares static rest source and falls back Name to Guid("D").
        var namelessModel = new PmxModel
        {
            Header = validModel.Header, Name = "", EnglishName = "", Comment = "", EnglishComment = "",
            Faces = validModel.Faces, Materials = validModel.Materials, Textures = validModel.Textures, DisplayFrames = [],
            Bones = validModel.Bones, Vertices = validModel.Vertices, Morphs = validModel.Morphs, Joints = [],
            RigidBodies = validModel.RigidBodies, SoftBodies = []
        };
        var namelessId = Guid.NewGuid();
        var namelessActor = new RealtimeRosterActor(namelessId, namelessModel, validMotion, source: null, name: null);
        Assert.Equal(namelessId.ToString("D"), namelessActor.Name);
        Assert.Null(namelessActor.Source);
        Assert.Equal(Quaternion.Identity, namelessActor.Rotation);

        var world = new KinematicTraceBackend();
        using (var session = new RealtimeRosterSession(namelessActor, () => world, Vector3.Zero, 0, Token))
        {
            Assert.Equal(namelessId, session.Resident.ObjectId);
            Assert.Single(session.Actors);
            // Invalid guest rejected on Join without modifying resident or consuming revision.
            var rev = session.Current;
            Assert.Throws<ArgumentException>(() => session.Join(rev, scaledActor, Token));
            Assert.Throws<ArgumentException>(() => session.Join(rev, dynamicActor, Token));
            Assert.Throws<ArgumentOutOfRangeException>(() => session.Join(rev, badQuat, Token));
            Assert.True(session.IsCurrent(rev));
            Assert.Null(session.Guest);
            session.Advance(rev, H, Token);
            Assert.Equal(1, session.SharedPhysicsStepCount);
        }
        Assert.Equal(1, world.Disposals);
        Assert.Equal(world.Added.Order(), world.Removed.Order());
    }

    private static PmxModel ModelWithKinematicBody()
    {
        var tint = MaterialMorphAdapterTests.Offset(0, PmxMaterialMorphOperation.Add, Vector4.Zero)
            with { TextureFactor = Vector4.One };
        var source = MaterialMorphAdapterTests.Model([
            new() { Name = "lift", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Position,
                PositionOffsets = [new(0, new(0, 4, 0))] },
            MaterialMorphAdapterTests.Morph("tint", tint)
        ], rig: true);
        return new PmxModel
        {
            Header = source.Header, Name = source.Name, EnglishName = source.EnglishName,
            Comment = source.Comment, EnglishComment = source.EnglishComment,
            Faces = source.Faces, Materials = source.Materials, Textures = source.Textures,
            DisplayFrames = source.DisplayFrames, Bones = source.Bones, Vertices = source.Vertices,
            Morphs = source.Morphs, Joints = [], SoftBodies = [],
            RigidBodies = [new()
            {
                Name = "root-body", EnglishName = "", BoneIndex = 0, Group = 0, CollisionGroup = 0,
                Shape = PmxRigidBodyShape.Sphere, ShapeSize = new(0.25f), Translation = default, Rotation = default,
                Mass = 1f, TranslationDamping = 0, RotationDamping = 0, Repulsion = 0, Friction = 0,
                Operation = PmxRigidBodyOperation.Static
            }]
        };
    }

    private sealed class KinematicTraceBackend : ICharacterPhysicsMutableBackend
    {
        private readonly Dictionary<int, Matrix4x4> bodies = [];
        private int nextSlot;
        public List<int> Added { get; } = [];
        public List<int> Removed { get; } = [];
        public int Disposals { get; private set; }
        public string Name => "KinematicTrace";
        public IReadOnlyList<string> Diagnostics => [];
        public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> poses) { }
        public void SetGravity(Vector3 gravity) { }
        public int AddBody(PhysicsBodyDefinition body, Matrix4x4 pose)
        {
            int slot = nextSlot++;
            bodies[slot] = pose;
            Added.Add(slot);
            return slot;
        }
        public void RemoveBody(int slot)
        {
            if (!bodies.Remove(slot)) throw new ArgumentOutOfRangeException(nameof(slot));
            Removed.Add(slot);
        }
        public void SetBodyKinematic(int slot, bool kinematic) { }
        public void SetKinematicTarget(int slot, Matrix4x4 pose, float seconds) => bodies[slot] = pose;
        public void ApplyImpulse(int slot, Vector3 linear, Vector3 angular) { }
        public void Step(float seconds) { }
        public Matrix4x4 GetBodyWorldTransform(int slot) => bodies.TryGetValue(slot, out var pose)
            ? pose : throw new ArgumentOutOfRangeException(nameof(slot));
        public void ResetBody(int slot, Matrix4x4 pose) => bodies[slot] = pose;
        public int AddJoint(PhysicsJointDefinition joint, Matrix4x4 a, Matrix4x4 b) => 0;
        public void RemoveJoint(int slot) { }
        public void Dispose() => Disposals++;
    }
}
