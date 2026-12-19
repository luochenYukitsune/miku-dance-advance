// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using Xunit;
using Yukiori.Formats;
using Yukiori.Formats.Interchange;

namespace Yukiori.Formats.Tests;

public sealed class NeutralMeshConversionCoreTests
{
    [Fact]
    public void MultiMaterialPerFacePartitioning_ConservesFaceVertexCountsAndTopologyThroughPmxRoundtrip()
    {
        var input = new NeutralMeshConversionInput(
            Name: "MultiMatCharacter",
            Vertices: CreateQuadStripVertices(6),
            Indices:
            [
                0, 1, 2, // Material 0 (Hair)
                2, 1, 3, // Material 1 (Skin)
                2, 3, 4, // Material 2 (Ribbon)
                4, 3, 5  // Material 2 (Ribbon)
            ],
            Materials:
            [
                CreateMaterial("Hair", new Vector4(0.2f, 0.4f, 0.9f, 1f)),
                CreateMaterial("Skin", new Vector4(1.0f, 0.85f, 0.78f, 1f)),
                CreateMaterial("Ribbon", new Vector4(0.95f, 0.2f, 0.35f, 1f))
            ],
            Textures: [],
            Submeshes:
            [
                new SubmeshMaterialRange(MaterialIndex: 0, IndexStart: 0, IndexCount: 3),
                new SubmeshMaterialRange(MaterialIndex: 1, IndexStart: 3, IndexCount: 3),
                new SubmeshMaterialRange(MaterialIndex: 2, IndexStart: 6, IndexCount: 6)
            ],
            Bones: [new NeutralMeshBone("Root", -1, Vector3.Zero, true, true)]);

        var result = NeutralMeshConversionCore.ConvertToPmx(input);
        PmxModel roundtripped = RoundtripPmx(result.Package.Model);

        Assert.Equal(3, roundtripped.Materials.Count);
        Assert.Equal(3, roundtripped.Materials[0].FaceVertexCount);
        Assert.Equal(3, roundtripped.Materials[1].FaceVertexCount);
        Assert.Equal(6, roundtripped.Materials[2].FaceVertexCount);
        Assert.Equal(12, roundtripped.Materials.Sum(static m => m.FaceVertexCount));
        Assert.Equal(roundtripped.Faces.Count * 3, roundtripped.Materials.Sum(static m => m.FaceVertexCount));
        Assert.Equal(
            [new PmxTriangle(0, 1, 2), new PmxTriangle(2, 1, 3), new PmxTriangle(2, 3, 4), new PmxTriangle(4, 3, 5)],
            roundtripped.Faces);

        var partitionDiag = Assert.Single(result.Diagnostics.GetByCategory(ConversionDiagnosticCategory.MaterialPartition));
        Assert.Equal(ConversionFidelity.Preserved, partitionDiag.Fidelity);
        Assert.Equal(ConversionDiagnosticCodes.MaterialPartitionPreserved, partitionDiag.Code);
        Assert.False(result.Diagnostics.HasLoss);
        Assert.False(result.Diagnostics.HasTruncation);
    }

    [Fact]
    public void InterleavedSubmeshMaterialRanges_StablyGroupByMaterialConservingAllTrianglesAndWinding()
    {
        var input = new NeutralMeshConversionInput(
            Name: "InterleavedMesh",
            Vertices: CreateQuadStripVertices(6),
            Indices:
            [
                0, 1, 2, // T0 -> Mat 2
                2, 1, 3, // T1 -> Mat 0
                2, 3, 4, // T2 -> Mat 2
                4, 3, 5  // T3 -> Mat 0
            ],
            Materials:
            [
                CreateMaterial("Mat0", Vector4.One),
                CreateMaterial("Mat1Unused", Vector4.One),
                CreateMaterial("Mat2", Vector4.One)
            ],
            Textures: [],
            Submeshes:
            [
                new SubmeshMaterialRange(MaterialIndex: 2, IndexStart: 0, IndexCount: 3),
                new SubmeshMaterialRange(MaterialIndex: 0, IndexStart: 3, IndexCount: 3),
                new SubmeshMaterialRange(MaterialIndex: 2, IndexStart: 6, IndexCount: 3),
                new SubmeshMaterialRange(MaterialIndex: 0, IndexStart: 9, IndexCount: 3)
            ],
            Bones: [new NeutralMeshBone("Root", -1, Vector3.Zero)]);

        var result = NeutralMeshConversionCore.ConvertToPmx(input);
        PmxModel roundtripped = RoundtripPmx(result.Package.Model);

        Assert.Equal(6, roundtripped.Materials[0].FaceVertexCount);
        Assert.Equal(0, roundtripped.Materials[1].FaceVertexCount);
        Assert.Equal(6, roundtripped.Materials[2].FaceVertexCount);
        Assert.Equal(
            [
                new PmxTriangle(2, 1, 3), // Mat 0 first (T1)
                new PmxTriangle(4, 3, 5), // Mat 0 second (T3)
                new PmxTriangle(0, 1, 2), // Mat 2 first (T0)
                new PmxTriangle(2, 3, 4)  // Mat 2 second (T2)
            ],
            roundtripped.Faces);

        var partitionDiag = Assert.Single(result.Diagnostics.GetByCategory(ConversionDiagnosticCategory.MaterialPartition));
        Assert.Equal(ConversionFidelity.Preserved, partitionDiag.Fidelity);
        Assert.Equal(ConversionDiagnosticCodes.MaterialPartitionReordered, partitionDiag.Code);
    }

    [Fact]
    public void SubmeshMaterialRanges_ValidateCoverageAndReportLostOnLegacyMultiMaterialFallback()
    {
        var vertices = CreateQuadStripVertices(4);
        int[] indices = [0, 1, 2, 2, 1, 3];
        var materials = new[]
        {
            CreateMaterial("MatA", Vector4.One),
            CreateMaterial("MatB", Vector4.One)
        };
        var bones = new[] { new NeutralMeshBone("Root", -1, Vector3.Zero) };

        // Overlap rejected
        var overlapInput = new NeutralMeshConversionInput(
            "Overlap", vertices, indices, materials, [],
            Submeshes: [new SubmeshMaterialRange(0, 0, 6), new SubmeshMaterialRange(1, 3, 3)],
            Bones: bones);
        Assert.Throws<ArgumentException>(() => NeutralMeshConversionCore.ConvertToPmx(overlapInput));

        // Gap rejected
        var gapInput = new NeutralMeshConversionInput(
            "Gap", vertices, indices, materials, [],
            Submeshes: [new SubmeshMaterialRange(0, 0, 3)],
            Bones: bones);
        Assert.Throws<ArgumentException>(() => NeutralMeshConversionCore.ConvertToPmx(gapInput));

        // Non-multiple-of-3 rejected
        var unalignedInput = new NeutralMeshConversionInput(
            "Unaligned", vertices, indices, materials, [],
            Submeshes: [new SubmeshMaterialRange(0, 0, 4), new SubmeshMaterialRange(1, 4, 2)],
            Bones: bones);
        Assert.Throws<ArgumentException>(() => NeutralMeshConversionCore.ConvertToPmx(unalignedInput));

        // Out-of-range material index rejected
        var badMatInput = new NeutralMeshConversionInput(
            "BadMat", vertices, indices, materials, [],
            Submeshes: [new SubmeshMaterialRange(2, 0, 6)],
            Bones: bones);
        Assert.Throws<ArgumentOutOfRangeException>(() => NeutralMeshConversionCore.ConvertToPmx(badMatInput));

        // Multi-material without Submeshes: strict mode throws; default fallback emits explicit Lost diagnostic
        var noSubmeshInput = new NeutralMeshConversionInput("NoSubmesh", vertices, indices, materials, [], Bones: bones);
        Assert.Throws<ArgumentException>(() => NeutralMeshConversionCore.ConvertToPmx(
            noSubmeshInput,
            new NeutralMeshPmxConversionOptions { AllowImplicitSingleMaterialFallback = false }));

        var fallbackResult = NeutralMeshConversionCore.ConvertToPmx(noSubmeshInput);
        Assert.Equal(6, fallbackResult.Package.Model.Materials[0].FaceVertexCount);
        Assert.Equal(0, fallbackResult.Package.Model.Materials[1].FaceVertexCount);
        var fallbackDiag = Assert.Single(fallbackResult.Diagnostics.GetByCategory(ConversionDiagnosticCategory.MaterialPartition));
        Assert.Equal(ConversionFidelity.Lost, fallbackDiag.Fidelity);
        Assert.Equal(ConversionDiagnosticCodes.MaterialPartitionFallbackFirst, fallbackDiag.Code);
        Assert.Equal(1, fallbackDiag.AffectedCount);
    }

    [Fact]
    public void SkinningWeights_5To8InfluencesTruncateToTop4RenormalizeWithin1e6AndEmitTruncatedDiagnostic()
    {
        var bones = Enumerable.Range(0, 8)
            .Select(i => new NeutralMeshBone($"Bone_{i}", i == 0 ? -1 : 0, new Vector3(0, i, 0)))
            .ToArray();

        // 5 influences: dominant weight at slot 4 (bone 4 = 0.50), dropped = 0.05 / 1.00 = 0.05
        var v5 = new NeutralMeshVertex(
            new Vector3(0, 0, 0), Vector3.UnitZ, Vector2.Zero,
            BoneIndices: [0, 1, 2, 3, 4],
            BoneWeights: [0.05f, 0.15f, 0.10f, 0.20f, 0.50f]);

        // 6 influences: top 4 are bones 5(0.40), 3(0.25), 1(0.15), 0(0.10); dropped = 0.06 + 0.04 = 0.10
        var v6 = new NeutralMeshVertex(
            new Vector3(1, 0, 0), Vector3.UnitZ, Vector2.UnitX,
            BoneIndices: [0, 1, 2, 3, 4, 5],
            BoneWeights: [0.10f, 0.15f, 0.06f, 0.25f, 0.04f, 0.40f]);

        // 7 influences: equal weights on slots 2..6 to test deterministic order tie-break
        var v7 = new NeutralMeshVertex(
            new Vector3(0, 1, 0), Vector3.UnitZ, Vector2.UnitY,
            BoneIndices: [0, 1, 2, 3, 4, 5, 6],
            BoneWeights: [0.40f, 0.30f, 0.06f, 0.06f, 0.06f, 0.06f, 0.06f]);

        // 8 influences: top 4 are bones 4..7 (0.20 each), dropped 4 are bones 0..3 (0.05 each -> dropped ratio = 0.20)
        var v8 = new NeutralMeshVertex(
            new Vector3(1, 1, 0), Vector3.UnitZ, Vector2.One,
            BoneIndices: [0, 1, 2, 3, 4, 5, 6, 7],
            BoneWeights: [0.05f, 0.05f, 0.05f, 0.05f, 0.20f, 0.20f, 0.20f, 0.20f]);

        var input = new NeutralMeshConversionInput(
            "HeavySkinned",
            [v5, v6, v7, v8],
            [0, 1, 2, 2, 1, 3],
            [CreateMaterial("Body", Vector4.One)],
            [],
            Bones: bones);

        var result = NeutralMeshConversionCore.ConvertToPmx(input);
        PmxModel pmx = RoundtripPmx(result.Package.Model);

        // Verify v5: retained [4, 3, 1, 2] with sum 0.95 -> [0.50/0.95, 0.20/0.95, 0.15/0.95, 0.10/0.95]
        Assert.Equal(PmxVertexWeightType.Bdef4, pmx.Vertices[0].WeightType);
        Assert.Equal([4, 3, 1, 2], pmx.Vertices[0].BoneIndices);
        Assert.True(Math.Abs(pmx.Vertices[0].BoneWeights[0] - (0.50 / 0.95)) <= 1e-6);
        Assert.True(Math.Abs(pmx.Vertices[0].BoneWeights[1] - (0.20 / 0.95)) <= 1e-6);
        Assert.True(Math.Abs(pmx.Vertices[0].BoneWeights[2] - (0.15 / 0.95)) <= 1e-6);
        Assert.True(Math.Abs(pmx.Vertices[0].BoneWeights[3] - (0.10 / 0.95)) <= 1e-6);

        // Verify v6: retained [5, 3, 1, 0] with sum 0.90
        Assert.Equal([5, 3, 1, 0], pmx.Vertices[1].BoneIndices);
        Assert.True(Math.Abs(pmx.Vertices[1].BoneWeights[0] - (0.40 / 0.90)) <= 1e-6);

        // Verify v7: deterministic tie-break retains bones [0, 1, 2, 3]
        Assert.Equal([0, 1, 2, 3], pmx.Vertices[2].BoneIndices);

        // Verify v8: retained [4, 5, 6, 7], each renormalized to 0.25
        Assert.Equal([4, 5, 6, 7], pmx.Vertices[3].BoneIndices);
        for (int s = 0; s < 4; s++)
            Assert.True(Math.Abs(pmx.Vertices[3].BoneWeights[s] - 0.25) <= 1e-6);

        // Every vertex total weight error <= 1e-6
        for (int i = 0; i < pmx.Vertices.Count; i++)
        {
            double weightSum = pmx.Vertices[i].BoneWeights.Sum(static w => (double)w);
            Assert.True(Math.Abs(weightSum - 1.0) <= 1e-6, $"Vertex {i} normalized weight sum {weightSum} exceeded 1e-6 tolerance.");
        }

        // Verify explicit Truncated diagnostic
        var truncDiag = Assert.Single(result.Diagnostics.GetByFidelity(ConversionFidelity.Truncated));
        Assert.Equal(ConversionDiagnosticCategory.SkinningWeights, truncDiag.Category);
        Assert.Equal(ConversionDiagnosticCodes.SkinningWeightsTruncated, truncDiag.Code);
        Assert.Equal(4, truncDiag.AffectedCount);
        Assert.NotNull(truncDiag.MaxDeviation);
        Assert.True(Math.Abs(truncDiag.MaxDeviation!.Value - 0.20) <= 1e-6);
        Assert.True(result.Diagnostics.HasTruncation);
        Assert.True(result.Diagnostics.RequiresPreWriteNotice);
    }

    [Fact]
    public void SkinningWeights_CoalescesDuplicatesWithoutFalseTruncation_HandlesSdefQdef_AndRejectsOutOfRangePast4()
    {
        var bones = Enumerable.Range(0, 5)
            .Select(i => new NeutralMeshBone($"B{i}", i == 0 ? -1 : 0, new Vector3(0, i, 0)))
            .ToArray();

        var input = new NeutralMeshConversionInput(
            "CoalesceAndHints",
            [
                // 6 raw slots -> only 2 unique bones (1: 0.80, 0: 0.20) -> SDEF preserved, no truncation!
                new NeutralMeshVertex(
                    Vector3.Zero, Vector3.UnitZ, Vector2.Zero,
                    BoneIndices: [1, 0, 1, -1, 1, 0],
                    BoneWeights: [0.2f, 0.1f, 0.3f, 0.9f, 0.3f, 0.1f],
                    WeightHint: NeutralVertexWeightHint.Sdef,
                    SdefC: new Vector3(0.1f, 0.2f, 0.3f),
                    SdefR0: new Vector3(0.4f, 0.5f, 0.6f),
                    SdefR1: new Vector3(0.7f, 0.8f, 0.9f)),
                // 4 bones with QDEF hint -> PMX 2.1 QDEF under Auto, BDEF4 under PMX 2.0
                new NeutralMeshVertex(
                    Vector3.UnitX, Vector3.UnitZ, Vector2.UnitX,
                    BoneIndices: [0, 1, 2, 3],
                    BoneWeights: [0.4f, 0.3f, 0.2f, 0.1f],
                    WeightHint: NeutralVertexWeightHint.Qdef),
                new NeutralMeshVertex(Vector3.UnitY, Vector3.UnitZ, Vector2.UnitY)
            ],
            [0, 1, 2],
            [CreateMaterial("Mat", Vector4.One)],
            [],
            Bones: bones);

        var autoResult = NeutralMeshConversionCore.ConvertToPmx(input);
        PmxModel pmx21 = RoundtripPmx(autoResult.Package.Model);
        Assert.Equal(2.1f, pmx21.Header.Version);
        Assert.False(autoResult.Diagnostics.HasTruncation);
        Assert.Equal(PmxVertexWeightType.Sdef, pmx21.Vertices[0].WeightType);
        Assert.Equal(new Vector3(0.1f, 0.2f, 0.3f), pmx21.Vertices[0].SdefC);
        Assert.True(Math.Abs(pmx21.Vertices[0].BoneWeights[0] - 0.8f) <= 1e-6f);
        Assert.Equal(1f - pmx21.Vertices[0].BoneWeights[0], pmx21.Vertices[0].BoneWeights[1]);
        Assert.Equal(PmxVertexWeightType.Qdef, pmx21.Vertices[1].WeightType);

        var pmx20Result = NeutralMeshConversionCore.ConvertToPmx(
            input,
            new NeutralMeshPmxConversionOptions { TargetVersionPolicy = PmxTargetVersionPolicy.Pmx20 });
        PmxModel pmx20 = RoundtripPmx(pmx20Result.Package.Model);
        Assert.Equal(2.0f, pmx20.Header.Version);
        Assert.Equal(PmxVertexWeightType.Bdef4, pmx20.Vertices[1].WeightType);
        Assert.Contains(pmx20Result.Diagnostics.Entries, static e => e.Code == ConversionDiagnosticCodes.SkinningWeightHintDowngraded);

        // Out-of-range bone index past slot 4 must throw
        var badInput = input with
        {
            Vertices =
            [
                new NeutralMeshVertex(
                    Vector3.Zero, Vector3.UnitZ, Vector2.Zero,
                    BoneIndices: [0, 1, 2, 3, 42],
                    BoneWeights: [0.2f, 0.2f, 0.2f, 0.2f, 0.2f]),
                input.Vertices[1],
                input.Vertices[2]
            ]
        };
        Assert.Throws<ArgumentOutOfRangeException>(() => NeutralMeshConversionCore.ConvertToPmx(badInput));
    }

    [Fact]
    public void MultiTypeMorphs_RouteAllPmxMorphTypesThroughBinaryRoundtrip_AndReportLostForUnsupported()
    {
        var bones = new[]
        {
            new NeutralMeshBone("Root", -1, Vector3.Zero, true, true),
            new NeutralMeshBone("Jaw", 0, new Vector3(0, 1, 0), true, true)
        };
        var rigidBodies = new[]
        {
            new PmxRigidBody
            {
                Name = "HeadRb", EnglishName = "HeadRb", BoneIndex = 1, Group = 0, CollisionGroup = 0xFFFF,
                Shape = PmxRigidBodyShape.Sphere, ShapeSize = new Vector3(0.5f, 0.5f, 0.5f),
                Translation = new Vector3(0, 1, 0), Rotation = Vector3.Zero, Mass = 1f,
                TranslationDamping = 0.5f, RotationDamping = 0.5f, Repulsion = 0.1f, Friction = 0.5f,
                Operation = PmxRigidBodyOperation.Dynamic
            }
        };

        // Morphs 0..9:
        // 0: Position (kept -> 0)
        // 1: Unknown type 99 (dropped -> -1, Lost)
        // 2: Bone (kept -> 1)
        // 3: Uv (kept -> 2)
        // 4: AdditionalUv1 (kept -> 3)
        // 5: Material (kept -> 4)
        // 6: Payload mismatch: declares Bone with only PositionOffsets (dropped -> -1, Lost)
        // 7: Group referencing morphs 0 (kept), 1 (dropped!), and 2 (kept) -> remapped to [0, 1] + Truncated notice
        // 8: Flip referencing morph 5 (Material, remapped to 4)
        // 9: Impulse referencing rigid body 0
        var morphs = new NeutralMeshMorph[]
        {
            NeutralMeshMorph.CreatePosition("SmilePos", 3, [new PmxMorph.PositionOffset(0, new Vector3(0, 0.1f, 0))]),
            new NeutralMeshMorph("UnknownVendorMorph", 4, MorphTypeCode: 99),
            NeutralMeshMorph.CreateBone("JawOpen", 3, [new PmxMorph.BoneOffset(1, new Vector3(0, -0.05f, 0), Quaternion.Identity)]),
            NeutralMeshMorph.CreateUv("EyeShift", 2, PmxMorphType.Uv, [new PmxMorph.UvOffset(1, new Vector4(0.25f, 0f, 0f, 0f))]),
            NeutralMeshMorph.CreateUv("ExtraUvShift", 2, PmxMorphType.AdditionalUv1, [new PmxMorph.UvOffset(2, new Vector4(0f, 0.5f, 0f, 0f))]),
            NeutralMeshMorph.CreateMaterial("BlushMat", 4, [
                new PmxMorph.MaterialOffset(0, PmxMaterialMorphOperation.Add, new Vector4(0.2f, 0f, 0f, 0f),
                    Vector3.Zero, 0f, Vector3.Zero, Vector4.Zero, 0f, Vector4.Zero, Vector4.Zero, Vector4.Zero)
            ]),
            new NeutralMeshMorph("BrokenBoneMorph", 3, (byte)PmxMorphType.Bone, PositionOffsets: [new PmxMorph.PositionOffset(0, Vector3.UnitY)]),
            NeutralMeshMorph.CreateGroup("HappyCombo", 3, [
                new PmxMorph.GroupOffset(0, 1.0f),
                new PmxMorph.GroupOffset(1, 0.5f), // points to dropped unknown morph
                new PmxMorph.GroupOffset(2, 0.75f)
            ]),
            NeutralMeshMorph.CreateGroup("BlushFlip", 4, [new PmxMorph.GroupOffset(5, 1.0f)], isFlip: true),
            NeutralMeshMorph.CreateImpulse("PopImpulse", 4, [new PmxMorph.ImpulseOffset(0, true, new Vector3(0, 2f, 0), new Vector3(0.1f, 0, 0))])
        };

        var vertices = new[]
        {
            new NeutralMeshVertex(Vector3.Zero, Vector3.UnitZ, Vector2.Zero, AdditionalUvs: [new Vector4(0.1f, 0.2f, 0.3f, 0.4f)]),
            new NeutralMeshVertex(Vector3.UnitX, Vector3.UnitZ, Vector2.UnitX, AdditionalUvs: [new Vector4(0.5f, 0.6f, 0.7f, 0.8f)]),
            new NeutralMeshVertex(Vector3.UnitY, Vector3.UnitZ, Vector2.UnitY, AdditionalUvs: [new Vector4(0.9f, 1.0f, 1.1f, 1.2f)])
        };

        var input = new NeutralMeshConversionInput(
            "MorphShowcase",
            vertices,
            [0, 1, 2],
            [CreateMaterial("Face", Vector4.One)],
            [],
            Bones: bones,
            Morphs: morphs,
            RigidBodies: rigidBodies);

        var autoResult = NeutralMeshConversionCore.ConvertToPmx(input);
        PmxModel pmx21 = RoundtripPmx(autoResult.Package.Model);

        Assert.Equal(2.1f, pmx21.Header.Version);
        Assert.Equal(8, pmx21.Morphs.Count);
        Assert.Equal(PmxMorphType.Position, pmx21.Morphs[0].Type);
        Assert.Equal(PmxMorphType.Bone, pmx21.Morphs[1].Type);
        Assert.Equal(PmxMorphType.Uv, pmx21.Morphs[2].Type);
        Assert.Equal(PmxMorphType.AdditionalUv1, pmx21.Morphs[3].Type);
        Assert.Equal(PmxMorphType.Material, pmx21.Morphs[4].Type);
        Assert.Equal(PmxMorphType.Group, pmx21.Morphs[5].Type);
        Assert.Equal(PmxMorphType.Flip, pmx21.Morphs[6].Type);
        Assert.Equal(PmxMorphType.Impulse, pmx21.Morphs[7].Type);

        // Verify Group/Flip remapped indices
        Assert.Equal(
            [new PmxMorph.GroupOffset(0, 1.0f), new PmxMorph.GroupOffset(1, 0.75f)],
            pmx21.Morphs[5].GroupOffsets);
        Assert.Equal([new PmxMorph.GroupOffset(4, 1.0f)], pmx21.Morphs[6].FlipOffsets);
        Assert.Equal(new Vector3(0, 2f, 0), pmx21.Morphs[7].ImpulseOffsets[0].TranslationVelocity);

        // Verify Lost diagnostics for unsupported type 99 and mismatched Bone morph, plus Truncated for remapped Group
        var lostMorphs = autoResult.Diagnostics.GetByFidelity(ConversionFidelity.Lost);
        Assert.Contains(lostMorphs, static e => e.Code == ConversionDiagnosticCodes.MorphUnsupportedTypeLost && e.Target == "Morph[UnknownVendorMorph]");
        Assert.Contains(lostMorphs, static e => e.Code == ConversionDiagnosticCodes.MorphPayloadMismatchLost && e.Target == "Morph[BrokenBoneMorph]");
        Assert.Contains(autoResult.Diagnostics.Entries, static e =>
            e.Fidelity == ConversionFidelity.Truncated
            && e.Code == ConversionDiagnosticCodes.MorphTargetRemapTruncated
            && e.Target == "Morph[HappyCombo]");

        // Under PMX 2.0 policy: Flip and Impulse are omitted with MorphVersionIncompatibleLost
        var pmx20Result = NeutralMeshConversionCore.ConvertToPmx(
            input,
            new NeutralMeshPmxConversionOptions { TargetVersionPolicy = PmxTargetVersionPolicy.Pmx20 });
        PmxModel pmx20 = RoundtripPmx(pmx20Result.Package.Model);
        Assert.Equal(2.0f, pmx20.Header.Version);
        Assert.Equal(6, pmx20.Morphs.Count);
        Assert.Equal(2, pmx20Result.Diagnostics.Entries.Count(static e => e.Code == ConversionDiagnosticCodes.MorphVersionIncompatibleLost));
    }

    [Fact]
    public void NonPositionMorphWithUnmappedSourcePayload_IsReportedLostNotCoercedToPosition()
    {
        var input = new NeutralMeshConversionInput(
            "UnmappedMorphAvatar",
            [
                new NeutralMeshVertex(Vector3.Zero, Vector3.UnitZ, Vector2.Zero),
                new NeutralMeshVertex(Vector3.UnitX, Vector3.UnitZ, Vector2.UnitX),
                new NeutralMeshVertex(Vector3.UnitY, Vector3.UnitZ, Vector2.UnitY)
            ],
            [0, 1, 2],
            [CreateMaterial("Body", Vector4.One)],
            [],
            Bones: [new NeutralMeshBone("Root", -1, Vector3.Zero)],
            Morphs:
            [
                NeutralMeshMorph.CreatePosition("BlinkPos", 2, [new PmxMorph.PositionOffset(0, new Vector3(0, -0.1f, 0))]),
                new NeutralMeshMorph("HeadBoneMorph", 3, (byte)PmxMorphType.Bone, HasUnmappedSourcePayload: true)
            ]);

        var result = NeutralMeshConversionCore.ConvertToPmx(input);
        PmxModel pmx = RoundtripPmx(result.Package.Model);

        var keptMorph = Assert.Single(pmx.Morphs);
        Assert.Equal("BlinkPos", keptMorph.Name);
        Assert.Equal(PmxMorphType.Position, keptMorph.Type);

        var lost = Assert.Single(result.Diagnostics.GetByFidelity(ConversionFidelity.Lost));
        Assert.Equal(ConversionDiagnosticCodes.MorphPayloadMismatchLost, lost.Code);
        Assert.Equal("Morph[HeadBoneMorph]", lost.Target);
    }

    [Fact]
    public void IkAppendPhysicsAdditionalUvAndSphereToon_PreserveThroughRoundtripAndReportPmx20Losses()
    {
        byte[] rgbaTex = [255, 200, 180, 255];
        byte[] sphereTex = [128, 128, 255, 255];
        byte[] hdrHalfTex = new byte[8];
        BinaryPrimitives.WriteHalfLittleEndian(hdrHalfTex.AsSpan(0, 2), (Half)1.0f);
        BinaryPrimitives.WriteHalfLittleEndian(hdrHalfTex.AsSpan(2, 2), (Half)0.5f);
        BinaryPrimitives.WriteHalfLittleEndian(hdrHalfTex.AsSpan(4, 2), (Half)0.25f);
        BinaryPrimitives.WriteHalfLittleEndian(hdrHalfTex.AsSpan(6, 2), (Half)1.0f);

        var bones = new NeutralMeshBone[]
        {
            new("Root", -1, Vector3.Zero, CanRotate: true, CanTranslate: true, LinkBoneIndex: 1),
            new("Thigh", 0, new Vector3(0, 1, 0), CanRotate: true, FixedAxis: Vector3.UnitX),
            new("Shin", 1, new Vector3(0, 0.5f, 0), CanRotate: true, LocalAxes: new NeutralBoneLocalAxes(Vector3.UnitX, Vector3.UnitZ)),
            new("FootIk", 0, Vector3.Zero, CanRotate: true, CanTranslate: true,
                Ik: new NeutralBoneIk(
                    TargetBoneIndex: 2,
                    IterationCount: 40,
                    AngleLimitRadians: 0.5f,
                    Links:
                    [
                        new NeutralBoneIkLink(2, EnableLimit: true, new Vector3(-2.5f, 0, 0), new Vector3(-0.05f, 0, 0)),
                        new NeutralBoneIkLink(1, EnableLimit: false)
                    ])),
            new("SkirtTwist", 0, new Vector3(0, 0.8f, 0), CanRotate: true,
                Append: new NeutralBoneAppend(ParentBoneIndex: 1, Weight: 0.5f, AppendRotate: true, AppendTranslate: false, AppendLocal: true),
                ExternalParentKey: 7)
        };

        var extra5Uvs = new Vector4[]
        {
            new(1, 2, 3, 4),
            new(5, 6, 7, 8),
            new(9, 10, 11, 12),
            new(13, 14, 15, 16),
            new(17, 18, 19, 20) // 5th channel exceeds PMX cap of 4
        };

        var vertices = new[]
        {
            new NeutralMeshVertex(Vector3.Zero, Vector3.UnitZ, Vector2.Zero, [0], [1f], AdditionalUvs: extra5Uvs),
            new NeutralMeshVertex(Vector3.UnitX, Vector3.UnitZ, Vector2.UnitX, [1], [1f], AdditionalUvs: [new Vector4(0.1f, 0.2f, 0.3f, 0.4f)]),
            new NeutralMeshVertex(Vector3.UnitY, Vector3.UnitZ, Vector2.UnitY, [2], [1f])
        };

        var rigidBodies = new[]
        {
            new PmxRigidBody
            {
                Name = "AnchorRb", EnglishName = "Anchor", BoneIndex = 0, Group = 1, CollisionGroup = 0xFFFE,
                Shape = PmxRigidBodyShape.Box, ShapeSize = new Vector3(0.5f, 0.5f, 0.5f),
                Translation = Vector3.Zero, Rotation = Vector3.Zero, Mass = 1f,
                TranslationDamping = 0.2f, RotationDamping = 0.2f, Repulsion = 0f, Friction = 0.5f,
                Operation = PmxRigidBodyOperation.Static
            },
            new PmxRigidBody
            {
                Name = "SwingRb", EnglishName = "Swing", BoneIndex = 4, Group = 2, CollisionGroup = 0xFFFD,
                Shape = PmxRigidBodyShape.Capsule, ShapeSize = new Vector3(0.2f, 0.6f, 0.2f),
                Translation = new Vector3(0, 0.8f, 0), Rotation = Vector3.Zero, Mass = 0.5f,
                TranslationDamping = 0.4f, RotationDamping = 0.4f, Repulsion = 0.1f, Friction = 0.3f,
                Operation = PmxRigidBodyOperation.Dynamic
            }
        };

        var joints = new[]
        {
            new PmxJoint
            {
                Name = "SpringJoint", EnglishName = "Spring", Type = PmxJointType.SpringDof6,
                RigidBodyAIndex = 0, RigidBodyBIndex = 1,
                Translation = new Vector3(0, 0.8f, 0), Rotation = Vector3.Zero,
                TranslationLowerLimit = Vector3.Zero, TranslationUpperLimit = Vector3.Zero,
                RotationLowerLimit = new Vector3(-0.5f, -0.5f, -0.5f), RotationUpperLimit = new Vector3(0.5f, 0.5f, 0.5f),
                SpringTranslationFactor = Vector3.Zero, SpringRotationFactor = new Vector3(10f, 10f, 10f)
            },
            new PmxJoint
            {
                Name = "HingeJoint21", EnglishName = "Hinge", Type = PmxJointType.Hinge,
                RigidBodyAIndex = 0, RigidBodyBIndex = 1,
                Translation = new Vector3(0, 0.7f, 0), Rotation = Vector3.Zero,
                TranslationLowerLimit = Vector3.Zero, TranslationUpperLimit = Vector3.Zero,
                RotationLowerLimit = new Vector3(-0.3f, 0, 0), RotationUpperLimit = new Vector3(0.3f, 0, 0),
                SpringTranslationFactor = Vector3.Zero, SpringRotationFactor = Vector3.Zero
            }
        };

        var softBodies = new[]
        {
            new PmxSoftBody
            {
                Name = "ClothPatch", EnglishName = "Cloth", Type = PmxSoftBodyType.TriMesh,
                MaterialIndex = 0, Group = 3, CollisionGroup = 0xFFFF, Flags = PmxSoftBodyFlags.BLink,
                BLinkLength = 1, ClusterCount = 0, TotalMass = 0.25f, CollisionMargin = 0.02f, AeroModel = 0,
                Config = new PmxSoftBodyConfig(1, 0, 0, 0, 0, 0, 0.2f, 0, 1, 0.1f, 0.5f, 0.7f),
                ClusterConfig = new PmxSoftBodyClusterConfig(0.1f, 1, 0.5f, 0.5f, 0.5f, 0.5f),
                Iterations = new PmxSoftBodyIterations(0, 1, 0, 4),
                MaterialConfig = new PmxSoftBodyMaterialConfig(1, 1, 1),
                Anchors = [new PmxSoftBodyAnchor(0, 0, false)],
                PinVertexIndices = [1]
            }
        };

        var displayFrames = new[]
        {
            new PmxDisplayFrame
            {
                Name = "BodyFrame", EnglishName = "Body", Type = PmxDisplayFrameType.Default,
                Targets = [new PmxDisplayTarget(PmxDisplayTargetType.Bone, 3)]
            }
        };

        var input = new NeutralMeshConversionInput(
            Name: "RichRiggedModel",
            Vertices: vertices,
            Indices: [0, 1, 2],
            Materials:
            [
                new NeutralMeshMaterial(
                    Name: "StylizedCloth",
                    Diffuse: Vector4.One,
                    Specular: new Vector3(0.4f),
                    SpecularPower: 12f,
                    Ambient: new Vector3(0.3f),
                    DiffuseTextureIndex: 0,
                    DrawModeOverride: PmxDrawModeFlags.BothFaces | PmxDrawModeFlags.DrawEdge | PmxDrawModeFlags.VertexColor,
                    SphereTextureIndex: 1,
                    SphereMode: PmxSphereMode.Multiply,
                    ToonMode: PmxToonMode.Common,
                    ToonTextureIndex: 2,
                    Memo: "tier=cloth")
            ],
            Textures:
            [
                new NeutralMeshTexture("albedo", 1, 1, NeutralPixelFormat.Rgba8Unorm, rgbaTex),
                new NeutralMeshTexture("sphere", 1, 1, NeutralPixelFormat.Rgba8Unorm, sphereTex),
                new NeutralMeshTexture("hdr_ramp", 1, 1, NeutralPixelFormat.Rgba16Float, hdrHalfTex)
            ],
            Bones: bones,
            DisplayFrames: displayFrames,
            RigidBodies: rigidBodies,
            Joints: joints,
            SoftBodies: softBodies);

        // Auto mode -> PMX 2.1 preserves IK, append, sphere/toon, rigid bodies, both joints, soft body, and 4 additional UVs
        var autoResult = NeutralMeshConversionCore.ConvertToPmx(input);
        PmxModel pmx21 = RoundtripPmx(autoResult.Package.Model);

        Assert.Equal(2.1f, pmx21.Header.Version);
        Assert.Equal(4, pmx21.Header.AdditionalUvCount);
        Assert.Equal(new Vector4(13, 14, 15, 16), pmx21.Vertices[0].AdditionalUvs[3]);
        Assert.Equal(Vector4.Zero, pmx21.Vertices[2].AdditionalUvs[0]);
        Assert.True((pmx21.Bones[3].Flags & PmxBoneFlags.Ik) != 0);
        Assert.Equal(2, pmx21.Bones[3].IkLinks.Count);
        Assert.True(pmx21.Bones[3].IkLinks[0].EnableLimit);
        Assert.True((pmx21.Bones[4].Flags & PmxBoneFlags.AppendRotate) != 0);
        Assert.Equal(0.5f, pmx21.Bones[4].AppendWeight);
        Assert.Equal(7, pmx21.Bones[4].ExternalParentKey);
        Assert.Equal(1, pmx21.Materials[0].SphereTextureIndex);
        Assert.Equal(PmxSphereMode.Multiply, pmx21.Materials[0].SphereMode);
        Assert.Equal(PmxToonMode.Common, pmx21.Materials[0].ToonMode);
        Assert.Equal(2, pmx21.Materials[0].ToonTextureIndex);
        Assert.Equal(2, pmx21.RigidBodies.Count);
        Assert.Equal(2, pmx21.Joints.Count);
        Assert.Single(pmx21.SoftBodies);
        Assert.Single(pmx21.DisplayFrames);

        Assert.Contains(autoResult.Diagnostics.Entries, static e => e.Code == ConversionDiagnosticCodes.AdditionalUvTruncated && e.Fidelity == ConversionFidelity.Truncated);
        Assert.Contains(autoResult.Diagnostics.Entries, static e => e.Code == ConversionDiagnosticCodes.TexturePrecisionApproximated && e.Fidelity == ConversionFidelity.Approximated);
        Assert.Contains(autoResult.Diagnostics.Entries, static e => e.Code == ConversionDiagnosticCodes.SkeletonIkPreserved && e.Fidelity == ConversionFidelity.Preserved);
        Assert.Contains(autoResult.Diagnostics.Entries, static e => e.Code == ConversionDiagnosticCodes.SkeletonAppendPreserved && e.Fidelity == ConversionFidelity.Preserved);
        Assert.Contains(autoResult.Diagnostics.Entries, static e => e.Code == ConversionDiagnosticCodes.PhysicsSoftBodiesPreserved && e.Fidelity == ConversionFidelity.Preserved);

        // Pinned PMX 2.0 mode -> Hinge joint, SoftBody, and VertexColor flag omitted with Lost diagnostics
        var pmx20Result = NeutralMeshConversionCore.ConvertToPmx(
            input,
            new NeutralMeshPmxConversionOptions { TargetVersionPolicy = PmxTargetVersionPolicy.Pmx20 });
        PmxModel pmx20 = RoundtripPmx(pmx20Result.Package.Model);

        Assert.Equal(2.0f, pmx20.Header.Version);
        Assert.Single(pmx20.Joints);
        Assert.Equal(PmxJointType.SpringDof6, pmx20.Joints[0].Type);
        Assert.Empty(pmx20.SoftBodies);
        Assert.Equal(PmxDrawModeFlags.None, pmx20.Materials[0].DrawMode & PmxDrawModeFlags.VertexColor);
        Assert.Contains(pmx20Result.Diagnostics.Entries, static e => e.Code == ConversionDiagnosticCodes.PhysicsJointVersionLost && e.Fidelity == ConversionFidelity.Lost);
        Assert.Contains(pmx20Result.Diagnostics.Entries, static e => e.Code == ConversionDiagnosticCodes.PhysicsSoftBodyVersionLost && e.Fidelity == ConversionFidelity.Lost);
        Assert.Contains(pmx20Result.Diagnostics.Entries, static e => e.Code == ConversionDiagnosticCodes.MaterialDrawFlagsVersionLost && e.Fidelity == ConversionFidelity.Lost);
    }

    [Fact]
    public void ProprietaryExtensionsUnmappedFeaturesAndSourceMetadata_LosslesslyRetainedAndDefensivelyIsolated()
    {
        const string springJson = "{\"specVersion\":\"1.0\",\"springs\":[{\"name\":\"hair\",\"stiffness\":0.8}]}";
        byte[] customBinary = [0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02];
        var attrs = new Dictionary<string, string>
        {
            ["coordinateSystem"] = "right-handed-y-up",
            ["unit"] = "meter"
        };

        var metadata = new ConversionSourceMetadata(
            sourceFormat: "vrm-1.0",
            logicalAssetName: "synthetic/avatar_v1.vrm",
            sourceFormatVersion: "1.0",
            sourceContentSha256: "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
            sourceByteLength: 4096,
            attributes: attrs,
            proprietaryExtensions:
            [
                ProprietaryExtensionPayload.FromUtf8Json("VRMC_springBone", springJson, "VRM 1.0 spring bone definitions"),
                ProprietaryExtensionPayload.FromBytes("vendor.cloth.sim", customBinary, "application/octet-stream", "Opaque cloth solver blob")
            ]);

        // Mutate caller buffers after construction to verify defensive isolation
        customBinary[0] = 0x00;
        attrs["unit"] = "mutated";

        var input = new NeutralMeshConversionInput(
            Name: "VrmSyntheticAvatar",
            Vertices: CreateQuadStripVertices(3),
            Indices: [0, 1, 2],
            Materials: [CreateMaterial("Body", Vector4.One)],
            Textures: [],
            Bones: [new NeutralMeshBone("Hips", -1, Vector3.Zero)],
            UnmappedFeatures:
            [
                new UnmappedFeatureDescriptor(
                    ConversionDiagnosticCategory.Physics,
                    "VRMC_springBone",
                    "VRM spring bone collider groups have no exact 1:1 PMX joint representation; raw payload retained in source metadata.",
                    ConversionFidelity.Lost,
                    RetainedInExtensions: true)
            ],
            SourceMetadata: metadata);

        ConversionDiagnosticReport preWriteReport = NeutralMeshConversionCore.InspectForPmx(input);
        NeutralMeshConversionResult fullResult = NeutralMeshConversionCore.ConvertToPmx(input);

        // Pre-write inspection matches full conversion diagnostics exactly
        Assert.Equal(preWriteReport.Entries, fullResult.Diagnostics.Entries);
        Assert.Equal("vrm-1.0", fullResult.Diagnostics.SourceFormat);
        Assert.Equal("pmx-2.0", fullResult.Diagnostics.TargetFormat);
        Assert.True(fullResult.Diagnostics.HasLoss);
        Assert.Equal(ConversionFidelity.Lost, fullResult.Diagnostics.WorstFidelity);

        var retainedMeta = fullResult.Diagnostics.SourceMetadata;
        Assert.NotNull(retainedMeta);
        Assert.Equal("synthetic/avatar_v1.vrm", retainedMeta!.LogicalAssetName);
        Assert.Equal("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", retainedMeta.SourceContentSha256);
        Assert.Equal(4096, retainedMeta.SourceByteLength);
        Assert.Equal("meter", retainedMeta.Attributes["unit"]);

        Assert.True(retainedMeta.TryGetExtension("VRMC_springBone", out var springExt));
        Assert.Equal(springJson, springExt!.GetUtf8Text());
        Assert.True(retainedMeta.TryGetExtension("vendor.cloth.sim", out var clothExt));
        Assert.Equal(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02 }, clothExt!.ToByteArray());

        // Returned byte array is also a defensive copy
        byte[] leakedCopy = clothExt.ToByteArray();
        leakedCopy[0] = 0x99;
        Assert.Equal(0xDE, clothExt.RawPayload.Span[0]);

        var unmappedEntry = Assert.Single(fullResult.Diagnostics.GetByFidelity(ConversionFidelity.Lost));
        Assert.Equal(ConversionDiagnosticCodes.PhysicsExternalFeatureLost, unmappedEntry.Code);
        Assert.True(unmappedEntry.RecoverableFromSourceMetadata);

        string summary = fullResult.Diagnostics.FormatPreWriteSummary();
        Assert.Contains("VrmSyntheticAvatar", summary);
        Assert.Contains(ConversionDiagnosticCodes.PhysicsExternalFeatureLost, summary);

        // Privacy/portability guard: rooted OS path is rejected for LogicalAssetName
        string rootedPath = Path.GetFullPath("dummy.vrm");
        Assert.Throws<ArgumentException>(() => new ConversionSourceMetadata("vrm-1.0", rootedPath));
    }

    [Fact]
    public void DisplayFrameMorphTargetsAndMultiMaterialSubmeshes_RemapAndRoundtripCleanly()
    {
        var inputWithDisplayFrame = new NeutralMeshConversionInput(
            Name: "MultiMatDisplayFrame",
            Vertices:
            [
                new NeutralMeshVertex(new Vector3(0, 0, 0), Vector3.UnitZ, Vector2.Zero, [0], [1f]),
                new NeutralMeshVertex(new Vector3(1, 0, 0), Vector3.UnitZ, Vector2.UnitX, [0], [1f]),
                new NeutralMeshVertex(new Vector3(0, 1, 0), Vector3.UnitZ, Vector2.UnitY, [0], [1f]),
                new NeutralMeshVertex(new Vector3(1, 1, 0), Vector3.UnitZ, Vector2.One, [0], [1f])
            ],
            Indices: [0, 1, 2, 2, 1, 3],
            Materials:
            [
                new NeutralMeshMaterial("Upper", Vector4.One, Vector3.Zero, 5f, new Vector3(0.5f)),
                new NeutralMeshMaterial("Lower", new Vector4(0.8f, 0.8f, 0.9f, 1f), Vector3.Zero, 5f, new Vector3(0.5f))
            ],
            Textures: [],
            Submeshes:
            [
                new SubmeshMaterialRange(0, 0, 3),
                new SubmeshMaterialRange(1, 3, 3)
            ],
            Bones: [new NeutralMeshBone("Root", -1, Vector3.Zero, true, true)],
            Morphs:
            [
                new NeutralMeshMorph("UnsupportedBoneMorph", 3, (byte)PmxMorphType.Bone, HasUnmappedSourcePayload: true),
                NeutralMeshMorph.CreatePosition("ValidPosMorph", 2, [new PmxMorph.PositionOffset(0, new Vector3(0, 0.05f, 0))])
            ],
            DisplayFrames:
            [
                new PmxDisplayFrame
                {
                    Name = "Expressions",
                    EnglishName = "Exp",
                    Type = PmxDisplayFrameType.Default,
                    Targets =
                    [
                        new PmxDisplayTarget(PmxDisplayTargetType.Morph, 0), // omitted morph -> dropped
                        new PmxDisplayTarget(PmxDisplayTargetType.Morph, 1)  // surviving morph -> remapped to 0
                    ]
                }
            ]);

        var result = NeutralMeshConversionCore.ConvertToPmx(inputWithDisplayFrame);
        PmxModel pmx = RoundtripPmx(result.Package.Model);

        Assert.Equal(3, pmx.Materials[0].FaceVertexCount);
        Assert.Equal(3, pmx.Materials[1].FaceVertexCount);
        var keptMorph = Assert.Single(pmx.Morphs);
        Assert.Equal("ValidPosMorph", keptMorph.Name);
        var frame = Assert.Single(pmx.DisplayFrames);
        var target = Assert.Single(frame.Targets);
        Assert.Equal(PmxDisplayTargetType.Morph, target.Type);
        Assert.Equal(0, target.Index);
        Assert.Contains(result.Diagnostics.Entries, static e => e.Code == ConversionDiagnosticCodes.DisplayFrameTargetDropped && e.Fidelity == ConversionFidelity.Truncated);
        Assert.DoesNotContain(result.Diagnostics.Entries, static e => e.Code == ConversionDiagnosticCodes.DisplayFramesPreserved);
    }

    [Fact]
    public void GroupAndFlipMorphCycles_RejectSelfReferenceTwoHopAndCrossTypeCycles_WhileAllowingValidDag()
    {
        var vertices = CreateQuadStripVertices(3);
        int[] indices = [0, 1, 2];
        var materials = new[] { CreateMaterial("Face", Vector4.One) };
        var bones = new[] { new NeutralMeshBone("Root", -1, Vector3.Zero) };

        // 1. Self-referencing Group morph (o.MorphIndex == srcIdx)
        var selfGroupInput = new NeutralMeshConversionInput(
            "SelfGroup", vertices, indices, materials, [], Bones: bones,
            Morphs: [NeutralMeshMorph.CreateGroup("LoopSelf", 3, [new PmxMorph.GroupOffset(0, 1.0f)])]);
        Assert.Throws<ArgumentException>(() => NeutralMeshConversionCore.ConvertToPmx(selfGroupInput));

        // 2. Self-referencing Flip morph
        var selfFlipInput = new NeutralMeshConversionInput(
            "SelfFlip", vertices, indices, materials, [], Bones: bones,
            Morphs: [NeutralMeshMorph.CreateGroup("FlipSelf", 3, [new PmxMorph.GroupOffset(0, 1.0f)], isFlip: true)]);
        Assert.Throws<ArgumentException>(() => NeutralMeshConversionCore.ConvertToPmx(selfFlipInput));

        // 3. 2-hop Group <-> Group cycle
        var twoHopGroupInput = new NeutralMeshConversionInput(
            "TwoHopGroup", vertices, indices, materials, [], Bones: bones,
            Morphs:
            [
                NeutralMeshMorph.CreateGroup("GroupA", 3, [new PmxMorph.GroupOffset(1, 0.5f)]),
                NeutralMeshMorph.CreateGroup("GroupB", 3, [new PmxMorph.GroupOffset(0, 0.5f)])
            ]);
        Assert.Throws<ArgumentException>(() => NeutralMeshConversionCore.ConvertToPmx(twoHopGroupInput));

        // 4. 2-hop cross-type Group <-> Flip cycle
        var crossTypeInput = new NeutralMeshConversionInput(
            "CrossGroupFlip", vertices, indices, materials, [], Bones: bones,
            Morphs:
            [
                NeutralMeshMorph.CreateGroup("GroupA", 3, [new PmxMorph.GroupOffset(1, 1.0f)]),
                NeutralMeshMorph.CreateGroup("FlipB", 3, [new PmxMorph.GroupOffset(0, 1.0f)], isFlip: true)
            ]);
        Assert.Throws<ArgumentException>(() => NeutralMeshConversionCore.ConvertToPmx(crossTypeInput));

        // 5. 3-hop cross-type cycle with an omitted morph in between (verifies post-remap cycle detection)
        var threeHopWithGapInput = new NeutralMeshConversionInput(
            "ThreeHopMixed", vertices, indices, materials, [], Bones: bones,
            Morphs:
            [
                NeutralMeshMorph.CreateGroup("GroupA", 3, [new PmxMorph.GroupOffset(2, 1.0f)]),
                new NeutralMeshMorph("DroppedUnknown", 4, MorphTypeCode: 99),
                NeutralMeshMorph.CreateGroup("FlipB", 3, [new PmxMorph.GroupOffset(3, 1.0f)], isFlip: true),
                NeutralMeshMorph.CreateGroup("GroupC", 3, [new PmxMorph.GroupOffset(0, 1.0f)])
            ]);
        Assert.Throws<ArgumentException>(() => NeutralMeshConversionCore.ConvertToPmx(threeHopWithGapInput));

        // 6. Valid diamond DAG across Group and Flip must succeed and roundtrip cleanly
        var validDagInput = new NeutralMeshConversionInput(
            "ValidMorphDag", vertices, indices, materials, [], Bones: bones,
            Morphs:
            [
                NeutralMeshMorph.CreatePosition("LeafSmile", 3, [new PmxMorph.PositionOffset(0, new Vector3(0, 0.1f, 0))]),
                NeutralMeshMorph.CreateGroup("MidGroup", 3, [new PmxMorph.GroupOffset(0, 0.6f)]),
                NeutralMeshMorph.CreateGroup("MidFlip", 3, [new PmxMorph.GroupOffset(0, 0.4f)], isFlip: true),
                NeutralMeshMorph.CreateGroup("TopCombo", 3, [new PmxMorph.GroupOffset(1, 1.0f), new PmxMorph.GroupOffset(2, 1.0f)])
            ]);
        var dagResult = NeutralMeshConversionCore.ConvertToPmx(validDagInput);
        PmxModel roundtripped = RoundtripPmx(dagResult.Package.Model);
        Assert.Equal(4, roundtripped.Morphs.Count);
        Assert.Equal([new PmxMorph.GroupOffset(1, 1.0f), new PmxMorph.GroupOffset(2, 1.0f)], roundtripped.Morphs[3].GroupOffsets);
    }

    [Fact]
    public void LogicalAssetName_RejectsCrossPlatformRootedDriveUncDoubleSlashNulAndTraversal_AllowsValidRelativeNames()
    {
        string[] forbiddenNames =
        [
            "C:\\models\\sample\\avatar.vrm",
            "C:/models/sample/avatar.vrm",
            "d:avatar.vrm",
            "Z:sub/avatar.vrm",
            "\\\\fileserver\\share\\avatar.vrm",
            "//fileserver/share/avatar.vrm",
            "/var/assets/avatar.vrm",
            "/",
            "\\assets\\avatar.vrm",
            "synthetic//avatar.vrm",
            "synthetic\\\\avatar.vrm",
            "file:///synthetic/avatar.vrm",
            " /etc/avatar.vrm",
            " C:/avatar.vrm",
            "synthetic/avatar\0.vrm",
            "..",
            "../avatar.vrm",
            "synthetic/../avatar.vrm",
            "synthetic\\..\\avatar.vrm",
            "synthetic/.."
        ];

        foreach (string badName in forbiddenNames)
        {
            Assert.Throws<ArgumentException>(() => new ConversionSourceMetadata("vrm-1.0", badName));
        }

        string[] allowedNames =
        [
            "avatar.vrm",
            "synthetic/avatar_v1.vrm",
            "synthetic\\avatar_v1.vrm",
            "models/v1.0/avatar..final.glb"
        ];

        foreach (string goodName in allowedNames)
        {
            var meta = new ConversionSourceMetadata("vrm-1.0", goodName);
            Assert.Equal(goodName, meta.LogicalAssetName);
        }
    }

    [Fact]
    public void UnmappedFeatures_ValidateRetainedInExtensionsMetadataBackingAndCategoryEnum()
    {
        var baseInput = new NeutralMeshConversionInput(
            Name: "UnmappedValidation",
            Vertices: CreateQuadStripVertices(3),
            Indices: [0, 1, 2],
            Materials: [CreateMaterial("Body", Vector4.One)],
            Textures: [],
            Bones: [new NeutralMeshBone("Root", -1, Vector3.Zero)]);

        // RetainedInExtensions=true without SourceMetadata -> rejected
        var noMetadataInput = baseInput with
        {
            UnmappedFeatures =
            [
                new UnmappedFeatureDescriptor(
                    ConversionDiagnosticCategory.Physics,
                    "VRMC_springBone",
                    "Missing source metadata backing.",
                    ConversionFidelity.Lost,
                    RetainedInExtensions: true)
            ]
        };
        Assert.Throws<ArgumentException>(() => NeutralMeshConversionCore.ConvertToPmx(noMetadataInput));

        // RetainedInExtensions=true with SourceMetadata containing zero proprietary extensions -> rejected
        var emptyExtensionsInput = noMetadataInput with
        {
            SourceMetadata = new ConversionSourceMetadata("vrm-1.0", "synthetic/no_ext.vrm")
        };
        Assert.Throws<ArgumentException>(() => NeutralMeshConversionCore.ConvertToPmx(emptyExtensionsInput));

        // Invalid Category enum -> rejected
        var badCategoryInput = baseInput with
        {
            UnmappedFeatures =
            [
                new UnmappedFeatureDescriptor(
                    (ConversionDiagnosticCategory)99,
                    "VendorFeature",
                    "Out-of-range category.")
            ]
        };
        Assert.Throws<ArgumentOutOfRangeException>(() => NeutralMeshConversionCore.ConvertToPmx(badCategoryInput));

        // Invalid Fidelity enum -> rejected
        var badFidelityInput = baseInput with
        {
            UnmappedFeatures =
            [
                new UnmappedFeatureDescriptor(
                    ConversionDiagnosticCategory.ProprietaryExtension,
                    "VendorFeature",
                    "Out-of-range fidelity.",
                    (ConversionFidelity)99)
            ]
        };
        Assert.Throws<ArgumentOutOfRangeException>(() => NeutralMeshConversionCore.ConvertToPmx(badFidelityInput));

        // RetainedInExtensions=false without SourceMetadata -> allowed with RecoverableFromSourceMetadata=false
        var nonRetainedInput = baseInput with
        {
            UnmappedFeatures =
            [
                new UnmappedFeatureDescriptor(
                    ConversionDiagnosticCategory.ProprietaryExtension,
                    "VendorShader",
                    "Unmapped shader feature without retained payload.",
                    ConversionFidelity.Lost,
                    RetainedInExtensions: false)
            ]
        };
        var result = NeutralMeshConversionCore.ConvertToPmx(nonRetainedInput);
        var entry = Assert.Single(result.Diagnostics.GetByFidelity(ConversionFidelity.Lost));
        Assert.Equal(ConversionDiagnosticCodes.UnmappedFeatureLost, entry.Code);
        Assert.False(entry.RecoverableFromSourceMetadata);
    }

    [Fact]
    public void SkinningWeights_ValidateArrayPairingNonNegativeFiniteValues_ZeroFallbackAndTwoBoneQdefConsistency()
    {
        var bones = new[]
        {
            new NeutralMeshBone("Root", -1, Vector3.Zero),
            new NeutralMeshBone("Child", 0, new Vector3(0, 1, 0))
        };
        var materials = new[] { CreateMaterial("Body", Vector4.One) };
        var v1 = new NeutralMeshVertex(Vector3.UnitX, Vector3.UnitZ, Vector2.UnitX, [0], [1f]);
        var v2 = new NeutralMeshVertex(Vector3.UnitY, Vector3.UnitZ, Vector2.UnitY, [0], [1f]);

        NeutralMeshConversionInput MakeInput(NeutralMeshVertex v0) => new(
            "WeightValidation", [v0, v1, v2], [0, 1, 2], materials, [], Bones: bones);

        // One-sided null
        Assert.Throws<ArgumentException>(() => NeutralMeshConversionCore.ConvertToPmx(
            MakeInput(new NeutralMeshVertex(Vector3.Zero, Vector3.UnitZ, Vector2.Zero, BoneIndices: [0], BoneWeights: null))));
        Assert.Throws<ArgumentException>(() => NeutralMeshConversionCore.ConvertToPmx(
            MakeInput(new NeutralMeshVertex(Vector3.Zero, Vector3.UnitZ, Vector2.Zero, BoneIndices: null, BoneWeights: [1f]))));

        // Length mismatch
        Assert.Throws<ArgumentException>(() => NeutralMeshConversionCore.ConvertToPmx(
            MakeInput(new NeutralMeshVertex(Vector3.Zero, Vector3.UnitZ, Vector2.Zero, BoneIndices: [0, 1], BoneWeights: [1f]))));

        // NaN, +Inf, -Inf, negative weight
        Assert.Throws<ArgumentException>(() => NeutralMeshConversionCore.ConvertToPmx(
            MakeInput(new NeutralMeshVertex(Vector3.Zero, Vector3.UnitZ, Vector2.Zero, BoneIndices: [0, 1], BoneWeights: [0.5f, float.NaN]))));
        Assert.Throws<ArgumentException>(() => NeutralMeshConversionCore.ConvertToPmx(
            MakeInput(new NeutralMeshVertex(Vector3.Zero, Vector3.UnitZ, Vector2.Zero, BoneIndices: [0, 1], BoneWeights: [0.5f, float.PositiveInfinity]))));
        Assert.Throws<ArgumentException>(() => NeutralMeshConversionCore.ConvertToPmx(
            MakeInput(new NeutralMeshVertex(Vector3.Zero, Vector3.UnitZ, Vector2.Zero, BoneIndices: [0, 1], BoneWeights: [0.5f, float.NegativeInfinity]))));
        Assert.Throws<ArgumentException>(() => NeutralMeshConversionCore.ConvertToPmx(
            MakeInput(new NeutralMeshVertex(Vector3.Zero, Vector3.UnitZ, Vector2.Zero, BoneIndices: [0, 1], BoneWeights: [0.8f, -0.2f]))));

        // Invalid negative bone index (< -1)
        Assert.Throws<ArgumentOutOfRangeException>(() => NeutralMeshConversionCore.ConvertToPmx(
            MakeInput(new NeutralMeshVertex(Vector3.Zero, Vector3.UnitZ, Vector2.Zero, BoneIndices: [-2], BoneWeights: [0f]))));

        // All-zero weights fallback to root bone 0 (BDEF1) with SkinningWeightsZeroFallback and no redundant SkinningWeightsPreserved
        var zeroWeightResult = NeutralMeshConversionCore.ConvertToPmx(
            MakeInput(new NeutralMeshVertex(Vector3.Zero, Vector3.UnitZ, Vector2.Zero, BoneIndices: [0, 1], BoneWeights: [0f, 0f])));
        PmxModel zeroPmx = RoundtripPmx(zeroWeightResult.Package.Model);
        Assert.Equal(PmxVertexWeightType.Bdef1, zeroPmx.Vertices[0].WeightType);
        Assert.Equal(0, zeroPmx.Vertices[0].BoneIndices[0]);
        Assert.Equal(1f, zeroPmx.Vertices[0].BoneWeights[0]);
        Assert.Contains(zeroWeightResult.Diagnostics.Entries, static e =>
            e.Code == ConversionDiagnosticCodes.SkinningWeightsZeroFallback && e.Fidelity == ConversionFidelity.Approximated);
        Assert.DoesNotContain(zeroWeightResult.Diagnostics.Entries, static e =>
            e.Code == ConversionDiagnosticCodes.SkinningWeightsPreserved);

        // 2-bone QDEF under Auto upgrades to PMX 2.1 and retains QDEF without downgrade diagnostic
        var twoBoneQdefInput = MakeInput(new NeutralMeshVertex(
            Vector3.Zero, Vector3.UnitZ, Vector2.Zero,
            BoneIndices: [0, 1],
            BoneWeights: [0.7f, 0.3f],
            WeightHint: NeutralVertexWeightHint.Qdef));
        var twoBoneQdefAuto = NeutralMeshConversionCore.ConvertToPmx(twoBoneQdefInput);
        PmxModel qdefPmx21 = RoundtripPmx(twoBoneQdefAuto.Package.Model);
        Assert.Equal(2.1f, qdefPmx21.Header.Version);
        Assert.Equal(PmxVertexWeightType.Qdef, qdefPmx21.Vertices[0].WeightType);
        Assert.Equal([0, 1, -1, -1], qdefPmx21.Vertices[0].BoneIndices);
        Assert.True(Math.Abs(qdefPmx21.Vertices[0].BoneWeights[0] - 0.7f) <= 1e-6f);
        Assert.True(Math.Abs(qdefPmx21.Vertices[0].BoneWeights[1] - 0.3f) <= 1e-6f);
        Assert.Equal(0f, qdefPmx21.Vertices[0].BoneWeights[2]);
        Assert.Equal(0f, qdefPmx21.Vertices[0].BoneWeights[3]);
        Assert.DoesNotContain(twoBoneQdefAuto.Diagnostics.Entries, static e =>
            e.Code == ConversionDiagnosticCodes.SkinningWeightHintDowngraded);

        // 2-bone QDEF under PMX 2.0 downgrades to BDEF2 with SkinningWeightHintDowngraded
        var twoBoneQdef20 = NeutralMeshConversionCore.ConvertToPmx(
            twoBoneQdefInput,
            new NeutralMeshPmxConversionOptions { TargetVersionPolicy = PmxTargetVersionPolicy.Pmx20 });
        PmxModel qdefPmx20 = RoundtripPmx(twoBoneQdef20.Package.Model);
        Assert.Equal(2.0f, qdefPmx20.Header.Version);
        Assert.Equal(PmxVertexWeightType.Bdef2, qdefPmx20.Vertices[0].WeightType);
        Assert.Contains(twoBoneQdef20.Diagnostics.Entries, static e =>
            e.Code == ConversionDiagnosticCodes.SkinningWeightHintDowngraded);

        // 1-bone QDEF under Auto stays PMX 2.0 (does not pointlessly upgrade header) and downgrades to BDEF1
        var oneBoneQdefAuto = NeutralMeshConversionCore.ConvertToPmx(
            MakeInput(new NeutralMeshVertex(
                Vector3.Zero, Vector3.UnitZ, Vector2.Zero,
                BoneIndices: [1, 1],
                BoneWeights: [0.4f, 0.6f],
                WeightHint: NeutralVertexWeightHint.Qdef)));
        Assert.Equal(2.0f, oneBoneQdefAuto.Package.Model.Header.Version);
        Assert.Equal(PmxVertexWeightType.Bdef1, oneBoneQdefAuto.Package.Model.Vertices[0].WeightType);
        Assert.Contains(oneBoneQdefAuto.Diagnostics.Entries, static e =>
            e.Code == ConversionDiagnosticCodes.SkinningWeightHintDowngraded);
    }

    [Fact]
    public void DegradedMorphsAndDisplayFrames_DoNotEmitRedundantPreservedDiagnostics()
    {
        var input = new NeutralMeshConversionInput(
            Name: "DegradedDiagnostics",
            Vertices: CreateQuadStripVertices(3),
            Indices: [0, 1, 2],
            Materials: [CreateMaterial("Face", Vector4.One)],
            Textures: [],
            Bones: [new NeutralMeshBone("Root", -1, Vector3.Zero)],
            Morphs:
            [
                // 0: Clean position morph -> Preserved
                NeutralMeshMorph.CreatePosition("CleanPos", 3, [new PmxMorph.PositionOffset(0, new Vector3(0, 0.1f, 0))]),
                // 1: Unsupported -> Lost
                new NeutralMeshMorph("DroppedMorph", 4, MorphTypeCode: 99),
                // 2: Group referencing dropped morph -> Truncated only (no MorphPreserved)
                NeutralMeshMorph.CreateGroup("TruncatedGroup", 3, [new PmxMorph.GroupOffset(0, 1f), new PmxMorph.GroupOffset(1, 0.5f)]),
                // 3: AdditionalUv2 when vertices have 0 additional UVs -> Approximated only (no MorphPreserved)
                NeutralMeshMorph.CreateUv("MissingExtraUv", 2, PmxMorphType.AdditionalUv2, [new PmxMorph.UvOffset(0, Vector4.One)]),
                // 4: Position with extra inactive BoneOffsets -> Lost only (no MorphPreserved)
                new NeutralMeshMorph(
                    "MixedPayloadPos",
                    3,
                    (byte)PmxMorphType.Position,
                    PositionOffsets: [new PmxMorph.PositionOffset(0, Vector3.UnitY)],
                    BoneOffsets: [new PmxMorph.BoneOffset(0, Vector3.UnitX, Quaternion.Identity)])
            ],
            DisplayFrames:
            [
                new PmxDisplayFrame
                {
                    Name = "Expressions",
                    EnglishName = "Exp",
                    Type = PmxDisplayFrameType.Default,
                    Targets =
                    [
                        new PmxDisplayTarget(PmxDisplayTargetType.Morph, 0),
                        new PmxDisplayTarget(PmxDisplayTargetType.Morph, 1) // dropped
                    ]
                }
            ]);

        var result = NeutralMeshConversionCore.ConvertToPmx(input);

        // Clean morph emits MorphPreserved
        Assert.Contains(result.Diagnostics.Entries, static e =>
            e.Code == ConversionDiagnosticCodes.MorphPreserved && e.Target == "Morph[CleanPos]");

        // Degraded morphs emit their degradation diagnostics and NEVER emit MorphPreserved
        Assert.Contains(result.Diagnostics.Entries, static e =>
            e.Code == ConversionDiagnosticCodes.MorphTargetRemapTruncated && e.Target == "Morph[TruncatedGroup]");
        Assert.DoesNotContain(result.Diagnostics.Entries, static e =>
            e.Code == ConversionDiagnosticCodes.MorphPreserved && e.Target == "Morph[TruncatedGroup]");

        Assert.Contains(result.Diagnostics.Entries, static e =>
            e.Code == ConversionDiagnosticCodes.MorphAdditionalUvChannelMissing && e.Target == "Morph[MissingExtraUv]");
        Assert.DoesNotContain(result.Diagnostics.Entries, static e =>
            e.Code == ConversionDiagnosticCodes.MorphPreserved && e.Target == "Morph[MissingExtraUv]");

        Assert.Contains(result.Diagnostics.Entries, static e =>
            e.Code == ConversionDiagnosticCodes.MorphPayloadMismatchLost && e.Target == "Morph[MixedPayloadPos]");
        Assert.DoesNotContain(result.Diagnostics.Entries, static e =>
            e.Code == ConversionDiagnosticCodes.MorphPreserved && e.Target == "Morph[MixedPayloadPos]");

        // DisplayFrames with dropped target emits DisplayFrameTargetDropped and NEVER emits DisplayFramesPreserved
        Assert.Contains(result.Diagnostics.Entries, static e =>
            e.Code == ConversionDiagnosticCodes.DisplayFrameTargetDropped);
        Assert.DoesNotContain(result.Diagnostics.Entries, static e =>
            e.Code == ConversionDiagnosticCodes.DisplayFramesPreserved);
    }

    [Fact]
    public void BoneHierarchy_RejectsMultiHopParentCycles_AllowsOutOfOrderValidTrees()
    {
        var vertices = CreateQuadStripVertices(3);
        int[] indices = [0, 1, 2];
        var materials = new[] { CreateMaterial("Body", Vector4.One) };

        // 2-hop cycle: 0 -> 1 -> 0
        var twoHopCycle = new NeutralMeshConversionInput(
            "BoneCycle2", vertices, indices, materials, [],
            Bones:
            [
                new NeutralMeshBone("BoneA", ParentIndex: 1, Vector3.Zero),
                new NeutralMeshBone("BoneB", ParentIndex: 0, Vector3.UnitY)
            ]);
        Assert.Throws<ArgumentException>(() => NeutralMeshConversionCore.ConvertToPmx(twoHopCycle));

        // 3-hop cycle: 0 -> 1 -> 2 -> 0
        var threeHopCycle = new NeutralMeshConversionInput(
            "BoneCycle3", vertices, indices, materials, [],
            Bones:
            [
                new NeutralMeshBone("B0", ParentIndex: 1, Vector3.Zero),
                new NeutralMeshBone("B1", ParentIndex: 2, Vector3.UnitY),
                new NeutralMeshBone("B2", ParentIndex: 0, new Vector3(0, 2, 0))
            ]);
        Assert.Throws<ArgumentException>(() => NeutralMeshConversionCore.ConvertToPmx(threeHopCycle));

        // Lasso cycle: root=-1, 1 -> 2 -> 1, 3 -> 2
        var lassoCycle = new NeutralMeshConversionInput(
            "BoneCycleLasso", vertices, indices, materials, [],
            Bones:
            [
                new NeutralMeshBone("Root", ParentIndex: -1, Vector3.Zero),
                new NeutralMeshBone("Loop1", ParentIndex: 2, Vector3.UnitY),
                new NeutralMeshBone("Loop2", ParentIndex: 1, new Vector3(0, 2, 0)),
                new NeutralMeshBone("Tail", ParentIndex: 2, new Vector3(0, 3, 0))
            ]);
        Assert.Throws<ArgumentException>(() => NeutralMeshConversionCore.ConvertToPmx(lassoCycle));

        // Valid out-of-order parent indices (child appears before parent) must succeed
        var outOfOrderTree = new NeutralMeshConversionInput(
            "ValidOutOfOrderBones", vertices, indices, materials, [],
            Bones:
            [
                new NeutralMeshBone("ChildFirst", ParentIndex: 1, Vector3.UnitY),
                new NeutralMeshBone("ParentSecond", ParentIndex: -1, Vector3.Zero)
            ]);
        var result = NeutralMeshConversionCore.ConvertToPmx(outOfOrderTree);
        PmxModel roundtripped = RoundtripPmx(result.Package.Model);
        Assert.Equal(2, roundtripped.Bones.Count);
        Assert.Equal(1, roundtripped.Bones[0].ParentIndex);
        Assert.Equal(-1, roundtripped.Bones[1].ParentIndex);
    }

    [Fact]
    public void EndToEndStagePackageToDirectory_WritesReloadablePmxAndValidDecodablePngsAcrossAllPixelFormats()
    {
        byte[] rgba8 =
        [
            255, 10, 20, 255,   0, 200, 100, 128,
            50, 60, 70, 255,    240, 250, 255, 64
        ];
        byte[] r8 = [0, 128, 255, 42];
        byte[] rgba16F = new byte[8];
        BinaryPrimitives.WriteHalfLittleEndian(rgba16F.AsSpan(0, 2), (Half)1.0f);
        BinaryPrimitives.WriteHalfLittleEndian(rgba16F.AsSpan(2, 2), (Half)0.5f);
        BinaryPrimitives.WriteHalfLittleEndian(rgba16F.AsSpan(4, 2), (Half)0.0f);
        BinaryPrimitives.WriteHalfLittleEndian(rgba16F.AsSpan(6, 2), (Half)1.0f);
        byte[] rgba32F = new byte[16];
        BinaryPrimitives.WriteSingleLittleEndian(rgba32F.AsSpan(0, 4), 0.25f);
        BinaryPrimitives.WriteSingleLittleEndian(rgba32F.AsSpan(4, 4), 0.75f);
        BinaryPrimitives.WriteSingleLittleEndian(rgba32F.AsSpan(8, 4), 1.5f);   // clamps to 255
        BinaryPrimitives.WriteSingleLittleEndian(rgba32F.AsSpan(12, 4), -0.5f); // clamps to 0

        var input = new NeutralMeshConversionInput(
            Name: "StagedHeadlessActor",
            Vertices:
            [
                new NeutralMeshVertex(new Vector3(0, 0, 0), Vector3.UnitZ, new Vector2(0, 0), [0], [1f]),
                new NeutralMeshVertex(new Vector3(1, 0, 0), Vector3.UnitZ, new Vector2(1, 0), [0, 1], [0.4f, 0.6f]),
                new NeutralMeshVertex(new Vector3(0, 1, 0), Vector3.UnitZ, new Vector2(0, 1), [1], [1f]),
                new NeutralMeshVertex(new Vector3(1, 1, 0), Vector3.UnitZ, new Vector2(1, 1), [0, 1], [0.2f, 0.8f])
            ],
            Indices: [0, 1, 2, 2, 1, 3],
            Materials:
            [
                new NeutralMeshMaterial("Face", new Vector4(1f, 0.9f, 0.85f, 1f), new Vector3(0.2f), 8f, new Vector3(0.5f), DiffuseTextureIndex: 0),
                new NeutralMeshMaterial("Hair", new Vector4(0.3f, 0.4f, 0.9f, 1f), new Vector3(0.5f), 16f, new Vector3(0.3f), DiffuseTextureIndex: 1, SphereTextureIndex: 2, SphereMode: PmxSphereMode.Add, ToonTextureIndex: 3)
            ],
            Textures:
            [
                new NeutralMeshTexture("albedo", 2, 2, NeutralPixelFormat.Rgba8Unorm, rgba8),
                new NeutralMeshTexture("mask", 2, 2, NeutralPixelFormat.R8Unorm, r8),
                new NeutralMeshTexture("hdr16", 1, 1, NeutralPixelFormat.Rgba16Float, rgba16F),
                new NeutralMeshTexture("hdr32", 1, 1, NeutralPixelFormat.Rgba32Float, rgba32F)
            ],
            Submeshes:
            [
                new SubmeshMaterialRange(0, 0, 3),
                new SubmeshMaterialRange(1, 3, 3)
            ],
            Bones:
            [
                new NeutralMeshBone("Root", -1, Vector3.Zero, true, true),
                new NeutralMeshBone("Head", 0, new Vector3(0, 1.5f, 0), true, false)
            ],
            Morphs:
            [
                NeutralMeshMorph.CreatePosition("Smile", 3, [new PmxMorph.PositionOffset(1, new Vector3(0, 0.05f, 0))])
            ]);

        var result = NeutralMeshConversionCore.ConvertToPmx(input);

        string tempDir = Path.Combine(Path.GetTempPath(), "yukiori-formats-stage-" + Guid.NewGuid().ToString("N"));
        try
        {
            string pmxPath = NeutralMeshConversionCore.StagePackageToDirectory(result.Package, tempDir);
            Assert.True(File.Exists(pmxPath));

            // Reload real staged PMX from disk and assert full observable geometry/material/bone/morph/texture integrity
            PmxModel reloaded;
            using (var fs = File.OpenRead(pmxPath))
                reloaded = PmxReader.Read(fs);

            Assert.Equal("StagedHeadlessActor", reloaded.Name);
            Assert.Equal(4, reloaded.Vertices.Count);
            Assert.Equal(2, reloaded.Faces.Count);
            Assert.Equal(2, reloaded.Bones.Count);
            Assert.Equal("Head", reloaded.Bones[1].Name);
            Assert.Equal(new Vector3(0, 1.5f, 0), reloaded.Bones[1].Position);
            Assert.Equal(0, reloaded.Bones[1].ParentIndex);
            Assert.Equal(2, reloaded.Materials.Count);
            Assert.Equal(3, reloaded.Materials[0].FaceVertexCount);
            Assert.Equal(0, reloaded.Materials[0].TextureIndex);
            Assert.Equal(3, reloaded.Materials[1].FaceVertexCount);
            Assert.Equal(1, reloaded.Materials[1].TextureIndex);
            Assert.Equal(2, reloaded.Materials[1].SphereTextureIndex);
            Assert.Equal(3, reloaded.Materials[1].ToonTextureIndex);
            Assert.Equal(4, reloaded.Textures.Count);
            Assert.Single(reloaded.Morphs);
            Assert.Equal("Smile", reloaded.Morphs[0].Name);

            // Validate every staged PNG file on disk: signature, chunk CRCs, IHDR, zlib IDAT pixel roundtrip, IEND
            (int W, int H, byte[] Pixels) png0 = DecodeAndVerifyPng(File.ReadAllBytes(Path.Combine(tempDir, reloaded.Textures[0])));
            Assert.Equal((2, 2), (png0.W, png0.H));
            Assert.Equal(rgba8, png0.Pixels);

            (int W, int H, byte[] Pixels) png1 = DecodeAndVerifyPng(File.ReadAllBytes(Path.Combine(tempDir, reloaded.Textures[1])));
            Assert.Equal((2, 2), (png1.W, png1.H));
            Assert.Equal(
                new byte[] { 0, 0, 0, 255, 128, 128, 128, 255, 255, 255, 255, 255, 42, 42, 42, 255 },
                png1.Pixels);

            (int W, int H, byte[] Pixels) png2 = DecodeAndVerifyPng(File.ReadAllBytes(Path.Combine(tempDir, reloaded.Textures[2])));
            Assert.Equal((1, 1), (png2.W, png2.H));
            Assert.Equal(new byte[] { 255, 128, 0, 255 }, png2.Pixels);

            (int W, int H, byte[] Pixels) png3 = DecodeAndVerifyPng(File.ReadAllBytes(Path.Combine(tempDir, reloaded.Textures[3])));
            Assert.Equal((1, 1), (png3.W, png3.H));
            Assert.Equal(new byte[] { 64, 191, 255, 0 }, png3.Pixels);

            // Float textures emit Approximated diagnostic with count = 2
            var texApprox = Assert.Single(result.Diagnostics.Entries, static e => e.Code == ConversionDiagnosticCodes.TexturePrecisionApproximated);
            Assert.Equal(ConversionFidelity.Approximated, texApprox.Fidelity);
            Assert.Equal(2, texApprox.AffectedCount);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }

        // Direct NeutralRgba8PngEncoder validation guards (including 32-bit overflow-safe length check)
        Assert.Throws<ArgumentOutOfRangeException>(() => NeutralRgba8PngEncoder.Encode(0, 1, []));
        Assert.Throws<ArgumentOutOfRangeException>(() => NeutralRgba8PngEncoder.Encode(1, 0, []));
        Assert.Throws<ArgumentException>(() => NeutralRgba8PngEncoder.Encode(2, 2, new byte[4]));
        Assert.Throws<ArgumentException>(() => NeutralRgba8PngEncoder.Encode(100_000, 100_000, new byte[4]));
    }

    [Fact]
    public void StagePackageToDirectory_RejectsNullPayloadsPathTraversalSeparatorsControlCharsAndModelPmxOverwrite_WithoutWritingOutOfBoundsFiles()
    {
        var baseInput = new NeutralMeshConversionInput(
            Name: "SafeStageTarget",
            Vertices: CreateQuadStripVertices(3),
            Indices: [0, 1, 2],
            Materials: [CreateMaterial("Body", Vector4.One)],
            Textures: [],
            Bones: [new NeutralMeshBone("Root", -1, Vector3.Zero)]);
        PmxModel validModel = NeutralMeshConversionCore.ConvertToPmx(baseInput).Package.Model;
        byte[] samplePng = NeutralRgba8PngEncoder.Encode(1, 1, [255, 255, 255, 255]);

        string sandboxRoot = Path.Combine(Path.GetTempPath(), "yukiori-stage-sec-" + Guid.NewGuid().ToString("N"));
        string targetDir = Path.Combine(sandboxRoot, "staged");
        string escapedSibling = Path.Combine(sandboxRoot, "escaped.png");
        string escapedAbsolute = Path.Combine(sandboxRoot, "abs_escaped.png");
        Directory.CreateDirectory(sandboxRoot);

        try
        {
            // Null payload validation
            Assert.Throws<ArgumentNullException>(() => NeutralMeshConversionCore.StagePackageToDirectory(null!, targetDir));
            Assert.Throws<ArgumentNullException>(() => NeutralMeshConversionCore.StagePackageToDirectory(new ConvertedPmxPackage(null!, []), targetDir));
            Assert.Throws<ArgumentNullException>(() => NeutralMeshConversionCore.StagePackageToDirectory(new ConvertedPmxPackage(validModel, null!), targetDir));
            Assert.Throws<ArgumentNullException>(() => NeutralMeshConversionCore.StagePackageToDirectory(
                new ConvertedPmxPackage(validModel, [("tex_0000.png", null!)]),
                targetDir));

            string[] maliciousNames =
            [
                null!,
                "",
                "   ",
                ".",
                "..",
                "../escaped.png",
                "..\\escaped.png",
                "sub/tex.png",
                "sub\\tex.png",
                escapedAbsolute,
                "/rooted/tex.png",
                "\\rooted\\tex.png",
                "Z:escaped.png",
                "tex\0.png",
                "tex\n.png",
                "tex\r.png",
                "model.pmx",
                "MODEL.PMX",
                "Model.Pmx",
                "model.pmx ",
                "model.pmx.",
            ];

            foreach (string badName in maliciousNames)
            {
                // Include a valid first texture so pre-validation atomicity is also verified (zero partial writes).
                var pkg = new ConvertedPmxPackage(
                    validModel,
                    [("tex_0000.png", samplePng), (badName, samplePng)]);

                Assert.Throws<ArgumentException>(() => NeutralMeshConversionCore.StagePackageToDirectory(pkg, targetDir));
                Assert.False(File.Exists(escapedSibling), $"Traversal file must never be written for '{badName}'.");
                Assert.False(File.Exists(escapedAbsolute), $"Absolute path file must never be written for '{badName}'.");
                Assert.False(Directory.Exists(targetDir), $"Target directory must not be created when staging rejects '{badName}'.");
            }
        }
        finally
        {
            if (Directory.Exists(sandboxRoot))
                Directory.Delete(sandboxRoot, recursive: true);
        }
    }

    private static (int Width, int Height, byte[] RgbaPixels) DecodeAndVerifyPng(byte[] png)
    {
        ReadOnlySpan<byte> expectedSig = [137, 80, 78, 71, 13, 10, 26, 10];
        Assert.True(png.Length >= 33, "PNG too short.");
        Assert.True(png.AsSpan(0, 8).SequenceEqual(expectedSig), "Invalid PNG signature.");

        int offset = 8;
        int width = 0, height = 0;
        bool sawIhdr = false, sawIdat = false, sawIend = false;
        using var idatCompressed = new MemoryStream();

        while (offset < png.Length)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(offset, 4));
            ReadOnlySpan<byte> type = png.AsSpan(offset + 4, 4);
            ReadOnlySpan<byte> data = png.AsSpan(offset + 8, length);
            uint storedCrc = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(offset + 8 + length, 4));
            uint computedCrc = ComputeCrc32(type, data);
            Assert.Equal(computedCrc, storedCrc);

            if (type.SequenceEqual("IHDR"u8))
            {
                sawIhdr = true;
                Assert.Equal(13, length);
                width = BinaryPrimitives.ReadInt32BigEndian(data[..4]);
                height = BinaryPrimitives.ReadInt32BigEndian(data.Slice(4, 4));
                Assert.Equal(8, data[8]); // 8-bit depth
                Assert.Equal(6, data[9]); // RGBA color type
                Assert.Equal(0, data[10]); // deflate compression
                Assert.Equal(0, data[11]); // adaptive filtering
                Assert.Equal(0, data[12]); // no interlace
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                sawIdat = true;
                idatCompressed.Write(data);
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                sawIend = true;
                Assert.Equal(0, length);
                offset += 12;
                break;
            }

            offset += 12 + length;
        }

        Assert.True(sawIhdr && sawIdat && sawIend, "PNG must contain IHDR, IDAT, and IEND chunks.");
        Assert.Equal(png.Length, offset);

        idatCompressed.Position = 0;
        using var zlib = new ZLibStream(idatCompressed, CompressionMode.Decompress);
        using var rawScanlines = new MemoryStream();
        zlib.CopyTo(rawScanlines);
        byte[] scanlines = rawScanlines.ToArray();

        int rowBytes = width * 4;
        Assert.Equal(height * (1 + rowBytes), scanlines.Length);
        byte[] pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            Assert.Equal(0, scanlines[y * (1 + rowBytes)]); // None filter
            Buffer.BlockCopy(scanlines, y * (1 + rowBytes) + 1, pixels, y * rowBytes, rowBytes);
        }

        return (width, height, pixels);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        uint crc = uint.MaxValue;
        foreach (byte b in type)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
                crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
        }
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
                crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
        }
        return ~crc;
    }

    private static NeutralMeshVertex[] CreateQuadStripVertices(int count)
    {
        var vertices = new NeutralMeshVertex[count];
        for (int i = 0; i < count; i++)
        {
            vertices[i] = new NeutralMeshVertex(
                new Vector3(i % 2, i / 2, 0),
                Vector3.UnitZ,
                new Vector2(i % 2, i / 2));
        }
        return vertices;
    }

    private static NeutralMeshMaterial CreateMaterial(string name, Vector4 diffuse) => new(
        Name: name,
        Diffuse: diffuse,
        Specular: new Vector3(0.3f),
        SpecularPower: 8f,
        Ambient: new Vector3(0.5f));

    private static PmxModel RoundtripPmx(PmxModel model)
    {
        byte[] bytes = PmxWriter.ToBytes(model);
        using var stream = new MemoryStream(bytes, writable: false);
        return PmxReader.Read(stream);
    }
}
