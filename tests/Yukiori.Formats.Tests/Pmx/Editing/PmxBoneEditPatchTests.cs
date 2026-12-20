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

    [Fact]
    public void RejectsMultiIkFeedbackCyclesCoupledThroughParentOrAppendAndAllowsValidChainedIk()
    {
        PmxModel source = PmxStructureEditTestFixtures.CreateSyntheticModel();

        // Multi-IK feedback via parent chain:
        //   Bone 4 (HandIK, parent=6) --IK--> Bone 2 (Arm) <--parent-- Bone 5 (SecondIK, target=4, links=[6]) --IK--> Bone 6 <--parent-- Bone 4
        var multiIkParentCycle = new PmxBoneEditPatch
        {
            BoneChanges = [new PmxBoneChange { BoneIndex = 4, ParentIndex = 6 }],
            AddedBones =
            [
                new PmxBone
                {
                    Name = "SecondIK",
                    EnglishName = "SecondIK",
                    Position = new Vector3(1.5f, 1.5f, 0f),
                    ParentIndex = 2,
                    DeformDepth = 1,
                    Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.Visible | PmxBoneFlags.Ik,
                    PositionOffset = new Vector3(0f, 0.25f, 0f),
                    IkTargetBoneIndex = 4,
                    IkIterationCount = 10,
                    IkLimit = 0.5f,
                    IkLinks = [new PmxIkLink(6, false, default, default)],
                },
                new PmxBone
                {
                    Name = "Bridge",
                    EnglishName = "Bridge",
                    Position = new Vector3(0f, 0.5f, 0f),
                    ParentIndex = 0,
                    DeformDepth = 0,
                    Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.Visible,
                    PositionOffset = new Vector3(0f, 0.25f, 0f),
                },
            ],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, multiIkParentCycle));

        // Shorter multi-IK feedback via target driving solver directly:
        //   Bone 4 (HandIK) drives Bone 2 (Arm) <-parent- Bone 5 (SecondIK, target=4, links=[]) -IK-> Bone 4
        var multiIkTargetCycle = new PmxBoneEditPatch
        {
            AddedBones =
            [
                new PmxBone
                {
                    Name = "DirectFeedbackIK",
                    EnglishName = "DirectFeedbackIK",
                    Position = new Vector3(1.5f, 1.5f, 0f),
                    ParentIndex = 2,
                    DeformDepth = 1,
                    Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.Visible | PmxBoneFlags.Ik,
                    PositionOffset = new Vector3(0f, 0.25f, 0f),
                    IkTargetBoneIndex = 4,
                    IkIterationCount = 10,
                    IkLimit = 0.5f,
                    IkLinks = Array.Empty<PmxIkLink>(),
                },
            ],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, multiIkTargetCycle));

        // Multi-IK feedback via append transform:
        //   Bone 4 (HandIK) --IK--> Bone 2 (Arm) <--append-- Bone 5 <--parent-- Bone 6 (SecondIK) --IK--> Bone 7 <--append-- Bone 4
        var multiIkAppendCycle = new PmxBoneEditPatch
        {
            BoneChanges = [new PmxBoneChange { BoneIndex = 4, Append = PmxBoneAppendChange.Set(7, 0.5f) }],
            AddedBones =
            [
                new PmxBone
                {
                    Name = "AppendBridge",
                    EnglishName = "AppendBridge",
                    Position = new Vector3(1f, 0f, 0f),
                    ParentIndex = 0,
                    DeformDepth = 0,
                    Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.Visible | PmxBoneFlags.AppendRotate,
                    PositionOffset = new Vector3(0f, 0.1f, 0f),
                    AppendBoneIndex = 2,
                    AppendWeight = 0.5f,
                },
                new PmxBone
                {
                    Name = "AppendSecondIK",
                    EnglishName = "AppendSecondIK",
                    Position = new Vector3(1.5f, 0f, 0f),
                    ParentIndex = 5,
                    DeformDepth = 1,
                    Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.Visible | PmxBoneFlags.Ik,
                    PositionOffset = new Vector3(0f, 0.1f, 0f),
                    IkTargetBoneIndex = 7,
                    IkIterationCount = 10,
                    IkLimit = 0.5f,
                    IkLinks = Array.Empty<PmxIkLink>(),
                },
                new PmxBone
                {
                    Name = "DrivenAnchor",
                    EnglishName = "DrivenAnchor",
                    Position = new Vector3(0f, 0.2f, 0f),
                    ParentIndex = 0,
                    DeformDepth = 0,
                    Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.Visible,
                    PositionOffset = new Vector3(0f, 0.1f, 0f),
                },
            ],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, multiIkAppendCycle));

        // Valid hierarchical chained IK (standard MMD LegIK + ToeIK pattern):
        //   Bone 5 (FingerTip, parent=3 Hand) + Bone 6 (TipIK, parent=4 HandIK, target=5 FingerTip, links=[3 Hand])
        var validChainedIk = new PmxBoneEditPatch
        {
            AddedBones =
            [
                new PmxBone
                {
                    Name = "FingerTip",
                    EnglishName = "FingerTip",
                    Position = new Vector3(2.5f, 1f, 0f),
                    ParentIndex = 3,
                    DeformDepth = 0,
                    Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.Visible,
                    PositionOffset = new Vector3(0.25f, 0f, 0f),
                },
                new PmxBone
                {
                    Name = "TipIK",
                    EnglishName = "TipIK",
                    Position = new Vector3(2.5f, 1f, 0f),
                    ParentIndex = 4,
                    DeformDepth = 1,
                    Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate | PmxBoneFlags.Visible | PmxBoneFlags.Ik,
                    PositionOffset = new Vector3(0f, 0.1f, 0f),
                    IkTargetBoneIndex = 5,
                    IkIterationCount = 12,
                    IkLimit = 0.5f,
                    IkLinks = [new PmxIkLink(3, false, default, default)],
                },
            ],
        };
        PmxStructureEditSnapshot chainedSnapshot = PmxStructureEditEngine.Apply(source, validChainedIk);
        PmxModel reloaded = PmxStructureEditEngine.RoundTripPmx(chainedSnapshot.After);
        Assert.Equal(7, reloaded.Bones.Count);
        Assert.Equal(4, reloaded.Bones[6].ParentIndex);
        Assert.Equal(5, reloaded.Bones[6].IkTargetBoneIndex);
        Assert.Equal(3, reloaded.Bones[6].IkLinks[0].BoneIndex);
    }

    [Fact]
    public void ValidatesConnectionOffsetAppendClearIsolatedAppendLocalNullIkLinksAndOutOfRangeIndices()
    {
        PmxModel source = PmxStructureEditTestFixtures.CreateSyntheticModel();

        // Connection.Offset + Append.Clear round-trip cleanly
        PmxStructureEditSnapshot setAppend = PmxStructureEditEngine.Apply(source, new PmxBoneEditPatch
        {
            BoneChanges =
            [
                new PmxBoneChange
                {
                    BoneIndex = 2,
                    Connection = PmxBoneConnectionChange.LinkBone(3),
                    Append = PmxBoneAppendChange.Set(1, 0.5f, appendRotate: true, appendLocal: true),
                },
            ],
        });
        PmxStructureEditSnapshot cleared = PmxStructureEditEngine.Apply(setAppend.After, new PmxBoneEditPatch
        {
            BoneChanges =
            [
                new PmxBoneChange
                {
                    BoneIndex = 2,
                    Connection = PmxBoneConnectionChange.Offset(new Vector3(0.25f, 0.5f, 0.75f)),
                    Append = PmxBoneAppendChange.Clear(),
                },
            ],
        });
        PmxModel reloaded = PmxStructureEditEngine.RoundTripPmx(cleared.After);
        Assert.False((reloaded.Bones[2].Flags & PmxBoneFlags.TargetShowMode) != 0);
        Assert.Equal(-1, reloaded.Bones[2].LinkBoneIndex);
        Assert.Equal(new Vector3(0.25f, 0.5f, 0.75f), reloaded.Bones[2].PositionOffset);
        Assert.False((reloaded.Bones[2].Flags & (PmxBoneFlags.AppendRotate | PmxBoneFlags.AppendTranslate | PmxBoneFlags.AppendLocal)) != 0);
        Assert.Equal(-1, reloaded.Bones[2].AppendBoneIndex);
        Assert.Equal(0f, reloaded.Bones[2].AppendWeight);

        // Added bone with isolated AppendLocal (without AppendRotate/AppendTranslate) must be rejected
        var isolatedAppendLocal = new PmxBoneEditPatch
        {
            AddedBones =
            [
                new PmxBone
                {
                    Name = "BadAppendLocal",
                    EnglishName = "",
                    Position = Vector3.Zero,
                    ParentIndex = 0,
                    DeformDepth = 0,
                    Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AppendLocal,
                },
            ],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, isolatedAppendLocal));

        // Added bone with Ik flag clear and IkLinks == null must throw ArgumentException (not NullReferenceException)
        var nullIkLinks = new PmxBoneEditPatch
        {
            AddedBones =
            [
                new PmxBone
                {
                    Name = "NullLinks",
                    EnglishName = "",
                    Position = Vector3.Zero,
                    ParentIndex = 0,
                    DeformDepth = 0,
                    Flags = PmxBoneFlags.AllowRotate,
                    IkLinks = null!,
                },
            ],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, nullIkLinks));

        // Out-of-range bone indices across BoneIndex, ParentIndex, LinkBoneIndex, AppendBoneIndex, IkTarget, IkLinks
        Assert.Throws<ArgumentOutOfRangeException>(() => PmxStructureEditEngine.Apply(source, new PmxBoneEditPatch
        {
            BoneChanges = [new PmxBoneChange { BoneIndex = 5, Name = "Oob" }],
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => PmxStructureEditEngine.Apply(source, new PmxBoneEditPatch
        {
            BoneChanges = [new PmxBoneChange { BoneIndex = 1, ParentIndex = 5 }],
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => PmxStructureEditEngine.Apply(source, new PmxBoneEditPatch
        {
            BoneChanges = [new PmxBoneChange { BoneIndex = 1, Connection = PmxBoneConnectionChange.LinkBone(5) }],
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => PmxStructureEditEngine.Apply(source, new PmxBoneEditPatch
        {
            BoneChanges = [new PmxBoneChange { BoneIndex = 1, Append = PmxBoneAppendChange.Set(5, 1f) }],
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => PmxStructureEditEngine.Apply(source, new PmxBoneEditPatch
        {
            BoneChanges = [new PmxBoneChange { BoneIndex = 4, Ik = PmxBoneIkChange.Set(5, 10, 0.5f, Array.Empty<PmxIkLink>()) }],
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => PmxStructureEditEngine.Apply(source, new PmxBoneEditPatch
        {
            BoneChanges = [new PmxBoneChange { BoneIndex = 4, Ik = PmxBoneIkChange.Set(3, 10, 0.5f, [new PmxIkLink(5, false, default, default)]) }],
        }));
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

        static PmxBone[] MakeExtraBones(int count) => Enumerable.Range(0, count)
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

        // Exact boundary: 5 + 123 = 128 bones (max index 127 fits signed sbyte) stays 1-byte index width.
        PmxStructureEditSnapshot at128 = PmxStructureEditEngine.Apply(source, new PmxBoneEditPatch { AddedBones = MakeExtraBones(123) });
        Assert.Equal(128, at128.After.Bones.Count);
        Assert.Equal(1, at128.After.Header.BoneIndexSize);
        PmxModel reloaded128 = PmxStructureEditEngine.RoundTripPmx(at128.After);
        Assert.Equal(128, reloaded128.Bones.Count);
        Assert.Equal("Extra_122", reloaded128.Bones[127].Name);

        // Exact widening boundary: 5 + 124 = 129 bones (max index 128 overflows signed sbyte) widens to 2-byte index width.
        PmxStructureEditSnapshot at129 = PmxStructureEditEngine.Apply(source, new PmxBoneEditPatch { AddedBones = MakeExtraBones(124) });
        Assert.Equal(129, at129.After.Bones.Count);
        Assert.Equal(2, at129.After.Header.BoneIndexSize);
        PmxModel reloaded129 = PmxStructureEditEngine.RoundTripPmx(at129.After);
        Assert.Equal(129, reloaded129.Bones.Count);
        Assert.Equal("Extra_123", reloaded129.Bones[128].Name);
    }
}
