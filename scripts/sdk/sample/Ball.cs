// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Formats;

// 全部数据在内存中创建。一个静止动画轨道、一根骨、一片三角形、一个动态球。
internal static class Ball
{
    private static readonly Vector3 Origin = new(0, 8, 0);

    private static PmxVertex Vertex(float x, float y) => new()
    {
        Position = Origin + new Vector3(x, y, 0), Normal = Vector3.UnitZ,
        Uv = default, AdditionalUvs = [], WeightType = PmxVertexWeightType.Bdef1,
        BoneIndices = [0, -1, -1, -1], BoneWeights = [1, 0, 0, 0], EdgeScale = 1
    };

    public static CharacterAnimationController Create()
    {
        var model = new PmxModel
        {
            Header = new PmxHeader
            {
                Version = 2, HeaderDataSize = 8, TextEncoding = PmxTextEncoding.Utf8,
                AdditionalUvCount = 0, VertexIndexSize = 1, TextureIndexSize = 1,
                MaterialIndexSize = 1, BoneIndexSize = 1, MorphIndexSize = 1, RigidBodyIndexSize = 1
            },
            Name = "unit", EnglishName = "", Comment = "", EnglishComment = "",
            Vertices = [Vertex(0, 0), Vertex(1, 0), Vertex(0, 1)], Faces = [new(0, 1, 2)],
            Textures = [], Morphs = [], Joints = [], SoftBodies = [], DisplayFrames = [],
            Materials = [new PmxMaterial
            {
                Name = "flat", EnglishName = "", Diffuse = Vector4.One, Specular = default,
                SpecularPower = 0, Ambient = default, DrawMode = PmxDrawModeFlags.None,
                EdgeColor = default, EdgeSize = 0, TextureIndex = -1, SphereTextureIndex = -1,
                SphereMode = PmxSphereMode.None, ToonMode = PmxToonMode.Separate,
                ToonTextureIndex = -1, Memo = "", FaceVertexCount = 3
            }],
            Bones = [new PmxBone
            {
                Name = "root", EnglishName = "", ParentIndex = -1, Position = Origin,
                DeformDepth = 0, Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate
            }],
            RigidBodies = [new PmxRigidBody
            {
                Name = "ball", EnglishName = "", BoneIndex = 0, Group = 0, CollisionGroup = ushort.MaxValue,
                Shape = PmxRigidBodyShape.Sphere, ShapeSize = new(0.5f), Translation = Origin,
                Rotation = default, Mass = 1, TranslationDamping = 0, RotationDamping = 0,
                Repulsion = 0, Friction = 0, Operation = PmxRigidBodyOperation.Dynamic
            }]
        };
        var motion = new VmdMotion
        {
            ModelName = model.Name, BoneKeyframes = [new VmdBoneKeyframe { BoneName = "root", Frame = 30 }]
        };
        var rest = PmxCharacterLoader.PrepareRestPose(model);
        return new CharacterAnimationController(model, motion, rest.Surface, rest.Outline);
    }
}
