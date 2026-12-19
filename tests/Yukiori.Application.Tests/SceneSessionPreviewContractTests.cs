// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Reflection;
using System.Runtime.ExceptionServices;
using Yukiori.Animation;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Physics;
using Xunit;

namespace Yukiori.Application.Tests;

[Collection("PreviewAppContextSwitches")]
public sealed class SceneSessionPreviewContractTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public void AdvancePreviewSetsPendingPreviewLeavesAndPreservesPublishedSnapshotAcrossHalfStepRemainder()
    {
        var (session, oracle, driver, leaf, _, leafController) = CreatePairFixture();
        using (session)
        using (oracle)
        {
            Assert.False(session.HasPendingPreviewLeaves);
            var initialTexture = PublishedTextureSource(session);
            var initialLeafBones = leafController.BoneWorldMatrices;

            // Split a 1/30s frame across a half fixed-step (1/240s) plus 7/240s to verify
            // preview deferral preserves half-step remainder parity with immediate Advance.
            double halfStep = CharacterPhysicsSession.FixedStepSeconds * 0.5;
            double remainder = (1.0 / 30.0) - halfStep;
            AdvancePreview(session, halfStep);
            AdvancePreview(session, remainder);
            oracle.Advance(halfStep, Token);
            oracle.Advance(remainder, Token);

            Assert.True(session.HasPendingPreviewLeaves);
            Assert.Equal(oracle.CurrentFrame, session.CurrentFrame);
            Assert.Equal(oracle.SharedPhysicsStepCount, session.SharedPhysicsStepCount);
            Assert.Same(initialTexture, PublishedTextureSource(session));
            Assert.Same(initialLeafBones, leafController.BoneWorldMatrices);

            session.FlushPendingPreviewLeaves(Token);
            Assert.False(session.HasPendingPreviewLeaves);
            Assert.NotSame(initialLeafBones, leafController.BoneWorldMatrices);
            AssertParity(oracle, session, driver.Id, leaf.Id);
        }
    }

    [Fact]
    public void ExplicitSkipEntriesDoNotCompletePendingPreviewLeaves()
    {
        var (session, _, _, leaf, _, leafController) = CreatePairFixture(withPmmCameraParent: true);
        using (session)
        {
            var initialTexture = PublishedTextureSource(session);
            var initialLeafBones = leafController.BoneWorldMatrices;
            AdvancePreview(session, 1.0 / 30.0);
            Assert.True(session.HasPendingPreviewLeaves);

            int completedLeaves = 0;
            SetPreviewLeafObserver(session, _ => completedLeaves++);
            try
            {
                Assert.Same(initialTexture, PublishedTextureSource(session));

                var materials = CaptureMaterialInputs(session, leaf.Id, Token);
                Assert.Equal(1.0, materials.SourceFrame);

                var save = CaptureSaveSnapshot(session);
                Assert.NotNull(save);

                var updatedLighting = new SceneLightingSnapshot(
                    [new NativeSceneLight(Guid.NewGuid(), "key", SceneLightKind.Directional, Vector3.Zero, Quaternion.Identity, Vector3.One, 1.5f)]);
                UpdateLighting(session, updatedLighting, Token);

                var (cameraParentId, cameraParentBone) = ResolveCameraParentIdentity(session);
                Assert.Equal(leaf.Id, cameraParentId);
                Assert.Equal(0, cameraParentBone);

                Assert.Equal(0, completedLeaves);
                Assert.True(session.HasPendingPreviewLeaves);
                Assert.Same(initialLeafBones, leafController.BoneWorldMatrices);
            }
            finally { SetPreviewLeafObserver(session, null); }

            session.FlushPendingPreviewLeaves(Token);
            Assert.False(session.HasPendingPreviewLeaves);
            Assert.NotSame(initialLeafBones, leafController.BoneWorldMatrices);
            Assert.Single(session.Frame.Lighting!.Lights);
        }
    }

    [Fact]
    public void FlushPendingPreviewLeavesSupportsPreCancellationIsIdempotentAndMatchesOracle()
    {
        var (session, oracle, driver, leaf, _, leafController) = CreatePairFixture();
        using (session)
        using (oracle)
        {
            var initialLeafBones = leafController.BoneWorldMatrices;
            AdvancePreview(session, 1.0 / 30.0);
            oracle.Advance(1.0 / 30.0, Token);
            Assert.True(session.HasPendingPreviewLeaves);

            using var preCanceled = new CancellationTokenSource();
            preCanceled.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() => session.FlushPendingPreviewLeaves(preCanceled.Token));
            Assert.False(session.IsFaulted);
            Assert.Null(session.FaultCause);
            Assert.True(session.HasPendingPreviewLeaves);
            Assert.Same(initialLeafBones, leafController.BoneWorldMatrices);

            int completions = 0;
            SetPreviewLeafObserver(session, _ => completions++);
            try
            {
                session.FlushPendingPreviewLeaves(Token);
                Assert.False(session.HasPendingPreviewLeaves);
                Assert.Equal(1, completions);

                // A second flush is a clean no-op.
                session.FlushPendingPreviewLeaves(Token);
                Assert.Equal(1, completions);
            }
            finally { SetPreviewLeafObserver(session, null); }

            AssertParity(oracle, session, driver.Id, leaf.Id);
        }
    }

    [Theory]
    [InlineData("Frame")]
    [InlineData("Actors")]
    [InlineData("GetFrame")]
    [InlineData("GetBoneWorldMatrices")]
    [InlineData("GetMorphChannels")]
    [InlineData("ResolveLightParentTransform")]
    [InlineData("CaptureSourceFrame")]
    [InlineData("CaptureSelectedBoneWorldMatrices")]
    [InlineData("CaptureSelectedBoneWorldMatricesEmpty")]
    [InlineData("CaptureExportModelPoses")]
    [InlineData("TryCaptureActorPluginEvaluation")]
    [InlineData("CameraParentTransform")]
    [InlineData("ResolveCameraParentTransform")]
    [InlineData("Camera")]
    public void CompatibleReadEntriesCompletePendingPreviewLeavesAndClearPendingState(string entryName)
    {
        bool needsPmmCamera = entryName is "CameraParentTransform" or "ResolveCameraParentTransform" or "Camera";
        var (session, oracle, driver, leaf, _, leafController) = CreatePairFixture(withPmmCameraParent: needsPmmCamera);
        using (session)
        using (oracle)
        {
            var initialLeafBones = leafController.BoneWorldMatrices;
            AdvancePreview(session, 1.0 / 30.0);
            oracle.Advance(1.0 / 30.0, Token);
            Assert.True(session.HasPendingPreviewLeaves);

            switch (entryName)
            {
                case "Frame":
                    _ = session.Frame;
                    break;
                case "Actors":
                    _ = session.Actors;
                    break;
                case "GetFrame":
                    _ = GetFrame(session, Token);
                    break;
                case "GetBoneWorldMatrices":
                    _ = session.GetBoneWorldMatrices(leaf.Id);
                    break;
                case "GetMorphChannels":
                    _ = session.GetMorphChannels(leaf.Id);
                    break;
                case "ResolveLightParentTransform":
                    _ = session.ResolveLightParentTransform(new SceneLightParent(leaf.Id, 0));
                    break;
                case "CaptureSourceFrame":
                    _ = CaptureSourceFrame(session, leaf.Id);
                    break;
                case "CaptureSelectedBoneWorldMatrices":
                    _ = CaptureSelectedBoneWorldMatrices(session, leaf.Id, [0]);
                    break;
                case "CaptureSelectedBoneWorldMatricesEmpty":
                    _ = CaptureSelectedBoneWorldMatrices(session, leaf.Id, []);
                    break;
                case "CaptureExportModelPoses":
                    _ = CaptureExportModelPoses(session);
                    break;
                case "TryCaptureActorPluginEvaluation":
                    Assert.True(TryCaptureActorPluginEvaluation(session, leaf.Id));
                    break;
                case "CameraParentTransform":
                    Assert.NotNull(session.CameraParentTransform);
                    break;
                case "ResolveCameraParentTransform":
                    Assert.NotNull(session.ResolveCameraParentTransform(session.CameraPose!.Value));
                    break;
                case "Camera":
                    Assert.NotNull(session.Camera);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(entryName), entryName, null);
            }

            Assert.False(session.HasPendingPreviewLeaves);
            Assert.NotSame(initialLeafBones, leafController.BoneWorldMatrices);
            AssertParity(oracle, session, driver.Id, leaf.Id);
        }
    }

    [Fact]
    public void CameraShortCircuitsWithoutCompletionWhenCameraPoseIsNull()
    {
        var (session, _, _, _, _, leafController) = CreatePairFixture(withPmmCameraParent: false);
        using (session)
        {
            var initialLeafBones = leafController.BoneWorldMatrices;
            AdvancePreview(session, 1.0 / 30.0);
            Assert.True(session.HasPendingPreviewLeaves);
            Assert.Null(session.CameraPose);
            Assert.Null(session.Camera);
            Assert.True(session.HasPendingPreviewLeaves);
            Assert.Same(initialLeafBones, leafController.BoneWorldMatrices);
        }
    }

    [Fact]
    public void CancellationAfterLeafSamplingStartsLocksIsFaultedPreservesOldSnapshotAndRecoversOnSeek()
    {
        var (session, oracle, driver, leaf, _, _) = CreatePairFixture();
        using (session)
        using (oracle)
        using (var cancellation = new CancellationTokenSource())
        {
            var lastGoodFrame = session.Frame;
            var lastGoodActors = session.Actors;

            AdvancePreview(session, 1.0 / 30.0);
            Assert.True(session.HasPendingPreviewLeaves);

            SetPreviewLeafObserver(session, _ => cancellation.Cancel());
            try
            {
                Assert.ThrowsAny<OperationCanceledException>(() => session.FlushPendingPreviewLeaves(cancellation.Token));
            }
            finally { SetPreviewLeafObserver(session, null); }

            Assert.True(session.IsFaulted);
            Assert.IsAssignableFrom<OperationCanceledException>(session.FaultCause);
            Assert.True(session.HasPendingPreviewLeaves);

            int unexpectedCompletions = 0;
            SetPreviewLeafObserver(session, _ => unexpectedCompletions++);
            try
            {
                Assert.Same(lastGoodFrame, session.Frame);
                Assert.Same(lastGoodActors, session.Actors);
                Assert.False(TryCaptureActorPluginEvaluation(session, leaf.Id));
                Assert.Equal(0, unexpectedCompletions);

                var flushError = Assert.Throws<InvalidOperationException>(() => session.FlushPendingPreviewLeaves(Token));
                Assert.Same(session.FaultCause, flushError.InnerException);
                Assert.Throws<InvalidOperationException>(() => ResolveCameraParentIdentity(session));
                Assert.Throws<InvalidOperationException>(() => CaptureSaveSnapshot(session));

                // Lighting envelope updates stay allowed on a faulted session without clearing IsFaulted.
                var nextLighting = new SceneLightingSnapshot(
                    [new NativeSceneLight(Guid.NewGuid(), "fill", SceneLightKind.Directional, Vector3.Zero, Quaternion.Identity, Vector3.One, 0.5f)]);
                UpdateLighting(session, nextLighting, Token);
                Assert.True(session.IsFaulted);
            }
            finally { SetPreviewLeafObserver(session, null); }

            // Seek is the sole recovery path: clears IsFaulted and pending preview leaves,
            // then next actual solved step matches a fresh oracle from frame 0.
            session.Seek(0, Token);
            Assert.False(session.IsFaulted);
            Assert.Null(session.FaultCause);
            Assert.False(session.HasPendingPreviewLeaves);

            session.Advance(1.0 / 30.0, Token);
            oracle.Advance(1.0 / 30.0, Token);
            AssertParity(oracle, session, driver.Id, leaf.Id);
        }
    }

    [Theory]
    [InlineData("Flush")]
    [InlineData("Frame")]
    [InlineData("Actors")]
    public void DeferredEvaluationFaultLocksIsFaultedPreservesOldSnapshotAndRecoversOnSeek(string trigger)
    {
        var (session, oracle, driver, leaf, _, _) = CreatePairFixture();
        using (session)
        using (oracle)
        {
            var lastGoodFrame = session.Frame;
            var lastGoodActors = session.Actors;

            AdvancePreview(session, 1.0 / 30.0);
            Assert.True(session.HasPendingPreviewLeaves);

            var injected = new InvalidOperationException("deferred preview evaluation fault");
            SetPreviewLeafObserver(session, _ => throw injected);
            try
            {
                Exception caught = trigger switch
                {
                    "Flush" => Assert.Throws<InvalidOperationException>(() => session.FlushPendingPreviewLeaves(Token)),
                    "Frame" => Assert.Throws<InvalidOperationException>(() => _ = session.Frame),
                    "Actors" => Assert.Throws<InvalidOperationException>(() => _ = session.Actors),
                    _ => throw new ArgumentOutOfRangeException(nameof(trigger), trigger, null)
                };
                Assert.Same(injected, caught);
            }
            finally { SetPreviewLeafObserver(session, null); }

            Assert.True(session.IsFaulted);
            Assert.Same(injected, session.FaultCause);
            Assert.True(session.HasPendingPreviewLeaves);

            int unexpectedCompletions = 0;
            SetPreviewLeafObserver(session, _ => unexpectedCompletions++);
            try
            {
                Assert.Same(lastGoodFrame, session.Frame);
                Assert.Same(lastGoodActors, session.Actors);
                Assert.Equal(0, unexpectedCompletions);

                var guarded = Assert.Throws<InvalidOperationException>(() => session.FlushPendingPreviewLeaves(Token));
                Assert.Same(injected, guarded.InnerException);
                Assert.Throws<InvalidOperationException>(() => session.Advance(1.0 / 30.0, Token));
                Assert.Throws<InvalidOperationException>(() => CaptureMaterialInputs(session, leaf.Id, Token));
            }
            finally { SetPreviewLeafObserver(session, null); }

            session.Seek(0, Token);
            Assert.False(session.IsFaulted);
            Assert.Null(session.FaultCause);
            Assert.False(session.HasPendingPreviewLeaves);

            session.Advance(1.0 / 30.0, Token);
            oracle.Advance(1.0 / 30.0, Token);
            AssertParity(oracle, session, driver.Id, leaf.Id);
        }
    }

    [Fact]
    public void DisposedSessionRejectsPendingPreviewInspectionAndFlush()
    {
        var (session, oracle, _, _, _, _) = CreatePairFixture();
        using (oracle)
        {
            AdvancePreview(session, 1.0 / 30.0);
            Assert.True(session.HasPendingPreviewLeaves);
            session.Dispose();

            Assert.Throws<ObjectDisposedException>(() => _ = session.HasPendingPreviewLeaves);
            Assert.Throws<ObjectDisposedException>(() => session.FlushPendingPreviewLeaves(Token));
        }
    }

    private static (SceneAnimationSession Session, SceneAnimationSession Oracle,
        EditableSceneObject Driver, EditableSceneObject Leaf,
        CharacterAnimationController DriverController, CharacterAnimationController LeafController)
        CreatePairFixture(bool withPmmCameraParent = false)
    {
        var model = PreviewContractModel();
        var rest = SharedPhysicsFixture.Rest(model);
        var layout = new SceneCompositionEditor();
        var driver = layout.Add("driver", "preview-driver.pmx", ModelRole.Character, rest);
        var leaf = layout.Add("leaf", "preview-leaf.pmx", ModelRole.Character, rest);
        var motion = PreviewContractMotion();
        var motions = new[]
        {
            new SceneActorMotion(driver.Id, model, motion, PhysicsEnabled: true),
            new SceneActorMotion(leaf.Id, model, motion, PhysicsEnabled: false)
        };
        ScenePmmControlState? controls = withPmmCameraParent ? CreateCameraParentControls([driver, leaf], model) : null;

        var session = new SceneAnimationSession(layout.Objects, motions, _ => new TrackingSharedBackend(),
            sharedPhysicsFactory: () => new TrackingSharedBackend(), pmmControls: controls, cancellationToken: Token);
        var oracle = new SceneAnimationSession(layout.Objects, motions, _ => new TrackingSharedBackend(),
            sharedPhysicsFactory: () => new TrackingSharedBackend(), pmmControls: controls, cancellationToken: Token);
        return (session, oracle, driver, leaf, ControllerAt(session, 0), ControllerAt(session, 1));
    }

    private static void AssertParity(SceneAnimationSession expected, SceneAnimationSession actual, Guid driverId, Guid leafId)
    {
        Assert.Equal(expected.CurrentFrame, actual.CurrentFrame);
        Assert.Equal(expected.SharedPhysicsStepCount, actual.SharedPhysicsStepCount);
        Assert.Equal(expected.GetBoneWorldMatrices(driverId), actual.GetBoneWorldMatrices(driverId));
        Assert.Equal(expected.GetBoneWorldMatrices(leafId), actual.GetBoneWorldMatrices(leafId));
        Assert.Equal(expected.Actors.Count, actual.Actors.Count);
        for (int i = 0; i < expected.Actors.Count; i++)
        {
            Assert.Equal(expected.Actors[i].ObjectId, actual.Actors[i].ObjectId);
            Assert.Equal(expected.Actors[i].LocalFrame, actual.Actors[i].LocalFrame);
            Assert.Equal(expected.Actors[i].Visible, actual.Actors[i].Visible);
        }
        var expectedVerts = expected.Frame.Surface.Snapshot.Vertices.ToArray();
        var actualVerts = actual.Frame.Surface.Snapshot.Vertices.ToArray();
        Assert.Equal(expectedVerts.Length, actualVerts.Length);
        for (int i = 0; i < expectedVerts.Length; i++)
            Assert.Equal(expectedVerts[i].Position, actualVerts[i].Position);
    }

    private static PmxModel PreviewContractModel()
    {
        var basic = SharedPhysicsFixture.Model(PmxRigidBodyOperation.Dynamic);
        return new()
        {
            Header = basic.Header,
            Name = basic.Name,
            EnglishName = "",
            Comment = "",
            EnglishComment = "",
            Textures = basic.Textures,
            Faces = basic.Faces,
            Materials = basic.Materials,
            DisplayFrames = [],
            Joints = [],
            SoftBodies = [],
            RigidBodies = basic.RigidBodies,
            Bones = basic.Bones,
            Vertices = basic.Vertices,
            Morphs =
            [
                new()
                {
                    Name = "tint",
                    EnglishName = "",
                    ControlPanel = 4,
                    Type = PmxMorphType.Material,
                    MaterialOffsets =
                    [
                        new(-1, PmxMaterialMorphOperation.Add, new(0.1f), new(0.2f), 0.3f, Vector3.Zero, Vector4.Zero, 0,
                            new(0.2f), new(0.3f), new(0.4f))
                    ]
                }
            ]
        };
    }

    private static VmdMotion PreviewContractMotion() => new()
    {
        BoneKeyframes =
        [
            new() { BoneName = "root", Frame = 0 },
            new() { BoneName = "root", Frame = 16, Translation = new(2f, 1f, -0.5f) }
        ],
        MorphKeyframes =
        [
            new() { MorphName = "tint", Frame = 0, Weight = 0.1f },
            new() { MorphName = "tint", Frame = 16, Weight = 0.9f }
        ]
    };

    private static ScenePmmControlState CreateCameraParentControls(EditableSceneObject[] actors, PmxModel model)
    {
        PmmString S(string value) => new(0, value, []);
        byte[] linear = Enumerable.Repeat(new byte[] { 20, 20, 107, 107 }, 4).SelectMany(value => value).ToArray();
        var models = actors.Select((actor, i) => new PmmModel
        {
            Index = (byte)i,
            Name = S(actor.Name),
            Path = S("actor" + i + ".pmx"),
            BoneNames = model.Bones.Select(bone => S(bone.Name)).ToArray(),
            SelectedMorphIndices = [-1, -1, -1, -1],
            Visible = true,
            LastFrame = 1,
            OutsideParentSubjectBoneIndices = [],
            OutsideParentStates = [],
            InitialBoneKeyframes = model.Bones.Select((_, index) => new PmmBoneKeyframe
            {
                ObjectIndex = index,
                Rotation = Quaternion.Identity,
                Interpolation = linear
            }).ToArray(),
            InitialModelKeyframe = new() { Visible = true, OutsideParents = [] },
            BoneStates = model.Bones.Select((_, index) => new PmmBoneState(index, Vector3.Zero, Quaternion.Identity, false, false, 0)).ToArray()
        }).ToArray();

        var document = new PmmDocument
        {
            AnsiCodePage = 932,
            PanelStates = new byte[7],
            OutputWidth = 640,
            OutputHeight = 480,
            CameraFov = 30,
            Models = models,
            Camera = new()
            {
                InitialKeyframe = new()
                {
                    Interpolation = new byte[24],
                    Fov = 30,
                    Distance = 20,
                    ParentModelIndex = 1,
                    ParentBoneIndex = 0
                }
            },
            Settings = new()
            {
                PhysicsSimulationMode = 1,
                EdgeColorRgb = [0, 0, 0],
                UnknownMatrix = new byte[64],
                SelectionTrailerFlag = 0
            },
            Gravity = new() { InitialKeyframe = new() { Acceleration = 1, Direction = -Vector3.UnitY } }
        };
        return ScenePmmControlState.Create(document, actors.Select((actor, index) => new ScenePmmActorSource(actor.Id, (byte)index, model)));
    }

    private static CharacterAnimationController ControllerAt(SceneAnimationSession session, int index)
    {
        var entries = (Array)typeof(SceneAnimationSession).GetField("entries", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(session)!;
        object entry = entries.GetValue(index)!;
        return (CharacterAnimationController)entry.GetType().GetProperty("Controller")!.GetValue(entry)!;
    }

    private static void SetPreviewLeafObserver(SceneAnimationSession session, Action<Guid>? observer)
        => typeof(SceneAnimationSession).GetField("PreviewLeafObserverForTesting", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(session, observer);

    private static void AdvancePreview(SceneAnimationSession session, double elapsedSeconds)
        => InvokeInternal(session, "AdvancePreview", [elapsedSeconds, Token]);

    private static SceneSnapshot PublishedTextureSource(SceneAnimationSession session)
        => (SceneSnapshot)typeof(SceneAnimationSession).GetProperty("PublishedTextureSource", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(session)!;

    private static OriginalFrameScene GetFrame(SceneAnimationSession session, CancellationToken token)
        => (OriginalFrameScene)InvokeInternal(session, "GetFrame", [token])!;

    private static SceneObjectMaterialInputs CaptureMaterialInputs(SceneAnimationSession session, Guid objectId, CancellationToken token)
        => (SceneObjectMaterialInputs)InvokeInternal(session, "CaptureMaterialInputs", [objectId, token])!;

    private static object CaptureSaveSnapshot(SceneAnimationSession session)
        => InvokeInternal(session, "CaptureSaveSnapshot", [])!;

    private static void UpdateLighting(SceneAnimationSession session, SceneLightingSnapshot lighting, CancellationToken token)
        => InvokeInternal(session, "UpdateLighting", [lighting, token]);

    private static (Guid? ObjectId, int? BoneIndex) ResolveCameraParentIdentity(SceneAnimationSession session)
        => ((Guid? ObjectId, int? BoneIndex))InvokeInternal(session, "ResolveCameraParentIdentity", [])!;

    private static object CaptureSourceFrame(SceneAnimationSession session, Guid objectId)
        => InvokeInternal(session, "CaptureSourceFrame", [objectId])!;

    private static Dictionary<int, Matrix4x4> CaptureSelectedBoneWorldMatrices(SceneAnimationSession session, Guid objectId, IReadOnlyList<int> boneIndices)
        => (Dictionary<int, Matrix4x4>)InvokeInternal(session, "CaptureSelectedBoneWorldMatrices", [objectId, boneIndices])!;

    private static IReadOnlyList<OfflineExportModelPose> CaptureExportModelPoses(SceneAnimationSession session)
        => (IReadOnlyList<OfflineExportModelPose>)InvokeInternal(session, "CaptureExportModelPoses", [null])!;

    private static bool TryCaptureActorPluginEvaluation(SceneAnimationSession session, Guid objectId)
    {
        var method = typeof(SceneAnimationSession).GetMethod("TryCaptureActorPluginEvaluation", BindingFlags.NonPublic | BindingFlags.Instance)!;
        object?[] args = [objectId, null];
        try { return (bool)method.Invoke(session, args)!; }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        { ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw; }
    }

    private static object? InvokeInternal(SceneAnimationSession session, string name, object?[] args)
    {
        var method = typeof(SceneAnimationSession).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!;
        try { return method.Invoke(session, args); }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        { ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw; }
    }
}
