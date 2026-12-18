// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Formats.Pmx.Editing;
using Xunit;

namespace Yukiori.Formats.Tests.Pmx.Editing;

public sealed class PmxBoneEditPatchTests
{
    [Fact]
    public void ApplyAndUndoBoneEditsPreservesHandComputedFieldsAcrossPmxRoundTrip()
    {
        PmxModel source = PmxStructureEditTestFixtures.CreateSyntheticModel();
        byte[] originalBytes = PmxWriter.ToBytes(source);
        string originalJson = PmxStructureEditTestFixtures.SerializeJson(source);

        var patch = new PmxBoneEditPatch
        {
            BoneChanges =
            [
                new PmxBoneChange
                {
                    BoneIndex = 2,
                    Name = "右腕",
                    EnglishName = "RightArm",
                    Position = new Vector3(1.25f, 1.5f, -0.25f),
                    ParentIndex = 1,
                    DeformDepth = 2,
                    DeformAfterPhysics = true,
                    Connection = PmxBoneConnectionChange.LinkBone(3),
                    Append = PmxBoneAppendChange.Set(appendBoneIndex: 1, appendWeight: 0.375f, appendRotate: true, appendTranslate: false, appendLocal: true),
                },
                new PmxBoneChange
                {
                    BoneIndex = 4,
                    Ik = PmxBoneIkChange.Clear(),
                },
            ],
            AddedBones =
            [
                new PmxBone
                {
                    Name = "HelperIK",
                    EnglishName = "HelperIK",
                    Position = new Vector3(2.25f, 1.5f, 0f),
                    ParentIndex = 0,
                    DeformDepth = 3,
                    Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate | PmxBoneFlags.Visible | PmxBoneFlags.Ik,
                    PositionOffset = new Vector3(0f, 0.25f, 0f),
                    IkTargetBoneIndex = 3,
                    IkIterationCount = 32,
                    IkLimit = 0.25f,
                    IkLinks = [new PmxIkLink(2, true, new Vector3(-0.75f, 0f, 0f), new Vector3(0.75f, 0f, 0f))],
                },
            ],
        };

        PmxStructureEditSnapshot snapshot = PmxStructureEditEngine.Apply(source, patch);

        // Source model must remain completely untouched.
        Assert.Equal(originalJson, PmxStructureEditTestFixtures.SerializeJson(source));

        // Round-trip edited model through PmxWriter -> PmxReader and verify independent expected values.
        PmxModel reloaded = PmxStructureEditEngine.RoundTripPmx(snapshot.After);
        Assert.Equal(6, reloaded.Bones.Count);

        PmxBone editedArm = reloaded.Bones[2];
        Assert.Equal("右腕", editedArm.Name);
        Assert.Equal("RightArm", editedArm.EnglishName);
        Assert.Equal(new Vector3(1.25f, 1.5f, -0.25f), editedArm.Position);
        Assert.Equal(1, editedArm.ParentIndex);
        Assert.Equal(2, editedArm.DeformDepth);
        Assert.True((editedArm.Flags & PmxBoneFlags.DeformAfterPhysics) != 0);
        Assert.True((editedArm.Flags & PmxBoneFlags.TargetShowMode) != 0);
        Assert.Equal(3, editedArm.LinkBoneIndex);
        Assert.Equal(Vector3.Zero, editedArm.PositionOffset);
        Assert.True((editedArm.Flags & (PmxBoneFlags.AppendRotate | PmxBoneFlags.AppendLocal)) == (PmxBoneFlags.AppendRotate | PmxBoneFlags.AppendLocal));
        Assert.Equal(1, editedArm.AppendBoneIndex);
        Assert.Equal(0.375f, editedArm.AppendWeight);

        PmxBone clearedIk = reloaded.Bones[4];
        Assert.False((clearedIk.Flags & PmxBoneFlags.Ik) != 0);
        Assert.Equal(-1, clearedIk.IkTargetBoneIndex);
        Assert.Equal(0, clearedIk.IkIterationCount);
        Assert.Equal(0f, clearedIk.IkLimit);
        Assert.Empty(clearedIk.IkLinks);

        PmxBone addedHelper = reloaded.Bones[5];
        Assert.Equal("HelperIK", addedHelper.Name);
        Assert.Equal(0, addedHelper.ParentIndex);
        Assert.Equal(3, addedHelper.DeformDepth);
        Assert.Equal(3, addedHelper.IkTargetBoneIndex);
        Assert.Equal(32, addedHelper.IkIterationCount);
        Assert.Equal(0.25f, addedHelper.IkLimit);
        Assert.Single(addedHelper.IkLinks);
        Assert.Equal(2, addedHelper.IkLinks[0].BoneIndex);

        // Undo must restore byte-identical PMX output.
        PmxModel undone = PmxStructureEditEngine.Undo(snapshot);
        Assert.Equal(originalBytes, PmxWriter.ToBytes(undone));
    }

    [Fact]
    public void RejectsParentCyclesSelfParentAndMultiHopCycles()
    {
        PmxModel source = PmxStructureEditTestFixtures.CreateSyntheticModel();

        // Self-parent: 1 -> 1
        var selfParent = new PmxBoneEditPatch
        {
            BoneChanges = [new PmxBoneChange { BoneIndex = 1, ParentIndex = 1 }],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, selfParent));

        // 2-hop parent cycle: 0 -> 1 while 1 -> 0
        var twoHop = new PmxBoneEditPatch
        {
            BoneChanges = [new PmxBoneChange { BoneIndex = 0, ParentIndex = 1 }],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, twoHop));

        // 3-hop parent cycle: 0 -> 3 -> 2 -> 1 -> 0
        var threeHop = new PmxBoneEditPatch
        {
            BoneChanges = [new PmxBoneChange { BoneIndex = 0, ParentIndex = 3 }],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, threeHop));
    }

    [Fact]
    public void RejectsAppendCyclesAndCrossParentAppendCycles()
    {
        PmxModel source = PmxStructureEditTestFixtures.CreateSyntheticModel();

        // Self-append: 2 -> 2
        var selfAppend = new PmxBoneEditPatch
        {
            BoneChanges = [new PmxBoneChange { BoneIndex = 2, Append = PmxBoneAppendChange.Set(2, 1f) }],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, selfAppend));

        // Mutual append cycle: 1 -> 2 and 2 -> 1
        var mutualAppend = new PmxBoneEditPatch
        {
            BoneChanges =
            [
                new PmxBoneChange { BoneIndex = 1, Append = PmxBoneAppendChange.Set(2, 0.5f) },
                new PmxBoneChange { BoneIndex = 2, Append = PmxBoneAppendChange.Set(1, 0.5f) },
            ],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, mutualAppend));

        // Cross Parent + Append cycle: bone 2 has parent 1, while bone 1 appends from bone 2
        var crossCycle = new PmxBoneEditPatch
        {
            BoneChanges = [new PmxBoneChange { BoneIndex = 1, Append = PmxBoneAppendChange.Set(2, 0.5f) }],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, crossCycle));
    }

    [Fact]
    public void RejectsIkCyclesSelfIkAndIkParentAppendFeedback()
    {
        PmxModel source = PmxStructureEditTestFixtures.CreateSyntheticModel();

        // Self IK target
        var selfTarget = new PmxBoneEditPatch
        {
            BoneChanges = [new PmxBoneChange { BoneIndex = 4, Ik = PmxBoneIkChange.Set(4, 10, 0.5f, [new PmxIkLink(2, false, default, default)]) }],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, selfTarget));

        // Self IK link
        var selfLink = new PmxBoneEditPatch
        {
            BoneChanges = [new PmxBoneChange { BoneIndex = 4, Ik = PmxBoneIkChange.Set(3, 10, 0.5f, [new PmxIkLink(4, false, default, default)]) }],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, selfLink));

        // Mutual IK-to-IK cycle: bone 4 IK drives bone 2, bone 2 IK drives bone 4
        var mutualIk = new PmxBoneEditPatch
        {
            BoneChanges = [new PmxBoneChange { BoneIndex = 2, Ik = PmxBoneIkChange.Set(4, 10, 0.5f, [new PmxIkLink(0, false, default, default)]) }],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, mutualIk));

        // IK solver parented under its own IK link (bone 4 parent -> bone 2, while bone 4 IK links contain bone 2)
        var ikParentFeedback = new PmxBoneEditPatch
        {
            BoneChanges = [new PmxBoneChange { BoneIndex = 4, ParentIndex = 2 }],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, ikParentFeedback));

        // IK solver appending from its own IK target (bone 4 appends from bone 3)
        var ikAppendFeedback = new PmxBoneEditPatch
        {
            BoneChanges = [new PmxBoneChange { BoneIndex = 4, Append = PmxBoneAppendChange.Set(3, 1f) }],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, ikAppendFeedback));

        // Inverted IK link limits
        var badLimits = new PmxBoneEditPatch
        {
            BoneChanges =
            [
                new PmxBoneChange
                {
                    BoneIndex = 4,
                    Ik = PmxBoneIkChange.Set(3, 10, 0.5f, [new PmxIkLink(2, true, new Vector3(1f, 0f, 0f), new Vector3(-1f, 0f, 0f))]),
                },
            ],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, badLimits));
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("whitespace")]
    [InlineData("nul")]
    [InlineData("surrogate")]
    public void RejectsInvalidBoneNames(string kind)
    {
        string invalidName = kind switch
        {
            "empty" => "",
            "whitespace" => "   ",
            "nul" => "bad\0name",
            "surrogate" => "\uD800",
            _ => throw new InvalidOperationException(),
        };
        PmxModel source = PmxStructureEditTestFixtures.CreateSyntheticModel();
        var patch = new PmxBoneEditPatch
        {
            BoneChanges = [new PmxBoneChange { BoneIndex = 1, Name = invalidName }],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, patch));
    }

    [Fact]
    public void RejectsNonFinitePositionsAndNegativeDeformDepth()
    {
        PmxModel source = PmxStructureEditTestFixtures.CreateSyntheticModel();

        var nanPos = new PmxBoneEditPatch
        {
            BoneChanges = [new PmxBoneChange { BoneIndex = 1, Position = new Vector3(float.NaN, 0f, 0f) }],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, nanPos));

        var infPos = new PmxBoneEditPatch
        {
            BoneChanges = [new PmxBoneChange { BoneIndex = 1, Position = new Vector3(0f, float.PositiveInfinity, 0f) }],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, infPos));

        var negDepth = new PmxBoneEditPatch
        {
            BoneChanges = [new PmxBoneChange { BoneIndex = 1, DeformDepth = -1 }],
        };
        Assert.Throws<ArgumentOutOfRangeException>(() => PmxStructureEditEngine.Apply(source, negDepth));
    }

    [Fact]
    public void AddingBonesBeyondSignedByteLimitWidensHeaderBoneIndexSizeAndRoundTrips()
    {
        PmxModel source = PmxStructureEditTestFixtures.CreateSyntheticModel(boneIndexSize: 1);
        Assert.Equal(1, source.Header.BoneIndexSize);

        var extraBones = Enumerable.Range(0, 125)
            .Select(i => new PmxBone
            {
                Name = $"Extra_{i}",
                EnglishName = $"Extra_{i}",
                Position = new Vector3(i * 0.1f, 0f, 0f),
                ParentIndex = 0,
                DeformDepth = 0,
                Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.Visible,
                PositionOffset = new Vector3(0f, 0.1f, 0f),
            })
            .ToArray();

        PmxStructureEditSnapshot snapshot = PmxStructureEditEngine.Apply(source, new PmxBoneEditPatch { AddedBones = extraBones });
        Assert.Equal(130, snapshot.After.Bones.Count);
        Assert.Equal(2, snapshot.After.Header.BoneIndexSize);

        PmxModel reloaded = PmxStructureEditEngine.RoundTripPmx(snapshot.After);
        Assert.Equal(130, reloaded.Bones.Count);
        Assert.Equal("Extra_124", reloaded.Bones[129].Name);
    }
}
