// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Linq;
using System.Numerics;
using Yukiori.Formats;

// Two spheres and a single six-axis joint, as in BepuWorkflowFixture.Model().
internal static class Pendulum
{
    private static PmxBone Bone(string name, int parent, float y) => new()
    {
        Name = name, EnglishName = "", ParentIndex = parent, DeformDepth = 0, Position = new(0, y, 0),
        Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate | PmxBoneFlags.Visible
    };

    private static PmxRigidBody Sphere(string name, int bone, float y, PmxRigidBodyOperation mode) => new()
    {
        Name = name, EnglishName = "", BoneIndex = bone, Translation = new(0, y, 0), Rotation = default,
        Operation = mode, Shape = PmxRigidBodyShape.Sphere, ShapeSize = new(.15f), Mass = 1,
        Group = 0, CollisionGroup = ushort.MaxValue, TranslationDamping = .1f, RotationDamping = .1f,
        Repulsion = 0, Friction = .4f
    };

    private static PmxVertex Point(float x, float y) => new()
    {
        Position = new(x, y, 0), Normal = -Vector3.UnitZ, Uv = default, AdditionalUvs = [],
        WeightType = PmxVertexWeightType.Bdef1, BoneIndices = [0, -1, -1, -1], BoneWeights = [1, 0, 0, 0], EdgeScale = 1
    };

    public static PmxModel Model() => new()
    {
        Name = "dancer", EnglishName = "", Comment = "", EnglishComment = "",
        Header = new() { Version = 2.1f, HeaderDataSize = 8, TextEncoding = PmxTextEncoding.Utf8,
            AdditionalUvCount = 0, VertexIndexSize = 1, TextureIndexSize = 1, MaterialIndexSize = 1,
            BoneIndexSize = 1, MorphIndexSize = 1, RigidBodyIndexSize = 1 },
        Bones = [Bone("root", -1, 0), Bone("tip", 0, 2)],
        RigidBodies = [Sphere("root", 0, 3, PmxRigidBodyOperation.Static), Sphere("tip", 1, 2, PmxRigidBodyOperation.Dynamic)],
        Joints = [new()
        {
            Name = "pendulum", EnglishName = "", Type = PmxJointType.SpringDof6,
            RigidBodyAIndex = 0, RigidBodyBIndex = 1, Translation = new(0, 3, 0), Rotation = default,
            TranslationLowerLimit = default, TranslationUpperLimit = default,
            RotationLowerLimit = new(-.8f), RotationUpperLimit = new(.8f),
            SpringTranslationFactor = default, SpringRotationFactor = default
        }],
        Vertices = [Point(-1, 3), Point(1, 3), Point(0, 5)], Faces = [new(0, 2, 1)],
        Textures = [], DisplayFrames = [], SoftBodies = [],
        Materials = [new()
        {
            Name = "flat", EnglishName = "", Diffuse = Vector4.One, Specular = default, SpecularPower = 1,
            Ambient = default, DrawMode = PmxDrawModeFlags.BothFaces, EdgeColor = default, EdgeSize = 0,
            TextureIndex = -1, SphereTextureIndex = -1, SphereMode = PmxSphereMode.None,
            ToonMode = PmxToonMode.Separate, ToonTextureIndex = -1, Memo = "", FaceVertexCount = 3
        }],
        Morphs = [new()
        {
            Name = "lift", EnglishName = "", ControlPanel = 1, Type = PmxMorphType.Position,
            PositionOffsets = [new(0, new(0, .25f, 0))]
        }]
    };

    public static VmdMotion Motion()
    {
        var keys = Enumerable.Range(0, 281);
        return new()
        {
            ModelName = "dancer",
            BoneKeyframes = keys.Select(i => new VmdBoneKeyframe
            {
                BoneName = "root", Frame = (uint)(15 * i), Translation = new(.25f * (i % 2), 0, 0),
                Rotation = Quaternion.Identity,
                Interpolation = Enumerable.Range(0, 64).Select(j => (byte)(j % 16 < 8 ? 20 : 107)).ToArray()
            }).ToArray(),
            MorphKeyframes = keys.Select(i => new VmdMorphKeyframe
                { MorphName = "lift", Frame = (uint)(15 * i), Weight = i % 2 }).ToArray()
        };
    }
}
