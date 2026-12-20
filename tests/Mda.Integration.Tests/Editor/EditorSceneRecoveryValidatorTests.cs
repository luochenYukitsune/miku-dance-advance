// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Mda.App;
using Yukiori.Application;
using Yukiori.Formats;
using Yukiori.Physics;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class EditorSceneRecoveryValidatorTests
{
    [Fact]
    public void ValidateCameraParent_AllowsUnparentedCamera_WithoutPmmControlsOrActors()
    {
        var saved = CreateRecoverySceneState(
            new PmmCameraPose(Vector3.Zero, Vector3.Zero, -45, 30, true, ParentModelIndex: -1, ParentBoneIndex: -1));

        EditorSceneRecoveryValidator.ValidateCameraParent(saved, pmmControls: null, actors: [], _ => null);
    }

    [Fact]
    public void ValidateCameraParent_RejectsParentedCamera_WhenPmmControlsMissing()
    {
        var saved = CreateRecoverySceneState(
            new PmmCameraPose(Vector3.Zero, Vector3.Zero, -45, 30, true, ParentModelIndex: 0, ParentBoneIndex: 0));

        var error = Assert.Throws<InvalidDataException>(() =>
            EditorSceneRecoveryValidator.ValidateCameraParent(saved, pmmControls: null, actors: [], _ => null));

        Assert.Equal("A recovered parented camera requires its PMM actor and bone provenance.", error.Message);
    }

    [Fact]
    public void ValidateCameraParent_RejectsMissingActor_OutOfRangeBone_AndMissingOrShortTargetModel()
    {
        var model = CreateTwoBoneModel("parent");
        var shortModel = CreateSingleBoneModel("short");
        var objectId = Guid.NewGuid();
        var controls = CreateControls(objectId, model);
        var validActor = new SceneActorMotion(objectId, model, new VmdMotion { ModelName = model.Name });
        var shortActor = new SceneActorMotion(objectId, shortModel, new VmdMotion { ModelName = shortModel.Name });

        var bone1Saved = CreateRecoverySceneState(
            new PmmCameraPose(Vector3.Zero, Vector3.Zero, -45, 30, true, ParentModelIndex: 0, ParentBoneIndex: 1));

        // 1. Valid actor + target model passes.
        EditorSceneRecoveryValidator.ValidateCameraParent(
            bone1Saved,
            controls,
            [validActor],
            id => id == objectId ? model : null);

        // 2. Missing actor in actors list fails with exact message.
        var missingActorError = Assert.Throws<InvalidDataException>(() =>
            EditorSceneRecoveryValidator.ValidateCameraParent(
                bone1Saved,
                controls,
                [],
                id => id == objectId ? model : null));
        Assert.Equal("The recovered camera parent is absent from the project.", missingActorError.Message);

        // 3. Actor model has fewer bones than resolved BoneIndex.
        var shortActorError = Assert.Throws<InvalidDataException>(() =>
            EditorSceneRecoveryValidator.ValidateCameraParent(
                bone1Saved,
                controls,
                [shortActor],
                id => id == objectId ? model : null));
        Assert.Equal("The recovered camera parent is absent from the project.", shortActorError.Message);

        // 4. Target model lookup returns null.
        var missingTargetError = Assert.Throws<InvalidDataException>(() =>
            EditorSceneRecoveryValidator.ValidateCameraParent(
                bone1Saved,
                controls,
                [validActor],
                _ => null));
        Assert.Equal("The recovered camera parent is absent from the project.", missingTargetError.Message);

        // 5. Target model has fewer bones than resolved BoneIndex.
        var shortTargetError = Assert.Throws<InvalidDataException>(() =>
            EditorSceneRecoveryValidator.ValidateCameraParent(
                bone1Saved,
                controls,
                [validActor],
                id => id == objectId ? shortModel : null));
        Assert.Equal("The recovered camera parent is absent from the project.", shortTargetError.Message);
    }

    [Fact]
    public void ValidateRecoveryCameraParent_MatchesInspectorViewModelValidation_ForValidAndInvalidStates()
    {
        var model = CreateTwoBoneModel("actor");
        var asset = EditorProjectWorkspace.CreateModelAsset(model, "actor.pmx", _ => null, TestContext.Current.CancellationToken);
        var composition = new SceneCompositionEditor();
        var item = composition.Add("actor", "actor.pmx", ModelRole.Character, asset.Source, nameFollowsSource: true);
        var controls = CreateControls(item.Id, model);
        var actor = new SceneActorMotion(item.Id, model, new VmdMotion { ModelName = model.Name });
        var sceneMotion = SceneMotionAsset.FromMotion(new VmdMotion
        {
            CameraKeyframes = [new() { Frame = 0, Interest = new(0, 10, 0), Distance = -45, ViewAngle = 30 }]
        }, "scene.vmd");

        using var session = new SceneProjectSession(
            composition,
            new SceneLightingEditor(),
            [actor],
            new NoPhysics(),
            new ProjectSettings(),
            sceneMotion: sceneMotion,
            pmmControls: controls);

        var actors = session.CaptureAuthoredContent().Motions;
        var inspector = new EditorSceneInspectorViewModel();
        inspector.SetPmmCameraContext(session);

        var validSaved = CreateRecoverySceneState(
            new PmmCameraPose(Vector3.Zero, Vector3.Zero, -45, 30, true, ParentModelIndex: 0, ParentBoneIndex: 1));
        EditorSceneRecoveryValidator.ValidateRecoveryCameraParent(validSaved, session, actors);
        inspector.ValidateRecoveryContext(validSaved, actors);

        var unparentedSaved = CreateRecoverySceneState(
            new PmmCameraPose(Vector3.Zero, Vector3.Zero, -45, 30, true, ParentModelIndex: -1, ParentBoneIndex: -1));
        EditorSceneRecoveryValidator.ValidateRecoveryCameraParent(unparentedSaved, session, actors);
        inspector.ValidateRecoveryContext(unparentedSaved, actors);

        var missingActorSaved = CreateRecoverySceneState(
            new PmmCameraPose(Vector3.Zero, Vector3.Zero, -45, 30, true, ParentModelIndex: 0, ParentBoneIndex: 1));
        var validatorErr = Assert.Throws<InvalidDataException>(() =>
            EditorSceneRecoveryValidator.ValidateRecoveryCameraParent(missingActorSaved, session, []));
        var inspectorErr = Assert.Throws<InvalidDataException>(() =>
            inspector.ValidateRecoveryContext(missingActorSaved, []));
        Assert.Equal(inspectorErr.Message, validatorErr.Message);
    }

    private static EditorRecoverySceneState CreateRecoverySceneState(PmmCameraPose cameraPose) => new()
    {
        CurrentFrame = 0,
        SceneSelectionIndex = 0,
        CameraPose = cameraPose,
        LightPose = new PmmLightPose(new Vector3(0.6f, 0.6f, 0.6f), new Vector3(-0.5f, -1f, 0.5f)),
        CameraDraft = false,
        LightDraft = false,
        CenterX = 0m, CenterY = 0m, CenterZ = 0m,
        RotationX = 0m, RotationY = 0m, RotationZ = 0m,
        Distance = -45m, Fov = 30m, Perspective = true,
        ColorR = 0.6m, ColorG = 0.6m, ColorB = 0.6m, Intensity = 1m,
        DirectionX = -0.5m, DirectionY = -1m, DirectionZ = 0.5m
    };

    private static PmxModel CreateTwoBoneModel(string name)
    {
        var template = EditorRecoveryPmaIntegrationTests.Model();
        var baseBone = template.Bones[0];
        return new PmxModel
        {
            Header = template.Header,
            Name = name,
            EnglishName = "",
            Comment = "",
            EnglishComment = "",
            Vertices = template.Vertices,
            Faces = template.Faces,
            Textures = [],
            Materials = template.Materials,
            Bones =
            [
                new PmxBone { Name = "root", EnglishName = "root", Position = Vector3.Zero, ParentIndex = -1, DeformDepth = 0, Flags = baseBone.Flags },
                new PmxBone { Name = "head", EnglishName = "head", Position = Vector3.UnitY, ParentIndex = 0, DeformDepth = 0, Flags = baseBone.Flags }
            ],
            Morphs = [],
            DisplayFrames = [],
            RigidBodies = [],
            Joints = [],
            SoftBodies = []
        };
    }

    private static PmxModel CreateSingleBoneModel(string name)
    {
        var full = CreateTwoBoneModel(name);
        return new PmxModel
        {
            Header = full.Header,
            Name = name,
            EnglishName = "",
            Comment = "",
            EnglishComment = "",
            Vertices = full.Vertices,
            Faces = full.Faces,
            Textures = [],
            Materials = full.Materials,
            Bones = [full.Bones[0]],
            Morphs = [],
            DisplayFrames = [],
            RigidBodies = [],
            Joints = [],
            SoftBodies = []
        };
    }

    private static ScenePmmControlState CreateControls(Guid objectId, PmxModel model)
    {
        byte[] boneCurve = [20, 20, 107, 107, 20, 20, 107, 107, 20, 20, 107, 107, 20, 20, 107, 107];
        byte[] camCurve = [20, 107, 20, 107, 20, 107, 20, 107, 20, 107, 20, 107, 20, 107, 20, 107, 20, 107, 20, 107, 20, 107, 20, 107];
        var pmmModel = new PmmModel
        {
            Index = 0,
            DrawOrderIndex = 0,
            TransformOrderIndex = 0,
            Visible = true,
            Name = new(0, model.Name, []),
            Path = new(0, "actor.pmx", []),
            BoneNames = model.Bones.Select(b => new PmmString(0, b.Name, [])).ToArray(),
            SelectedMorphIndices = [-1, -1, -1, -1],
            InitialBoneKeyframes = model.Bones.Select((_, i) => new PmmBoneKeyframe
            {
                RecordIndex = i,
                ObjectIndex = i,
                NextIndex = 0,
                Rotation = Quaternion.Identity,
                Interpolation = boneCurve
            }).ToArray(),
            BoneKeyframes = [],
            BoneStates = model.Bones.Select((_, i) => new PmmBoneState(i, Vector3.Zero, Quaternion.Identity, false, false, 0)).ToArray(),
            OutsideParentSubjectBoneIndices = [],
            InitialModelKeyframe = new() { Visible = true, OutsideParents = [], NextIndex = 0 },
            ModelKeyframes = [],
            OutsideParentStates = []
        };
        var doc = new PmmDocument
        {
            Version = 2,
            AnsiCodePage = 932,
            PanelStates = new byte[7],
            Models = [pmmModel],
            Accessories = [],
            OutputWidth = 96,
            OutputHeight = 72,
            CameraFov = 30,
            CurrentFrame = 0,
            Light = new() { Color = Vector3.One, Direction = -Vector3.UnitY, InitialKeyframe = new() { Color = Vector3.One, Direction = -Vector3.UnitY } },
            Settings = new() { CameraLookAtModelIndex = -1, CameraLookAtBoneIndex = -1, EdgeColorRgb = new int[3], UnknownMatrix = new byte[64], PreferredFps = 30 },
            Camera = new()
            {
                Position = new(0, 0, -45),
                Perspective = true,
                InitialKeyframe = new() { Distance = -45, Fov = 30, Perspective = true, ParentModelIndex = 0, ParentBoneIndex = 1, Interpolation = camCurve }
            }
        };
        return ScenePmmControlState.Create(doc, [new(objectId, 0, model)]);
    }

    private sealed class NoPhysics : IProjectPhysicsBackendProvider
    {
        public ICharacterPhysicsBackend CreateIndependent(ProjectPhysicsSettings settings, EditableSceneObject item)
            => throw new InvalidOperationException("The fixture has no physics bodies.");
        public ICharacterPhysicsMutableBackend CreateShared(ProjectPhysicsSettings settings)
            => throw new InvalidOperationException("The fixture has no physics bodies.");
    }
}
