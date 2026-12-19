// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Numerics;
using Yukiori.Formats.Pmx.Editing;
using Xunit;

namespace Yukiori.Formats.Tests.Pmx.Editing;

public sealed class PmxWeightRepairPatchTests
{
    [Fact]
    public void NormalizesBdef1Bdef2Bdef4AndSdefToExactHandComputedWeightsAndRoundTrips()
    {
        PmxModel source = PmxStructureEditTestFixtures.CreateSyntheticModel();
        byte[] originalBytes = PmxWriter.ToBytes(source);
        string originalJson = PmxStructureEditTestFixtures.SerializeJson(source);

        // Apply unnormalized raw edits across all 4 skinning types:
        // v0 (BDEF1): bone 2, raw weight 3.5 -> expected [1, 0, 0, 0]
        // v1 (BDEF2): bones [0, 1], raw weights [1, 3] -> expected [0.25, 0.75, 0, 0] (1/4, 3/4)
        // v2 (BDEF4): bones [0, 1, 2, 3], raw weights [1, 2, 1, 4] -> expected [0.125, 0.25, 0.125, 0.5] (1/8, 2/8, 1/8, 4/8)
        // v3 (SDEF): bones [1, 2], raw weights [1, 3], valid SDEF vectors -> expected [0.25, 0.75, 0, 0] + SDEF retained
        var patch = new PmxWeightRepairPatch
        {
            RepairAllVertices = true,
            InvalidBonePolicy = PmxInvalidBonePolicy.Reject,
            VertexWeightEdits =
            [
                new PmxVertexWeightChange
                {
                    VertexIndex = 0,
                    WeightType = PmxVertexWeightType.Bdef1,
                    BoneIndices = [2, -1, -1, -1],
                    BoneWeights = [3.5f, 0f, 0f, 0f],
                },
                new PmxVertexWeightChange
                {
                    VertexIndex = 1,
                    WeightType = PmxVertexWeightType.Bdef2,
                    BoneIndices = [0, 1, -1, -1],
                    BoneWeights = [1f, 3f, 0f, 0f],
                },
                new PmxVertexWeightChange
                {
                    VertexIndex = 2,
                    WeightType = PmxVertexWeightType.Bdef4,
                    BoneIndices = [0, 1, 2, 3],
                    BoneWeights = [1f, 2f, 1f, 4f],
                },
                new PmxVertexWeightChange
                {
                    VertexIndex = 3,
                    WeightType = PmxVertexWeightType.Sdef,
                    BoneIndices = [1, 2, -1, -1],
                    BoneWeights = [1f, 3f, 0f, 0f],
                    SdefC = new Vector3(0.5f, 1f, 0f),
                    SdefR0 = new Vector3(0.25f, 1f, 0f),
                    SdefR1 = new Vector3(0.75f, 1f, 0f),
                },
            ],
        };

        (PmxModel repaired, PmxWeightRepairSummary summary) = patch.ApplyWithSummary(source);
        Assert.Equal(4, summary.InspectedVertices);
        Assert.Equal(4, summary.ModifiedVertices);
        Assert.Equal(4, summary.NormalizedVertices);
        Assert.Equal(0, summary.FallbackVertices);
        Assert.Equal(0, summary.DowngradedSdefVertices);

        PmxStructureEditSnapshot snapshot = PmxStructureEditEngine.Apply(source, patch);
        PmxModel reloaded = PmxStructureEditEngine.RoundTripPmx(snapshot.After);

        // v0 BDEF1
        Assert.Equal(PmxVertexWeightType.Bdef1, reloaded.Vertices[0].WeightType);
        Assert.Equal([2, -1, -1, -1], reloaded.Vertices[0].BoneIndices);
        Assert.Equal([1f, 0f, 0f, 0f], reloaded.Vertices[0].BoneWeights);

        // v1 BDEF2
        Assert.Equal(PmxVertexWeightType.Bdef2, reloaded.Vertices[1].WeightType);
        Assert.Equal([0, 1, -1, -1], reloaded.Vertices[1].BoneIndices);
        Assert.Equal([0.25f, 0.75f, 0f, 0f], reloaded.Vertices[1].BoneWeights);

        // v2 BDEF4
        Assert.Equal(PmxVertexWeightType.Bdef4, reloaded.Vertices[2].WeightType);
        Assert.Equal([0, 1, 2, 3], reloaded.Vertices[2].BoneIndices);
        Assert.Equal([0.125f, 0.25f, 0.125f, 0.5f], reloaded.Vertices[2].BoneWeights);

        // v3 SDEF
        Assert.Equal(PmxVertexWeightType.Sdef, reloaded.Vertices[3].WeightType);
        Assert.Equal([1, 2, -1, -1], reloaded.Vertices[3].BoneIndices);
        Assert.Equal([0.25f, 0.75f, 0f, 0f], reloaded.Vertices[3].BoneWeights);
        Assert.Equal(new Vector3(0.5f, 1f, 0f), reloaded.Vertices[3].SdefC);
        Assert.Equal(new Vector3(0.25f, 1f, 0f), reloaded.Vertices[3].SdefR0);
        Assert.Equal(new Vector3(0.75f, 1f, 0f), reloaded.Vertices[3].SdefR1);

        // Source remains unmutated, Undo restores original bytes, and ApplyWithSummary matches Engine.Apply byte-for-byte.
        Assert.Equal(originalJson, PmxStructureEditTestFixtures.SerializeJson(source));
        Assert.Equal(originalBytes, PmxWriter.ToBytes(source));
        Assert.Equal(originalBytes, PmxWriter.ToBytes(PmxStructureEditEngine.Undo(snapshot)));
        Assert.Equal(PmxStructureEditTestFixtures.SerializeJson(repaired), PmxStructureEditTestFixtures.SerializeJson(snapshot.After));
        Assert.Equal(PmxWriter.ToBytes(repaired), PmxWriter.ToBytes(snapshot.After));
    }

    [Fact]
    public void FallbackPolicyRepairsInvalidBonesZeroWeightsAndCorruptSdefVectors()
    {
        PmxModel source = PmxStructureEditTestFixtures.CreateSyntheticModel();

        // v0 (BDEF1): invalid bone 99 -> fallback to bone 1 with weight 1.0
        // v1 (BDEF2): bone 2 (w=0.6), invalid bone 50 (w=0.4) -> drops invalid slot, downgrades to BDEF1 on bone 2
        // v2 (BDEF4): valid [0: 1, 1: 3], invalid [99: 2], negative [2: -5] -> drops invalid/negative slots, normalizes [0: 0.25, 1: 0.75, -1: 0, -1: 0]
        // v3 (SDEF): valid bones [1, 2], weights [2, 2], NaN SdefC -> downgrades to BDEF2 [0.5, 0.5] with zeroed SDEF vectors
        var patch = new PmxWeightRepairPatch
        {
            RepairAllVertices = true,
            InvalidBonePolicy = PmxInvalidBonePolicy.FallbackToBone,
            FallbackBoneIndex = 1,
            VertexWeightEdits =
            [
                new PmxVertexWeightChange
                {
                    VertexIndex = 0,
                    WeightType = PmxVertexWeightType.Bdef1,
                    BoneIndices = [99, -1, -1, -1],
                    BoneWeights = [1f, 0f, 0f, 0f],
                },
                new PmxVertexWeightChange
                {
                    VertexIndex = 1,
                    WeightType = PmxVertexWeightType.Bdef2,
                    BoneIndices = [2, 50, -1, -1],
                    BoneWeights = [0.6f, 0.4f, 0f, 0f],
                },
                new PmxVertexWeightChange
                {
                    VertexIndex = 2,
                    WeightType = PmxVertexWeightType.Bdef4,
                    BoneIndices = [0, 1, 99, 2],
                    BoneWeights = [1f, 3f, 2f, -5f],
                },
                new PmxVertexWeightChange
                {
                    VertexIndex = 3,
                    WeightType = PmxVertexWeightType.Sdef,
                    BoneIndices = [1, 2, -1, -1],
                    BoneWeights = [2f, 2f, 0f, 0f],
                    SdefC = new Vector3(float.NaN, 0f, 0f),
                    SdefR0 = Vector3.One,
                    SdefR1 = Vector3.One,
                },
            ],
        };

        (PmxModel repaired, PmxWeightRepairSummary summary) = patch.ApplyWithSummary(source);
        Assert.Equal(4, summary.InspectedVertices);
        Assert.Equal(4, summary.ModifiedVertices);
        Assert.Equal(3, summary.FallbackVertices);
        Assert.Equal(1, summary.DowngradedSdefVertices);

        PmxModel reloaded = PmxStructureEditEngine.RoundTripPmx(repaired);

        Assert.Equal(PmxVertexWeightType.Bdef1, reloaded.Vertices[0].WeightType);
        Assert.Equal([1, -1, -1, -1], reloaded.Vertices[0].BoneIndices);
        Assert.Equal([1f, 0f, 0f, 0f], reloaded.Vertices[0].BoneWeights);

        Assert.Equal(PmxVertexWeightType.Bdef1, reloaded.Vertices[1].WeightType);
        Assert.Equal([2, -1, -1, -1], reloaded.Vertices[1].BoneIndices);
        Assert.Equal([1f, 0f, 0f, 0f], reloaded.Vertices[1].BoneWeights);

        Assert.Equal(PmxVertexWeightType.Bdef4, reloaded.Vertices[2].WeightType);
        Assert.Equal([0, 1, -1, -1], reloaded.Vertices[2].BoneIndices);
        Assert.Equal([0.25f, 0.75f, 0f, 0f], reloaded.Vertices[2].BoneWeights);

        Assert.Equal(PmxVertexWeightType.Bdef2, reloaded.Vertices[3].WeightType);
        Assert.Equal([1, 2, -1, -1], reloaded.Vertices[3].BoneIndices);
        Assert.Equal([0.5f, 0.5f, 0f, 0f], reloaded.Vertices[3].BoneWeights);
        Assert.Equal(Vector3.Zero, reloaded.Vertices[3].SdefC);
        Assert.Equal(Vector3.Zero, reloaded.Vertices[3].SdefR0);
        Assert.Equal(Vector3.Zero, reloaded.Vertices[3].SdefR1);
    }

    [Fact]
    public void RejectPolicyThrowsOnInvalidBoneIndexNegativeWeightZeroSumAndNanSdef()
    {
        PmxModel source = PmxStructureEditTestFixtures.CreateSyntheticModel();

        // Out-of-range bone index in BDEF2
        var badBone = new PmxWeightRepairPatch
        {
            RepairAllVertices = false,
            InvalidBonePolicy = PmxInvalidBonePolicy.Reject,
            VertexWeightEdits =
            [
                new PmxVertexWeightChange
                {
                    VertexIndex = 1,
                    WeightType = PmxVertexWeightType.Bdef2,
                    BoneIndices = [0, 99, -1, -1],
                    BoneWeights = [0.5f, 0.5f, 0f, 0f],
                },
            ],
        };
        Assert.Throws<ArgumentOutOfRangeException>(() => PmxStructureEditEngine.Apply(source, badBone));

        // Negative weight in BDEF4
        var negWeight = new PmxWeightRepairPatch
        {
            RepairAllVertices = false,
            InvalidBonePolicy = PmxInvalidBonePolicy.Reject,
            VertexWeightEdits =
            [
                new PmxVertexWeightChange
                {
                    VertexIndex = 2,
                    WeightType = PmxVertexWeightType.Bdef4,
                    BoneIndices = [0, 1, 2, 3],
                    BoneWeights = [0.5f, -0.1f, 0.4f, 0.2f],
                },
            ],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, negWeight));

        // Zero total weight sum
        var zeroSum = new PmxWeightRepairPatch
        {
            RepairAllVertices = false,
            InvalidBonePolicy = PmxInvalidBonePolicy.Reject,
            VertexWeightEdits =
            [
                new PmxVertexWeightChange
                {
                    VertexIndex = 2,
                    WeightType = PmxVertexWeightType.Bdef4,
                    BoneIndices = [0, 1, -1, -1],
                    BoneWeights = [0f, 0f, 0f, 0f],
                },
            ],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, zeroSum));

        // Non-finite SDEF vector
        var badSdef = new PmxWeightRepairPatch
        {
            RepairAllVertices = false,
            InvalidBonePolicy = PmxInvalidBonePolicy.Reject,
            VertexWeightEdits =
            [
                new PmxVertexWeightChange
                {
                    VertexIndex = 3,
                    WeightType = PmxVertexWeightType.Sdef,
                    BoneIndices = [1, 2, -1, -1],
                    BoneWeights = [0.5f, 0.5f, 0f, 0f],
                    SdefC = new Vector3(0f, float.PositiveInfinity, 0f),
                },
            ],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, badSdef));
    }

    [Fact]
    public void RejectsInvalidFallbackBoneIndexAndQdefOnPmx20()
    {
        PmxModel source = PmxStructureEditTestFixtures.CreateSyntheticModel(version: 2.0f);

        var badFallback = new PmxWeightRepairPatch
        {
            InvalidBonePolicy = PmxInvalidBonePolicy.FallbackToBone,
            FallbackBoneIndex = 5,
        };
        Assert.Throws<ArgumentOutOfRangeException>(() => PmxStructureEditEngine.Apply(source, badFallback));

        var qdefOn20 = new PmxWeightRepairPatch
        {
            RepairAllVertices = false,
            VertexWeightEdits =
            [
                new PmxVertexWeightChange
                {
                    VertexIndex = 2,
                    WeightType = PmxVertexWeightType.Qdef,
                    BoneIndices = [0, 1, 2, 3],
                    BoneWeights = [0.25f, 0.25f, 0.25f, 0.25f],
                },
            ],
        };
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(source, qdefOn20));
    }

    [Fact]
    public void EnforcesExactFloat32ComplementInvariantOnBdef2AndSdefForPmxWriter()
    {
        PmxModel source = PmxStructureEditTestFixtures.CreateSyntheticModel();

        // 0.6f + 0.4f has 0.4f != (1f - 0.6f) in IEEE-754 float32, which PmxWriter strictly rejects.
        // PmxWeightRepairPatch must enforce exact w1 == 1f - w0 so PMX binary export succeeds.
        var patch = new PmxWeightRepairPatch
        {
            RepairAllVertices = false,
            InvalidBonePolicy = PmxInvalidBonePolicy.Reject,
            VertexWeightEdits =
            [
                new PmxVertexWeightChange
                {
                    VertexIndex = 1,
                    WeightType = PmxVertexWeightType.Bdef2,
                    BoneIndices = [0, 1, -1, -1],
                    BoneWeights = [0.6f, 0.4f, 0f, 0f],
                },
                new PmxVertexWeightChange
                {
                    VertexIndex = 3,
                    WeightType = PmxVertexWeightType.Sdef,
                    BoneIndices = [1, 2, -1, -1],
                    BoneWeights = [0.6f, 0.4f, 0f, 0f],
                    SdefC = new Vector3(0.5f, 0.5f, 0f),
                    SdefR0 = new Vector3(0.25f, 0.5f, 0f),
                    SdefR1 = new Vector3(0.75f, 0.5f, 0f),
                },
            ],
        };

        PmxStructureEditSnapshot snapshot = PmxStructureEditEngine.Apply(source, patch);
        PmxModel reloaded = PmxStructureEditEngine.RoundTripPmx(snapshot.After);

        Assert.Equal(1f - reloaded.Vertices[1].BoneWeights[0], reloaded.Vertices[1].BoneWeights[1]);
        Assert.Equal(1f - reloaded.Vertices[3].BoneWeights[0], reloaded.Vertices[3].BoneWeights[1]);
    }

    [Fact]
    public void HandlesIsEmptyPrecedenceTwoBoneNegativeWeightFallbackDuplicateSdefQdefSubsetAndRejectBoundaries()
    {
        PmxModel pmx21 = PmxStructureEditTestFixtures.CreateSyntheticModel(version: 2.1f);

        // IsEmpty consistency: non-null empty TargetVertexIndices overrides RepairAllVertices=true
        var emptyTargetOverride = new PmxWeightRepairPatch
        {
            RepairAllVertices = true,
            TargetVertexIndices = Array.Empty<int>(),
        };
        Assert.True(emptyTargetOverride.IsEmpty);
        (_, PmxWeightRepairSummary emptySummary) = emptyTargetOverride.ApplyWithSummary(pmx21);
        Assert.Equal(0, emptySummary.InspectedVertices);
        Assert.Equal(0, emptySummary.ModifiedVertices);

        // Two-bone negative weight fallback counting + SDEF duplicate bone (b0 == b1) downgrade + PMX 2.1 QDEF normalization
        var repairPatch = new PmxWeightRepairPatch
        {
            RepairAllVertices = false,
            InvalidBonePolicy = PmxInvalidBonePolicy.FallbackToBone,
            FallbackBoneIndex = 0,
            VertexWeightEdits =
            [
                // Valid bone 1 but negative weight on slot 1 -> downgrades to BDEF1(bone 0) and counts as FallbackVertices
                new PmxVertexWeightChange
                {
                    VertexIndex = 1,
                    WeightType = PmxVertexWeightType.Bdef2,
                    BoneIndices = [0, 1, -1, -1],
                    BoneWeights = [0.75f, -0.25f, 0f, 0f],
                },
                // PMX 2.1 QDEF normalization
                new PmxVertexWeightChange
                {
                    VertexIndex = 2,
                    WeightType = PmxVertexWeightType.Qdef,
                    BoneIndices = [0, 1, 2, 3],
                    BoneWeights = [2f, 2f, 4f, 8f],
                },
                // SDEF duplicate bone b0 == b1 -> downgrades to BDEF1 with zeroed SDEF vectors
                new PmxVertexWeightChange
                {
                    VertexIndex = 3,
                    WeightType = PmxVertexWeightType.Sdef,
                    BoneIndices = [2, 2, -1, -1],
                    BoneWeights = [0.4f, 0.6f, 0f, 0f],
                    SdefC = new Vector3(0.5f, 0.5f, 0f),
                    SdefR0 = new Vector3(0.25f, 0.5f, 0f),
                    SdefR1 = new Vector3(0.75f, 0.5f, 0f),
                },
            ],
        };

        (PmxModel repaired, PmxWeightRepairSummary summary) = repairPatch.ApplyWithSummary(pmx21);
        Assert.Equal(3, summary.InspectedVertices);
        Assert.Equal(1, summary.FallbackVertices);
        Assert.Equal(1, summary.DowngradedSdefVertices);

        PmxModel reloaded = PmxStructureEditEngine.RoundTripPmx(repaired);
        Assert.Equal(PmxVertexWeightType.Bdef1, reloaded.Vertices[1].WeightType);
        Assert.Equal([0, -1, -1, -1], reloaded.Vertices[1].BoneIndices);
        Assert.Equal([1f, 0f, 0f, 0f], reloaded.Vertices[1].BoneWeights);

        Assert.Equal(PmxVertexWeightType.Qdef, reloaded.Vertices[2].WeightType);
        Assert.Equal([0.125f, 0.125f, 0.25f, 0.5f], reloaded.Vertices[2].BoneWeights);

        Assert.Equal(PmxVertexWeightType.Bdef1, reloaded.Vertices[3].WeightType);
        Assert.Equal([2, -1, -1, -1], reloaded.Vertices[3].BoneIndices);
        Assert.Equal([1f, 0f, 0f, 0f], reloaded.Vertices[3].BoneWeights);
        Assert.Equal(Vector3.Zero, reloaded.Vertices[3].SdefC);
        Assert.Equal(Vector3.Zero, reloaded.Vertices[3].SdefR0);
        Assert.Equal(Vector3.Zero, reloaded.Vertices[3].SdefR1);

        // TargetVertexIndices subset filtering inspects only targeted vertices
        var subsetPatch = new PmxWeightRepairPatch
        {
            RepairAllVertices = true,
            TargetVertexIndices = [0, 2],
        };
        Assert.False(subsetPatch.IsEmpty);
        (_, PmxWeightRepairSummary subsetSummary) = subsetPatch.ApplyWithSummary(pmx21);
        Assert.Equal(2, subsetSummary.InspectedVertices);

        // All-slots-invalid fallback across BDEF2/SDEF/BDEF4 -> FallbackBoneIndex=1
        var allInvalidFallback = new PmxWeightRepairPatch
        {
            RepairAllVertices = false,
            InvalidBonePolicy = PmxInvalidBonePolicy.FallbackToBone,
            FallbackBoneIndex = 1,
            VertexWeightEdits =
            [
                new PmxVertexWeightChange { VertexIndex = 1, WeightType = PmxVertexWeightType.Bdef2, BoneIndices = [99, 98, -1, -1], BoneWeights = [0.5f, 0.5f, 0f, 0f] },
                new PmxVertexWeightChange { VertexIndex = 2, WeightType = PmxVertexWeightType.Bdef4, BoneIndices = [99, 98, 97, 96], BoneWeights = [1f, 1f, 1f, 1f] },
                new PmxVertexWeightChange { VertexIndex = 3, WeightType = PmxVertexWeightType.Sdef, BoneIndices = [99, 98, -1, -1], BoneWeights = [0.5f, 0.5f, 0f, 0f], SdefC = Vector3.One },
            ],
        };
        (PmxModel allFallbacksModel, PmxWeightRepairSummary allFallbacksSummary) = allInvalidFallback.ApplyWithSummary(pmx21);
        Assert.Equal(3, allFallbacksSummary.FallbackVertices);
        Assert.Equal(1, allFallbacksSummary.DowngradedSdefVertices);
        for (int vi = 1; vi <= 3; vi++)
        {
            Assert.Equal(PmxVertexWeightType.Bdef1, allFallbacksModel.Vertices[vi].WeightType);
            Assert.Equal([1, -1, -1, -1], allFallbacksModel.Vertices[vi].BoneIndices);
            Assert.Equal([1f, 0f, 0f, 0f], allFallbacksModel.Vertices[vi].BoneWeights);
        }

        // Zero-bone model fallback throws InvalidOperationException
        var zeroBoneModel = new PmxModel
        {
            Header = pmx21.Header,
            Name = "NoBones",
            EnglishName = "NoBones",
            Comment = "",
            EnglishComment = "",
            Vertices = pmx21.Vertices,
            Faces = pmx21.Faces,
            Textures = pmx21.Textures,
            Materials = pmx21.Materials,
            Bones = Array.Empty<PmxBone>(),
            Morphs = Array.Empty<PmxMorph>(),
            DisplayFrames = Array.Empty<PmxDisplayFrame>(),
            RigidBodies = Array.Empty<PmxRigidBody>(),
            Joints = Array.Empty<PmxJoint>(),
            SoftBodies = Array.Empty<PmxSoftBody>(),
        };
        Assert.Throws<InvalidOperationException>(() => PmxStructureEditEngine.Apply(zeroBoneModel, new PmxWeightRepairPatch
        {
            RepairAllVertices = true,
            InvalidBonePolicy = PmxInvalidBonePolicy.FallbackToBone,
            FallbackBoneIndex = 0,
        }));

        // Reject fine-grained boundaries: BDEF1 out-of-range bone, BDEF1 zero weight, BDEF4 boneIndex == -1 with positive weight
        Assert.Throws<ArgumentOutOfRangeException>(() => PmxStructureEditEngine.Apply(pmx21, new PmxWeightRepairPatch
        {
            RepairAllVertices = false,
            InvalidBonePolicy = PmxInvalidBonePolicy.Reject,
            VertexWeightEdits = [new PmxVertexWeightChange { VertexIndex = 0, WeightType = PmxVertexWeightType.Bdef1, BoneIndices = [99, -1, -1, -1], BoneWeights = [1f, 0f, 0f, 0f] }],
        }));
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(pmx21, new PmxWeightRepairPatch
        {
            RepairAllVertices = false,
            InvalidBonePolicy = PmxInvalidBonePolicy.Reject,
            VertexWeightEdits = [new PmxVertexWeightChange { VertexIndex = 0, WeightType = PmxVertexWeightType.Bdef1, BoneIndices = [0, -1, -1, -1], BoneWeights = [0f, 0f, 0f, 0f] }],
        }));
        Assert.Throws<ArgumentException>(() => PmxStructureEditEngine.Apply(pmx21, new PmxWeightRepairPatch
        {
            RepairAllVertices = false,
            InvalidBonePolicy = PmxInvalidBonePolicy.Reject,
            VertexWeightEdits = [new PmxVertexWeightChange { VertexIndex = 2, WeightType = PmxVertexWeightType.Bdef4, BoneIndices = [0, -1, -1, -1], BoneWeights = [0.5f, 0.5f, 0f, 0f] }],
        }));
    }
}
