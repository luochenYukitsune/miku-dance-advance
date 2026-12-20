// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Application;
using Yukiori.Formats;
using Yukiori.Physics.Bepu;
using Xunit;

namespace Mda.Integration.Tests;

public sealed class MotionTransitionBepuPlaybackTests
{
    private static PmxModel TwoBoneBepuModel()
    {
        PmxBone Bone(string name, Vector3 pos) => new()
        {
            Name = name,
            EnglishName = "",
            Position = pos,
            ParentIndex = -1,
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
            Name = "bepu-transition-cancel",
            EnglishName = "",
            Comment = "",
            EnglishComment = "",
            Textures = [],
            Faces = [new(0, 1, 2)],
            Materials =
            [
                new()
                {
                    Name = "tri",
                    EnglishName = "",
                    Diffuse = Vector4.One,
                    Specular = Vector3.Zero,
                    SpecularPower = 1,
                    Ambient = Vector3.Zero,
                    DrawMode = PmxDrawModeFlags.None,
                    EdgeColor = Vector4.Zero,
                    EdgeSize = 0,
                    TextureIndex = -1,
                    SphereTextureIndex = -1,
                    SphereMode = PmxSphereMode.None,
                    ToonMode = PmxToonMode.Separate,
                    ToonTextureIndex = -1,
                    Memo = "",
                    FaceVertexCount = 3
                }
            ],
            Bones = [Bone("root", Vector3.Zero), Bone("dangle", new(0, 10, 0))],
            Vertices =
            [
                Vertex(0, Vector3.Zero),
                Vertex(1, new(0, 10, 0)),
                Vertex(0, Vector3.UnitY)
            ],
            Morphs = [],
            DisplayFrames = [],
            RigidBodies =
            [
                new()
                {
                    Name = "root-kinematic",
                    EnglishName = "",
                    BoneIndex = 0,
                    Group = 0,
                    CollisionGroup = 0,
                    Shape = PmxRigidBodyShape.Sphere,
                    ShapeSize = new(.2f),
                    Translation = Vector3.Zero,
                    Rotation = Vector3.Zero,
                    Mass = 1,
                    TranslationDamping = 0,
                    RotationDamping = 0,
                    Repulsion = 0,
                    Friction = 0,
                    Operation = PmxRigidBodyOperation.Static
                },
                new()
                {
                    Name = "dangle-dynamic",
                    EnglishName = "",
                    BoneIndex = 1,
                    Group = 1,
                    CollisionGroup = 0,
                    Shape = PmxRigidBodyShape.Sphere,
                    ShapeSize = new(.2f),
                    Translation = new(0, 10, 0),
                    Rotation = Vector3.Zero,
                    Mass = 1,
                    TranslationDamping = 0,
                    RotationDamping = 0,
                    Repulsion = 0,
                    Friction = 0,
                    Operation = PmxRigidBodyOperation.Dynamic
                }
            ],
            Joints = [],
            SoftBodies = []
        };
    }

    private static VmdMotion RootRamp(uint endFrame, float endX, float startX = 0) => new()
    {
        BoneKeyframes =
        [
            new() { BoneName = "root", Frame = 0, Translation = new(startX, 0, 0), Rotation = Quaternion.Identity },
            new() { BoneName = "root", Frame = endFrame, Translation = new(endX, 0, 0), Rotation = Quaternion.Identity }
        ]
    };

    private static CharacterAnimationController LoadActor(PmxModel model, VmdMotion motion)
    {
        using var pmx = new MemoryStream(PmxWriter.ToBytes(model));
        using var vmd = new MemoryStream(VmdWriter.ToBytes(motion));
        return PmxCharacterLoader.Load(pmx, vmd);
    }

    [Fact]
    public void RealBepuPhysicsContinuesUninterruptedTrajectoryAfterTransitionCancelPastBaseDuration()
    {
        var model = TwoBoneBepuModel();
        var baseMotion = RootRamp(8, 8);
        var targetMotion = RootRamp(8, 20, startX: 20);

        using var candidate = LoadActor(model, baseMotion);
        using var control = LoadActor(model, baseMotion);

        candidate.EnablePhysicsAt(new BepuCharacterPhysicsBackend(new(0, -9.8f, 0), groundY: null), 0);
        control.EnablePhysicsAt(new BepuCharacterPhysicsBackend(new(0, -9.8f, 0), groundY: null), 0);

        candidate.SetMotionTransition(targetMotion, startFrame: 6, durationFrames: 4);
        Assert.Equal(14u, candidate.DurationFrames);

        for (int f = 1; f <= 10; f++)
        {
            candidate.Advance(f, 1d / 30);
            control.Advance(f, 1d / 30);
        }

        Assert.Equal(20f, candidate.BoneWorldMatrices[0].Translation.X, 4);
        Assert.Equal(8f, control.BoneWorldMatrices[0].Translation.X, 4);

        // Cancel transition on candidate at source frame 10 (past base duration 8).
        candidate.SetMotionTransition(null);
        Assert.Equal(8u, candidate.DurationFrames);

        float prevY = candidate.BoneWorldMatrices[1].Translation.Y;
        for (int f = 11; f <= 16; f++)
        {
            var candidatePose = candidate.Advance(f, 1d / 30);
            control.Advance(f, 1d / 30);

            Assert.False(candidate.PhysicsFaulted);
            Assert.Equal(4, candidate.PhysicsLastStepCount);
            Assert.Equal(8f, candidate.BoneWorldMatrices[0].Translation.X, 4);
            Assert.Equal(8f, candidatePose.Surface.Snapshot.GetVertex(0).Position.X, 4);

            float actualY = candidate.BoneWorldMatrices[1].Translation.Y;
            float controlY = control.BoneWorldMatrices[1].Translation.Y;
            Assert.True(float.IsFinite(actualY));
            Assert.True(actualY < prevY - 0.05f, $"Frame {f}: Bepu body must continue falling (prev={prevY}, actual={actualY}).");
            Assert.Equal(controlY, actualY, 4);
            Assert.Equal(actualY, candidatePose.Surface.Snapshot.GetVertex(1).Position.Y, 4);
            prevY = actualY;
        }
    }
}
