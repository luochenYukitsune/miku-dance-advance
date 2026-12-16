// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Formats;

// 两个内存夹具共用单骨、单材质和 BDEF1 权重。回跳用 SDK 示例的动态球。
internal static class Ball
{
    private static readonly Vector3 Origin = new(0, 8, 0);

    private static PmxVertex Vertex(float x, float y, Vector2 uv = default) => new()
    {
        Position = Origin + new Vector3(x, y, 0), Normal = Vector3.UnitZ,
        Uv = uv, AdditionalUvs = [], WeightType = PmxVertexWeightType.Bdef1,
        BoneIndices = [0, -1, -1, -1], BoneWeights = [1, 0, 0, 0], EdgeScale = 1
    };

    public static PmxModel Create() => Model(
        [Vertex(0, 0), Vertex(1, 0), Vertex(0, 1)], [new(0, 1, 2)],
        [new PmxRigidBody
        {
            Name = "ball", EnglishName = "", BoneIndex = 0, Group = 0, CollisionGroup = ushort.MaxValue,
            Shape = PmxRigidBodyShape.Sphere, ShapeSize = new(0.5f), Translation = Origin,
            Rotation = default, Mass = 1, TranslationDamping = 0, RotationDamping = 0,
            Repulsion = 0, Friction = 0, Operation = PmxRigidBodyOperation.Dynamic
        }], []);

    public static PmxModel CreatePoseGrid(int triangles)
    {
        static PmxVertex GridVertex(int x, int y) => Vertex(x, y, new(x / 4096f, y));

        var vertices = new PmxVertex[3 * triangles];
        var faces = new PmxTriangle[triangles];
        for (int t = 0; t < triangles; t++)
        {
            int i = 3 * t, x = 2 * t;
            vertices[i] = GridVertex(x, 0);
            vertices[i + 1] = GridVertex(x + 1, 0);
            vertices[i + 2] = GridVertex(x, 1);
            faces[t] = new(i, i + 1, i + 2);
        }
        return Model(vertices, faces, [], [new()
        {
            Name = "lift", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Position,
            PositionOffsets = [new(vertices.Length - 1, Vector3.UnitZ)]
        }]);
    }

    private static PmxModel Model(PmxVertex[] vertices, PmxTriangle[] faces, PmxRigidBody[] bodies, PmxMorph[] morphs)
    {
        return new PmxModel
        {
            Header = new PmxHeader
            {
                Version = 2, HeaderDataSize = 8, TextEncoding = PmxTextEncoding.Utf8,
                AdditionalUvCount = 0, VertexIndexSize = vertices.Length <= 256 ? 1 : 4, TextureIndexSize = 1,
                MaterialIndexSize = 1, BoneIndexSize = 1, MorphIndexSize = 1, RigidBodyIndexSize = 1
            },
            Name = "unit", EnglishName = "", Comment = "", EnglishComment = "",
            Vertices = vertices, Faces = faces,
            Textures = [], Morphs = morphs, Joints = [], SoftBodies = [], DisplayFrames = [],
            Materials = [new PmxMaterial
            {
                Name = "flat", EnglishName = "", Diffuse = Vector4.One, Specular = default,
                SpecularPower = 0, Ambient = default, DrawMode = PmxDrawModeFlags.None,
                EdgeColor = default, EdgeSize = 0, TextureIndex = -1, SphereTextureIndex = -1,
                SphereMode = PmxSphereMode.None, ToonMode = PmxToonMode.Separate,
                ToonTextureIndex = -1, Memo = "", FaceVertexCount = faces.Length * 3
            }],
            Bones = [new PmxBone
            {
                Name = "root", EnglishName = "", ParentIndex = -1, Position = Origin,
                DeformDepth = 0, Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate
            }],
            RigidBodies = bodies
        };
    }
}
