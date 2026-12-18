// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Formats.Pmx.Editing;
using Xunit;

namespace Yukiori.Formats.Tests.Pmx.Editing;

public sealed class PmxPhysicsEditPatchTests
{
    [Fact]
    public void EditAddRemoveRigidBodiesAndJointsRoundTripsAndReversesCleanly()
    {
        PmxModel source = PmxStructureEditTestFixtures.CreateSyntheticModel();
        byte[] originalBytes = PmxWriter.ToBytes(source);

        var patch = new PmxPhysicsEditPatch
        {
            RigidBodyChanges =
            [
                new PmxRigidBodyChange
                {
                    RigidBodyIndex = 1,
                    Name = "RightArmBody",
                    BoneIndex = 3,
                    Group = 4,
                    Shape = PmxRigidBodyShape.Sphere,
                    ShapeSize = new Vector3(0.35f, 0f, 0f),
                    Mass = 2.25f,
                    TranslationDamping = 0.4f,
                    RotationDamping = 0.5f,
                    Repulsion = 0.125f,
                    Friction = 0.625f,
                    Operation = PmxRigidBodyOperation.DynamicAndBoneMerge,
                },
            ],
            AddedRigidBodies =
            [
                new PmxRigidBody
                {
                    Name = "WorldAnchor",
                    EnglishName = "WorldAnchor",
                    BoneIndex = -1,
                    Group = 2,
                    CollisionGroup = 0xFFFF,
                    Shape = PmxRigidBodyShape.Box,
                    ShapeSize = new Vector3(0.5f, 0.5f, 0.5f),
                    Translation = new Vector3(0f, 2f, 0f),
                    Rotation = Vector3.Zero,
                    Mass = 0f,
                    TranslationDamping = 0f,
                    RotationDamping = 0f,
                    Repulsion = 0f,
                    Friction = 0.5f,
                    Operation = PmxRigidBodyOperation.Static,
                },
            ],
            JointChanges =
            [
                new PmxJointChange
                {
                    JointIndex = 0,
                    Name = "ShoulderJointV2",
                    TranslationLowerLimit = new Vector3(-0.25f, -0.25f, -0.25f),
                    TranslationUpperLimit = new Vector3(0.25f, 0.25f, 0.25f),
                    SpringTranslationFactor = new Vector3(12.5f, 12.5f, 12.5f),
                },
            ],
            AddedJoints =
            [
                new PmxJoint
                {
                    Name = "AnchorTether",
                    EnglishName = "AnchorTether",
                    Type = PmxJointType.SpringDof6,
                    RigidBodyAIndex = 2,
                    RigidBodyBIndex = 1,
                    Translation = new Vector3(0.5f, 1.5f, 0f),
                    Rotation = Vector3.Zero,
                    TranslationLowerLimit = Vector3.Zero,
                    TranslationUpperLimit = new Vector3(0.5f, 0.5f, 0.5f),
                    RotationLowerLimit = new Vector3(-0.25f, -0.25f, -0.25f),
                    RotationUpperLimit = new Vector3(0.25f, 0.25f, 0.25f),
                    SpringTranslationFactor = new Vector3(4f, 4f, 4f),
                    SpringRotationFactor = new Vector3(2f, 2f, 2f),
                },
            ],
        };

        PmxStructureEditSnapshot snapshot = PmxStructureEditEngine.Apply(source, patch);
        PmxModel reloaded = PmxStructureEditEngine.RoundTripPmx(snapshot.After);

        Assert.Equal(3, reloaded.RigidBodies.Count);
        Assert.Equal("RightArmBody", reloaded.RigidBodies[1].Name);
        Assert.Equal(3, reloaded.RigidBodies[1].BoneIndex);
        Assert.Equal(4, reloaded.RigidBodies[1].Group);
        Assert.Equal(PmxRigidBodyShape.Sphere, reloaded.RigidBodies[1].Shape);
        Assert.Equal(new Vector3(0.35f, 0f, 0f), reloaded.RigidBodies[1].ShapeSize);
        Assert.Equal(2.25f, reloaded.RigidBodies[1].Mass);
        Assert.Equal(PmxRigidBodyOperation.DynamicAndBoneMerge, reloaded.RigidBodies[1].Operation);

        Assert.Equal("WorldAnchor", reloaded.RigidBodies[2].Name);
        Assert.Equal(-1, reloaded.RigidBodies[2].BoneIndex);

        Assert.Equal(2, reloaded.Joints.Count);
        Assert.Equal("ShoulderJointV2", reloaded.Joints[0].Name);
        Assert.Equal(new Vector3(12.5f, 12.5f, 12.5f), reloaded.Joints[0].SpringTranslationFactor);
        Assert.Equal("AnchorTether", reloaded.Joints[1].Name);
        Assert.Equal(2, reloaded.Joints[1].RigidBodyAIndex);
        Assert.Equal(1, reloaded.Joints[1].RigidBodyBIndex);

        // Undo restores exact original bytes.
        Assert.Equal(originalBytes, PmxWriter.ToBytes(PmxStructureEditEngine.Undo(snapshot)));
    }

    [Fact]
    public void RejectsInvalidRigidBodyBoneIndexGroupNonFiniteAndNonPositiveShapeSize()
    {
        PmxModel source = PmxStructureEditTestFixtures.CreateSyntheticModel();

        // Out-of-range bone index (5 >= 5)
        Assert.Throws<ArgumentOutOfRangeException>(() => PmxStructureEditEngine.Apply(source, new PmxPhysicsEditPatch
        {
            RigidBodyChanges = [new PmxRigidBodyChange { RigidBodyIndex = 0, BoneIndex = 5 }],
        }));

        // Invalid group (> 15)
        Assert.Throws<ArgumentOutOfRangeException>(() => PmxStructureEditEngine.Apply(source, new PmxPhysicsEditPatch
        {
            RigidBodyChanges = [new PmxRigidBodyChange { RigidBodyIndex = 0, Group = 16 }],
        }));

        // Non-finite mass
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, new PmxPhysicsEditPatch
        {
            RigidBodyChanges = [new PmxRigidBodyChange { RigidBodyIndex = 1, Mass = float.NaN }],
        }));

        // Negative friction
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, new PmxPhysicsEditPatch
        {
            RigidBodyChanges = [new PmxRigidBodyChange { RigidBodyIndex = 1, Friction = -0.1f }],
        }));

        // Non-positive Box ShapeSize
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, new PmxPhysicsEditPatch
        {
            RigidBodyChanges = [new PmxRigidBodyChange { RigidBodyIndex = 0, ShapeSize = new Vector3(0.5f, 0f, 0.3f) }],
        }));

        // Non-finite Translation
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, new PmxPhysicsEditPatch
        {
            RigidBodyChanges = [new PmxRigidBodyChange { RigidBodyIndex = 0, Translation = new Vector3(float.PositiveInfinity, 0f, 0f) }],
        }));
    }

    [Fact]
    public void RejectsInvalidJointBindingsLimitsSpringsPmx20ExtendedTypeAndDanglingRigidBodyRemoval()
    {
        PmxModel source = PmxStructureEditTestFixtures.CreateSyntheticModel(version: 2.0f);

        // Self-joint (A == B)
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, new PmxPhysicsEditPatch
        {
            JointChanges = [new PmxJointChange { JointIndex = 0, RigidBodyAIndex = 1, RigidBodyBIndex = 1 }],
        }));

        // Out-of-range RigidBodyBIndex
        Assert.Throws<ArgumentOutOfRangeException>(() => PmxStructureEditEngine.Apply(source, new PmxPhysicsEditPatch
        {
            JointChanges = [new PmxJointChange { JointIndex = 0, RigidBodyBIndex = 9 }],
        }));

        // Inverted translation limits
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, new PmxPhysicsEditPatch
        {
            JointChanges =
            [
                new PmxJointChange
                {
                    JointIndex = 0,
                    TranslationLowerLimit = new Vector3(1f, 0f, 0f),
                    TranslationUpperLimit = new Vector3(-1f, 0f, 0f),
                },
            ],
        }));

        // Negative spring stiffness
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, new PmxPhysicsEditPatch
        {
            JointChanges = [new PmxJointChange { JointIndex = 0, SpringRotationFactor = new Vector3(0f, -1f, 0f) }],
        }));

        // Extended joint type on PMX 2.0
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, new PmxPhysicsEditPatch
        {
            JointChanges = [new PmxJointChange { JointIndex = 0, Type = PmxJointType.Hinge }],
        }));

        // Removing rigid body 0 while joint 0 still references it
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, new PmxPhysicsEditPatch
        {
            RemovedRigidBodyIndices = [0],
        }));
    }

    [Fact]
    public void RejectsRemovingRigidBodyReferencedByPmx21ImpulseMorphOrSoftBodyAnchorAndRemapsUnreferencedRemoval()
    {
        PmxModel rich = PmxStructureEditTestFixtures.LoadRichPmx21Fixture(out _);

        // In rich-w1-uv4.pmx: rigid body 0 is referenced by Joint[0], Impulse morph[6], and SoftBody[0] anchor!
        // Even if we remove Joint[0], removing RigidBody[0] must STILL fail because Impulse morph & SoftBody anchor reference it.
        var removeReferenced = new PmxPhysicsEditPatch
        {
            RemovedJointIndices = [0],
            RemovedRigidBodyIndices = [0],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(rich, removeReferenced));

        // Rigid body 1 is referenced ONLY by Joint[0]; removing Joint[0] and RigidBody[1] together must succeed and round-trip!
        var removeClean = new PmxPhysicsEditPatch
        {
            RemovedJointIndices = [0],
            RemovedRigidBodyIndices = [1],
        };
        PmxStructureEditSnapshot snapshot = PmxStructureEditEngine.Apply(rich, removeClean);
        PmxModel reloaded = PmxStructureEditEngine.RoundTripPmx(snapshot.After);
        Assert.Single(reloaded.RigidBodies);
        Assert.Empty(reloaded.Joints);
        Assert.Equal(0, reloaded.Morphs[6].ImpulseOffsets[0].RigidBodyIndex);
        Assert.Equal(0, reloaded.SoftBodies[0].Anchors[0].RigidBodyIndex);
    }

    [Fact]
    public void AddingRigidBodiesBeyondSignedByteLimitWidensHeaderRigidBodyIndexSize()
    {
        PmxModel source = PmxStructureEditTestFixtures.CreateSyntheticModel(rigidBodyIndexSize: 1);

        static PmxRigidBody[] MakeExtraBodies(int count) => Enumerable.Range(0, count)
            .Select(i => new PmxRigidBody
            {
                Name = $"RB_{i}",
                EnglishName = $"RB_{i}",
                BoneIndex = 0,
                Group = 0,
                CollisionGroup = 0xFFFF,
                Shape = PmxRigidBodyShape.Sphere,
                ShapeSize = new Vector3(0.2f, 0f, 0f),
                Translation = Vector3.Zero,
                Rotation = Vector3.Zero,
                Mass = 1f,
                TranslationDamping = 0f,
                RotationDamping = 0f,
                Repulsion = 0f,
                Friction = 0.5f,
                Operation = PmxRigidBodyOperation.Dynamic,
            })
            .ToArray();

        // Exact boundary: 2 + 126 = 128 rigid bodies stays 1-byte index width.
        PmxStructureEditSnapshot at128 = PmxStructureEditEngine.Apply(source, new PmxPhysicsEditPatch { AddedRigidBodies = MakeExtraBodies(126) });
        Assert.Equal(128, at128.After.RigidBodies.Count);
        Assert.Equal(1, at128.After.Header.RigidBodyIndexSize);
        PmxModel reloaded128 = PmxStructureEditEngine.RoundTripPmx(at128.After);
        Assert.Equal(128, reloaded128.RigidBodies.Count);
        Assert.Equal("RB_125", reloaded128.RigidBodies[127].Name);

        // Exact widening boundary: 2 + 127 = 129 rigid bodies widens to 2-byte index width.
        PmxStructureEditSnapshot at129 = PmxStructureEditEngine.Apply(source, new PmxPhysicsEditPatch { AddedRigidBodies = MakeExtraBodies(127) });
        Assert.Equal(129, at129.After.RigidBodies.Count);
        Assert.Equal(2, at129.After.Header.RigidBodyIndexSize);
        PmxModel reloaded129 = PmxStructureEditEngine.RoundTripPmx(at129.After);
        Assert.Equal(129, reloaded129.RigidBodies.Count);
        Assert.Equal("RB_126", reloaded129.RigidBodies[128].Name);
    }

    [Fact]
    public void DirectApplyWithoutRigidBodyRemovalDeepClonesMorphsSoftBodiesAndAllSections()
    {
        PmxModel rich = PmxStructureEditTestFixtures.LoadRichPmx21Fixture(out byte[] originalBytes);
        string originalJson = PmxStructureEditTestFixtures.SerializeJson(rich);

        var patch = new PmxPhysicsEditPatch
        {
            RigidBodyChanges = [new PmxRigidBodyChange { RigidBodyIndex = 0, Mass = 2.5f }],
        };

        // Call IPmxStructurePatch.Apply directly (bypassing PmxStructureEditEngine outer cloning).
        PmxModel applied = patch.Apply(rich);

        Assert.NotSame(rich, applied);
        Assert.NotSame(rich.Morphs, applied.Morphs);
        Assert.NotSame(rich.Morphs[0], applied.Morphs[0]);
        Assert.NotSame(rich.SoftBodies, applied.SoftBodies);
        Assert.NotSame(rich.SoftBodies[0], applied.SoftBodies[0]);
        Assert.NotSame(rich.SoftBodies[0].Anchors, applied.SoftBodies[0].Anchors);
        Assert.NotSame(rich.RigidBodies, applied.RigidBodies);
        Assert.NotSame(rich.Joints, applied.Joints);
        Assert.Equal(2.5f, applied.RigidBodies[0].Mass);

        // Source remains completely untouched.
        Assert.Equal(originalJson, PmxStructureEditTestFixtures.SerializeJson(rich));
        Assert.Equal(originalBytes, PmxWriter.ToBytes(rich));
    }

    [Fact]
    public void IndependentlyRejectsSoftBodyOnlyAnchorReferenceAndRemapsImpulseAndSoftBodyAnchorsNonTrivially()
    {
        PmxModel rich = PmxStructureEditTestFixtures.LoadRichPmx21Fixture(out _);

        // Case 1: Remove Impulse morph (index 6) and Joint[0] so RigidBody[0] is referenced ONLY by SoftBody[0].Anchors.
        PmxModel softBodyOnly = PmxStructureEditEngine.ApplyBatch(rich,
        [
            new PmxMorphEditPatch { RemovedMorphIndices = [6] },
            new PmxPhysicsEditPatch { RemovedJointIndices = [0] },
        ]).After;

        var ex = Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(softBodyOnly, new PmxPhysicsEditPatch
        {
            RemovedRigidBodyIndices = [0],
        }));
        Assert.Contains("softBodies[0].Anchors[0]", ex.Message, StringComparison.Ordinal);

        // Case 2: Non-identity remapping (1 -> 0) for BOTH Impulse morph and SoftBody anchor when removing leading unused RigidBody[0].
        PmxSoftBody shiftedAnchorSoftBody = new()
        {
            Name = rich.SoftBodies[0].Name,
            EnglishName = rich.SoftBodies[0].EnglishName,
            Type = rich.SoftBodies[0].Type,
            MaterialIndex = rich.SoftBodies[0].MaterialIndex,
            Group = rich.SoftBodies[0].Group,
            CollisionGroup = rich.SoftBodies[0].CollisionGroup,
            Flags = rich.SoftBodies[0].Flags,
            BLinkLength = rich.SoftBodies[0].BLinkLength,
            ClusterCount = rich.SoftBodies[0].ClusterCount,
            TotalMass = rich.SoftBodies[0].TotalMass,
            CollisionMargin = rich.SoftBodies[0].CollisionMargin,
            AeroModel = rich.SoftBodies[0].AeroModel,
            Config = rich.SoftBodies[0].Config,
            ClusterConfig = rich.SoftBodies[0].ClusterConfig,
            Iterations = rich.SoftBodies[0].Iterations,
            MaterialConfig = rich.SoftBodies[0].MaterialConfig,
            Anchors = [rich.SoftBodies[0].Anchors[0] with { RigidBodyIndex = 1 }],
            PinVertexIndices = rich.SoftBodies[0].PinVertexIndices.ToArray(),
        };

        PmxModel modelTargetingRb1 = new()
        {
            Header = rich.Header,
            Name = rich.Name,
            EnglishName = rich.EnglishName,
            Comment = rich.Comment,
            EnglishComment = rich.EnglishComment,
            Vertices = rich.Vertices,
            Faces = rich.Faces,
            Textures = rich.Textures,
            Materials = rich.Materials,
            Bones = rich.Bones,
            Morphs = rich.Morphs,
            DisplayFrames = rich.DisplayFrames,
            RigidBodies = rich.RigidBodies,
            Joints = Array.Empty<PmxJoint>(),
            SoftBodies = [shiftedAnchorSoftBody],
        };

        // Retarget Impulse morph[6] from RigidBody 0 -> RigidBody 1 so RigidBody 0 is completely unreferenced.
        modelTargetingRb1 = PmxStructureEditEngine.Apply(modelTargetingRb1, new PmxMorphEditPatch
        {
            UpdatedMorphs =
            [
                new PmxMorphUpdate
                {
                    MorphIndex = 6,
                    ImpulseOffsets = [rich.Morphs[6].ImpulseOffsets[0] with { RigidBodyIndex = 1 }],
                },
            ],
        }).After;

        PmxStructureEditSnapshot shifted = PmxStructureEditEngine.Apply(modelTargetingRb1, new PmxPhysicsEditPatch
        {
            RemovedRigidBodyIndices = [0],
        });
        PmxModel reloaded = PmxStructureEditEngine.RoundTripPmx(shifted.After);
        Assert.Single(reloaded.RigidBodies);
        Assert.Equal(rich.RigidBodies[1].Name, reloaded.RigidBodies[0].Name);
        Assert.Equal(0, reloaded.Morphs[6].ImpulseOffsets[0].RigidBodyIndex);
        Assert.Equal(0, reloaded.SoftBodies[0].Anchors[0].RigidBodyIndex);
    }

    [Fact]
    public void RemovingLeadingUnusedRigidBodyRemapsSurvivingJointIndicesAndRoundTrips()
    {
        PmxModel baseModel = PmxStructureEditTestFixtures.CreateSyntheticModel();
        // Step 1: Add an unused rigid body at index 2, then rebind joint 0 to (1, 2) so rigid body 0 becomes unused.
        PmxStructureEditSnapshot step1 = PmxStructureEditEngine.Apply(baseModel, new PmxPhysicsEditPatch
        {
            AddedRigidBodies =
            [
                new PmxRigidBody
                {
                    Name = "HandBody",
                    EnglishName = "HandBody",
                    BoneIndex = 3,
                    Group = 2,
                    CollisionGroup = 0xFFFF,
                    Shape = PmxRigidBodyShape.Sphere,
                    ShapeSize = new Vector3(0.2f, 0f, 0f),
                    Translation = new Vector3(2f, 1f, 0f),
                    Rotation = Vector3.Zero,
                    Mass = 0.5f,
                    TranslationDamping = 0.1f,
                    RotationDamping = 0.1f,
                    Repulsion = 0f,
                    Friction = 0.5f,
                    Operation = PmxRigidBodyOperation.Dynamic,
                },
            ],
            JointChanges =
            [
                new PmxJointChange { JointIndex = 0, RigidBodyAIndex = 1, RigidBodyBIndex = 2 },
            ],
        });

        // Step 2: Remove unused rigid body 0 -> old bodies 1 & 2 shift to 0 & 1; joint 0 must remap from (1, 2) to (0, 1).
        PmxStructureEditSnapshot step2 = PmxStructureEditEngine.Apply(step1.After, new PmxPhysicsEditPatch
        {
            RemovedRigidBodyIndices = [0],
        });

        PmxModel reloaded = PmxStructureEditEngine.RoundTripPmx(step2.After);
        Assert.Equal(2, reloaded.RigidBodies.Count);
        Assert.Equal("ArmBody", reloaded.RigidBodies[0].Name);
        Assert.Equal("HandBody", reloaded.RigidBodies[1].Name);
        Assert.Single(reloaded.Joints);
        Assert.Equal(0, reloaded.Joints[0].RigidBodyAIndex);
        Assert.Equal(1, reloaded.Joints[0].RigidBodyBIndex);
    }
}
