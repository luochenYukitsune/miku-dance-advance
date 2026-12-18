// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Formats.Pmx.Editing;
using Xunit;

namespace Yukiori.Formats.Tests.Pmx.Editing;

public sealed class PmxStructureEditEngineTests
{
    [Fact]
    public void CompositeBatchOnRichPmx21FixtureRoundTripsAllFourPatchesAndUndoesByteIdentically()
    {
        PmxModel rich = PmxStructureEditTestFixtures.LoadRichPmx21Fixture(out byte[] originalBytes);
        string originalJson = PmxStructureEditTestFixtures.SerializeJson(rich);

        IPmxStructurePatch[] batch =
        [
            new PmxBoneEditPatch
            {
                BoneChanges =
                [
                    new PmxBoneChange
                    {
                        BoneIndex = 0,
                        Name = "ルート中心",
                        EnglishName = "RootCenter",
                        Position = new Vector3(0f, 0.25f, 0f),
                        DeformDepth = 0,
                    },
                ],
            },
            new PmxMorphEditPatch
            {
                AddedMorphs =
                [
                    new PmxMorph
                    {
                        Name = "BlinkPos",
                        EnglishName = "BlinkPos",
                        ControlPanel = 2,
                        Type = PmxMorphType.Position,
                        PositionOffsets = [new PmxMorph.PositionOffset(0, new Vector3(0f, -0.125f, 0f))],
                    },
                ],
            },
            new PmxWeightRepairPatch
            {
                RepairAllVertices = false,
                TargetVertexIndices = [1, 2, 3],
                VertexWeightEdits =
                [
                    new PmxVertexWeightChange
                    {
                        VertexIndex = 2,
                        WeightType = PmxVertexWeightType.Bdef4,
                        BoneIndices = [0, 1, 2, 3],
                        BoneWeights = [2f, 2f, 2f, 2f],
                    },
                ],
            },
            new PmxPhysicsEditPatch
            {
                RigidBodyChanges =
                [
                    new PmxRigidBodyChange
                    {
                        RigidBodyIndex = 0,
                        Mass = 1.75f,
                        Friction = 0.75f,
                    },
                ],
                JointChanges =
                [
                    new PmxJointChange
                    {
                        JointIndex = 0,
                        Type = PmxJointType.Hinge,
                    },
                ],
            },
        ];

        PmxStructureEditSnapshot snapshot = PmxStructureEditEngine.ApplyBatch(rich, batch);

        // Input model was never mutated.
        Assert.Equal(originalJson, PmxStructureEditTestFixtures.SerializeJson(rich));

        // Round-trip the edited PMX 2.1 model through PmxWriter -> PmxReader.
        PmxModel reloaded = PmxStructureEditEngine.RoundTripPmx(snapshot.After);
        Assert.Equal("ルート中心", reloaded.Bones[0].Name);
        Assert.Equal(new Vector3(0f, 0.25f, 0f), reloaded.Bones[0].Position);
        Assert.Equal(9, reloaded.Morphs.Count);
        Assert.Equal("BlinkPos", reloaded.Morphs[8].Name);
        Assert.Equal([0.25f, 0.25f, 0.25f, 0.25f], reloaded.Vertices[2].BoneWeights);
        Assert.Equal(1.75f, reloaded.RigidBodies[0].Mass);
        Assert.Equal(PmxJointType.Hinge, reloaded.Joints[0].Type);

        // Untouched PMX 2.1 sections remain intact.
        Assert.Single(reloaded.SoftBodies);
        Assert.Equal(rich.SoftBodies[0].Name, reloaded.SoftBodies[0].Name);
        Assert.Equal(PmxVertexWeightType.Qdef, reloaded.Vertices[4].WeightType);
        Assert.Equal(PmxMorphType.Flip, reloaded.Morphs[5].Type);
        Assert.Equal(PmxMorphType.Impulse, reloaded.Morphs[6].Type);

        // Undo restores byte-for-byte identical PMX 2.1 file.
        PmxModel undone = PmxStructureEditEngine.Undo(snapshot);
        Assert.Equal(originalBytes, PmxWriter.ToBytes(undone));

        // Redo matches the edited model again.
        PmxModel redone = PmxStructureEditEngine.Redo(snapshot);
        Assert.Equal(PmxStructureEditTestFixtures.SerializeJson(snapshot.After), PmxStructureEditTestFixtures.SerializeJson(redone));
    }

    [Fact]
    public void ApplyBatchIsAtomicWhenALaterPatchFailsAndSupportsUtf16LeEncoding()
    {
        PmxModel source = PmxStructureEditTestFixtures.CreateSyntheticModel(version: 2.0f, encoding: PmxTextEncoding.Utf16LittleEndian);
        string originalJson = PmxStructureEditTestFixtures.SerializeJson(source);

        IPmxStructurePatch[] failingBatch =
        [
            new PmxBoneEditPatch
            {
                BoneChanges = [new PmxBoneChange { BoneIndex = 1, Name = "上半身改" }],
            },
            new PmxPhysicsEditPatch
            {
                RigidBodyChanges = [new PmxRigidBodyChange { RigidBodyIndex = 0, Mass = -5f }],
            },
        ];

        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.ApplyBatch(source, failingBatch));
        Assert.Equal(originalJson, PmxStructureEditTestFixtures.SerializeJson(source));

        // Valid UTF-16LE edit preserves text encoding through round-trip.
        PmxStructureEditSnapshot ok = PmxStructureEditEngine.Apply(source, failingBatch[0]);
        PmxModel reloaded = PmxStructureEditEngine.RoundTripPmx(ok.After);
        Assert.Equal(PmxTextEncoding.Utf16LittleEndian, reloaded.Header.TextEncoding);
        Assert.Equal("上半身改", reloaded.Bones[1].Name);
    }

    [Fact]
    public void ImmutableHistorySupportsMultiStepUndoRedoAndBranching()
    {
        PmxModel initial = PmxStructureEditTestFixtures.CreateSyntheticModel();
        byte[] initialBytes = PmxWriter.ToBytes(initial);

        PmxStructureEditHistory h0 = PmxStructureEditHistory.Create(initial);
        Assert.False(h0.CanUndo);
        Assert.False(h0.CanRedo);
        Assert.Throws<InvalidOperationException>(() => h0.Undo());
        Assert.Throws<InvalidOperationException>(() => h0.Redo());

        var p1 = new PmxBoneEditPatch
        {
            BoneChanges = [new PmxBoneChange { BoneIndex = 1, Name = "TorsoStep1" }],
        };
        var p2 = new PmxPhysicsEditPatch
        {
            RigidBodyChanges = [new PmxRigidBodyChange { RigidBodyIndex = 1, Mass = 4.5f }],
        };
        var p3 = new PmxMorphEditPatch
        {
            UpdatedMorphs = [new PmxMorphUpdate { MorphIndex = 0, Name = "SmileBranch" }],
        };

        PmxStructureEditHistory h1 = h0.Apply(p1);
        PmxStructureEditHistory h2 = h1.Apply(p2);

        Assert.Equal(2, h2.UndoCount);
        Assert.Equal(0, h2.RedoCount);
        Assert.Equal("TorsoStep1", h2.Current.Bones[1].Name);
        Assert.Equal(4.5f, h2.Current.RigidBodies[1].Mass);

        PmxStructureEditHistory hBack1 = h2.Undo();
        Assert.Equal(1, hBack1.UndoCount);
        Assert.Equal(1, hBack1.RedoCount);
        Assert.Equal("TorsoStep1", hBack1.Current.Bones[1].Name);
        Assert.Equal(1.5f, hBack1.Current.RigidBodies[1].Mass);

        PmxStructureEditHistory hBack0 = hBack1.Undo();
        Assert.Equal(0, hBack0.UndoCount);
        Assert.Equal(2, hBack0.RedoCount);
        Assert.Equal(initialBytes, PmxWriter.ToBytes(hBack0.Current));

        PmxStructureEditHistory hFwd1 = hBack0.Redo();
        Assert.Equal("TorsoStep1", hFwd1.Current.Bones[1].Name);
        Assert.Equal(1, hFwd1.RedoCount);

        // Applying a new patch after Undo drops the redo tail while leaving older history instances untouched.
        PmxStructureEditHistory hBranch = hFwd1.Apply(p3);
        Assert.Equal(2, hBranch.UndoCount);
        Assert.Equal(0, hBranch.RedoCount);
        Assert.Equal("SmileBranch", hBranch.Current.Morphs[0].Name);
        Assert.Equal(1.5f, hBranch.Current.RigidBodies[1].Mass);

        // Earlier immutable history state h2 is unaffected by branching.
        Assert.Equal(4.5f, h2.Current.RigidBodies[1].Mass);
        Assert.Equal("SmilePos", h2.Current.Morphs[0].Name);
    }
}
