// Copyright (c) 2026 luochen Yukitsune.
// SPDX-License-Identifier: MPL-2.0
// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System.Buffers.Binary;
using System.Numerics;
using System.Reflection;
using System.Text;
using Yukiori.Core;
using Yukiori.Formats;
using Yukiori.Formats.Rights;
using Yukiori.Formats.Vrm;
using Xunit;

namespace Yukiori.Formats.Tests.Rights;

public sealed class AssetRightsMetadataReaderTests
{
    [Theory]
    [InlineData(2.0f, 0, AssetSourceFormat.Pmx20, "2.0", "UTF-16LE")]
    [InlineData(2.1f, 1, AssetSourceFormat.Pmx21, "2.1", "UTF-8")]
    public void ReadPmxHeader_ExtractsMetadataAndStopsBeforeGeometry(
        float version,
        byte encodingFlag,
        AssetSourceFormat expectedFormat,
        string expectedVersion,
        string expectedEncoding)
    {
        byte[] headerBytes = BuildSyntheticPmxHeader(
            version,
            encodingFlag,
            name: "サンプルモデル",
            englishName: "SampleModel",
            comment: "作者: SampleCreator\n再配布禁止",
            englishComment: "Author: SampleCreator\nNo redistribution");

        // Append simulated corrupt/truncated geometry bytes that would fail full PMX parsing.
        byte[] fakeGeometryTail = [0xFF, 0xFF, 0xFF, 0x7F, 0xDE, 0xAD, 0xBE, 0xEF];
        byte[] fullPayload = [.. headerBytes, .. fakeGeometryTail];
        using var stream = new MemoryStream(fullPayload);

        AssetRightsRawMetadata result = AssetRightsMetadataReader.ReadPmxHeader(stream);

        Assert.Equal(expectedFormat, result.Format);
        Assert.Equal(expectedVersion, result.FormatVersion);
        Assert.Equal(expectedEncoding, result.DetectedEncoding);
        Assert.Equal("サンプルモデル", result.PrimaryName);
        Assert.Equal("SampleModel", result.SecondaryName);
        Assert.Equal("作者: SampleCreator\n再配布禁止", result.PrimaryComment);
        Assert.Equal("Author: SampleCreator\nNo redistribution", result.SecondaryComment);
        Assert.True(result.HasEmbeddedRightsText);
        Assert.Equal(2, result.TextFragments.Count);
        Assert.Empty(result.ParseWarnings);

        // Must stop immediately before vertex count and leave the stream open.
        Assert.Equal(headerBytes.Length, stream.Position);
        Assert.True(stream.CanRead);
    }

    [Fact]
    public void FromPmxModel_OptionallyExtractsMaterialMemosWithBudget()
    {
        PmxModel model = BuildSyntheticPmxModel(
            materialMemos: ["", "   ", "Sleeve part by PartAuthorA", "Ribbon part by PartAuthorB", "Ignored due to cap"]);

        AssetRightsRawMetadata withoutMemos = AssetRightsMetadataReader.FromPmxModel(model, includeMaterialMemos: false);
        Assert.Equal(AssetSourceFormat.Pmx21, withoutMemos.Format);
        Assert.Single(withoutMemos.TextFragments);
        Assert.Equal("pmx.comment", withoutMemos.TextFragments[0].SourceField);

        AssetRightsRawMetadata withCappedMemos = AssetRightsMetadataReader.FromPmxModel(
            model,
            new AssetRightsReadOptions { IncludeMaterialMemos = true, MaxMaterialMemos = 2 });

        Assert.Equal(3, withCappedMemos.TextFragments.Count);
        Assert.Equal("pmx.comment", withCappedMemos.TextFragments[0].SourceField);
        Assert.Equal("pmx.material[2].memo", withCappedMemos.TextFragments[1].SourceField);
        Assert.Equal("Sleeve part by PartAuthorA", withCappedMemos.TextFragments[1].Text);
        Assert.Equal("pmx.material[3].memo", withCappedMemos.TextFragments[2].SourceField);
        Assert.Equal("Ribbon part by PartAuthorB", withCappedMemos.TextFragments[2].Text);
        Assert.True(withCappedMemos.HasWarning(AssetRightsWarningCodes.MaterialMemosTruncated));
    }

    [Fact]
    public void ReadPmxHeader_DegradesGracefullyOnMalformedOrOverBudgetInput()
    {
        using var badMagic = new MemoryStream("NOTPMX!!"u8.ToArray());
        AssetRightsRawMetadata badMagicResult = AssetRightsMetadataReader.ReadPmxHeader(badMagic);
        Assert.Equal(AssetSourceFormat.Unknown, badMagicResult.Format);
        Assert.True(badMagicResult.HasWarning(AssetRightsWarningCodes.InvalidSignature));

        byte[] header = BuildSyntheticPmxHeader(2.0f, 1, "ModelA", "ModelA", new string('A', 200), "");
        using var overBudget = new MemoryStream(header);
        AssetRightsRawMetadata budgetResult = AssetRightsMetadataReader.ReadPmxHeader(
            overBudget,
            new AssetRightsReadOptions { MaxHeaderBytes = 64 });
        Assert.Equal(AssetSourceFormat.Pmx20, budgetResult.Format);
        Assert.True(budgetResult.HasWarning(AssetRightsWarningCodes.HeaderBudgetExceeded));

        using var truncatedPmx = new MemoryStream(header[..40]);
        AssetRightsRawMetadata truncatedResult = AssetRightsMetadataReader.ReadPmxHeader(truncatedPmx);
        Assert.Equal(AssetSourceFormat.Pmx20, truncatedResult.Format);
        Assert.True(truncatedResult.HasWarning(AssetRightsWarningCodes.TruncatedData));
    }

    [Fact]
    public void ReadPmdHeader_AndFromPmdModel_ExtractCp932AndEnglishExtension()
    {
        byte[] fullPmd = BuildSyntheticPmd10WithEnglishExtension(
            name: "テストモデル",
            comment: "作者: PmdCreator\r\n詳細はReadmeを参照",
            englishName: "TestPmdModel",
            englishComment: "Author: PmdCreator\r\nSee companion Readme");

        using var stream = new MemoryStream(fullPmd);
        AssetRightsRawMetadata fromStream = AssetRightsMetadataReader.ReadPmdHeader(stream);

        Assert.Equal(AssetSourceFormat.Pmd10, fromStream.Format);
        Assert.Equal("1.0", fromStream.FormatVersion);
        Assert.Equal("CP932", fromStream.DetectedEncoding);
        Assert.Equal(932, fromStream.AnsiCodePage);
        Assert.Equal("テストモデル", fromStream.PrimaryName);
        Assert.Equal("TestPmdModel", fromStream.SecondaryName);
        Assert.Contains("PmdCreator", fromStream.PrimaryComment);
        Assert.Contains("See companion Readme", fromStream.SecondaryComment);
        Assert.True(fromStream.HasEmbeddedRightsText);
        Assert.Empty(fromStream.ParseWarnings);
        Assert.True(stream.CanRead);

        // Non-seekable stream must still return header fields and emit EnglishExtensionNotScanned.
        using var nonSeekable = new NonSeekableReadStream(fullPmd);
        AssetRightsRawMetadata headerOnly = AssetRightsMetadataReader.ReadPmdHeader(nonSeekable);
        Assert.Equal(AssetSourceFormat.Pmd10, headerOnly.Format);
        Assert.Equal("テストモデル", headerOnly.PrimaryName);
        Assert.Contains("PmdCreator", headerOnly.PrimaryComment);
        Assert.Equal(string.Empty, headerOnly.SecondaryComment);
        Assert.True(headerOnly.HasWarning(AssetRightsWarningCodes.EnglishExtensionNotScanned));

        // Direct in-memory PmdModel extraction.
        using var parseStream = new MemoryStream(fullPmd);
        PmdModel pmdModel = PmdReader.Read(parseStream);
        AssetRightsRawMetadata fromModel = AssetRightsMetadataReader.FromPmdModel(pmdModel);
        Assert.Equal("テストモデル", fromModel.PrimaryName);
        Assert.Equal("TestPmdModel", fromModel.SecondaryName);
        Assert.Equal(fromStream.SecondaryComment, fromModel.SecondaryComment);

        // Seekable stream with corrupt/truncated body after the 283-byte header keeps header and warns.
        byte[] corruptBodyPmd = [.. fullPmd[..283], 0xFF, 0xFF, 0xFF, 0x7F];
        using var corruptStream = new MemoryStream(corruptBodyPmd);
        AssetRightsRawMetadata degradedPmd = AssetRightsMetadataReader.ReadPmdHeader(corruptStream);
        Assert.Equal(AssetSourceFormat.Pmd10, degradedPmd.Format);
        Assert.Equal("テストモデル", degradedPmd.PrimaryName);
        Assert.Contains("PmdCreator", degradedPmd.PrimaryComment);
        Assert.True(degradedPmd.HasWarning(AssetRightsWarningCodes.EnglishExtensionNotScanned));
    }

    [Fact]
    public void ReadVmdHeader_AndFromVmdMotion_ReportTrackProfileWithoutEmbeddedRightsText()
    {
        byte[] characterVmd = BuildSyntheticVmd(
            isV2: true,
            modelName: "モデルA",
            codePage: 932,
            boneCount: 2,
            morphCount: 1,
            cameraCount: 0,
            lightCount: 0,
            shadowCount: 0,
            ikCount: 1);

        using var charStream = new MemoryStream(characterVmd);
        AssetRightsRawMetadata charMeta = AssetRightsMetadataReader.ReadVmdHeader(charStream);

        Assert.Equal(AssetSourceFormat.Vmd0002, charMeta.Format);
        Assert.Equal("0002", charMeta.FormatVersion);
        Assert.Equal("モデルA", charMeta.PrimaryName);
        Assert.Equal("CP932", charMeta.DetectedEncoding);
        Assert.Equal(932, charMeta.AnsiCodePage);
        Assert.False(charMeta.HasEmbeddedRightsText);
        Assert.Empty(charMeta.TextFragments);
        Assert.NotNull(charMeta.VmdTracks);
        Assert.Equal(2, charMeta.VmdTracks.BoneKeyframeCount);
        Assert.Equal(1, charMeta.VmdTracks.MorphKeyframeCount);
        Assert.Equal(0, charMeta.VmdTracks.CameraKeyframeCount);
        Assert.Equal(1, charMeta.VmdTracks.IkKeyframeCount);
        Assert.True(charMeta.VmdTracks.HasCharacterTracks);
        Assert.False(charMeta.VmdTracks.HasCameraTracks);
        Assert.False(charMeta.VmdTracks.HasLightTracks);
        Assert.Empty(charMeta.ParseWarnings);

        byte[] cameraVmdV1 = BuildSyntheticVmd(
            isV2: false,
            modelName: "Camera",
            codePage: 932,
            boneCount: 0,
            morphCount: 0,
            cameraCount: 3,
            lightCount: 2,
            shadowCount: 0,
            ikCount: 0);

        using var camStream = new MemoryStream(cameraVmdV1);
        AssetRightsRawMetadata camMeta = AssetRightsMetadataReader.ReadVmdHeader(camStream);

        Assert.Equal(AssetSourceFormat.Vmd0001, camMeta.Format);
        Assert.Equal("0001", camMeta.FormatVersion);
        Assert.Equal("Camera", camMeta.PrimaryName);
        Assert.False(camMeta.HasEmbeddedRightsText);
        Assert.NotNull(camMeta.VmdTracks);
        Assert.False(camMeta.VmdTracks.HasCharacterTracks);
        Assert.True(camMeta.VmdTracks.HasCameraTracks);
        Assert.True(camMeta.VmdTracks.HasLightTracks);
        Assert.Equal(3, camMeta.VmdTracks.CameraKeyframeCount);
        Assert.Equal(2, camMeta.VmdTracks.LightKeyframeCount);

        var inMemoryMotion = new VmdMotion
        {
            ModelName = "SampleActor",
            CameraKeyframes = [new VmdCameraKeyframe { Frame = 0 }],
        };
        AssetRightsRawMetadata fromMotion = AssetRightsMetadataReader.FromVmdMotion(inMemoryMotion);
        Assert.Equal("SampleActor", fromMotion.PrimaryName);
        Assert.False(fromMotion.HasEmbeddedRightsText);
        Assert.NotNull(fromMotion.VmdTracks);
        Assert.True(fromMotion.VmdTracks.HasCameraTracks);
        Assert.False(fromMotion.VmdTracks.HasCharacterTracks);

        // CP936-only model name falls back cleanly when DefaultAnsiCodePage is 932.
        byte[] cp936OnlyName = [0xC7, 0xEB, 0xCE, 0xF0, 0xFD, 0xA1];
        byte[] cp936Vmd = BuildSyntheticVmdWithRawName(cp936OnlyName);
        using var cp936Stream = new MemoryStream(cp936Vmd);
        AssetRightsRawMetadata cp936Meta = AssetRightsMetadataReader.ReadVmdHeader(cp936Stream);
        Assert.Equal(AssetSourceFormat.Vmd0002, cp936Meta.Format);
        Assert.Equal(936, cp936Meta.AnsiCodePage);
        Assert.Equal("CP936", cp936Meta.DetectedEncoding);
        Assert.False(cp936Meta.HasEmbeddedRightsText);
        Assert.True(cp936Meta.HasWarning(AssetRightsWarningCodes.EncodingFallbackUsed));
    }

    [Theory]
    [InlineData("UTF-8-BOM", @"C:\FakeRoot\Models\sample_actor.osm")]
    [InlineData("UTF-8", @"/home/fakeuser/models/sample_actor.osm")]
    [InlineData("CP932", @"\\FAKE-NAS\share\poses\sample_actor.osm")]
    public void ReadVpd_PreservesLineCommentsAndStripsDirectoryFromParentFileName(string encodingCase, string rawParentPath)
    {
        string vpdText =
            "Vocaloid Pose Data file\r\n" +
            "// ============================\r\n" +
            "// 作者: PoseCreator\r\n" +
            "// 配布元: https://example.invalid/pose-pack\r\n" +
            "// 作者: PoseCreator\r\n" +
            $"{rawParentPath}; // 再配布禁止\r\n" +
            "1; // --------\r\n" +
            "Bone0{センター\r\n" +
            "  0.0,0.0,0.0;\r\n" +
            "  0.0,0.0,0.0,1.0;\r\n" +
            "}\r\n";

        byte[] payload = encodingCase switch
        {
            "UTF-8-BOM" => [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(vpdText)],
            "UTF-8" => Encoding.UTF8.GetBytes(vpdText),
            "CP932" => LegacyAnsiEncoding.Create(932).GetBytes(vpdText),
            _ => throw new InvalidOperationException(),
        };

        using var stream = new MemoryStream(payload);
        AssetRightsRawMetadata result = AssetRightsMetadataReader.ReadVpd(stream);

        Assert.Equal(AssetSourceFormat.Vpd, result.Format);
        Assert.Equal(encodingCase, result.DetectedEncoding);
        Assert.Equal("sample_actor.osm", result.PrimaryName);
        Assert.DoesNotContain("\\", result.PrimaryName);
        Assert.DoesNotContain("/", result.PrimaryName);
        Assert.DoesNotContain(":", result.PrimaryName);
        Assert.True(result.HasEmbeddedRightsText);
        Assert.Equal(
            "作者: PoseCreator\n配布元: https://example.invalid/pose-pack\n再配布禁止",
            result.PrimaryComment);
        Assert.Single(result.TextFragments);
        Assert.Equal("vpd.comments", result.TextFragments[0].SourceField);
        Assert.Empty(result.ParseWarnings);
    }

    [Fact]
    public void ReadVpd_RejectsTraversalParentAndMalformedHeaderWithoutThrowing()
    {
        using var dotDot = new MemoryStream(Encoding.UTF8.GetBytes("Vocaloid Pose Data file\n..;\n0;\n"));
        AssetRightsRawMetadata dotDotMeta = AssetRightsMetadataReader.ReadVpd(dotDot);
        Assert.Equal(AssetSourceFormat.Vpd, dotDotMeta.Format);
        Assert.Equal(string.Empty, dotDotMeta.PrimaryName);

        using var badSig = new MemoryStream(Encoding.UTF8.GetBytes("Not a VPD file\n// comment\n"));
        AssetRightsRawMetadata badSigMeta = AssetRightsMetadataReader.ReadVpd(badSig);
        Assert.Equal(AssetSourceFormat.Unknown, badSigMeta.Format);
        Assert.True(badSigMeta.HasWarning(AssetRightsWarningCodes.InvalidSignature));
    }

    [Fact]
    public void ReadVrm_Vrm10Glb_ExtractsAll18MetaFieldsAndSkipsBinChunk()
    {
        const string json = """
        {
          "asset": {
            "version": "2.0",
            "generator": "SyntheticTestExporter",
            "copyright": "Copyright (c) SampleStudio"
          },
          "extensions": {
            "VRMC_vrm": {
              "specVersion": "1.0",
              "meta": {
                "name": "SampleAvatarV1",
                "version": "1.2.3",
                "authors": ["CreatorA", "CreatorB"],
                "copyrightInformation": "Copyright (c) 2026 CreatorA",
                "contactInformation": "https://example.invalid/contact",
                "references": ["https://example.invalid/ref1", "https://example.invalid/ref2"],
                "thirdPartyLicenses": "MIT shaders included",
                "licenseUrl": "https://vrm.dev/licenses/1.0/",
                "avatarPermission": "onlyAuthor",
                "allowExcessivelyViolentUsage": false,
                "allowExcessivelySexualUsage": false,
                "commercialUsage": "personalNonProfit",
                "allowPoliticalOrReligiousUsage": false,
                "allowAntisocialOrHateUsage": false,
                "creditNotation": "required",
                "allowRedistribution": false,
                "modification": "allowModification",
                "otherLicenseUrl": "https://example.invalid/terms",
                "thumbnailImage": 0,
                "xCustomField1": "ignored-safely",
                "xCustomField2": 42
              }
            }
          }
        }
        """;

        byte[] glb = BuildSyntheticGlb(json, binPayloadLength: 4096, out long expectedJsonChunkEnd);
        using var stream = new ReadBoundaryGuardedStream(glb, expectedJsonChunkEnd);

        AssetRightsRawMetadata result = AssetRightsMetadataReader.ReadVrm(stream);

        Assert.Equal(AssetSourceFormat.Vrm10, result.Format);
        Assert.Equal("1.0", result.FormatVersion);
        Assert.Equal("SampleAvatarV1", result.PrimaryName);
        Assert.True(result.HasEmbeddedRightsText);
        Assert.Equal(expectedJsonChunkEnd, stream.Position);
        Assert.True(stream.CanRead);

        VrmRawMetadata meta = Assert.IsType<VrmRawMetadata>(result.VrmMetadata);
        Assert.Equal(VrmSpecVersion.Vrm1, meta.SpecVersion);
        Assert.Equal("1.0", meta.RawSpecVersion);
        Assert.Equal("SampleAvatarV1", meta.Name);
        Assert.Equal("1.2.3", meta.Version);
        Assert.Equal(["CreatorA", "CreatorB"], meta.Authors);
        Assert.Equal("Copyright (c) 2026 CreatorA", meta.CopyrightInformation);
        Assert.Equal("https://example.invalid/contact", meta.ContactInformation);
        Assert.Equal(["https://example.invalid/ref1", "https://example.invalid/ref2"], meta.References);
        Assert.Equal("MIT shaders included", meta.ThirdPartyLicenses);
        Assert.Equal("https://vrm.dev/licenses/1.0/", meta.LicenseUrl);
        Assert.Equal("onlyAuthor", meta.AvatarPermission);
        Assert.False(meta.AllowExcessivelyViolentUsage);
        Assert.False(meta.AllowExcessivelySexualUsage);
        Assert.Equal("personalNonProfit", meta.CommercialUsage);
        Assert.False(meta.AllowPoliticalOrReligiousUsage);
        Assert.False(meta.AllowAntisocialOrHateUsage);
        Assert.Equal("required", meta.CreditNotation);
        Assert.False(meta.AllowRedistribution);
        Assert.Equal("allowModification", meta.Modification);
        Assert.Equal("https://example.invalid/terms", meta.OtherLicenseUrl);
        Assert.Equal("Copyright (c) SampleStudio", meta.GltfAssetCopyright);
        Assert.Equal("SyntheticTestExporter", meta.GltfAssetGenerator);
        Assert.Equal("2.0", meta.GltfAssetVersion);
        Assert.Equal(2, meta.UnknownMetaFieldCount);
        Assert.True(result.HasWarning(AssetRightsWarningCodes.UnknownVrmExtensionFields));

        // Verify parity with direct 4B single-source VrmMetadataReader.TryReadHeaderMetadata bridge.
        VrmHeaderMetadataResult sharedHeader = VrmMetadataReader.TryReadHeaderMetadata(glb);
        AssetRightsRawMetadata bridged = AssetRightsMetadataReader.FromVrmHeaderMetadata(sharedHeader);
        Assert.Equal(result.Format, bridged.Format);
        Assert.Equal(result.FormatVersion, bridged.FormatVersion);
        Assert.Equal(result.PrimaryName, bridged.PrimaryName);
        Assert.Equal(meta.SpecVersion, bridged.VrmMetadata?.SpecVersion);
        Assert.Equal(meta.Authors, bridged.VrmMetadata?.Authors);
        Assert.Equal(meta.UnknownMetaFieldCount, bridged.VrmMetadata?.UnknownMetaFieldCount);
    }

    [Fact]
    public void ReadVrm_Vrm0xGlb_SupportsSpecUssageAndFallbackUsageSpellings()
    {
        const string jsonSpec = """
        {
          "asset": { "version": "2.0" },
          "extensions": {
            "VRM": {
              "specVersion": "0.0",
              "meta": {
                "title": "SampleAvatarV0",
                "version": "0.9",
                "author": "LegacyCreator",
                "contactInformation": "https://example.invalid/legacy",
                "reference": "https://example.invalid/origin",
                "allowedUserName": "OnlyAuthor",
                "violentUssageName": "Disallow",
                "sexualUssageName": "Disallow",
                "commercialUssageName": "Disallow",
                "otherPermissionUrl": "https://example.invalid/perm",
                "licenseName": "Redistribution_Prohibited",
                "otherLicenseUrl": "https://example.invalid/license",
                "texture": 0
              }
            }
          }
        }
        """;

        byte[] glb = BuildSyntheticGlb(jsonSpec, binPayloadLength: 1024, out long expectedJsonChunkEnd);
        using var stream = new ReadBoundaryGuardedStream(glb, expectedJsonChunkEnd);
        AssetRightsRawMetadata result = AssetRightsMetadataReader.ReadVrm(stream);

        Assert.Equal(AssetSourceFormat.Vrm0x, result.Format);
        Assert.Equal("SampleAvatarV0", result.PrimaryName);
        Assert.Equal(expectedJsonChunkEnd, stream.Position);
        Assert.Empty(result.ParseWarnings);

        VrmRawMetadata meta = Assert.IsType<VrmRawMetadata>(result.VrmMetadata);
        Assert.Equal(VrmSpecVersion.Vrm0, meta.SpecVersion);
        Assert.Equal("0.0", meta.RawSpecVersion);
        Assert.Equal("SampleAvatarV0", meta.Title);
        Assert.Equal(["LegacyCreator"], meta.Authors);
        Assert.Equal(["https://example.invalid/origin"], meta.References);
        Assert.Equal("OnlyAuthor", meta.AvatarPermission);
        Assert.Equal("Disallow", meta.ViolentUsageName);
        Assert.Equal("Disallow", meta.SexualUsageName);
        Assert.Equal("Disallow", meta.CommercialUsage);
        Assert.False(meta.AllowExcessivelyViolentUsage);
        Assert.False(meta.AllowExcessivelySexualUsage);
        Assert.Equal("https://example.invalid/perm", meta.OtherPermissionUrl);
        Assert.Equal("Redistribution_Prohibited", meta.LicenseName);
        Assert.Equal("https://example.invalid/license", meta.OtherLicenseUrl);

        // Verify fallback spelling (single 's' in UsageName).
        const string jsonFallback = """
        {
          "asset": { "version": "2.0" },
          "extensions": {
            "VRM": {
              "meta": {
                "title": "FallbackSpellingV0",
                "violentUsageName": "Allow",
                "sexualUsageName": "Disallow",
                "commercialUsageName": "Allow"
              }
            }
          }
        }
        """;

        using var fallbackStream = new MemoryStream(Encoding.UTF8.GetBytes(jsonFallback));
        AssetRightsRawMetadata fallbackResult = AssetRightsMetadataReader.ReadVrm(fallbackStream);
        Assert.Equal(AssetSourceFormat.Vrm0x, fallbackResult.Format);
        Assert.Equal("Allow", fallbackResult.VrmMetadata?.ViolentUsageName);
        Assert.Equal("Disallow", fallbackResult.VrmMetadata?.SexualUsageName);
        Assert.Equal("Allow", fallbackResult.VrmMetadata?.CommercialUsage);
        Assert.True(fallbackResult.VrmMetadata?.AllowExcessivelyViolentUsage);
        Assert.False(fallbackResult.VrmMetadata?.AllowExcessivelySexualUsage);
    }

    [Fact]
    public void ReadVrm_PlainGltfAndMalformedInputs_DegradeWithoutThrowing()
    {
        const string plainGltf = """
        {
          "asset": {
            "version": "2.0",
            "generator": "SyntheticGltf",
            "copyright": "CC-BY-4.0 SampleAuthor"
          }
        }
        """;

        using var gltfStream = new MemoryStream([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(plainGltf)]);
        AssetRightsRawMetadata gltfMeta = AssetRightsMetadataReader.ReadVrm(gltfStream);
        Assert.Equal(AssetSourceFormat.Gltf20, gltfMeta.Format);
        Assert.Equal("CC-BY-4.0 SampleAuthor", gltfMeta.VrmMetadata?.GltfAssetCopyright);
        Assert.True(gltfMeta.HasEmbeddedRightsText);
        Assert.True(gltfMeta.HasWarning(AssetRightsWarningCodes.NoVrmExtension));

        // Over-budget GLB JSON chunk must not throw or allocate past limit.
        byte[] glb = BuildSyntheticGlb(plainGltf, binPayloadLength: 64, out _);
        using var budgetStream = new MemoryStream(glb);
        AssetRightsRawMetadata budgetMeta = AssetRightsMetadataReader.ReadVrm(
            budgetStream,
            new AssetRightsReadOptions { MaxHeaderBytes = 16 });
        Assert.True(budgetMeta.HasWarning(AssetRightsWarningCodes.HeaderBudgetExceeded));

        // Malformed JSON degrades to MalformedJson warning.
        using var corruptJson = new MemoryStream("{ not valid json"u8.ToArray());
        AssetRightsRawMetadata corruptMeta = AssetRightsMetadataReader.ReadVrm(corruptJson);
        Assert.True(corruptMeta.HasWarning(AssetRightsWarningCodes.MalformedJson));

        // Conflicting VRMC_vrm + VRM extensions emit ConflictingVrmExtensions while still extracting VRMC_vrm.
        const string conflictingJson = """
        {
          "asset": { "version": "2.0" },
          "extensions": {
            "VRMC_vrm": { "specVersion": "1.0", "meta": { "name": "DualExtAvatar" } },
            "VRM": { "specVersion": "0.0", "meta": { "title": "LegacyShadow" } }
          }
        }
        """;
        using var conflictStream = new MemoryStream(Encoding.UTF8.GetBytes(conflictingJson));
        AssetRightsRawMetadata conflictMeta = AssetRightsMetadataReader.ReadVrm(conflictStream);
        Assert.Equal(AssetSourceFormat.Vrm10, conflictMeta.Format);
        Assert.Equal("DualExtAvatar", conflictMeta.PrimaryName);
        Assert.True(conflictMeta.HasWarning(AssetRightsWarningCodes.ConflictingVrmExtensions));
    }

    [Fact]
    public void ReadCompanionReadme_HandlesEncodingsAmbiguityBinaryAndBudgetCut()
    {
        const string jpSample = "利用規約: 再配布禁止 / 商用利用禁止";
        const string cnSample = "使用说明：禁止二次配布，禁止商用。";

        // 1. UTF-8 BOM.
        using (var s = new MemoryStream([0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(jpSample)]))
        {
            AssetRightsRawMetadata r = AssetRightsMetadataReader.ReadCompanionReadme(s);
            Assert.Equal("UTF-8-BOM", r.DetectedEncoding);
            Assert.Equal(jpSample, r.PrimaryComment);
            Assert.Empty(r.ParseWarnings);
        }

        // 2. UTF-16LE BOM.
        using (var s = new MemoryStream([0xFF, 0xFE, .. Encoding.Unicode.GetBytes(jpSample)]))
        {
            AssetRightsRawMetadata r = AssetRightsMetadataReader.ReadCompanionReadme(s);
            Assert.Equal("UTF-16LE-BOM", r.DetectedEncoding);
            Assert.Equal(jpSample, r.PrimaryComment);
            Assert.Empty(r.ParseWarnings);
        }

        // 3. UTF-16BE BOM.
        using (var s = new MemoryStream([0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes(jpSample)]))
        {
            AssetRightsRawMetadata r = AssetRightsMetadataReader.ReadCompanionReadme(s);
            Assert.Equal("UTF-16BE-BOM", r.DetectedEncoding);
            Assert.Equal(jpSample, r.PrimaryComment);
            Assert.Empty(r.ParseWarnings);
        }

        // 4. Strict UTF-8 (no BOM).
        using (var s = new MemoryStream(Encoding.UTF8.GetBytes(cnSample)))
        {
            AssetRightsRawMetadata r = AssetRightsMetadataReader.ReadCompanionReadme(s);
            Assert.Equal("UTF-8", r.DetectedEncoding);
            Assert.Equal(cnSample, r.PrimaryComment);
            Assert.Empty(r.ParseWarnings);
        }

        // 5. CP932-only bytes (half-width katakana 0xB1..0xDF is valid in CP932, invalid as single bytes in CP936).
        byte[] cp932Only = LegacyAnsiEncoding.Create(932).GetBytes("ｱｲｳ 再配布禁止");
        using (var s = new MemoryStream(cp932Only))
        {
            AssetRightsRawMetadata r = AssetRightsMetadataReader.ReadCompanionReadme(s);
            Assert.Equal("CP932", r.DetectedEncoding);
            Assert.Equal(932, r.AnsiCodePage);
            Assert.Equal("ｱｲｳ 再配布禁止", r.PrimaryComment);
            Assert.False(r.HasWarning(AssetRightsWarningCodes.EncodingAmbiguous));
        }

        // 6. CP936-only bytes (0xB9 0xFA = '国', 0xFD 0xA1 is invalid CP932 lead byte 0xFD).
        byte[] cp936Only = [0xC7, 0xEB, 0xCE, 0xF0, 0xFD, 0xA1]; // valid GBK/CP936, invalid CP932
        string expectedCp936 = LegacyAnsiEncoding.Create(936).GetString(cp936Only);
        using (var s = new MemoryStream(cp936Only))
        {
            AssetRightsRawMetadata r = AssetRightsMetadataReader.ReadCompanionReadme(s);
            Assert.Equal("CP936", r.DetectedEncoding);
            Assert.Equal(936, r.AnsiCodePage);
            Assert.Equal(expectedCp936, r.PrimaryComment);
            Assert.False(r.HasWarning(AssetRightsWarningCodes.EncodingAmbiguous));
        }

        // 7. Ambiguous ANSI sequence valid in BOTH CP932 and CP936 with different decoded text.
        byte[] ambiguousBytes = LegacyAnsiEncoding.Create(932).GetBytes("利用規約");
        string as932 = LegacyAnsiEncoding.Create(932).GetString(ambiguousBytes);
        string as936 = LegacyAnsiEncoding.Create(936).GetString(ambiguousBytes);
        Assert.NotEqual(as932, as936);

        using (var s = new MemoryStream(ambiguousBytes))
        {
            AssetRightsRawMetadata r = AssetRightsMetadataReader.ReadCompanionReadme(s);
            Assert.Equal("CP932", r.DetectedEncoding);
            Assert.Equal(932, r.AnsiCodePage);
            Assert.Equal(as932, r.PrimaryComment);
            Assert.True(r.HasWarning(AssetRightsWarningCodes.EncodingAmbiguous));
        }

        using (var s = new MemoryStream(ambiguousBytes))
        {
            AssetRightsRawMetadata r = AssetRightsMetadataReader.ReadCompanionReadme(
                s,
                new AssetRightsReadOptions { DefaultAnsiCodePage = 936 });
            Assert.Equal("CP936", r.DetectedEncoding);
            Assert.Equal(936, r.AnsiCodePage);
            Assert.Equal(as936, r.PrimaryComment);
            Assert.True(r.HasWarning(AssetRightsWarningCodes.EncodingAmbiguous));
        }

        // 8. Binary file masquerading as Readme (contains NUL byte) & UTF-32LE-like NUL chars.
        byte[] fakeBinary = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D];
        using (var s = new MemoryStream(fakeBinary))
        {
            AssetRightsRawMetadata r = AssetRightsMetadataReader.ReadCompanionReadme(s);
            Assert.Equal(AssetSourceFormat.CompanionReadme, r.Format);
            Assert.Equal(string.Empty, r.PrimaryComment);
            Assert.False(r.HasEmbeddedRightsText);
            Assert.True(r.HasWarning(AssetRightsWarningCodes.BinaryFileSkipped));
        }

        byte[] fakeUtf32Nul = [0xFF, 0xFE, 0x00, 0x00, 0x41, 0x00, 0x00, 0x00];
        using (var s = new MemoryStream(fakeUtf32Nul))
        {
            AssetRightsRawMetadata r = AssetRightsMetadataReader.ReadCompanionReadme(s);
            Assert.Equal(string.Empty, r.PrimaryComment);
            Assert.False(r.HasEmbeddedRightsText);
            Assert.True(r.HasWarning(AssetRightsWarningCodes.BinaryFileSkipped));
        }

        // 9. Budget cut inside a multi-byte UTF-8 sequence still decodes as UTF-8 with TextBudgetExceeded.
        byte[] utf8Bytes = Encoding.UTF8.GetBytes("禁止商用和再配布测试文本");
        using (var s = new MemoryStream(utf8Bytes))
        {
            AssetRightsRawMetadata r = AssetRightsMetadataReader.ReadCompanionReadme(
                s,
                new AssetRightsReadOptions { MaxTextBytes = 10 }); // 10 cuts 4th 3-byte char
            Assert.Equal("UTF-8", r.DetectedEncoding);
            Assert.Equal("禁止商", r.PrimaryComment);
            Assert.True(r.HasWarning(AssetRightsWarningCodes.TextBudgetExceeded));
        }
    }

    [Fact]
    public void PublicMetadataTypes_ExposeZeroPathOrHostIdentityFields_AndValidateArguments()
    {
        string[] forbiddenNames = ["Path", "FilePath", "SourcePath", "Directory", "MachineName", "UserName"];
        Type[] dtoTypes =
        [
            typeof(AssetRightsRawMetadata),
            typeof(RawRightsTextFragment),
            typeof(VrmRawMetadata),
            typeof(VmdTrackProfile),
            typeof(AssetRightsParseWarning),
        ];

        foreach (Type type in dtoTypes)
        {
            foreach (PropertyInfo prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                Assert.DoesNotContain(prop.Name, forbiddenNames, StringComparer.OrdinalIgnoreCase);
            }
        }

        Assert.Throws<ArgumentNullException>(() => AssetRightsMetadataReader.ReadPmxHeader(null!));
        Assert.Throws<ArgumentNullException>(() => AssetRightsMetadataReader.ReadVrm(null!));
        Assert.Throws<ArgumentNullException>(() => AssetRightsMetadataReader.FromPmxModel(null!));
        Assert.Throws<ArgumentNullException>(() => AssetRightsMetadataReader.FromPmdModel(null!));
        Assert.Throws<ArgumentNullException>(() => AssetRightsMetadataReader.FromVmdMotion(null!));

        using var closed = new MemoryStream();
        closed.Dispose();
        Assert.Throws<ArgumentException>(() => AssetRightsMetadataReader.ReadCompanionReadme(closed));

        using var empty = new MemoryStream();
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            AssetRightsMetadataReader.ReadPmxHeader(empty, new AssetRightsReadOptions { DefaultAnsiCodePage = 1252 }));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            AssetRightsMetadataReader.ReadCompanionReadme(empty, new AssetRightsReadOptions { MaxTextBytes = 0 }));
    }

    private static byte[] BuildSyntheticPmxHeader(
        float version,
        byte encodingFlag,
        string name,
        string englishName,
        string comment,
        string englishComment)
    {
        using var ms = new MemoryStream();
        ms.Write("PMX "u8);
        WriteSingle(ms, version);
        ms.WriteByte(8);
        ms.WriteByte(encodingFlag); // 0 = UTF-16LE, 1 = UTF-8
        ms.WriteByte(0); // additional UV
        ms.WriteByte(1); // vertex index size
        ms.WriteByte(1); // texture index size
        ms.WriteByte(1); // material index size
        ms.WriteByte(1); // bone index size
        ms.WriteByte(1); // morph index size
        ms.WriteByte(1); // rigid body index size

        Encoding enc = encodingFlag == 0
            ? new UnicodeEncoding(bigEndian: false, byteOrderMark: false)
            : new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        WritePmxString(ms, name, enc);
        WritePmxString(ms, englishName, enc);
        WritePmxString(ms, comment, enc);
        WritePmxString(ms, englishComment, enc);
        return ms.ToArray();
    }

    private static void WritePmxString(Stream stream, string value, Encoding encoding)
    {
        byte[] bytes = encoding.GetBytes(value);
        WriteInt32(stream, bytes.Length);
        stream.Write(bytes);
    }

    private static PmxModel BuildSyntheticPmxModel(string[] materialMemos)
    {
        var materials = materialMemos.Select((memo, idx) => new PmxMaterial
        {
            Name = $"Mat{idx}",
            EnglishName = $"Mat{idx}",
            Diffuse = Vector4.One,
            Specular = Vector3.Zero,
            SpecularPower = 1f,
            Ambient = Vector3.Zero,
            DrawMode = PmxDrawModeFlags.None,
            EdgeColor = Vector4.Zero,
            EdgeSize = 0f,
            TextureIndex = -1,
            SphereTextureIndex = -1,
            SphereMode = PmxSphereMode.None,
            ToonMode = PmxToonMode.Common,
            ToonTextureIndex = 0,
            Memo = memo,
            FaceVertexCount = 0,
        }).ToArray();

        return new PmxModel
        {
            Header = new PmxHeader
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
                RigidBodyIndexSize = 1,
            },
            Name = "SampleModel",
            EnglishName = "SampleModel",
            Comment = "Main comment",
            EnglishComment = string.Empty,
            Vertices = Array.Empty<PmxVertex>(),
            Faces = Array.Empty<PmxTriangle>(),
            Textures = Array.Empty<string>(),
            Materials = materials,
            Bones = Array.Empty<PmxBone>(),
            Morphs = Array.Empty<PmxMorph>(),
            DisplayFrames = Array.Empty<PmxDisplayFrame>(),
            RigidBodies = Array.Empty<PmxRigidBody>(),
            Joints = Array.Empty<PmxJoint>(),
            SoftBodies = Array.Empty<PmxSoftBody>(),
        };
    }

    private static byte[] BuildSyntheticPmd10WithEnglishExtension(string name, string comment, string englishName, string englishComment)
    {
        Encoding cp932 = LegacyAnsiEncoding.Create(932);
        using var ms = new MemoryStream();
        ms.Write("Pmd"u8);
        WriteSingle(ms, 1.0f);
        WriteFixedAnsi(ms, name, 20, cp932);
        WriteFixedAnsi(ms, comment, 256, cp932);

        WriteUInt32(ms, 0); // vertices
        WriteUInt32(ms, 0); // indices
        WriteUInt32(ms, 0); // materials
        WriteUInt16(ms, 1); // 1 root bone
        WriteFixedAnsi(ms, "センター", 20, cp932);
        WriteUInt16(ms, ushort.MaxValue); // parent = none
        WriteUInt16(ms, ushort.MaxValue); // tail = none
        ms.WriteByte(0); // type
        WriteUInt16(ms, 0); // ikParent
        WriteSingle(ms, 0f);
        WriteSingle(ms, 0f);
        WriteSingle(ms, 0f);

        // Minimal animation tail before English extension.
        WriteUInt16(ms, 0); // IK count
        WriteUInt16(ms, 0); // morph count
        ms.WriteByte(0);    // morph display count
        ms.WriteByte(0);    // bone display frame count
        WriteUInt32(ms, 0); // bone display count

        // English extension.
        ms.WriteByte(1);
        WriteFixedAnsi(ms, englishName, 20, cp932);
        WriteFixedAnsi(ms, englishComment, 256, cp932);
        WriteFixedAnsi(ms, "center", 20, cp932); // bone 0 English name

        return ms.ToArray();
    }

    private static byte[] BuildSyntheticVmd(
        bool isV2,
        string modelName,
        int codePage,
        int boneCount,
        int morphCount,
        int cameraCount,
        int lightCount,
        int shadowCount,
        int ikCount)
    {
        Encoding enc = LegacyAnsiEncoding.Create(codePage);
        using var ms = new MemoryStream();
        WriteFixedAnsi(ms, isV2 ? "Vocaloid Motion Data 0002" : "Vocaloid Motion Data file", 30, Encoding.ASCII);
        WriteFixedAnsi(ms, modelName, isV2 ? 20 : 10, enc);

        WriteUInt32(ms, (uint)boneCount);
        ms.Write(new byte[boneCount * 111]);
        WriteUInt32(ms, (uint)morphCount);
        ms.Write(new byte[morphCount * 23]);
        WriteUInt32(ms, (uint)cameraCount);
        ms.Write(new byte[cameraCount * 61]);
        WriteUInt32(ms, (uint)lightCount);
        ms.Write(new byte[lightCount * 28]);
        WriteUInt32(ms, (uint)shadowCount);
        ms.Write(new byte[shadowCount * 9]);
        WriteUInt32(ms, (uint)ikCount);
        for (int i = 0; i < ikCount; i++)
        {
            WriteUInt32(ms, 0); // frame
            ms.WriteByte(1);    // show
            WriteUInt32(ms, 0); // switch count
        }

        return ms.ToArray();
    }

    private static byte[] BuildSyntheticVmdWithRawName(byte[] rawNameBytes)
    {
        using var ms = new MemoryStream();
        WriteFixedAnsi(ms, "Vocaloid Motion Data 0002", 30, Encoding.ASCII);
        byte[] field = new byte[20];
        rawNameBytes.AsSpan(0, Math.Min(rawNameBytes.Length, 20)).CopyTo(field);
        ms.Write(field);
        WriteUInt32(ms, 0); // bones
        return ms.ToArray();
    }

    private static byte[] BuildSyntheticGlb(string json, int binPayloadLength, out long jsonChunkEndOffset)
    {
        byte[] rawJson = Encoding.UTF8.GetBytes(json);
        int paddedJsonLength = (rawJson.Length + 3) & ~3;
        int paddedBinLength = (binPayloadLength + 3) & ~3;
        uint totalLength = (uint)(12 + 8 + paddedJsonLength + 8 + paddedBinLength);

        using var ms = new MemoryStream((int)totalLength);
        WriteUInt32(ms, 0x46546C67u); // "glTF"
        WriteUInt32(ms, 2u);          // version 2
        WriteUInt32(ms, totalLength);

        // Chunk 0: JSON
        WriteUInt32(ms, (uint)paddedJsonLength);
        WriteUInt32(ms, 0x4E4F534Au); // "JSON"
        ms.Write(rawJson);
        for (int i = rawJson.Length; i < paddedJsonLength; i++)
            ms.WriteByte(0x20); // space padding per GLB 2.0 spec
        jsonChunkEndOffset = ms.Position;

        // Chunk 1: BIN (placeholder geometry bytes that ReadVrm must never touch)
        WriteUInt32(ms, (uint)paddedBinLength);
        WriteUInt32(ms, 0x004E4942u); // "BIN\0"
        byte[] bin = new byte[paddedBinLength];
        Array.Fill(bin, (byte)0xA5);
        ms.Write(bin);

        return ms.ToArray();
    }

    private static void WriteFixedAnsi(Stream stream, string text, int width, Encoding encoding)
    {
        byte[] encoded = encoding.GetBytes(text);
        byte[] field = new byte[width];
        encoded.AsSpan(0, Math.Min(encoded.Length, width)).CopyTo(field);
        stream.Write(field);
    }

    private static void WriteUInt16(Stream stream, ushort value)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(buf, value);
        stream.Write(buf);
    }

    private static void WriteInt32(Stream stream, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(buf, value);
        stream.Write(buf);
    }

    private static void WriteUInt32(Stream stream, uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
        stream.Write(buf);
    }

    private static void WriteSingle(Stream stream, float value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(buf, value);
        stream.Write(buf);
    }

    private sealed class NonSeekableReadStream(byte[] data) : Stream
    {
        private int _offset;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            int available = Math.Min(count, data.Length - _offset);
            if (available <= 0) return 0;
            Array.Copy(data, _offset, buffer, offset, available);
            _offset += available;
            return available;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class ReadBoundaryGuardedStream(byte[] data, long maxAllowedOffset) : Stream
    {
        private int _offset;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => data.Length;
        public override long Position { get => _offset; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count <= 0)
                return 0;
            if (_offset >= maxAllowedOffset)
                throw new InvalidOperationException($"Reader attempted to read past allowed header boundary ({maxAllowedOffset} bytes).");
            int available = Math.Min(count, (int)(maxAllowedOffset - _offset));
            Array.Copy(data, _offset, buffer, offset, available);
            _offset += available;
            return available;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
