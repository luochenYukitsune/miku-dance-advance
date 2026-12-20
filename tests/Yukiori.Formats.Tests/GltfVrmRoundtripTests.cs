// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Yukiori.Formats.Gltf;
using Yukiori.Formats.Vrm;
using Xunit;

namespace Yukiori.Formats.Tests;

public sealed class GltfVrmRoundtripTests
{
    private static readonly byte[] MinimalPngBytes =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x02, 0x00, 0x00, 0x00, 0x90, 0x77, 0x53,
        0xDE,
    ];

    [Fact]
    public void SyntheticRichGlbRoundtripPreservesPrimitivesSkinMorphsTexturesAndUnknownExtensions()
    {
        (byte[] rawGlb, float[] expectedPositions, float[] expectedMorphDelta, ushort[] expectedIndices, float[] expectedIbm) =
            BuildIndependentRichGlb();

        GltfDocument loaded = GltfReader.Read(rawGlb);
        AssertRichDocumentValues(loaded, expectedPositions, expectedMorphDelta, expectedIndices, expectedIbm);

        using MemoryStream output = new();
        output.WriteByte(0xAB); // Verify writer respects caller stream position and leaves stream open.
        GltfWriter.WriteGlb(output, loaded);
        Assert.True(output.CanWrite);

        byte[] writtenBytes = output.ToArray();
        Assert.Equal(0xAB, writtenBytes[0]);

        GltfDocument reloaded = GltfReader.Read(writtenBytes.AsMemory(1));
        AssertRichDocumentValues(reloaded, expectedPositions, expectedMorphDelta, expectedIndices, expectedIbm);
    }

    [Fact]
    public void StandaloneGltfJsonWithDataUriRoundtripsLosslessly()
    {
        (byte[] rawGlb, float[] expectedPositions, float[] expectedMorphDelta, ushort[] expectedIndices, float[] expectedIbm) =
            BuildIndependentRichGlb();

        GltfDocument loaded = GltfReader.Read(rawGlb);
        byte[] jsonBytes = GltfWriter.ToJsonBytes(loaded, new GltfWriteOptions
        {
            Format = GltfContainerFormat.Json,
            WriteIndented = true,
            EmbedBinaryAsDataUri = true,
        });

        string jsonText = Encoding.UTF8.GetString(jsonBytes);
        Assert.Contains("data:application/octet-stream;base64,", jsonText, StringComparison.Ordinal);
        Assert.Contains("EXT_custom_studio_meta", jsonText, StringComparison.Ordinal);

        using MemoryStream jsonStream = new(jsonBytes);
        GltfDocument fromJson = GltfReader.ReadJson(jsonStream);
        AssertRichDocumentValues(fromJson, expectedPositions, expectedMorphDelta, expectedIndices, expectedIbm, expectExtraGlbChunk: false);
    }

    [Fact]
    public void SparseAccessorAndMatrixColumnAlignmentMatchSpec()
    {
        // Build a buffer with:
        // 0..15:  2 MAT2 UNSIGNED_BYTE elements (each column is 2 bytes padded to 4 -> 8 bytes per MAT2, total 16 bytes)
        // 16..19: 2 sparse indices (UNSIGNED_SHORT: [1, 3])
        // 20..43: 2 sparse VEC3 FLOAT override values
        byte[] bin = new byte[44];
        // Matrix 0: col0=[1,2], pad=[0,0], col1=[3,4], pad=[0,0]
        bin[0] = 1; bin[1] = 2; bin[4] = 3; bin[5] = 4;
        // Matrix 1: col0=[5,6], pad=[0,0], col1=[7,8], pad=[0,0]
        bin[8] = 5; bin[9] = 6; bin[12] = 7; bin[13] = 8;

        BinaryPrimitives.WriteUInt16LittleEndian(bin.AsSpan(16, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(bin.AsSpan(18, 2), 3);
        WriteFloats(bin.AsSpan(20, 24), [1.5f, -2.5f, 3.0f, 4.0f, 5.25f, -6.75f]);

        string json = """
        {
          "asset": { "version": "2.0" },
          "buffers": [ { "byteLength": 44 } ],
          "bufferViews": [
            { "buffer": 0, "byteOffset": 0, "byteLength": 16 },
            { "buffer": 0, "byteOffset": 16, "byteLength": 4 },
            { "buffer": 0, "byteOffset": 20, "byteLength": 24 }
          ],
          "accessors": [
            { "bufferView": 0, "componentType": 5121, "count": 2, "type": "MAT2" },
            {
              "componentType": 5126,
              "count": 4,
              "type": "VEC3",
              "sparse": {
                "count": 2,
                "indices": { "bufferView": 1, "componentType": 5123 },
                "values": { "bufferView": 2 }
              }
            }
          ]
        }
        """;

        byte[] glb = AssembleRawGlb(json, bin);
        GltfDocument doc = GltfReader.Read(glb);

        int[] matrices = doc.ReadAccessorAsIntArray(0);
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8], matrices);

        float[] sparseVecs = doc.ReadAccessorAsFloatArray(1);
        Assert.Equal([0f, 0f, 0f, 1.5f, -2.5f, 3.0f, 0f, 0f, 0f, 4.0f, 5.25f, -6.75f], sparseVecs);

        // Roundtrip and re-verify
        GltfDocument reloaded = GltfReader.Read(GltfWriter.ToGlbBytes(doc));
        Assert.Equal(matrices, reloaded.ReadAccessorAsIntArray(0));
        Assert.Equal(sparseVecs, reloaded.ReadAccessorAsFloatArray(1));
    }

    [Fact]
    public void MalformedGlbHeadersAndChunksThrowInvalidDataException()
    {
        byte[] validGlb = AssembleRawGlb("""{"asset":{"version":"2.0"}}""", null);

        // 1. Bad magic
        byte[] badMagic = (byte[])validGlb.Clone();
        badMagic[0] = (byte)'X';
        Assert.Throws<InvalidDataException>(() => GltfReader.ReadGlb(new MemoryStream(badMagic)));

        // 2. Unsupported GLB version 1
        byte[] badVersion = (byte[])validGlb.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(badVersion.AsSpan(4, 4), 1u);
        Assert.Throws<InvalidDataException>(() => GltfReader.Read(badVersion));

        // 3. Truncated GLB (declared length > actual bytes)
        byte[] truncated = validGlb[..^4];
        Assert.Throws<InvalidDataException>(() => GltfReader.Read(truncated));

        // 4. Unaligned chunk length
        byte[] unalignedChunk = new byte[12 + 8 + 8];
        BinaryPrimitives.WriteUInt32LittleEndian(unalignedChunk.AsSpan(0, 4), GltfConstants.GlbMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(unalignedChunk.AsSpan(4, 4), 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(unalignedChunk.AsSpan(8, 4), (uint)unalignedChunk.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(unalignedChunk.AsSpan(12, 4), 5u); // not 4-byte aligned
        BinaryPrimitives.WriteUInt32LittleEndian(unalignedChunk.AsSpan(16, 4), GltfConstants.GlbJsonChunkType);
        Assert.Throws<InvalidDataException>(() => GltfReader.Read(unalignedChunk));

        // 5. uint32 chunkLength overflow attack (0xFFFFFFFC + offset wraps in 32-bit math)
        byte[] overflowChunk = (byte[])validGlb.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(overflowChunk.AsSpan(12, 4), 0xFFFFFFFCu);
        Assert.Throws<InvalidDataException>(() => GltfReader.Read(overflowChunk));

        // 6. First chunk is BIN instead of JSON
        byte[] binFirst = (byte[])validGlb.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(binFirst.AsSpan(16, 4), GltfConstants.GlbBinChunkType);
        Assert.Throws<InvalidDataException>(() => GltfReader.Read(binFirst));

        // 7. Exceeds MaxInputBytes budget
        Assert.Throws<InvalidDataException>(() => GltfReader.Read(validGlb, new GltfReadOptions { MaxInputBytes = 16 }));

        // 8. Exceeds MaxJsonBytes budget
        Assert.Throws<InvalidDataException>(() => GltfReader.Read(validGlb, new GltfReadOptions { MaxJsonBytes = 8 }));
    }

    [Theory]
    [InlineData("""{"asset":{"version":"2.0"},"buffers":[{"byteLength":16}],"bufferViews":[{"buffer":0,"byteOffset":12,"byteLength":8}]}""")]
    [InlineData("""{"asset":{"version":"2.0"},"buffers":[{"byteLength":16}],"bufferViews":[{"buffer":0,"byteOffset":2147483640,"byteLength":16}]}""")]
    [InlineData("""{"asset":{"version":"2.0"},"buffers":[{"byteLength":16}],"bufferViews":[{"buffer":0,"byteOffset":0,"byteLength":16}],"accessors":[{"bufferView":0,"byteOffset":0,"componentType":5126,"count":2,"type":"VEC3"}]}""")]
    [InlineData("""{"asset":{"version":"2.0"},"buffers":[{"byteLength":16}],"bufferViews":[{"buffer":0,"byteOffset":0,"byteLength":16}],"accessors":[{"bufferView":0,"byteOffset":2,"componentType":5126,"count":1,"type":"SCALAR"}]}""")]
    [InlineData("""{"asset":{"version":"2.0"},"buffers":[{"byteLength":16}],"bufferViews":[{"buffer":0,"byteOffset":0,"byteLength":16,"byteStride":8}],"accessors":[{"bufferView":0,"byteOffset":0,"componentType":5126,"count":1,"type":"VEC3"}]}""")]
    [InlineData("""{"asset":{"version":"2.0"},"buffers":[{"byteLength":16}],"bufferViews":[{"buffer":0,"byteOffset":0,"byteLength":16}],"accessors":[{"bufferView":0,"byteOffset":0,"componentType":5121,"count":3,"type":"MAT2"}]}""")]
    [InlineData("""{"asset":{"version":"2.0"},"nodes":[{"children":[1]},{"children":[0]}]}""")]
    [InlineData("""{"asset":{"version":"2.0"},"buffers":[{"byteLength":1048576}]}""")]
    public void OutOfBoundsOverflowMisalignedCyclicOrOversizedBufferThrowsInvalidDataException(string json)
    {
        byte[] bin = new byte[16];
        byte[] glb = json.Contains("1048576", StringComparison.Ordinal)
            ? Encoding.UTF8.GetBytes(json)
            : AssembleRawGlb(json, bin);

        GltfReadOptions options = new() { MaxBufferBytes = 4096 };
        Assert.Throws<InvalidDataException>(() => GltfReader.Read(glb, options));
    }

    [Fact]
    public void Vrm0ExtensionParsingRoundtripAndPreWriteLossClassification()
    {
        (byte[] glb, _, _, _, _) = BuildIndependentRichGlb(vrmVariant: "vrm0");

        GltfDocument doc = GltfReader.Read(glb);
        Assert.True(VrmMetadataReader.TryRead(doc, out VrmDocumentMetadata? vrm));
        Assert.NotNull(vrm);
        Assert.Equal(VrmSpecVersion.Vrm0, vrm.SpecVersion);
        Assert.Equal("0.0", vrm.RawSpecVersion);
        Assert.Equal("SyntheticVrm0Avatar", vrm.Meta.Title);
        Assert.Equal(["UnitTestAuthor"], vrm.Meta.Authors);
        Assert.Equal("OnlyAuthor", vrm.Meta.AvatarPermission);
        Assert.False(vrm.Meta.AllowExcessivelyViolentUsage);
        Assert.True(vrm.Meta.AllowExcessivelySexualUsage);
        Assert.Equal("Disallow", vrm.Meta.CommercialUsage);
        Assert.Equal("CC0", vrm.Meta.LicenseName);
        Assert.Equal(0, vrm.Meta.ThumbnailTextureIndex);

        Assert.NotNull(vrm.Humanoid);
        Assert.Equal(2, vrm.Humanoid.HumanBones.Count);
        Assert.Equal(0, vrm.Humanoid.HumanBones["hips"].NodeIndex);
        Assert.Equal(1, vrm.Humanoid.HumanBones["head"].NodeIndex);

        Assert.Single(vrm.Expressions);
        VrmExpressionInfo joy = vrm.Expressions[0];
        Assert.Equal("Joy", joy.Name);
        Assert.Equal("joy", joy.PresetName);
        Assert.True(joy.IsPreset);
        Assert.Single(joy.MorphTargetBinds);
        Assert.Equal(50.0f, joy.MorphTargetBinds[0].RawWeight);
        Assert.Equal(0.5f, joy.MorphTargetBinds[0].NormalizedWeight, 5);
        Assert.Single(joy.MaterialColorBinds);

        Assert.Single(vrm.MtoonMaterials);
        Assert.Equal("VRM/MToon", vrm.MtoonMaterials[0].ShaderName);
        Assert.Equal("worldCoordinates", vrm.MtoonMaterials[0].OutlineWidthMode);
        Assert.True(vrm.MtoonMaterials[0].HasUvAnimation);

        Assert.NotNull(vrm.SpringBone);
        Assert.Single(vrm.SpringBone.Colliders);
        Assert.Single(vrm.SpringBone.Springs);
        Assert.Equal(0.75f, vrm.SpringBone.Springs[0].Joints[0].Stiffness, 5);

        Assert.NotNull(vrm.FirstPerson);
        Assert.NotNull(vrm.LookAt);
        Assert.Contains("EXT_custom_studio_meta", vrm.UnknownExtensions);

        // Verify GLB roundtrip preserves VRM 0.x payload faithfully.
        GltfDocument reloaded = GltfReader.Read(GltfWriter.ToGlbBytes(doc));
        VrmDocumentMetadata reloadedVrm = VrmMetadataReader.Read(reloaded);
        Assert.Equal(vrm.Meta.Title, reloadedVrm.Meta.Title);
        Assert.Equal(vrm.Expressions[0].MorphTargetBinds[0].NormalizedWeight, reloadedVrm.Expressions[0].MorphTargetBinds[0].NormalizedWeight, 5);

        // Pre-write loss classification for PMX covers all four severity tiers.
        VrmPreWriteLossReport pmxReport = VrmMetadataReader.EvaluatePreWriteLoss(doc, vrm, VrmConversionTarget.Pmx);
        Assert.Equal(VrmSpecVersion.Vrm0, pmxReport.SourceVersion);
        Assert.Equal(VrmConversionTarget.Pmx, pmxReport.Target);
        Assert.Contains(pmxReport.Items, i => i.Code == "VRM_EXPRESSION_MORPH_BIND" && i.Severity == VrmConversionLossSeverity.Preserved);
        Assert.Contains(pmxReport.Items, i => i.Code == "VRM_MTOON_SHADER" && i.Severity == VrmConversionLossSeverity.Approximated);
        Assert.Contains(pmxReport.Items, i => i.Code == "VRM_SPRING_BONE" && i.Severity == VrmConversionLossSeverity.Approximated);
        Assert.Contains(pmxReport.Items, i => i.Code == "VRM_EXPRESSION_MATERIAL_BIND" && i.Severity == VrmConversionLossSeverity.Truncated);
        Assert.Contains(pmxReport.Items, i => i.Code == "VRM_META_RIGHTS" && i.Severity == VrmConversionLossSeverity.Lost);
        Assert.Contains(pmxReport.Items, i => i.Code == "VRM_MTOON_UV_ANIMATION" && i.Severity == VrmConversionLossSeverity.Lost);
        Assert.Contains(pmxReport.Items, i => i.Code == "VRM_UNKNOWN_EXTENSION" && i.Severity == VrmConversionLossSeverity.Lost);
        Assert.True(pmxReport.HasApproximation && pmxReport.HasTruncation && pmxReport.HasLoss);
    }

    [Fact]
    public void Vrm1ExtensionParsingRoundtripAndPreWriteLossClassification()
    {
        (byte[] glb, _, _, _, _) = BuildIndependentRichGlb(vrmVariant: "vrm1");

        GltfDocument doc = GltfReader.Read(glb);
        VrmDocumentMetadata vrm = VrmMetadataReader.Read(doc);

        Assert.Equal(VrmSpecVersion.Vrm1, vrm.SpecVersion);
        Assert.Equal("1.0", vrm.RawSpecVersion);
        Assert.Equal("SyntheticVrm1Avatar", vrm.Meta.Title);
        Assert.Equal(["AuthorA", "AuthorB"], vrm.Meta.Authors);
        Assert.Equal("https://vrm.dev/licenses/1.0/", vrm.Meta.LicenseUrl);
        Assert.Equal("onlyAuthor", vrm.Meta.AvatarPermission);
        Assert.Equal("personalNonProfit", vrm.Meta.CommercialUsage);
        Assert.Equal("required", vrm.Meta.CreditNotation);
        Assert.False(vrm.Meta.AllowRedistribution);
        Assert.Equal("prohibited", vrm.Meta.Modification);
        Assert.Equal(0, vrm.Meta.ThumbnailImageIndex);

        Assert.NotNull(vrm.Humanoid);
        Assert.Equal(0, vrm.Humanoid.HumanBones["hips"].NodeIndex);
        Assert.Equal(1, vrm.Humanoid.HumanBones["head"].NodeIndex);

        Assert.Equal(2, vrm.Expressions.Count);
        VrmExpressionInfo happy = Assert.Single(vrm.Expressions, e => e.Name == "happy");
        Assert.True(happy.IsPreset);
        Assert.Equal("block", happy.OverrideBlink);
        Assert.Single(happy.MorphTargetBinds);
        Assert.Equal(0.8f, happy.MorphTargetBinds[0].NormalizedWeight, 5);
        Assert.Single(happy.MaterialColorBinds);
        Assert.Single(happy.TextureTransformBinds);

        VrmExpressionInfo custom = Assert.Single(vrm.Expressions, e => e.Name == "winkCustom");
        Assert.False(custom.IsPreset);
        Assert.True(custom.IsBinary);

        Assert.Single(vrm.MtoonMaterials);
        VrmMtoonMaterialInfo mtoon = vrm.MtoonMaterials[0];
        Assert.Equal("1.0", mtoon.SpecVersion);
        Assert.Equal(0, mtoon.MaterialIndex);
        Assert.Equal(0, mtoon.ShadeMultiplyTextureIndex);
        Assert.Equal("worldCoordinates", mtoon.OutlineWidthMode);
        Assert.Equal(0.015f, mtoon.OutlineWidthFactor!.Value, 5);
        Assert.True(mtoon.HasUvAnimation);

        Assert.NotNull(vrm.SpringBone);
        Assert.Equal("1.0", vrm.SpringBone.SpecVersion);
        Assert.Equal(2, vrm.SpringBone.Colliders.Count);
        Assert.Contains(vrm.SpringBone.Colliders, c => c.ShapeType == "sphere");
        Assert.Contains(vrm.SpringBone.Colliders, c => c.ShapeType == "capsule" && c.Tail is not null);
        Assert.Single(vrm.SpringBone.ColliderGroups);
        Assert.Single(vrm.SpringBone.Springs);

        // Roundtrip GLB and re-parse VRM 1.0
        GltfDocument reloaded = GltfReader.Read(GltfWriter.ToGlbBytes(doc));
        VrmDocumentMetadata reloadedVrm = VrmMetadataReader.Read(reloaded);
        Assert.Equal(VrmSpecVersion.Vrm1, reloadedVrm.SpecVersion);
        Assert.Equal(2, reloadedVrm.SpringBone!.Colliders.Count);

        // Evaluate pre-write loss for PMX, GltfStandard, and VRM 0.x downgrade (capsule truncation).
        VrmPreWriteLossReport pmxReport = VrmMetadataReader.EvaluatePreWriteLoss(doc, vrm, VrmConversionTarget.Pmx);
        Assert.Contains(pmxReport.Items, i => i.Code == "VRM_EXPRESSION_OVERRIDES" && i.Severity == VrmConversionLossSeverity.Lost);
        Assert.Contains(pmxReport.Items, i => i.Code == "VRM_EXPRESSION_TEXTURE_TRANSFORM" && i.Severity == VrmConversionLossSeverity.Lost);
        Assert.Contains(pmxReport.Items, i => i.Code == "VRM_EXPRESSION_MATERIAL_BIND" && i.Severity == VrmConversionLossSeverity.Truncated);

        VrmPreWriteLossReport gltfReport = VrmMetadataReader.EvaluatePreWriteLoss(doc, vrm, VrmConversionTarget.GltfStandard);
        Assert.Contains(gltfReport.Items, i => i.Code == "VRM_MTOON_SHADER" && i.Severity == VrmConversionLossSeverity.Lost);
        Assert.Contains(gltfReport.Items, i => i.Code == "VRM_SPRING_BONE" && i.Severity == VrmConversionLossSeverity.Lost);
        Assert.Contains(gltfReport.Items, i => i.Code == "VRM_UNKNOWN_EXTENSION" && i.Severity == VrmConversionLossSeverity.Preserved);

        VrmPreWriteLossReport vrm0Downgrade = VrmMetadataReader.EvaluatePreWriteLoss(doc, vrm, VrmConversionTarget.Vrm0);
        Assert.Contains(vrm0Downgrade.Items, i => i.Code == "VRM_SPRING_BONE" && i.Severity == VrmConversionLossSeverity.Truncated);
    }

    [Fact]
    public void InvalidOrAbsentVrmExtensionsAreRejectedStrictly()
    {
        // 1. Plain glTF without VRM extension
        GltfDocument plain = GltfReader.Read(AssembleRawGlb("""{"asset":{"version":"2.0"}}""", null));
        Assert.False(VrmMetadataReader.TryRead(plain, out VrmDocumentMetadata? absent));
        Assert.Null(absent);
        Assert.Throws<InvalidDataException>(() => VrmMetadataReader.Read(plain));

        // 2. Simultaneous VRM 0.x and VRM 1.0 root extensions
        string dualJson = """
        {
          "asset": { "version": "2.0" },
          "extensions": {
            "VRM": { "specVersion": "0.0" },
            "VRMC_vrm": { "specVersion": "1.0", "meta": { "name": "x", "licenseUrl": "https://vrm.dev/licenses/1.0/" }, "humanoid": { "humanBones": {} } }
          }
        }
        """;
        GltfDocument dual = GltfReader.Read(Encoding.UTF8.GetBytes(dualJson));
        Assert.Throws<InvalidDataException>(() => VrmMetadataReader.Read(dual));

        // 3. Out-of-range humanoid bone node index in VRM 1.0
        string badBoneJson = """
        {
          "asset": { "version": "2.0" },
          "nodes": [ { "name": "hips" } ],
          "extensions": {
            "VRMC_vrm": {
              "specVersion": "1.0",
              "meta": { "name": "bad", "authors": ["UnitTest"], "licenseUrl": "https://vrm.dev/licenses/1.0/" },
              "humanoid": { "humanBones": { "hips": { "node": 99 } } }
            }
          }
        }
        """;
        GltfDocument badBone = GltfReader.Read(Encoding.UTF8.GetBytes(badBoneJson));
        Assert.Throws<InvalidDataException>(() => VrmMetadataReader.Read(badBone));

        // 4. Out-of-range springBone collider index in VRM 1.0
        string badSpringJson = """
        {
          "asset": { "version": "2.0" },
          "nodes": [ { "name": "hips" } ],
          "extensions": {
            "VRMC_vrm": {
              "specVersion": "1.0",
              "meta": { "name": "bad", "authors": ["UnitTest"], "licenseUrl": "https://vrm.dev/licenses/1.0/" },
              "humanoid": { "humanBones": { "hips": { "node": 0 } } }
            },
            "VRMC_springBone": {
              "specVersion": "1.0",
              "colliders": [],
              "colliderGroups": [ { "name": "cg", "colliders": [ 0 ] } ],
              "springs": []
            }
          }
        }
        """;
        GltfDocument badSpring = GltfReader.Read(Encoding.UTF8.GetBytes(badSpringJson));
        Assert.Throws<InvalidDataException>(() => VrmMetadataReader.Read(badSpring));
    }

    [Theory]
    [InlineData("""{"asset":{"version":"2.0"},"nodes":[{"translation":[1e39,0.0,0.0]}]}""")]
    [InlineData("""{"asset":{"version":"2.0"},"nodes":[{"translation":[-1e39,0.0,0.0]}]}""")]
    [InlineData("""{"asset":{"version":"2.0"},"nodes":[{"scale":[1e308,1.0,1.0]}]}""")]
    [InlineData("""{"asset":{"version":"2.0"},"materials":[{"pbrMetallicRoughness":{"metallicFactor":1e39}}]}""")]
    [InlineData("""{"asset":{"version":"2.0"},"meshes":[{"primitives":[{"attributes":{"POSITION":0}}],"weights":[-1e308]}],"buffers":[{"byteLength":12}],"bufferViews":[{"buffer":0,"byteLength":12}],"accessors":[{"bufferView":0,"componentType":5126,"count":1,"type":"VEC3"}]}""")]
    public void DoubleToSingleOverflowThrowsInvalidDataException(string json)
    {
        Assert.Throws<InvalidDataException>(() => GltfReader.Read(Encoding.UTF8.GetBytes(json)));
    }

    [Fact]
    public void FiniteFloatExtremesRoundtripAndNonFiniteProgrammaticDocumentIsRejected()
    {
        string finiteJson = """{"asset":{"version":"2.0"},"nodes":[{"translation":[3.4028234e38,-3.4028234e38,0.0]}]}""";
        GltfDocument doc = GltfReader.Read(Encoding.UTF8.GetBytes(finiteJson));
        Assert.Equal(3.4028234e38f, doc.Nodes[0].Translation![0]);
        Assert.Equal(-3.4028234e38f, doc.Nodes[0].Translation![1]);

        GltfDocument reloaded = GltfReader.Read(GltfWriter.ToGlbBytes(doc));
        Assert.Equal(doc.Nodes[0].Translation, reloaded.Nodes[0].Translation);

        GltfDocument badDoc = new()
        {
            Asset = new GltfAsset { Version = "2.0" },
            Nodes = [new GltfNode { Translation = [float.PositiveInfinity, 0f, 0f] }],
        };
        Assert.Throws<InvalidDataException>(() => badDoc.Validate());
        Assert.Throws<InvalidDataException>(() => GltfWriter.ToGlbBytes(badDoc));

        GltfDocument nanMaterialDoc = new()
        {
            Asset = new GltfAsset { Version = "2.0" },
            Materials = [new GltfMaterial { AlphaCutoff = float.NaN }],
        };
        Assert.Throws<InvalidDataException>(() => nanMaterialDoc.Validate());
    }

    [Fact]
    public void BufferlessAccessorAmplificationAndCumulativeBufferBudgetAreRejected()
    {
        // 1. 140-byte OOM amplification JSON (FLOAT MAT4, ~8.59 GB) rejected under default options.
        string oomFloatJson = """{"asset":{"version":"2.0"},"accessors":[{"componentType":5126,"count":134217724,"type":"MAT4"}]}""";
        Assert.Throws<InvalidDataException>(() => GltfReader.Read(Encoding.UTF8.GetBytes(oomFloatJson)));

        // 2. UNSIGNED_BYTE MAT4 expansion (~8.59 GB as int[]/float[]) rejected under default options.
        string oomByteJson = """{"asset":{"version":"2.0"},"accessors":[{"componentType":5121,"count":134217724,"type":"MAT4"}]}""";
        Assert.Throws<InvalidDataException>(() => GltfReader.Read(Encoding.UTF8.GetBytes(oomByteJson)));

        // 3. UNSIGNED_BYTE SCALAR whose packed size (300 B) fits budget but 4-byte expanded size (1200 B) exceeds MaxLogicalAccessorBytes (1024 B).
        string expandedByteJson = """{"asset":{"version":"2.0"},"accessors":[{"componentType":5121,"count":300,"type":"SCALAR"}]}""";
        Assert.Throws<InvalidDataException>(() => GltfReader.Read(
            Encoding.UTF8.GetBytes(expandedByteJson),
            new GltfReadOptions { MaxLogicalAccessorBytes = 1024, MaxTotalLogicalAccessorBytes = 4096 }));

        // 4. Bufferless sparse accessor with tiny sparse override but huge logical accessor.count.
        byte[] sparseBin = new byte[16];
        string sparseOomJson = """
        {
          "asset": { "version": "2.0" },
          "buffers": [ { "byteLength": 16 } ],
          "bufferViews": [
            { "buffer": 0, "byteOffset": 0, "byteLength": 4 },
            { "buffer": 0, "byteOffset": 4, "byteLength": 12 }
          ],
          "accessors": [
            {
              "componentType": 5126,
              "count": 134217724,
              "type": "VEC3",
              "sparse": {
                "count": 1,
                "indices": { "bufferView": 0, "componentType": 5125 },
                "values": { "bufferView": 1 }
              }
            }
          ]
        }
        """;
        Assert.Throws<InvalidDataException>(() => GltfReader.Read(AssembleRawGlb(sparseOomJson, sparseBin)));

        // 5. Multiple bufferless accessors each under per-accessor budget (1024 B) but cumulatively over MaxTotalLogicalAccessorBytes (1536 B).
        string multiAccessorJson = """
        {
          "asset": { "version": "2.0" },
          "accessors": [
            { "componentType": 5126, "count": 200, "type": "SCALAR" },
            { "componentType": 5126, "count": 200, "type": "SCALAR" }
          ]
        }
        """;
        Assert.Throws<InvalidDataException>(() => GltfReader.Read(
            Encoding.UTF8.GetBytes(multiAccessorJson),
            new GltfReadOptions { MaxLogicalAccessorBytes = 1024, MaxTotalLogicalAccessorBytes = 1536 }));

        // 6. Programmatically constructed bufferless oversized accessor rejected directly on ReadAccessorAsFloatArray / ReadAccessorAsIntArray.
        GltfDocument programmaticOom = new()
        {
            Asset = new GltfAsset { Version = "2.0" },
            Accessors =
            [
                new GltfAccessor { ComponentType = GltfComponentType.Float, Count = 134217724, Type = GltfConstants.AccessorTypeMat4 },
                new GltfAccessor { ComponentType = GltfComponentType.UnsignedByte, Count = 134217724, Type = GltfConstants.AccessorTypeMat4 },
            ],
        };
        Assert.Throws<InvalidDataException>(() => programmaticOom.ReadAccessorAsFloatArray(0));
        Assert.Throws<InvalidDataException>(() => programmaticOom.ReadAccessorAsIntArray(1));

        // 7. Multiple data-URI buffers within single MaxBufferBytes (128) but exceeding MaxTotalBufferBytes (150).
        string b64_64 = Convert.ToBase64String(new byte[64]);
        string multiDataUriJson = $$"""
        {
          "asset": { "version": "2.0" },
          "buffers": [
            { "byteLength": 64, "uri": "data:application/octet-stream;base64,{{b64_64}}" },
            { "byteLength": 64, "uri": "data:application/octet-stream;base64,{{b64_64}}" },
            { "byteLength": 64, "uri": "data:application/octet-stream;base64,{{b64_64}}" }
          ]
        }
        """;
        Assert.Throws<InvalidDataException>(() => GltfReader.Read(
            Encoding.UTF8.GetBytes(multiDataUriJson),
            new GltfReadOptions { MaxBufferBytes = 128, MaxTotalBufferBytes = 150 }));

        // 8. Repeated external buffer references exceeding MaxTotalBufferBytes.
        string tempRoot = Path.Combine(Path.GetTempPath(), "yukiori-gltf-bufbudget-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            File.WriteAllBytes(Path.Combine(tempRoot, "shared.bin"), new byte[64]);
            string repeatedExtJson = """
            {
              "asset": { "version": "2.0" },
              "buffers": [
                { "byteLength": 64, "uri": "shared.bin" },
                { "byteLength": 64, "uri": "shared.bin" },
                { "byteLength": 64, "uri": "shared.bin" }
              ]
            }
            """;
            Assert.Throws<InvalidDataException>(() => GltfReader.Read(
                Encoding.UTF8.GetBytes(repeatedExtJson),
                new GltfReadOptions
                {
                    ResolveExternalBuffers = true,
                    BaseDirectory = tempRoot,
                    MaxBufferBytes = 128,
                    MaxTotalBufferBytes = 150,
                }));

            GltfDocument allowed = GltfReader.Read(
                Encoding.UTF8.GetBytes(repeatedExtJson),
                new GltfReadOptions
                {
                    ResolveExternalBuffers = true,
                    BaseDirectory = tempRoot,
                    MaxBufferBytes = 128,
                    MaxTotalBufferBytes = 192,
                });
            Assert.Equal(3, allowed.Buffers.Count);
            Assert.All(allowed.Buffers, b => Assert.Equal(64, b.Data!.Length));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void ExternalBufferRejectsTraversalDangerousUrisAndAncestorJunctions()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "yukiori-gltf-ext-" + Guid.NewGuid().ToString("N"));
        string baseDir = Path.Combine(tempRoot, "base");
        string safeSub = Path.Combine(baseDir, "safe");
        string nestedDir = Path.Combine(baseDir, "nested");
        string outsideDir = Path.Combine(tempRoot, "outside");
        string directJunction = Path.Combine(baseDir, "junc");
        string deepJunction = Path.Combine(nestedDir, "deep_junc");

        Directory.CreateDirectory(safeSub);
        Directory.CreateDirectory(nestedDir);
        Directory.CreateDirectory(outsideDir);

        byte[] safeBytes = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16];
        byte[] secretBytes = [0xDE, 0xAD, 0xBE, 0xEF, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11];
        File.WriteAllBytes(Path.Combine(safeSub, "data.bin"), safeBytes);
        File.WriteAllBytes(Path.Combine(safeSub, "my data.bin"), safeBytes);
        File.WriteAllBytes(Path.Combine(outsideDir, "secret.bin"), secretBytes);

        GltfReadOptions extOptions = new()
        {
            ResolveExternalBuffers = true,
            BaseDirectory = baseDir,
        };

        try
        {
            // Valid relative paths (including percent-encoded space) succeed.
            GltfDocument ok1 = GltfReader.Read(
                Encoding.UTF8.GetBytes("""{"asset":{"version":"2.0"},"buffers":[{"byteLength":16,"uri":"safe/data.bin"}]}"""),
                extOptions);
            Assert.Equal(safeBytes, ok1.Buffers[0].Data);

            GltfDocument ok2 = GltfReader.Read(
                Encoding.UTF8.GetBytes("""{"asset":{"version":"2.0"},"buffers":[{"byteLength":16,"uri":"safe/my%20data.bin"}]}"""),
                extOptions);
            Assert.Equal(safeBytes, ok2.Buffers[0].Data);

            // Disallowed traversal, URI schemes, control characters, NTFS ADS colons, backslashes, queries/fragments.
            string[] dangerousUris =
            [
                "../outside/secret.bin",
                "safe/../../outside/secret.bin",
                "%2e%2e/outside/secret.bin",
                "safe/./data.bin",
                "safe//data.bin",
                "file:///outside/secret.bin",
                "http://example.invalid/secret.bin",
                "ftp://example.invalid/secret.bin",
                "safe/data.bin:ads",
                "safe/data.bin%3Aads",
                "C:/outside/secret.bin",
                "safe\\data.bin",
                "safe%5Cdata.bin",
                "/outside/secret.bin",
                "safe/data.bin?query=1",
                "safe/data.bin#fragment",
                "safe/data\u0000.bin",
                "safe/data\u000A.bin",
                "safe/data%00.bin",
                "safe/data%0a.bin",
            ];

            foreach (string badUri in dangerousUris)
            {
                JsonObject root = new()
                {
                    ["asset"] = new JsonObject { ["version"] = "2.0" },
                    ["buffers"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["byteLength"] = 16,
                            ["uri"] = badUri,
                        },
                    },
                };
                byte[] jsonBytes = Encoding.UTF8.GetBytes(root.ToJsonString());
                Assert.Throws<InvalidDataException>(() => GltfReader.Read(jsonBytes, extOptions));
            }

            if (OperatingSystem.IsWindows())
            {
                CreateNtfsJunction(directJunction, outsideDir);
                CreateNtfsJunction(deepJunction, outsideDir);

                Assert.True((File.GetAttributes(directJunction) & FileAttributes.ReparsePoint) != 0);
                Assert.True((File.GetAttributes(deepJunction) & FileAttributes.ReparsePoint) != 0);

                // Direct child junction escape must be rejected.
                byte[] juncDirectJson = Encoding.UTF8.GetBytes("""{"asset":{"version":"2.0"},"buffers":[{"byteLength":16,"uri":"junc/secret.bin"}]}""");
                Assert.Throws<InvalidDataException>(() => GltfReader.Read(juncDirectJson, extOptions));

                // Deep intermediate ancestor junction escape must be rejected.
                byte[] juncDeepJson = Encoding.UTF8.GetBytes("""{"asset":{"version":"2.0"},"buffers":[{"byteLength":16,"uri":"nested/deep_junc/secret.bin"}]}""");
                Assert.Throws<InvalidDataException>(() => GltfReader.Read(juncDeepJson, extOptions));
            }
            else
            {
                Directory.CreateSymbolicLink(directJunction, outsideDir);
                Directory.CreateSymbolicLink(deepJunction, outsideDir);
                string leafLink = Path.Combine(safeSub, "leaf_link.bin");
                File.CreateSymbolicLink(leafLink, Path.Combine(outsideDir, "secret.bin"));

                byte[] symDirectJson = Encoding.UTF8.GetBytes("""{"asset":{"version":"2.0"},"buffers":[{"byteLength":16,"uri":"junc/secret.bin"}]}""");
                Assert.Throws<InvalidDataException>(() => GltfReader.Read(symDirectJson, extOptions));

                byte[] symDeepJson = Encoding.UTF8.GetBytes("""{"asset":{"version":"2.0"},"buffers":[{"byteLength":16,"uri":"nested/deep_junc/secret.bin"}]}""");
                Assert.Throws<InvalidDataException>(() => GltfReader.Read(symDeepJson, extOptions));

                byte[] symLeafJson = Encoding.UTF8.GetBytes("""{"asset":{"version":"2.0"},"buffers":[{"byteLength":16,"uri":"safe/leaf_link.bin"}]}""");
                Assert.Throws<InvalidDataException>(() => GltfReader.Read(symLeafJson, extOptions));
            }
        }
        finally
        {
            if (Directory.Exists(deepJunction))
                Directory.Delete(deepJunction, recursive: false);
            if (Directory.Exists(directJunction))
                Directory.Delete(directJunction, recursive: false);
            if (Directory.Exists(tempRoot))
                Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void UnsignedIntValuesAtOrAboveInt32SignBitThrowInvalidDataException()
    {
        // Buffer layout:
        // 0..3:   UNSIGNED_INT sparse index = 0x80000000
        // 4..7:   UNSIGNED_INT sparse index = 0xFFFFFFFF
        // 8..11:  FLOAT sparse value = 1.0f
        // 12..15: UNSIGNED_INT accessor element = 0x7FFFFFFF (valid Int32.MaxValue)
        // 16..19: UNSIGNED_INT accessor element = 0x80000000 (exceeds Int32.MaxValue)
        // 20..23: UNSIGNED_INT accessor element = 0xFFFFFFFF (exceeds Int32.MaxValue)
        byte[] bin = new byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(bin.AsSpan(0, 4), 0x80000000u);
        BinaryPrimitives.WriteUInt32LittleEndian(bin.AsSpan(4, 4), 0xFFFFFFFFu);
        BinaryPrimitives.WriteSingleLittleEndian(bin.AsSpan(8, 4), 1.0f);
        BinaryPrimitives.WriteUInt32LittleEndian(bin.AsSpan(12, 4), 0x7FFFFFFFu);
        BinaryPrimitives.WriteUInt32LittleEndian(bin.AsSpan(16, 4), 0x80000000u);
        BinaryPrimitives.WriteUInt32LittleEndian(bin.AsSpan(20, 4), 0xFFFFFFFFu);

        string json = """
        {
          "asset": { "version": "2.0" },
          "buffers": [ { "byteLength": 24 } ],
          "bufferViews": [
            { "buffer": 0, "byteOffset": 0, "byteLength": 4 },
            { "buffer": 0, "byteOffset": 4, "byteLength": 4 },
            { "buffer": 0, "byteOffset": 8, "byteLength": 4 },
            { "buffer": 0, "byteOffset": 12, "byteLength": 4 },
            { "buffer": 0, "byteOffset": 16, "byteLength": 4 },
            { "buffer": 0, "byteOffset": 20, "byteLength": 4 }
          ],
          "accessors": [
            {
              "componentType": 5126,
              "count": 4,
              "type": "SCALAR",
              "sparse": {
                "count": 1,
                "indices": { "bufferView": 0, "componentType": 5125 },
                "values": { "bufferView": 2 }
              }
            },
            {
              "componentType": 5125,
              "count": 4,
              "type": "SCALAR",
              "sparse": {
                "count": 1,
                "indices": { "bufferView": 1, "componentType": 5125 },
                "values": { "bufferView": 3 }
              }
            },
            { "bufferView": 3, "componentType": 5125, "count": 1, "type": "SCALAR" },
            { "bufferView": 4, "componentType": 5125, "count": 1, "type": "SCALAR" },
            { "bufferView": 5, "componentType": 5125, "count": 1, "type": "SCALAR" }
          ]
        }
        """;

        GltfDocument doc = GltfReader.Read(AssembleRawGlb(json, bin));

        // Sparse indices >= 0x80000000u must throw InvalidDataException (never raw OverflowException).
        Assert.Throws<InvalidDataException>(() => doc.ReadAccessorAsFloatArray(0));
        Assert.Throws<InvalidDataException>(() => doc.ReadAccessorAsIntArray(1));

        // Regular UNSIGNED_INT accessor: 0x7FFFFFFF succeeds, >= 0x80000000 throws InvalidDataException.
        Assert.Equal([int.MaxValue], doc.ReadAccessorAsIntArray(2));
        Assert.Throws<InvalidDataException>(() => doc.ReadAccessorAsIntArray(3));
        Assert.Throws<InvalidDataException>(() => doc.ReadAccessorAsIntArray(4));
    }

    [Fact]
    public void DataUriValidationEnforcesHeaderMediaTypeAndTrailingByteBounds()
    {
        byte[] payload4 = [0x11, 0x22, 0x33, 0x44];
        string b64_4 = Convert.ToBase64String(payload4);
        string b64_7 = Convert.ToBase64String([0x11, 0x22, 0x33, 0x44, 0x00, 0x00, 0x00]); // +3 pad bytes allowed
        string b64_8 = Convert.ToBase64String([0x11, 0x22, 0x33, 0x44, 0x00, 0x00, 0x00, 0x00]); // +4 trailing bytes rejected
        string b64_1024 = Convert.ToBase64String(new byte[1024]);
        string b64_2 = Convert.ToBase64String([0x11, 0x22]);

        // Permitted media types & <= 3 padding bytes succeed.
        string[] validUris =
        [
            $"data:application/octet-stream;base64,{b64_4}",
            $"data:application/gltf-buffer;base64,{b64_4}",
            $"data:;base64,{b64_4}",
            $"data:application/octet-stream;base64,{b64_7}",
        ];
        foreach (string okUri in validUris)
        {
            string json = $$"""{"asset":{"version":"2.0"},"buffers":[{"byteLength":4,"uri":"{{okUri}}"}]}""";
            GltfDocument doc = GltfReader.Read(Encoding.UTF8.GetBytes(json));
            Assert.Equal(payload4, doc.Buffers[0].Data);
        }

        // Malformed headers, disallowed media types, truncated payload, and >3 trailing bytes are rejected.
        string[] invalidUris =
        [
            $"data:text/plain;x=;base64foo,{b64_4}",
            $"data:text/plain;base64,{b64_4}",
            $"data:application/octet-stream;charset=utf-8;base64,{b64_4}",
            $"data:application/octet-stream,{b64_4}",
            $"data:application/octet-stream;base64,{b64_8}",
            $"data:application/octet-stream;base64,{b64_1024}",
            $"data:application/octet-stream;base64,{b64_2}",
        ];
        foreach (string badUri in invalidUris)
        {
            string json = $$"""{"asset":{"version":"2.0"},"buffers":[{"byteLength":4,"uri":"{{badUri}}"}]}""";
            Assert.Throws<InvalidDataException>(() => GltfReader.Read(Encoding.UTF8.GetBytes(json)));
        }
    }

    [Theory]
    [InlineData(GltfContainerFormat.Json)]
    [InlineData(GltfContainerFormat.Glb)]
    public void FailedFileExportKeepsPreviousBytesAndRemovesTemporaryOutput(GltfContainerFormat format)
    {
        DirectoryInfo directory = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(directory.FullName, "model");
            GltfDocument doc = GltfReader.Read(BuildIndependentRichGlb().Item1);
            var options = new GltfWriteOptions { Format = format };
            GltfWriter.WriteFile(path, doc, options);
            byte[] original = File.ReadAllBytes(path);
            Assert.True(original.Length > 8);
            Assert.Throws<InvalidDataException>(() => GltfWriter.WriteFile(path, doc,
                new GltfWriteOptions { Format = GltfContainerFormat.Json, EmbedBinaryAsDataUri = false }));
            Assert.Equal(original, File.ReadAllBytes(path));
            Assert.Equal(doc.Buffers[0].Data, GltfReader.Read(path).Buffers[0].Data);
            Assert.Throws<InvalidDataException>(() => GltfWriter.WriteFile(path, doc, options with { MaxOutputBytes = 8 }));
            Assert.Equal(original, File.ReadAllBytes(path));
            Assert.Equal(path, Assert.Single(Directory.GetFiles(directory.FullName)));
            GltfWriter.WriteFile(path, doc with { Asset = doc.Asset with { Generator = "replacement" } }, options);
            Assert.Equal("replacement", GltfReader.Read(path).Asset.Generator);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void StandaloneJsonRequiresAResolvableBufferEvenWhenEmbeddingIsDisabled()
    {
        GltfDocument doc = new()
        {
            Asset = new GltfAsset { Version = "2.0" },
            Buffers = [new GltfBuffer { ByteLength = 4, Data = [1, 2, 3, 4] }],
        };
        var external = new GltfWriteOptions { EmbedBinaryAsDataUri = false };
        GltfDocument loaded = GltfReader.Read(GltfWriter.ToGlbBytes(doc, external));
        Assert.Throws<InvalidDataException>(() => GltfWriter.ToJsonBytes(loaded, external));
        Assert.Throws<InvalidDataException>(() => GltfWriter.ToJsonBytes(
            doc with { Buffers = [new GltfBuffer { ByteLength = 4 }] }));
        var blank = doc with { Buffers = [doc.Buffers[0] with { Uri = " " }] };
        Assert.Throws<InvalidDataException>(() => GltfWriter.ToJsonBytes(blank, external));
        Assert.Throws<InvalidDataException>(() => GltfWriter.ToGlbBytes(blank));
        var linked = doc with { Buffers = [new GltfBuffer { ByteLength = 4, Uri = "buffer.bin" }] };
        Assert.Equal("buffer.bin", GltfReader.Read(GltfWriter.ToJsonBytes(linked, external)).Buffers[0].Uri);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, GltfReader.Read(GltfWriter.ToJsonBytes(loaded)).Buffers[0].Data);
    }

    [Fact]
    public void WriteGlbHandlesSecondaryMemoryBuffersExplicitlyWithoutSilentDataLoss()
    {
        byte[] buf0 = [1, 2, 3, 4, 5, 6, 7, 8];
        byte[] buf1 = [9, 10, 11, 12, 13, 14, 15, 16];

        GltfDocument multiBufferDoc = new()
        {
            Asset = new GltfAsset { Version = "2.0" },
            Buffers =
            [
                new GltfBuffer { ByteLength = buf0.Length, Data = buf0 },
                new GltfBuffer { ByteLength = buf1.Length, Data = buf1 },
            ],
            BufferViews =
            [
                new GltfBufferView { Buffer = 0, ByteLength = buf0.Length },
                new GltfBufferView { Buffer = 1, ByteLength = buf1.Length },
            ],
        };

        // 1. Default EmbedBinaryAsDataUri=true embeds buffers[1+] as data URI and preserves both buffers losslessly.
        byte[] glbBytes = GltfWriter.ToGlbBytes(multiBufferDoc);
        GltfDocument reloaded = GltfReader.Read(glbBytes);
        Assert.Equal(2, reloaded.Buffers.Count);
        Assert.Null(reloaded.Buffers[0].Uri);
        Assert.Equal(buf0, reloaded.Buffers[0].Data);
        Assert.StartsWith("data:application/octet-stream;base64,", reloaded.Buffers[1].Uri, StringComparison.Ordinal);
        Assert.Equal(buf1, reloaded.Buffers[1].Data);

        // 2. EmbedBinaryAsDataUri=false must fail explicitly instead of dropping buffers[1] data silently.
        Assert.Throws<InvalidDataException>(() =>
            GltfWriter.ToGlbBytes(multiBufferDoc, new GltfWriteOptions { EmbedBinaryAsDataUri = false }));

        // 3. Secondary buffer with neither URI nor Data must also fail explicitly.
        GltfDocument missingSecondaryData = multiBufferDoc with
        {
            Buffers =
            [
                multiBufferDoc.Buffers[0],
                new GltfBuffer { ByteLength = 8, Uri = null, Data = null },
            ],
        };
        Assert.Throws<InvalidDataException>(() => GltfWriter.ToGlbBytes(missingSecondaryData));
    }

    [Fact]
    public void BufferViewBackedAccessorAmplificationAndUnloadedBufferPreAllocationAreRejected()
    {
        // 1. ~195 B JSON with bufferView-backed 256 MiB UNSIGNED_BYTE SCALAR (1.0 GiB expanded) rejected at Read under default options.
        string amplificationJson = """{"asset":{"version":"2.0"},"buffers":[{"byteLength":268435456}],"bufferViews":[{"buffer":0,"byteLength":268435456}],"accessors":[{"bufferView":0,"componentType":5121,"count":268435456,"type":"SCALAR"}]}""";
        Assert.Throws<InvalidDataException>(() => GltfReader.Read(Encoding.UTF8.GetBytes(amplificationJson)));

        // 2. Programmatically constructed bufferView-backed accessor with unloaded buffer.Data must fail BEFORE allocating large arrays.
        GltfDocument unloadedDoc = new()
        {
            Asset = new GltfAsset { Version = "2.0" },
            Buffers = [new GltfBuffer { ByteLength = 16 * 1024 * 1024, Data = null }],
            BufferViews = [new GltfBufferView { Buffer = 0, ByteLength = 16 * 1024 * 1024 }],
            Accessors = [new GltfAccessor { BufferView = 0, ComponentType = GltfComponentType.UnsignedByte, Count = 16 * 1024 * 1024, Type = GltfConstants.AccessorTypeScalar }],
        };
        long beforeFloatAlloc = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<InvalidDataException>(() => unloadedDoc.ReadAccessorAsFloatArray(0));
        long floatDelta = GC.GetAllocatedBytesForCurrentThread() - beforeFloatAlloc;
        Assert.True(floatDelta < 1024 * 1024, $"Expected pre-allocation guard before 64 MiB float[], allocated {floatDelta} bytes.");

        long beforeIntAlloc = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<InvalidDataException>(() => unloadedDoc.ReadAccessorAsIntArray(0));
        long intDelta = GC.GetAllocatedBytesForCurrentThread() - beforeIntAlloc;
        Assert.True(intDelta < 1024 * 1024, $"Expected pre-allocation guard before 64 MiB int[], allocated {intDelta} bytes.");

        // 3. Programmatically constructed bufferView-backed accessor exceeding EffectiveMaxLogicalAccessorBytes fails directly on ReadAccessor.
        GltfDocument oversizedBackedDoc = new()
        {
            Asset = new GltfAsset { Version = "2.0" },
            Buffers = [new GltfBuffer { ByteLength = 268435456, Data = null }],
            BufferViews = [new GltfBufferView { Buffer = 0, ByteLength = 268435456 }],
            Accessors = [new GltfAccessor { BufferView = 0, ComponentType = GltfComponentType.UnsignedByte, Count = 268435456, Type = GltfConstants.AccessorTypeScalar }],
        };
        Assert.Throws<InvalidDataException>(() => oversizedBackedDoc.ReadAccessorAsFloatArray(0));
        Assert.Throws<InvalidDataException>(() => oversizedBackedDoc.ReadAccessorAsIntArray(0));

        // 4. Small loaded buffer referenced by overlapping bufferView-backed accessors exceeding single and cumulative logical budgets.
        byte[] smallBin = new byte[256];
        string singleOverBudgetJson = """
        {
          "asset": { "version": "2.0" },
          "buffers": [ { "byteLength": 256 } ],
          "bufferViews": [ { "buffer": 0, "byteLength": 256 } ],
          "accessors": [ { "bufferView": 0, "componentType": 5121, "count": 256, "type": "SCALAR" } ]
        }
        """;
        Assert.Throws<InvalidDataException>(() => GltfReader.Read(
            AssembleRawGlb(singleOverBudgetJson, smallBin),
            new GltfReadOptions { MaxLogicalAccessorBytes = 512, MaxTotalLogicalAccessorBytes = 4096 }));

        string overlappingCumulativeJson = """
        {
          "asset": { "version": "2.0" },
          "buffers": [ { "byteLength": 256 } ],
          "bufferViews": [ { "buffer": 0, "byteLength": 256 } ],
          "accessors": [
            { "bufferView": 0, "componentType": 5121, "count": 256, "type": "SCALAR" },
            { "bufferView": 0, "componentType": 5121, "count": 256, "type": "SCALAR" },
            { "bufferView": 0, "componentType": 5121, "count": 256, "type": "SCALAR" }
          ]
        }
        """;
        Assert.Throws<InvalidDataException>(() => GltfReader.Read(
            AssembleRawGlb(overlappingCumulativeJson, smallBin),
            new GltfReadOptions { MaxLogicalAccessorBytes = 1024, MaxTotalLogicalAccessorBytes = 2048 }));

        // Within cumulative budget (3 * 1024 = 3072 <= 3072) succeeds.
        GltfDocument allowed = GltfReader.Read(
            AssembleRawGlb(overlappingCumulativeJson, smallBin),
            new GltfReadOptions { MaxLogicalAccessorBytes = 1024, MaxTotalLogicalAccessorBytes = 3072 });
        Assert.Equal(3, allowed.Accessors.Count);
    }

    [Fact]
    public void CameraValidationRejectsNonFiniteOverflowAndMalformedCameras()
    {
        // Valid perspective and orthographic cameras roundtrip cleanly.
        string validCamJson = """
        {
          "asset": { "version": "2.0" },
          "cameras": [
            { "name": "Persp", "type": "perspective", "perspective": { "aspectRatio": 1.777, "yfov": 0.785, "znear": 0.1, "zfar": 100.0 } },
            { "name": "Ortho", "type": "orthographic", "orthographic": { "xmag": 1.0, "ymag": 1.0, "znear": 0.0, "zfar": 50.0 } }
          ]
        }
        """;
        GltfDocument validDoc = GltfReader.Read(Encoding.UTF8.GetBytes(validCamJson));
        Assert.Equal(2, validDoc.Cameras.Count);
        GltfDocument reloaded = GltfReader.Read(GltfWriter.ToGlbBytes(validDoc));
        Assert.Equal(2, reloaded.Cameras.Count);

        // JSON double-to-float overflow in camera parameter is rejected.
        string overflowPerspJson = """
        {
          "asset": { "version": "2.0" },
          "cameras": [
            { "type": "perspective", "perspective": { "yfov": 1e39, "znear": 0.1 } }
          ]
        }
        """;
        Assert.Throws<InvalidDataException>(() => GltfReader.Read(Encoding.UTF8.GetBytes(overflowPerspJson)));

        string overflowOrthoJson = """
        {
          "asset": { "version": "2.0" },
          "cameras": [
            { "type": "orthographic", "orthographic": { "xmag": 1.0, "ymag": -1e308, "znear": 0.0, "zfar": 10.0 } }
          ]
        }
        """;
        Assert.Throws<InvalidDataException>(() => GltfReader.Read(Encoding.UTF8.GetBytes(overflowOrthoJson)));

        // Programmatic NaN / Infinity / invalid bounds / dual camera objects are rejected.
        GltfDocument nanPerspDoc = new()
        {
            Asset = new GltfAsset { Version = "2.0" },
            Cameras =
            [
                new GltfCamera
                {
                    Type = "perspective",
                    Perspective = new JsonObject { ["yfov"] = float.NaN, ["znear"] = 0.1f },
                },
            ],
        };
        Assert.Throws<InvalidDataException>(() => nanPerspDoc.Validate());
        Assert.Throws<InvalidDataException>(() => GltfWriter.ToGlbBytes(nanPerspDoc));

        GltfDocument infOrthoDoc = new()
        {
            Asset = new GltfAsset { Version = "2.0" },
            Cameras =
            [
                new GltfCamera
                {
                    Type = "orthographic",
                    Orthographic = new JsonObject { ["xmag"] = 1.0f, ["ymag"] = 1.0f, ["znear"] = 0.0f, ["zfar"] = float.PositiveInfinity },
                },
            ],
        };
        Assert.Throws<InvalidDataException>(() => infOrthoDoc.Validate());

        GltfDocument dualCameraDoc = new()
        {
            Asset = new GltfAsset { Version = "2.0" },
            Cameras =
            [
                new GltfCamera
                {
                    Type = "perspective",
                    Perspective = new JsonObject { ["yfov"] = 0.7f, ["znear"] = 0.1f },
                    Orthographic = new JsonObject { ["xmag"] = 1.0f, ["ymag"] = 1.0f, ["znear"] = 0.0f, ["zfar"] = 10.0f },
                },
            ],
        };
        Assert.Throws<InvalidDataException>(() => dualCameraDoc.Validate());

        GltfDocument badZRangeDoc = new()
        {
            Asset = new GltfAsset { Version = "2.0" },
            Cameras =
            [
                new GltfCamera
                {
                    Type = "orthographic",
                    Orthographic = new JsonObject { ["xmag"] = 1.0f, ["ymag"] = 1.0f, ["znear"] = 5.0f, ["zfar"] = 5.0f },
                },
            ],
        };
        Assert.Throws<InvalidDataException>(() => badZRangeDoc.Validate());
    }

    [Fact]
    public void VrmRejectsSinglePrecisionOverflowAndAcceptsDirectConstructedJsonValuePrimitives()
    {
        // 1. VRM 0.x double-to-float overflow in weight / radius / _OutlineWidthMode / _ShadeColor rejected.
        string vrm0OverflowWeight = """
        {
          "asset": { "version": "2.0" },
          "buffers": [ { "byteLength": 12 } ],
          "bufferViews": [ { "buffer": 0, "byteLength": 12 } ],
          "accessors": [ { "bufferView": 0, "componentType": 5126, "count": 1, "type": "VEC3" } ],
          "meshes": [ { "primitives": [ { "attributes": { "POSITION": 0 }, "targets": [ { "POSITION": 0 } ] } ] } ],
          "extensions": {
            "VRM": {
              "specVersion": "0.0",
              "blendShapeMaster": {
                "blendShapeGroups": [ { "name": "Over", "binds": [ { "mesh": 0, "index": 0, "weight": 1e39 } ] } ]
              }
            }
          }
        }
        """;
        GltfDocument doc0 = GltfReader.Read(AssembleRawGlb(vrm0OverflowWeight, new byte[12]));
        Assert.Throws<InvalidDataException>(() => VrmMetadataReader.Read(doc0));

        string vrm0OverflowOutline = """
        {
          "asset": { "version": "2.0" },
          "materials": [ { "name": "M0" } ],
          "extensions": {
            "VRM": {
              "specVersion": "0.0",
              "materialProperties": [
                { "name": "M0", "shader": "VRM/MToon", "floatProperties": { "_OutlineWidthMode": 1e39 } }
              ]
            }
          }
        }
        """;
        Assert.Throws<InvalidDataException>(() => VrmMetadataReader.Read(GltfReader.Read(Encoding.UTF8.GetBytes(vrm0OverflowOutline))));

        // Large finite float for _OutlineWidthMode (beyond Int32.MaxValue) does not throw OverflowException.
        string vrm0LargeFiniteOutline = """
        {
          "asset": { "version": "2.0" },
          "materials": [ { "name": "M0" } ],
          "extensions": {
            "VRM": {
              "specVersion": "0.0",
              "materialProperties": [
                { "name": "M0", "shader": "VRM/MToon", "floatProperties": { "_OutlineWidthMode": 1e20 } }
              ]
            }
          }
        }
        """;
        VrmDocumentMetadata parsedLargeFinite = VrmMetadataReader.Read(GltfReader.Read(Encoding.UTF8.GetBytes(vrm0LargeFiniteOutline)));
        Assert.Single(parsedLargeFinite.MtoonMaterials);
        Assert.NotNull(parsedLargeFinite.MtoonMaterials[0].OutlineWidthMode);

        // 2. VRM 1.0 double-to-float overflow in radius / shadeColorFactor rejected.
        string vrm1OverflowRadius = """
        {
          "asset": { "version": "2.0" },
          "nodes": [ { "name": "hips" } ],
          "extensions": {
            "VRMC_vrm": {
              "specVersion": "1.0",
              "meta": { "name": "Over", "authors": ["A"], "licenseUrl": "https://vrm.dev/licenses/1.0/" },
              "humanoid": { "humanBones": { "hips": { "node": 0 } } }
            },
            "VRMC_springBone": {
              "specVersion": "1.0",
              "colliders": [ { "node": 0, "shape": { "sphere": { "radius": -1e308 } } } ]
            }
          }
        }
        """;
        Assert.Throws<InvalidDataException>(() => VrmMetadataReader.Read(GltfReader.Read(Encoding.UTF8.GetBytes(vrm1OverflowRadius))));

        // 3. Direct-constructed GltfDocument with JsonValuePrimitive<float/int/long/decimal/byte/short/uint> succeeds cleanly.
        GltfDocument directDoc = new()
        {
            Asset = new GltfAsset { Version = "2.0" },
            Nodes = [new GltfNode { Name = "hips", Mesh = 0 }],
            Meshes =
            [
                new GltfMesh
                {
                    Primitives =
                    [
                        new GltfMeshPrimitive
                        {
                            Attributes = new Dictionary<string, int> { ["POSITION"] = 0 },
                            Targets = [new Dictionary<string, int> { ["POSITION"] = 0 }],
                        },
                    ],
                },
            ],
            Materials =
            [
                new GltfMaterial
                {
                    Name = "M0",
                    Extensions = new Dictionary<string, JsonNode?>
                    {
                        [VrmExtensionNames.Vrm1MaterialsMtoon] = new JsonObject
                        {
                            ["specVersion"] = "1.0",
                            ["shadeColorFactor"] = new JsonArray(JsonValue.Create(0.5f), JsonValue.Create(1), JsonValue.Create(0.25m)),
                            ["shadingShiftFactor"] = JsonValue.Create(-0.2f),
                            ["shadingToonyFactor"] = JsonValue.Create(1L),
                        },
                    },
                },
            ],
            Extensions = new Dictionary<string, JsonNode?>
            {
                [VrmExtensionNames.Vrm1] = new JsonObject
                {
                    ["specVersion"] = "1.0",
                    ["meta"] = new JsonObject
                    {
                        ["name"] = "DirectModel",
                        ["authors"] = new JsonArray("AuthorDirect"),
                        ["licenseUrl"] = "https://vrm.dev/licenses/1.0/",
                    },
                    ["humanoid"] = new JsonObject
                    {
                        ["humanBones"] = new JsonObject
                        {
                            ["hips"] = new JsonObject { ["node"] = JsonValue.Create((byte)0) },
                        },
                    },
                    ["expressions"] = new JsonObject
                    {
                        ["preset"] = new JsonObject
                        {
                            ["happy"] = new JsonObject
                            {
                                ["morphTargetBinds"] = new JsonArray(
                                    new JsonObject
                                    {
                                        ["node"] = JsonValue.Create((short)0),
                                        ["index"] = JsonValue.Create(0u),
                                        ["weight"] = JsonValue.Create(0.5f),
                                    }),
                            },
                        },
                    },
                },
                [VrmExtensionNames.Vrm1SpringBone] = new JsonObject
                {
                    ["specVersion"] = "1.0",
                    ["springs"] = new JsonArray(
                        new JsonObject
                        {
                            ["joints"] = new JsonArray(
                                new JsonObject
                                {
                                    ["node"] = JsonValue.Create(0),
                                    ["stiffness"] = JsonValue.Create(1),
                                    ["dragForce"] = JsonValue.Create(0.5m),
                                    ["gravityPower"] = JsonValue.Create(0L),
                                    ["hitRadius"] = JsonValue.Create(0.05f),
                                }),
                        }),
                },
            },
        };
        VrmDocumentMetadata directMeta = VrmMetadataReader.Read(directDoc);
        Assert.Equal(0.5f, directMeta.Expressions[0].MorphTargetBinds[0].NormalizedWeight, 5);
        Assert.Equal(1f, directMeta.SpringBone!.Springs[0].Joints[0].Stiffness, 5);
        Assert.Equal(0.5f, directMeta.SpringBone.Springs[0].Joints[0].DragForce, 5);
        Assert.Equal([0.5f, 1f, 0.25f], directMeta.MtoonMaterials[0].ShadeColorFactor);

        // 4. Direct-constructed NaN / Infinity float primitive is rejected.
        GltfDocument directNan = directDoc with
        {
            Extensions = new Dictionary<string, JsonNode?>
            {
                [VrmExtensionNames.Vrm1] = directDoc.Extensions[VrmExtensionNames.Vrm1]!.DeepClone(),
                [VrmExtensionNames.Vrm1SpringBone] = new JsonObject
                {
                    ["specVersion"] = "1.0",
                    ["springs"] = new JsonArray(
                        new JsonObject
                        {
                            ["joints"] = new JsonArray(
                                new JsonObject
                                {
                                    ["node"] = 0,
                                    ["stiffness"] = JsonValue.Create(float.PositiveInfinity),
                                }),
                        }),
                },
            },
        };
        Assert.Throws<InvalidDataException>(() => VrmMetadataReader.Read(directNan));
    }

    [Fact]
    public void VrmMorphTargetBindsValidateMeshPresenceAndTargetUpperBounds()
    {
        byte[] bin = new byte[12];

        // 1. VRM 0.x morph target index out of upper bound (mesh has 1 target; index=1 and 99999 must fail).
        string vrm0OutOfBounds = """
        {
          "asset": { "version": "2.0" },
          "buffers": [ { "byteLength": 12 } ],
          "bufferViews": [ { "buffer": 0, "byteLength": 12 } ],
          "accessors": [ { "bufferView": 0, "componentType": 5126, "count": 1, "type": "VEC3" } ],
          "meshes": [ { "primitives": [ { "attributes": { "POSITION": 0 }, "targets": [ { "POSITION": 0 } ] } ] } ],
          "extensions": {
            "VRM": {
              "specVersion": "0.0",
              "blendShapeMaster": {
                "blendShapeGroups": [ { "name": "Bad", "binds": [ { "mesh": 0, "index": 1, "weight": 50 } ] } ]
              }
            }
          }
        }
        """;
        Assert.Throws<InvalidDataException>(() => VrmMetadataReader.Read(GltfReader.Read(AssembleRawGlb(vrm0OutOfBounds, bin))));

        // 2. VRM 1.0 morphTargetBinds referencing node with Mesh == null must fail.
        string vrm1NodeNoMesh = """
        {
          "asset": { "version": "2.0" },
          "nodes": [ { "name": "emptyNode" } ],
          "extensions": {
            "VRMC_vrm": {
              "specVersion": "1.0",
              "meta": { "name": "NoMesh", "authors": ["A"], "licenseUrl": "https://vrm.dev/licenses/1.0/" },
              "humanoid": { "humanBones": { "hips": { "node": 0 } } },
              "expressions": {
                "preset": {
                  "happy": { "morphTargetBinds": [ { "node": 0, "index": 0, "weight": 1.0 } ] }
                }
              }
            }
          }
        }
        """;
        Assert.Throws<InvalidDataException>(() => VrmMetadataReader.Read(GltfReader.Read(Encoding.UTF8.GetBytes(vrm1NodeNoMesh))));

        // 3. VRM 1.0 morphTargetBinds referencing mesh with 1 target using index=99999 must fail.
        string vrm1TargetOob = """
        {
          "asset": { "version": "2.0" },
          "buffers": [ { "byteLength": 12 } ],
          "bufferViews": [ { "buffer": 0, "byteLength": 12 } ],
          "accessors": [ { "bufferView": 0, "componentType": 5126, "count": 1, "type": "VEC3" } ],
          "nodes": [ { "name": "meshNode", "mesh": 0 } ],
          "meshes": [ { "primitives": [ { "attributes": { "POSITION": 0 }, "targets": [ { "POSITION": 0 } ] } ] } ],
          "extensions": {
            "VRMC_vrm": {
              "specVersion": "1.0",
              "meta": { "name": "TargetOob", "authors": ["A"], "licenseUrl": "https://vrm.dev/licenses/1.0/" },
              "humanoid": { "humanBones": { "hips": { "node": 0 } } },
              "expressions": {
                "preset": {
                  "happy": { "morphTargetBinds": [ { "node": 0, "index": 99999, "weight": 1.0 } ] }
                }
              }
            }
          }
        }
        """;
        Assert.Throws<InvalidDataException>(() => VrmMetadataReader.Read(GltfReader.Read(AssembleRawGlb(vrm1TargetOob, bin))));

        // 4. Programmatically constructed VRM 1.0 document where Node.Mesh is out-of-range must fail.
        GltfDocument danglingMeshDoc = new()
        {
            Asset = new GltfAsset { Version = "2.0" },
            Nodes = [new GltfNode { Name = "dangling", Mesh = 5 }],
            Extensions = new Dictionary<string, JsonNode?>
            {
                [VrmExtensionNames.Vrm1] = new JsonObject
                {
                    ["specVersion"] = "1.0",
                    ["meta"] = new JsonObject
                    {
                        ["name"] = "Dangling",
                        ["authors"] = new JsonArray("A"),
                        ["licenseUrl"] = "https://vrm.dev/licenses/1.0/",
                    },
                    ["humanoid"] = new JsonObject { ["humanBones"] = new JsonObject { ["hips"] = new JsonObject { ["node"] = 0 } } },
                    ["expressions"] = new JsonObject
                    {
                        ["preset"] = new JsonObject
                        {
                            ["happy"] = new JsonObject
                            {
                                ["morphTargetBinds"] = new JsonArray(new JsonObject { ["node"] = 0, ["index"] = 0, ["weight"] = 1.0 }),
                            },
                        },
                    },
                },
            },
        };
        Assert.Throws<InvalidDataException>(() => VrmMetadataReader.Read(danglingMeshDoc));
    }

    [Fact]
    public void VrmFirstPersonMeshAnnotationsAndLookAtCurvesValidateTypesAndIndices()
    {
        // 1. VRM 0.x malformed meshAnnotations (string, null element, out-of-range mesh, non-string flag) and malformed lookAt curve.
        string[] badVrm0Payloads =
        [
            """{"asset":{"version":"2.0"},"extensions":{"VRM":{"specVersion":"0.0","firstPerson":{"meshAnnotations":"invalid"}}}}""",
            """{"asset":{"version":"2.0"},"extensions":{"VRM":{"specVersion":"0.0","firstPerson":{"meshAnnotations":[null]}}}}""",
            """{"asset":{"version":"2.0"},"extensions":{"VRM":{"specVersion":"0.0","firstPerson":{"meshAnnotations":[{"mesh":5,"firstPersonFlag":"Auto"}]}}}}""",
            """{"asset":{"version":"2.0"},"extensions":{"VRM":{"specVersion":"0.0","firstPerson":{"lookAtHorizontalInner":123}}}}""",
            """{"asset":{"version":"2.0"},"extensions":{"VRM":{"specVersion":"0.0","firstPerson":{"lookAtHorizontalInner":{},"lookAtHorizontalOuter":"bad"}}}}""",
        ];
        foreach (string json in badVrm0Payloads)
            Assert.Throws<InvalidDataException>(() => VrmMetadataReader.Read(GltfReader.Read(Encoding.UTF8.GetBytes(json))));

        // VRM 0.x null lookAt curves do NOT trigger HasRangeMapCurves = true.
        string vrm0NullCurves = """{"asset":{"version":"2.0"},"extensions":{"VRM":{"specVersion":"0.0","firstPerson":{"lookAtTypeName":"Bone","lookAtHorizontalInner":null}}}}""";
        VrmDocumentMetadata vrm0Meta = VrmMetadataReader.Read(GltfReader.Read(Encoding.UTF8.GetBytes(vrm0NullCurves)));
        Assert.NotNull(vrm0Meta.LookAt);
        Assert.False(vrm0Meta.LookAt.HasRangeMapCurves);

        // 2. VRM 1.0 malformed meshAnnotations and lookAt rangeMap*.
        string[] badVrm1Payloads =
        [
            """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["B"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}},"firstPerson":{"meshAnnotations":"invalid"}}}}""",
            """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["B"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}},"firstPerson":{"meshAnnotations":[null,{"node":-5,"type":"both"}]}}}}""",
            """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["B"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}},"firstPerson":{"meshAnnotations":[{"node":0,"type":""}]}}}}""",
            """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["B"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}},"lookAt":{"rangeMapHorizontalInner":123}}}}""",
            """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["B"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}},"lookAt":{"rangeMapHorizontalInner":{},"rangeMapVerticalUp":456}}}}""",
        ];
        foreach (string json in badVrm1Payloads)
            Assert.Throws<InvalidDataException>(() => VrmMetadataReader.Read(GltfReader.Read(Encoding.UTF8.GetBytes(json))));

        // VRM 1.0 null rangeMap does NOT trigger HasRangeMapCurves = true.
        string vrm1NullCurves = """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["B"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}},"lookAt":{"type":"bone","rangeMapHorizontalInner":null}}}}""";
        VrmDocumentMetadata vrm1Meta = VrmMetadataReader.Read(GltfReader.Read(Encoding.UTF8.GetBytes(vrm1NullCurves)));
        Assert.NotNull(vrm1Meta.LookAt);
        Assert.False(vrm1Meta.LookAt.HasRangeMapCurves);
    }

    [Fact]
    public void VrmFixedVectorDimensionsSpringBoneBoundsAndShapeMutualExclusionAreEnforced()
    {
        // Fixed vector/color/UV dimension violations & physics negative/range violations & dual shape.
        string[] badVrm1Cases =
        [
            // offsetFromHeadBone wrong length (2 != 3)
            """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["B"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}},"lookAt":{"offsetFromHeadBone":[0,1]}}}}""",
            // materialColorBinds.targetValue missing
            """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"materials":[{"name":"M"}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["B"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}},"expressions":{"preset":{"happy":{"materialColorBinds":[{"material":0,"type":"color"}]}}}}}}""",
            // materialColorBinds.targetValue wrong length (3 != 4)
            """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"materials":[{"name":"M"}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["B"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}},"expressions":{"preset":{"happy":{"materialColorBinds":[{"material":0,"type":"color","targetValue":[1,1,1]}]}}}}}}""",
            // textureTransformBinds.scale wrong length (1 != 2)
            """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"materials":[{"name":"M"}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["B"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}},"expressions":{"preset":{"happy":{"textureTransformBinds":[{"material":0,"scale":[1]}]}}}}}}""",
            // MToon shadeColorFactor wrong length (4 != 3)
            """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"materials":[{"name":"M","extensions":{"VRMC_materials_mtoon":{"specVersion":"1.0","shadeColorFactor":[1,1,1,1]}}}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["B"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}}}}}""",
            // SpringBone collider dual shape (sphere + capsule object)
            """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["B"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}}},"VRMC_springBone":{"specVersion":"1.0","colliders":[{"node":0,"shape":{"sphere":{"radius":0.1},"capsule":{"radius":0.1}}}]}}}""",
            // SpringBone collider dual shape with malformed capsule (sphere + capsule: 123)
            """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["B"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}}},"VRMC_springBone":{"specVersion":"1.0","colliders":[{"node":0,"shape":{"sphere":{"offset":[0,0,0],"radius":0.1},"capsule":123}}]}}}""",
            // SpringBone sphere offset wrong length ([])
            """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["B"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}}},"VRMC_springBone":{"specVersion":"1.0","colliders":[{"node":0,"shape":{"sphere":{"offset":[],"radius":0.1}}}]}}}""",
            // SpringBone negative radius
            """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["B"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}}},"VRMC_springBone":{"specVersion":"1.0","colliders":[{"node":0,"shape":{"sphere":{"radius":-1.0}}}]}}}""",
            // SpringBone joint negative hitRadius / stiffness / gravityPower / out-of-range dragForce / bad gravityDir
            """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["B"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}}},"VRMC_springBone":{"specVersion":"1.0","springs":[{"joints":[{"node":0,"hitRadius":-0.5}]}]}}}""",
            """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["B"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}}},"VRMC_springBone":{"specVersion":"1.0","springs":[{"joints":[{"node":0,"stiffness":-1.0}]}]}}}""",
            """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["B"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}}},"VRMC_springBone":{"specVersion":"1.0","springs":[{"joints":[{"node":0,"gravityPower":-2.0}]}]}}}""",
            """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["B"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}}},"VRMC_springBone":{"specVersion":"1.0","springs":[{"joints":[{"node":0,"dragForce":1.5}]}]}}}""",
            """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["B"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}}},"VRMC_springBone":{"specVersion":"1.0","springs":[{"joints":[{"node":0,"gravityDir":[1]}]}]}}}""",
        ];
        foreach (string json in badVrm1Cases)
            Assert.Throws<InvalidDataException>(() => VrmMetadataReader.Read(GltfReader.Read(Encoding.UTF8.GetBytes(json))));

        // VRM 0.x vectorProperties wrong length & negative SpringBone physics bounds.
        string[] badVrm0Cases =
        [
            """{"asset":{"version":"2.0"},"materials":[{"name":"M"}],"extensions":{"VRM":{"specVersion":"0.0","materialProperties":[{"name":"M","shader":"VRM/MToon","vectorProperties":{"_ShadeColor":[1,1]}}]}}}""",
            """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"extensions":{"VRM":{"specVersion":"0.0","secondaryAnimation":{"colliderGroups":[{"node":0,"colliders":[{"radius":-0.1}]}]}}}}""",
            """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"extensions":{"VRM":{"specVersion":"0.0","secondaryAnimation":{"boneGroups":[{"stiffiness":-0.5,"bones":[0]}]}}}}""",
            """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"extensions":{"VRM":{"specVersion":"0.0","secondaryAnimation":{"boneGroups":[{"dragForce":2.0,"bones":[0]}]}}}}""",
            """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"extensions":{"VRM":{"specVersion":"0.0","secondaryAnimation":{"boneGroups":[{"hitRadius":-0.01,"bones":[0]}]}}}}""",
        ];
        foreach (string json in badVrm0Cases)
            Assert.Throws<InvalidDataException>(() => VrmMetadataReader.Read(GltfReader.Read(Encoding.UTF8.GetBytes(json))));
    }

    [Fact]
    public void Vrm1NodeConstraintIsParsedValidatedAndEvaluatedAsLostOutsideVrm1()
    {
        // 1. Valid roll / aim / rotation constraints parsed cleanly and excluded from UnknownExtensions.
        string validConstraintJson = """
        {
          "asset": { "version": "2.0" },
          "nodes": [
            { "name": "hips" },
            {
              "name": "twist",
              "extensions": {
                "VRMC_node_constraint": {
                  "specVersion": "1.0",
                  "constraint": { "roll": { "source": 0, "rollAxis": "Y", "weight": 0.5 } }
                }
              }
            },
            {
              "name": "aimNode",
              "extensions": {
                "VRMC_node_constraint": {
                  "specVersion": "1.0",
                  "constraint": { "aim": { "source": 0, "aimAxis": "PositiveZ", "weight": 0.75 } }
                }
              }
            },
            {
              "name": "rotNode",
              "extensions": {
                "VRMC_node_constraint": {
                  "specVersion": "1.0",
                  "constraint": { "rotation": { "source": 1 } }
                }
              }
            }
          ],
          "extensions": {
            "VRMC_vrm": {
              "specVersion": "1.0",
              "meta": { "name": "Constrained", "authors": ["A"], "licenseUrl": "https://vrm.dev/licenses/1.0/" },
              "humanoid": { "humanBones": { "hips": { "node": 0 } } }
            }
          }
        }
        """;
        GltfDocument validDoc = GltfReader.Read(Encoding.UTF8.GetBytes(validConstraintJson));
        VrmDocumentMetadata meta = VrmMetadataReader.Read(validDoc);

        Assert.DoesNotContain(VrmExtensionNames.Vrm1NodeConstraint, meta.UnknownExtensions);
        Assert.Equal(3, meta.NodeConstraints.Count);
        Assert.Equal("roll", meta.NodeConstraints[0].ConstraintType);
        Assert.Equal("Y", meta.NodeConstraints[0].Axis);
        Assert.Equal(0.5f, meta.NodeConstraints[0].Weight, 5);
        Assert.Equal("aim", meta.NodeConstraints[1].ConstraintType);
        Assert.Equal("PositiveZ", meta.NodeConstraints[1].Axis);
        Assert.Equal("rotation", meta.NodeConstraints[2].ConstraintType);
        Assert.Equal(1.0f, meta.NodeConstraints[2].Weight, 5);

        // Pre-write loss evaluation: Preserved only for Vrm1; Lost for Vrm0, GltfStandard, and Pmx.
        VrmPreWriteLossReport vrm1Report = VrmMetadataReader.EvaluatePreWriteLoss(validDoc, meta, VrmConversionTarget.Vrm1);
        Assert.Contains(vrm1Report.Items, i => i.Code == "VRM_NODE_CONSTRAINT" && i.Severity == VrmConversionLossSeverity.Preserved && i.AffectedCount == 3);

        VrmPreWriteLossReport vrm0Report = VrmMetadataReader.EvaluatePreWriteLoss(validDoc, meta, VrmConversionTarget.Vrm0);
        Assert.Contains(vrm0Report.Items, i => i.Code == "VRM_NODE_CONSTRAINT" && i.Severity == VrmConversionLossSeverity.Lost && i.AffectedCount == 3);

        VrmPreWriteLossReport gltfReport = VrmMetadataReader.EvaluatePreWriteLoss(validDoc, meta, VrmConversionTarget.GltfStandard);
        Assert.Contains(gltfReport.Items, i => i.Code == "VRM_NODE_CONSTRAINT" && i.Severity == VrmConversionLossSeverity.Lost && i.AffectedCount == 3);

        VrmPreWriteLossReport pmxReport = VrmMetadataReader.EvaluatePreWriteLoss(validDoc, meta, VrmConversionTarget.Pmx);
        Assert.Contains(pmxReport.Items, i => i.Code == "VRM_NODE_CONSTRAINT" && i.Severity == VrmConversionLossSeverity.Lost && i.AffectedCount == 3);

        // 2. Malformed VRMC_node_constraint payloads rejected strictly.
        string[] badConstraintPayloads =
        [
            """{"asset":{"version":"2.0"},"nodes":[{"name":"a","extensions":{"VRMC_node_constraint":"malformed"}}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["B"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}}}}}""",
            """{"asset":{"version":"2.0"},"nodes":[{"name":"a"},{"name":"b","extensions":{"VRMC_node_constraint":{"specVersion":"0.0","constraint":{"rotation":{"source":0}}}}}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["B"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}}}}}""",
            """{"asset":{"version":"2.0"},"nodes":[{"name":"a","extensions":{"VRMC_node_constraint":{"specVersion":"1.0","constraint":{"rotation":{"source":999}}}}}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["B"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}}}}}""",
            """{"asset":{"version":"2.0"},"nodes":[{"name":"a","extensions":{"VRMC_node_constraint":{"specVersion":"1.0","constraint":{"rotation":{"source":0}}}}}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["B"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}}}}}""",
            """{"asset":{"version":"2.0"},"nodes":[{"name":"a"},{"name":"b","extensions":{"VRMC_node_constraint":{"specVersion":"1.0","constraint":{"roll":{"source":0,"rollAxis":"Y"},"rotation":{"source":0}}}}}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["B"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}}}}}""",
            """{"asset":{"version":"2.0"},"nodes":[{"name":"a"},{"name":"b","extensions":{"VRMC_node_constraint":{"specVersion":"1.0","constraint":{"roll":{"source":0,"rollAxis":"W"}}}}}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["B"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}}}}}""",
            """{"asset":{"version":"2.0"},"nodes":[{"name":"a"},{"name":"b","extensions":{"VRMC_node_constraint":{"specVersion":"1.0","constraint":{"aim":{"source":0,"aimAxis":"Up"}}}}}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["B"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}}}}}""",
            """{"asset":{"version":"2.0"},"nodes":[{"name":"a"},{"name":"b","extensions":{"VRMC_node_constraint":{"specVersion":"1.0","constraint":{"rotation":{"source":0,"weight":1.5}}}}}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["B"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}}}}}""",
        ];
        foreach (string json in badConstraintPayloads)
            Assert.Throws<InvalidDataException>(() => VrmMetadataReader.Read(GltfReader.Read(Encoding.UTF8.GetBytes(json))));
    }

    [Fact]
    public void VrmP1MetaUrlsRequiredAuthorsMaterialMappingNegativeTexturesAndCrossVersionExtensions()
    {
        // P1-1a: VRM 0.x empty otherLicenseUrl does NOT hide otherPermissionUrl; malformed otherPermissionUrl is not skipped.
        string vrm0PermUrl = """
        {
          "asset": { "version": "2.0" },
          "extensions": {
            "VRM": {
              "specVersion": "0.0",
              "meta": {
                "otherLicenseUrl": "",
                "otherPermissionUrl": "https://example.invalid/perm"
              }
            }
          }
        }
        """;
        VrmDocumentMetadata permMeta = VrmMetadataReader.Read(GltfReader.Read(Encoding.UTF8.GetBytes(vrm0PermUrl)));
        Assert.Null(permMeta.Meta.OtherLicenseUrl);
        Assert.Equal("https://example.invalid/perm", permMeta.Meta.OtherPermissionUrl);
        Assert.True(permMeta.Meta.HasRightsMetadata);

        string vrm0BadPermType = """
        {
          "asset": { "version": "2.0" },
          "extensions": {
            "VRM": {
              "specVersion": "0.0",
              "meta": {
                "otherLicenseUrl": "https://example.invalid/lic",
                "otherPermissionUrl": 123
              }
            }
          }
        }
        """;
        Assert.Throws<InvalidDataException>(() => VrmMetadataReader.Read(GltfReader.Read(Encoding.UTF8.GetBytes(vrm0BadPermType))));

        // HasRightsMetadata includes CopyrightInformation and ThirdPartyLicenses.
        Assert.True(new VrmMetaInfo { CopyrightInformation = "(c) Synthetic" }.HasRightsMetadata);
        Assert.True(new VrmMetaInfo { ThirdPartyLicenses = "MIT" }.HasRightsMetadata);

        // P1-1b: VRM 1.0 meta.authors required (>= 1 non-empty), name & licenseUrl non-empty.
        string[] badVrm1MetaCases =
        [
            """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}}}}}""",
            """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":[],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}}}}}""",
            """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["   "],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}}}}}""",
            """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"","authors":["A"],"licenseUrl":"https://vrm.dev/licenses/1.0/"},"humanoid":{"humanBones":{"hips":{"node":0}}}}}}""",
            """{"asset":{"version":"2.0"},"nodes":[{"name":"n"}],"extensions":{"VRMC_vrm":{"specVersion":"1.0","meta":{"name":"A","authors":["A"],"licenseUrl":"  "},"humanoid":{"humanBones":{"hips":{"node":0}}}}}}""",
        ];
        foreach (string json in badVrm1MetaCases)
            Assert.Throws<InvalidDataException>(() => VrmMetadataReader.Read(GltfReader.Read(Encoding.UTF8.GetBytes(json))));

        // P1-2: VRM 0.x out-of-range materialProperties maps via name dictionary when matched, and throws instead of MaterialIndex=-1 when unmapped.
        string vrm0NameMappedMat = """
        {
          "asset": { "version": "2.0" },
          "materials": [ { "name": "BodyMat" } ],
          "extensions": {
            "VRM": {
              "specVersion": "0.0",
              "materialProperties": [
                { "name": "BodyMat", "shader": "Standard" },
                { "name": "BodyMat", "shader": "VRM/MToon" }
              ]
            }
          }
        }
        """;
        VrmDocumentMetadata mappedMatMeta = VrmMetadataReader.Read(GltfReader.Read(Encoding.UTF8.GetBytes(vrm0NameMappedMat)));
        Assert.Single(mappedMatMeta.MtoonMaterials);
        Assert.Equal(0, mappedMatMeta.MtoonMaterials[0].MaterialIndex);

        string vrm0UnmappedMat = """
        {
          "asset": { "version": "2.0" },
          "materials": [ { "name": "BodyMat" } ],
          "extensions": {
            "VRM": {
              "specVersion": "0.0",
              "materialProperties": [
                { "name": "BodyMat", "shader": "Standard" },
                { "name": "GhostMat", "shader": "VRM/MToon" }
              ]
            }
          }
        }
        """;
        Assert.Throws<InvalidDataException>(() => VrmMetadataReader.Read(GltfReader.Read(Encoding.UTF8.GetBytes(vrm0UnmappedMat))));

        // P1-3a: VRM 0.x textureProperties accepts -1 as unset sentinel, but rejects < -1 (e.g. -2, -999).
        string vrm0UnsetTex = """
        {
          "asset": { "version": "2.0" },
          "materials": [ { "name": "M0" } ],
          "extensions": {
            "VRM": {
              "specVersion": "0.0",
              "materialProperties": [
                { "name": "M0", "shader": "VRM/MToon", "textureProperties": { "_ShadeTexture": -1 } }
              ]
            }
          }
        }
        """;
        VrmDocumentMetadata unsetTexMeta = VrmMetadataReader.Read(GltfReader.Read(Encoding.UTF8.GetBytes(vrm0UnsetTex)));
        Assert.Null(unsetTexMeta.MtoonMaterials[0].ShadeMultiplyTextureIndex);

        string vrm0BadNegTex = """
        {
          "asset": { "version": "2.0" },
          "materials": [ { "name": "M0" } ],
          "extensions": {
            "VRM": {
              "specVersion": "0.0",
              "materialProperties": [
                { "name": "M0", "shader": "VRM/MToon", "textureProperties": { "_ShadeTexture": -2 } }
              ]
            }
          }
        }
        """;
        Assert.Throws<InvalidDataException>(() => VrmMetadataReader.Read(GltfReader.Read(Encoding.UTF8.GetBytes(vrm0BadNegTex))));

        // P1-3b: Cross-version extension filtering does NOT hide VRM 1.0 extensions inside a VRM 0.x document.
        string vrm0WithCrossVersionExt = """
        {
          "asset": { "version": "2.0" },
          "materials": [ { "name": "M0", "extensions": { "VRMC_materials_mtoon": { "specVersion": "1.0" } } } ],
          "extensions": {
            "VRM": { "specVersion": "0.0" },
            "VRMC_springBone": { "specVersion": "1.0" }
          }
        }
        """;
        VrmDocumentMetadata crossVerMeta = VrmMetadataReader.Read(GltfReader.Read(Encoding.UTF8.GetBytes(vrm0WithCrossVersionExt)));
        Assert.Contains(VrmExtensionNames.Vrm1SpringBone, crossVerMeta.UnknownExtensions);
        Assert.Contains(VrmExtensionNames.Vrm1MaterialsMtoon, crossVerMeta.UnknownExtensions);
    }

    private static void CreateNtfsJunction(string junctionPath, string targetDirectory)
    {
        ProcessStartInfo psi = new()
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{junctionPath}\" \"{targetDirectory}\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        using Process process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start cmd.exe for mklink /J.");
        string stdout = process.StandardOutput.ReadToEnd();
        string stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"mklink /J failed (exit={process.ExitCode}): {stdout} {stderr}");
    }

    private static void AssertRichDocumentValues(
        GltfDocument doc,
        float[] expectedPositions,
        float[] expectedMorphDelta,
        ushort[] expectedIndices,
        float[] expectedIbm,
        bool expectExtraGlbChunk = true)
    {
        Assert.Equal("2.0", doc.Asset.Version);
        Assert.Equal("Yukiori.Formats.Tests", doc.Asset.Generator);
        Assert.Equal(0, doc.Scene);
        Assert.Single(doc.Scenes);
        Assert.Equal(3, doc.Nodes.Count);
        Assert.Single(doc.Meshes);
        Assert.Equal(2, doc.Meshes[0].Primitives.Count);
        Assert.Equal(0, doc.Meshes[0].Primitives[0].Material);
        Assert.Equal(1, doc.Meshes[0].Primitives[1].Material);
        Assert.Single(doc.Meshes[0].Primitives[0].Targets);
        Assert.Single(doc.Skins);
        Assert.Equal([0, 1], doc.Skins[0].Joints);
        Assert.Equal(2, doc.Materials.Count);
        Assert.Single(doc.Textures);
        Assert.Single(doc.Images);
        Assert.Single(doc.Samplers);

        Assert.Equal(expectedPositions, doc.ReadAccessorAsFloatArray(0));
        Assert.Equal(expectedMorphDelta, doc.ReadAccessorAsFloatArray(1));
        Assert.Equal(expectedIndices.Select(static x => (int)x).ToArray(), doc.ReadAccessorAsIntArray(2));
        Assert.Equal(expectedIbm, doc.ReadAccessorAsFloatArray(5));

        byte[] imgSlice = doc.GetBufferViewSlice(doc.Images[0].BufferView!.Value).ToArray();
        Assert.Equal(MinimalPngBytes, imgSlice);

        Assert.True(doc.Extensions.TryGetValue("EXT_custom_studio_meta", out JsonNode? rootExt));
        Assert.Equal(42, rootExt!["revision"]!.GetValue<int>());
        Assert.Equal("keep-me", doc.Extras!["tag"]!.GetValue<string>());
        Assert.Equal(123, doc.AdditionalProperties["x_custom_root_flag"]!.GetValue<int>());
        Assert.True(doc.Materials[1].Extensions.ContainsKey("EXT_custom_mat_hint"));

        if (expectExtraGlbChunk)
        {
            GltfGlbChunk extra = Assert.Single(doc.AdditionalGlbChunks);
            Assert.Equal(0x54534554u, extra.ChunkType); // "TEST"
            Assert.Equal([1, 2, 3, 4], extra.Data);
        }
    }

    private static (byte[] Glb, float[] Positions, float[] MorphDelta, ushort[] Indices, float[] Ibm) BuildIndependentRichGlb(string? vrmVariant = null)
    {
        float[] positions =
        [
            0.0f, 0.0f, 0.0f,
            1.0f, 0.0f, 0.0f,
            0.0f, 1.0f, 0.0f,
        ];
        float[] morphDelta =
        [
            0.0f, 0.1f, 0.0f,
            0.0f, 0.2f, 0.0f,
            0.0f, 0.3f, 0.0f,
        ];
        ushort[] indices = [0, 1, 2]; // 6 bytes, padded to 8
        byte[] joints0 =
        [
            0, 1, 0, 0,
            0, 1, 0, 0,
            1, 0, 0, 0,
        ]; // 12 bytes
        float[] weights0 =
        [
            0.75f, 0.25f, 0.0f, 0.0f,
            0.50f, 0.50f, 0.0f, 0.0f,
            1.00f, 0.00f, 0.0f, 0.0f,
        ]; // 48 bytes
        float[] ibm =
        [
            1, 0, 0, 0,  0, 1, 0, 0,  0, 0, 1, 0,  0, 0, 0, 1,
            1, 0, 0, 0,  0, 1, 0, 0,  0, 0, 1, 0,  0, -1, 0, 1,
        ]; // 128 bytes

        // Binary layout (all 4-byte aligned):
        // 0..35:    positions (36)
        // 36..71:   morphDelta (36)
        // 72..77:   indices (6) + 2 pad -> 80
        // 80..91:   joints0 (12)
        // 92..139:  weights0 (48)
        // 140..267: ibm (128)
        // 268..300: png (33)
        int totalBin = 268 + MinimalPngBytes.Length; // 301 (not 4-byte aligned on purpose to exercise BIN padding!)
        byte[] bin = new byte[totalBin];
        WriteFloats(bin.AsSpan(0, 36), positions);
        WriteFloats(bin.AsSpan(36, 36), morphDelta);
        for (int i = 0; i < indices.Length; i++)
            BinaryPrimitives.WriteUInt16LittleEndian(bin.AsSpan(72 + (i * 2), 2), indices[i]);
        joints0.CopyTo(bin.AsSpan(80, 12));
        WriteFloats(bin.AsSpan(92, 48), weights0);
        WriteFloats(bin.AsSpan(140, 128), ibm);
        MinimalPngBytes.CopyTo(bin.AsSpan(268, MinimalPngBytes.Length));

        string extraRootExtensions = vrmVariant switch
        {
            "vrm0" => """
              ,
              "VRM": {
                "specVersion": "0.0",
                "exporterVersion": "YukioriTest-0.0",
                "meta": {
                  "title": "SyntheticVrm0Avatar",
                  "version": "1.0",
                  "author": "UnitTestAuthor",
                  "contactInformation": "test@example.invalid",
                  "reference": "https://example.invalid/ref",
                  "texture": 0,
                  "allowedUserName": "OnlyAuthor",
                  "violentUssageName": "Disallow",
                  "sexualUssageName": "Allow",
                  "commercialUssageName": "Disallow",
                  "licenseName": "CC0"
                },
                "humanoid": {
                  "humanBones": [
                    { "bone": "hips", "node": 0, "useDefaultValues": true },
                    { "bone": "head", "node": 1, "useDefaultValues": true }
                  ]
                },
                "firstPerson": {
                  "firstPersonBone": 1,
                  "firstPersonBoneOffset": { "x": 0.0, "y": 0.06, "z": 0.0 },
                  "meshAnnotations": [ { "mesh": 0, "firstPersonFlag": "Auto" } ],
                  "lookAtTypeName": "Bone",
                  "lookAtHorizontalInner": { "curve": [0,0,0,1,1,1,1,0], "xRange": 90, "yRange": 10 }
                },
                "blendShapeMaster": {
                  "blendShapeGroups": [
                    {
                      "name": "Joy",
                      "presetName": "joy",
                      "isBinary": false,
                      "binds": [ { "mesh": 0, "index": 0, "weight": 50.0 } ],
                      "materialValues": [ { "materialName": "BodyMat", "propertyName": "_Color", "targetValue": [1, 0.8, 0.8, 1] } ]
                    }
                  ]
                },
                "secondaryAnimation": {
                  "colliderGroups": [
                    { "node": 1, "colliders": [ { "offset": { "x": 0, "y": 0.1, "z": 0 }, "radius": 0.12 } ] }
                  ],
                  "boneGroups": [
                    {
                      "comment": "HairChain",
                      "stiffiness": 0.75,
                      "gravityPower": 0.2,
                      "gravityDir": { "x": 0, "y": -1, "z": 0 },
                      "dragForce": 0.4,
                      "center": 0,
                      "hitRadius": 0.03,
                      "bones": [ 1 ],
                      "colliderGroups": [ 0 ]
                    }
                  ]
                },
                "materialProperties": [
                  {
                    "name": "BodyMat",
                    "shader": "VRM/MToon",
                    "renderQueue": 2000,
                    "floatProperties": {
                      "_ShadeShift": -0.1,
                      "_ShadeToony": 0.9,
                      "_OutlineWidthMode": 1,
                      "_OutlineWidth": 0.2,
                      "_UvAnimScrollX": 0.5
                    },
                    "vectorProperties": {
                      "_ShadeColor": [0.8, 0.75, 0.85, 1.0],
                      "_OutlineColor": [0.1, 0.1, 0.1, 1.0]
                    },
                    "textureProperties": {
                      "_ShadeTexture": 0
                    }
                  }
                ]
              }
            """,
            "vrm1" => """
              ,
              "VRMC_vrm": {
                "specVersion": "1.0",
                "meta": {
                  "name": "SyntheticVrm1Avatar",
                  "version": "2.1",
                  "authors": ["AuthorA", "AuthorB"],
                  "copyrightInformation": "(c) Synthetic",
                  "thumbnailImage": 0,
                  "licenseUrl": "https://vrm.dev/licenses/1.0/",
                  "avatarPermission": "onlyAuthor",
                  "allowExcessivelyViolentUsage": false,
                  "allowExcessivelySexualUsage": false,
                  "commercialUsage": "personalNonProfit",
                  "creditNotation": "required",
                  "allowRedistribution": false,
                  "modification": "prohibited"
                },
                "humanoid": {
                  "humanBones": {
                    "hips": { "node": 0 },
                    "head": { "node": 1 }
                  }
                },
                "firstPerson": {
                  "meshAnnotations": [ { "node": 2, "type": "both" } ]
                },
                "lookAt": {
                  "type": "bone",
                  "offsetFromHeadBone": [0.0, 0.05, 0.0],
                  "rangeMapHorizontalInner": { "inputMaxValue": 90.0, "outputScale": 10.0 }
                },
                "expressions": {
                  "preset": {
                    "happy": {
                      "isBinary": false,
                      "overrideBlink": "block",
                      "morphTargetBinds": [ { "node": 2, "index": 0, "weight": 0.8 } ],
                      "materialColorBinds": [ { "material": 0, "type": "color", "targetValue": [1.0, 0.9, 0.9, 1.0] } ],
                      "textureTransformBinds": [ { "material": 0, "scale": [1.0, 1.0], "offset": [0.25, 0.0] } ]
                    }
                  },
                  "custom": {
                    "winkCustom": {
                      "isBinary": true,
                      "morphTargetBinds": [ { "node": 2, "index": 0, "weight": 1.0 } ]
                    }
                  }
                }
              },
              "VRMC_springBone": {
                "specVersion": "1.0",
                "colliders": [
                  { "node": 0, "shape": { "sphere": { "offset": [0.0, 0.1, 0.0], "radius": 0.15 } } },
                  { "node": 1, "shape": { "capsule": { "offset": [0.0, 0.0, 0.0], "radius": 0.08, "tail": [0.0, 0.2, 0.0] } } }
                ],
                "colliderGroups": [
                  { "name": "BodyColliders", "colliders": [0, 1] }
                ],
                "springs": [
                  {
                    "name": "HairSpring",
                    "center": 0,
                    "colliderGroups": [0],
                    "joints": [
                      { "node": 1, "hitRadius": 0.02, "stiffness": 1.2, "gravityPower": 0.3, "gravityDir": [0.0, -1.0, 0.0], "dragForce": 0.5 }
                    ]
                  }
                ]
              }
            """,
            _ => string.Empty,
        };

        string mat0Extensions = vrmVariant == "vrm1"
            ? """
              ,
              "extensions": {
                "VRMC_materials_mtoon": {
                  "specVersion": "1.0",
                  "transparentWithZWrite": false,
                  "renderQueueOffsetNumber": 0,
                  "shadeColorFactor": [0.85, 0.8, 0.9],
                  "shadeMultiplyTexture": { "index": 0 },
                  "shadingShiftFactor": -0.1,
                  "shadingToonyFactor": 0.9,
                  "outlineWidthMode": "worldCoordinates",
                  "outlineWidthFactor": 0.015,
                  "outlineColorFactor": [0.1, 0.1, 0.15],
                  "uvAnimationScrollXSpeedFactor": 0.25
                }
              }
            """
            : string.Empty;

        string json = $$"""
        {
          "asset": { "version": "2.0", "generator": "Yukiori.Formats.Tests" },
          "scene": 0,
          "scenes": [ { "name": "Main", "nodes": [0, 2] } ],
          "nodes": [
            { "name": "hips", "children": [1], "translation": [0.0, 1.0, 0.0] },
            { "name": "head", "translation": [0.0, 0.5, 0.0] },
            { "name": "avatarMesh", "mesh": 0, "skin": 0 }
          ],
          "meshes": [
            {
              "name": "Body",
              "weights": [0.0],
              "primitives": [
                {
                  "attributes": { "POSITION": 0, "JOINTS_0": 3, "WEIGHTS_0": 4 },
                  "indices": 2,
                  "material": 0,
                  "targets": [ { "POSITION": 1 } ]
                },
                {
                  "attributes": { "POSITION": 0 },
                  "indices": 2,
                  "material": 1
                }
              ]
            }
          ],
          "skins": [
            { "name": "Armature", "inverseBindMatrices": 5, "skeleton": 0, "joints": [0, 1] }
          ],
          "materials": [
            {
              "name": "BodyMat",
              "pbrMetallicRoughness": {
                "baseColorFactor": [1.0, 1.0, 1.0, 1.0],
                "baseColorTexture": { "index": 0 },
                "metallicFactor": 0.0,
                "roughnessFactor": 0.8
              }{{mat0Extensions}}
            },
            {
              "name": "AccentMat",
              "doubleSided": true,
              "extensions": { "EXT_custom_mat_hint": { "outline": true } }
            }
          ],
          "textures": [ { "sampler": 0, "source": 0 } ],
          "samplers": [ { "magFilter": 9729, "minFilter": 9987 } ],
          "images": [ { "name": "Tex0", "bufferView": 6, "mimeType": "image/png" } ],
          "buffers": [ { "byteLength": {{totalBin}} } ],
          "bufferViews": [
            { "buffer": 0, "byteOffset": 0, "byteLength": 36, "target": 34962 },
            { "buffer": 0, "byteOffset": 36, "byteLength": 36, "target": 34962 },
            { "buffer": 0, "byteOffset": 72, "byteLength": 6, "target": 34963 },
            { "buffer": 0, "byteOffset": 80, "byteLength": 12, "target": 34962 },
            { "buffer": 0, "byteOffset": 92, "byteLength": 48, "target": 34962 },
            { "buffer": 0, "byteOffset": 140, "byteLength": 128 },
            { "buffer": 0, "byteOffset": 268, "byteLength": {{MinimalPngBytes.Length}} }
          ],
          "accessors": [
            { "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3", "min": [0, 0, 0], "max": [1, 1, 0] },
            { "bufferView": 1, "componentType": 5126, "count": 3, "type": "VEC3" },
            { "bufferView": 2, "componentType": 5123, "count": 3, "type": "SCALAR" },
            { "bufferView": 3, "componentType": 5121, "count": 3, "type": "VEC4" },
            { "bufferView": 4, "componentType": 5126, "count": 3, "type": "VEC4" },
            { "bufferView": 5, "componentType": 5126, "count": 2, "type": "MAT4" }
          ],
          "extensions": {
            "EXT_custom_studio_meta": { "revision": 42, "nested": { "flag": true } }{{extraRootExtensions}}
          },
          "extras": { "tag": "keep-me" },
          "x_custom_root_flag": 123
        }
        """;

        byte[] glb = AssembleRawGlb(json, bin, extraChunk: (0x54534554u, [1, 2, 3, 4]));
        return (glb, positions, morphDelta, indices, ibm);
    }

    private static byte[] AssembleRawGlb(string json, byte[]? bin, (uint ChunkType, byte[] Data)? extraChunk = null)
    {
        byte[] jsonBytes = Encoding.UTF8.GetBytes(json);
        int jsonPad = (4 - (jsonBytes.Length % 4)) % 4;
        int jsonChunkLen = jsonBytes.Length + jsonPad;

        int binPad = bin is null ? 0 : (4 - (bin.Length % 4)) % 4;
        int binChunkLen = bin is null ? 0 : bin.Length + binPad;

        int totalLen = 12 + 8 + jsonChunkLen + (bin is null ? 0 : 8 + binChunkLen) + (extraChunk is null ? 0 : 8 + extraChunk.Value.Data.Length);
        using MemoryStream ms = new(totalLen);
        Span<byte> hdr = stackalloc byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[0..4], GltfConstants.GlbMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[4..8], 2u);
        BinaryPrimitives.WriteUInt32LittleEndian(hdr[8..12], (uint)totalLen);
        ms.Write(hdr);

        Span<byte> chdr = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(chdr[0..4], (uint)jsonChunkLen);
        BinaryPrimitives.WriteUInt32LittleEndian(chdr[4..8], GltfConstants.GlbJsonChunkType);
        ms.Write(chdr);
        ms.Write(jsonBytes);
        for (int i = 0; i < jsonPad; i++) ms.WriteByte(0x20);

        if (bin is not null)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(chdr[0..4], (uint)binChunkLen);
            BinaryPrimitives.WriteUInt32LittleEndian(chdr[4..8], GltfConstants.GlbBinChunkType);
            ms.Write(chdr);
            ms.Write(bin);
            for (int i = 0; i < binPad; i++) ms.WriteByte(0x00);
        }

        if (extraChunk is { } ec)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(chdr[0..4], (uint)ec.Data.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(chdr[4..8], ec.ChunkType);
            ms.Write(chdr);
            ms.Write(ec.Data);
        }

        return ms.ToArray();
    }

    [Fact]
    public void TryReadHeaderMetadata_GlbVrm1AndVrm0_NeverReadsTrailingBinChunkAndMatchesFullReader()
    {
        // Build VRM 1.0 GLB with a 16 KB BIN chunk and unknown meta field
        string vrm1Json = """
        {
          "asset": { "version": "2.0", "generator": "SyntheticVrm1Gen", "copyright": "(c) 2026 Synthetic" },
          "nodes": [{ "name": "Hips" }],
          "extensionsUsed": ["VRMC_vrm"],
          "extensions": {
            "VRMC_vrm": {
              "specVersion": "1.0",
              "meta": {
                "name": "HeaderAvatarV1",
                "version": "1.2",
                "authors": ["CreatorA", "CreatorB"],
                "copyrightInformation": "All rights reserved",
                "contactInformation": "https://example.invalid/contact",
                "references": ["https://example.invalid/ref"],
                "thirdPartyLicenses": "MIT",
                "licenseUrl": "https://vrm.dev/licenses/1.0/",
                "avatarPermission": "onlyAuthor",
                "allowExcessivelyViolentUsage": false,
                "allowExcessivelySexualUsage": false,
                "commercialUsage": "personalNonProfit",
                "allowPoliticalOrReligiousUsage": false,
                "allowAntisocialOrHateUsage": false,
                "creditNotation": "required",
                "allowRedistribution": false,
                "modification": "prohibited",
                "otherLicenseUrl": "https://example.invalid/other",
                "x_vendor_custom_meta": "ignored-but-counted"
              },
              "humanoid": { "humanBones": { "hips": { "node": 0 } } }
            }
          }
        }
        """;
        byte[] largeBin = new byte[16 * 1024];
        byte[] vrm1Glb = AssembleRawGlb(vrm1Json, largeBin);
        uint vrm1JsonChunkLen = BinaryPrimitives.ReadUInt32LittleEndian(vrm1Glb.AsSpan(12, 4));
        long vrm1StopOffset = 20L + vrm1JsonChunkLen;

        // Guarded stream throws if reader ever attempts to read 1 byte past Chunk 0 (into BIN chunk);
        // maxBytesPerRead=2 exercises fragmented multi-read assembly across header, chunk header, and JSON payload.
        using (var guardedStream = new ReadBoundaryGuardedStream(vrm1Glb, vrm1StopOffset, maxBytesPerRead: 2))
        {
            VrmHeaderMetadataResult header = VrmMetadataReader.TryReadHeaderMetadata(guardedStream);
            Assert.True(header.IsSuccess);
            Assert.Equal(GltfContainerFormat.Glb, header.ContainerFormat);
            Assert.Equal(vrm1StopOffset, guardedStream.Position);
            Assert.Equal(VrmSpecVersion.Vrm1, header.SpecVersion);
            Assert.Equal("1.0", header.RawSpecVersion);
            Assert.True(header.HasExtensionsObject);
            Assert.True(header.HasVrmMetaObject);
            Assert.False(header.HasConflictingVrmExtensions);
            Assert.Equal("2.0", header.GltfAsset?.Version);
            Assert.Equal("SyntheticVrm1Gen", header.GltfAsset?.Generator);
            Assert.Equal("(c) 2026 Synthetic", header.GltfAsset?.Copyright);

            // Compare against full VrmMetadataReader.Read for single-source-of-truth parity across all metadata & boolean permissions
            using var fullStream = new MemoryStream(vrm1Glb, writable: false);
            VrmDocumentMetadata full = VrmMetadataReader.Read(fullStream);
            Assert.Equal(full.SpecVersion, header.SpecVersion);
            Assert.Equal(full.Meta.Title, header.Meta!.Title);
            Assert.Equal(full.Meta.Version, header.Meta.Version);
            Assert.Equal(full.Meta.Authors, header.Meta.Authors);
            Assert.Equal(full.Meta.CopyrightInformation, header.Meta.CopyrightInformation);
            Assert.Equal(full.Meta.ContactInformation, header.Meta.ContactInformation);
            Assert.Equal(full.Meta.References, header.Meta.References);
            Assert.Equal(full.Meta.ThirdPartyLicenses, header.Meta.ThirdPartyLicenses);
            Assert.Equal(full.Meta.LicenseUrl, header.Meta.LicenseUrl);
            Assert.Equal(full.Meta.OtherLicenseUrl, header.Meta.OtherLicenseUrl);
            Assert.Equal(full.Meta.AvatarPermission, header.Meta.AvatarPermission);
            Assert.Equal(full.Meta.AllowExcessivelyViolentUsage, header.Meta.AllowExcessivelyViolentUsage);
            Assert.Equal(full.Meta.AllowExcessivelySexualUsage, header.Meta.AllowExcessivelySexualUsage);
            Assert.Equal(full.Meta.CommercialUsage, header.Meta.CommercialUsage);
            Assert.Equal(full.Meta.AllowPoliticalOrReligiousUsage, header.Meta.AllowPoliticalOrReligiousUsage);
            Assert.Equal(full.Meta.AllowAntisocialOrHateUsage, header.Meta.AllowAntisocialOrHateUsage);
            Assert.Equal(full.Meta.CreditNotation, header.Meta.CreditNotation);
            Assert.Equal(full.Meta.AllowRedistribution, header.Meta.AllowRedistribution);
            Assert.Equal(full.Meta.Modification, header.Meta.Modification);
            Assert.Equal(1, full.Meta.UnknownMetaFieldCount);
            Assert.Equal(full.Meta.UnknownMetaFieldCount, header.Meta.UnknownMetaFieldCount);
            Assert.True(header.Meta.HasRightsMetadata);
        }

        // Build VRM 0.x GLB including typo fields, custom raw usage string, and 2 unknown fields
        string vrm0Json = """
        {
          "asset": { "version": "2.0", "generator": "UniVRM-0.x" },
          "extensions": {
            "VRM": {
              "specVersion": "0.0",
              "meta": {
                "title": "HeaderAvatarV0",
                "version": "0.9",
                "author": "AuthorV0",
                "contactInformation": "contact@example.invalid",
                "reference": "https://example.invalid/v0",
                "allowedUserName": "OnlyAuthor",
                "violentUssageName": "CustomReviewRequired",
                "sexualUsageName": "Disallow",
                "commercialUssageName": "Allow",
                "licenseName": "Other",
                "otherLicenseUrl": "https://example.invalid/v0-license",
                "otherPermissionUrl": "https://example.invalid/v0-perm",
                "customExtra1": 1,
                "customExtra2": true
              }
            }
          }
        }
        """;
        byte[] vrm0Glb = AssembleRawGlb(vrm0Json, largeBin);
        uint vrm0JsonChunkLen = BinaryPrimitives.ReadUInt32LittleEndian(vrm0Glb.AsSpan(12, 4));
        long vrm0StopOffset = 20L + vrm0JsonChunkLen;

        using (var guardedStream = new ReadBoundaryGuardedStream(vrm0Glb, vrm0StopOffset))
        {
            VrmHeaderMetadataResult header0 = VrmMetadataReader.TryReadHeaderMetadata(guardedStream);
            Assert.True(header0.IsSuccess);
            Assert.Equal(vrm0StopOffset, guardedStream.Position);
            Assert.Equal(VrmSpecVersion.Vrm0, header0.SpecVersion);
            Assert.Equal("0.0", header0.RawSpecVersion);
            Assert.Equal("HeaderAvatarV0", header0.Meta!.Title);
            Assert.Equal(["AuthorV0"], header0.Meta.Authors);
            Assert.Equal("OnlyAuthor", header0.Meta.AvatarPermission);
            Assert.Null(header0.Meta.AllowExcessivelyViolentUsage);
            Assert.Equal("CustomReviewRequired", header0.Meta.RawViolentUsageName);
            Assert.False(header0.Meta.AllowExcessivelySexualUsage);
            Assert.Equal("Disallow", header0.Meta.RawSexualUsageName);
            Assert.Equal("Allow", header0.Meta.CommercialUsage);
            Assert.Equal("Other", header0.Meta.LicenseName);
            Assert.Equal(2, header0.Meta.UnknownMetaFieldCount);
            Assert.True(header0.Meta.HasRightsMetadata);

            using var fullStream0 = new MemoryStream(vrm0Glb, writable: false);
            VrmDocumentMetadata full0 = VrmMetadataReader.Read(fullStream0);
            Assert.Equal(full0.Meta.ContactInformation, header0.Meta.ContactInformation);
            Assert.Equal(full0.Meta.References, header0.Meta.References);
            Assert.Equal(full0.Meta.OtherLicenseUrl, header0.Meta.OtherLicenseUrl);
            Assert.Equal(full0.Meta.OtherPermissionUrl, header0.Meta.OtherPermissionUrl);
            Assert.Equal(full0.Meta.AvatarPermission, header0.Meta.AvatarPermission);
            Assert.Equal(full0.Meta.AllowExcessivelyViolentUsage, header0.Meta.AllowExcessivelyViolentUsage);
            Assert.Equal(full0.Meta.AllowExcessivelySexualUsage, header0.Meta.AllowExcessivelySexualUsage);
            Assert.Equal(full0.Meta.CommercialUsage, header0.Meta.CommercialUsage);
            Assert.Equal(full0.Meta.LicenseName, header0.Meta.LicenseName);
            Assert.Equal(full0.Meta.RawViolentUsageName, header0.Meta.RawViolentUsageName);
            Assert.Equal(full0.Meta.RawSexualUsageName, header0.Meta.RawSexualUsageName);
            Assert.Equal(2, full0.Meta.UnknownMetaFieldCount);
        }
    }

    [Fact]
    public void TryReadHeaderMetadata_PlainGltfWithBomLenientPartialVrmAndErrorStatuses()
    {
        // Plain glTF JSON with UTF-8 BOM and leading whitespace
        byte[] bomGltf = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("  \n{\"asset\":{\"version\":\"2.0\",\"copyright\":\"CC-BY-4.0\",\"generator\":\"Gen\"}}")];
        VrmHeaderMetadataResult plain = VrmMetadataReader.TryReadHeaderMetadata(bomGltf);
        Assert.True(plain.IsSuccess);
        Assert.Equal(GltfContainerFormat.Json, plain.ContainerFormat);
        Assert.Equal(VrmSpecVersion.Unknown, plain.SpecVersion);
        Assert.False(plain.HasExtensionsObject);
        Assert.Null(plain.Meta);
        Assert.Equal("CC-BY-4.0", plain.GltfAsset?.Copyright);

        // Partial/non-conformant VRM 1.0 (missing required licenseUrl/authors + conflicting VRM 0.x) does NOT throw
        byte[] partialConflict = Encoding.UTF8.GetBytes("""
        {
          "asset": { "version": "2.0" },
          "extensions": {
            "VRMC_vrm": { "specVersion": "1.0", "meta": { "name": "PartialV1", "allowRedistribution": "not-a-bool" } },
            "VRM": { "specVersion": "0.0", "meta": { "title": "LegacyShadow" } }
          }
        }
        """);
        VrmHeaderMetadataResult conflictResult = VrmMetadataReader.TryReadHeaderMetadata(partialConflict);
        Assert.True(conflictResult.IsSuccess);
        Assert.Equal(VrmSpecVersion.Vrm1, conflictResult.SpecVersion);
        Assert.True(conflictResult.HasConflictingVrmExtensions);
        Assert.Equal("PartialV1", conflictResult.Meta!.Title);
        Assert.Null(conflictResult.Meta.AllowRedistribution);
        Assert.Empty(conflictResult.Meta.Authors);

        // Structured non-throwing error statuses for rights/catalog consumers
        Assert.Equal(GltfJsonChunkReadStatus.Empty, VrmMetadataReader.TryReadHeaderMetadata(ReadOnlyMemory<byte>.Empty).Status);
        Assert.Equal(GltfJsonChunkReadStatus.InvalidSignature, VrmMetadataReader.TryReadHeaderMetadata(Encoding.UTF8.GetBytes("NOT_GLTF_OR_JSON")).Status);

        byte[] badVersionGlb = new byte[20];
        BinaryPrimitives.WriteUInt32LittleEndian(badVersionGlb.AsSpan(0, 4), GltfConstants.GlbMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(badVersionGlb.AsSpan(4, 4), 1u);
        BinaryPrimitives.WriteUInt32LittleEndian(badVersionGlb.AsSpan(8, 4), 20u);
        Assert.Equal(GltfJsonChunkReadStatus.UnsupportedVersion, VrmMetadataReader.TryReadHeaderMetadata(badVersionGlb).Status);

        byte[] truncatedGlb = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(truncatedGlb.AsSpan(0, 4), GltfConstants.GlbMagic);
        Assert.Equal(GltfJsonChunkReadStatus.TruncatedData, VrmMetadataReader.TryReadHeaderMetadata(truncatedGlb).Status);

        byte[] overBudgetGlb = AssembleRawGlb("{\"asset\":{\"version\":\"2.0\"}}", bin: null);
        Assert.Equal(GltfJsonChunkReadStatus.BudgetExceeded, VrmMetadataReader.TryReadHeaderMetadata(overBudgetGlb, maxJsonBytes: 8).Status);

        byte[] malformedJson = Encoding.UTF8.GetBytes("{\"asset\": { broken");
        Assert.Equal(GltfJsonChunkReadStatus.MalformedJson, VrmMetadataReader.TryReadHeaderMetadata(malformedJson).Status);
    }

    [Fact]
    public void TryReadJsonChunk_NonGlbBinaryLargerThanBudgetAndSmallBudget_RejectsImmediatelyAtFirstBytesWithInvalidSignature()
    {
        // Large non-GLB binary payload (PMX signature + 64 KB payload > maxJsonBytes=128)
        byte[] largePmxLike = new byte[64 * 1024];
        Encoding.ASCII.GetBytes("PMX ").CopyTo(largePmxLike, 0);

        using (var guarded = new ReadBoundaryGuardedStream(largePmxLike, maxReadableOffset: 4))
        {
            GltfJsonChunkReadResult chunk = GltfReader.TryReadJsonChunk(guarded, maxJsonBytes: 128);
            Assert.Equal(GltfJsonChunkReadStatus.InvalidSignature, chunk.Status);
            Assert.Null(chunk.ContainerFormat);
            Assert.Equal(4, guarded.Position);
        }

        // Propagated through VrmMetadataReader.TryReadHeaderMetadata without over-reading
        using (var guarded = new ReadBoundaryGuardedStream(largePmxLike, maxReadableOffset: 4))
        {
            VrmHeaderMetadataResult header = VrmMetadataReader.TryReadHeaderMetadata(guarded, maxJsonBytes: 128);
            Assert.Equal(GltfJsonChunkReadStatus.InvalidSignature, header.Status);
            Assert.Null(header.ContainerFormat);
            Assert.Equal(4, guarded.Position);
        }

        // Non-JSON payload with maxJsonBytes < 4 must still report InvalidSignature + ContainerFormat=null (not BudgetExceeded+Json)
        byte[] notGltf = Encoding.ASCII.GetBytes("NOT_GLTF_HEADER");
        using (var guarded = new ReadBoundaryGuardedStream(notGltf, maxReadableOffset: 4))
        {
            GltfJsonChunkReadResult chunk = GltfReader.TryReadJsonChunk(guarded, maxJsonBytes: 2);
            Assert.Equal(GltfJsonChunkReadStatus.InvalidSignature, chunk.Status);
            Assert.Null(chunk.ContainerFormat);
            Assert.Equal(4, guarded.Position);
        }

        // UTF-8 BOM followed by non-JSON binary > maxJsonBytes rejects immediately after 4 bytes
        byte[] bomBinary = new byte[8 * 1024];
        bomBinary[0] = 0xEF;
        bomBinary[1] = 0xBB;
        bomBinary[2] = 0xBF;
        bomBinary[3] = 0x89; // PNG magic start, not '{'
        using (var guarded = new ReadBoundaryGuardedStream(bomBinary, maxReadableOffset: 4))
        {
            GltfJsonChunkReadResult chunk = GltfReader.TryReadJsonChunk(guarded, maxJsonBytes: 64);
            Assert.Equal(GltfJsonChunkReadStatus.InvalidSignature, chunk.Status);
            Assert.Null(chunk.ContainerFormat);
            Assert.Equal(4, guarded.Position);
        }

        // Leading whitespace (> 4 bytes) followed by non-JSON stops at the exact first non-whitespace byte
        byte[] whitespaceBinary = new byte[8 * 1024];
        Encoding.ASCII.GetBytes("  \r\n  PMX ").CopyTo(whitespaceBinary, 0);
        using (var guarded = new ReadBoundaryGuardedStream(whitespaceBinary, maxReadableOffset: 7))
        {
            GltfJsonChunkReadResult chunk = GltfReader.TryReadJsonChunk(guarded, maxJsonBytes: 64);
            Assert.Equal(GltfJsonChunkReadStatus.InvalidSignature, chunk.Status);
            Assert.Null(chunk.ContainerFormat);
            Assert.Equal(7, guarded.Position);
        }
    }

    [Fact]
    public void TryReadHeaderMetadata_FragmentedStreamsDepthLimitGlbChunkBoundariesAndZeroCopyMemory()
    {
        // 1. Fragmented 1-byte-per-read plain glTF JSON with UTF-8 BOM and leading whitespace
        byte[] bomGltf = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("   \r\n  {\"asset\":{\"version\":\"2.0\",\"generator\":\"FragGen\"}}")];
        using (var fragStream = new ReadBoundaryGuardedStream(bomGltf, maxReadableOffset: long.MaxValue, maxBytesPerRead: 1))
        {
            VrmHeaderMetadataResult fragResult = VrmMetadataReader.TryReadHeaderMetadata(fragStream);
            Assert.True(fragResult.IsSuccess);
            Assert.Equal(GltfContainerFormat.Json, fragResult.ContainerFormat);
            Assert.Equal("2.0", fragResult.GltfAsset?.Version);
            Assert.Equal("FragGen", fragResult.GltfAsset?.Generator);
        }

        // 2. Fragmented 1-byte-per-read non-GLB binary stream still stops at 4 bytes with InvalidSignature
        byte[] fragNonGltf = new byte[4096];
        Encoding.ASCII.GetBytes("PMX ").CopyTo(fragNonGltf, 0);
        using (var fragGuarded = new ReadBoundaryGuardedStream(fragNonGltf, maxReadableOffset: 4, maxBytesPerRead: 1))
        {
            GltfJsonChunkReadResult fragReject = GltfReader.TryReadJsonChunk(fragGuarded, maxJsonBytes: 128);
            Assert.Equal(GltfJsonChunkReadStatus.InvalidSignature, fragReject.Status);
            Assert.Null(fragReject.ContainerFormat);
            Assert.Equal(4, fragGuarded.Position);
        }

        // 3. maxJsonDepth exceeded -> MalformedJson (both standalone JSON and GLB)
        string deepJson = "{\"a\":{\"b\":{\"c\":{\"d\":{}}}}}";
        VrmHeaderMetadataResult deepPlain = VrmMetadataReader.TryReadHeaderMetadata(Encoding.UTF8.GetBytes(deepJson), maxJsonDepth: 2);
        Assert.Equal(GltfJsonChunkReadStatus.MalformedJson, deepPlain.Status);
        Assert.Equal(GltfContainerFormat.Json, deepPlain.ContainerFormat);

        byte[] deepGlb = AssembleRawGlb(deepJson, bin: null);
        VrmHeaderMetadataResult deepGlbResult = VrmMetadataReader.TryReadHeaderMetadata(deepGlb, maxJsonDepth: 2);
        Assert.Equal(GltfJsonChunkReadStatus.MalformedJson, deepGlbResult.Status);
        Assert.Equal(GltfContainerFormat.Glb, deepGlbResult.ContainerFormat);

        // 4. Plain glTF JSON exceeding maxJsonBytes -> BudgetExceeded + ContainerFormat=Json; pure whitespace > budget -> BudgetExceeded + null
        byte[] plainOverBudget = Encoding.UTF8.GetBytes("{\"asset\":{\"version\":\"2.0\",\"generator\":\"LongGeneratorName\"}}");
        GltfJsonChunkReadResult plainBudgetRes = GltfReader.TryReadJsonChunk(plainOverBudget, maxJsonBytes: 12);
        Assert.Equal(GltfJsonChunkReadStatus.BudgetExceeded, plainBudgetRes.Status);
        Assert.Equal(GltfContainerFormat.Json, plainBudgetRes.ContainerFormat);

        byte[] pureWhitespace = Encoding.ASCII.GetBytes(new string(' ', 32));
        GltfJsonChunkReadResult wsBudgetRes = GltfReader.TryReadJsonChunk(pureWhitespace, maxJsonBytes: 8);
        Assert.Equal(GltfJsonChunkReadStatus.BudgetExceeded, wsBudgetRes.Status);
        Assert.Null(wsBudgetRes.ContainerFormat);

        // 5. GLB Chunk 0 non-JSON type -> InvalidSignature + Glb
        byte[] nonJsonChunkGlb = new byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(nonJsonChunkGlb.AsSpan(0, 4), GltfConstants.GlbMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(nonJsonChunkGlb.AsSpan(4, 4), GltfConstants.GlbVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(nonJsonChunkGlb.AsSpan(8, 4), 24u);
        BinaryPrimitives.WriteUInt32LittleEndian(nonJsonChunkGlb.AsSpan(12, 4), 4u);
        BinaryPrimitives.WriteUInt32LittleEndian(nonJsonChunkGlb.AsSpan(16, 4), GltfConstants.GlbBinChunkType);
        GltfJsonChunkReadResult nonJsonChunkRes = GltfReader.TryReadJsonChunk(nonJsonChunkGlb);
        Assert.Equal(GltfJsonChunkReadStatus.InvalidSignature, nonJsonChunkRes.Status);
        Assert.Equal(GltfContainerFormat.Glb, nonJsonChunkRes.ContainerFormat);

        // 6. GLB Chunk 0 zero length -> MalformedJson + Glb
        byte[] zeroChunkGlb = new byte[20];
        BinaryPrimitives.WriteUInt32LittleEndian(zeroChunkGlb.AsSpan(0, 4), GltfConstants.GlbMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(zeroChunkGlb.AsSpan(4, 4), GltfConstants.GlbVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(zeroChunkGlb.AsSpan(8, 4), 20u);
        BinaryPrimitives.WriteUInt32LittleEndian(zeroChunkGlb.AsSpan(12, 4), 0u);
        BinaryPrimitives.WriteUInt32LittleEndian(zeroChunkGlb.AsSpan(16, 4), GltfConstants.GlbJsonChunkType);
        GltfJsonChunkReadResult zeroChunkRes = GltfReader.TryReadJsonChunk(zeroChunkGlb);
        Assert.Equal(GltfJsonChunkReadStatus.MalformedJson, zeroChunkRes.Status);
        Assert.Equal(GltfContainerFormat.Glb, zeroChunkRes.ContainerFormat);

        // 7. GLB Chunk 0 exceeds declared totalLength (20 + chunkLength > totalLength) -> TruncatedData + Glb
        byte[] overflowTotalGlb = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(overflowTotalGlb.AsSpan(0, 4), GltfConstants.GlbMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(overflowTotalGlb.AsSpan(4, 4), GltfConstants.GlbVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(overflowTotalGlb.AsSpan(8, 4), 24u);
        BinaryPrimitives.WriteUInt32LittleEndian(overflowTotalGlb.AsSpan(12, 4), 12u); // 20 + 12 = 32 > 24
        BinaryPrimitives.WriteUInt32LittleEndian(overflowTotalGlb.AsSpan(16, 4), GltfConstants.GlbJsonChunkType);
        GltfJsonChunkReadResult overflowTotalRes = GltfReader.TryReadJsonChunk(overflowTotalGlb);
        Assert.Equal(GltfJsonChunkReadStatus.TruncatedData, overflowTotalRes.Status);
        Assert.Equal(GltfContainerFormat.Glb, overflowTotalRes.ContainerFormat);

        // 8. GLB Chunk 0 truncated payload (stream ends before chunkLength bytes) -> TruncatedData + Glb
        byte[] truncatedPayloadGlb = new byte[24];
        BinaryPrimitives.WriteUInt32LittleEndian(truncatedPayloadGlb.AsSpan(0, 4), GltfConstants.GlbMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(truncatedPayloadGlb.AsSpan(4, 4), GltfConstants.GlbVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(truncatedPayloadGlb.AsSpan(8, 4), 36u);
        BinaryPrimitives.WriteUInt32LittleEndian(truncatedPayloadGlb.AsSpan(12, 4), 16u); // declares 16 bytes, only 4 remain
        BinaryPrimitives.WriteUInt32LittleEndian(truncatedPayloadGlb.AsSpan(16, 4), GltfConstants.GlbJsonChunkType);
        GltfJsonChunkReadResult truncatedPayloadRes = GltfReader.TryReadJsonChunk(truncatedPayloadGlb);
        Assert.Equal(GltfJsonChunkReadStatus.TruncatedData, truncatedPayloadRes.Status);
        Assert.Equal(GltfContainerFormat.Glb, truncatedPayloadRes.ContainerFormat);

        // 9. Zero-copy ReadOnlyMemory<byte> paths: non-zero-offset ArraySegment slice + custom non-array MemoryManager
        byte[] sampleGlb = AssembleRawGlb("{\"asset\":{\"version\":\"2.0\",\"generator\":\"ZeroCopyGen\"}}", new byte[4096]);
        byte[] paddedBacking = new byte[sampleGlb.Length + 17];
        sampleGlb.CopyTo(paddedBacking, 11);
        ReadOnlyMemory<byte> offsetSlice = paddedBacking.AsMemory(11, sampleGlb.Length);
        VrmHeaderMetadataResult sliceHeader = VrmMetadataReader.TryReadHeaderMetadata(offsetSlice);
        Assert.True(sliceHeader.IsSuccess);
        Assert.Equal(GltfContainerFormat.Glb, sliceHeader.ContainerFormat);
        Assert.Equal("ZeroCopyGen", sliceHeader.GltfAsset?.Generator);

        using var customManager = new NonArrayMemoryManager(sampleGlb);
        GltfJsonChunkReadResult customChunk = GltfReader.TryReadJsonChunk(customManager.Memory);
        Assert.True(customChunk.IsSuccess);
        Assert.Equal(GltfContainerFormat.Glb, customChunk.ContainerFormat);
        VrmHeaderMetadataResult customHeader = VrmMetadataReader.TryReadHeaderMetadata(customManager.Memory);
        Assert.True(customHeader.IsSuccess);
        Assert.Equal("ZeroCopyGen", customHeader.GltfAsset?.Generator);
    }

    private sealed class NonArrayMemoryManager(byte[] backing) : MemoryManager<byte>
    {
        public override Span<byte> GetSpan() => backing;
        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }

    private sealed class ReadBoundaryGuardedStream(byte[] buffer, long maxReadableOffset, int maxBytesPerRead = int.MaxValue) : Stream
    {
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => buffer.Length;
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] dest, int offset, int count)
            => Read(dest.AsSpan(offset, count));

        public override int Read(Span<byte> dest)
        {
            if (dest.Length == 0 || _position >= buffer.Length)
                return 0;
            if (_position + dest.Length > maxReadableOffset)
                throw new InvalidOperationException($"Attempted to read past allowed header boundary {maxReadableOffset} (pos={_position}, count={dest.Length}).");

            int toCopy = Math.Min(Math.Min(dest.Length, maxBytesPerRead), buffer.Length - _position);
            buffer.AsSpan(_position, toCopy).CopyTo(dest);
            _position += toCopy;
            return toCopy;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static void WriteFloats(Span<byte> destination, ReadOnlySpan<float> values)
    {
        for (int i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(destination.Slice(i * 4, 4), values[i]);
    }
}
