// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Yukiori.Formats.Tests.Pmx.Editing;

internal static class PmxStructureEditTestFixtures
{
    public static PmxModel LoadRichPmx21Fixture(out byte[] originalBytes)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "rich-w1-uv4.pmx");
        originalBytes = File.ReadAllBytes(path);
        using var stream = new MemoryStream(originalBytes, writable: false);
        return PmxReader.Read(stream);
    }

    /// <summary>
    /// Creates a clean, deterministic synthetic PMX model with 4 vertices (BDEF1/BDEF2/BDEF4/SDEF),
    /// 2 triangles, 2 materials, 5 bones (Root -> Torso -> Arm -> Hand + separate IK effector),
    /// 4 morphs (Position, Bone, Material, Group), 1 display frame, 2 rigid bodies, and 1 joint.
    /// </summary>
    public static PmxModel CreateSyntheticModel(
        float version = 2.0f,
        PmxTextEncoding encoding = PmxTextEncoding.Utf8,
        int boneIndexSize = 1,
        int morphIndexSize = 1,
        int rigidBodyIndexSize = 1)
    {
        var header = new PmxHeader
        {
            Version = version,
            HeaderDataSize = 8,
            TextEncoding = encoding,
            AdditionalUvCount = 0,
            VertexIndexSize = 1,
            TextureIndexSize = 1,
            MaterialIndexSize = 1,
            BoneIndexSize = boneIndexSize,
            MorphIndexSize = morphIndexSize,
            RigidBodyIndexSize = rigidBodyIndexSize,
        };

        PmxVertex[] vertices =
        [
            new PmxVertex
            {
                Position = new Vector3(0f, 0f, 0f),
                Normal = Vector3.UnitY,
                Uv = new Vector2(0f, 0f),
                AdditionalUvs = Array.Empty<Vector4>(),
                WeightType = PmxVertexWeightType.Bdef1,
                BoneIndices = [0, -1, -1, -1],
                BoneWeights = [1f, 0f, 0f, 0f],
                EdgeScale = 1f,
            },
            new PmxVertex
            {
                Position = new Vector3(1f, 0f, 0f),
                Normal = Vector3.UnitY,
                Uv = new Vector2(1f, 0f),
                AdditionalUvs = Array.Empty<Vector4>(),
                WeightType = PmxVertexWeightType.Bdef2,
                BoneIndices = [0, 1, -1, -1],
                BoneWeights = [0.75f, 0.25f, 0f, 0f],
                EdgeScale = 1f,
            },
            new PmxVertex
            {
                Position = new Vector3(1f, 1f, 0f),
                Normal = Vector3.UnitY,
                Uv = new Vector2(1f, 1f),
                AdditionalUvs = Array.Empty<Vector4>(),
                WeightType = PmxVertexWeightType.Bdef4,
                BoneIndices = [0, 1, 2, 3],
                BoneWeights = [0.4f, 0.3f, 0.2f, 0.1f],
                EdgeScale = 1f,
            },
            new PmxVertex
            {
                Position = new Vector3(0f, 1f, 0f),
                Normal = Vector3.UnitY,
                Uv = new Vector2(0f, 1f),
                AdditionalUvs = Array.Empty<Vector4>(),
                WeightType = PmxVertexWeightType.Sdef,
                BoneIndices = [1, 2, -1, -1],
                BoneWeights = [0.625f, 0.375f, 0f, 0f],
                SdefC = new Vector3(0.5f, 0.5f, 0f),
                SdefR0 = new Vector3(0.25f, 0.5f, 0f),
                SdefR1 = new Vector3(0.75f, 0.5f, 0f),
                EdgeScale = 1f,
            },
        ];

        PmxTriangle[] faces =
        [
            new PmxTriangle(0, 1, 2),
            new PmxTriangle(0, 2, 3),
        ];

        PmxMaterial[] materials =
        [
            new PmxMaterial
            {
                Name = "Body",
                EnglishName = "Body",
                Diffuse = new Vector4(1f, 1f, 1f, 1f),
                Specular = new Vector3(0.2f, 0.2f, 0.2f),
                SpecularPower = 8f,
                Ambient = new Vector3(0.5f, 0.5f, 0.5f),
                DrawMode = PmxDrawModeFlags.BothFaces,
                EdgeColor = new Vector4(0f, 0f, 0f, 1f),
                EdgeSize = 1f,
                TextureIndex = -1,
                SphereTextureIndex = -1,
                SphereMode = PmxSphereMode.None,
                ToonMode = PmxToonMode.Common,
                ToonTextureIndex = 0,
                Memo = "",
                FaceVertexCount = 3,
            },
            new PmxMaterial
            {
                Name = "Trim",
                EnglishName = "Trim",
                Diffuse = new Vector4(0.2f, 0.4f, 0.8f, 1f),
                Specular = new Vector3(0.4f, 0.4f, 0.4f),
                SpecularPower = 16f,
                Ambient = new Vector3(0.2f, 0.2f, 0.3f),
                DrawMode = PmxDrawModeFlags.DrawEdge,
                EdgeColor = new Vector4(0f, 0f, 0f, 1f),
                EdgeSize = 0.5f,
                TextureIndex = -1,
                SphereTextureIndex = -1,
                SphereMode = PmxSphereMode.None,
                ToonMode = PmxToonMode.Common,
                ToonTextureIndex = 1,
                Memo = "",
                FaceVertexCount = 3,
            },
        ];

        PmxBone[] bones =
        [
            new PmxBone
            {
                Name = "Root",
                EnglishName = "Root",
                Position = new Vector3(0f, 0f, 0f),
                ParentIndex = -1,
                DeformDepth = 0,
                Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate | PmxBoneFlags.Visible | PmxBoneFlags.AllowControl,
                PositionOffset = new Vector3(0f, 1f, 0f),
            },
            new PmxBone
            {
                Name = "Torso",
                EnglishName = "Torso",
                Position = new Vector3(0f, 1f, 0f),
                ParentIndex = 0,
                DeformDepth = 0,
                Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.Visible | PmxBoneFlags.AllowControl,
                PositionOffset = new Vector3(0f, 1f, 0f),
            },
            new PmxBone
            {
                Name = "Arm",
                EnglishName = "Arm",
                Position = new Vector3(1f, 1f, 0f),
                ParentIndex = 1,
                DeformDepth = 0,
                Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.Visible | PmxBoneFlags.AllowControl,
                PositionOffset = new Vector3(1f, 0f, 0f),
            },
            new PmxBone
            {
                Name = "Hand",
                EnglishName = "Hand",
                Position = new Vector3(2f, 1f, 0f),
                ParentIndex = 2,
                DeformDepth = 0,
                Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.Visible,
                PositionOffset = new Vector3(0.5f, 0f, 0f),
            },
            new PmxBone
            {
                Name = "HandIK",
                EnglishName = "HandIK",
                Position = new Vector3(2f, 1f, 0f),
                ParentIndex = 0,
                DeformDepth = 1,
                Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate | PmxBoneFlags.Visible | PmxBoneFlags.AllowControl | PmxBoneFlags.Ik,
                PositionOffset = new Vector3(0f, 0.25f, 0f),
                IkTargetBoneIndex = 3,
                IkIterationCount = 20,
                IkLimit = 0.5f,
                IkLinks = [new PmxIkLink(2, true, new Vector3(-1f, -0.5f, -0.5f), new Vector3(1f, 0.5f, 0.5f)), new PmxIkLink(1, false, default, default)],
            },
        ];

        PmxMorph[] morphs =
        [
            new PmxMorph
            {
                Name = "SmilePos",
                EnglishName = "SmilePos",
                ControlPanel = 3,
                Type = PmxMorphType.Position,
                PositionOffsets = [new PmxMorph.PositionOffset(1, new Vector3(0f, 0.25f, 0f))],
            },
            new PmxMorph
            {
                Name = "ArmLift",
                EnglishName = "ArmLift",
                ControlPanel = 4,
                Type = PmxMorphType.Bone,
                BoneOffsets = [new PmxMorph.BoneOffset(2, new Vector3(0f, 0.5f, 0f), Quaternion.Identity)],
            },
            new PmxMorph
            {
                Name = "DimBody",
                EnglishName = "DimBody",
                ControlPanel = 4,
                Type = PmxMorphType.Material,
                MaterialOffsets =
                [
                    new PmxMorph.MaterialOffset(
                        0,
                        PmxMaterialMorphOperation.Multiply,
                        new Vector4(0.5f, 0.5f, 0.5f, 1f),
                        Vector3.One,
                        1f,
                        Vector3.One,
                        Vector4.One,
                        1f,
                        Vector4.One,
                        Vector4.One,
                        Vector4.One),
                ],
            },
            new PmxMorph
            {
                Name = "ComboGroup",
                EnglishName = "ComboGroup",
                ControlPanel = 2,
                Type = PmxMorphType.Group,
                GroupOffsets =
                [
                    new PmxMorph.GroupOffset(0, 0.5f),
                    new PmxMorph.GroupOffset(1, 1.0f),
                ],
            },
        ];

        PmxDisplayFrame[] displayFrames =
        [
            new PmxDisplayFrame
            {
                Name = "Root",
                EnglishName = "Root",
                Type = PmxDisplayFrameType.Special,
                Targets =
                [
                    new PmxDisplayTarget(PmxDisplayTargetType.Bone, 0),
                    new PmxDisplayTarget(PmxDisplayTargetType.Morph, 0),
                    new PmxDisplayTarget(PmxDisplayTargetType.Morph, 2),
                    new PmxDisplayTarget(PmxDisplayTargetType.Morph, 3),
                ],
            },
        ];

        PmxRigidBody[] rigidBodies =
        [
            new PmxRigidBody
            {
                Name = "TorsoBody",
                EnglishName = "TorsoBody",
                BoneIndex = 1,
                Group = 0,
                CollisionGroup = 0xFFFF,
                Shape = PmxRigidBodyShape.Box,
                ShapeSize = new Vector3(0.5f, 1.0f, 0.3f),
                Translation = new Vector3(0f, 1f, 0f),
                Rotation = Vector3.Zero,
                Mass = 0f,
                TranslationDamping = 0f,
                RotationDamping = 0f,
                Repulsion = 0f,
                Friction = 0.5f,
                Operation = PmxRigidBodyOperation.Static,
            },
            new PmxRigidBody
            {
                Name = "ArmBody",
                EnglishName = "ArmBody",
                BoneIndex = 2,
                Group = 1,
                CollisionGroup = 0xFFFD,
                Shape = PmxRigidBodyShape.Capsule,
                ShapeSize = new Vector3(0.25f, 0.8f, 0f),
                Translation = new Vector3(1f, 1f, 0f),
                Rotation = Vector3.Zero,
                Mass = 1.5f,
                TranslationDamping = 0.2f,
                RotationDamping = 0.3f,
                Repulsion = 0.1f,
                Friction = 0.4f,
                Operation = PmxRigidBodyOperation.Dynamic,
            },
        ];

        PmxJoint[] joints =
        [
            new PmxJoint
            {
                Name = "ShoulderJoint",
                EnglishName = "ShoulderJoint",
                Type = PmxJointType.SpringDof6,
                RigidBodyAIndex = 0,
                RigidBodyBIndex = 1,
                Translation = new Vector3(0.5f, 1f, 0f),
                Rotation = Vector3.Zero,
                TranslationLowerLimit = new Vector3(-0.1f, -0.1f, -0.1f),
                TranslationUpperLimit = new Vector3(0.1f, 0.1f, 0.1f),
                RotationLowerLimit = new Vector3(-0.5f, -0.5f, -0.5f),
                RotationUpperLimit = new Vector3(0.5f, 0.5f, 0.5f),
                SpringTranslationFactor = new Vector3(10f, 10f, 10f),
                SpringRotationFactor = new Vector3(5f, 5f, 5f),
            },
        ];

        return new PmxModel
        {
            Header = header,
            Name = "SyntheticChar",
            EnglishName = "SyntheticChar",
            Comment = "Unit test model",
            EnglishComment = "Unit test model",
            Vertices = vertices,
            Faces = faces,
            Textures = Array.Empty<string>(),
            Materials = materials,
            Bones = bones,
            Morphs = morphs,
            DisplayFrames = displayFrames,
            RigidBodies = rigidBodies,
            Joints = joints,
            SoftBodies = Array.Empty<PmxSoftBody>(),
        };
    }

    private static readonly JsonSerializerOptions SnapshotJsonOptions = new()
    {
        IncludeFields = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    public static string SerializeJson(PmxModel model) => JsonSerializer.Serialize(model, SnapshotJsonOptions);
}
