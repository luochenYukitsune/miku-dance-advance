// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Reflection;
using Yukiori.Application.MotionEditing;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Xunit;

namespace Yukiori.Application.Tests;

public sealed class ModelVisibilityTests
{
    static CancellationToken Token => TestContext.Current.CancellationToken;
    static ICharacterPhysicsBackend NoPhysics(EditableSceneObject _) => throw new InvalidOperationException("No bodies.");
    static PmxModel Model(bool physics = false)
    {
        var source = EditedMotionProjectTests.Model();
        return new() { Header = source.Header, Name = source.Name, EnglishName = "", Comment = "", EnglishComment = "",
            Vertices = source.Vertices, Faces = source.Faces, Textures = source.Textures, Materials = source.Materials,
            Bones = source.Bones, Morphs = [], DisplayFrames = [], Joints = [], SoftBodies = [],
            RigidBodies = physics ? [new() { Name = "body", EnglishName = "", BoneIndex = 0, Group = 0, CollisionGroup = 0,
                Shape = PmxRigidBodyShape.Sphere, ShapeSize = new(.2f), Translation = Vector3.Zero, Rotation = Vector3.Zero,
                Mass = 1, TranslationDamping = 0, RotationDamping = 0, Repulsion = 0, Friction = 0,
                Operation = PmxRigidBodyOperation.Dynamic }] : [] };
    }
    static VmdMotion Motion(bool hide = true) => new() {
        BoneKeyframes = [new() { BoneName = "root" }, new() { BoneName = "root", Frame = 20, Translation = new(20, 0, 0) }],
        IkKeyframes = hide ? [new() { Frame = 0, Visible = true }, new() { Frame = 5, Visible = false }, new() { Frame = 10, Visible = true }] : [] };
    static (SceneCompositionEditor Layout, EditableSceneObject Actor) Layout(PmxModel model)
    {
        var layout = new SceneCompositionEditor();
        return (layout, layout.Add("actor", "actor.pmx", ModelRole.Character, EditedMotionProjectTests.Rest(model)));
    }

    [Fact]
    public void HiddenActorHasNoGeometryFlagsTexturesOrOutlineAndReappearsAtCurrentPose()
    {
        var model = Model(); var (layout, actor) = Layout(model);
        using var session = new SceneAnimationSession(layout.Objects, [new(actor.Id, model, Motion())], NoPhysics, cancellationToken: Token);
        var original = session.Frame; session.Seek(5, Token); var hidden = session.Frame;
        Assert.Empty(hidden.Surface.Snapshot.Vertices.ToArray()); Assert.Empty(hidden.Surface.Snapshot.Indices.ToArray());
        Assert.Empty(hidden.Surface.Materials); Assert.Empty(hidden.Materials); Assert.Empty(hidden.Surface.Snapshot.Textures);
        Assert.NotNull(hidden.Outline); Assert.Empty(hidden.Outline.Vertices); Assert.Empty(hidden.Outline.Materials);
        Assert.Equal(5, session.CurrentFrame); Assert.Equal(5, session.Actors[0].LocalFrame);
        Assert.False(session.Actors[0].Visible); Assert.True(session.Actors[0].IkEnabled);
        Assert.InRange(Vector3.Distance(new(5, 0, 0), session.GetBoneWorldMatrices(actor.Id)[0].Translation), 0, 1e-4f);
        Assert.Same(hidden, session.Advance(0, Token));
        session.Seek(10, Token);
        Assert.True(session.Actors[0].Visible);
        Assert.Equal(3, session.Frame.Surface.Snapshot.Vertices.Length);
        Assert.InRange(Vector3.Distance(new(10, 0, 0), session.Frame.Surface.Snapshot.Vertices[0].Position), 0, 1e-4f);
        Assert.Equal(3, original.Surface.Snapshot.Vertices.Length); Assert.Empty(hidden.Surface.Snapshot.Vertices.ToArray());
    }

    [Fact]
    public void VisibleSubsetChangesRebuildTopologyInsteadOfReusingTheWrongActor()
    {
        var model = Model(); var (layout, actor) = Layout(model);
        var second = layout.Add("second", "second.pmx", ModelRole.Character, EditedMotionProjectTests.Rest(model));
        layout.SetTransform(second.Id, new(100, 0, 0), Quaternion.Identity, 1);
        var alternate = new VmdMotion { BoneKeyframes = Motion(false).BoneKeyframes,
            IkKeyframes = [new() { Frame = 0, Visible = false }, new() { Frame = 5, Visible = true }, new() { Frame = 10, Visible = false }] };
        using var session = new SceneAnimationSession(layout.Objects,
            [new(actor.Id, model, Motion()), new(second.Id, model, alternate)], NoPhysics, cancellationToken: Token);
        Assert.Equal(3, session.Frame.Surface.Snapshot.Vertices.Length);
        session.Seek(5, Token); Assert.Equal(3, session.Frame.Surface.Snapshot.Vertices.Length);
        Assert.InRange(Vector3.Distance(new(105, 0, 0), session.Frame.Surface.Snapshot.Vertices[0].Position), 0, 1e-4f);
        Assert.Equal(new uint[] { 0, 1, 2 }, session.Frame.Surface.Snapshot.Indices.ToArray());
        session.Seek(10, Token); Assert.InRange(session.Frame.Surface.Snapshot.Vertices[0].Position.X, 9.9999f, 10.0001f);
    }

    [Fact]
    public void HiddenPhysicsContinuesAndReshowDoesNotResetBackend()
    {
        var model = Model(true); var (layout, actor) = Layout(model);
        var backend = new SceneAnimationSessionTests.FallingBackend();
        using var session = new SceneAnimationSession(layout.Objects, [new(actor.Id, model, Motion())], _ => backend, cancellationToken: Token);
        // Use real frame increments: a single five-frame jump intentionally hits MaximumSubsteps=10.
        for (int i = 0; i < 5; i++) session.Advance(1.0 / 30, Token);
        Assert.Equal(20, backend.Steps); Assert.Empty(session.Frame.Surface.Snapshot.Indices.ToArray());
        for (int i = 0; i < 5; i++) session.Advance(1.0 / 30, Token);
        Assert.Equal(40, backend.Steps);
        Assert.Equal(3, session.Frame.Surface.Snapshot.Indices.Length); Assert.Equal(0, backend.DisposeCount);
        Assert.InRange(session.GetBoneWorldMatrices(actor.Id)[0].Translation.Y, -1f / 3 - 1e-5f, -1f / 3 + 1e-5f);
    }

    [Fact]
    public void VisibilityOnlyMotionIsPlayableAndUsesFirstKeyClampThenStepHold()
    {
        var model = Model(); var (layout, actor) = Layout(model);
        var motion = new VmdMotion { IkKeyframes = [new() { Frame = 3, Visible = false }, new() { Frame = 8, Visible = true }] };
        using var session = new SceneAnimationSession(layout.Objects, [new(actor.Id, model, motion)], NoPhysics, cancellationToken: Token);
        Assert.Empty(session.Frame.Surface.Snapshot.Indices.ToArray()); Assert.Equal(8u, session.DurationFrames);
        session.Seek(7, Token); Assert.Empty(session.Frame.Surface.Snapshot.Indices.ToArray());
        session.Seek(8, Token); Assert.Equal(3, session.Frame.Surface.Snapshot.Indices.Length);
        session.Seek(0, Token); Assert.Empty(session.Frame.Surface.Snapshot.Indices.ToArray());
    }

    [Fact]
    public void ClearingHiddenMotionRestoresStaticObjectWithoutChangingOriginalSource()
    {
        var model = Model(); var (layout, actor) = Layout(model);
        using var session = new SceneAnimationSession(layout.Objects, [new(actor.Id, model, Motion())], NoPhysics, cancellationToken: Token);
        session.Seek(6, Token); Assert.Empty(session.Frame.Surface.Snapshot.Indices.ToArray());
        session.ClearMotion(actor.Id);
        Assert.Equal(3, session.Frame.Surface.Snapshot.Indices.Length); Assert.False(session.Actors[0].HasMotion);
        Assert.Equal(Vector3.Zero, session.Frame.Surface.Snapshot.Vertices[0].Position);
        Assert.Equal(3, actor.Source.Surface.Snapshot.Indices.Length);
    }

    [Theory]
    [InlineData(.25)]
    [InlineData(.5)]
    public void NonphysicalSamplingAndAdvancePreserveFractionalBoneTime(double frame)
    {
        var model = Model(); var rest = EditedMotionProjectTests.Rest(model);
        using var controller = new CharacterAnimationController(model, Motion(false), rest.Surface, rest.Outline!);
        var pose = controller.SampleAt(frame);
        Assert.InRange(pose.Surface.Snapshot.Vertices[0].Position.X, (float)frame - 1e-4f, (float)frame + 1e-4f);
        controller.SampleAt(0);
        pose = controller.Advance(frame, frame / 30);
        Assert.InRange(pose.Surface.Snapshot.Vertices[0].Position.X, (float)frame - 1e-4f, (float)frame + 1e-4f);
        var (layout, actor) = Layout(model);
        using var session = new SceneAnimationSession(layout.Objects, [new(actor.Id, model, Motion(false))], NoPhysics, cancellationToken: Token);
        session.Advance(frame / 30, Token);
        Assert.InRange(session.Frame.Surface.Snapshot.Vertices[0].Position.X, (float)frame - 1e-4f, (float)frame + 1e-4f);
        Assert.Equal(frame, session.CurrentFrame);
    }

    [Fact]
    public void VisibilityTrackIsDiscreteLastWinsAndRetainsSnapshotWhenSourceListChanges()
    {
        var source = new List<VmdIkKeyframe> { new() { Frame = 10, Visible = false }, new() { Frame = 5, Visible = true },
            new() { Frame = 10, Visible = true }, new() { Frame = 20, Visible = false } };
        var track = new MmdModelVisibilityTrack(new() { IkKeyframes = source }); source.Clear();
        Assert.True(track.HasTrack); Assert.True(track.Evaluate(0)); Assert.True(track.Evaluate(9.99));
        Assert.True(track.Evaluate(10)); Assert.False(track.Evaluate(20)); Assert.False(track.Evaluate(uint.MaxValue));
        Assert.True(new MmdModelVisibilityTrack(new()).Evaluate(100));
        foreach (double invalid in new[] { -1, double.NaN, double.PositiveInfinity, (double)uint.MaxValue + 1 })
            Assert.Throws<ArgumentOutOfRangeException>(() => track.Evaluate(invalid));
    }

    [Fact]
    public void ExplicitEmptySnapshotStaysValidWithoutWeakeningOrdinaryMeshValidation()
    {
        var camera = SceneCamera.Default with { Eye = new(5, 6, -20) };
        var empty = SceneSnapshot.CreateEmpty(camera, Vector3.UnitY);
        Assert.True(empty.IsEmpty); Assert.Empty(empty.Indices.ToArray()); Assert.Empty(empty.Materials);
        Assert.Equal(camera, empty.Camera); Assert.Equal(Vector3.UnitY, empty.LightDirection);
        var updated = empty.WithDeformedVertices([]).WithMaterials([]).WithLighting(Vector3.UnitX).WithCamera(SceneCamera.Default);
        Assert.True(updated.IsEmpty); Assert.True(updated.HasDynamicVertices);
        var frame = new OriginalFrameScene(new(empty, []), OriginalOutlineData.Empty,
            new(Vector4.Zero, Matrix4x4.Identity, new(0, 0, -10), 30, 1));
        Assert.Empty(frame.Materials); Assert.Empty(frame.Outline!.Vertices);
        Assert.Throws<ArgumentException>(() => new SceneSnapshot([], [], []));
        Assert.Throws<ArgumentException>(() => new OriginalOutlineData([], []));
        Assert.Throws<ArgumentException>(() => SceneSnapshot.CreateEmpty(lightDirection: Vector3.Zero));
        Assert.Throws<ArgumentException>(() => SceneSnapshot.CreateEmpty(camera with { Target = camera.Eye }));
    }

    [Fact]
    public void ControllerGravityChangeForwardsWithoutResettingPoseOrSolver()
    {
        var model = Model(true); var rest = EditedMotionProjectTests.Rest(model);
        using var controller = new CharacterAnimationController(model, Motion(false), rest.Surface, rest.Outline!);
        Assert.Throws<InvalidOperationException>(() => controller.SetGravity(Vector3.UnitY));
        var backend = new GravityBackend(); controller.EnablePhysicsAt(backend, 0);
        controller.Advance(1, 1.0 / 30); int initializations = backend.Initializations, steps = backend.Inner.Steps;
        var pose = controller.BoneWorldMatrices;
        controller.SetGravity(new(1, -2, 3));
        Assert.Equal(new(1, -2, 3), backend.Gravity); Assert.Equal(initializations, backend.Initializations);
        Assert.Same(pose, controller.BoneWorldMatrices); Assert.Equal(steps, backend.Inner.Steps);
        controller.Advance(2, 1.0 / 30); Assert.Equal(steps + 4, backend.Inner.Steps);
    }

    [Fact]
    public void PreFirstKeyframeVisibilityMatchesAcrossTimelineAndRealtimeDrivers()
    {
        var model = Model(physics: true);
        var motion = new VmdMotion
        {
            BoneKeyframes = [new() { BoneName = "root" }, new() { BoneName = "root", Frame = 10, Translation = new(10, 0, 0) }],
            IkKeyframes =
            [
                new() { Frame = 5, Visible = true },
                new() { Frame = 5, Visible = false },
                new() { Frame = 10, Visible = true }
            ]
        };

        var track = new MmdModelVisibilityTrack(motion);
        foreach (double frame in new[] { 0d, 4.5, 5d, 9.5, 10d, 50d })
            Assert.Equal(track.Evaluate(frame), MmdModelVisibilityTrack.Evaluate(motion, frame));
        Assert.False(track.Evaluate(0));
        Assert.False(track.Evaluate(4.5));
        Assert.False(track.Evaluate(5));
        Assert.False(track.Evaluate(9.5));
        Assert.True(track.Evaluate(10));
        Assert.True(MmdModelVisibilityTrack.Evaluate(new VmdMotion(), 0));
        Assert.Throws<ArgumentNullException>(() => MmdModelVisibilityTrack.Evaluate(null!, 0));
        foreach (double invalid in new[] { -1, double.NaN, double.PositiveInfinity, (double)uint.MaxValue + 1 })
            Assert.Throws<ArgumentOutOfRangeException>(() => MmdModelVisibilityTrack.Evaluate(motion, invalid));

        // Timeline driver: SceneAnimationSession seek & advance.
        var (layout, actor) = Layout(model);
        using var timeline = new SceneAnimationSession(layout.Objects, [new(actor.Id, model, motion, PhysicsEnabled: false)], NoPhysics, cancellationToken: Token);
        Assert.False(timeline.Actors[0].Visible);
        Assert.Empty(timeline.Frame.Surface.Snapshot.Indices.ToArray());
        timeline.Seek(4, Token);
        timeline.Advance(0.5 / 30, Token);
        Assert.False(timeline.Actors[0].Visible);
        timeline.Seek(10, Token);
        Assert.True(timeline.Actors[0].Visible);
        Assert.Equal(3, timeline.Frame.Surface.Snapshot.Indices.Length);
        timeline.Seek(0, Token);
        Assert.False(timeline.Actors[0].Visible);

        // Realtime driver: RealtimeRosterSession advance across pre-first-key and post-first-key frames.
        var realtimeActor = new RealtimeRosterActor(Guid.NewGuid(), model, motion);
        using var realtime = new RealtimeRosterSession(
            realtimeActor,
            () => new MutableStubBackend(),
            Vector3.Zero,
            initialFrame: 0,
            cancellationToken: Token);
        Assert.False(realtime.Actors[0].Visible);
        Assert.Empty(realtime.Frame.Surface.Snapshot.Indices.ToArray());
        for (int i = 0; i < 4; i++)
        {
            realtime.Advance(realtime.Current, 1.0 / 30, Token);
            Assert.False(realtime.Actors[0].Visible);
        }
        realtime.Advance(realtime.Current, 1.0 / 30, Token);
        Assert.False(realtime.Actors[0].Visible);
        for (int i = 0; i < 5; i++)
            realtime.Advance(realtime.Current, 1.0 / 30, Token);
        Assert.True(realtime.Actors[0].Visible);
        Assert.Equal(3, realtime.Frame.Surface.Snapshot.Indices.Length);
    }

    [Fact]
    public void PreparedPmmModelVisibleAtClampsBeforeFirstKeyAndUsesLastWins()
    {
        var pmx = Model();
        var pmmModel = new PmmModel
        {
            Index = 0,
            Name = new(0, "actor", []),
            Path = new(0, "actor.pmx", []),
            Visible = true,
            BoneNames = [new(0, "root", [])],
            InitialBoneKeyframes = [new() { RecordIndex = 0, ObjectIndex = 0, Rotation = Quaternion.Identity, Interpolation = Enumerable.Repeat((byte)20, 16).ToArray() }],
            InitialModelKeyframe = new() { RecordIndex = 0, ObjectIndex = 0, NextIndex = 1, Frame = 5, Visible = true },
            ModelKeyframes = [new() { RecordIndex = 1, ObjectIndex = 1, PreviousIndex = 0, Frame = 5, Visible = false }],
            BoneStates = [new(0, Vector3.Zero, Quaternion.Identity, false, false, 0)]
        };
        var converted = PmmMotionAdapter.Convert(pmmModel, pmx);
        var saved = PmmMotionAdapter.ConvertSavedPose(pmmModel, pmx);
        var prepared = new PreparedPmmModel(pmmModel, "actor.pmx", pmx, converted, saved);

        // Both MmdModelVisibilityTrack and PreparedPmmModel.VisibleAt must agree at frame 0 (< first key at frame 5)
        // with same-frame last-wins (Visible=false).
        Assert.False(new MmdModelVisibilityTrack(converted).Evaluate(0));
        Assert.False(prepared.VisibleAt(0));
        Assert.False(prepared.VisibleAt(5));

        var shiftedMotion = new VmdMotion
        {
            IkKeyframes = [new() { Frame = 5, Visible = false }, new() { Frame = 10, Visible = true }]
        };
        var shiftedPrepared = prepared with { Motion = shiftedMotion };
        Assert.False(shiftedPrepared.VisibleAt(0));
        Assert.False(shiftedPrepared.VisibleAt(9));
        Assert.True(shiftedPrepared.VisibleAt(10));
    }

    [Fact]
    public void PmmProjectPlaybackOutsideParentClampsBeforeFirstKeyMatchingControlState()
    {
        var childModel = Model();
        var parentModel = Model();
        byte[] linear = Enumerable.Repeat(new byte[] { 20, 20, 107, 107 }, 4).SelectMany(b => b).ToArray();
        byte[] camLinear = Enumerable.Repeat(new byte[] { 20, 20, 107, 107 }, 6).SelectMany(b => b).ToArray();

        var childPmm = new PmmModel
        {
            Index = 0,
            Name = new(0, "child", []),
            Path = new(0, "child.pmx", []),
            DrawOrderIndex = 0,
            TransformOrderIndex = 0,
            Visible = true,
            BoneNames = [new(0, "root", [])],
            OutsideParentSubjectBoneIndices = [0],
            InitialBoneKeyframes = [new() { RecordIndex = 0, ObjectIndex = 0, Rotation = Quaternion.Identity, Interpolation = linear }],
            InitialModelKeyframe = new() { RecordIndex = 0, ObjectIndex = 0, Frame = 5, Visible = true, OutsideParents = [new(0, 1, 0)] },
            BoneStates = [new(0, Vector3.Zero, Quaternion.Identity, false, false, 0)],
            OutsideParentStates = [new(0, 0, int.MaxValue, new(0, 1, 0))],
            SelectedMorphIndices = [-1, -1, -1, -1],
            LastFrame = 5
        };
        var parentPmm = new PmmModel
        {
            Index = 1,
            Name = new(0, "parent", []),
            Path = new(0, "parent.pmx", []),
            DrawOrderIndex = 1,
            TransformOrderIndex = 1,
            Visible = true,
            BoneNames = [new(0, "root", [])],
            InitialBoneKeyframes = [new() { RecordIndex = 0, ObjectIndex = 0, Translation = new(12, 0, 0), Rotation = Quaternion.Identity, Interpolation = linear }],
            InitialModelKeyframe = new() { RecordIndex = 0, ObjectIndex = 0, Frame = 0, Visible = true },
            BoneStates = [new(0, new(12, 0, 0), Quaternion.Identity, false, false, 0)],
            SelectedMorphIndices = [-1, -1, -1, -1],
            LastFrame = 5
        };
        var document = new PmmDocument
        {
            Version = 2,
            AnsiCodePage = 932,
            OutputWidth = 640,
            OutputHeight = 480,
            CameraFov = 30,
            CurrentFrame = 0,
            PanelStates = new byte[7],
            Models = [childPmm, parentPmm],
            Camera = new() { LookAt = new(0, 10, 0), Position = new(0, 0, -45), Perspective = true, InitialKeyframe = new() { Distance = -45, LookAt = new(0, 10, 0), Fov = 30, Perspective = true, ParentModelIndex = -1, ParentBoneIndex = -1, Interpolation = camLinear } },
            Light = new() { Color = new(0.6f), Direction = new(-0.5f, -1f, -0.5f), InitialKeyframe = new() { Color = new(0.6f), Direction = new(-0.5f, -1f, -0.5f) } },
            Gravity = new() { Acceleration = 9.8f, Direction = -Vector3.UnitY, InitialKeyframe = new() { Acceleration = 9.8f, Direction = -Vector3.UnitY } },
            SelfShadow = new() { Enabled = true, Distance = 0.011f, InitialKeyframe = new() { Mode = 1, Distance = 0.011f } },
            Settings = new() { CameraLookAtModelIndex = -1, CameraLookAtBoneIndex = -1, EdgeColorRgb = [0, 0, 0], UnknownMatrix = new byte[64], PhysicsSimulationMode = 0 }
        };

        // Track sampling and ScenePmmControlState both clamp frame 0 to the first key at frame 5.
        var directKey = PmmMotionAdapter.EvaluateDiscreteKeyframe(childPmm.InitialModelKeyframe, childPmm.ModelKeyframes, 0);
        Assert.Equal(5, directKey.Frame);
        Assert.Equal(1, Assert.Single(directKey.OutsideParents).ModelIndex);
        Assert.Throws<ArgumentOutOfRangeException>(() => PmmMotionAdapter.EvaluateDiscreteKeyframe(childPmm.InitialModelKeyframe, childPmm.ModelKeyframes, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => PmmMotionAdapter.EvaluateDiscreteKeyframe(childPmm.InitialModelKeyframe, childPmm.ModelKeyframes, double.NaN));
        var sampledParent = Assert.Single(PmmTrackSampling.OutsideParentsAt(document, 0, 0));
        Assert.Equal(1, sampledParent.ModelIndex);
        Assert.Equal(0, sampledParent.BoneIndex);

        Guid childId = Guid.NewGuid(), parentId = Guid.NewGuid();
        var controlState = ScenePmmControlState.Create(document, [new(childId, 0, childModel), new(parentId, 1, parentModel)]);
        var controlBinding = Assert.Single(controlState.Sample(0).OutsideParents);
        Assert.Equal(parentId, controlBinding.ParentObjectId);
        Assert.Equal(0, controlBinding.ParentBoneIndex);

        // PmmProjectPlayback must clamp identically at frame 0 rather than dropping slots and throwing.
        var prepared = new List<PreparedPmmModel>
        {
            new(childPmm, "child.pmx", childModel, PmmMotionAdapter.Convert(childPmm, childModel), PmmMotionAdapter.ConvertSavedPose(childPmm, childModel)),
            new(parentPmm, "parent.pmx", parentModel, PmmMotionAdapter.Convert(parentPmm, parentModel), PmmMotionAdapter.ConvertSavedPose(parentPmm, parentModel))
        };
        var plan = (PmmProjectImportPlan)Activator.CreateInstance(
            typeof(PmmProjectImportPlan),
            BindingFlags.Instance | BindingFlags.NonPublic,
            null,
            [document, "outside-pre-first.pmm", prepared, new List<PmmUnresolvedAsset>(), new List<string>()],
            null)!;
        var restScenes = new Dictionary<int, OriginalFrameScene>
        {
            [0] = EditedMotionProjectTests.Rest(childModel),
            [1] = EditedMotionProjectTests.Rest(parentModel)
        };
        using var playback = new PmmProjectPlayback(plan, restScenes, (_, _) => throw new InvalidOperationException("No physics."));
        playback.Seek(0);
        Assert.InRange(Vector3.Distance(new(12, 0, 0), playback.GetBoneWorldTransform(0, 0).Translation), 0, 1e-4f);
    }

    sealed class GravityBackend : ICharacterPhysicsBackend, ICharacterGravityBackend
    {
        public readonly SceneAnimationSessionTests.FallingBackend Inner = new();
        public int Initializations; public Vector3 Gravity;
        public string Name => "gravity forwarding fixture";
        public IReadOnlyList<string> Diagnostics => [];
        public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> input)
        { Initializations++; Inner.Initialize(definition, input); }
        public void SetKinematicTarget(int index, Matrix4x4 world, float seconds) => Inner.SetKinematicTarget(index, world, seconds);
        public Matrix4x4 GetBodyWorldTransform(int index) => Inner.GetBodyWorldTransform(index);
        public void Step(float seconds) => Inner.Step(seconds);
        public void SetGravity(Vector3 acceleration) => Gravity = acceleration;
        public void Dispose() => Inner.Dispose();
    }

    sealed class MutableStubBackend : ICharacterPhysicsMutableBackend
    {
        private readonly Dictionary<int, Matrix4x4> bodies = [];
        private int nextSlot;
        public string Name => "MutableStub";
        public IReadOnlyList<string> Diagnostics => [];
        public void Initialize(CharacterPhysicsDefinition definition, ReadOnlySpan<Matrix4x4> poses) { }
        public void SetGravity(Vector3 gravity) { }
        public int AddBody(PhysicsBodyDefinition body, Matrix4x4 pose) { int slot = nextSlot++; bodies[slot] = pose; return slot; }
        public void RemoveBody(int slot) => bodies.Remove(slot);
        public void SetBodyKinematic(int slot, bool kinematic) { }
        public void SetKinematicTarget(int slot, Matrix4x4 pose, float seconds) => bodies[slot] = pose;
        public void ApplyImpulse(int slot, Vector3 linear, Vector3 angular) { }
        public void Step(float seconds) { }
        public Matrix4x4 GetBodyWorldTransform(int slot) => bodies[slot];
        public void ResetBody(int slot, Matrix4x4 pose) => bodies[slot] = pose;
        public int AddJoint(PhysicsJointDefinition joint, Matrix4x4 a, Matrix4x4 b) => 0;
        public void RemoveJoint(int slot) { }
        public void Dispose() { }
    }
}
