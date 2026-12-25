// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers.Binary;
using System.ComponentModel;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Yukiori.Formats.Pmx.Editing;
using Xunit;

namespace Yukiori.Formats.Tests.Pmx.Editing;

public sealed class PmxMaterialEditAndExportTests
{
    [Fact]
    public void CloneProducesDeepImmutableCopyAndPreservesAllPmx21Sections()
    {
        var mutableTextures = new List<string> { "tex/base.png", "tex/spa.spa", "tex/toon.png" };
        var mutableAdditionalUvs = new List<Vector4> { new(0.1f, 0.2f, 0.3f, 0.4f) };
        var mutableBoneIndices = new List<int> { 0, -1, -1, -1 };
        var mutableBoneWeights = new List<float> { 1f, 0f, 0f, 0f };
        var mutableIkLinks = new List<PmxIkLink>
        {
            new(0, true, new Vector3(-0.5f, -0.5f, -0.5f), new Vector3(0.5f, 0.5f, 0.5f)),
        };
        var mutableAnchors = new List<PmxSoftBodyAnchor> { new(0, 0, false) };
        var mutablePinVertices = new List<int> { 1 };
        PmxModel source = CreateRichSyntheticPmxModel(
            version: 2.1f,
            encoding: PmxTextEncoding.Utf8,
            textures: mutableTextures,
            firstVertexAdditionalUvs: mutableAdditionalUvs,
            firstVertexBoneIndices: mutableBoneIndices,
            firstVertexBoneWeights: mutableBoneWeights,
            ikBoneLinks: mutableIkLinks,
            softBodyAnchors: mutableAnchors,
            softBodyPinVertices: mutablePinVertices);

        byte[] sourceBytesBefore = PmxWriter.ToBytes(source);
        PmxModel clone = PmxModelCloner.Clone(source);

        Assert.NotSame(source, clone);
        Assert.NotSame(source.Header, clone.Header);
        Assert.NotSame(source.Vertices[0], clone.Vertices[0]);
        Assert.NotSame(source.Materials[0], clone.Materials[0]);
        Assert.NotSame(source.Bones[0], clone.Bones[0]);
        Assert.NotSame(source.Morphs[0], clone.Morphs[0]);
        Assert.NotSame(source.DisplayFrames[0], clone.DisplayFrames[0]);
        Assert.NotSame(source.RigidBodies[0], clone.RigidBodies[0]);
        Assert.NotSame(source.Joints[0], clone.Joints[0]);
        Assert.NotSame(source.SoftBodies[0], clone.SoftBodies[0]);

        byte[] cloneBytesBeforeMutation = PmxWriter.ToBytes(clone);
        Assert.Equal(sourceBytesBefore, cloneBytesBeforeMutation);

        // Mutating caller-held lists originally passed into source must not affect clone.
        mutableTextures.Add("tex/mutated.png");
        mutableAdditionalUvs[0] = new Vector4(9f, 9f, 9f, 9f);
        mutableBoneIndices[0] = 1;
        mutableBoneWeights[0] = 0.25f;
        mutableIkLinks[0] = new PmxIkLink(1, false, Vector3.Zero, Vector3.One);
        mutableAnchors[0] = new PmxSoftBodyAnchor(1, 2, true);
        mutablePinVertices[0] = 3;

        Assert.Equal(3, clone.Textures.Count);
        Assert.Equal(new Vector4(0.1f, 0.2f, 0.3f, 0.4f), clone.Vertices[0].AdditionalUvs[0]);
        Assert.Equal(0, clone.Vertices[0].BoneIndices[0]);
        Assert.Equal(1f, clone.Vertices[0].BoneWeights[0]);
        Assert.Equal(0, clone.Bones[1].IkLinks[0].BoneIndex);
        Assert.True(clone.Bones[1].IkLinks[0].EnableLimit);
        Assert.Equal(new PmxSoftBodyAnchor(0, 0, false), clone.SoftBodies[0].Anchors[0]);
        Assert.Equal(1, clone.SoftBodies[0].PinVertexIndices[0]);
        Assert.Equal(cloneBytesBeforeMutation, PmxWriter.ToBytes(clone));
    }

    [Fact]
    public void ApplyMaterialEditPatchUpdatesAllNativeFieldsWithoutMutatingSource()
    {
        PmxModel source = CreateRichSyntheticPmxModel(version: 2.1f, encoding: PmxTextEncoding.Utf8);
        byte[] sourceBytesBefore = PmxWriter.ToBytes(source);

        var patch = new PmxMaterialEditPatch
        {
            MaterialChanges =
            [
                new PmxMaterialPropertyChange
                {
                    MaterialIndex = 0,
                    Name = "顔_微調",
                    EnglishName = "Face_Tuned",
                    Memo = "edited=true",
                    Diffuse = new Vector4(0.95f, 0.88f, 0.84f, 1.0f),
                    Alpha = 0.75f,
                    Specular = new Vector3(0.25f, 0.20f, 0.18f),
                    SpecularPower = 12.5f,
                    Ambient = new Vector3(0.45f, 0.40f, 0.38f),
                    DrawMode = PmxDrawModeFlags.BothFaces | PmxDrawModeFlags.CastSelfShadow | PmxDrawModeFlags.ReceiveSelfShadow | PmxDrawModeFlags.DrawEdge,
                    EdgeColor = new Vector4(0.15f, 0.10f, 0.12f, 0.85f),
                    EdgeSize = 0.65f,
                    TextureSlot = PmxTextureSlotChange.UsePath("tex/face_new.png"),
                    SphereTextureSlot = PmxTextureSlotChange.UseIndex(1),
                    SphereMode = PmxSphereMode.Add,
                    Toon = PmxToonChange.Common(4),
                },
                new PmxMaterialPropertyChange
                {
                    MaterialIndex = 1,
                    TextureSlot = PmxTextureSlotChange.UseIndex(-1),
                    SphereTextureSlot = PmxTextureSlotChange.Clear(),
                    SphereMode = PmxSphereMode.None,
                    Toon = PmxToonChange.Separate(PmxTextureSlotChange.UsePath("tex/toon_custom.png")),
                },
                new PmxMaterialPropertyChange
                {
                    MaterialIndex = 2,
                    TextureSlot = PmxTextureSlotChange.UsePath("tex/base.png"),
                    SphereTextureSlot = PmxTextureSlotChange.UsePath("tex/face_new.png"),
                },
            ],
        };

        PmxModel edited = patch.Apply(source);

        // Source model remains completely unmodified.
        Assert.Equal(sourceBytesBefore, PmxWriter.ToBytes(source));
        Assert.Equal("Material_0", source.Materials[0].Name);
        Assert.Equal(3, source.Textures.Count);

        // Edited model carries updated textures and deduplicates existing/newly-added paths.
        Assert.Equal(5, edited.Textures.Count);
        Assert.Equal("tex/face_new.png", edited.Textures[3]);
        Assert.Equal("tex/toon_custom.png", edited.Textures[4]);

        PmxMaterial mat0 = edited.Materials[0];
        Assert.Equal("顔_微調", mat0.Name);
        Assert.Equal("Face_Tuned", mat0.EnglishName);
        Assert.Equal("edited=true", mat0.Memo);
        Assert.Equal(new Vector4(0.95f, 0.88f, 0.84f, 0.75f), mat0.Diffuse);
        Assert.Equal(new Vector3(0.25f, 0.20f, 0.18f), mat0.Specular);
        Assert.Equal(12.5f, mat0.SpecularPower);
        Assert.Equal(new Vector3(0.45f, 0.40f, 0.38f), mat0.Ambient);
        Assert.Equal(
            PmxDrawModeFlags.BothFaces | PmxDrawModeFlags.CastSelfShadow | PmxDrawModeFlags.ReceiveSelfShadow | PmxDrawModeFlags.DrawEdge,
            mat0.DrawMode);
        Assert.Equal(new Vector4(0.15f, 0.10f, 0.12f, 0.85f), mat0.EdgeColor);
        Assert.Equal(0.65f, mat0.EdgeSize);
        Assert.Equal(3, mat0.TextureIndex);
        Assert.Equal(1, mat0.SphereTextureIndex);
        Assert.Equal(PmxSphereMode.Add, mat0.SphereMode);
        Assert.Equal(PmxToonMode.Common, mat0.ToonMode);
        Assert.Equal(4, mat0.ToonTextureIndex);

        PmxMaterial mat1 = edited.Materials[1];
        Assert.Equal(-1, mat1.TextureIndex);
        Assert.Equal(-1, mat1.SphereTextureIndex);
        Assert.Equal(PmxSphereMode.None, mat1.SphereMode);
        Assert.Equal(PmxToonMode.Separate, mat1.ToonMode);
        Assert.Equal(4, mat1.ToonTextureIndex);

        // Material 2 reused existing index 0 ("tex/base.png") and newly added index 3 ("tex/face_new.png") without duplication.
        Assert.NotSame(source.Materials[2], edited.Materials[2]);
        Assert.Equal(source.Materials[2].Diffuse, edited.Materials[2].Diffuse);
        Assert.Equal(source.Materials[2].Name, edited.Materials[2].Name);
        Assert.Equal(0, edited.Materials[2].TextureIndex);
        Assert.Equal(3, edited.Materials[2].SphereTextureIndex);

        // Full binary round-trip through PmxWriter and PmxReader.
        using var stream = new MemoryStream(PmxWriter.ToBytes(edited));
        PmxModel roundTripped = PmxReader.Read(stream);
        Assert.Equal(edited.Textures, roundTripped.Textures);
        Assert.Equal(mat0.Diffuse, roundTripped.Materials[0].Diffuse);
        Assert.Equal(mat0.DrawMode, roundTripped.Materials[0].DrawMode);
        Assert.Equal(mat0.EdgeColor, roundTripped.Materials[0].EdgeColor);
        Assert.Equal(mat0.EdgeSize, roundTripped.Materials[0].EdgeSize);
        Assert.Equal(mat0.ToonMode, roundTripped.Materials[0].ToonMode);
        Assert.Equal(mat0.ToonTextureIndex, roundTripped.Materials[0].ToonTextureIndex);
        Assert.Equal(mat1.ToonMode, roundTripped.Materials[1].ToonMode);
        Assert.Equal(mat1.ToonTextureIndex, roundTripped.Materials[1].ToonTextureIndex);
    }

    [Fact]
    public void ApplyMaterialEditPatchReordersDisplayOrderAndRemapsFacesMorphsAndSoftBodies()
    {
        PmxModel source = CreateRichSyntheticPmxModel(version: 2.1f, encoding: PmxTextEncoding.Utf8);
        byte[] sourceBytesBefore = PmxWriter.ToBytes(source);

        // Source has 3 materials with triangle slices: mat0=[F0], mat1=[F1, F2], mat2=[F3].
        // Reorder to [2, 0, 1] and simultaneously edit source material 2's Alpha and DrawMode.
        var patch = new PmxMaterialEditPatch
        {
            MaterialChanges =
            [
                new PmxMaterialPropertyChange
                {
                    MaterialIndex = 2,
                    Alpha = 0.5f,
                    DrawMode = PmxDrawModeFlags.BothFaces | PmxDrawModeFlags.VertexColor,
                },
            ],
            MaterialOrder = [2, 0, 1],
        };

        PmxModel edited = patch.Apply(source);

        // Source remains unmodified.
        Assert.Equal(sourceBytesBefore, PmxWriter.ToBytes(source));

        // Verify reordered materials.
        Assert.Equal("Material_2", edited.Materials[0].Name);
        Assert.Equal(0.5f, edited.Materials[0].Diffuse.W);
        Assert.Equal(PmxDrawModeFlags.BothFaces | PmxDrawModeFlags.VertexColor, edited.Materials[0].DrawMode);
        Assert.Equal(3, edited.Materials[0].FaceVertexCount);

        Assert.Equal("Material_0", edited.Materials[1].Name);
        Assert.Equal(3, edited.Materials[1].FaceVertexCount);

        Assert.Equal("Material_1", edited.Materials[2].Name);
        Assert.Equal(6, edited.Materials[2].FaceVertexCount);

        // Verify face slices moved with their owning materials: [F3, F0, F1, F2].
        Assert.Equal(source.Faces[3], edited.Faces[0]);
        Assert.Equal(source.Faces[0], edited.Faces[1]);
        Assert.Equal(source.Faces[1], edited.Faces[2]);
        Assert.Equal(source.Faces[2], edited.Faces[3]);

        // Verify MaterialMorph offsets remapped: old 0 -> new 1, old 2 -> new 0, -1 -> -1.
        PmxMorph materialMorph = edited.Morphs[0];
        Assert.Equal(1, materialMorph.MaterialOffsets[0].MaterialIndex);
        Assert.Equal(0, materialMorph.MaterialOffsets[1].MaterialIndex);
        Assert.Equal(-1, materialMorph.MaterialOffsets[2].MaterialIndex);

        // Verify SoftBody MaterialIndex remapped: old 2 -> new 0.
        Assert.Equal(0, edited.SoftBodies[0].MaterialIndex);

        // Verify full PMX round-trip succeeds with remapped slices and indices.
        using var stream = new MemoryStream(PmxWriter.ToBytes(edited));
        PmxModel reloaded = PmxReader.Read(stream);
        Assert.Equal(edited.Faces, reloaded.Faces);
        Assert.Equal(0, reloaded.SoftBodies[0].MaterialIndex);
        Assert.Equal(1, reloaded.Morphs[0].MaterialOffsets[0].MaterialIndex);
        Assert.Equal(0, reloaded.Morphs[0].MaterialOffsets[1].MaterialIndex);
        Assert.Equal(-1, reloaded.Morphs[0].MaterialOffsets[2].MaterialIndex);
    }

    [Fact]
    public void ApplyMaterialEditPatchWidensTextureIndexSizeWhenAddingTexturesExceedsSbyteMax()
    {
        var initialTextures = Enumerable.Range(0, 128).Select(i => $"tex/t_{i:D3}.png").ToArray();
        PmxModel source = CreateRichSyntheticPmxModel(
            version: 2.0f,
            encoding: PmxTextEncoding.Utf8,
            textures: initialTextures,
            textureIndexSize: 1);

        Assert.Equal(1, source.Header.TextureIndexSize);

        var patch = new PmxMaterialEditPatch
        {
            MaterialChanges =
            [
                new PmxMaterialPropertyChange
                {
                    MaterialIndex = 0,
                    TextureSlot = PmxTextureSlotChange.UsePath("tex/t_128_overflow.png"),
                },
            ],
        };

        PmxModel edited = patch.Apply(source);
        Assert.Equal(129, edited.Textures.Count);
        Assert.Equal(128, edited.Materials[0].TextureIndex);
        Assert.Equal(2, edited.Header.TextureIndexSize);

        using var stream = new MemoryStream(PmxWriter.ToBytes(edited));
        PmxModel reloaded = PmxReader.Read(stream);
        Assert.Equal(2, reloaded.Header.TextureIndexSize);
        Assert.Equal(128, reloaded.Materials[0].TextureIndex);
        Assert.Equal("tex/t_128_overflow.png", reloaded.Textures[128]);
    }

    [Theory]
    [InlineData(PmxTextEncoding.Utf8)]
    [InlineData(PmxTextEncoding.Utf16LittleEndian)]
    public void ApplyMaterialEditPatchPreservesUtf8AndUtf16LeRoundTrip(PmxTextEncoding encoding)
    {
        PmxModel source = CreateRichSyntheticPmxModel(version: 2.0f, encoding: encoding);
        var patch = new PmxMaterialEditPatch
        {
            MaterialChanges =
            [
                new PmxMaterialPropertyChange
                {
                    MaterialIndex = 0,
                    Name = "前髪・ハイライト",
                    EnglishName = "FrontHair_Highlight",
                    Memo = "测试备注_テスト",
                    TextureSlot = PmxTextureSlotChange.UsePath("tex/髪_diffuse.png"),
                },
            ],
        };

        PmxModel edited = patch.Apply(source);
        using var stream = new MemoryStream(PmxWriter.ToBytes(edited));
        PmxModel reloaded = PmxReader.Read(stream);

        Assert.Equal(encoding, reloaded.Header.TextEncoding);
        Assert.Equal("前髪・ハイライト", reloaded.Materials[0].Name);
        Assert.Equal("FrontHair_Highlight", reloaded.Materials[0].EnglishName);
        Assert.Equal("测试备注_テスト", reloaded.Materials[0].Memo);
        Assert.Equal("tex/髪_diffuse.png", reloaded.Textures[reloaded.Materials[0].TextureIndex]);
    }

    [Fact]
    public void ApplyMaterialEditPatchRejectsIllegalNumericAndColorParameters()
    {
        PmxModel source = CreateRichSyntheticPmxModel(version: 2.0f, encoding: PmxTextEncoding.Utf8);
        byte[] snapshot = PmxWriter.ToBytes(source);

        PmxMaterialPropertyChange[] invalidChanges =
        [
            new() { MaterialIndex = 0, Diffuse = new Vector4(float.NaN, 1f, 1f, 1f) },
            new() { MaterialIndex = 0, Diffuse = new Vector4(-0.1f, 1f, 1f, 1f) },
            new() { MaterialIndex = 0, Diffuse = new Vector4(1f, 1f, 1f, 1.5f) },
            new() { MaterialIndex = 0, Alpha = -0.01f },
            new() { MaterialIndex = 0, Alpha = 1.01f },
            new() { MaterialIndex = 0, Alpha = float.PositiveInfinity },
            new() { MaterialIndex = 0, Specular = new Vector3(-0.01f, 0f, 0f) },
            new() { MaterialIndex = 0, Specular = new Vector3(float.PositiveInfinity, 0f, 0f) },
            new() { MaterialIndex = 0, SpecularPower = -1f },
            new() { MaterialIndex = 0, SpecularPower = float.NaN },
            new() { MaterialIndex = 0, Ambient = new Vector3(0f, -0.5f, 0f) },
            new() { MaterialIndex = 0, EdgeColor = new Vector4(0f, 0f, 0f, -0.1f) },
            new() { MaterialIndex = 0, EdgeColor = new Vector4(0f, 0f, 0f, 1.2f) },
            new() { MaterialIndex = 0, EdgeSize = -0.5f },
            new() { MaterialIndex = 0, EdgeSize = float.NegativeInfinity },
            new() { MaterialIndex = 0, SphereMode = (PmxSphereMode)99 },
        ];

        foreach (PmxMaterialPropertyChange invalid in invalidChanges)
        {
            var patch = new PmxMaterialEditPatch { MaterialChanges = [invalid] };
            Assert.ThrowsAny<ArgumentException>(() => patch.Apply(source));
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => PmxToonChange.Common(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => PmxToonChange.Common(10));
        Assert.Throws<ArgumentOutOfRangeException>(() => PmxTextureSlotChange.UseIndex(-2));
        Assert.Equal(snapshot, PmxWriter.ToBytes(source));
    }

    [Fact]
    public void ApplyMaterialEditPatchRejectsPmx21FlagsOnPmx20AndIllegalIndicesOrderOrPaths()
    {
        PmxModel pmx20 = CreateRichSyntheticPmxModel(version: 2.0f, encoding: PmxTextEncoding.Utf8);
        byte[] snapshot = PmxWriter.ToBytes(pmx20);

        // PMX 2.1-only draw mode flags rejected on PMX 2.0.
        Assert.Throws<ArgumentException>(() => new PmxMaterialEditPatch
        {
            MaterialChanges = [new() { MaterialIndex = 0, DrawMode = PmxDrawModeFlags.VertexColor }],
        }.Apply(pmx20));

        // Out-of-range and duplicate material indices.
        Assert.Throws<ArgumentOutOfRangeException>(() => new PmxMaterialEditPatch
        {
            MaterialChanges = [new() { MaterialIndex = -1, Alpha = 0.5f }],
        }.Apply(pmx20));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PmxMaterialEditPatch
        {
            MaterialChanges = [new() { MaterialIndex = 3, Alpha = 0.5f }],
        }.Apply(pmx20));
        Assert.Throws<ArgumentException>(() => new PmxMaterialEditPatch
        {
            MaterialChanges =
            [
                new() { MaterialIndex = 0, Alpha = 0.5f },
                new() { MaterialIndex = 0, EdgeSize = 1f },
            ],
        }.Apply(pmx20));

        // Out-of-range existing texture index.
        Assert.Throws<ArgumentOutOfRangeException>(() => new PmxMaterialEditPatch
        {
            MaterialChanges = [new() { MaterialIndex = 0, TextureSlot = PmxTextureSlotChange.UseIndex(99) }],
        }.Apply(pmx20));

        // Unsafe texture paths (traversal, mid-path traversal, ADS colon, rooted, drive-qualified, NUL, trailing separator).
        string[] badPaths =
        [
            "../outside.png",
            "tex/../../outside.png",
            "tex/sub/../base.png",
            "a/b/../c.png",
            "tex/base.png:ads",
            "/rooted/tex.png",
            "\\rooted\\tex.png",
            "Z:drive.png",
            "tex/null\0char.png",
            "tex/folder/",
        ];
        foreach (string badPath in badPaths)
        {
            Assert.Throws<ArgumentException>(() => new PmxMaterialEditPatch
            {
                MaterialChanges = [new() { MaterialIndex = 0, TextureSlot = PmxTextureSlotChange.UsePath(badPath) }],
            }.Apply(pmx20));
        }

        // Exporter dependency inspection also classifies ADS colons and mid-path '..' as InvalidPath.
        PmxModel badTexModel = CreateRichSyntheticPmxModel(
            version: 2.0f,
            encoding: PmxTextEncoding.Utf8,
            textures: ["tex/base.png:ads", "tex/sub/../base.png"]);
        PmxTextureDependencyReport invalidTexReport = PmxCharacterAssetExporter.InspectDependencies(badTexModel, sourceModelDirectory: null);
        Assert.Equal(2, invalidTexReport.InvalidDependencies.Count);
        Assert.All(invalidTexReport.Dependencies, item => Assert.Equal(PmxTextureDependencyStatus.InvalidPath, item.Status));

        // Unpaired UTF-16 surrogate and NUL text rejected.
        Assert.Throws<ArgumentException>(() => new PmxMaterialEditPatch
        {
            MaterialChanges = [new() { MaterialIndex = 0, Name = "bad\uD800surrogate" }],
        }.Apply(pmx20));
        Assert.Throws<ArgumentException>(() => new PmxMaterialEditPatch
        {
            MaterialChanges = [new() { MaterialIndex = 0, Memo = "bad\0memo" }],
        }.Apply(pmx20));

        // Invalid material display-order permutations.
        Assert.Throws<ArgumentException>(() => new PmxMaterialEditPatch { MaterialOrder = [0, 1] }.Apply(pmx20));
        Assert.Throws<ArgumentException>(() => new PmxMaterialEditPatch { MaterialOrder = [0, 0, 1] }.Apply(pmx20));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PmxMaterialEditPatch { MaterialOrder = [0, 1, 5] }.Apply(pmx20));

        // Unsupported Header.TextEncoding enum value rejected by Validate and Apply.
        PmxModel badEncodingModel = PmxModelCloner.CloneWith(
            pmx20,
            header: new PmxHeader
            {
                Version = pmx20.Header.Version,
                HeaderDataSize = pmx20.Header.HeaderDataSize,
                TextEncoding = (PmxTextEncoding)99,
                AdditionalUvCount = pmx20.Header.AdditionalUvCount,
                VertexIndexSize = pmx20.Header.VertexIndexSize,
                TextureIndexSize = pmx20.Header.TextureIndexSize,
                MaterialIndexSize = pmx20.Header.MaterialIndexSize,
                BoneIndexSize = pmx20.Header.BoneIndexSize,
                MorphIndexSize = pmx20.Header.MorphIndexSize,
                RigidBodyIndexSize = pmx20.Header.RigidBodyIndexSize,
            });
        var noopPatch = new PmxMaterialEditPatch();
        Assert.Throws<ArgumentException>(() => noopPatch.Validate(badEncodingModel));
        Assert.Throws<ArgumentException>(() => noopPatch.Apply(badEncodingModel));

        // Malformed source models fail consistently in Validate before Apply.
        PmxModel nullMaterialModel = new()
        {
            Header = pmx20.Header,
            Name = pmx20.Name,
            EnglishName = pmx20.EnglishName,
            Comment = pmx20.Comment,
            EnglishComment = pmx20.EnglishComment,
            Vertices = pmx20.Vertices,
            Faces = pmx20.Faces,
            Textures = pmx20.Textures,
            Materials = [pmx20.Materials[0], null!, pmx20.Materials[2]],
            Bones = pmx20.Bones,
            Morphs = pmx20.Morphs,
            DisplayFrames = pmx20.DisplayFrames,
            RigidBodies = pmx20.RigidBodies,
            Joints = pmx20.Joints,
            SoftBodies = pmx20.SoftBodies,
        };
        Assert.Throws<ArgumentException>(() => noopPatch.Validate(nullMaterialModel));

        PmxModel pmx21 = CreateRichSyntheticPmxModel(version: 2.1f, encoding: PmxTextEncoding.Utf8);
        PmxModel badSoftBodyIndexModel = PmxModelCloner.CloneWith(
            pmx21,
            softBodies:
            [
                new PmxSoftBody
                {
                    Name = pmx21.SoftBodies[0].Name,
                    EnglishName = pmx21.SoftBodies[0].EnglishName,
                    Type = pmx21.SoftBodies[0].Type,
                    MaterialIndex = 99,
                    Group = pmx21.SoftBodies[0].Group,
                    CollisionGroup = pmx21.SoftBodies[0].CollisionGroup,
                    Flags = pmx21.SoftBodies[0].Flags,
                    BLinkLength = pmx21.SoftBodies[0].BLinkLength,
                    ClusterCount = pmx21.SoftBodies[0].ClusterCount,
                    TotalMass = pmx21.SoftBodies[0].TotalMass,
                    CollisionMargin = pmx21.SoftBodies[0].CollisionMargin,
                    AeroModel = pmx21.SoftBodies[0].AeroModel,
                    Config = pmx21.SoftBodies[0].Config,
                    ClusterConfig = pmx21.SoftBodies[0].ClusterConfig,
                    Iterations = pmx21.SoftBodies[0].Iterations,
                    MaterialConfig = pmx21.SoftBodies[0].MaterialConfig,
                    Anchors = pmx21.SoftBodies[0].Anchors,
                    PinVertexIndices = pmx21.SoftBodies[0].PinVertexIndices,
                },
            ]);
        var reorderPatch = new PmxMaterialEditPatch { MaterialOrder = [2, 0, 1] };
        Assert.Throws<ArgumentOutOfRangeException>(() => reorderPatch.Validate(badSoftBodyIndexModel));

        Assert.Equal(snapshot, PmxWriter.ToBytes(pmx20));
    }

    [Fact]
    public void ExportWritesEditedPmxReadsBackIdenticalAndKeepsOriginalDiskSha256Unchanged()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            string sourceDir = Path.Combine(tempRoot, "source-char");
            string exportDir = Path.Combine(tempRoot, "exported-char");
            Directory.CreateDirectory(Path.Combine(sourceDir, "tex"));

            string texBasePath = Path.Combine(sourceDir, "tex", "base.png");
            string texSpaPath = Path.Combine(sourceDir, "tex", "spa.spa");
            string texToonPath = Path.Combine(sourceDir, "tex", "toon.png");
            byte[] texBaseBytes = [0x89, 0x50, 0x4E, 0x47, 0x01, 0x02, 0x03];
            byte[] texSpaBytes = [0x42, 0x4D, 0x10, 0x20, 0x30];
            byte[] texToonBytes = [0x89, 0x50, 0x4E, 0x47, 0xAA, 0xBB];
            File.WriteAllBytes(texBasePath, texBaseBytes);
            File.WriteAllBytes(texSpaPath, texSpaBytes);
            File.WriteAllBytes(texToonPath, texToonBytes);

            PmxModel originalModel = CreateRichSyntheticPmxModel(version: 2.1f, encoding: PmxTextEncoding.Utf8);
            string sourcePmxPath = Path.Combine(sourceDir, "character.pmx");
            File.WriteAllBytes(sourcePmxPath, PmxWriter.ToBytes(originalModel));

            string sourcePmxShaBefore = Sha256Hex(sourcePmxPath);
            string texBaseShaBefore = Sha256Hex(texBasePath);

            PmxModel loadedFromDisk = PmxReader.Read(sourcePmxPath);
            PmxModel editedModel = new PmxMaterialEditPatch
            {
                MaterialChanges =
                [
                    new PmxMaterialPropertyChange
                    {
                        MaterialIndex = 0,
                        Diffuse = new Vector4(0.8f, 0.7f, 0.6f, 0.9f),
                        EdgeSize = 1.25f,
                        DrawMode = PmxDrawModeFlags.BothFaces | PmxDrawModeFlags.DrawEdge,
                        Toon = PmxToonChange.Common(2),
                    },
                ],
                MaterialOrder = [1, 2, 0],
            }.Apply(loadedFromDisk);

            string outputPmxPath = Path.Combine(exportDir, "character_edited.pmx");
            PmxCharacterExportResult result = PmxCharacterAssetExporter.Export(
                editedModel,
                outputPmxPath,
                new PmxCharacterExportOptions
                {
                    SourceModelDirectory = sourceDir,
                    ProtectedSourcePaths = [sourcePmxPath, texBasePath],
                    CopyDependencies = true,
                    FailOnMissingDependencies = true,
                },
                TestContext.Current.CancellationToken);

            Assert.True(result.ReadBackVerified);
            Assert.True(result.BytesWritten > 0);
            Assert.Equal(Path.GetFullPath(outputPmxPath), result.OutputPath);
            Assert.Equal(Sha256Hex(outputPmxPath), result.OutputSha256);
            Assert.Empty(result.Diagnostics);
            Assert.Equal(3, result.CopiedRelativeTexturePaths.Count);

            // Original source PMX and texture bytes on disk have exact zero-byte SHA-256 change.
            Assert.Equal(sourcePmxShaBefore, Sha256Hex(sourcePmxPath));
            Assert.Equal(texBaseShaBefore, Sha256Hex(texBasePath));

            // Copied textures match source bytes exactly.
            Assert.Equal(texBaseShaBefore, Sha256Hex(Path.Combine(exportDir, "tex", "base.png")));

            // Independent PmxReader round-trip confirms edited properties and reordered slices.
            PmxModel reloadedExport = PmxReader.Read(outputPmxPath);
            Assert.Equal("Material_1", reloadedExport.Materials[0].Name);
            Assert.Equal("Material_2", reloadedExport.Materials[1].Name);
            Assert.Equal("Material_0", reloadedExport.Materials[2].Name);
            Assert.Equal(new Vector4(0.8f, 0.7f, 0.6f, 0.9f), reloadedExport.Materials[2].Diffuse);
            Assert.Equal(1.25f, reloadedExport.Materials[2].EdgeSize);
            Assert.Equal(PmxToonMode.Common, reloadedExport.Materials[2].ToonMode);
            Assert.Equal(2, reloadedExport.Materials[2].ToonTextureIndex);
            Assert.Empty(Directory.GetFiles(exportDir, "*.tmp"));
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Fact]
    public void MaterialPatchIntegratesWithStructureEditEngineHistoryAndExportsVerifiedPmxToDisk()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            string sourceDir = Path.Combine(tempRoot, "src");
            string exportDir = Path.Combine(tempRoot, "out");
            Directory.CreateDirectory(Path.Combine(sourceDir, "tex"));

            string texBasePath = Path.Combine(sourceDir, "tex", "base.png");
            string texSpaPath = Path.Combine(sourceDir, "tex", "spa.spa");
            string texToonPath = Path.Combine(sourceDir, "tex", "toon.png");
            string texAltPath = Path.Combine(sourceDir, "tex", "alt_face.png");
            File.WriteAllBytes(texBasePath, [0x89, 0x50, 0x4E, 0x47, 0x10, 0x20]);
            File.WriteAllBytes(texSpaPath, [0x42, 0x4D, 0x30, 0x40]);
            File.WriteAllBytes(texToonPath, [0x89, 0x50, 0x4E, 0x47, 0x50, 0x60]);
            File.WriteAllBytes(texAltPath, [0x89, 0x50, 0x4E, 0x47, 0x70, 0x80, 0x90]);

            PmxModel initial = CreateRichSyntheticPmxModel(version: 2.1f, encoding: PmxTextEncoding.Utf8);
            string sourcePmxPath = Path.Combine(sourceDir, "source.pmx");
            byte[] originalBytes = PmxWriter.ToBytes(initial);
            File.WriteAllBytes(sourcePmxPath, originalBytes);
            string sourceShaBefore = Sha256Hex(sourcePmxPath);

            PmxModel loaded = PmxReader.Read(sourcePmxPath);
            PmxStructureEditHistory history = PmxStructureEditHistory.Create(loaded);

            IPmxStructurePatch[] compositeBatch =
            [
                new PmxBoneEditPatch
                {
                    BoneChanges =
                    [
                        new PmxBoneChange
                        {
                            BoneIndex = 0,
                            EnglishName = "Root_Edited",
                        },
                    ],
                },
                new PmxMaterialEditPatch
                {
                    MaterialChanges =
                    [
                        new PmxMaterialPropertyChange
                        {
                            MaterialIndex = 0,
                            Name = "Face_Unified",
                            Diffuse = new Vector4(0.92f, 0.85f, 0.80f, 0.95f),
                            TextureSlot = PmxTextureSlotChange.UsePath("tex/alt_face.png"),
                            Toon = PmxToonChange.Common(3),
                        },
                    ],
                    MaterialOrder = [2, 0, 1],
                },
            ];

            PmxStructureEditHistory applied = history.ApplyBatch(compositeBatch);
            Assert.True(applied.CanUndo);
            Assert.False(applied.CanRedo);

            // Undo restores byte-identical original PMX, and Redo restores exact edited bytes.
            PmxStructureEditHistory undone = applied.Undo();
            Assert.Equal(originalBytes, PmxWriter.ToBytes(undone.Current));

            PmxStructureEditHistory redone = undone.Redo();
            byte[] editedBytes = PmxWriter.ToBytes(applied.Current);
            Assert.Equal(editedBytes, PmxWriter.ToBytes(redone.Current));

            // Export final edited model via PmxCharacterAssetExporter and independently read back from disk.
            string exportedPmxPath = Path.Combine(exportDir, "unified_edited.pmx");
            PmxCharacterExportResult exportResult = PmxCharacterAssetExporter.Export(
                redone.Current,
                exportedPmxPath,
                new PmxCharacterExportOptions
                {
                    SourceModelDirectory = sourceDir,
                    ProtectedSourcePaths = [sourcePmxPath, texAltPath],
                    CopyDependencies = true,
                    FailOnMissingDependencies = true,
                },
                TestContext.Current.CancellationToken);

            Assert.True(exportResult.ReadBackVerified);
            Assert.Empty(exportResult.Diagnostics);
            Assert.Equal(Sha256Hex(exportedPmxPath), exportResult.OutputSha256);
            Assert.Equal(sourceShaBefore, Sha256Hex(sourcePmxPath));
            Assert.Contains("tex/alt_face.png", exportResult.CopiedRelativeTexturePaths);
            Assert.Equal(Sha256Hex(texAltPath), Sha256Hex(Path.Combine(exportDir, "tex", "alt_face.png")));

            PmxModel diskReloaded = PmxReader.Read(exportedPmxPath);
            Assert.Equal("Root_Edited", diskReloaded.Bones[0].EnglishName);
            Assert.Equal("Material_2", diskReloaded.Materials[0].Name);
            Assert.Equal("Face_Unified", diskReloaded.Materials[1].Name);
            Assert.Equal("Material_1", diskReloaded.Materials[2].Name);
            Assert.Equal(new Vector4(0.92f, 0.85f, 0.80f, 0.95f), diskReloaded.Materials[1].Diffuse);
            Assert.Equal("tex/alt_face.png", diskReloaded.Textures[diskReloaded.Materials[1].TextureIndex]);
            Assert.Equal(PmxToonMode.Common, diskReloaded.Materials[1].ToonMode);
            Assert.Equal(3, diskReloaded.Materials[1].ToonTextureIndex);
            Assert.Equal(0, diskReloaded.SoftBodies[0].MaterialIndex);
            Assert.Equal(1, diskReloaded.Morphs[0].MaterialOffsets[0].MaterialIndex);
            Assert.Equal(0, diskReloaded.Morphs[0].MaterialOffsets[1].MaterialIndex);
            Assert.Empty(Directory.GetFiles(exportDir, "*.tmp"));
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Fact]
    public void ExportBlocksOverwritingProtectedSourceFileEvenWhenAllowOverwriteIsTrue()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            string sourceDir = Path.Combine(tempRoot, "src");
            string subDir = Path.Combine(sourceDir, "nested");
            Directory.CreateDirectory(subDir);

            PmxModel originalModel = CreateRichSyntheticPmxModel(version: 2.0f, encoding: PmxTextEncoding.Utf8);
            string sourcePmxPath = Path.Combine(sourceDir, "protected.pmx");
            File.WriteAllBytes(sourcePmxPath, PmxWriter.ToBytes(originalModel));
            string shaBefore = Sha256Hex(sourcePmxPath);

            PmxModel editedModel = new PmxMaterialEditPatch
            {
                MaterialChanges = [new() { MaterialIndex = 0, Alpha = 0.25f }],
            }.Apply(originalModel);

            var options = new PmxCharacterExportOptions
            {
                SourceModelDirectory = sourceDir,
                ProtectedSourcePaths = [sourcePmxPath],
                AllowOverwriteExistingOutput = true,
            };

            // Direct match must be blocked.
            Assert.Throws<InvalidOperationException>(() =>
                PmxCharacterAssetExporter.Export(editedModel, sourcePmxPath, options, TestContext.Current.CancellationToken));

            // Relative traversal aliasing the same protected file must also be blocked.
            string aliasedPath = Path.Combine(subDir, "..", "protected.pmx");
            Assert.Throws<InvalidOperationException>(() =>
                PmxCharacterAssetExporter.Export(editedModel, aliasedPath, options, TestContext.Current.CancellationToken));

            if (OperatingSystem.IsWindows())
            {
                string caseVariantPath = Path.Combine(sourceDir, "PROTECTED.PMX");
                Assert.Throws<InvalidOperationException>(() =>
                    PmxCharacterAssetExporter.Export(editedModel, caseVariantPath, options, TestContext.Current.CancellationToken));
            }

            Assert.Equal(shaBefore, Sha256Hex(sourcePmxPath));
            Assert.Empty(Directory.GetFiles(sourceDir, "*.tmp"));
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Fact]
    public void ExportHonorsAllowOverwriteFlagForNonProtectedDestination()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            PmxModel modelA = CreateRichSyntheticPmxModel(version: 2.0f, encoding: PmxTextEncoding.Utf8);
            PmxModel modelB = new PmxMaterialEditPatch
            {
                MaterialChanges = [new() { MaterialIndex = 0, EdgeSize = 3.5f }],
            }.Apply(modelA);

            string outputPath = Path.Combine(tempRoot, "out.pmx");
            PmxCharacterExportResult first = PmxCharacterAssetExporter.Export(modelA, outputPath, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(first.ReadBackVerified);

            // Default AllowOverwriteExistingOutput=false refuses replacing existing file.
            Assert.Throws<IOException>(() => PmxCharacterAssetExporter.Export(modelB, outputPath, cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(first.OutputSha256, Sha256Hex(outputPath));

            // Explicit AllowOverwriteExistingOutput=true succeeds for non-protected output.
            PmxCharacterExportResult second = PmxCharacterAssetExporter.Export(
                modelB,
                outputPath,
                new PmxCharacterExportOptions { AllowOverwriteExistingOutput = true },
                TestContext.Current.CancellationToken);

            Assert.True(second.ReadBackVerified);
            Assert.NotEqual(first.OutputSha256, second.OutputSha256);
            Assert.Equal(3.5f, PmxReader.Read(outputPath).Materials[0].EdgeSize);
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Fact]
    public void MaterialOnlyExportKeepsSharedBindingsAndIgnoresDisabledSphereAndUnusedSlots()
    {
        var token = TestContext.Current.CancellationToken;
        var source = CreateRichSyntheticPmxModel(2.1f, PmxTextEncoding.Utf8,
            ["base.png", "shared.png", "toon.png", "off.spa", "idle.png"]);
        var model = new PmxMaterialEditPatch
        {
            MaterialChanges =
            [
                new() { MaterialIndex = 0, SphereMode = PmxSphereMode.None },
                new() { MaterialIndex = 2, SphereTextureSlot = PmxTextureSlotChange.UseIndex(3) }
            ]
        }.Apply(source);
        Assert.Equal(1, model.Materials[0].SphereTextureIndex);
        Assert.Equal(3, model.Materials[2].SphereTextureIndex);
        string directory = CreateTempDirectory();
        try
        {
            foreach (string name in model.Textures) File.WriteAllBytes(Path.Combine(directory, name), [1, 2]);
            var options = new PmxCharacterExportOptions
            {
                SourceModelDirectory = directory, CopyDependencies = true, FailOnMissingDependencies = true
            };
            var all = PmxCharacterAssetExporter.Export(model, Path.Combine(directory, "all", "model.pmx"), options, token);
            Assert.Equal(5, all.CopiedRelativeTexturePaths.Count);
            var active = options with { MaterialTexturesOnly = true };
            File.Delete(Path.Combine(directory, "off.spa"));
            string output = Path.Combine(directory, "active", "model.pmx");
            var result = PmxCharacterAssetExporter.Export(model, output, active, token);
            Assert.Equal(new[] { 0, 1, 2 }, result.DependencyReport.Dependencies.Select(d => d.TextureIndex));
            Assert.Equal(PmxTextureSlotUsage.Diffuse, result.DependencyReport.Dependencies[1].Usage);
            Assert.Equal(PmxTextureSlotUsage.SeparateToon, result.DependencyReport.Dependencies[2].Usage);
            Assert.Equal(3, result.CopiedRelativeTexturePaths.Count);
            Assert.Equal(new[] { "base.png", "shared.png", "toon.png", "", "" }, PmxReader.Read(output).Textures);
            Assert.Equal("off.spa", model.Textures[3]);
            File.Delete(Path.Combine(directory, "toon.png"));
            string failed = Path.Combine(directory, "missing", "model.pmx");
            Assert.Throws<InvalidOperationException>(() => PmxCharacterAssetExporter.Export(model, failed, active, token));
            Assert.False(File.Exists(failed));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void ExportInspectsDependencyTexturesReportsDiagnosticsAndRespectsFailOnMissing()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            string sourceDir = Path.Combine(tempRoot, "src");
            string exportDir = Path.Combine(tempRoot, "out");
            Directory.CreateDirectory(Path.Combine(sourceDir, "tex"));
            File.WriteAllBytes(Path.Combine(sourceDir, "tex", "present.png"), [1, 2, 3, 4]);

            // Textures: 0 present (referenced), 1 missing (referenced), 2 invalid traversal (referenced), 3 missing (unreferenced).
            PmxModel model = CreateRichSyntheticPmxModel(
                version: 2.0f,
                encoding: PmxTextEncoding.Utf8,
                textures: ["tex/present.png", "tex/missing_ref.png", "../outside.png", "tex/missing_unused.png"]);

            string blockedOutputPath = Path.Combine(exportDir, "blocked.pmx");
            Assert.Throws<InvalidOperationException>(() => PmxCharacterAssetExporter.Export(
                model,
                blockedOutputPath,
                new PmxCharacterExportOptions
                {
                    SourceModelDirectory = sourceDir,
                    FailOnMissingDependencies = true,
                },
                TestContext.Current.CancellationToken));
            Assert.False(File.Exists(blockedOutputPath));

            string tolerantOutputPath = Path.Combine(exportDir, "exported.pmx");
            PmxCharacterExportResult result = PmxCharacterAssetExporter.Export(
                model,
                tolerantOutputPath,
                new PmxCharacterExportOptions
                {
                    SourceModelDirectory = sourceDir,
                    CopyDependencies = true,
                    FailOnMissingDependencies = false,
                },
                TestContext.Current.CancellationToken);

            Assert.True(result.ReadBackVerified);
            Assert.True(result.DependencyReport.HasMissingOrInvalid);
            Assert.True(result.DependencyReport.HasReferencedMissingOrInvalid);
            Assert.Equal(4, result.DependencyReport.Dependencies.Count);
            Assert.Equal(PmxTextureDependencyStatus.Present, result.DependencyReport.Dependencies[0].Status);
            Assert.Equal(PmxTextureDependencyStatus.Missing, result.DependencyReport.Dependencies[1].Status);
            Assert.Equal(PmxTextureDependencyStatus.InvalidPath, result.DependencyReport.Dependencies[2].Status);
            Assert.Equal(PmxTextureDependencyStatus.Missing, result.DependencyReport.Dependencies[3].Status);
            Assert.Equal(2, result.DependencyReport.MissingDependencies.Count);
            Assert.Single(result.DependencyReport.InvalidDependencies);
            Assert.Equal(3, result.Diagnostics.Count);
            Assert.Collection(
                result.Diagnostics,
                diag =>
                {
                    Assert.Equal(1, diag.TextureIndex);
                    Assert.Equal(PmxTextureDependencyStatus.Missing, diag.Status);
                    Assert.True(diag.IsReferencedByMaterial);
                    Assert.False(string.IsNullOrWhiteSpace(diag.Message));
                },
                diag =>
                {
                    Assert.Equal(2, diag.TextureIndex);
                    Assert.Equal(PmxTextureDependencyStatus.InvalidPath, diag.Status);
                    Assert.True(diag.IsReferencedByMaterial);
                    Assert.False(string.IsNullOrWhiteSpace(diag.Message));
                },
                diag =>
                {
                    Assert.Equal(3, diag.TextureIndex);
                    Assert.Equal(PmxTextureDependencyStatus.Missing, diag.Status);
                    Assert.False(diag.IsReferencedByMaterial);
                    Assert.False(string.IsNullOrWhiteSpace(diag.Message));
                });

            PmxTextureDependencyItem missingRef = Assert.Single(
                result.DependencyReport.MissingDependencies,
                item => item.TextureIndex == 1);
            Assert.True(missingRef.IsReferencedByMaterial);

            PmxTextureDependencyItem missingUnused = Assert.Single(
                result.DependencyReport.MissingDependencies,
                item => item.TextureIndex == 3);
            Assert.False(missingUnused.IsReferencedByMaterial);

            Assert.Equal(["tex/present.png"], result.CopiedRelativeTexturePaths);
            Assert.True(File.Exists(Path.Combine(exportDir, "tex", "present.png")));
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Fact]
    public void ExportDetectsSameDestinationDifferentContentTextureCollisionAndSkipsSameSourceFile()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            string sourceDir = Path.Combine(tempRoot, "src");
            string exportDir = Path.Combine(tempRoot, "out");
            Directory.CreateDirectory(Path.Combine(sourceDir, "tex"));
            Directory.CreateDirectory(Path.Combine(exportDir, "tex"));

            string srcTex = Path.Combine(sourceDir, "tex", "base.png");
            File.WriteAllBytes(srcTex, [0x01, 0x02, 0x03]);
            File.WriteAllBytes(Path.Combine(sourceDir, "tex", "spa.spa"), [0x04, 0x05]);
            File.WriteAllBytes(Path.Combine(sourceDir, "tex", "toon.png"), [0x06, 0x07]);

            // Pre-populate destination texture with DIFFERENT content.
            string conflictingDestTex = Path.Combine(exportDir, "tex", "base.png");
            File.WriteAllBytes(conflictingDestTex, [0xFF, 0xEE, 0xDD]);
            string conflictingShaBefore = Sha256Hex(conflictingDestTex);

            PmxModel model = CreateRichSyntheticPmxModel(version: 2.0f, encoding: PmxTextEncoding.Utf8);
            string collisionOutputPmx = Path.Combine(exportDir, "collision.pmx");

            // Same-destination different-content collision must fail before publishing PMX or overwriting texture.
            Assert.Throws<InvalidOperationException>(() => PmxCharacterAssetExporter.Export(
                model,
                collisionOutputPmx,
                new PmxCharacterExportOptions
                {
                    SourceModelDirectory = sourceDir,
                    CopyDependencies = true,
                    AllowOverwriteExistingOutput = false,
                },
                TestContext.Current.CancellationToken));
            Assert.False(File.Exists(collisionOutputPmx));
            Assert.Equal(conflictingShaBefore, Sha256Hex(conflictingDestTex));

            // With AllowOverwriteExistingOutput=true, non-protected conflicting destination texture is replaced cleanly.
            string overwriteOutputPmx = Path.Combine(exportDir, "overwrite_allowed.pmx");
            PmxCharacterExportResult overwriteResult = PmxCharacterAssetExporter.Export(
                model,
                overwriteOutputPmx,
                new PmxCharacterExportOptions
                {
                    SourceModelDirectory = sourceDir,
                    CopyDependencies = true,
                    AllowOverwriteExistingOutput = true,
                },
                TestContext.Current.CancellationToken);
            Assert.True(overwriteResult.ReadBackVerified);
            Assert.Equal(Sha256Hex(srcTex), Sha256Hex(conflictingDestTex));
            Assert.Contains("tex/base.png", overwriteResult.CopiedRelativeTexturePaths);

            // Re-exporting when destination textures already exist with identical content skips redundant writes idempotently.
            string idempotentOutputPmx = Path.Combine(exportDir, "idempotent.pmx");
            PmxCharacterExportResult idempotentResult = PmxCharacterAssetExporter.Export(
                model,
                idempotentOutputPmx,
                new PmxCharacterExportOptions
                {
                    SourceModelDirectory = sourceDir,
                    CopyDependencies = true,
                    AllowOverwriteExistingOutput = false,
                },
                TestContext.Current.CancellationToken);
            Assert.True(idempotentResult.ReadBackVerified);
            Assert.Empty(idempotentResult.CopiedRelativeTexturePaths);

            // Exporting a new PMX into the SAME source directory skips copying textures onto themselves without touching source bytes.
            string srcTexShaBefore = Sha256Hex(srcTex);
            string siblingOutputPmx = Path.Combine(sourceDir, "character_copy.pmx");
            PmxCharacterExportResult siblingResult = PmxCharacterAssetExporter.Export(
                model,
                siblingOutputPmx,
                new PmxCharacterExportOptions
                {
                    SourceModelDirectory = sourceDir,
                    ProtectedSourcePaths = [srcTex],
                    CopyDependencies = true,
                },
                TestContext.Current.CancellationToken);

            Assert.True(siblingResult.ReadBackVerified);
            Assert.Empty(siblingResult.CopiedRelativeTexturePaths);
            Assert.Equal(srcTexShaBefore, Sha256Hex(srcTex));
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Fact]
    public void ExportBlocksOverwritingProtectedSourceThroughParentDirectoryJunctionAndExtendedPrefix()
    {
        string tempRoot = CreateTempDirectory();
        string? junctionDir = null;
        string? nestedJunctionOuter = null;
        try
        {
            string realSourceDir = Path.Combine(tempRoot, "real-source");
            string realTexDir = Path.Combine(realSourceDir, "tex");
            string otherSourceDir = Path.Combine(tempRoot, "other-source");
            string otherTexDir = Path.Combine(otherSourceDir, "tex");
            Directory.CreateDirectory(realTexDir);
            Directory.CreateDirectory(otherTexDir);

            string protectedPmxPath = Path.Combine(realSourceDir, "protected.pmx");
            string protectedTexPath = Path.Combine(realTexDir, "base.png");
            File.WriteAllBytes(protectedTexPath, [0x89, 0x50, 0x4E, 0x47, 0x11, 0x22, 0x33]);
            File.WriteAllBytes(Path.Combine(realTexDir, "spa.spa"), [0x04, 0x05]);
            File.WriteAllBytes(Path.Combine(realTexDir, "toon.png"), [0x06, 0x07]);

            File.WriteAllBytes(Path.Combine(otherTexDir, "base.png"), [0xDE, 0xAD, 0xBE, 0xEF]);
            File.WriteAllBytes(Path.Combine(otherTexDir, "spa.spa"), [0x04, 0x05]);
            File.WriteAllBytes(Path.Combine(otherTexDir, "toon.png"), [0x06, 0x07]);

            PmxModel originalModel = CreateRichSyntheticPmxModel(version: 2.0f, encoding: PmxTextEncoding.Utf8);
            File.WriteAllBytes(protectedPmxPath, PmxWriter.ToBytes(originalModel));

            string protectedPmxShaBefore = Sha256Hex(protectedPmxPath);
            string protectedTexShaBefore = Sha256Hex(protectedTexPath);

            PmxModel editedModel = new PmxMaterialEditPatch
            {
                MaterialChanges = [new() { MaterialIndex = 0, Alpha = 0.35f }],
            }.Apply(originalModel);

            junctionDir = Path.Combine(tempRoot, "junction-link");
            CreateDirectoryLinkOrJunction(junctionDir, realSourceDir);

            nestedJunctionOuter = Path.Combine(tempRoot, "nested-junction");
            CreateDirectoryLinkOrJunction(nestedJunctionOuter, junctionDir);

            // 1) Exporting through an NTFS directory junction / directory symlink to a protected .pmx must fail even when AllowOverwriteExistingOutput=true.
            string viaJunctionPmx = Path.Combine(junctionDir, "protected.pmx");
            Assert.Throws<InvalidOperationException>(() => PmxCharacterAssetExporter.Export(
                editedModel,
                viaJunctionPmx,
                new PmxCharacterExportOptions
                {
                    SourceModelDirectory = realSourceDir,
                    ProtectedSourcePaths = [protectedPmxPath],
                    AllowOverwriteExistingOutput = true,
                },
                TestContext.Current.CancellationToken));

            // 2) Reverse direction: protected path registered via junction, export targets the real path.
            Assert.Throws<InvalidOperationException>(() => PmxCharacterAssetExporter.Export(
                editedModel,
                protectedPmxPath,
                new PmxCharacterExportOptions
                {
                    SourceModelDirectory = realSourceDir,
                    ProtectedSourcePaths = [viaJunctionPmx],
                    AllowOverwriteExistingOutput = true,
                },
                TestContext.Current.CancellationToken));

            // 3) Multi-hop nested directory junction must also be blocked.
            string viaNestedJunctionPmx = Path.Combine(nestedJunctionOuter, "protected.pmx");
            Assert.Throws<InvalidOperationException>(() => PmxCharacterAssetExporter.Export(
                editedModel,
                viaNestedJunctionPmx,
                new PmxCharacterExportOptions
                {
                    SourceModelDirectory = realSourceDir,
                    ProtectedSourcePaths = [protectedPmxPath],
                    AllowOverwriteExistingOutput = true,
                },
                TestContext.Current.CancellationToken));

            // 4) Dependency texture copy targeting a protected texture through a parent directory junction must be blocked without publishing the .pmx.
            string junctionOutputOtherPmx = Path.Combine(junctionDir, "other_export.pmx");
            Assert.Throws<InvalidOperationException>(() => PmxCharacterAssetExporter.Export(
                editedModel,
                junctionOutputOtherPmx,
                new PmxCharacterExportOptions
                {
                    SourceModelDirectory = otherSourceDir,
                    ProtectedSourcePaths = [protectedTexPath],
                    CopyDependencies = true,
                    AllowOverwriteExistingOutput = true,
                },
                TestContext.Current.CancellationToken));
            Assert.False(File.Exists(junctionOutputOtherPmx));

            // 5) Windows extended-length prefix (\\?\) variants (both direct and via junction) must be blocked.
            if (OperatingSystem.IsWindows())
            {
                string extendedDirectPath = @"\\?\" + Path.GetFullPath(protectedPmxPath);
                Assert.Throws<InvalidOperationException>(() => PmxCharacterAssetExporter.Export(
                    editedModel,
                    extendedDirectPath,
                    new PmxCharacterExportOptions
                    {
                        ProtectedSourcePaths = [protectedPmxPath],
                        AllowOverwriteExistingOutput = true,
                    },
                    TestContext.Current.CancellationToken));

                string extendedViaJunctionPath = @"\\?\" + Path.GetFullPath(viaJunctionPmx);
                Assert.Throws<InvalidOperationException>(() => PmxCharacterAssetExporter.Export(
                    editedModel,
                    extendedViaJunctionPath,
                    new PmxCharacterExportOptions
                    {
                        ProtectedSourcePaths = [protectedPmxPath],
                        AllowOverwriteExistingOutput = true,
                    },
                    TestContext.Current.CancellationToken));

                Assert.Throws<InvalidOperationException>(() => PmxCharacterAssetExporter.Export(
                    editedModel,
                    protectedPmxPath,
                    new PmxCharacterExportOptions
                    {
                        ProtectedSourcePaths = [extendedDirectPath],
                        AllowOverwriteExistingOutput = true,
                    },
                    TestContext.Current.CancellationToken));
            }

            // 6) Optional file symlink check when the current process has symlink creation privilege.
            string fileSymlinkPath = Path.Combine(tempRoot, "file_alias.pmx");
            if (TryCreateFileSymbolicLink(fileSymlinkPath, protectedPmxPath))
            {
                Assert.Throws<InvalidOperationException>(() => PmxCharacterAssetExporter.Export(
                    editedModel,
                    fileSymlinkPath,
                    new PmxCharacterExportOptions
                    {
                        ProtectedSourcePaths = [protectedPmxPath],
                        AllowOverwriteExistingOutput = true,
                    },
                    TestContext.Current.CancellationToken));
            }

            // 7) Exporting a new sibling PMX via the directory junction recognizes same-canonical source textures and skips self-overwrite.
            string siblingViaJunction = Path.Combine(junctionDir, "sibling_copy.pmx");
            PmxCharacterExportResult siblingResult = PmxCharacterAssetExporter.Export(
                editedModel,
                siblingViaJunction,
                new PmxCharacterExportOptions
                {
                    SourceModelDirectory = realSourceDir,
                    ProtectedSourcePaths = [protectedPmxPath, protectedTexPath],
                    CopyDependencies = true,
                },
                TestContext.Current.CancellationToken);
            Assert.True(siblingResult.ReadBackVerified);
            Assert.Empty(siblingResult.CopiedRelativeTexturePaths);

            Assert.Equal(protectedPmxShaBefore, Sha256Hex(protectedPmxPath));
            Assert.Equal(protectedTexShaBefore, Sha256Hex(protectedTexPath));
            Assert.Empty(Directory.GetFiles(realSourceDir, "*.tmp"));
        }
        finally
        {
            DeleteReparseDirectorySafe(nestedJunctionOuter);
            DeleteReparseDirectorySafe(junctionDir);
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Fact]
    public void ExportBlocksTextureCollidingWithOutputPmxPathAndAbortsUnresolvedWhenFailOnMissing()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            string sourceDir = Path.Combine(tempRoot, "src");
            string exportDir = Path.Combine(tempRoot, "out");
            Directory.CreateDirectory(sourceDir);
            Directory.CreateDirectory(exportDir);

            // Texture reference intentionally matches the destination .pmx filename.
            string collidingTexSource = Path.Combine(sourceDir, "character.pmx");
            File.WriteAllBytes(collidingTexSource, [0x01, 0x02, 0x03, 0x04]);

            PmxModel collidingModel = CreateRichSyntheticPmxModel(
                version: 2.0f,
                encoding: PmxTextEncoding.Utf8,
                textures: ["character.pmx"]);

            string outputPmxPath = Path.Combine(exportDir, "character.pmx");
            Assert.Throws<InvalidOperationException>(() => PmxCharacterAssetExporter.Export(
                collidingModel,
                outputPmxPath,
                new PmxCharacterExportOptions
                {
                    SourceModelDirectory = sourceDir,
                    CopyDependencies = true,
                    AllowOverwriteExistingOutput = true,
                },
                TestContext.Current.CancellationToken));
            Assert.False(File.Exists(outputPmxPath));
            Assert.Empty(Directory.GetFiles(exportDir, "*.tmp"));

            // InspectDependencies without SourceModelDirectory explicitly reports UnresolvedNoSourceDirectory.
            PmxTextureDependencyReport unresolvedReport = PmxCharacterAssetExporter.InspectDependencies(collidingModel, sourceModelDirectory: null);
            PmxTextureDependencyItem unresolvedItem = Assert.Single(unresolvedReport.Dependencies);
            Assert.Equal(PmxTextureDependencyStatus.UnresolvedNoSourceDirectory, unresolvedItem.Status);
            Assert.Single(unresolvedReport.UnresolvedDependencies);

            // FailOnMissingDependencies=true without SourceModelDirectory must reject UnresolvedNoSourceDirectory entries.
            string unresolvedOutput = Path.Combine(exportDir, "unresolved.pmx");
            Assert.Throws<InvalidOperationException>(() => PmxCharacterAssetExporter.Export(
                collidingModel,
                unresolvedOutput,
                new PmxCharacterExportOptions
                {
                    SourceModelDirectory = null,
                    FailOnMissingDependencies = true,
                },
                TestContext.Current.CancellationToken));
            Assert.False(File.Exists(unresolvedOutput));

            // A model with zero texture references still exports cleanly with FailOnMissingDependencies=true and no SourceModelDirectory.
            PmxModel texturelessModel = CreateRichSyntheticPmxModel(
                version: 2.0f,
                encoding: PmxTextEncoding.Utf8,
                textures: Array.Empty<string>());
            string texturelessOutput = Path.Combine(exportDir, "textureless.pmx");
            PmxCharacterExportResult okResult = PmxCharacterAssetExporter.Export(
                texturelessModel,
                texturelessOutput,
                new PmxCharacterExportOptions
                {
                    SourceModelDirectory = null,
                    FailOnMissingDependencies = true,
                },
                TestContext.Current.CancellationToken);
            Assert.True(okResult.ReadBackVerified);
            Assert.Empty(okResult.Diagnostics);
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Fact]
    public void ExportVerifyReadBackHandlesNanFloatsAndCleansStagingWhenWriterRejectsNonFinite()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            PmxModel baseModel = CreateRichSyntheticPmxModel(version: 2.0f, encoding: PmxTextEncoding.Utf8);
            var materialsWithNan = baseModel.Materials.ToArray();
            PmxMaterial untouchedSource = materialsWithNan[2];
            materialsWithNan[2] = new PmxMaterial
            {
                Name = untouchedSource.Name,
                EnglishName = untouchedSource.EnglishName,
                Diffuse = new Vector4(float.NaN, 0.5f, 0.9f, 0.8f),
                Specular = new Vector3(0.1f, float.NaN, 0.1f),
                SpecularPower = float.NaN,
                Ambient = untouchedSource.Ambient,
                DrawMode = untouchedSource.DrawMode,
                EdgeColor = untouchedSource.EdgeColor,
                EdgeSize = float.NaN,
                TextureIndex = untouchedSource.TextureIndex,
                SphereTextureIndex = untouchedSource.SphereTextureIndex,
                SphereMode = untouchedSource.SphereMode,
                ToonMode = untouchedSource.ToonMode,
                ToonTextureIndex = untouchedSource.ToonTextureIndex,
                Memo = untouchedSource.Memo,
                FaceVertexCount = untouchedSource.FaceVertexCount,
            };

            var morphsWithNan = baseModel.Morphs.ToArray();
            PmxMorph sourceMatMorph = morphsWithNan[0];
            var offsets = sourceMatMorph.MaterialOffsets.ToArray();
            offsets[0] = offsets[0] with
            {
                Diffuse = new Vector4(float.NaN, 1f, 1f, 1f),
                SpecularPower = float.NaN,
            };
            morphsWithNan[0] = new PmxMorph
            {
                Name = sourceMatMorph.Name,
                EnglishName = sourceMatMorph.EnglishName,
                ControlPanel = sourceMatMorph.ControlPanel,
                Type = sourceMatMorph.Type,
                MaterialOffsets = offsets,
            };

            PmxModel modelWithNan = PmxModelCloner.CloneWith(baseModel, materials: materialsWithNan, morphs: morphsWithNan);
            PmxModel clonedWithNan = PmxModelCloner.Clone(modelWithNan);

            // Matching NaN values in materials and material morph offsets are treated as consistent.
            PmxCharacterAssetExporter.VerifyReadBack(modelWithNan, clonedWithNan);

            // Mismatched NaN vs finite value must still fail read-back verification.
            Assert.Throws<InvalidDataException>(() => PmxCharacterAssetExporter.VerifyReadBack(modelWithNan, baseModel));
            Assert.Throws<InvalidDataException>(() => PmxCharacterAssetExporter.VerifyReadBack(baseModel, modelWithNan));

            // Exporting a model with non-finite floats is rejected by PmxWriter without publishing output or leaving .tmp files.
            string outputPath = Path.Combine(tempRoot, "nan_rejected.pmx");
            Assert.Throws<PmxFormatException>(() => PmxCharacterAssetExporter.Export(
                modelWithNan,
                outputPath,
                cancellationToken: TestContext.Current.CancellationToken));
            Assert.False(File.Exists(outputPath));
            Assert.Empty(Directory.GetFiles(tempRoot, "*.tmp"));

            // Pre-cancelled export aborts cleanly without creating output or leaving .tmp files.
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            string cancelledPath = Path.Combine(tempRoot, "cancelled.pmx");
            Assert.Throws<OperationCanceledException>(() => PmxCharacterAssetExporter.Export(
                baseModel,
                cancelledPath,
                cancellationToken: cts.Token));
            Assert.False(File.Exists(cancelledPath));
            Assert.Empty(Directory.GetFiles(tempRoot, "*.tmp"));
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Fact]
    public void ApplyBatchRollsBackAtomicallyWhenMaterialPatchFailsAfterValidBonePatch()
    {
        PmxModel source = CreateRichSyntheticPmxModel(version: 2.1f, encoding: PmxTextEncoding.Utf8);
        byte[] originalBytes = PmxWriter.ToBytes(source);
        PmxStructureEditHistory history = PmxStructureEditHistory.Create(source);

        IPmxStructurePatch[] failingBatch =
        [
            new PmxBoneEditPatch
            {
                BoneChanges = [new PmxBoneChange { BoneIndex = 0, EnglishName = "ShouldRollBack" }],
            },
            new PmxMaterialEditPatch
            {
                MaterialChanges = [new PmxMaterialPropertyChange { MaterialIndex = 999, Alpha = 0.5f }],
            },
        ];

        Assert.Throws<ArgumentOutOfRangeException>(() => history.ApplyBatch(failingBatch));
        Assert.False(history.CanUndo);
        Assert.False(history.CanRedo);
        Assert.Equal(originalBytes, PmxWriter.ToBytes(history.Current));
        Assert.Equal("Root", history.Current.Bones[0].EnglishName);
    }

    [Fact]
    public void ExportBlocksDependencyTextureReadEscapeThroughJunctionOrSymlink()
    {
        string tempRoot = CreateTempDirectory();
        string? escapedTexJunction = null;
        string? loopJunctionA = null;
        string? loopJunctionB = null;
        try
        {
            string sourceDir = Path.Combine(tempRoot, "src");
            string outsideDir = Path.Combine(tempRoot, "outside-secrets");
            string exportDir = Path.Combine(tempRoot, "out");
            Directory.CreateDirectory(sourceDir);
            Directory.CreateDirectory(outsideDir);

            string outsideSecretPath = Path.Combine(outsideDir, "secret.png");
            File.WriteAllBytes(outsideSecretPath, [0x53, 0x45, 0x43, 0x52, 0x45, 0x54]);

            // Create a junction/symlink inside sourceDir pointing outside sourceDir.
            escapedTexJunction = Path.Combine(sourceDir, "tex");
            CreateDirectoryLinkOrJunction(escapedTexJunction, outsideDir);

            PmxModel model = CreateRichSyntheticPmxModel(
                version: 2.0f,
                encoding: PmxTextEncoding.Utf8,
                textures: ["tex/secret.png"]);

            // InspectDependencies must classify the reparse-point escape as InvalidPath, never Present.
            PmxTextureDependencyReport report = PmxCharacterAssetExporter.InspectDependencies(model, sourceDir);
            PmxTextureDependencyItem item = Assert.Single(report.Dependencies);
            Assert.Equal(PmxTextureDependencyStatus.InvalidPath, item.Status);
            Assert.Null(item.ResolvedSourcePath);
            Assert.Single(report.InvalidDependencies);

            // FailOnMissingDependencies=true must abort before writing output.
            string blockedPmx = Path.Combine(exportDir, "blocked.pmx");
            Assert.Throws<InvalidOperationException>(() => PmxCharacterAssetExporter.Export(
                model,
                blockedPmx,
                new PmxCharacterExportOptions
                {
                    SourceModelDirectory = sourceDir,
                    CopyDependencies = true,
                    FailOnMissingDependencies = true,
                },
                TestContext.Current.CancellationToken));
            Assert.False(File.Exists(blockedPmx));
            Assert.False(File.Exists(Path.Combine(exportDir, "tex", "secret.png")));

            // Even with FailOnMissingDependencies=false, Export must never copy the outside file.
            string tolerantPmx = Path.Combine(exportDir, "tolerant.pmx");
            PmxCharacterExportResult tolerantResult = PmxCharacterAssetExporter.Export(
                model,
                tolerantPmx,
                new PmxCharacterExportOptions
                {
                    SourceModelDirectory = sourceDir,
                    CopyDependencies = true,
                    FailOnMissingDependencies = false,
                },
                TestContext.Current.CancellationToken);
            Assert.True(tolerantResult.ReadBackVerified);
            Assert.Empty(tolerantResult.CopiedRelativeTexturePaths);
            Assert.False(File.Exists(Path.Combine(exportDir, "tex", "secret.png")));
            Assert.Single(tolerantResult.DependencyReport.InvalidDependencies);

            // Cyclic directory junction loop inside sourceDir must fail closed as InvalidPath when hop depth is exceeded.
            loopJunctionA = Path.Combine(sourceDir, "loop-a");
            loopJunctionB = Path.Combine(sourceDir, "loop-b");
            CreateDirectoryLinkOrJunction(loopJunctionA, loopJunctionB);
            CreateDirectoryLinkOrJunction(loopJunctionB, loopJunctionA);
            PmxModel loopModel = CreateRichSyntheticPmxModel(
                version: 2.0f,
                encoding: PmxTextEncoding.Utf8,
                textures: ["loop-a/base.png"]);
            PmxTextureDependencyReport loopReport = PmxCharacterAssetExporter.InspectDependencies(loopModel, sourceDir);
            PmxTextureDependencyItem loopItem = Assert.Single(loopReport.Dependencies);
            Assert.Equal(PmxTextureDependencyStatus.InvalidPath, loopItem.Status);
            Assert.Null(loopItem.ResolvedSourcePath);

            // Optional direct file symlink escape check when the process can create file symlinks.
            string directDir = Path.Combine(sourceDir, "direct");
            Directory.CreateDirectory(directDir);
            string fileLink = Path.Combine(directDir, "linked_secret.png");
            if (TryCreateFileSymbolicLink(fileLink, outsideSecretPath))
            {
                PmxModel fileLinkModel = CreateRichSyntheticPmxModel(
                    version: 2.0f,
                    encoding: PmxTextEncoding.Utf8,
                    textures: ["direct/linked_secret.png"]);
                PmxTextureDependencyReport fileLinkReport = PmxCharacterAssetExporter.InspectDependencies(fileLinkModel, sourceDir);
                PmxTextureDependencyItem fileLinkItem = Assert.Single(fileLinkReport.Dependencies);
                Assert.Equal(PmxTextureDependencyStatus.InvalidPath, fileLinkItem.Status);
                Assert.Null(fileLinkItem.ResolvedSourcePath);
            }
        }
        finally
        {
            DeleteReparseDirectorySafe(loopJunctionA);
            DeleteReparseDirectorySafe(loopJunctionB);
            DeleteReparseDirectorySafe(escapedTexJunction);
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Fact]
    public void ExportBlocksDependencyTextureWriteEscapeThroughOutputJunctionAndDanglingJunction()
    {
        string tempRoot = CreateTempDirectory();
        string? outputTexJunction = null;
        string? danglingOutputTexJunction = null;
        try
        {
            string sourceDir = Path.Combine(tempRoot, "src");
            string outsideDir = Path.Combine(tempRoot, "outside-target");
            string exportDir = Path.Combine(tempRoot, "out");
            string danglingExportDir = Path.Combine(tempRoot, "out-dangling");
            string outsideMissingDir = Path.Combine(tempRoot, "outside-never-created");

            Directory.CreateDirectory(Path.Combine(sourceDir, "tex"));
            Directory.CreateDirectory(outsideDir);
            Directory.CreateDirectory(exportDir);
            Directory.CreateDirectory(danglingExportDir);

            File.WriteAllBytes(Path.Combine(sourceDir, "tex", "base.png"), [0x11, 0x22, 0x33, 0x44]);
            File.WriteAllBytes(Path.Combine(sourceDir, "tex", "spa.spa"), [0x55, 0x66]);
            File.WriteAllBytes(Path.Combine(sourceDir, "tex", "toon.png"), [0x77, 0x88]);

            // Existing non-protected file outside exportDir must never be overwritten.
            string outsideExistingFile = Path.Combine(outsideDir, "base.png");
            File.WriteAllBytes(outsideExistingFile, [0xAA, 0xBB, 0xCC, 0xDD]);
            string outsideShaBefore = Sha256Hex(outsideExistingFile);

            outputTexJunction = Path.Combine(exportDir, "tex");
            CreateDirectoryLinkOrJunction(outputTexJunction, outsideDir);

            PmxModel model = CreateRichSyntheticPmxModel(version: 2.0f, encoding: PmxTextEncoding.Utf8);
            string outputPmxPath = Path.Combine(exportDir, "escape_write.pmx");

            // Even with AllowOverwriteExistingOutput=true and empty ProtectedSourcePaths, escaping outputDir must be rejected.
            Assert.Throws<InvalidOperationException>(() => PmxCharacterAssetExporter.Export(
                model,
                outputPmxPath,
                new PmxCharacterExportOptions
                {
                    SourceModelDirectory = sourceDir,
                    CopyDependencies = true,
                    AllowOverwriteExistingOutput = true,
                },
                TestContext.Current.CancellationToken));

            Assert.False(File.Exists(outputPmxPath));
            Assert.Equal(outsideShaBefore, Sha256Hex(outsideExistingFile));
            Assert.False(File.Exists(Path.Combine(outsideDir, "spa.spa")));
            Assert.False(File.Exists(Path.Combine(outsideDir, "toon.png")));
            Assert.Empty(Directory.GetFiles(outsideDir, "*.tmp"));
            Assert.Empty(Directory.GetFiles(exportDir, "*.tmp"));

            // Dangling junction pointing outside exportDir to a non-existent directory must also fail closed.
            danglingOutputTexJunction = Path.Combine(danglingExportDir, "tex");
            CreateDirectoryLinkOrJunction(danglingOutputTexJunction, outsideMissingDir);

            string danglingOutputPmx = Path.Combine(danglingExportDir, "dangling_escape.pmx");
            Assert.Throws<InvalidOperationException>(() => PmxCharacterAssetExporter.Export(
                model,
                danglingOutputPmx,
                new PmxCharacterExportOptions
                {
                    SourceModelDirectory = sourceDir,
                    CopyDependencies = true,
                    AllowOverwriteExistingOutput = true,
                },
                TestContext.Current.CancellationToken));

            Assert.False(File.Exists(danglingOutputPmx));
            Assert.False(Directory.Exists(outsideMissingDir));
            Assert.Empty(Directory.GetFiles(danglingExportDir, "*.tmp"));
        }
        finally
        {
            DeleteReparseDirectorySafe(outputTexJunction);
            DeleteReparseDirectorySafe(danglingOutputTexJunction);
            DeleteDirectorySafe(tempRoot);
        }
    }

    [Fact]
    public void TexturePathValidationRejectsWindowsDeviceNamesTrailingDotsSpacesAndDelWhileAcceptingNearMisses()
    {
        PmxModel source = CreateRichSyntheticPmxModel(version: 2.0f, encoding: PmxTextEncoding.Utf8);

        string[] rejectedPaths =
        [
            "CON",
            "con.png",
            "PRN.tga",
            "tex/AUX.bmp",
            "tex/NUL.png",
            "COM1/a.png",
            "tex/com9.png",
            "LPT1/a.png",
            "tex/lpt9.dds",
            "tex/CON.tar.png",
            "tex/CON .png",
            "tex/a.png.",
            "tex/a.png ",
            " a.png",
            "tex/ a.png",
            "tex/foo./a.png",
            "./   ",
            "tex/...",
            ".. /a.png",
            "tex/del\x7F.png",
        ];

        foreach (string badPath in rejectedPaths)
        {
            Assert.Throws<ArgumentException>(() => new PmxMaterialEditPatch
            {
                MaterialChanges = [new() { MaterialIndex = 0, TextureSlot = PmxTextureSlotChange.UsePath(badPath) }],
            }.Apply(source));
        }

        PmxModel rejectedModel = CreateRichSyntheticPmxModel(
            version: 2.0f,
            encoding: PmxTextEncoding.Utf8,
            textures: rejectedPaths);
        PmxTextureDependencyReport rejectedReport = PmxCharacterAssetExporter.InspectDependencies(rejectedModel, sourceModelDirectory: null);
        Assert.Equal(rejectedPaths.Length, rejectedReport.InvalidDependencies.Count);
        Assert.All(rejectedReport.Dependencies, item => Assert.Equal(PmxTextureDependencyStatus.InvalidPath, item.Status));

        // Legitimate near-miss texture names must remain accepted.
        string[] acceptedPaths =
        [
            "tex/console.png",
            "tex/null_albedo.png",
            "tex/com10.png",
            "tex/hair diffuse.png",
            "./tex/base.png",
        ];

        foreach (string goodPath in acceptedPaths)
        {
            PmxModel edited = new PmxMaterialEditPatch
            {
                MaterialChanges = [new() { MaterialIndex = 0, TextureSlot = PmxTextureSlotChange.UsePath(goodPath) }],
            }.Apply(source);
            Assert.Equal(goodPath, edited.Textures[edited.Materials[0].TextureIndex]);
        }

        PmxModel acceptedModel = CreateRichSyntheticPmxModel(
            version: 2.0f,
            encoding: PmxTextEncoding.Utf8,
            textures: acceptedPaths);
        PmxTextureDependencyReport acceptedReport = PmxCharacterAssetExporter.InspectDependencies(acceptedModel, sourceModelDirectory: null);
        Assert.Empty(acceptedReport.InvalidDependencies);
        Assert.All(acceptedReport.Dependencies, item => Assert.Equal(PmxTextureDependencyStatus.UnresolvedNoSourceDirectory, item.Status));
    }

    [Fact]
    public void InspectDependenciesResolvesRelativeTexturePathUnderVolumeRootDirectory()
    {
        string tempRoot = CreateTempDirectory();
        try
        {
            string volumeRoot = Path.GetPathRoot(tempRoot)
                ?? throw new InvalidOperationException("Temp directory has no volume root.");

            // Non-existent relative texture under a volume root must classify as Missing (valid resolved path), never InvalidPath.
            string probeRelative = $"yukiori_volume_root_probe_{Guid.NewGuid():N}/tex/base.png";
            PmxModel probeModel = CreateRichSyntheticPmxModel(
                version: 2.0f,
                encoding: PmxTextEncoding.Utf8,
                textures: [probeRelative]);

            PmxTextureDependencyReport probeReport = PmxCharacterAssetExporter.InspectDependencies(probeModel, volumeRoot);
            PmxTextureDependencyItem probeItem = Assert.Single(probeReport.Dependencies);
            Assert.Equal(PmxTextureDependencyStatus.Missing, probeItem.Status);
            Assert.NotNull(probeItem.ResolvedSourcePath);
            Assert.Empty(probeReport.InvalidDependencies);

            // Real file inside tempRoot referenced relatively from the same volume root resolves to Present.
            string existingFile = Path.Combine(tempRoot, "volume_root_present.png");
            File.WriteAllBytes(existingFile, [0x89, 0x50, 0x4E, 0x47]);
            string relativeFromVolumeRoot = Path.GetRelativePath(volumeRoot, existingFile).Replace('\\', '/');
            PmxModel presentModel = CreateRichSyntheticPmxModel(
                version: 2.0f,
                encoding: PmxTextEncoding.Utf8,
                textures: [relativeFromVolumeRoot]);

            PmxTextureDependencyReport presentReport = PmxCharacterAssetExporter.InspectDependencies(presentModel, volumeRoot);
            PmxTextureDependencyItem presentItem = Assert.Single(presentReport.Dependencies);
            Assert.Equal(PmxTextureDependencyStatus.Present, presentItem.Status);
            Assert.NotNull(presentItem.ResolvedSourcePath);
            Assert.True(File.Exists(presentItem.ResolvedSourcePath));
        }
        finally
        {
            DeleteDirectorySafe(tempRoot);
        }
    }

    private static PmxModel CreateRichSyntheticPmxModel(
        float version,
        PmxTextEncoding encoding,
        IReadOnlyList<string>? textures = null,
        IReadOnlyList<Vector4>? firstVertexAdditionalUvs = null,
        int textureIndexSize = 1,
        IReadOnlyList<int>? firstVertexBoneIndices = null,
        IReadOnlyList<float>? firstVertexBoneWeights = null,
        IReadOnlyList<PmxIkLink>? ikBoneLinks = null,
        IReadOnlyList<PmxSoftBodyAnchor>? softBodyAnchors = null,
        IReadOnlyList<int>? softBodyPinVertices = null)
    {
        bool is21 = version >= 2.1f;
        int additionalUvCount = firstVertexAdditionalUvs?.Count ?? (is21 ? 1 : 0);
        IReadOnlyList<string> effectiveTextures = textures ?? ["tex/base.png", "tex/spa.spa", "tex/toon.png"];
        IReadOnlyList<Vector4> defaultExtraUv = additionalUvCount == 0
            ? Array.Empty<Vector4>()
            : Enumerable.Range(0, additionalUvCount).Select(_ => Vector4.Zero).ToArray();

        PmxVertex[] vertices =
        [
            new()
            {
                Position = new Vector3(0f, 0f, 0f),
                Normal = Vector3.UnitZ,
                Uv = new Vector2(0f, 0f),
                AdditionalUvs = firstVertexAdditionalUvs ?? defaultExtraUv,
                WeightType = PmxVertexWeightType.Bdef1,
                BoneIndices = firstVertexBoneIndices ?? [0, -1, -1, -1],
                BoneWeights = firstVertexBoneWeights ?? [1f, 0f, 0f, 0f],
                EdgeScale = 1f,
            },
            new()
            {
                Position = new Vector3(1f, 0f, 0f),
                Normal = Vector3.UnitZ,
                Uv = new Vector2(1f, 0f),
                AdditionalUvs = defaultExtraUv,
                WeightType = PmxVertexWeightType.Bdef2,
                BoneIndices = [0, 1, -1, -1],
                BoneWeights = [0.6f, 1f - 0.6f, 0f, 0f],
                EdgeScale = 1f,
            },
            new()
            {
                Position = new Vector3(0f, 1f, 0f),
                Normal = Vector3.UnitZ,
                Uv = new Vector2(0f, 1f),
                AdditionalUvs = defaultExtraUv,
                WeightType = PmxVertexWeightType.Sdef,
                BoneIndices = [0, 1, -1, -1],
                BoneWeights = [0.25f, 0.75f, 0f, 0f],
                SdefC = new Vector3(0f, 0.5f, 0f),
                SdefR0 = new Vector3(-0.1f, 0.5f, 0f),
                SdefR1 = new Vector3(0.1f, 0.5f, 0f),
                EdgeScale = 1f,
            },
            new()
            {
                Position = new Vector3(1f, 1f, 0f),
                Normal = Vector3.UnitZ,
                Uv = new Vector2(1f, 1f),
                AdditionalUvs = defaultExtraUv,
                WeightType = is21 ? PmxVertexWeightType.Qdef : PmxVertexWeightType.Bdef4,
                BoneIndices = [0, 1, 0, 1],
                BoneWeights = [0.25f, 0.25f, 0.25f, 0.25f],
                EdgeScale = 1f,
            },
        ];

        // 4 triangles partitioned across 3 materials: mat0 -> 1 tri, mat1 -> 2 tris, mat2 -> 1 tri.
        PmxTriangle[] faces =
        [
            new(0, 1, 2),
            new(1, 3, 2),
            new(0, 2, 3),
            new(0, 1, 3),
        ];

        PmxMaterial[] materials =
        [
            new()
            {
                Name = "Material_0",
                EnglishName = "Mat0",
                Diffuse = new Vector4(1f, 0.9f, 0.8f, 1f),
                Specular = new Vector3(0.5f, 0.5f, 0.5f),
                SpecularPower = 5f,
                Ambient = new Vector3(0.3f, 0.3f, 0.3f),
                DrawMode = PmxDrawModeFlags.GroundShadow | PmxDrawModeFlags.CastSelfShadow | PmxDrawModeFlags.ReceiveSelfShadow | PmxDrawModeFlags.DrawEdge,
                EdgeColor = new Vector4(0f, 0f, 0f, 1f),
                EdgeSize = 1f,
                TextureIndex = effectiveTextures.Count > 0 ? 0 : -1,
                SphereTextureIndex = effectiveTextures.Count > 1 ? 1 : -1,
                SphereMode = PmxSphereMode.Multiply,
                ToonMode = PmxToonMode.Common,
                ToonTextureIndex = 0,
                Memo = "m0",
                FaceVertexCount = 3,
            },
            new()
            {
                Name = "Material_1",
                EnglishName = "Mat1",
                Diffuse = new Vector4(0.6f, 0.7f, 0.8f, 1f),
                Specular = new Vector3(0.2f, 0.2f, 0.2f),
                SpecularPower = 8f,
                Ambient = new Vector3(0.2f, 0.2f, 0.2f),
                DrawMode = PmxDrawModeFlags.BothFaces,
                EdgeColor = new Vector4(0.1f, 0.1f, 0.1f, 1f),
                EdgeSize = 0.5f,
                TextureIndex = effectiveTextures.Count > 1 ? 1 : -1,
                SphereTextureIndex = -1,
                SphereMode = PmxSphereMode.None,
                ToonMode = PmxToonMode.Separate,
                ToonTextureIndex = effectiveTextures.Count > 2 ? 2 : -1,
                Memo = "m1",
                FaceVertexCount = 6,
            },
            new()
            {
                Name = "Material_2",
                EnglishName = "Mat2",
                Diffuse = new Vector4(0.4f, 0.5f, 0.9f, 0.8f),
                Specular = new Vector3(0.1f, 0.1f, 0.1f),
                SpecularPower = 2f,
                Ambient = new Vector3(0.15f, 0.15f, 0.15f),
                DrawMode = PmxDrawModeFlags.None,
                EdgeColor = new Vector4(0.2f, 0.2f, 0.2f, 0.5f),
                EdgeSize = 0f,
                TextureIndex = -1,
                SphereTextureIndex = -1,
                SphereMode = PmxSphereMode.None,
                ToonMode = PmxToonMode.Common,
                ToonTextureIndex = 5,
                Memo = "m2",
                FaceVertexCount = 3,
            },
        ];

        PmxBone[] bones =
        [
            new()
            {
                Name = "全ての親",
                EnglishName = "Root",
                Position = Vector3.Zero,
                ParentIndex = -1,
                DeformDepth = 0,
                Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate | PmxBoneFlags.Visible | PmxBoneFlags.AllowControl,
                PositionOffset = new Vector3(0f, 1f, 0f),
            },
            new()
            {
                Name = "センター",
                EnglishName = "Center",
                Position = new Vector3(0f, 1f, 0f),
                ParentIndex = 0,
                DeformDepth = 0,
                Flags = PmxBoneFlags.AllowRotate | PmxBoneFlags.AllowTranslate | PmxBoneFlags.Visible | PmxBoneFlags.AllowControl | PmxBoneFlags.Ik,
                PositionOffset = new Vector3(0f, 1f, 0f),
                IkTargetBoneIndex = 0,
                IkIterationCount = 4,
                IkLimit = 0.5f,
                IkLinks = ikBoneLinks ?? [new PmxIkLink(0, true, new Vector3(-0.5f, -0.5f, -0.5f), new Vector3(0.5f, 0.5f, 0.5f))],
            },
        ];

        PmxMorph[] morphs =
        [
            new()
            {
                Name = "MatFlash",
                EnglishName = "MatFlash",
                ControlPanel = 4,
                Type = PmxMorphType.Material,
                MaterialOffsets =
                [
                    new PmxMorph.MaterialOffset(0, PmxMaterialMorphOperation.Multiply, Vector4.One, Vector3.One, 1f, Vector3.One, Vector4.One, 1f, Vector4.One, Vector4.One, Vector4.One),
                    new PmxMorph.MaterialOffset(2, PmxMaterialMorphOperation.Add, new Vector4(0.1f, 0f, 0f, 0f), Vector3.Zero, 0f, Vector3.Zero, Vector4.Zero, 0f, Vector4.Zero, Vector4.Zero, Vector4.Zero),
                    new PmxMorph.MaterialOffset(-1, PmxMaterialMorphOperation.Multiply, Vector4.One, Vector3.One, 1f, Vector3.One, Vector4.One, 1f, Vector4.One, Vector4.One, Vector4.One),
                ],
            },
            new()
            {
                Name = "GroupTest",
                EnglishName = "GroupTest",
                ControlPanel = 1,
                Type = PmxMorphType.Group,
                GroupOffsets = [new PmxMorph.GroupOffset(0, 0.5f)],
            },
        ];

        PmxDisplayFrame[] displayFrames =
        [
            new()
            {
                Name = "Root",
                EnglishName = "Root",
                Type = PmxDisplayFrameType.Special,
                Targets = [new PmxDisplayTarget(PmxDisplayTargetType.Bone, 0), new PmxDisplayTarget(PmxDisplayTargetType.Morph, 0)],
            },
        ];

        PmxRigidBody[] rigidBodies =
        [
            new()
            {
                Name = "RB_Root",
                EnglishName = "RB_Root",
                BoneIndex = 0,
                Group = 0,
                CollisionGroup = 0xFFFF,
                Shape = PmxRigidBodyShape.Sphere,
                ShapeSize = new Vector3(1f, 0f, 0f),
                Translation = Vector3.Zero,
                Rotation = Vector3.Zero,
                Mass = 1f,
                TranslationDamping = 0.5f,
                RotationDamping = 0.5f,
                Repulsion = 0f,
                Friction = 0.5f,
                Operation = PmxRigidBodyOperation.Static,
            },
            new()
            {
                Name = "RB_Child",
                EnglishName = "RB_Child",
                BoneIndex = 1,
                Group = 1,
                CollisionGroup = 0xFFFE,
                Shape = PmxRigidBodyShape.Box,
                ShapeSize = new Vector3(0.5f, 0.5f, 0.5f),
                Translation = new Vector3(0f, 1f, 0f),
                Rotation = Vector3.Zero,
                Mass = 1f,
                TranslationDamping = 0.5f,
                RotationDamping = 0.5f,
                Repulsion = 0f,
                Friction = 0.5f,
                Operation = PmxRigidBodyOperation.Dynamic,
            },
        ];

        PmxJoint[] joints =
        [
            new()
            {
                Name = "Joint_0",
                EnglishName = "Joint_0",
                Type = PmxJointType.SpringDof6,
                RigidBodyAIndex = 0,
                RigidBodyBIndex = 1,
                Translation = new Vector3(0f, 0.5f, 0f),
                Rotation = Vector3.Zero,
                TranslationLowerLimit = Vector3.Zero,
                TranslationUpperLimit = Vector3.Zero,
                RotationLowerLimit = new Vector3(-0.2f, -0.2f, -0.2f),
                RotationUpperLimit = new Vector3(0.2f, 0.2f, 0.2f),
                SpringTranslationFactor = Vector3.Zero,
                SpringRotationFactor = new Vector3(10f, 10f, 10f),
            },
        ];

        PmxSoftBody[] softBodies = is21
            ?
            [
                new()
                {
                    Name = "Soft_Mat2",
                    EnglishName = "Soft_Mat2",
                    Type = PmxSoftBodyType.TriMesh,
                    MaterialIndex = 2,
                    Group = 2,
                    CollisionGroup = 0xFFFF,
                    Flags = PmxSoftBodyFlags.BLink,
                    BLinkLength = 1,
                    ClusterCount = 0,
                    TotalMass = 1f,
                    CollisionMargin = 0.05f,
                    AeroModel = 0,
                    Config = new PmxSoftBodyConfig(1f, 0f, 0f, 0f, 0f, 0f, 0.2f, 0f, 1f, 0.1f, 1f, 0.7f),
                    ClusterConfig = new PmxSoftBodyClusterConfig(0.1f, 1f, 0.5f, 0.5f, 0.5f, 0.5f),
                    Iterations = new PmxSoftBodyIterations(0, 1, 0, 4),
                    MaterialConfig = new PmxSoftBodyMaterialConfig(1f, 1f, 1f),
                    Anchors = softBodyAnchors ?? [new PmxSoftBodyAnchor(0, 0, false)],
                    PinVertexIndices = softBodyPinVertices ?? [1],
                },
            ]
            : Array.Empty<PmxSoftBody>();

        return new PmxModel
        {
            Header = new PmxHeader
            {
                Version = version,
                HeaderDataSize = 8,
                TextEncoding = encoding,
                AdditionalUvCount = additionalUvCount,
                VertexIndexSize = 1,
                TextureIndexSize = textureIndexSize,
                MaterialIndexSize = 1,
                BoneIndexSize = 1,
                MorphIndexSize = 1,
                RigidBodyIndexSize = 1,
            },
            Name = "SyntheticChar",
            EnglishName = "SyntheticChar",
            Comment = "Synthetic PMX test fixture",
            EnglishComment = "Synthetic PMX test fixture",
            Vertices = vertices,
            Faces = faces,
            Textures = effectiveTextures,
            Materials = materials,
            Bones = bones,
            Morphs = morphs,
            DisplayFrames = displayFrames,
            RigidBodies = rigidBodies,
            Joints = joints,
            SoftBodies = softBodies,
        };
    }

    private static string CreateTempDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "yukiori-p6b1-pmx-edit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void CreateDirectoryLinkOrJunction(string linkPath, string targetPath)
    {
        if (OperatingSystem.IsWindows())
        {
            CreateWindowsDirectoryJunction(linkPath, targetPath);
            return;
        }

        Directory.CreateSymbolicLink(linkPath, targetPath);
    }

    private static void CreateWindowsDirectoryJunction(string linkPath, string targetPath)
    {
        const uint GenericWrite = 0x40000000u;
        const uint FileShareRead = 0x00000001u;
        const uint FileShareWrite = 0x00000002u;
        const uint FileShareDelete = 0x00000004u;
        const uint OpenExisting = 3u;
        const uint FileFlagOpenReparsePoint = 0x00200000u;
        const uint FileFlagBackupSemantics = 0x02000000u;
        const uint FsctlSetReparsePoint = 0x000900A4u;
        const uint IoReparseTagMountPoint = 0xA0000003u;

        string fullTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetPath));
        string printName = fullTarget;
        string substituteName = @"\??\" + fullTarget;

        byte[] substituteBytes = Encoding.Unicode.GetBytes(substituteName);
        byte[] printBytes = Encoding.Unicode.GetBytes(printName);
        int reparseDataLength = 8 + substituteBytes.Length + 2 + printBytes.Length + 2;
        byte[] buffer = new byte[8 + reparseDataLength];

        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0, 4), IoReparseTagMountPoint);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(4, 2), checked((ushort)reparseDataLength));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(6, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(8, 2), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(10, 2), checked((ushort)substituteBytes.Length));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(12, 2), checked((ushort)(substituteBytes.Length + 2)));
        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(14, 2), checked((ushort)printBytes.Length));
        Buffer.BlockCopy(substituteBytes, 0, buffer, 16, substituteBytes.Length);
        Buffer.BlockCopy(printBytes, 0, buffer, 16 + substituteBytes.Length + 2, printBytes.Length);

        Directory.CreateDirectory(linkPath);
        try
        {
            using SafeFileHandle handle = CreateFileW(
                linkPath,
                GenericWrite,
                FileShareRead | FileShareWrite | FileShareDelete,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics | FileFlagOpenReparsePoint,
                IntPtr.Zero);

            if (handle.IsInvalid)
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"CreateFileW failed for junction '{linkPath}'.");

            if (!DeviceIoControl(handle, FsctlSetReparsePoint, buffer, (uint)buffer.Length, IntPtr.Zero, 0, out _, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"DeviceIoControl(FSCTL_SET_REPARSE_POINT) failed for junction '{linkPath}'.");
        }
        catch
        {
            DeleteReparseDirectorySafe(linkPath);
            throw;
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        byte[] lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    private static bool TryCreateFileSymbolicLink(string linkPath, string targetPath)
    {
        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    private static void DeleteReparseDirectorySafe(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return;

        try { Directory.Delete(path, recursive: false); }
        catch (Exception error) when (error is DirectoryNotFoundException or IOException or UnauthorizedAccessException) { }
    }

    private static void DeleteDirectorySafe(string path)
    {
        if (!Directory.Exists(path))
            return;
        try { Directory.Delete(path, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static string Sha256Hex(string path)
        => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
}
