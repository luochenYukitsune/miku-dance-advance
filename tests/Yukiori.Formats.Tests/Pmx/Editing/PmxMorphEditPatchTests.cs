// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Formats.Pmx.Editing;
using Xunit;

namespace Yukiori.Formats.Tests.Pmx.Editing;

public sealed class PmxMorphEditPatchTests
{
    [Fact]
    public void AddModifyRemoveMorphsUpdatesDisplayFramesAndRoundTripsReversibly()
    {
        PmxModel source = PmxStructureEditTestFixtures.CreateSyntheticModel();
        byte[] originalBytes = PmxWriter.ToBytes(source);

        // Source morphs: 0=SmilePos(Pos), 1=ArmLift(Bone), 2=DimBody(Mat), 3=ComboGroup(Group -> 0, 1)
        // Remove index 2 (DimBody) => surviving indices: 0->0, 1->1, 3->2.
        // Update index 0 (Position) & index 1 (Bone) & index 3 (Group -> now targets 0, 1, and added index 3!).
        // Add index 3 (Material morph targeting all materials = -1) and index 4 (Group targeting 0 & 3).
        var patch = new PmxMorphEditPatch
        {
            RemovedMorphIndices = [2],
            UpdatedMorphs =
            [
                new PmxMorphUpdate
                {
                    MorphIndex = 0,
                    Name = "SmilePosV2",
                    PositionOffsets =
                    [
                        new PmxMorph.PositionOffset(0, new Vector3(0.125f, 0.25f, -0.5f)),
                        new PmxMorph.PositionOffset(3, new Vector3(-0.25f, 0.5f, 0f)),
                    ],
                },
                new PmxMorphUpdate
                {
                    MorphIndex = 1,
                    BoneOffsets =
                    [
                        new PmxMorph.BoneOffset(3, new Vector3(0.25f, 0.5f, 0.75f), Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.5f)),
                    ],
                },
                new PmxMorphUpdate
                {
                    MorphIndex = 3,
                    GroupOffsets =
                    [
                        new PmxMorph.GroupOffset(0, 0.75f),
                        new PmxMorph.GroupOffset(1, 0.5f),
                        new PmxMorph.GroupOffset(3, 1.0f),
                    ],
                },
            ],
            AddedMorphs =
            [
                new PmxMorph
                {
                    Name = "GlobalTint",
                    EnglishName = "GlobalTint",
                    ControlPanel = 4,
                    Type = PmxMorphType.Material,
                    MaterialOffsets =
                    [
                        new PmxMorph.MaterialOffset(
                            -1,
                            PmxMaterialMorphOperation.Add,
                            new Vector4(0.1f, 0.2f, 0.3f, 0f),
                            new Vector3(0.05f, 0.05f, 0.05f),
                            2f,
                            new Vector3(0.02f, 0.02f, 0.02f),
                            new Vector4(0f, 0f, 0f, 0f),
                            0.25f,
                            Vector4.Zero,
                            Vector4.Zero,
                            Vector4.Zero),
                    ],
                },
                new PmxMorph
                {
                    Name = "MasterGroup",
                    EnglishName = "MasterGroup",
                    ControlPanel = 2,
                    Type = PmxMorphType.Group,
                    GroupOffsets =
                    [
                        new PmxMorph.GroupOffset(2, 0.5f),
                        new PmxMorph.GroupOffset(3, 0.25f),
                    ],
                },
            ],
        };

        PmxStructureEditSnapshot snapshot = PmxStructureEditEngine.Apply(source, patch);
        PmxModel reloaded = PmxStructureEditEngine.RoundTripPmx(snapshot.After);

        Assert.Equal(5, reloaded.Morphs.Count);
        Assert.Equal("SmilePosV2", reloaded.Morphs[0].Name);
        Assert.Equal(2, reloaded.Morphs[0].PositionOffsets.Count);
        Assert.Equal(new Vector3(0.125f, 0.25f, -0.5f), reloaded.Morphs[0].PositionOffsets[0].Position);

        Assert.Equal(3, reloaded.Morphs[1].BoneOffsets[0].BoneIndex);
        Assert.Equal(new Vector3(0.25f, 0.5f, 0.75f), reloaded.Morphs[1].BoneOffsets[0].Position);

        Assert.Equal("ComboGroup", reloaded.Morphs[2].Name);
        Assert.Equal(3, reloaded.Morphs[2].GroupOffsets.Count);
        Assert.Equal(new PmxMorph.GroupOffset(3, 1.0f), reloaded.Morphs[2].GroupOffsets[2]);

        Assert.Equal("GlobalTint", reloaded.Morphs[3].Name);
        Assert.Equal(-1, reloaded.Morphs[3].MaterialOffsets[0].MaterialIndex);
        Assert.Equal(PmxMaterialMorphOperation.Add, reloaded.Morphs[3].MaterialOffsets[0].Operation);

        Assert.Equal("MasterGroup", reloaded.Morphs[4].Name);
        Assert.Equal(new PmxMorph.GroupOffset(2, 0.5f), reloaded.Morphs[4].GroupOffsets[0]);

        // DisplayFrame targets: originally Bone(0), Morph(0), Morph(2)[removed], Morph(3)[remapped->2]
        PmxDisplayFrame frame = reloaded.DisplayFrames[0];
        Assert.Equal(
            [
                new PmxDisplayTarget(PmxDisplayTargetType.Bone, 0),
                new PmxDisplayTarget(PmxDisplayTargetType.Morph, 0),
                new PmxDisplayTarget(PmxDisplayTargetType.Morph, 2),
            ],
            frame.Targets);

        // Undo restores exact original bytes.
        Assert.Equal(originalBytes, PmxWriter.ToBytes(PmxStructureEditEngine.Undo(snapshot)));
    }

    [Fact]
    public void RejectsOutOfRangeReferencesAcrossPositionBoneMaterialAndGroupMorphs()
    {
        PmxModel source = PmxStructureEditTestFixtures.CreateSyntheticModel();

        // Position morph out-of-range vertex index (4 >= 4)
        var badVertex = new PmxMorphEditPatch
        {
            AddedMorphs =
            [
                new PmxMorph
                {
                    Name = "BadVert",
                    EnglishName = "",
                    ControlPanel = 1,
                    Type = PmxMorphType.Position,
                    PositionOffsets = [new PmxMorph.PositionOffset(4, Vector3.UnitY)],
                },
            ],
        };
        Assert.Throws<ArgumentOutOfRangeException>(() => PmxStructureEditEngine.Apply(source, badVertex));

        // Bone morph out-of-range bone index (5 >= 5)
        var badBone = new PmxMorphEditPatch
        {
            AddedMorphs =
            [
                new PmxMorph
                {
                    Name = "BadBone",
                    EnglishName = "",
                    ControlPanel = 1,
                    Type = PmxMorphType.Bone,
                    BoneOffsets = [new PmxMorph.BoneOffset(5, Vector3.Zero, Quaternion.Identity)],
                },
            ],
        };
        Assert.Throws<ArgumentOutOfRangeException>(() => PmxStructureEditEngine.Apply(source, badBone));

        // Material morph out-of-range material index (-2 and 2 >= 2)
        var badMaterial = new PmxMorphEditPatch
        {
            AddedMorphs =
            [
                new PmxMorph
                {
                    Name = "BadMat",
                    EnglishName = "",
                    ControlPanel = 1,
                    Type = PmxMorphType.Material,
                    MaterialOffsets =
                    [
                        new PmxMorph.MaterialOffset(
                            2, PmxMaterialMorphOperation.Add, Vector4.Zero, Vector3.Zero, 0f, Vector3.Zero,
                            Vector4.Zero, 0f, Vector4.Zero, Vector4.Zero, Vector4.Zero),
                    ],
                },
            ],
        };
        Assert.Throws<ArgumentOutOfRangeException>(() => PmxStructureEditEngine.Apply(source, badMaterial));

        // Group morph out-of-range child morph index
        var badGroup = new PmxMorphEditPatch
        {
            AddedMorphs =
            [
                new PmxMorph
                {
                    Name = "BadGroup",
                    EnglishName = "",
                    ControlPanel = 2,
                    Type = PmxMorphType.Group,
                    GroupOffsets = [new PmxMorph.GroupOffset(99, 1f)],
                },
            ],
        };
        Assert.Throws<ArgumentOutOfRangeException>(() => PmxStructureEditEngine.Apply(source, badGroup));
    }

    [Fact]
    public void RejectsSelfCycleTwoNodeCycleAndThreeNodeCycleInGroupMorphs()
    {
        PmxModel source = PmxStructureEditTestFixtures.CreateSyntheticModel();

        // Self cycle: existing group morph 3 references itself (3)
        var selfCycle = new PmxMorphEditPatch
        {
            UpdatedMorphs =
            [
                new PmxMorphUpdate
                {
                    MorphIndex = 3,
                    GroupOffsets = [new PmxMorph.GroupOffset(3, 1f)],
                },
            ],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, selfCycle));

        // 2-node cycle: existing group 3 -> added group 4, added group 4 -> 3
        var twoCycle = new PmxMorphEditPatch
        {
            UpdatedMorphs =
            [
                new PmxMorphUpdate
                {
                    MorphIndex = 3,
                    GroupOffsets = [new PmxMorph.GroupOffset(4, 1f)],
                },
            ],
            AddedMorphs =
            [
                new PmxMorph
                {
                    Name = "LoopB",
                    EnglishName = "LoopB",
                    ControlPanel = 2,
                    Type = PmxMorphType.Group,
                    GroupOffsets = [new PmxMorph.GroupOffset(3, 1f)],
                },
            ],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, twoCycle));

        // 3-node cycle: 3 -> 4 -> 5 -> 3
        var threeCycle = new PmxMorphEditPatch
        {
            UpdatedMorphs =
            [
                new PmxMorphUpdate
                {
                    MorphIndex = 3,
                    GroupOffsets = [new PmxMorph.GroupOffset(4, 1f)],
                },
            ],
            AddedMorphs =
            [
                new PmxMorph
                {
                    Name = "Node4",
                    EnglishName = "Node4",
                    ControlPanel = 2,
                    Type = PmxMorphType.Group,
                    GroupOffsets = [new PmxMorph.GroupOffset(5, 1f)],
                },
                new PmxMorph
                {
                    Name = "Node5",
                    EnglishName = "Node5",
                    ControlPanel = 2,
                    Type = PmxMorphType.Group,
                    GroupOffsets = [new PmxMorph.GroupOffset(3, 1f)],
                },
            ],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, threeCycle));
    }

    [Fact]
    public void RejectsRemovingMorphStillReferencedBySurvivingGroupMorph()
    {
        PmxModel source = PmxStructureEditTestFixtures.CreateSyntheticModel();

        // Morph 3 (ComboGroup) references morph 0; removing morph 0 without updating morph 3 must fail.
        var danglingRemoval = new PmxMorphEditPatch { RemovedMorphIndices = [0] };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, danglingRemoval));
    }

    [Fact]
    public void RejectsMismatchedOffsetTypeAndPmx20FlipMorphAndWidensIndexSize()
    {
        PmxModel source = PmxStructureEditTestFixtures.CreateSyntheticModel(version: 2.0f, morphIndexSize: 1);

        // Providing BoneOffsets for a Position morph must fail.
        var mismatched = new PmxMorphEditPatch
        {
            UpdatedMorphs =
            [
                new PmxMorphUpdate
                {
                    MorphIndex = 0,
                    BoneOffsets = [new PmxMorph.BoneOffset(0, Vector3.Zero, Quaternion.Identity)],
                },
            ],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, mismatched));

        // Flip morph on PMX 2.0 must fail.
        var flipOn20 = new PmxMorphEditPatch
        {
            AddedMorphs =
            [
                new PmxMorph
                {
                    Name = "Flip21",
                    EnglishName = "Flip21",
                    ControlPanel = 4,
                    Type = PmxMorphType.Flip,
                    FlipOffsets = [new PmxMorph.GroupOffset(0, 1f)],
                },
            ],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, flipOn20));

        // Adding morphs past 128 widens MorphIndexSize from 1 to 2 and round-trips.
        var manyMorphs = Enumerable.Range(0, 126)
            .Select(i => new PmxMorph
            {
                Name = $"M_{i}",
                EnglishName = $"M_{i}",
                ControlPanel = 4,
                Type = PmxMorphType.Position,
                PositionOffsets = [new PmxMorph.PositionOffset(0, new Vector3(0.01f * i, 0f, 0f))],
            })
            .ToArray();

        PmxStructureEditSnapshot widened = PmxStructureEditEngine.Apply(source, new PmxMorphEditPatch { AddedMorphs = manyMorphs });
        Assert.Equal(130, widened.After.Morphs.Count);
        Assert.Equal(2, widened.After.Header.MorphIndexSize);
        PmxModel reloaded = PmxStructureEditEngine.RoundTripPmx(widened.After);
        Assert.Equal(130, reloaded.Morphs.Count);
        Assert.Equal("M_125", reloaded.Morphs[129].Name);
    }
}
