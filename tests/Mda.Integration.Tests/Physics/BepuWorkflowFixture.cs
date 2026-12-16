// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Formats;

namespace Mda.Integration.Tests;

// An authored root drives the upper sphere, with a dynamic child and an optional pinned cloth patch.
internal static class BepuWorkflowFixture
{
    internal static PmxModel Model(bool cloth = false, bool near = false, float spring = 0)
    {
        Vector3[] points = [new(0, 4, 0), new(1, 4, 0), new(0, 4, 1)];
        return new PmxModel
        {
            Name = "dancer", EnglishName = "", Comment = "", EnglishComment = "",
            Header = new() { Version = 2.1f, HeaderDataSize = 8, TextEncoding = PmxTextEncoding.Utf8,
                AdditionalUvCount = 0, VertexIndexSize = 1, TextureIndexSize = 1, MaterialIndexSize = 1,
                BoneIndexSize = 1, MorphIndexSize = 1, RigidBodyIndexSize = 1 },
            Bones = [Bone("root", -1, Vector3.Zero), Bone("tip", 0, new(0, 2, 0))],
            Vertices = points.Select(p => new PmxVertex { Position = p, Normal = Vector3.UnitY,
                Uv = Vector2.Zero, AdditionalUvs = [], WeightType = PmxVertexWeightType.Bdef1,
                BoneIndices = [0, -1, -1, -1], BoneWeights = [1, 0, 0, 0], EdgeScale = 1 }).ToArray(),
            Faces = [new(0, 2, 1)], Textures = [], Materials = [new() { Name = "cloth", EnglishName = "",
                Diffuse = Vector4.One, Specular = Vector3.Zero, SpecularPower = 1, Ambient = Vector3.Zero,
                DrawMode = PmxDrawModeFlags.None, EdgeColor = Vector4.Zero, EdgeSize = 0, TextureIndex = -1,
                SphereTextureIndex = -1, SphereMode = PmxSphereMode.None, ToonMode = PmxToonMode.Separate,
                ToonTextureIndex = -1, Memo = "", FaceVertexCount = 3 }],
            RigidBodies = [Body("root", 0, new(0, 3, 0), PmxRigidBodyOperation.Static),
                Body("tip", 1, new(0, 2, 0), PmxRigidBodyOperation.Dynamic)],
            Joints = [new() { Name = "pendulum", EnglishName = "", Type = PmxJointType.SpringDof6,
                RigidBodyAIndex = 0, RigidBodyBIndex = 1, Translation = new(0, 3, 0), Rotation = Vector3.Zero,
                TranslationLowerLimit = Vector3.Zero, TranslationUpperLimit = Vector3.Zero,
                RotationLowerLimit = new(-.8f), RotationUpperLimit = new(.8f),
                SpringTranslationFactor = Vector3.Zero, SpringRotationFactor = new(spring, 0, 0) }],
            SoftBodies = cloth ? [new() { Name = "cloth", EnglishName = "", Type = PmxSoftBodyType.TriMesh,
                MaterialIndex = 0, Group = 0, CollisionGroup = ushort.MaxValue, Flags = PmxSoftBodyFlags.None,
                BLinkLength = 2, ClusterCount = 0, TotalMass = 1, CollisionMargin = .02f, AeroModel = 0,
                Config = new(1, .01f, 0, 0, 0, 0, .2f, 0, 1, .1f, 1, .7f),
                ClusterConfig = new(1, .1f, .5f, .5f, .5f, .5f), Iterations = new(0, 4, 0, 4),
                MaterialConfig = new(1, 1, 1), Anchors = near ? [new(1, 1, true)] : [], PinVertexIndices = [0] }] : [],
            DisplayFrames = [], Morphs = []
        };
    }

    private static PmxBone Bone(string name, int parent, Vector3 position) => new()
    {
        Name = name, EnglishName = "", ParentIndex = parent, DeformDepth = 0, Position = position,
        Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate | PmxBoneFlags.Visible
    };

    private static PmxRigidBody Body(string name, int bone, Vector3 position, PmxRigidBodyOperation operation) => new()
    {
        Name = name, EnglishName = "", BoneIndex = bone, Translation = position, Rotation = Vector3.Zero,
        Operation = operation, Shape = PmxRigidBodyShape.Sphere, ShapeSize = new(.15f), Mass = 1,
        Group = 0, CollisionGroup = ushort.MaxValue, TranslationDamping = .1f, RotationDamping = .1f,
        Repulsion = 0, Friction = .4f
    };

    internal static SceneMotionAsset TurnJumpAndCrouch()
    {
        static VmdBoneKeyframe Key(uint frame, Vector3 translation, float yaw, float pitch = 0) => new()
        {
            Frame = frame, BoneName = "root", Translation = translation,
            Rotation = Quaternion.CreateFromYawPitchRoll(yaw, pitch, 0)
        };
        return SceneMotionAsset.FromMotion(new VmdMotion
        {
            ModelName = "dancer", BoneKeyframes = [
                Key(0, Vector3.Zero, 0), Key(8, new(.5f, 0, 0), 1.2f),
                Key(16, new(1, 0, 0), 2.8f), Key(22, new(1, -.7f, 0), 3, .25f),
                Key(30, new(1.5f, 2, 0), 3), Key(40, new(2, -.65f, 0), 3, .3f),
                Key(48, new(2, 0, 0), 3), Key(60, Vector3.Zero, 0)]
        }, "turn-jump-crouch.vmd");
    }
}
